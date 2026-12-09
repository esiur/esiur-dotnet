#nullable enable
using Esiur.Resource;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Esiur.Data;

/// <summary>
/// A ragged tensor (docs/tensor-ragged.md): a batch of rows of different length as one value. Its
/// shape has a size for each uniform dimension and <see cref="RaggedSize"/> for each ragged one;
/// dimension 0, the row count, is never ragged. The elements of all rows are concatenated in
/// row-major order in <see cref="Values"/>, the <b>values tensor</b>, whose first size is the
/// number of items at the last ragged dimension and whose other sizes are the dimensions after
/// it. Each ragged dimension <c>d</c> has an offset list: item <c>i</c> of the dimension before it
/// holds the entries <c>offsets[i]</c> to <c>offsets[i + 1]</c> of <c>d</c>. This is the layout of
/// Arrow's list arrays, TensorFlow's <c>RaggedTensor</c> and <c>torch.nested</c> (jagged).
/// <para>
/// On the wire it is a <c>Typed</c> TDU whose descriptor is its <see cref="TruRagged"/>, followed
/// by the offsets of each ragged dimension, outermost first, and then the elements, little-endian
/// with no padding. Use <see cref="RaggedTensor{T}"/>; this base lets the codec handle a ragged
/// value without knowing its element type.
/// </para>
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(RaggedTensorJsonConverter))]
public abstract class RaggedTensor
{
    /// <summary>
    /// The size that marks a ragged dimension in <see cref="Shape"/>, and in a
    /// <c>TensorShapeAttribute</c>: <c>int.MinValue</c>.
    /// </summary>
    public const int RaggedSize = int.MinValue;

    /// <summary>The largest offset: <c>0xFFFFFFFF</c> would be the free size as the values tensor's first.</summary>
    public const uint LargestOffset = 0xFFFFFFFE;

    internal const string NotStoredMessage = "The bytes are not a stored ragged tensor.";

    readonly int[] shape;
    readonly uint[][] offsets;

    private protected RaggedTensor(int[] shape, uint[][] offsets)
    {
        this.shape = shape;
        this.offsets = offsets;
    }

    /// <summary>The wire identifier of the element type.</summary>
    public abstract TruIdentifier ElementType { get; }

    /// <summary>The CLR type of one element.</summary>
    public abstract Type ElementClrType { get; }

    /// <summary>The shape: a size per uniform dimension, <see cref="RaggedSize"/> per ragged one.</summary>
    public IReadOnlyList<int> Shape => shape;

    internal int[] ShapeArray => shape;

    /// <summary>
    /// One offset list per ragged dimension, outermost first. The arrays are the value's own;
    /// changing one breaks the value.
    /// </summary>
    public uint[][] Offsets => offsets;

    /// <summary>The elements as a tensor: its first size is the item count at the last ragged dimension.</summary>
    public Tensor Values => ValuesCore;

    private protected abstract Tensor ValuesCore { get; }

    /// <summary>Number of dimensions.</summary>
    public int Rank => shape.Length;

    /// <summary>Number of rows: the size of dimension 0.</summary>
    public int RowCount => shape[0];

    /// <summary>The descriptor of this value: its element type and its shape, every size fixed or ragged.</summary>
    public TruRagged Descriptor => TruRagged.ForShape(ElementType, shape);

    /// <summary>Bytes of the offsets as they travel: 4 per entry, every list together.</summary>
    public long OffsetBytes
    {
        get
        {
            long entries = 0;
            foreach (var list in offsets)
                entries += list.Length;
            return entries * 4;
        }
    }

    /// <summary>Bytes of the elements as they travel: those of the values tensor.</summary>
    public long ElementBytes => Values.ByteLength;

    /// <summary>The content length as it travels: the offset bytes and the element bytes.</summary>
    public long ContentLength => OffsetBytes + ElementBytes;

    /// <summary>
    /// Writes the content as it travels (docs/tensor-ragged.md, "Value"): every offset list,
    /// outermost first, then the elements, little-endian with no padding.
    /// </summary>
    internal void WriteContent(Span<byte> destination)
    {
        var at = WriteOffsets(offsets, destination);
        Values.CopyBytesTo(destination.Slice(at));
    }

    /// <summary>Writes offset lists little-endian and returns the bytes written.</summary>
    internal static int WriteOffsets(uint[][] offsets, Span<byte> destination)
    {
        var at = 0;

        foreach (var list in offsets)
        {
            var bytes = MemoryMarshal.AsBytes(list.AsSpan());
            bytes.CopyTo(destination.Slice(at));

            if (!BitConverter.IsLittleEndian)
                Tensor.SwapElements(destination.Slice(at, bytes.Length), 4);

            at += bytes.Length;
        }

        return at;
    }

    /// <summary><c>Ragged&lt;Int32&gt;[2,~]</c>: the element type and the shape, as the descriptor prints them.</summary>
    public override string ToString() => Describe(ElementType, shape);

    internal static string Describe(TruIdentifier element, IReadOnlyList<int> shape)
    {
        var parts = new string[shape.Count];
        for (var i = 0; i < parts.Length; i++)
            parts[i] = shape[i] == RaggedSize ? "~" : shape[i].ToString();
        return $"Ragged<{element}>[{string.Join(",", parts)}]";
    }

    /// <summary>
    /// How a region message names the value: <c>Ragged&lt;Int32&gt;[2,~] with values Tensor&lt;Int32&gt;[4]</c>
    /// (docs/tensor-ragged.md, "Region requests and notifications").
    /// </summary>
    public string DescribeWithValues() => $"{this} with values {Values}";

    /// <summary>
    /// Copies a region of the values tensor: <paramref name="offset"/> and <paramref name="size"/>
    /// have the rank of the values tensor. A region never changes the offsets.
    /// </summary>
    public Tensor CopyRegion(int[] offset, int[] size)
    {
        if (!TensorRegion.Fits(Values.ShapeArray, offset, size))
            throw new ArgumentException($"{DescribeWithValues()} {TensorRegion.DescribeMissing(offset, size)}.");

        return Values.CopyRegion(offset, size);
    }

