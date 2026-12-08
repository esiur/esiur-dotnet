#nullable enable
using System;
using System.Collections.Generic;

namespace Esiur.Data;

/// <summary>
/// Cuts a box of a tensor into the chunks a proxy asks for while it loads the tensor
/// (docs/tensor-large.md, "Chunks"). Every library produces the same chunks for the same box.
/// </summary>
public static class TensorChunks
{
    /// <summary>
    /// The size of a chunk on a connection with these limits (docs/tensor-large.md, "Chunks";
    /// docs/tensor-arguments.md, "Holder: loading a lease"): the target size, and never more
    /// than either side's allocation limit, half of either side's packet limit or, on an
    /// encrypted session, half of either side's encrypted record limit, since a packet above the
    /// record limit fails after it is composed. A limit of 0 is no limit. At least one byte. The
    /// same bound serves property loads and lease loads.
    /// </summary>
    public static long ChunkBytes(
        long chunkSize,
        ulong localAllocation,
        ulong localPacket,
        ulong remoteAllocation,
        ulong remotePacket,
        bool encrypted = false,
        ulong localEncryptedRecord = 0,
        ulong remoteEncryptedRecord = 0)
    {
        var bytes = Math.Max(chunkSize, 1);

        void Bound(ulong limit, ulong divisor)
        {
            if (limit > 0 && limit / divisor < (ulong)bytes)
                bytes = (long)(limit / divisor);
        }

        Bound(localAllocation, 1);
        Bound(localPacket, 2);
        Bound(remoteAllocation, 1);
        Bound(remotePacket, 2);

        if (encrypted)
        {
            Bound(localEncryptedRecord, 2);
            Bound(remoteEncryptedRecord, 2);
        }

        return Math.Max(bytes, 1);
    }

    /// <summary>
    /// The chunks of a whole tensor of <paramref name="shape"/>, in row-major order, each of at
    /// most <paramref name="maximumBytes"/> (and of one element when an element is larger).
    /// </summary>
    public static List<(int[] Offset, int[] Size)> Plan(IReadOnlyList<int> shape, int elementSize, long maximumBytes)
    {
        var size = new int[shape.Count];

        for (var i = 0; i < size.Length; i++)
            size[i] = shape[i];

        return Plan(new int[size.Length], size, elementSize, maximumBytes);
    }

    /// <summary>The chunks of the box of <paramref name="size"/> at <paramref name="offset"/>.</summary>
    public static List<(int[] Offset, int[] Size)> Plan(int[] offset, int[] size, int elementSize, long maximumBytes)
        => new List<(int[] Offset, int[] Size)>(Enumerate(offset, size, elementSize, maximumBytes));

    /// <summary>
    /// The chunks <see cref="Plan(int[], int[], int, long)"/> gives, in the same order, made one
    /// at a time as they are asked for: a load that may run to millions of chunks keeps only the
    /// next one (docs/tensor-arguments.md, "Holder: loading a lease").
    /// </summary>
    public static IEnumerable<(int[] Offset, int[] Size)> Enumerate(int[] offset, int[] size, int elementSize, long maximumBytes)
    {
        if (offset == null)
            throw new ArgumentNullException(nameof(offset));
        if (size == null)
            throw new ArgumentNullException(nameof(size));
        if (offset.Length != size.Length)
            throw new ArgumentException("Offset and size differ in rank.");
        if (elementSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(elementSize));

        foreach (var extent in size)
            if (extent <= 0)
                return Array.Empty<(int[], int[])>();

        var maximumElements = Math.Max(1, maximumBytes / elementSize);

        return Split((int[])offset.Clone(), (int[])size.Clone(), 0, maximumElements);
    }

    // The box is cut along its first dimension into slabs of whole rows. A single row that is
    // still too large is cut along the next dimension, and so on.
    static IEnumerable<(int[], int[])> Split(int[] offset, int[] size, int dimension, long maximumElements)
    {
        long elements = 1;

        foreach (var extent in size)
            elements *= extent;

        if (elements <= maximumElements || dimension == size.Length)
        {
            yield return ((int[])offset.Clone(), (int[])size.Clone());
            yield break;
        }

        long row = 1;

        for (var i = dimension + 1; i < size.Length; i++)
            row *= size[i];

        var start = offset[dimension];
        var extentHere = size[dimension];

        try
        {
            if (row <= maximumElements)
            {
                var rows = (int)Math.Min(maximumElements / row, extentHere);

                for (var done = 0; done < extentHere; done += rows)
                {
                    offset[dimension] = start + done;
                    size[dimension] = Math.Min(rows, extentHere - done);
                    yield return ((int[])offset.Clone(), (int[])size.Clone());
                }
            }
            else
            {
                for (var i = 0; i < extentHere; i++)
                {
                    offset[dimension] = start + i;
                    size[dimension] = 1;

                    foreach (var chunk in Split(offset, size, dimension + 1, maximumElements))
                        yield return chunk;
                }
            }
        }
        finally
        {
            offset[dimension] = start;
            size[dimension] = extentHere;
        }
    }
}
