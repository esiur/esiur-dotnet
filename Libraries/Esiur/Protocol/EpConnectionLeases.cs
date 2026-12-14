#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Esiur.Core;
using Esiur.Data;
using Esiur.Misc;
using Esiur.Net.Packets;
using Esiur.Net.Sockets;
using Esiur.Resource;

namespace Esiur.Protocol;

// The lease tables of a connection (docs/tensor-arguments.md, "Owner: serving a lease",
// "Holder: loading a lease", "Implementation notes"): the leases this side owns, served with
// `GetLeaseRegion` behind the sender guard and ended by their call, their idle deadline or
// `LeaseEnded`; and the leases this side holds, read through handles in chunks within one read
// window per connection. Both belong to a session: a close clears them, and every handle of the
// closed session is dead from then on, even if the same connection object reconnects. The call
// flow (which tensors are leased, loading arguments and results, return to owner) uses the
// registration API of ConnectionLeases.
partial class EpConnection
{
    long? _inlineTensorLimit;

    /// <summary>
    /// A tensor of more bytes than this is sent to the peer as a head, without its elements,
    /// whatever the peer allows: a property value (docs/tensor-large.md), an argument or a return
    /// value, which is leased (docs/tensor-arguments.md, "Sender: head or inline"). 0 leaves the
    /// decision to the limits the peer advertises. A connection a server accepted takes
    /// <see cref="EpServer.InlineTensorLimit"/> until it is set here; a client sets its own.
    /// </summary>
    public long InlineTensorLimit
    {
        get => _inlineTensorLimit ?? _server?.InlineTensorLimit ?? 0;
        set => _inlineTensorLimit = value;
    }

    // Tensors above the limits as arguments and return values (docs/tensor-arguments.md, "Limits
    // and memory bounds"). Each is local to this side, and 0 is no bound unless said otherwise.

    /// <summary>Node: bytes of leased arguments loaded for the calls in progress on this connection.</summary>
    public long MaximumArgumentLoad { get; set; } = 256L * 1024 * 1024;

    /// <summary>Caller: bytes of the leased tensors of one result loaded by default.</summary>
    public long MaximumResultLoad { get; set; } = 256L * 1024 * 1024;

    /// <summary>Owner: bytes of the result leases held for this connection.</summary>
    public long MaximumLeasedBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>
    /// Owner: result and forwarding leases held for this connection. A relay's forwarding lease
    /// counts against the downstream connection whose call or reply caused it.
    /// </summary>
    public int MaximumLeases { get; set; } = 1024;

    /// <summary>
    /// Owner: a result or forwarding lease with no read and no call naming it for this long ends,
    /// with <c>LeaseEnded</c> <see cref="ExceptionCode.Timeout"/>. Zero (or less): never.
    /// </summary>
    public TimeSpan LeaseIdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Owner: lease reads of this connection waiting behind the sender guard; one more is answered
    /// <see cref="ExceptionCode.RateLimitExceeded"/>.
    /// </summary>
    public int MaximumPendingLeaseReads { get; set; } = 64;

    /// <summary>
    /// Owner: which leases are copied when they are registered, so that a lease is a snapshot
    /// (docs/tensor-arguments.md, "Owner: serving a lease"). <see cref="Protocol.LeaseCopies.Results"/>
    /// (the default) copies a result lease and serves an argument lease by reference.
    /// </summary>
    public LeaseCopies LeaseCopies { get; set; } = LeaseCopies.Results;

    /// <summary>
    /// Holder: lease reads outstanding on this connection, shared by every load and handle read.
    /// A value below 1 counts as 1.
    /// </summary>
    public int LeaseReadWindow { get; set; } = 4;

    /// <summary>
    /// Holder: a lease read, or a call waiting for argument admission, with no progress for this
    /// long fails with <see cref="ExceptionCode.Timeout"/>. Zero (or less): no limit.
    /// </summary>
    public TimeSpan LeaseStallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    ConnectionLeases? _leaseTables;

    /// <summary>
    /// The leases this side owns and holds on this connection, for the session that is open
    /// (docs/tensor-arguments.md, "Implementation notes").
    /// </summary>
    internal ConnectionLeases LeaseTables
    {
        get
        {
            var tables = Volatile.Read(ref _leaseTables);
            if (tables != null)
                return tables;

            Interlocked.CompareExchange(ref _leaseTables, new ConnectionLeases(this), null);
            return _leaseTables!;
        }
    }

    /// <summary>How often a guard with waiting reads looks at the socket again, in milliseconds.</summary>
    internal static int LeaseDrainPollMilliseconds = 50;

    /// <summary>Replaces what the socket reports as unsent, for the sender guard. For tests.</summary>
    internal Func<long>? LeaseUnsentBytesOverride { get; set; }

    /// <summary>
    /// Whether the session is open: between a close and the next session nothing is registered
    /// and nothing is sent (docs/tensor-arguments.md, "Failure, timeout and connection loss").
    /// </summary>
    internal bool IsLeaseSessionOpen => _authenticated && IsConnected;

    /// <summary>Bytes handed to the socket and not written yet; 0 when the socket cannot tell.</summary>
    internal long LeaseUnsentBytes
        => LeaseUnsentBytesOverride?.Invoke() ?? (Socket as IBoundedSendSocket)?.PendingSendBytes ?? 0;

    /// <summary>Half of the socket's bound: the high mark of the slow-subscriber rule.</summary>
    internal long LeaseGuardBound => StateHighMark;

    /// <summary>
    /// The owner's own bound on the bytes of one read: the smaller of this side's allocation
    /// limit, half its packet limit and, encrypted, half its record limit. 0 is no bound.
    /// </summary>
    internal long OwnLeaseReadBound
    {
        get
        {
            var configuration = ParsingWarehouse.Configuration;
            long bound = 0;

            void Take(long limit, long divisor)
            {
                if (limit > 0 && (bound == 0 || limit / divisor < bound))
                    bound = limit / divisor;
            }

            Take(configuration.Parser.MaximumAllocationSize, 1);
            Take(configuration.Parser.MaximumPacketSize, 2);

            if (Session?.EncryptionActive ?? false)
                Take(configuration.Encryption.MaximumRecordSize, 2);

            return bound;
        }
    }

    /// <summary>The peer's <c>MaximumAllocationSize</c>; 0 is no limit.</summary>
    internal long RemoteLeaseAllocation => Session?.RemoteMaximumAllocationSize ?? 0;

    /// <summary>
    /// Sends a request with a composed value and keeps it pending under its callback id, which is
    /// returned so that a load that gives up can forget it.
    /// </summary>
    internal (uint CallbackId, AsyncReply Reply) SendComposedRequest(EpPacketRequest action, byte[] value)
    {
        var reply = new AsyncReply();
        var callbackId = NextCallbackId();
        _requests.Add(callbackId, reply);

        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.SentRequests);

        var bl = new BinaryList();
        bl.AddUInt8((byte)(0x60 | (byte)action))
          .AddUInt32(callbackId)
          .AddUInt8Array(value);
        Send(bl.ToArray());

        return (callbackId, reply);
    }

    /// <summary>Forgets a pending request: a late reply to it is ignored as one to an unknown id is.</summary>
    internal void ForgetRequest(uint callbackId) => _requests.Take(callbackId);

    /// <summary>Sends a notification with a composed value.</summary>
    internal void SendComposedNotification(EpPacketNotification action, byte[] value)
    {
        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.SentNotifications);

        var packet = new byte[1 + value.Length];
        packet[0] = (byte)(0x20 | (byte)action);
        Buffer.BlockCopy(value, 0, packet, 1, value.Length);
        Send(packet);
    }

    /// <summary>
    /// Queues the reply of a lease read through a send that reports a refusal by the socket,
    /// where <see cref="Send(byte[])"/> drops a refused packet silently. The reply completes with
    /// false, or fails, when the packet was not queued; a refusal is reported before this returns.
    /// </summary>
    /// <exception cref="RemoteParserLimitException">The peer's limits refuse the reply.</exception>
    internal AsyncReply<bool> SendLeaseReply(uint callbackId, byte[] value)
    {
        ParserGuard.EnsureRemotePacketSize(this, (ulong)value.LongLength + 4);

        var packet = new byte[5 + value.Length];
        packet[0] = (byte)(0xA0 | (byte)EpPacketReply.Completed);
        packet[1] = (byte)callbackId;
        packet[2] = (byte)(callbackId >> 8);
        packet[3] = (byte)(callbackId >> 16);
        packet[4] = (byte)(callbackId >> 24);
        Buffer.BlockCopy(value, 0, packet, 5, value.Length);

        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.SentReplies);

        return SendStatePacket(packet);
    }

    /// <summary>Takes the lease settings a client's context gives.</summary>
    internal void ApplyLeaseSettings(EpConnectionContext context)
    {
        if (context.InlineTensorLimit.HasValue) InlineTensorLimit = context.InlineTensorLimit.Value;
        if (context.MaximumArgumentLoad.HasValue) MaximumArgumentLoad = context.MaximumArgumentLoad.Value;
        if (context.MaximumResultLoad.HasValue) MaximumResultLoad = context.MaximumResultLoad.Value;
        if (context.MaximumLeasedBytes.HasValue) MaximumLeasedBytes = context.MaximumLeasedBytes.Value;
        if (context.MaximumLeases.HasValue) MaximumLeases = context.MaximumLeases.Value;
        if (context.LeaseIdleTimeout.HasValue) LeaseIdleTimeout = context.LeaseIdleTimeout.Value;
        if (context.MaximumPendingLeaseReads.HasValue) MaximumPendingLeaseReads = context.MaximumPendingLeaseReads.Value;
        if (context.LeaseCopies.HasValue) LeaseCopies = context.LeaseCopies.Value;
        if (context.LeaseReadWindow.HasValue) LeaseReadWindow = context.LeaseReadWindow.Value;
        if (context.LeaseStallTimeout.HasValue) LeaseStallTimeout = context.LeaseStallTimeout.Value;
    }

    /// <summary>Answers a request with an error; a connection that cannot send drops it.</summary>
    internal void SendLeaseError(ErrorType type, uint callbackId, ushort code, string message)
        => SendError(type, callbackId, code, message);
}

/// <summary>What a handle is for: an argument of a call this side runs, or a result it was given.</summary>
internal enum LeaseKind : byte
{
    /// <summary>A lease of a call this side runs: it ends with the call, and releasing it sends nothing.</summary>
    Argument,
    /// <summary>A lease of a result: the holder releases it with <c>LeaseEnded</c>.</summary>
    Result,
}

internal enum HeldLeaseState : byte
{
    Live,
    Released,
    Ended,

    /// <summary>
    /// No lease: a tensor this side already has, given to a parameter that declares a
    /// <see cref="TensorLease{T}"/> (an inline argument, or a return to owner). Loaded from the
    /// start; releasing it does nothing.
    /// </summary>
    Local,
}

/// <summary>A session: one connection from its opening to its close.</summary>
internal sealed class LeaseSession
{
    volatile bool ended;

    internal bool Ended
    {
        get => ended;
        set => ended = value;
    }
}

/// <summary>
/// The process bound on argument loads, <see cref="WarehouseConfiguration.MaximumArgumentLoad"/>
/// (docs/tensor-arguments.md, "Limits and memory bounds", "The process bounds"): the bytes the
/// calls in progress on every connection of a warehouse have been admitted for, and one queue,
/// first come first served, of the calls their connections admitted that wait for the process.
/// <para>
/// It has a lock of its own, taken under a connection's lock and never the other way round. It
/// calls out to nothing: what it admits it returns, for the connection to trigger once its lock is
/// released.
/// </para>
/// </summary>
internal sealed class ProcessArgumentLoads
{
    readonly object sync = new();
    long admitted;
    readonly LinkedList<ConnectionLeases.AdmissionEntry> queue = new();

    // What each session was admitted for, so that a closing connection gives back all of it.
    readonly Dictionary<LeaseSession, long> bySession = new();

    /// <summary>Bytes admitted for the calls in progress, on every connection.</summary>
    internal long Admitted
    {
        get { lock (sync) return admitted; }
    }

