using Esiur.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;

#nullable enable

namespace Esiur.Data;

/// <summary>
/// Type descriptor of a tensor: element type, rank and one size per dimension.
/// <para>
/// In a declaration (a member, argument or return type) the rank may be left free and any size
/// may be free. The descriptor that travels with a value always has every size fixed, which is
/// how a tensor value carries its shape.
/// </para>
/// <code>
/// header | element | rank | size[rank]
/// 0x49 (0xC9 when nullable) | one element type, never nullable | 0..8, or 0xFF for any rank |
/// UInt32 little-endian each, 0xFFFFFFFF for a free size
/// </code>
/// </summary>
public sealed class TruTensor : Tru
{
    /// <summary>Rank byte meaning "any rank"; no sizes follow it.</summary>
    public const byte AnyRankMarker = 0xFF;

    /// <summary>Size meaning "any size" in a declaration.</summary>
    public const uint FreeSize = 0xFFFFFFFF;

    readonly Type runtimeType;
    readonly uint[] sizes;

    /// <summary>The element type: one of the fixed-width primitives.</summary>
    public TruIdentifier ElementType { get; }

    /// <summary>True when the declaration leaves the rank free.</summary>
    public bool AnyRank { get; }

    /// <summary>Number of dimensions. Zero when <see cref="AnyRank"/> is set.</summary>
    public int Rank => sizes.Length;

    /// <summary>Size of each dimension; <see cref="FreeSize"/> marks a free one.</summary>
    public IReadOnlyList<uint> Sizes => sizes;

    public override Type RuntimeType => runtimeType;

    /// <summary>A declaration with a free rank: any tensor of this element type.</summary>
    public TruTensor(TruIdentifier elementType, bool nullable)
        : this(elementType, nullable, true, Array.Empty<uint>())
    {
    }

    /// <summary>A declaration or value descriptor with the given sizes.</summary>
    public TruTensor(TruIdentifier elementType, bool nullable, uint[] sizes)
        : this(elementType, nullable, false, (uint[])(sizes ?? throw new ArgumentNullException(nameof(sizes))).Clone())
    {
    }

    // Takes ownership of the sizes array: callers pass one nobody else holds.
    TruTensor(TruIdentifier elementType, bool nullable, bool anyRank, uint[] sizes)
    {
        if (!Tensor.IsElementType(elementType))
            throw new ArgumentException($"{elementType} is not a tensor element type.", nameof(elementType));

        if (sizes.Length > Tensor.MaximumRank)
            throw new ArgumentException(
                $"A tensor has at most {Tensor.MaximumRank} dimensions; {sizes.Length} were given.", nameof(sizes));

        Identifier = TruIdentifier.Tensor;
        Nullable = nullable;
        ElementType = elementType;
        AnyRank = anyRank;
        this.sizes = sizes;
        runtimeType = Tensor.GetTensorClrType(elementType);
    }

    /// <summary>The descriptor a value travels with: every size fixed.</summary>
    public static TruTensor ForValue(Tensor tensor)
    {
        if (tensor == null)
            throw new ArgumentNullException(nameof(tensor));

        var shape = tensor.ShapeArray;
        var sizes = new uint[shape.Length];

        for (var i = 0; i < sizes.Length; i++)
            sizes[i] = (uint)shape[i];

        return new TruTensor(tensor.ElementType, false, false, sizes);
    }

    /// <summary>
    /// Builds a declaration from signed sizes, where a negative size is free. This is the form
    /// <c>TensorShapeAttribute</c> takes.
    /// </summary>
    public static TruTensor Declare(TruIdentifier elementType, bool nullable, int[]? shape)
    {
        if (shape == null)
            return new TruTensor(elementType, nullable);

        var sizes = new uint[shape.Length];

        for (var i = 0; i < sizes.Length; i++)
            sizes[i] = shape[i] < 0 ? FreeSize : (uint)shape[i];

        return new TruTensor(elementType, nullable, false, sizes);
    }

    /// <summary>True when the rank and every size are known, as in a value descriptor.</summary>
    public bool IsFixed
    {
        get
        {
            if (AnyRank)
                return false;

            foreach (var size in sizes)
                if (size == FreeSize)
                    return false;

            return true;
        }
    }

