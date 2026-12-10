using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit;

// docs/tensor-quantized.md, "Conformance": the FP8 narrowing, the well-known definitions and the
// QuantizedTensor record. The vectors are produced by esiur-ts (tools/gen-tensor-fixture.mjs).
public partial class TensorConformanceFixtureTests
{
    // ---- float8Narrowing ------------------------------------------------------------------------

    static double DoubleOfBits(string hex) => BitConverter.Int64BitsToDouble(unchecked((long)Convert.ToUInt64(hex, 16)));

    static byte ByteOf(JsonElement entry, string property) => Convert.ToByte(entry.GetProperty(property).GetString()!, 16);

    [Theory]
    [MemberData(nameof(Names), "float8Narrowing")]
    public void Float8Narrowing(string name)
    {
        var entry = Entry("float8Narrowing", name);
        var element = Element(entry);

        if (entry.GetProperty("kind").GetString() == "cast")
        {
            Float8CastingRule2(entry, element);
            return;
        }

        Assert.Equal("narrow", entry.GetProperty("kind").GetString());

        // The input is built from its bits, never from a platform NaN constant. .NET sees the sign
        // of a NaN, so the entries marked signVisible are checked too.
        var input = DoubleOfBits(entry.GetProperty("input").GetString()!);
        var expected = ByteOf(entry, "bits");
        var saturated = ByteOf(entry, "saturateBits");
        Assert.True(entry.TryGetProperty("signVisible", out _));

        if (element == TruIdentifier.Float8E4M3)
        {
            Assert.Equal(expected, Float8E4M3.FromDouble(input, false).Bits);
            Assert.Equal(expected, ((Float8E4M3)input).Bits);
            Assert.Equal(saturated, Float8E4M3.FromDouble(input, true).Bits);

            // A float input widens exactly, so it narrows the same.
            if ((double)(float)input == input || double.IsNaN(input))
            {
                Assert.Equal(expected, Float8E4M3.FromSingle((float)input, false).Bits);
                Assert.Equal(saturated, Float8E4M3.FromSingle((float)input, true).Bits);
            }
        }
        else
        {
            Assert.Equal(TruIdentifier.Float8E5M2, element);
            Assert.Equal(expected, Float8E5M2.FromDouble(input, false).Bits);
            Assert.Equal(expected, ((Float8E5M2)input).Bits);
            Assert.Equal(saturated, Float8E5M2.FromDouble(input, true).Bits);

            if ((double)(float)input == input || double.IsNaN(input))
            {
                Assert.Equal(expected, Float8E5M2.FromSingle((float)input, false).Bits);
                Assert.Equal(saturated, Float8E5M2.FromSingle((float)input, true).Bits);
            }
        }
    }

    // Casting rule 2 of docs/tensor-type.md for a declared FP8 tensor: each number is narrowed by
    // the default rule, on the sender (the value takes its declaration's form) and on the
    // receiver (the parameter type converts the list).
    static void Float8CastingRule2(JsonElement entry, TruIdentifier element)
    {
        var declared = Assert.IsType<TruTensor>(Tru.Parse(Bytes(entry, "declared"), 0, Warehouse.Default).Value);
        Assert.Equal(element, declared.ElementType);

        var list = entry.GetProperty("list").EnumerateArray().Select(x => (object)x.GetInt32()).ToArray();
        var data = entry.GetProperty("dataHex").GetString();

        var sent = Assert.IsAssignableFrom<Tensor>(TensorCaster.ConformToDeclared(declared, list));
        Assert.Equal(element, sent.ElementType);
        Assert.Equal(data, Hex(ElementsOf(sent)));

        var received = Assert.IsAssignableFrom<Tensor>(RuntimeCaster.Cast(list, declared.RuntimeType));
        Assert.Equal(element, received.ElementType);
        Assert.Equal(data, Hex(ElementsOf(received)));

        // The list as the receiver's decoder gives it: the narrowest integer of each item.
        var decoded = Parse(Codec.Compose(list, Warehouse.Default, null!));
        var fromWire = Assert.IsAssignableFrom<Tensor>(RuntimeCaster.Cast(decoded, declared.RuntimeType));
        Assert.Equal(data, Hex(ElementsOf(fromWire)));
    }

    // ---- wellKnown --------------------------------------------------------------------------------

    static ulong Signature64(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return BitConverter.ToUInt64(hash, 0); // little-endian on every platform .NET runs here
    }

