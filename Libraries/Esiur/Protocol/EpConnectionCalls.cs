#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Misc;
using Esiur.Net.Packets;
using Esiur.Resource;

namespace Esiur.Protocol;

/// <summary>
/// How a call is sent and how its result is taken (docs/tensor-arguments.md, "Caller").
/// </summary>
public sealed class EpCallOptions
{
    /// <summary>
    /// The handle API: a <c>Leased</c> result completes at once with a <see cref="TensorLease"/>
    /// in place of each leased tensor, and nothing is read. Releasing the handles is the caller's
    /// job; the node's idle timeout is the safety net. A leased field of a record stays in a
    /// <see cref="LeasedRecord"/>, since a record's own type cannot hold a handle.
    /// </summary>
    public bool Leased { get; set; }

    /// <summary>The declared return type the heads of a <c>Leased</c> result are checked against before any read.</summary>
    public Tru? ReturnType { get; set; }

    /// <summary>The name of the function, for the message of that check.</summary>
    public string? FunctionName { get; set; }

    /// <summary>
    /// The time this call may take, loading a leased result and, for a stream, every item
    /// included (docs/call-deadline.md). Then it fails here with <c>DeadlineExceeded</c>, whether
    /// or not its function ran, and the node, which is told, does not run it any more or drops
    /// its result. Null for none; one that has passed fails the call at once. At most
    /// 2,147,483,647 milliseconds; a fraction of a millisecond is dropped. An infinite one
    /// (<see cref="System.Threading.Timeout.InfiniteTimeSpan"/>) is none.
    /// </summary>
    public TimeSpan? Deadline { get; set; }

    /// <summary>
    /// Cancels the call (docs/call-deadline.md, "Cancel"). When it is cancelled before the call is
    /// answered, the call fails here at once with Management <c>Cancelled</c>, its argument leases
    /// end as they do when a caller gives up, and the node is sent a <c>TerminateExecution</c> for
    /// it if the request was sent, whose answer is not waited for. A token that is already
    /// cancelled fails the call and sends nothing. A stream that has started is ended this way too.
    /// </summary>
    public CancellationToken CancellationToken { get; set; }

    /// <summary>
    /// Told how much of the call's argument leases the node has read, as this side serves them
    /// (docs/file-transfer.md, "Progress"): the bytes served and the bytes leased, over all the
    /// argument leases of the call. A lease counts the end of the furthest region served from it,
    /// so the count never goes back when the node reads a region twice. Called on the thread that
    /// sent the reply; not called for arguments sent inline.
    /// </summary>
    public Action<long, long>? LeaseProgress { get; set; }

    /// <summary>
    /// A relay:a handle of another connection is composed as a forwarding lease and not loaded,
    /// and the result's handles are kept unloaded (docs/tensor-arguments.md, "Relay").
    /// </summary>
    internal bool Forward { get; set; }

    /// <summary>The connection whose <c>MaximumLeases</c> forwarding leases count against.</summary>
    internal EpConnection? CountAgainst { get; set; }

    /// <summary>
    /// Given the reply of a stream before its request is sent: a relay takes every item of it, and
    /// none may arrive first.
    /// </summary>
    internal Action<AsyncStreamReply>? StreamCreated { get; set; }

    /// <summary>
    /// Given the chunks of a call that is not a stream, in their order and before its result: a
    /// relay passes them on. Set before the request is sent, so that none arrives first.
    /// </summary>
    internal Action<object>? ChunkReceived { get; set; }

    internal EpCallOptions Clone() => (EpCallOptions)MemberwiseClone();
}

/// <summary>
/// An event a connection did not send to its peer: its argument cannot be composed for that peer,
/// above the limits the peer advertised for instance (docs/tensor-arguments.md, "Events and
/// stream items"). The other subscribers still receive it.
/// </summary>
public sealed class EpEventRefusal
{
    public EpEventRefusal(uint resourceId, ushort eventIndex, string reason)
    {
        ResourceId = resourceId;
        EventIndex = eventIndex;
        Reason = reason;
    }

    /// <summary>The id of the resource that raised the event.</summary>
    public uint ResourceId { get; }

    /// <summary>The index of the event.</summary>
    public ushort EventIndex { get; }

    /// <summary>Why it was not sent.</summary>
    public string Reason { get; }
}

partial class EpConnection
{
    /// <summary>Told of every event this connection did not send to its peer; see <see cref="EpEventRefusal"/>.</summary>
    public event Action<EpEventRefusal>? OnEventRefused;

    /// <summary>A call this side sent and has no ending reply to (docs/tensor-arguments.md, "Caller").</summary>
    sealed class CallState
    {
        internal CallState(EpPacketRequest action, EpCallOptions options)
        {
            Action = action;
            Options = options;
        }

        internal readonly EpPacketRequest Action;

        /// <summary>What the argument leases of the call belong to.</summary>
        internal readonly object Key = new object();

        internal readonly EpCallOptions Options;

        /// <summary>Handles of this session the call returns to their owner; not released until it ends.</summary>
        internal List<TensorLease> Pinned = new List<TensorLease>();

        /// <summary>
        /// The sources among the arguments: closed when the call ends if no lease took them over
        /// (docs/file-transfer.md, "Decisions made in the .NET implementation").
        /// </summary>
        internal List<TensorSource> Sources = new List<TensorSource>();

        /// <summary>
        /// Whether the call ended or was given up; set under the lock of the state. A call composed
        /// after its loads checks it under the same lock, so a give-up either ends the leases it
        /// registered or stops it from registering any and from being sent.
        /// </summary>
        internal bool Ended;

        /// <summary>What the request carries as its <c>Deadline</c>; null for a call without one.</summary>
        internal int? Deadline;

        /// <summary>When the deadline passes, by <see cref="CallDeadline.Now"/>.</summary>
        internal double DeadlineEndsAt;

        internal DeadlineTimer? DeadlineTimer;

        /// <summary>Whether the request was sent: a call cancelled before it sends nothing.</summary>
        internal volatile bool Sent;

        internal void StopDeadline() => DeadlineTimer?.Stop();
    }

    /// <summary>What the node does at the end of a call it serves (docs/tensor-arguments.md, "Node").</summary>
    internal sealed class ServedCall
    {
        readonly Action? end;
        int ended;
        int answered;

        internal ServedCall(bool relay, object? session, ServedDeadline deadline, Action? end)
        {
            Relay = relay;
            Session = session;
            Deadline = deadline;
            this.end = end;
        }

        /// <summary>A relay: handles are forwarded, and errors from upstream are passed on as they are.</summary>
        internal readonly bool Relay;

        /// <summary>
        /// The lease session the call arrived on (<see cref="ConnectionLeases.SessionToken"/>): a
        /// call whose session ended is not answered, and its result is not leased.
        /// </summary>
        internal readonly object? Session;

        /// <summary>The deadline of the call, which answers it when it passes.</summary>
        internal readonly ServedDeadline Deadline;

        internal bool IsEnded => Volatile.Read(ref ended) == 1;

        /// <summary>Whether the ending reply of the call was sent, or is being sent.</summary>
        internal bool IsAnswered => Volatile.Read(ref answered) == 1;

        /// <summary>
        /// Takes the right to send the ending reply of the call: true once. The result of a
        /// function and a chunk the peer's limits refuse both end a call, and it has one end. Who
        /// takes it asks <see cref="Deadline"/> too, which answers the call on its own.
        /// </summary>
        internal bool TryAnswer() => Interlocked.Exchange(ref answered, 1) == 0;

        /// <summary>Ends the argument handles and the admission of the call, after its ending reply. Runs once.</summary>
        internal void End()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0)
                return;