    /// <summary>
    /// Bytes the elements of a fixed descriptor occupy. Saturates at <see cref="ulong.MaxValue"/>,
    /// so a hostile shape cannot wrap around to a small number.
    /// </summary>
    public ulong ByteLength
    {
        get
        {
            ulong total = (ulong)Tensor.GetElementSize(ElementType);

            foreach (var size in sizes)
            {
                if (size == 0)
                    return 0;

                total = ParserGuard.MultiplySaturated(total, size);
            }

            return total;
        }
    }

    /// <summary>The shape of a fixed descriptor as array sizes.</summary>
    internal int[] ToShape()
    {
        var shape = new int[sizes.Length];

        for (var i = 0; i < shape.Length; i++)
            shape[i] = checked((int)sizes[i]);

        return shape;
    }

    /// <summary>
    /// Whether this declaration admits a value with the given descriptor: equal element types,
    /// an equal or free rank, and every size equal or free.
    /// </summary>
    public bool Accepts(TruTensor value)
    {
        if (value == null || value.ElementType != ElementType)
            return false;

        if (AnyRank)
            return true;

        if (value.AnyRank || value.sizes.Length != sizes.Length)
            return false;

        for (var i = 0; i < sizes.Length; i++)
            if (sizes[i] != FreeSize && sizes[i] != value.sizes[i])
                return false;

        return true;
    }

    /// <summary>Whether this declaration admits the tensor.</summary>
    public bool Accepts(Tensor tensor)
        => tensor != null && Accepts(tensor.ElementType, tensor.ShapeArray);

    internal bool Accepts(TruIdentifier element, int[] shape)
    {
        if (element != ElementType)
            return false;

        if (AnyRank)
            return true;

        if (shape.Length != sizes.Length)
            return false;

        for (var i = 0; i < sizes.Length; i++)
            if (sizes[i] != FreeSize && sizes[i] != (uint)shape[i])
                return false;

        return true;
    }

    /// <summary>
    /// Says why a declared type does not accept a value, as the end of a sentence that starts
    /// with the member ("is declared ... and cannot hold ..."). Returns null when the value is
    /// accepted, and when the declaration or the value is not a tensor: those cases belong to
    /// the ordinary type rules.
    /// </summary>
    public static string? DescribeMismatch(Tru? declared, object? value)
    {
        // A ragged declaration, a ragged value and a head take the ragged rules: a ragged
        // declaration accepts no tensor and a tensor declaration no ragged value
        // (docs/tensor-ragged.md, "Type descriptor").
        if (declared is TruRagged || value is RaggedTensor || value is TensorHead)
            return TruRagged.DescribeMismatch(declared, value);

        if (declared is not TruTensor declaration || value == null)
            return null;

        TruIdentifier element;
        int[] shape;

        if (value is Tensor tensor)
        {
            element = tensor.ElementType;
            shape = tensor.ShapeArray;
        }
        else if (value is Esiur.Protocol.TensorSource source)
        {
            element = TruIdentifier.UInt8;
            shape = new[] { (int)source.Length };
        }
        else if (value is Array array && Tensor.IsRectangularArrayType(array.GetType()))
        {
            // T[,] is sent as a tensor of its own shape.
            element = Tensor.GetElementIdentifier(array.GetType().GetElementType())!.Value;
            shape = new int[array.Rank];

            for (var i = 0; i < shape.Length; i++)
                shape[i] = array.GetLength(i);
        }
        else if (value is System.Collections.IList list && value is not byte[])
        {
            // A list of numbers stands for the rank-1 tensor of the declared element type that
            // casting makes of it; whether its items convert is the caster's business.
            element = declaration.ElementType;
            shape = new[] { list.Count };
        }
        else
        {
            return null;
        }

        if (declaration.Accepts(element, shape))
            return null;

        var declaredText = declaration.Nullable
            ? ((TruTensor)declaration.ToNonNullable()).ToString()
            : declaration.ToString();

        return $"is declared {declaredText} and cannot hold Tensor<{element}>{Tensor.FormatShape(shape)}.";
    }

