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
    {
        if (offset == null)
            throw new ArgumentNullException(nameof(offset));
        if (size == null)
            throw new ArgumentNullException(nameof(size));
        if (offset.Length != size.Length)
            throw new ArgumentException("Offset and size differ in rank.");
        if (elementSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(elementSize));

        var chunks = new List<(int[], int[])>();

        foreach (var extent in size)
            if (extent <= 0)
                return chunks;

        var maximumElements = Math.Max(1, maximumBytes / elementSize);

        Split((int[])offset.Clone(), (int[])size.Clone(), 0, maximumElements, chunks);
        return chunks;
    }

    // The box is cut along its first dimension into slabs of whole rows. A single row that is
    // still too large is cut along the next dimension, and so on.
    static void Split(int[] offset, int[] size, int dimension, long maximumElements, List<(int[], int[])> chunks)
    {
        long elements = 1;

        foreach (var extent in size)
            elements *= extent;

        if (elements <= maximumElements || dimension == size.Length)
        {
            chunks.Add(((int[])offset.Clone(), (int[])size.Clone()));
            return;
        }

        long row = 1;

        for (var i = dimension + 1; i < size.Length; i++)
            row *= size[i];

        var start = offset[dimension];
        var extentHere = size[dimension];

        if (row <= maximumElements)
        {
            var rows = (int)Math.Min(maximumElements / row, extentHere);

            for (var done = 0; done < extentHere; done += rows)
            {
                offset[dimension] = start + done;
                size[dimension] = Math.Min(rows, extentHere - done);
                chunks.Add(((int[])offset.Clone(), (int[])size.Clone()));
            }
        }
        else
        {
            size[dimension] = 1;

            for (var i = 0; i < extentHere; i++)
            {
                offset[dimension] = start + i;
                Split(offset, size, dimension + 1, maximumElements, chunks);
            }
        }

        offset[dimension] = start;
        size[dimension] = extentHere;
    }
}
