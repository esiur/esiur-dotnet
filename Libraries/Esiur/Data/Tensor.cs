using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Esiur.Data;

/// <summary>
/// An n-dimensional array of one fixed-width element type: a shape and the elements in
/// row-major order. On the wire it is one descriptor and one contiguous little-endian block
/// (see docs/tensor-type.md). Use <see cref="Tensor{T}"/>; this base lets the codec handle a
/// tensor without knowing its element type.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(TensorJsonConverter))]
public abstract class Tensor
{
    /// <summary>Highest rank a tensor may have.</summary>
    public const int MaximumRank = 8;

    readonly int[] shape;

    private protected Tensor(int[] shape, int length)
    {
        this.shape = shape;
        Length = length;
    }

    /// <summary>The wire identifier of the element type.</summary>
    public abstract TruIdentifier ElementType { get; }

    /// <summary>The CLR type of one element.</summary>
    public abstract Type ElementClrType { get; }

    /// <summary>Bytes per element.</summary>
    public abstract int ElementSize { get; }

    /// <summary>Size of each dimension. Rank 0 is a single element.</summary>
    public IReadOnlyList<int> Shape => shape;

    public int Rank => shape.Length;

    /// <summary>Number of elements: the product of the shape.</summary>
    public int Length { get; }

    /// <summary>Bytes the elements occupy on the wire.</summary>
    public long ByteLength => (long)Length * ElementSize;

    internal int[] ShapeArray => shape;

    /// <summary>Writes the elements, little-endian, into a buffer of <see cref="ByteLength"/> bytes.</summary>
    internal abstract void CopyBytesTo(Span<byte> destination);

    /// <summary>The element types a tensor may have, with their size in bytes.</summary>
    public static int GetElementSize(TruIdentifier element) => element switch
    {
        TruIdentifier.Bool or TruIdentifier.UInt8 or TruIdentifier.Int8
            or TruIdentifier.Float8E4M3 or TruIdentifier.Float8E5M2 => 1,
        TruIdentifier.UInt16 or TruIdentifier.Int16 or TruIdentifier.Float16 or TruIdentifier.BFloat16 => 2,
        TruIdentifier.UInt32 or TruIdentifier.Int32 or TruIdentifier.Float32 => 4,
        TruIdentifier.UInt64 or TruIdentifier.Int64 or TruIdentifier.Float64 => 8,
        _ => 0,
    };

    public static bool IsElementType(TruIdentifier element) => GetElementSize(element) > 0;

    /// <summary>The CLR type that carries an element type, or null when it is not one.</summary>
    public static Type GetElementClrType(TruIdentifier element) => element switch
    {
        TruIdentifier.Bool => typeof(bool),
        TruIdentifier.UInt8 => typeof(byte),
        TruIdentifier.Int8 => typeof(sbyte),
        TruIdentifier.UInt16 => typeof(ushort),
        TruIdentifier.Int16 => typeof(short),
        TruIdentifier.UInt32 => typeof(uint),
        TruIdentifier.Int32 => typeof(int),
        TruIdentifier.Float32 => typeof(float),
        TruIdentifier.UInt64 => typeof(ulong),
        TruIdentifier.Int64 => typeof(long),
        TruIdentifier.Float64 => typeof(double),
        TruIdentifier.Float16 => typeof(Float16),
        TruIdentifier.BFloat16 => typeof(BFloat16),
        TruIdentifier.Float8E4M3 => typeof(Float8E4M3),
        TruIdentifier.Float8E5M2 => typeof(Float8E5M2),
        _ => null,
    };

    /// <summary>
    /// The <see cref="Tensor{T}"/> type that carries an element type, or null when it is not one.
    /// Closed generic types are spelled out so that a parse does not build one by reflection.
    /// </summary>
    public static Type GetTensorClrType(TruIdentifier element) => element switch
    {
        TruIdentifier.Bool => typeof(Tensor<bool>),
        TruIdentifier.UInt8 => typeof(Tensor<byte>),
        TruIdentifier.Int8 => typeof(Tensor<sbyte>),
        TruIdentifier.UInt16 => typeof(Tensor<ushort>),
        TruIdentifier.Int16 => typeof(Tensor<short>),
        TruIdentifier.UInt32 => typeof(Tensor<uint>),
        TruIdentifier.Int32 => typeof(Tensor<int>),
        TruIdentifier.Float32 => typeof(Tensor<float>),
        TruIdentifier.UInt64 => typeof(Tensor<ulong>),
        TruIdentifier.Int64 => typeof(Tensor<long>),
        TruIdentifier.Float64 => typeof(Tensor<double>),
        TruIdentifier.Float16 => typeof(Tensor<Float16>),
        TruIdentifier.BFloat16 => typeof(Tensor<BFloat16>),
        TruIdentifier.Float8E4M3 => typeof(Tensor<Float8E4M3>),
        TruIdentifier.Float8E5M2 => typeof(Tensor<Float8E5M2>),
        _ => null,
    };

