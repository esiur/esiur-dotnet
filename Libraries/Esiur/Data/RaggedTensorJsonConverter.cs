#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Esiur.Data;

/// <summary>
/// The JSON form of a ragged tensor (docs/tensor-ragged.md, "JSON"):
/// <code>
/// {"dtype":"int32","shape":[2,null],"offsets":[[0,3,4]],"data":"AQAAAAIAAAADAAAABAAAAA=="}
/// </code>
/// with <c>null</c> for a ragged dimension, one list of offsets per ragged dimension, outermost
/// first, and <c>data</c> the base64 of the little-endian, row-major elements. A converter knows
/// the CLR type and nothing of a declaration, so it reads the object form only, which names its own
/// shape; nested arrays are read by <see cref="RaggedTensor.FromJson"/>, against a declaration.
/// </summary>
public sealed class RaggedTensorJsonConverter : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert)
        => typeToConvert == typeof(RaggedTensor)
           || (typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(RaggedTensor<>));

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        if (typeToConvert == typeof(RaggedTensor))
            return new UntypedConverter();

        return (JsonConverter)Activator.CreateInstance(
            typeof(TypedConverter<>).MakeGenericType(typeToConvert.GetGenericArguments()[0]))!;
    }

    sealed class UntypedConverter : JsonConverter<RaggedTensor>
    {
        public override RaggedTensor? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => ReadRagged(ref reader, null);

        public override void Write(Utf8JsonWriter writer, RaggedTensor value, JsonSerializerOptions options)
            => WriteRagged(writer, value);
    }

    sealed class TypedConverter<T> : JsonConverter<RaggedTensor<T>> where T : unmanaged
    {
        static readonly TruIdentifier element = Tensor.GetElementIdentifier(typeof(T))
            ?? throw new NotSupportedException($"{typeof(T).FullName} cannot be a tensor element type.");

        public override RaggedTensor<T>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => (RaggedTensor<T>?)ReadRagged(ref reader, element);

        public override void Write(Utf8JsonWriter writer, RaggedTensor<T> value, JsonSerializerOptions options)
            => WriteRagged(writer, value);
    }

    /// <summary>Writes the object form: <c>dtype</c>, <c>shape</c>, <c>offsets</c>, <c>data</c>, in that order.</summary>
    public static void WriteRagged(Utf8JsonWriter writer, RaggedTensor value)
    {
        if (value.Values.ByteLength > int.MaxValue)
            throw new JsonException($"{value} is too large for one JSON string.");

        var bytes = new byte[value.Values.ByteLength];
        value.Values.CopyBytesTo(bytes);

        writer.WriteStartObject();
        writer.WriteString("dtype", TensorJsonConverter.GetDtype(value.ElementType));

        writer.WriteStartArray("shape");
        foreach (var size in value.Shape)
        {
            if (size == RaggedTensor.RaggedSize)
                writer.WriteNullValue();
            else
                writer.WriteNumberValue(size);
        }
        writer.WriteEndArray();

        writer.WriteStartArray("offsets");
        foreach (var list in value.Offsets)
        {
            writer.WriteStartArray();
            foreach (var offset in list)
                writer.WriteNumberValue(offset);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();

        writer.WriteBase64String("data", bytes);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Reads the object form. <paramref name="declared"/> is the element type the target declares;
    /// a <c>dtype</c> that differs from it is an error. Nested arrays are refused: the target type
    /// does not say which dimensions are ragged.
    /// </summary>
    public static RaggedTensor? ReadRagged(ref Utf8JsonReader reader, TruIdentifier? declared)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;

            case JsonTokenType.StartObject:
                using (var document = JsonDocument.ParseValue(ref reader))
                    return ReadObject(document.RootElement, declared);

            case JsonTokenType.StartArray:
                throw new JsonException("A ragged tensor in nested arrays is read only against its declared type.");

            default:
                throw new JsonException($"A ragged tensor is an object; found {reader.TokenType}.");
        }
    }

    /// <summary>
    /// Reads the object form <c>{dtype, shape, offsets, data}</c>, its members in any order and
    /// others ignored. It is refused for what the binary form refuses (a rank outside 2 to 8,
    /// dimension 0 ragged, no ragged dimension, offsets that do not start at 0, decrease or have
    /// the wrong count, data of the wrong length), a missing member (an object without
    /// <c>offsets</c> is a tensor), a <c>dtype</c> other than the declared element, and an offset
    /// that is not an integer from 0 to 4294967294.
    /// </summary>
    internal static RaggedTensor ReadObject(JsonElement json, TruIdentifier? declared)
    {
        foreach (var member in new[] { "dtype", "shape", "offsets", "data" })
            if (!json.TryGetProperty(member, out _))
                throw new JsonException(member == "offsets"
                    ? "Ragged tensor JSON has no `offsets` member; an object without offsets is a tensor."
                    : $"Ragged tensor JSON has no `{member}` member.");

        var dtypeElement = json.GetProperty("dtype");

        if (dtypeElement.ValueKind != JsonValueKind.String)
            throw new JsonException("The `dtype` of a ragged tensor must be a string.");

        var dtype = dtypeElement.GetString();
        var element = TensorJsonConverter.GetElement(dtype)
            ?? throw new JsonException($"`{dtype}` is not a tensor element type.");

        if (declared != null && declared != element)
            throw new JsonException(
                $"A ragged tensor of {TensorJsonConverter.GetDtype(declared.Value)} is declared and one of {dtype} was given; " +
                "the element type of a tensor is never converted.");

        var shapeElement = json.GetProperty("shape");

        if (shapeElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("The `shape` of a ragged tensor must be an array of sizes.");

        var shape = new List<int>();

        foreach (var size in shapeElement.EnumerateArray())
        {
            if (size.ValueKind == JsonValueKind.Null)
            {
                shape.Add(RaggedTensor.RaggedSize);
                continue;
            }

            long? integer = size.ValueKind != JsonValueKind.Number ? null
                : size.TryGetInt64(out var exact) ? exact
                : size.TryGetDouble(out var number) ? TensorJsonConverter.ToInteger(number) : null;

            if (integer == null || integer < 0 || integer >= TruRagged.RaggedSize)
                throw new JsonException(
                    $"A ragged tensor size is null for a ragged dimension or an integer from 0 to {TruRagged.RaggedSize - 1}; found {size.GetRawText()}.");

            if (integer > int.MaxValue)
                throw new JsonException($"A ragged tensor dimension of {integer} elements is not supported.");

            shape.Add((int)integer.Value);
        }

        // The rank and the structure, with the messages of the descriptor.
        TruRagged descriptor;

        try
        {
            descriptor = RaggedTensor.DescriptorOf(element, shape.ToArray());
        }
        catch (ArgumentException exception)
        {
            throw new JsonException(StripParameter(exception));
        }

        var offsetsElement = json.GetProperty("offsets");

        if (offsetsElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("The `offsets` of a ragged tensor must be an array of arrays of integers.");

        var lists = new List<uint[]>();

        foreach (var list in offsetsElement.EnumerateArray())
        {
            if (list.ValueKind != JsonValueKind.Array)
                throw new JsonException("The `offsets` of a ragged tensor must be an array of arrays of integers.");

            var entries = new uint[list.GetArrayLength()];
            var at = 0;

            foreach (var entry in list.EnumerateArray())
            {
                long? integer = entry.ValueKind != JsonValueKind.Number ? null
                    : entry.TryGetInt64(out var exact) ? exact
                    : entry.TryGetDouble(out var number) ? TensorJsonConverter.ToInteger(number) : null;

                if (integer == null || integer < 0 || integer > RaggedTensor.LargestOffset)
                    throw new JsonException(
                        $"Offset {at} of list {lists.Count} is {entry.GetRawText()}; an offset is an integer from 0 to {RaggedTensor.LargestOffset}.");

                entries[at++] = (uint)integer.Value;
            }

            lists.Add(entries);
        }

        var dataElement = json.GetProperty("data");

        if (dataElement.ValueKind != JsonValueKind.String)
            throw new JsonException("The `data` of a ragged tensor must be a base64 string.");

        var data = TensorJsonConverter.DecodeBase64(dataElement.GetString()!)
            ?? throw new JsonException("The `data` of a ragged tensor is not valid base64.");

        int[] valuesShape;

        try
        {
            valuesShape = RaggedTensor.CheckParts(descriptor, lists.ToArray());
        }
        catch (Exception exception) when (exception is ArgumentException || exception is OverflowException)
        {
            throw new JsonException(exception is ArgumentException argument ? StripParameter(argument) : exception.Message);
        }

        long count;

        try
        {
            count = Tensor.CountElements(valuesShape);
        }
        catch (ArgumentException exception)
        {
            throw new JsonException(StripParameter(exception));
        }

        var expected = count * Tensor.GetElementSize(element);

        if (data.Length != expected)
            throw new JsonException(
                $"{descriptor} with these offsets has {count} elements, {expected} bytes of data; {data.Length} were given.");

        return RaggedTensor.Create(element, shape.ToArray(), lists.ToArray(), Tensor.FromBytes(element, valuesShape, data));
    }

    /// <summary>Reads nested arrays against a declaration with a known rank, by rule 2r.</summary>
    internal static RaggedTensor ReadNested(JsonElement json, TruRagged declared)
    {
        var tree = ToTree(json);
        var element = declared.ElementType;

        return element switch
        {
            TruIdentifier.Bool => RaggedTensor<bool>.FromListCore(declared, tree, o => (bool)Leaf(o, element)),
            TruIdentifier.UInt8 => RaggedTensor<byte>.FromListCore(declared, tree, o => (byte)Leaf(o, element)),
            TruIdentifier.Int8 => RaggedTensor<sbyte>.FromListCore(declared, tree, o => (sbyte)Leaf(o, element)),
            TruIdentifier.UInt16 => RaggedTensor<ushort>.FromListCore(declared, tree, o => (ushort)Leaf(o, element)),
            TruIdentifier.Int16 => RaggedTensor<short>.FromListCore(declared, tree, o => (short)Leaf(o, element)),
            TruIdentifier.UInt32 => RaggedTensor<uint>.FromListCore(declared, tree, o => (uint)Leaf(o, element)),
            TruIdentifier.Int32 => RaggedTensor<int>.FromListCore(declared, tree, o => (int)Leaf(o, element)),
            TruIdentifier.Float32 => RaggedTensor<float>.FromListCore(declared, tree, o => (float)Leaf(o, element)),
            TruIdentifier.UInt64 => RaggedTensor<ulong>.FromListCore(declared, tree, o => (ulong)Leaf(o, element)),
            TruIdentifier.Int64 => RaggedTensor<long>.FromListCore(declared, tree, o => (long)Leaf(o, element)),
            TruIdentifier.Float64 => RaggedTensor<double>.FromListCore(declared, tree, o => (double)Leaf(o, element)),
            TruIdentifier.Float16 => RaggedTensor<Float16>.FromListCore(declared, tree, o => (Float16)Leaf(o, element)),
            TruIdentifier.BFloat16 => RaggedTensor<BFloat16>.FromListCore(declared, tree, o => (BFloat16)Leaf(o, element)),
            TruIdentifier.Float8E4M3 => RaggedTensor<Float8E4M3>.FromListCore(declared, tree, o => (Float8E4M3)Leaf(o, element)),
            TruIdentifier.Float8E5M2 => RaggedTensor<Float8E5M2>.FromListCore(declared, tree, o => (Float8E5M2)Leaf(o, element)),
            _ => throw new JsonException($"{element} is not a tensor element type."),
        };
    }

    static object Leaf(object node, TruIdentifier element)
        => node is JsonElement json ? TensorJsonConverter.ReadElement(json, element) : throw new InvalidCastException();

    /// <summary>Nested arrays as lists, the rest as JSON elements, and <c>null</c> as null.</summary>
    static object? ToTree(JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.Null)
            return null;

        if (json.ValueKind != JsonValueKind.Array)
            return json;

        var list = new List<object?>(json.GetArrayLength());
        foreach (var item in json.EnumerateArray())
            list.Add(ToTree(item));
        return list;
    }

    static string StripParameter(ArgumentException exception)
    {
        var message = exception.Message;
        var parameter = exception.ParamName == null ? null : $" (Parameter '{exception.ParamName}')";
        return parameter != null && message.EndsWith(parameter) ? message.Substring(0, message.Length - parameter.Length) : message;
    }
}
