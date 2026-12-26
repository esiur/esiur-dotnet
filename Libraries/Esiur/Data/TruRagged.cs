using Esiur.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;

#nullable enable

namespace Esiur.Data;

/// <summary>
/// Type descriptor of a ragged tensor (docs/tensor-ragged.md, "Type descriptor"): an element type
/// and a shape whose ragged dimensions have no size.
/// <code>
/// header | element | rank | size[rank]
/// 0x4A (0xCA when nullable) | one tensor element type, never nullable | 2..8, or 0xFF for any
/// rank | UInt32 little-endian each: 0..0xFFFFFFFD a size, 0xFFFFFFFE ragged (~), 0xFFFFFFFF free (*)
/// </code>
/// Dimension 0, the row count, is never ragged, and at least one dimension is. A free size and a
/// free rank belong to a declaration; the descriptor of a value has a known rank and every size
/// fixed or ragged (<see cref="IsFixed"/>).
/// </summary>
public sealed class TruRagged : Tru
{
    /// <summary>Rank byte meaning "any rank"; no sizes follow it.</summary>
    public const byte AnyRankMarker = 0xFF;

    /// <summary>Size meaning "any size" in a declaration.</summary>
    public const uint FreeSize = 0xFFFFFFFF;

    /// <summary>Size marking a ragged dimension, in a declaration and in a value alike.</summary>
    public const uint RaggedSize = 0xFFFFFFFE;

    /// <summary>Lowest rank of a ragged tensor: the rows and one ragged dimension.</summary>
    public const int MinimumRank = 2;

    /// <summary>Highest rank of a ragged tensor.</summary>
    public const int MaximumRank = 8;

    readonly Type runtimeType;
    readonly uint[] sizes;

    /// <summary>The element type: one of the tensor element types.</summary>
    public TruIdentifier ElementType { get; }

    /// <summary>True when the declaration leaves the rank free.</summary>
    public bool AnyRank { get; }

    /// <summary>Number of dimensions. Zero when <see cref="AnyRank"/> is set.</summary>
    public int Rank => sizes.Length;

    /// <summary>
    /// Size of each dimension; <see cref="RaggedSize"/> marks a ragged one and
    /// <see cref="FreeSize"/> a free one.
    /// </summary>
    public IReadOnlyList<uint> Sizes => sizes;

    public override Type RuntimeType => runtimeType;

    /// <summary>A declaration with a free rank: any ragged tensor of this element type.</summary>
    public TruRagged(TruIdentifier elementType, bool nullable)
        : this(elementType, nullable, true, Array.Empty<uint>())
    {
    }

    /// <summary>
    /// A declaration or value descriptor with the given sizes, <see cref="RaggedSize"/> for a
    /// ragged dimension and <see cref="FreeSize"/> for a free one.
    /// </summary>
    public TruRagged(TruIdentifier elementType, bool nullable, uint[] sizes)
        : this(elementType, nullable, false, (uint[])(sizes ?? throw new ArgumentNullException(nameof(sizes))).Clone())
    {
    }

    // Takes ownership of the sizes array: callers pass one nobody else holds.
    TruRagged(TruIdentifier elementType, bool nullable, bool anyRank, uint[] sizes)
    {
        if (!Tensor.IsElementType(elementType))
            throw new ArgumentException($"{elementType} is not a tensor element type.", nameof(elementType));

        if (!anyRank)
        {
            if (sizes.Length < MinimumRank || sizes.Length > MaximumRank)
                throw new ArgumentException($"Ragged tensor rank {sizes.Length} is outside 2 to 8.", nameof(sizes));

            if (sizes[0] == RaggedSize)
                throw new ArgumentException("Dimension 0 of a ragged tensor cannot be ragged.", nameof(sizes));

            if (Array.IndexOf(sizes, RaggedSize) < 0)
                throw new ArgumentException("A ragged tensor has at least one ragged dimension.", nameof(sizes));
        }

        Identifier = TruIdentifier.Ragged;
        Nullable = nullable;
        ElementType = elementType;
        AnyRank = anyRank;
        this.sizes = sizes;
        runtimeType = RaggedTensor.GetRaggedClrType(elementType)!;
    }