    // Composes a reference as the signature of a definition that declares it does.
    static byte[] ComposeForSignature(Tru tru)
    {
        var depth = typeof(TypeDefSignature).GetField("_depth", BindingFlags.Static | BindingFlags.NonPublic)!;
        depth.SetValue(null, (int)depth.GetValue(null)! + 1);
        try
        {
            return tru.Compose(null!);
        }
        finally
        {
            depth.SetValue(null, (int)depth.GetValue(null)! - 1);
        }
    }

    [Theory]
    [MemberData(nameof(Names), "wellKnown")]
    public async Task WellKnown(string name)
    {
        var entry = Entry("wellKnown", name);

        switch (entry.GetProperty("kind").GetString())
        {
            case "definition":
            {
                var typeDefId = TypeDefIdOf(entry);
                var typeDef = WellKnownTypeDefs.GetById(typeDefId)!;

                Assert.NotNull(typeDef);
                Assert.Equal(typeDefId, typeDef.Id);
                Assert.Equal(entry.GetProperty("typeName").GetString(), typeDef.Name);
                Assert.Equal(TypeDefKind.Record, typeDef.Kind);
                Assert.Equal(1, typeDef.Version);

                var fields = entry.GetProperty("fields").EnumerateArray().ToArray();
                Assert.Equal(fields.Length, typeDef.Properties.Length);
                for (var i = 0; i < fields.Length; i++)
                {
                    Assert.Equal(i, typeDef.Properties[i].Index);
                    Assert.Equal(fields[i].GetProperty("name").GetString(), typeDef.Properties[i].Name);
                    Assert.Equal(fields[i].GetProperty("type").GetString(), Hex(typeDef.Properties[i].ValueType.Compose(null!)));
                }

                // The two fixed byte strings, and the signature computed from the canonical one.
                var canonical = entry.GetProperty("canonical").GetString();
                var answer = entry.GetProperty("answer").GetString();
                var signature = ulong.Parse(entry.GetProperty("signature").GetString()!);

                Assert.Equal(canonical, Hex(WellKnownTypeDefs.GetCanonicalInfo(typeDefId)!));
                Assert.Equal(answer, Hex(WellKnownTypeDefs.GetInfo(typeDefId)!));
                Assert.Equal(answer, Hex(typeDef.Compose(null!)));
                Assert.Equal(answer, Hex(typeDef.Compose(new EpConnection())));
                Assert.Equal(signature, Signature64(Bytes(entry, "canonical")));
                Assert.Equal(signature, typeDef.Signature);

                // The answer is a TypeDefInfo this library reads: the id, name, kind, signature and fields.
                var info = Assert.IsType<TypeDefInfo>(Parse(Bytes(entry, "answer")));
                Assert.Equal(typeDefId, info.Id);
                Assert.Equal(typeDef.Name, info.Name);
                Assert.Equal(signature, info.Signature);
                Assert.Null(info.Namespace);
                Assert.Equal(fields.Select(x => x.GetProperty("name").GetString()),
                    info.Properties!.Select(x => x.Name));

                // One instance per process: every warehouse resolves the id and the class to it.
                Assert.Same(typeDef, Warehouse.Default.GetLocalTypeDefById(typeDefId));
                Assert.Same(typeDef, new Warehouse().GetLocalTypeDefById(typeDefId));
                Assert.Same(typeDef, new Warehouse().GetLocalTypeDefByType(typeof(QuantizedTensor)));
                break;
            }
            case "reference":
            {
                var bytes = Bytes(entry, "hex");
                var nullable = entry.GetProperty("nullable").GetBoolean();
                var typeDef = WellKnownTypeDefs.GetById(TypeDefIdOf(entry));

                foreach (var warehouse in new[] { Warehouse.Default, new Warehouse() })
                {
                    var parsed = Tru.Parse(bytes, 0, warehouse);
                    Assert.Equal((uint)bytes.Length, parsed.Size);
                    var reference = Assert.IsType<TruTypeDef>(parsed.Value);
                    Assert.Same(typeDef, reference.TypeDef);
                    Assert.Equal(nullable, reference.Nullable);
                }

                // The async reader resolves it without a fetch: a connection that is not open.
                var connection = new EpConnection();
                var read = await Tru.ParseAsync(bytes, 0, connection, null);
                Assert.Same(typeDef, Assert.IsType<TruTypeDef>(read.Value).TypeDef);

                // A writer writes LocalType64, on a connection or not.
                var tru = new TruTypeDef(nullable, typeDef!);
                Assert.Equal(Hex(bytes), Hex(tru.Compose(null!)));
                Assert.Equal(Hex(bytes), Hex(tru.Compose(connection)));
                break;
            }
            case "signatureReference":
            {
                var tru = new TruTypeDef(false, WellKnownTypeDefs.QuantizedTensor);
                Assert.Equal(entry.GetProperty("hex").GetString(), Hex(ComposeForSignature(tru)));
                Assert.Equal(entry.GetProperty("hex").GetString(),
                    "46" + Hex(BitConverter.GetBytes(TypeDefSignature.Name64(WellKnownTypeDefs.QuantizedTensorName))));
                break;
            }
            case "reject":
            {
                var bytes = Bytes(entry, "hex");
                var message = entry.GetProperty("message").GetString();

                var exception = Assert.ThrowsAny<Exception>(() => Tru.Parse(bytes, 0, Warehouse.Default));
                Assert.Equal(message, exception.Message);

                var asyncException = await Assert.ThrowsAnyAsync<Exception>(async () =>
                    await Tru.ParseAsync(bytes, 0, new EpConnection(), null));
                Assert.Equal(message, Leases.Unwrap(asyncException).Message);
                break;
            }
            default:
                throw new Xunit.Sdk.XunitException($"Unknown kind {entry.GetProperty("kind")}.");
        }
    }

