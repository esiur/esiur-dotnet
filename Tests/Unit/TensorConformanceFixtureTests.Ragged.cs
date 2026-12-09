using System.Collections;
using System.Text.Json;
using Esiur.Core;
using Esiur.Data;
using Esiur.Resource;

namespace Esiur.Tests.Unit;

// docs/tensor-ragged.md, "Conformance": the six ragged sections of the tensor fixture.
// `raggedDescriptors` holds descriptors that compose to `hex`, parse back and print as `text`;
// `ragged` holds values that compose to `hex`, parse back and are written as `json` and read from
// it; `raggedRejects` holds descriptors and values a parser refuses with `message`, word for word;
// `raggedAccepts` which declarations accept which values; `raggedJson` nested arrays and objects a
// reader takes or refuses; `raggedCasting` what the casting rules make of a value given where a
// ragged tensor or a list is declared, on the sender and on the receiver.
public partial class TensorConformanceFixtureTests
{
    /// <summary>A shape of the fixture: a number, <c>"~"</c> for a ragged dimension, null for a free one.</summary>
    static int[] RaggedShapeOf(JsonElement shape)
        => shape.EnumerateArray().Select(x => x.ValueKind switch
        {
            JsonValueKind.String when x.GetString() == "~" => RaggedTensor.RaggedSize,
            JsonValueKind.Null => -1,
            _ => x.GetInt32(),
        }).ToArray();

    static uint[][] OffsetsOf(JsonElement offsets)
        => offsets.EnumerateArray().Select(list => list.EnumerateArray().Select(x => x.GetUInt32()).ToArray()).ToArray();

    static bool HasRaggedShape(JsonElement entry)
        => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("offsets", out var offsets) && offsets.ValueKind == JsonValueKind.Array;

    /// <summary>A ragged value from an element type, a shape with <c>"~"</c>, offsets and its element bytes.</summary>
    internal static RaggedTensor RaggedOf(TruIdentifier element, int[] shape, uint[][] offsets, byte[] data)
    {
        var descriptor = RaggedTensor.DescriptorOf(element, shape);
        var valuesShape = RaggedTensor.CheckParts(descriptor, offsets);
        return RaggedTensor.FromParts(shape, offsets, Tensor.FromBytes(element, valuesShape, data));
    }

    static RaggedTensor RaggedOfEntry(JsonElement entry, string dataProperty = "dataHex")
        => RaggedOf(
            entry.TryGetProperty("element", out var element)
                ? Enum.Parse<TruIdentifier>(element.GetString()!)
                : TensorJsonConverter.GetElement(entry.GetProperty("dtype").GetString())!.Value,
            RaggedShapeOf(entry.GetProperty("shape")),
            OffsetsOf(entry.GetProperty("offsets")),
            Bytes(entry, dataProperty));

    static string DescribeRagged(RaggedTensor ragged)
        => $"{ragged} {string.Join("|", ragged.Offsets.Select(l => string.Join(",", l)))} {Hex(ElementsOf(ragged.Values))}";

    static Tru DeclaredOf(string hex)
        => Tru.Parse(Convert.FromHexString(hex), 0, Warehouse.Default).Value;

    [Fact]
    public void RaggedSections_HaveTheEntriesOfTheDocument()
    {
        Assert.Equal(
            new[]
            {
                "int32-any-rank", "int32-free-ragged", "doc-example-int32-tokens-768",
                "doc-example-int32-tokens-768-nullable", "float32-value-2-ragged-2", "int32-two-ragged",
                "int32-uniform-before-ragged", "int32-ragged-uniform-ragged", "float16-rank-8", "bool-fixed-rows",
            },
            Names("raggedDescriptors").Select(x => (string)x[0]));

        Assert.Equal(26, Fixture.GetProperty("ragged").GetArrayLength());
        Assert.Equal(15, Fixture.GetProperty("ragged").EnumerateArray().Select(x => x.GetProperty("element").GetString()).Distinct().Count());

        var rejects = Fixture.GetProperty("raggedRejects").EnumerateArray().ToArray();
        Assert.Equal(12, rejects.Count(x => x.GetProperty("kind").GetString() == "descriptor"));
        Assert.Equal(12, rejects.Count(x => x.GetProperty("kind").GetString() == "value"));
        Assert.Equal(11, Fixture.GetProperty("raggedAccepts").GetArrayLength());

        var json = Fixture.GetProperty("raggedJson").EnumerateArray().ToArray();
        Assert.Equal(5, json.Count(x => x.GetProperty("kind").GetString() == "nested"));
        Assert.Equal(1, json.Count(x => x.GetProperty("kind").GetString() == "read"));
        Assert.Equal(14, json.Count(x => x.GetProperty("kind").GetString() == "reject"));
        Assert.Equal(10, Fixture.GetProperty("raggedCasting").GetArrayLength());

        // The examples of the document, byte for byte.
        Assert.Equal(
            "8827" + "4a090202000000feffffff" + "000000000300000004000000" + "01000000020000000300000004000000",
            Entry("ragged", "doc-example-int32").GetProperty("hex").GetString());
        Assert.Equal("880f4a090200000000feffffff00000000", Entry("ragged", "empty-batch").GetProperty("hex").GetString());
    }

