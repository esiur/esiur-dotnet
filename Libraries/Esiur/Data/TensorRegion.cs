#nullable enable
using System;
using System.Collections.Generic;

namespace Esiur.Data;

/// <summary>
/// A rectangular part of a tensor: where it starts, one entry per dimension, and its elements,
/// whose shape is the size of the region (docs/tensor-type.md, "Region updates"). It is what a
/// <c>PropertyRegionModified</c> notification carries.
/// </summary>
public sealed class TensorRegion
{
    readonly int[] offset;

    /// <summary>Where the region starts in the whole tensor, one entry per dimension.</summary>
    public IReadOnlyList<int> Offset => offset;

    /// <summary>The elements of the region. Its shape is the size of the region.</summary>
    public Tensor Value { get; }

    internal int[] OffsetArray => offset;

    public TensorRegion(int[] offset, Tensor value)
    {
        if (offset == null)
            throw new ArgumentNullException(nameof(offset));

        Value = value ?? throw new ArgumentNullException(nameof(value));

        if (offset.Length != value.Rank)
            throw new ArgumentException(
                $"An offset of {offset.Length} dimensions does not place {value}.", nameof(offset));

        foreach (var start in offset)
            if (start < 0)
                throw new ArgumentException("An offset cannot be negative.", nameof(offset));

        this.offset = (int[])offset.Clone();
    }

    /// <summary>Whether this region lies inside a tensor and has its element type.</summary>
    public bool FitsInto(Tensor whole)
        => whole != null
            && whole.ElementType == Value.ElementType
            && Fits(whole.ShapeArray, offset, Value.ShapeArray);

    public override string ToString() => $"{Value} at {Tensor.FormatShape(offset)}";

    /// <summary>
    /// Whether a region of <paramref name="size"/> at <paramref name="offset"/> lies inside
    /// <paramref name="shape"/> in every dimension. A region has the rank of its tensor.
    /// </summary>
    internal static bool Fits(IReadOnlyList<int> shape, IReadOnlyList<int>? offset, IReadOnlyList<int>? size)
    {
        if (offset == null || size == null || offset.Count != shape.Count || size.Count != shape.Count)
            return false;

        for (var i = 0; i < shape.Count; i++)
        {
            // Written without a sum, which could overflow.
            if (offset[i] < 0 || size[i] < 0 || size[i] > shape[i] || offset[i] > shape[i] - size[i])
                return false;
        }

        return true;
    }

    /// <summary>The second half of the sentence that says a region does not exist in a tensor.</summary>
    internal static string DescribeMissing(IReadOnlyList<int>? offset, IReadOnlyList<int>? size)
        => $"has no region of size {Format(size)} at offset {Format(offset)}";

    static string Format(IReadOnlyList<int>? values)
        => values == null ? "(none)" : Tensor.FormatShape(values);

    /// <summary>
    /// Walks a region as contiguous runs of the row-major element order, so that a copy between a
    /// tensor and a region of it is a few block copies and not one per element. Dimensions the
    /// region covers whole are merged into the run: a row of a matrix is one run, and so is a
    /// block of whole rows.
    /// </summary>
    internal sealed class Runs
    {
        readonly int[] shape, offset, size;
        readonly int[] index;
        readonly int runDimension;
        readonly int inner;
        bool started, finished;

        /// <summary>Elements in every run.</summary>
        internal int Count { get; }

        /// <summary>Where the current run starts in the whole tensor.</summary>
        internal int WholeStart { get; private set; }

        /// <summary>Where the current run starts in the region.</summary>
        internal int RegionStart { get; private set; }

        /// <summary>The region must already be known to fit the shape.</summary>
        internal Runs(int[] shape, int[] offset, int[] size)
        {
            this.shape = shape;
            this.offset = offset;
            this.size = size;

            var rank = shape.Length;
            var empty = false;

            foreach (var extent in size)
                empty |= extent == 0;

            // The run starts at the last dimension the region does not cover whole.
            runDimension = rank - 1;
            while (runDimension > 0 && offset[runDimension] == 0 && size[runDimension] == shape[runDimension])
                runDimension--;

            inner = 1;
            for (var i = runDimension + 1; i < rank; i++)
                inner *= shape[i];

            Count = rank == 0 ? 1 : size[runDimension] * inner;
            index = new int[Math.Max(runDimension, 0)];
            finished = empty;
            RegionStart = -Count;
        }

        internal bool MoveNext()
        {
            if (finished)
                return false;

            if (started)
            {
                // Advance the position inside the region, last dimension first.
                var dimension = index.Length - 1;

                while (dimension >= 0 && ++index[dimension] == size[dimension])
                    index[dimension--] = 0;

                if (dimension < 0)
                {
                    finished = true;
                    return false;
                }
            }

            started = true;
            RegionStart += Count;

            var start = 0;

            for (var i = 0; i < index.Length; i++)
                start = start * shape[i] + offset[i] + index[i];

            if (shape.Length > 0)
                start = (start * shape[runDimension] + offset[runDimension]) * inner;

            WholeStart = start;
            return true;
        }
    }
}
