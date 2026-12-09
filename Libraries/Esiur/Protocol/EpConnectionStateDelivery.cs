#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Misc;
using Esiur.Net.Packets;
using Esiur.Net.Sockets;
using Esiur.Resource;
using Esiur.Security.Permissions;

namespace Esiur.Protocol;

// Delivery of property notifications (docs/tensor-type.md, "Delivery").
//
// A property notification is state: the peer's copy is wrong without it, and for a region it
// stays wrong, because every later region applies cleanly to a tensor that is missing one. So a
// notification that cannot be queued is never dropped silently. The property becomes stale on
// this connection, its notifications are skipped, and when the connection has drained it is
// sent once as its whole current value. A slow peer gets fewer and larger updates and never a
// wrong value.
partial class EpConnection
{
    const long DefaultSendBound = 16 * 1024 * 1024;
    const int StaleRetryMilliseconds = 100;

    sealed class ResourceReferenceComparer : IEqualityComparer<IResource>
    {
        internal static readonly ResourceReferenceComparer Instance = new();
        public bool Equals(IResource? x, IResource? y) => ReferenceEquals(x, y);
        public int GetHashCode(IResource obj) => RuntimeHelpers.GetHashCode(obj);
    }

    readonly object _stateDeliveryLock = new();

    // Bytes of property notifications queued and not yet written to the socket.
    long _outstandingStateBytes;

    // Properties whose notifications are being skipped on this connection. Unfit ones are
    // stale too, but their whole value is refused by the peer's limits, so sending it again is
    // pointless until the property changes.
    sealed class StaleSet
    {
        internal readonly HashSet<ushort> Indexes = new();
        internal readonly HashSet<ushort> Unfit = new();
    }

    readonly Dictionary<IResource, StaleSet> _staleProperties = new(ResourceReferenceComparer.Instance);

    // Stale properties that are not unfit: what a flush can recover.
    int _recoverableStale;

    bool _staleFlushScheduled;
    bool _staleRetryScheduled;

    /// <summary>
    /// Replaces the socket's bound on unsent data as the base of the two marks. For tests.
    /// </summary>
    internal long? StateDeliveryBound { get; set; }

    long StateSendBound
        => StateDeliveryBound ?? (Socket as IBoundedSendSocket)?.MaximumPendingSendBytes ?? DefaultSendBound;

    /// <summary>Queueing a property notification above this makes its property stale.</summary>
    internal long StateHighMark => StateSendBound / 2;

    /// <summary>Stale properties are sent again when the outstanding bytes fall below this.</summary>
    internal long StateLowMark => StateSendBound / 4;

    internal long OutstandingStateBytes
    {
        get { lock (_stateDeliveryLock) return _outstandingStateBytes; }
    }

    /// <summary>Properties this connection is currently skipping notifications of.</summary>
    internal int StalePropertyCount
    {
        get
        {
            lock (_stateDeliveryLock)
            {
                var count = 0;
                foreach (var stale in _staleProperties.Values)
                    count += stale.Indexes.Count;
                return count;
            }
        }
    }

    internal bool IsPropertyStale(IResource resource, ushort index)
    {
        lock (_stateDeliveryLock)
            return _staleProperties.TryGetValue(resource, out var stale) && stale.Indexes.Contains(index);
    }