    /// <summary>
    /// Assigns a region of the values tensor in place. The region has the element type and the
    /// rank of the values tensor and lies inside it; the offsets never change.
    /// </summary>
    public void AssignRegion(TensorRegion region)
    {
        if (region == null)
            throw new ArgumentNullException(nameof(region));

        if (region.Value.ElementType != ElementType)
            throw new ArgumentException(
                $"{DescribeWithValues()} cannot take a region of {region.Value.ElementType}: " +
                "the element type of a tensor is never converted.", nameof(region));

        if (!TensorRegion.Fits(Values.ShapeArray, region.OffsetArray, region.Value.ShapeArray))
            throw new ArgumentException(
                $"{DescribeWithValues()} {TensorRegion.DescribeMissing(region.Offset, region.Value.Shape)}.", nameof(region));

        Values.AssignRegion(region);
    }

    /// <summary>
    /// The rows <paramref name="first"/> to <paramref name="first"/> + <paramref name="count"/>
    /// as a ragged value of their own, with the offsets rebased to 0 and the elements copied. The
    /// rows of dimension 0 are one contiguous run of the values tensor, whatever the nesting.
    /// </summary>
    public RaggedTensor Rows(int first, int count)
    {
        if (first < 0 || count < 0 || (long)first + count > RowCount)
            throw new ArgumentOutOfRangeException(
                nameof(first), $"{this} has {RowCount} rows; there are no {count} rows from row {first}.");

        var region = RowsRegion(shape, offsets, first, count);
        var rowShape = (int[])shape.Clone();
        rowShape[0] = count;

        return Create(ElementType, rowShape, region.Offsets, Values.CopyRegion(region.Offset, region.Size));
    }

    /// <summary>
    /// The same rows over other elements: a value with these offsets whose values tensor is
    /// <paramref name="values"/>. Nothing is copied; a region update makes a new object this way,
    /// so that code comparing references sees a change.
    /// </summary>
    internal RaggedTensor WithValues(Tensor values)
    {
        if (values == null || values.ElementType != ElementType || !SameShape(values.ShapeArray, Values.ShapeArray))
            throw new ArgumentException($"{DescribeWithValues()} cannot take the values {values}.");

        return Create(ElementType, (int[])shape.Clone(), offsets, values);
    }

    /// <summary>
    /// The ragged value of a head whose values tensor has been read: the head's descriptor and
    /// offsets over <paramref name="values"/>, which has the values tensor's shape.
    /// </summary>
    internal static RaggedTensor OfHead(RaggedHead head, Tensor values)
    {
        var expected = CheckParts(head.Descriptor, head.Offsets);

        if (values == null || values.ElementType != head.Descriptor.ElementType || !SameShape(expected, values.ShapeArray))
            throw new ArgumentException($"{head.Descriptor} with these offsets has no values {values}.");

        return Create(values.ElementType, head.Shape, head.Offsets, values);
    }

    /// <summary>A copy of the whole value, offsets and elements, that shares nothing with this one.</summary>
    public RaggedTensor Copy()
    {
        var lists = new uint[offsets.Length][];
        for (var i = 0; i < lists.Length; i++)
            lists[i] = (uint[])offsets[i].Clone();

        var values = Values.CopyRegion(new int[Values.Rank], Values.ShapeArray);
        return Create(ElementType, (int[])shape.Clone(), lists, values);
    }