    [Theory]
    [MemberData(nameof(Names), "raggedDescriptors")]
    public void RaggedDescriptor(string name)
    {
        var entry = Entry("raggedDescriptors", name);
        var element = Element(entry);
        var nullable = entry.GetProperty("nullable").GetBoolean();
        var shape = entry.GetProperty("shape");

        var declared = shape.ValueKind == JsonValueKind.Null
            ? new TruRagged(element, nullable)
            : TruRagged.Declare(element, nullable, RaggedShapeOf(shape));

        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(declared.Compose(null!)));
        Assert.Equal(entry.GetProperty("text").GetString(), declared.ToString());

        var bytes = Bytes(entry, "hex");
        var parsed = Tru.Parse(bytes, 0, Warehouse.Default);
        Assert.Equal((uint)bytes.Length, parsed.Size);
        var ragged = Assert.IsType<TruRagged>(parsed.Value);
        Assert.True(declared.Match(ragged));
        Assert.Equal(nullable, ragged.Nullable);
        Assert.Equal(entry.GetProperty("text").GetString(), ragged.ToString());

        var async = Tru.ParseAsync(bytes, 0, null!, null!).Wait();
        Assert.True(declared.Match(async.Value));
        Assert.Equal((uint)bytes.Length, async.Size);
    }

    [Theory]
    [MemberData(nameof(Names), "ragged")]
    public void RaggedValue(string name)
    {
        var entry = Entry("ragged", name);
        var value = RaggedOfEntry(entry);
        var expected = DescribeRagged(value);

        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(value, Warehouse.Default, null)));
        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(value.Compose()));

        var bytes = Bytes(entry, "hex");
        var async = Codec.ParseAsync(bytes, 0, null!, null!).Wait();
        Assert.Equal((uint)bytes.Length, async.Size);

        foreach (var read in new[] { Parse(bytes), async.Value, RaggedTensor.Parse(bytes) })
        {
            var ragged = Assert.IsAssignableFrom<RaggedTensor>(read);
            Assert.Equal(RaggedTensor.GetRaggedClrType(value.ElementType), ragged.GetType());
            Assert.Equal(expected, DescribeRagged(ragged));
        }

        // The JSON form: written as the TypeScript writer writes it, and read back typed and untyped.
        var json = entry.GetProperty("json").GetString()!;
        Assert.Equal(json, JsonSerializer.Serialize(value, value.GetType(), CompactJson));

        foreach (var target in new[] { value.GetType(), typeof(RaggedTensor) })
        {
            var read = Assert.IsAssignableFrom<RaggedTensor>(JsonSerializer.Deserialize(json, target));
            Assert.Equal(expected, DescribeRagged(read));
        }

        // A stored ragged value is not a stored tensor, and the bytes around it are not one either.
        Assert.Equal("The bytes are not a stored tensor.", Assert.Throws<FormatException>(() => Tensor.Parse(bytes)).Message);

        foreach (var other in new[] { bytes.Append((byte)0).ToArray(), bytes.AsSpan(0, bytes.Length - 1).ToArray() })
            Assert.Equal(
                "The bytes are not a stored ragged tensor.",
                Assert.Throws<FormatException>(() => RaggedTensor.Parse(other)).Message);
    }

    [Theory]
    [MemberData(nameof(Names), "tensors")]
    public void AStoredTensor_IsNotAStoredRaggedTensor(string name)
        => Assert.Equal(
            "The bytes are not a stored ragged tensor.",
            Assert.Throws<FormatException>(() => RaggedTensor.Parse(Bytes(Entry("tensors", name), "hex"))).Message);

    [Theory]
    [MemberData(nameof(Names), "raggedRejects")]
    public void RaggedReject(string name)
    {
        var entry = Entry("raggedRejects", name);
        var bytes = Bytes(entry, "hex");
        var message = entry.GetProperty("message").GetString();

        if (entry.GetProperty("kind").GetString() == "descriptor")
        {
            Assert.Equal(message, Assert.ThrowsAny<Exception>(() => Tru.Parse(bytes, 0, Warehouse.Default)).Message);
            Assert.Equal(message, Assert.ThrowsAny<Exception>(() => Tru.ParseAsync(bytes, 0, null!, null!).Wait()).Message);
            return;
        }

        Assert.Equal(message, Assert.ThrowsAny<Exception>(() => Codec.ParseSync(bytes, 0, Warehouse.Default)).Message);
        Assert.Equal(message, Assert.ThrowsAny<Exception>(() => Codec.ParseAsync(bytes, 0, null!, null!).Wait()).Message);
        Assert.Equal(
            "The bytes are not a stored ragged tensor.",
            Assert.Throws<FormatException>(() => RaggedTensor.Parse(bytes)).Message);

        // A head outside a head position is a value that cannot be decoded, never one above a limit.
        if (name == "head-outside-head-position")
            Assert.IsNotType<ParserLimitException>(Xunit.Record.Exception(() => Codec.ParseSync(bytes, 0, Warehouse.Default)));
    }

    [Theory]
    [MemberData(nameof(Names), "raggedAccepts")]
    public void RaggedAccept(string name)
    {
        var entry = Entry("raggedAccepts", name);
        var declared = DeclaredOf(entry.GetProperty("declared").GetString()!);
        var value = Parse(Bytes(entry, "value"));
        var message = entry.GetProperty("message").ValueKind == JsonValueKind.Null ? null : entry.GetProperty("message").GetString();

        Assert.Equal(message, TruTensor.DescribeMismatch(declared, value));
        Assert.Equal(entry.GetProperty("accepted").GetBoolean(), message == null);

        if (declared is TruRagged ragged && value is RaggedTensor raggedValue)
            Assert.Equal(message == null, ragged.Accepts(raggedValue));

        // Casting changes nothing here: the shape check judges.
        Assert.Same(value, TensorCaster.ConformToDeclared(declared, value));
    }

    [Theory]
    [MemberData(nameof(Names), "raggedJson")]
    public void RaggedJson(string name)
    {
        var entry = Entry("raggedJson", name);
        var json = entry.GetProperty("json").GetString()!;
        using var document = JsonDocument.Parse(json);

        switch (entry.GetProperty("kind").GetString())
        {
            case "nested":
            {
                var declared = (TruRagged)DeclaredOf(entry.GetProperty("declared").GetString()!);
                var read = RaggedTensor.FromJson(document.RootElement, declared);
                Assert.Equal(entry.GetProperty("hex").GetString(), Hex(read.Compose()));

                // A converter knows no declaration, so it refuses nested arrays.
                Assert.Equal(
                    "A ragged tensor in nested arrays is read only against its declared type.",
                    Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RaggedTensor>(json)).Message);
                break;
            }

            case "read":
            {
                var read = Assert.IsAssignableFrom<RaggedTensor>(JsonSerializer.Deserialize<RaggedTensor>(json));
                Assert.Equal(entry.GetProperty("hex").GetString(), Hex(read.Compose()));
                Assert.Equal(entry.GetProperty("hex").GetString(), Hex(RaggedTensor.FromJson(document.RootElement, new TruRagged(read.ElementType, false)).Compose()));
                break;
            }

            case "reject":
            {
                var declared = (TruRagged)DeclaredOf(entry.GetProperty("declared").GetString()!);
                Assert.Throws<JsonException>(() => RaggedTensor.FromJson(document.RootElement, declared));

                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    Assert.ThrowsAny<Exception>(() => JsonSerializer.Deserialize(json, RaggedTensor.GetRaggedClrType(declared.ElementType)!));
                break;
            }

            default:
                throw new InvalidOperationException(name);
        }
    }

    /// <summary>A value of <c>raggedCasting</c>: plain JSON as lists and numbers, or a tagged tensor or ragged value.</summary>
    static object? CastingValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.Array:
                return value.EnumerateArray().Select(CastingValue).ToList();
            case JsonValueKind.Number:
                return value.TryGetInt64(out var integer) ? integer : value.GetDouble();
            case JsonValueKind.Object when value.TryGetProperty("tensor", out var tensor):
                return Tensor.FromBytes(
                    TensorJsonConverter.GetElement(tensor.GetProperty("dtype").GetString())!.Value,
                    tensor.GetProperty("shape").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                    Bytes(tensor, "data"));
            case JsonValueKind.Object when value.TryGetProperty("ragged", out var ragged):
                return RaggedOfEntry(ragged, "data");
            default:
                throw new InvalidOperationException(value.GetRawText());
        }
    }

    [Theory]
    [MemberData(nameof(Names), "raggedCasting")]
    public void RaggedCasting(string name)
    {
        var entry = Entry("raggedCasting", name);
        var declared = DeclaredOf(entry.GetProperty("declared").GetString()!);
        var message = entry.GetProperty("message").ValueKind == JsonValueKind.Null ? null : entry.GetProperty("message").GetString()!;

        // The sender conforms the value to the declaration, then checks its shape; the receiver
        // does the same with what arrived, and gives the parameter its CLR type.
        foreach (var receive in new[] { false, true })
        {
            var value = CastingValue(entry.GetProperty("value"));
            object? result = null;

            var exception = Xunit.Record.Exception(() =>
            {
                result = TensorCaster.ConformToDeclared(declared, value);

                var mismatch = TruTensor.DescribeMismatch(declared, result);
                if (mismatch != null)
                    throw new InvalidCastException($"Argument `ids` of `Embed` {mismatch}");

                if (receive)
                    result = RuntimeCaster.Cast(result, declared.RuntimeType);
            });

            if (message == null)
            {
                Assert.Null(exception);
                var ragged = Assert.IsAssignableFrom<RaggedTensor>(result);
                Assert.Equal(entry.GetProperty("hex").GetString(), Hex(ragged.Compose()));
            }
            else if (message.StartsWith("is declared "))
            {
                Assert.Equal($"Argument `ids` of `Embed` {message}", exception!.Message);
            }
            else
            {
                Assert.IsAssignableFrom<InvalidCastException>(exception);
                Assert.StartsWith("Cannot convert ", exception!.Message);
                Assert.EndsWith($": {message}.", exception.Message);
            }
        }
    }

    [Fact]
    public void ARaggedValue_GivenForAListParameter_IsRefusedByTheReceiver()
    {
        var value = RaggedTensor<int>.FromRows(new[] { 1, 2, 3 }, new[] { 4 });

        var exception = Assert.Throws<InvalidCastException>(() => RuntimeCaster.Cast(value, typeof(int[][])));
        Assert.EndsWith(": a ragged value converts to no list.", exception.Message);
        Assert.Throws<InvalidCastException>(() => RuntimeCaster.Cast(value, typeof(Tensor<int>)));
        Assert.Throws<InvalidCastException>(() => RuntimeCaster.Cast(new Tensor<int>(2, 3), typeof(RaggedTensor<int>)));
    }

    // A region write of a ragged property (docs/tensor-ragged.md, "Rows" and "Heads"): a region of
    // its values tensor, `rows` the rows SetRows writes with it; the offsets never change.
    static void RaggedRegionWrite(JsonElement entry)
    {
        var element = Dtype(entry);
        var ragged = RaggedOf(element, Numbers(entry, "shape"), OffsetsOf(entry.GetProperty("offsets")), Bytes(entry, "whole"));
        var offsets = DescribeRagged(ragged).Split(' ')[1];
        var request = Assert.IsAssignableFrom<IList>(Parse(Bytes(entry, "request")));
        Assert.Equal(5, request.Count);

        if (!entry.TryGetProperty("message", out var message))
        {
            if (entry.TryGetProperty("rows", out var rows))
            {
                var run = RaggedTensor.RowsRegion(
                    ragged.ShapeArray, ragged.Offsets, rows.GetProperty("first").GetInt32(), rows.GetProperty("count").GetInt32());
                Assert.Equal(Numbers(entry, "offset"), run.Offset);
                Assert.Equal(Numbers(entry, "size"), run.Size);
            }

            var patch = Tensor.FromBytes(element, Numbers(entry, "size"), Bytes(entry, "patch"));
            ragged.AssignRegion(new TensorRegion(Numbers(entry, "offset"), patch));

            Assert.Equal(entry.GetProperty("after").GetString(), Hex(ElementsOf(ragged.Values)));
            Assert.Equal(offsets, DescribeRagged(ragged).Split(' ')[1]);
            Assert.Equal(Revision(entry), Convert.ToUInt64(Parse(Bytes(entry, "reply"))));
            Assert.Equal(Hex(ElementsOf(patch)), Hex(ElementsOf(Assert.IsAssignableFrom<Tensor>(request[4]))));
            return;
        }

        if (request[4] is RaggedTensor value)
        {
            // The value decodes, and is refused before the region is looked at.
            Assert.Equal(message.GetString(), RaggedTensor.RegionValueMessage(value));
            return;
        }

        // Another element type: refused by the node, with the property's ragged description.
        var region = Assert.IsAssignableFrom<Tensor>(request[4]);
        Assert.Equal(TensorJsonConverter.GetElement(entry.GetProperty("patchDtype").GetString()), region.ElementType);
        Assert.Equal(
            message.GetString(),
            $"Property `Tokens` is {ragged.DescribeWithValues()} and cannot take a region of Tensor<{region.ElementType}>.");
        Assert.Throws<ArgumentException>(() => ragged.AssignRegion(new TensorRegion(Numbers(entry, "offset"), region)));
    }
}