    /// <summary>
    /// Sends a modification to the peer, or makes the property stale when it cannot be queued.
    /// Called while the modification is raised, inside the instance's journal lock, which is
    /// what orders it against the whole value a stale property is recovered with.
    /// </summary>
    void SendPropertyModification(PropertyModificationInfo info)
    {
        var resource = info.Resource;
        var index = info.PropertyDef.Index;

        lock (_stateDeliveryLock)
        {
            if (_staleProperties.TryGetValue(resource, out var stale) && stale.Indexes.Contains(index))
            {
                CountConflated();

                // The property changed, so a value the peer's limits refused may fit now.
                if (stale.Unfit.Remove(index))
                    _recoverableStale++;

                ScheduleStaleFlush_NoLock();
                return;
            }
        }

        byte[] packet;
        var shared = info.SharedPacket;

        if (shared != null)
        {
            try
            {
                // The offsets of a ragged value travel with its head too: offsets the peer's
                // limits refuse make the property unfit (docs/tensor-ragged.md).
                if (!shared.OffsetsFit(this))
                    throw new ParserLimitException(
                        "The offsets of the ragged property value pass the peer's limits, whatever travels as a head.");

                // What the peer's limits refuse travels as a head: the peer learns the
                // revision and reads the elements it wants (docs/tensor-large.md).
                packet = shared.NeedsHead(this) ? shared.GetHead() : shared.Get();
            }
            catch (Exception ex)
            {
                Global.Log("EpConnection:PropertyModified", LogType.Warning,
                    $"Property `{info.PropertyDef.Name}` could not be composed: {ex.Message}");
                MarkStale(resource, index, unfit: true);
                return;
            }
        }
        else
        {
            packet = ComposeNotification(EpPacketNotification.PropertyModified,
                resource.Instance.Id,
                info.Cursor.Generation.ToByteArray(),
                info.Cursor.Revision,
                info.RecordedAt,
                index,
                info.Value);
        }

        QueueStatePacket(resource, index, packet, respectHighMark: true);
    }

    byte[] ComposeNotification(EpPacketNotification action, params object[] args)
    {
        var composed = Codec.Compose(args, Instance?.Warehouse ?? _serverWarehouse, this);
        var packet = new byte[1 + composed.Length];

        packet[0] = (byte)(0x20 | (byte)action);
        Buffer.BlockCopy(composed, 0, packet, 1, composed.Length);

        return packet;
    }

    /// <summary>
    /// Counts a property notification as outstanding and hands it to the socket. Returns false
    /// when it was not queued; the property is then stale.
    /// </summary>
    bool QueueStatePacket(IResource resource, ushort index, byte[] packet, bool respectHighMark)
    {
        var length = packet.Length;

        lock (_stateDeliveryLock)
        {
            if (respectHighMark && _outstandingStateBytes + length > StateHighMark)
            {
                MarkStale_NoLock(resource, index);
                return false;
            }

            _outstandingStateBytes += length;
        }

        var metrics = _runtimeMetrics;
        if (metrics != null)
        {
            Interlocked.Increment(ref metrics.SentNotifications);
            Interlocked.Increment(ref metrics.SentPropertyModifications);
        }

        // 0: pending, 1: written, 2: not written.
        var outcome = 0;

        SendStatePacket(packet)
            .Then(written =>
            {
                Volatile.Write(ref outcome, written ? 1 : 2);
                StateBytesSettled(length);
                if (!written)
                    MarkStale(resource, index, count: false);
            })
            .Error(ex =>
            {
                Volatile.Write(ref outcome, 2);
                StateBytesSettled(length);
                MarkStale(resource, index, count: false);
            });

        // A refusal by the socket is reported before SendStatePacket returns.
        if (Volatile.Read(ref outcome) == 2)
        {
            CountConflated();
            return false;
        }

        return true;
    }

    /// <summary>
    /// Queues a packet that nothing changes after this call. In plain text the socket keeps the
    /// array itself; on an encrypted connection it keeps the record built from it. Never throws.
    /// </summary>
    AsyncReply<bool> SendStatePacket(byte[] packet)
    {
        try
        {
            lock (_encryptionSendLock)
            {
                if (_outboundProtectionState == OutboundProtectionState.Closed)
                    return new AsyncReply<bool>(false);

                PacketSent?.Invoke(packet);
                Global.Counters["Ep Sent Packets"]++;

                var metrics = _runtimeMetrics;
                if (metrics != null)
                {
                    Interlocked.Add(ref metrics.SentBytes, packet.LongLength);
                    Interlocked.Increment(ref metrics.SentPackets);
                }

                var wire = _outboundProtectionState == OutboundProtectionState.Encrypted
                    ? ComposeEncryptedRecord(packet)
                    : packet;

                return SendOwnedAsync(wire);
            }
        }
        catch (Exception ex)
        {
            var failed = new AsyncReply<bool>();
            failed.TriggerError(ex);
            return failed;
        }
    }