    static bool SameShape(int[] a, int[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i])
                return false;
        return true;
    }

    // ---- the stored form ----------------------------------------------------------------------

    /// <summary>
    /// The value as one binary value: its descriptor, its offsets and its elements, the bytes a
    /// connection sends for it (docs/tensor-ragged.md, "Stored form"). <see cref="Parse"/> reads it back.
    /// </summary>
    public byte[] Compose() => DataSerializer.RaggedComposer(this, null, null).Composed;

    /// <summary>
    /// Reads a ragged tensor from the bytes <see cref="Compose"/> gives: exactly one ragged value
    /// with a fixed descriptor that fills the array. Anything else is refused with
    /// <c>The bytes are not a stored ragged tensor.</c>
    /// </summary>
    public static RaggedTensor Parse(byte[] data)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));

        try
        {
            if (data.Length > 0)
            {
                var tdu = ParsedTdu.ParseSync(data, 0, (uint)data.Length, null);

                if (tdu.Class == TduClass.Typed
                    && tdu.Identifier == TduIdentifier.Typed
                    && tdu.Metadata is TruRagged descriptor
                    && descriptor.IsFixed
                    && tdu.TotalLength == (ulong)data.Length)
                    return ParseContent(descriptor, tdu.Data, tdu.PayloadOffset, tdu.PayloadLength, null);
            }
        }
        catch (Exception exception) when (!(exception is OutOfMemoryException))
        {
            throw new FormatException(NotStoredMessage, exception);
        }

        throw new FormatException(NotStoredMessage);
    }

    // ---- building -----------------------------------------------------------------------------

    /// <summary>
    /// A ragged tensor from its parts: a shape with <see cref="RaggedSize"/> for each ragged
    /// dimension, one offset list per ragged dimension, and the values tensor the offsets give.
    /// The parts are checked by the rules of docs/tensor-ragged.md ("Validation of a value") and
    /// not copied.
    /// </summary>
    public static RaggedTensor FromParts(int[] shape, uint[][] offsets, Tensor values)
    {
        if (values == null)
            throw new ArgumentNullException(nameof(values));

        var descriptor = DescriptorOf(values.ElementType, shape);
        var valuesShape = CheckParts(descriptor, offsets);

        if (!SameShape(valuesShape, values.ShapeArray))
            throw new ArgumentException(
                $"{descriptor} with these offsets has the values Tensor<{values.ElementType}>{Tensor.FormatShape(valuesShape)}; received {values}.",
                nameof(values));

        return Create(values.ElementType, (int[])shape.Clone(), CopyLists(offsets), values);
    }

    static uint[][] CopyLists(uint[][] offsets)
    {
        var lists = new uint[offsets.Length][];
        for (var i = 0; i < lists.Length; i++)
            lists[i] = (uint[])offsets[i].Clone();
        return lists;
    }

    /// <summary>The descriptor of a value's shape, with the messages of the descriptor.</summary>
    internal static TruRagged DescriptorOf(TruIdentifier element, int[] shape)
    {
        if (shape == null)
            throw new ArgumentNullException(nameof(shape));

        foreach (var size in shape)
            if (size < 0 && size != RaggedSize)
                throw new ArgumentException("The shape of a ragged tensor value cannot have a free size.", nameof(shape));

        return TruRagged.ForShape(element, shape);
    }

    /// <summary>
    /// Checks offset lists against a fixed descriptor by the counting rule of "Value" and rule 3 of
    /// "Validation of a value": one list per ragged dimension, each of the count before it plus one
    /// entries, starting at 0, never decreasing, at most <see cref="LargestOffset"/>. Returns the
    /// shape of the values tensor.
    /// </summary>
    internal static int[] CheckParts(TruRagged descriptor, uint[][] offsets)
    {
        if (offsets == null)
            throw new ArgumentNullException(nameof(offsets));

        var ragged = descriptor.RaggedDimensions;

        if (offsets.Length != ragged.Length)
            throw new ArgumentException(
                $"{descriptor} has {ragged.Length} ragged dimensions; {offsets.Length} offset lists are given.", nameof(offsets));

        long count = 1;
        var next = 0;
        var lastRagged = 0;

        for (var dimension = 0; dimension < descriptor.Rank; dimension++)
        {
            var size = descriptor.Sizes[dimension];

            if (size != TruRagged.RaggedSize)
            {
                count = checked(count * size);
                continue;
            }

            var list = offsets[next++] ?? throw new ArgumentNullException(nameof(offsets));

            if (list.Length != count + 1)
                throw new ArgumentException(
                    $"{descriptor} needs {count + 1} offsets for dimension {dimension}; {list.Length} are given.", nameof(offsets));

            var error = CheckOffsets(dimension, list, 0, list.Length, out var last);
            if (error != null)
                throw new ArgumentException(error, nameof(offsets));

            count = last;
            lastRagged = dimension;
        }

        var valuesShape = new int[descriptor.Rank - lastRagged];
        var lastList = offsets[offsets.Length - 1];

        if (lastList[lastList.Length - 1] > int.MaxValue)
            throw new ArgumentException($"{descriptor} has more items than a tensor holds here.", nameof(offsets));

        valuesShape[0] = (int)lastList[lastList.Length - 1];

        for (var i = 1; i < valuesShape.Length; i++)
            valuesShape[i] = checked((int)descriptor.Sizes[lastRagged + i]);

        return valuesShape;
    }

    /// <summary>
    /// Rule 3 of "Validation of a value", after the count: the list starts at 0, never decreases
    /// and stays at or below <see cref="LargestOffset"/>, entry by entry. Returns the message of
    /// the first entry that breaks it, or null, and the last offset.
    /// </summary>
    static string? CheckOffsets(int dimension, uint[] list, int start, int entries, out uint last)
    {
        last = 0;
        var first = list[start];

        if (first != 0)
            return $"Offsets of dimension {dimension} start at {first}, not 0.";

        uint previous = 0;

        for (var entry = 1; entry < entries; entry++)
        {
            var offset = list[start + entry];

            if (offset < previous)
                return $"Offsets of dimension {dimension} decrease at entry {entry}: {offset} after {previous}.";

            if (offset > LargestOffset)
                return $"Offsets of dimension {dimension} reach {offset} at entry {entry}; an offset is at most {LargestOffset}.";

            previous = offset;
        }

        last = previous;
        return null;
    }

    internal static RaggedTensor Create(TruIdentifier element, int[] shape, uint[][] offsets, Tensor values) => element switch
    {
        TruIdentifier.Bool => new RaggedTensor<bool>(shape, offsets, (Tensor<bool>)values, true),
        TruIdentifier.UInt8 => new RaggedTensor<byte>(shape, offsets, (Tensor<byte>)values, true),
        TruIdentifier.Int8 => new RaggedTensor<sbyte>(shape, offsets, (Tensor<sbyte>)values, true),
        TruIdentifier.UInt16 => new RaggedTensor<ushort>(shape, offsets, (Tensor<ushort>)values, true),
        TruIdentifier.Int16 => new RaggedTensor<short>(shape, offsets, (Tensor<short>)values, true),
        TruIdentifier.UInt32 => new RaggedTensor<uint>(shape, offsets, (Tensor<uint>)values, true),
        TruIdentifier.Int32 => new RaggedTensor<int>(shape, offsets, (Tensor<int>)values, true),
        TruIdentifier.Float32 => new RaggedTensor<float>(shape, offsets, (Tensor<float>)values, true),
        TruIdentifier.UInt64 => new RaggedTensor<ulong>(shape, offsets, (Tensor<ulong>)values, true),
        TruIdentifier.Int64 => new RaggedTensor<long>(shape, offsets, (Tensor<long>)values, true),
        TruIdentifier.Float64 => new RaggedTensor<double>(shape, offsets, (Tensor<double>)values, true),
        TruIdentifier.Float16 => new RaggedTensor<Float16>(shape, offsets, (Tensor<Float16>)values, true),
        TruIdentifier.BFloat16 => new RaggedTensor<BFloat16>(shape, offsets, (Tensor<BFloat16>)values, true),
        TruIdentifier.Float8E4M3 => new RaggedTensor<Float8E4M3>(shape, offsets, (Tensor<Float8E4M3>)values, true),
        TruIdentifier.Float8E5M2 => new RaggedTensor<Float8E5M2>(shape, offsets, (Tensor<Float8E5M2>)values, true),
        _ => throw new ArgumentException($"{element} is not a tensor element type.", nameof(element)),
    };

    /// <summary>
    /// The <see cref="RaggedTensor{T}"/> type that carries an element type, or null when it is not
    /// one. Closed generic types are spelled out so that a parse does not build one by reflection.
    /// </summary>
    public static Type? GetRaggedClrType(TruIdentifier element) => element switch
    {
        TruIdentifier.Bool => typeof(RaggedTensor<bool>),
        TruIdentifier.UInt8 => typeof(RaggedTensor<byte>),
        TruIdentifier.Int8 => typeof(RaggedTensor<sbyte>),
        TruIdentifier.UInt16 => typeof(RaggedTensor<ushort>),
        TruIdentifier.Int16 => typeof(RaggedTensor<short>),
        TruIdentifier.UInt32 => typeof(RaggedTensor<uint>),
        TruIdentifier.Int32 => typeof(RaggedTensor<int>),
        TruIdentifier.Float32 => typeof(RaggedTensor<float>),
        TruIdentifier.UInt64 => typeof(RaggedTensor<ulong>),
        TruIdentifier.Int64 => typeof(RaggedTensor<long>),
        TruIdentifier.Float64 => typeof(RaggedTensor<double>),
        TruIdentifier.Float16 => typeof(RaggedTensor<Float16>),
        TruIdentifier.BFloat16 => typeof(RaggedTensor<BFloat16>),
        TruIdentifier.Float8E4M3 => typeof(RaggedTensor<Float8E4M3>),
        TruIdentifier.Float8E5M2 => typeof(RaggedTensor<Float8E5M2>),
        _ => null,
    };

    // ---- reading the content ------------------------------------------------------------------

    static ulong Add(ulong a, ulong b) => a > ulong.MaxValue - b ? ulong.MaxValue : a + b;

    static ulong Multiply(ulong a, ulong b)
    {
        if (a == 0 || b == 0)
            return 0;
        return a > ulong.MaxValue / b ? ulong.MaxValue : a * b;
    }

    static uint ReadUInt32(byte[] data, ulong at)
        => (uint)(data[at] | data[at + 1] << 8 | data[at + 2] << 16 | data[at + 3] << 24);

    /// <summary>Where the offset lists lie in a content, the bytes they take and the element count.</summary>
    readonly struct OffsetLists
    {
        public readonly List<(ulong At, int Entries)> Lists;
        public readonly ulong Position;
        public readonly ulong Elements;
        public readonly uint ValuesFirst;
        public readonly int LastRagged;

        public OffsetLists(List<(ulong, int)> lists, ulong position, ulong elements, uint valuesFirst, int lastRagged)
        {
            Lists = lists;
            Position = position;
            Elements = elements;
            ValuesFirst = valuesFirst;
            LastRagged = lastRagged;
        }
    }

    /// <summary>
    /// Reads the offsets of a ragged content by rule 3 of "Validation of a value" (their count,
    /// then entry by entry), from a fixed descriptor. Every count is computed in unsigned 64 bits
    /// and saturates, so a hostile shape cannot overflow it and a message prints the saturated value.
    /// </summary>
    static OffsetLists ReadOffsetLists(TruRagged descriptor, byte[] data, ulong start, ulong length)
    {
        var lists = new List<(ulong, int)>();
        ulong position = 0;
        ulong count = 1;
        uint valuesFirst = 0;
        var lastRagged = -1;

        for (var dimension = 0; dimension < descriptor.Rank; dimension++)
        {
            var size = descriptor.Sizes[dimension];

            if (size != TruRagged.RaggedSize)
            {
                count = Multiply(count, size);
                continue;
            }

            // 3. The offsets of this dimension: their count, then entry by entry.
            var needed = Add(count, 1);
            var fit = (length - position) / 4;

            if (needed > fit)
                throw new ParserLimitException(
                    $"{descriptor} needs {needed} offsets for dimension {dimension}; {fit} fit in the rest of the content.");

            var entries = (int)needed;
            var at = position;
            var first = ReadUInt32(data, start + at);

            if (first != 0)
                throw new ParserLimitException($"Offsets of dimension {dimension} start at {first}, not 0.");

            uint previous = 0;

            for (var entry = 1; entry < entries; entry++)
            {
                var offset = ReadUInt32(data, start + at + (ulong)entry * 4);

                if (offset < previous)
                    throw new ParserLimitException(
                        $"Offsets of dimension {dimension} decrease at entry {entry}: {offset} after {previous}.");

                if (offset > LargestOffset)
                    throw new ParserLimitException(
                        $"Offsets of dimension {dimension} reach {offset} at entry {entry}; an offset is at most {LargestOffset}.");

                previous = offset;
            }

            lists.Add((at, entries));
            position += (ulong)entries * 4;
            count = previous;
            valuesFirst = previous;
            lastRagged = dimension;
        }

        return new OffsetLists(lists, position, count, valuesFirst, lastRagged);
    }

    static uint[][] CopyOffsets(byte[] data, ulong start, OffsetLists read)
    {
        var offsets = new uint[read.Lists.Count][];

        for (var i = 0; i < offsets.Length; i++)
        {
            var (at, entries) = read.Lists[i];
            var list = new uint[entries];
            var source = data.AsSpan((int)(start + at), entries * 4);
            source.CopyTo(MemoryMarshal.AsBytes(list.AsSpan()));

            if (!BitConverter.IsLittleEndian)
                Tensor.SwapElements(MemoryMarshal.AsBytes(list.AsSpan()), 4);

            offsets[i] = list;
        }

        return offsets;
    }

    /// <summary>
    /// The shape of the values tensor and of the value as this library holds them: refused, as
    /// for a tensor, when a size does not fit a signed 32-bit integer or the values tensor holds
    /// more than an array can (docs/tensor-ragged.md, "Validation of a value").
    /// </summary>
    static (int[] Shape, int[] ValuesShape) ShapesOf(TruRagged descriptor, OffsetLists read)
    {
        var shape = new int[descriptor.Rank];

        for (var i = 0; i < shape.Length; i++)
        {
            var size = descriptor.Sizes[i];

            if (size == TruRagged.RaggedSize)
                shape[i] = RaggedSize;
            else if (size > int.MaxValue)
                throw new ParserLimitException($"Ragged tensor dimension of {size} elements is not supported.");
            else
                shape[i] = (int)size;
        }

        if (read.ValuesFirst > int.MaxValue)
            throw new ParserLimitException($"{descriptor} has {read.ValuesFirst} items at its last ragged dimension; this library holds at most {int.MaxValue}.");

        var valuesShape = new int[descriptor.Rank - read.LastRagged];
        valuesShape[0] = (int)read.ValuesFirst;

        for (var i = 1; i < valuesShape.Length; i++)
            valuesShape[i] = shape[read.LastRagged + i];

        try
        {
            Tensor.CountElements(valuesShape);
        }
        catch (ArgumentException)
        {
            throw new ParserLimitException($"{descriptor} has more elements than a tensor holds here.");
        }

        return (shape, valuesShape);
    }

    /// <summary>
    /// Decodes the content of a ragged TDU with the checks of docs/tensor-ragged.md ("Validation
    /// of a value") in their order. <paramref name="warehouse"/> gives the allocation limit of
    /// rule 2; null is no limit.
    /// </summary>
    internal static RaggedTensor ParseContent(TruRagged descriptor, byte[] data, ulong start, ulong length, Warehouse? warehouse)
    {
        // 1. A fixed rank and every size fixed or ragged.
        if (!descriptor.IsFixed)
            throw new ParserLimitException(
                $"A ragged tensor value needs a descriptor with a fixed rank and fixed sizes; received {descriptor}.");

        // 2. The content length, before anything is read or allocated.
        ParserGuard.EnsureAllocation(warehouse, length, "ragged tensor");

        // 3. The offsets.
        var read = ReadOffsetLists(descriptor, data, start, length);

        // 4. The offsets and nothing else, with elements to come: a head outside a head position.
        //    A value that cannot be decoded, never one above a limit.
        if (read.Position == length && read.Elements > 0)
            throw new Exception($"{descriptor} has {read.Elements} elements; only its offsets follow the descriptor.");

        // 5. The rest is the elements, exactly.
        var required = Add(read.Position, Multiply(read.Elements, (ulong)Tensor.GetElementSize(descriptor.ElementType)));

        if (length != required)
            throw new ParserLimitException(
                $"{descriptor} with these offsets requires {required} content bytes; {length} follow the descriptor.");

        // What a signed 32-bit index holds, after rule 5.
        var (shape, valuesShape) = ShapesOf(descriptor, read);
        var offsets = CopyOffsets(data, start, read);
        var values = Tensor.FromBytes(
            descriptor.ElementType,
            valuesShape,
            data.AsSpan((int)(start + read.Position), (int)(length - read.Position)));

        return Create(descriptor.ElementType, shape, offsets, values);
    }

    /// <summary>
    /// Reads the content of a TDU as a ragged head (docs/tensor-ragged.md, "Heads"): a fixed ragged
    /// descriptor whose content is its offsets and nothing else, valid by rules 1 to 3, and whose
    /// element count is above 0. Returns false when the content is not a head, which the value
    /// parser then reads or refuses.
    /// </summary>
    internal static bool TryReadHead(TruRagged descriptor, byte[] data, ulong start, ulong length,
        out uint[][]? offsets, out int[]? valuesShape)
    {
        offsets = null;
        valuesShape = null;

        if (!descriptor.IsFixed)
            return false;

        OffsetLists read;

        try
        {
            read = ReadOffsetLists(descriptor, data, start, length);
        }
        catch (ParserLimitException)
        {
            return false;
        }

        if (read.Position != length || read.Elements == 0)
            return false;

        if (read.ValuesFirst > int.MaxValue)
            throw new ParserLimitException($"{descriptor} is larger than this library can address.");

        valuesShape = new int[descriptor.Rank - read.LastRagged];
        valuesShape[0] = (int)read.ValuesFirst;

        for (var i = 1; i < valuesShape.Length; i++)
        {
            var size = descriptor.Sizes[read.LastRagged + i];

            if (size > int.MaxValue)
                throw new ParserLimitException($"{descriptor} is larger than this library can address.");

            valuesShape[i] = (int)size;
        }

        offsets = CopyOffsets(data, start, read);
        return true;
    }

    // ---- rows ---------------------------------------------------------------------------------

    /// <summary>
    /// The run of the values tensor's first dimension that rows <paramref name="first"/> to
    /// <paramref name="first"/> + <paramref name="count"/> of dimension 0 take, whatever the
    /// nesting (docs/tensor-ragged.md, "Region updates and region writes"), and the offsets of
    /// those rows rebased to 0. The rows must exist.
    /// </summary>
    internal static (long Start, long End, uint[][] Offsets) RowRun(IReadOnlyList<int> shape, uint[][] offsets, int first, int count)
    {
        long start = first;
        long end = (long)first + count;
        var rebased = new List<uint[]>();
        var next = 0;

        for (var dimension = 1; dimension < shape.Count; dimension++)
        {
            var size = shape[dimension];

            if (size == RaggedSize)
            {
                var list = offsets[next++];
                var from = (int)start;
                var to = (int)end;
                var baseOffset = list[from];
                var part = new uint[to - from + 1];

                for (var i = 0; i < part.Length; i++)
                    part[i] = list[from + i] - baseOffset;

                rebased.Add(part);
                start = list[from];
                end = list[to];

                if (next == offsets.Length)
                    break;
            }
            else
            {
                start *= size;
                end *= size;
            }
        }

        return (start, end, rebased.ToArray());
    }

    /// <summary>
    /// The region of the values tensor that rows <paramref name="first"/> to
    /// <paramref name="first"/> + <paramref name="count"/> take: offset and size have the rank of
    /// the values tensor, whose sizes after the first are those after the last ragged dimension.
    /// </summary>
    internal static (int[] Offset, int[] Size, uint[][] Offsets) RowsRegion(IReadOnlyList<int> shape, uint[][] offsets, int first, int count)
    {
        var run = RowRun(shape, offsets, first, count);
        var lastRagged = 0;

        for (var i = 0; i < shape.Count; i++)
            if (shape[i] == RaggedSize)
                lastRagged = i;

        var rank = shape.Count - lastRagged;
        var offset = new int[rank];
        var size = new int[rank];
        offset[0] = (int)run.Start;
        size[0] = (int)(run.End - run.Start);

        for (var i = 1; i < rank; i++)
            size[i] = shape[lastRagged + i];

        return (offset, size, run.Offsets);
    }

    /// <summary>
    /// The first list of <paramref name="given"/> whose length differs from <paramref name="held"/>,
    /// outermost ragged dimension first and in row-major order (docs/tensor-ragged.md,
    /// <c>SetRows</c>): the position of the item as rule 2r writes it, index 0 being the first
    /// row given, and the two lengths; null when every length is the same. Both have the shape
    /// <paramref name="shape"/> and offsets rebased to 0.
    /// </summary>
    internal static (int[] Path, uint Given, uint Held)? LengthMismatch(IReadOnlyList<int> shape, uint[][] held, uint[][] given)
    {
        var paths = new List<int[]>();
        for (var row = 0; row < shape[0]; row++)
            paths.Add(new[] { row });

        var next = 0;

        for (var dimension = 1; dimension < shape.Count && next < held.Length; dimension++)
        {
            var size = shape[dimension];

            if (size != RaggedSize)
            {
                var expanded = new List<int[]>();
                foreach (var path in paths)
                    for (var i = 0; i < size; i++)
                        expanded.Add(Append(path, i));
                paths = expanded;
                continue;
            }

            var mine = held[next];
            var theirs = given[next++];
            var inner = new List<int[]>();

            for (var item = 0; item < paths.Count; item++)
            {
                var want = mine[item + 1] - mine[item];
                var have = theirs[item + 1] - theirs[item];

                if (want != have)
                    return (paths[item], have, want);

                for (var i = 0; i < want; i++)
                    inner.Add(Append(paths[item], i));
            }

            paths = inner;
        }

        return null;
    }

    static int[] Append(int[] path, int index)
    {
        var longer = new int[path.Length + 1];
        Array.Copy(path, longer, path.Length);
        longer[path.Length] = index;
        return longer;
    }

    /// <summary>The position of an item as rule 2r writes it: its indices, outermost first, <c>[1,0]</c>.</summary>
    internal static string Position(IReadOnlyList<int> path)
    {
        var parts = new string[path.Count];
        for (var i = 0; i < parts.Length; i++)
            parts[i] = path[i].ToString();
        return "[" + string.Join(",", parts) + "]";
    }

    /// <summary>
    /// The refusal of a ragged value as the <c>Value</c> of a region, pinned by
    /// docs/tensor-ragged.md ("Heads"): <c>The value of a region is a tensor, not Ragged&lt;Int32&gt;[2,~].</c>
    /// </summary>
    internal static string RegionValueMessage(RaggedTensor value) => $"The value of a region is a tensor, not {value}.";

    // ---- rule 2r ------------------------------------------------------------------------------

    /// <summary>
    /// The ragged value of <paramref name="declared"/> that a list stands for (rule 2r of
    /// docs/tensor-ragged.md, "Casting"): nested lists of numbers, or lists whose items are tensors
    /// of the remaining dimensions, to the declared rank. <c>[[101, 7592, 102], [101, 102]]</c> for
    /// <c>Ragged&lt;Int32&gt;[*,~]</c> is <c>Ragged&lt;Int32&gt;[2,~]</c> with the offsets <c>0 3 5</c>.
    /// Numbers convert by the scalar rules of the element type; a jagged array counts as a list.
    /// Dimension 0 is the length of the list; whether the declaration accepts the result is the
    /// caller's check.
    /// </summary>
    /// <exception cref="RaggedListException">The reason of rule 2r: <c>item [1] is not a list</c>.</exception>
    public static RaggedTensor FromList(TruRagged declared, IList list)
    {
        if (declared == null)
            throw new ArgumentNullException(nameof(declared));

        return declared.ElementType switch
        {
            TruIdentifier.Bool => RaggedTensor<bool>.FromListCore(declared, list, ConvertNumber<bool>),
            TruIdentifier.UInt8 => RaggedTensor<byte>.FromListCore(declared, list, ConvertNumber<byte>),
            TruIdentifier.Int8 => RaggedTensor<sbyte>.FromListCore(declared, list, ConvertNumber<sbyte>),
            TruIdentifier.UInt16 => RaggedTensor<ushort>.FromListCore(declared, list, ConvertNumber<ushort>),
            TruIdentifier.Int16 => RaggedTensor<short>.FromListCore(declared, list, ConvertNumber<short>),
            TruIdentifier.UInt32 => RaggedTensor<uint>.FromListCore(declared, list, ConvertNumber<uint>),
            TruIdentifier.Int32 => RaggedTensor<int>.FromListCore(declared, list, ConvertNumber<int>),
            TruIdentifier.Float32 => RaggedTensor<float>.FromListCore(declared, list, ConvertNumber<float>),
            TruIdentifier.UInt64 => RaggedTensor<ulong>.FromListCore(declared, list, ConvertNumber<ulong>),
            TruIdentifier.Int64 => RaggedTensor<long>.FromListCore(declared, list, ConvertNumber<long>),
            TruIdentifier.Float64 => RaggedTensor<double>.FromListCore(declared, list, ConvertNumber<double>),
            TruIdentifier.Float16 => RaggedTensor<Float16>.FromListCore(declared, list, ConvertNumber<Float16>),
            TruIdentifier.BFloat16 => RaggedTensor<BFloat16>.FromListCore(declared, list, ConvertNumber<BFloat16>),
            TruIdentifier.Float8E4M3 => RaggedTensor<Float8E4M3>.FromListCore(declared, list, ConvertNumber<Float8E4M3>),
            TruIdentifier.Float8E5M2 => RaggedTensor<Float8E5M2>.FromListCore(declared, list, ConvertNumber<Float8E5M2>),
            _ => throw new ArgumentException($"{declared.ElementType} is not a tensor element type.", nameof(declared)),
        };
    }

    static T ConvertNumber<T>(object item) where T : unmanaged
    {
        if (item is T typed)
            return typed;

        if (item is IList || item is Tensor || item is RaggedTensor || item is string)
            throw new InvalidCastException();

        return (T)TensorCaster.ConvertElement(item, typeof(T), RuntimeCastOptions.Default);
    }

    // ---- JSON ---------------------------------------------------------------------------------

    /// <summary>
    /// Reads a ragged tensor from JSON against a declaration, in either of two forms
    /// (docs/tensor-ragged.md, "JSON"): the object form <c>{"dtype","shape","offsets","data"}</c>,
    /// its members in any order and others ignored; or nested arrays, read against
    /// <paramref name="declared"/>, which must have a known rank, with the structure of rule 2r and
    /// the element rules of the tensor nested-array form. The value read must be one the
    /// declaration accepts.
    /// </summary>
    /// <exception cref="JsonException">Why the JSON is not a ragged tensor of the declaration.</exception>
    public static RaggedTensor FromJson(JsonElement json, TruRagged declared)
    {
        if (declared == null)
            throw new ArgumentNullException(nameof(declared));

        RaggedTensor ragged;

        if (json.ValueKind == JsonValueKind.Object)
        {
            ragged = RaggedTensorJsonConverter.ReadObject(json, declared.ElementType);
        }
        else
        {
            if (declared.AnyRank)
                throw new JsonException(
                    "Nested arrays are read as a ragged tensor only against a declared ragged type with a known rank, " +
                    "which says which dimensions are ragged; or use the object form { \"dtype\", \"shape\", \"offsets\", \"data\" }.");

            if (json.ValueKind != JsonValueKind.Array)
                throw new JsonException($"A ragged tensor is an object or nested arrays; found {json.ValueKind}.");

            try
            {
                ragged = RaggedTensorJsonConverter.ReadNested(json, declared);
            }
            catch (Exception exception) when (exception is RaggedListException || exception is JsonException)
            {
                throw new JsonException($"The nested arrays are not {declared}: {exception.Message}.");
            }
        }

        if (!declared.Accepts(ragged.Descriptor))
            throw new JsonException($"{ragged} is not {TruRagged.DeclaredText(declared)}.");

        return ragged;
    }
}

