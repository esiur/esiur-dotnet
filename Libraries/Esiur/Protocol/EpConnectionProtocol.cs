/*
 
Copyright (c) 2017-2025 Ahmed Kh. Zamil

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Misc;
using Esiur.Net;
using Esiur.Net.Packets;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Management;
using Esiur.Security.Permissions;
using Esiur.Security.RateLimiting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

namespace Esiur.Protocol;

partial class EpConnection
{
    readonly object _rateControlDenialsLock = new object();
    DateTime _rateControlDenialWindowStarted;
    int _rateControlDenials;
    int _rateControlBlocked;

    internal bool IsRateControlBlocked => Volatile.Read(ref _rateControlBlocked) != 0;

    IEnumerable<IResourceManager> ResolveTypeDefManagers(TypeDef typeDef)
    {
        var definedType = typeDef switch
        {
            LocalTypeDef localTypeDef => localTypeDef.DefinedType,
            RemoteTypeDef remoteTypeDef => remoteTypeDef.ProxyType,
            _ => null
        };

        return definedType == null
            ? Array.Empty<IResourceManager>()
            : Instance.Warehouse.ResolveResourceManagers(definedType, null);
    }

    bool TryApplyManagers(
        MemberDef member,
        IResource? resource,
        ActionType action,
        uint callback,
        ErrorType denialErrorType,
        ExceptionCode denialCode,
        out TimeSpan delay,
        IEnumerable<IResourceManager> managers = null,
        bool supportsDelay = false,
        ServedDeadline deadline = null)
    {
        delay = TimeSpan.Zero;

        // What the managers of a cancel of the call are asked about (docs/call-deadline.md, "Cancel").
        if (deadline != null && action == ActionType.Execute)
            deadline.Target = (resource, member);

        if (IsRateControlBlocked)
        {
            SendCallError(
                deadline,
                ErrorType.Management,
                callback,
                (ushort)ExceptionCode.RateLimitExceeded,
                "The connection is blocked by rate control.");
            return false;
        }

        var warehouse = Instance.Warehouse;

        try
        {
            if (resource == null && member?.Definition is LocalTypeDef localTypeDef)
                managers ??= warehouse.ResolveResourceManagers(localTypeDef.DefinedType, null);
            else if (resource == null && member is FunctionDef functionDef)
                managers ??= warehouse.ResolveResourceManagers(functionDef.MethodInfo?.DeclaringType, null);

            var context = new ResourceManagerContext(
                warehouse,
                this,
                _session,
                resource,
                member,
                action,
                this,
                member?.MemberPolicyAttributes);

            var evaluation = warehouse.EvaluateManagers(context, managers);
            delay = evaluation.Delay;

            if (evaluation.Permissions == Ruling.Denied ||
                evaluation.Auditing == Ruling.Denied)
            {
                if (evaluation.RateControl == Ruling.Denied)
                    DenyRateControlledRequest(
                        callback,
                        evaluation.RateControlDenialReason ?? "Rate control denied the operation.",
                        false);

                SendCallError(deadline, denialErrorType, callback, (ushort)denialCode);
                return false;
            }

            if (evaluation.RateControl == Ruling.Denied)
            {
                DenyRateControlledRequest(
                    callback,
                    evaluation.RateControlDenialReason ?? "Rate control denied the operation.",
                    deadline == null || deadline.TryEnd());
                return false;
            }

            if (delay > TimeSpan.Zero && !supportsDelay)
            {
                DenyRateControlledRequest(
                    callback,
                    $"Delayed `{action}` operations are not supported.",
                    deadline == null || deadline.TryEnd());
                return false;
            }

            return evaluation.IsAllowed;
        }
        catch (Exception exception)
        {
            Global.Log(exception);
            SendCallError(deadline, denialErrorType, callback, (ushort)denialCode);
            return false;
        }
    }

    /// <summary>
    /// Whether the managers let the peer do <paramref name="action"/>. Not when this connection,
    /// or the resource, has been removed from the warehouse: a change is raised to the
    /// subscribers there were when it began, so a connection that is closing is still asked,
    /// and the managers of a removed resource can no longer be.
    /// </summary>
    bool IsOperationAllowed(
        IResource resource,
        MemberDef member,
        ActionType action,
        object inquirer = null)
    {
        // Read once: Warehouse.Remove clears both on another thread.
        var warehouse = Instance?.Warehouse;
        var resourceInstance = resource?.Instance;

        if (warehouse == null || resourceInstance == null)
            return false;

        var context = new ResourceManagerContext(
            warehouse,
            this,
            _session,
            resource,
            member,
            action,
            inquirer ?? this,
            member?.MemberPolicyAttributes);

        return warehouse.EvaluateManagers(context, resourceInstance.Managers.ToArray()).IsAllowed;
    }

    void DenyRateControlledRequest(uint callback, string message, bool sendError = true)
    {
        var configuration = Instance.Warehouse.Configuration.RateControl;
        var now = DateTime.UtcNow;
        var shouldBlock = false;

        lock (_rateControlDenialsLock)
        {
            var window = configuration.DenialWindow > TimeSpan.Zero
                ? configuration.DenialWindow
                : TimeSpan.FromMinutes(1);

            if (_rateControlDenialWindowStarted == default ||
                now - _rateControlDenialWindowStarted > window)
            {
                _rateControlDenialWindowStarted = now;
                _rateControlDenials = 0;
            }

            _rateControlDenials++;
            shouldBlock = configuration.DenialsBeforeConnectionBlock > 0 &&
                          _rateControlDenials >= configuration.DenialsBeforeConnectionBlock &&
                          Interlocked.Exchange(ref _rateControlBlocked, 1) == 0;
        }

        if (sendError)
            SendError(
                ErrorType.Management,
                callback,
                (ushort)ExceptionCode.RateLimitExceeded,
                message);

        if (shouldBlock)
            _ = CloseRateControlledConnectionAsync(configuration.ConnectionBlockDelay);
    }

    async Task CloseRateControlledConnectionAsync(TimeSpan delay)
    {
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay).ConfigureAwait(false);

        CloseTransport();
    }

    /// <param name="abandoned">Runs when <paramref name="action"/> does not run, or throws: what
    /// the request holds, the leases of a call, ends with it.</param>
    /// <param name="deadline">The deadline of the call, which may answer it meanwhile.</param>
    void ExecuteRateControlled(uint callback, TimeSpan delay, Action action, Action abandoned = null,
        ServedDeadline deadline = null)
    {
        if (delay <= TimeSpan.Zero)
        {
            action();
            return;
        }

        _ = ExecuteRateControlledAsync(callback, delay, action, abandoned, deadline);
    }

    async Task ExecuteRateControlledAsync(uint callback, TimeSpan delay, Action action, Action abandoned,
        ServedDeadline deadline)
    {
        await Task.Delay(delay).ConfigureAwait(false);

        if (!IsConnected || IsRateControlBlocked)
        {
            abandoned?.Invoke();
            return;
        }

        try
        {
            action();
        }
        catch (Exception exception)
        {
            abandoned?.Invoke();
            SendCallError(deadline, ErrorType.Exception, callback, (ushort)ExceptionCode.GeneralFailure, exception.Message);
        }
    }

    KeyList<ulong, RemoteTypeDef> _neededTypeDefs = new KeyList<ulong, RemoteTypeDef>();
    KeyList<ulong, RemoteTypeDef> _cachedTypeDefs = new KeyList<ulong, RemoteTypeDef>();
    KeyList<ulong, FetchRequestInfo<RemoteTypeDef, ulong>> _typeDefRequests = new KeyList<ulong, FetchRequestInfo<RemoteTypeDef, ulong>>();

    //KeyList<ulong, AsyncReply<RemoteTypeDef>> _typeDefsByIdRequests = new KeyList<ulong, AsyncReply<RemoteTypeDef>>();

    KeyList<uint, EpResource> _neededResources = new KeyList<uint, EpResource>();
    KeyList<uint, WeakReference<EpResource>> _attachedResources = new KeyList<uint, WeakReference<EpResource>>();
    KeyList<uint, WeakReference<EpResource>> _suspendedResources = new KeyList<uint, WeakReference<EpResource>>();
    KeyList<uint, FetchRequestInfo<EpResource, uint>> _resourceRequests = new KeyList<uint, FetchRequestInfo<EpResource, uint>>();

    // Top-level attaches waiting for a pending slot, in order, and their replies by id.
    readonly Queue<uint> _attachmentQueue = new Queue<uint>();
    readonly Dictionary<uint, AsyncReply<EpResource>> _queuedAttachments = new Dictionary<uint, AsyncReply<EpResource>>();

    // Wait-for graph for in-flight resource fetches: maps a resource id to the set of in-flight
    // child resource ids its attachment is currently blocked on. Used to detect genuine cycles
    // (e.g. two concurrent fetches A<->B) so a placeholder can break the deadlock, while
    // independent/app-facing fetches of an in-flight resource simply wait for full attachment.
    readonly Dictionary<uint, HashSet<uint>> _resourcesFetchBlockedOn = new Dictionary<uint, HashSet<uint>>();
    // Same wait-for graph as above, but for in-flight remote type definition parsing.
    readonly Dictionary<ulong, HashSet<ulong>> _typeDefsFetchBlockedOn = new Dictionary<ulong, HashSet<ulong>>();

    readonly object _deliveredRootsLock = new object();
    readonly Dictionary<uint, WeakReference<EpResource>> _deliveredRoots = new Dictionary<uint, WeakReference<EpResource>>();

    /// <summary>
    /// Strategy fetches use for in-flight resources and type definitions. Defaults to the new wait + cycle
    /// detection. Selectable for experimental evaluation (see <see cref="DeadlockResolutionMode"/>).
    /// </summary>
    public DeadlockResolutionMode DeadlockResolution { get; set; } = DeadlockResolutionMode.WaitWithCycleDetection;

    // Per-connection diagnostics (free of the cross-connection contamination that the shared
    // Global.Counters suffer from). Used by the deadlock experiments.
    /// <summary>Number of resources fully attached on this connection (a monotonic progress signal).</summary>
    public long AttachedResourceCount { get; private set; }
    /// <summary>Number of resource attach or reattach requests sent by this connection.</summary>
    public long ResourceAttachRequestCount { get; private set; }
    /// <summary>Number of wait-for-cycle breaks (placeholders returned to break a cycle) on this connection.</summary>
    public long CycleBreakCount { get; private set; }
    /// <summary>Number of placeholders returned where no genuine cycle existed (legacy resolver only).</summary>
    public long UnnecessaryPlaceholderCount { get; private set; }
    //KeyList<ulong, AsyncReply<RemoteTypeDef>> _typeDefsByIdRequests = new KeyList<ulong, AsyncReply<RemoteTypeDef>>();

    //KeyList<string, AsyncReply<RemoteTypeDef>> _typeDefsByNameRequests = new KeyList<string, AsyncReply<RemoteTypeDef>>();


    //Dictionary<Uuid, TypeDef> typeDefs = new Dictionary<Uuid, TypeDef>();

    object _typeDefsLock = new object();

    KeyList<uint, AsyncReply> _requests = new KeyList<uint, AsyncReply>();

    readonly object _invocationsLock = new object();
    readonly Dictionary<uint, InvocationContext> _invocations = new Dictionary<uint, InvocationContext>();

    /// <summary>
    /// The calls this node serves that are in progress, by callback id: from when the request is
    /// read until the call is answered, or ended by its deadline or a cancel. What a
    /// <c>TerminateExecution</c> that names a call that is not a running stream cancels
    /// (docs/call-deadline.md, "Cancel"). Under <see cref="_invocationsLock"/>.
    /// </summary>
    readonly Dictionary<uint, ServedDeadline> _servedCalls = new Dictionary<uint, ServedDeadline>();

    volatile int _callbackCounter = 0;

    /// <summary>
    /// The callback id of a new request: a wire <c>UInt32</c> that wraps, and skips an id whose
    /// request is still pending, so that a reply is never taken for another request.
    /// </summary>
    uint NextCallbackId()
    {
        while (true)
        {
            var id = unchecked((uint)Interlocked.Increment(ref _callbackCounter));

            if (!_requests.ContainsKey(id))
                return id;
        }
    }

    Dictionary<IResource, List<ushort>> _subscriptions = new Dictionary<IResource, List<ushort>>();
    readonly HashSet<uint> _peerAttachmentRequests = new HashSet<uint>();

    // resources might get attached by the client
    internal KeyList<IResource, DateTime> _cache = new();

    object _subscriptionsLock = new object();

    AsyncQueue<EpResourceQueueItem> _queue = new();


    /// <summary>The parity of the lease ids this side allocates: even when it opened the connection.</summary>
    internal LeaseParity OwnLeaseParity => Leases.ParityOfSide(_server == null);

    /// <summary>The parity of the lease ids the peer allocates.</summary>
    internal LeaseParity PeerLeaseParity => Leases.ParityOfSide(_server != null);

    /// <summary>
    /// The value of a call request, composed when its packet is: <c>[target..., Arguments,
    /// Leases]</c>, and <c>Deadline</c> when it has one (docs/tensor-arguments.md, "Call requests").
    /// </summary>
    internal sealed class CallRequestValue
    {
        internal readonly object[] Target;

        /// <summary>An <c>object[]</c> (the positional <c>List</c>) or a <c>Map&lt;byte, object&gt;</c>.</summary>
        internal readonly object Arguments;

        /// <summary>How the call is sent and its result taken.</summary>
        internal readonly EpCallOptions Options;

        internal CallRequestValue(object[] target, object arguments, EpCallOptions options)
        {
            Target = target;
            Arguments = arguments;
            Options = options;
        }
    }

    /// <summary>
    /// A call to <paramref name="target"/> with <paramref name="parameters"/>: an <c>object[]</c>
    /// or a list is the positional form, a <c>Map&lt;byte, object&gt;</c> the indexed one, null
    /// no argument, and any other value the first argument alone, as nodes of this library read
    /// such a value before Arguments had to be a list or an indexed map.
    /// </summary>
    internal static CallRequestValue CallValue(object[] target, object parameters, EpCallOptions options = null)
        => new CallRequestValue(target, parameters switch
        {
            null => Array.Empty<object>(),
            Map<byte, object> indexed => indexed,
            object[] positional => positional,
            IList<object> positional => positional.ToArray(),
            _ => new object[] { parameters },
        }, options ?? new EpCallOptions());


    /// <summary>
    /// Send EP request.
    /// </summary>
    /// <param name="action">Packet action.</param>
    /// <param name="args">Arguments to send.</param>
    /// <returns></returns>
    /// 

    internal AsyncReply SendRequest(EpPacketRequest action, params object[] args)
    {
#if VERBOSE
        Console.WriteLine($"Send request {action}");
#endif
        // A call decides its leases as it is composed (docs/tensor-arguments.md, "Caller").
        if (args.Length == 1 && args[0] is CallRequestValue call)
            return SendCall(action, call, _ =>
            {
                var answer = new AsyncReply();
                if (call.Options.ChunkReceived is { } received)
                    answer.Chunk(received);
                return answer;
            });

        var reply = new AsyncReply();
        var c = NextCallbackId();
        //callbackCounter++; // avoid thread racing
        _requests.Add(c, reply);
        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.SentRequests);

        try
        {
            SendRequestPacket(action, c, args);
        }
        catch (RemoteParserLimitException ex)
        {
            _requests.Take(c);
            reply.TriggerError(new AsyncException(
                ErrorType.Management,
                (ushort)ExceptionCode.ParserLimitExceeded,
                ex.Message));
        }
        return reply;
    }

    void SendRequestPacket(EpPacketRequest action, uint callbackId, object[] args)
    {

        // A call is composed by SendCall, which decides its leases; nothing else composes one.
        if (args.Any(arg => arg is CallRequestValue))
            throw new InvalidOperationException(
                "A call request is composed with its leases when it is sent; it is not a value.");

        if (args.Length == 0)
        {
            var bl = new BinaryList();
            bl.AddUInt8((byte)(0x40 | (byte)action))
              .AddUInt32(callbackId);
            Send(bl.ToArray());
        }
        else if (args.Length == 1)
        {
            Send(Codec.ComposePacket((byte)(0x60 | (byte)action), callbackId, args[0],
                this.Instance?.Warehouse ?? _serverWarehouse, this));
        }
        else
        {
            Send(Codec.ComposePacket((byte)(0x60 | (byte)action), callbackId, args,
                this.Instance?.Warehouse ?? _serverWarehouse, this));
        }
    }

    AsyncStreamReply SendStreamRequest(StreamMode streamMode, EpPacketRequest action, params object[] args)
    {
        AsyncStreamReply StreamReply(uint id) => new AsyncStreamReply(
            streamMode,
            () => SendRequest(EpPacketRequest.PullStream, StreamItems.ComposePull(id)),
            () => SendRequest(EpPacketRequest.TerminateExecution, id),
            () => SendRequest(EpPacketRequest.HaltExecution, id),
            () => SendRequest(EpPacketRequest.ResumeExecution, id));

        if (args.Length == 1 && args[0] is CallRequestValue call)
            return SendCall(action, call, id =>
            {
                var stream = StreamReply(id);
                call.Options.StreamCreated?.Invoke(stream);
                return stream;
            });

        var callbackId = NextCallbackId();
        var reply = StreamReply(callbackId);

        _requests.Add(callbackId, reply);
        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.SentRequests);
        try
        {
            SendRequestPacket(action, callbackId, args);
        }
        catch (RemoteParserLimitException ex)
        {
            _requests.Take(callbackId);
            reply.TriggerError(new AsyncException(
                ErrorType.Management,
                (ushort)ExceptionCode.ParserLimitExceeded,
                ex.Message));
        }
        return reply;
    }

    AsyncStreamReply<T> SendStreamRequest<T>(StreamMode streamMode, EpPacketRequest action, params object[] args)
    {
        AsyncStreamReply<T> StreamReply(uint id) => new AsyncStreamReply<T>(
            streamMode,
            () => SendRequest(EpPacketRequest.PullStream, StreamItems.ComposePull(id)),
            () => SendRequest(EpPacketRequest.TerminateExecution, id),
            () => SendRequest(EpPacketRequest.HaltExecution, id),
            () => SendRequest(EpPacketRequest.ResumeExecution, id));

        if (args.Length == 1 && args[0] is CallRequestValue call)
            return SendCall(action, call, StreamReply);

        var callbackId = NextCallbackId();
        var reply = StreamReply(callbackId);

        _requests.Add(callbackId, reply);
        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.SentRequests);
        try
        {
            SendRequestPacket(action, callbackId, args);
        }
        catch (RemoteParserLimitException ex)
        {
            _requests.Take(callbackId);
            reply.TriggerError(new AsyncException(
                ErrorType.Management,
                (ushort)ExceptionCode.ParserLimitExceeded,
                ex.Message));
        }
        return reply;
    }

    //void SendAuthMaterials(EpAuthPacketMethod method, AuthenticationMaterial[] authenticationMaterials)
    //{
    //    if (authenticationMaterials != null)
    //    {
    //        var authMap = new Map<byte, object>();
    //        foreach (var material in authenticationMaterials)
    //            authMap.Add(material.Type, material.Value);

    //        var bl = new BinaryList();
    //        bl.AddUInt8((byte)((byte)method | 0x20));
    //        bl.AddUInt8Array(Codec.Compose(authMap, Instance.Warehouse, this));
    //        Send(bl.ToArray());
    //    }
    //    else
    //    {
    //        Send(new byte[] { (byte)method });
    //    }
    //}
    void SendAuthData(EpAuthPacketMethod method, object data)
    {
        if (data != null)
        {
            var bl = new BinaryList();
            bl.AddUInt8((byte)((byte)method | 0x20));
            bl.AddUInt8Array(Codec.Compose(data, this.Instance?.Warehouse ?? _serverWarehouse, this));
            Send(bl.ToArray());
        }
        else
        {
            Send(new byte[] { (byte)method });
        }
    }

    void SendAuth(EpAuthPacketMethod method)
    {
        Send(new byte[] { (byte)method });
    }

    void SendAuthMessage(EpAuthPacketMethod method, string message)
    {
        var bl = new BinaryList();
        bl.AddUInt8((byte)((byte)method | 0x20));
        bl.AddUInt8Array(Codec.Compose(message, this.Instance?.Warehouse ?? _serverWarehouse, this));
        Send(bl.ToArray());
    }

    void SendAuthHeaders(EpAuthPacketMethod method,
        SessionHeaders authHeaders)
    {
        if (authHeaders != null)
        {
            //var authMap = new Map<byte, object>();

            //foreach (var header in authHeaders)
            //{
            //    authMap.Add(header.Key, header.Value);
            //}

            var bl = new BinaryList();
            bl.AddUInt8((byte)((byte)method | 0x20));
            bl.AddUInt8Array(Codec.ComposeIndexedType(
                authHeaders,
                this.Instance?.Warehouse ?? _serverWarehouse,
                this));
            Send(bl.ToArray());
        }
        else
        {
            Send(new byte[] { (byte)method });
        }
    }


    /// <summary>
    /// Send EP notification.
    /// </summary>
    /// <param name="action">Packet action.</param>
    /// <param name="args">Arguments to send.</param>
    /// <returns></returns>
    AsyncReply SendNotification(EpPacketNotification action, params object[] args)
    {

        var reply = new AsyncReply();

        if (args.Length == 0)
        {
            Send(new byte[] { (byte)action });
        }
        else if (args.Length == 1)
        {
            Send(Codec.ComposePacket((byte)(0x20 | (byte)action), null, args[0],
                this.Instance?.Warehouse ?? _serverWarehouse, this));
        }
        else
        {
            Send(Codec.ComposePacket((byte)(0x20 | (byte)action), null, args,
                this.Instance?.Warehouse ?? _serverWarehouse, this));
        }

        // Counted once sent: a notification the peer's limits refuse is not, and an event is
        // counted as refused instead (docs/tensor-arguments.md, "Events and stream items").
        var metrics = _runtimeMetrics;
        if (metrics != null)
        {
            Interlocked.Increment(ref metrics.SentNotifications);
            if (action == EpPacketNotification.PropertyModified)
                Interlocked.Increment(ref metrics.SentPropertyModifications);
            else if (action == EpPacketNotification.EventOccurred)
                Interlocked.Increment(ref metrics.SentEvents);
        }

        return reply;
    }

    /// <summary>
    /// Sends a reply to a peer request. A value the peer's limits refuse is answered with an
    /// execution error instead, and the result is false.
    /// </summary>
    bool SendReply(EpPacketReply action, uint callbackId, params object[] args)
        => SendCallReply(null, action, callbackId, args);

    /// <summary>
    /// Sends a reply that is not the ending one of <paramref name="call"/>. A value the peer's
    /// limits refuse ends the call, which is answered with that error unless it was already.
    /// </summary>
    bool SendCallReply(ServedCall call, EpPacketReply action, uint callbackId, object[] args)
    {
        if (Instance == null)
            return false;

        var metrics = _runtimeMetrics;
        if (metrics != null)
        {
            Interlocked.Increment(ref metrics.SentReplies);
            if (action == EpPacketReply.PermissionError ||
                action == EpPacketReply.ExecutionError ||
                action == EpPacketReply.Warning)
                Interlocked.Increment(ref metrics.SentErrors);
        }

        try
        {
            if (args.Length == 0)
            {
                var bl = new BinaryList();
                bl.AddUInt8((byte)(0x80 | (byte)action))
                  .AddUInt32(callbackId);
                Send(bl.ToArray());
            }
            else if (args.Length == 1)
            {
                Send(Codec.ComposePacket((byte)(0xA0 | (byte)action), callbackId, args[0],
                    this.Instance?.Warehouse ?? _serverWarehouse, this));
            }
            else
            {
                Send(Codec.ComposePacket((byte)(0xA0 | (byte)action), callbackId, args,
                    this.Instance?.Warehouse ?? _serverWarehouse, this));
            }
        }
        catch (RemoteParserLimitException ex) when (
            action != EpPacketReply.PermissionError
            && action != EpPacketReply.ExecutionError
            && action != EpPacketReply.Warning)
        {
            // The call itself ends when its function returns.
            if (call != null && !(call.TryAnswer() && call.Deadline.Answered()))
                return false;

            SendError(
                ErrorType.Exception,
                callbackId,
                (ushort)ExceptionCode.ParserLimitExceeded,
                ex.Message);
            return false;
        }

        return true;
    }


    internal AsyncReply SendSubscribeRequest(uint instanceId, ushort index)
    {
        return SendSubscribeRequest(instanceId, index, new ResourceCursor(Guid.Empty, 0));
    }

    internal AsyncReply SendSubscribeRequest(uint instanceId, ushort index, ResourceCursor after)
    {
        return SendRequest(
            EpPacketRequest.Subscribe,
            instanceId,
            index,
            after.Generation.ToByteArray(),
            after.Revision);
    }

    internal AsyncReply SendUnsubscribeRequest(uint instanceId, ushort index)
    {
        return SendRequest(EpPacketRequest.Unsubscribe, instanceId, index);
    }


    public AsyncReply StaticCall(ulong typeId, ushort index, object parameters)
    {
        return SendRequest(EpPacketRequest.StaticCall, CallValue(new object[] { typeId, index }, parameters));
    }

    /// <summary>As <see cref="StaticCall(ulong, ushort, object)"/>, with the options of the call.</summary>
    public AsyncReply StaticCall(ulong typeId, ushort index, object parameters, EpCallOptions options)
    {
        return SendRequest(EpPacketRequest.StaticCall, CallValue(new object[] { typeId, index }, parameters, options));
    }

    // The type definition a generated proxy was built for, by name, in this connection's
    // validated id map. Proxy types are fetched while the connection is established.
    RemoteTypeDef CachedTypeDefByName(string typeName, string memberName)
    {
        foreach (var definition in _cachedTypeDefs.Values.ToList())
            if (definition.Name == typeName && !definition.Removed)
                return definition;

        throw new EpMemberUnavailableException(typeName, memberName, "function",
            "the type is not available on this node");
    }

    /// <summary>Static call by type and function name; the index is resolved on the node's current definition.</summary>
    public AsyncReply StaticCallByName(string typeName, string functionName, ushort generatedIndex, object parameters)
        => StaticCallByName(typeName, functionName, generatedIndex, parameters, null);

    /// <summary>As <see cref="StaticCallByName(string, string, ushort, object)"/>, with the options of the call.</summary>
    public AsyncReply StaticCallByName(string typeName, string functionName, ushort generatedIndex, object parameters,
        EpCallOptions options)
    {
        var definition = CachedTypeDefByName(typeName, functionName);
        return StaticCall(definition.Id, EpMemberBinding.Function(definition, functionName, generatedIndex), parameters,
            options);
    }

    public AsyncStreamReply<T> StaticStreamCallByName<T>(string typeName, string functionName, ushort generatedIndex,
        object parameters, StreamMode streamMode)
        => StaticStreamCallByName<T>(typeName, functionName, generatedIndex, parameters, streamMode, null);

    /// <summary>As <see cref="StaticStreamCallByName{T}(string, string, ushort, object, StreamMode)"/>, with the options of the call.</summary>
    public AsyncStreamReply<T> StaticStreamCallByName<T>(string typeName, string functionName, ushort generatedIndex,
        object parameters, StreamMode streamMode, EpCallOptions options)
    {
        var definition = CachedTypeDefByName(typeName, functionName);
        return StaticStreamCall<T>(definition.Id, EpMemberBinding.Function(definition, functionName, generatedIndex),
            parameters, streamMode, options);
    }

    public AsyncStreamReply<T> StaticStreamCall<T>(ulong typeId, ushort index, object parameters, StreamMode streamMode)
        => StaticStreamCall<T>(typeId, index, parameters, streamMode, null);

    /// <summary>As <see cref="StaticStreamCall{T}(ulong, ushort, object, StreamMode)"/>, with the options of the call.</summary>
    public AsyncStreamReply<T> StaticStreamCall<T>(ulong typeId, ushort index, object parameters, StreamMode streamMode,
        EpCallOptions options)
    {
        return SendStreamRequest<T>(streamMode, EpPacketRequest.StaticCall,
            CallValue(new object[] { typeId, index }, parameters, options));
    }

    public AsyncStreamReply StaticStreamCall(ulong typeId, ushort index, object parameters, StreamMode streamMode)
    {
        return SendStreamRequest(streamMode, EpPacketRequest.StaticCall, CallValue(new object[] { typeId, index }, parameters));
    }

    /// <summary>As <see cref="StaticStreamCall(ulong, ushort, object, StreamMode)"/>, with the options of the call.</summary>
    public AsyncStreamReply StaticStreamCall(ulong typeId, ushort index, object parameters, StreamMode streamMode,
        EpCallOptions options)
    {
        return SendStreamRequest(streamMode, EpPacketRequest.StaticCall,
            CallValue(new object[] { typeId, index }, parameters, options));
    }

    public AsyncReply Call(string procedureCall, params object[] parameters)
    {
        //var args = new Map<byte, object>();
        //for (byte i = 0; i < parameters.Length; i++)
        //    args.Add(i, parameters[i]);
        //        return Call(procedureCall, parameters);

        return SendRequest(EpPacketRequest.ProcedureCall, CallValue(new object[] { procedureCall }, parameters));
    }

    public AsyncReply Call(string procedureCall, Map<byte, object> parameters)
    {
        return SendRequest(EpPacketRequest.ProcedureCall, CallValue(new object[] { procedureCall }, parameters));
    }

    internal AsyncReply SendInvoke(uint instanceId, ushort index, object parameters, EpCallOptions options = null)
    {
        return SendRequest(EpPacketRequest.InvokeFunction, CallValue(new object[] { instanceId, index }, parameters, options));
    }

    internal AsyncStreamReply SendStreamInvoke(uint instanceId, ushort index, object parameters, StreamMode streamMode,
        EpCallOptions options = null)
    {
        return SendStreamRequest(streamMode, EpPacketRequest.InvokeFunction,
            CallValue(new object[] { instanceId, index }, parameters, options));
    }

    internal AsyncStreamReply<T> SendStreamInvoke<T>(uint instanceId, ushort index, object parameters, StreamMode streamMode,
        EpCallOptions options = null)
    {
        return SendStreamRequest<T>(streamMode, EpPacketRequest.InvokeFunction,
            CallValue(new object[] { instanceId, index }, parameters, options));
    }

    internal AsyncReply SendSetProperty(uint instanceId, ushort index, object value)
    {
        return SendRequest(EpPacketRequest.SetProperty, instanceId, index, value);
    }

    internal AsyncReply SendDetachRequest(uint instanceId)
    {
        try
        {
            var sendDetach = false;

            if (_attachedResources.ContainsKey(instanceId))
            {
                _attachedResources.Remove(instanceId);
                sendDetach = true;
            }

            if (_suspendedResources.ContainsKey(instanceId))
            {
                _suspendedResources.Remove(instanceId);
                sendDetach = true;
            }

            if (sendDetach)
                return SendRequest(EpPacketRequest.DetachResource, instanceId);

            return null; // no one is waiting for this
        }
        catch
        {
            return null;
        }
    }

    void SendError(ErrorType type, uint callbackId, ushort errorCodeOrWarningLevel, string message = "")
    {
        // An error answers a call this node serves: it can no longer be cancelled.
        if (type != ErrorType.Warning)
            ForgetServedCall(callbackId, null);

        if (type == ErrorType.Management)
            SendReply(EpPacketReply.PermissionError, callbackId, errorCodeOrWarningLevel, message);
        else if (type == ErrorType.Exception)
            SendReply(EpPacketReply.ExecutionError, callbackId, errorCodeOrWarningLevel, message);
        else if (type == ErrorType.Warning)
            SendReply(EpPacketReply.Warning, callbackId, (byte)errorCodeOrWarningLevel, message);
    }

    internal void SendProgress(uint callbackId, uint value, uint max)
    {
        SendReply(EpPacketReply.Progress, callbackId, value, max);
    }

    internal void SendWarning(uint callbackId, byte level, string message)
    {
        SendReply(EpPacketReply.Warning, callbackId, level, message);
    }



    /// <summary>
    /// Sends a chunk of a call, or an item of its stream, within <see cref="ServedDeadline.SendPart"/>:
    /// <c>[Value]</c> (docs/stream-items.md).
    /// One the peer's limits refuse cannot be a head (docs/tensor-arguments.md, "Events and stream
    /// items"): the call is answered with Execution <c>ParserLimitExceeded</c> and the result is
    /// false. What the function sends or returns after it is dropped, a call having one ending reply.
    /// </summary>
    internal bool SendCallChunk(uint callbackId, object chunk, ServedCall call)
        => !call.IsAnswered && SendCallReply(call, EpPacketReply.Chunk, callbackId, StreamItems.ComposeItem(chunk));

    /// <summary>
    /// The error a request fails with when the value of its reply cannot be read:
    /// <c>ParserLimitExceeded</c> for a value above this side's limits, <c>ParseError</c> for one
    /// that cannot be decoded, a head where none may be among them (docs/tensor-arguments.md,
    /// "Where a head is valid"). An error the decoder raised as one of the protocol's, resolving
    /// a resource for instance, is kept.
    /// </summary>
    static AsyncException DecodeFailure(Exception exception)
    {
        var error = Leases.Unwrap(exception);

        if (error is AsyncException protocol)
            return protocol;

        return new AsyncException(
            ErrorType.Management,
            (ushort)(error is ParserLimitException ? ExceptionCode.ParserLimitExceeded : ExceptionCode.ParseError),
            error.Message);
    }

    void EpReplyCompleted(uint callbackId, PlainTdu? tdu)
    {
        var req = _requests.Take(callbackId);

        //Console.WriteLine("Completed " + callbackId);

        if (req == null)
        {
            // @TODO: Send general failure
            return;
        }

        // The result of a call is checked as it meets the caller (docs/tensor-quantized.md,
        // "Validation"); a relay passes the upstream result on unchecked.
        CallState callState;
        lock (_callsLock)
            _calls.TryGetValue(callbackId, out callState);
        var checkRecord = callState != null && !callState.Options.Forward;

        // A call ends at its ending reply, and its argument leases with it; Completed returns none.
        EndCall(callbackId, resolved: req is AsyncStreamReply);

        if (req is AsyncStreamReply streamReply)
        {
            // After the items still being decoded: one of them may end the stream with an error.
            AfterChunks(callbackId, streamReply.TriggerStreamCompleted);
            return;
        }

        if (tdu == null)
        {
            AfterChunks(callbackId, () => req.Trigger(null));
            return;
        }

        object pr;
        var decodedBefore = WellKnownTypeDefs.RecordsDecoded;
        try
        {
            pr = Codec.Parse(tdu.Value, this, null);
        }
        catch (Exception ex)
        {
            // Taken already: the request ends here, whatever the value held.
            req.TriggerError(DecodeFailure(ex));
            return;
        }

        // A QuantizedTensor in the result that breaks a rule of its own fails the call here,
        // with Execution RuntimeException and the rule's message: the result itself, and a
        // record at any depth when the parser decoded one.
        void Deliver(object value)
        {
            var refused = checkRecord ? QuantizedTensor.RefusalOfReceived(value, decodedBefore, ParsingWarehouse) : null;
            if (refused != null)
                req.TriggerError(refused);
            else
                AfterChunks(callbackId, () => req.Trigger(value));
        }

        if (pr is AsyncReply asyncReply)
        {
            asyncReply.Then(Deliver)
                      .Error(ex => req.TriggerError(DecodeFailure(ex)));
        }
        else
        {
            Deliver(pr);
        }

        //var pr = Codec.ParseAsync(dataType, this, null).Then(pr =>
        //{
        //    if (pr.Value is AsyncReply asyncReply)
        //    {
        //        asyncReply.Then(req.Trigger)
        //                  .Error(req.TriggerError);
        //    }
        //    else
        //    {
        //        req.Trigger(pr.Value);
        //    }
        //}).Error(req.TriggerError);
    }

    void EpReplyStream(uint callbackId)
    {
        if (_requests[callbackId] is AsyncStreamReply streamReply)
            streamReply.TriggerStreamStarted();
    }

    void EpExtensionAction(byte actionId, PlainTdu? tdu)
    {
        // nothing is supported now
    }

    void EpReplyPropagated(uint callbackId, PlainTdu tdu)
    {
        var req = _requests[callbackId];

        if (req == null)
        {
            // @TODO: Send general failure
            return;
        }

        object value;
        try
        {
            value = Codec.Parse(tdu, this, null);
        }
        catch (ParserLimitException ex)
        {
            _requests.Take(callbackId);
            req.TriggerError(new AsyncException(
                ErrorType.Management,
                (ushort)ExceptionCode.ParserLimitExceeded,
                ex.Message));
            return;
        }

        if (value is AsyncReply reply)
        {
            reply.Then(req.TriggerPropagation)
                 .Error(req.TriggerError);
        }
        else
        {
            req.TriggerPropagation(value);
        }

        //var pr = Codec.ParseAsync(dataType, this, null).Then(pr =>
        //{
        //    if (pr.Value is AsyncReply reply)
        //    {
        //        reply.Then(req.TriggerPropagation)
        //             .Error(req.TriggerError);
        //    }
        //    else
        //    {
        //        req.TriggerPropagation(pr.Value);
        //    }
        //}).Error(req.TriggerError);
    }

    void EpReplyError(uint callbackId, PlainTdu? received, ErrorType type)
    {
        var req = _requests.Take(callbackId);

        if (req == null)
        {
            // @TODO: Send general failure
            return;
        }

        // An error that says nothing, or something that cannot be read, is still an error:
        // the request ends either way.
        ushort errorCode = 0;
        var errorMsg = "";

        try
        {
            if (received is PlainTdu plainTdu)
            {
                var tdu = ParsedTdu.ParseSync(plainTdu.Data, plainTdu.TduOffset, plainTdu.Ends, Instance.Warehouse);

                if (DataDeserializer.ListParser(tdu, Instance.Warehouse) is object[] args)
                {
                    if (args.Length > 0)
                        errorCode = Convert.ToUInt16(args[0]);
                    if (args.Length > 1)
                        errorMsg = args[1]?.ToString() ?? "";
                }
            }
        }
        catch (Exception ex) when (!(ex is ParserLimitException))
        {
            errorMsg = $"The error could not be read: {ex.Message}";
        }

        // The call's argument leases end before the caller hears of the failure, which comes after
        // the items before it.
        EndCall(callbackId);
        AfterChunks(callbackId, () => req.TriggerError(new AsyncException(type, errorCode, errorMsg)));
    }

    void EpReplyProgress(uint callbackId, PlainTdu plainTdu)
    {
        var req = _requests[callbackId];

        if (req == null)
        {
            // @TODO: Send general failure
            return;
        }

        var tdu = ParsedTdu.ParseSync(plainTdu.Data, plainTdu.TduOffset, plainTdu.Ends, Instance.Warehouse);
        var args = DataDeserializer.ListParser(tdu, Instance.Warehouse)
                                                as object[];

        // Integers travel in the narrowest width that holds them.
        var current = Convert.ToUInt32(args[0]);
        var total = Convert.ToUInt32(args[1]);

        req.TriggerProgress(ProgressType.Execution, current, total);
    }

    void EpReplyWarning(uint callbackId, PlainTdu plainTdu)
    {
        var req = _requests[callbackId];

        if (req == null)
        {
            // @TODO: Send general failure
            return;
        }

        var tdu = ParsedTdu.ParseSync(plainTdu.Data, plainTdu.TduOffset, plainTdu.Ends, Instance.Warehouse);
        var args = DataDeserializer.ListParser(tdu, Instance.Warehouse)
                                                as object[];

        var level = Convert.ToByte(args[0]);
        var message = (string)args[1];

        req.TriggerWarning(level, message);
    }



    // The stream items whose decoding waits (for a type definition to be fetched), by callback:
    // the items after one of them, and the end of the stream, wait for it, so that they keep
    // their order and an item that fails ends the stream before it completes.
    readonly object _chunkOrderLock = new object();
    readonly Dictionary<uint, Task> _chunkTails = new Dictionary<uint, Task>();

    /// <summary>Runs <paramref name="then"/> after the chunks of a request that are still decoded, or now.</summary>
    void AfterChunks(uint callbackId, Action then)
    {
        Task pending;
        lock (_chunkOrderLock)
            _chunkTails.TryGetValue(callbackId, out pending);

        if (pending == null)
            then();
        else
            pending.ContinueWith(_ => then(), TaskScheduler.Default);
    }

    /// <summary>
    /// Ends a request whose chunk this side cannot take. The node knows nothing of it, so the
    /// source of a stream that is still running there is stopped; the answer is not waited for.
    /// </summary>
    void FailByChunk(uint callbackId, AsyncReply req, AsyncException error)
    {
        // Its ending reply may have been taken already, while the item was decoded; the request
        // then fails with the error all the same, and there is nothing to stop.
        var pending = _requests.Take(callbackId) != null;
        if (pending)
            EndCall(callbackId);

        req.TriggerError(error);

        if (!pending || !(req is AsyncStreamReply))
            return;

        try
        {
            SendRequest(EpPacketRequest.TerminateExecution, callbackId).Error(_ => { });
        }
        catch (Exception ex)
        {
            // The connection cannot send: the node ends the stream with it.
            Global.Log(ex);
        }
    }

    void EpReplyChunk(uint callbackId, PlainTdu? tdu)
    {
        var req = _requests[callbackId];

        if (req == null)
            return;

        // A stream item is checked as it meets the caller; a relay passes it on unchecked.
        CallState callState;
        lock (_callsLock)
            _calls.TryGetValue(callbackId, out callState);
        var checkRecord = callState == null || !callState.Options.Forward;

        object value = null;
        Exception unreadable = null;
        var decodedBefore = WellKnownTypeDefs.RecordsDecoded;
        try
        {
            // [Value]; the items after it are not read (docs/stream-items.md).
            value = Codec.Parse(StreamItems.ReadItem(tdu), this, null);
        }
        catch (Exception ex)
        {
            unreadable = ex;
        }

        // An item with a QuantizedTensor that breaks a rule of its own ends the stream with
        // Execution RuntimeException and the rule's message, as an item that cannot be decoded
        // ends it; the items before it stay delivered (docs/tensor-quantized.md, "Validation").
        void Deliver(object item)
        {
            // An item before this one ended the request.
            if (req.Failed)
                return;

            var refused = checkRecord ? QuantizedTensor.RefusalOfReceived(item, decodedBefore, ParsingWarehouse) : null;

            if (refused == null)
            {
                req.TriggerChunk(item);
                return;
            }

            FailByChunk(callbackId, req, refused);
        }

        Task previous;
        TaskCompletionSource<bool> decoded = null;

        lock (_chunkOrderLock)
        {
            _chunkTails.TryGetValue(callbackId, out previous);

            if (previous != null || value is AsyncReply)
            {
                decoded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _chunkTails[callbackId] = decoded.Task;
            }
        }

        if (decoded == null)
        {
            if (unreadable != null)
                FailByChunk(callbackId, req, DecodeFailure(unreadable));
            else
                Deliver(value);
            return;
        }

        _ = DeliverInOrder();

        async Task DeliverInOrder()
        {
            try
            {
                if (previous != null)
                    await previous;

                if (unreadable != null)
                    throw unreadable;

                Deliver(value is AsyncReply asyncReply ? await asyncReply : value);
            }
            catch (Exception ex)
            {
                FailByChunk(callbackId, req, DecodeFailure(ex));
            }
            finally
            {
                lock (_chunkOrderLock)
                    if (_chunkTails.TryGetValue(callbackId, out var tail) && tail == decoded.Task)
                        _chunkTails.Remove(callbackId);

                decoded.SetResult(true);
            }
        }

        //Codec.ParseAsync(dataType, this, null).Then(pr =>
        //{
        //    if (pr.Value is AsyncReply asyncReply)
        //    {
        //        asyncReply.Then(req.TriggerChunk)
        //                  .Error(req.TriggerError);
        //    }
        //    else
        //    {
        //        req.TriggerChunk(pr.Value);
        //    }
        //}).Error(req.TriggerError);
    }

    void EpNotificationResourceReassigned(PlainTdu dataType)
    {
        // uint resourceId, uint newResourceId
    }

    void EpNotificationResourceMoved(PlainTdu tdu) { }

    void EpNotificationSystemFailure(PlainTdu tdu) { }

    void EpNotificationResourceDestroyed(PlainTdu tdu)
    {
        var (size, rt) = Codec.ParseSync(tdu.Data, tdu.TduOffset, Instance.Warehouse);

        var resourceId = Convert.ToUInt32(rt);

        if (_attachedResources.Contains(resourceId))
        {
            EpResource r;

            if (_attachedResources[resourceId].TryGetTarget(out r))
            {
                // remove from attached to avoid sending unnecessary detach request when Destroy() is called
                _attachedResources.Remove(resourceId);
                r.Destroy();
            }
            else
            {
                _attachedResources.Remove(resourceId);
            }


        }
        else if (_neededResources.Contains(resourceId))
        {
            // @TODO: handle this mess
            _neededResources.Remove(resourceId);
        }

    }

    void EpNotificationPropertyModified(PlainTdu tdu, bool region = false)
    {
        // resourceId, generation, revision, recordedAt, index, value
        // A region update has the age it builds on and the offset of the region before the
        // value; the rest is shared, and so is the place in the ordered queue
        // (docs/tensor-type.md, "Region updates").
        var (valueOffset, valueSize, args) =
            DataDeserializer.LimitedCountListParser(tdu.Data, tdu.PayloadOffset, tdu.PayloadLength, Instance.Warehouse, region ? 7u : 5u);

        var rid = Convert.ToUInt32(args[0]);
        var cursor = new ResourceCursor(new Guid((byte[])args[1]), Convert.ToUInt64(args[2]));
        var recordedAt = ((DateTime)args[3]).ToUniversalTime();
        var index = Convert.ToUInt16(args[4]);
        var regionBase = region ? ReadRegionBase(args.Length > 5 ? args[5] : null) : 0;
        var regionOffset = region ? ReadRegionOffset(args.Length > 6 ? args[6] : null) : null;

        FetchResource(rid, null).Then(r =>
        {
            var pt = r.Instance.Definition.GetPropertyDefByIndex(index);
            if (pt == null)
                return;

            // The parser's note, read before the value is decoded (docs/tensor-quantized.md,
            // "Validation").
            var decodedBefore = WellKnownTypeDefs.RecordsDecoded;

            // A value this library cannot decode costs the notification and not the
            // connection: the copy is marked, in its place in the order, and taken whole
            // again (docs/protocol-compatibility.md).
            EpResourceQueueItem NotDecoded(Exception ex)
            {
                Global.Log("EpConnection:Notification", LogType.Warning,
                    $"Dropped a modification of `{r.Instance.Definition.Name}`.`{pt.Name}`: its value could not be decoded ({ex.Message}).");
                return new EpResourceQueueItem(() => ((EpResource)r)._ValueNotDecoded(index, cursor.Revision));
            }

            void EnqueueParsedProperty(ParsedTdu parsed)
            {
                // The value of a property notification is one of the positions where a tensor
                // may arrive without its elements (docs/tensor-large.md).
                object value;

                try
                {
                    // A ragged head is a whole value's head; a region is one of a values
                    // tensor and is never a ragged head (docs/tensor-ragged.md, "Heads").
                    value = TensorHead.TryRead(parsed, out var tensorHead, allowRagged: !region, ParsingWarehouse)
                        ? tensorHead
                        : Codec.ParseAsync(parsed, this, null);
                }
                catch (Exception ex) when (!(ex is ParserLimitException))
                {
                    _queue.Add(new AsyncReply<EpResourceQueueItem>(NotDecoded(ex)), hasResource: false);
                    return;
                }

                if (value is AsyncReply asyncReply)
                {
                    var item = new AsyncReply<EpResourceQueueItem>();
                    _queue.Add(item, hasResource: true);

                    asyncReply.Then((result) =>
                    {
                        item.Trigger(new EpResourceQueueItem((EpResource)r,
                                                        EpResourceQueueItem.DistributedResourceQueueItemType.Propery,
                                                        result, index, cursor, recordedAt, regionOffset, regionBase)
                        { WellKnown = WellKnownTypeDefs.RecordsDecoded != decodedBefore });
                    }).Error(ex => item.Trigger(NotDecoded(ex)));
                }
                else
                {
                    _queue.Add(new AsyncReply<EpResourceQueueItem>(new EpResourceQueueItem((EpResource)r,
                                                    EpResourceQueueItem.DistributedResourceQueueItemType.Propery,
                                                    value, index, cursor, recordedAt, regionOffset, regionBase)
                    { WellKnown = WellKnownTypeDefs.RecordsDecoded != decodedBefore }), hasResource: false);
                }
            }

            object parsed;

            try
            {
                parsed = ParsedTdu.Parse(tdu.Data, valueOffset, (uint)tdu.Data.Length, this);
            }
            catch (Exception ex) when (!(ex is ParserLimitException))
            {
                _queue.Add(new AsyncReply<EpResourceQueueItem>(NotDecoded(ex)), hasResource: false);
                return;
            }

            if (parsed is ParsedTdu parsedTdu)
            {
                EnqueueParsedProperty(parsedTdu);
            }
            else if (parsed is AsyncReply<ParsedTdu> parsedReply)
            {
                // The type of the value is being fetched: the notification keeps its place.
                var placeholder = new AsyncReply<EpResourceQueueItem>();
                _queue.Add(placeholder, hasResource: true);

                parsedReply.Then(late =>
                {
                    placeholder.Trigger(new EpResourceQueueItem(() => { }));
                    EnqueueParsedProperty(late);
                }).Error(ex => placeholder.Trigger(NotDecoded(ex)));
            }
            else
            {
                _queue.Add(new AsyncReply<EpResourceQueueItem>(
                    NotDecoded(new FormatException("The value has no type that can be parsed."))), hasResource: false);
            }

        });
    }


    // A base that is missing or not a number matches no age, so the update is discarded like
    // one that builds on another revision.
    static ulong ReadRegionBase(object value)
    {
        if (value == null || value is string)
            return ulong.MaxValue;

        try
        {
            return Convert.ToUInt64(value);
        }
        catch (Exception)
        {
            return ulong.MaxValue;
        }
    }

    /// <summary>
    /// The offset of a region as the receiver uses it. An offset that is not a list of numbers
    /// an index can hold becomes one no tensor has a region at, so the update is discarded and
    /// the resource reattached like any other region that does not fit.
    /// </summary>
    static int[] ReadRegionOffset(object value)
    {
        if (!(value is System.Collections.IEnumerable items) || value is string)
            return new[] { -1 };

        var offset = new List<int>();

        foreach (var item in items)
        {
            try
            {
                var start = Convert.ToUInt64(item);
                offset.Add(start > int.MaxValue ? -1 : (int)start);
            }
            catch (Exception)
            {
                offset.Add(-1);
            }
        }

        return offset.ToArray();
    }

    void EpNotificationEventOccurred(PlainTdu tdu)
    {
        // resourceId, generation, revision, recordedAt, index, value
        var (valueOffset, valueSize, args) =
            DataDeserializer.LimitedCountListParser(tdu.Data, tdu.PayloadOffset,
                                                    tdu.PayloadLength, Instance.Warehouse, 5);

        var resourceId = Convert.ToUInt32(args[0]);
        var cursor = new ResourceCursor(new Guid((byte[])args[1]), Convert.ToUInt64(args[2]));
        var recordedAt = ((DateTime)args[3]).ToUniversalTime();
        var index = Convert.ToUInt16(args[4]);

        FetchResource(resourceId, null).Then(r =>
        {
            var et = r.Instance.Definition.GetEventDefByIndex(index);

            if (et == null) // this should never happen
                return;

            // push to the queue to guarantee serialization
            var item = new AsyncReply<EpResourceQueueItem>();
            _queue.Add(item);

            // An argument this library cannot decode costs the event and not the connection
            // (docs/protocol-compatibility.md). The item still takes its turn in the queue.
            void NotDecoded(Exception ex)
            {
                Global.Log("EpConnection:Notification", LogType.Warning,
                    $"Dropped an occurrence of `{r.Instance.Definition.Name}`.`{et.Name}`: its argument could not be decoded ({ex.Message}).");
                item.Trigger(new EpResourceQueueItem(() => { }));
            }

            AsyncReply<ParseResult<object>> parsing;

            // The parser's note, read before the argument is decoded (docs/tensor-quantized.md,
            // "Validation").
            var decodedBefore = WellKnownTypeDefs.RecordsDecoded;

            try
            {
                parsing = Codec.ParseAsync(tdu.Data, valueOffset, this, null);
            }
            catch (Exception ex) when (!(ex is ParserLimitException))
            {
                NotDecoded(ex);
                return;
            }

            parsing.Then(pr =>
            {
                if (pr.Value is AsyncReply asyncReply)
                {
                    asyncReply.Then((result) =>
                    {
                        item.Trigger(new EpResourceQueueItem((EpResource)r,
                                     EpResourceQueueItem.DistributedResourceQueueItemType.Event,
                                     result, index, cursor, recordedAt)
                        { WellKnown = WellKnownTypeDefs.RecordsDecoded != decodedBefore });
                    });
                }
                else
                {
                    item.Trigger(new EpResourceQueueItem((EpResource)r,
                                  EpResourceQueueItem.DistributedResourceQueueItemType.Event,
                                  pr.Value, index, cursor, recordedAt)
                    { WellKnown = WellKnownTypeDefs.RecordsDecoded != decodedBefore });
                }

            }).Error(NotDecoded);
        });

    }

    void EpEventRenamed(uint resourceId, string name)
    {
        FetchResource(resourceId, null).Then(resource =>
        {
            resource.Instance.Variables["name"] = name;
        });
    }

    void EpRequestAttachResource(uint callback, PlainTdu tdu)
    {

        var value = Codec.ParseSync(tdu, Instance.Warehouse);

        var resourceId = Convert.ToUInt32(value);

        if (!TryBeginPeerAttachment(resourceId, out var exceptionCode, out var exceptionMessage))
        {
            SendError(ErrorType.Management, callback, (ushort)exceptionCode, exceptionMessage);
            return;
        }

        Instance.Warehouse.GetById(resourceId).Then((res) =>
        {
            try
            {
                if (res != null)
                {
                    if (!TryApplyManagers(
                            null,
                            res,
                            ActionType.Attach,
                            callback,
                            ErrorType.Management,
                            ExceptionCode.AttachDenied,
                            out _))
                        return;

                    var r = res as IResource;

                    r.Instance.SynchronizeJournal(head =>
                    {
                        // Register live delivery before capturing/sending the
                        // snapshot. Emission shares the journal lock, so no
                        // revision can fall between snapshot and subscription.
                        Unsubscribe(r);
                        Subscribe(r);

                        // A tensor the peer's limits refuse travels as a head, so that the
                        // resource attaches whatever it holds (docs/tensor-large.md).
                        // A property getter that throws fails the attach, not the connection.
                        PropertyValue[] values;
                        try
                        {
                            // A property the managers do not let this session read is sent as
                            // null, age 0 and no date, and its getter does not run.
                            values = r.Instance.Serialize(Readable(r));
                        }
                        catch (Exception ex)
                        {
                            FailAttachSnapshot(r, callback, ex);
                            return true;
                        }

                        // A reply whose ragged offsets do not fit fails to compose, as a too-large
                        // reply value does (docs/tensor-ragged.md, "Properties, heads and loading").
                        if (!TryApplyHeads(r, callback, values))
                            return true;

                        SendReply(EpPacketReply.Completed, callback,
                            r.Instance.Definition.ServedId,
                            head.Generation.ToByteArray(),
                            head.Revision,
                            r.Instance.Link,
                            r.Instance.Hops,
                            values);
                        return true;
                    });
                }
                else
                {
                    // reply failed
                    Global.Log("EpConnection", LogType.Debug, "Not found " + resourceId);
                    SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                }
            }
            finally
            {
                EndPeerAttachment(resourceId);
            }
        }).Error(ex =>
        {
            EndPeerAttachment(resourceId);
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.GeneralFailure, ex.Message);
        });
    }

    /// <summary>
    /// Whether this session may read each property of <paramref name="resource"/>: the
    /// <see cref="ActionType.GetProperty"/> ruling that property notifications get too.
    /// </summary>
    Func<PropertyDef, bool> Readable(IResource resource)
        => property => IsOperationAllowed(resource, property, ActionType.GetProperty);

    /// <summary>
    /// Answers an attach or reattach whose snapshot could not be taken, because a property getter
    /// threw, with an <see cref="ErrorType.Exception"/> error, <see cref="ExceptionCode.GeneralFailure"/>
    /// when <c>ExceptionLevel</c> has <c>Code</c>. The message names the property and the
    /// resource; the getter's own message is added only when <c>ExceptionLevel</c> has
    /// <c>Message</c>, and its source and stack trace are never sent. The subscription the request
    /// made is dropped; the connection stays open.
    /// </summary>
    void FailAttachSnapshot(IResource resource, uint callback, Exception exception)
    {
        Unsubscribe(resource);
        Global.Log("EpConnection", LogType.Error,
            $"Attaching `{resource.Instance?.Link}` failed: a property could not be read. {exception}");

        var message = exception is PropertyReadException read
            ? read.Message
            : $"A property of `{resource.Instance?.Link}` could not be read.";

        var cause = exception is PropertyReadException { InnerException: { } inner } ? inner : exception;
        if ((ExceptionLevel & ExceptionLevel.Message) != 0 && !string.IsNullOrEmpty(cause.Message))
            message += " " + cause.Message;

        var code = (ExceptionLevel & ExceptionLevel.Code) != 0
            ? (ushort)ExceptionCode.GeneralFailure
            : (ushort)0;

        SendError(ErrorType.Exception, callback, code, message);
    }

    void EpRequestReattachResource(uint callback, PlainTdu tdu)
    {
        // resourceLinkOrId (string link, or uint id — a link is resolved by
        // query since a remote node's instance id is not permanent: the
        // resource may have been cleared from memory and recreated under a
        // different id while the peer was disconnected), generation, revision, and
        // optionally the age of the proxy's copy of each property it lists
        // (docs/tensor-reattach.md)
        var (valueOffset, valueSize, args) =
            DataDeserializer.LimitedCountListParser(tdu.Data, tdu.PayloadOffset,
                                                    tdu.PayloadLength, Instance.Warehouse, 4);

        var proxyAges = ReadProxyAges(args.Length > 3 ? args[3] : null);

        var requestedCursor = new ResourceCursor(
            new Guid((byte[])args[1]),
            Convert.ToUInt64(args[2]));

        void Resolved(IResource res)
        {
            if (res == null)
            {
                Global.Log("EpConnection", LogType.Debug, "Not found (reattach) " + args[0]);
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            var resourceId = res.Instance.Id;

            if (!TryBeginPeerAttachment(resourceId, out var exceptionCode, out var exceptionMessage, reattach: true))
            {
                SendError(ErrorType.Management, callback, (ushort)exceptionCode, exceptionMessage);
                return;
            }

            try
            {
                if (!TryApplyManagers(
                        null,
                        res,
                        ActionType.Attach,
                        callback,
                        ErrorType.Management,
                        ExceptionCode.AttachDenied,
                        out _))
                    return;

                var r = res;

                r.Instance.SynchronizeJournal(head =>
                {
                    var reset = requestedCursor.Generation != head.Generation;

                    // What this connection skipped for a slow peer is older than the peer's
                    // cursor may be, so the delta has to name it.
                    var stale = TakeStaleProperties(r);

                    Unsubscribe(r);
                    Subscribe(r);

                    // The resolved id comes first so the caller can detect and
                    // apply an id change. A generation change returns a full
                    // property snapshot because the old cursor is unrelated.
                    Map<ushort, object> regions = null;
                    long boxBytes = 0;

                    // A box travels like a region notification: within the peer's allocation
                    // limit, and all of them within a quarter of its packet limit.
                    // The boxes of a property that is answered whole after all count for nothing.
                    bool BoxFits(IReadOnlyList<long> boxes)
                    {
                        var allocation = Session?.RemoteMaximumAllocationSize ?? 0;
                        var packet = Session?.RemoteMaximumPacketSize ?? 0;
                        var total = boxBytes;

                        foreach (var bytes in boxes)
                        {
                            if (allocation > 0 && (ulong)bytes > allocation)
                                return false;

                            total += bytes;
                        }

                        if (packet > 0 && (ulong)total > packet / 4)
                            return false;

                        boxBytes = total;
                        return true;
                    }

                    Map<ushort, PropertyValue> properties;
                    try
                    {
                        // A property the managers do not let this session read is left out.
                        properties = reset
                            ? r.Instance.SerializeMap(Readable(r))
                            : r.Instance.SerializeDelta(requestedCursor.Revision, stale, proxyAges,
                                MaximumRegionDeltaBoxes, BoxFits, out regions, Readable(r));
                    }
                    catch (Exception ex)
                    {
                        FailAttachSnapshot(r, callback, ex);
                        return true;
                    }

                    var values = new List<PropertyValue>(properties.Values);
                    if (!TryApplyHeads(r, callback, values, boxBytes))
                        return true;

                    // The ninth item is there only when a property is answered with regions.
                    if (regions != null)
                        SendReply(EpPacketReply.Completed, callback,
                            r.Instance.Id,
                            r.Instance.Definition.ServedId,
                            head.Generation.ToByteArray(),
                            head.Revision,
                            r.Instance.Link,
                            r.Instance.Hops,
                            reset,
                            properties,
                            regions);
                    else
                        SendReply(EpPacketReply.Completed, callback,
                            r.Instance.Id,
                            r.Instance.Definition.ServedId,
                            head.Generation.ToByteArray(),
                            head.Revision,
                            r.Instance.Link,
                            r.Instance.Hops,
                            reset,
                            properties);
                    return true;
                });
            }
            finally
            {
                EndPeerAttachment(resourceId);
            }
        }

        void Failed(Exception ex) =>
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.GeneralFailure, ex.Message);

        if (args[0] is string link)
        {
            if (Server?.EntryPoint != null)
                Server.EntryPoint.Query(link, this).Then(Resolved).Error(Failed);
            else
                Instance.Warehouse.Query(link).Then(Resolved).Error(Failed);
        }
        else
        {
            var resourceId = Convert.ToUInt32(args[0]);
            Instance.Warehouse.GetById(resourceId).Then(Resolved).Error(Failed);
        }
    }

    void EpRequestDetachResource(uint callback, PlainTdu tdu)
    {
        var value = Codec.ParseSync(tdu, Instance.Warehouse);

        var resourceId = Convert.ToUInt32(value);

        Instance.Warehouse.GetById(resourceId).Then((res) =>
        {
            if (res != null)
            {
                if (!TryApplyManagers(
                        null,
                        res,
                        ActionType.Detach,
                        callback,
                        ErrorType.Management,
                        ExceptionCode.NotAllowed,
                        out _))
                    return;

                // unsubscribe
                Unsubscribe(res);
                // remove from cache
                _cache.Remove(res);

                // remove from attached resources
                //attachedResources.Remove(res);

                // reply ok
                SendReply(EpPacketReply.Completed, callback);
            }
            else
            {
                // reply failed
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
            }
        });
    }

    void EpRequestCreateResource(uint callback, PlainTdu tdu)
    {
        Codec.ParseAsync(tdu.Data, tdu.TduOffset, this, null).Then(pr =>
        {
            var args = (object[])pr.Value;

            var path = (string)args[0];

            TypeDef typeDef = null;

            if (args[1] is uint || args[1] is byte || args[1] is ushort) // @TODO: this is a mess, we should have a better way to distinguish between type id and name
                typeDef = Instance.Warehouse.GetLocalTypeDefById(Convert.ToUInt64(args[1]));
            else if (args[1] is string)
                typeDef = Instance.Warehouse.GetLocalTypeDefByName((string)args[1]);

            if (typeDef == null || typeDef is not LocalTypeDef)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ClassNotFound);
                return;
            }

            var localTypeDef = typeDef as LocalTypeDef;


            var props = (Map<ushort, object>)((object[])args)[2];
            var attrs = (Map<string, object>)((object[])args)[3];

            // Get store
            var sc = path.Split('/');

            // Query, not Get: the parent is a resource of this node, and a path written as a URL
            // must not have it open a connection.
            Instance.Warehouse.Query(string.Join("/", sc.Take(sc.Length - 1)))
                 .Then(r =>
                 {
                     if (r == null)
                     {
                         SendError(ErrorType.Management, callback, (ushort)ExceptionCode.StoreNotFound);
                         return;
                     }

                     var store = r.Instance.Store;

                     // check security
                     if (!TryApplyManagers(
                             null,
                             store,
                             ActionType.CreateResource,
                             callback,
                             ErrorType.Management,
                             ExceptionCode.CreateDenied,
                             out _))
                         return;

                     Instance.Warehouse.New(localTypeDef.DefinedType, path,
                         new ResourceContext(0,
                                             attrs,
                                             props.Select(x => new KeyValuePair<string, object>
                                                               (localTypeDef.GetPropertyDefByIndex(x.Key).Name, x.Value)),
                                             null))
                     .Then(resource =>
                     {
                         SendReply(EpPacketReply.Completed, callback, resource.Instance.Id);

                     }).Error(e =>
                     {
                         SendError(e.Type, callback, (ushort)e.Code, e.Message);
                     });

                 }).Error(e =>
                 {
                     SendError(e.Type, callback, (ushort)e.Code, e.Message);
                 });

        }).Error(x => SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError));
    }


    void EpRequestDeleteResource(uint callback, PlainTdu tdu)
    {

        var value = Codec.ParseSync(tdu, Instance.Warehouse);

        var resourceId = Convert.ToUInt32(value);

        Instance.Warehouse.GetById(resourceId).Then(r =>
        {
            if (r == null)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            var deleteManagers = r.Instance.Managers
                .ToArray()
                .Concat(r.Instance.Store.Instance.Managers.ToArray());

            if (!TryApplyManagers(
                    null,
                    r,
                    ActionType.Delete,
                    callback,
                    ErrorType.Management,
                    ExceptionCode.DeleteDenied,
                    out _,
                    deleteManagers))
                return;

            if (Instance.Warehouse.Remove(r))
                SendReply(EpPacketReply.Completed, callback);

            else
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.DeleteFailed);
        });
    }

    void EpRequestMoveResource(uint callback, PlainTdu tdu)
    {

        var (offset, length, args) = DataDeserializer.LimitedCountListParser(tdu.Data, tdu.PayloadOffset,
                                                                     tdu.PayloadLength, Instance.Warehouse);


        var resourceId = Convert.ToUInt32(args[0]);

        var name = (string)args[1];

        if (name.Contains("/"))
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotSupported);
            return;
        }

        Instance.Warehouse.GetById(resourceId).Then(resource =>
        {
            if (resource == null)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            if (!TryApplyManagers(
                    null,
                    resource,
                    ActionType.Rename,
                    callback,
                    ErrorType.Management,
                    ExceptionCode.RenameDenied,
                    out _))
                return;


            resource.Instance.Name = name;
            SendReply(EpPacketReply.Completed, callback);
        });
    }





    void EpRequestLinkTypeDefs(uint callback, PlainTdu tdu)
    {
        var value = Codec.ParseSync(tdu, Instance.Warehouse);

        var resourceLink = (string)value;

        Action<IResource> queryCallback = (r) =>
        {
            if (r == null)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            if (!TryApplyManagers(
                    null,
                    r,
                    ActionType.ViewTypeDef,
                    callback,
                    ErrorType.Management,
                    ExceptionCode.NotAllowed,
                    out _))
                return;

            // make sure the resource is a local type def.
            if (r.Instance.Definition is LocalTypeDef localTypeDef)
            {
                // A well-known definition needs no fetch and is left out (docs/tensor-quantized.md).
                var typeDefs = LocalTypeDef.GetDependencies(localTypeDef, Instance.Warehouse)
                    .Where(x => !WellKnownTypeDefs.IsWellKnown(x.Id))
                    .ToArray();
                // Send
                // Cast reference-type arrays to object so C# does not expand
                // them into SendReply's params object[] argument. The array is
                // one protocol value, not N reply arguments.
                SendReply(EpPacketReply.Completed, callback,
                    (object)typeDefs.Select(x => x.Compose(this)).ToArray());
            }
            else
            {
                // @TODO: Add support for remote type defs
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotSupported);
            }
        };

        if (Server?.EntryPoint != null)
            Server.EntryPoint.Query(resourceLink, this).Then(queryCallback);
        else
            Instance.Warehouse.Query(resourceLink).Then(queryCallback);
    }

    void EpRequestTypeDefIdsByNames(uint callback, PlainTdu tdu)
    {
        var value = Codec.ParseSync(tdu, Instance.Warehouse);

        // A one-element list used to arrive as a bare string (the client spread the array into
        // the request arguments), which made the cast below fail and left the request unanswered.
        var classNames = value switch
        {
            string single => new[] { single },
            string[] list => list,
            IEnumerable<object> sequence => sequence.Select(x => (string)x).ToArray(),
            _ => throw new InvalidCastException("TypeDefIdsByNames expects a list of class names."),
        };

        var typeDefs = new List<TypeDef>();

        foreach (var className in classNames)
        {
            //@TODO: need to search in remoteTypeDefs as well  
            var typeDef = Instance.Warehouse.GetLocalTypeDefByName(className);
            if (typeDef != null)
                typeDefs.Add(typeDef);
        }

        if (typeDefs.Count > 0)
        {
            var managers = typeDefs
                .SelectMany(ResolveTypeDefManagers);

            if (!TryApplyManagers(
                    null,
                    null,
                    ActionType.ViewTypeDef,
                    callback,
                    ErrorType.Management,
                    ExceptionCode.NotAllowed,
                    out _,
                    managers))
                return;

            SendReply(EpPacketReply.Completed, callback, typeDefs.Select(typeDef => typeDef.ServedId).ToArray());
        }
        else
        {
            // reply failed
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.TypeDefNotFound);
        }
    }

    void EpRequestTypeDefById(uint callback, PlainTdu tdu)
    {

        var value = Codec.ParseSync(tdu, Instance.Warehouse);

        // TypeDef identifiers are 64-bit stable hashes. Generated definitions
        // often happened to fit in UInt32, which hid this truncation until a
        // dynamic resource published a full-width identifier.
        var typeId = Convert.ToUInt64(value);

        var t = Instance.Warehouse.GetLocalTypeDefById(typeId);

        if (t != null)
        {
            var managers = ResolveTypeDefManagers(t);
            if (!TryApplyManagers(
                    null,
                    null,
                    ActionType.ViewTypeDef,
                    callback,
                    ErrorType.Management,
                    ExceptionCode.NotAllowed,
                    out _,
                    managers))
                return;

            SendReply(EpPacketReply.Completed, callback, t.Compose(this));
        }
        else
        {
            // reply failed
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.TypeDefNotFound);
        }
    }



    // Validates a client's cached definitions by name and signature, answering with only the
    // differences. See docs/typedef-sync.md.
    void EpRequestSyncTypeDefs(uint callback, PlainTdu tdu)
    {
        try
        {
            var value = Codec.ParseSync(tdu, Instance.Warehouse);
            var items = value switch
            {
                null => Array.Empty<object>(),
                IEnumerable<object> list => list.ToArray(),
                IEnumerable sequence when value is not string && value is not byte[] =>
                    sequence.Cast<object>().ToArray(),
                _ => throw new InvalidCastException("SyncTypeDefs expects a list of cache entries."),
            };

            // A cache larger than the whole registry is not a cache.
            if (items.Length > 65536)
                throw new InvalidOperationException("The TypeDef cache list is too large.");

            var result = new TypeDefSyncInfo
            {
                Moved = new List<TypeDefIdMove>(),
                Removed = new List<ulong>(),
                Updated = new List<TypeDefUpdate>(),
            };

            foreach (var item in items)
            {
                var entry = Codec.ParseIndexedType<TypeDefCacheEntry>(item);

                // A well-known definition is never cached or synced: an entry for one is removed.
                if (WellKnownTypeDefs.IsWellKnown(entry.Id))
                {
                    result.Removed.Add(entry.Id);
                    continue;
                }

                var served = Instance.Warehouse.FindServedTypeDefByName(entry.Name);

                if (served == null || !IsTypeDefViewAllowed(served))
                {
                    result.Removed.Add(entry.Id);
                    continue;
                }

                if (served.Signature == entry.Signature)
                {
                    if (served.Id != entry.Id)
                        result.Moved.Add(new TypeDefIdMove { OldId = entry.Id, NewId = served.Id });
                    continue;
                }

                result.Updated.Add(new TypeDefUpdate
                {
                    OldId = entry.Id,
                    NewId = served.Id,
                    Definition = served.Compose(this),
                });
            }

            SendReply(EpPacketReply.Completed, callback, result);
        }
        catch (Exception ex)
        {
            Global.Log(ex);
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError);
        }
    }

    // Same permission as TypeDefById, evaluated without replying so a batch can drop single entries.
    bool IsTypeDefViewAllowed(TypeDef typeDef)
    {
        try
        {
            var context = new ResourceManagerContext(
                Instance.Warehouse,
                this,
                _session,
                null,
                null,
                ActionType.ViewTypeDef,
                this,
                null);

            return Instance.Warehouse.EvaluateManagers(context, ResolveTypeDefManagers(typeDef)).IsAllowed;
        }
        catch (Exception ex)
        {
            Global.Log(ex);
            return false;
        }
    }

    void EpRequestTypeDefByResourceId(uint callback, PlainTdu tdu)
    {

        var value = Codec.ParseSync(tdu, Instance.Warehouse);

        var resourceId = Convert.ToUInt32(value);

        Instance.Warehouse.GetById(resourceId).Then((r) =>
        {
            if (r != null)
            {
                if (!TryApplyManagers(
                        null,
                        r,
                        ActionType.ViewTypeDef,
                        callback,
                        ErrorType.Management,
                        ExceptionCode.NotAllowed,
                        out _))
                    return;

                SendReply(EpPacketReply.Completed, callback, r.Instance.Definition.Compose(this));
            }
            else
            {
                // reply failed
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
            }
        });
    }



    void EpRequestGetResourceIdByLink(uint callback, PlainTdu tdu)
    {
        var parsed = Codec.ParseSync(tdu, Instance.Warehouse);
        var resourceLink = (string)parsed;

        Action<IResource> queryCallback = (r) =>
        {
            if (r == null)
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
            else
            {
                if (!TryApplyManagers(
                        null,
                        r,
                        ActionType.Attach,
                        callback,
                        ErrorType.Management,
                        ExceptionCode.ResourceNotFound,
                        out _))
                    return;

                // Only the id — this opcode resolves a link to an identity,
                // it does not attach. (A resource reference in a reply would
                // auto-attach on decode, which is not what a bare id lookup
                // should do — see Get(string) for the real attach step.)
                SendReply(EpPacketReply.Completed, callback, r.Instance.Id);
            }
        };

        if (Server?.EntryPoint != null)
            Server.EntryPoint.Query(resourceLink, this).Then(queryCallback);
        else
            Instance.Warehouse.Query(resourceLink).Then(queryCallback);

    }

    void EpRequestQueryResources(uint callback, PlainTdu tdu)
    {
        var parsed = Codec.ParseSync(tdu, Instance.Warehouse);

        var resourceLink = (string)parsed;

        Action<IResource> queryCallback = (r) =>
        {
            if (r == null)
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
            else
            {
                if (!TryApplyManagers(
                        null,
                        r,
                        ActionType.Attach,
                        callback,
                        ErrorType.Management,
                        ExceptionCode.NotAllowed,
                        out _))
                    return;

                r.Instance.Children<IResource>().Then(children =>
                {
                    var list = children
                        .Where(x => IsOperationAllowed(x, null, ActionType.Attach))
                        .ToArray();
                    // IResource[] is covariant with object[]; without this
                    // cast a one-child Query becomes one bare resource on the
                    // wire instead of a ResourceList.
                    SendReply(EpPacketReply.Completed, callback, (object)list);
                }).Error(e =>
                {
                    SendError(e.Type, callback, (ushort)e.Code, e.Message);
                });
            }
        };

        if (Server?.EntryPoint != null)
            Server.EntryPoint.Query(resourceLink, this)
                             .Then(queryCallback)
                             .Error(e => SendError(e.Type, callback, (ushort)e.Code, e.Message));
        else
            Instance.Warehouse.Query(resourceLink)
                             .Then(queryCallback)
                             .Error(e => SendError(e.Type, callback, (ushort)e.Code, e.Message));
    }

    void EpRequestResourceAttribute(uint callback, uint resourceId)
    {

    }


    private Tuple<ushort, string> SummerizeException(Exception ex)
    {
        var failed = ex;
        ex = ex.InnerException != null ? ex.InnerException : ex;

        var code = (ExceptionLevel & ExceptionLevel.Code) == 0 ? 0 : ex is AsyncException ae ? ae.Code : 0;
        var msg = (ExceptionLevel & ExceptionLevel.Message) == 0 ? PublicMessageOf(failed) : ex.Message ?? "";
        var source = (ExceptionLevel & ExceptionLevel.Source) == 0 ? "" : ex.Source ?? "";
        var trace = (ExceptionLevel & ExceptionLevel.Trace) == 0 ? "" : ex.StackTrace ?? "";

        // Only what ExceptionLevel allows, without separators around parts it leaves out.
        var text = source.Length > 0 ? $"{source}: {msg}" : msg;
        if (trace.Length > 0)
            text = text.Length > 0 ? text + "\n" + trace : trace;

        return new Tuple<ushort, string>((ushort)code, text);
    }

    /// <summary>
    /// The text <see cref="PublicErrorMessage"/> lets the peer read of an error whose message
    /// <c>ExceptionLevel</c> leaves out, without the wrappers reflection and an
    /// <see cref="AsyncReply"/> chain put around it; empty when it names none.
    /// </summary>
    string PublicMessageOf(Exception ex)
    {
        if (PublicErrorMessage is not { } name)
            return "";

        if (ex is TargetInvocationException { InnerException: { } invoked })
            ex = invoked;

        try
        {
            return name(Leases.Unwrap(ex)) ?? "";
        }
        catch (Exception failure)
        {
            Global.Log("EpConnection", LogType.Error, $"PublicErrorMessage failed: {failure}");
            return "";
        }
    }

    /// <summary>
    /// What a call is answered when its function failed (docs/serving.md, "Decisions", 2). An
    /// <see cref="AsyncException"/> the function raised itself, one with no inner exception, keeps
    /// its code and its message alone, with no source and no stack trace; <c>ExceptionLevel</c>
    /// still hides the code or the message. Any other error is summarized as before.
    /// <c>Raised</c> says which of the two it was.
    /// </summary>
    (ushort Code, string Message, bool Raised) SummarizeFunctionError(Exception ex)
    {
        if (RaisedByFunction(ex) is { } raised)
            return ((ExceptionLevel & ExceptionLevel.Code) == 0 ? (ushort)0 : (ushort)raised.Code,
                (ExceptionLevel & ExceptionLevel.Message) == 0 ? PublicMessageOf(raised) : raised.Message,
                true);

        var (code, message) = SummerizeException(ex);
        return (code, message, false);
    }

    /// <summary>
    /// The <see cref="AsyncException"/> a function raised itself, without the wrappers that
    /// reflection and an <see cref="AsyncReply"/> chain put around it; null for any other error.
    /// An <see cref="AsyncReply"/> wraps every failure in an <see cref="AsyncException"/> that
    /// has the failure as its inner exception, so one with none was raised as it is.
    /// </summary>
    static AsyncException RaisedByFunction(Exception ex)
    {
        if (ex is TargetInvocationException { InnerException: { } invoked })
            ex = invoked;

        ex = Leases.Unwrap(ex);

        return ex is AsyncException { InnerException: null } raised ? raised : null;
    }


    /// <summary>
    /// Reads the target of a call request (docs/tensor-arguments.md, "Call requests"):
    /// <c>ResourceId</c> and <c>Index</c>, <c>TypeId</c> and <c>Index</c>, or <c>Name</c>.
    /// <c>Arguments</c> and <c>Leases</c> are read by <see cref="ReadCallArguments"/>, once the
    /// target is resolved and the managers have passed, as this node always did ("Node", step 1).
    /// A value that cannot be read is answered <c>ParseError</c>. The <c>Deadline</c> of the
    /// request starts here (docs/call-deadline.md, "Node"). <paramref name="then"/> runs
    /// with what was read, and does not run when the request was answered here.
    /// </summary>
    void ReadCall(uint callback, PlainTdu tdu, EpPacketRequest action, ServedDeadline deadline, Action<CallTargetRead> then)
    {
        AsyncReply<CallTargetRead> reading;

        try
        {
            reading = Leases.ReadCallTarget(tdu.Data, tdu.TduOffset, tdu.Ends, Leases.CallTargetCount(action),
                new CallReadOptions { SenderParity = PeerLeaseParity, Connection = this });
        }
        catch (Exception ex)
        {
            CallReadFailed(callback, ex, deadline);
            return;
        }

        reading.Then(call =>
        {
            if (call.Deadline is int milliseconds && !IgnoreDeadlines)
                deadline.Start(milliseconds);

            // Answered at its deadline, or cancelled while it was read (docs/call-deadline.md, "Cancel").
            if (deadline.Passed)
                return;

            try
            {
                then(call);
            }
            catch (Exception ex)
            {
                // A target of the wrong type.
                CallReadFailed(callback, ex, deadline);
            }
        }).Error(ex => CallReadFailed(callback, ex, deadline));
    }

    /// <summary>
    /// The deadline of a call being read off the connection, whose clock runs from now on. A call
    /// whose connection closed first is not answered at it. The call is in progress, and can be
    /// cancelled, until it is answered or ends (docs/call-deadline.md, "Cancel").
    /// </summary>
    ServedDeadline ArrivedCall(uint callback, object session)
    {
        // Null, with the call answered, when the connection has as many in progress as it may.
        var limit = ParsingWarehouse?.Configuration.Connections.MaximumCallsPerConnection ?? 0;
        if (limit > 0)
        {
            bool full;
            lock (_invocationsLock)
                full = _servedCalls.Count >= limit && !_servedCalls.ContainsKey(callback);
            if (full)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.RateLimitExceeded,
                    $"This connection has {limit} calls in progress, which is the most it may have.");
                return null;
            }
        }

        ServedDeadline deadline = null;
        deadline = new ServedDeadline(_receivedAt, error =>
        {
            if (!LeaseTables.IsSession(session))
                return;

            try
            {
                SendError(error.Type, callback, (ushort)error.Code, error.Message);
            }
            catch
            {
                // The connection is gone, and the request with it.
            }
        }, () => ForgetServedCall(callback, deadline));

        lock (_invocationsLock)
            _servedCalls[callback] = deadline;

        return deadline;
    }

    /// <summary>
    /// The call <paramref name="callback"/> is no longer in progress; when <paramref name="expected"/>
    /// is given, only if it is still that call.
    /// </summary>
    void ForgetServedCall(uint callback, ServedDeadline expected)
    {
        lock (_invocationsLock)
            if (_servedCalls.TryGetValue(callback, out var served)
                && (expected == null || ReferenceEquals(served, expected)))
                _servedCalls.Remove(callback);
    }

    ServedDeadline GetServedCall(uint callback)
    {
        lock (_invocationsLock)
            return _servedCalls.TryGetValue(callback, out var served) ? served : null;
    }

    /// <summary>
    /// Reads the <c>Arguments</c> of a call, in either form, with a <see cref="LeaseRef"/> where a
    /// head is, and its <c>Leases</c>, and binds them (<see cref="BindCall"/>). A value that
    /// breaks a rule, or cannot be decoded, is answered <c>ParseError</c>; an inline value above
    /// this side's limits <c>ParserLimitExceeded</c>. <paramref name="then"/> runs with the
    /// arguments and what ends with the call, and does not run when the request was answered
    /// here.
    /// </summary>
    void ReadCallArguments(uint callback, CallTargetRead call, FunctionDef ft, bool relay, object session,
        ServedDeadline deadline, Action<object, ServedCall> then)
    {
        AsyncReply<CallRequestRead> reading;

        try
        {
            reading = Leases.ReadCallArguments(call);
        }
        catch (Exception ex)
        {
            CallReadFailed(callback, ex, deadline);
            return;
        }

        reading.Then(read =>
        {
            // un hold the socket to send data immediately
            this.Socket?.Unhold();

            ServeCall(callback, ft, read, relay, session, deadline, then);
        }).Error(ex => CallReadFailed(callback, ex, deadline));
    }

    void CallReadFailed(uint callback, Exception exception, ServedDeadline deadline)
    {
        var error = Leases.Unwrap(exception);

        SendCallError(deadline, ErrorType.Management, callback,
            (ushort)(error is ParserLimitException ? ExceptionCode.ParserLimitExceeded : ExceptionCode.ParseError),
            error.Message);
    }

    void EpRequestProcedureCall(uint callback, PlainTdu tdu)
    {
        // The session the call arrived on: its ids mean nothing in the next one.
        var session = LeaseTables.SessionToken;
        var deadline = ArrivedCall(callback, session);
        if (deadline == null)
            return;

        ReadCall(callback, tdu, EpPacketRequest.ProcedureCall, deadline, read =>
        {
            var procedureCall = (string)read.Target[0];

            if (Server == null)
            {
                SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.NotSupported);
                return;
            }

            var call = Server.Calls[procedureCall];

            if (call == null)
            {
                SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.MethodNotFound);
                return;
            }

            if (!TryApplyManagers(
                    call.Value.Definition,
                    call.Value.Delegate.Target as IResource,
                    ActionType.Execute,
                    callback,
                    ErrorType.Management,
                    ExceptionCode.InvokeDenied,
                    out var managerDelay,
                    supportsDelay: true,
                    deadline: deadline))
                return;

            ReadCallArguments(callback, read, call.Value.Definition, false, session, deadline, (arguments, served) =>
                InvokeFunction(call.Value.Definition, callback, arguments, EpPacketRequest.ProcedureCall, managerDelay,
                    served, call.Value.Delegate.Target));
        });
    }

    void EpRequestStaticCall(uint callback, PlainTdu tdu)
    {
        // The session the call arrived on: its ids mean nothing in the next one.
        var session = LeaseTables.SessionToken;
        var deadline = ArrivedCall(callback, session);
        if (deadline == null)
            return;

        ReadCall(callback, tdu, EpPacketRequest.StaticCall, deadline, read =>
        {
            var typeId = Convert.ToUInt64(read.Target[0]);
            var index = Convert.ToUInt16(read.Target[1]);

            var typeDef = Instance.Warehouse.GetLocalTypeDefById(typeId);

            if (typeDef == null)
            {
                SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.TypeDefNotFound);
                return;
            }

            var fd = typeDef.GetFunctionDefByIndex(index);

            if (fd == null)
            {
                // no function at this index
                SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.MethodNotFound);
                return;
            }

            // A type of another node that this one relays: its static functions run there.
            if (typeDef is RemoteTypeDef relayedType)
            {
                var remote = fd.IsStatic ? RelayedResourceOf(relayedType) : null;

                if (remote == null)
                {
                    SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.MethodNotFound);
                    return;
                }

                if (!TryApplyManagers(
                        fd,
                        remote,
                        ActionType.Execute,
                        callback,
                        ErrorType.Management,
                        ExceptionCode.InvokeDenied,
                        out var relayDelay,
                        supportsDelay: true,
                        deadline: deadline))
                    return;

                ReadCallArguments(callback, read, fd, true, session, deadline, (arguments, served) =>
                    RelayCall(remote, fd, callback, arguments, relayDelay, served, deadline));
                return;
            }

            var fi = fd.MethodInfo;

            if (fi == null)
            {
                // ft found, fi not found, this should never happen
                SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.MethodNotFound);
                return;
            }

            if (!TryApplyManagers(
                    fd,
                    null,
                    ActionType.Execute,
                    callback,
                    ErrorType.Management,
                    ExceptionCode.InvokeDenied,
                    out var managerDelay,
                    supportsDelay: true,
                    deadline: deadline))
                return;

            ReadCallArguments(callback, read, fd, false, session, deadline, (arguments, served) =>
                InvokeFunction(fd, callback, arguments, EpPacketRequest.StaticCall, managerDelay, served, null));
        });
    }

    void EpRequestInvokeFunction(uint callback, PlainTdu tdu)
    {
        // The session the call arrived on: its ids mean nothing in the next one.
        var session = LeaseTables.SessionToken;
        var deadline = ArrivedCall(callback, session);
        if (deadline == null)
            return;

        ReadCall(callback, tdu, EpPacketRequest.InvokeFunction, deadline, read =>
        {
            var resourceId = Convert.ToUInt32(read.Target[0]);
            var index = Convert.ToUInt16(read.Target[1]);

            Instance.Warehouse.GetById(resourceId).Then((r) =>
            {
                if (r == null)
                {
                    // no resource with this id
                    SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                    return;
                }

                var ft = r.Instance.Definition.GetFunctionDefByIndex(index);

                if (ft == null)
                {
                    // no function at this index
                    SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.MethodNotFound);
                    return;
                }

                if (!TryApplyManagers(
                        ft,
                        r,
                        ActionType.Execute,
                        callback,
                        ErrorType.Management,
                        ExceptionCode.InvokeDenied,
                        out var managerDelay,
                        supportsDelay: true,
                        deadline: deadline))
                    return;

                // A relay keeps leased arguments as handles and forwards them
                // (docs/tensor-arguments.md, "Relay").
                var relay = r is EpResource;

                ReadCallArguments(callback, read, ft, relay, session, deadline, (arguments, served) =>
                {
                    if (r is EpResource remote)
                    {
                        RelayCall(remote, ft, callback, arguments, managerDelay, served, deadline);
                    }
                    else if (r is IDynamicResourceFunctionHandler dynamicHandler)
                    {
                        InvokeDynamicFunction(dynamicHandler, r, ft, callback, arguments, managerDelay, served);
                    }
                    else
                    {
                        InvokeFunction(ft, callback, arguments, EpPacketRequest.InvokeFunction, managerDelay, served, r);
                    }
                });
            }).Error(x =>
            {
                var summary = SummerizeException(x);
                SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.ParseError, summary.Item2);
            });
        });
    }

    /// <summary>
    /// Sends a call of a relayed resource on to the next node, and its answer back
    /// (docs/tensor-arguments.md, "Relay"). A static function goes on as a <c>StaticCall</c>.
    /// </summary>
    void RelayCall(EpResource remote, FunctionDef ft, uint callback, object arguments, TimeSpan managerDelay,
        ServedCall served, ServedDeadline deadline)
    {
        ExecuteRateControlled(callback, managerDelay, () =>
        {
            // With less than a millisecond left there is nothing to send on.
            var timeLeft = deadline.TimeLeft;
            if (timeLeft < TimeSpan.FromMilliseconds(1))
                deadline.Pass();

            if (deadline.Passed)
            {
                served.End();
                return;
            }

            AsyncReply rt;
            try
            {
                rt = remote._Invoke(ft.Index, arguments, new EpCallOptions
                {
                    Leased = true,
                    Forward = true,
                    CountAgainst = this,
                    Deadline = timeLeft,
                    CancellationToken = RelayCancel(deadline),
                    StreamCreated = stream => RelayStream(ft, callback, remote, stream, served),
                    ChunkReceived = chunk => RelayChunk(callback, chunk, served),
                });
            }
            catch (Exception ex)
            {
                ReleaseForwarded(arguments, served);
                SendCallFailure(callback, ex, served);
                return;
            }

            if (rt is AsyncStreamReply)
            {
                // RelayStream answers the call.
            }
            else if (rt != null)
            {
                rt.Then(res => SendCallResult(ft, callback, res, served))
                  .Error(ex => SendCallFailure(callback, ex, served));
            }
            else
            {
                // function not found on a distributed object
                served.End();
                SendCallError(deadline, ErrorType.Management, callback, (ushort)ExceptionCode.MethodNotFound);
            }
        }, served.End, deadline);
    }

    /// <summary>
    /// Passes on a chunk of a relayed call that is not a stream. One the client cannot be sent is
    /// answered with its error, and what comes after it is dropped, as at the node that runs the
    /// function (<see cref="SendCallChunk"/>).
    /// </summary>
    void RelayChunk(uint callback, object chunk, ServedCall served)
    {
        if (!Answers(served))
            return;

        try
        {
            served.Deadline.SendPart(() => SendCallChunk(callback, chunk, served));
        }
        catch (Exception ex)
        {
            SendCallFailure(callback, ex, served);
        }
    }

    /// <summary>
    /// The resource through which a <c>StaticCall</c> for a type of another node is sent on, or null
    /// when this node relays none of that type. Its managers decide, as they do for an
    /// <c>InvokeFunction</c> of the same function: one the caller is attached to when there is one,
    /// which is where a proxy has the type id from, and one that is connected before one that is not.
    /// </summary>
    EpResource RelayedResourceOf(RemoteTypeDef typeDef)
    {
        var candidates = Instance.Warehouse.Resources
            .Select(reference => reference.TryGetTarget(out var resource) ? resource as EpResource : null)
            .Where(resource => resource?.Instance?.Definition is RemoteTypeDef definition
                && (ReferenceEquals(definition, typeDef)
                    || (typeDef.ServedId != 0 && definition.ServedId == typeDef.ServedId)))
            .ToList();

        lock (_subscriptionsLock)
            return candidates
                .OrderByDescending(resource => _subscriptions.ContainsKey(resource))
                .ThenByDescending(resource => resource.Status is ResourceStatus.Attached or ResourceStatus.Published)
                .ThenBy(resource => resource.Instance.Id)
                .FirstOrDefault();
    }

    /// <summary>
    /// What cancels the call a relay sends on: a cancel of the call it serves, and nothing else. At
    /// its deadline the next node has a deadline of its own, and the end of a stream is not a cancel
    /// (docs/call-deadline.md, "Cancel").
    /// </summary>
    static System.Threading.CancellationToken RelayCancel(ServedDeadline deadline)
    {
        var cancel = new System.Threading.CancellationTokenSource();
        deadline.WhenPassed(() =>
        {
            if (deadline.Cancelled)
                cancel.Cancel();
        });
        return cancel.Token;
    }

    /// <summary>
    /// Passes a stream of the next node on (docs/call-deadline.md, "Streams through a relay"): its
    /// <c>Stream</c> reply, its items and its end as they come, and an error as it is. What the
    /// client asks of the execution, <c>PullStream</c>, <c>HaltExecution</c>,
    /// <c>ResumeExecution</c> and <c>TerminateExecution</c>, is asked of the next node. Nothing is
    /// held here. Called before the call is sent on.
    /// </summary>
    void RelayStream(FunctionDef ft, uint callback, EpResource remote, AsyncStreamReply upstream, ServedCall served)
    {
        const int failed = 2, begun = 1, waiting = 0;
        var state = waiting;

        var context = new InvocationContext(this, callback) { Call = served, Upstream = upstream };
        context.BindOperation(remote, ft);
        context.BindDeadline(served.Deadline);

        bool Begin()
        {
            if (Interlocked.CompareExchange(ref state, begun, waiting) != waiting)
                return false;

            // Never after the answer of its deadline or of a cancel, nor for a client that has gone.
            var open = false;
            served.Deadline.SendPart(() =>
            {
                open = !served.IsAnswered && Answers(served);
                if (open)
                    context.InitializeStream(ft.StreamMode, ft.Pausable);
            });

            if (!open)
            {
                context.TerminateUpstream();
                served.End();
                return false;
            }

            // The argument leases of a streamed call end with the stream.
            context.WhenEnded(served.End);
            RegisterInvocation(callback, context, served.Deadline);
            served.Deadline.SendPart(() => StartStream(callback, context));

            // What ended it meanwhile, on another thread, did not find it registered.
            if (upstream.GetStreamException() is { } error)
                FailInvocation(callback, context, error);
            else if (!Answers(served) && TakeInvocation(callback, context, out _))
                _ = TerminateQuietly(context);

            return true;
        }

        upstream.StartedByPeer = () => Begin();

        upstream.CompletedByPeer = () =>
        {
            if (Volatile.Read(ref state) == begun || Begin())
                CompleteInvocation(callback, context);
        };

        upstream.Chunk(value =>
        {
            if (Volatile.Read(ref state) != begun || context.Ended)
                return;

            try
            {
                context.Chunk(value);
            }
            catch (Exception ex)
            {
                // An item the client cannot be sent ends the stream, at the next node too.
                FailInvocation(callback, context, ex);
            }
        });

        upstream.Error(ex =>
        {
            if (Interlocked.CompareExchange(ref state, failed, waiting) == waiting)
                SendCallFailure(callback, ex, served);
            else
                FailInvocation(callback, context, ex);
        });
    }

    /// <summary>
    /// Sends a request about a relayed stream on to the next node, and its answer back as it is. A
    /// refusal there is an answer to the request and does not end the stream.
    /// </summary>
    async void RelayStreamRequest(uint callback, TimeSpan delay, Func<AsyncReply> request)
    {
        void Refuse(Exception exception)
        {
            if (Leases.Unwrap(exception) is AsyncException upstream)
            {
                SendError(upstream.Type, callback, (ushort)upstream.Code, upstream.Message);
                return;
            }

            var (code, message) = SummerizeException(exception);
            SendError(ErrorType.Exception, callback, code, message);
        }

        try
        {
            // Without a delay the requests of the client go on in their order.
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay).ConfigureAwait(false);

            request().Then(_ => SendReply(EpPacketReply.Completed, callback)).Error(Refuse);
        }
        catch (Exception ex)
        {
            Refuse(ex);
        }
    }

    void InvokeDynamicFunction(
        IDynamicResourceFunctionHandler handler,
        IResource resource,
        FunctionDef function,
        uint callback,
        object arguments,
        TimeSpan managerDelay,
        ServedCall served)
    {
        ExecuteRateControlled(callback, managerDelay, () =>
        {
            // Immediately before the function runs.
            if (served.Deadline.Check())
            {
                served.End();
                return;
            }

            var context = new InvocationContext(this, callback) { Call = served };
            context.BindOperation(resource, function);
            context.BindDeadline(served.Deadline);
            try
            {
                var reply = handler.InvokeResourceFunctionAsync(function.Index, arguments, context);
                if (reply == null)
                {
                    served.End();

                    // A chunk the peer refused has answered the call already.
                    if (served.TryAnswer())
                        SendCallError(served.Deadline, ErrorType.Management, callback, (ushort)ExceptionCode.MethodNotFound);
                    return;
                }

                reply.Then(result => SendCallResult(function, callback, result, served))
                    .Error(exception => SendCallFailure(callback, exception, served));
            }
            catch (Exception exception)
            {
                SendCallFailure(callback, exception, served);
            }
        }, served.End, served.Deadline);
    }



    void InvokeFunction(
        FunctionDef ft,
        uint callback,
        object arguments,
        EpPacketRequest actionType,
        TimeSpan managerDelay,
        ServedCall served,
        object target = null)
    {
        ExecuteRateControlled(
            callback,
            managerDelay,
            () => InvokeFunctionCore(ft, callback, arguments, actionType, served, target),
            served.End,
            served.Deadline);
    }

    /// <summary>
    /// Checks the tensors among the arguments of a call against the declared argument types.
    /// <paramref name="arguments"/> is in any of the forms a call takes: a map by argument index,
    /// an array in declaration order, or a single first argument. Returns the reason for the
    /// first one that is not accepted, or null.
    /// </summary>
    internal static string DescribeArgumentMismatch(FunctionDef ft, object arguments)
    {
        var declared = ft?.Arguments;
        if (declared == null || declared.Length == 0)
            return null;

        string Check(int index, object value)
        {
            if (index < 0 || index >= declared.Length)
                return null;

            var mismatch = TruTensor.DescribeMismatch(declared[index].Type, value);
            return mismatch == null
                ? null
                : $"Argument `{declared[index].Name}` of `{ft.Name}` {mismatch}";
        }

        if (arguments is Map<byte, object> indexed)
        {
            foreach (var kv in indexed)
            {
                var mismatch = Check(kv.Key, kv.Value);
                if (mismatch != null)
                    return mismatch;
            }

            return null;
        }

        if (arguments is object[] array)
        {
            for (var i = 0; i < array.Length; i++)
            {
                var mismatch = Check(i, array[i]);
                if (mismatch != null)
                    return mismatch;
            }

            return null;
        }

        return Check(0, arguments);
    }

    /// <summary>
    /// Checks bound arguments against the <see cref="MaximumBytesAttribute"/> of their parameters:
    /// a tensor or a ragged value sent inline, which a lease parameter receives as a handle that
    /// holds no lease. The binder cannot tell such a handle from one over this side's own lease
    /// returned to it, so the maximum holds for both: it is the most the function accepts. A
    /// leased argument was checked from its head before any read. Returns the reason, in the
    /// words of the head's check, or null.
    /// </summary>
    internal static string DescribeArgumentAboveMaximum(FunctionDef ft, object[] args)
    {
        var declared = ft?.Arguments;
        if (declared == null || args == null)
            return null;

        for (var i = 0; i < declared.Length && i < args.Length; i++)
        {
            var maximum = declared[i].ParameterInfo?.GetCustomAttribute<MaximumBytesAttribute>(true)?.Bytes ?? 0;
            if (maximum <= 0)
                continue;

            TensorHead head;
            switch (args[i])
            {
                case Tensor tensor when tensor.ByteLength > maximum:
                    head = TensorHead.Of(tensor);
                    break;
                case RaggedTensor ragged when ragged.ElementBytes > maximum:
                    head = TensorHead.Of(ragged);
                    break;
                case TensorLease { IsLocal: true } local when local.Head.ByteLength > maximum:
                    head = local.Head;
                    break;
                default:
                    continue;
            }

            return $"Argument `{declared[i].Name}` of `{ft.Name}` is declared at most {maximum} bytes " +
                   $"and cannot hold {head} ({head.ByteLength} bytes).";
        }

        return null;
    }

    /// <summary>
    /// The top-level <c>QuantizedTensor</c> arguments of a call checked by their own rules
    /// (docs/tensor-quantized.md, "Validation"), in any of the forms a call takes. A record nested
    /// in another value is not checked.
    /// </summary>
    /// <returns>The refusal of the first argument that breaks a rule, or null.</returns>
    internal static AsyncException QuantizedArgumentsRefusal(object arguments)
    {
        if (arguments is Map<byte, object> indexed)
        {
            foreach (var kv in indexed)
                if (QuantizedTensor.RefusalOf(kv.Value) is AsyncException refused)
                    return refused;

            return null;
        }

        if (arguments is object[] array)
        {
            foreach (var value in array)
                if (QuantizedTensor.RefusalOf(value) is AsyncException refused)
                    return refused;

            return null;
        }

        return QuantizedTensor.RefusalOf(arguments);
    }

    /// <summary>
    /// Throws the rule's message for the first top-level <c>QuantizedTensor</c> argument that
    /// breaks a rule of its own (docs/tensor-quantized.md, "Validation").
    /// </summary>
    /// <exception cref="QuantizedTensorException">The rule's message.</exception>
    internal static void RefuseQuantizedArguments(object arguments)
    {
        if (QuantizedArgumentsRefusal(arguments) is AsyncException refused)
            throw (QuantizedTensorException)refused.InnerException;
    }

    /// <summary>
    /// Gives the arguments of an outgoing call the form their declarations have on the wire (see
    /// <see cref="TensorCaster.ConformToDeclared"/>). The caller's collection is left untouched:
    /// a copy is made when an argument changes.
    /// </summary>
    internal static object ConformArguments(FunctionDef ft, object arguments)
    {
        var declared = ft?.Arguments;
        if (declared == null || declared.Length == 0 || arguments == null)
            return arguments;

        object Conform(int index, object value)
            => index >= 0 && index < declared.Length
                ? TensorCaster.ConformToDeclared(declared[index].Type, value)
                : value;

        if (arguments is Map<byte, object> indexed)
        {
            Map<byte, object> copy = null;

            foreach (var kv in indexed)
            {
                var conformed = Conform(kv.Key, kv.Value);

                if (ReferenceEquals(conformed, kv.Value))
                    continue;

                if (copy == null)
                {
                    copy = new Map<byte, object>();
                    foreach (var entry in indexed)
                        copy[entry.Key] = entry.Value;
                }

                copy[kv.Key] = conformed;
            }

            return copy ?? arguments;
        }

        if (arguments is object[] array)
        {
            object[] copy = null;

            for (var i = 0; i < array.Length; i++)
            {
                var conformed = Conform(i, array[i]);

                if (ReferenceEquals(conformed, array[i]))
                    continue;

                copy ??= (object[])array.Clone();
                copy[i] = conformed;
            }

            return copy ?? arguments;
        }

        return Conform(0, arguments);
    }

    void InvokeFunctionCore(FunctionDef ft, uint callback, object arguments, EpPacketRequest actionType,
        ServedCall served, object target = null)
    {
        object[] args;
        InvocationContext context;

        try
        {
            args = BindArguments(ft, callback, arguments, served.Deadline, out context);
        }
        catch (Exception ex)
        {
            // A value that does not convert to the declared type is the caller's mistake. It is
            // answered like any other failure of the call, not left for the caller to time out.
            served.End();
            SendCallError(
                served.Deadline,
                ErrorType.Exception,
                callback,
                (ushort)ExceptionCode.RuntimeException,
                $"Cannot bind the arguments of `{ft.Name}`: {ex.Message}");
            return;
        }

        // Arguments are bound by position, so the first ft.Arguments.Length entries of args line
        // up with the declarations; a trailing connection or context is not among them.
        var argumentMismatch = DescribeArgumentMismatch(ft, args);
        if (argumentMismatch != null)
        {
            served.End();
            SendCallError(served.Deadline, ErrorType.Exception, callback, (ushort)ExceptionCode.RuntimeException,
                argumentMismatch);
            return;
        }

        // A declared maximum holds for an argument sent inline too, not only for a head: the
        // parser's limits are the connection's, the maximum is the function's
        // (docs/file-transfer.md, "Decisions made in the .NET implementation").
        var aboveMaximum = DescribeArgumentAboveMaximum(ft, args);
        if (aboveMaximum != null)
        {
            served.End();
            SendCallError(served.Deadline, ErrorType.Management, callback, (ushort)ExceptionCode.ParserLimitExceeded,
                aboveMaximum);
            return;
        }

        // Immediately before the function runs.
        if (served.Deadline.Check())
        {
            served.End();
            return;
        }

        object rt;

        if (context != null)
        {
            context.BindOperation(target as IResource, ft);
            context.Call = served;
        }

        try
        {
            rt = ft.MethodInfo.Invoke(target, args);
        }
        catch (Exception ex)
        {
            // The answer carries what ExceptionLevel allows of the error and never the arguments,
            // which are the caller's own and may hold secrets; the full error is logged here.
            var (code, msg, _) = SummarizeFunctionError(ex);
            Global.Log("EpConnection:Call", LogType.Warning,
                $"`{ft.Name}` failed: {(ex is TargetInvocationException { InnerException: { } thrown } ? thrown : ex)}");

            served.End();

            // A chunk the peer refused has answered the call already.
            if (served.TryAnswer())
                SendCallError(served.Deadline, ErrorType.Exception, callback, code, msg);
            return;
        }

        CompleteFunctionCall(ft, callback, rt, context, target, served);
    }

    /// <summary>
    /// Converts the arguments of a call, in any of the forms a call takes, to the parameter
    /// types of the method, by position. Throws when a value does not convert.
    /// </summary>
    object[] BindArguments(FunctionDef ft, uint callback, object arguments, ServedDeadline deadline,
        out InvocationContext context)
    {

        // cast arguments
        ParameterInfo[] pis = ft.MethodInfo.GetParameters();

        object[] args = new object[pis.Length];

        context = null;

        if (pis.Length > 0)
        {
            if (pis.Last().ParameterType == typeof(EpConnection))
            {
                if (arguments is Map<byte, object> indexedArguments)
                {
                    for (byte i = 0; i < pis.Length - 1; i++)
                    {
                        if (indexedArguments.ContainsKey(i))
                            args[i] = BindArgument(indexedArguments[i], pis[i].ParameterType, DeclaredArgument(ft, i));
                        else if (ft.Arguments[i].Type.Nullable)
                            args[i] = null;
                        else
                            args[i] = Type.Missing;
                    }
                }
                else if (arguments is object[] arrayArguments)
                {
                    for (var i = 0; (i < arrayArguments.Length) && (i < pis.Length - 1); i++)
                    {
                        args[i] = BindArgument(arrayArguments[i], pis[i].ParameterType, DeclaredArgument(ft, i));
                    }

                    for (var i = arrayArguments.Length; i < pis.Length - 1; i++)
                    {
                        args[i] = Type.Missing;
                    }
                }
                else
                {
                    // assume first argument
                    // Note: if object[] is intended, sender should send nest it withing object[] { object[] }
                    if (pis.Length > 1)
                        args[0] = BindArgument(arguments, pis[0].ParameterType, DeclaredArgument(ft, 0));
                }

                args[args.Length - 1] = this;
            }
            else if (pis.Last().ParameterType == typeof(InvocationContext))
            {
                context = new InvocationContext(this, callback);
                context.BindDeadline(deadline);
                if (arguments is Map<byte, object> indexedArguments)
                {
                    for (byte i = 0; i < pis.Length - 1; i++)
                    {
                        if (indexedArguments.ContainsKey(i))
                            args[i] = BindArgument(indexedArguments[i], pis[i].ParameterType, DeclaredArgument(ft, i));
                        else if (ft.Arguments[i].Type.Nullable)
                            args[i] = null;
                        else
                            args[i] = Type.Missing;

                    }
                }
                else if (arguments is object[] arrayArguments)
                {
                    for (var i = 0; (i < arrayArguments.Length) && (i < pis.Length - 1); i++)
                    {
                        args[i] = BindArgument(arrayArguments[i], pis[i].ParameterType, DeclaredArgument(ft, i));
                    }

                    for (var i = arrayArguments.Length; i < pis.Length - 1; i++)
                    {
                        args[i] = Type.Missing;
                    }
                }
                else
                {
                    // assume first argument
                    // Note: if object[] is intended, sender should send nest it withing object[] { object[] }
                    if (pis.Length > 1)
                        args[0] = BindArgument(arguments, pis[0].ParameterType, DeclaredArgument(ft, 0));

                    //throw new NotImplementedException("Arguments type not supported.");
                }

                args[args.Length - 1] = context;

            }
            else
            {
                if (arguments is Map<byte, object> indexedArguments)
                {
                    for (byte i = 0; i < pis.Length; i++)
                    {
                        if (indexedArguments.ContainsKey(i))
                            args[i] = BindArgument(indexedArguments[i], pis[i].ParameterType, DeclaredArgument(ft, i));
                        else if (ft.Arguments[i].Type.Nullable) //Nullable.GetUnderlyingType(pis[i].ParameterType) != null)
                            args[i] = null;
                        else
                            args[i] = Type.Missing;
                    }
                }
                else if (arguments is object[] arrayArguments)
                {
                    for (var i = 0; (i < arrayArguments.Length) && (i < pis.Length); i++)
                    {
                        args[i] = BindArgument(arrayArguments[i], pis[i].ParameterType, DeclaredArgument(ft, i));
                    }

                    for (var i = arrayArguments.Length; i < pis.Length; i++)
                    {
                        args[i] = Type.Missing;
                    }
                }
                else
                {
                    // assume first argument
                    // Note: if object[] is intended, sender should send nest it withing object[] { object[] }
                    if (pis.Length > 0)
                        args[0] = BindArgument(arguments, pis[0].ParameterType, DeclaredArgument(ft, 0));
                }

            }
        }

        return args;
    }

    void CompleteFunctionCall(FunctionDef ft, uint callback, object rt, InvocationContext context, object target,
        ServedCall served)
    {
        if (ft.StreamMode != StreamMode.None)
        {
            if (context == null)
            {
                context = new InvocationContext(this, callback) { Call = served };
                context.BindDeadline(served.Deadline);
            }

            context.BindOperation(target as IResource, ft);

            // A stream is never begun after its deadline, nor after a chunk that the function sent
            // before it returned the stream and the peer refused: one that another thread still
            // sends is waited for.
            var begun = false;
            if (!served.IsAnswered && !served.Deadline.Check())
                served.Deadline.SendPart(() =>
                {
                    begun = !served.IsAnswered;
                    if (begun)
                        context.InitializeStream(ft.StreamMode, ft.Pausable);
                });

            if (!begun)
            {
                _ = TerminateQuietly(context);
                served.End();
                return;
            }

            // The argument leases of a streamed call end with the stream.
            context.WhenEnded(served.End);

            if (ft.StreamMode == StreamMode.Pull && context.SetAsyncEnumerable(rt))
            {
                RegisterInvocation(callback, context, served.Deadline);
                served.Deadline.SendPart(() => StartStream(callback, context));
            }
            else if (ft.StreamMode == StreamMode.Push && rt is System.Collections.IEnumerable enumerable)
            {
                context.SetEnumerable(enumerable);
                RegisterInvocation(callback, context, served.Deadline);
                served.Deadline.SendPart(() => StartStream(callback, context));
                PumpEnumerable(callback, context);
            }
            else if (ft.StreamMode == StreamMode.Push && rt is AsyncReply streamSource)
            {
                RegisterInvocation(callback, context, served.Deadline);
                served.Deadline.SendPart(() => StartStream(callback, context));

                streamSource.Then(_ => CompleteInvocation(callback, context))
                    .Error(ex => FailInvocation(callback, context, ex))
                    .Progress((pt, pv, pm) =>
                    {
                        if (!context.Ended)
                            served.Deadline.SendPart(() => SendProgress(callback, pv, pm));
                    })
                    .Chunk(value =>
                    {
                        if (context.Ended)
                            return;

                        try
                        {
                            context.Chunk(value);
                        }
                        catch (Exception ex)
                        {
                            // An item that cannot be sent ends the stream.
                            FailInvocation(callback, context, ex);
                        }
                    })
                    .Warning((level, message) =>
                    {
                        if (!context.Ended)
                            served.Deadline.SendPart(() => SendWarning(callback, level, message));
                    });
            }
            else
            {
                _ = context.TerminateAsync();
                served.End();
                if (served.TryAnswer())
                    SendCallError(served.Deadline, ErrorType.Exception, callback, (ushort)ExceptionCode.NotSupported,
                        $"Stream mode `{ft.StreamMode}` is not compatible with `{rt?.GetType()}`.");
            }
        }
        else if (rt is Task)
        {
            (rt as Task).ContinueWith(t =>
            {
                if (context != null)
                    context.Ended = true;

                if (t.IsFaulted || t.IsCanceled)
                {
                    SendCallFailure(callback,
                        (Exception)t.Exception?.InnerException ?? new TaskCanceledException(t), served);
                    return;
                }

#if NETSTANDARD
                var res = t.GetType().GetTypeInfo().GetProperty("Result")?.GetValue(t);
#else
                var res = t.GetType().GetProperty("Result")?.GetValue(t);
#endif

                SendCallResult(ft, callback, res, served);
            });

        }
        else if (rt is AsyncReply)
        {
            (rt as AsyncReply).Then(res =>
            {
                if (context != null)
                    context.Ended = true;

                SendCallResult(ft, callback, res, served);

            }).Error(ex =>
            {
                SendCallFailure(callback, ex, served);
            }).Progress((pt, pv, pm) =>
            {
                served.Deadline.SendPart(() =>
                {
                    if (!served.IsAnswered)
                        SendProgress(callback, pv, pm);
                });
            }).Chunk(v =>
            {
                served.Deadline.SendPart(() => SendCallChunk(callback, v, served));
            }).Warning((level, message) =>
            {
                served.Deadline.SendPart(() =>
                {
                    if (!served.IsAnswered)
                        SendError(ErrorType.Warning, callback, level, message);
                });
            });
        }
        else
        {
            if (context != null)
                context.Ended = true;

            SendCallResult(ft, callback, rt, served);
        }
    }

    void RegisterInvocation(uint callback, InvocationContext context, ServedDeadline deadline)
    {
        lock (_invocationsLock)
            _invocations[callback] = context;

        // The deadline ends the stream as TerminateExecution does; its own answer is the ending
        // reply (docs/call-deadline.md, "Streams").
        deadline.WhenPassed(() =>
        {
            if (TakeInvocation(callback, context, out _))
                _ = TerminateQuietly(context);
        });
    }

    /// <summary>
    /// Sends the <c>Stream</c> reply, within <see cref="ServedDeadline.SendPart"/>: from here on
    /// <c>TerminateExecution</c> ends the stream <c>Completed</c>, and before it cancels the call
    /// (docs/call-deadline.md, "Cancel").
    /// </summary>
    void StartStream(uint callback, InvocationContext context)
    {
        SendReply(EpPacketReply.Stream, callback);
        context.StreamStarted = true;
    }

    static async Task TerminateQuietly(InvocationContext context)
    {
        try
        {
            await context.TerminateAsync(afterMove: true);
        }
        catch (Exception ex)
        {
            Global.Log(ex);
        }
    }

    InvocationContext GetInvocation(uint callback)
    {
        lock (_invocationsLock)
            return _invocations.TryGetValue(callback, out var context) ? context : null;
    }

    void TerminateInvocations()
    {
        InvocationContext[] contexts;

        lock (_invocationsLock)
        {
            contexts = _invocations.Values.ToArray();
            _invocations.Clear();

            // The calls of the closed session go on as they did (docs/call-deadline.md, "A closed
            // connection"); a TerminateExecution of the next session does not reach them.
            _servedCalls.Clear();
        }

        foreach (var context in contexts)
            Task.Run(async () =>
            {
                try
                {
                    await context.TerminateAsync();
                }
                catch
                {
                    // The connection is already closing; disposal is best effort.
                }
            });
    }

    bool TakeInvocation(uint callback, InvocationContext expected, out InvocationContext context)
    {
        lock (_invocationsLock)
        {
            if (!_invocations.TryGetValue(callback, out context) ||
                (expected != null && !ReferenceEquals(expected, context)))
                return false;

            _invocations.Remove(callback);
            return true;
        }
    }

    async void CompleteInvocation(uint callback, InvocationContext expected)
    {
        if (!TakeInvocation(callback, expected, out var context))
            return;

        var answers = context.TryEndCall();

        try
        {
            await context.EndAsync();

            if (answers)
                SendReply(EpPacketReply.Completed, callback);
        }
        catch (Exception ex)
        {
            if (!answers)
                return;
            var (code, message) = SummerizeException(ex);
            SendError(ErrorType.Exception, callback, code, message);
        }
    }

    async void FailInvocation(uint callback, InvocationContext expected, Exception exception)
    {
        if (!TakeInvocation(callback, expected, out var context))
            return;

        var answers = context.TryEndCall();

        try
        {
            await context.TerminateAsync();
        }
        catch
        {
            // Preserve the exception that ended the stream.
        }

        // An item the peer's limits refused was answered with ParserLimitExceeded already.
        if (!answers || exception is StreamItemRefusedException)
            return;

        // A relay passes the error of the next node on as it is.
        if (context.Upstream != null && Leases.Unwrap(exception) is AsyncException upstream)
        {
            SendError(upstream.Type, callback, (ushort)upstream.Code, upstream.Message);
            return;
        }

        var (code, message, _) = SummarizeFunctionError(exception);
        SendError(ErrorType.Exception, callback, code, message);
    }

    void PumpEnumerable(uint callback, InvocationContext context)
    {
        Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var next = await context.MoveNextAsync();
                    if (!next.HasValue)
                    {
                        CompleteInvocation(callback, context);
                        return;
                    }

                    context.Chunk(next.Value);
                }
            }
            catch (OperationCanceledException)
            {
                // TerminateExecution owns completion when it cancels the pump.
            }
            catch (Exception ex)
            {
                FailInvocation(callback, context, ex);
            }
        });
    }

    uint ParseExecutionCallback(PlainTdu tdu)
        => Convert.ToUInt32(Codec.ParseSync(tdu, Instance.Warehouse));

    void EpRequestPullStream(uint callback, PlainTdu tdu)
    {
        uint executionCallback;
        try
        {
            // [Execution], unlike the other three requests that name a running execution.
            executionCallback = StreamItems.ReadPull(tdu, Instance.Warehouse);
        }
        catch (CallValueException ex)
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError, ex.Message);
            return;
        }

        var context = GetInvocation(executionCallback);

        if (context == null || context.StreamMode != StreamMode.Pull)
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed,
                "The target execution is not an active pull stream.");
            return;
        }

        if (!TryApplyManagers(
                context.Function,
                context.Resource,
                ActionType.PullStream,
                callback,
                ErrorType.Management,
                ExceptionCode.NotAllowed,
                out var managerDelay,
                supportsDelay: true))
            return;

        if (context.Upstream is { } upstream)
        {
            RelayStreamRequest(callback, managerDelay, upstream.Pull);
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                if (managerDelay > TimeSpan.Zero)
                    await Task.Delay(managerDelay).ConfigureAwait(false);

                var next = await context.PullAsync();

                // The item, or the end, a stopped source still gave.
                if (context.Ended)
                {
                    SendReply(EpPacketReply.Completed, callback);
                    return;
                }

                if (!next.HasValue)
                    CompleteInvocation(executionCallback, context);
                else if (context.SendItem(next.Value, out var refused) && refused)
                    // An item the peer's limits refuse ends the stream with that error.
                    FailInvocation(executionCallback, context, new StreamItemRefusedException());

                SendReply(EpPacketReply.Completed, callback);
            }
            catch (OperationCanceledException)
            {
                SendReply(EpPacketReply.Completed, callback);
            }
            catch (Exception) when (context.Ended)
            {
                // What a source throws because it was stopped answers nothing.
                SendReply(EpPacketReply.Completed, callback);
            }
            catch (Exception ex)
            {
                FailInvocation(executionCallback, context, ex);
                var (code, message, _) = SummarizeFunctionError(ex);
                SendError(ErrorType.Exception, callback, code, message);
            }
        });
    }

    /// <summary>
    /// TerminateExecution: stops a stream and releases its source, or cancels any other call in
    /// progress (docs/call-deadline.md, "Cancel"). A running stream ends <c>Completed</c>, as it
    /// always has. Any other call, and a call of a stream function that has not sent its
    /// <c>Stream</c> reply, ends as at its deadline, answered <c>Cancelled</c>; then the request
    /// itself is answered <c>Completed</c>. A call that is not in progress, or that ended while the
    /// managers judged the request, is answered <c>NotAllowed</c>.
    /// </summary>
    void EpRequestTerminateExecution(uint callback, PlainTdu tdu)
    {
        var executionCallback = ParseExecutionCallback(tdu);

        var activeContext = GetInvocation(executionCallback);
        var served = GetServedCall(executionCallback);
        if (activeContext == null && served == null)
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed,
                "The target execution is not active.");
            return;
        }

        var (resource, member) = activeContext != null
            ? (activeContext.Resource, activeContext.Function)
            : served.Target;

        if (!TryApplyManagers(
                member,
                resource,
                ActionType.TerminateExecution,
                callback,
                ErrorType.Management,
                ExceptionCode.NotAllowed,
                out _))
            return;

        bool StreamStarted() => GetInvocation(executionCallback)?.StreamStarted == true;

        // What the request names now: the call may have started its stream, or ended, meanwhile.
        if (!StreamStarted())
        {
            // Answers the call Cancelled, stops its argument reads and tells its function; false
            // for a call that was answered meanwhile, or whose stream has started.
            served = GetServedCall(executionCallback);
            if (served != null && served.Cancel(StreamStarted))
            {
                SendReply(EpPacketReply.Completed, callback);
                return;
            }

            if (!StreamStarted())
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed,
                    "The target execution is not active.");
                return;
            }
        }

        // A stream that ended meanwhile has sent its ending reply.
        if (!TakeInvocation(executionCallback, null, out var context))
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed,
                "The target execution is not active.");
            return;
        }

        var answers = context.TryEndCall();

        Task.Run(async () =>
        {
            try
            {
                await context.TerminateAsync();
                if (answers)
                    SendReply(EpPacketReply.Completed, executionCallback);
                SendReply(EpPacketReply.Completed, callback);
            }
            catch (Exception ex)
            {
                var (code, message) = SummerizeException(ex);
                if (answers)
                    SendError(ErrorType.Exception, executionCallback, code, message);
                SendError(ErrorType.Exception, callback, code, message);
            }
        });
    }

    void EpRequestHaltExecution(uint callback, PlainTdu tdu)
    {
        var executionCallback = ParseExecutionCallback(tdu);
        var context = GetInvocation(executionCallback);

        if (context == null)
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed,
                "The target execution is not pausable or is already halted.");
            return;
        }

        if (!TryApplyManagers(
                context.Function,
                context.Resource,
                ActionType.HaltExecution,
                callback,
                ErrorType.Management,
                ExceptionCode.NotAllowed,
                out _))
            return;

        if (context.Upstream is { } upstream)
        {
            RelayStreamRequest(callback, TimeSpan.Zero, upstream.SendHalt);
            return;
        }

        if (!context.Halt())
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed,
                "The target execution is not pausable or is already halted.");
            return;
        }

        SendReply(EpPacketReply.Completed, callback);
    }

    void EpRequestResumeExecution(uint callback, PlainTdu tdu)
    {
        var executionCallback = ParseExecutionCallback(tdu);
        var context = GetInvocation(executionCallback);

        if (context == null)
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed,
                "The target execution is not pausable or is not halted.");
            return;
        }

        if (!TryApplyManagers(
                context.Function,
                context.Resource,
                ActionType.ResumeExecution,
                callback,
                ErrorType.Management,
                ExceptionCode.NotAllowed,
                out _))
            return;

        if (context.Upstream is { } upstream)
        {
            RelayStreamRequest(callback, TimeSpan.Zero, upstream.SendResume);
            return;
        }

        if (!context.Resume())
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed,
                "The target execution is not pausable or is not halted.");
            return;
        }

        SendReply(EpPacketReply.Completed, callback);
    }

    void EpRequestSubscribe(uint callback, PlainTdu tdu)
    {

        var (offset, length, args) = DataDeserializer.LimitedCountListParser(tdu.Data, tdu.PayloadOffset,
                                                                     tdu.PayloadLength, Instance.Warehouse);

        var resourceId = Convert.ToUInt32(args[0]);
        var index = Convert.ToUInt16(args[1]);
        var requestedCursor = args.Length >= 4
            ? new ResourceCursor(new Guid((byte[])args[2]), Convert.ToUInt64(args[3]))
            : new ResourceCursor(Guid.Empty, 0);

        Instance.Warehouse.GetById(resourceId).Then((r) =>
        {
            if (r == null)
            {
                // resource not found
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            var et = r.Instance.Definition.GetEventDefByIndex(index);

            if (et == null)
            {
                // et not found
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.MethodNotFound);
                return;
            }

            if (!TryApplyManagers(
                    et,
                    r,
                    ActionType.Subscribe,
                    callback,
                    ErrorType.Management,
                    ExceptionCode.NotAllowed,
                    out _))
                return;

            if (!IsOperationAllowed(r, et, ActionType.ReceiveEvent))
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed);
                return;
            }

            if (r is EpResource)
            {
                lock (_subscriptionsLock)
                {
                    if (!_subscriptions.ContainsKey(r))
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAttached);
                        return;
                    }
                    if (_subscriptions[r].Contains(index))
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.AlreadyListened);
                        return;
                    }
                    _subscriptions[r].Add(index);
                }

                (r as EpResource).HoldSubscription(et, requestedCursor).Then(x =>
                {
                    var head = r.Instance.Cursor;
                    SendReply(EpPacketReply.Completed, callback,
                        head.Generation.ToByteArray(), head.Revision);
                }).Error(x =>
                {
                    lock (_subscriptionsLock) _subscriptions[r].Remove(index);
                    SendError(ErrorType.Exception, callback, (ushort)ExceptionCode.GeneralFailure);
                });
            }
            else
            {
                r.Instance.SynchronizeJournal(head =>
                {
                    lock (_subscriptionsLock)
                    {
                        if (!_subscriptions.ContainsKey(r))
                        {
                            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAttached);
                            return false;
                        }

                        if (_subscriptions[r].Contains(index))
                        {
                            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.AlreadyListened);
                            return false;
                        }

                        _subscriptions[r].Add(index);
                    }

                    var after = requestedCursor.Generation == Guid.Empty
                        ? head
                        : requestedCursor;

                    if (et.Historical)
                    {
                        var replayAfter = after;
                        while (true)
                        {
                            var page = r.Instance.QueryJournal(new ResourceJournalQuery
                            {
                                After = replayAfter,
                                ThroughRevision = head.Revision,
                                Kind = ResourceJournalEntryKind.EventOccurred,
                                MemberIndex = index,
                                Limit = 10000,
                            });

                            if (page.CursorExpired)
                            {
                                lock (_subscriptionsLock) _subscriptions[r].Remove(index);
                                SendError(
                                    ErrorType.Management,
                                    callback,
                                    (ushort)ExceptionCode.CursorExpired,
                                    $"The requested cursor is older than {page.OldestAvailable}.");
                                return false;
                            }

                            // A replayed event is an event: one the peer's limits refuse is
                            // skipped and counted, and the replay goes on.
                            foreach (var entry in page.Entries)
                                SendEvent(r.Instance.Id, entry.MemberIndex,
                                    r.Instance.Id,
                                    entry.Cursor.Generation.ToByteArray(),
                                    entry.Cursor.Revision,
                                    entry.RecordedAt,
                                    entry.MemberIndex,
                                    entry.Value);

                            if (!page.HasMore)
                                break;
                            if (page.Next == replayAfter)
                                throw new InvalidOperationException(
                                    "The resource journal did not advance while replaying a page.");
                            replayAfter = page.Next;
                        }
                    }

                    SendReply(EpPacketReply.Completed, callback,
                        head.Generation.ToByteArray(), head.Revision);
                    return true;
                });
            }
        });

    }

    void EpRequestUnsubscribe(uint callback, PlainTdu tdu)
    {

        var (offset, length, args) = DataDeserializer.LimitedCountListParser(tdu.Data, tdu.PayloadOffset,
                                                                     tdu.PayloadLength, Instance.Warehouse);

        var resourceId = Convert.ToUInt32(args[0]);
        var index = Convert.ToUInt16(args[1]);

        Instance.Warehouse.GetById(resourceId).Then((r) =>
        {
            if (r == null)
            {
                // resource not found
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            var et = r.Instance.Definition.GetEventDefByIndex(index);

            if (et == null)
            {
                // pt not found
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.MethodNotFound);
                return;
            }

            if (!TryApplyManagers(
                    et,
                    r,
                    ActionType.Unsubscribe,
                    callback,
                    ErrorType.Management,
                    ExceptionCode.NotAllowed,
                    out _))
                return;

            if (r is EpResource)
            {
                // Only a peer that subscribed through this connection ends the subscription:
                // the request upstream is this node's own, and is not made for a stranger.
                lock (_subscriptionsLock)
                {
                    if (!_subscriptions.ContainsKey(r))
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAttached);
                        return;
                    }

                    if (!_subscriptions[r].Contains(index))
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.AlreadyUnsubscribed);
                        return;
                    }

                    _subscriptions[r].Remove(index);
                }

                (r as EpResource).ReleaseSubscription(et).Then(x =>
                {
                    SendReply(EpPacketReply.Completed, callback);
                }).Error(x => SendError(ErrorType.Exception, callback, (ushort)ExceptionCode.GeneralFailure));
            }
            else
            {
                lock (_subscriptionsLock)
                {
                    if (!_subscriptions.ContainsKey(r))
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAttached);
                        return;
                    }

                    if (!_subscriptions[r].Contains(index))
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.AlreadyUnsubscribed);
                        return;
                    }

                    _subscriptions[r].Remove(index);

                    SendReply(EpPacketReply.Completed, callback);
                }
            }
        });
    }

    void EpRequestQueryResourceJournal(uint callback, PlainTdu tdu)
    {
        // resourceId, generation, afterRevision, throughRevision?, fromTime?,
        // toTime?, kind?, memberIndex?, limit, state?
        var (_, _, args) = DataDeserializer.LimitedCountListParser(
            tdu.Data,
            tdu.PayloadOffset,
            tdu.PayloadLength,
            Instance.Warehouse,
            10);

        if (args.Length < 9)
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError);
            return;
        }

        var resourceId = Convert.ToUInt32(args[0]);
        var query = new ResourceJournalQuery
        {
            After = new ResourceCursor(new Guid((byte[])args[1]), Convert.ToUInt64(args[2])),
            ThroughRevision = args[3] == null ? null : Convert.ToUInt64(args[3]),
            FromTime = args[4] as DateTime?,
            ToTime = args[5] as DateTime?,
            Kind = args[6] == null
                ? null
                : (ResourceJournalEntryKind?)Convert.ToByte(args[6]),
            MemberIndex = args[7] == null ? null : (ushort?)Convert.ToUInt16(args[7]),
            Limit = Convert.ToInt32(args[8]),

            // Absent means false.
            State = args.Length > 9 && args[9] is bool state && state,
        };

        Instance.Warehouse.GetById(resourceId).Then(resource =>
        {
            if (resource == null)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            lock (_subscriptionsLock)
            {
                if (!_subscriptions.ContainsKey(resource))
                {
                    SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAttached);
                    return;
                }
            }

            ResourceJournalPage page;

            try
            {
                page = resource.Instance.QueryJournal(query);
            }
            catch (Exception exception)
            {
                // A filter that is not one, a state of a property that keeps no history, or a
                // store that failed: the peer is told why and the connection goes on.
                SendError(ErrorType.Exception, callback, (ushort)ExceptionCode.GeneralFailure, exception.Message);
                return;
            }

            var permitted = page.Entries.Where(entry =>
            {
                MemberDef member;
                ActionType action;

                // Both property kinds are judged as the property; properties and events are
                // numbered separately.
                if (entry.Kind != ResourceJournalEntryKind.EventOccurred)
                {
                    member = resource.Instance.Definition.GetPropertyDefByIndex(entry.MemberIndex);
                    action = ActionType.GetProperty;
                }
                else
                {
                    member = resource.Instance.Definition.GetEventDefByIndex(entry.MemberIndex);
                    action = ActionType.ReceiveEvent;
                }

                return member != null && IsOperationAllowed(resource, member, action);
            }).Select(entry => (object)new object[]
            {
                entry.Cursor.Generation.ToByteArray(),
                entry.Cursor.Revision,
                entry.RecordedAt,
                (byte)entry.Kind,
                entry.MemberIndex,
                JournalValueToWire(entry),
            }).ToArray();

            SendReply(EpPacketReply.Completed, callback,
                page.OldestAvailable.Generation.ToByteArray(),
                page.OldestAvailable.Revision,
                page.HighWatermark.Generation.ToByteArray(),
                page.HighWatermark.Revision,
                page.Next.Generation.ToByteArray(),
                page.Next.Revision,
                page.CursorExpired,
                page.HasMore,
                permitted);
        }).Error(exception =>
            SendError(ErrorType.Exception, callback, (ushort)ExceptionCode.GeneralFailure, exception.Message));
    }

    // A region entry is sent as [Offset, Value], the two values the notification carries.
    internal static object JournalValueToWire(ResourceJournalEntry entry)
        => entry.Kind == ResourceJournalEntryKind.PropertyRegionModified && entry.Value is TensorRegion region
            ? new object[] { SharedPropertyPacket.ToWire(region.OffsetArray), region.Value }
            : entry.Value;

    internal static object JournalValueFromWire(ResourceJournalEntryKind kind, object value)
    {
        if (kind != ResourceJournalEntryKind.PropertyRegionModified)
            return value;

        if (!(value is object[] pair) || pair.Length != 2 || !(pair[1] is Tensor elements))
            throw new FormatException("A region entry holds an offset and a tensor.");

        // An offset no tensor has a region at is refused by the region itself.
        return new TensorRegion(ReadRegionOffset(pair[0]), elements);
    }

    /// <summary>Queries retained resource changes without changing live subscriptions.</summary>
    public AsyncReply<ResourceJournalPage> QueryResourceJournal(
        uint resourceId,
        ResourceJournalQuery query)
    {
        query ??= new ResourceJournalQuery();
        var reply = new AsyncReply<ResourceJournalPage>();
        SendRequest(
            EpPacketRequest.QueryResourceJournal,
            resourceId,
            query.After.Generation.ToByteArray(),
            query.After.Revision,
            query.ThroughRevision,
            query.FromTime,
            query.ToTime,
            query.Kind.HasValue ? (object)(byte)query.Kind.Value : null,
            query.MemberIndex,
            query.Limit,
            query.State).Then(result =>
        {
            try
            {
                var values = (object[])result;
                var entries = ((object[])values[8]).Select(raw =>
                {
                    var item = (object[])raw;
                    var kind = (ResourceJournalEntryKind)Convert.ToByte(item[3]);
                    return new ResourceJournalEntry(
                        new ResourceCursor(new Guid((byte[])item[0]), Convert.ToUInt64(item[1])),
                        ((DateTime)item[2]).ToUniversalTime(),
                        kind,
                        Convert.ToUInt16(item[4]),
                        JournalValueFromWire(kind, item[5]));
                }).ToArray();

                reply.Trigger(new ResourceJournalPage(
                    new ResourceCursor(new Guid((byte[])values[0]), Convert.ToUInt64(values[1])),
                    new ResourceCursor(new Guid((byte[])values[2]), Convert.ToUInt64(values[3])),
                    new ResourceCursor(new Guid((byte[])values[4]), Convert.ToUInt64(values[5])),
                    Convert.ToBoolean(values[6]),
                    Convert.ToBoolean(values[7]),
                    entries));
            }
            catch (Exception exception)
            {
                reply.TriggerError(new AsyncException(
                    ErrorType.Management,
                    (ushort)ExceptionCode.ParseError,
                    exception.Message));
            }
        }).Error(reply.TriggerError);
        return reply;
    }




    void EpRequestSetProperty(uint callback, PlainTdu tdu)
    {

        var (offset, length, args) = DataDeserializer.LimitedCountListParser(tdu.Data, tdu.PayloadOffset,
                                                                     tdu.PayloadLength, Instance.Warehouse, 2);

        var rid = Convert.ToUInt32(args[0]);
        var index = Convert.ToUInt16(args[1]);

        // un hold the socket to send data immediately
        this.Socket.Unhold();

        Instance.Warehouse.GetById(rid).Then((r) =>
        {
            if (r == null)
            {
                // resource not found
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            var pt = r.Instance.Definition.GetPropertyDefByIndex(index);

            if (pt == null)
            {
                // property not found
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.PropertyNotFound);
                return;
            }

            if (!TryApplyManagers(
                    pt,
                    r,
                    ActionType.SetProperty,
                    callback,
                    ErrorType.Exception,
                    ExceptionCode.SetPropertyDenied,
                    out var rateControlDelay,
                    supportsDelay: true))
                return;

            // The definition decides, not the setter: local code may well have one.
            if (pt.ReadOnly)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ReadOnlyProperty);
                return;
            }

            // The parser's note, read before the value is decoded: a written value in which it
            // decoded a well-known record is walked (docs/tensor-quantized.md, "Validation").
            var decodedBefore = WellKnownTypeDefs.RecordsDecoded;

            // A tensor that the declared property type does not accept is answered with an
            // execution error naming the property (docs/tensor-type.md, "Shape validation").
            bool RejectShape(object value)
            {
                var mismatch = TruTensor.DescribeMismatch(pt.ValueType, value);
                if (mismatch != null)
                {
                    SendError(ErrorType.Exception, callback, (ushort)ExceptionCode.RuntimeException,
                        $"Property `{pt.Name}` {mismatch}");
                    return true;
                }

                // A QuantizedTensor written to the property, or anywhere inside the written value,
                // is checked by its own rules (docs/tensor-quantized.md, "Validation").
                var refused = QuantizedTensor.RefusalOfReceived(value, decodedBefore, ParsingWarehouse);
                if (refused == null)
                    return false;

                SendError(refused.Type, callback, (ushort)refused.Code, refused.Message);
                return true;
            }

            if (r is IDynamicResource dynamicResource)
            {
                Codec.ParseAsync(tdu.Data, offset, this, null).Then(pr =>
                {
                    if (pr.Value is AsyncReply asyncReply)
                    {
                        asyncReply.Then((value) =>
                        {
                            if (RejectShape(value))
                                return;

                            // propagation
                            ExecuteRateControlled(callback, rateControlDelay, () =>
                                dynamicResource.SetResourcePropertyAsync(index, value).Then((x) =>
                                {
                                    SendReply(EpPacketReply.Completed, callback);
                                }).Error(x =>
                                {
                                    SendError(x.Type, callback, (ushort)x.Code, x.Message);
                                }));
                        });
                    }
                    else
                    {
                        if (RejectShape(pr.Value))
                            return;

                        // propagation
                        ExecuteRateControlled(callback, rateControlDelay, () =>
                            dynamicResource.SetResourcePropertyAsync(index, pr.Value).Then((x) =>
                            {
                                SendReply(EpPacketReply.Completed, callback);
                            }).Error(x =>
                            {
                                SendError(x.Type, callback, (ushort)x.Code, x.Message);
                            }));
                    }
                }).Error(x => SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError)); ;

            }
            else
            {
                var pi = pt.PropertyInfo;
                if (pi == null)
                {
                    // pt found, pi not found, this should never happen
                    SendError(ErrorType.Management, callback, (ushort)ExceptionCode.PropertyNotFound);
                    return;
                }

                if (!pi.CanWrite)
                {
                    SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ReadOnlyProperty);
                    return;
                }

                Codec.ParseAsync(tdu.Data, offset, this, null).Then(pr =>
                {



                    if (pr.Value is AsyncReply asyncReply)
                    {
                        asyncReply.Then((value) =>
                        {
                            if (RejectShape(value))
                                return;

                            ExecuteRateControlled(callback, rateControlDelay, () =>
                            {
                                try
                                {
                                    // The conversion is inside the try: a value that does not convert is answered
                                    // with an error like a setter that throws, not left for the caller to time out.
                                    if (pi.PropertyType.IsGenericType && pi.PropertyType.GetGenericTypeDefinition()
                                            == typeof(PropertyContext<>))
                                    {
                                        value = Activator.CreateInstance(pi.PropertyType, this, value);
                                    }
                                    else
                                    {
                                        // Rule 2r on the receiver (docs/tensor-ragged.md, "Casting").
                                        value = RuntimeCaster.Cast(TensorCaster.ConformToDeclared(pt.ValueType, value), pi.PropertyType);
                                    }

                                    pi.SetValue(r, value);
                                    SendReply(EpPacketReply.Completed, callback);
                                }
                                catch (Exception ex)
                                {
                                    SendError(ErrorType.Exception, callback, 0, ex.Message);
                                }
                            });
                        });
                    }
                    else
                    {
                        var value = pr.Value;

                        if (RejectShape(value))
                            return;

                        ExecuteRateControlled(callback, rateControlDelay, () =>
                        {
                            try
                            {
                                // The conversion is inside the try: a value that does not convert is answered
                                // with an error like a setter that throws, not left for the caller to time out.
                                if (pi.PropertyType.IsGenericType && pi.PropertyType.GetGenericTypeDefinition()
                                        == typeof(PropertyContext<>))
                                {
                                    value = Activator.CreateInstance(pi.PropertyType, this, value);
                                }
                                else
                                {
                                    // Rule 2r on the receiver (docs/tensor-ragged.md, "Casting").
                                    value = RuntimeCaster.Cast(TensorCaster.ConformToDeclared(pt.ValueType, value), pi.PropertyType);
                                }

                                pi.SetValue(r, value);
                                SendReply(EpPacketReply.Completed, callback);
                            }
                            catch (Exception ex)
                            {
                                SendError(ErrorType.Exception, callback, 0, ex.Message);
                            }
                        });
                    }
                }).Error(x => SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError));
            }
        });
    }


    /// <summary>
    /// Get the TypeDef for a given type Id. 
    /// </summary>
    /// <param name="typeId">Type UUID.</param>
    /// <returns>TypeDef.</returns>
    //public AsyncReply<RemoteTypeDef> GetTypeDefById(ulong typeId)
    //{
    //    lock (_typeDefsLock)
    //    {
    //        if (_remoteTypeDefs.ContainsKey(typeId))
    //            return new AsyncReply<RemoteTypeDef>(_remoteTypeDefs[typeId]);
    //        else if (_typeDefsByIdRequests.ContainsKey(typeId))
    //            return _typeDefsByIdRequests[typeId];

    //        var reply = new AsyncReply<RemoteTypeDef>();
    //        _typeDefsByIdRequests.Add(typeId, reply);

    //        SendRequest(EpPacketRequest.TypeDefById, typeId)
    //                    .Then((result) =>
    //                    {
    //                        // @TODO: Solve for dependency deadlock
    //                        RemoteTypeDef.Parse(_remoteDomain, (byte[])result, this).Then(td =>
    //                        {
    //                            _typeDefsByIdRequests.Remove(typeId);
    //                            _remoteTypeDefs.Add(td.Id, td);
    //                            // register all remote TypeDefs to warehouse to be used in future parsing before the actual request for them arrives.
    //                            Instance.Warehouse.TryRegisterRemoteTypeDef(_remoteDomain, td);
    //                            reply.Trigger(td);
    //                        });
    //                    }).Error((ex) =>
    //                    {
    //                        reply.TriggerError(ex);
    //                    });

    //        return reply;
    //    }
    //}


    //public AsyncReply<RemoteTypeDef> GetTypeDefByName(string typeName)
    //{
    //    lock (_typeDefsLock)
    //    {
    //        var typeDef = _remoteTypeDefs.Values.FirstOrDefault(x => x.Name == typeName);
    //        if (typeDef != null)
    //            return new AsyncReply<RemoteTypeDef>(typeDef);

    //        if (_typeDefsByNameRequests.ContainsKey(typeName))
    //            return _typeDefsByNameRequests[typeName];

    //        var reply = new AsyncReply<RemoteTypeDef>();
    //        _typeDefsByNameRequests.Add(typeName, reply);

    //        SendRequest(EpPacketRequest.TypeDefByName, typeName)
    //                    .Then((result) =>
    //                    {
    //                        RemoteTypeDef.Parse(_remoteDomain, (byte[])result, this).Then(td =>
    //                        {
    //                            _typeDefsByNameRequests.Remove(typeName);
    //                            _remoteTypeDefs.Add(td.Id, td);
    //                            Instance.Warehouse.TryRegisterRemoteTypeDef(_remoteDomain, td);
    //                            reply.Trigger(td);
    //                        });

    //                    }).Error((ex) =>
    //                    {
    //                        reply.TriggerError(ex);
    //                    });

    //        return reply;
    //    }
    //}

    // IStore interface 
    /// <summary>
    /// Get a resource by its path.
    /// </summary>
    /// <param name="path">Path to the resource.</param>
    /// <returns>Resource</returns>
    public AsyncReply<IResource> Get(string path)
    {
        var rt = new AsyncReply<IResource>();

        // Two steps, deliberately: resolve the link to its (not permanent —
        // the remote node may recreate the resource under a different id)
        // current instance id, then attach by that id. GetResourceIdByLink
        // returns a bare id, not a resource — it must not have the side
        // effect of attaching anything on its own.
        SendRequest(EpPacketRequest.GetResourceIdByLink, path).Then(result =>
        {
            var id = Convert.ToUInt32(result);
            FetchResource(id, null).Then(resource =>
            {
                // The resource is being handed to the application: remember it and publish its
                // graph once all reachable dependencies have attached.
                TrackDeliveredRoot(resource);
                rt.Trigger(resource);
            }).Error(ex => rt.TriggerError(ex));
        }).Error(ex => rt.TriggerError(ex));

        return rt;
    }


    public AsyncReply<RemoteTypeDef[]> GetLinkDefinitions(string link)
    {
        //throw new NotImplementedException();

        var reply = new AsyncReply<RemoteTypeDef[]>();


        SendRequest(EpPacketRequest.LinkTypeDefs, link)
        .Then(result =>
        {
            ReadLinkDefinitions(result)
                .Then(defs => reply.Trigger(defs))
                .Error(ex => reply.TriggerError(ex));
        }).Error((ex) =>
        {
            reply.TriggerError(ex);
        });

        return reply;
    }

    /// <summary>
    /// The definitions of a <c>LinkTypeDefs</c> reply. A payload with a well-known id is skipped:
    /// a peer's copy of a built-in definition is never taken (docs/tensor-quantized.md).
    /// </summary>
    internal async AsyncReply<RemoteTypeDef[]> ReadLinkDefinitions(object result)
    {
        var defs = new List<RemoteTypeDef>();

        var typeDefinitions = result switch
        {
            byte[][] values => values,
            object[] values => values.Cast<byte[]>().ToArray(),
            _ => throw new InvalidCastException($"Expected an array of type definitions, received {result?.GetType().FullName ?? "null"}.")
        };

        foreach (var def in typeDefinitions)
        {
            var od = new RemoteTypeDef();
            try
            {
                await RemoteTypeDef.Parse(od, _remoteDomain, def, this, null);
            }
            catch (WellKnownFromPeerException)
            {
                // A well-known definition is built in; a peer's copy is skipped.
                continue;
            }
            defs.Add(od);
        }

        return defs.ToArray();
    }

    /// <summary>
    /// Fetch a resource from the other end
    /// </summary>
    /// <param name="id">Resource Id</param>
    /// <returns>DistributedResource</returns>
    /// 
    //object fetchResourceLock = new object();
    // Records that the fetch of `parent` is now blocked waiting on in-flight child `child`.
    static void AddFetchBlock<TId>(Dictionary<TId, HashSet<TId>> blockedOn, TId parent, TId child)
    {
        if (!blockedOn.TryGetValue(parent, out var set))
            blockedOn[parent] = set = new HashSet<TId>();
        set.Add(child);
    }

    void AddResourceFetchBlock(uint parent, uint child) => AddFetchBlock(_resourcesFetchBlockedOn, parent, child);

    void AddTypeDefFetchBlock(ulong parent, ulong child) => AddFetchBlock(_typeDefsFetchBlockedOn, parent, child);

    // Removes a resource from the wait-for graph once it is attached or its fetch failed: it is
    // no longer blocked on anything and no longer a pending child of anyone.
    static void ClearFetchNode<TId>(Dictionary<TId, HashSet<TId>> blockedOn, TId id)
    {
        blockedOn.Remove(id);
        foreach (var set in blockedOn.Values)
            set.Remove(id);
    }

    void ClearResourceFetchNode(uint id) => ClearFetchNode(_resourcesFetchBlockedOn, id);

    void ClearTypeDefFetchNode(ulong id) => ClearFetchNode(_typeDefsFetchBlockedOn, id);

    /// <summary>
    /// Returns true if completing the fetch of <paramref name="id"/> by waiting for its in-flight
    /// request would deadlock, i.e. the resource is (transitively) blocked on a resource that the
    /// current request chain is itself building. In that case the caller should hand back the
    /// placeholder to break the cycle instead of waiting.
    /// </summary>
    internal static bool HasWaitForCycle(uint id, uint[] requestSequence, IReadOnlyDictionary<uint, HashSet<uint>> blockedOn)
        => HasWaitForCycleCore(id, requestSequence, blockedOn);

    internal static bool HasWaitForCycle(ulong id, ulong[] requestSequence, IReadOnlyDictionary<ulong, HashSet<ulong>> blockedOn)
        => HasWaitForCycleCore(id, requestSequence, blockedOn);

    static bool HasWaitForCycleCore<TId>(TId id, TId[] requestSequence, IReadOnlyDictionary<TId, HashSet<TId>> blockedOn)
    {
        if (requestSequence == null || requestSequence.Length == 0)
            return false;

        var chain = new HashSet<TId>(requestSequence);
        var visited = new HashSet<TId>();
        var stack = new Stack<TId>();
        stack.Push(id);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current))
                continue;

            if (!blockedOn.TryGetValue(current, out var children))
                continue;

            foreach (var child in children)
            {
                // Reaching a node that the current chain is attaching closes the cycle.
                if (chain.Contains(child))
                    return true;
                stack.Push(child);
            }
        }

        return false;
    }

    /// <summary>
    /// Publishes a fully-attached object graph to the application: every resource reachable from
    /// <paramref name="root"/> is marked <see cref="ResourceStatus.Published"/>, but only if the
    /// entire reachable graph is already attached. If any reachable resource is still being
    /// attached (e.g. a placeholder handed out to break a cycle), the graph is left unpublished —
    /// exactly the partially-attached delivery that the wait-by-default resolver prevents and the
    /// legacy resolver does not.
    /// </summary>
    internal bool PublishGraph(EpResource root)
    {
        if (root == null)
            return true;

        var seen = new HashSet<uint>();
        var reachable = new List<EpResource>();
        var queue = new Queue<EpResource>();
        queue.Enqueue(root);

        var fullyAttached = true;

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node == null || !seen.Add(node.ResourceInstanceId))
                continue;

            reachable.Add(node);

            if (node.Status != ResourceStatus.Attached && node.Status != ResourceStatus.Published)
            {
                fullyAttached = false;
                continue; // do not traverse into a not-yet-attached node
            }

            foreach (var child in node.GetReferencedResources())
                queue.Enqueue(child);
        }

        if (fullyAttached)
            foreach (var node in reachable)
                node.Publish();

        return fullyAttached;
    }

    void TrackDeliveredRoot(EpResource root)
    {
        if (PublishGraph(root))
            return;

        lock (_deliveredRootsLock)
            _deliveredRoots[root.ResourceInstanceId] = new WeakReference<EpResource>(root);

        TryPublishDeliveredRoots();
    }

    void TryPublishDeliveredRoots()
    {
        lock (_deliveredRootsLock)
        {
            var stale = new List<uint>();
            foreach (var pair in _deliveredRoots)
            {
                if (!pair.Value.TryGetTarget(out var root) || PublishGraph(root))
                    stale.Add(pair.Key);
            }

            foreach (var key in stale)
                _deliveredRoots.Remove(key);
        }
    }

    private AsyncReply<EpResource> AttachmentLimitError(string message)
    {
        var reply = new AsyncReply<EpResource>();
        // AsyncReply throws when an error is triggered before any observer is attached.
        // Install a sink so this already-failed reply can be returned and observed by Codec.
        reply.Error(_ => { });
        reply.TriggerError(new AsyncException(
            ErrorType.Management,
            (ushort)ExceptionCode.AttachmentLimitExceeded,
            message));
        return reply;
    }

    /// <summary>
    /// The refusal of the first property value of an attach or reattach reply that is, or holds
    /// when the parser decoded one since <paramref name="decodedBefore"/>, a
    /// <c>QuantizedTensor</c> breaking its own rules (docs/tensor-quantized.md, "Validation"):
    /// Execution <c>RuntimeException</c> with the rule's message; null when every value passes.
    /// </summary>
    AsyncException RefuseQuantizedState(PropertyValue[] values, long decodedBefore)
    {
        if (values == null)
            return null;

        foreach (var value in values)
            if (value != null
                && QuantizedTensor.RefusalOfReceived(value.Value, decodedBefore, ParsingWarehouse) is AsyncException refused)
                return refused;

        return null;
    }

    /// <summary>
    /// Tells the node to detach a resource whose attach or reattach this side refused, so that
    /// its notifications stop and do not start an attach of their own; nothing waits for it.
    /// </summary>
    void DetachRefused(uint id)
    {
        try
        {
            SendRequest(EpPacketRequest.DetachResource, id).Error(_ => { });
        }
        catch
        {
            // The connection is gone, and the node's attachment with it.
        }
    }

    private void FailResourceAttachment(
        uint id,
        AsyncReply<EpResource> reply,
        Exception exception)
    {
        ReleaseResourceRequest(id);
        _neededResources.Remove(id);
        ClearResourceFetchNode(id);
        reply.TriggerError(exception);
    }

    /// <summary>
    /// Ends the pending attach of <paramref name="id"/> and starts queued attaches that now
    /// fit under <c>MaximumPendingAttachmentsPerConnection</c>.
    /// </summary>
    void ReleaseResourceRequest(uint id)
    {
        _resourceRequests.Remove(id);
        StartQueuedAttachments();
    }

    void StartQueuedAttachments()
    {
        while (true)
        {
            uint id;
            AsyncReply<EpResource> queued;

            lock (_resourceRequests.SyncRoot)
            {
                var limit = ParsingWarehouse.Configuration.ResourceAttachments
                    .MaximumPendingAttachmentsPerConnection;

                if (_attachmentQueue.Count == 0
                    || (limit > 0 && _resourceRequests.Count >= limit))
                    return;

                id = _attachmentQueue.Dequeue();
                queued = _queuedAttachments[id];
                _queuedAttachments.Remove(id);
            }

            FetchResource(id, null)
                .Then(resource => queued.Trigger(resource))
                .Error(ex => queued.TriggerError(ex));
        }
    }

    /// <summary>Fails every queued attach, when the connection closes.</summary>
    internal void FailQueuedAttachments(Exception exception)
    {
        AsyncReply<EpResource>[] queued;

        lock (_resourceRequests.SyncRoot)
        {
            queued = _queuedAttachments.Values.ToArray();
            _queuedAttachments.Clear();
            _attachmentQueue.Clear();
        }

        foreach (var reply in queued)
        {
            try
            {
                reply.TriggerError(exception);
            }
            catch (Exception ex)
            {
                Global.Log(ex);
            }
        }
    }

    private bool TryReserveResourceAttachment(
        uint id,
        AsyncReply<EpResource> reply,
        uint[] requestSequence,
        out AsyncReply<EpResource> alternative)
    {
        lock (_resourceRequests.SyncRoot)
        {
            var existing = _resourceRequests[id];
            if (existing != null)
            {
                alternative = existing.Reply;
                return false;
            }

            if (_queuedAttachments.TryGetValue(id, out var waiting))
            {
                alternative = waiting;
                return false;
            }

            var configuration = ParsingWarehouse.Configuration.ResourceAttachments;
            var maximumAttached = configuration.MaximumAttachedResourcesPerConnection;

            // The entries are an upper bound of the live resources (an entry outlives its
            // resource until it is pruned), so they are walked only when the bound reaches the
            // limit, not on every attach. Queued attaches count as they will attach.
            if (maximumAttached > 0
                && _attachedResources.Count + _resourceRequests.Count + _queuedAttachments.Count
                    >= maximumAttached
                && LiveAttachedResources() + _resourceRequests.Count + _queuedAttachments.Count
                    >= maximumAttached)
            {
                alternative = AttachmentLimitError(
                    "The resource attachment limit for this connection was reached.");
                return false;
            }

            // A top-level attach beyond the pending limit waits for a slot, in order. An attach
            // within a chain (a resource a pending attach refers to) goes ahead: the attach that
            // holds the slot waits for it, so queueing it could never end.
            if (configuration.MaximumPendingAttachmentsPerConnection > 0
                && _resourceRequests.Count >= configuration.MaximumPendingAttachmentsPerConnection
                && requestSequence.Length <= 1)
            {
                var queued = new AsyncReply<EpResource>();
                _queuedAttachments.Add(id, queued);
                _attachmentQueue.Enqueue(id);
                alternative = queued;
                return false;
            }

            _resourceRequests.Add(
                id,
                new FetchRequestInfo<EpResource, uint>(reply, requestSequence));
            alternative = null;
            return true;
        }
    }

    // Prunes entries whose resource was collected and counts the others.
    int LiveAttachedResources()
    {
        lock (_attachedResources.SyncRoot)
        {
            var live = 0;
            var stale = new List<uint>();
            foreach (var pair in _attachedResources)
            {
                if (pair.Value != null && pair.Value.TryGetTarget(out _))
                    live++;
                else
                    stale.Add(pair.Key);
            }

            foreach (var staleId in stale)
                _attachedResources.Remove(staleId);

            return live;
        }
    }

    public AsyncReply<EpResource> FetchResource(uint id, uint[] requestSequence)
    {
        // While a reconnect restores resources, an id can be one of theirs.
        if (Volatile.Read(ref _restore) is { } restore
            && restore.TryFetch(id, requestSequence, out var restoring))
            return restoring;

        return FetchResourceNow(id, requestSequence);
    }

    AsyncReply<EpResource> FetchResourceNow(uint id, uint[] requestSequence)
    {
        //lock (fetchLock)
        //{
        EpResource resource = null;

        _attachedResources[id]?.TryGetTarget(out resource);

        if (resource != null)
        {
            Global.Counters["EpResourceAttachedCacheHit"]++;
            return new AsyncReply<EpResource>(resource);
        }

        resource = _neededResources[id];

        var requestInfo = _resourceRequests[id];

        // The resource that triggered this fetch (the tail of the chain), if any. Used to record
        // wait-for edges and to tell graph-internal references from app-facing fetches (no chain).
        uint? parent = requestSequence != null && requestSequence.Length > 0
            ? requestSequence[requestSequence.Length - 1]
            : (uint?)null;

        if (requestInfo != null)
        {
            // Same dependency chain (A->B->A): the placeholder is an internal node of the graph
            // currently being attached. The application only observes the chain's top-level reply,
            // which fires after full attachment, so returning the not-yet-attached placeholder here
            // is safe and breaks the reference cycle. NaiveWait skips this so that even same-chain
            // cycles deadlock (used to demonstrate the protection is necessary).
            if (DeadlockResolution != DeadlockResolutionMode.NaiveWait
                && resource != null && (requestSequence?.Contains(id) ?? false))
            {
                Global.Counters["EpResourceDeadLockSameChain"]++;
                CycleBreakCount++;
                return new AsyncReply<EpResource>(resource);
            }

            // Decide whether to break the wait by returning the placeholder:
            //  - Legacy: hand it to ANY cross-chain requester (over-eager; the bug under study).
            //  - WaitWithCycleDetection: only on a genuine wait-for cycle.
            //  - NaiveWait: never — always wait below (deadlocks on cycles).
            var breakCycle = resource != null && DeadlockResolution switch
            {
                DeadlockResolutionMode.LegacyCrossChainPlaceholder => requestInfo.RequestSequence.Contains(id),
                DeadlockResolutionMode.WaitWithCycleDetection => HasWaitForCycle(id, requestSequence, _resourcesFetchBlockedOn),
                _ => false,
            };

            if (breakCycle)
            {
                Global.Counters["EpResourceDeadLockCrossChain"]++;
                CycleBreakCount++;

                // Instrumentation: a placeholder handed out where there is no genuine wait-for cycle
                // is an unnecessary, partial delivery — the new resolver would have waited for full
                // attachment instead. This counts the legacy resolver's over-eager placeholders.
                if (DeadlockResolution == DeadlockResolutionMode.LegacyCrossChainPlaceholder
                    && !HasWaitForCycle(id, requestSequence, _resourcesFetchBlockedOn))
                {
                    Global.Counters["EpResourceUnnecessaryPlaceholder"]++;
                    UnnecessaryPlaceholderCount++;
                }

                return new AsyncReply<EpResource>(resource);
            }

            // Otherwise an independent or application-facing requester: wait for the in-flight
            // attachment to complete fully rather than exposing a partially attached resource.
            Global.Counters["EpResourcePendingCacheHit"]++;
            if (parent != null)
                AddResourceFetchBlock(parent.Value, id);
            return requestInfo.Reply;
        }
        else if (resource != null && resource.Status != ResourceStatus.Suspended)
        {
            // @REVIEW: this should never happen
            Global.Log("DCON", LogType.Error, "Resource not moved to attached.");
            return new AsyncReply<EpResource>(resource);

        }

        var newSequence = requestSequence != null ? requestSequence.Concat(new uint[] { id }).ToArray() : new uint[] { id };

        var reply = new AsyncReply<EpResource>();
        if (!TryReserveResourceAttachment(id, reply, newSequence, out var alternative))
            return alternative;

        // This fetch's parent now waits on `id` until it attaches.
        if (parent != null)
            AddResourceFetchBlock(parent.Value, id);

        ResourceAttachRequestCount++;
        SendRequest(EpPacketRequest.AttachResource, id)
                    .Then((result) =>
                    {
                        if (result == null)
                        {
                            FailResourceAttachment(
                                id,
                                reply,
                                new AsyncException(
                                    ErrorType.Management,
                                    (ushort)ExceptionCode.ResourceNotFound,
                                    "Null response"));
                            return;
                        }

                        // TypeId, Generation, Revision, Link, Hops, PropertyValue[]
                        var args = (object[])result;
                        var typeId = Convert.ToUInt64(args[0]);
                        var cursor = new ResourceCursor(
                            new Guid((byte[])args[1]),
                            Convert.ToUInt64(args[2]));
                        var link = (string)args[3];
                        var hops = Convert.ToByte(args[4]);
                        var pvData = (byte[])args[5];


                        var typeDef = resource != null ?
                                      resource.Instance.Definition as RemoteTypeDef
                                      // The connection's own id map, never a warehouse-wide id key: ids are
                                      // only valid for one connection (docs/typedef-sync.md).
                                      : _cachedTypeDefs[typeId];


                        var initResource = (EpResource dr) =>
                        {
                            var decodedBefore = WellKnownTypeDefs.RecordsDecoded;
                            var parsedReply = DataDeserializer.PropertyValueArrayParserAsync(pvData, 0, (uint)pvData.Length, this, newSequence);

                            parsedReply.Then(results =>
                            {
                                var pvs = results as PropertyValue[];

                                // A record the reply holds that breaks its own rules fails the
                                // attach of this resource (docs/tensor-quantized.md, "Validation").
                                var refused = RefuseQuantizedState(pvs, decodedBefore);
                                if (refused != null)
                                {
                                    FailResourceAttachment(id, reply, refused);
                                    DetachRefused(id);
                                    return;
                                }

                                dr._Attach(pvs, cursor);
                                // Progress signal: a resource has fully attached. Used by tests to
                                // distinguish a true deadlock (no progress while requests pend) from
                                // merely slow processing (these counters keep advancing).
                                Global.Counters["EpResourceAttached"]++;
                                AttachedResourceCount++;
                                ReleaseResourceRequest(id);
                                // move from needed to attached.
                                _neededResources.Remove(id);
                                _attachedResources[id] = new WeakReference<EpResource>(dr);
                                // attached: no longer part of the in-flight wait-for graph.
                                ClearResourceFetchNode(id);

                                // Tensors within the connection's bound are loaded before the
                                // attach completes, so typed code finds them (docs/tensor-large.md).
                                dr._LoadWanted().Then(_ =>
                                {
                                    TryPublishDeliveredRoots();
                                    reply.Trigger(dr);
                                }).Error(ex => reply.TriggerError(ex));
                            }).Error(ex => FailResourceAttachment(id, reply, ex));
                        };

                        if (typeDef == null)
                        {
                            FetchTypeDef(typeId, null).Then((td) =>
                            {
                                // typeId, ResourceAge, ResourceLink, Content
                                if (resource == null)
                                {
                                    if (td.ProxyType != null)
                                        resource = Activator.CreateInstance(td.ProxyType, this, id, cursor.Revision, link) as EpResource;
                                    else
                                        resource = new EpResource(this, id, cursor.Revision, link);

                                    resource.ResourceDefinition = td;
                                    typeDef = td;
                                    // Register the placeholder before parsing properties so cyclic
                                    // references in the graph can resolve back to this instance.
                                    _neededResources[id] = resource;
                                    Instance.Warehouse.Put(Instance.Link + "/" + id.ToString(), resource)
                                        .Then(initResource)
                                        .Error(ex => FailResourceAttachment(id, reply, ex));

                                }
                                else
                                {
                                    initResource(resource);
                                }
                            }).Error(ex => FailResourceAttachment(id, reply, ex));
                        }
                        else
                        {
                            if (resource == null)
                            {
                                if (typeDef.ProxyType != null)
                                    resource = Activator.CreateInstance(typeDef.ProxyType, this, id, cursor.Revision, link) as EpResource;
                                else
                                    resource = new EpResource(this, id, cursor.Revision, link);

                                resource.ResourceDefinition = typeDef;

                                // Register the placeholder before parsing properties so cyclic
                                // references in the graph can resolve back to this instance.
                                _neededResources[id] = resource;
                                Instance.Warehouse.Put(this.Instance.Link + "/" + id.ToString(), resource)
                                    .Then(initResource)
                                    .Error(ex => FailResourceAttachment(id, reply, ex));
                            }
                            else
                            {
                                initResource(resource);
                            }
                        }

                    }).Error(ex =>
                    {
                        // Failed to attach: drop the in-flight request and wait-for edges so a
                        // later retry is not blocked by a stale entry.
                        FailResourceAttachment(id, reply, ex);
                    });


        return reply;
        //}
    }



    /// <summary>
    /// Asks the node for the whole state of a resource that is attached on this connection,
    /// and merges it. A proxy does this when a notification cannot be applied to the value it
    /// holds, so that it never guesses (docs/tensor-type.md, "Region updates").
    /// </summary>
    /// <summary>
    /// The whole state of a resource from a node that does not answer a reattach, in the shape
    /// of a reattach reply: the id, the type, the cursor, the link, the hops, a reset, and the
    /// properties as an attach sends them.
    /// </summary>
    AsyncReply RequestWholeState(object resourceLinkOrId, bool detachFirst)
    {
        var reply = new AsyncReply();
        Interlocked.Increment(ref WholeStateRequestCount);

        void Attach(uint id)
        {
            SendRequest(EpPacketRequest.AttachResource, id).Then(result =>
            {
                if (!(result is object[] args) || args.Length < 6)
                {
                    reply.TriggerError(new AsyncException(ErrorType.Management,
                        (ushort)ExceptionCode.ParseError, "The attach reply could not be read."));
                    return;
                }

                reply.Trigger(new object[] { id, args[0], args[1], args[2], args[3], args[4], true, args[5] });
            }).Error(ex => reply.TriggerError(ex));
        }

        void Start(uint id)
        {
            if (detachFirst)
                SendRequest(EpPacketRequest.DetachResource, id).Then(_ => Attach(id)).Error(_ => Attach(id));
            else
                Attach(id);
        }

        if (resourceLinkOrId is string link)
        {
            SendRequest(EpPacketRequest.GetResourceIdByLink, link).Then(result =>
            {
                if (result == null)
                    reply.TriggerError(new AsyncException(ErrorType.Management,
                        (ushort)ExceptionCode.ResourceNotFound, "Null response"));
                else
                    Start(Convert.ToUInt32(result));
            }).Error(ex => reply.TriggerError(ex));
        }
        else
        {
            Start(Convert.ToUInt32(resourceLinkOrId));
        }

        return reply;
    }

    // The properties of an attach reply, keyed as a reattach keys them.
    AsyncReply<Map<ushort, PropertyValue>> ParseWholeState(byte[] data, uint[] sequence)
    {
        var reply = new AsyncReply<Map<ushort, PropertyValue>>();

        DataDeserializer.PropertyValueArrayParserAsync(data, 0, (uint)data.Length, this, sequence).Then(results =>
        {
            var state = new Map<ushort, PropertyValue>();

            if (results is PropertyValue[] values)
                for (var i = 0; i < values.Length; i++)
                    state.Add((ushort)i, values[i]);

            reply.Trigger(state);
        }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>How often a whole state was asked for by attaching again. For tests.</summary>
    internal int WholeStateRequestCount;

    internal AsyncReply<bool> Resynchronize(EpResource resource)
    {
        var reply = new AsyncReply<bool>();

        // A node that does not reattach is asked by detaching and attaching again
        // (docs/protocol-compatibility.md, "Features"). The node forgets the event
        // subscriptions of a detached resource, so they are made again.
        var whole = !Supports(EpFeature.Reattach);

        // A cursor no node generation matches is answered with every property.
        (whole
            ? RequestWholeState(resource.ResourceInstanceId, detachFirst: true)
            : SendRequest(
                EpPacketRequest.ReattachResource,
                resource.ResourceInstanceId,
                Guid.Empty.ToByteArray(),
                (ulong)0)).Then(result =>
        {
            if (result == null)
            {
                reply.TriggerError(new AsyncException(ErrorType.Management,
                    (ushort)ExceptionCode.ResourceNotFound, "Null response"));
                return;
            }

            // resolvedId, typeId, generation, revision, link, hops, reset, delta
            var args = (object[])result;
            var resolvedId = Convert.ToUInt32(args[0]);
            var remoteCursor = new ResourceCursor(
                new Guid((byte[])args[2]),
                Convert.ToUInt64(args[3]));
            var deltaData = (byte[])args[7];
            var decodedBefore = WellKnownTypeDefs.RecordsDecoded;

            (whole
                ? ParseWholeState(deltaData, new uint[] { resolvedId })
                : DataDeserializer.PropertyValueMapParserAsync(deltaData, 0, (uint)deltaData.Length, this, new uint[] { resolvedId }))
                .Then(delta =>
                {
                    // A snapshot that holds a QuantizedTensor breaking a rule fails the whole
                    // resynchronization: nothing of it is merged, and it is not asked for again
                    // on its own (docs/tensor-quantized.md, "Validation").
                    if (RefuseQuantizedState(delta?.Values.ToArray(), decodedBefore) is AsyncException refused)
                    {
                        reply.TriggerError(refused);
                        return;
                    }

                    resource._Resynchronize(delta, remoteCursor);
                    if (whole)
                        resource._Resubscribe();
                    reply.Trigger(true);
                })
                .Error(ex => reply.TriggerError(ex));
        }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>
    /// Fetch a resource from the other end
    /// </summary>
    /// <param name="id">Resource Id</param>
    /// <returns>DistributedResource</returns>
    /// 
    /// <summary>
    /// Re-attaches an already-known resource after reconnection using its last-known cursor. The peer
    /// returns only the properties modified after <paramref name="cursor"/> (the delta), which are
    /// merged into the existing instance instead of re-fetching everything. Falls back to a full
    /// <see cref="FetchResource"/> if there is no prior state to merge into.
    /// </summary>
    /// <param name="resourceLinkOrId">
    /// A <see cref="string"/> link or a <see cref="uint"/> id. Prefer the link: the remote node's
    /// instance id is not permanent (the resource may have been cleared from memory and recreated
    /// under a different id while disconnected), but the link is — passing it resolves the current
    /// id and reattaches in a single round trip instead of a separate GetResourceIdByLink first.
    /// </param>
    public AsyncReply<EpResource> Reattach(
        object resourceLinkOrId,
        ResourceCursor cursor,
        EpResource resource)
    {
        // The already-attached / already-in-flight fast paths only apply when we
        // already know a specific id — a link's current id isn't known until the
        // server resolves it. (Concurrent duplicate reattach-by-link calls for the
        // same resource aren't deduplicated the way FetchResource dedupes concurrent
        // attach-by-id calls; the sole caller today — the reconnect loop — only ever
        // calls this once per resource per reconnect, so this is a deliberate
        // simplification, not an oversight.)
        if (resourceLinkOrId is uint knownId)
        {
            EpResource attachedResource = null;
            _attachedResources[knownId]?.TryGetTarget(out attachedResource);
            if (attachedResource != null)
                return new AsyncReply<EpResource>(attachedResource);

            var existing = _resourceRequests[knownId];
            if (existing != null)
                return existing.Reply;
        }

        var reply = new AsyncReply<EpResource>();
        ResourceAttachRequestCount++;

        var restore = Volatile.Read(ref _restore);
        if (restore != null && !restore.Expects(resource))
            restore = null;

        // The age of each tensor this proxy holds, so that the node answers with the elements
        // that changed and not with the tensor (docs/tensor-reattach.md).
        var proxyAges = resource._ReattachAges(ReattachWithAges);

        // A node that does not reattach is attached to again, and its whole state merged
        // into this proxy (docs/protocol-compatibility.md, "Features").
        var whole = !Supports(EpFeature.Reattach);

        (whole
            ? RequestWholeState(resourceLinkOrId, detachFirst: false)
            : proxyAges != null
            ? SendRequest(
                EpPacketRequest.ReattachResource,
                resourceLinkOrId,
                cursor.Generation.ToByteArray(),
                cursor.Revision,
                proxyAges)
            : SendRequest(
                EpPacketRequest.ReattachResource,
                resourceLinkOrId,
                cursor.Generation.ToByteArray(),
                cursor.Revision)).Then(result =>
        {
            if (result == null)
            {
                reply.TriggerError(new AsyncException(ErrorType.Management,
                        (ushort)ExceptionCode.ResourceNotFound, "Null response"));
                return;
            }

            // resolvedId, typeId, generation, revision, link, hops, reset, delta
            var args = (object[])result;
            var resolvedId = Convert.ToUInt32(args[0]);
            var remoteCursor = new ResourceCursor(
                new Guid((byte[])args[2]),
                Convert.ToUInt64(args[3]));
            var deltaData = (byte[])args[7];
            var regionDeltas = args.Length > 8 ? args[8] : null;
            var sequence = new uint[] { resolvedId };
            var oldId = resource.ResourceInstanceId;
            var decodedBefore = WellKnownTypeDefs.RecordsDecoded;

            // Before the delta is read: what it refers to may wait for this id.
            restore?.Identified(resource, resolvedId, reply);

            (whole
                ? ParseWholeState(deltaData, sequence)
                : DataDeserializer.PropertyValueMapParserAsync(deltaData, 0, (uint)deltaData.Length, this, sequence))
                .Then(delta =>
                {
                    // A record the delta holds that breaks its own rules fails the reattach of
                    // this resource before the proxy takes anything of it: it keeps its identity
                    // and cursor, is no longer attached here, and is not reattached on its own
                    // (docs/tensor-quantized.md, "Validation"). The node is told to detach it, so
                    // that its notifications do not start an attach of their own.
                    var refused = RefuseQuantizedState(delta?.Values.ToArray(), decodedBefore);
                    if (refused != null)
                    {
                        var attachedRef = _attachedResources[oldId];
                        if (attachedRef != null && attachedRef.TryGetTarget(out var attached)
                            && ReferenceEquals(attached, resource))
                            _attachedResources.Remove(oldId);
                        _suspendedResources.Remove(oldId);
                        resource._RefuseReattach();
                        DetachRefused(resolvedId);
                        reply.TriggerError(refused);
                        return;
                    }

                    if (resolvedId != oldId)
                    {
                        // Re-key our own tracking to the id the server actually
                        // resolved the link to — see the id-is-not-permanent note above.
                        resource.ResourceInstanceId = resolvedId;

                        // Only evict oldId's entries if they still point to THIS
                        // resource. If the remote node reused oldId for a different
                        // resource (freed, then reassigned) and something else
                        // concurrently attached it while this reattach was in
                        // flight, a blind Remove(oldId) would wrongly evict that
                        // unrelated resource's own valid tracking.
                        var oldAttachedRef = _attachedResources[oldId];
                        if (oldAttachedRef != null
                            && oldAttachedRef.TryGetTarget(out var oldAttached)
                            && ReferenceEquals(oldAttached, resource))
                            _attachedResources.Remove(oldId);

                        if (ReferenceEquals(_neededResources[oldId], resource))
                            _neededResources.Remove(oldId);

                        // Safe unconditionally: this dictionary just marks "still
                        // suspended, needs restoring", which is false either way now
                        // that we're mid-reattach — no risk of evicting something
                        // unrelated's meaningful state. (Already removed by the
                        // reconnect loop's own pre-cleanup in the common case.)
                        _suspendedResources.Remove(oldId);

                        // Reattach() never reserves a _resourceRequests entry before
                        // sending the request (see the fast-path comment above), so
                        // there is nothing of ours to remove here — left out
                        // entirely rather than risk canceling an unrelated in-flight
                        // request that happens to share the reused oldId.
                    }

                    if (!resource._Reattach(delta, remoteCursor, regionDeltas))
                    {
                        // No prior state to merge into — perform a full attach instead.
                        ReleaseResourceRequest(resolvedId);
                        FetchResourceNow(resolvedId, null).Then(r => reply.Trigger(r)).Error(ex => reply.TriggerError(ex));
                        return;
                    }

                    ReleaseResourceRequest(resolvedId);
                    _neededResources.Remove(resolvedId);
                    _attachedResources[resolvedId] = new WeakReference<EpResource>(resource);
                    ClearResourceFetchNode(resolvedId);
                    // TryPublishDeliveredRoots() alone isn't enough here: it only
                    // re-checks resources tracked in _deliveredRoots, which a
                    // resource that attached cleanly on its *first* attempt
                    // (the common case) never enters — see TrackDeliveredRoot's
                    // early return. Without this, a reattached resource stays
                    // stuck at ResourceStatus.Attached forever after a
                    // reconnect, since nothing else ever calls Publish() on it.
                    PublishGraph(resource);
                    TryPublishDeliveredRoots();
                    reply.Trigger(resource);
                })
                .Error(ex =>
                {
                    ReleaseResourceRequest(resolvedId);
                    ClearResourceFetchNode(resolvedId);
                    reply.TriggerError(ex);
                });
        }).Error(ex => reply.TriggerError(ex));
        // No _resourceRequests/fetch-node cleanup needed here: unlike
        // FetchResource's id-based path, this method never reserves an
        // entry before the request is sent (see the fast-path comment
        // above), so there is nothing to unwind if the request itself fails.

        return reply;
    }

    //object fetchResourceLock = new object();
    public AsyncReply<RemoteTypeDef> FetchTypeDef(ulong id, ulong[] requestSequence)
    {
        //Console.WriteLine($"Fetching typedef {id} {Instance.Warehouse.GetHashCode()}");

        // A well-known definition is built in and never fetched (docs/tensor-quantized.md).
        if (WellKnownTypeDefs.IsWellKnown(id))
        {
            var refused = new AsyncReply<RemoteTypeDef>();
            refused.TriggerError(WellKnownTypeDefs.FromPeerError(id));
            return refused;
        }

        RemoteTypeDef typeDef = _cachedTypeDefs[id];

        if (typeDef != null)
            return new AsyncReply<RemoteTypeDef>(typeDef);

        typeDef = _neededTypeDefs[id];

        var requestInfo = _typeDefRequests[id];

        // The type definition that triggered this fetch (the tail of the chain), if any. Used to
        // record wait-for edges and to distinguish graph-internal typedef parsing from
        // application-facing fetches.
        ulong? parent = requestSequence != null && requestSequence.Length > 0
            ? requestSequence[requestSequence.Length - 1]
            : (ulong?)null;

        if (requestInfo != null)
        {
            if (DeadlockResolution != DeadlockResolutionMode.NaiveWait
                && typeDef != null && (requestSequence?.Contains(id) ?? false))
            {
                // Same dependency chain (A->B->A): return the in-progress placeholder to break
                // the reference cycle. NaiveWait skips this for deadlock detection experiments.
                return new AsyncReply<RemoteTypeDef>(typeDef);
            }

            var breakCycle = typeDef != null && DeadlockResolution switch
            {
                DeadlockResolutionMode.LegacyCrossChainPlaceholder => requestInfo.RequestSequence.Contains(id),
                DeadlockResolutionMode.WaitWithCycleDetection => HasWaitForCycle(id, requestSequence, _typeDefsFetchBlockedOn),
                _ => false,
            };

            if (breakCycle)
            {
                return new AsyncReply<RemoteTypeDef>(typeDef);
            }

            if (parent != null)
                AddTypeDefFetchBlock(parent.Value, id);
            return requestInfo.Reply;
        }

        //Console.WriteLine($"Sent typedef {id} {Instance.Warehouse.GetHashCode()}");

        var newSequence = requestSequence != null ? requestSequence.Concat(new ulong[] { id }).ToArray() : new ulong[] { id };

        var reply = new AsyncReply<RemoteTypeDef>();
        _typeDefRequests.Add(id, new FetchRequestInfo<RemoteTypeDef, ulong>(reply, newSequence));

        if (parent != null)
            AddTypeDefFetchBlock(parent.Value, id);

        SendRequest(EpPacketRequest.TypeDefById, id)
                    .Then((result) =>
                    {
                        if (result == null)
                        {
                            _typeDefRequests.Remove(id);
                            ClearTypeDefFetchNode(id);
                            reply.TriggerError(new AsyncException(ErrorType.Management,
                                    (ushort)ExceptionCode.ResourceNotFound, "Null response"));
                            return;
                        }

                        // TypeDef Data
                        //var args = (object[])result;
                        var typeDefData = (byte[])result;

                        var od = new RemoteTypeDef();
                        _neededTypeDefs[id] = od;

                        RemoteTypeDef.Parse(od, this.RemoteDomain, typeDefData, this, newSequence).Then(td =>
                        {
                            _typeDefRequests.Remove(id);
                            // move from needed to attached.
                            _neededTypeDefs.Remove(id);
                            _cachedTypeDefs[id] = td;
                            ClearTypeDefFetchNode(id);

                            reply.Trigger(td);

                        }).Error(ex =>
                        {
                            _typeDefRequests.Remove(id);
                            _neededTypeDefs.Remove(id);
                            ClearTypeDefFetchNode(id);
                            reply.TriggerError(ex);
                        });

                    }).Error(ex =>
                    {
                        _typeDefRequests.Remove(id);
                        ClearTypeDefFetchNode(id);
                        reply.TriggerError(ex);
                    });

        return reply;

    }

    /// <summary>
    /// Query resources at specific link.
    /// </summary>
    /// <param name="path">Link path.</param>
    /// <returns></returns>
    public AsyncReply<IResource[]> Query(string path)
    {
        var str = DC.ToBytes(path);
        var reply = new AsyncReply<IResource[]>();

        SendRequest(EpPacketRequest.Query, path)
                    .Then(result =>
                    {
                        var resources = result switch
                        {
                            IResource[] values => values,
                            object[] values => values.Cast<IResource>().ToArray(),
                            _ => throw new InvalidCastException($"Expected a resource array, received {result?.GetType().FullName ?? "null"}.")
                        };

                        reply.Trigger(resources);
                    }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    public AsyncReply<ulong[]> GetTypeDefIds(string[] fullNames)
    {
        var reply = new AsyncReply<ulong[]>();

        // One list argument, whatever its length (a spread array of one name is a bare string).
        SendRequest(EpPacketRequest.TypeDefIdsByNames, new object[] { fullNames })
                    .Then(result =>
                    {
                        reply.Trigger((ulong[])result);
                    }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>
    /// Create a new resource.
    /// </summary>
    /// <param name="path">Resource path.</param>
    /// <param name="type">Type definition.</param>
    /// <param name="properties">Values for the resource properties.</param>
    /// <param name="attributes">Resource attributes.</param>
    /// <returns>New resource instance</returns>
    public AsyncReply<EpResource> Create(string path, TypeDef type, Map<string, object> properties, Map<string, object> attributes)
    {
        var reply = new AsyncReply<EpResource>();

        SendRequest(EpPacketRequest.CreateResource, path, type.Id, type.CastProperties(properties), attributes)
            .Then(r => reply.Trigger((EpResource)r))
            .Warning((l, m) => reply.TriggerWarning(l, m))
            .Error(e => reply.TriggerError(e));

        return reply;
    }

    private bool TryBeginPeerAttachment(
        uint resourceId,
        out ExceptionCode exceptionCode,
        out string exceptionMessage,
        bool reattach = false)
    {
        lock (_subscriptionsLock)
        {
            var configuration = ParsingWarehouse.Configuration.ResourceAttachments;
            var alreadyAttached = _subscriptions.Keys.Any(
                resource => resource.Instance?.Id == resourceId);

            // A reattach of a resource this connection has attached is how a peer asks for the
            // state again when its copy cannot be trusted (docs/tensor-type.md, "Region
            // updates"). It replaces the attachment and does not add one.
            var replaces = reattach && alreadyAttached;

            if (configuration.RejectDuplicateAttachments
                && ((alreadyAttached && !replaces) || _peerAttachmentRequests.Contains(resourceId)))
            {
                exceptionCode = ExceptionCode.AlreadyAttached;
                exceptionMessage = $"Resource {resourceId} is already attached or being attached by this connection.";
                return false;
            }

            if (configuration.MaximumPendingAttachmentsPerConnection > 0
                && _peerAttachmentRequests.Count >= configuration.MaximumPendingAttachmentsPerConnection)
            {
                exceptionCode = ExceptionCode.AttachmentLimitExceeded;
                exceptionMessage = "The pending resource attachment limit for this connection was reached.";
                return false;
            }

            if (configuration.MaximumAttachedResourcesPerConnection > 0
                && _subscriptions.Count - (replaces ? 1 : 0) + _peerAttachmentRequests.Count
                    >= configuration.MaximumAttachedResourcesPerConnection)
            {
                exceptionCode = ExceptionCode.AttachmentLimitExceeded;
                exceptionMessage = "The resource attachment limit for this connection was reached.";
                return false;
            }

            _peerAttachmentRequests.Add(resourceId);
            exceptionCode = default;
            exceptionMessage = null;
            return true;
        }
    }

    private void EndPeerAttachment(uint resourceId)
    {
        lock (_subscriptionsLock)
            _peerAttachmentRequests.Remove(resourceId);
    }

    private void Subscribe(IResource resource)
    {
        lock (_subscriptionsLock)
        {
            if (_subscriptions.ContainsKey(resource))
                return;

            resource.Instance.EventOccurred += Instance_EventOccurred;
            resource.Instance.CustomEventOccurred += Instance_CustomEventOccurred;
            resource.Instance.PropertyModified += Instance_PropertyModified;
            resource.Instance.Destroyed += Instance_ResourceDestroyed;

            _subscriptions.Add(resource, new List<ushort>());
        }
    }

    private void Unsubscribe(IResource resource)
    {
        List<ushort> held = null;
        lock (_subscriptionsLock)
        {
            _subscriptions.TryGetValue(resource, out held);
            RemoveHandlers(resource);

            _subscriptions.Remove(resource);
        }

        if (held != null)
            ReleaseRelayHolds(resource, held);

        TakeStaleProperties(resource);
    }

    // A resource removed from the warehouse has no instance left to raise anything.
    private void RemoveHandlers(IResource resource)
    {
        var instance = resource.Instance;
        if (instance == null)
            return;

        instance.EventOccurred -= Instance_EventOccurred;
        instance.CustomEventOccurred -= Instance_CustomEventOccurred;
        instance.PropertyModified -= Instance_PropertyModified;
        instance.Destroyed -= Instance_ResourceDestroyed;
    }

    // The holds this connection has on the events of a proxy end with it, so that the last
    // peer to leave, by any way, ends the subscription where the resource is.
    static void ReleaseRelayHolds(IResource resource, List<ushort> indexes)
    {
        if (!(resource is EpResource proxy) || indexes.Count == 0)
            return;

        foreach (var index in indexes.ToArray())
        {
            try
            {
                proxy.ReleaseSubscription(proxy.Instance?.Definition?.GetEventDefByIndex(index))
                    .Error(_ => { });
            }
            catch (Exception ex)
            {
                Global.Log("EpConnection", LogType.Warning, ex.ToString());
            }
        }
    }

    private void UnsubscribeAll()
    {
        KeyValuePair<IResource, List<ushort>>[] held;
        lock (_subscriptionsLock)
        {
            held = _subscriptions.Where(x => x.Key is EpResource && x.Value.Count > 0).ToArray();
            foreach (var resource in _subscriptions.Keys)
                RemoveHandlers(resource);

            _subscriptions.Clear();
            _peerAttachmentRequests.Clear();
        }

        foreach (var entry in held)
            ReleaseRelayHolds(entry.Key, entry.Value);

        ClearStaleProperties();
    }

    private void Instance_ResourceDestroyed(IResource resource)
    {
        var instance = resource.Instance;

        Unsubscribe(resource);

        if (instance == null)
            return;

        // compose the packet
        SendNotification(EpPacketNotification.ResourceDestroyed, instance.Id);
    }

    private void Instance_PropertyModified(PropertyModificationInfo info)
    {
        // Attachment permission does not imply property-read permission. A
        // method-only resource can be attached so its exported functions are
        // callable while all of its properties remain private. Re-evaluate the
        // property operation before broadcasting each modification, matching
        // the permission checks already applied to event notifications.
        if (!IsOperationAllowed(info.Resource, info.PropertyDef, ActionType.GetProperty))
            return;

        // Whole value or region, composed once for all connections when it is a tensor, and
        // never dropped silently when the peer is slow (EpConnectionStateDelivery.cs).
        SendPropertyModification(info);
    }

    private void Instance_CustomEventOccurred(CustomEventOccurredInfo info)
    {
        var instance = info.Resource.Instance;
        if (instance == null)
            return;

        if (info.EventDef.Subscribable)
        {
            lock (_subscriptionsLock)
            {
                // check the client requested listen
                if (!_subscriptions.ContainsKey(info.Resource))
                    return;

                if (!_subscriptions[info.Resource].Contains(info.EventDef.Index))
                    return;
            }
        }

        if (!info.Receivers(_session))
            return;

        if (!IsOperationAllowed(info.Resource, info.EventDef, ActionType.ReceiveEvent, info.Issuer))
            return;


        // compose the packet
        SendEvent(instance.Id, info.EventDef.Index,
                          instance.Id,
                          info.Cursor.Generation.ToByteArray(),
                          info.Cursor.Revision,
                          info.RecordedAt,
                          info.EventDef.Index,
                          info.Value);
    }

    private void Instance_EventOccurred(EventOccurredInfo info)
    {
        var instance = info.Resource.Instance;
        if (instance == null)
            return;

        if (info.Definition.Subscribable)
        {
            lock (_subscriptionsLock)
            {
                // check the client requested listen
                if (!_subscriptions.ContainsKey(info.Resource))
                    return;

                if (!_subscriptions[info.Resource].Contains(info.Definition.Index))
                    return;
            }
        }

        if (!IsOperationAllowed(info.Resource, info.Definition, ActionType.ReceiveEvent))
            return;

        // compose the packet
        SendEvent(instance.Id, info.Definition.Index,
            instance.Id,
            info.Cursor.Generation.ToByteArray(),
            info.Cursor.Revision,
            info.RecordedAt,
            info.Definition.Index,
            info.Value);
    }



    void EpRequestKeepAlive(uint callback, PlainTdu tdu)
    {

        var (offset, length, args) = DataDeserializer.LimitedCountListParser(tdu.Data, tdu.PayloadOffset,
                                                                     tdu.PayloadLength, Instance.Warehouse);

        var peerTime = (DateTime)args[0];
        var interval = Convert.ToUInt32(args[1]);

        uint jitter = 0;

        var now = DateTime.UtcNow;

        if (_lastKeepAliveReceived != null)
        {
            var diff = (uint)(now - (DateTime)_lastKeepAliveReceived).TotalMilliseconds;
            jitter = (uint)Math.Abs((int)diff - (int)interval);
        }

        SendReply(EpPacketReply.Completed, callback, now, jitter);

        _lastKeepAliveReceived = now;
    }
}
