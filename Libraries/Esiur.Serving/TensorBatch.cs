using Esiur.Data;

namespace Esiur.Serving;

/// <summary>
/// Joins the tensors of several calls into one batch and cuts a result back into one tensor per
/// call (docs/serving.md, "Two forms"). <see cref="Batcher.ForTensors{TIn, TOut}(Func{Tensor{TIn}, CancellationToken, Tensor{TOut}}, BatcherOptions?)"/>
/// uses <see cref="Join{T}"/> and <see cref="Split{T}"/>; a model with several inputs uses them
/// over a <see cref="Batcher{TInput, TResult}"/> of its own records.
/// </summary>
public static class TensorBatch
{
    /// <summary>
    /// One tensor of all the rows, in order: <c>[sum of the first sizes, ...]</c>. The tensors
    /// agree on the rank and on every size but the first, and have a rank of at least 1. The
    /// elements are copied.
    /// </summary>
    public static Tensor<T> Join<T>(IReadOnlyList<Tensor<T>> tensors) where T : unmanaged
    {
        if (tensors == null)
            throw new ArgumentNullException(nameof(tensors));
        if (tensors.Count == 0)
            throw new ArgumentException("There are no tensors to join.", nameof(tensors));

        var first = CheckJoinable(tensors[0], 0);
        var shape = new int[first.Rank];
        for (var d = 1; d < shape.Length; d++)
            shape[d] = first.Shape[d];

        long rows = 0;
        for (var i = 0; i < tensors.Count; i++)
        {
            var tensor = CheckJoinable(tensors[i], i);

            if (tensor.Rank != first.Rank)
                throw new ArgumentException(
                    $"Tensor {i} has rank {tensor.Rank}; tensor 0 has rank {first.Rank}.", nameof(tensors));

            for (var d = 1; d < shape.Length; d++)
                if (tensor.Shape[d] != shape[d])
                    throw new ArgumentException(
                        $"Tensor {i} has size {tensor.Shape[d]} at dimension {d}; tensor 0 has {shape[d]}.",
                        nameof(tensors));

            rows += tensor.Shape[0];
        }

        if (rows > int.MaxValue)
            throw new ArgumentException("The tensors have more rows than one tensor holds.", nameof(tensors));

        shape[0] = (int)rows;

        long length = rows;
        for (var d = 1; d < shape.Length; d++)
            length *= shape[d];

        if (length > int.MaxValue)
            throw new ArgumentException("The tensors have more elements than one tensor holds.", nameof(tensors));

        var data = new T[length];
        var at = 0;
        foreach (var tensor in tensors)
        {
            tensor.Span.CopyTo(data.AsSpan(at));
            at += tensor.Length;
        }

        return new Tensor<T>(data, shape);
    }