    void StateBytesSettled(int length)
    {
        lock (_stateDeliveryLock)
        {
            _outstandingStateBytes -= length;
            ScheduleStaleFlush_NoLock();
        }
    }

    void MarkStale(IResource resource, ushort index, bool count = true, bool unfit = false)
    {
        lock (_stateDeliveryLock)
            MarkStale_NoLock(resource, index, count, unfit);
    }

    void MarkStale_NoLock(IResource resource, ushort index, bool count = true, bool unfit = false)
    {
        if (_outboundProtectionState == OutboundProtectionState.Closed)
            return;

        if (!_staleProperties.TryGetValue(resource, out var stale))
            _staleProperties.Add(resource, stale = new StaleSet());

        if (stale.Indexes.Add(index))
            _recoverableStale++;

        if (unfit && stale.Unfit.Add(index))
            _recoverableStale--;

        if (count)
            CountConflated();

        ScheduleStaleFlush_NoLock();
    }

    void CountConflated()
    {
        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Increment(ref metrics.ConflatedNotifications);
    }

    /// <summary>
    /// Forgets what is stale for a resource and returns it. An attach or reattach reply carries
    /// the current values, so the properties are live again once it is queued.
    /// </summary>
    HashSet<ushort>? TakeStaleProperties(IResource resource)
    {
        lock (_stateDeliveryLock)
        {
            if (!_staleProperties.TryGetValue(resource, out var stale))
                return null;

            _staleProperties.Remove(resource);
            _recoverableStale -= stale.Indexes.Count - stale.Unfit.Count;
            return stale.Indexes;
        }
    }

    void ClearStaleProperties()
    {
        lock (_stateDeliveryLock)
        {
            _staleProperties.Clear();
            _recoverableStale = 0;
        }
    }

    // The flush runs on the thread pool and never inline: the caller may hold the journal lock
    // of one resource, and the flush takes the lock of each resource it recovers.
    void ScheduleStaleFlush_NoLock()
    {
        if (_staleFlushScheduled
            || _recoverableStale == 0
            || _outstandingStateBytes >= StateLowMark)
            return;

        _staleFlushScheduled = true;
        ThreadPool.QueueUserWorkItem(_ => FlushStaleProperties());
    }

    void FlushStaleProperties()
    {
        var refused = false;

        try
        {
            IResource[] resources;

            lock (_stateDeliveryLock)
            {
                resources = new IResource[_staleProperties.Count];
                _staleProperties.Keys.CopyTo(resources, 0);
            }

            foreach (var resource in resources)
            {
                var instance = resource.Instance;
                if (instance == null || instance.IsDestroyed)
                {
                    TakeStaleProperties(resource);
                    continue;
                }

                // Inside the journal lock the value read is the value of the current revision,
                // and every later modification is raised after this one is queued.
                var stop = instance.SynchronizeJournal(head =>
                {
                    ushort[] indexes;

                    lock (_stateDeliveryLock)
                    {
                        if (!_staleProperties.TryGetValue(resource, out var stale))
                            return false;

                        var recoverable = new List<ushort>(stale.Indexes.Count);

                        foreach (var index in stale.Indexes)
                            if (!stale.Unfit.Contains(index))
                                recoverable.Add(index);

                        indexes = recoverable.ToArray();
                    }

                    foreach (var index in indexes)
                    {
                        lock (_stateDeliveryLock)
                        {
                            // One whole value may take the count far above the low mark; the
                            // rest wait until it has drained again.
                            if (_outstandingStateBytes >= StateLowMark)
                                return true;
                        }

                        if (RecoverStaleProperty(resource, instance, head, index) == StaleRecovery.Refused)
                        {
                            refused = true;
                            return true;
                        }
                    }

                    return false;
                });

                if (stop)
                    break;
            }
        }
        catch (Exception ex)
        {
            Global.Log("EpConnection:StaleProperties", LogType.Warning, ex.Message);
        }
        finally
        {
            lock (_stateDeliveryLock)
            {
                _staleFlushScheduled = false;

                if (refused)
                    ScheduleStaleRetry_NoLock();
                else
                    ScheduleStaleFlush_NoLock();
            }
        }
    }