    /// <summary>
    /// Exact structural comparison: element type, rank and every size. Nullability is not
    /// compared, as for the other descriptors. <see cref="Tru.Equals(object)"/> is defined by
    /// this, so it must stay symmetric; use <see cref="Accepts(TruTensor)"/> to test a value
    /// against a declaration.
    /// </summary>
    public override bool Match(Tru other)
    {
        if (other is not TruTensor tensor)
            return false;

        if (tensor.ElementType != ElementType || tensor.AnyRank != AnyRank || tensor.sizes.Length != sizes.Length)
            return false;

        for (var i = 0; i < sizes.Length; i++)
            if (sizes[i] != tensor.sizes[i])
                return false;

        return true;
    }

    public override byte[] Compose(EpConnection connection)
    {
        var composed = new byte[AnyRank ? 3 : 3 + sizes.Length * 4];

        composed[0] = Nullable ? (byte)(0x80 | (byte)Identifier) : (byte)Identifier;
        composed[1] = (byte)ElementType;

        if (AnyRank)
        {
            composed[2] = AnyRankMarker;
            return composed;
        }

        composed[2] = (byte)sizes.Length;

        for (var i = 0; i < sizes.Length; i++)
        {
            var size = sizes[i];
            var offset = 3 + i * 4;
            composed[offset] = (byte)size;
            composed[offset + 1] = (byte)(size >> 8);
            composed[offset + 2] = (byte)(size >> 16);
            composed[offset + 3] = (byte)(size >> 24);
        }

        return composed;
    }

    /// <summary>
    /// Reads a tensor descriptor whose header byte has already been consumed.
    /// <paramref name="offset"/> points at the element type; on return it is past the last size.
    /// </summary>
    internal static TruTensor ParseBody(byte[] data, ref uint offset, bool nullable)
    {
        if (offset + 2 > (uint)data.Length)
            throw new ParserLimitException("Truncated tensor type descriptor.");

        var elementHeader = data[offset++];

        if ((elementHeader & 0x80) != 0)
            throw new ParserLimitException("A tensor element type cannot be nullable.");

        var element = (TruIdentifier)elementHeader;

        if (!Tensor.IsElementType(element))
            throw new ParserLimitException($"TRU 0x{elementHeader:x} is not a tensor element type.");

        var rank = data[offset++];

        if (rank == AnyRankMarker)
            return new TruTensor(element, nullable);

        if (rank > Tensor.MaximumRank)
            throw new ParserLimitException(
                $"Tensor rank {rank} exceeds the maximum of {Tensor.MaximumRank}.");

        if ((ulong)offset + (ulong)rank * 4 > (ulong)data.Length)
            throw new ParserLimitException("Truncated tensor type descriptor.");

        var sizes = new uint[rank];

        for (var i = 0; i < rank; i++)
        {
            sizes[i] = (uint)(data[offset]
                              | data[offset + 1] << 8
                              | data[offset + 2] << 16
                              | data[offset + 3] << 24);
            offset += 4;
        }

        return new TruTensor(element, nullable, false, sizes);
    }

    public override void SetNull(List<byte> flags)
    {
        Nullable = flags.FirstOrDefault() == 2;
        if (flags.Count > 0)
            flags.RemoveAt(0);
    }

    public override void SetNull(byte flag)
    {
        Nullable = flag == 2;
    }

    public override void SetNotNull(List<byte> flags)
    {
        Nullable = flags.FirstOrDefault() != 1;
        if (flags.Count > 0)
            flags.RemoveAt(0);
    }

    public override void SetNotNull(byte flag)
    {
        Nullable = flag != 1;
    }

    public override Tru Copy() => new TruTensor(ElementType, Nullable, AnyRank, sizes);

    public override Tru ToNullable() => new TruTensor(ElementType, true, AnyRank, sizes);

    internal Tru ToNonNullable() => new TruTensor(ElementType, false, AnyRank, sizes);

    /// <summary>For example <c>Tensor&lt;Float32&gt;[*,768]</c>; no brackets when the rank is free.</summary>
    public override string ToString()
    {
        var text = $"Tensor<{ElementType}>";

        if (!AnyRank)
            text += "[" + string.Join(",", sizes.Select(size => size == FreeSize ? "*" : size.ToString())) + "]";

        return Nullable ? text + "?" : text;
    }
}
