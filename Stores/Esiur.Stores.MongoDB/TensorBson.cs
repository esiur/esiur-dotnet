using System;
using Esiur.Data;
using MongoDB.Bson;

namespace Esiur.Stores.MongoDB;

/// <summary>
/// A tensor in a document: its stored form, the bytes <see cref="Tensor.Compose"/> gives, as one
/// binary value (docs/tensor-type.md, "Stores"). The binary subtype tells it from a
/// <c>byte[]</c> property, which the driver writes with subtype 0. A ragged tensor is stored the
/// same way, with <see cref="RaggedTensor.Compose"/> and the same subtype; the descriptor byte
/// after the TDU header tells the two apart (docs/tensor-ragged.md, "Stored form").
/// </summary>
public static class TensorBson
{
    /// <summary>The binary subtype of a stored tensor or ragged tensor.</summary>
    public const BsonBinarySubType SubType = BsonBinarySubType.UserDefined;

    /// <summary>Whether a value is stored this way: a tensor, a rectangular array or a ragged tensor.</summary>
    public static bool IsTensor(object value)
        => value is Tensor || value is RaggedTensor || (value != null && Tensor.IsRectangularArrayType(value.GetType()));

    /// <summary>
    /// The stored form of a tensor, of a rectangular array, which is a tensor to every reader, or
    /// of a ragged tensor.
    /// </summary>
    public static BsonBinaryData Compose(object value)
    {
        if (value is RaggedTensor ragged)
            return new BsonBinaryData(ragged.Compose(), SubType);

        var tensor = value as Tensor
            ?? (value != null && Tensor.IsRectangularArrayType(value.GetType())
                ? Tensor.FromArray((Array)value)
                : throw new ArgumentException("The value is not a tensor.", nameof(value)));

        return new BsonBinaryData(tensor.Compose(), SubType);
    }

    /// <summary>
    /// Reads a stored tensor. False for every value that is not one; a value that has the
    /// subtype of a tensor and is not one (a ragged tensor included) is refused with a
    /// <see cref="FormatException"/>. <see cref="TryParseValue"/> reads both.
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

    /// <summary>
    /// Reads a stored tensor or ragged tensor, told apart by the descriptor byte after the TDU
    /// header. False for every value that has not the subtype; a value that has it and is
    /// neither is refused with a <see cref="FormatException"/>.
    /// </summary>
    public static bool TryParseValue(BsonValue value, out object parsed)
    {
        if (value is BsonBinaryData binary && binary.SubType == SubType)
        {
            var bytes = binary.Bytes;

            parsed = IsStoredRagged(bytes) ? RaggedTensor.Parse(bytes) : Tensor.Parse(bytes);
            return true;
        }

        parsed = null;
        return false;
    }

    /// <summary>
    /// Whether stored bytes hold a ragged tensor: a typed TDU whose descriptor byte, after the
    /// header and its length bytes, is the ragged identifier, nullable or not (<c>0x4A</c>,
    /// <c>0xCA</c>). Nothing is parsed; the parser checks the rest.
    /// </summary>
    public static bool IsStoredRagged(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
            return false;

        var header = bytes[0];

        // A typed TDU: its class and identifier are Typed, and bits 3 to 5 count its length bytes.
        if ((header & 0xC7) != 0x80)
            return false;

        var at = 1 + ((header >> 3) & 0x7);

        return at < bytes.Length && (bytes[at] & 0x7F) == (byte)TruIdentifier.Ragged;
    }
}