    // ---- quantized ---------------------------------------------------------------------------------

    static Tensor? FieldTensor(JsonElement field)
        => field.ValueKind == JsonValueKind.Null ? null : PlainTensor(field);

    // A ragged `Values` (docs/tensor-ragged.md, "Inside other values") fits no property of the
    // record: the record keeps its fields as they came, as a reader does.
    // So does a ragged `Scale`, since the field is declared `Dynamic`.
    static QuantizedTensor QuantizedOf(JsonElement fields)
        => HasRaggedShape(fields.GetProperty("Values")) || HasRaggedShape(fields.GetProperty("Scale"))
            ? QuantizedTensor.FromFields(new object?[]
            {
                BlocksOf(fields),
                fields.GetProperty("Packing").GetByte(),
                FieldValue(fields.GetProperty("Scale")),
                FieldValue(fields.GetProperty("Values")),
                fields.GetProperty("Width").GetUInt32(),
                FieldTensor(fields.GetProperty("ZeroPoint")),
            })
            : TypedQuantizedOf(fields);

    static uint[]? BlocksOf(JsonElement fields)
        => fields.GetProperty("Blocks").ValueKind == JsonValueKind.Null
            ? null
            : fields.GetProperty("Blocks").EnumerateArray().Select(x => x.GetUInt32()).ToArray();

    static object? FieldValue(JsonElement field)
        => field.ValueKind != JsonValueKind.Null && HasRaggedShape(field) ? RaggedOfEntry(field, "data") : FieldTensor(field);

    static QuantizedTensor TypedQuantizedOf(JsonElement fields) => new()
    {
        Blocks = BlocksOf(fields),
        Packing = fields.GetProperty("Packing").GetByte(),
        Scale = FieldTensor(fields.GetProperty("Scale")),
        Values = FieldTensor(fields.GetProperty("Values")),
        Width = fields.GetProperty("Width").GetUInt32(),
        ZeroPoint = FieldTensor(fields.GetProperty("ZeroPoint")),
    };

    static void AssertField(JsonElement expected, Tensor? actual)
    {
        if (expected.ValueKind == JsonValueKind.Null)
        {
            Assert.Null(actual);
            return;
        }

        AssertJournalValue(JsonDocument.Parse($"{{\"tensor\":{expected.GetRawText()}}}").RootElement, actual!);
    }

    static void AssertQuantized(JsonElement fields, QuantizedTensor actual)
    {
        Assert.Equal(BlocksOf(fields), actual.Blocks);
        Assert.Equal(fields.GetProperty("Packing").GetByte(), actual.Packing);
        if (HasRaggedShape(fields.GetProperty("Scale")))
            Assert.Equal(
                DescribeRagged(RaggedOfEntry(fields.GetProperty("Scale"), "data")),
                DescribeRagged(Assert.IsAssignableFrom<RaggedTensor>(actual.WireFields![2])));
        else
            AssertField(fields.GetProperty("Scale"), actual.Scale);
        if (HasRaggedShape(fields.GetProperty("Values")))
            Assert.Equal(
                DescribeRagged(RaggedOfEntry(fields.GetProperty("Values"), "data")),
                DescribeRagged(Assert.IsAssignableFrom<RaggedTensor>(actual.WireFields![3])));
        else
            AssertField(fields.GetProperty("Values"), actual.Values);
        Assert.Equal(fields.GetProperty("Width").GetUInt32(), actual.Width);
        AssertField(fields.GetProperty("ZeroPoint"), actual.ZeroPoint);
    }