    /// <summary>
    /// Builds a declaration from signed sizes, the form <c>TensorShapeAttribute</c> takes:
    /// <see cref="RaggedTensor.RaggedSize"/> (<c>int.MinValue</c>) marks a ragged dimension and
    /// any other negative size is free.
    /// </summary>
    public static TruRagged Declare(TruIdentifier elementType, bool nullable, int[]? shape)
    {
        if (shape == null)
            return new TruRagged(elementType, nullable);

        var sizes = new uint[shape.Length];

        for (var i = 0; i < sizes.Length; i++)
            sizes[i] = shape[i] == RaggedTensor.RaggedSize ? RaggedSize : shape[i] < 0 ? FreeSize : (uint)shape[i];

        return new TruRagged(elementType, nullable, false, sizes);
    }

    /// <summary>The descriptor a value travels with: every size fixed or ragged.</summary>
    public static TruRagged ForValue(RaggedTensor value)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));

        return value.Descriptor;
    }

    internal static TruRagged ForShape(TruIdentifier elementType, int[] shape)
    {
        var sizes = new uint[shape.Length];

        for (var i = 0; i < sizes.Length; i++)
            sizes[i] = shape[i] == RaggedTensor.RaggedSize ? RaggedSize : (uint)shape[i];

        return new TruRagged(elementType, false, false, sizes);
    }

    /// <summary>True when the rank is known and every size is fixed or ragged, as in a value descriptor.</summary>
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

    /// <summary>The ragged dimensions, in order.</summary>
    public int[] RaggedDimensions
    {
        get
        {
            var dimensions = new List<int>();

            for (var i = 0; i < sizes.Length; i++)
                if (sizes[i] == RaggedSize)
                    dimensions.Add(i);

            return dimensions.ToArray();
        }
    }

    /// <summary>
    /// Whether this declaration admits a value with the given descriptor: equal element types,
    /// a free or equal rank, every dimension ragged in both or in neither, and every declared size
    /// free or equal to the value's. A ragged declaration accepts no tensor.
    /// </summary>
    public bool Accepts(Tru? value)
    {
        if (value is not TruRagged ragged || ragged.ElementType != ElementType)
            return false;

        if (AnyRank)
            return true;

        if (ragged.AnyRank || ragged.sizes.Length != sizes.Length)
            return false;

        for (var i = 0; i < sizes.Length; i++)
        {
            var declared = sizes[i];
            var given = ragged.sizes[i];

            if ((declared == RaggedSize) != (given == RaggedSize))
                return false;

            if (declared != FreeSize && declared != given)
                return false;
        }

        return true;
    }

    /// <summary>Whether this declaration admits the ragged value.</summary>
    public bool Accepts(RaggedTensor value) => value != null && Accepts(value.Descriptor);

    /// <summary>
    /// Says why a declared type does not accept a value, as the end of a sentence that starts
    /// with the member ("is declared ... and cannot hold ..."). Returns null when the value is
    /// accepted, and when the declaration is neither a tensor nor a ragged tensor or the value is
    /// none of a tensor, a ragged value or a head of one. A ragged declaration accepts no tensor
    /// and a tensor declaration no ragged value.
    /// </summary>
    internal static string? DescribeMismatch(Tru? declared, object? value)
    {
        if (value == null || !(declared is TruTensor || declared is TruRagged))
            return null;

        string described;
        bool accepted;

        switch (value)
        {
            case RaggedTensor ragged:
                described = ragged.ToString();
                accepted = declared is TruRagged r && r.Accepts(ragged.Descriptor);
                break;
            case TensorHead head when head.Ragged != null:
                described = head.ToString();
                accepted = declared is TruRagged rh && rh.Accepts(head.Ragged.Descriptor);
                break;
            case TensorHead head:
                described = head.ToString();
                accepted = declared is TruTensor th && th.Accepts(head.ElementType, head.ShapeArray);
                break;
            case Tensor tensor when declared is TruRagged:
                described = tensor.ToString();
                accepted = false;
                break;
            case System.Collections.IList list when declared is TruRagged listDeclared && value is not byte[]:
                // A list given for a ragged tensor is checked as the value it becomes (rule 2r);
                // whether its items convert is the caster's business.
                RaggedTensor built;
                try
                {
                    built = RaggedTensor.FromList(listDeclared, list);
                }
                catch (Exception)
                {
                    return null;
                }
                described = built.ToString();
                accepted = listDeclared.Accepts(built.Descriptor);
                break;
            default:
                return null;
        }

        if (accepted)
            return null;

        return $"is declared {DeclaredText(declared!)} and cannot hold {described}.";
    }

    /// <summary>The declaration as an error names it: without the <c>?</c> of a nullable one.</summary>
    internal static string DeclaredText(Tru declared)
    {
        var text = declared.ToString();
        return declared.Nullable && text.EndsWith("?") ? text.Substring(0, text.Length - 1) : text;
    }

    /// <summary>
    /// Exact structural comparison: element type, rank and every size, a ragged dimension equal
    /// only to a ragged one and a free size only to a free one. Nullability is not compared, as
    /// for the other descriptors. Use <see cref="Accepts(Tru)"/> to test a value against a
    /// declaration.
    /// </summary>
    public override bool Match(Tru other)
    {
        if (other is not TruRagged ragged)
            return false;

        if (ragged.ElementType != ElementType || ragged.AnyRank != AnyRank || ragged.sizes.Length != sizes.Length)
            return false;

        for (var i = 0; i < sizes.Length; i++)
            if (sizes[i] != ragged.sizes[i])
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
    /// Reads a ragged tensor descriptor whose header byte has already been consumed, with the
    /// checks of docs/tensor-ragged.md ("Type descriptor") in their order.
    /// <paramref name="offset"/> points at the element type; on return it is past the last size.
    /// </summary>
    internal static TruRagged ParseBody(byte[] data, ref uint offset, bool nullable)
    {
        // 1. The header, the element and the rank.
        if (offset + 2 > (uint)data.Length)
            throw new ParserLimitException("Truncated ragged tensor type descriptor.");

        // 2 and 3: the checks of the tensor parser, with its messages.
        var elementHeader = data[offset++];

        if ((elementHeader & 0x80) != 0)
            throw new ParserLimitException("A tensor element type cannot be nullable.");

        var element = (TruIdentifier)elementHeader;

        if (!Tensor.IsElementType(element))
            throw new ParserLimitException($"TRU 0x{elementHeader:x} is not a tensor element type.");

        // 4. Any rank: complete, no size follows.
        var rank = data[offset++];

        if (rank == AnyRankMarker)
            return new TruRagged(element, nullable);

        // 5. A rank outside 2 to 8.
        if (rank < MinimumRank || rank > MaximumRank)
            throw new ParserLimitException($"Ragged tensor rank {rank} is outside 2 to 8.");

        // 6. The sizes.
        if ((ulong)offset + (ulong)rank * 4 > (ulong)data.Length)
            throw new ParserLimitException("Truncated ragged tensor type descriptor.");

        var sizes = new uint[rank];

        for (var i = 0; i < rank; i++)
        {
            sizes[i] = (uint)(data[offset]
                              | data[offset + 1] << 8
                              | data[offset + 2] << 16
                              | data[offset + 3] << 24);
            offset += 4;
        }

        // 7 and 8: the structure.
        if (sizes[0] == RaggedSize)
            throw new ParserLimitException("Dimension 0 of a ragged tensor cannot be ragged.");

        if (Array.IndexOf(sizes, RaggedSize) < 0)
            throw new ParserLimitException("A ragged tensor has at least one ragged dimension.");

        return new TruRagged(element, nullable, false, sizes);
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

    public override Tru Copy() => new TruRagged(ElementType, Nullable, AnyRank, sizes);

    public override Tru ToNullable() => new TruRagged(ElementType, true, AnyRank, sizes);

    internal Tru ToNonNullable() => new TruRagged(ElementType, false, AnyRank, sizes);

    /// <summary>For example <c>Ragged&lt;Int32&gt;[*,~,768]</c>; no brackets when the rank is free.</summary>
    public override string ToString()
    {
        var text = $"Ragged<{ElementType}>";

        if (!AnyRank)
            text += "[" + string.Join(",", sizes.Select(size =>
                size == FreeSize ? "*" : size == RaggedSize ? "~" : size.ToString())) + "]";

        return Nullable ? text + "?" : text;
    }
}
