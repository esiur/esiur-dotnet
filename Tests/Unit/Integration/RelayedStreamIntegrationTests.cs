namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Cryptography;
using Esiur.Security.Permissions;
using Esiur.Stores;
using static TensorCallIntegrationTests;

[Resource]
public partial class RelayedStreamModel
{
    int made;

    public int Made => Volatile.Read(ref made);

    public volatile bool CleanedUp;

    public volatile TaskCompletionSource? Gate;

    /// <summary>A pull stream that ends by itself.</summary>
    [Export]
    public async IAsyncEnumerable<int> Numbers(int count, InvocationContext context)
    {
        try
        {
            for (var i = 0; i < count; i++)
            {
                await Task.Yield();
                Interlocked.Increment(ref made);
                yield return i;
            }
        }
        finally
        {
            CleanedUp = true;
        }
    }

    [Export]
    public static int Twice(int value) => value * 2;

    [Export]
    public static int Fails() => throw new AsyncException(ErrorType.Exception, 4323, "The static call broke.");

    /// <summary>A pull stream of the type, not of a resource.</summary>
    [Export]
    public static async IAsyncEnumerable<int> CountTo(int count)
    {
        for (var i = 1; i <= count; i++)
        {
            await Task.Yield();
            yield return i;
        }
    }

    [Export]
    public int Plain(int value) => value + 1;

    /// <summary>A pull stream that fails after two items, with an error of its own.</summary>
    [Export]
    public async IAsyncEnumerable<int> Breaks(InvocationContext context)
    {
        yield return 1;
        yield return 2;
        await Task.Yield();
        throw new AsyncException(ErrorType.Exception, 4321, "The source broke.");
    }

    /// <summary>A push stream that ends by itself.</summary>
    [Export]
    public IEnumerable<int> Burst(int count)
    {
        for (var i = 0; i < count; i++)
            yield return i;
    }

    /// <summary>A pull stream of one small item, and then large ones with no end.</summary>
    [Export]
    public async IAsyncEnumerable<byte[]> Grows(InvocationContext context)
    {
        try
        {
            yield return new byte[10];
            await Task.Yield();
            while (true)
                yield return new byte[200 * 1024];
        }
        finally
        {
            CleanedUp = true;
        }
    }

    /// <summary>A push stream that fails at once.</summary>
    [Export]
    [Stream(StreamMode.Push)]
    public AsyncReply<int> Refuses(InvocationContext context)
        => throw new AsyncException(ErrorType.Exception, 4322, "Never begun.");

    /// <summary>A push stream that is not begun until the gate opens.</summary>
    [Export]
    [Stream(StreamMode.Push, Pausable = true)]
    public AsyncReply<int> Ticks(InvocationContext context)
    {
        Gate?.Task.Wait(TimeSpan.FromSeconds(10));
        var reply = new AsyncReply<int>();

        Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(10, context.CancellationToken);
                    await context.WaitWhileHaltedAsync();
                    reply.TriggerChunk(Interlocked.Increment(ref made));
                }
            }
            catch (OperationCanceledException)
            {
                CleanedUp = true;
            }
        });

        return reply;
    }
}

/// <summary>Refuses to run the functions of one resource, and records what it was asked about.</summary>
sealed class RelayExecutePermissions : IPermissionsManager
{
    public IResource? Refused;

    public Map<string, object> Settings { get; } = new();

    public Ruling Applicable(IResource resource, Session session, ActionType action, MemberDef member,
        object inquirer = null!)
        => action == ActionType.Execute && ReferenceEquals(resource, Refused) ? Ruling.Denied : Ruling.Allowed;

    public bool Initialize(Map<string, object> settings, IResource resource) => true;
}

// Streams through a relay: a client calls a stream function of a resource that the node it is
// connected to holds through a connection of its own.
[Collection("Integration")]
public class RelayedStreamIntegrationTests
{
    sealed class StreamRelay : IAsyncDisposable
    {
        public IntegrationCluster Cluster = null!;
        public RelayedStreamModel Model = null!;
        public EpServer Server = null!;
        public EpConnection Downstream = null!;
        public EpResource ViaRelay = null!;
        public List<byte[]> Upstream = null!;

        /// <summary>The relay's end of the client's connection.</summary>
        public EpConnection RelayEnd => Server.Connections.First();