    [Theory]
    [MemberData(nameof(Names), "quantized")]
    public void Quantized(string name)
    {
        var entry = Entry("quantized", name);
        var fields = entry.GetProperty("fields");
        var record = QuantizedOf(fields);
        var hex = entry.GetProperty("hex").GetString();

        // Composed to the same bytes, on a connection or not.
        Assert.Equal(hex, Hex(Codec.Compose(record, Warehouse.Default, null!)));
        Assert.Equal(hex, Hex(Codec.Compose(record, new Warehouse(), new EpConnection())));

        // Read back to the same fields, in a warehouse that never saw the class.
        foreach (var warehouse in new[] { Warehouse.Default, new Warehouse() })
        {
            var (consumed, value) = Codec.ParseSync(Bytes(entry, "hex"), 0, warehouse);
            Assert.Equal((uint)Bytes(entry, "hex").Length, consumed);
            AssertQuantized(fields, Assert.IsType<QuantizedTensor>(value));
        }

        // Valid, by the full rules or, for an unknown packing, the reduced ones.
        record.Validate();
        Assert.Null(QuantizedTensor.DescribeInvalid(record));

        if (entry.GetProperty("refusal").ValueKind == JsonValueKind.String)
        {
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("dequantized").ValueKind);
            var refused = Assert.ThrowsAny<Exception>(() => record.Dequantize());
            Assert.Equal(entry.GetProperty("refusal").GetString(), refused.Message);
            return;
        }

