using System.Text.Json;
using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;

namespace Esiur.Tests.Unit;

// docs/stream-items.md, "Conformance": the two messages of a stream that are lists.
public partial class TensorConformanceFixtureTests
{
    // A value as an application gives it: a record is one of its class, not a LeasedRecord.
    static object? StreamValue(JsonElement value)
    {
        if (value.TryGetProperty("list", out var list))
            return list.EnumerateArray().Select(StreamValue).ToArray();

        if (value.TryGetProperty("record", out var record))
        {
            var fields = record.GetProperty("fields").EnumerateArray().Select(StreamValue).ToArray();
            Assert.Equal(typeof(LeasedOuter), LeaseRecords[TypeDefIdOf(record)]);
            return new LeasedOuter { Inner = fields[0]!, Step = (string)fields[1]! };
        }

        return LeaseArgument(value);
    }

    static void AssertStreamValue(JsonElement expected, object? actual)
    {
        if (!expected.TryGetProperty("list", out var list))
        {
            AssertLeaseValue(expected, actual);
            return;
        }

        var items = Assert.IsType<object[]>(actual);
        Assert.Equal(list.GetArrayLength(), items.Length);
        for (var i = 0; i < items.Length; i++)
            AssertStreamValue(list[i], items[i]);
    }

    [Theory]
    [MemberData(nameof(Names), "streamItems")]
    public async Task StreamItem(string name)
    {
        var entry = Entry("streamItems", name);
        var callbackId = entry.GetProperty("callbackId").GetUInt32();

        if (entry.GetProperty("composed").GetBoolean())
        {
            // As SendReply composes it: the one argument is the value of the packet. Without a
            // connection, as the vectors, or the type of a record is one of this side's own.
            var argument = Assert.Single(StreamItems.ComposeItem(StreamValue(entry.GetProperty("value"))));
            Assert.Equal(entry.GetProperty("packet").GetString(), Hex(Codec.ComposePacket(
                (byte)(0xA0 | (byte)EpPacketReply.Chunk), callbackId, argument!, LeaseWarehouse, null!)));
        }

        var packet = ExpectPacket(Bytes(entry, "packet"), EpPacketMethod.Reply);
        Assert.Equal(EpPacketReply.Chunk, packet.Reply);
        Assert.Equal(callbackId, packet.CallbackId);

        var value = Codec.Parse(StreamItems.ReadItem(packet.Tdu), LeaseConnection(), null);
        AssertStreamValue(entry.GetProperty("value"), value is AsyncReply reply ? await reply : value);
    }

    [Theory]
    [MemberData(nameof(Names), "streamItemRejects")]
    public void StreamItemReject(string name)
    {
        var entry = Entry("streamItemRejects", name);
        var packet = ExpectPacket(Bytes(entry, "packet"), EpPacketMethod.Reply);
        Assert.Equal(EpPacketReply.Chunk, packet.Reply);

        var error = Assert.Throws<CallValueException>(() => StreamItems.ReadItem(packet.Tdu));
        Assert.Equal(entry.GetProperty("message").GetString(), error.Message);
    }

    [Theory]
    [MemberData(nameof(Names), "pulls")]
    public void Pull(string name)
    {
        var entry = Entry("pulls", name);
        var callbackId = entry.GetProperty("callbackId").GetUInt32();
        var execution = entry.GetProperty("execution").GetUInt32();

        if (entry.GetProperty("composed").GetBoolean())
            Assert.Equal(entry.GetProperty("packet").GetString(), Hex(Codec.ComposePacket(
                (byte)(0x60 | (byte)EpPacketRequest.PullStream), callbackId,
                Assert.Single(StreamItems.ComposePull(execution)), LeaseWarehouse, LeaseConnection())));

        var packet = ExpectPacket(Bytes(entry, "packet"), EpPacketMethod.Request);
        Assert.Equal(EpPacketRequest.PullStream, packet.Request);
        Assert.Equal(callbackId, packet.CallbackId);
        Assert.Equal(execution, StreamItems.ReadPull(packet.Tdu!.Value, LeaseWarehouse));
    }

    [Theory]
    [MemberData(nameof(Names), "pullRejects")]
    public void PullReject(string name)
    {
        var entry = Entry("pullRejects", name);
        var packet = ExpectPacket(Bytes(entry, "packet"), EpPacketMethod.Request);
        Assert.Equal(EpPacketRequest.PullStream, packet.Request);

        var error = Assert.Throws<CallValueException>(() => StreamItems.ReadPull(packet.Tdu!.Value, LeaseWarehouse));
        Assert.Equal(entry.GetProperty("message").GetString(), error.Message);
    }

    [Theory]
    [InlineData("4a0118")]             // an integer cut short
    [InlineData("4a09200000000001000000")] // UInt64, 2^32
    [InlineData("4a0102")]             // a boolean
    [InlineData("4a0100")]             // null
    [InlineData("88024805")]           // a typed list
    public void APullOfNoCallbackId_IsRefused(string value)
    {
        var bytes = Convert.FromHexString(value);
        Assert.Throws<CallValueException>(() => StreamItems.ReadPull(
            PlainTdu.Parse(bytes, 0, (uint)bytes.Length), LeaseWarehouse));
    }
}