/// <summary>
/// A list refused by rule 2r of docs/tensor-ragged.md ("Casting"). The message is the reason
/// alone, the same in every library: <c>item [1] is not a list</c>. The start of the sentence is
/// the caller's.
/// </summary>
public sealed class RaggedListException : InvalidCastException
{
    public RaggedListException(string reason) : base(reason)
    {
    }
}

/// <summary>
/// A ragged tensor whose elements are <typeparamref name="T"/>, one of the tensor element types.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(RaggedTensorJsonConverter))]
public sealed class RaggedTensor<T> : RaggedTensor where T : unmanaged
{
    static readonly TruIdentifier? element = Tensor.GetElementIdentifier(typeof(T));

    /// <summary>The elements as a tensor: its first size is the item count at the last ragged dimension.</summary>
    public new Tensor<T> Values { get; }

    private protected override Tensor ValuesCore => Values;

    public override TruIdentifier ElementType => element!.Value;

    public override Type ElementClrType => typeof(T);

    /// <summary>
    /// A ragged tensor from its parts: a shape with <see cref="RaggedTensor.RaggedSize"/> for each
    /// ragged dimension, one offset list per ragged dimension, and the values tensor the offsets
    /// give. The parts are checked by the rules of docs/tensor-ragged.md ("Validation of a value");
    /// the offsets are copied, the values are not.
    /// </summary>
    public RaggedTensor(int[] shape, uint[][] offsets, Tensor<T> values)
        : base(CheckedShape(shape, offsets, values), CopyOffsetLists(offsets))
    {
        Values = values;
    }