        var dequantized = entry.GetProperty("dequantized");
        var real = record.Dequantize();
        Assert.Equal(Numbers(dequantized, "shape"), real.Shape);
        Assert.Equal(dequantized.GetProperty("data").GetString(), Hex(ElementsOf(real)));
    }

    // ---- quantizedAccepts --------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Names), "quantizedAccepts")]
    public void QuantizedAccept(string name)
    {
        var entry = Entry("quantizedAccepts", name);
        var declared = Assert.IsType<TruTypeDef>(Tru.Parse(Bytes(entry, "declared"), 0, Warehouse.Default).Value);
        Assert.Same(WellKnownTypeDefs.QuantizedTensor, declared.TypeDef);
        Assert.Equal(typeof(QuantizedTensor), declared.RuntimeType);

        var value = Parse(Bytes(entry, "value"));

        if (value == null)
        {
            Assert.True(declared.Nullable);
            return;
        }

        var record = Assert.IsType<QuantizedTensor>(value);
        Assert.True(declared.Match(Tru.FromType(typeof(QuantizedTensor), Warehouse.Default)));
        Assert.Same(record, RuntimeCaster.Cast(record, declared.RuntimeType));
        Assert.Null(QuantizedTensor.DescribeInvalid(record));
    }

    // ---- quantizedRejects --------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Names), "quantizedRejects")]
    public async Task QuantizedReject(string name)
    {
        var entry = Entry("quantizedRejects", name);
        var bytes = Bytes(entry, "hex");

        switch (entry.GetProperty("kind").GetString())
        {
            case "record":
            {
                var message = entry.GetProperty("message").GetString()!;
                var fields = entry.GetProperty("fields");
                var record = QuantizedOf(fields);

                // The codec never validates: the record composes and decodes as it is.
                Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(record, Warehouse.Default, null!)));
                var read = Assert.IsType<QuantizedTensor>(Parse(bytes));
                AssertQuantized(fields, read);

                // Refused with the rule's message, built in code or decoded, and by the helpers.
                foreach (var candidate in new[] { record, read })
                {
                    var exception = Assert.Throws<QuantizedTensorException>(() => candidate.Validate());
                    Assert.Equal(message, exception.Message);
                    Assert.Equal(message, QuantizedTensor.DescribeInvalid(candidate));
                    Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() => candidate.Dequantize()).Message);
                }

                // The same rules hold for the record a reader leaves with its fields as values.
                // A field no property holds (a ragged `Values`) is kept in the record's wire fields.
                var leased = new LeasedRecord(WellKnownTypeDefs.QuantizedTensor,
                    read.WireFields?.ToArray()
                    ?? WellKnownTypeDefs.QuantizedTensor.Properties.Select(p => p.PropertyInfo.GetValue(read)).ToArray());
                Assert.Equal(message, QuantizedTensor.DescribeInvalid(leased));
                Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() => QuantizedTensor.Validate(leased)).Message);
                Assert.Equal(message, (await Assert.ThrowsAsync<QuantizedTensorException>(async () =>
                    await QuantizedTensor.FromLeased(leased))).Message);

                var outcomes = entry.GetProperty("outcomes");
                Assert.Equal("refused", outcomes.GetProperty("send").GetString());
                foreach (var position in new[] { "argument", "writtenProperty", "returnValue", "reply" })
                {
                    Assert.Equal(nameof(ErrorType.Exception), outcomes.GetProperty(position).GetProperty("errorType").GetString());
                    Assert.Equal((int)ExceptionCode.RuntimeException, outcomes.GetProperty(position).GetProperty("code").GetInt32());
                }
                break;
            }
            case "nested":
            {
                // The record inside another value: this library composes the bytes, and reads them
                // back; a sender checks the top level only, a receiver every record in the value.
                var message = entry.GetProperty("message").GetString()!;
                var container = entry.GetProperty("container").GetString()!;
                var record = QuantizedOf(entry.GetProperty("fields"));
                object value = container switch
                {
                    "list" => new object[] { record },
                    "map" => new Map<object, object> { ["k"] = record },
                    "tuple" => ("a", record),
                    "record" => new LeasedOuter { Inner = record, Step = "x" },
                    _ => throw new Xunit.Sdk.XunitException($"Unknown container {container}."),
                };

                Assert.Equal(container == "record" ? new[] { "LeasedOuter" } : Array.Empty<string>(),
                    entry.GetProperty("records").EnumerateArray().Select(x => x.GetProperty("name").GetString()!).ToArray());
                foreach (var type in entry.GetProperty("records").EnumerateArray())
                    Assert.Equal(typeof(LeasedOuter), LeaseRecords[TypeDefIdOf(type)]);
                Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(value, LeaseWarehouse, null!)));

                // A receiver's walk of the value refuses it with the record's message.
                Assert.Null(QuantizedTensor.DescribeInvalid(value));
                Assert.Equal(message, QuantizedTensor.DescribeInvalidDeep(value, LeaseWarehouse));

                if (container == "map")
                {
                    // .NET composes the dynamic Map (TDU 0x46) and has no parser for it: a message
                    // that holds one fails to decode, before any boundary sees the record.
                    Assert.Equal("A Dynamic TDU with index 6 is not supported.",
                        Assert.Throws<NotSupportedException>(() => Codec.ParseSync(bytes, 0, LeaseWarehouse)).Message);
                    break;
                }

                var decodedBefore = WellKnownTypeDefs.RecordsDecoded;
                var (consumed, read) = Codec.ParseSync(bytes, 0, LeaseWarehouse);
                Assert.Equal((uint)bytes.Length, consumed);
                // The parser's note, which is what makes a receiver walk the value. Other tests
                // decode at the same time, so it may have moved more than once.
                Assert.True(WellKnownTypeDefs.RecordsDecoded > decodedBefore);

                object inner = container switch
                {
                    "list" => Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(read).Cast<object>()),
                    "map" => Assert.IsAssignableFrom<System.Collections.IDictionary>(read)["k"]!,
                    "tuple" => Assert.IsType<ValueTuple<string, QuantizedTensor>>(read).Item2,
                    _ => Assert.IsType<LeasedOuter>(read).Inner,
                };
                AssertQuantized(entry.GetProperty("fields"), Assert.IsType<QuantizedTensor>(inner));
                Assert.Equal(message, QuantizedTensor.DescribeInvalid(inner));

                // Sending checks the top level only; a receiver refuses the value with the
                // record's message, by its order of fields with or without the warehouse.
                var outcomes = entry.GetProperty("outcomes");
                Assert.Equal("notChecked", outcomes.GetProperty("send").GetString());
                Assert.Equal("notChecked", outcomes.GetProperty("returnValue").GetString());
                Assert.Null(QuantizedTensor.DescribeInvalid(value));
                Assert.Null(QuantizedTensor.DescribeInvalid(read));
                Assert.Equal(message, QuantizedTensor.DescribeInvalidDeep(read));
                Assert.Equal(message, QuantizedTensor.DescribeInvalidDeep(read, LeaseWarehouse));
                Assert.Equal(message, QuantizedTensor.RefusalOfReceived(read, decodedBefore, LeaseWarehouse)!.Message);
                Assert.Equal(message, QuantizedTensor.RefusalOfReceived(read, true, LeaseWarehouse)!.Message);
                Assert.Null(QuantizedTensor.RefusalOfReceived(read, false, LeaseWarehouse));

                foreach (var position in new[] { "argument", "writtenProperty", "reply", "streamItem" })
                {
                    Assert.Equal(nameof(ErrorType.Exception), outcomes.GetProperty(position).GetProperty("errorType").GetString());
                    Assert.Equal((int)ExceptionCode.RuntimeException, outcomes.GetProperty(position).GetProperty("code").GetInt32());
                }
                Assert.True(outcomes.GetProperty("reply").GetProperty("local").GetBoolean());
                Assert.True(outcomes.GetProperty("streamItem").GetProperty("local").GetBoolean());
                Assert.Equal("attachFails", outcomes.GetProperty("attachReply").GetString());
                Assert.Equal("dropped", outcomes.GetProperty("notification").GetString());

                // Composed again, as a relay forwards it, the value is written as it was received.
                Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(read, LeaseWarehouse, null!)));
                break;
            }
            case "reference":
            {
                var message = entry.GetProperty("message").GetString();
                Assert.Equal(message, Assert.ThrowsAny<Exception>(() => Tru.Parse(bytes, 0, Warehouse.Default)).Message);
                var asyncException = await Assert.ThrowsAnyAsync<Exception>(async () =>
                    await Tru.ParseAsync(bytes, 0, new EpConnection(), null));
                Assert.Equal(message, Leases.Unwrap(asyncException).Message);
                break;
            }
            default:
                throw new Xunit.Sdk.XunitException($"Unknown kind {entry.GetProperty("kind")}.");
        }
    }

    // ---- quantizedFields ---------------------------------------------------------------------------

    // Records whose integer fields are sent as other types (rule 0): refused with the message, or
    // the record of a quantized entry with the declared types.
    [Theory]
    [MemberData(nameof(Names), "quantizedFields")]
    public async Task QuantizedFields(string name)
    {
        var entry = Entry("quantizedFields", name);
        var hex = entry.GetProperty("hex").GetString()!;

        // The parser never validates and keeps each field as the wire gave it.
        var read = Assert.IsType<QuantizedTensor>(Parse(Bytes(entry, "hex")));
        var fields = read.WireFields ?? WellKnownTypeDefs.QuantizedTensor.Properties
            .Select(p => p.PropertyInfo.GetValue(read)).ToArray();
        var leased = new LeasedRecord(WellKnownTypeDefs.QuantizedTensor, fields);

        if (entry.GetProperty("message").ValueKind == JsonValueKind.String)
        {
            var message = entry.GetProperty("message").GetString()!;
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("dequantized").ValueKind);

            Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() => read.Validate()).Message);
            Assert.Equal(message, QuantizedTensor.DescribeInvalid(read));
            Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() => read.Dequantize()).Message);
            Assert.Equal(message, QuantizedTensor.RefusalOf(read)!.Message);

            // The same fields in a leased record give the same message.
            Assert.Equal(message, QuantizedTensor.DescribeInvalid(leased));
            Assert.Equal(message, (await Assert.ThrowsAsync<QuantizedTensorException>(async () =>
                await QuantizedTensor.FromLeased(leased))).Message);

            // Composed again, as a relay forwards it, the record is written as it was received.
            Assert.Equal(hex, Hex(Codec.Compose(read, Warehouse.Default, null!)));
            Assert.Equal(hex, Hex(Codec.Compose(read, new Warehouse(), new EpConnection())));
            return;
        }

        // Accepted: the record it would be with the declared types, which dequantizes the same.
        read.Validate();
        Assert.Null(QuantizedTensor.DescribeInvalid(read));
        Assert.Null(QuantizedTensor.DescribeInvalid(leased));

        var dequantized = entry.GetProperty("dequantized");
        var real = read.Dequantize();
        Assert.Equal(Numbers(dequantized, "shape"), real.Shape);
        Assert.Equal(dequantized.GetProperty("data").GetString(), Hex(ElementsOf(real)));

        var twin = Fixture.GetProperty("quantized").EnumerateArray()
            .Single(x => x.GetProperty("hex").GetString() == Hex(Codec.Compose(read, Warehouse.Default, null!)));
        Assert.Equal(dequantized.GetRawText(), twin.GetProperty("dequantized").GetRawText());
        AssertQuantized(twin.GetProperty("fields"), read);
    }

    [Fact]
    public void QuantizedFields_HasTheEntriesOfTheDocument()
    {
        var entries = Fixture.GetProperty("quantizedFields").EnumerateArray().ToArray();
        Assert.Equal(new[]
        {
            "packing-uint16-300", "width-uint64-2pow32", "width-int8-minus-1", "packing-null", "width-null",
            "packing-float32", "packing-float32-300", "packing-float64-fraction", "width-float64",
            "packing-decimal", "packing-bool", "width-bool", "width-string", "packing-and-width",
            "width-and-blocks", "blocks-float32-list", "blocks-list", "blocks-uint8", "blocks-string",
            "blocks-int32-list-negative", "blocks-uint64-list-2pow32", "values-uint8", "scale-string",
            "width-uint16", "packing-int64-width-uint64", "blocks-typed", "blocks-uint8-list",
            "blocks-int32-list", "blocks-uint64-list",
        }, entries.Select(x => x.GetProperty("name").GetString()));

        foreach (var entry in entries)
            Assert.Equal(new[] { "name", "hex", "message", "dequantized" }, entry.EnumerateObject().Select(x => x.Name));
    }

    // ---- FromLeased against the K sections ----------------------------------------------------------

    // The quantized-values-leased packets, read under the handle API, made whole by FromLeased: the
    // leases are served with deterministic content of each head's shape, `(i*7+3)&0xff` per byte.
    [Theory]
    [MemberData(nameof(QuantizedLeaseEntries))]
    public async Task QuantizedFromLeased(string section, string name)
    {
        var entry = Entry(section, name);
        var senderParity = SenderParity(entry);
        var data = Bytes(entry, "packet");

        object? value;
        if (section == "leasedCalls")
        {
            var read = await Read(Leases.ReadCallRequest(data, 5, (uint)data.Length,
                Leases.CallTargetCount(Enum.Parse<EpPacketRequest>(entry.GetProperty("request").GetString()!)),
                ReadOptions(senderParity)));
            value = ((object[])read.Arguments)[0];
        }
        else
        {
            value = (await Read(Leases.ReadLeasedReply(data, 5, (uint)data.Length, ReadOptions(senderParity)))).Value;
        }

        var leased = Assert.IsType<LeasedRecord>(value);
        Assert.Same(WellKnownTypeDefs.QuantizedTensor, leased.TypeDef);

        // Checked from the heads alone, before anything is loaded.
        QuantizedTensor.Validate(leased);
        Assert.Null(QuantizedTensor.DescribeInvalid(leased));

        // A LeaseRef has no handle to load it from.
        var refused = await Assert.ThrowsAsync<QuantizedTensorException>(async () => await QuantizedTensor.FromLeased(leased));
        Assert.Matches("^QuantizedTensor `(Scale|Values)` is a lease reference with no handle to load it from\\.$", refused.Message);

        // The same record with each head served as the tensor it names.
        var served = new Dictionary<uint, Tensor>();
        var resolved = leased.Values.Select(field =>
        {
            if (field is not LeaseRef lease)
                return field;
            var tensor = Served(lease.Head);
            served[lease.LeaseId] = tensor;
            return tensor;
        }).ToArray();

        var whole = await QuantizedTensor.FromLeased(new LeasedRecord(WellKnownTypeDefs.QuantizedTensor, resolved));

        var fields = entry.GetProperty(section == "leasedCalls" ? "arguments" : "value");
        var record = section == "leasedCalls"
            ? fields[0].GetProperty("value").GetProperty("record")
            : fields.GetProperty("record");
        var expected = record.GetProperty("fields").EnumerateArray().ToArray();

        Assert.Equal(6, expected.Length);
        Assert.Equal(
            expected[0].TryGetProperty("null", out _)
                ? null
                : expected[0].GetProperty("uint32List").EnumerateArray().Select(x => x.GetUInt32()).ToArray(),
            whole.Blocks);
        Assert.Equal(expected[1].GetProperty("uint8").GetByte(), whole.Packing);
        Assert.Equal(expected[4].GetProperty("uint32").GetUInt32(), whole.Width);

        var tensors = new (JsonElement Expected, Tensor? Actual)[]
        {
            (expected[2], whole.Scale), (expected[3], whole.Values), (expected[5], whole.ZeroPoint),
        };

        foreach (var (field, actual) in tensors)
        {
            if (field.TryGetProperty("lease", out var lease))
                Assert.Same(served[lease.GetUInt32()], actual);
            else if (field.TryGetProperty("null", out _))
                Assert.Null(actual);
            else
                AssertJournalValue(field, actual!);
        }

        whole.Validate();
    }

    public static IEnumerable<object[]> QuantizedLeaseEntries()
        => new[] { "leasedCalls", "leasedReplies" }.SelectMany(section =>
            Fixture.GetProperty(section).EnumerateArray()
                .Where(x => x.GetProperty("name").GetString()!.StartsWith("quantized-", StringComparison.Ordinal))
                .Select(x => new object[] { section, x.GetProperty("name").GetString()! }));

    static Tensor Served(TensorHead head)
    {
        var bytes = new byte[head.ByteLength];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)((i * 7 + 3) & 0xFF);
        return Tensor.FromBytes(head.ElementType, head.Shape.ToArray(), bytes);
    }

    [Fact]
    public void QuantizedSections_CoverEveryRule()
    {
        // Every message of "Validation" has a record vector.
        var messages = Fixture.GetProperty("quantizedRejects").EnumerateArray()
            .Where(x => x.GetProperty("kind").GetString() == "record")
            .Select(x => x.GetProperty("message").GetString()!)
            .ToList();

        foreach (var prefix in new[]
                 {
                     "QuantizedTensor `Values` must be a tensor of a quantized element type, not ",
                     "QuantizedTensor `Values` with packing Int4 must be",
                     "QuantizedTensor `Values` with packing Int4 and width",
                     "QuantizedTensor `Width` must be 0 without a packing",
                     "QuantizedTensor `Scale` must not be null.",
                     "QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64, not Tensor<Int8>[2].",
                     "QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64, not Ragged<Float32>[2,~].",
                     "QuantizedTensor `Blocks` has 3 items and the values have rank 2.",
                     "QuantizedTensor `Blocks` has 0 items and the values have rank 2.",
                     "QuantizedTensor `Scale` is Tensor<Float32>[4,1]; blocks [1,4] of [4,6] need [4,2].",
                     "QuantizedTensor `Scale` is Tensor<Float32>[3]; blocks null of [3] need [].",
                     "QuantizedTensor `Scale` is Tensor<Float32>[2]; blocks [0,0] of [2,3] need [].",
                     "QuantizedTensor `ZeroPoint` must be null or a tensor of",
                     "QuantizedTensor `ZeroPoint` must be null with packing Float4E2M1.",
                     "QuantizedTensor `Values` with packing 9 must be",
                     "QuantizedTensor `Width` 0 with packing 9",
                 })
            Assert.Contains(messages, message => message.StartsWith(prefix, StringComparison.Ordinal));

        // A record inside a list, a map, a tuple and another record, in that order.
        Assert.Equal(new[] { "list", "map", "tuple", "record" }, Fixture.GetProperty("quantizedRejects").EnumerateArray()
            .Where(x => x.GetProperty("kind").GetString() == "nested")
            .Select(x => x.GetProperty("container").GetString()!)
            .ToArray());

        // Every element of rule 1 appears as Values in a quantized vector.
        var elements = Fixture.GetProperty("quantized").EnumerateArray()
            .Select(x => x.GetProperty("fields").GetProperty("Values"))
            .Select(x => Dtype(x))
            .ToHashSet();

        foreach (var element in new[]
                 {
                     TruIdentifier.Int8, TruIdentifier.UInt8, TruIdentifier.Int16, TruIdentifier.UInt16,
                     TruIdentifier.Int32, TruIdentifier.Float8E4M3, TruIdentifier.Float8E5M2,
                 })
            Assert.Contains(element, elements);
    }

    // The element types the fixture holds are this library's: every TruIdentifier with a size.
    [Fact]
    public void FixtureElements_AreTheLibrarysElementTypes()
    {
        var fixtureElements = Fixture.GetProperty("tensors").EnumerateArray()
            .Select(x => Element(x))
            .ToHashSet();

        var libraryElements = Enum.GetValues<TruIdentifier>().Where(Tensor.IsElementType).ToHashSet();

        Assert.Equal(libraryElements.OrderBy(x => x), fixtureElements.OrderBy(x => x));

        foreach (var element in libraryElements)
            Assert.Equal(element is TruIdentifier.Float16 or TruIdentifier.BFloat16
                             or TruIdentifier.Float8E4M3 or TruIdentifier.Float8E5M2,
                TruIdentifier.IsTensorOnly(element));
    }
}