    /// <summary>The element identifier of a CLR type, or null when it cannot be a tensor element.</summary>
    public static TruIdentifier? GetElementIdentifier(Type type)
    {
        if (type == typeof(float)) return TruIdentifier.Float32;
        if (type == typeof(double)) return TruIdentifier.Float64;
        if (type == typeof(Float16)) return TruIdentifier.Float16;
        if (type == typeof(BFloat16)) return TruIdentifier.BFloat16;
        if (type == typeof(Float8E4M3)) return TruIdentifier.Float8E4M3;
        if (type == typeof(Float8E5M2)) return TruIdentifier.Float8E5M2;
        if (type == typeof(byte)) return TruIdentifier.UInt8;
        if (type == typeof(sbyte)) return TruIdentifier.Int8;
        if (type == typeof(short)) return TruIdentifier.Int16;
        if (type == typeof(ushort)) return TruIdentifier.UInt16;
        if (type == typeof(int)) return TruIdentifier.Int32;
        if (type == typeof(uint)) return TruIdentifier.UInt32;
        if (type == typeof(long)) return TruIdentifier.Int64;
        if (type == typeof(ulong)) return TruIdentifier.UInt64;
        if (type == typeof(bool)) return TruIdentifier.Bool;
        return null;
    }

    /// <summary>
    /// Builds a tensor from little-endian element bytes. <paramref name="bytes"/> must hold
    /// exactly the elements the shape describes; the caller has validated that.
    /// </summary>
    internal static Tensor FromBytes(TruIdentifier element, int[] shape, ReadOnlySpan<byte> bytes) => element switch
    {
        TruIdentifier.Bool => Tensor<bool>.FromBytes(shape, bytes),
        TruIdentifier.UInt8 => Tensor<byte>.FromBytes(shape, bytes),
        TruIdentifier.Int8 => Tensor<sbyte>.FromBytes(shape, bytes),
        TruIdentifier.UInt16 => Tensor<ushort>.FromBytes(shape, bytes),
        TruIdentifier.Int16 => Tensor<short>.FromBytes(shape, bytes),
        TruIdentifier.UInt32 => Tensor<uint>.FromBytes(shape, bytes),
        TruIdentifier.Int32 => Tensor<int>.FromBytes(shape, bytes),
        TruIdentifier.Float32 => Tensor<float>.FromBytes(shape, bytes),
        TruIdentifier.UInt64 => Tensor<ulong>.FromBytes(shape, bytes),
        TruIdentifier.Int64 => Tensor<long>.FromBytes(shape, bytes),
        TruIdentifier.Float64 => Tensor<double>.FromBytes(shape, bytes),
        TruIdentifier.Float16 => Tensor<Float16>.FromBytes(shape, bytes),
        TruIdentifier.BFloat16 => Tensor<BFloat16>.FromBytes(shape, bytes),
        TruIdentifier.Float8E4M3 => Tensor<Float8E4M3>.FromBytes(shape, bytes),
        TruIdentifier.Float8E5M2 => Tensor<Float8E5M2>.FromBytes(shape, bytes),
        _ => throw new ArgumentException($"{element} is not a tensor element type.", nameof(element)),
    };

    /// <summary>
    /// Whether a CLR type is a rectangular array (<c>T[,]</c>, <c>T[,,]</c>, up to
    /// <see cref="MaximumRank"/> dimensions) of a tensor element type. Such a type is declared and
    /// sent as a tensor.
    /// </summary>
    public static bool IsRectangularArrayType(Type type)
    {
        if (type == null || !type.IsArray)
            return false;

        var rank = type.GetArrayRank();

        return rank > 1 && rank <= MaximumRank && GetElementIdentifier(type.GetElementType()) != null;
    }