    /// <summary>
    /// One tensor per call: the first <c>rows[0]</c> rows, then the next <c>rows[1]</c>, and so on.
    /// The first size of <paramref name="tensor"/> has to be the sum of <paramref name="rows"/>.
    /// The elements are copied, so that a result which is leased does not keep the rows of every
    /// other caller alive.
    /// </summary>
    public static Tensor<T>[] Split<T>(Tensor<T> tensor, IReadOnlyList<int> rows) where T : unmanaged
    {
        if (tensor == null)
            throw new ArgumentNullException(nameof(tensor));
        if (rows == null)
            throw new ArgumentNullException(nameof(rows));
        if (tensor.Rank == 0)
            throw new ArgumentException("A tensor of rank 0 has no rows to split.", nameof(tensor));

        long total = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i] < 0)
                throw new ArgumentException($"Part {i} has {rows[i]} rows.", nameof(rows));
            total += rows[i];
        }

        if (total != tensor.Shape[0])
            throw new ArgumentException(
                $"The tensor has {tensor.Shape[0]} rows; the parts add up to {total}.", nameof(rows));

        var rowLength = tensor.Shape[0] == 0 ? RowLength(tensor) : tensor.Length / tensor.Shape[0];
        var parts = new Tensor<T>[rows.Count];
        var at = 0;

        for (var i = 0; i < parts.Length; i++)
        {
            var shape = new int[tensor.Rank];
            shape[0] = rows[i];
            for (var d = 1; d < shape.Length; d++)
                shape[d] = tensor.Shape[d];

            var length = rows[i] * rowLength;
            parts[i] = new Tensor<T>(tensor.Span.Slice(at, length).ToArray(), shape);
            at += length;
        }

        return parts;
    }

    /// <summary>
    /// Sequences of different length, each a tensor <c>[n]</c>, as one tensor
    /// <c>[calls, longest]</c> filled with <paramref name="value"/> after the end of each, and a
    /// <c>Bool</c> mask of the same shape, true where there is a value of a sequence.
    /// </summary>
    public static (Tensor<T> Values, Tensor<bool> Mask) Pad<T>(IReadOnlyList<Tensor<T>> tensors, T value)
        where T : unmanaged
    {
        CheckSequences(tensors);

        var longest = 0;
        foreach (var tensor in tensors)
            longest = Math.Max(longest, tensor.Shape[0]);

        if ((long)tensors.Count * longest > int.MaxValue)
            throw new ArgumentException("The sequences pad to more elements than one tensor holds.", nameof(tensors));

        var values = new T[tensors.Count * longest];
        var mask = new bool[values.Length];

        for (var i = 0; i < tensors.Count; i++)
        {
            var row = values.AsSpan(i * longest, longest);
            var length = tensors[i].Shape[0];

            tensors[i].Span.CopyTo(row);
            row.Slice(length).Fill(value);
            mask.AsSpan(i * longest, length).Fill(true);
        }

        return (new Tensor<T>(values, tensors.Count, longest), new Tensor<bool>(mask, tensors.Count, longest));
    }

    /// <summary>
    /// Sequences of different length, each a tensor <c>[n]</c>, as one ragged value
    /// <c>[calls, ~]</c> (docs/tensor-ragged.md). The elements are copied.
    /// </summary>
    public static RaggedTensor<T> ToRagged<T>(IReadOnlyList<Tensor<T>> tensors) where T : unmanaged
    {
        CheckSequences(tensors);

        var offsets = new uint[tensors.Count + 1];
        long total = 0;

        for (var i = 0; i < tensors.Count; i++)
        {
            total += tensors[i].Shape[0];
            if (total > RaggedTensor.LargestOffset || total > int.MaxValue)
                throw new ArgumentException("The sequences hold more elements than a ragged tensor holds.", nameof(tensors));
            offsets[i + 1] = (uint)total;
        }

        var data = new T[total];
        var at = 0;
        foreach (var tensor in tensors)
        {
            tensor.Span.CopyTo(data.AsSpan(at));
            at += tensor.Length;
        }

        return new RaggedTensor<T>(new[] { tensors.Count, RaggedTensor.RaggedSize }, new[] { offsets },
            new Tensor<T>(data, data.Length));
    }

    static Tensor<T> CheckJoinable<T>(Tensor<T> tensor, int index) where T : unmanaged
    {
        if (tensor == null)
            throw new ArgumentException($"Tensor {index} is null.", "tensors");
        if (tensor.Rank == 0)
            throw new ArgumentException($"Tensor {index} has rank 0, and no dimension to join along.", "tensors");
        return tensor;
    }

    static void CheckSequences<T>(IReadOnlyList<Tensor<T>> tensors) where T : unmanaged
    {
        if (tensors == null)
            throw new ArgumentNullException(nameof(tensors));

        for (var i = 0; i < tensors.Count; i++)
        {
            if (tensors[i] == null)
                throw new ArgumentException($"Sequence {i} is null.", nameof(tensors));
            if (tensors[i].Rank != 1)
                throw new ArgumentException($"Sequence {i} has rank {tensors[i].Rank}; a sequence has rank 1.",
                    nameof(tensors));
        }
    }

    static int RowLength<T>(Tensor<T> tensor) where T : unmanaged
    {
        var length = 1;
        for (var d = 1; d < tensor.Rank; d++)
            length *= tensor.Shape[d];
        return length;
    }
}
