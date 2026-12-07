using System;
using Esiur.Data;
using MongoDB.Bson;

namespace Esiur.Stores.MongoDB;

/// <summary>
/// A tensor in a document: its stored form, the bytes <see cref="Tensor.Compose"/> gives, as one
/// binary value (docs/tensor-type.md, "Stores"). The binary subtype tells it from a
/// <c>byte[]</c> property, which the driver writes with subtype 0.
/// </summary>
public static class TensorBson
{
    /// <summary>The binary subtype of a stored tensor.</summary>
    public const BsonBinarySubType SubType = BsonBinarySubType.UserDefined;

    /// <summary>Whether a value is stored this way: a tensor or a rectangular array.</summary>
    public static bool IsTensor(object value)
        => value is Tensor || (value != null && Tensor.IsRectangularArrayType(value.GetType()));

    /// <summary>The stored form of a tensor or of a rectangular array, which is a tensor to every reader.</summary>
    public static BsonBinaryData Compose(object value)
    {
        var tensor = value as Tensor
            ?? (value != null && Tensor.IsRectangularArrayType(value.GetType())
                ? Tensor.FromArray((Array)value)
                : throw new ArgumentException("The value is not a tensor.", nameof(value)));

        return new BsonBinaryData(tensor.Compose(), SubType);
    }

    /// <summary>
    /// Reads a stored tensor. False for every value that is not one; a value that has the
    /// subtype of a tensor and is not one is refused with a <see cref="FormatException"/>.
    /// </summary>
    public static bool TryParse(BsonValue value, out Tensor tensor)
    {
        if (value is BsonBinaryData binary && binary.SubType == SubType)
        {
            tensor = Tensor.Parse(binary.Bytes);
            return true;
        }

        tensor = null;
        return false;
    }
}
