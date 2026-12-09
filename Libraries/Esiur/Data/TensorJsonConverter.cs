#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Esiur.Data;

/// <summary>
/// The JSON form of a tensor (docs/tensor-type.md, "Tooling"):
/// <code>
/// { "dtype": "float32", "shape": [2, 3], "data": "AAAAPwAAgD4AAIA/AAAAQAAAQEAAAIBA" }
/// </code>
/// with <c>data</c> the base64 of the little-endian, row-major elements, exactly as they travel
/// on the wire. The reader also accepts nested arrays of numbers where the element type is known
/// from the target type, so a tensor can be written by hand.
/// </summary>
public sealed class TensorJsonConverter : JsonConverterFactory
{
    /// <summary>
    /// The largest magnitude a 64-bit element may have in the nested-array form. JSON numbers
    /// beyond it do not survive every reader, so such values need the object form.
    /// </summary>
    public const long MaximumNestedInteger = 9007199254740991;

    public override bool CanConvert(Type typeToConvert)
        => typeToConvert == typeof(Tensor)
           || (typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(Tensor<>));

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        if (typeToConvert == typeof(Tensor))
            return new UntypedConverter();

        return (JsonConverter)Activator.CreateInstance(
            typeof(TypedConverter<>).MakeGenericType(typeToConvert.GetGenericArguments()[0]))!;
    }

    sealed class UntypedConverter : JsonConverter<Tensor>
    {
        public override Tensor? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => ReadTensor(ref reader, null);

        public override void Write(Utf8JsonWriter writer, Tensor value, JsonSerializerOptions options)
            => WriteTensor(writer, value);
    }

    sealed class TypedConverter<T> : JsonConverter<Tensor<T>> where T : unmanaged
    {
        static readonly TruIdentifier element = Tensor.GetElementIdentifier(typeof(T))
            ?? throw new NotSupportedException($"{typeof(T).FullName} cannot be a tensor element type.");

        public override Tensor<T>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => (Tensor<T>?)ReadTensor(ref reader, element);

        public override void Write(Utf8JsonWriter writer, Tensor<T> value, JsonSerializerOptions options)
            => WriteTensor(writer, value);
    }

    /// <summary>The name an element type has in the <c>dtype</c> member.</summary>
    public static string GetDtype(TruIdentifier element) => element switch
    {
        TruIdentifier.Bool => "bool",
        TruIdentifier.UInt8 => "uint8",
        TruIdentifier.Int8 => "int8",
        TruIdentifier.UInt16 => "uint16",
        TruIdentifier.Int16 => "int16",
        TruIdentifier.UInt32 => "uint32",
        TruIdentifier.Int32 => "int32",
        TruIdentifier.UInt64 => "uint64",
        TruIdentifier.Int64 => "int64",
        TruIdentifier.Float16 => "float16",
        TruIdentifier.BFloat16 => "bfloat16",
        TruIdentifier.Float8E4M3 => "float8_e4m3fn",
        TruIdentifier.Float8E5M2 => "float8_e5m2",
        TruIdentifier.Float32 => "float32",
        TruIdentifier.Float64 => "float64",
        _ => throw new ArgumentException($"{element} is not a tensor element type.", nameof(element)),
    };

    /// <summary>The element type a <c>dtype</c> name stands for, or null when it is not one.</summary>
    public static TruIdentifier? GetElement(string? dtype) => dtype switch
    {
        "bool" => TruIdentifier.Bool,
        "uint8" => TruIdentifier.UInt8,
        "int8" => TruIdentifier.Int8,
        "uint16" => TruIdentifier.UInt16,
        "int16" => TruIdentifier.Int16,
        "uint32" => TruIdentifier.UInt32,
        "int32" => TruIdentifier.Int32,
        "uint64" => TruIdentifier.UInt64,
        "int64" => TruIdentifier.Int64,
        "float16" => TruIdentifier.Float16,
        "bfloat16" => TruIdentifier.BFloat16,
        "float8_e4m3fn" => TruIdentifier.Float8E4M3,
        "float8_e5m2" => TruIdentifier.Float8E5M2,
        "float32" => TruIdentifier.Float32,
        "float64" => TruIdentifier.Float64,
        _ => null,
    };

    /// <summary>Writes the object form: <c>dtype</c>, <c>shape</c>, <c>data</c>, in that order.</summary>
    public static void WriteTensor(Utf8JsonWriter writer, Tensor tensor)
    {
        if (tensor.ByteLength > int.MaxValue)
            throw new JsonException($"{tensor} is too large for one JSON string.");

        var bytes = new byte[tensor.ByteLength];
        tensor.CopyBytesTo(bytes);

        writer.WriteStartObject();
        writer.WriteString("dtype", GetDtype(tensor.ElementType));

        writer.WriteStartArray("shape");
        foreach (var size in tensor.Shape)
            writer.WriteNumberValue(size);
        writer.WriteEndArray();

        writer.WriteBase64String("data", bytes);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Reads either form. <paramref name="declared"/> is the element type the target declares; it
    /// is required for nested arrays, and a <c>dtype</c> that differs from it is an error, since
    /// the element type of a tensor is never converted.
    /// </summary>
    public static Tensor? ReadTensor(ref Utf8JsonReader reader, TruIdentifier? declared)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;

            case JsonTokenType.StartObject:
                return ReadObject(ref reader, declared);

            case JsonTokenType.StartArray:
            case JsonTokenType.Number:
            case JsonTokenType.True:
            case JsonTokenType.False:
                if (declared == null)
                    throw new JsonException(
                        "A tensor written as nested arrays needs a target that declares its element type.");

                using (var document = JsonDocument.ParseValue(ref reader))
                    return ReadNested(document.RootElement, declared.Value);

            default:
                throw new JsonException($"A tensor is an object or nested arrays of numbers; found {reader.TokenType}.");
        }
    }

    static Tensor ReadObject(ref Utf8JsonReader reader, TruIdentifier? declared)
    {
        string? dtype = null;
        List<int>? shape = null;
        byte[]? data = null;
        bool hasDtype = false, hasData = false;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Malformed tensor object.");

            var name = reader.GetString();

            if (!reader.Read())
                throw new JsonException("Malformed tensor object.");

            switch (name)
            {
                case "dtype":
                    if (reader.TokenType != JsonTokenType.String)
                        throw new JsonException("The `dtype` of a tensor must be a string.");

                    dtype = reader.GetString();
                    hasDtype = true;
                    break;

                case "shape":
                    if (reader.TokenType != JsonTokenType.StartArray)
                        throw new JsonException("The `shape` of a tensor must be an array of sizes.");

                    shape = new List<int>();

                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.Number)
                            throw new JsonException("A tensor size must be a number.");

                        if (shape.Count == Tensor.MaximumRank)
                            throw new JsonException(
                                $"A tensor has at most {Tensor.MaximumRank} dimensions.");

                        shape.Add(ReadSize(ref reader));
                    }

                    break;

                case "data":
                    if (reader.TokenType != JsonTokenType.String)
                        throw new JsonException("The `data` of a tensor must be a base64 string.");

                    data = DecodeBase64(reader.GetString()!)
                        ?? throw new JsonException("The `data` of a tensor is not valid base64.");

                    hasData = true;
                    break;

                default:
                    reader.Skip();
                    break;
            }
        }

        if (!hasDtype || shape == null || !hasData)
            throw new JsonException("A tensor object needs `dtype`, `shape` and `data`.");

        var element = GetElement(dtype)
            ?? throw new JsonException($"`{dtype}` is not a tensor element type.");

        if (declared != null && declared != element)
            throw new JsonException(
                $"A tensor of {GetDtype(declared.Value)} is declared and one of {dtype} was given; " +
                "the element type of a tensor is never converted.");

        var sizes = shape.ToArray();
        long count;

        try
        {
            count = Tensor.CountElements(sizes);
        }
        catch (ArgumentException ex)
        {
            throw new JsonException(ex.Message);
        }

        var expected = count * Tensor.GetElementSize(element);

        if (data!.Length != expected)
            throw new JsonException(
                $"The shape {Tensor.FormatShape(sizes)} of {dtype} needs {expected} bytes of data; {data.Length} were given.");

        return Tensor.FromBytes(element, sizes, data);
    }

    /// <summary>
    /// Decodes padded base64 of the standard alphabet and nothing else: no whitespace, no
    /// missing or stray padding, no URL alphabet. The framework decoders skip whitespace, which
    /// would make two libraries disagree on what a valid tensor is. Returns null when invalid.
    /// </summary>
    internal static byte[]? DecodeBase64(string text)
    {
        if (text.Length % 4 != 0)
            return null;

        var padding = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (c == '=')
            {
                // Only the last two characters may be padding.
                if (i < text.Length - 2)
                    return null;

                padding++;
                continue;
            }

            var valid = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                        || c == '+' || c == '/';

            // A data character after padding ("A=A=") is not base64 either.
            if (!valid || padding > 0)
                return null;
        }

        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    static int ReadSize(ref Utf8JsonReader reader)
    {
        // JSON does not tell 2 from 2.0, so neither does this.
        var size = ReadInteger(ref reader);

        if (size == null || size < 0 || size > 0xFFFFFFFE)
            throw new JsonException("A tensor size must be an integer from 0 to 4294967294.");

        if (size > int.MaxValue)
            throw new JsonException($"A tensor dimension of {size} elements is not supported.");

        return (int)size.Value;
    }

    static long? ReadInteger(ref Utf8JsonReader reader)
    {
        if (reader.TryGetInt64(out var integer))
            return integer;

        return reader.TryGetDouble(out var number) ? ToInteger(number) : null;
    }

    internal static long? ToInteger(double number)
    {
        // Beyond 2^63 a double is not a long; anything that large is out of every range here.
        if (double.IsNaN(number) || number != Math.Floor(number) || Math.Abs(number) >= 9.2e18)
            return null;

        return (long)number;
    }

    static Tensor ReadNested(JsonElement root, TruIdentifier element)
    {
        // The rank is the nesting depth along the first elements; the rest must agree with it.
        var shape = new List<int>();

        for (var current = root; current.ValueKind == JsonValueKind.Array;)
        {
            if (shape.Count == Tensor.MaximumRank)
                throw new JsonException($"A tensor has at most {Tensor.MaximumRank} dimensions.");

            var length = current.GetArrayLength();
            shape.Add(length);

            if (length == 0)
                break;

            current = current[0];
        }

        var sizes = shape.ToArray();

        try
        {
            Tensor.CountElements(sizes);
        }
        catch (ArgumentException ex)
        {
            throw new JsonException(ex.Message);
        }

        return element switch
        {
            TruIdentifier.Bool => Fill<bool>(root, sizes, ReadBool),
            TruIdentifier.UInt8 => Fill(root, sizes, e => (byte)ReadRanged(e, byte.MinValue, byte.MaxValue, "uint8")),
            TruIdentifier.Int8 => Fill(root, sizes, e => (sbyte)ReadRanged(e, sbyte.MinValue, sbyte.MaxValue, "int8")),
            TruIdentifier.UInt16 => Fill(root, sizes, e => (ushort)ReadRanged(e, ushort.MinValue, ushort.MaxValue, "uint16")),
            TruIdentifier.Int16 => Fill(root, sizes, e => (short)ReadRanged(e, short.MinValue, short.MaxValue, "int16")),
            TruIdentifier.UInt32 => Fill(root, sizes, e => (uint)ReadRanged(e, uint.MinValue, uint.MaxValue, "uint32")),
            TruIdentifier.Int32 => Fill(root, sizes, e => (int)ReadRanged(e, int.MinValue, int.MaxValue, "int32")),
            TruIdentifier.UInt64 => Fill(root, sizes, e => (ulong)ReadRanged(e, 0, MaximumNestedInteger, "uint64")),
            TruIdentifier.Int64 => Fill(root, sizes, e => ReadRanged(e, -MaximumNestedInteger, MaximumNestedInteger, "int64")),
            TruIdentifier.Float16 => Fill(root, sizes, e => (Float16)ReadNumber(e)),
            TruIdentifier.BFloat16 => Fill(root, sizes, e => (BFloat16)ReadNumber(e)),
            // Narrowed by the default rule: 1000 is NaN in E4M3, -1e6 is -Infinity in E5M2.
            TruIdentifier.Float8E4M3 => Fill(root, sizes, e => (Float8E4M3)ReadNumber(e)),
            TruIdentifier.Float8E5M2 => Fill(root, sizes, e => (Float8E5M2)ReadNumber(e)),
            TruIdentifier.Float32 => Fill(root, sizes, e => (float)ReadNumber(e)),
            TruIdentifier.Float64 => Fill(root, sizes, ReadNumber),
            _ => throw new JsonException($"{element} is not a tensor element type."),
        };
    }

    /// <summary>
    /// Reads one element of the nested-array form, by the rules <see cref="ReadNested"/> applies:
    /// what the ragged nested form reads its elements with (docs/tensor-ragged.md, "JSON").
    /// </summary>
    internal static object ReadElement(JsonElement e, TruIdentifier element) => element switch
    {
        TruIdentifier.Bool => ReadBool(e),
        TruIdentifier.UInt8 => (byte)ReadRanged(e, byte.MinValue, byte.MaxValue, "uint8"),
        TruIdentifier.Int8 => (sbyte)ReadRanged(e, sbyte.MinValue, sbyte.MaxValue, "int8"),
        TruIdentifier.UInt16 => (ushort)ReadRanged(e, ushort.MinValue, ushort.MaxValue, "uint16"),
        TruIdentifier.Int16 => (short)ReadRanged(e, short.MinValue, short.MaxValue, "int16"),
        TruIdentifier.UInt32 => (uint)ReadRanged(e, uint.MinValue, uint.MaxValue, "uint32"),
        TruIdentifier.Int32 => (int)ReadRanged(e, int.MinValue, int.MaxValue, "int32"),
        TruIdentifier.UInt64 => (ulong)ReadRanged(e, 0, MaximumNestedInteger, "uint64"),
        TruIdentifier.Int64 => ReadRanged(e, -MaximumNestedInteger, MaximumNestedInteger, "int64"),
        TruIdentifier.Float16 => (Float16)ReadNumber(e),
        TruIdentifier.BFloat16 => (BFloat16)ReadNumber(e),
        TruIdentifier.Float8E4M3 => (Float8E4M3)ReadNumber(e),
        TruIdentifier.Float8E5M2 => (Float8E5M2)ReadNumber(e),
        TruIdentifier.Float32 => (float)ReadNumber(e),
        TruIdentifier.Float64 => ReadNumber(e),
        _ => throw new JsonException($"{element} is not a tensor element type."),
    };

    static Tensor<T> Fill<T>(JsonElement root, int[] shape, Func<JsonElement, T> read) where T : unmanaged
    {
        var tensor = new Tensor<T>(shape);
        var data = tensor.Span;
        var next = 0;

        Visit(root, 0, data, ref next);

        return tensor;

        void Visit(JsonElement current, int depth, Span<T> target, ref int position)
        {
            if (depth == shape.Length)
            {
                if (current.ValueKind == JsonValueKind.Array)
                    throw new JsonException("Nested arrays of a tensor are not rectangular: found an array where an element is expected.");

                target[position++] = read(current);
                return;
            }

            if (current.ValueKind != JsonValueKind.Array)
                throw new JsonException("Nested arrays of a tensor are not rectangular: found an element where an array is expected.");

            if (current.GetArrayLength() != shape[depth])
                throw new JsonException(
                    $"Nested arrays of a tensor are not rectangular: an array at depth {depth} has " +
                    $"{current.GetArrayLength()} items where {shape[depth]} are expected.");

            foreach (var child in current.EnumerateArray())
                Visit(child, depth + 1, target, ref position);
        }
    }

    internal static bool ReadBool(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => ReadNumber(element) != 0,
        _ => throw new JsonException($"A bool element must be true, false or a number; found {element.ValueKind}."),
    };

    internal static double ReadNumber(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Number)
            throw new JsonException($"A tensor element must be a number; found {element.ValueKind}.");

        if (!element.TryGetDouble(out var number) || double.IsInfinity(number) || double.IsNaN(number))
            throw new JsonException("A tensor element is outside the range of a number.");

        return number;
    }

    internal static long ReadRanged(JsonElement element, long minimum, long maximum, string dtype)
    {
        if (element.ValueKind != JsonValueKind.Number)
            throw new JsonException($"A tensor element must be a number; found {element.ValueKind}.");

        long? integer = element.TryGetInt64(out var exact)
            ? exact
            : element.TryGetDouble(out var number) ? ToInteger(number) : null;

        if (integer == null)
            throw new JsonException($"An element of {dtype} must be an integer; found {element.GetRawText()}.");

        if (integer < minimum || integer > maximum)
            throw new JsonException(
                (dtype == "uint64" && integer > 0) || dtype == "int64"
                    ? $"{element.GetRawText()} is outside the range nested arrays can carry for {dtype}; use the object form."
                    : $"{element.GetRawText()} is outside the range of {dtype}.");

        return integer.Value;
    }
}
