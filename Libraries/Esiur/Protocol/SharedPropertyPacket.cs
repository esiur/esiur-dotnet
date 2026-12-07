#nullable enable
using System;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Resource;

namespace Esiur.Protocol;

/// <summary>
/// The notification of a property modification whose value is a tensor or a region of one
/// (docs/tensor-type.md, "Composing once"). Its bytes are the same on every connection: the
/// resource id is the node's instance id, the cursor, time and index are shared, and a tensor
/// holds nothing that is relative to a connection. So the packet is composed once, on first use,
/// straight into a buffer of its final size, and every connection queues that same buffer.
/// The buffer is never changed after it is composed.
/// </summary>
internal sealed class SharedPropertyPacket
{
    readonly IResource resource;
    readonly PropertyDef property;
    readonly object? value;
    readonly TensorRegion? region;
    readonly ResourceCursor cursor;
    readonly DateTime recordedAt;
    readonly ulong baseAge;
    readonly TensorHead? head;
    readonly int[]? regionOffset;
    readonly object sync = new();

    byte[]? packet;
    byte[]? headPacket;

    SharedPropertyPacket(
        IResource resource,
        PropertyDef property,
        object? value,
        TensorRegion? region,
        ResourceCursor cursor,
        DateTime recordedAt,
        ulong baseAge,
        TensorHead? head,
        int[]? regionOffset)
    {
        this.head = head;
        this.regionOffset = regionOffset;
        this.resource = resource;
        this.property = property;
        this.value = value;
        this.region = region;
        this.cursor = cursor;
        this.recordedAt = recordedAt;
        this.baseAge = baseAge;
    }

    /// <summary>
    /// A shared packet for a modification whose value is a tensor, a rectangular array or a
    /// region; null for every other value, which is composed for each connection because it may
    /// hold a resource reference. <paramref name="baseAge"/> is the age the property had
    /// before a region update; a whole value does not use it.
    /// </summary>
    internal static SharedPropertyPacket? For(
        IResource resource,
        PropertyDef property,
        object? value,
        TensorRegion? region,
        ResourceCursor cursor,
        DateTime recordedAt,
        ulong baseAge = 0,
        TensorHead? head = null,
        int[]? regionOffset = null)
    {
        // A relay passes on what it received without elements.
        if (head == null && value is TensorHead held)
        {
            head = held;
            regionOffset = null;
        }

        if (head != null)
            return new SharedPropertyPacket(resource, property, null, null, cursor, recordedAt, baseAge, head, regionOffset);

        if (region == null && (value == null || (!(value is Tensor) && !Tensor.IsRectangularArrayType(value.GetType()))))
            return null;

        return new SharedPropertyPacket(resource, property, value, region, cursor, recordedAt, baseAge, null, null);
    }

    /// <summary>Whether the packet is a region update and not a whole value.</summary>
    internal bool IsRegion => region != null || regionOffset != null;

    /// <summary>Whether there are no elements to send: this node holds a head itself.</summary>
    internal bool HeadOnly => head != null;

    /// <summary>Bytes of the elements, known without composing anything.</summary>
    long PayloadBytes
    {
        get
        {
            if (region != null)
                return region.Value.ByteLength;

            if (value is Tensor tensor)
                return tensor.ByteLength;

            if (value is Array array)
            {
                var element = Tensor.GetElementIdentifier(array.GetType().GetElementType()!);
                return element.HasValue ? array.LongLength * Tensor.GetElementSize(element.Value) : 0;
            }

            return 0;
        }
    }

    /// <summary>
    /// Whether a connection receives the head and not the elements: this node holds no
    /// elements, or the elements pass the node's inline limit or what the peer advertised
    /// (docs/tensor-large.md, "Node: head or inline").
    /// </summary>
    internal bool NeedsHead(EpConnection connection)
    {
        if (head != null)
            return true;

        var bytes = PayloadBytes;

        // A tensor without elements has no head, and always fits.
        if (bytes == 0)
            return false;

        var inlineLimit = connection.InlineTensorLimit;
        if (inlineLimit > 0 && bytes > inlineLimit)
            return true;

        if (bytes > int.MaxValue - 4096)
            return true;

        var session = connection.Session;
        if (session == null)
            return false;

        var allocationLimit = session.RemoteMaximumAllocationSize;
        if (allocationLimit > 0 && (ulong)bytes > allocationLimit)
            return true;

        var packetLimit = session.RemoteMaximumPacketSize;
        if (packetLimit > 0 && (ulong)bytes + 4096 > packetLimit)
            return (ulong)Get().LongLength - 1 > packetLimit;

        return false;
    }

