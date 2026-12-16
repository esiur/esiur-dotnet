#nullable enable
using System;
using System.Collections.Generic;
using Esiur.Resource;

namespace Esiur.Data;

/// <summary>
/// What a head of a ragged value carries besides its values tensor (docs/tensor-ragged.md,
/// "Heads"): the ragged descriptor, every size fixed or ragged, and the offsets, which travel with
/// the head. The elements are read as regions of the values tensor.
/// </summary>
public sealed class RaggedHead
{
    /// <summary>The descriptor of the ragged value: its element type and its shape, every size fixed or ragged.</summary>
    public TruRagged Descriptor { get; }

    /// <summary>One offset list per ragged dimension, outermost first.</summary>
    public uint[][] Offsets { get; }

    internal RaggedHead(TruRagged descriptor, uint[][] offsets)
    {
        Descriptor = descriptor;
        Offsets = offsets;
    }

    /// <summary>The content length of the head as it travels: the bytes of its offsets.</summary>
    public long ContentLength
    {
        get
        {
            long entries = 0;
            foreach (var list in Offsets)
                entries += list.Length;
            return entries * 4;
        }
    }

    /// <summary>The shape of the ragged value, <see cref="RaggedTensor.RaggedSize"/> for a ragged dimension.</summary>
    internal int[] Shape
    {
        get
        {
            var shape = new int[Descriptor.Rank];
            for (var i = 0; i < shape.Length; i++)
                shape[i] = Descriptor.Sizes[i] == TruRagged.RaggedSize ? RaggedTensor.RaggedSize : (int)Descriptor.Sizes[i];
            return shape;
        }
    }
}

/// <summary>
/// A tensor without its elements: the element type and the shape (docs/tensor-large.md). A node
/// sends it in place of a tensor that does not fit the limits of its peer, and the peer reads
/// the elements it wants with <c>GetPropertyRegion</c>. On the wire it is a tensor whose content
/// is empty although its shape is not, and it is valid only as the state of a property.
/// <para>
/// The head of a ragged value (docs/tensor-ragged.md, "Heads") is the head of its <b>values
/// tensor</b>, whose <see cref="Ragged"/> holds the ragged descriptor and the offsets. Everything
/// that plans, loads, bounds or reads a head works on the values tensor: <see cref="ElementType"/>,
/// <see cref="Shape"/> and <see cref="ByteLength"/> describe it. <see cref="ToString"/> and the
/// composer write the ragged descriptor and the offsets.
/// </para>
/// </summary>
public sealed class TensorHead
{
    readonly int[] shape;

    /// <summary>The element type of the tensor.</summary>
    public TruIdentifier ElementType { get; }

    /// <summary>The shape of the tensor, one size per dimension.</summary>
    public IReadOnlyList<int> Shape => shape;

    public int Rank => shape.Length;

    /// <summary>Number of elements. It may be more than a <see cref="Tensor"/> can hold.</summary>
    public long Length { get; }

    /// <summary>Bytes of the elements.</summary>
    public long ByteLength => Length * Tensor.GetElementSize(ElementType);

    internal int[] ShapeArray => shape;

    /// <summary>The ragged descriptor and the offsets of a ragged head; null for the head of a tensor.</summary>
    public RaggedHead? Ragged { get; }

    public TensorHead(TruIdentifier elementType, params int[] shape)
        : this(elementType, shape, null)
    {
    }

    internal TensorHead(TruIdentifier elementType, int[] shape, RaggedHead? ragged, bool allowEmpty = false)
    {
        if (!Tensor.IsElementType(elementType))
            throw new ArgumentException($"{elementType} is not a tensor element type.", nameof(elementType));
        if (shape == null)
            throw new ArgumentNullException(nameof(shape));
        if (shape.Length > Tensor.MaximumRank)
            throw new ArgumentException($"A tensor has at most {Tensor.MaximumRank} dimensions.", nameof(shape));

        long length = 1;

        foreach (var size in shape)
        {
            if (size < 0)
                throw new ArgumentException("A size cannot be negative.", nameof(shape));

            length = checked(length * size);
        }

        // The byte length has to be a number too.
        _ = checked(length * Tensor.GetElementSize(elementType));

        if (length == 0 && !allowEmpty)
            throw new ArgumentException("A tensor without elements has no head.", nameof(shape));

        if (ragged != null && ragged.Descriptor.ElementType != elementType)
            throw new ArgumentException($"{ragged.Descriptor} has no values Tensor<{elementType}>.", nameof(ragged));

        ElementType = elementType;
        this.shape = (int[])shape.Clone();
        Length = length;
        Ragged = ragged;
    }

    /// <summary>The head of a tensor.</summary>
    public static TensorHead Of(Tensor tensor)
        => new TensorHead(tensor.ElementType, tensor.ShapeArray);