    enum StaleRecovery
    {
        Sent,
        Dropped,
        Unfit,
        Refused,
    }

    StaleRecovery RecoverStaleProperty(IResource resource, Instance instance, ResourceCursor head, ushort index)
    {
        var property = instance.Definition.GetPropertyDefByIndex(index);

        // A property the peer may no longer read has nothing to recover.
        if (property == null || !IsOperationAllowed(resource, property, ActionType.GetProperty))
        {
            MakeLive(resource, index);
            return StaleRecovery.Dropped;
        }

        if (!instance.TryGetPropertyValue(property.Name, out var value))
        {
            MakeLive(resource, index);
            return StaleRecovery.Dropped;
        }

        var cursor = new ResourceCursor(head.Generation, instance.GetAge(index) ?? head.Revision);
        var recordedAt = instance.GetModificationDate(index) ?? DateTime.UtcNow;

        byte[] packet;

        try
        {
            var shared = SharedPropertyPacket.For(resource, property, value, null, cursor, recordedAt);

            if (shared != null)
            {
                if (!shared.OffsetsFit(this))
                    throw new ParserLimitException(
                        "The offsets of the ragged property value pass the peer's limits, whatever travels as a head.");

                // A whole value the peer's limits refuse is recovered as a head, which always fits.
                packet = shared.NeedsHead(this) ? shared.GetHead() : shared.Get();
            }
            else
            {
                packet = ComposeNotification(EpPacketNotification.PropertyModified,
                    instance.Id,
                    cursor.Generation.ToByteArray(),
                    cursor.Revision,
                    recordedAt,
                    index,
                    value);
            }
        }
        catch (Exception ex)
        {
            // What cannot be composed for this peer stays stale; it is not retried on a timer.
            Global.Log("EpConnection:StaleProperties", LogType.Warning,
                $"Property `{property.Name}` could not be sent whole: {ex.Message}");
            MarkStale(resource, index, count: false, unfit: true);
            return StaleRecovery.Unfit;
        }

        // Live first: a refusal by the socket makes it stale again before the lock is released.
        MakeLive(resource, index);

        return QueueStatePacket(resource, index, packet, respectHighMark: false)
            ? StaleRecovery.Sent
            : StaleRecovery.Refused;
    }

    void MakeLive(IResource resource, ushort index)
    {
        lock (_stateDeliveryLock)
        {
            if (!_staleProperties.TryGetValue(resource, out var stale))
                return;

            if (stale.Indexes.Remove(index) && !stale.Unfit.Remove(index))
                _recoverableStale--;

            if (stale.Indexes.Count == 0)
                _staleProperties.Remove(resource);
        }
    }

    // The socket was full of something that is not state, so no completion of ours will come to
    // start the next flush. Try again shortly, as long as the connection is open.
    void ScheduleStaleRetry_NoLock()
    {
        if (_staleRetryScheduled || _recoverableStale == 0)
            return;

        _staleRetryScheduled = true;

        Task.Delay(StaleRetryMilliseconds).ContinueWith(_ =>
        {
            lock (_stateDeliveryLock)
            {
                _staleRetryScheduled = false;

                if (_outboundProtectionState == OutboundProtectionState.Closed || !IsConnected)
                {
                    _staleProperties.Clear();
                    _recoverableStale = 0;
                    return;
                }

                ScheduleStaleFlush_NoLock();
            }
        });
    }
}
