#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Resource;
using Esiur.Security.Permissions;

namespace Esiur.Protocol;

// Tensors beyond one packet, region writes and regions on reattach
// (docs/tensor-large.md, docs/tensor-region-writes.md, docs/tensor-reattach.md).
partial class EpConnection
{
    /// <summary>
    /// A tensor the node sent without its elements is loaded without being asked for when it is
    /// at most this many bytes. With the default of 0 nothing loads by itself: the property
    /// reads as null until <see cref="EpResource.LoadTensor"/> is called.
    /// </summary>
    public long MaximumTensorSize { get; set; }

    /// <summary>Target size in bytes of a chunk asked for while a tensor loads.</summary>
    public int TensorChunkSize { get; set; } = 1024 * 1024;

    /// <summary>Chunk requests a loading tensor keeps outstanding.</summary>
    public int TensorFetchWindow { get; set; } = 4;

    /// <summary>Boxes in the region delta of one property of a reattach reply.</summary>
    public int MaximumRegionDeltaBoxes { get; set; } = 16;

    /// <summary>
    /// Sends the age of every property with a reattach, and not only of the tensors, so that a
    /// copy that is behind is repaired whatever its type (docs/tensor-reattach.md).
    /// </summary>
    public bool ReattachWithAges { get; set; }

    internal long InlineTensorLimit => _server?.InlineTensorLimit ?? 0;

    /// <summary>
    /// The size of a chunk on this connection: the configured target, and never more than what
    /// either side accepts in one value or in half a packet.
    /// </summary>
    internal long ChunkBytes
    {
        get
        {
            long bytes = Math.Max(TensorChunkSize, 1);

            void Bound(ulong limit, int divisor)
            {
                if (limit > 0 && (long)(limit / (ulong)divisor) < bytes)
                    bytes = (long)(limit / (ulong)divisor);
            }

            var local = ParsingWarehouse?.Configuration.Parser;

            if (local != null)
            {
                Bound(local.MaximumAllocationSize, 1);
                Bound(local.MaximumPacketSize, 2);
            }

            var session = Session;

            if (session != null)
            {
                Bound(session.RemoteMaximumAllocationSize, 1);
                Bound(session.RemoteMaximumPacketSize, 2);
            }

            return Math.Max(bytes, 1);
        }
    }

    // ------------------------------------------------------------------------------------
    // Node: head or inline
    // ------------------------------------------------------------------------------------

    static long TensorBytes(object? value)
    {
        if (value is Tensor tensor)
            return tensor.ByteLength;

        if (value != null && Tensor.IsRectangularArrayType(value.GetType()))
        {
            var element = Tensor.GetElementIdentifier(value.GetType().GetElementType()!);
            return element.HasValue ? ((Array)value).LongLength * Tensor.GetElementSize(element.Value) : 0;
        }

        return 0;
    }

    static TensorHead HeadOf(object value)
    {
        if (value is Tensor tensor)
            return TensorHead.Of(tensor);

        var array = (Array)value;
        var shape = new int[array.Rank];

        for (var i = 0; i < shape.Length; i++)
            shape[i] = array.GetLength(i);

        return new TensorHead(Tensor.GetElementIdentifier(array.GetType().GetElementType()!)!.Value, shape);
    }

    /// <summary>
    /// Decides, for the property values of an attach or reattach reply, which tensors travel
    /// as heads (docs/tensor-large.md, "Node: head or inline"): one that passes the peer's
    /// allocation limit or this node's inline limit, and then the largest ones until the
    /// tensors left inline are at most half of the peer's packet limit.
    /// </summary>
    void ApplyHeads(IList<PropertyValue> values, long alreadyInline = 0)
    {
        var session = Session;
        var allocation = (long)(session?.RemoteMaximumAllocationSize ?? 0);
        var packet = (long)(session?.RemoteMaximumPacketSize ?? 0);
        var inlineLimit = InlineTensorLimit;

        List<(int Index, long Bytes)>? inline = null;
        var total = alreadyInline;

        for (var i = 0; i < values.Count; i++)
        {
            var bytes = TensorBytes(values[i].Value);

            if (bytes == 0)
                continue;

            if ((allocation > 0 && bytes > allocation) || (inlineLimit > 0 && bytes > inlineLimit))
            {
                values[i].Value = HeadOf(values[i].Value);
                continue;
            }

            (inline ??= new()).Add((i, bytes));
            total += bytes;
        }

        if (inline == null || packet <= 0 || total <= packet / 2)
            return;

        // Largest first, and in the order of the reply among equals: List.Sort is not stable.
        inline.Sort((a, b) => a.Bytes != b.Bytes ? b.Bytes.CompareTo(a.Bytes) : a.Index.CompareTo(b.Index));

        foreach (var (index, bytes) in inline)
        {
            values[index].Value = HeadOf(values[index].Value);
            total -= bytes;

            if (total <= packet / 2)
                break;
        }
    }

