namespace Esiur.Tests.Unit.Integration;

using System.Reflection;
using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;

[Resource]
public partial class CompatNode
{
    [Export]
    int counter;

    readonly AsyncReply<int> never = new();

    /// <summary>A call that is never answered, so that its request stays pending.</summary>
    [Export]
    public AsyncReply<int> Hang() => never;

    /// <summary>Changes the value without telling anyone: only a whole state shows it.</summary>
    public void SetSilently(int value) => counter = value;
}

// docs/protocol-compatibility.md over a live connection: what a peer does with what it does
// not know.
[Collection("Integration")]
public class ProtocolCompatibilityIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static async Task<(IntegrationCluster Cluster, CompatNode Node, EpResource Remote)> StartAsync()
    {
        CompatNode? node = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse => node = await warehouse.Put("sys/compat", new CompatNode()))
            .WaitAsync(Timeout);

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/compat")).WaitAsync(Timeout);
        return (cluster, node!, remote);
    }

    static async Task<AsyncException> ErrorOf(Func<AsyncReply> request)
    {
        try
        {
            await Task.Run(async () => await request()).WaitAsync(Timeout);
        }
        catch (AsyncException ex)
        {
            return ex;
        }

        throw new Xunit.Sdk.XunitException("The request did not fail.");
    }

    static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    static int Counter(EpResource remote)
    {
        var index = remote.Instance.Definition.GetPropertyDefByName("Counter").Index;
        Assert.True(remote.TryGetPropertyValue(index, out var value));
        return Convert.ToInt32(value);
    }

    static uint LastCallback(EpConnection connection)
        => (uint)(int)typeof(EpConnection)
            .GetField("_callbackCounter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection)!;

    static byte[] ReplyPacket(byte code, uint callback)
        => new[] { (byte)(0x80 | code), (byte)callback, (byte)(callback >> 8), (byte)(callback >> 16), (byte)(callback >> 24) };

    // ---- features ------------------------------------------------------------------------

    [Fact]
    public async Task BothPeersListTheFeaturesOfThisLibrary()
    {
        var (cluster, _, _) = await StartAsync();
        await using var __ = cluster;

        var serverConnection = Assert.Single(cluster.Server.Connections);

        // SessionToken is listed only by a node with a token store (SessionTokenIntegrationTests).
        foreach (var feature in EpConnection.LocalFeatures.Select(x => (EpFeature)x))
        {
            Assert.True(cluster.Connection.Supports(feature), $"The client does not see {feature}.");
            Assert.True(serverConnection.Supports(feature), $"The node does not see {feature}.");
        }

        Assert.Equal(EpConnection.LocalFeatures.OrderBy(x => x), cluster.Connection.RemoteFeatures.OrderBy(x => x));
        Assert.False(cluster.Connection.Supports(EpFeature.SessionToken));
    }

    [Fact]
    public void AFeaturesHeader_IsAListOfUInt16AndNeverFails()
    {
        // The bytes every library writes for the four features of this release.
        var composed = Codec.Compose(new ushort[] { 1, 2, 3, 4 }, Warehouse.Default, null);
        Assert.Equal("8806480601020304", Convert.ToHexString(composed).ToLowerInvariant());

        Assert.Empty(EpConnection.ReadFeatures(null));
        Assert.Empty(EpConnection.ReadFeatures("1,2"));
        Assert.Empty(EpConnection.ReadFeatures(7));
        Assert.Equal(new ushort[] { 1, 4, 900 },
            EpConnection.ReadFeatures(new object[] { (byte)1, 4, "x", null!, 70000, -3, (ushort)900, 2.5 }).OrderBy(x => x));
    }

    // ---- requests ------------------------------------------------------------------------

    [Fact]
    public async Task EveryRequestIsAnswered()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        // One this library does not know, with a value and without.
        var unknown = await ErrorOf(() => cluster.Connection.SendRequest((EpPacketRequest)0x16, 1));
        Assert.Equal(ExceptionCode.NotSupported, unknown.Code);

        var bare = await ErrorOf(() => cluster.Connection.SendRequest((EpPacketRequest)0x16));
        Assert.Equal(ExceptionCode.NotSupported, bare.Code);

        // One it knows, without its arguments and with too few.
        var none = await ErrorOf(() => cluster.Connection.SendRequest(EpPacketRequest.SetProperty));
        Assert.Equal(ExceptionCode.ParseError, none.Code);

        var few = await ErrorOf(() => cluster.Connection.SendRequest(EpPacketRequest.SetProperty, remote.ResourceInstanceId));
        Assert.Equal(ExceptionCode.ParseError, few.Code);

        // And the connection is as it was.
        Assert.True(cluster.Connection.IsConnected);
        Assert.Equal(0, Counter(remote));
    }

    [Fact]
    public async Task Token_WithoutAStore_IsAnsweredNotSupported()
    {
        // Token (0xD) used to be read and never answered, so the caller waited for its own
        // timeout (docs/session-token.md, "Compatibility").
        var (cluster, _, _) = await StartAsync();
        await using var __ = cluster;

        var issue = await ErrorOf(() => cluster.Connection.SendRequest(EpPacketRequest.Token, (byte)0, null!, null!));
        Assert.Equal(ExceptionCode.NotSupported, issue.Code);

        var bare = await ErrorOf(() => cluster.Connection.SendRequest(EpPacketRequest.Token));
        Assert.Equal(ExceptionCode.NotSupported, bare.Code);

        Assert.True(cluster.Connection.IsConnected);
    }

    // ---- replies -------------------------------------------------------------------------

    [Fact]
    public async Task AReplyThisLibraryDoesNotKnow_EndsItsRequest()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var serverConnection = Assert.Single(cluster.Server.Connections);

        var pending = ErrorOf(() => (AsyncReply)remote._Invoke(remote.Instance.Definition.GetFunctionDefByName("Hang").Index, new Map<byte, object>()));
        await Task.Delay(200);
        serverConnection.Send(ReplyPacket(0x1F, LastCallback(cluster.Connection)));

        var error = await pending;
        Assert.Equal(ExceptionCode.NotSupported, error.Code);
        Assert.Contains("Reply 0x1F is not supported.", error.Message);
        Assert.True(cluster.Connection.IsConnected);
    }

    [Fact]
    public async Task AnErrorThatSaysNothing_EndsItsRequest()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var serverConnection = Assert.Single(cluster.Server.Connections);

        var pending = ErrorOf(() => (AsyncReply)remote._Invoke(remote.Instance.Definition.GetFunctionDefByName("Hang").Index, new Map<byte, object>()));
        await Task.Delay(200);
        serverConnection.Send(ReplyPacket((byte)EpPacketReply.ExecutionError, LastCallback(cluster.Connection)));

        var error = await pending;
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.True(cluster.Connection.IsConnected);
    }

    // ---- notifications -------------------------------------------------------------------

    [Fact]
    public async Task ANotificationWhoseValueCannotBeDecoded_IsDroppedAndThePropertyTakenWhole()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var __ = cluster;

        var serverConnection = Assert.Single(cluster.Server.Connections);
        var index = remote.Instance.Definition.GetPropertyDefByName("Counter").Index;

        node.Counter = 1;
        await WaitUntilAsync(() => Counter(remote) == 1, "the first value");

        // The node's value moves on without a notification, and then a notification of the
        // revision the property has arrives whose value is a TDU no version 2 library reads:
        // Fixed, one byte, index 7.
        node.SetSilently(41);

        var cursor = node.Instance!.Cursor;
        var list = Codec.Compose(new object[]
        {
            node.Instance.Id,
            cursor.Generation.ToByteArray(),
            node.Instance.GetAge(index) ?? 0,
            DateTime.UtcNow,
            index,
            (byte)200,
        }, cluster.ServerWarehouse, serverConnection);

        Assert.Equal(0x08, list[^2]);
        list[^2] = 0x0F;

        var packet = new byte[list.Length + 1];
        packet[0] = 0x20 | (byte)EpPacketNotification.PropertyModified;
        list.CopyTo(packet, 1);
        serverConnection.Send(packet);

        // The copy is taken whole, which is where the silent value shows.
        await WaitUntilAsync(() => Counter(remote) == 41, "the resynchronized value");
        Assert.True(cluster.Connection.IsConnected);

        // And the notifications after it are applied as before.
        node.Counter = 42;
        await WaitUntilAsync(() => Counter(remote) == 42, "the next value");
    }

    // ---- a node without reattach ---------------------------------------------------------

    [Fact]
    public async Task ANodeThatDoesNotListReattach_IsAttachedToAgain()
    {
        EpConnection.LocalFeaturesOverride = new ushort[] { (ushort)EpFeature.KeepAlive };

        try
        {
            var (cluster, node, remote) = await StartAsync();
            await using var __ = cluster;

            Assert.False(cluster.Connection.Supports(EpFeature.Reattach));
            Assert.True(cluster.Connection.Supports(EpFeature.KeepAlive));

            node.Counter = 5;
            await WaitUntilAsync(() => Counter(remote) == 5, "the first value");

            // The copy is not trusted any more, as after a notification that could not be
            // applied, and the whole state is asked for.
            var index = remote.Instance.Definition.GetPropertyDefByName("Counter").Index;
            node.SetSilently(77);
            remote._ValueNotDecoded(index, node.Instance!.GetAge(index) ?? 0);

            await WaitUntilAsync(() => Counter(remote) == 77, "the whole state");
            Assert.Equal(1, cluster.Connection.WholeStateRequestCount);

            // The resource is attached again: its notifications still arrive.
            node.Counter = 78;
            await WaitUntilAsync(() => Counter(remote) == 78, "a value after the attach");
        }
        finally
        {
            EpConnection.LocalFeaturesOverride = null;
        }
    }
}