    /// <summary>Calls waiting for the process.</summary>
    internal int Waiting
    {
        get { lock (sync) return queue.Count; }
    }

    /// <summary>Queues calls its connection admitted; returns those admitted now.</summary>
    internal List<ConnectionLeases.AdmissionEntry> Enqueue(IEnumerable<ConnectionLeases.AdmissionEntry> entries, long maximum)
    {
        lock (sync)
        {
            foreach (var entry in entries)
                queue.AddLast(entry);

            return Pump(maximum);
        }
    }

    /// <summary>Takes a call out of the queue; false when it no longer waits there.</summary>
    internal bool Remove(ConnectionLeases.AdmissionEntry entry, long maximum, out List<ConnectionLeases.AdmissionEntry> granted)
    {
        lock (sync)
        {
            if (!queue.Remove(entry))
            {
                granted = null!;
                return false;
            }

            granted = Pump(maximum);
            return true;
        }
    }

    /// <summary>Gives back what a call of <paramref name="session"/> was admitted for.</summary>
    internal List<ConnectionLeases.AdmissionEntry> Release(LeaseSession session, long bytes, long maximum)
    {
        lock (sync)
        {
            // A session that closed gave back all it was admitted for.
            if (bySession.TryGetValue(session, out var held))
            {
                var taken = Math.Min(held, bytes);
                admitted = Math.Max(0, admitted - taken);

                if (held - taken > 0)
                    bySession[session] = held - taken;
                else
                    bySession.Remove(session);
            }

            return Pump(maximum);
        }
    }

    /// <summary>
    /// A connection's session closed: its calls leave the queue, returned to be failed, and what
    /// its calls in progress were admitted for is given back.
    /// </summary>
    internal (List<ConnectionLeases.AdmissionEntry> Removed, List<ConnectionLeases.AdmissionEntry> Granted) Close(
        LeaseSession session, long maximum)
    {
        lock (sync)
        {
            var removed = new List<ConnectionLeases.AdmissionEntry>();

            for (var node = queue.First; node != null;)
            {
                var next = node.Next;

                if (ReferenceEquals(node.Value.Session, session))
                {
                    removed.Add(node.Value);
                    queue.Remove(node);
                }

                node = next;
            }

            if (bySession.TryGetValue(session, out var held))
            {
                admitted = Math.Max(0, admitted - held);
                bySession.Remove(session);
            }

            return (removed, Pump(maximum));
        }
    }

    // The call at the head is admitted when it fits, and no call passes it. Under the lock.
    List<ConnectionLeases.AdmissionEntry> Pump(long maximum)
    {
        var granted = new List<ConnectionLeases.AdmissionEntry>();

        while (queue.Count > 0)
        {
            var next = queue.First!.Value;

            if (maximum > 0 && admitted + next.Bytes > maximum)
                break;

            queue.RemoveFirst();
            admitted += next.Bytes;
            bySession.TryGetValue(next.Session, out var held);
            bySession[next.Session] = held + next.Bytes;
            next.Granted = true;
            granted.Add(next);
        }

        return granted;
    }
}

/// <summary>
/// Which leases an owner copies when it registers them (<see cref="EpConnection.LeaseCopies"/>;
/// docs/tensor-arguments.md, "Owner: serving a lease"). A lease is a snapshot: every read of it
/// gives the bytes the tensor had when the lease was registered. The owner keeps that by copying,
/// or by not changing the tensor.
/// </summary>
public enum LeaseCopies
{
    /// <summary>
    /// Every lease serves the tensor by reference. A statement by the operator: no function of
    /// this node returns a tensor that anything else can change. Where that is false, reads are
    /// torn and nothing detects it.
    /// </summary>
    None = 0,

    /// <summary>
    /// The default: a result lease is copied when it is registered; an argument lease serves the
    /// caller's own tensor by reference, and ends with the call.
    /// </summary>
    Results = 1,

    /// <summary>Argument leases are copied too.</summary>
    All = 2,
}

/// <summary>
/// Who a lease this side owns belongs to: a call (an argument lease, which ends with the call and
/// has no idle deadline), or nobody (a result lease, which ends when the holder releases it, by
/// its idle deadline or at the close).
/// </summary>
internal readonly struct LeaseOwnership
{
    internal readonly object? Call;

    /// <summary>The progress of an argument lease's call, shared by its leases; null for none.</summary>
    internal readonly ServedProgress? Progress;

    LeaseOwnership(object? call, ServedProgress? progress)
    {
        Call = call;
        Progress = progress;
    }

    internal bool Idle => Call == null;

    /// <summary>A result or forwarding lease, with an idle deadline.</summary>
    internal static LeaseOwnership Result => default;

    /// <summary>An argument lease of <paramref name="call"/>.</summary>
    internal static LeaseOwnership OfCall(object call, Action<long, long>? progress = null)
        => new(call ?? throw new ArgumentNullException(nameof(call)), progress == null ? null : new ServedProgress(progress));
}

/// <summary>
/// What an owner has served of the leases of one call: the end of the furthest region served
/// from each lease, summed, against their bytes (<see cref="EpCallOptions.LeaseProgress"/>).
/// </summary>
internal sealed class ServedProgress
{
    readonly Action<long, long> report;
    long served;
    long total;

    internal ServedProgress(Action<long, long> report)
    {
        this.report = report;
    }

    internal void AddTotal(long bytes) => Interlocked.Add(ref total, bytes);

    /// <summary>Raises the count by what a lease's furthest end moved; reports when it moved.</summary>
    internal void Advance(long by)
    {
        if (by <= 0)
            return;

        var now = Interlocked.Add(ref served, by);
        report(now, Interlocked.Read(ref total));
    }
}

/// <summary>
/// Argument bytes admitted against <c>MaximumArgumentLoad</c> (docs/tensor-arguments.md, "Node",
/// step 4). They stay admitted until the call ends, when <see cref="Release"/> is called.
/// </summary>
internal sealed class LeaseAdmission
{
    readonly Action release;
    int released;

    internal LeaseAdmission(long bytes, Action release)
    {
        Bytes = bytes;
        this.release = release;
    }

    internal long Bytes { get; }

    internal void Release()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
            release();
    }
}

/// <summary>The leased arguments of a call, loaded, and the admission that bounds them.</summary>
internal sealed class LoadedArguments
{
    internal LoadedArguments(object[] tensors, LeaseAdmission admission)
    {
        Tensors = tensors;
        Admission = admission;
    }

    /// <summary>The loaded values: a tensor, or the ragged value of a ragged head.</summary>
    internal object[] Tensors { get; }

    internal LeaseAdmission Admission { get; }
}

/// <summary>What the holder knows of a lease it was given; the state behind a <see cref="TensorLease"/>.</summary>
internal sealed class HeldLease
{
    internal HeldLease(uint id, TensorHead head, LeaseKind kind, LeaseSession session, ConnectionLeases owner)
    {
        Id = id;
        Head = head;
        Kind = kind;
        Session = session;
        Owner = owner;
    }

    internal uint Id { get; }
    internal TensorHead Head { get; }
    internal LeaseKind Kind { get; }
    internal LeaseSession Session { get; }

    /// <summary>The tables of the connection the lease was received on.</summary>
    internal ConnectionLeases Owner { get; }

    // Changed under the lock of Owner.
    internal volatile HeldLeaseState State;
    internal ushort? EndCode;
    internal volatile Tensor? Loaded;

    /// <summary>
    /// The source a local handle reads from: a lease of this side's own source returned to it
    /// (docs/file-transfer.md, "Decisions made in the .NET implementation"). It keeps the source
    /// open until the handle is released.
    /// </summary>
    internal TensorSource? Source;
    internal int SourceReleased;
    internal LeaseTransfer? Loading;
    internal int Pins;
    internal bool ReleasePending;

    /// <summary>The deadline of its call passed: only what is loaded can be read.</summary>
    internal bool ReadsStopped;
    internal readonly HashSet<LeaseTransfer> Transfers = new();

    /// <summary>Told when the lease ends, released or ended, with its code; locked on itself.</summary>
    internal readonly List<Action<ushort?>> EndListeners = new();
}

/// <summary>Reading one box of a lease into one buffer, in chunks.</summary>
internal sealed class LeaseTransfer
{
    internal LeaseTransfer(HeldLease record, TensorLease handle, int[] offset, int[] size, long totalBytes, bool whole)
    {
        Record = record;
        Handle = handle;
        Offset = offset;
        Size = size;
        TotalBytes = totalBytes;
        Whole = whole;
    }

    internal readonly AsyncReply<Tensor> Reply = new();
    internal HeldLease Record { get; }

    /// <summary>Keeps the handle reachable while it reads.</summary>
    internal TensorLease Handle { get; }
    internal int[] Offset { get; }
    internal int[] Size { get; }
    internal long TotalBytes { get; }

    /// <summary>A load of the whole tensor, which the handle keeps once it completes.</summary>
    internal bool Whole { get; }

    internal bool Finished;

    /// <summary>Reads sent and not answered, by callback id, with their stall timer.</summary>
    internal readonly Dictionary<uint, Timer?> Outstanding = new();

    /// <summary>
    /// The chunks not sent yet, planned one at a time as the window has room: a load of many
    /// chunks keeps only the next one, never the whole plan.
    /// </summary>
    internal IEnumerator<(int[] Offset, int[] Size)>? Chunks;

    /// <summary>The next chunk to send, taken ahead from <see cref="Chunks"/>; null when none is left.</summary>
    internal (int[] Offset, int[] Size)? NextChunk;

    /// <summary>The transfer's place in the window's queue while it has chunks to send.</summary>
    internal LinkedListNode<LeaseTransfer>? QueueNode;
    internal long DoneBytes;
    internal readonly List<Action<long, long>> Progress = new();

    /// <summary>
    /// The destination, allocated when the first read is sent, not when the transfer is asked
    /// for: a forwarded read that waits for the upstream window holds no buffer
    /// (docs/tensor-arguments.md, "Relay", sizes).
    /// </summary>
    internal Tensor? Buffer;
}

/// <summary>
/// The two lease tables of one connection (docs/tensor-arguments.md, "Implementation notes"):
/// the leases it owns, with the sender guard's queue of waiting reads, and the leases it holds,
/// with the read window shared by every load and handle read of the connection.
/// </summary>
internal sealed class ConnectionLeases
{
    /// <summary>Elements a tensor of this library holds at most.</summary>
    const long MaximumLoadedElements = int.MaxValue;

    /// <summary>Bytes a region reply carries besides the elements: the list, the age and the descriptor.</summary>
    const long RegionReplyOverhead = 64;

    sealed class OwnedLease
    {
        internal uint Id;
        internal TensorHead Head = null!;

        /// <summary>
        /// The leased tensor, or null for a forwarding lease; for a ragged value its values tensor,
        /// which the reads are served from (docs/tensor-ragged.md, "Leases").
        /// </summary>
        internal Tensor? Tensor;

        /// <summary>The leased ragged value, given back by a return to owner; null for a tensor.</summary>
        internal RaggedTensor? Ragged;

        /// <summary>The handle a forwarding lease reads from.</summary>
        internal TensorLease? Forward;

        /// <summary>The file or stream a source lease reads from (docs/file-transfer.md).</summary>
        internal TensorSource? Source;

        /// <summary>The progress of the call an argument lease belongs to, if it asked for it.</summary>
        internal ServedProgress? Progress;

        /// <summary>The end, in bytes in row-major order, of the furthest region served.</summary>
        internal long HighestServed;

        /// <summary>The call an argument lease belongs to; null for a lease with an idle deadline.</summary>
        internal object? Call;

        /// <summary>Bytes counted against <c>MaximumLeasedBytes</c> and the process bound.</summary>
        internal long Bytes;

        /// <summary>The tables whose <c>MaximumLeases</c> this lease counts against, if any.</summary>
        internal ConnectionLeases? CountedBy;

        /// <summary>Reads waiting or being answered.</summary>
        internal int ReadsInFlight;

        /// <summary>Calls in progress that name the lease as a return to owner.</summary>
        internal int NamedBy;

        internal Timer? Timer;
        internal int TimerGeneration;
        internal bool Ended;

