using System.Diagnostics;
using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;
using Esiur.Security.Cryptography;

namespace Esiur.Tests.Unit.Integration;

[Resource]
public partial class LivenessResource
{
    [Export] int level;

    [Export]
    public int Add(int value) => value + 1;

    /// <summary>Holds the thread that reads the connection.</summary>
    [Export]
    public int Sleep(int milliseconds)
    {
        Thread.Sleep(milliseconds);
        return milliseconds;
    }

    [Export]
    public int Length(byte[] data) => data.Length;

    [Export]
    public byte[] Bytes(int length) => new byte[length];

    [Export]
    public async IAsyncEnumerable<int> Count(InvocationContext context)
    {
        for (var i = 0; ; i++)
        {
            yield return i;
            await Task.Delay(50, context.CancellationToken);
        }
    }

    [Export]
    public TensorSource File()
        => TensorLease.FromStream(new MemoryStream(new byte[3 * 1024 * 1024]), 3 * 1024 * 1024);
}

/// <summary>
/// A connection that dies without closing, and one whose peer never answers
/// (docs/connection-state.md), through a relay that falls silent.
/// </summary>
[Collection("Integration")]
public class KeepAliveIntegrationTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    public static TheoryData<bool, bool> Transports => new()
    {
        { false, false }, { false, true }, { true, false }, { true, true },
    };

    sealed class Path : IAsyncDisposable
    {
        public required IntegrationCluster Cluster { get; init; }
        public required SilentRelay Relay { get; init; }
        public required LivenessResource Model { get; init; }
        public List<EpConnection> Clients { get; } = new();

        public async Task<EpConnection> ConnectAsync(bool webSocket = false, bool encrypted = false,
            Action<EpConnectionContext>? configure = null)
        {
            var warehouse = new Warehouse();
            warehouse.RegisterAuthenticationProvider(new TestClientAuthProvider());
            warehouse.RegisterEncryptionProvider(new AesEncryptionProvider());
            var context = new EpConnectionContext
            {
                AuthenticationMode = AuthenticationMode.InitializerIdentity,
                Identity = "tester",
                Domain = "test",
                EncryptionMode = encrypted ? EncryptionMode.EncryptWithSessionKey : EncryptionMode.None,
                WebSocketUri = webSocket ? new Uri($"ws://127.0.0.1:{Relay.Port}") : null,
                AutoReconnect = true,
                ReconnectInterval = 1,
                AuthenticationTimeout = TimeSpan.FromSeconds(1),
                KeepAliveInterval = 1,
                KeepAliveTime = 1,
            };
            configure?.Invoke(context);
            var client = await Task.Run(async () => await warehouse.Get<EpConnection>(
                $"ep://127.0.0.1:{Relay.Port}", context)).WaitAsync(Patience);
            Clients.Add(client);
            return client;
        }

        public static async Task<EpResource> Resource(EpConnection client)
            => (EpResource)(await Task.Run(async () => await client.Get("sys/live")).WaitAsync(Patience))!;

        public async ValueTask DisposeAsync()
        {
            foreach (var client in Clients)
                client.Destroy();
            await Relay.DisposeAsync();
            await Cluster.DisposeAsync();
        }
    }

    static async Task<Path> StartAsync(bool silent = false, Action<Warehouse, EpServer>? configure = null)
    {
        var model = new LivenessResource();
        Warehouse? node = null;
        var cluster = await IntegrationCluster.StartAsync(
            async warehouse =>
            {
                node = warehouse;
                await warehouse.Put("sys/live", model);
            },
            encrypted: true,
            serverCreated: server => configure?.Invoke(server.Instance.Warehouse, server)).WaitAsync(Patience);
        return new Path { Cluster = cluster, Relay = new SilentRelay(cluster.Port, silent), Model = model };
    }

    static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    static AsyncReply Invoke(EpResource remote, string function, params object[] arguments)
        => remote._Invoke(remote.Instance.Definition.GetFunctionDefByName(function).Index, arguments);

    static async Task<object?> Result(AsyncReply reply)
        => await Task.Run(async () => await reply).WaitAsync(Patience);

    static async Task<Exception> Failure(AsyncReply reply)
    {
        try { await Result(reply); }
        catch (Exception ex) when (ex is not TimeoutException) { return ex; }
        throw new Xunit.Sdk.XunitException("The request did not fail.");
    }

    // ---- a connection that died ------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task ASilentNode_EndsTheSessionAndTheClientComesBack(bool webSocket, bool encrypted)
    {
        await using var path = await StartAsync();
        var client = await path.ConnectAsync(webSocket, encrypted);
        var remote = await Path.Resource(client);
        var closed = 0;
        var resumed = 0;
        client.OnClose += _ => Interlocked.Increment(ref closed);
        client.OnResumed += _ => Interlocked.Increment(ref resumed);
        Assert.Equal(encrypted, client.IsEncrypted);

        path.Relay.FallSilent();
        var watch = Stopwatch.StartNew();
        var error = await Failure(Invoke(remote, "Add", 1));

        Assert.Equal("Connection closed", error.Message);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 6);
        await WaitUntil(() => closed == 1, "OnClose");
        Assert.NotEqual(EpConnectionStatus.Connected, client.Status);

        // Attempts go on while the node accepts and does not answer.
        await WaitUntil(() => path.Relay.Accepted >= 3, "another attempt");
        Assert.Equal(0, resumed);

        path.Relay.Resume();
        path.Model.Level = 7;
        await WaitUntil(() => resumed == 1, "the reconnect");
        Assert.Equal(EpConnectionStatus.Connected, client.Status);
        Assert.Equal(encrypted, client.IsEncrypted);
        Assert.True(client.KeepAliveRunning);
        Assert.Equal(2, Convert.ToInt32(await Result(Invoke(remote, "Add", 1))));
        Assert.Equal(7, Convert.ToInt32(remote.Instance.GetPropertyValueOrDefault("Level")));
    }

    [Fact]
    public async Task WithoutAutoReconnect_TheLostConnectionStaysClosed()
    {
        await using var path = await StartAsync();
        var client = await path.ConnectAsync(configure: x => x.AutoReconnect = false);

        path.Relay.FallSilent();
        await WaitUntil(() => client.Status == EpConnectionStatus.Closed, "the loss");
        path.Relay.Resume();
        await Task.Delay(2_000);

        Assert.False(client.IsConnected);
        Assert.False(client.KeepAliveRunning);
        Assert.Equal(1, path.Relay.Accepted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamsAndLeases_EndWithTheLostSession(bool webSocket)
    {
        await using var path = await StartAsync();
        var client = await path.ConnectAsync(webSocket);
        var remote = await Path.Resource(client);
        var definition = remote.Instance.Definition;

        var items = remote._InvokeStream<int>(definition.GetFunctionDefByName("Count").Index, Array.Empty<object>())
            .GetAsyncEnumerator();
        Assert.True(await items.MoveNextAsync().AsTask().WaitAsync(Patience));
        var lease = (TensorLease<byte>)(await Result(
            remote._InvokeLeased(definition.GetFunctionDefByName("File").Index, Array.Empty<object>())))!;
        Assert.False(lease.IsEnded);

        path.Relay.FallSilent();

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            while (await items.MoveNextAsync().AsTask().WaitAsync(Patience)) { }
        });
        await WaitUntil(() => lease.IsEnded, "the lease to end");
        var error = await Assert.ThrowsAsync<AsyncException>(
            async () => await Task.Run(async () => await lease.GetRegion(new[] { 0 }, new[] { 16 })).WaitAsync(Patience));
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASessionToken_SignsInAgainAfterTheLoss(bool webSocket)
    {
        var provider = new SessionTokenAuthenticationProvider(new InMemorySessionTokenStore());
        await using var path = await StartAsync(configure: (warehouse, server) =>
        {
            warehouse.RegisterAuthenticationProvider(provider);
            server.AllowedAuthenticationProviders = server.AllowedAuthenticationProviders
                .Append(SessionTokenAuthenticationProvider.ProtocolName).ToArray();
        });
        var token = await Task.Run(async () => await path.Cluster.Connection.RequestToken()).WaitAsync(Patience);
        var client = await path.ConnectAsync(webSocket, encrypted: true, configure: x =>
        {
            x.Identity = token.Id;
            x.AuthenticationProvider = new SessionTokenCredentialProvider(token);
        });
        var resumed = 0;
        client.OnResumed += _ => Interlocked.Increment(ref resumed);

        path.Relay.FallSilent();
        await WaitUntil(() => client.Status != EpConnectionStatus.Connected, "the loss");
        path.Relay.Resume();
        await WaitUntil(() => resumed == 1, "the reconnect");

        Assert.Contains(path.Cluster.Server.Connections.ToArray(), x => x.Session.TokenId == token.Id);
    }

    [Fact]
    public async Task ASessionLostWhileItsResourcesAreRestored_RestoresThemInTheNext()
    {
        await using var path = await StartAsync();
        var client = await path.ConnectAsync();
        var remote = await Path.Resource(client);
        var ready = 0;
        var resumed = 0;
        // Ready comes before the resources are restored: the node is gone again just then.
        client.OnReady += _ =>
        {
            if (Interlocked.Increment(ref ready) == 1)
                path.Relay.FallSilent();
        };
        client.OnResumed += _ => Interlocked.Increment(ref resumed);

        foreach (var server in path.Cluster.Server.Connections.ToArray())
            if (!ReferenceEquals(server.Session.RemoteHeaders, null) && server.RemoteEndPoint != null)
                server.Close();

        await WaitUntil(() => ready == 1 && client.Status != EpConnectionStatus.Connected, "the second loss");
        Assert.Equal(0, resumed);

        path.Relay.Resume();
        await WaitUntil(() => resumed == 1, "the reconnect");
        Assert.Equal(2, Convert.ToInt32(await Result(Invoke(remote, "Add", 1))));
    }

    // ---- a connection that is well ---------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQuietConnection_StaysOpen(bool webSocket)
    {
        await using var path = await StartAsync();
        var client = await path.ConnectAsync(webSocket);
        var asked = 0;
        client.PacketSent += packet =>
        {
            if (packet[0] == (0x60 | (byte)EpPacketRequest.KeepAlive))
                Interlocked.Increment(ref asked);
        };

        await Task.Delay(4_500);

        Assert.True(client.IsConnected);
        Assert.InRange(asked, 2, 5);
        Assert.Equal(1, path.Relay.Accepted);
    }

    [Fact]
    public async Task ASynchronousFunction_DelaysTheAnswerUntilItReturns()
    {
        await using var path = await StartAsync();
        var client = await path.ConnectAsync(configure: x => x.KeepAliveTime = 10);
        var remote = await Path.Resource(client);

        var call = Invoke(remote, "Sleep", 3_000);
        var watch = Stopwatch.StartNew();
        await Result(client.SendRequest(EpPacketRequest.KeepAlive, DateTime.UtcNow, 0u));

        // Why KeepAliveTime has to be longer than a synchronous function runs.
        Assert.InRange(watch.ElapsedMilliseconds, 2_500, 9_000);
        Assert.Equal(3_000, Convert.ToInt32(await Result(call)));
        Assert.True(client.IsConnected);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task ASlowUpload_IsNotTakenForADeadNode(bool webSocket, bool encrypted)
    {
        await using var path = await StartAsync();
        path.Relay.UploadRate = 600 * 1024;
        var client = await path.ConnectAsync(webSocket, encrypted);
        var remote = await Path.Resource(client);

        var watch = Stopwatch.StartNew();
        var length = await Result(Invoke(remote, "Length", new byte[3 * 1024 * 1024]));

        Assert.Equal(3 * 1024 * 1024, Convert.ToInt32(length));
        Assert.True(watch.Elapsed.TotalSeconds > 3, $"The upload took {watch.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal(1, path.Relay.Accepted);
    }

    /// <summary>The result is one packet, which is handled only once all of it arrived.</summary>
    [Theory]
    [MemberData(nameof(Transports))]
    public async Task ASlowDownload_IsNotTakenForADeadNode(bool webSocket, bool encrypted)
    {
        await using var path = await StartAsync();
        path.Relay.DownloadRate = 600 * 1024;
        var client = await path.ConnectAsync(webSocket, encrypted);
        var remote = await Path.Resource(client);

        var watch = Stopwatch.StartNew();
        var bytes = (byte[])(await Result(Invoke(remote, "Bytes", 3 * 1024 * 1024)))!;

        Assert.Equal(3 * 1024 * 1024, bytes.Length);
        Assert.True(watch.Elapsed.TotalSeconds > 3, $"The download took {watch.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal(1, path.Relay.Accepted);
    }

    [Fact]
    public async Task AHandlerThatHoldsTheReceivingThread_IsNotTheNodesSilence()
    {
        await using var path = await StartAsync();
        var client = await path.ConnectAsync();
        var remote = await Path.Resource(client);
        var handled = new TaskCompletionSource();

        Invoke(remote, "Add", 1).Then(_ =>
        {
            Thread.Sleep(5_000);
            handled.SetResult();
        });

        await handled.Task.WaitAsync(Patience);
        await Task.Delay(500);
        Assert.Equal(2, Convert.ToInt32(await Result(Invoke(remote, "Add", 1))));
        Assert.Equal(1, path.Relay.Accepted);
    }

    // ---- closing and opening against a peer that does not answer ----------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_OfADeadConnection_EndsItAtOnceAndForGood(bool webSocket)
    {
        await using var path = await StartAsync();
        var client = await path.ConnectAsync(webSocket, configure: x => x.KeepAliveInterval = 0);
        var remote = await Path.Resource(client);
        var closed = 0;
        client.OnClose += _ => closed++;

        path.Relay.FallSilent();
        var call = Invoke(remote, "Add", 1);
        var watch = Stopwatch.StartNew();
        client.Close();

        Assert.InRange(watch.ElapsedMilliseconds, 0, 900);
        Assert.Equal(1, closed);
        Assert.Equal(EpConnectionStatus.Closed, client.Status);
        Assert.Equal("Connection closed", call.Exception?.Message);

        // AutoReconnect is on, and a deliberate close is final.
        path.Relay.Resume();
        await Task.Delay(2_500);
        Assert.Equal(1, closed);
        Assert.False(client.IsConnected);
        Assert.True(client.AutoReconnect);
        Assert.Equal(1, path.Relay.Accepted);

        // The application can open it again, and then it reconnects as before.
        Assert.True(await Task.Run(async () => await client.Reconnect()).WaitAsync(Patience));
        path.Cluster.Server.Connections.ToArray().Last().Close();
        await WaitUntil(() => path.Relay.Accepted == 3 && client.Status == EpConnectionStatus.Connected, "the reconnect");
    }

    [Fact]
    public async Task Close_WhileWaitingToReconnect_EndsTheAttempts()
    {
        await using var path = await StartAsync();
        var client = await path.ConnectAsync();

        path.Relay.FallSilent();
        await WaitUntil(() => client.Status != EpConnectionStatus.Connected, "the loss");
        client.Close();
        var accepted = path.Relay.Accepted;
        path.Relay.Resume();
        await Task.Delay(2_500);

        Assert.Equal(accepted, path.Relay.Accepted);
        Assert.Equal(EpConnectionStatus.Closed, client.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOpenANodeNeverAnswers_FailsWithinTheTimeout(bool webSocket)
    {
        await using var path = await StartAsync(silent: true);

        var watch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => path.ConnectAsync(webSocket, configure: x => x.AutoReconnect = false));

        Assert.IsNotType<TimeoutException>(error);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_DuringAnOpen_FailsItAtOnce(bool webSocket)
    {
        await using var path = await StartAsync(silent: true);
        var connection = new EpConnection { AutoReconnect = true };
        if (webSocket)
            connection.WebSocketUri = new Uri($"ws://127.0.0.1:{path.Relay.Port}");
        await new Warehouse().Put("client", connection);

        var open = connection.Connect(hostname: "127.0.0.1", port: (ushort)path.Relay.Port, domain: "test");
        await WaitUntil(() => path.Relay.Accepted == 1, "the node to accept");
        connection.Close();

        Assert.NotNull(open.Exception);
        Assert.Equal(EpConnectionStatus.Closed, connection.Status);
        await Task.Delay(500);
        Assert.Equal(1, path.Relay.Accepted);
    }

    // ---- timers ----------------------------------------------------------------------------

    [Fact]
    public async Task OnlyAClientWithKeepAliveOn_HasATimer()
    {
        await using var path = await StartAsync();
        var off = await path.ConnectAsync(configure: x => x.KeepAliveInterval = 0);
        var client = await path.ConnectAsync();

        Assert.All(path.Cluster.Server.Connections.ToArray(), x => Assert.False(x.KeepAliveRunning));
        Assert.False(off.KeepAliveRunning);
        Assert.True(client.KeepAliveRunning);

        // Changes hold at once.
        client.KeepAliveTime = 0;
        Assert.False(client.KeepAliveRunning);
        client.KeepAliveTime = 1;
        Assert.True(client.KeepAliveRunning);
        off.KeepAliveInterval = 1;
        Assert.True(off.KeepAliveRunning);

        client.Close();
        off.Destroy();
        Assert.False(client.KeepAliveRunning);
        Assert.False(off.KeepAliveRunning);
        Assert.Equal((30u, 30u), (new EpConnection().KeepAliveInterval, new EpConnection().KeepAliveTime));
    }

    // ---- the node --------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANodeWithATimeout_DropsADeadClientAndKeepsAQuietOne(bool webSocket)
    {
        await using var path = await StartAsync(configure: (_, server) =>
        {
            server.Timeout = 4;
            server.Clock = 1;
        });
        var dead = await path.ConnectAsync(webSocket);
        // Past the relay, and asking every second.
        path.Cluster.Connection.KeepAliveInterval = 1;
        Assert.Equal(2, path.Cluster.Server.Connections.Count);

        path.Relay.FallSilent();
        await WaitUntil(() => path.Cluster.Server.Connections.Count == 1, "the node to drop the dead client");
        await Task.Delay(2_000);

        Assert.True(path.Cluster.Connection.IsConnected);
        Assert.Single(path.Cluster.Server.Connections.ToArray());
    }
}