        public AsyncStreamReply<int> Stream(string function, EpCallOptions? options, params object[] arguments)
            => ViaRelay._InvokeStream<int>(
                ViaRelay.Instance.Definition.GetFunctionDefByName(function).Index, arguments, options ?? new EpCallOptions());

        /// <summary>How often the relay asked the origin for this.</summary>
        public int Sent(EpPacketRequest request)
            => Snapshot(Upstream).Count(packet => packet[0] == (0x60 | (byte)request));

        public async ValueTask DisposeAsync()
        {
            Model.Gate?.TrySetResult();
            try { Downstream.Destroy(); } catch { }
            try { Server.Destroy(); } catch { }
            await Cluster.DisposeAsync();
        }
    }

    static int _port = 15900;

    static async Task<StreamRelay> Start(Action<Warehouse>? client = null)
    {
        RelayedStreamModel model = null!;
        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
            model = await warehouse.Put("sys/model", new RelayedStreamModel())).WaitAsync(Timeout);
        await Task.Run(async () => await cluster.Connection.Get("sys/model")).WaitAsync(Timeout);

        var relay = cluster.ClientWarehouse;
        await relay.Put("sys", new MemoryStore());

        EpServer server = null!;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                server = await relay.Put("sys/server" + attempt, new EpServer
                {
                    Port = (ushort)Interlocked.Increment(ref _port),
                    AllowUnauthorizedAccess = true,
                    AllowedAuthenticationProviders = Array.Empty<string>(),
                    AllowedEncryptionProviders = Array.Empty<string>(),
                });
                break;
            }
            catch when (attempt < 20)
            {
                // The port is taken on this host: try the next one.
            }
        }

        var clientWarehouse = new Warehouse();
        client?.Invoke(clientWarehouse);
        var downstream = await clientWarehouse.Get<EpConnection>($"ep://localhost:{server.Port}", new EpConnectionContext
        {
            AuthenticationMode = AuthenticationMode.None,
            EncryptionMode = EncryptionMode.None,
        });

        await WaitUntil(() => server.Connections.Count == 1 && downstream.IsLeaseSessionOpen, "the relay's end");
        return new StreamRelay
        {
            Cluster = cluster,
            Model = model,
            Server = server,
            Downstream = downstream,
            ViaRelay = (EpResource)await Task.Run(async () =>
                await downstream.Get(cluster.Connection.Instance.Name + "/sys/model")).WaitAsync(Timeout),
            Upstream = Capture(cluster.Connection),
        };
    }

    static Task<bool> Next(IAsyncEnumerator<int> items) => items.MoveNextAsync().AsTask().WaitAsync(Timeout);

    static async Task<List<int>> All(AsyncStreamReply<int> stream)
    {
        var items = new List<int>();
        await using var source = stream.GetAsyncEnumerator();
        while (await Next(source))
            items.Add(source.Current);
        return items;
    }

    static int Count(EpConnection connection, string table)
        => ((System.Collections.ICollection)typeof(EpConnection)
            .GetField(table, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(connection)!).Count;

    /// <summary>Nothing of the stream is left at the relay, towards either side.</summary>
    static async Task NothingIsLeft(StreamRelay relay)
    {
        await WaitUntil(() => Count(relay.RelayEnd, "_invocations") == 0, "the relay's execution to end");
        await WaitUntil(() => Count(relay.Cluster.Connection, "_calls") == 0, "the call it sent on to end");
    }

    [Fact]
    public async Task APullStream_IsPulledFromTheOrigin_OneItemAtATime()
    {
        await using var relay = await Start();
        var items = relay.Stream("Numbers", null, 4).GetAsyncEnumerator();

        Assert.True(await Next(items));
        Assert.Equal(0, items.Current);
        await Task.Delay(50);
        Assert.Equal(1, relay.Model.Made);

        for (var i = 1; i < 4; i++)
        {
            Assert.True(await Next(items));
            Assert.Equal(i, items.Current);
        }

        Assert.False(await Next(items));
        Assert.True(relay.Model.CleanedUp);
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task APushStream_ArrivesWhole_AndInOrder()
    {
        await using var relay = await Start();
        Assert.Equal(Enumerable.Range(0, 500), await All(relay.Stream("Burst", null, 500)));
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task TheOriginsError_ArrivesAsItIs_AfterTheItemsBeforeIt()
    {
        await using var relay = await Start();
        var items = relay.Stream("Breaks", null).GetAsyncEnumerator();
        Assert.True(await Next(items));
        Assert.True(await Next(items));

        var error = await Assert.ThrowsAsync<AsyncException>(() => Next(items));
        Assert.Equal((ErrorType.Exception, 4321, "The source broke."), (error.Type, (int)error.Code, error.Message));
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task AStreamTheOriginNeverBegins_FailsWithItsError()
    {
        await using var relay = await Start();
        var error = await Assert.ThrowsAsync<AsyncException>(() => All(relay.Stream("Refuses", null)));
        Assert.Equal((4322, "Never begun."), ((int)error.Code, error.Message));
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task AStaticFunction_IsSentOnToTheOrigin()
    {
        await using var relay = await Start();
        var definition = relay.ViaRelay.Instance.Definition;
        var twice = definition.GetFunctionDefByName("Twice").Index;

        // By the proxy, which sends StaticCall, by the id the relay gave the type, and through the resource.
        Assert.Equal(42, Convert.ToInt32(await Await(relay.ViaRelay._Invoke(twice, new object[] { 21 }))));
        Assert.Equal(44, Convert.ToInt32(await Await(relay.Downstream.StaticCall(definition.Id, twice, new object[] { 22 }))));
        Assert.Equal(46, Convert.ToInt32(await Await(relay.Downstream.InvokeWith(
            relay.ViaRelay.ResourceInstanceId, twice, new object[] { 23 }, new EpCallOptions()))));
        Assert.Equal(3, relay.Sent(EpPacketRequest.StaticCall));

        Assert.Equal(new[] { 1, 2, 3 }, await All(relay.Stream("CountTo", null, 3)));
        Assert.Equal(4, relay.Sent(EpPacketRequest.StaticCall));
        Assert.Equal(0, relay.Sent(EpPacketRequest.InvokeFunction));
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task TheErrorOfAStaticFunction_ArrivesAsItIs()
    {
        await using var relay = await Start();
        var error = await Failure(relay.ViaRelay._Invoke(
            relay.ViaRelay.Instance.Definition.GetFunctionDefByName("Fails").Index, Array.Empty<object>()));
        Assert.Equal((ErrorType.Exception, 4323, "The static call broke."), (error.Type, (int)error.Code, error.Message));
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task AStaticCall_OfAFunctionOfTheInstance_IsRefusedAtTheRelay()
    {
        await using var relay = await Start();
        var definition = relay.ViaRelay.Instance.Definition;
        var error = await Failure(relay.Downstream.StaticCall(
            definition.Id, definition.GetFunctionDefByName("Plain").Index, new object[] { 1 }));
        Assert.Equal(ExceptionCode.MethodNotFound, error.Code);
        Assert.Equal(0, relay.Sent(EpPacketRequest.StaticCall) + relay.Sent(EpPacketRequest.InvokeFunction));
    }

    [Fact]
    public async Task TheManagersOfTheRelayedResource_JudgeAStaticCall()
    {
        await using var relay = await Start();
        var definition = relay.ViaRelay.Instance.Definition;
        var twice = definition.GetFunctionDefByName("Twice").Index;

        // A second resource of the type, which the client is not attached to and the managers allow.
        await relay.Cluster.ServerWarehouse.Put("sys/other", new RelayedStreamModel());
        var other = (EpResource)await Task.Run(async () => await relay.Cluster.Connection.Get("sys/other")).WaitAsync(Timeout);
        var model = (EpResource)await Task.Run(async () => await relay.Cluster.Connection.Get("sys/model")).WaitAsync(Timeout);

        var permissions = new RelayExecutePermissions { Refused = model };
        relay.Cluster.ClientWarehouse.RegisterManager(permissions, true);
        var error = await Failure(relay.Downstream.StaticCall(definition.Id, twice, new object[] { 1 }));
        Assert.Equal(ExceptionCode.InvokeDenied, error.Code);
        Assert.Equal(0, relay.Sent(EpPacketRequest.StaticCall));

        permissions.Refused = other;
        Assert.Equal(2, Convert.ToInt32(await Await(relay.Downstream.StaticCall(definition.Id, twice, new object[] { 1 }))));
        GC.KeepAlive(other);
    }

    [Fact]
    public async Task Terminate_EndsTheStreamAtTheOrigin()
    {
        await using var relay = await Start();
        var stream = relay.Stream("Ticks", null);
        Assert.True(await Next(stream.GetAsyncEnumerator()));

        await Await(stream.Terminate());
        await WaitUntil(() => relay.Model.CleanedUp, "the source to stop");
        Assert.Equal(1, relay.Sent(EpPacketRequest.TerminateExecution));
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task HaltAndResume_ReachTheOrigin_AndSoDoesItsRefusal()
    {
        await using var relay = await Start();
        var stream = relay.Stream("Ticks", null);
        var items = stream.GetAsyncEnumerator();
        Assert.True(await Next(items));

        await Await(stream.Halt());
        await Task.Delay(50);
        var made = relay.Model.Made;
        await Task.Delay(100);
        Assert.Equal(made, relay.Model.Made);

        await Await(stream.Resume());
        await WaitUntil(() => relay.Model.Made > made, "an item after the resume");
        while (items.Current <= made)
            Assert.True(await Next(items));

        // The stream is not halted: the origin says so, and at the relay it goes on.
        Assert.Equal(1, relay.Sent(EpPacketRequest.HaltExecution));
        Assert.Equal(ExceptionCode.NotAllowed, (await Failure(stream.Resume())).Code);
        Assert.Equal(2, relay.Sent(EpPacketRequest.ResumeExecution));
        Assert.Equal(1, Count(relay.RelayEnd, "_invocations"));
        made = relay.Model.Made;
        await WaitUntil(() => relay.Model.Made > made, "the stream to go on");
    }

    [Fact]
    public async Task ACancelBeforeTheStreamBegins_ReachesTheOrigin()
    {
        await using var relay = await Start();
        relay.Model.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var stream = relay.Stream("Ticks", new EpCallOptions { CancellationToken = cancel.Token });
        await WaitUntil(() => relay.Sent(EpPacketRequest.InvokeFunction) == 1, "the call to be sent on");

        cancel.Cancel();
        Assert.Equal(ExceptionCode.Cancelled, (await Failure(stream)).Code);
        await WaitUntil(() => relay.Sent(EpPacketRequest.TerminateExecution) == 1, "the cancel to be sent on");
        relay.Model.Gate.SetResult();
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task AStream_EndsAtTheDeadline_AtTheOriginToo()
    {
        await using var relay = await Start();
        var error = await Assert.ThrowsAsync<AsyncException>(() =>
            All(relay.Stream("Ticks", new EpCallOptions { Deadline = TimeSpan.FromMilliseconds(700) })));

        Assert.Equal(ExceptionCode.DeadlineExceeded, error.Code);
        await WaitUntil(() => relay.Model.CleanedUp, "the source to stop");
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task AnItemTheClientRefuses_EndsTheStreamAtTheOriginToo()
    {
        await using var relay = await Start(warehouse =>
        {
            warehouse.Configuration.Parser.MaximumAllocationSize = 64 * 1024;
            warehouse.Configuration.Parser.MaximumPacketSize = 128 * 1024;
        });
        var items = relay.ViaRelay._InvokeStream<byte[]>(
            relay.ViaRelay.Instance.Definition.GetFunctionDefByName("Grows").Index, Array.Empty<object>()).GetAsyncEnumerator();
        Assert.True(await items.MoveNextAsync().AsTask().WaitAsync(Timeout));

        var error = await Assert.ThrowsAsync<AsyncException>(() => items.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        await WaitUntil(() => relay.Model.CleanedUp, "the source to stop");
        await NothingIsLeft(relay);
    }

    [Fact]
    public async Task TheClientClosing_EndsTheStreamAtTheOrigin()
    {
        await using var relay = await Start();
        Assert.True(await Next(relay.Stream("Ticks", null).GetAsyncEnumerator()));

        relay.Downstream.Destroy();
        await WaitUntil(() => relay.Model.CleanedUp, "the source to stop");
        await WaitUntil(() => Count(relay.Cluster.Connection, "_calls") == 0, "the call the relay sent on to end");
    }

    [Fact]
    public async Task TheOriginClosing_FailsTheClientsStream()
    {
        await using var relay = await Start();
        var items = relay.Stream("Ticks", null).GetAsyncEnumerator();
        Assert.True(await Next(items));

        relay.Cluster.Server.Connections.First().Close();
        await Assert.ThrowsAsync<AsyncException>(async () =>
        {
            while (await Next(items))
            {
            }
        });
        await WaitUntil(() => Count(relay.RelayEnd, "_invocations") == 0, "the relay's execution to end");
    }
}