    /// <summary>
    /// Copies an array of a tensor element type into a tensor of the same shape. The array may
    /// have any rank from 1 to <see cref="MaximumRank"/>.
    /// </summary>
    public static Tensor FromArray(Array array)
    {
        if (array == null)
            throw new ArgumentNullException(nameof(array));

        var elementType = array.GetType().GetElementType();

        return GetElementIdentifier(elementType) switch
        {
            TruIdentifier.Bool => Tensor<bool>.CopyFrom(array),
            TruIdentifier.UInt8 => Tensor<byte>.CopyFrom(array),
            TruIdentifier.Int8 => Tensor<sbyte>.CopyFrom(array),
            TruIdentifier.UInt16 => Tensor<ushort>.CopyFrom(array),
            TruIdentifier.Int16 => Tensor<short>.CopyFrom(array),
            TruIdentifier.UInt32 => Tensor<uint>.CopyFrom(array),
            TruIdentifier.Int32 => Tensor<int>.CopyFrom(array),
            TruIdentifier.Float32 => Tensor<float>.CopyFrom(array),
            TruIdentifier.UInt64 => Tensor<ulong>.CopyFrom(array),
            TruIdentifier.Int64 => Tensor<long>.CopyFrom(array),
            TruIdentifier.Float64 => Tensor<double>.CopyFrom(array),
            TruIdentifier.Float16 => Tensor<Float16>.CopyFrom(array),
            TruIdentifier.BFloat16 => Tensor<BFloat16>.CopyFrom(array),
            TruIdentifier.Float8E4M3 => Tensor<Float8E4M3>.CopyFrom(array),
            TruIdentifier.Float8E5M2 => Tensor<Float8E5M2>.CopyFrom(array),
            _ => throw new ArgumentException(
                $"{elementType?.FullName} cannot be a tensor element type.", nameof(array)),
        };
    }

    /// <summary>
    /// Copies the elements into a new array with one dimension per dimension of the tensor:
    /// <c>T[]</c> for rank 1, <c>T[,]</c> for rank 2 and so on. A rank-0 tensor has no array form.
    /// </summary>
    public abstract Array ToRectangularArray();

    internal const string NotStoredMessage = "The bytes are not a stored tensor.";

    /// <summary>
    /// The tensor as one binary value: its descriptor followed by its elements, the same bytes a
    /// connection sends for it. This is the form a store keeps a tensor in
    /// (docs/tensor-type.md, "Stores"); <see cref="Parse"/> reads it back.
    /// </summary>
    public byte[] Compose() => DataSerializer.TensorComposer(this, null, null).Composed;