        /// <summary>Stops listening to the end of the forwarded handle.</summary>
        internal Action? Unlisten;
    }

    /// <summary>A read waiting behind the sender guard.</summary>
    sealed class WaitingRead
    {
        internal uint CallbackId;
        internal OwnedLease Lease = null!;
        internal int[] Offset = null!;
        internal int[] Size = null!;

        /// <summary>What the reply adds to the unsent bytes, about.</summary>
        internal long ReplyBytes;

        /// <summary>The elements, already read for a forwarding lease; null until the guard admits a copy.</summary>
        internal Tensor? Region;
    }

    /// <summary>
    /// A call waiting for its argument load to be admitted, by its connection and then by the
    /// process.
    /// </summary>
    internal sealed class AdmissionEntry
    {
        internal long Bytes;
        internal AsyncReply<LeaseAdmission> Reply = null!;
        internal Timer? Timer;

        /// <summary>The tables of the connection the call arrived on, and its session then.</summary>
        internal ConnectionLeases Owner = null!;
        internal LeaseSession Session = null!;

        /// <summary>Admitted by its connection, and counted there. Under the connection's lock.</summary>
        internal bool Counted;

        /// <summary>Admitted by the process. Set under the process lock.</summary>
        internal volatile bool Granted;
    }

    readonly EpConnection connection;

    // One lock for both tables. Actions that call out of the tables (triggering replies, telling
    // listeners, reaching another connection) are deferred until the outermost lock is released.
    readonly object sync = new();
    int depth;
    List<Action>? deferred;

    LeaseSession session = new();

    // ---- owner state ----
    readonly Dictionary<uint, OwnedLease> owned = new();

    /// <summary>The next id to try, 0 before the first of the session.</summary>
    uint nextId;

    /// <summary>Bytes of the result leases of this connection.</summary>
    long leasedBytes;

    /// <summary>Leases counted against this connection's <c>MaximumLeases</c>; changed with Interlocked.</summary>
    int countedLeases;

    readonly LinkedList<WaitingRead> waiting = new();

    /// <summary>Reads holding a place against <c>MaximumPendingLeaseReads</c>.</summary>
    int pendingReads;

    Timer? drainTimer;
    bool draining;

    /// <summary>
    /// Reply bytes of the source reads in progress: admitted by the guard, not yet queued on the
    /// socket. The guard counts them with the unsent bytes, so reads that wait on a disk do not
    /// let more past it than the socket's half bound.
    /// </summary>
    long sourceReading;

    // ---- holder state ----
    readonly Dictionary<uint, HeldLease> held = new();
    int windowOutstanding;
    readonly LinkedList<LeaseTransfer> windowQueue = new();
    long admittedArgumentBytes;
    readonly LinkedList<AdmissionEntry> admissions = new();

    internal ConnectionLeases(EpConnection connection)
    {
        this.connection = connection;
    }

    /// <summary>The connection the tables belong to.</summary>
    internal EpConnection Connection => connection;

    // ---- the lock ----

    readonly struct Scope : IDisposable
    {
        readonly ConnectionLeases owner;

        internal Scope(ConnectionLeases owner)
        {
            this.owner = owner;
        }

        public void Dispose() => owner.Unlock();
    }

    Scope Lock()
    {
        Monitor.Enter(sync);
        depth++;
        return new Scope(this);
    }