    // Trusted: the parts have been checked, and are owned by the value.
    internal RaggedTensor(int[] shape, uint[][] offsets, Tensor<T> values, bool trusted)
        : base(shape, offsets)
    {
        Values = values;
    }

    static int[] CheckedShape(int[] shape, uint[][] offsets, Tensor<T> values)
    {
        if (!element.HasValue)
            throw new NotSupportedException($"{typeof(T).FullName} cannot be a tensor element type.");

        if (values == null)
            throw new ArgumentNullException(nameof(values));

        var descriptor = DescriptorOf(element.Value, shape);
        var valuesShape = CheckParts(descriptor, offsets);

        if (!SameShapeOf(valuesShape, values.ShapeArray))
            throw new ArgumentException(
                $"{descriptor} with these offsets has the values Tensor<{element.Value}>{Tensor.FormatShape(valuesShape)}; received {values}.",
                nameof(values));

        return (int[])shape.Clone();
    }

    static bool SameShapeOf(int[] a, int[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i])
                return false;
        return true;
    }

    static uint[][] CopyOffsetLists(uint[][] offsets)
    {
        var lists = new uint[offsets.Length][];
        for (var i = 0; i < lists.Length; i++)
            lists[i] = (uint[])offsets[i].Clone();
        return lists;
    }

    /// <summary>
    /// A batch of rows of one ragged dimension, <c>Ragged&lt;T&gt;[rows.Length,~]</c>, with the
    /// elements copied once.
    /// </summary>
    public static RaggedTensor<T> FromRows(params T[][] rows)
    {
        if (rows == null)
            throw new ArgumentNullException(nameof(rows));

        var offsets = new uint[rows.Length + 1];
        long total = 0;

        for (var i = 0; i < rows.Length; i++)
        {
            total += (rows[i] ?? throw new ArgumentException($"Row {i} is null.", nameof(rows))).Length;

            if (total > LargestOffset || total > int.MaxValue)
                throw new ArgumentException("The rows hold more elements than a ragged tensor holds here.", nameof(rows));

            offsets[i + 1] = (uint)total;
        }

        var data = new T[total];
        var at = 0;

        foreach (var row in rows)
        {
            row.CopyTo(data, at);
            at += row.Length;
        }

        return new RaggedTensor<T>(new[] { rows.Length, RaggedSize }, new[] { offsets }, new Tensor<T>(data, data.Length), true);
    }

    /// <summary>The rows of a value of one ragged dimension at 1, each copied into an array.</summary>
    public T[][] ToRows()
    {
        if (Rank != 2)
            throw new InvalidOperationException($"{this} has more than the rows and one ragged dimension; use Rows.");

        var list = Offsets[0];
        var rows = new T[RowCount][];
        var span = Values.Span;

        for (var i = 0; i < rows.Length; i++)
            rows[i] = span.Slice((int)list[i], (int)(list[i + 1] - list[i])).ToArray();

        return rows;
    }

    /// <summary>
    /// Rows of the values tensor addressed as a ragged value of their own: see <see cref="RaggedTensor.Rows"/>.
    /// </summary>
    public new RaggedTensor<T> Rows(int first, int count) => (RaggedTensor<T>)base.Rows(first, count);

    /// <summary>
    /// Builds the ragged value of a declaration from a list (rule 2r), with
    /// <paramref name="convert"/> taking a leaf to an element or throwing.
    /// </summary>
    internal static RaggedTensor<T> FromListCore(TruRagged declared, object? list, Func<object, T> convert)
    {
        if (declared.AnyRank)
            throw new RaggedListException($"{declared} has no declared rank for a list to nest to");

        var rank = declared.Rank;
        var elementType = element!.Value;
        var sizes = declared.Sizes;
        // The size of each uniform dimension: declared, or taken from the first item; dimension 0 is the list's.
        var resolved = new long?[rank];
        var offsetLists = new List<uint>[rank];

        for (var d = 0; d < rank; d++)
        {
            if (sizes[d] != TruRagged.RaggedSize && sizes[d] != TruRagged.FreeSize)
                resolved[d] = sizes[d];

            offsetLists[d] = new List<uint> { 0 };
        }

        var data = new List<T>();

        void EntriesOf(List<int> path, int dimension, long length)
        {
            if (dimension == 0)
            {
                resolved[0] = length;
            }
            else if (sizes[dimension] == TruRagged.RaggedSize)
            {
                var offsets = offsetLists[dimension];
                var next = offsets[offsets.Count - 1] + length;

                if (next > LargestOffset)
                    throw new RaggedListException($"dimension {dimension} has more than {LargestOffset} entries");

                offsets.Add((uint)next);
            }
            else if (resolved[dimension] == null)
            {
                resolved[dimension] = length;
            }
            else if (resolved[dimension] != length)
            {
                throw new RaggedListException(
                    $"item {Position(path)} has {length} entries where dimension {dimension} is {resolved[dimension]}");
            }
        }

        string Needed(int dimension)
        {
            var parts = new List<string> { "*" };
            for (var d = dimension + 1; d < rank; d++)
                parts.Add(sizes[d] == TruRagged.FreeSize ? "*" : sizes[d].ToString());
            return $"Tensor<{elementType}>[{string.Join(",", parts)}]";
        }

        void TensorItem(Tensor tensor, List<int> path, int dimension)
        {
            for (var d = dimension + 1; d < rank; d++)
                if (sizes[d] == TruRagged.RaggedSize)
                    throw new RaggedListException($"item {Position(path)} is not a list");

            var fits = tensor.ElementType == elementType && tensor.Rank == rank - dimension;

            if (fits)
                for (var d = dimension + 1; d < rank; d++)
                    if (sizes[d] != TruRagged.FreeSize && tensor.ShapeArray[d - dimension] != sizes[d])
                        fits = false;

            if (!fits)
                throw new RaggedListException($"item {Position(path)} is {tensor} where {Needed(dimension)} is needed");

            EntriesOf(path, dimension, tensor.ShapeArray[0]);

            // A free size after the first is given by the tensor when it has an entry at that depth.
            long before = tensor.ShapeArray[0];

            for (var j = dimension + 1; j < rank; j++)
            {
                var size = tensor.ShapeArray[j - dimension];

                if (before > 0 && sizes[j] == TruRagged.FreeSize)
                {
                    var inner = new List<int>(path);
                    for (var k = 0; k < j - dimension; k++)
                        inner.Add(0);

                    if (resolved[j] == null)
                        resolved[j] = size;
                    else if (resolved[j] != size)
                        throw new RaggedListException(
                            $"item {Position(inner)} has {size} entries where dimension {j} is {resolved[j]}");
                }

                before *= size;
            }

            var typed = (Tensor<T>)tensor;
            foreach (var value in typed.Span)
                data.Add(value);
        }

        void Visit(object? node, List<int> path, int dimension)
        {
            if (node == null)
                throw new RaggedListException($"item {Position(path)} is null");

            if (dimension == rank)
            {
                T converted;

                try
                {
                    converted = convert(node);
                }
                catch (Exception)
                {
                    throw new RaggedListException($"item {Position(path)} does not convert to {elementType}");
                }

                data.Add(converted);
                return;
            }

            if (node is Tensor tensor && dimension > 0)
            {
                TensorItem(tensor, path, dimension);
                return;
            }

            // A rectangular array is a tensor, as rule 4 of the casting rules composes it, and
            // never a list: it is an item where a tensor is one, and refused where one is.
            if (node is Array { Rank: > 1 } array)
            {
                Tensor arrayTensor;

                try
                {
                    arrayTensor = Tensor.FromArray(array);
                }
                catch (Exception)
                {
                    throw new RaggedListException($"item {Position(path)} does not convert to {elementType}");
                }

                if (dimension == 0)
                    throw new RaggedListException($"item {Position(path)} is not a list");

                TensorItem(arrayTensor, path, dimension);
                return;
            }

            // Raw data is not a list of numbers: it is accepted only as the UInt8 tensor it is.
            if (node is byte[] && elementType != TruIdentifier.UInt8)
                throw new RaggedListException($"item {Position(path)} does not convert to {elementType}");

            if (!(node is IList items) || node is string)
                throw new RaggedListException($"item {Position(path)} is not a list");

            EntriesOf(path, dimension, items.Count);

            for (var i = 0; i < items.Count; i++)
            {
                path.Add(i);
                Visit(items[i], path, dimension + 1);
                path.RemoveAt(path.Count - 1);
            }
        }

        Visit(list, new List<int>(), 0);

        for (var d = 1; d < rank; d++)
            if (sizes[d] == TruRagged.FreeSize && resolved[d] == null)
                throw new RaggedListException($"dimension {d} has no item to take its size from");

        var shape = new int[rank];

        for (var d = 0; d < rank; d++)
        {
            if (sizes[d] == TruRagged.RaggedSize)
            {
                shape[d] = RaggedSize;
                continue;
            }

            if (resolved[d] > int.MaxValue)
                throw new RaggedListException($"dimension {d} has more entries than a ragged tensor holds here");

            shape[d] = (int)resolved[d]!.Value;
        }

        var raggedDimensions = declared.RaggedDimensions;
        var offsetArrays = new uint[raggedDimensions.Length][];
        for (var i = 0; i < raggedDimensions.Length; i++)
            offsetArrays[i] = offsetLists[raggedDimensions[i]].ToArray();

        var last = raggedDimensions[raggedDimensions.Length - 1];
        var lastList = offsetArrays[offsetArrays.Length - 1];

        if (lastList[lastList.Length - 1] > int.MaxValue)
            throw new RaggedListException($"dimension {last} has more entries than a ragged tensor holds here");

        var valuesShape = new int[rank - last];
        valuesShape[0] = (int)lastList[lastList.Length - 1];
        for (var i = 1; i < valuesShape.Length; i++)
            valuesShape[i] = shape[last + i];

        return new RaggedTensor<T>(shape, offsetArrays, new Tensor<T>(data.ToArray(), valuesShape), true);
    }
}