    /// <summary>
    /// Reads a tensor from the bytes <see cref="Compose"/> gives. The bytes are the node's own,
    /// so no parser limit applies. Anything that is not exactly one tensor is refused.
    /// </summary>
    public static Tensor Parse(byte[] data)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));

        try
        {
            if (data.Length > 0)
            {
                var tdu = ParsedTdu.ParseSync(data, 0, (uint)data.Length, null);

                if (tdu.Class == TduClass.Typed
                    && tdu.Metadata is TruTensor descriptor
                    && tdu.TotalLength == (ulong)data.Length)
                    return DataDeserializer.TensorParser(tdu, descriptor, null);
            }
        }
        catch (Exception exception) when (!(exception is OutOfMemoryException))
        {
            throw new FormatException(NotStoredMessage, exception);
        }

        throw new FormatException(NotStoredMessage);
    }

    /// <summary>
    /// Copies a rectangular part of the tensor into a new tensor of shape <paramref name="size"/>.
    /// <paramref name="offset"/> and <paramref name="size"/> have one entry per dimension.
    /// </summary>
    public Tensor CopyRegion(int[] offset, int[] size) => CopyRegionCore(offset, size);

    private protected abstract Tensor CopyRegionCore(int[] offset, int[] size);

    /// <summary>
    /// Assigns the elements of a region into this tensor at the region's offset. The region must
    /// have this tensor's element type and rank and lie inside its shape; nothing else changes.
    /// </summary>
    public abstract void AssignRegion(TensorRegion region);

    /// <summary>
    /// A new tensor object over the same elements. A proxy replaces its tensor with one after a
    /// region update, so that code comparing references sees a change and no element is copied.
    /// </summary>
    internal abstract Tensor WithSameBuffer();

    /// <summary>Copies a rectangular part of an array of a tensor element type into a tensor.</summary>
    internal static Tensor CopyRegionOf(Array array, int[] offset, int[] size)
    {
        if (array == null)
            throw new ArgumentNullException(nameof(array));

        var elementType = array.GetType().GetElementType();

        return GetElementIdentifier(elementType) switch
        {
            TruIdentifier.Bool => Tensor<bool>.CopyRegionFrom(array, offset, size),
            TruIdentifier.UInt8 => Tensor<byte>.CopyRegionFrom(array, offset, size),
            TruIdentifier.Int8 => Tensor<sbyte>.CopyRegionFrom(array, offset, size),
            TruIdentifier.UInt16 => Tensor<ushort>.CopyRegionFrom(array, offset, size),
            TruIdentifier.Int16 => Tensor<short>.CopyRegionFrom(array, offset, size),
            TruIdentifier.UInt32 => Tensor<uint>.CopyRegionFrom(array, offset, size),
            TruIdentifier.Int32 => Tensor<int>.CopyRegionFrom(array, offset, size),
            TruIdentifier.Float32 => Tensor<float>.CopyRegionFrom(array, offset, size),
            TruIdentifier.UInt64 => Tensor<ulong>.CopyRegionFrom(array, offset, size),
            TruIdentifier.Int64 => Tensor<long>.CopyRegionFrom(array, offset, size),
            TruIdentifier.Float64 => Tensor<double>.CopyRegionFrom(array, offset, size),
            TruIdentifier.Float16 => Tensor<Float16>.CopyRegionFrom(array, offset, size),
            TruIdentifier.BFloat16 => Tensor<BFloat16>.CopyRegionFrom(array, offset, size),
            TruIdentifier.Float8E4M3 => Tensor<Float8E4M3>.CopyRegionFrom(array, offset, size),
            TruIdentifier.Float8E5M2 => Tensor<Float8E5M2>.CopyRegionFrom(array, offset, size),
            _ => throw new ArgumentException(
                $"{elementType?.FullName} cannot be a tensor element type.", nameof(array)),
        };
    }

    /// <summary>
    /// Validates a shape and returns its element count. Throws when the rank is above
    /// <see cref="MaximumRank"/>, a size is negative, or the count does not fit an array.
    /// </summary>
    internal static int CountElements(int[] shape)
    {
        if (shape == null)
            throw new ArgumentNullException(nameof(shape));

        if (shape.Length > MaximumRank)
            throw new ArgumentException(
                $"A tensor has at most {MaximumRank} dimensions; {shape.Length} were given.", nameof(shape));

        long count = 1;

        foreach (var size in shape)
        {
            if (size < 0)
                throw new ArgumentException("A dimension size cannot be negative.", nameof(shape));

            count *= size;

            // Each factor is at most int.MaxValue, so checking after every step cannot overflow
            // a long before it is caught.
            if (count > int.MaxValue)
                throw new ArgumentException("The shape describes more elements than an array can hold.", nameof(shape));
        }

        return (int)count;
    }

    /// <summary>Reverses the bytes of every element. Used only on big-endian hosts.</summary>
    internal static void SwapElements(Span<byte> bytes, int elementSize)
    {
        if (elementSize < 2)
            return;

        for (var offset = 0; offset + elementSize <= bytes.Length; offset += elementSize)
            bytes.Slice(offset, elementSize).Reverse();
    }

    internal static string FormatShape(IReadOnlyList<int> shape)
    {
        var parts = new string[shape.Count];
        for (var i = 0; i < parts.Length; i++)
            parts[i] = shape[i].ToString();
        return "[" + string.Join(",", parts) + "]";
    }
}

/// <summary>
/// A tensor whose elements are <typeparamref name="T"/>: one of <c>bool</c>, the 8, 16, 32 and
/// 64-bit integers, <see cref="Float16"/>, <see cref="BFloat16"/>, <see cref="Float8E4M3"/>,
/// <see cref="Float8E5M2"/>, <c>float</c> or <c>double</c>.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(TensorJsonConverter))]
public sealed class Tensor<T> : Tensor where T : unmanaged
{
    static readonly TruIdentifier? element = GetElementIdentifier(typeof(T));
    static readonly int elementSize = element.HasValue ? GetElementSize(element.Value) : 0;

    /// <summary>The elements in row-major order.</summary>
    public Memory<T> Data { get; }

    public Span<T> Span => Data.Span;

    public override TruIdentifier ElementType => element.Value;

    public override Type ElementClrType => typeof(T);

    public override int ElementSize => elementSize;