    /// <summary>
    /// What the fourth argument of a reattach names: the age of the proxy's copy of each
    /// property it lists. Anything that is not such a map is no list at all.
    /// </summary>
    static Dictionary<ushort, ulong>? ReadProxyAges(object? value)
    {
        if (!(value is IDictionary map) || map.Count == 0)
            return null;

        var ages = new Dictionary<ushort, ulong>();

        foreach (DictionaryEntry entry in map)
        {
            try
            {
                ages[Convert.ToUInt16(entry.Key)] = Convert.ToUInt64(entry.Value);
            }
            catch (Exception)
            {
                // An entry that names no property is ignored.
            }
        }

        return ages.Count == 0 ? null : ages;
    }

    // ------------------------------------------------------------------------------------
    // Node: region writes
    // ------------------------------------------------------------------------------------

    void EpRequestSetPropertyRegion(uint callback, PlainTdu tdu)
    {
        // resourceId, index, base (or null), offset, value
        var (_, _, args) = DataDeserializer.LimitedCountListParser(
            tdu.Data, tdu.PayloadOffset, tdu.PayloadLength, Instance.Warehouse, 5);

        if (args.Length < 5)
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError);
            return;
        }

        var rid = Convert.ToUInt32(args[0]);
        var index = Convert.ToUInt16(args[1]);
        var baseAge = args[2] == null ? (ulong?)null : ReadRegionBase(args[2]);
        var offset = ReadRegionOffset(args[3]);
        var elements = args[4] as Tensor;

        this.Socket.Unhold();

        Instance.Warehouse.GetById(rid).Then(r =>
        {
            if (r == null)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            var pt = r.Instance.Definition.GetPropertyDefByIndex(index);

            if (pt == null)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.PropertyNotFound);
                return;
            }

            // A manager that lets a client set a property lets it set a part of it.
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

            if (elements == null)
            {
                SendError(ErrorType.Exception, callback, (ushort)ExceptionCode.RuntimeException,
                    $"Property `{pt.Name}` cannot take a region that is no tensor.");
                return;
            }

            ExecuteRateControlled(callback, rateControlDelay, () =>
            {
                try
                {
                    if (r is IDynamicResource)
                    {
                        if (!(r is IDynamicRegionResource regions))
                        {
                            SendError(ErrorType.Exception, callback, (ushort)ExceptionCode.RuntimeException,
                                $"Property `{pt.Name}` does not accept region writes.");
                            return;
                        }

                        regions.SetResourcePropertyRegionAsync(index, new TensorRegion(offset, elements), baseAge)
                            .Then(revision => SendReply(EpPacketReply.Completed, callback, revision))
                            .Error(x => SendError(x.Type, callback, (ushort)x.Code, x.Message));
                        return;
                    }

                    // The notification of the write is queued inside this call, before the reply.
                    var written = r.Instance.WriteRegion(pt, offset, elements, baseAge, this);
                    SendReply(EpPacketReply.Completed, callback, written);
                }
                catch (AsyncException ex)
                {
                    SendError(ex.Type, callback, (ushort)ex.Code, ex.Message);
                }
                catch (Exception ex)
                {
                    SendError(ErrorType.Exception, callback, (ushort)ExceptionCode.RuntimeException, ex.Message);
                }
            });
        }).Error(ex => SendError(ErrorType.Management, callback, (ushort)ExceptionCode.GeneralFailure, ex.Message));
    }

    // ------------------------------------------------------------------------------------
    // Node: reading a region
    // ------------------------------------------------------------------------------------

    void EpRequestGetPropertyRegion(uint callback, PlainTdu tdu)
    {
        // resourceId, index, offset, size
        var (_, _, args) = DataDeserializer.LimitedCountListParser(
            tdu.Data, tdu.PayloadOffset, tdu.PayloadLength, Instance.Warehouse, 4);

        if (args.Length < 4)
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError);
            return;
        }

        var rid = Convert.ToUInt32(args[0]);
        var index = Convert.ToUInt16(args[1]);
        var offset = ReadRegionOffset(args[2]);
        var size = ReadRegionOffset(args[3]);

        Instance.Warehouse.GetById(rid).Then(r =>
        {
            if (r == null)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ResourceNotFound);
                return;
            }

            bool attached;
            lock (_subscriptionsLock)
                attached = _subscriptions.ContainsKey(r);

            // The ordering a load relies on exists only between a reply and the notifications
            // of the same connection.
            if (!attached)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAttached);
                return;
            }

            var pt = r.Instance.Definition.GetPropertyDefByIndex(index);

            if (pt == null)
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.PropertyNotFound);
                return;
            }

            if (!IsOperationAllowed(r, pt, ActionType.GetProperty))
            {
                SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotAllowed);
                return;
            }

            try
            {
                // A relay that holds only the head asks the node it is attached to.
                if (r is IDynamicRegionResource regions
                    && r is IDynamicResource dynamicResource
                    && dynamicResource.GetResourceProperty(index) is TensorHead)
                {
                    regions.GetResourcePropertyRegionAsync(index, offset, size)
                        .Then(read => SendReply(EpPacketReply.Completed, callback, read.Age, read.Value))
                        .Error(x => SendError(x.Type, callback, (ushort)x.Code, x.Message));
                    return;
                }

                // Queued inside the journal lock, which is what orders the reply against the
                // notifications of the property.
                r.Instance.ReadRegion(pt, offset, size,
                    (age, region) => SendReply(EpPacketReply.Completed, callback, age, region));
            }
            catch (Exception ex)
            {
                SendError(ErrorType.Exception, callback, (ushort)ExceptionCode.RuntimeException, ex.Message);
            }
        }).Error(ex => SendError(ErrorType.Management, callback, (ushort)ExceptionCode.GeneralFailure, ex.Message));
    }

    // ------------------------------------------------------------------------------------
    // Proxy side
    // ------------------------------------------------------------------------------------

    internal AsyncReply<ulong> SendSetPropertyRegion(uint instanceId, ushort index, ulong? baseAge, int[] offset, Tensor value)
    {
        var reply = new AsyncReply<ulong>();

        SendRequest(
                EpPacketRequest.SetPropertyRegion,
                instanceId,
                index,
                baseAge.HasValue ? (object)baseAge.Value : null!,
                SharedPropertyPacket.ToWire(offset),
                value)
            .Then(result =>
            {
                try
                {
                    reply.Trigger(Convert.ToUInt64(result));
                }
                catch (Exception ex)
                {
                    reply.TriggerError(ex);
                }
            })
            .Error(ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>
    /// Reads a region of a tensor property of an attached resource. The answer is handed over
    /// through the queue that orders the notifications of this connection, so the caller sees
    /// it after every modification that precedes it on the wire and before every later one.
    /// </summary>
    internal void SendGetPropertyRegion(
        uint instanceId,
        ushort index,
        int[] offset,
        int[] size,
        Action<ulong, Tensor> completed,
        Action<Exception> failed)
    {
        SendRequest(
                EpPacketRequest.GetPropertyRegion,
                instanceId,
                index,
                SharedPropertyPacket.ToWire(offset),
                SharedPropertyPacket.ToWire(size))
            .Then(result => EnqueueOrdered(() =>
            {
                ulong age;
                Tensor? region;

                try
                {
                    var args = result as object[];
                    age = Convert.ToUInt64(args![0]);
                    region = args[1] as Tensor;
                }
                catch (Exception ex)
                {
                    failed(ex);
                    return;
                }

                if (region == null)
                    failed(new AsyncException(ErrorType.Management, (ushort)ExceptionCode.ParseError,
                        "The reply to a region read carried no tensor."));
                else
                    completed(age, region);
            }))
            .Error(ex => EnqueueOrdered(() => failed(ex)));
    }

    void EnqueueOrdered(Action action)
        => _queue.Add(new AsyncReply<EpResourceQueueItem>(new EpResourceQueueItem(action)), hasResource: false);
}
