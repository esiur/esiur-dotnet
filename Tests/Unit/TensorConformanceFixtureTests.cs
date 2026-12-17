using System.Reflection;
using System.Text.Json;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit;

// docs/tensor-type.md, "Conformance". The vectors are produced by the TypeScript
// implementation (esiur-ts/tools/gen-tensor-fixture.mjs). Every entry is checked in both
// directions: this encoder must produce the same bytes, and this decoder must read them back
// to the same value.
public partial class TensorConformanceFixtureTests
{
    internal static readonly JsonElement Fixture = ReadFixture();

    static JsonElement ReadFixture()
    {
        var location = Path.Combine(AppContext.BaseDirectory, "ConformanceFixtures", "tensor-v1.json");
        using var document = JsonDocument.Parse(File.ReadAllText(location));
        return document.RootElement.Clone();
    }

    public static IEnumerable<object[]> Names(string section)
        => Fixture.GetProperty(section).EnumerateArray().Select(x => new object[] { x.GetProperty("name").GetString()! });

    static JsonElement Entry(string section, string name)
        => Fixture.GetProperty(section).EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);

    static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    static byte[] Bytes(JsonElement entry, string property)
        => Convert.FromHexString(entry.GetProperty(property).GetString()!);

    static TruIdentifier Element(JsonElement entry, string property = "element")
        => Enum.Parse<TruIdentifier>(entry.GetProperty(property).GetString()!);

    static Tensor TensorOf(JsonElement entry)
    {
        var shape = entry.GetProperty("shape").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        return Tensor.FromBytes(Element(entry), shape, Bytes(entry, "dataHex"));
    }

    static byte[] ElementsOf(Tensor tensor)
    {
        var bytes = new byte[tensor.ByteLength];
        tensor.CopyBytesTo(bytes);
        return bytes;
    }

    static object Parse(byte[] bytes)
    {
        var (consumed, value) = Codec.ParseSync(bytes, 0, Warehouse.Default);
        Assert.Equal((uint)bytes.Length, consumed);
        return value;
    }

    [Fact]
    public void Fixture_IsTheOneThisTestWasWrittenFor()
    {
        Assert.Equal(1, Fixture.GetProperty("fixtureVersion").GetInt32());
        Assert.Equal(Esiur.Protocol.EpConnection.ProtocolVersion, Fixture.GetProperty("protocolVersion").GetInt32());
        Assert.Equal("esiur-ts", Fixture.GetProperty("producer").GetString());

        foreach (var section in new[]
                 {
                     "descriptors", "tensors", "floatLists", "floatMaps", "tensorLists", "rejects",
                     "json", "jsonNested", "jsonRejects", "jsonReads",
                     "regions", "regionRejects", "notifications",
                     "journalReplies", "journalScripts", "journalRejects",
                     "heads", "headRejects", "chunkPlans", "regionLogs", "regionReads", "regionWrites",
                     "reattach",
                     "leasedCalls", "leasedReplies", "leaseReads", "leaseChoices", "leaseRejects", "leaseScripts",
                     "callDeadlines",
                     "streamItems", "streamItemRejects", "pulls", "pullRejects",
                     "float8Narrowing", "wellKnown", "quantized", "quantizedAccepts", "quantizedRejects",
                     "quantizedFields",
                     "raggedDescriptors", "ragged", "raggedRejects", "raggedAccepts", "raggedJson", "raggedCasting",
                     "tokenDerivations", "tokenIdRejects", "tokenHandshakes", "tokenRequests", "tokenReplies",
                 })
            Assert.NotEmpty(Fixture.GetProperty(section).EnumerateArray());
    }

    [Theory]
    [MemberData(nameof(Names), "descriptors")]
    public void Descriptor(string name)
    {
        var entry = Entry("descriptors", name);
        var nullable = entry.GetProperty("nullable").GetBoolean();

        var descriptor = entry.GetProperty("rank").ValueKind == JsonValueKind.Null
            ? new TruTensor(Element(entry), nullable)
            : new TruTensor(
                Element(entry),
                nullable,
                entry.GetProperty("sizes").EnumerateArray()
                    .Select(x => x.ValueKind == JsonValueKind.Null ? TruTensor.FreeSize : x.GetUInt32())
                    .ToArray());

        if (entry.GetProperty("rank").ValueKind != JsonValueKind.Null)
            Assert.Equal(entry.GetProperty("rank").GetInt32(), descriptor.Rank);

        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(descriptor.Compose(null!)));

        var bytes = Bytes(entry, "hex");
        var parsed = Tru.Parse(bytes, 0, Warehouse.Default);

        Assert.Equal((uint)bytes.Length, parsed.Size);
        var tensor = Assert.IsType<TruTensor>(parsed.Value);
        Assert.True(descriptor.Match(tensor));
        Assert.Equal(nullable, tensor.Nullable);
        Assert.Equal(descriptor.AnyRank, tensor.AnyRank);
    }

    [Theory]
    [MemberData(nameof(Names), "tensors")]
    public void TensorValue(string name)
    {
        var entry = Entry("tensors", name);
        var tensor = TensorOf(entry);

        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(tensor, Warehouse.Default, null)));

        var parsed = Assert.IsAssignableFrom<Tensor>(Parse(Bytes(entry, "hex")));

        Assert.Equal(tensor.ElementType, parsed.ElementType);
        Assert.Equal(tensor.Shape, parsed.Shape);
        Assert.Equal(Hex(ElementsOf(tensor)), Hex(ElementsOf(parsed)));
    }

    // "Stores": the stored form of a tensor is the bytes a connection sends for it.
    [Theory]
    [MemberData(nameof(Names), "tensors")]
    public void StoredTensor(string name)
    {
        var entry = Entry("tensors", name);
        var tensor = TensorOf(entry);
        var stored = Bytes(entry, "hex");

        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(tensor.Compose()));

        var parsed = Tensor.Parse(stored);

        Assert.Equal(tensor.ElementType, parsed.ElementType);
        Assert.Equal(tensor.Shape, parsed.Shape);
        Assert.Equal(Hex(ElementsOf(tensor)), Hex(ElementsOf(parsed)));

        foreach (var other in new[] { stored.Append((byte)0).ToArray(), stored.AsSpan(0, stored.Length - 1).ToArray() })
            Assert.Equal(
                "The bytes are not a stored tensor.",
                Assert.Throws<FormatException>(() => Tensor.Parse(other)).Message);
    }

    [Theory]
    [MemberData(nameof(Names), "floatLists")]
    [MemberData(nameof(Names), "tensorLists")]
    [MemberData(nameof(Names), "rejects")]
    public void NotAStoredTensor(string name)
    {
        var entry = new[] { "floatLists", "tensorLists", "rejects" }
            .SelectMany(section => Fixture.GetProperty(section).EnumerateArray())
            .First(x => x.GetProperty("name").GetString() == name);

        Assert.Equal(
            "The bytes are not a stored tensor.",
            Assert.Throws<FormatException>(() => Tensor.Parse(Bytes(entry, "hex"))).Message);
    }

    [Theory]
    [MemberData(nameof(Names), "floatLists")]
    public void FloatList(string name)
    {
        var entry = Entry("floatLists", name);
        var data = Bytes(entry, "dataHex");
        Array values = FloatArray(Element(entry), data);

        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(values, Warehouse.Default, null)));

        var parsed = Assert.IsAssignableFrom<Array>(Parse(Bytes(entry, "hex")));
        Assert.Equal(values.GetType(), parsed.GetType());

        var parsedBytes = new byte[data.Length];
        Buffer.BlockCopy(parsed, 0, parsedBytes, 0, data.Length);
        Assert.Equal(Hex(data), Hex(parsedBytes));
        Assert.Equal(values.Length, parsed.Length);
    }

    static Array FloatArray(TruIdentifier element, byte[] data)
    {
        Array values = element == TruIdentifier.Float32
            ? new float[data.Length / sizeof(float)]
            : new double[data.Length / sizeof(double)];
        Buffer.BlockCopy(data, 0, values, 0, data.Length);
        return values;
    }

    [Theory]
    [MemberData(nameof(Names), "floatMaps")]
    public void FloatMap(string name)
    {
        var entry = Entry("floatMaps", name);
        var keys = entry.GetProperty("keys").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        var element = Element(entry, "valueElement");
        var values = FloatArray(element, Bytes(entry, "valuesHex"));

        object map;

        if (element == TruIdentifier.Float32)
        {
            var typed = new Map<int, float>();
            for (var i = 0; i < keys.Length; i++)
                typed[keys[i]] = ((float[])values)[i];
            map = typed;
        }
        else
        {
            var typed = new Map<int, double>();
            for (var i = 0; i < keys.Length; i++)
                typed[keys[i]] = ((double[])values)[i];
            map = typed;
        }

        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(map, Warehouse.Default, null)));

        var parsed = Parse(Bytes(entry, "hex"));
        Assert.Equal(map.GetType(), parsed.GetType());

        // Bit patterns, not values: the vectors include NaN.
        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(parsed, Warehouse.Default, null)));
    }

    [Theory]
    [MemberData(nameof(Names), "tensorLists")]
    public void TensorList(string name)
    {
        var entry = Entry("tensorLists", name);

        // A list of ragged values (docs/tensor-ragged.md, "Inside other values"): the continuation
        // form when two descriptors are equal, whatever the rows.
        if (entry.GetProperty("items").EnumerateArray().Any(HasRaggedShape))
        {
            var raggedItems = entry.GetProperty("items").EnumerateArray().Select(x => RaggedOfEntry(x)).ToArray();
            var raggedList = Array.CreateInstance(RaggedTensor.GetRaggedClrType(Element(entry))!, raggedItems.Length);
            for (var i = 0; i < raggedItems.Length; i++)
                raggedList.SetValue(raggedItems[i], i);

            Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(raggedList, Warehouse.Default, null)));

            var raggedParsed = Assert.IsAssignableFrom<Array>(Parse(Bytes(entry, "hex")));
            Assert.Equal(raggedList.GetType(), raggedParsed.GetType());
            Assert.Equal(raggedItems.Select(DescribeRagged), raggedParsed.Cast<RaggedTensor>().Select(DescribeRagged));
            return;
        }

        var items = entry.GetProperty("items").EnumerateArray().Select(TensorOf).ToArray();

        var list = Array.CreateInstance(Tensor.GetTensorClrType(Element(entry)), items.Length);
        for (var i = 0; i < items.Length; i++)
            list.SetValue(items[i], i);

        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(list, Warehouse.Default, null)));

        var parsed = Assert.IsAssignableFrom<Array>(Parse(Bytes(entry, "hex")));
        Assert.Equal(list.GetType(), parsed.GetType());
        Assert.Equal(items.Length, parsed.Length);

        for (var i = 0; i < items.Length; i++)
        {
            var tensor = Assert.IsAssignableFrom<Tensor>(parsed.GetValue(i));
            Assert.Equal(items[i].Shape, tensor.Shape);
            Assert.Equal(Hex(ElementsOf(items[i])), Hex(ElementsOf(tensor)));
        }
    }

    [Theory]
    [MemberData(nameof(Names), "rejects")]
    public void Reject(string name)
    {
        var entry = Entry("rejects", name);
        var bytes = Bytes(entry, "hex");

        var exception = Xunit.Record.Exception(() => Codec.ParseSync(bytes, 0, Warehouse.Default));

        Assert.True(exception != null, $"Accepted: {entry.GetProperty("reason").GetString()}");

        // A descriptor with no content after it is a head where none may be, whatever the size it
        // names: a value that cannot be decoded, never one above a limit (docs/tensor-arguments.md,
        // "Where a head is valid").
        if (HeadWithoutContent.IsMatch(exception!.Message))
        {
            Assert.IsNotType<ParserLimitException>(exception);
            return;
        }

        Assert.True(
            exception is ParserLimitException,
            $"{entry.GetProperty("reason").GetString()} Rejected with {exception.GetType().Name}: {exception.Message}");
    }

    // ---- the JSON form ("Tooling") ------------------------------------------------------------

    static readonly JsonSerializerOptions CompactJson = new();

    [Theory]
    [MemberData(nameof(Names), "json")]
    public void Json(string name)
    {
        var entry = Entry("json", name);
        var tensor = TensorOf(entry);
        var json = entry.GetProperty("json").GetString()!;

        // The writer produces the same text as the TypeScript one.
        Assert.Equal(json, JsonSerializer.Serialize(tensor, tensor.GetType(), CompactJson));

        // The reader gives the same elements, with the element type declared and without.
        foreach (var target in new[] { tensor.GetType(), typeof(Tensor) })
        {
            var read = Assert.IsAssignableFrom<Tensor>(JsonSerializer.Deserialize(json, target));
            Assert.Equal(tensor.GetType(), read.GetType());
            Assert.Equal(tensor.Shape, read.Shape);
            Assert.Equal(Hex(ElementsOf(tensor)), Hex(ElementsOf(read)));
        }
    }

    [Theory]
    [MemberData(nameof(Names), "jsonNested")]
    public void JsonNested(string name)
    {
        var entry = Entry("jsonNested", name);
        var expected = TensorOf(entry);

        var read = Assert.IsAssignableFrom<Tensor>(
            JsonSerializer.Deserialize(entry.GetProperty("json").GetString()!, expected.GetType()));

        Assert.Equal(expected.Shape, read.Shape);
        Assert.Equal(Hex(ElementsOf(expected)), Hex(ElementsOf(read)));
    }

    // Object-form texts no writer produces and every reader accepts: members in another order,
    // unknown members, whitespace, escapes, bool bytes other than 0 and 1.
    [Theory]
    [MemberData(nameof(Names), "jsonReads")]
    public void JsonRead(string name)
    {
        var entry = Entry("jsonReads", name);
        var expected = TensorOf(entry);

        var target = entry.GetProperty("declared").ValueKind == JsonValueKind.Null
            ? typeof(Tensor)
            : Tensor.GetTensorClrType(Element(entry, "declared"));

        var read = Assert.IsAssignableFrom<Tensor>(
            JsonSerializer.Deserialize(entry.GetProperty("json").GetString()!, target));

        Assert.Equal(expected.GetType(), read.GetType());
        Assert.Equal(expected.Shape, read.Shape);
        Assert.Equal(Hex(ElementsOf(expected)), Hex(ElementsOf(read)));
    }

    [Theory]
    [MemberData(nameof(Names), "jsonRejects")]
    public void JsonReject(string name)
    {
        var entry = Entry("jsonRejects", name);
        var json = entry.GetProperty("json").GetString()!;

        // Without a declared element the target is the untyped tensor.
        var target = entry.GetProperty("element").ValueKind == JsonValueKind.Null
            ? typeof(Tensor)
            : Tensor.GetTensorClrType(Element(entry));

        var exception = Xunit.Record.Exception(() => JsonSerializer.Deserialize(json, target));

        Assert.True(exception != null, $"Accepted: {entry.GetProperty("reason").GetString()}");
        Assert.True(
            exception is JsonException,
            $"{entry.GetProperty("reason").GetString()} Rejected with {exception.GetType().Name}: {exception.Message}");
    }

    // ---- region updates ("Region updates", "Composing once") ---------------------------------

    // A shape of a ragged value writes a ragged dimension as "~" (docs/tensor-ragged.md, "Conformance").
    static int[] Numbers(JsonElement entry, string property)
        => entry.GetProperty(property).EnumerateArray()
            .Select(x => x.ValueKind == JsonValueKind.String && x.GetString() == "~" ? RaggedTensor.RaggedSize : x.GetInt32())
            .ToArray();

    static TruIdentifier Dtype(JsonElement entry)
        => TensorJsonConverter.GetElement(entry.GetProperty("dtype").GetString())
            ?? throw new InvalidOperationException($"Unknown dtype {entry.GetProperty("dtype")}.");

    [Theory]
    [MemberData(nameof(Names), "regions")]
    public void Region(string name)
    {
        var entry = Entry("regions", name);
        var shape = Numbers(entry, "shape");
        var offset = Numbers(entry, "offset");
        var size = Numbers(entry, "size");

        // A region of a ragged value is a region of its values tensor; the offsets never change.
        if (HasRaggedShape(entry))
        {
            var ragged = RaggedOf(Dtype(entry), shape, OffsetsOf(entry.GetProperty("offsets")), Bytes(entry, "whole"));
            var offsets = DescribeRagged(ragged).Split(' ')[1];

            Assert.Equal(entry.GetProperty("region").GetString(), Hex(ElementsOf(ragged.CopyRegion(offset, size))));
            ragged.AssignRegion(new TensorRegion(offset, Tensor.FromBytes(Dtype(entry), size, Bytes(entry, "patch"))));
            Assert.Equal(entry.GetProperty("after").GetString(), Hex(ElementsOf(ragged.Values)));
            Assert.Equal(offsets, DescribeRagged(ragged).Split(' ')[1]);
            return;
        }

        var whole = Tensor.FromBytes(Dtype(entry), shape, Bytes(entry, "whole"));

        Assert.True(TensorRegion.Fits(shape, offset, size));

        // Copying the region out.
        var region = whole.CopyRegion(offset, size);
        Assert.Equal(size, region.Shape);
        Assert.Equal(whole.ElementType, region.ElementType);
        Assert.Equal(entry.GetProperty("region").GetString(), Hex(ElementsOf(region)));

        // A rectangular array gives the same region without becoming a tensor first.
        if (shape.Length > 0)
            Assert.Equal(
                entry.GetProperty("region").GetString(),
                Hex(ElementsOf(Tensor.CopyRegionOf(whole.ToRectangularArray(), offset, size))));

        // Assigning other elements into it changes exactly the region.
        var patch = Tensor.FromBytes(Dtype(entry), size, Bytes(entry, "patch"));
        whole.AssignRegion(new TensorRegion(offset, patch));
        Assert.Equal(entry.GetProperty("after").GetString(), Hex(ElementsOf(whole)));

        // The object a proxy replaces its tensor with holds the same elements.
        Assert.Equal(entry.GetProperty("after").GetString(), Hex(ElementsOf(whole.WithSameBuffer())));
    }

    [Theory]
    [MemberData(nameof(Names), "regionRejects")]
    public void RegionReject(string name)
    {
        var entry = Entry("regionRejects", name);
        var shape = Numbers(entry, "shape");
        var offset = Numbers(entry, "offset");
        var size = Numbers(entry, "size");

        if (HasRaggedShape(entry))
        {
            var offsets = OffsetsOf(entry.GetProperty("offsets"));
            var valuesShape = RaggedTensor.CheckParts(RaggedTensor.DescriptorOf(Dtype(entry), shape), offsets);
            var ragged = RaggedOf(Dtype(entry), shape, offsets,
                new byte[Tensor.CountElements(valuesShape) * Tensor.GetElementSize(Dtype(entry))]);

            Assert.Equal(
                entry.GetProperty("message").GetString(),
                Assert.Throws<ArgumentException>(() => ragged.CopyRegion(offset, size)).Message);
            Assert.Equal(
                entry.GetProperty("message").GetString(),
                Assert.Throws<ArgumentException>(() => ragged.AssignRegion(
                    new TensorRegion(offset, Tensor.FromBytes(Dtype(entry), size, new byte[Tensor.CountElements(size) * Tensor.GetElementSize(Dtype(entry))])))).Message.Split(" (Parameter")[0]);
            return;
        }

        var whole = Tensor.FromBytes(
            Dtype(entry), shape, new byte[Tensor.CountElements(shape) * Tensor.GetElementSize(Dtype(entry))]);

        Assert.False(TensorRegion.Fits(shape, offset, size));

        var exception = Assert.Throws<ArgumentException>(() => whole.CopyRegion(offset, size));
        Assert.Equal(entry.GetProperty("message").GetString(), exception.Message);
    }

    [Theory]
    [MemberData(nameof(Names), "notifications")]
    public void Notification(string name)
    {
        var entry = Entry("notifications", name);
        var warehouse = new Warehouse();
        warehouse.Configuration.Parser.MaximumAllocationSize = 0;
        warehouse.Configuration.Parser.MaximumPacketSize = 0;

        var action = (Esiur.Net.Packets.EpPacketNotification)entry.GetProperty("action").GetByte();
        var resourceId = entry.GetProperty("resourceId").GetUInt32();
        var generation = Bytes(entry, "generation");
        var revision = ulong.Parse(entry.GetProperty("revision").GetString()!);
        var recordedAt = DateTime.Parse(
            entry.GetProperty("recordedAt").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind);
        var index = entry.GetProperty("index").GetUInt16();
        var region = entry.GetProperty("offset").ValueKind != JsonValueKind.Null;
        var offset = region ? Numbers(entry, "offset") : null;
        var baseAge = region ? ulong.Parse(entry.GetProperty("base").GetString()!) : 0UL;
        // A whole ragged value is a PropertyModified like a tensor (docs/tensor-ragged.md, "Notifications").
        object tensor = HasRaggedShape(entry)
            ? RaggedOfEntry(entry, "data")
            : Tensor.FromBytes(Dtype(entry), Numbers(entry, "shape"), Bytes(entry, "data"));
        var expected = entry.GetProperty("packet").GetString();

        Assert.Equal(
            region
                ? Esiur.Net.Packets.EpPacketNotification.PropertyRegionModified
                : Esiur.Net.Packets.EpPacketNotification.PropertyModified,
            action);

        var head = region
            ? new object[] { resourceId, generation, revision, recordedAt, index, baseAge, Esiur.Protocol.SharedPropertyPacket.ToWire(offset!) }
            : new object[] { resourceId, generation, revision, recordedAt, index };

        // The shared packet is these bytes, and so is what the general composer writes.
        var shared = Esiur.Protocol.SharedPropertyPacket.Compose(action, head, tensor, warehouse, out _, out _);
        Assert.Equal(expected, Hex(shared));

        var general = Codec.Compose(head.Append(tensor).ToArray(), warehouse, null);
        Assert.Equal(expected, Hex(new[] { (byte)(0x20 | (byte)action) }.Concat(general).ToArray()));

        // And they read back as the arguments.
        var packet = Bytes(entry, "packet");
        var (consumed, parsed) = Codec.ParseSync(packet, 1, warehouse);
        Assert.Equal((uint)packet.Length - 1, consumed);

        var arguments = Assert.IsAssignableFrom<object[]>(parsed);
        Assert.Equal(region ? 8 : 6, arguments.Length);
        Assert.Equal(resourceId, Convert.ToUInt32(arguments[0]));
        Assert.Equal(generation, Assert.IsType<byte[]>(arguments[1]));
        Assert.Equal(revision, Convert.ToUInt64(arguments[2]));
        Assert.Equal(recordedAt, Assert.IsType<DateTime>(arguments[3]).ToUniversalTime());
        Assert.Equal(index, Convert.ToUInt16(arguments[4]));

        if (region)
        {
            Assert.Equal(baseAge, Convert.ToUInt64(arguments[5]));
            Assert.Equal(
                offset,
                Assert.IsAssignableFrom<System.Collections.IEnumerable>(arguments[6])
                    .Cast<object>().Select(Convert.ToInt32).ToArray());
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("base").ValueKind);
        }

        if (tensor is RaggedTensor ragged)
        {
            Assert.Equal(DescribeRagged(ragged), DescribeRagged(Assert.IsAssignableFrom<RaggedTensor>(arguments[^1])));
            return;
        }

        var dense = (Tensor)tensor;
        var value = Assert.IsAssignableFrom<Tensor>(arguments[^1]);
        Assert.Equal(dense.ElementType, value.ElementType);
        Assert.Equal(dense.Shape, value.Shape);
        Assert.Equal(Hex(ElementsOf(dense)), Hex(ElementsOf(value)));
    }

    // ---- the journal ("Journaling region updates") -------------------------------------------

    const ResourceJournalEntryKind WholeKind = ResourceJournalEntryKind.PropertyModified;
    const ResourceJournalEntryKind EventKind = ResourceJournalEntryKind.EventOccurred;
    const ResourceJournalEntryKind RegionKind = ResourceJournalEntryKind.PropertyRegionModified;

    static ulong Revision(JsonElement entry, string property = "revision")
        => ulong.Parse(entry.GetProperty(property).GetString()!);

    static DateTime Time(JsonElement entry, string property = "recordedAt")
        => DateTime.Parse(
            entry.GetProperty(property).GetString()!,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind);

    static ResourceCursor Cursor(JsonElement cursor)
        => new(new Guid(Bytes(cursor, "generation")), Revision(cursor));

    static Tensor PlainTensor(JsonElement tensor)
        => Tensor.FromBytes(Dtype(tensor), Numbers(tensor, "shape"), Bytes(tensor, "data"));

    // A value of the journal vectors: a tensor, a region or a text.
    static object JournalValue(JsonElement value)
    {
        if (value.TryGetProperty("tensor", out var tensor))
            return PlainTensor(tensor);

        if (value.TryGetProperty("ragged", out var ragged))
            return RaggedOfEntry(ragged, "data");

        if (value.TryGetProperty("region", out var region))
            return new TensorRegion(Numbers(region, "offset"), PlainTensor(region));

        return value.GetProperty("text").GetString()!;
    }

    static void AssertJournalValue(JsonElement expected, object actual)
    {
        if (expected.TryGetProperty("ragged", out var ragged))
            Assert.Equal(
                DescribeRagged(RaggedOfEntry(ragged, "data")),
                DescribeRagged(Assert.IsAssignableFrom<RaggedTensor>(actual)));
        else if (expected.TryGetProperty("tensor", out var tensor))
        {
            var value = Assert.IsAssignableFrom<Tensor>(actual);
            Assert.Equal(Dtype(tensor), value.ElementType);
            Assert.Equal(Numbers(tensor, "shape"), value.Shape);
            Assert.Equal(tensor.GetProperty("data").GetString(), Hex(ElementsOf(value)));
        }
        else if (expected.TryGetProperty("region", out var region))
        {
            var value = Assert.IsType<TensorRegion>(actual);
            Assert.Equal(Numbers(region, "offset"), value.Offset);
            Assert.Equal(Dtype(region), value.Value.ElementType);
            Assert.Equal(Numbers(region, "shape"), value.Value.Shape);
            Assert.Equal(region.GetProperty("data").GetString(), Hex(ElementsOf(value.Value)));
        }
        else
        {
            Assert.Equal(expected.GetProperty("text").GetString(), actual);
        }
    }

    [Theory]
    [MemberData(nameof(Names), "journalReplies")]
    public void JournalReply(string name)
    {
        var entry = Entry("journalReplies", name);
        var warehouse = new Warehouse();
        warehouse.Configuration.Parser.MaximumAllocationSize = 0;
        warehouse.Configuration.Parser.MaximumPacketSize = 0;

        var oldest = Cursor(entry.GetProperty("oldestAvailable"));
        var high = Cursor(entry.GetProperty("highWatermark"));
        var next = Cursor(entry.GetProperty("next"));
        var expired = entry.GetProperty("cursorExpired").GetBoolean();
        var more = entry.GetProperty("hasMore").GetBoolean();
        var described = entry.GetProperty("entries").EnumerateArray().ToArray();

        var entries = described.Select(x => new ResourceJournalEntry(
            new ResourceCursor(new Guid(Bytes(x, "generation")), Revision(x)),
            Time(x),
            (ResourceJournalEntryKind)x.GetProperty("kind").GetByte(),
            x.GetProperty("memberIndex").GetUInt16(),
            JournalValue(x.GetProperty("value")))).ToArray();

        // The arguments of the reply as the node sends them.
        var arguments = new object[]
        {
            oldest.Generation.ToByteArray(), oldest.Revision,
            high.Generation.ToByteArray(), high.Revision,
            next.Generation.ToByteArray(), next.Revision,
            expired,
            more,
            entries.Select(x => (object)new object[]
            {
                x.Cursor.Generation.ToByteArray(),
                x.Cursor.Revision,
                x.RecordedAt,
                (byte)x.Kind,
                x.MemberIndex,
                Esiur.Protocol.EpConnection.JournalValueToWire(x),
            }).ToArray(),
        };

        Assert.Equal(entry.GetProperty("payload").GetString(), Hex(Codec.Compose(arguments, warehouse, null)));

        // And they read back as the page.
        var payload = Bytes(entry, "payload");
        var (consumed, parsed) = Codec.ParseSync(payload, 0, warehouse);
        Assert.Equal((uint)payload.Length, consumed);

        var values = Assert.IsAssignableFrom<object[]>(parsed);
        Assert.Equal(9, values.Length);
        Assert.Equal(oldest, new ResourceCursor(new Guid((byte[])values[0]), Convert.ToUInt64(values[1])));
        Assert.Equal(high, new ResourceCursor(new Guid((byte[])values[2]), Convert.ToUInt64(values[3])));
        Assert.Equal(next, new ResourceCursor(new Guid((byte[])values[4]), Convert.ToUInt64(values[5])));
        Assert.Equal(expired, Convert.ToBoolean(values[6]));
        Assert.Equal(more, Convert.ToBoolean(values[7]));

        var items = Assert.IsAssignableFrom<object[]>(values[8]);
        Assert.Equal(described.Length, items.Length);

        for (var i = 0; i < items.Length; i++)
        {
            var item = Assert.IsAssignableFrom<object[]>(items[i]);
            var kind = (ResourceJournalEntryKind)Convert.ToByte(item[3]);

            Assert.Equal(6, item.Length);
            Assert.Equal(entries[i].Cursor, new ResourceCursor(new Guid((byte[])item[0]), Convert.ToUInt64(item[1])));
            Assert.Equal(entries[i].RecordedAt, Assert.IsType<DateTime>(item[2]).ToUniversalTime());
            Assert.Equal(entries[i].Kind, kind);
            Assert.Equal(entries[i].MemberIndex, Convert.ToByte(item[4]));
            AssertJournalValue(
                described[i].GetProperty("value"),
                Esiur.Protocol.EpConnection.JournalValueFromWire(kind, item[5]));
        }
    }

    [Theory]
    [MemberData(nameof(Names), "journalScripts")]
    public void JournalScript(string name)
    {
        var entry = Entry("journalScripts", name);
        var generation = new Guid(Bytes(entry, "generation"));
        var resource = new Esiur.Stores.MemoryStore();

        var buffer = new ResourceJournalBuffer(
            entry.GetProperty("maximumEntries").GetInt32(),
            entry.GetProperty("maximumBytes").GetInt64());

        foreach (var step in entry.GetProperty("steps").EnumerateArray())
        {
            var kind = step.GetProperty("op").GetString() switch
            {
                "whole" => WholeKind,
                "region" => RegionKind,
                "event" => EventKind,
                var other => throw new InvalidOperationException($"Unknown step {other}."),
            };

            // The live tensor after the change goes with a region, as an instance passes it.
            object? whole = step.GetProperty("whole").ValueKind == JsonValueKind.Null
                ? null
                : HasRaggedShape(step.GetProperty("whole"))
                    ? RaggedOfEntry(step.GetProperty("whole"), "data")
                    : PlainTensor(step.GetProperty("whole"));

            Assert.True(buffer.AppendJournalEntry(
                resource,
                new ResourceJournalEntry(
                    new ResourceCursor(generation, Revision(step)),
                    Time(step),
                    kind,
                    step.GetProperty("memberIndex").GetUInt16(),
                    JournalValue(step.GetProperty("value")),
                    whole),
                step.GetProperty("retain").GetBoolean()));
        }

        // What a reader that follows from the start is given.
        var page = buffer.QueryJournal(resource, new ResourceJournalQuery { Limit = 10000 });
        var retained = entry.GetProperty("retained").EnumerateArray().ToArray();

        Assert.Equal(Revision(entry, "head"), page.HighWatermark.Revision);
        Assert.Equal(generation, page.HighWatermark.Generation);
        Assert.Equal(Revision(entry, "oldestAvailable"), page.OldestAvailable.Revision);
        Assert.Equal(retained.Length, page.Entries.Length);

        for (var i = 0; i < retained.Length; i++)
        {
            Assert.Equal(Revision(retained[i]), page.Entries[i].Cursor.Revision);
            Assert.Equal((ResourceJournalEntryKind)retained[i].GetProperty("kind").GetByte(), page.Entries[i].Kind);
            Assert.Equal(retained[i].GetProperty("memberIndex").GetUInt16(), page.Entries[i].MemberIndex);
            AssertJournalValue(retained[i].GetProperty("value"), page.Entries[i].Value);
        }

        // The filter for properties selects whole values and regions and no event.
        Assert.Equal(
            entry.GetProperty("propertyRevisions").EnumerateArray().Select(x => ulong.Parse(x.GetString()!)).ToArray(),
            buffer.QueryJournal(resource, new ResourceJournalQuery { Limit = 10000, Kind = WholeKind })
                .Entries.Select(x => x.Cursor.Revision).ToArray());

        // A cursor is expired exactly when it is before what was discarded.
        var discarded = Revision(entry, "discardedThrough");
        Assert.False(buffer.QueryJournal(
            resource, new ResourceJournalQuery { After = new ResourceCursor(generation, discarded) }).CursorExpired);
        if (discarded > 0)
            Assert.True(buffer.QueryJournal(
                resource, new ResourceJournalQuery { After = new ResourceCursor(generation, discarded - 1) }).CursorExpired);

        // The whole value of each property as of each revision.
        foreach (var state in entry.GetProperty("states").EnumerateArray())
        {
            var index = state.GetProperty("memberIndex").GetUInt16();
            var through = state.GetProperty("throughRevision").ValueKind == JsonValueKind.Null
                ? (ulong?)null
                : Revision(state, "throughRevision");
            var what = $"property {index} through {(through.HasValue ? through.ToString() : "the high watermark")}";

            var reply = buffer.QueryJournal(
                resource, new ResourceJournalQuery { State = true, MemberIndex = index, ThroughRevision = through });

            Assert.True(state.GetProperty("cursorExpired").GetBoolean() == reply.CursorExpired, what);
            Assert.False(reply.HasMore);
            Assert.Equal(new ResourceCursor(generation, Revision(state, "next")), reply.Next);
            Assert.Equal(page.HighWatermark, reply.HighWatermark);
            Assert.Equal(page.OldestAvailable, reply.OldestAvailable);

            if (state.GetProperty("entry").ValueKind == JsonValueKind.Null)
            {
                Assert.True(reply.Entries.Length == 0, what);
                continue;
            }

            Assert.True(reply.Entries.Length == 1, what);

            var expected = state.GetProperty("entry");
            var found = reply.Entries[0];

            Assert.Equal(WholeKind, found.Kind);
            Assert.Equal(index, found.MemberIndex);
            Assert.Equal(new ResourceCursor(generation, Revision(expected)), found.Cursor);
            Assert.Equal(Time(expected), found.RecordedAt);
            AssertJournalValue(expected.GetProperty("value"), found.Value);
        }
    }

    [Theory]
    [MemberData(nameof(Names), "journalRejects")]
    public void JournalReject(string name)
    {
        var entry = Entry("journalRejects", name);

        var query = new ResourceJournalQuery
        {
            State = entry.GetProperty("state").GetBoolean(),
            Kind = entry.GetProperty("kind").ValueKind == JsonValueKind.Null
                ? null
                : (ResourceJournalEntryKind)entry.GetProperty("kind").GetByte(),
            MemberIndex = entry.GetProperty("memberIndex").ValueKind == JsonValueKind.Null
                ? null
                : entry.GetProperty("memberIndex").GetUInt16(),
        };

        var exception = Assert.Throws<ArgumentException>(() =>
            new ResourceJournalBuffer().QueryJournal(new Esiur.Stores.MemoryStore(), query));
        Assert.Equal(entry.GetProperty("message").GetString(), exception.Message);
    }

    // docs/tensor-large.md, docs/tensor-region-writes.md and docs/tensor-reattach.md. The
    // sections below hold what does not need a connection: heads, chunk plans, the change
    // log, and the elements a region read returns and a region write leaves.

    public static IEnumerable<object[]> ValueHeads()
        => Fixture.GetProperty("heads").EnumerateArray()
            .Where(x => x.GetProperty("position").GetString() == "value")
            .Select(x => new object[] { x.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(ValueHeads))]
    public void Head(string name)
    {
        var entry = Entry("heads", name);
        var head = HeadOf(entry);

        Assert.Equal(entry.GetProperty("byteLength").GetInt64(), head.ByteLength);
        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(head, Warehouse.Default, null)));

        // Read back where a head is valid; a ragged head only where ragged heads are.
        var tdu = ParsedTdu.ParseSync(Bytes(entry, "hex"), 0, (uint)Bytes(entry, "hex").Length, Warehouse.Default);
        Assert.True(TensorHead.TryRead(tdu, out var read, allowRagged: true, Warehouse.Default));
        Assert.Equal(head.ToString(), read!.ToString());
        Assert.Equal(head.ShapeArray, read.ShapeArray);
        Assert.Equal(head.Ragged != null, !TensorHead.TryRead(tdu, out _, allowRagged: false));

        if (head.Ragged != null)
            Assert.Equal(
                head.Ragged.Offsets.Select(l => string.Join(",", l)),
                read.Ragged!.Offsets.Select(l => string.Join(",", l)));
    }

    public static IEnumerable<object[]> PlainHeadRejects()
        => Fixture.GetProperty("headRejects").EnumerateArray()
            .Where(x => x.GetProperty("stateIndex").ValueKind == JsonValueKind.Null)
            .Select(x => new object[] { x.GetProperty("name").GetString()! });

    // A head is a property state and nothing else: as a plain value it is a tensor that lost
    // its elements. Every library refuses it; the wording of the refusal is its own.
    [Theory]
    [MemberData(nameof(PlainHeadRejects))]
    public void HeadReject(string name)
    {
        var entry = Entry("headRejects", name);
        Assert.ThrowsAny<Exception>(() => Parse(Bytes(entry, "hex")));
    }

    static void AssertBoxes(JsonElement expected, List<(int[] Offset, int[] Size)> actual)
    {
        Assert.Equal(expected.GetArrayLength(), actual.Count);

        var i = 0;
        foreach (var box in expected.EnumerateArray())
        {
            Assert.Equal(Numbers(box, "offset"), actual[i].Offset);
            Assert.Equal(Numbers(box, "size"), actual[i].Size);
            i++;
        }
    }

    [Theory]
    [MemberData(nameof(Names), "chunkPlans")]
    public void ChunkPlan(string name)
    {
        var entry = Entry("chunkPlans", name);

        AssertBoxes(entry.GetProperty("chunks"), TensorChunks.Plan(
            Numbers(entry, "offset"),
            Numbers(entry, "size"),
            entry.GetProperty("elementSize").GetInt32(),
            entry.GetProperty("maximumBytes").GetInt64()));

        var limits = entry.GetProperty("limits");
        if (limits.ValueKind == JsonValueKind.Null)
            return;

        uint Limit(string property) => limits.GetProperty(property).GetUInt32();
        var maximumBytes = entry.GetProperty("maximumBytes").GetInt64();

        Assert.Equal(maximumBytes, TensorChunks.ChunkBytes(
            limits.GetProperty("chunkSize").GetInt64(),
            Limit("localAllocation"),
            Limit("localPacket"),
            Limit("remoteAllocation"),
            Limit("remotePacket"),
            limits.GetProperty("encrypted").GetBoolean(),
            Limit("localEncryptedRecord"),
            Limit("remoteEncryptedRecord")));

        // The bound a connection with these limits takes for its chunks.
        var warehouse = new Warehouse();
        warehouse.Configuration.Parser.MaximumAllocationSize = Limit("localAllocation");
        warehouse.Configuration.Parser.MaximumPacketSize = Limit("localPacket");
        warehouse.Configuration.Encryption.MaximumRecordSize = Limit("localEncryptedRecord");

        var connection = new EpConnection { TensorChunkSize = limits.GetProperty("chunkSize").GetInt32() };
        typeof(EpConnection)
            .GetField("_serverWarehouse", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, warehouse);
        connection.Session.RemoteHeaders.MaximumAllocationSize = Limit("remoteAllocation");
        connection.Session.RemoteHeaders.MaximumPacketSize = Limit("remotePacket");
        connection.Session.RemoteHeaders.MaximumEncryptedRecordSize = Limit("remoteEncryptedRecord");
        connection.Session.EncryptionActive = limits.GetProperty("encrypted").GetBoolean();

        Assert.Equal(maximumBytes, connection.ChunkBytes);
    }

    // The log as an instance keeps it: a whole value drops it, and the first region after
    // that starts one whose floor is the age the region builds on.
    [Theory]
    [MemberData(nameof(Names), "regionLogs")]
    public void RegionLogScript(string name)
    {
        var entry = Entry("regionLogs", name);
        var shape = Numbers(entry, "shape");
        var maximumEntries = entry.GetProperty("maximumEntries").GetInt32();
        var maximumBoxes = entry.GetProperty("maximumBoxes").GetInt32();

        RegionLog? log = null;
        ulong current = 0;

        foreach (var step in entry.GetProperty("steps").EnumerateArray())
        {
            var revision = Revision(step);

            if (step.GetProperty("op").GetString() == "whole")
            {
                log = null;
            }
            else
            {
                log ??= new RegionLog(current);
                log.Add(revision, Numbers(step, "offset"), Numbers(step, "size"), maximumEntries);
            }

            current = revision;

            if (step.GetProperty("floor").ValueKind == JsonValueKind.Null)
            {
                Assert.True(log == null || log.Entries.Count == 0);
            }
            else
            {
                Assert.NotNull(log);
                Assert.Equal(Revision(step, "floor"), log!.Floor);
            }

            var entries = log?.Entries ?? Array.Empty<RegionLog.Entry>();
            Assert.Equal(step.GetProperty("log").GetArrayLength(), entries.Count);

            var i = 0;
            foreach (var logged in step.GetProperty("log").EnumerateArray())
            {
                Assert.Equal(Revision(logged), entries[i].Revision);
                Assert.Equal(Numbers(logged, "offset"), entries[i].Offset);
                Assert.Equal(Numbers(logged, "size"), entries[i].Size);
                i++;
            }

            foreach (var answer in step.GetProperty("answers").EnumerateArray())
            {
                var age = Revision(answer, "age");
                var expected = answer.GetProperty("answer");
                var boxes = age < current && log != null ? log.Since(age, shape, maximumBoxes) : null;

                if (expected.ValueKind == JsonValueKind.Array)
                {
                    Assert.NotNull(boxes);
                    AssertBoxes(expected, boxes!);
                }
                else if (expected.GetString() == "nothing")
                {
                    Assert.Equal(current, age);
                }
                else
                {
                    Assert.NotEqual(current, age);
                    Assert.Null(boxes);
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Names), "regionReads")]
    public void RegionRead(string name)
    {
        var entry = Entry("regionReads", name);

        // A region of a ragged property is one of its values tensor; `rows` names the rows
        // GetRows reads with it (docs/tensor-ragged.md, "Rows").
        if (HasRaggedShape(entry))
        {
            var ragged = RaggedOf(Dtype(entry), Numbers(entry, "shape"), OffsetsOf(entry.GetProperty("offsets")), Bytes(entry, "whole"));

            if (entry.TryGetProperty("message", out var refusal))
            {
                // The node never sends this; a reader refuses it, the connection stays open.
                var parsedReply = Parse(Bytes(entry, "reply"));
                Assert.Equal(
                    refusal.GetString(),
                    Assert.Throws<CallValueException>(() => Leases.ReadRegionReply(parsedReply)).Message);
                return;
            }

            if (entry.TryGetProperty("rows", out var rows))
            {
                var run = RaggedTensor.RowsRegion(
                    ragged.ShapeArray, ragged.Offsets, rows.GetProperty("first").GetInt32(), rows.GetProperty("count").GetInt32());
                Assert.Equal(Numbers(entry, "offset"), run.Offset);
                Assert.Equal(Numbers(entry, "size"), run.Size);
            }

            Assert.Equal(
                entry.GetProperty("region").GetString(),
                Hex(ElementsOf(ragged.CopyRegion(Numbers(entry, "offset"), Numbers(entry, "size")))));

            var (raggedAge, raggedSent) = Leases.ReadRegionReply(Parse(Bytes(entry, "reply")));
            Assert.Equal(Revision(entry, "age"), raggedAge);
            Assert.Equal(entry.GetProperty("region").GetString(), Hex(ElementsOf(raggedSent)));
            return;
        }

        var whole = Tensor.FromBytes(Dtype(entry), Numbers(entry, "shape"), Bytes(entry, "whole"));
        var region = whole.CopyRegion(Numbers(entry, "offset"), Numbers(entry, "size"));

        Assert.Equal(entry.GetProperty("region").GetString(), Hex(ElementsOf(region)));

        // The reply: the age and the elements.
        var reply = Assert.IsAssignableFrom<System.Collections.IList>(Parse(Bytes(entry, "reply")));

        Assert.Equal(Revision(entry, "age"), Convert.ToUInt64(reply[0]));
        var sent = Assert.IsAssignableFrom<Tensor>(reply[1]);
        Assert.Equal(Numbers(entry, "size"), sent.Shape.ToArray());
        Assert.Equal(entry.GetProperty("region").GetString(), Hex(ElementsOf(sent)));
    }

    [Theory]
    [MemberData(nameof(Names), "regionWrites")]
    public void RegionWrite(string name)
    {
        var entry = Entry("regionWrites", name);
        var element = Dtype(entry);

        if (HasRaggedShape(entry))
        {
            RaggedRegionWrite(entry);
            return;
        }

        var whole = Tensor.FromBytes(element, Numbers(entry, "shape"), Bytes(entry, "whole"));
        var patch = Tensor.FromBytes(element, Numbers(entry, "size"), Bytes(entry, "patch"));

        whole.AssignRegion(new TensorRegion(Numbers(entry, "offset"), patch));

        Assert.Equal(entry.GetProperty("after").GetString(), Hex(ElementsOf(whole)));
        Assert.Equal(Revision(entry), Convert.ToUInt64(Parse(Bytes(entry, "reply"))));
    }

    // ---- leases (docs/tensor-arguments.md) ---------------------------------------------------

    // The record types of the lease sections, registered in the order that gives them the
    // TypeDefs 1 and 2 the vectors name. This library orders the fields of a record by their
    // names, so each name of LeasedLayer starts with its place in the vectors' order.
    [Export]
    public class LeasedLayer : IRecord
    {
        [Export("f1Weights")]
        [TensorShape(2048, 1024)]
        public Tensor<float> Weights { get; set; } = null!;

        [Export("f2Moments")]
        public Tensor<float> Moments { get; set; } = null!;

        [Export("f3Bias")]
        [TensorShape(2)]
        public Tensor<float> Bias { get; set; } = null!;

        [Export("f4Label")]
        public string Label { get; set; } = null!;
    }

    [Export]
    public class LeasedOuter : IRecord
    {
        [Export("inner")]
        public object Inner { get; set; } = null!;

        [Export("step")]
        public string Step { get; set; } = null!;
    }

    static readonly Warehouse LeaseWarehouse = new();

    static readonly Dictionary<ulong, Type> LeaseRecords = new[] { typeof(LeasedLayer), typeof(LeasedOuter) }
        .ToDictionary(type => LeaseWarehouse.GetLocalTypeDefByType(type).Id);

    // TypeDef ids are decimal strings in the fixture: 18446744073709551361 is past a double.
    static ulong TypeDefIdOf(JsonElement record) => ulong.Parse(record.GetProperty("typeDefId").GetString()!);

    // An id in the reserved range is the built-in well-known definition, never one of the
    // fixture's records or of the lease warehouse.
    static TypeDef LeaseTypeDef(ulong typeDefId)
        => WellKnownTypeDefs.IsWellKnown(typeDefId)
            ? WellKnownTypeDefs.GetById(typeDefId)!
            : LeaseWarehouse.GetLocalTypeDefByType(LeaseRecords[typeDefId]);

    // A connection that reads with the lease warehouse, as a node of it does.
    static EpConnection LeaseConnection()
    {
        var connection = new EpConnection();
        typeof(EpConnection)
            .GetField("_serverWarehouse", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, LeaseWarehouse);
        return connection;
    }

    static LeaseParity SenderParity(JsonElement entry, string property = "opened")
        => Leases.ParityOfSide(entry.GetProperty(property).GetBoolean());

    static CallReadOptions ReadOptions(LeaseParity senderParity)
        => new() { SenderParity = senderParity, Connection = LeaseConnection() };

    static CallComposeOptions ComposeOptions(LeaseParity senderParity)
        => new() { Warehouse = LeaseWarehouse, SenderParity = senderParity };

    static byte[] Packet(byte header, uint? callbackId, byte[] value)
    {
        var packet = new List<byte> { header };
        if (callbackId != null)
            packet.AddRange(BitConverter.GetBytes(callbackId.Value));
        packet.AddRange(value);
        return packet.ToArray();
    }

    // The header of a whole packet.
    static EpPacket ExpectPacket(byte[] data, EpPacketMethod method)
    {
        var packet = new EpPacket(LeaseWarehouse);
        Assert.Equal(data.Length, packet.Parse(data, 0, (uint)data.Length));
        Assert.Equal(method, packet.Method);
        return packet;
    }

    static async Task<T> Read<T>(AsyncReply<T> reply) => await reply;

    // What a failed read throws, without the wrappers of the reply chain.
    static async Task<Exception> FailureOf(Func<Task> read)
    {
        try
        {
            await read();
        }
        catch (Exception exception)
        {
            return Leases.Unwrap(exception);
        }

        throw new Xunit.Sdk.XunitException("The value was read.");
    }

    // A head of the fixture: of a tensor, or, with `offsets`, of a ragged value, whose shape is the
    // value's with "~" and whose head is that of its values tensor.
    internal static TensorHead HeadOf(JsonElement head)
    {
        if (!HasRaggedShape(head))
            return new(Dtype(head), Numbers(head, "shape"));

        var shape = Numbers(head, "shape");
        var offsets = OffsetsOf(head.GetProperty("offsets"));
        var descriptor = RaggedTensor.DescriptorOf(Dtype(head), shape);
        return new TensorHead(Dtype(head), RaggedTensor.CheckParts(descriptor, offsets), new RaggedHead(descriptor, offsets));
    }

    // A value of the lease sections as a sender passes it.
    static object LeaseArgument(JsonElement value)
    {
        if (value.TryGetProperty("lease", out var lease))
            return new LeaseRef(lease.GetUInt32(), HeadOf(value.GetProperty("head")));

        if (value.TryGetProperty("record", out var record))
            return new LeasedRecord(
                LeaseTypeDef(TypeDefIdOf(record)),
                record.GetProperty("fields").EnumerateArray().Select(LeaseArgument).ToArray());

        if (value.TryGetProperty("tuple", out var tuple))
            return new LeasedTuple(
                tuple.GetProperty("types").EnumerateArray()
                    .Select(type => Tru.Parse(Convert.FromHexString(type.GetString()!), 0, LeaseWarehouse).Value)
                    .ToArray(),
                tuple.GetProperty("elements").EnumerateArray().Select(LeaseArgument).ToArray());

        if (value.TryGetProperty("int32List", out var int32List))
            return int32List.EnumerateArray().Select(x => x.GetInt32()).ToList();

        // The kinds of the record's other fields, each written as its declared TRU.
        if (value.TryGetProperty("null", out _))
            return null!;

        if (value.TryGetProperty("uint8", out var uint8))
            return uint8.GetByte();

        if (value.TryGetProperty("uint32", out var uint32))
            return uint32.GetUInt32();

        // `Blocks` of a QuantizedTensor: a TypedList<UInt32>.
        if (value.TryGetProperty("uint32List", out var uint32List))
            return uint32List.EnumerateArray().Select(x => x.GetUInt32()).ToArray();

        return JournalValue(value);
    }

    // A value a receiver read, against the vector: a lease, a record or tuple holding some, or
    // one of the plain values.
    static void AssertLeaseValue(JsonElement expected, object? actual)
    {
        if (expected.TryGetProperty("lease", out var lease))
        {
            var read = Assert.IsType<LeaseRef>(actual);
            Assert.Equal(lease.GetUInt32(), read.LeaseId);
            var head = expected.GetProperty("head");
            Assert.Equal(Dtype(head), read.Head.ElementType);
            Assert.Equal(HeadOf(head).ShapeArray, read.Head.ShapeArray);
            Assert.Equal(HeadOf(head).ToString(), read.Head.ToString());
        }
        else if (expected.TryGetProperty("record", out var record))
        {
            var typeDef = LeaseTypeDef(TypeDefIdOf(record));
            var fields = record.GetProperty("fields").EnumerateArray().ToArray();
            IReadOnlyList<object?> values = actual is LeasedRecord leased
                ? leased.Values
                : typeDef.Properties.Select(property => property.PropertyInfo.GetValue(actual)).ToArray();

            if (actual is LeasedRecord composite)
                Assert.Same(typeDef, composite.TypeDef);
            else
                Assert.IsType(((LocalTypeDef)typeDef).DefinedType, actual);

            Assert.Equal(fields.Length, values.Count);
            for (var i = 0; i < fields.Length; i++)
                AssertLeaseValue(fields[i], values[i]);
        }
        else if (expected.TryGetProperty("tuple", out var tuple))
        {
            var elements = tuple.GetProperty("elements").EnumerateArray().ToArray();
            var values = actual is LeasedTuple leased
                ? leased.Values
                : Enumerable.Range(0, ((System.Runtime.CompilerServices.ITuple)actual!).Length)
                    .Select(i => ((System.Runtime.CompilerServices.ITuple)actual!)[i]).ToArray();

            Assert.Equal(elements.Length, values.Count);
            for (var i = 0; i < elements.Length; i++)
                AssertLeaseValue(elements[i], values[i]);
        }
        else if (expected.TryGetProperty("int32List", out var int32List))
        {
            var values = Assert.IsAssignableFrom<System.Collections.IEnumerable>(actual);
            Assert.Equal(int32List.EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                values.Cast<object>().Select(x => Convert.ToInt32(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray());
        }
        else if (expected.TryGetProperty("uint32List", out var uint32List))
        {
            var values = Assert.IsAssignableFrom<System.Collections.IEnumerable>(actual);
            Assert.Equal(uint32List.EnumerateArray().Select(x => x.GetUInt32()).ToArray(),
                values.Cast<object>().Select(x => Convert.ToUInt32(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray());
        }
        else if (expected.TryGetProperty("null", out _))
        {
            Assert.Null(actual);
        }
        else if (expected.TryGetProperty("uint8", out var uint8))
        {
            // A reader boxes a number at the width it was written; the kind is the declared TRU's.
            Assert.NotNull(actual);
            Assert.Equal(uint8.GetByte(), Convert.ToByte(actual, System.Globalization.CultureInfo.InvariantCulture));
        }
        else if (expected.TryGetProperty("uint32", out var uint32))
        {
            Assert.NotNull(actual);
            Assert.Equal(uint32.GetUInt32(), Convert.ToUInt32(actual, System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            AssertJournalValue(expected, actual!);
        }
    }

    static void AssertHeads(JsonElement expected, IReadOnlyList<LeaseRef> actual)
    {
        Assert.Equal(expected.GetArrayLength(), actual.Count);

        var i = 0;
        foreach (var head in expected.EnumerateArray())
        {
            var lease = actual[i++];
            Assert.Equal(head.GetProperty("leaseId").GetUInt32(), lease.LeaseId);
            Assert.Equal(OptionalInt(head, "argument"), lease.Argument);
            Assert.Equal(OptionalInt(head, "member"), lease.Member);
            Assert.Equal(head.GetProperty("returned").GetBoolean(), lease.Returned);
            Assert.Equal(Dtype(head), lease.Head.ElementType);

            // A ragged head is the head of its values tensor, with the offsets.
            var expectedHead = HeadOf(head);
            Assert.Equal(expectedHead.ShapeArray, lease.Head.ShapeArray);
            Assert.Equal(expectedHead.ToString(), lease.Head.ToString());
            Assert.Equal(
                expectedHead.Ragged?.Offsets.Select(l => string.Join(",", l)),
                lease.Head.Ragged?.Offsets.Select(l => string.Join(",", l)));
        }
    }

    static int? OptionalInt(JsonElement entry, string property)
        => entry.GetProperty(property).ValueKind == JsonValueKind.Null ? null : entry.GetProperty(property).GetInt32();

    static uint[] Ids(JsonElement entry, string property = "leases")
        => entry.GetProperty(property).EnumerateArray().Select(x => x.GetUInt32()).ToArray();

    static object?[] CallTarget(JsonElement entry)
    {
        var target = entry.GetProperty("target");

        return entry.GetProperty("request").GetString() switch
        {
            "InvokeFunction" => new object?[] { target.GetProperty("resourceId").GetUInt32(), (ushort)target.GetProperty("index").GetInt32() },
            "StaticCall" => new object?[] { ulong.Parse(target.GetProperty("typeId").GetString()!), (ushort)target.GetProperty("index").GetInt32() },
            _ => new object?[] { target.GetProperty("procedure").GetString() },
        };
    }

    [Fact]
    public void LeaseSections_CoverEveryRequiredCase()
    {
        foreach (var section in new[] { "leasedCalls", "leasedReplies", "leaseReads", "leaseChoices", "leaseRejects", "leaseScripts" })
        {
            var names = Fixture.GetProperty(section).EnumerateArray().Select(x => x.GetProperty("name").GetString()).ToList();
            Assert.Equal(names.Count, names.Distinct().Count());
        }

        JsonElement[] Section(string section) => Fixture.GetProperty(section).EnumerateArray().ToArray();
        static bool HasMember(JsonElement value, string member) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(member, out _);
        static JsonElement[] HeadsOf(JsonElement entry) => entry.GetProperty("heads").EnumerateArray().ToArray();

        // docs/tensor-arguments.md, "Conformance": every case it lists.
        var calls = Section("leasedCalls");
        Assert.Contains(calls, x => x.GetProperty("form").GetString() == "list" && HeadsOf(x).Length == 1);
        Assert.Contains(calls, x => x.GetProperty("form").GetString() == "map"
            && HeadsOf(x).Any(h => h.GetProperty("argument").ValueKind == JsonValueKind.Number && h.GetProperty("argument").GetInt32() == 1));
        Assert.Contains(calls, x => HeadsOf(x).Length == 2 && x.GetProperty("arguments").GetArrayLength() == 3);
        Assert.Contains(calls, x => x.GetProperty("records").GetArrayLength() > 0
            && HeadsOf(x).Any(h => h.GetProperty("member").ValueKind != JsonValueKind.Null));
        Assert.Contains(calls, x => x.GetProperty("arguments").EnumerateArray().Any(a => HasMember(a.GetProperty("value"), "tuple"))
            && HeadsOf(x).Any(h => h.GetProperty("member").ValueKind == JsonValueKind.Number && h.GetProperty("member").GetInt32() == 0));
        Assert.Contains(calls, x => x.GetProperty("request").GetString() == "StaticCall");
        Assert.Contains(calls, x => x.GetProperty("request").GetString() == "ProcedureCall");
        Assert.Contains(calls, x => HeadsOf(x).Any(h => h.GetProperty("returned").GetBoolean()));
        Assert.Contains(calls, x => Ids(x).Length == 2 && Ids(x)[0] == Ids(x)[1]);
        Assert.Contains(calls, x => Ids(x).Length == 0 && x.GetProperty("arguments").GetArrayLength() > 0);
        Assert.Contains(calls, x => !x.GetProperty("opened").GetBoolean());

        // Runs of three or more arguments of one type, in both forms, the run broken by a head.
        foreach (var run in new[] { "continuations-three-int32-lists", "continuations-three-tensors-then-a-head",
                     "continuations-head-between-two-pairs" })
        {
            Assert.Equal("list", Entry("leasedCalls", run).GetProperty("form").GetString());
            Assert.Equal("map", Entry("leasedCalls", run + "-map").GetProperty("form").GetString());
        }

        var replies = Section("leasedReplies");
        Assert.Contains(replies, x => HasMember(x.GetProperty("value"), "record") && HeadsOf(x).Length == 2);
        Assert.Contains(replies, x => HasMember(x.GetProperty("value"), "tuple"));
        // A tuple's equal elements are each written in full: no library chains tuple elements.
        Assert.Equal(4, Entry("leasedReplies", "tuple-three-equal-inline-tensors-and-a-head")
            .GetProperty("value").GetProperty("tuple").GetProperty("elements").GetArrayLength());

        var reads = Section("leaseReads");
        var ended = reads.Where(x => x.GetProperty("kind").GetString() == "ended").ToArray();
        Assert.Contains(ended, x => x.GetProperty("from").GetString() == "owner" && x.GetProperty("code").ValueKind != JsonValueKind.Null);
        Assert.Contains(ended, x => x.GetProperty("from").GetString() == "holder" && x.GetProperty("code").ValueKind == JsonValueKind.Null);
        Assert.True(reads.Count(x => x.GetProperty("kind").GetString() == "read") >= 5);

        var choices = Section("leaseChoices");
        Assert.Contains(choices, x => x.GetProperty("leased").EnumerateArray().Count(l => l.GetBoolean()) > 1);
        Assert.Contains(choices, x => x.GetProperty("limits").GetProperty("inlineTensorLimit").GetInt64() > 0);

        // headRejects/as-an-argument moved to leaseRejects, its bytes ending in the Null of Leases.
        Assert.DoesNotContain(Section("headRejects"), x => x.GetProperty("name").GetString() == "as-an-argument");
        var moved = Entry("leaseRejects", "head-with-leases-null");
        Assert.Equal("6005000000" + "4a14" + "0807" + "0800" + "4a0d" + "880b490a020200000003000000" + "00",
            moved.GetProperty("packet").GetString());
        Assert.Equal(LeaseErrors.LeasesNull(1), moved.GetProperty("error").GetString());

        var rejects = Section("leaseRejects");
        foreach (var message in new[] { "InvokeFunction", "Completed", "Chunk", "EventOccurred", "Leased" })
            Assert.Contains(rejects, x => x.GetProperty("message").GetString() == message);
        Assert.Contains(rejects, x => x.GetProperty("message").GetString() == "Leased"
            && x.GetProperty("answers").ValueKind == JsonValueKind.String && x.GetProperty("answers").GetString() == "GetPropertyRegion");
        Assert.Contains(rejects, x => x.GetProperty("answers").ValueKind == JsonValueKind.String
            && x.GetProperty("answers").GetString() == "GetLeaseRegion");

        var outcomes = Section("leaseScripts").Select(x => x.GetProperty("expect")).ToArray();
        foreach (var code in new[] { ExceptionCode.LeaseNotFound, ExceptionCode.TransferFailed, ExceptionCode.ParserLimitExceeded })
            Assert.Contains(outcomes, o => o.GetProperty("kind").GetString() == "error" && o.GetProperty("code").GetInt32() == (int)code);
        foreach (var kind in new[] { "reply", "ownTensor", "ignored" })
            Assert.Contains(outcomes, o => o.GetProperty("kind").GetString() == kind);
        Assert.True(outcomes.Length >= 10);

        // chunkPlans: entries whose encrypted record limit is below the packet limit.
        Assert.Contains(Section("chunkPlans"), x => x.GetProperty("limits").ValueKind == JsonValueKind.Object
            && x.GetProperty("limits").GetProperty("encrypted").GetBoolean()
            && x.GetProperty("limits").GetProperty("localEncryptedRecord").GetUInt32() is var record && record > 0
            && record < x.GetProperty("limits").GetProperty("localPacket").GetUInt32());

        // The examples of the document.
        Assert.Matches("00$", Entry("leasedCalls", "inline-argument").GetProperty("packet").GetString()!);
        Assert.Equal("6709000000" + "4a0f" + "0801" + "880448080000" + "c805850001" + "0004",
            Entry("leaseReads", "doc-first-chunk").GetProperty("request").GetString());
        Assert.Equal("6005000000" + "4a18" + "0807" + "0800" + "4a0d" + "880b490a02" + "0008000000040000" + "8803480802",
            Entry("leasedCalls", "doc-example").GetProperty("packet").GetString());
        Assert.Equal("a305000000" + "4a12" + "880b490a02" + "0010000000040000" + "8803480801",
            Entry("leasedReplies", "doc-example").GetProperty("packet").GetString());
        Assert.Equal("6709000000" + "4a0c" + "0801" + "880448080000" + "c8020203",
            Entry("leaseReads", "doc-float32-whole").GetProperty("request").GetString());
        Assert.Equal("2c4a06880348080100", Entry("leaseReads", "doc-released-by-the-holder").GetProperty("packet").GetString());
        Assert.Equal("2c4a0788034808010825", Entry("leaseReads", "doc-ended-by-the-owner").GetProperty("packet").GetString());

        // The reply of a lease read is that of a property read at age 0.
        Assert.Equal(Entry("regionReads", "float32-whole").GetProperty("reply").GetString(),
            Entry("leaseReads", "doc-float32-whole").GetProperty("reply").GetString()![10..]);
    }

    [Fact]
    public void LeaseRecords_AreTheTypeDefsTheVectorsName()
    {
        var records = Fixture.GetProperty("leasedCalls").EnumerateArray()
            .Concat(Fixture.GetProperty("leasedReplies").EnumerateArray())
            .SelectMany(x => x.GetProperty("records").EnumerateArray())
            .ToList();

        Assert.NotEmpty(records);

        foreach (var record in records)
        {
            var typeDefId = TypeDefIdOf(record);
            // The records the vectors name are the fixture's own; a well-known one is never among them.
            Assert.False(WellKnownTypeDefs.IsWellKnown(typeDefId));
            Assert.Equal(record.GetProperty("name").GetString(), LeaseRecords[typeDefId].Name);

            var typeDef = LeaseTypeDef(typeDefId);
            Assert.Equal(typeDefId, typeDef.Id);
            var fields = record.GetProperty("fields").EnumerateArray().ToArray();
            Assert.Equal(fields.Length, typeDef.Properties.Length);

            for (var i = 0; i < fields.Length; i++)
            {
                Assert.EndsWith(fields[i].GetProperty("name").GetString()!, typeDef.Properties[i].Name, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(fields[i].GetProperty("type").GetString(), Hex(typeDef.Properties[i].ValueType.Compose(null!)));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Names), "leasedCalls")]
    public async Task LeasedCall(string name)
    {
        var entry = Entry("leasedCalls", name);
        var request = Enum.Parse<EpPacketRequest>(entry.GetProperty("request").GetString()!);
        var callbackId = entry.GetProperty("callbackId").GetUInt32();
        var senderParity = SenderParity(entry);
        var form = entry.GetProperty("form").GetString();

        object arguments;
        if (form == "list")
        {
            arguments = entry.GetProperty("arguments").EnumerateArray()
                .Select(x => LeaseArgument(x.GetProperty("value"))).ToArray();
        }
        else
        {
            var map = new Map<byte, object>();
            foreach (var argument in entry.GetProperty("arguments").EnumerateArray())
                map.Add((byte)argument.GetProperty("index").GetInt32(), LeaseArgument(argument.GetProperty("value")));
            arguments = map;
        }

        // The sender.
        var composed = Leases.ComposeCallRequest(CallTarget(entry), arguments, ComposeOptions(senderParity));
        Assert.Equal(entry.GetProperty("packet").GetString(),
            Hex(Packet((byte)(0x60 | (byte)request), callbackId, composed.Value)));
        Assert.Equal(Ids(entry), composed.Leases);

        // The receiver.
        var data = Bytes(entry, "packet");
        var packet = ExpectPacket(data, EpPacketMethod.Request);
        Assert.Equal(request, packet.Request);
        Assert.Equal(callbackId, packet.CallbackId);

        var read = await Read(Leases.ReadCallRequest(data, 5, (uint)data.Length, Leases.CallTargetCount(request),
            ReadOptions(senderParity)));

        var target = CallTarget(entry);
        Assert.Equal(target.Length, read.Target.Length);
        for (var i = 0; i < target.Length; i++)
            Assert.Equal(target[i] is string ? target[i] : Convert.ToUInt64(target[i]),
                read.Target[i] is string ? read.Target[i] : Convert.ToUInt64(read.Target[i]));

        Assert.Equal(form == "list" ? CallArgumentsForm.List : CallArgumentsForm.Map, read.Form);

        var expected = entry.GetProperty("arguments").EnumerateArray().ToArray();
        var actual = read.Arguments is object[] list
            ? list.Select((value, index) => (Index: index, Value: (object?)value)).ToArray()
            : ((Map<byte, object>)read.Arguments).Select(x => (Index: (int)x.Key, Value: (object?)x.Value)).ToArray();

        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].GetProperty("index").GetInt32(), actual[i].Index);
            AssertLeaseValue(expected[i].GetProperty("value"), actual[i].Value);
        }

        AssertHeads(entry.GetProperty("heads"), read.Leases);
    }

    [Fact]
    public void CallDeadlines_AreTheCasesOfTheDocument()
    {
        // docs/call-deadline.md, "Conformance".
        var entries = Fixture.GetProperty("callDeadlines").EnumerateArray().ToArray();
        Assert.Equal(20, entries.Length);

        foreach (var request in new[] { "InvokeFunction", "StaticCall", "ProcedureCall" })
            foreach (var deadline in new[] { 0, 250, 70_000, int.MaxValue })
                Assert.Contains(entries, x => x.GetProperty("request").GetString() == request
                    && x.GetProperty("composed").GetBoolean() && x.GetProperty("deadline").GetInt32() == deadline);

        Assert.Equal(5, entries.Count(x => x.GetProperty("error").ValueKind != JsonValueKind.Null));
        Assert.Equal(50, (int)ExceptionCode.DeadlineExceeded);
        Assert.Equal("The deadline of 250 ms passed.", LeaseErrors.DeadlineExceeded(250));
    }

    [Theory]
    [MemberData(nameof(Names), "callDeadlines")]
    public async Task CallDeadline(string name)
    {
        var entry = Entry("callDeadlines", name);
        var request = Enum.Parse<EpPacketRequest>(entry.GetProperty("request").GetString()!);
        var callbackId = entry.GetProperty("callbackId").GetUInt32();
        var deadline = entry.GetProperty("deadline").ValueKind == JsonValueKind.Null
            ? (int?)null
            : entry.GetProperty("deadline").GetInt32();
        var arguments = entry.GetProperty("arguments").EnumerateArray()
            .Select(x => LeaseArgument(x.GetProperty("value"))).ToArray();
        var data = Bytes(entry, "packet");
        var packet = ExpectPacket(data, EpPacketMethod.Request);
        Assert.Equal(request, packet.Request);
        Assert.Equal(callbackId, packet.CallbackId);

        if (entry.GetProperty("composed").GetBoolean())
        {
            var options = ComposeOptions(LeaseParity.Even);
            options.Deadline = deadline;
            var composed = Leases.ComposeCallRequest(CallTarget(entry), arguments, options);
            Assert.Equal(entry.GetProperty("packet").GetString(),
                Hex(Packet((byte)(0x60 | (byte)request), callbackId, composed.Value)));
            Assert.Equal(Ids(entry), composed.Leases);

            // Without one, the request has the bytes it always had, less the item.
            var without = Leases.ComposeCallRequest(CallTarget(entry), arguments, ComposeOptions(LeaseParity.Even)).Value;
            Assert.Null((await Read(Leases.ReadCallRequest(without, 0, (uint)without.Length,
                Leases.CallTargetCount(request), ReadOptions(LeaseParity.Even)))).Deadline);
        }

        var reading = () => Read(Leases.ReadCallRequest(data, 5, (uint)data.Length, Leases.CallTargetCount(request),
            ReadOptions(LeaseParity.Even)));

        if (entry.GetProperty("error").ValueKind != JsonValueKind.Null)
        {
            var failure = await FailureOf(async () => await reading());
            Assert.IsType<CallValueException>(failure);
            Assert.Equal(entry.GetProperty("error").GetString(), failure.Message);

            // The target is read all the same, and the deadline does not start.
            var target = await Leases.ReadCallTarget(data, 5, (uint)data.Length, Leases.CallTargetCount(request),
                ReadOptions(LeaseParity.Even));
            Assert.Null(target.Deadline);
            return;
        }

        var read = await reading();
        Assert.Equal(deadline, read.Deadline);
        var list = (object[])read.Arguments;
        Assert.Equal(arguments.Length, list.Length);
        for (var i = 0; i < list.Length; i++)
            AssertLeaseValue(entry.GetProperty("arguments")[i].GetProperty("value"), list[i]);
        Assert.Equal(Ids(entry), read.Leases.Select(lease => lease.LeaseId).ToArray());

        // The first half of the reading knows it: the clock starts before the target is looked up.
        Assert.Equal(deadline, (await Leases.ReadCallTarget(data, 5, (uint)data.Length,
            Leases.CallTargetCount(request), ReadOptions(LeaseParity.Even))).Deadline);
    }

    [Theory]
    [InlineData("08fa", 250)]
    [InlineData("09fa", null)] // Int8, -6
    [InlineData("0905", 5)]
    [InlineData("11fa00", 250)]
    [InlineData("19ffffff7f", int.MaxValue)]
    [InlineData("19ffffffff", null)]
    [InlineData("20ffffff7f00000000", int.MaxValue)]
    [InlineData("200000000001000000", null)]
    [InlineData("21ffffffffffffffff", null)]
    [InlineData("28fa000000000000000000000000000000", 250)]
    [InlineData("28fa000000000000000000000000000001", null)]
    [InlineData("29fa0000000000000000000000000000ff", null)]
    [InlineData("22000000000000f03f", null)] // Float64, 1
    public async Task ADeadlineIsReadAtAnyWidth(string item, int? expected)
    {
        var content = Convert.FromHexString("0807" + "0800" + "4a03490178" + "00" + item);
        var value = new byte[] { 0x4a, (byte)content.Length }.Concat(content).ToArray();
        var reading = () => Read(Leases.ReadCallRequest(value, 0, (uint)value.Length, 2, ReadOptions(LeaseParity.Even)));

        if (expected == null)
            Assert.Equal(LeaseErrors.Deadline, (await FailureOf(async () => await reading())).Message);
        else
            Assert.Equal(expected, (await reading()).Deadline);
    }

    [Theory]
    [InlineData("88024808", "boolean", LeaseErrors.LeasesEmpty)]   // an empty Leases, then a bad deadline
    [InlineData("02", "boolean", LeaseErrors.LeasesType)]
    [InlineData("8803480802", "zero", "Leases names 1 id for 0 heads.")]
    public async Task WhatIsWrongWithACallRequest_IsToldInTheOrderOfLeasesDeadlineArguments(string leases, string last, string error)
    {
        var content = Convert.FromHexString("0807" + "0800" + "4a03490178" + leases + (last == "zero" ? "0800" : "02"));
        var value = new byte[] { 0x4a, (byte)content.Length }.Concat(content).ToArray();
        var failure = await FailureOf(async () => await Read(
            Leases.ReadCallRequest(value, 0, (uint)value.Length, 2, ReadOptions(LeaseParity.Even))));
        Assert.Equal(error, failure.Message);

        // Arguments that are no list, and a deadline that is none: the deadline is told.
        content = Convert.FromHexString("0807" + "0800" + "0801" + "00" + "02");
        value = new byte[] { 0x4a, (byte)content.Length }.Concat(content).ToArray();
        failure = await FailureOf(async () => await Read(
            Leases.ReadCallRequest(value, 0, (uint)value.Length, 2, ReadOptions(LeaseParity.Even))));
        Assert.Equal(LeaseErrors.Deadline, failure.Message);
    }

    [Theory]
    [MemberData(nameof(Names), "leasedReplies")]
    public async Task LeasedReply(string name)
    {
        var entry = Entry("leasedReplies", name);
        var callbackId = entry.GetProperty("callbackId").GetUInt32();
        var senderParity = SenderParity(entry);

        var composed = Leases.ComposeLeasedReply(LeaseArgument(entry.GetProperty("value")), ComposeOptions(senderParity));
        Assert.Equal(entry.GetProperty("packet").GetString(),
            Hex(Packet((byte)(0x80 | 0x20 | (byte)EpPacketReply.Leased), callbackId, composed.Value)));
        Assert.Equal(Ids(entry), composed.Leases);

        var data = Bytes(entry, "packet");
        var packet = ExpectPacket(data, EpPacketMethod.Reply);
        Assert.Equal(EpPacketReply.Leased, packet.Reply);
        Assert.Equal(callbackId, packet.CallbackId);

        var read = await Read(Leases.ReadLeasedReply(data, 5, (uint)data.Length, ReadOptions(senderParity)));
        AssertLeaseValue(entry.GetProperty("value"), read.Value);
        AssertHeads(entry.GetProperty("heads"), read.Leases);
    }

    [Theory]
    [MemberData(nameof(Names), "leaseReads")]
    public void LeaseRead(string name)
    {
        var entry = Entry("leaseReads", name);

        if (entry.GetProperty("kind").GetString() == "ended")
        {
            var code = entry.GetProperty("code").ValueKind == JsonValueKind.Null
                ? (ushort?)null
                : (ushort)entry.GetProperty("code").GetInt32();

            var packet = Packet((byte)(0x20 | (byte)EpPacketNotification.LeaseEnded), null,
                Leases.ComposeLeaseEnded(Ids(entry), code));
            Assert.Equal(entry.GetProperty("packet").GetString(), Hex(packet));

            var data = Bytes(entry, "packet");
            Assert.Equal(EpPacketNotification.LeaseEnded, ExpectPacket(data, EpPacketMethod.Notification).Notification);

            var ended = Leases.ReadLeaseEnded(data, 1, (uint)data.Length, LeaseWarehouse);
            Assert.Equal(Ids(entry), ended.Leases);
            Assert.Equal(code, ended.Code);
            return;
        }

        var leaseId = entry.GetProperty("leaseId").GetUInt32();
        var callbackId = entry.GetProperty("callbackId").GetUInt32();
        var offset = Numbers(entry, "offset");
        var size = Numbers(entry, "size");

        var request = Packet((byte)(0x60 | (byte)EpPacketRequest.GetLeaseRegion), callbackId,
            Leases.ComposeLeaseRegionRequest(leaseId, offset, size));
        Assert.Equal(entry.GetProperty("request").GetString(), Hex(request));

        var asked = Bytes(entry, "request");
        var packetRead = ExpectPacket(asked, EpPacketMethod.Request);
        Assert.Equal(EpPacketRequest.GetLeaseRegion, packetRead.Request);
        Assert.Equal(callbackId, packetRead.CallbackId);

        var read = Leases.ReadLeaseRegionRequest(asked, 5, LeaseWarehouse);
        Assert.Equal(leaseId, read.LeaseId);
        Assert.Equal(offset, read.Offset);
        Assert.Equal(size, read.Size);

        if (entry.GetProperty("reply").ValueKind == JsonValueKind.Null)
            return;

        // A lease of a ragged value serves its values tensor, with age 0.
        var region = HasRaggedShape(entry)
            ? RaggedOf(Dtype(entry), Numbers(entry, "shape"), OffsetsOf(entry.GetProperty("offsets")), Bytes(entry, "whole"))
                .CopyRegion(offset, size)
            : Tensor.FromBytes(Dtype(entry), Numbers(entry, "shape"), Bytes(entry, "whole")).CopyRegion(offset, size);
        var reply = Packet((byte)(0x80 | 0x20 | (byte)EpPacketReply.Completed), callbackId,
            Leases.ComposeRegionReply(0, region));
        Assert.Equal(entry.GetProperty("reply").GetString(), Hex(reply));

        var answer = Bytes(entry, "reply");
        var (_, value) = Codec.ParseSync(answer, 5, LeaseWarehouse);
        var (age, tensor) = Leases.ReadRegionReply(value);
        Assert.Equal(0UL, age);
        Assert.Equal(Dtype(entry), tensor.ElementType);
        Assert.Equal(size, tensor.Shape.ToArray());
        Assert.Equal(entry.GetProperty("region").GetString(), Hex(ElementsOf(tensor)));
    }

    [Theory]
    [MemberData(nameof(Names), "leaseChoices")]
    public void LeaseChoice(string name)
    {
        var entry = Entry("leaseChoices", name);
        var limits = entry.GetProperty("limits");

        var byteLengths = entry.GetProperty("byteLengths").EnumerateArray().Select(x => x.GetInt64()).ToArray();
        var choiceLimits = new LeaseChoiceLimits
        {
            MaximumAllocationSize = limits.GetProperty("maximumAllocationSize").GetUInt64(),
            MaximumPacketSize = limits.GetProperty("maximumPacketSize").GetUInt64(),
            InlineTensorLimit = limits.GetProperty("inlineTensorLimit").GetInt64(),
            AlreadyInline = limits.GetProperty("alreadyInline").GetInt64(),
        };

        // A ragged item has its offset bytes (docs/tensor-ragged.md, "Leases"); rule 6 may refuse.
        var offsetBytes = entry.TryGetProperty("offsetBytes", out var offsets)
            ? offsets.EnumerateArray().Select(x => x.GetInt64()).ToArray()
            : null;
        var refused = entry.TryGetProperty("refused", out var refusedValue) && refusedValue.GetBoolean();

        var plan = Leases.PlanLeases(byteLengths, offsetBytes, choiceLimits);
        Assert.Equal(entry.GetProperty("leased").EnumerateArray().Select(x => x.GetBoolean()), plan.Leased);
        Assert.Equal(refused, plan.Refused);

        if (offsetBytes == null)
            Assert.Equal(plan.Leased, Leases.ChooseLeases(byteLengths, choiceLimits));
    }

    // Where the vector leaves the text to each library, this one's own refusal is pinned, so a
    // parse that breaks for another reason is not taken for the refusal: a head is a descriptor
    // with no content, which no reader outside positions 5 to 8 accepts.
    static readonly System.Text.RegularExpressions.Regex HeadWithoutContent =
        new(@"requires \d+ content bytes; none follow the descriptor\.");

    [Theory]
    [MemberData(nameof(Names), "leaseRejects")]
    public async Task LeaseReject(string name)
    {
        var entry = Entry("leaseRejects", name);
        var data = Bytes(entry, "packet");
        var message = entry.GetProperty("message").GetString()!;
        var senderParity = SenderParity(entry);
        var error = entry.GetProperty("error").ValueKind == JsonValueKind.Null ? null : entry.GetProperty("error").GetString();
        EpPacketRequest? answers = entry.GetProperty("answers").ValueKind == JsonValueKind.Null
            ? null
            : Enum.Parse<EpPacketRequest>(entry.GetProperty("answers").GetString()!);

        if (message == "Leased" && error == null && answers != null && !Leases.IsLeasedAnswerable(answers.Value))
        {
            // The value reads; what is refused is the reply itself, which answers no call.
            Assert.NotNull(await Read(Leases.ReadLeasedReply(data, 5, (uint)data.Length, ReadOptions(senderParity))));
            return;
        }

        Exception failure;
        if (Enum.TryParse<EpPacketRequest>(message, out var request))
            failure = await FailureOf(async () => await Read(Leases.ReadCallRequest(
                data, 5, (uint)data.Length, Leases.CallTargetCount(request), ReadOptions(senderParity))));
        else if (message == "Leased")
            failure = await FailureOf(async () => await Read(Leases.ReadLeasedReply(
                data, 5, (uint)data.Length, ReadOptions(senderParity))));
        else
            failure = await FailureOf(() =>
            {
                Codec.ParseSync(data, message == "EventOccurred" ? 1u : 5u, LeaseWarehouse);
                return Task.CompletedTask;
            });

        Assert.IsNotType<ParserLimitException>(failure);

        if (error != null)
            Assert.Equal(error, failure.Message);
        else
            Assert.Matches(HeadWithoutContent, failure.Message);
    }

    // The packets of each script are read as the messages they are; the outcome is the
    // connection's.
    [Theory]
    [MemberData(nameof(Names), "leaseScripts")]
    public async Task LeaseScript(string name)
    {
        var entry = Entry("leaseScripts", name);
        var opened = entry.GetProperty("opened").GetBoolean();
        byte[] last = Array.Empty<byte>();

        foreach (var step in entry.GetProperty("steps").EnumerateArray())
        {
            var data = Bytes(step, "packet");
            var packet = new EpPacket(LeaseWarehouse);
            Assert.Equal(data.Length, packet.Parse(data, 0, (uint)data.Length));

            // The side that sent it: this one or its peer.
            var senderParity = Leases.ParityOfSide(step.GetProperty("from").GetString() == "self" ? opened : !opened);

            if (packet.Method == EpPacketMethod.Request && packet.Request == EpPacketRequest.GetLeaseRegion)
                Leases.ReadLeaseRegionRequest(data, 5, LeaseWarehouse);
            else if (packet.Method == EpPacketMethod.Notification)
                Leases.ReadLeaseEnded(data, 1, (uint)data.Length, LeaseWarehouse);
            else if (packet.Method == EpPacketMethod.Request)
                await Read(Leases.ReadCallRequest(data, 5, (uint)data.Length, Leases.CallTargetCount(packet.Request),
                    ReadOptions(senderParity)));
            else if (packet.Method == EpPacketMethod.Reply && packet.Reply == EpPacketReply.Leased)
                await Read(Leases.ReadLeasedReply(data, 5, (uint)data.Length, ReadOptions(senderParity)));

            last = data;
        }

        var outcome = entry.GetProperty("expect");
        var kind = outcome.GetProperty("kind").GetString();

        if (kind == "error" && outcome.GetProperty("code").GetInt32() == (int)ExceptionCode.LeaseNotFound)
        {
            var read = Leases.ReadLeaseRegionRequest(last, 5, LeaseWarehouse);
            Assert.Equal(outcome.GetProperty("message").GetString(), LeaseErrors.LeaseNotFound(read.LeaseId));
        }
        else if (kind == "error" && name == "region-outside-the-shape")
        {
            var lease = entry.GetProperty("leases")[0];
            var read = Leases.ReadLeaseRegionRequest(last, 5, LeaseWarehouse);
            Assert.Equal(outcome.GetProperty("message").GetString(),
                LeaseErrors.LeaseRegion(read.LeaseId, HeadOf(lease), read.Offset, read.Size));
        }
        else if (kind == "reply")
        {
            var reply = Bytes(outcome, "packet");
            var packet = ExpectPacket(reply, EpPacketMethod.Reply);
            Assert.Equal(EpPacketReply.Completed, packet.Reply);
        }
    }

    // ---- runs of one type in a call value -----------------------------------------------------

    // The composers write the second and later values of a run of one type as continuations of
    // the first; the reader resolves each before the next one takes its type. The fixture's
    // continuations-* calls pin the bytes of such runs; these cover the other kinds of value.
    public static IEnumerable<object[]> Runs()
    {
        yield return new object[] { "lists" };
        yield return new object[] { "arrays" };
        yield return new object[] { "tensors" };
        yield return new object[] { "records" };
        yield return new object[] { "tuples" };
    }

    static object[] RunOf(string kind) => kind switch
    {
        "lists" => new object[] { new List<int> { 1, 2 }, new List<int> { 3 }, new List<int> { 4, 5 }, new List<int> { 6 } },
        "arrays" => new object[] { new[] { 1, 2 }, new[] { 3 }, new[] { 4, 5 } },
        "tensors" => Enumerable.Range(0, 4)
            .Select(i => (object)new Tensor<float>(Enumerable.Range(i * 6, 6).Select(x => (float)x).ToArray(), new[] { 2, 3 }))
            .ToArray(),
        "records" => new object[]
        {
            new LeasedOuter { Inner = "a", Step = "1" },
            new LeasedOuter { Inner = "b", Step = "2" },
            new LeasedOuter { Inner = "c", Step = "3" },
        },
        "tuples" => new object[] { ("a", 1), ("b", 2), ("c", 3) },
        _ => throw new ArgumentException(kind),
    };

    static string Shown(object? value) => value switch
    {
        null => "null",
        string text => text,
        Tensor tensor => string.Join(",", ((Tensor<float>)tensor).ToArray()),
        LeasedOuter outer => $"{outer.Inner}/{outer.Step}",
        Esiur.Data.Record record => $"{record["inner"]}/{record["step"]}",
        System.Collections.IEnumerable items => "[" + string.Join(",", items.Cast<object>().Select(Shown)) + "]",
        System.Runtime.CompilerServices.ITuple tuple
            => "(" + string.Join(",", Enumerable.Range(0, tuple.Length).Select(i => Shown(tuple[i]))) + ")",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    [Theory]
    [MemberData(nameof(Runs))]
    public async Task ARunOfThreeOrMoreArgumentsOfOneType_IsRead_InTheListAndTheMapForm(string kind)
    {
        var run = RunOf(kind);
        var expected = run.Select(Shown).ToArray();

        var list = Leases.ComposeCallRequest(new object[] { 7u, (ushort)0 }, run, ComposeOptions(LeaseParity.Even)).Value;
        var read = await Read(Leases.ReadCallRequest(list, 0, (uint)list.Length, 2, ReadOptions(LeaseParity.Even)));
        Assert.Equal(CallArgumentsForm.List, read.Form);
        Assert.Equal(expected, ((object[])read.Arguments).Select(Shown).ToArray());

        var indexed = new Map<byte, object>();
        for (var i = 0; i < run.Length; i++)
            indexed.Add((byte)i, run[i]);

        var map = Leases.ComposeCallRequest(new object[] { 7u, (ushort)0 }, indexed, ComposeOptions(LeaseParity.Even)).Value;
        read = await Read(Leases.ReadCallRequest(map, 0, (uint)map.Length, 2, ReadOptions(LeaseParity.Even)));
        Assert.Equal(CallArgumentsForm.Map, read.Form);
        Assert.Equal(expected, ((Map<byte, object>)read.Arguments).Values.Select(Shown).ToArray());
    }

    [Fact]
    public async Task ARunOfOneTypeAfterAHead_AndAroundOne_IsRead()
    {
        var head = new LeaseRef(2, new TensorHead(TruIdentifier.Float32, 2048, 1024));
        var arguments = new object[] { new List<int> { 1 }, new List<int> { 2 }, new List<int> { 3 }, head,
            new List<int> { 4 }, new List<int> { 5 }, new List<int> { 6 } };

        var composed = Leases.ComposeCallRequest(new object[] { 7u, (ushort)0 }, arguments, ComposeOptions(LeaseParity.Even));
        Assert.Equal(new uint[] { 2 }, composed.Leases);

        var read = await Read(Leases.ReadCallRequest(composed.Value, 0, (uint)composed.Value.Length, 2,
            ReadOptions(LeaseParity.Even)));
        var values = (object[])read.Arguments;

        Assert.Equal(new[] { "[1]", "[2]", "[3]" }, values.Take(3).Select(Shown).ToArray());
        Assert.Equal(head.Head.ToString(), Assert.IsType<LeaseRef>(values[3]).Head.ToString());
        Assert.Equal(new[] { "[4]", "[5]", "[6]" }, values.Skip(4).Select(Shown).ToArray());
    }
}