    /// <summary>Creates a tensor of zeros.</summary>
    public Tensor(params int[] shape)
        : this(null, CopyShape(shape), allocate: true)
    {
    }

    /// <summary>Wraps an array without copying it. Its length must equal the product of the shape.</summary>
    public Tensor(T[] data, params int[] shape)
        : this(new Memory<T>(data ?? throw new ArgumentNullException(nameof(data))), shape)
    {
    }

    /// <summary>Wraps a memory block without copying it.</summary>
    public Tensor(Memory<T> data, params int[] shape)
        : this((Memory<T>?)data, CopyShape(shape), allocate: false)
    {
    }

    // Takes ownership of the shape array: the public constructors pass a copy.
    Tensor(Memory<T>? data, int[] shape, bool allocate)
        : base(shape, CountElements(shape))
    {
        if (!element.HasValue)
            throw new NotSupportedException($"{typeof(T).FullName} cannot be a tensor element type.");

        if (allocate)
        {
            Data = new Memory<T>(new T[Length]);
        }
        else
        {
            if (data.Value.Length != Length)
                throw new ArgumentException(
                    $"The shape {FormatShape(Shape)} describes {Length} elements; {data.Value.Length} were given.",
                    nameof(data));

            Data = data.Value;
        }
    }

    /// <summary>The element at the given position, one index per dimension.</summary>
    public ref T this[params int[] indices] => ref Data.Span[OffsetOf(indices)];

    /// <summary>Copies the elements into a new array.</summary>
    public T[] ToArray() => Data.ToArray();

    public override Array ToRectangularArray()
    {
        if (Rank == 0)
            throw new InvalidOperationException("A rank-0 tensor is a single element and has no array form.");

        var array = Array.CreateInstance(typeof(T), ShapeArray);

        if (Length == 0)
            return array;

        if (!MemoryMarshal.TryGetArray<T>(Data, out var segment))
            segment = new ArraySegment<T>(Data.ToArray());

        CopyElements(segment.Array, segment.Offset, array, 0, Length);

        return array;
    }

    /// <summary>Copies an array of <typeparamref name="T"/>, of any rank, into a tensor of its shape.</summary>
    internal static Tensor<T> CopyFrom(Array array)
    {
        if (array.GetType().GetElementType() != typeof(T))
            throw new ArgumentException(
                $"Expected an array of {typeof(T).FullName}; got {array.GetType().FullName}.", nameof(array));

        var shape = new int[array.Rank];

        for (var i = 0; i < shape.Length; i++)
            shape[i] = array.GetLength(i);

        var tensor = new Tensor<T>(null, shape, allocate: true);

        if (tensor.Length > 0 && MemoryMarshal.TryGetArray<T>(tensor.Data, out var segment))
            CopyElements(array, 0, segment.Array, segment.Offset, tensor.Length);

        return tensor;
    }

    /// <summary>Copies a rectangular part of the tensor into a new tensor of shape <paramref name="size"/>.</summary>
    public new Tensor<T> CopyRegion(int[] offset, int[] size)
    {
        if (!TensorRegion.Fits(ShapeArray, offset, size))
            throw new ArgumentException($"{this} {TensorRegion.DescribeMissing(offset, size)}.");

        var region = new Tensor<T>(null, (int[])size.Clone(), allocate: true);
        var runs = new TensorRegion.Runs(ShapeArray, offset, size);
        var from = Data.Span;
        var to = region.Data.Span;

        while (runs.MoveNext())
            from.Slice(runs.WholeStart, runs.Count).CopyTo(to.Slice(runs.RegionStart, runs.Count));

        return region;
    }

    private protected override Tensor CopyRegionCore(int[] offset, int[] size) => CopyRegion(offset, size);

    public override void AssignRegion(TensorRegion region)
    {
        if (region == null)
            throw new ArgumentNullException(nameof(region));

        if (!(region.Value is Tensor<T> elements))
            throw new ArgumentException(
                $"{this} cannot take a region of {region.Value.ElementType}: the element type of a tensor is never converted.",
                nameof(region));

        if (!TensorRegion.Fits(ShapeArray, region.OffsetArray, elements.ShapeArray))
            throw new ArgumentException(
                $"{this} {TensorRegion.DescribeMissing(region.Offset, elements.Shape)}.", nameof(region));

        var runs = new TensorRegion.Runs(ShapeArray, region.OffsetArray, elements.ShapeArray);
        var from = elements.Data.Span;
        var to = Data.Span;

        while (runs.MoveNext())
            from.Slice(runs.RegionStart, runs.Count).CopyTo(to.Slice(runs.WholeStart, runs.Count));
    }

