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
    readonly object value;
    readonly TensorRegion? region;
    readonly ResourceCursor cursor;
    readonly DateTime recordedAt;
    readonly ulong baseAge;
    readonly object sync = new();

    byte[]? packet;

    SharedPropertyPacket(
        IResource resource,
        PropertyDef property,
        object value,
        TensorRegion? region,
        ResourceCursor cursor,
        DateTime recordedAt,
        ulong baseAge)
    {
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
        ulong baseAge = 0)
    {
        if (value == null)
            return null;

        if (region == null && !(value is Tensor) && !Tensor.IsRectangularArrayType(value.GetType()))
            return null;

        return new SharedPropertyPacket(resource, property, value, region, cursor, recordedAt, baseAge);
    }

    /// <summary>Whether the packet is a region update and not a whole value.</summary>
    internal bool IsRegion => region != null;

    /// <summary>Bytes the receiver allocates for the elements.</summary>
    internal long ElementBytes { get; private set; }

    /// <summary>
    /// The packet, composed on the first call. The first call is made while the modification is
    /// being raised, inside the instance's journal lock, so the elements are those of that
    /// revision even when the tensor is changed in place afterwards.
    /// </summary>
    internal byte[] Get()
    {
        lock (sync)
            return packet ??= Compose();
    }

    byte[] Compose()
    {
        var action = region != null
            ? EpPacketNotification.PropertyRegionModified
            : EpPacketNotification.PropertyModified;

        var tensor = region?.Value ?? value as Tensor ?? Tensor.FromArray((Array)value);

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