    void Unlock()
    {
        List<Action>? run = null;

        if (--depth == 0)
        {
            run = deferred;
            deferred = null;
        }

        Monitor.Exit(sync);

        if (run == null)
            return;

        foreach (var action in run)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Global.Log("EpConnection:Leases", LogType.Warning, ex.Message);
            }
        }
    }

    /// <summary>Runs <paramref name="action"/> once the outermost lock is released. Under the lock only.</summary>
    void Later(Action action) => (deferred ??= new()).Add(action);

    static Timer StartTimer(Action callback, TimeSpan due)
        => new(_ =>
        {
            try
            {
                callback();
            }
            catch (Exception ex)
            {
                Global.Log("EpConnection:Leases", LogType.Warning, ex.Message);
            }
        }, null, due, Timeout.InfiniteTimeSpan);

    static AsyncException TransferFailed(string message)
        => new(ErrorType.Management, (ushort)ExceptionCode.TransferFailed, message);

    static string CodeName(ushort? code)
    {
        if (code == null)
            return "released";

        var value = (ExceptionCode)code.Value;
        return Enum.IsDefined(typeof(ExceptionCode), value) ? value.ToString() : code.Value.ToString();
    }

    static long ElementsOf(IReadOnlyList<int> size)
    {
        long count = 1;
        foreach (var extent in size)
            count *= extent;
        return count;
    }

    static string Extents(IReadOnlyList<int> size) => "[" + string.Join(",", size) + "]";

    static long Milliseconds(TimeSpan time) => (long)time.TotalMilliseconds;

    static AsyncReply<T> Failed<T>(Exception error)
    {
        var reply = new AsyncReply<T>();
        reply.TriggerError(error);
        return reply;
    }

    WarehouseConfiguration Configuration => connection.ParsingWarehouse.Configuration;

    /// <summary>The process bound on argument loads, and its maximum; 0 is none.</summary>
    ProcessArgumentLoads ProcessLoads => Configuration.ArgumentLoads;

    long ProcessMaximum => Configuration.MaximumArgumentLoad;

    // ---- what tests and diagnostics read ----

    /// <summary>Leases this side owns.</summary>
    internal int OwnedCount
    {
        get { using (Lock()) return owned.Count; }
    }

    /// <summary>The tensors this side serves the leases it owns from, in the order of their ids. For tests.</summary>
    internal Tensor?[] OwnedTensors
    {
        get { using (Lock()) return owned.OrderBy(entry => entry.Key).Select(entry => entry.Value.Tensor).ToArray(); }
    }

    /// <summary>Leases this side holds and has neither released nor seen end.</summary>
    internal int HeldCount
    {
        get { using (Lock()) return held.Count; }
    }

    /// <summary>Bytes of the result leases this side owns on the connection.</summary>
    internal long OwnedResultBytes
    {
        get { using (Lock()) return leasedBytes; }
    }

    /// <summary>Reads this side sent and has no reply to.</summary>
    internal int OutstandingReads
    {
        get { using (Lock()) return windowOutstanding; }
    }

    /// <summary>Reads waiting behind the sender guard, and forwarded reads in progress.</summary>
    internal int WaitingReads
    {
        get { using (Lock()) return pendingReads; }
    }

    /// <summary>Argument bytes admitted for the calls in progress.</summary>
    internal long AdmittedArgumentLoad
    {
        get { using (Lock()) return admittedArgumentBytes; }
    }

    /// <summary>Argument bytes the process has admitted for the calls in progress, on every connection.</summary>
    internal long ProcessArgumentLoad => ProcessLoads.Admitted;

    /// <summary>Leases counted against this connection's <c>MaximumLeases</c>.</summary>
    internal int CountedLeases => Volatile.Read(ref countedLeases);

    /// <summary>Whether <paramref name="leaseId"/> is a live lease this side owns.</summary>
    internal bool OwnsLease(uint leaseId)
    {
        using (Lock())
            return owned.ContainsKey(leaseId);
    }

    /// <summary>
    /// The session in progress, as a token: a message is taken against the session it arrived
    /// on, and nothing of it reaches the next one (docs/tensor-arguments.md, "Failure, timeout and
    /// connection loss"). Compare it with <see cref="IsSession"/>.
    /// </summary>
    internal object SessionToken
    {
        get { using (Lock()) return session; }
    }

    /// <summary>Whether <paramref name="token"/> is the session in progress, and the connection is still open.</summary>
    internal bool IsSession(object token)
    {
        using (Lock())
            return ReferenceEquals(token, session) && !session.Ended && connection.IsLeaseSessionOpen;
    }

    // ---- test hooks ----

    /// <summary>The next id to try; 0 starts the parity again. For tests.</summary>
    internal uint NextId
    {
        get { using (Lock()) return nextId; }
        set { using (Lock()) nextId = value; }
    }

    /// <summary>Replaces the allocation of an id. For tests.</summary>
    internal Func<uint>? AllocateIdOverride { get; set; }

    /// <summary>Delays the answer of every lease read this side serves. For tests.</summary>
    internal TimeSpan ServeReadDelay { get; set; }

    /// <summary>The age a lease read is answered with; a lease has one revision, 0. For tests.</summary>
    internal ulong ServeReadAge { get; set; }

    /// <summary>Told of every lease read this side sends, with the reads then outstanding. For tests.</summary>
    internal Action<int>? ReadIssued { get; set; }

    // ---- owner: registration ----

    /// <summary>
    /// Registers leases this side owns, before the message naming them is queued, since a read can
    /// arrive as soon as the head has (docs/tensor-arguments.md, "Sender: head or inline"). A
    /// source is a <see cref="Tensor"/>, copied or kept by reference as <c>LeaseCopies</c> says
    /// for a result or an argument lease; a rectangular array of an element type, converted once
    /// and not copied again; or a <see cref="TensorLease"/> this
    /// side holds on another connection (a relay's forwarding lease). Either all are registered or
    /// none.
    /// </summary>
    /// <param name="countAgainst">
    /// The connection whose <c>MaximumLeases</c> the leases count against, when it is not this one:
    /// a relay's forwarding lease counts against the downstream connection that caused it.
    /// </param>
    /// <returns>The lease ids, in the order of <paramref name="sources"/>.</returns>
    /// <exception cref="RemoteParserLimitException">
    /// The leases would pass <c>MaximumLeasedBytes</c>, <c>MaximumLeases</c> or the warehouse's
    /// <c>MaximumLeasedBytes</c>: a node answers that with Execution <c>ParserLimitExceeded</c>, a
    /// caller fails with Management <c>ParserLimitExceeded</c>.
    /// </exception>
    /// <exception cref="AsyncException">
    /// <c>TransferFailed</c> for a dead or ended handle, and when the connection is not open: a
    /// lease registered then would outlive the session it was made for.
    /// </exception>
    internal uint[] RegisterOwnedLeases(IReadOnlyList<object> sources, LeaseOwnership ownership, EpConnection? countAgainst = null)
    {
        using (Lock())
        {
            if (session.Ended || !connection.IsLeaseSessionOpen)
                throw TransferFailed("The connection has closed.");

            var idle = ownership.Idle;
            var countedBy = countAgainst?.LeaseTables ?? this;
            var count = sources.Count;
            var heads = new TensorHead[count];
            var tensors = new Tensor?[count];
            var raggeds = new RaggedTensor?[count];
            var forwards = new TensorLease?[count];
            var sources_ = new TensorSource?[count];
            long bytes = 0;
            var counted = 0;

            for (var i = 0; i < count; i++)
            {
                switch (sources[i])
                {
                    case TensorLease handle:
                        var record = handle.Record;
                        if (record.Session.Ended || record.State != HeldLeaseState.Live)
                            throw TransferFailed($"{handle} is no longer live; it cannot be forwarded.");
                        heads[i] = record.Head;
                        forwards[i] = handle;
                        counted++;
                        break;

                    case Tensor tensor:
                        heads[i] = TensorHead.Of(tensor);
                        tensors[i] = tensor;
                        if (idle)
                        {
                            bytes += heads[i].ByteLength;
                            counted++;
                        }
                        break;

                    case RaggedTensor ragged:
                        // A ragged value counts its content length: the owner holds its offsets too.
                        heads[i] = TensorHead.Of(ragged);
                        raggeds[i] = ragged;
                        tensors[i] = ragged.Values;
                        if (idle)
                        {
                            bytes += ragged.ContentLength;
                            counted++;
                        }
                        break;

                    case TensorSource source:
                        // Never copied, and holding no elements: 0 bytes against
                        // MaximumLeasedBytes, one lease against MaximumLeases where a tensor of
                        // the same kind counts (a result), none for an argument.
                        if (source.IsClosed)
                            throw TransferFailed("The source is closed; it cannot be leased.");
                        heads[i] = source.Head ?? throw new ArgumentException("An empty source has no head; it is sent inline.", nameof(sources));
                        sources_[i] = source;
                        if (idle)
                            counted++;
                        break;

                    case Array array when Tensor.IsRectangularArrayType(array.GetType()):
                        // Made contiguous once, when the lease is created: the copy is what is leased.
                        var converted = Tensor.FromArray(array);
                        heads[i] = TensorHead.Of(converted);
                        tensors[i] = converted;
                        if (idle)
                        {
                            bytes += heads[i].ByteLength;
                            counted++;
                        }
                        break;

                    default:
                        throw new ArgumentException("A lease serves a tensor, a source or a lease handle.", nameof(sources));
                }
            }

            var maximumBytes = connection.MaximumLeasedBytes;
            if (maximumBytes > 0 && leasedBytes + bytes > maximumBytes)
                throw new RemoteParserLimitException(
                    $"Leasing {bytes} more bytes would take the result leases of this connection past " +
                    $"MaximumLeasedBytes ({maximumBytes}).");

            var configuration = Configuration;
            if (!configuration.ReserveLeasedBytes(bytes))
                throw new RemoteParserLimitException(
                    $"Leasing {bytes} more bytes would take the result leases of this process past " +
                    $"MaximumLeasedBytes ({configuration.MaximumLeasedBytes}).");

            var maximumLeases = countedBy.connection.MaximumLeases;
            if (counted > 0 && !countedBy.ReserveCounted(counted, maximumLeases))
            {
                configuration.ReleaseLeasedBytes(bytes);
                throw new RemoteParserLimitException(
                    $"{counted} more {(counted == 1 ? "lease" : "leases")} would take the connection past " +
                    $"MaximumLeases ({maximumLeases}).");
            }

            var registered = new List<OwnedLease>(count);

            try
            {
                // A copy is made once, when the lease is created (docs/tensor-arguments.md,
                // "LeaseCopies"), and every copy before any table changes: one that fails leaves
                // nothing registered. A result lease (one no call owns) is copied unless the
                // setting is None, an argument lease only when it is All. A rectangular array
                // was converted above, and that conversion is its copy: `sources[i]` is then no
                // tensor, and it is not copied twice. A forwarding lease holds no elements.
                var copies = connection.LeaseCopies;
                if (copies == LeaseCopies.All || (copies == LeaseCopies.Results && idle))
                    for (var i = 0; i < count; i++)
                        if (sources[i] is Tensor tensor)
                            tensors[i] = tensor.CopyRegion(new int[tensor.Rank], tensor.ShapeArray);
                        else if (sources[i] is RaggedTensor ragged)
                        {
                            // A ragged value is copied whole, offsets and elements.
                            raggeds[i] = ragged.Copy();
                            tensors[i] = raggeds[i]!.Values;
                        }

                for (var i = 0; i < count; i++)
                {
                    var forward = forwards[i];
                    var lease = new OwnedLease
                    {
                        Id = AllocateId(),
                        Head = heads[i],
                        Tensor = tensors[i],
                        Ragged = raggeds[i],
                        Forward = forward,
                        Source = sources_[i],
                        Progress = ownership.Progress,
                        Call = ownership.Call,
                        Bytes = tensors[i] != null && idle ? heads[i].ByteLength + (raggeds[i]?.OffsetBytes ?? 0) : 0,
                        CountedBy = forward != null || idle ? countedBy : null,
                    };

                    // A source closed since it was checked fails the whole registration.
                    if (lease.Source != null && !lease.Source.Acquire())
                        throw TransferFailed("The source is closed; it cannot be leased.");

                    owned[lease.Id] = lease;
                    registered.Add(lease);
                    leasedBytes += lease.Bytes;
                    lease.Progress?.AddTotal(heads[i].ByteLength);

                    if (forward != null)
                    {
                        // The upstream lease ending ends this one, and the holder is told with its code.
                        Action<ushort?> listener = code => ForwardEnded(lease, code);
                        var listeners = forward.Record.EndListeners;
                        lock (listeners)
                            listeners.Add(listener);
                        lease.Unlisten = () =>
                        {
                            lock (listeners)
                                listeners.Remove(listener);
                        };
                    }

                    Touch(lease);
                }
            }
            catch
            {
                foreach (var lease in registered)
                {
                    lease.Ended = true;
                    CancelTimer(lease);
                    owned.Remove(lease.Id);
                    leasedBytes -= lease.Bytes;
                    lease.Unlisten?.Invoke();
                    lease.Source?.Release();
                }

                configuration.ReleaseLeasedBytes(bytes);
                if (counted > 0)
                    countedBy.ReleaseCounted(counted);
                throw;
            }

            var ids = new uint[count];
            for (var i = 0; i < count; i++)
                ids[i] = registered[i].Id;
            return ids;
        }
    }

    /// <summary><see cref="RegisterOwnedLeases"/> for one source.</summary>
    internal uint RegisterOwnedLease(object source, LeaseOwnership ownership, EpConnection? countAgainst = null)
        => RegisterOwnedLeases(new[] { source }, ownership, countAgainst)[0];

    bool ReserveCounted(int counted, int maximum)
    {
        while (true)
        {
            var current = Volatile.Read(ref countedLeases);
            if (maximum > 0 && current + counted > maximum)
                return false;
            if (Interlocked.CompareExchange(ref countedLeases, current + counted, current) == current)
                return true;
        }
    }

    void ReleaseCounted(int counted) => Interlocked.Add(ref countedLeases, -counted);

    /// <summary>What a composer writes for a lease this side owns: its id and head.</summary>
    internal LeaseRef OwnedLeaseRef(uint leaseId)
    {
        using (Lock())
        {
            if (!owned.TryGetValue(leaseId, out var lease))
                throw new ArgumentException(LeaseErrors.LeaseNotFound(leaseId), nameof(leaseId));

            return new LeaseRef(lease.Id, lease.Head);
        }
    }

    /// <summary>
    /// The source of a live lease this side owns, named by a message as a return to owner: the
    /// tensor, or the handle a forwarding lease reads. Its idle deadline starts again. Null when the
    /// lease is not live, which fails the message with <c>TransferFailed</c>.
    /// </summary>
    internal object? ResolveReturned(uint leaseId)
    {
        using (Lock())
        {
            if (!owned.TryGetValue(leaseId, out var lease))
                return null;

            Touch(lease);

            // A source gives back a local handle that reads it, which keeps it open until the
            // handle is released, after the call or the result that named it.
            if (lease.Source != null)
                return lease.Source.Acquire() ? TensorLease.Local(lease.Source, this) : null;

            // A ragged lease gives back the ragged value, not its values tensor.
            return (object?)lease.Ragged ?? (object?)lease.Tensor ?? lease.Forward;
        }
    }

    /// <summary>
    /// Marks leases this side owns as named by a call in progress: they are not idle until the
    /// returned action is called, at the call's ending reply, which starts their deadline again.
    /// Ids that are not live are skipped.
    /// </summary>
    internal Action NameInCall(IEnumerable<uint> leaseIds)
    {
        var named = new List<OwnedLease>();

        using (Lock())
        {
            foreach (var id in leaseIds)
            {
                if (!owned.TryGetValue(id, out var lease))
                    continue;

                lease.NamedBy++;
                Touch(lease);
                named.Add(lease);
            }
        }

        var done = 0;

        return () =>
        {
            if (Interlocked.Exchange(ref done, 1) != 0)
                return;

            using (Lock())
            {
                foreach (var lease in named)
                {
                    lease.NamedBy--;
                    if (!lease.Ended)
                        Touch(lease);
                }
            }
        };
    }

    /// <summary>
    /// Ends the argument leases of a call, at its ending reply or the close, with no packet; when
    /// the caller gives up, <c>LeaseEnded</c> is sent for them so a node still loading stops.
    /// </summary>
    /// <returns>The ids that ended.</returns>
    internal uint[] EndCallLeases(object call, bool giveUp = false)
    {
        using (Lock())
        {
            var ended = new List<uint>();

            foreach (var lease in owned.Values.ToArray())
            {
                if (!ReferenceEquals(lease.Call, call))
                    continue;

                EndOwned(lease);
                ended.Add(lease.Id);
            }

            if (giveUp && ended.Count > 0)
                SendLeaseEnded(ended, null);

            return ended.ToArray();
        }
    }

    /// <summary>
    /// Ends leases this side owns, as their owner. With a <paramref name="code"/>, or
    /// <paramref name="notify"/>, the holder is told with <c>LeaseEnded</c>.
    /// </summary>
    internal void EndOwnedLeases(IEnumerable<uint> leaseIds, bool notify = false, ushort? code = null)
    {
        using (Lock())
        {
            var ended = new List<uint>();

            foreach (var id in leaseIds)
            {
                if (!owned.TryGetValue(id, out var lease))
                    continue;

                EndOwned(lease);
                ended.Add(lease.Id);
            }

            if ((notify || code != null) && ended.Count > 0)
                SendLeaseEnded(ended, code);
        }
    }

    /// <summary>
    /// Sends <c>LeaseEnded</c> (docs/tensor-arguments.md, "Notification: LeaseEnded"). A connection
    /// that cannot send has ended its leases anyway, so a failure is not reported.
    /// </summary>
    internal void SendLeaseEnded(IReadOnlyList<uint> leaseIds, ushort? code)
    {
        using (Lock())
        {
            if (leaseIds.Count == 0 || session.Ended || !connection.IsLeaseSessionOpen)
                return;

            try
            {
                connection.SendComposedNotification(EpPacketNotification.LeaseEnded,
                    Leases.ComposeLeaseEnded(leaseIds, code, connection));
            }
            catch (Exception ex)
            {
                // The connection is gone, and its leases with it.
                Global.Log("EpConnection:Leases", LogType.Debug, ex.Message);
            }
        }
    }

    uint AllocateId()
    {
        var hook = AllocateIdOverride;
        return hook != null ? hook() : AllocateIdCore();
    }

    /// <summary>Counts up by 2, wraps within the parity, skips live ids and never gives 0.</summary>
    internal uint AllocateIdCore()
    {
        using (Lock())
        {
            uint first = connection.OwnLeaseParity == LeaseParity.Even ? 2u : 1u;
            ulong id = nextId == 0 || LeaseRef.ParityOf(nextId) != LeaseRef.ParityOf(first) ? first : nextId;

            for (long tries = 0; tries <= 0x8000_0000L; tries++)
            {
                var candidate = (uint)id;
                id += 2;
                if (id > uint.MaxValue)
                    id = first;

                if (!owned.ContainsKey(candidate))
                {
                    nextId = (uint)id;
                    return candidate;
                }
            }

            throw new InvalidOperationException("Every lease id of this side is live.");
        }
    }

    void CancelTimer(OwnedLease lease)
    {
        lease.TimerGeneration++;
        lease.Timer?.Dispose();
        lease.Timer = null;
    }

    /// <summary>
    /// Starts the idle deadline of a result or forwarding lease again (docs/tensor-arguments.md,
    /// "Owner: serving a lease"). A lease with a read in flight, or named by a call in progress, is
    /// never idle; an argument lease has no deadline. Under the lock.
    /// </summary>
    void Touch(OwnedLease lease)
    {
        if (lease.Call != null || lease.Ended)
            return;

        CancelTimer(lease);

        var timeout = connection.LeaseIdleTimeout;
        if (lease.ReadsInFlight > 0 || lease.NamedBy > 0 || timeout <= TimeSpan.Zero)
            return;

        var generation = lease.TimerGeneration;
        lease.Timer = StartTimer(() => IdleExpired(lease, generation), timeout);
    }

    void IdleExpired(OwnedLease lease, int generation)
    {
        using (Lock())
        {
            if (lease.Ended || generation != lease.TimerGeneration || lease.ReadsInFlight > 0 || lease.NamedBy > 0)
                return;

            lease.Timer?.Dispose();
            lease.Timer = null;
            EndOwned(lease);
            SendLeaseEnded(new[] { lease.Id }, (ushort)ExceptionCode.Timeout);
        }
    }

    /// <summary>The lease a forwarding lease reads ended: so does this one, and its holder is told with the code.</summary>
    void ForwardEnded(OwnedLease lease, ushort? code)
    {
        using (Lock())
        {
            if (lease.Ended)
                return;

            EndOwned(lease);
            SendLeaseEnded(new[] { lease.Id }, code);
        }
    }

    /// <summary>Under the lock.</summary>
    void EndOwned(OwnedLease lease)
    {
        if (lease.Ended)
            return;

        lease.Ended = true;
        CancelTimer(lease);

        if (owned.TryGetValue(lease.Id, out var current) && ReferenceEquals(current, lease))
            owned.Remove(lease.Id);

        leasedBytes -= lease.Bytes;
        Configuration.ReleaseLeasedBytes(lease.Bytes);
        lease.CountedBy?.ReleaseCounted(1);
        lease.Unlisten?.Invoke();

        // The file or stream is closed with the last lease of it, on every way a lease ends.
        lease.Source?.Release();

        // The end of a forwarding lease releases the result handle it reads. An argument handle
        // ends with the call it came with, which may still return it to its owner
        // (docs/tensor-arguments.md, "Relay"): it is left to that call.
        var forward = lease.Forward;
        if (forward != null && forward.Record.Kind == LeaseKind.Result)
            Later(forward.Release);
    }

    // ---- owner: serving reads ----

    /// <summary>
    /// Answers <c>GetLeaseRegion</c> (docs/tensor-arguments.md, "Request: GetLeaseRegion"), at the
    /// connection level: no warehouse lookup, no managers, no journal lock, no ordering against
    /// notifications.
    /// </summary>
    internal void ServeRead(uint callbackId, PlainTdu tdu)
    {
        LeaseRegionRequest request;

        try
        {
            // Three short items, bounded by the packet that carried them: read with the default
            // limits, so that the owner's own bound on a region, however small, is what refuses
            // a read (docs/tensor-arguments.md, "Request: GetLeaseRegion"; leaseScripts,
            // region-above-the-owners-bound).
            request = Leases.ReadLeaseRegionRequest(tdu.Data, tdu.TduOffset, Warehouse.Default);
        }
        catch (Exception ex)
        {
            AnswerError(callbackId, ErrorType.Management, ExceptionCode.ParseError, Leases.Unwrap(ex).Message);
            return;
        }

        var delay = ServeReadDelay;
        if (delay > TimeSpan.Zero)
        {
            var token = SessionToken;
            _ = Task.Delay(delay).ContinueWith(_ =>
            {
                using (Lock())
                    if (ReferenceEquals(token, session))
                        AdmitRead(callbackId, request);
            });
            return;
        }

        using (Lock())
            AdmitRead(callbackId, request);
    }

    /// <summary>Under the lock.</summary>
    void AdmitRead(uint callbackId, LeaseRegionRequest request)
    {
        var leaseId = request.LeaseId;
        var offset = request.Offset;
        var size = request.Size;

        if (!owned.TryGetValue(leaseId, out var lease))
        {
            AnswerError(callbackId, ErrorType.Management, ExceptionCode.LeaseNotFound, LeaseErrors.LeaseNotFound(leaseId));
            return;
        }

        if (!TensorRegion.Fits(lease.Head.Shape, offset, size))
        {
            AnswerError(callbackId, ErrorType.Exception, ExceptionCode.RuntimeException,
                LeaseErrors.LeaseRegion(leaseId, lease.Head, offset, size));
            return;
        }

        // Before any copy: the owner's own bound, then what the holder accepts in one value.
        var bytes = ElementsOf(size) * Tensor.GetElementSize(lease.Head.ElementType);
        var own = connection.OwnLeaseReadBound;
        if (own > 0 && bytes > own)
        {
            AnswerError(callbackId, ErrorType.Exception, ExceptionCode.ParserLimitExceeded,
                $"A region of {bytes} bytes is above the {own} bytes this side sends in one read.");
            return;
        }

        var remote = connection.RemoteLeaseAllocation;
        if (remote > 0 && bytes > remote)
        {
            AnswerError(callbackId, ErrorType.Exception, ExceptionCode.ParserLimitExceeded,
                $"A region of {bytes} bytes is above the peer's allocation limit of {remote} bytes.");
            return;
        }

        var maximum = connection.MaximumPendingLeaseReads;
        var read = new WaitingRead
        {
            CallbackId = callbackId,
            Lease = lease,
            Offset = offset,
            Size = size,
            ReplyBytes = bytes + RegionReplyOverhead,
        };

        if (lease.Forward != null)
        {
            // A forwarding read holds its place from its arrival until its reply.
            if (maximum > 0 && pendingReads >= maximum)
            {
                RateLimited(callbackId, maximum);
                return;
            }

            pendingReads++;
            lease.ReadsInFlight++;
            Touch(lease);

            var token = session;
            var forward = lease.Forward;

            Later(() => forward.GetRegion(offset, size)
                .Then(region =>
                {
                    using (Lock())
                    {
                        if (!ReferenceEquals(token, session))
                            return;

                        read.Region = region;
                        QueueOrAnswer(read);
                    }
                })
                .Error(error =>
                {
                    using (Lock())
                    {
                        if (!ReferenceEquals(token, session))
                            return;

                        pendingReads--;
                        lease.ReadsInFlight--;
                        AnswerError(callbackId, error.Type, error.Code, error.Message);
                        Touch(lease);
                    }
                }));
            return;
        }

        if (waiting.Count == 0 && Admits(read.ReplyBytes))
        {
            lease.ReadsInFlight++;
            AnswerRead(read, counted: false);
            return;
        }

        if (maximum > 0 && pendingReads >= maximum)
        {
            RateLimited(callbackId, maximum);
            return;
        }

        pendingReads++;
        lease.ReadsInFlight++;
        Touch(lease);
        waiting.AddLast(read);
        ScheduleDrain();
    }

    /// <summary>A forwarded read whose elements arrived: answered now, or after the reads ahead of it. Under the lock.</summary>
    void QueueOrAnswer(WaitingRead read)
    {
        if (waiting.Count == 0 && Admits(read.ReplyBytes))
        {
            AnswerRead(read, counted: true);
            return;
        }

        waiting.AddLast(read);
        ScheduleDrain();
    }

    void RateLimited(uint callbackId, int maximum)
        => AnswerError(callbackId, ErrorType.Management, ExceptionCode.RateLimitExceeded,
            $"{maximum} lease reads of this connection are waiting already.");

    /// <summary>
    /// The sender guard (docs/tensor-arguments.md, "The sender guard"): a reply is queued while the
    /// unsent bytes and the reply stay within half of the socket's bound, or when nothing is
    /// unsent. A socket that reports no count is bounded by the holder's window alone.
    /// </summary>
    bool Admits(long replyBytes)
    {
        var unsent = connection.LeaseUnsentBytes + sourceReading;
        return unsent <= 0 || unsent + replyBytes <= connection.LeaseGuardBound;
    }

    /// <summary>
    /// Looks at the socket again shortly. The write completions of lease replies drain the queue
    /// too; this covers a socket full of other packets, whose completions are not reported here.
    /// Under the lock.
    /// </summary>
    void ScheduleDrain()
    {
        if (drainTimer != null)
            return;

        var token = session;
        drainTimer = StartTimer(() =>
        {
            using (Lock())
            {
                if (!ReferenceEquals(token, session))
                    return;

                drainTimer?.Dispose();
                drainTimer = null;
                Drain();
            }
        }, TimeSpan.FromMilliseconds(Math.Max(LeaseDrainPoll, 1)));
    }

    static int LeaseDrainPoll => EpConnection.LeaseDrainPollMilliseconds;

    /// <summary>Under the lock.</summary>
    void Drain()
    {
        // A completion reported while a reply is queued reaches here again on the same thread.
        if (draining)
            return;

        draining = true;

        try
        {
            while (waiting.Count > 0 && Admits(waiting.First!.Value.ReplyBytes))
            {
                var read = waiting.First.Value;
                waiting.RemoveFirst();
                AnswerRead(read, counted: true);
            }
        }
        finally
        {
            draining = false;
        }

        if (waiting.Count > 0)
            ScheduleDrain();
    }

    /// <summary>Copies the region, now that the guard admits it, and sends it. Under the lock.</summary>
    void AnswerRead(WaitingRead read, bool counted)
    {
        var lease = read.Lease;
        var callbackId = read.CallbackId;

        if (counted)
            pendingReads--;

        // A source is read now that the guard admits the reply, and answered when the read is
        // done, through the rest of this method: one serving path for every lease.
        if (lease.Source != null && read.Region == null && !lease.Ended)
        {
            ReadSource(read);
            return;
        }

        lease.ReadsInFlight--;

        if (lease.Ended)
        {
            AnswerError(callbackId, ErrorType.Management, ExceptionCode.LeaseNotFound, LeaseErrors.LeaseNotFound(lease.Id));
            return;
        }

        Tensor region;

        try
        {
            region = read.Region ?? lease.Tensor!.CopyRegion(read.Offset, read.Size);
        }
        catch (Exception ex)
        {
            AnswerError(callbackId, ErrorType.Exception, ExceptionCode.RuntimeException, ex.Message);
            Touch(lease);
            return;
        }

        AsyncReply<bool> sent;

        try
        {
            // The reply of GetPropertyRegion, [Age, Value], with the age of a lease: 0.
            sent = connection.SendLeaseReply(callbackId, Leases.ComposeRegionReply(ServeReadAge, region, connection));
        }
        catch (RemoteParserLimitException ex)
        {
            AnswerError(callbackId, ErrorType.Exception, ExceptionCode.ParserLimitExceeded, ex.Message);
            Touch(lease);
            return;
        }
        catch (Exception ex)
        {
            AnswerError(callbackId, ErrorType.Exception, ExceptionCode.GeneralFailure, ex.Message);
            Touch(lease);
            return;
        }

        // A refusal by the socket is reported before the send returns: the read is answered, never dropped.
        if (sent.Failed)
            AnswerError(callbackId, ErrorType.Exception, ExceptionCode.GeneralFailure, sent.Exception.Message);
        else if (sent.Ready && sent.Result is false)
            AnswerError(callbackId, ErrorType.Exception, ExceptionCode.GeneralFailure, "The socket refused the reply.");
        else
        {
            sent.Then(_ => DrainAfterWrite());
            Served(lease, read.Offset, read.Size);
        }

        Touch(lease);
    }

    /// <summary>
    /// Reads the region of a source lease outside the lock, then answers it as any read. A read
    /// that fails at the source is answered <c>TransferFailed</c>, without the exception's text
    /// (a path, a stream's own message), and ends the lease with <c>LeaseEnded</c>
    /// <c>TransferFailed</c>. Under the lock.
    /// </summary>
    void ReadSource(WaitingRead read)
    {
        var lease = read.Lease;
        var source = lease.Source!;
        var token = session;
        var reserved = read.ReplyBytes;

        sourceReading += reserved;

        Later(() => source.ReadAsync(read.Offset[0], read.Size[0]).ContinueWith(task =>
        {
            using (Lock())
            {
                if (!ReferenceEquals(token, session))
                    return;

                sourceReading -= reserved;

                if (task.IsFaulted || task.IsCanceled)
                {
                    lease.ReadsInFlight--;

                    if (lease.Ended)
                    {
                        AnswerError(read.CallbackId, ErrorType.Management, ExceptionCode.LeaseNotFound,
                            LeaseErrors.LeaseNotFound(lease.Id));
                    }
                    else
                    {
                        var error = task.Exception?.GetBaseException();
                        Global.Log("EpConnection:Leases", LogType.Warning,
                            $"Lease {lease.Id} could not be read at its source: {error?.Message}");

                        AnswerError(read.CallbackId, ErrorType.Management, ExceptionCode.TransferFailed,
                            $"Lease {lease.Id} could not be read at its source.");
                        EndOwned(lease);
                        SendLeaseEnded(new[] { lease.Id }, (ushort)ExceptionCode.TransferFailed);
                    }
                }
                else
                {
                    read.Region = new Tensor<byte>(task.Result, read.Size[0]);
                    AnswerRead(read, counted: false);
                }

                if (waiting.Count > 0)
                    Drain();
            }
        }, TaskScheduler.Default));
    }

    /// <summary>
    /// Moves the furthest end served of a lease whose call asked for progress, and reports it once
    /// the lock is released. Under the lock.
    /// </summary>
    void Served(OwnedLease lease, int[] offset, int[] size)
    {
        var progress = lease.Progress;
        if (progress == null || ElementsOf(size) == 0)
            return;

        // The row-major index just past the region's last element, in bytes.
        var shape = lease.Head.Shape;
        long last = 0;
        for (var i = 0; i < shape.Count; i++)
            last = last * shape[i] + offset[i] + size[i] - 1;

        var end = (last + 1) * Tensor.GetElementSize(lease.Head.ElementType);
        var moved = end - lease.HighestServed;
        if (moved <= 0)
            return;

        lease.HighestServed = end;
        Later(() => progress.Advance(moved));
    }

    void DrainAfterWrite()
    {
        using (Lock())
            if (waiting.Count > 0)
                Drain();
    }

    void AnswerError(uint callbackId, ErrorType type, ExceptionCode code, string message)
    {
        try
        {
            connection.SendLeaseError(type, callbackId, (ushort)code, message);
        }
        catch (Exception ex)
        {
            // The connection is gone, and the request with it.
            Global.Log("EpConnection:Leases", LogType.Debug, ex.Message);
        }
    }

    // ---- LeaseEnded ----

    /// <summary>
    /// Handles <c>LeaseEnded</c> at the connection level (docs/tensor-arguments.md, "Notification:
    /// LeaseEnded"): an id of the sender's parity is a lease this side held, which ended; an id of
    /// this side's parity is a lease the holder released. An id this side does not know is ignored,
    /// and so is a notification that cannot be read.
    /// </summary>
    internal void ReceiveLeaseEnded(PlainTdu tdu)
    {
        LeaseEndedValue ended;

        try
        {
            ended = Leases.ReadLeaseEnded(tdu.Data, tdu.TduOffset, tdu.Ends, connection.ParsingWarehouse);
        }
        catch (Exception ex)
        {
            Global.Log("EpConnection:Leases", LogType.Debug, $"LeaseEnded could not be read: {ex.Message}");
            return;
        }

        using (Lock())
        {
            var own = connection.OwnLeaseParity;

            foreach (var id in ended.Leases)
            {
                if (LeaseRef.ParityOf(id) == own)
                {
                    if (owned.TryGetValue(id, out var lease))
                        EndOwned(lease);
                }
                else if (held.TryGetValue(id, out var record))
                {
                    EndHeld(record, ended.Code, $"Lease {id} ended ({CodeName(ended.Code)}).");
                }
            }
        }
    }

    // ---- holder: handles ----

    /// <summary>
    /// The handle of a lease named by a message this side received. An id of this side's own
    /// parity (a return to owner) is not held: it is resolved with <see cref="ResolveReturned"/>.
    /// </summary>
    /// <param name="kind">
    /// <see cref="LeaseKind.Argument"/> for a lease of a call this side runs, which ends with the
    /// call and whose release sends nothing; <see cref="LeaseKind.Result"/> for a lease the holder
    /// must release.
    /// </param>
    internal TensorLease CreateHandle(LeaseRef reference, LeaseKind kind)
    {
        if (reference == null)
            throw new ArgumentNullException(nameof(reference));

        using (Lock())
        {
            if (reference.Returned || LeaseRef.ParityOf(reference.LeaseId) == connection.OwnLeaseParity)
                throw new ArgumentException(
                    $"Lease {reference.LeaseId} is this side's own; it is resolved, not held.", nameof(reference));

            if (session.Ended)
                throw TransferFailed("The connection has closed.");

            if (held.TryGetValue(reference.LeaseId, out var previous))
                EndHeld(previous, null, $"Lease {reference.LeaseId} was given again.");

            var record = new HeldLease(reference.LeaseId, reference.Head, kind, session, this);
            held[record.Id] = record;
            return TensorLease.Create(record);
        }
    }

    /// <summary>
    /// Whether <paramref name="handle"/> was received on this connection in its current session:
    /// composed here, it is a return to owner (docs/tensor-arguments.md, "Sender: head or inline",
    /// rule 4).
    /// </summary>
    internal bool IsSessionHandle(TensorLease handle)
    {
        var record = handle.Record;

        using (Lock())
            return ReferenceEquals(record.Owner, this) && ReferenceEquals(record.Session, session) && !record.Session.Ended;
    }

    /// <summary>
    /// Keeps handles from being released while a request that carries them is in flight
    /// (docs/tensor-arguments.md, "Caller", step 5); a release in the meantime happens at
    /// <see cref="UnpinHandles"/>.
    /// </summary>
    internal void PinHandles(IEnumerable<TensorLease> handles)
    {
        foreach (var handle in handles)
            handle.Record.Owner.Pin(handle.Record);
    }

    /// <summary>Ends what <see cref="PinHandles"/> began, releasing what was released in the meantime.</summary>
    internal void UnpinHandles(IEnumerable<TensorLease> handles)
    {
        foreach (var handle in handles)
            handle.Record.Owner.Unpin(handle.Record);
    }

    void Pin(HeldLease record)
    {
        using (Lock())
            record.Pins++;
    }

    void Unpin(HeldLease record)
    {
        using (Lock())
        {
            if (record.Pins > 0)
                record.Pins--;

            if (record.Pins == 0 && record.ReleasePending)
            {
                record.ReleasePending = false;
                ReleaseRecords(new[] { record });
            }
        }
    }

    /// <summary>Releases handles, with one <c>LeaseEnded</c> per connection for the result leases among them.</summary>
    internal void ReleaseHandles(IEnumerable<TensorLease> handles)
    {
        using (Lock())
        {
            var due = new List<HeldLease>();

            foreach (var handle in handles)
            {
                var record = handle.Record;

                if (!ReferenceEquals(record.Owner, this))
                {
                    Later(() => record.Owner.Release(record));
                    continue;
                }

                if (record.Session.Ended || record.State != HeldLeaseState.Live)
                    continue;

                if (record.Pins > 0)
                    record.ReleasePending = true;
                else
                    due.Add(record);
            }

            ReleaseRecords(due);
        }
    }

    /// <summary>
    /// Forgets argument handles at the end of their call, with no packet: the owner ends them with
    /// the call (docs/tensor-arguments.md, "Node"). A read of one fails from then on.
    /// </summary>
    internal void EndHandles(IEnumerable<TensorLease> handles)
    {
        using (Lock())
        {
            foreach (var handle in handles)
            {
                var record = handle.Record;

                if (!ReferenceEquals(record.Owner, this))
                    continue;

                if (record.State == HeldLeaseState.Live && !record.Session.Ended)
                    EndHeld(record, null, $"Lease {record.Id} ended with its call.", ended: false);
            }
        }
    }

    /// <summary>Releases ids this side was given and holds no handle for: a <c>Leased</c> reply to a call it gave up.</summary>
    internal void ReleaseIds(IEnumerable<uint> leaseIds)
    {
        using (Lock())
        {
            var peer = connection.PeerLeaseParity;
            var ids = leaseIds.Where(id => LeaseRef.ParityOf(id) == peer).ToArray();

            foreach (var id in ids)
                if (held.TryGetValue(id, out var record))
                    EndHeld(record, null, $"Lease {id} was released.", ended: false);

            SendLeaseEnded(ids, null);
        }
    }

    /// <summary><see cref="TensorLease.Release"/>.</summary>
    internal void Release(HeldLease record)
    {
        if (!ReferenceEquals(record.Owner, this))
        {
            record.Owner.Release(record);
            return;
        }

        using (Lock())
        {
            if (record.Session.Ended || record.State != HeldLeaseState.Live)
                return;

            if (record.Pins > 0)
            {
                record.ReleasePending = true;
                return;
            }

            ReleaseRecords(new[] { record });
        }
    }

    /// <summary>Under the lock.</summary>
    void ReleaseRecords(IReadOnlyList<HeldLease> due)
    {
        var notify = new List<uint>();

        foreach (var record in due)
        {
            if (record.Session.Ended || record.State != HeldLeaseState.Live)
                continue;

            record.State = HeldLeaseState.Released;

            if (held.TryGetValue(record.Id, out var current) && ReferenceEquals(current, record))
                held.Remove(record.Id);

            FailTransfers(record, TransferFailed($"Lease {record.Id} was released."));
            TellEnded(record, null);

            if (record.Kind == LeaseKind.Result)
                notify.Add(record.Id);
        }

        SendLeaseEnded(notify, null);
    }

    /// <summary>The lease ended at its owner, at the end of its call or at the close. Under the lock.</summary>
    void EndHeld(HeldLease record, ushort? code, string message, bool ended = true)
    {
        if (record.State != HeldLeaseState.Live)
            return;

        record.State = ended ? HeldLeaseState.Ended : HeldLeaseState.Released;
        record.EndCode = code;

        if (held.TryGetValue(record.Id, out var current) && ReferenceEquals(current, record))
            held.Remove(record.Id);

        FailTransfers(record, TransferFailed(message));
        TellEnded(record, code);
    }

    /// <summary>Tells the listeners of a record that it ended, once the lock is released. Under the lock.</summary>
    void TellEnded(HeldLease record, ushort? code)
    {
        Action<ushort?>[] listeners;

        lock (record.EndListeners)
            listeners = record.EndListeners.ToArray();

        foreach (var listener in listeners)
            Later(() => listener(code));
    }

    void FailTransfers(HeldLease record, AsyncException error)
    {
        foreach (var transfer in record.Transfers.ToArray())
            Fail(transfer, error);
    }

    // ---- holder: reading ----

    /// <summary><see cref="TensorLease.Load"/>.</summary>
    internal AsyncReply<Tensor> LoadWhole(HeldLease record, TensorLease handle, Action<long, long>? progress)
    {
        using (Lock())
        {
            // A dead handle fails, loaded or not (docs/tensor-arguments.md, "Sender: head or inline", rule 4).
            if (record.Source != null)
                return ReadLocalSource(record, 0, (int)record.Source.Length, progress);

            if (record.Session.Ended)
                return Failed<Tensor>(Refusal(record)!);

            if (record.Loaded is Tensor loaded)
                return new AsyncReply<Tensor>(loaded);

            var refused = Refusal(record);
            if (refused != null)
                return Failed<Tensor>(refused);

            var transfer = record.Loading;

            if (transfer == null || transfer.Finished)
            {
                var started = Begin(record, handle, new int[record.Head.Rank], record.Head.Shape.ToArray(), whole: true);
                if (started.Error != null)
                    return Failed<Tensor>(started.Error);

                transfer = started.Transfer!;
                record.Loading = transfer;

                if (progress != null)
                    transfer.Progress.Add(progress);

                Start(transfer);
                return transfer.Reply;
            }

            if (progress != null)
                transfer.Progress.Add(progress);

            return transfer.Reply;
        }
    }

    /// <summary><see cref="TensorLease.GetRegion"/>.</summary>
    /// <param name="deadline">The deadline of the call the read is for, which stops it.</param>
    internal AsyncReply<Tensor> ReadRegion(HeldLease record, TensorLease handle, int[] offset, int[] size,
        ServedDeadline? deadline = null)
    {
        using (Lock())
        {
            if (record.Source != null)
                return TensorRegion.Fits(record.Head.Shape, offset, size)
                    ? ReadLocalSource(record, offset[0], size[0], null)
                    : Failed<Tensor>(new ArgumentException(LeaseErrors.LeaseRegion(record.Id, record.Head, offset, size)));

            if (record.Session.Ended)
                return Failed<Tensor>(Refusal(record)!);

            if (!TensorRegion.Fits(record.Head.Shape, offset, size))
                return Failed<Tensor>(new ArgumentException(LeaseErrors.LeaseRegion(record.Id, record.Head, offset, size)));

            if (record.Loaded is Tensor loaded)
                return new AsyncReply<Tensor>(loaded.CopyRegion(offset, size));

            var refused = Refusal(record);
            if (refused != null)
                return Failed<Tensor>(refused);

            if (ElementsOf(size) == 0)
                return new AsyncReply<Tensor>(NewTensor(record.Head.ElementType, (int[])size.Clone()));

            var started = Begin(record, handle, (int[])offset.Clone(), (int[])size.Clone(), whole: false);
            if (started.Error != null)
                return Failed<Tensor>(started.Error);

            var transfer = started.Transfer!;
            Start(transfer);

            if (deadline != null)
                Later(() => deadline.WhenPassed(() =>
                {
                    using (Lock())
                        Fail(transfer, ReadStopped(record));
                }));

            return transfer.Reply;
        }
    }

    /// <summary>
    /// A read of a local handle over a source of this side's own: from the file or stream, with no
    /// lease, no window and nothing kept in the handle. Fails with <c>TransferFailed</c> once the
    /// handle is released or the source is closed.
    /// </summary>
    static AsyncReply<Tensor> ReadLocalSource(HeldLease record, long offset, int size, Action<long, long>? progress)
    {
        var reply = new AsyncReply<Tensor>();

        if (Volatile.Read(ref record.SourceReleased) != 0 || record.Source!.IsClosed)
        {
            reply.TriggerError(TransferFailed("The source was released; it cannot be read."));
            return reply;
        }

        record.Source.ReadAsync(offset, size).ContinueWith(task =>
        {
            if (task.IsFaulted || task.IsCanceled)
            {
                Global.Log("EpConnection:Leases", LogType.Warning,
                    $"A source could not be read: {task.Exception?.GetBaseException().Message}");
                reply.TriggerError(TransferFailed("The source could not be read."));
                return;
            }

            progress?.Invoke(size, size);
            reply.Trigger(new Tensor<byte>(task.Result, size));
        }, TaskScheduler.Default);

        return reply;
    }

    static AsyncException ReadStopped(HeldLease record)
        => TransferFailed($"A read of lease {record.Id} was stopped: the call has ended.");

    /// <summary>
    /// Stops the reads of handles of a call at its deadline, those in flight and any after, without
    /// ending the leases: what they have loaded stays readable (docs/call-deadline.md, "Node", steps 3 and 5).
    /// </summary>
    internal void StopReads(IEnumerable<TensorLease> handles)
    {
        using (Lock())
        {
            var records = handles.Select(handle => handle.Record).ToArray();
            foreach (var record in records)
                record.ReadsStopped = true;

            var stopped = records.SelectMany(record => record.Transfers).ToArray();

            // None of them takes the window slot another one frees.
            foreach (var transfer in stopped)
                Dequeue(transfer);

            foreach (var transfer in stopped)
                Fail(transfer, ReadStopped(transfer.Record));
        }
    }

    /// <summary>Why a handle cannot be read: dead, released or ended; null when it can.</summary>
    static AsyncException? Refusal(HeldLease record)
    {
        if (record.Session.Ended)
            return TransferFailed($"Lease {record.Id} belongs to a session that has closed.");

        if (record.State == HeldLeaseState.Released)
            return TransferFailed($"Lease {record.Id} was released.");

        if (record.State == HeldLeaseState.Ended)
            return TransferFailed($"Lease {record.Id} ended ({CodeName(record.EndCode)}).");

        if (record.ReadsStopped)
            return ReadStopped(record);

        return null;
    }

    /// <summary>Checks that a box can be held here; the destination is allocated by its first read.</summary>
    static (LeaseTransfer? Transfer, Exception? Error) Begin(HeldLease record, TensorLease handle, int[] offset, int[] size, bool whole)
    {
        var elements = ElementsOf(size);
        var bytes = elements * Tensor.GetElementSize(record.Head.ElementType);

        if (elements > MaximumLoadedElements)
            return (null, new InvalidOperationException(
                $"Lease {record.Id} is {record.Head}; a box of {elements} elements is more than a tensor " +
                "can hold here. Read it in parts with GetRegion."));

        return (new LeaseTransfer(record, handle, offset, size, bytes, whole), null);
    }

    static Tensor NewTensor(TruIdentifier element, int[] shape)
    {
        try
        {
            return (Tensor)Activator.CreateInstance(Tensor.GetTensorClrType(element), new object[] { shape })!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }
    }

    /// <summary>Allocates the destination of a transfer from the head; false when it failed the transfer. Under the lock.</summary>
    bool Allocate(LeaseTransfer transfer)
    {
        if (transfer.Buffer != null)
            return true;

        var record = transfer.Record;

        try
        {
            transfer.Buffer = NewTensor(record.Head.ElementType, (int[])transfer.Size.Clone());
            return true;
        }
        catch (Exception ex)
        {
            Fail(transfer, new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.RuntimeException,
                $"Lease {record.Id}: {transfer.TotalBytes} bytes could not be allocated for {record.Head}: {ex.Message}"));
            return false;
        }
    }

    /// <summary>
    /// Puts a transfer in the window's queue; its chunks are planned in row-major order one at a
    /// time, as <see cref="Pump"/> sends them. Under the lock.
    /// </summary>
    void Start(LeaseTransfer transfer)
    {
        var record = transfer.Record;
        record.Transfers.Add(transfer);

        transfer.Chunks = TensorChunks.Enumerate(
            transfer.Offset,
            transfer.Size,
            Tensor.GetElementSize(record.Head.ElementType),
            connection.ChunkBytes).GetEnumerator();

        NextChunk(transfer);

        if (transfer.NextChunk != null)
            transfer.QueueNode = windowQueue.AddLast(transfer);

        Pump();
    }

    /// <summary>Plans the next chunk of a transfer. Under the lock.</summary>
    static void NextChunk(LeaseTransfer transfer)
    {
        var chunks = transfer.Chunks;

        if (chunks != null && chunks.MoveNext())
            transfer.NextChunk = chunks.Current;
        else
        {
            transfer.NextChunk = null;
            transfer.Chunks = null;
        }
    }

    /// <summary>Takes a transfer out of the window's queue. Under the lock.</summary>
    void Dequeue(LeaseTransfer transfer)
    {
        var node = transfer.QueueNode;
        transfer.QueueNode = null;

        if (node != null && ReferenceEquals(node.List, windowQueue))
            windowQueue.Remove(node);
    }

    /// <summary>
    /// Sends reads while the connection's window has room, shared by every load and handle read:
    /// the chunks of the first transfer in the queue, then of the next. Under the lock.
    /// </summary>
    void Pump()
    {
        var window = Math.Max(connection.LeaseReadWindow, 1);

        while (windowOutstanding < window && windowQueue.Count > 0)
        {
            var transfer = windowQueue.First!.Value;

            if (transfer.Finished || transfer.NextChunk == null)
            {
                Dequeue(transfer);
                continue;
            }

            var (offset, size) = transfer.NextChunk.Value;
            NextChunk(transfer);

            if (transfer.NextChunk == null)
                Dequeue(transfer);

            Issue(transfer, offset, size);
        }
    }

    /// <summary>Under the lock.</summary>
    void Issue(LeaseTransfer transfer, int[] offset, int[] size)
    {
        var record = transfer.Record;

        if (!Allocate(transfer))
            return;

        uint callbackId;
        AsyncReply reply;

        try
        {
            if (session.Ended || !connection.IsLeaseSessionOpen)
                throw new InvalidOperationException("The connection has closed.");

            var value = Leases.ComposeLeaseRegionRequest(record.Id, offset, size, connection);
            (callbackId, reply) = connection.SendComposedRequest(EpPacketRequest.GetLeaseRegion, value);
        }
        catch (Exception ex)
        {
            Fail(transfer, TransferFailed($"Lease {record.Id} could not be read: {ex.Message}"));
            return;
        }

        windowOutstanding++;
        ReadIssued?.Invoke(windowOutstanding);

        var stall = connection.LeaseStallTimeout;
        Timer? timer = null;

        if (stall > TimeSpan.Zero)
            timer = StartTimer(() =>
            {
                using (Lock())
                {
                    if (!transfer.Outstanding.ContainsKey(callbackId))
                        return;

                    Fail(transfer, new AsyncException(ErrorType.Management, (ushort)ExceptionCode.Timeout,
                        $"A read of lease {record.Id} had no reply for {Milliseconds(stall)} ms."));
                }
            }, stall);

        transfer.Outstanding[callbackId] = timer;

        // Replies are delivered as they are parsed, not through the queue that orders
        // notifications: a lease has no ordering duty.
        Later(() => reply
            .Then(value => OnChunk(transfer, callbackId, offset, size, value))
            .Error(error => OnChunkFailed(transfer, callbackId, error)));
    }

    /// <summary>Frees the window slot of a read; false when the read was already given up. Under the lock.</summary>
    bool Settle(LeaseTransfer transfer, uint callbackId)
    {
        if (!transfer.Outstanding.TryGetValue(callbackId, out var timer))
            return false;

        timer?.Dispose();
        transfer.Outstanding.Remove(callbackId);
        windowOutstanding = Math.Max(0, windowOutstanding - 1);
        return true;
    }

    void OnChunk(LeaseTransfer transfer, uint callbackId, int[] offset, int[] size, object value)
    {
        using (Lock())
        {
            if (!Settle(transfer, callbackId))
                return;

            if (transfer.Finished)
            {
                Pump();
                return;
            }

            var record = transfer.Record;

            try
            {
                var (age, region) = Leases.ReadRegionReply(value);

                // A lease has one revision.
                if (age != 0)
                    throw new InvalidOperationException(
                        $"Lease {record.Id} was answered with age {age}; a lease has one revision, 0.");

                if (region.ElementType != record.Head.ElementType || !region.Shape.SequenceEqual(size))
                    throw new InvalidOperationException(
                        $"Lease {record.Id} was answered with {region} for a region of size {Extents(size)}.");

                var at = new int[offset.Length];
                for (var i = 0; i < at.Length; i++)
                    at[i] = offset[i] - transfer.Offset[i];

                transfer.Buffer!.AssignRegion(new TensorRegion(at, region));
            }
            catch (Exception ex)
            {
                Fail(transfer, TransferFailed(Leases.Unwrap(ex).Message));
                return;
            }

            transfer.DoneBytes += ElementsOf(size) * Tensor.GetElementSize(record.Head.ElementType);

            var done = transfer.DoneBytes;
            var total = transfer.TotalBytes;

            foreach (var progress in transfer.Progress.ToArray())
                Later(() => progress(done, total));

            Later(() => transfer.Reply.TriggerProgress(ProgressType.Network,
                (uint)Math.Min(done, uint.MaxValue), (uint)Math.Min(total, uint.MaxValue)));

            if (transfer.NextChunk == null && transfer.Outstanding.Count == 0)
            {
                transfer.Finished = true;
                record.Transfers.Remove(transfer);

                var buffer = transfer.Buffer!;

                if (transfer.Whole)
                {
                    record.Loaded = buffer;
                    if (ReferenceEquals(record.Loading, transfer))
                        record.Loading = null;
                }

                Later(() => transfer.Reply.Trigger(buffer));
            }

            Pump();
        }
    }

    void OnChunkFailed(LeaseTransfer transfer, uint callbackId, AsyncException error)
    {
        using (Lock())
        {
            if (!Settle(transfer, callbackId))
                return;

            if (transfer.Finished)
            {
                Pump();
                return;
            }

            Fail(transfer, TransferFailed($"Lease {transfer.Record.Id} could not be read: {error.Message}"));
        }
    }

    /// <summary>
    /// Fails a transfer: its outstanding reads leave the pending table and free their window
    /// slots, its queued chunks are dropped, and a late reply to one of them is ignored. Under the
    /// lock.
    /// </summary>
    void Fail(LeaseTransfer transfer, AsyncException error)
    {
        if (transfer.Finished)
            return;

        transfer.Finished = true;

        foreach (var entry in transfer.Outstanding)
        {
            entry.Value?.Dispose();
            connection.ForgetRequest(entry.Key);
            windowOutstanding = Math.Max(0, windowOutstanding - 1);
        }

        transfer.Outstanding.Clear();

        Dequeue(transfer);
        transfer.NextChunk = null;
        transfer.Chunks = null;

        var record = transfer.Record;
        record.Transfers.Remove(transfer);

        if (ReferenceEquals(record.Loading, transfer))
            record.Loading = null;

        Later(() => transfer.Reply.TriggerError(error));
        Pump();
    }

    // ---- holder: loading leased values of a call ----

    /// <summary>
    /// Admits argument bytes against <c>MaximumArgumentLoad</c> of the connection and of the
    /// process (docs/tensor-arguments.md, "Node", step 4, and "Limits and memory bounds"): more
    /// than either bound alone is Management <c>ParserLimitExceeded</c> at once; bytes that fit
    /// alone but not beside the calls in progress wait, first come first served, for the
    /// connection and then for the process, and a wait longer than <c>LeaseStallTimeout</c> in all
    /// is Management <c>Timeout</c>.
    /// </summary>
    /// <param name="deadline">The deadline of the call, which ends the wait.</param>
    internal AsyncReply<LeaseAdmission> AdmitArguments(long bytes, ServedDeadline? deadline = null)
    {
        using (Lock())
        {
            var maximum = connection.MaximumArgumentLoad;

            if (maximum > 0 && bytes > maximum)
                return Failed<LeaseAdmission>(new AsyncException(ErrorType.Management,
                    (ushort)ExceptionCode.ParserLimitExceeded,
                    $"The leased arguments of the call are {bytes} bytes, above MaximumArgumentLoad ({maximum})."));

            var processMaximum = ProcessMaximum;

            if (processMaximum > 0 && bytes > processMaximum)
                return Failed<LeaseAdmission>(new AsyncException(ErrorType.Management,
                    (ushort)ExceptionCode.ParserLimitExceeded,
                    $"The leased arguments of the call are {bytes} bytes, above MaximumArgumentLoad of this process ({processMaximum})."));

            if (session.Ended)
                return Failed<LeaseAdmission>(TransferFailed("The connection has closed."));

            var entry = new AdmissionEntry
            {
                Bytes = bytes,
                Reply = new AsyncReply<LeaseAdmission>(),
                Owner = this,
                Session = session,
            };

            admissions.AddLast(entry);
            AdmitWaiting();

            if (entry.Granted)
                return entry.Reply;

            // One timer over both waits, from the start of the first.
            var stall = connection.LeaseStallTimeout;

            if (stall > TimeSpan.Zero)
                entry.Timer = StartTimer(() =>
                {
                    using (Lock())
                    {
                        if (!StopWaiting(entry))
                            return;

                        Later(() => entry.Reply.TriggerError(new AsyncException(ErrorType.Management,
                            (ushort)ExceptionCode.Timeout,
                            $"The call waited {Milliseconds(stall)} ms for {bytes} bytes of argument load.")));
                    }
                }, stall);

            // Admitted by the process meanwhile, on another thread: the timer has nothing to do.
            if (entry.Granted)
                entry.Timer?.Dispose();

            if (deadline != null)
                Later(() => deadline.WhenPassed(() =>
                {
                    using (Lock())
                    {
                        if (!StopWaiting(entry))
                            return;

                        Later(() => entry.Reply.TriggerError(
                            TransferFailed("The call ended while it waited for its argument load.")));
                    }
                }));

            return entry.Reply;
        }
    }

    /// <summary>
    /// Takes a call out of the queue it waits in, of the connection or of the process, and gives
    /// back what its connection counted for it; false when it no longer waits. Under the lock.
    /// </summary>
    bool StopWaiting(AdmissionEntry entry)
    {
        List<AdmissionEntry>? granted = null;

        if (!admissions.Remove(entry) && !ProcessLoads.Remove(entry, ProcessMaximum, out granted))
            return false;

        entry.Timer?.Dispose();

        if (entry.Counted && ReferenceEquals(entry.Session, session))
            admittedArgumentBytes = Math.Max(0, admittedArgumentBytes - entry.Bytes);

        entry.Counted = false;

        // Whoever waited behind it may fit now, here and in the process.
        AdmitWaiting();

        if (granted != null && granted.Count > 0)
            Later(() => Grant(granted));

        return true;
    }

    /// <summary>
    /// Admits the calls at the head of this connection's queue, counts them here and passes them to
    /// the process, whose admissions are triggered once the lock is released. Under the lock.
    /// </summary>
    void AdmitWaiting()
    {
        var maximum = connection.MaximumArgumentLoad;
        List<AdmissionEntry>? passed = null;

        while (admissions.Count > 0)
        {
            var next = admissions.First!.Value;

            if (maximum > 0 && admittedArgumentBytes + next.Bytes > maximum)
                break;

            admissions.RemoveFirst();
            admittedArgumentBytes += next.Bytes;
            next.Counted = true;
            (passed ??= new()).Add(next);
        }

        if (passed == null)
            return;

        var granted = ProcessLoads.Enqueue(passed, ProcessMaximum);

        if (granted.Count > 0)
            Later(() => Grant(granted));
    }

    /// <summary>Triggers the calls the process admitted, each with its admission. Under no lock.</summary>
    static void Grant(List<AdmissionEntry> granted)
    {
        foreach (var entry in granted)
        {
            entry.Timer?.Dispose();
            entry.Reply.Trigger(entry.Owner.Admission(entry));
        }
    }

    /// <summary>
    /// The admission of a call admitted by its connection and by the process: its release gives
    /// the bytes back to both, unless the session closed, which gave back all of them.
    /// </summary>
    LeaseAdmission Admission(AdmissionEntry entry)
    {
        var token = entry.Session;
        var bytes = entry.Bytes;

        return new LeaseAdmission(bytes, () =>
        {
            using (Lock())
            {
                if (ReferenceEquals(token, session))
                {
                    admittedArgumentBytes = Math.Max(0, admittedArgumentBytes - bytes);
                    AdmitWaiting();
                }

                var granted = ProcessLoads.Release(token, bytes, ProcessMaximum);

                if (granted.Count > 0)
                    Later(() => Grant(granted));
            }
        });
    }

    /// <summary>
    /// Loads the leased arguments of a call this side runs: admitted against
    /// <c>MaximumArgumentLoad</c> first, then loaded within the read window. The admission is the
    /// caller's to release when the call ends; the handles end with it (<see cref="EndHandles"/>).
    /// </summary>
    /// <param name="extraBytes">
    /// Bytes the call loads besides <paramref name="handles"/>, admitted with them: a forwarding
    /// lease of this side returned to it, which is read from the connection it forwards.
    /// </param>
    /// <param name="deadline">The deadline of the call, which ends the wait for admission.</param>
    internal AsyncReply<LoadedArguments> LoadArguments(IReadOnlyList<TensorLease> handles, long extraBytes = 0,
        ServedDeadline? deadline = null)
    {
        var bytes = extraBytes;
        foreach (var handle in handles)
            bytes += handle.Record.Head.ByteLength;

        var reply = new AsyncReply<LoadedArguments>();

        AdmitArguments(bytes, deadline)
            .Then(admission =>
            {
                LoadEach(handles, release: false)
                    .Then(tensors => reply.Trigger(new LoadedArguments(tensors, admission)))
                    .Error(error =>
                    {
                        admission.Release();
                        reply.TriggerError(error);
                    });
            })
            .Error(error => reply.TriggerError(error));

        return reply;
    }

    /// <summary>
    /// Loads the leased tensors of a result (docs/tensor-arguments.md, "Caller", step 4): above
    /// <c>MaximumResultLoad</c> together, nothing is read, every lease is released and the load
    /// fails with Management <c>ParserLimitExceeded</c>. Each lease is released as its load
    /// completes; a load that fails releases the rest.
    /// </summary>
    /// <param name="extraBytes">
    /// Bytes the result loads besides <paramref name="handles"/>, counted with them: a forwarding
    /// lease of this side returned to it, which is read from the connection it forwards.
    /// </param>
    internal AsyncReply<object[]> LoadResult(IReadOnlyList<TensorLease> handles, long extraBytes = 0)
    {
        var bytes = extraBytes;
        foreach (var handle in handles)
            bytes += handle.Record.Head.ByteLength;

        var maximum = connection.MaximumResultLoad;

        if (maximum > 0 && bytes > maximum)
        {
            ReleaseHandles(handles);
            return Failed<object[]>(new AsyncException(ErrorType.Management,
                (ushort)ExceptionCode.ParserLimitExceeded,
                $"The leased result is {bytes} bytes, above MaximumResultLoad ({maximum})."));
        }

        return LoadEach(handles, release: true);
    }

    // A ragged lease loads its values tensor and gives the ragged value, with the offsets of its
    // head (docs/tensor-ragged.md, "Leases").
    AsyncReply<object[]> LoadEach(IReadOnlyList<TensorLease> handles, bool release)
    {
        var reply = new AsyncReply<object[]>();
        var tensors = new object[handles.Count];
        var remaining = handles.Count;
        var failed = 0;

        if (remaining == 0)
        {
            reply.Trigger(tensors);
            return reply;
        }

        for (var i = 0; i < handles.Count; i++)
        {
            var index = i;
            var handle = handles[i];

            handle.Load()
                .Then(tensor =>
                {
                    tensors[index] = WholeOf(handle.Head, tensor);

                    if (release)
                        ReleaseHandles(new[] { handle });

                    if (Interlocked.Decrement(ref remaining) == 0 && Volatile.Read(ref failed) == 0)
                        reply.Trigger(tensors);
                })
                .Error(error =>
                {
                    if (Interlocked.Exchange(ref failed, 1) != 0)
                        return;

                    if (release)
                        ReleaseHandles(handles);
                    else
                        foreach (var other in handles)
                            CancelLoad(other);

                    reply.TriggerError(error);
                });
        }

        return reply;
    }

    /// <summary>The whole value of a head over its loaded values: a tensor, or a ragged value.</summary>
    internal static object WholeOf(TensorHead head, Tensor values)
        => head.Ragged != null ? RaggedTensor.OfHead(head.Ragged, values) : values;

    /// <summary>Stops the load of a handle that is no longer wanted, without ending the lease.</summary>
    void CancelLoad(TensorLease handle)
    {
        var record = handle.Record;
        var owner = record.Owner;

        using (owner.Lock())
        {
            var loading = record.Loading;
            if (loading != null && !loading.Finished)
                owner.Fail(loading, TransferFailed($"The load of lease {record.Id} was stopped."));
        }
    }

    // ---- the session ----

    /// <summary>
    /// The connection closed (docs/tensor-arguments.md, "Failure, timeout and connection loss"):
    /// both tables end, loads and reads fail with <c>TransferFailed</c>, waiting admissions fail,
    /// and every handle of the session is dead. The next session allocates ids from the start.
    /// </summary>
    internal void Close()
    {
        using (Lock())
        {
            var closing = session;
            closing.Ended = true;
            session = new LeaseSession();

            drainTimer?.Dispose();
            drainTimer = null;
            waiting.Clear();
            pendingReads = 0;
            sourceReading = 0;

            foreach (var lease in owned.Values.ToArray())
                EndOwned(lease);

            owned.Clear();
            nextId = 0;

            // The queued reads go first: failing a transfer frees window slots, and a read still
            // queued would be started then, allocating its whole box only to fail on the closed
            // connection.
            windowQueue.Clear();
            windowOutstanding = 0;

            var closed = TransferFailed("Connection closed.");

            foreach (var record in held.Values.ToArray())
            {
                if (record.State != HeldLeaseState.Live)
                    continue;

                record.State = HeldLeaseState.Ended;
                FailTransfers(record, closed);

                // A forwarding lease of another connection that reads this one ends with it.
                TellEnded(record, (ushort)ExceptionCode.TransferFailed);
            }

            held.Clear();
            windowQueue.Clear();
            windowOutstanding = 0;

            // The calls of the session leave both counts: those that wait, here or for the
            // process, fail; what the process admitted for those in progress is given back.
            var (removed, granted) = ProcessLoads.Close(closing, ProcessMaximum);

            foreach (var entry in admissions.Concat(removed))
            {
                entry.Timer?.Dispose();
                Later(() => entry.Reply.TriggerError(closed));
            }

            admissions.Clear();
            admittedArgumentBytes = 0;

            if (granted.Count > 0)
                Later(() => Grant(granted));
        }
    }
}