    /// <summary>
    /// The same notification with a head in place of the elements (docs/tensor-large.md), for a
    /// peer whose limits the elements pass. Composed on first use; the same on every connection.
    /// </summary>
    internal byte[] GetHead()
    {
        lock (sync)
        {
            if (headPacket != null)
                return headPacket;

            var tensor = region?.Value ?? value as Tensor;
            var descriptor = head
                ?? (tensor != null
                    ? TensorHead.Of(tensor)
                    : new TensorHead(
                        Tensor.GetElementIdentifier(value!.GetType().GetElementType()!)!.Value,
                        ShapeOf((Array)value)));

            var offset = region?.OffsetArray ?? regionOffset;
            var id = resource.Instance.Id;
            var generation = cursor.Generation.ToByteArray();

            var items = offset != null
                ? new object[] { id, generation, cursor.Revision, recordedAt, property.Index, baseAge, ToWire(offset) }
                : new object[] { id, generation, cursor.Revision, recordedAt, property.Index };

            var prefix = DataSerializer.DynamicArrayComposer(items, resource.Instance.Warehouse, null);
            var tdu = DataSerializer.TensorHeadComposer(descriptor, null).Composed;

            var listLength = (ulong)prefix.Length + (ulong)tdu.Length;
            var composed = new byte[1 + Tdu.HeaderSize(listLength) + (int)listLength];
            var position = 0;

            composed[position++] = (byte)(0x20 | (byte)(offset != null
                ? EpPacketNotification.PropertyRegionModified
                : EpPacketNotification.PropertyModified));
            position += Tdu.WriteHeader(composed, position, TduIdentifier.List, listLength);

            Buffer.BlockCopy(prefix, 0, composed, position, prefix.Length);
            position += prefix.Length;
            Buffer.BlockCopy(tdu, 0, composed, position, tdu.Length);

            return headPacket = composed;
        }
    }

    static int[] ShapeOf(Array array)
    {
        var shape = new int[array.Rank];

        for (var i = 0; i < shape.Length; i++)
            shape[i] = array.GetLength(i);

        return shape;
    }

    /// <summary>Bytes the receiver allocates for the elements.</summary>
    internal long ElementBytes { get; private set; }

    /// <summary>
    /// The packet, composed on the first call. The first call is made while the modification is
    /// being raised, inside the instance's journal lock, so the elements are those of that
    /// revision even when the tensor is changed in place afterwards.
    /// </summary>
    internal byte[] Get()
    {
        if (head != null)
            return GetHead();

        lock (sync)
            return packet ??= Compose();
    }

    byte[] Compose()
    {
        var action = region != null
            ? EpPacketNotification.PropertyRegionModified
            : EpPacketNotification.PropertyModified;

        var tensor = region?.Value ?? value as Tensor ?? Tensor.FromArray((Array)value!);

        var id = resource.Instance.Id;
        var generation = cursor.Generation.ToByteArray();

        var head = region != null
            ? new object[] { id, generation, cursor.Revision, recordedAt, property.Index, baseAge, ToWire(region.OffsetArray) }
            : new object[] { id, generation, cursor.Revision, recordedAt, property.Index };

        var composed = Compose(action, head, tensor, resource.Instance.Warehouse, out var elementBytes, out _);
        ElementBytes = elementBytes;

        return composed;
    }

    /// <summary>
    /// Composes a notification whose arguments are <paramref name="head"/> followed by one tensor.
    /// The result equals what the general composer gives for the same arguments; the difference
    /// is that the elements are copied once, from the tensor into their place in the packet.
    /// </summary>
    internal static byte[] Compose(
        EpPacketNotification action,
        object[] head,
        Tensor tensor,
        Warehouse warehouse,
        out long elementBytes,
        out int elementOffset)
    {
        var prefix = DataSerializer.DynamicArrayComposer(head, warehouse, null);
        var metadata = TruTensor.ForValue(tensor).Compose(null);

        elementBytes = tensor.ByteLength;

        var tensorLength = (ulong)metadata.Length + (ulong)elementBytes;
        var tensorHeader = Tdu.HeaderSize(tensorLength);
        var listLength = (ulong)prefix.Length + (ulong)tensorHeader + tensorLength;
        var listHeader = Tdu.HeaderSize(listLength);
        var total = 1UL + (ulong)listHeader + listLength;

        if (total > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(tensor), "The value is too large for one packet.");

        var composed = new byte[(int)total];
        var position = 0;

        composed[position++] = (byte)(0x20 | (byte)action);
        position += Tdu.WriteHeader(composed, position, TduIdentifier.List, listLength);

        Buffer.BlockCopy(prefix, 0, composed, position, prefix.Length);
        position += prefix.Length;

        position += Tdu.WriteHeader(composed, position, TduIdentifier.Typed, tensorLength);

        Buffer.BlockCopy(metadata, 0, composed, position, metadata.Length);
        position += metadata.Length;

        elementOffset = position;
        tensor.CopyBytesTo(composed.AsSpan(position, (int)elementBytes));

        return composed;
    }

    /// <summary>An offset as it is sent: a list of UInt32, one entry per dimension.</summary>
    internal static uint[] ToWire(int[] offset)
    {
        var wire = new uint[offset.Length];

        for (var i = 0; i < wire.Length; i++)
            wire[i] = (uint)offset[i];

        return wire;
    }

    /// <summary>
    /// Whether the peer of a connection accepts this packet: its packet limit and the limit on
    /// what one value may make it allocate. Both are advertised by the peer; zero means no limit.
    /// </summary>
    internal bool FitsPeer(EpConnection connection)
    {
        if (head != null)
            return true;

        var composed = Get();
        var session = connection.Session;

        if (session == null)
            return true;

        var packetLimit = session.RemoteMaximumPacketSize;
        if (packetLimit > 0 && (ulong)composed.LongLength - 1 > packetLimit)
            return false;

        var allocationLimit = session.RemoteMaximumAllocationSize;
        return allocationLimit == 0 || (ulong)ElementBytes <= allocationLimit;
    }
}
