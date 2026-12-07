using System.Text.Json;
using Esiur.Data;
using Esiur.Resource;

namespace Esiur.Tests.Unit;

// docs/tensor-type.md, "Conformance". The vectors are produced by the TypeScript
// implementation (esiur-ts/tools/gen-tensor-fixture.mjs). Every entry is checked in both
// directions: this encoder must produce the same bytes, and this decoder must read them back
// to the same value.
public class TensorConformanceFixtureTests
{
    static readonly JsonElement Fixture = ReadFixture();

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

    static int[] Numbers(JsonElement entry, string property)
        => entry.GetProperty(property).EnumerateArray().Select(x => x.GetInt32()).ToArray();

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
        var tensor = Tensor.FromBytes(Dtype(entry), Numbers(entry, "shape"), Bytes(entry, "data"));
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

        var value = Assert.IsAssignableFrom<Tensor>(arguments[^1]);
        Assert.Equal(tensor.ElementType, value.ElementType);
        Assert.Equal(tensor.Shape, value.Shape);
        Assert.Equal(Hex(ElementsOf(tensor)), Hex(ElementsOf(value)));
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

        if (value.TryGetProperty("region", out var region))
            return new TensorRegion(Numbers(region, "offset"), PlainTensor(region));

        return value.GetProperty("text").GetString()!;
    }

    static void AssertJournalValue(JsonElement expected, object actual)
    {
        if (expected.TryGetProperty("tensor", out var tensor))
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
            var whole = step.GetProperty("whole").ValueKind == JsonValueKind.Null
                ? null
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
        var head = new TensorHead(Dtype(entry), Numbers(entry, "shape"));

        Assert.Equal(entry.GetProperty("byteLength").GetInt64(), head.ByteLength);
        Assert.Equal(entry.GetProperty("hex").GetString(), Hex(Codec.Compose(head, Warehouse.Default, null)));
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
        var whole = Tensor.FromBytes(element, Numbers(entry, "shape"), Bytes(entry, "whole"));
        var patch = Tensor.FromBytes(element, Numbers(entry, "size"), Bytes(entry, "patch"));

        whole.AssignRegion(new TensorRegion(Numbers(entry, "offset"), patch));

        Assert.Equal(entry.GetProperty("after").GetString(), Hex(ElementsOf(whole)));
        Assert.Equal(Revision(entry), Convert.ToUInt64(Parse(Bytes(entry, "reply"))));
    }
}