            Deadline.TryEnd();
            end?.Invoke();
        }
    }

    /// <summary>The arguments of a call bound by <see cref="BindCall"/>, and what ends with the call.</summary>
    sealed class BoundCall
    {
        internal BoundCall(object arguments, ServedCall call)
        {
            Arguments = arguments;
            Call = call;
        }

        internal readonly object Arguments;
        internal readonly ServedCall Call;
    }

    /// <summary>Told of every packet this side queues, before it is encrypted. For tests.</summary>
    internal Action<byte[]>? PacketSent { get; set; }

    /// <summary>
    /// Whether this side leaves deadlines to the other: it reads past that of a request, as a
    /// node that does not know it, and sets no timer for those of its own calls. For tests.
    /// </summary>
    internal bool IgnoreDeadlines { get; set; }

    readonly object _callsLock = new object();
    readonly Dictionary<uint, CallState> _calls = new Dictionary<uint, CallState>();

    // ------------------------------------------------------------------------------------
    // Caller
    // ------------------------------------------------------------------------------------

    /// <summary>
    /// Invoke function <paramref name="index"/> of the resource <paramref name="instanceId"/>
    /// with the handle API (docs/tensor-arguments.md, "Caller", step 5): a leased result
    /// completes at once with a <see cref="TensorLease"/> in place of each leased tensor, and
    /// nothing is read. The caller releases the handles.
    /// </summary>
    public AsyncReply InvokeLeased(uint instanceId, ushort index, params object[] arguments)
        => InvokeWith(instanceId, index, arguments, new EpCallOptions { Leased = true });

    /// <summary>
    /// Invoke function <paramref name="index"/> with the arguments in either form (an
    /// <c>object[]</c>, or a <c>Map&lt;byte, object&gt;</c> of argument index to value) and the
    /// options of the call.
    /// </summary>
    public AsyncReply InvokeWith(uint instanceId, ushort index, object arguments, EpCallOptions options)
        => SendRequest(EpPacketRequest.InvokeFunction, CallValue(new object[] { instanceId, index }, arguments, options));

    /// <summary>As <see cref="InvokeWith"/>, for a function that streams.</summary>
    public AsyncStreamReply<T> InvokeStreamWith<T>(uint instanceId, ushort index, object arguments,
        StreamMode streamMode, EpCallOptions options)
        => SendStreamInvoke<T>(instanceId, index, arguments, streamMode, options);

    /// <summary>
    /// Calls the procedure <paramref name="procedureCall"/> with the arguments in either form, as
    /// <see cref="InvokeWith"/> takes them, and the options of the call.
    /// </summary>
    public AsyncReply CallWith(string procedureCall, object arguments, EpCallOptions options)
        => SendRequest(EpPacketRequest.ProcedureCall, CallValue(new object[] { procedureCall }, arguments, options));

    /// <summary>As <see cref="StaticCall(ulong, ushort, object)"/>, with the handle API of <see cref="InvokeLeased"/>.</summary>
    public AsyncReply StaticCallLeased(ulong typeId, ushort index, object parameters)
        => SendRequest(EpPacketRequest.StaticCall,
            CallValue(new object[] { typeId, index }, parameters, new EpCallOptions { Leased = true }));

    /// <summary>
    /// Takes the pending request <paramref name="callbackId"/> when it is still
    /// <paramref name="reply"/>: a request already answered, given up or closed is not taken twice.
    /// </summary>
    bool TakeRequest(uint callbackId, AsyncReply reply)
    {
        lock (_requests.SyncRoot)
        {
            if (!ReferenceEquals(_requests[callbackId], reply))
                return false;

            _requests.Take(callbackId);
            return true;
        }
    }

    CallState? TakeCallState(uint callbackId)
    {
        lock (_callsLock)
        {
            if (!_calls.TryGetValue(callbackId, out var state))
                return null;

            _calls.Remove(callbackId);
            return state;
        }
    }

    /// <summary>
    /// Sends a call (docs/tensor-arguments.md, "Caller"). Its tensors in positions 5 and 6 are
    /// leased or inline by the sender's rule; a handle of another connection is loaded first and a
    /// handle of this session is returned to its owner. The leases are registered before the
    /// request is queued and end with the call, after its ending reply's returns to owner are
    /// resolved. A caller that gives up (the reply fails here, by a timeout or a cancel, before
    /// the node answers) ends them and sends <c>LeaseEnded</c>. Its deadline is one such
    /// (docs/call-deadline.md, "Caller").
    /// </summary>
    TReply SendCall<TReply>(EpPacketRequest action, CallRequestValue call, Func<uint, TReply> makeReply)
        where TReply : AsyncReply
    {
        var calledAt = CallDeadline.Now;
        int? deadline;

        try
        {
            deadline = CallDeadline.MillisecondsOf(call.Options.Deadline);

            // A call cancelled before it is sent sends nothing (docs/call-deadline.md, "Cancel").
            if (call.Options.CancellationToken.IsCancellationRequested)
                throw CallDeadline.Cancelled();
        }
        catch (AsyncException ex)
        {
            // Nothing is sent, and a source among the arguments is closed as for any call that fails.
            DisposeArgumentSources(call.Arguments);
            var refusedReply = makeReply(0);
            refusedReply.TriggerError(ex);
            return refusedReply;
        }

        var callbackId = NextCallbackId();
        var reply = makeReply(callbackId);
        var state = new CallState(action, call.Options);

        _requests.Add(callbackId, reply);
        lock (_callsLock)
            _calls[callbackId] = state;

        if (deadline != null)
        {
            state.Deadline = deadline;
            state.DeadlineEndsAt = calledAt + deadline.Value;
        }

        // A reply that fails here while the request is still pending is the caller giving up.
        reply.Error(_ =>
        {
            if (TakeRequest(callbackId, reply))
                GiveUpCall(callbackId);
        });



        // A QuantizedTensor argument that breaks a rule of its own fails the call here, before
        // anything is leased or sent; a relay forwards what it was given unchecked
        // (docs/tensor-quantized.md, "Validation").
        if (!call.Options.Forward && EpConnection.QuantizedArgumentsRefusal(call.Arguments) is AsyncException refused)
        {
            FailCall(callbackId, reply, state, refused);
            return reply;
        }

        var keys = call.Arguments is Map<byte, object> indexed ? indexed.Keys.ToArray() : null;
        var values = call.Arguments is Map<byte, object> map
            ? keys!.Select(key => (object?)map[key]).ToArray()
            : ((object[])call.Arguments).Cast<object?>().ToArray();

        // The handles of this session among them are pinned now, not when the call is composed: a
        // release while other handles load waits for the call's end, as it would without them.
        var pinned = new List<TensorLease>();
        try
        {
            foreach (var value in values)
                foreach (var slot in PositionsOf(value).Slots)
                    if (slot.Value is TensorLease handle && LeaseTables.IsSessionHandle(handle))
                        pinned.Add(handle);
                    else if (slot.Value is TensorSource source)
                        state.Sources.Add(source);
        }
        catch (Exception ex)
        {
            FailCall(callbackId, reply, state, AsAsyncException(ex));
            return reply;
        }

        state.Pinned = pinned;
        LeaseTables.PinHandles(pinned);

        // Not before: a call that its deadline ends from here on finds all that it pinned.
        if (deadline != null && !IgnoreDeadlines)
            StartCallDeadline(callbackId, reply, state);

        if (call.Options.CancellationToken.CanBeCanceled)
            WatchCallToken(callbackId, reply, state, call.Options.CancellationToken);

        object?[]? ready;
        AsyncReply<object?[]>? loading;
        try
        {
            ready = LoadForeignHandles(values, call.Options.Forward, out loading);
        }
        catch (AsyncException ex)
        {
            FailCall(callbackId, reply, state, ex);
            return reply;
        }

        if (ready != null)
        {
            ComposeCall(callbackId, reply, state, call.Target, keys, ready, synchronous: true);
            return reply;
        }

        loading!.Then(loaded =>
        {
            // Given up, or closed, while loading.
            if (!ReferenceEquals(_requests[callbackId], reply))
                return;

            ComposeCall(callbackId, reply, state, call.Target, keys, (object?[])loaded, synchronous: false);
        }).Error(error =>
        {
            if (!ReferenceEquals(_requests[callbackId], reply))
                return;

            FailCall(callbackId, reply, state, error);
        });

        return reply;
    }

    /// <summary>Starts the timer of a call's deadline, which stops when the call resolves (docs/call-deadline.md, "Caller").</summary>
    void StartCallDeadline(uint callbackId, AsyncReply reply, CallState state)
    {
        state.DeadlineTimer = DeadlineTimer.Start(state.DeadlineEndsAt, () =>
        {
            try
            {
                reply.TriggerError(CallDeadline.Exceeded(state.Deadline!.Value));
            }
            finally
            {
                // A stream that was terminated here has no error to take, and is given up all the same.
                if (TakeRequest(callbackId, reply))
                    GiveUpCall(callbackId);
            }
        });

        reply.Then(_ => state.StopDeadline());
        reply.Error(_ => state.StopDeadline());
    }

    /// <summary>
    /// Cancels a call when <paramref name="token"/> is cancelled before it resolves
    /// (docs/call-deadline.md, "Cancel"): it fails here with <c>Cancelled</c> and is given up, as at
    /// its deadline, and a call that was sent and is not answered is ended at the node with
    /// <c>TerminateExecution</c>. Neither answer is waited for: the call's is one to an id that is
    /// forgotten, and that of the request, <c>NotAllowed</c> from a node that cancels only
    /// streams, is ignored.
    /// </summary>
    void WatchCallToken(uint callbackId, AsyncReply reply, CallState state, CancellationToken token)
    {
        var registration = token.Register(() =>
        {
            var pending = ReferenceEquals(_requests[callbackId], reply);

            try
            {
                reply.TriggerError(CallDeadline.Cancelled());
            }
            finally
            {
                // A stream that was terminated here has no error to take, and is given up all the same.
                if (TakeRequest(callbackId, reply))
                    GiveUpCall(callbackId);
            }

            if (!pending || !state.Sent || !IsConnected)
                return;

            try
            {
                SendRequest(EpPacketRequest.TerminateExecution, callbackId).Error(_ => { });
            }
            catch (Exception ex)
            {
                // The connection cannot send: the node is told nothing, as at a close.
                Global.Log(ex);
            }
        });

        reply.Then(_ => registration.Dispose());
        reply.Error(_ => registration.Dispose());
    }

    /// <summary>The call's argument leases end, and its pins with them, on every path that fails it.</summary>
    void FailCall(uint callbackId, AsyncReply reply, CallState state, AsyncException error)
    {
        TakeRequest(callbackId, reply);
        lock (_callsLock)
            if (_calls.TryGetValue(callbackId, out var current) && ReferenceEquals(current, state))
                _calls.Remove(callbackId);

        state.StopDeadline();
        EndCallState(state);
        reply.TriggerError(error);
    }

    void ComposeCall(uint callbackId, AsyncReply reply, CallState state, object[] target, byte[]? keys,
        object?[] values, bool synchronous)
    {
        // Registering the argument leases and sending the request happen under the lock a
        // give-up takes to mark the call ended: a call given up while its loads completed is
        // neither leased nor sent.
        lock (state)
        {
            if (state.Ended)
                return;

            ComposeAndSendCall(callbackId, reply, state, target, keys, values, synchronous);
        }
    }

    void ComposeAndSendCall(uint callbackId, AsyncReply reply, CallState state, object[] target, byte[]? keys,
        object?[] values, bool synchronous)
    {
        byte[] packet;

        try
        {
            if (!synchronous && state.Deadline is int milliseconds)
            {
                // What is left after the loads, never less than there is: the node's clock may
                // run longer than this side's.
                var left = Math.Ceiling(state.DeadlineEndsAt - CallDeadline.Now);
                if (left <= 0)
                    throw CallDeadline.Exceeded(milliseconds);

                state.Deadline = (int)Math.Min(left, milliseconds);
            }

            var prepared = PrepareLeases(values, LeaseOwnership.OfCall(state.Key, state.Options.LeaseProgress), state.Options.Forward,
                state.Options.CountAgainst);

            // What is returned to its owner stays pinned until the call ends; the rest was pinned
            // only while the call waited for its loads.
            List<TensorLease> early;
            lock (state)
            {
                early = state.Pinned;
                state.Pinned = prepared.Returned;
            }

            LeaseTables.PinHandles(prepared.Returned);
            LeaseTables.UnpinHandles(early);

            object arguments;
            if (keys != null)
            {
                var indexed = new Map<byte, object>();
                for (var i = 0; i < keys.Length; i++)
                    indexed[keys[i]] = prepared.Values[i]!;
                arguments = indexed;
            }
            else
            {
                arguments = prepared.Values.Cast<object>().ToArray();
            }

            packet = Leases.ComposeCallPacket((byte)(0x60 | (byte)state.Action), callbackId, target, arguments, new CallComposeOptions
            {
                Warehouse = ParsingWarehouse,
                Connection = this,
                SenderParity = OwnLeaseParity,
                Deadline = state.Deadline,
            });
        }
        catch (Exception ex)
        {
            var error = ex is AsyncException protocol
                ? protocol
                : ex is RemoteParserLimitException
                    ? new AsyncException(ErrorType.Management, (ushort)ExceptionCode.ParserLimitExceeded, ex.Message)
                    : null;

            if (error == null && synchronous)
            {
                // A value this library cannot compose is the calling code's mistake, thrown to it
                // as it always was; the call is forgotten first.
                TakeRequest(callbackId, reply);
                TakeCallState(callbackId);
                state.StopDeadline();
                EndCallState(state);
                throw;
            }

            FailCall(callbackId, reply, state,
                error ?? new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.RuntimeException, ex.Message));
            return;
        }

        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.SentRequests);

        state.Sent = true;
        Send(packet);
    }

    /// <summary>
    /// The caller gives up a call (docs/tensor-arguments.md, "Caller", step 3): it is forgotten,
    /// so a late reply is one to an unknown id, and its argument leases end with <c>LeaseEnded</c>,
    /// so a node still loading them stops and never runs the function.
    /// </summary>
    void GiveUpCall(uint callbackId)
    {
        var state = TakeCallState(callbackId);
        if (state == null)
            return;

        lock (state)
            state.Ended = true;

        state.StopDeadline();
        LeaseTables.EndCallLeases(state.Key, giveUp: true);
        UnpinCall(state);
        DisposeSources(state.Sources);
    }

    /// <summary>The call ended with a reply or a failure: its argument leases end, with no packet.</summary>
    /// <param name="resolved">Whether nothing is left to wait for; a result that is still decoded
    /// counts against the deadline.</param>
    void EndCall(uint callbackId, bool resolved = true)
    {
        var state = TakeCallState(callbackId);
        if (state == null)
            return;

        if (resolved)
            state.StopDeadline();

        EndCallState(state);
    }

    void EndCallState(CallState state)
    {
        lock (state)
            state.Ended = true;

        LeaseTables.EndCallLeases(state.Key);
        UnpinCall(state);
        DisposeSources(state.Sources);
    }

    /// <summary>
    /// Closes the sources a message took and leased nothing of: a source belongs to the first
    /// message that carries it (<see cref="TensorSource"/>, "Lifetime"). One a lease took over is
    /// left to that lease.
    /// </summary>
    static void DisposeSources(IEnumerable<TensorSource> sources)
    {
        foreach (var source in sources)
        {
            try
            {
                source.Dispose();
            }
            catch (Exception ex)
            {
                Global.Log("EpConnection:Leases", LogType.Warning, ex.Message);
            }
        }
    }

    /// <summary>The sources in positions 5 and 6 of a call's arguments, in either form, closed.</summary>
    void DisposeArgumentSources(object arguments)
    {
        var values = arguments is Map<byte, object> map ? map.Values.Cast<object?>()
            : arguments is object[] list ? list.Cast<object?>()
            : new[] { (object?)arguments };

        foreach (var value in values)
            DisposeSources(value);
    }

    /// <summary><see cref="DisposeSources(IEnumerable{TensorSource})"/> for the sources in positions 7 and 8 of a result.</summary>
    void DisposeSources(object? value) => DisposeSources(SourcesIn(value));

    /// <summary>
    /// The sources in positions 5 to 8 of a value: the value, or a field of a record or an element
    /// of a tuple. Each field is read on its own, so a record whose other field throws, which
    /// cannot be composed, still gives up its source.
    /// </summary>
    static List<TensorSource> SourcesIn(object? value)
    {
        var found = new List<TensorSource>();

        void Add(object? member)
        {
            if (member is TensorSource source)
                found.Add(source);
        }

        if (value == null)
            return found;

        if (value is TensorSource direct)
        {
            found.Add(direct);
            return found;
        }

        var type = value.GetType();
        IEnumerable<Func<object?>> members;

        if (value is LeasedComposite composite)
            members = composite.Values.Select(member => (Func<object?>)(() => member));
        else if (value is Record dynamic)
            members = dynamic.Values.ToArray().Select(member => (Func<object?>)(() => member));
        else if (value is IRecord)
            members = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.GetIndexParameters().Length == 0
                    && property.PropertyType.IsAssignableFrom(typeof(TensorSource)))
                .Select(property => (Func<object?>)(() => property.GetValue(value)));
        else if (IsValueTuple(type))
            members = type.GetFields().Select(field => (Func<object?>)(() => field.GetValue(value)));
        else
            return found;

        foreach (var member in members)
        {
            try
            {
                Add(member());
            }
            catch
            {
                // A field that cannot be read holds no source this side can find.
            }
        }

        return found;
    }

    void UnpinCall(CallState state)
    {
        List<TensorLease> pinned;
        lock (state)
        {
            pinned = state.Pinned;
            state.Pinned = new List<TensorLease>();
        }

        LeaseTables.UnpinHandles(pinned);
    }

    static AsyncException LeaseTransferFailed(string message)
        => new AsyncException(ErrorType.Management, (ushort)ExceptionCode.TransferFailed, message);

    static AsyncException AsAsyncException(Exception exception)
    {
        var error = Leases.Unwrap(exception);
        return error as AsyncException
            ?? new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.RuntimeException, error.Message);
    }

    /// <summary>
    /// Loads the handles of other connections in positions 5 to 8 of a message, before it is
    /// composed (docs/tensor-arguments.md, "Sender: head or inline", rule 4): each is then a
    /// tensor like any other. A relay forwards them instead (<paramref name="forward"/>).
    /// </summary>
    /// <returns>The values at once when there is nothing to load; otherwise null, and
    /// <paramref name="loading"/> completes with them, or fails with <c>TransferFailed</c>.</returns>
    /// <exception cref="AsyncException"><c>TransferFailed</c> for a handle of a session that has closed.</exception>
    object?[]? LoadForeignHandles(IReadOnlyList<object?> values, bool forward, out AsyncReply<object?[]>? loading)
    {
        loading = null;
        var positions = values.Select(PositionsOf).ToArray();
        var loads = new List<LeaseSlot>();

        foreach (var position in positions)
            foreach (var slot in position.Slots)
            {
                if (!(slot.Value is TensorLease handle) || forward || LeaseTables.IsSessionHandle(handle))
                    continue;

                if (handle.IsDead)
                    throw LeaseTransferFailed($"Lease {handle.LeaseId} belongs to a session that has closed.");

                loads.Add(slot);
            }

        if (loads.Count == 0)
            return values.ToArray();

        var result = new AsyncReply<object?[]>();
        var remaining = loads.Count;
        var failed = 0;

        foreach (var slot in loads)
        {
            var handle = (TensorLease)slot.Value;
            handle.Load().Then(tensor =>
            {
                if (Volatile.Read(ref failed) == 1)
                    return;

                slot.Replacement = tensor;

                if (Interlocked.Decrement(ref remaining) == 0)
                {
                    object?[] rebuilt;
                    try
                    {
                        rebuilt = positions.Select(position => position.Rebuild()).ToArray();
                    }
                    catch (Exception ex)
                    {
                        result.TriggerError(AsAsyncException(ex));
                        return;
                    }

                    result.Trigger(rebuilt);
                }
            }).Error(error =>
            {
                if (Interlocked.Exchange(ref failed, 1) == 1)
                    return;

                result.TriggerError(LeaseTransferFailed($"Lease {handle.LeaseId} could not be loaded: {error.Message}"));
            });
        }

        loading = result;
        return null;
    }

    sealed class PreparedLeases
    {
        internal PreparedLeases(object?[] values, uint[] registered, List<TensorLease> returned)
        {
            Values = values;
            Registered = registered;
            Returned = returned;
        }

        internal readonly object?[] Values;
        internal readonly uint[] Registered;
        internal readonly List<TensorLease> Returned;
    }

    /// <summary>
    /// Decides, for the values of a message in positions 5 to 8, which tensors are leased
    /// (docs/tensor-arguments.md, "Sender: head or inline"): a handle of this session is returned
    /// to its owner; a relay's handle of another connection becomes a forwarding lease; a tensor
    /// is leased by the rule of <see cref="Leases.ChooseLeases"/>. The leases are registered
    /// here, before the message is queued.
    /// </summary>
    /// <exception cref="AsyncException"><c>TransferFailed</c> for a handle that cannot be composed.</exception>
    /// <exception cref="RemoteParserLimitException">The leases would pass this side's bounds.</exception>
    PreparedLeases PrepareLeases(IReadOnlyList<object?> values, LeaseOwnership ownership, bool forward,
        EpConnection? countAgainst)
    {
        var positions = values.Select(PositionsOf).ToArray();
        var tensors = new List<(LeaseSlot Slot, object Tensor)>();
        var forwarded = new List<LeaseSlot>();
        var returned = new List<TensorLease>();
        var sourced = new List<LeaseSlot>();

        foreach (var position in positions)
            foreach (var slot in position.Slots)
            {
                if (slot.Value is TensorSource source)
                {
                    // A source is always a head, whatever its size: composing a message cannot
                    // wait for a read. One with no element is never leased: it is an empty tensor,
                    // inline, and the source is closed unless a lease of it is live
                    // (docs/file-transfer.md, "Decisions made in the .NET implementation").
                    if (source.Length == 0)
                    {
                        if (source.IsClosed)
                            throw LeaseTransferFailed("The source is closed; it cannot be sent.");

                        slot.Replacement = new Tensor<byte>(Array.Empty<byte>(), 0);
                        source.Dispose();
                    }
                    else
                    {
                        sourced.Add(slot);
                    }

                    continue;
                }

                if (!(slot.Value is TensorLease handle))
                {
                    tensors.Add((slot, slot.Value));
                    continue;
                }

                if (handle.IsDead)
                    throw LeaseTransferFailed($"Lease {handle.LeaseId} belongs to a session that has closed.");

                var session = LeaseTables.IsSessionHandle(handle);

                if (session && !handle.IsReleased && !handle.IsEnded)
                {
                    // A return to owner: the owner's own id, and no element moves.
                    slot.Replacement = new LeaseRef(handle.LeaseId, handle.Head);
                    returned.Add(handle);
                    continue;
                }

                if (forward && !session)
                {
                    forwarded.Add(slot);
                    continue;
                }

                // A handle released or ended here, or one of another connection: its loaded copy,
                // the ragged value for a ragged handle (its record holds the values tensor).
                var copy = handle.Record.Loaded;
                if (copy == null)
                    throw LeaseTransferFailed(
                        $"Lease {handle.LeaseId} is {(handle.IsReleased ? "released" : "ended")} and was not loaded; it cannot be sent.");

                tensors.Add((slot, ConnectionLeases.WholeOf(handle.Head, copy)));
            }

        // A ragged value is sized by its content length; its offsets stay inline when it is
        // leased, and so do those of a forwarded or returned ragged handle, whose LeaseRef
        // carries them: they count in rules 2 and 6 with no elements (docs/tensor-ragged.md, "Leases").
        var limits = Session;
        var plan = Leases.PlanLeases(
            tensors.Select(entry => TensorBytes(entry.Tensor))
                .Concat(forwarded.Select(_ => 0L))
                .Concat(returned.Select(_ => 0L))
                .Concat(sourced.Select(_ => 0L)).ToArray(),
            tensors.Select(entry => OffsetBytes(entry.Tensor))
                .Concat(forwarded.Select(slot => ((TensorLease)slot.Value).Head.Ragged?.ContentLength ?? 0L))
                .Concat(returned.Select(handle => handle.Head.Ragged?.ContentLength ?? 0L))
                .Concat(sourced.Select(_ => 0L)).ToArray(),
            new LeaseChoiceLimits
            {
                MaximumAllocationSize = limits?.RemoteMaximumAllocationSize ?? 0,
                MaximumPacketSize = limits?.RemoteMaximumPacketSize ?? 0,
                InlineTensorLimit = InlineTensorLimit,
            });

        // Sender rule 6: the offsets do not fit, leased or not.
        if (plan.Refused)
            throw new RemoteParserLimitException(
                "The offsets of the ragged values of the message pass the peer's limits, whatever is leased.");

        var leased = plan.Leased;

        var sources = new List<object>();
        var targets = new List<LeaseSlot>();

        for (var i = 0; i < tensors.Count; i++)
        {
            if (leased[i])
            {
                sources.Add(tensors[i].Tensor);
                targets.Add(tensors[i].Slot);
            }
            else
            {
                tensors[i].Slot.Replacement = tensors[i].Tensor;
            }
        }

        foreach (var slot in forwarded)
        {
            sources.Add(slot.Value);
            targets.Add(slot);
        }

        foreach (var slot in sourced)
        {
            sources.Add(slot.Value);
            targets.Add(slot);
        }

        var ids = sources.Count > 0
            ? LeaseTables.RegisterOwnedLeases(sources, ownership, countAgainst)
            : Array.Empty<uint>();

        for (var i = 0; i < targets.Count; i++)
            targets[i].Replacement = new LeaseRef(ids[i],
                sources[i] is TensorLease handle ? handle.Head : HeadOf(sources[i]));

        object?[] rebuilt;
        try
        {
            rebuilt = positions.Select(position => position.Rebuild()).ToArray();
        }
        catch
        {
            if (ids.Length > 0)
                LeaseTables.EndOwnedLeases(ids);
            throw;
        }

        return new PreparedLeases(rebuilt, ids, returned);
    }

    // ------------------------------------------------------------------------------------
    // Positions 5 to 8
    // ------------------------------------------------------------------------------------

    /// <summary>A tensor or a handle where a head may be, and what is composed in its place.</summary>
    sealed class LeaseSlot
    {
        internal LeaseSlot(object value)
        {
            // A handle that holds no lease is the tensor it wraps, wherever it is sent.
            // A local handle over a source of this side is that source.
            if (value is TensorLease { IsLocal: true } local)
                value = local.Record.Source ?? ConnectionLeases.WholeOf(local.Head, local.Record.Loaded!);

            Value = value;
            Replacement = value;
        }

        /// <summary>What the code gave: a <see cref="Tensor"/>, a <see cref="RaggedTensor"/>, a rectangular array, a <see cref="TensorSource"/> or a <see cref="TensorLease"/>.</summary>
        internal readonly object Value;

        /// <summary>What stands there when the value is rebuilt: the value itself until it is decided.</summary>
        internal object? Replacement;
    }

    /// <summary>The slots of one value, and the value with their replacements in place.</summary>
    sealed class LeasePositions
    {
        readonly Func<object?> rebuild;

        internal LeasePositions(LeaseSlot[] slots, Func<object?> rebuild)
        {
            Slots = slots;
            this.rebuild = rebuild;
        }

        internal readonly LeaseSlot[] Slots;

        /// <summary>The value with every slot's replacement in place; a record or tuple is copied, never changed.</summary>
        internal object? Rebuild() => rebuild();

        internal static LeasePositions None(object? value) => new LeasePositions(Array.Empty<LeaseSlot>(), () => value);
    }

    static bool IsLeasable(object? value)
        => value is Tensor || value is TensorLease || value is RaggedTensor || value is TensorSource
           || (value != null && !(value is Tensor) && Tensor.IsRectangularArrayType(value.GetType()));

    static bool IsValueTuple(Type type)
        => type.IsValueType && type.IsGenericType
           && (type.FullName ?? "").StartsWith("System.ValueTuple`", StringComparison.Ordinal);

    /// <summary>
    /// The slots of a value in position 5 or 7: the value when it is a tensor or a handle, the
    /// elements of a tuple and the fields of a record that are. Nothing deeper.
    /// </summary>
    LeasePositions PositionsOf(object? value)
    {
        if (value == null)
            return LeasePositions.None(value);

        if (IsLeasable(value))
        {
            var slot = new LeaseSlot(value);
            return new LeasePositions(new[] { slot }, () => slot.Replacement);
        }

        if (value is LeasedComposite composite)
        {
            var members = composite.Values.ToArray();
            return MemberPositions(value, members, replaced => composite.With(replaced));
        }

        if (value is IRecord record)
        {
            TypeDef? typeDef;
            try
            {
                typeDef = record is Record dynamic
                    ? dynamic.TypeDef
                    : (Tru.FromType(value.GetType(), ParsingWarehouse) as TruTypeDef)?.TypeDef;
            }
            catch
            {
                return LeasePositions.None(value);
            }

            if (typeDef == null)
                return LeasePositions.None(value);

            object?[] fields;
            try
            {
                // A built-in record that holds its fields as a peer sent them keeps them when a
                // field of it is leased, as the composer keeps them when none is.
                fields = (record as QuantizedTensor)?.WireFields?.ToArray()
                    ?? typeDef.Properties
                    .Select(property => record is Record dynamicRecord
                        ? dynamicRecord[property.Name]
                        : property.PropertyInfo?.GetValue(record, null))
                    .ToArray();
            }
            catch
            {
                return LeasePositions.None(value);
            }

            return MemberPositions(value, fields, replaced => new LeasedRecord(typeDef, replaced));
        }

        var type = value.GetType();

        if (IsValueTuple(type))
        {
            var tupleFields = type.GetFields();

            if (tupleFields.Length < 2 || tupleFields.Length > 7)
                return LeasePositions.None(value);

            var elements = tupleFields.Select(field => field.GetValue(value)).ToArray();

            if (!elements.Any(IsLeasable))
                return LeasePositions.None(value);

            Tru[] types;
            try
            {
                types = tupleFields.Select(field => Tru.FromType(field.FieldType, ParsingWarehouse)).ToArray();
            }
            catch
            {
                return LeasePositions.None(value);
            }

            return MemberPositions(value, elements, replaced => new LeasedTuple(types, replaced));
        }

        return LeasePositions.None(value);
    }

    /// <summary>
    /// The slots among the members of a record or a tuple. Rebuilt, it is a
    /// <see cref="LeasedComposite"/> when a member changed, with a lease among them or not; the
    /// record or tuple itself when none did.
    /// </summary>
    static LeasePositions MemberPositions(object value, object?[] members, Func<object?[], LeasedComposite> make)
    {
        var slots = members.Select(member => IsLeasable(member) ? new LeaseSlot(member!) : null).ToArray();
        var present = slots.Where(slot => slot != null).Cast<LeaseSlot>().ToArray();

        if (present.Length == 0)
            return LeasePositions.None(value);

        return new LeasePositions(present, () =>
        {
            var replaced = new object?[members.Length];
            var changed = false;

            for (var i = 0; i < members.Length; i++)
            {
                replaced[i] = slots[i] != null ? slots[i]!.Replacement : members[i];
                changed |= !ReferenceEquals(replaced[i], members[i]);
            }

            if (!changed)
                return value;

            // Never the record itself with the members put back into it: a property declared as a
            // source or a handle cannot hold the tensor that is sent for it, an empty source's
            // among them. What is sent needs the members and their type, which this has.
            return make(replaced);
        });
    }

    /// <summary>
    /// Puts what <paramref name="replace"/> gives in place of each <see cref="LeaseRef"/> a reader
    /// left in a value of position 5 or 7: the value itself, or a field or element of the
    /// <see cref="LeasedComposite"/> it read. A composite is materialized into the record or tuple
    /// it stands for, unless <paramref name="keepRecord"/> keeps a record whose fields are handles.
    /// </summary>
    static object? ReplaceLeaseRefs(object? value, Func<LeaseRef, object?> replace, bool keepRecord = false)
    {
        if (value is LeaseRef lease)
            return replace(lease);

        if (value is LeasedComposite composite)
        {
            if (keepRecord && composite is LeasedRecord)
                return composite.With(composite.Values.Select(member => member is LeaseRef reference ? replace(reference) : member).ToArray());

            return composite.Materialize(replace);
        }

        return value;
    }

    // ------------------------------------------------------------------------------------
    // Caller: the Leased reply
    // ------------------------------------------------------------------------------------

    CallReadOptions PeerReadOptions()
        => new CallReadOptions { SenderParity = PeerLeaseParity, Connection = this };

    /// <summary>
    /// A <c>Leased</c> reply (docs/tensor-arguments.md, "Reply: Leased", "Caller", steps 3 to 5):
    /// it ends a call of a function that does not stream. A reply to a call this side no longer
    /// tracks (it gave up) is still read for its <c>Leases</c>, which are released.
    /// </summary>
    void EpReplyLeased(uint callbackId, PlainTdu? tdu)
    {
        var req = _requests[callbackId];

        if (req == null)
        {
            _ = ReleaseLeasedReply(tdu);
            return;
        }

        CallState? state;
        lock (_callsLock)
            _calls.TryGetValue(callbackId, out state);

        if (state == null || req is AsyncStreamReply || !Leases.IsLeasedAnswerable(state.Action))
        {
            if (TakeRequest(callbackId, req))
            {
                EndCall(callbackId);
                req.TriggerError(new AsyncException(ErrorType.Management, (ushort)ExceptionCode.ParseError,
                    "A Leased reply answers a call of a function that does not stream."));
            }

            _ = ReleaseLeasedReply(tdu);
            return;
        }

        if (!TakeRequest(callbackId, req))
        {
            _ = ReleaseLeasedReply(tdu);
            return;
        }

        TakeCallState(callbackId);
        _ = ReceiveLeased(callbackId, req, state, tdu);
    }

    /// <summary>Releases the leases a <c>Leased</c> reply names, when nothing waits for its value.</summary>
    async Task ReleaseLeasedReply(PlainTdu? tdu)
    {
        if (tdu == null)
            return;

        var session = LeaseTables.SessionToken;
        LeasedReplyRead read;

        try
        {
            var plain = tdu.Value;
            read = await Leases.ReadLeasedReply(plain.Data, plain.TduOffset, plain.Ends, PeerReadOptions());
        }
        catch
        {
            return; // nothing this side can name; the node's idle timeout ends them
        }

        // The leases ended with their session; the ids may be another session's now.
        if (!LeaseTables.IsSession(session))
            return;

        try
        {
            LeaseTables.ReleaseIds(read.Leases.Select(reference => reference.LeaseId));
        }
        catch (Exception ex)
        {
            Global.Log(ex);
        }
    }

    async Task ReceiveLeased(uint callbackId, AsyncReply req, CallState state, PlainTdu? tdu)
    {
        try
        {
            await ReceiveLeasedCore(callbackId, req, state, tdu);
        }
        catch (Exception ex)
        {
            EndCallState(state);
            req.TriggerError(AsAsyncException(ex));
        }
    }

    async Task ReceiveLeasedCore(uint callbackId, AsyncReply req, CallState state, PlainTdu? tdu)
    {
        var session = LeaseTables.SessionToken;
        LeasedReplyRead read;

        try
        {
            if (tdu == null)
                throw new CallValueException(LeaseErrors.CallItems(0, 2));

            var plain = tdu.Value;
            read = await Leases.ReadLeasedReply(plain.Data, plain.TduOffset, plain.Ends, PeerReadOptions());
        }
        catch (Exception ex)
        {
            EndCallState(state);
            req.TriggerError(DecodeFailure(ex));
            return;
        }

        // The connection closed while the reply was read: its ids name nothing of this session,
        // and the call fails as the calls still pending at the close did.
        if (!LeaseTables.IsSession(session))
        {
            EndCallState(state);
            req.TriggerError(new AsyncException(ErrorType.Management, (ushort)ExceptionCode.HostNotReachable,
                "Connection closed."));
            return;
        }

        // Returns to owner first, while the call's argument leases are live: a reply may return
        // an argument lease of the call it answers (docs/tensor-arguments.md, "Lease ids").
        var values = new Dictionary<LeaseRef, object?>();
        var held = new List<(LeaseRef Ref, TensorLease Handle)>();
        AsyncException? failure = null;

        foreach (var reference in read.Leases)
        {
            try
            {
                if (reference.Returned)
                {
                    var source = LeaseTables.ResolveReturned(reference.LeaseId)
                        ?? throw LeaseTransferFailed(LeaseErrors.LeaseNotFound(reference.LeaseId));
                    values[reference] = source;
                }
                else
                {
                    var handle = LeaseTables.CreateHandle(reference, LeaseKind.Result);
                    held.Add((reference, handle));
                    values[reference] = handle;
                }
            }
            catch (Exception ex)
            {
                failure = AsAsyncException(ex);
                break;
            }
        }

        EndCallState(state);

        var handles = held.Select(entry => entry.Handle).ToArray();

        if (failure != null || req.Ready || req.Failed)
        {
            // The ids of the peer that no handle was made for are released with the handles.
            var named = new HashSet<uint>(handles.Select(handle => handle.LeaseId));
            LeaseTables.ReleaseHandles(handles);
            LeaseTables.ReleaseIds(read.Leases
                .Where(reference => !reference.Returned && !named.Contains(reference.LeaseId))
                .Select(reference => reference.LeaseId));

            if (failure != null)
                req.TriggerError(failure);

            return;
        }

        // A QuantizedTensor result is checked by its own rules from its heads' descriptors,
        // before anything is read; one that fails releases the result's leases. A relay passes it
        // on unchecked (docs/tensor-quantized.md, "Heads and leases").
        var quantizedRefusal = state.Options.Forward ? null
            : QuantizedTensor.RefusalOfReceived(read.Value, read.WellKnown, ParsingWarehouse);

        if (state.Options.Leased)
        {
            if (quantizedRefusal != null)
            {
                LeaseTables.ReleaseHandles(handles);
                req.TriggerError(quantizedRefusal);
                return;
            }

            // A caller that gave up meanwhile takes no handle.
            req.Error(_ => LeaseTables.ReleaseHandles(handles));
            var handed = ReplaceLeaseRefs(read.Value, reference => values[reference], keepRecord: true);
            AfterChunks(callbackId, () => req.Trigger(handed));
            return;
        }

        // Before any read: the declared return type, and what a tensor here holds.
        foreach (var (reference, _) in held)
        {
            var refused = RefuseResultHead(state, reference.Member, reference.Head);
            if (refused != null)
            {
                LeaseTables.ReleaseHandles(handles);
                req.TriggerError(refused);
                return;
            }
        }

        // A forwarding lease of this side returned to it is loaded through the connection it
        // forwards: checked as a head and counted against MaximumResultLoad like the others.
        var forwarded = new List<(LeaseRef Ref, TensorLease Source)>();
        foreach (var reference in read.Leases)
            if (reference.Returned && values[reference] is TensorLease source)
                forwarded.Add((reference, source));

        foreach (var (reference, source) in forwarded)
        {
            var refused = RefuseResultHead(state, reference.Member, source.Head);
            if (refused != null)
            {
                LeaseTables.ReleaseHandles(handles);
                req.TriggerError(refused);
                return;
            }
        }

        // Then the record's own rules, as the node runs its step 3 before its step 4; then
        // MaximumResultLoad, in the load below.
        if (quantizedRefusal != null)
        {
            LeaseTables.ReleaseHandles(handles);
            req.TriggerError(quantizedRefusal);
            return;
        }

        var forwardedBytes = forwarded.Sum(entry => entry.Source.Head.ByteLength);

        // A caller that gives up while the result loads releases what is left of it.
        req.Error(_ => LeaseTables.ReleaseHandles(handles));

        try
        {
            var tensors = await LeaseTables.LoadResult(handles, forwardedBytes);

            for (var i = 0; i < held.Count; i++)
                values[held[i].Ref] = tensors[i];

            // Read for this result, and not kept in the handle.
            foreach (var (reference, source) in forwarded)
                values[reference] = ConnectionLeases.WholeOf(source.Head,
                    await source.GetRegion(new int[source.Head.ShapeArray.Length], source.Head.ShapeArray));
        }
        catch (Exception ex)
        {
            req.TriggerError(AsAsyncException(ex));
            return;
        }
        finally
        {
            // A local handle over a source of this side, read and done with.
            foreach (var (_, source) in forwarded)
                if (source.IsLocal)
                    source.Release();
        }

        object? result;
        try
        {
            result = ReplaceLeaseRefs(read.Value, reference => values[reference]);
        }
        catch (Exception ex)
        {
            req.TriggerError(AsAsyncException(ex));
            return;
        }

        AfterChunks(callbackId, () => req.Trigger(result));
    }

    /// <summary>
    /// Why a head of a result cannot be loaded here (docs/tensor-arguments.md, "Caller", step 4):
    /// the declared return type refuses it, or it has more elements than a tensor holds; null
    /// when it can.
    /// </summary>
    static AsyncException? RefuseResultHead(CallState state, int? member, TensorHead head)
    {
        var function = state.Options.FunctionName ?? "the function";
        var place = PlaceOfHead($"Return value of `{function}`", state.Options.ReturnType, member);
        var mismatch = DescribeHeadMismatch(place, DeclaredAt(state.Options.ReturnType, member), head);

        if (mismatch != null)
            return new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.RuntimeException, mismatch);

        if (head.Length > int.MaxValue)
            return new AsyncException(ErrorType.Management, (ushort)ExceptionCode.ParserLimitExceeded,
                $"{place}: {head} has more elements than a tensor holds here.");

        return null;
    }

    // ------------------------------------------------------------------------------------
    // Node
    // ------------------------------------------------------------------------------------

    /// <summary>Whether a parameter is declared as a lease: it gets the handle, and nothing is read for it.</summary>
    static bool IsLeaseParameter(ArgumentDef? parameter)
        => parameter?.ParameterInfo != null
           && typeof(TensorLease).IsAssignableFrom(parameter.ParameterInfo.ParameterType);

    /// <summary>
    /// Converts an argument to the type of its parameter. A parameter declared as a lease that
    /// receives a tensor, sent inline or a return to owner of this side's own, gets a handle that
    /// holds no lease over it (<see cref="TensorLease.IsLocal"/>), as esiur-ts binds the tensor.
    /// </summary>
    object? BindArgument(object? value, Type type, Tru? declared = null)
    {
        // Rule 2r on the receiver: a list given for a ragged tensor becomes the ragged value of
        // the declaration (docs/tensor-ragged.md, "Casting").
        if (declared is TruRagged)
            value = TensorCaster.ConformToDeclared(declared, value);

        // A ragged value, sent inline or returned to its owner, for a lease parameter.
        if (value is RaggedTensor ragged && typeof(TensorLease).IsAssignableFrom(type))
            return TensorLease.Local(ragged, LeaseTables);

        if (value is Tensor tensor && typeof(TensorLease).IsAssignableFrom(type))
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(TensorLease<>))
                tensor = (Tensor)RuntimeCaster.Cast(tensor, typeof(Tensor<>).MakeGenericType(type.GetGenericArguments()[0]))!;

            return TensorLease.Local(tensor, LeaseTables);
        }

        return RuntimeCaster.Cast(value, type);
    }

    static Tru? DeclaredArgument(FunctionDef? ft, int index)
        => ft?.Arguments != null && index >= 0 && index < ft.Arguments.Length ? ft.Arguments[index].Type : null;

    static long MaximumBytesOf(ArgumentDef? parameter)
        => parameter?.ParameterInfo?.GetCustomAttribute<MaximumBytesAttribute>(true)?.Bytes ?? 0;

    static ArgumentDef? ParameterAt(FunctionDef ft, int? argument)
    {
        var parameters = ft.Arguments;
        return parameters != null && argument is int index && index >= 0 && index < parameters.Length
            ? parameters[index]
            : null;
    }

    /// <summary>
    /// Binds the arguments of a call this node serves, once its managers passed, and runs
    /// <paramref name="then"/> with them (docs/tensor-arguments.md, "Node", steps 2 to 6). A
    /// failure is answered here, and <paramref name="then"/> does not run.
    /// </summary>
    async void ServeCall(uint callback, FunctionDef ft, CallRequestRead read, bool relay, object session,
        ServedDeadline deadline, Action<object, ServedCall> then)
    {
        BoundCall? bound;

        try
        {
            bound = await BindCall(callback, ft, read, relay, session, deadline);
        }
        catch (Exception ex)
        {
            Global.Log(ex);
            return;
        }

        if (bound == null)
        {
            deadline.TryEnd();
            return;
        }

        try
        {
            then(bound.Arguments, bound.Call);
        }
        catch (Exception ex)
        {
            bound.Call.End();
            Global.Log(ex);
        }
    }

    /// <summary>
    /// Binds the arguments of a call this node serves (docs/tensor-arguments.md, "Node", steps 2
    /// to 6): returns to owner are resolved; every head is checked against its declaration, the
    /// parameter's declared maximum and what a tensor here holds, before any read; the heads to
    /// load are admitted against <c>MaximumArgumentLoad</c> and loaded. A parameter declared as a
    /// lease, and every argument at a relay, gets the handle; every other one the loaded tensor.
    /// <para>
    /// Nothing is resolved, held or answered once <paramref name="session"/>, the one the call
    /// arrived on, has ended: its ids may name other leases in the next session, and its callback
    /// id is not one of that session's; nor once <paramref name="deadline"/> has passed, which
    /// answers the call and stops its loads.
    /// </para>
    /// </summary>
    async Task<BoundCall?> BindCall(uint callback, FunctionDef ft, CallRequestRead read, bool relay, object session,
        ServedDeadline deadline)
    {
        BoundCall? Answer(ErrorType type, ushort code, string message)
        {
            // A call whose connection closed while it loaded is not answered, nor is one again
            // whose deadline passed.
            if (LeaseTables.IsSession(session) && deadline.TryEnd())
            {
                try
                {
                    SendError(type, callback, code, message);
                }
                catch
                {
                    // The connection is gone, and the request with it.
                }
            }

            return null;
        }

        // A call whose session ended while its managers ran is dropped, unanswered, and one whose
        // deadline passed is answered by that.
        if (!LeaseTables.IsSession(session) || deadline.Check())
            return null;

        // A QuantizedTensor argument is checked by its own rules (docs/tensor-quantized.md,
        // "Validation"). A relay forwards it unchecked; the node that binds it checks it.
        // With the parser's note, one anywhere inside an argument is checked too.
        AsyncException? QuantizedRefusal() => relay ? null
            : read.WellKnown ? QuantizedTensor.RefusalOfReceived(read.Arguments, true, ParsingWarehouse)
            : EpConnection.QuantizedArgumentsRefusal(read.Arguments);

        if (read.Leases.Length == 0)
        {
            var refused = QuantizedRefusal();
            if (refused != null)
                return Answer(refused.Type, (ushort)refused.Code, refused.Message);

            return new BoundCall(read.Arguments, new ServedCall(relay, session, deadline, null));
        }

        // Returns to owner: this side's own leases, used as they are; they are not idle while the call runs.
        var bound = new Dictionary<LeaseRef, object?>();
        var returned = new List<uint>();

        // A source of this side returned to it is read through a local handle, which keeps the
        // source open until the call ends.
        var localSources = new List<TensorLease>();

        foreach (var reference in read.Leases)
        {
            if (!reference.Returned)
                continue;

            var source = LeaseTables.ResolveReturned(reference.LeaseId);
            if (source == null)
            {
                foreach (var local in localSources)
                    local.Release();

                return Answer(ErrorType.Management, (ushort)ExceptionCode.TransferFailed,
                    LeaseErrors.LeaseNotFound(reference.LeaseId));
            }

            if (source is TensorLease { Record.Source: not null } sourceHandle)
                localSources.Add(sourceHandle);

            bound[reference] = source;
            returned.Add(reference.LeaseId);
        }

        var endNamed = LeaseTables.NameInCall(returned);

        void releaseNamed()
        {
            endNamed();
            foreach (var local in localSources)
                local.Release();
        }

        // Every head, before any read.
        bool AsHandle(LeaseRef reference)
            => relay || (reference.Member == null && IsLeaseParameter(ParameterAt(ft, reference.Argument)));

        // A forwarding lease of this side returned to it, where a tensor is wanted, is loaded
        // through the connection it forwards: a load like any other, checked and admitted with them.
        var forwardedLoads = new List<(LeaseRef Ref, TensorLease Source)>();
        foreach (var reference in read.Leases)
            if (reference.Returned && bound[reference] is TensorLease source && !AsHandle(reference))
                forwardedLoads.Add((reference, source));

        foreach (var reference in read.Leases)
        {
            if (reference.Returned)
                continue;

            var refused = CheckArgumentHead(ft, reference, reference.Head, AsHandle(reference));
            if (refused != null)
            {
                releaseNamed();
                return Answer(refused.Type, (ushort)refused.Code, refused.Message);
            }
        }

        foreach (var (reference, source) in forwardedLoads)
        {
            // Its own head, which this side knows, not the one the message carried.
            var refused = CheckArgumentHead(ft, reference, source.Head, false);
            if (refused != null)
            {
                releaseNamed();
                return Answer(refused.Type, (ushort)refused.Code, refused.Message);
            }
        }

        // Then a QuantizedTensor's own rules, a field that is a head checked by its descriptor,
        // so a record that fails loads nothing (docs/tensor-quantized.md, "Heads and leases").
        var quantizedRefusal = QuantizedRefusal();
        if (quantizedRefusal != null)
        {
            releaseNamed();
            return Answer(quantizedRefusal.Type, (ushort)quantizedRefusal.Code, quantizedRefusal.Message);
        }

        var held = new List<(LeaseRef Ref, TensorLease Handle)>();
        LeaseAdmission? admission = null;

        var call = new ServedCall(relay, session, deadline, () =>
        {
            LeaseTables.EndHandles(held.Select(entry => entry.Handle).ToArray());
            admission?.Release();
            releaseNamed();
        });

        try
        {
            foreach (var reference in read.Leases)
                if (!reference.Returned)
                    held.Add((reference, LeaseTables.CreateHandle(reference, LeaseKind.Argument)));
        }
        catch (Exception ex)
        {
            call.End();
            return Answer(ErrorType.Management, (ushort)ExceptionCode.TransferFailed, Leases.Unwrap(ex).Message);
        }

        foreach (var (reference, handle) in held)
            bound[reference] = handle;

        // At the deadline the loads fail, and what a running function reads from its handles, then
        // and after.
        if (held.Count > 0)
            deadline.WhenPassed(() => LeaseTables.StopReads(held.Select(entry => entry.Handle).ToArray()));

        // Admission and loads; a handle parameter allocates only what it reads.
        var loads = held.Where(entry => !AsHandle(entry.Ref)).ToArray();
        var forwardedBytes = forwardedLoads.Sum(entry => entry.Source.Head.ByteLength);

        if (loads.Length > 0 || forwardedLoads.Count > 0)
        {
            try
            {
                var loaded = await LeaseTables.LoadArguments(loads.Select(entry => entry.Handle).ToArray(), forwardedBytes, deadline);
                admission = loaded.Admission;

                // The call may have ended while it loaded: what it admitted is released with it.
                if (call.IsEnded)
                    admission.Release();

                for (var i = 0; i < loads.Length; i++)
                    bound[loads[i].Ref] = loaded.Tensors[i];
            }
            catch (Exception ex)
            {
                call.End();
                var failure = AsAsyncException(ex);
                return Answer(failure.Type, (ushort)failure.Code, failure.Message);
            }
        }

        // A forwarding lease of this side returned to it, where a tensor is wanted: its tensor,
        // read for this call and not kept in the handle.
        foreach (var (reference, source) in forwardedLoads)
        {
            if (call.IsEnded || !LeaseTables.IsSession(session) || deadline.Check())
                break;

            try
            {
                bound[reference] = ConnectionLeases.WholeOf(source.Head,
                    await source.Record.Owner.ReadRegion(source.Record, source,
                        new int[source.Head.ShapeArray.Length], source.Head.ShapeArray, deadline));
            }
            catch (Exception ex)
            {
                call.End();
                return Answer(ErrorType.Management, (ushort)ExceptionCode.TransferFailed, AsAsyncException(ex).Message);
            }
        }

        if (call.IsEnded || !LeaseTables.IsSession(session) || deadline.Check())
        {
            call.End();
            return null;
        }

        var leasedArguments = new HashSet<int>(read.Leases.Where(reference => reference.Argument.HasValue)
            .Select(reference => reference.Argument!.Value));

        object? Bind(int argument, object? value)
            => leasedArguments.Contains(argument)
                ? ReplaceLeaseRefs(value, reference => bound[reference], keepRecord: relay)
                : value;

        object arguments;
        try
        {
            if (read.Arguments is Map<byte, object> indexed)
            {
                var map = new Map<byte, object>();
                foreach (var entry in indexed)
                    map[entry.Key] = Bind(entry.Key, entry.Value)!;
                arguments = map;
            }
            else
            {
                var list = (object?[])read.Arguments;
                arguments = list.Select((value, i) => Bind(i, value)).ToArray()!;
            }
        }
        catch (Exception ex)
        {
            call.End();
            return Answer(ErrorType.Exception, (ushort)ExceptionCode.RuntimeException,
                $"Cannot bind the arguments of `{ft.Name}`: {Leases.Unwrap(ex).Message}");
        }

        return new BoundCall(arguments, call);
    }

    /// <summary>
    /// The checks of a leased argument before any read (docs/tensor-arguments.md, "Node", step 3):
    /// the declared type (Execution <c>RuntimeException</c>), and, as sizes, the parameter's
    /// declared maximum and what a tensor of this library holds (Management
    /// <c>ParserLimitExceeded</c>).
    /// </summary>
    static AsyncException? CheckArgumentHead(FunctionDef ft, LeaseRef reference, TensorHead head, bool asHandle)
    {
        var parameter = ParameterAt(ft, reference.Argument);
        var member = reference.Member;
        var start = parameter != null
            ? $"Argument `{parameter.Name}` of `{ft.Name}`"
            : $"Argument {(reference.Argument?.ToString() ?? "?")} of `{ft.Name}`";
        var place = PlaceOfHead(start, parameter?.Type, member);
        var mismatch = DescribeHeadMismatch(place, DeclaredAt(parameter?.Type, member), head);

        if (mismatch != null)
            return new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.RuntimeException, mismatch);

        var maximum = member == null ? MaximumBytesOf(parameter) : 0;

        if (maximum > 0 && head.ByteLength > maximum)
            return new AsyncException(ErrorType.Management, (ushort)ExceptionCode.ParserLimitExceeded,
                $"{place} is declared at most {maximum} bytes and cannot hold {head} ({head.ByteLength} bytes).");

        if (!asHandle && head.Length > int.MaxValue)
            return new AsyncException(ErrorType.Management, (ushort)ExceptionCode.ParserLimitExceeded,
                $"{place}: {head} has more elements than a tensor holds here.");

        return null;
    }

    /// <summary>
    /// Whether a call can still be answered: its connection is open and in the session the call
    /// arrived on. A reply to it in another session would carry an old callback id, and its result
    /// leases would outlive their holder. A call whose deadline has passed is answered by that,
    /// here if its timer is late (docs/call-deadline.md, "Node", step 4).
    /// </summary>
    bool Answers(ServedCall call)
        => !call.Deadline.Check() && (call.Session == null ? IsConnected : LeaseTables.IsSession(call.Session));

    /// <summary>
    /// Whether a call can still be answered, and is by whoever asks: its deadline does not any
    /// more.
    /// </summary>
    bool Claims(ServedCall call) => Answers(call) && call.Deadline.TryEnd();

    /// <summary>Answers a call with an error, unless its deadline answered it.</summary>
    void SendCallError(ServedDeadline? deadline, ErrorType type, uint callback, ushort code, string message = "")
    {
        if (deadline == null || deadline.TryEnd())
            SendError(type, callback, code, message);
    }

    /// <summary>Handles of another connection that a relay would have forwarded: released when they are not.</summary>
    void ReleaseForwarded(object? value, ServedCall call)
    {
        if (!call.Relay)
            return;

        try
        {
            foreach (var slot in PositionsOf(value).Slots)
                if (slot.Value is TensorLease handle && !LeaseTables.IsSessionHandle(handle))
                    handle.Release();
        }
        catch (Exception ex)
        {
            Global.Log(ex);
        }
    }

    /// <summary>
    /// Answers a call with its result (docs/tensor-arguments.md, "Node", step 7): the head rule
    /// decides which tensors in positions 7 and 8 are leased; with a lease the reply is
    /// <c>Leased</c>, the leases registered before it is queued, and <c>Completed</c> otherwise. A
    /// result lease past this side's bounds is not created, and the answer is Execution
    /// <c>ParserLimitExceeded</c>. The call ends after the reply. A call whose session ended, or
    /// that its deadline or a refused chunk answered, is not answered here, and nothing of its
    /// result is leased.
    /// </summary>
    void SendCallResult(FunctionDef ft, uint callback, object? result, ServedCall call)
    {
        if (!Answers(call) || !call.TryAnswer())
        {
            ReleaseForwarded(result, call);
            DisposeSources(result);
            call.End();
            return;
        }

        var mismatch = TruTensor.DescribeMismatch(ft.ReturnType, result);

        if (mismatch != null)
        {
            ReleaseForwarded(result, call);
            DisposeSources(result);
            SendCallError(call.Deadline, ErrorType.Exception, callback, (ushort)ExceptionCode.RuntimeException,
                $"Return value of `{ft.Name}` {mismatch}");
            call.End();
            return;
        }

        // A QuantizedTensor result that breaks a rule of its own is answered as a refused one
        // is; a relay passes the upstream result on unchecked (docs/tensor-quantized.md,
        // "Validation").
        var refused = call.Relay ? null : QuantizedTensor.RefusalOf(result);
        if (refused != null)
        {
            DisposeSources(result);
            SendCallError(call.Deadline, refused.Type, callback, (ushort)refused.Code, refused.Message);
            call.End();
            return;
        }

        object?[]? ready;
        AsyncReply<object?[]>? loading;

        try
        {
            ready = LoadForeignHandles(new[] { result }, call.Relay, out loading);
        }
        catch (AsyncException error)
        {
            DisposeSources(result);
            SendCallError(call.Deadline, error.Type, callback, (ushort)error.Code, error.Message);
            call.End();
            return;
        }

        // The call ends whatever the answer does: its admission, its argument handles and the
        // leases it named are freed even when composing the result throws.
        if (ready != null)
        {
            try
            {
                SendResult(callback, ready[0], call);
            }
            finally
            {
                call.End();
            }

            return;
        }

        loading!.Then(loaded =>
        {
            try
            {
                SendResult(callback, ((object?[])loaded)[0], call);
            }
            finally
            {
                call.End();
            }
        }).Error(error =>
        {
            DisposeSources(result);
            if (Claims(call))
                SendError(error.Type, callback, (ushort)error.Code, error.Message);
            call.End();
        });
    }

    void SendResult(uint callback, object? value, ServedCall call)
    {
        // A source that no lease took over is closed, however the answer went.
        try
        {
            SendResultCore(callback, value, call);
        }
        finally
        {
            DisposeSources(value);
        }
    }

    void SendResultCore(uint callback, object? value, ServedCall call)
    {
        // Everything below answers the call.
        if (!Claims(call))
        {
            ReleaseForwarded(value, call);
            return;
        }

        void Refuse(Exception exception)
        {
            var error = Leases.Unwrap(exception);

            // A getter the composer called through reflection: its own exception is the answer.
            while (error is TargetInvocationException { InnerException: { } inner })
                error = Leases.Unwrap(inner);

            if (error is AsyncException protocol)
                SendError(protocol.Type, callback, (ushort)protocol.Code, protocol.Message);
            else
                SendError(ErrorType.Exception, callback,
                    (ushort)(error is RemoteParserLimitException
                        ? ExceptionCode.ParserLimitExceeded
                        : ExceptionCode.RuntimeException),
                    error.Message);
        }

        PreparedLeases prepared;
        try
        {
            prepared = PrepareLeases(new[] { value }, LeaseOwnership.Result, call.Relay, null);
        }
        catch (Exception ex)
        {
            ReleaseForwarded(value, call);
            Refuse(ex);
            return;
        }

        if (prepared.Registered.Length == 0 && prepared.Returned.Count == 0)
        {
            // A result that cannot be composed is answered, as one with leases is. Not from the
            // catch: the stack a deeply nested result has used is given back when that ends.
            Exception? failure = null;

            try
            {
                SendReply(EpPacketReply.Completed, callback, prepared.Values[0]!);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            if (failure != null)
                Refuse(failure);

            return;
        }

        byte[] packet;
        try
        {
            packet = Leases.ComposeLeasedPacket((byte)(0xA0 | (byte)EpPacketReply.Leased), callback, prepared.Values[0]!, new CallComposeOptions
            {
                Warehouse = ParsingWarehouse,
                Connection = this,
                SenderParity = OwnLeaseParity,
            });
        }
        catch (Exception ex)
        {
            // Ending a forwarding lease releases the handle it reads.
            LeaseTables.EndOwnedLeases(prepared.Registered);
            Refuse(ex);
            return;
        }

        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.SentReplies);

        try
        {
            Send(packet);
        }
        catch (Exception ex)
        {
            Global.Log(ex);
            LeaseTables.EndOwnedLeases(prepared.Registered);
            return;
        }

        // A socket that closed does not throw: a reply it dropped leaves nobody to release.
        if (!Answers(call))
            LeaseTables.EndOwnedLeases(prepared.Registered);
    }

    /// <summary>
    /// Answers an upstream failure of a call a relay forwarded: the error is passed on as it is
    /// (docs/tensor-arguments.md, "Relay", errors), or nothing when the call can no longer be
    /// answered.
    /// </summary>
    void SendCallFailure(uint callback, Exception exception, ServedCall call)
    {
        if (!Claims(call) || !call.TryAnswer())
        {
            call.End();
            return;
        }

        var error = Leases.Unwrap(exception);

        if (call.Relay && error is AsyncException upstream)
        {
            SendError(upstream.Type, callback, (ushort)upstream.Code, upstream.Message);
        }
        else
        {
            // An error the function raised keeps its code (docs/serving.md, "Decisions", 2).
            var (code, message, _) = SummarizeFunctionError(exception);
            SendError(ErrorType.Exception, callback, code, message);
        }

        call.End();
    }

    // ------------------------------------------------------------------------------------
    // Events
    // ------------------------------------------------------------------------------------

    /// <summary>
    /// Sends an event to the peer. An argument that cannot be composed for it, one above the
    /// limits it advertised for instance, is not sent on this connection; the other subscribers
    /// still receive it, and nothing is thrown into the code that raised it
    /// (docs/tensor-arguments.md, "Events and stream items").
    /// </summary>
    void SendEvent(uint resourceId, ushort eventIndex, params object[] values)
    {
        try
        {
            SendNotification(EpPacketNotification.EventOccurred, values);
        }
        catch (Exception ex)
        {
            RefuseEvent(resourceId, eventIndex, ex);
        }
    }

    /// <summary>An event this connection was not sent: logged, counted, and told to <see cref="OnEventRefused"/>.</summary>
    void RefuseEvent(uint resourceId, ushort eventIndex, Exception exception)
    {
        var error = Leases.Unwrap(exception);
        Global.Log("EpConnection", LogType.Warning,
            $"Event {eventIndex} of resource {resourceId} was not sent: {error.Message}");

        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.RefusedEvents);

        try
        {
            OnEventRefused?.Invoke(new EpEventRefusal(resourceId, eventIndex, error.Message));
        }
        catch (Exception ex)
        {
            // A listener of this connection does not reach the code that raised the event either.
            Global.Log(ex);
        }
    }

    // ------------------------------------------------------------------------------------
    // Declarations
    // ------------------------------------------------------------------------------------

    /// <summary>
    /// The type declared at the position of a head: the declaration itself, or the field of the
    /// record or the element of the tuple it declares.
    /// </summary>
    static Tru? DeclaredAt(Tru? declared, int? member)
    {
        if (member == null || declared == null)
            return declared;

        var index = member.Value;

        if (declared is TruTypeDef record)
        {
            var properties = record.TypeDef?.Properties;
            return properties != null && index >= 0 && index < properties.Length ? properties[index].ValueType : null;
        }

        if (declared is TruComposite composite && Leases.IsTuple(composite.Identifier))
            return composite.SubTypes != null && index >= 0 && index < composite.SubTypes.Length
                ? composite.SubTypes[index]
                : null;

        return null;
    }

    /// <summary>How a member names the place of a head in its errors: the argument, or a field or element of it.</summary>
    static string PlaceOfHead(string start, Tru? declared, int? member)
    {
        if (member == null)
            return start;

        var lowered = char.ToLowerInvariant(start[0]) + start.Substring(1);

        if (declared is TruTypeDef record)
        {
            var properties = record.TypeDef?.Properties;
            if (properties != null && member.Value >= 0 && member.Value < properties.Length)
                return $"Field `{properties[member.Value].Name}` of {lowered}";
        }

        return $"Element {member.Value} of {lowered}";
    }

    /// <summary>
    /// Why a head does not fit the type declared at its position: the sentence of a declaration
    /// error, or null when the declaration accepts it or is no tensor.
    /// </summary>
    static string? DescribeHeadMismatch(string place, Tru? declared, TensorHead head)
    {
        // A ragged head is checked as the ragged value it stands for, and a ragged declaration
        // accepts no tensor head (docs/tensor-ragged.md, "Heads").
        if (head.Ragged != null || declared is TruRagged)
        {
            var mismatch = TruTensor.DescribeMismatch(declared, head);
            return mismatch == null ? null : $"{place} {mismatch}";
        }

        if (!(declared is TruTensor tensor) || tensor.Accepts(head.ElementType, head.ShapeArray))
            return null;

        var text = tensor.Nullable ? tensor.ToNonNullable().ToString() : tensor.ToString();
        return $"{place} is declared {text} and cannot hold {head}.";
    }
}