    internal override Tensor WithSameBuffer()
        => new Tensor<T>((Memory<T>?)Data, (int[])ShapeArray.Clone(), allocate: false);

    /// <summary>Copies a rectangular part of an array of <typeparamref name="T"/>, of any rank, into a tensor.</summary>
    internal static Tensor<T> CopyRegionFrom(Array array, int[] offset, int[] size)
    {
        var shape = new int[array.Rank];

        for (var i = 0; i < shape.Length; i++)
            shape[i] = array.GetLength(i);

        if (!TensorRegion.Fits(shape, offset, size))
            throw new ArgumentException(
                $"Tensor<{element}>{FormatShape(shape)} {TensorRegion.DescribeMissing(offset, size)}.");

        var region = new Tensor<T>(null, (int[])size.Clone(), allocate: true);

        if (region.Length == 0 || !MemoryMarshal.TryGetArray<T>(region.Data, out var segment))
            return region;

        var runs = new TensorRegion.Runs(shape, offset, size);

        while (runs.MoveNext())
            CopyElements(array, runs.WholeStart, segment.Array, segment.Offset + runs.RegionStart, runs.Count);

        return region;
    }

    // Both arrays hold T in host order, whatever their rank, so this is a block copy.
    // Buffer.BlockCopy takes arrays of primitives only; Float16, BFloat16 and the FP8 types are structs and are pinned.
    static unsafe void CopyElements(Array source, int sourceOffset, Array destination, int destinationOffset, int count)
    {
        var byteCount = (long)count * elementSize;
        var sourceByte = (long)sourceOffset * elementSize;
        var destinationByte = (long)destinationOffset * elementSize;

        if (typeof(T).IsPrimitive && sourceByte + byteCount <= int.MaxValue && destinationByte + byteCount <= int.MaxValue)
        {
            Buffer.BlockCopy(source, (int)sourceByte, destination, (int)destinationByte, (int)byteCount);
            return;
        }

        var from = GCHandle.Alloc(source, GCHandleType.Pinned);

        try
        {
            var to = GCHandle.Alloc(destination, GCHandleType.Pinned);

            try
            {
                Buffer.MemoryCopy(
                    (byte*)from.AddrOfPinnedObject() + sourceByte,
                    (byte*)to.AddrOfPinnedObject() + destinationByte,
                    byteCount,
                    byteCount);
            }
            finally
            {
                to.Free();
            }
        }
        finally
        {
            from.Free();
        }
    }

    int OffsetOf(int[] indices)
    {
        var shape = ShapeArray;

        if (indices == null || indices.Length != shape.Length)
            throw new ArgumentException(
                $"Expected {shape.Length} indices for a tensor of shape {FormatShape(shape)}.", nameof(indices));

        var offset = 0;

        for (var i = 0; i < shape.Length; i++)
        {
            if ((uint)indices[i] >= (uint)shape[i])
                throw new IndexOutOfRangeException(
                    $"Index {indices[i]} is outside dimension {i} of size {shape[i]}.");

            offset = offset * shape[i] + indices[i];
        }

        return offset;
    }

    static int[] CopyShape(int[] shape)
    {
        if (shape == null)
            throw new ArgumentNullException(nameof(shape));

        return (int[])shape.Clone();
    }

    internal override void CopyBytesTo(Span<byte> destination)
    {
        MemoryMarshal.AsBytes(Data.Span).CopyTo(destination);

        if (!BitConverter.IsLittleEndian)
            SwapElements(destination.Slice(0, (int)ByteLength), elementSize);
    }

    internal static Tensor<T> FromBytes(int[] shape, ReadOnlySpan<byte> bytes)
    {
        var tensor = new Tensor<T>(null, shape, allocate: true);
        var target = MemoryMarshal.AsBytes(tensor.Data.Span);

        bytes.CopyTo(target);

        if (!BitConverter.IsLittleEndian)
            SwapElements(target, elementSize);

        // A CLR bool must be 0 or 1; the wire allows any nonzero byte for true.
        if (typeof(T) == typeof(bool))
        {
            for (var i = 0; i < target.Length; i++)
                if (target[i] > 1)
                    target[i] = 1;
        }

        return tensor;
    }

    public override string ToString() => $"Tensor<{ElementType}>{FormatShape(Shape)}";
}
