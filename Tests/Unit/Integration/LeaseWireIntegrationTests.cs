namespace Esiur.Tests.Unit.Integration;

using System.Reflection;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;

[Resource]
public partial class LeaseWireNode
{
    readonly AsyncReply<int> never = new();

    [Export]
    public int Add(int a, int b) => a + b;

    [Export]
    public int Twice(int value) => value * 2;

    [Export]
    public int Elements(Tensor<float> value) => value.Length;

    /// <summary>A call that is never answered, so that its request stays pending.</summary>
    [Export]
    public AsyncReply<int> Hang() => never;

    /// <summary>A push stream that never sends an item nor ends.</summary>
    [Export]
    [Stream(StreamMode.Push)]
    public AsyncReply<int> Forever() => new AsyncReply<int>();

    [Export]
    [AutoDelivery]
    public event ResourceEventHandler<string>? Said;
}

// docs/tensor-arguments.md over a live connection, as far as the call value goes: every call
// carries [target..., Arguments, Leases], and a head where none may be is a parse error that
// costs its message and nothing else.
[Collection("Integration")]
public class LeaseWireIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static async Task<(IntegrationCluster Cluster, EpResource Remote)> StartAsync()
    {
        var cluster = await IntegrationCluster
            .StartAsync(async warehouse => await warehouse.Put("sys/lease-wire", new LeaseWireNode()))
            .WaitAsync(Timeout);

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/lease-wire")).WaitAsync(Timeout);
        return (cluster, remote);
    }

    static async Task<object?> Await(Func<AsyncReply> request)
        => await Task.Run(async () => await request()).WaitAsync(Timeout);

    static async Task<AsyncException> ErrorOf(Func<AsyncReply> request)
    {
        try
        {
            await Await(request);
        }
        catch (AsyncException ex)
        {
            return ex;
        }

        throw new Xunit.Sdk.XunitException("The request did not fail.");
    }

    static ushort Index(EpResource remote, string function)
        => remote.Instance.Definition.GetFunctionDefByName(function).Index;

    static uint LastCallback(EpConnection connection)
        => (uint)(int)typeof(EpConnection)
            .GetField("_callbackCounter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection)!;

    static byte[] ReplyPacket(EpPacketReply reply, uint callback, byte[] value)
        => new[] { (byte)(0x80 | 0x20 | (byte)reply), (byte)callback, (byte)(callback >> 8), (byte)(callback >> 16), (byte)(callback >> 24) }
            .Concat(value).ToArray();

    // A head: Tensor<Float32>[2,3] with no content.
    static readonly byte[] Head = Convert.FromHexString("880b490a020200000003000000");

    [Fact]
    public async Task ACall_IsAnsweredInBothFormsOfItsArguments()
    {
        var (cluster, remote) = await StartAsync();
        await using var __ = cluster;

        Assert.Equal(5, Convert.ToInt32(await Await(() => remote._Invoke(Index(remote, "Add"), new object[] { 2, 3 }))));
        Assert.Equal(7, Convert.ToInt32(await Await(() => remote._Invoke(Index(remote, "Add"),
            new Map<byte, object> { [0] = 3, [1] = 4 }))));

        // A value that is neither is the first argument, as the client has always sent it.
        Assert.Equal(8, Convert.ToInt32(await Await(() =>
            cluster.Connection.SendInvoke(remote.ResourceInstanceId, Index(remote, "Twice"), 4))));

        // A tensor inline, beside Leases Null.
        Assert.Equal(6, Convert.ToInt32(await Await(() => remote._Invoke(Index(remote, "Elements"),
            new object[] { new Tensor<float>(2, 3) }))));
    }

    [Fact]
    public async Task ArgumentsThatAreNeitherAListNorAnIndexedMap_AreAParseError()
    {
        var (cluster, remote) = await StartAsync();
        await using var __ = cluster;

        // [ResourceId, Index, 4, Null]: the value a client sent before Arguments had a form.
        var error = await ErrorOf(() => cluster.Connection.SendRequest(
            EpPacketRequest.InvokeFunction, remote.ResourceInstanceId, Index(remote, "Twice"), 4, null!));

        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParseError, error.Code);
        Assert.Equal(LeaseErrors.Arguments, error.Message);

        // And without Leases.
        var missing = await ErrorOf(() => cluster.Connection.SendRequest(
            EpPacketRequest.InvokeFunction, remote.ResourceInstanceId, Index(remote, "Twice"), new object[] { 4 }));

        Assert.Equal(ExceptionCode.ParseError, missing.Code);
        Assert.Equal(LeaseErrors.CallItems(3, 4), missing.Message);

        // The target is resolved before the arguments are read: a call to no resource is
        // answered for that, whatever its arguments hold.
        var nowhere = await ErrorOf(() => cluster.Connection.SendRequest(
            EpPacketRequest.InvokeFunction, 0x7FFFFFF0u, (ushort)0, 4, null!));
        Assert.Equal(ExceptionCode.ResourceNotFound, nowhere.Code);

        Assert.True(cluster.Connection.IsConnected);
    }

    [Fact]
    public async Task ALeasedArgumentTheCallerDoesNotHold_IsAnsweredTransferFailed()
    {
        var (cluster, remote) = await StartAsync();
        await using var __ = cluster;

        // The client opened the connection: its ids are even. The node reads lease 2, which the
        // client never leased, and answers the call instead of leaving it pending.
        var lease = new LeaseRef(2, new TensorHead(TruIdentifier.Float32, 2, 3));
        var error = await ErrorOf(() => remote._Invoke(Index(remote, "Elements"), new object[] { lease }));

        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.True(cluster.Connection.IsConnected);
    }

    static void SetLastCallback(EpConnection connection, uint callback)
        => typeof(EpConnection)
            .GetField("_callbackCounter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, unchecked((int)callback));

    [Fact]
    public async Task CallbackIds_AreUInt32s_ThatWrapAndSkipARequestStillPending()
    {
        var (cluster, remote) = await StartAsync();
        await using var __ = cluster;

        // Ids at the top of the range, and past it.
        SetLastCallback(cluster.Connection, uint.MaxValue - 1);
        Assert.Equal(5, Convert.ToInt32(await Await(() => remote._Invoke(Index(remote, "Add"), new object[] { 2, 3 }))));
        Assert.Equal(uint.MaxValue, LastCallback(cluster.Connection));
        Assert.Equal(7, Convert.ToInt32(await Await(() => remote._Invoke(Index(remote, "Add"), new object[] { 3, 4 }))));
        Assert.Equal(0u, LastCallback(cluster.Connection));

        // A call that stays pending keeps its id: the counter comes round to it and passes it.
        var hang = remote._Invoke(Index(remote, "Hang"), new object[0]);
        var pending = LastCallback(cluster.Connection);
        SetLastCallback(cluster.Connection, pending - 1);

        Assert.Equal(9, Convert.ToInt32(await Await(() => remote._Invoke(Index(remote, "Add"), new object[] { 4, 5 }))));
        Assert.Equal(pending + 1, LastCallback(cluster.Connection));
        Assert.False(hang.Ready);
    }

    [Fact]
    public async Task AHeadInACompletedReply_FailsItsRequestWithAParseError()
    {
        var (cluster, remote) = await StartAsync();
        await using var __ = cluster;

        var serverConnection = Assert.Single(cluster.Server.Connections);

        // The request is sent, and its id taken, before the forged reply.
        var hang = remote._Invoke(Index(remote, "Hang"), new object[0]);
        serverConnection.Send(ReplyPacket(EpPacketReply.Completed, LastCallback(cluster.Connection), Head));

        var error = await ErrorOf(() => hang);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParseError, error.Code);
        Assert.Contains("none follow the descriptor", error.Message);

        // The connection is as it was.
        Assert.True(cluster.Connection.IsConnected);
        Assert.Equal(5, Convert.ToInt32(await Await(() => remote._Invoke(Index(remote, "Add"), new object[] { 2, 3 }))));
    }

    static List<byte[]> Capture(EpConnection connection)
    {
        var sent = new List<byte[]>();
        connection.PacketSent = packet =>
        {
            lock (sent)
                sent.Add((byte[])packet.Clone());
        };
        return sent;
    }

    static int LeaseEndedCount(List<byte[]> sent)
    {
        lock (sent)
            return sent.Count(packet => packet.Length > 0 && packet[0] >> 6 == 0
                && (packet[0] & 0x1F) == (byte)EpPacketNotification.LeaseEnded);
    }

    // The value of a Leased reply: a head, and Leases [1], an id of the side that accepted.
    static readonly byte[] LeasedValue = Convert.FromHexString("4a12880b490a0202000000030000008803480801");

    [Fact]
    public async Task ALeasedReplyToARequestThatIsNotACall_OrToAStream_FailsItWithAParseError_AndReleasesItsIds()
    {
        var (cluster, remote) = await StartAsync();
        await using var __ = cluster;

        var serverConnection = Assert.Single(cluster.Server.Connections);
        var sent = Capture(cluster.Connection);

        // A request sent as it is, which no call of this side's tracks.
        var raw = cluster.Connection.SendRequest(EpPacketRequest.InvokeFunction,
            remote.ResourceInstanceId, Index(remote, "Hang"), new object[0], null!);
        serverConnection.Send(ReplyPacket(EpPacketReply.Leased, LastCallback(cluster.Connection), LeasedValue));

        var error = await ErrorOf(() => raw);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParseError, error.Code);
        await WaitUntilAsync(() => LeaseEndedCount(sent) == 1);

        // A stream.
        var stream = remote._InvokeStream<int>(Index(remote, "Forever"), new object[0]);
        serverConnection.Send(ReplyPacket(EpPacketReply.Leased, LastCallback(cluster.Connection), LeasedValue));

        error = await ErrorOf(() => stream);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParseError, error.Code);
        await WaitUntilAsync(() => LeaseEndedCount(sent) == 2);

        Assert.True(cluster.Connection.IsConnected);
        Assert.Equal(5, Convert.ToInt32(await Await(() => remote._Invoke(Index(remote, "Add"), new object[] { 2, 3 }))));
    }

    [Fact]
    public async Task AHeadInAChunkReply_FailsItsStreamWithAParseError()
    {
        var (cluster, remote) = await StartAsync();
        await using var __ = cluster;

        var serverConnection = Assert.Single(cluster.Server.Connections);
        var stream = remote._InvokeStream<int>(Index(remote, "Forever"), new object[0]);
        // [Value], the head as the value: an item is a list that starts with it (docs/stream-items.md).
        var item = new byte[] { 0x4a, (byte)Head.Length }.Concat(Head).ToArray();
        serverConnection.Send(ReplyPacket(EpPacketReply.Chunk, LastCallback(cluster.Connection), item));

        var error = await ErrorOf(() => stream);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParseError, error.Code);
        Assert.NotEqual(StreamItems.ItemError, error.Message);

        Assert.True(cluster.Connection.IsConnected);
        Assert.Equal(5, Convert.ToInt32(await Await(() => remote._Invoke(Index(remote, "Add"), new object[] { 2, 3 }))));
    }

    /// <summary>
    /// <c>EventOccurred</c>: <c>[ResourceId, Generation, Revision, RecordedAt, Index, Value]</c>,
    /// the first five composed here and <paramref name="value"/> as given.
    /// </summary>
    static byte[] EventPacket(EpResource remote, ulong revision, byte[] value)
    {
        var five = Codec.Compose(new object[]
        {
            remote.ResourceInstanceId,
            remote.Instance.Cursor.Generation.ToByteArray(),
            revision,
            DateTime.UtcNow,
            remote.Instance.Definition.GetEventDefByName("Said").Index,
        }, remote.Instance.Warehouse, null!);

        // A list of a payload shorter than 256 bytes: its identifier, its length, its items.
        Assert.Equal(0x4a, five[0]);
        var payload = five.Skip(2).Concat(value).ToArray();
        Assert.True(payload.Length < 256);

        return new byte[] { 0x20 | (byte)EpPacketNotification.EventOccurred, 0x4a, (byte)payload.Length }
            .Concat(payload).ToArray();
    }

    [Fact]
    public async Task AHeadInAnEventOccurred_IsDropped_AndTheConnectionAndTheNextEventsAreKept()
    {
        var (cluster, remote) = await StartAsync();
        await using var __ = cluster;

        var serverConnection = Assert.Single(cluster.Server.Connections);
        var received = new List<object>();
        remote.On("Said", value => { lock (received) received.Add(value); });
        var revision = remote.Instance.Cursor.Revision;
        var warehouse = remote.Instance.Warehouse;

        serverConnection.Send(EventPacket(remote, revision + 1, Codec.Compose("one", warehouse, null!)));
        await WaitUntilAsync(() => { lock (received) return received.Count == 1; });

        serverConnection.Send(EventPacket(remote, revision + 2, Head));
        serverConnection.Send(EventPacket(remote, revision + 3, Codec.Compose("three", warehouse, null!)));
        await WaitUntilAsync(() => { lock (received) return received.Count == 2; });

        Assert.Equal(new object[] { "one", "three" }, received);
        Assert.True(cluster.Connection.IsConnected);
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        var started = DateTime.UtcNow;

        while (!condition())
        {
            if (DateTime.UtcNow - started > Timeout)
                throw new Xunit.Sdk.XunitException("Timed out.");

            await Task.Delay(5);
        }
    }
}
