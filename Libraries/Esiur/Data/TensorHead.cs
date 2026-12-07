#nullable enable
using System;
using System.Collections.Generic;

namespace Esiur.Data;

/// <summary>
/// A tensor without its elements: the element type and the shape (docs/tensor-large.md). A node
/// sends it in place of a tensor that does not fit the limits of its peer, and the peer reads
/// the elements it wants with <c>GetPropertyRegion</c>. On the wire it is a tensor whose content
/// is empty although its shape is not, and it is valid only as the state of a property.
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

    public TensorHead(TruIdentifier elementType, params int[] shape)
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

        if (length == 0)
            throw new ArgumentException("A tensor without elements has no head.", nameof(shape));

        ElementType = elementType;
        this.shape = (int[])shape.Clone();
        Length = length;
    }

    /// <summary>The head of a tensor.</summary>
    public static TensorHead Of(Tensor tensor)
        => new TensorHead(tensor.ElementType, tensor.ShapeArray);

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
    /// and no content. The caller decides whether the position allows one; anywhere else the
    /// same bytes are the parse error of a tensor whose content disagrees with its shape.
    /// </summary>
    internal static bool TryRead(ParsedTdu tdu, out TensorHead? head)
    {
        head = null;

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

    public override string ToString() => $"Tensor<{ElementType}>{Tensor.FormatShape(shape)}";
}