    /// <summary>
    /// The element type and the shape of a tensor this side has, which may have no elements: what a
    /// handle that holds no lease describes itself with (<see cref="Protocol.TensorLease.IsLocal"/>).
    /// It is never sent: a tensor without elements travels inline.
    /// </summary>
    internal static TensorHead OfLocal(Tensor tensor)
        => new TensorHead(tensor.ElementType, tensor.ShapeArray, null, allowEmpty: true);

    /// <summary>
    /// The head of a ragged value: the head of its values tensor with its offsets. A value without
    /// elements has no head.
    /// </summary>
    public static TensorHead Of(RaggedTensor value)
        => new TensorHead(value.ElementType, value.Values.ShapeArray, new RaggedHead(value.Descriptor, value.Offsets));

    /// <summary>The head of a tensor or of a ragged value.</summary>
    internal static TensorHead OfValue(object value) => value switch
    {
        Tensor tensor => Of(tensor),
        RaggedTensor ragged => Of(ragged),
        _ => throw new ArgumentException($"{value?.GetType().Name ?? "null"} has no head.", nameof(value)),
    };

    /// <summary>
    /// How a region message names the value: <c>Tensor&lt;Float32&gt;[2,3]</c>, or for a ragged
    /// head <c>Ragged&lt;Float32&gt;[2,~,1024] with values Tensor&lt;Float32&gt;[4000,1024]</c>.
    /// </summary>
    public string DescribeWithValues()
        => Ragged != null ? $"{this} with values Tensor<{ElementType}>{Tensor.FormatShape(shape)}" : ToString();

    /// <summary>
    /// The descriptor of the value the head stands for: the ragged descriptor of a ragged head,
    /// the tensor's otherwise. What a declaration is checked against.
    /// </summary>
    internal Tru ValueDescriptor => Ragged != null ? Ragged.Descriptor : Descriptor;

    internal TruTensor Descriptor
    {
        get
        {
            var sizes = new uint[shape.Length];

            for (var i = 0; i < sizes.Length; i++)
                sizes[i] = (uint)shape[i];

            return new TruTensor(ElementType, false, sizes);
        }
    }

    /// <summary>
    /// Reads a head from a parsed TDU: a tensor with every size fixed and at least one element,
    /// and no content; or, where <paramref name="allowRagged"/> is true, a ragged value with a
    /// fixed descriptor whose content is its offsets and nothing else, and at least one element
    /// (docs/tensor-ragged.md, "Heads"). The caller decides whether the position allows one;
    /// anywhere else the same bytes are the parse error of a value whose content disagrees with
    /// its shape.
    /// </summary>
    /// <param name="allowRagged">
    /// Whether a ragged head is valid here: true in the seven positions of "Heads", false for the
    /// <c>Value</c> of a region notification and of a region reply.
    /// </param>
    /// <param name="warehouse">
    /// Whose parser limits apply: a ragged content is checked against its allocation limit (rule 2
    /// of "Validation of a value") before its offsets are read.
    /// </param>
    internal static bool TryRead(ParsedTdu tdu, out TensorHead? head, bool allowRagged = false, Warehouse? warehouse = null)
    {
        head = null;

        if (tdu.Metadata is TruRagged ragged)
        {
            if (!allowRagged || tdu.Identifier != TduIdentifier.Typed || tdu.PayloadLength == 0 || !ragged.IsFixed)
                return false;

            // The content length, before an offset is read or copied.
            ParserGuard.EnsureAllocation(warehouse, tdu.PayloadLength, "ragged tensor head");

            if (!RaggedTensor.TryReadHead(ragged, tdu.Data, tdu.PayloadOffset, tdu.PayloadLength, out var offsets, out var valuesShape))
                return false;

            try
            {
                head = new TensorHead(ragged.ElementType, valuesShape!, new RaggedHead(ragged, offsets!));
            }
            catch (Exception exception) when (exception is OverflowException || exception is ArgumentException)
            {
                throw new ParserLimitException($"{ragged} is larger than this library can address.");
            }

            return true;
        }

        if (tdu.PayloadLength != 0 || !(tdu.Metadata is TruTensor tru) || !tru.IsFixed || tru.ByteLength == 0)
            return false;

        var shape = new int[tru.Rank];

        for (var i = 0; i < shape.Length; i++)
        {
            if (tru.Sizes[i] > int.MaxValue)
                throw new ParserLimitException($"Tensor dimension of {tru.Sizes[i]} elements is not supported.");

            shape[i] = (int)tru.Sizes[i];
        }

        try
        {
            head = new TensorHead(tru.ElementType, shape);
        }
        catch (OverflowException)
        {
            throw new ParserLimitException($"{tru} is larger than this library can address.");
        }

        return true;
    }

    /// <summary><c>Tensor&lt;Float32&gt;[2,3]</c>, or <c>Ragged&lt;Float32&gt;[2,~,1024]</c>: the descriptor of the value.</summary>
    public override string ToString()
        => Ragged != null ? Ragged.Descriptor.ToString() : $"Tensor<{ElementType}>{Tensor.FormatShape(shape)}";
}
