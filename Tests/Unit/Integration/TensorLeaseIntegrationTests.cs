namespace Esiur.Tests.Unit.Integration;

using System.Reflection;
using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Net.Sockets;
using Esiur.Protocol;
using Esiur.Resource;

// Tensors above the limits as arguments and return values (docs/tensor-arguments.md), layer 2:
// the lease tables of a connection, between a client and the node's end of its connection over
// loopback TCP. The client opened the connection and allocates even ids; the node's end accepted
// it and allocates odd ids. Leases are registered and handles made through the tables directly:
// the call flow that does it for arguments and results is built on them.
[Collection("Integration")]
public class TensorLeaseIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    sealed class Pair : IAsyncDisposable
    {
        internal Pair(IntegrationCluster cluster, EpConnection server)
        {
            Cluster = cluster;
            Server = server;
        }

        public IntegrationCluster Cluster { get; }

        /// <summary>The client's connection: it opened the connection.</summary>
        public EpConnection Client => Cluster.Connection;

        /// <summary>The node's end of the client's connection.</summary>
        public EpConnection Server { get; }

        internal ConnectionLeases ClientLeases => Client.LeaseTables;
        internal ConnectionLeases ServerLeases => Server.LeaseTables;

        public async ValueTask DisposeAsync()
        {
            EpConnection.LeaseDrainPollMilliseconds = 50;
            await Cluster.DisposeAsync();
        }
    }

    static async Task<Pair> StartPair(
        Action<WarehouseConfiguration>? client = null,
        Action<EpServer>? serverCreated = null)
    {
        var cluster = await IntegrationCluster.StartAsync(
            async warehouse => await warehouse.Put("sys/lease-node", new LeaseWireNode()),
            serverCreated: serverCreated ?? (_ => { }),
            populateClient: warehouse =>
            {
                client?.Invoke(warehouse.Configuration);
                return Task.CompletedTask;
            }).WaitAsync(Timeout);

        await WaitUntil(() => cluster.Server.Connections.Count == 1
            && cluster.Server.Connections.First().IsLeaseSessionOpen
            && cluster.Connection.IsLeaseSessionOpen, "the node's end");

        return new Pair(cluster, cluster.Server.Connections.First());
    }

    static async Task WaitUntil(Func<bool> condition, string what = "the condition", int timeoutMs = 5000)
    {
        var started = DateTime.UtcNow;

        while (!condition())
        {
            if ((DateTime.UtcNow - started).TotalMilliseconds > timeoutMs)
                throw new Xunit.Sdk.XunitException($"Timed out waiting for {what}.");

            await Task.Delay(5);
        }
    }

    static async Task<T> Await<T>(AsyncReply<T> reply)
        => await Task.Run(async () => await reply).WaitAsync(Timeout);

    static async Task<object?> Await(AsyncReply reply)
        => await Task.Run(async () => await reply).WaitAsync(Timeout);

    /// <summary>The error a reply fails with; a reply that succeeds fails the test.</summary>
    static async Task<AsyncException> Failure(AsyncReply reply)
    {
        try
        {
            var value = await Await(reply);
            throw new Xunit.Sdk.XunitException($"Expected a failure, got {value}.");
        }
        catch (AsyncException ex)
        {
            return ex;
        }
    }

    /// <summary>Whether a reply has settled, either way.</summary>
    static bool Settled(AsyncReply reply) => reply.Ready || reply.Failed;

    /// <summary>A float tensor of <paramref name="shape"/> whose element i is i.</summary>
    static Tensor<float> Counting(params int[] shape)
    {
        var length = 1;
        foreach (var size in shape)
            length *= size;

        return new Tensor<float>(Enumerable.Range(0, length).Select(i => (float)i).ToArray(), shape);
    }

    static float[] Floats(object tensor) => ((Tensor<float>)tensor).ToArray();

    static float[] Range(int start, int count) => Enumerable.Range(start, count).Select(i => (float)i).ToArray();

    /// <summary>A handle on the client for a lease the node owns.</summary>
    static TensorLease HoldOnClient(Pair pair, uint id, Tensor tensor, LeaseKind kind = LeaseKind.Result)
        => pair.ClientLeases.CreateHandle(new LeaseRef(id, TensorHead.Of(tensor)), kind);

    /// <summary>A raw <c>GetLeaseRegion</c> from the client.</summary>
    static AsyncReply ReadRaw(Pair pair, uint leaseId, int[] offset, int[] size)
        => pair.Client.SendComposedRequest(EpPacketRequest.GetLeaseRegion,
            Leases.ComposeLeaseRegionRequest(leaseId, offset, size, pair.Client)).Reply;

    static Tensor RegionOf(object? reply) => Leases.ReadRegionReply(reply).Value;

    /// <summary>Replaces what the node's socket reports as unsent; the guard's bound is 1024 bytes (half: 512).</summary>
    static StrongBox<long> FakeUnsent(Pair pair, long bound = 1024)
    {
        var unsent = new StrongBox<long>(0);
        EpConnection.LeaseDrainPollMilliseconds = 10;
        pair.Server.StateDeliveryBound = bound;
        pair.Server.LeaseUnsentBytesOverride = () => Interlocked.Read(ref unsent.Value);
        return unsent;
    }

    sealed class StrongBox<T>
    {
        public T Value;
        public StrongBox(T value) => Value = value;
    }

    static uint LastCallback(EpConnection connection)
        => unchecked((uint)(int)typeof(EpConnection)
            .GetField("_callbackCounter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection)!);

    static void SetLastCallback(EpConnection connection, uint callback)
        => typeof(EpConnection)
            .GetField("_callbackCounter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, unchecked((int)callback));

    // ---- lease ids ----

    [Fact]
    public async Task LeaseIds_AreAllocatedByTheRoleOnTheConnection()
    {
        await using var pair = await StartPair();
        var tensor = Counting(2, 3);

        Assert.Equal(new uint[] { 1, 3 }, pair.ServerLeases.RegisterOwnedLeases(new object[] { tensor, tensor }, LeaseOwnership.Result));
        Assert.Equal(new uint[] { 2, 4 }, pair.ClientLeases.RegisterOwnedLeases(new object[] { tensor, tensor }, LeaseOwnership.OfCall(new object())));
    }

    [Fact]
    public async Task LeaseIds_CountUpBy2_WrapWithinTheirParity_SkipLiveIds_AndNeverGive0()
    {
        await using var pair = await StartPair();
        var tensor = Counting(1);

        Assert.Equal(1u, pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result));

        // 0xFFFFFFFF, then the start of the parity again, where 1 is live.
        pair.ServerLeases.NextId = 0xFFFF_FFFF;
        Assert.Equal(new uint[] { 0xFFFF_FFFF, 3 }, pair.ServerLeases.RegisterOwnedLeases(new object[] { tensor, tensor }, LeaseOwnership.Result));

        pair.ClientLeases.NextId = 0xFFFF_FFFE;
        Assert.Equal(new uint[] { 0xFFFF_FFFE, 2 }, pair.ClientLeases.RegisterOwnedLeases(new object[] { tensor, tensor }, LeaseOwnership.Result));
    }

    [Fact]
    public async Task LeaseTables_AreEmptyAfterAClose()
    {
        await using var pair = await StartPair();
        var tensor = Counting(4);

        pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        HoldOnClient(pair, 1, tensor);
        Assert.Equal(1, pair.ServerLeases.OwnedCount);
        Assert.Equal(1, pair.ClientLeases.HeldCount);
        Assert.Equal(16, pair.ServerLeases.OwnedResultBytes);

        pair.Client.Close();
        await WaitUntil(() => pair.ServerLeases.OwnedCount == 0, "the node to clear its table");
        Assert.Equal(0, pair.ClientLeases.HeldCount);
        Assert.Equal(0, pair.ServerLeases.OwnedResultBytes);
        Assert.Equal(0, pair.ServerLeases.CountedLeases);
    }

    // ---- GetLeaseRegion ----

    [Fact]
    public async Task GetLeaseRegion_ReadsARegion_TheWholeTensorInChunks_AndReportsProgress()
    {
        await using var pair = await StartPair();
        pair.Client.TensorChunkSize = 32;
        var tensor = Counting(8, 4); // 128 bytes: four chunks of two rows
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var handle = HoldOnClient(pair, id, tensor);

        var typed = Assert.IsType<TensorLease<float>>(handle);
        Assert.Equal(1u, handle.LeaseId);
        Assert.Equal("Tensor<Float32>[8,4]", handle.Head.ToString());
        Assert.Same(pair.Client, handle.Connection);
        Assert.Equal("Lease 1: Tensor<Float32>[8,4]", handle.ToString());

        Assert.Equal(new float[] { 5, 6, 9, 10 }, Floats(await Await(handle.GetRegion(new[] { 1, 1 }, new[] { 2, 2 }))));

        // A box that spans several chunks is read in pieces into one tensor.
        Assert.Equal(Range(4, 20), Floats(await Await(typed.GetRegion(new[] { 1, 0 }, new[] { 5, 4 }))));

        var progress = new List<(long Done, long Total)>();
        var loaded = await Await(typed.Load((done, total) =>
        {
            lock (progress)
                progress.Add((done, total));
        }));

        Assert.Equal(tensor.ToArray(), loaded.ToArray());
        Assert.Equal(new (long, long)[] { (32, 128), (64, 128), (96, 128), (128, 128) }, progress);
        Assert.True(handle.IsLoaded);
        Assert.Same(loaded, await Await(handle.Load()));

        // Answered from the copy: no read leaves.
        Assert.Equal(new float[] { 31 }, Floats(await Await(handle.GetRegion(new[] { 7, 3 }, new[] { 1, 1 }))));
        Assert.Equal(0, pair.ClientLeases.OutstandingReads);
    }

    [Fact]
    public async Task GetLeaseRegion_RefusesAnIdThatIsNoLiveLeaseOfTheNode()
    {
        await using var pair = await StartPair();
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(2, 3), LeaseOwnership.Result);

        // Never held, of the other parity, 0.
        foreach (var leaseId in new uint[] { 5, 2, 0 })
        {
            var error = await Failure(ReadRaw(pair, leaseId, new[] { 0, 0 }, new[] { 1, 1 }));
            Assert.Equal(ErrorType.Management, error.Type);
            Assert.Equal(ExceptionCode.LeaseNotFound, error.Code);
            Assert.Equal($"Lease {leaseId} is not held on this connection.", error.Message);
        }

        // Ended.
        pair.ServerLeases.EndOwnedLeases(new[] { id });
        Assert.Equal(ExceptionCode.LeaseNotFound, (await Failure(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 1, 1 }))).Code);
    }

    [Fact]
    public async Task GetLeaseRegion_RefusesARegionOutsideTheShape_WithTheMessageOfTheDocument()
    {
        await using var pair = await StartPair();
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(2, 3), LeaseOwnership.Result);

        var error = await Failure(ReadRaw(pair, id, new[] { 1, 0 }, new[] { 1, 4 }));
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.RuntimeException, error.Code);
        Assert.Equal("Lease 1 is Tensor<Float32>[2,3] and has no region of size [1,4] at offset [1,0].", error.Message);
    }

    [Fact]
    public async Task GetLeaseRegion_AnswersAnEmptyRegionWithAgeAndATensorOfNoElements()
    {
        await using var pair = await StartPair();
        var tensor = Counting(8, 4);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);

        // A size of 0 in a dimension fits at any offset up to the end of that dimension.
        foreach (var (offset, size) in new[]
        {
            (new[] { 1, 1 }, new[] { 0, 2 }),
            (new[] { 1, 1 }, new[] { 2, 0 }),
            (new[] { 8, 4 }, new[] { 0, 0 }),
        })
        {
            var reply = await Await(ReadRaw(pair, id, offset, size));
            var (age, value) = Leases.ReadRegionReply(reply);
            Assert.Equal(0ul, age);
            Assert.IsType<Tensor<float>>(value);
            Assert.Equal(size, value.Shape);
            Assert.Equal(0, value.Length);
        }

        var past = await Failure(ReadRaw(pair, id, new[] { 9, 0 }, new[] { 0, 4 }));
        Assert.Equal(ErrorType.Exception, past.Type);
        Assert.Equal(ExceptionCode.RuntimeException, past.Code);
        Assert.Equal("Lease 1 is Tensor<Float32>[8,4] and has no region of size [0,4] at offset [9,0].", past.Message);

        // Through the handle, too.
        var handle = HoldOnClient(pair, id, tensor);
        Assert.Equal(new[] { 0, 4 }, (await Await(handle.GetRegion(new[] { 8, 0 }, new[] { 0, 4 }))).Shape);
    }

    [Fact]
    public async Task GetLeaseRegion_RefusesARegionAboveTheOwnersOwnBound_BeforeCopying()
    {
        await using var pair = await StartPair();
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(8, 8), LeaseOwnership.Result); // 256 bytes
        var parser = pair.Cluster.ServerWarehouse.Configuration.Parser;

        parser.MaximumAllocationSize = 128;
        var error = await Failure(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 8, 8 }));
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Equal("A region of 256 bytes is above the 128 bytes this side sends in one read.", error.Message);

        // Half of the packet limit bounds it too.
        parser.MaximumAllocationSize = 0;
        parser.MaximumPacketSize = 200;
        Assert.Equal(ExceptionCode.ParserLimitExceeded, (await Failure(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 8, 8 }))).Code);
        Assert.Equal(24, RegionOf(await Await(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 3, 8 }))).Length);
    }

    [Fact]
    public async Task GetLeaseRegion_RefusesARegionTheHoldersLimitsRefuse()
    {
        await using var pair = await StartPair(client: configuration => configuration.Parser.MaximumAllocationSize = 16 * 1024);
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(64, 128), LeaseOwnership.Result); // 32 KiB

        var error = await Failure(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 64, 128 }));
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Equal("A region of 32768 bytes is above the peer's allocation limit of 16384 bytes.", error.Message);
    }

    [Fact]
    public async Task GetLeaseRegion_AnswersARequestItCannotReadWithParseError()
    {
        await using var pair = await StartPair();

        var error = await Failure(pair.Client.SendComposedRequest(EpPacketRequest.GetLeaseRegion,
            Codec.Compose("lease", pair.Cluster.ClientWarehouse, pair.Client)).Reply);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParseError, error.Code);
        Assert.True(pair.Client.IsConnected);
    }

    [Fact]
    public async Task GetLeaseRegion_AnswersAReplyTheSocketRefusesWithGeneralFailure_NeverDroppingIt()
    {
        await using var pair = await StartPair();
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(8, 8), LeaseOwnership.Result); // 256 bytes
        var socket = Assert.IsType<TcpSocket>(pair.Server.Socket);
        var bound = socket.MaximumPendingSendBytes;

        try
        {
            socket.MaximumPendingSendBytes = 160;

            var error = await Failure(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 8, 8 }));
            Assert.Equal(ErrorType.Exception, error.Type);
            Assert.Equal(ExceptionCode.GeneralFailure, error.Code);
            Assert.Equal("The socket send queue exceeded its 160-byte limit.", error.Message);

            // The lease is still served.
            Assert.Equal(new float[] { 0 }, Floats(RegionOf(await Await(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 1, 1 })))));
        }
        finally
        {
            socket.MaximumPendingSendBytes = bound;
        }
    }

    [Fact]
    public async Task GetLeaseRegion_IsKeyedByTheWireCallbackId_Past2To32Requests()
    {
        await using var pair = await StartPair();
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(2, 3), LeaseOwnership.Result);
        SetLastCallback(pair.Client, uint.MaxValue - 1);

        var last = RegionOf(await Await(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 1, 1 })));
        Assert.Equal(uint.MaxValue, LastCallback(pair.Client));
        var wrapped = RegionOf(await Await(ReadRaw(pair, id, new[] { 1, 2 }, new[] { 1, 1 })));
        Assert.Equal(0u, LastCallback(pair.Client));

        Assert.Equal(new float[] { 0 }, Floats(last));
        Assert.Equal(new float[] { 5 }, Floats(wrapped));
    }

    [Fact]
    public async Task GetLeaseRegion_IsServedAtTheConnectionLevelByTheClient()
    {
        await using var pair = await StartPair();
        var tensor = Counting(3, 2);

        // An argument lease of the client, read by the node: the client serves it.
        var id = pair.ClientLeases.RegisterOwnedLease(tensor, LeaseOwnership.OfCall(new object()));
        Assert.Equal(2u, id);

        var handle = pair.ServerLeases.CreateHandle(new LeaseRef(id, TensorHead.Of(tensor)), LeaseKind.Argument);
        Assert.Equal(tensor.ToArray(), Floats(await Await(handle.Load())));
    }

    // ---- the sender guard ----

    [Fact]
    public async Task TheGuard_HoldsAReplyWhileTheUnsentBytesAndTheReplyPassHalfTheSocketsBound()
    {
        await using var pair = await StartPair();
        var unsent = FakeUnsent(pair);
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(8, 8), LeaseOwnership.Result);

        unsent.Value = 400; // 400 + 256 > 512
        var waiting = ReadRaw(pair, id, new[] { 0, 0 }, new[] { 8, 8 });
        await WaitUntil(() => pair.ServerLeases.WaitingReads == 1, "the read to wait");

        // The packet reader is not blocked: a read that needs no copy is answered meanwhile.
        Assert.Equal(ExceptionCode.LeaseNotFound, (await Failure(ReadRaw(pair, 9, new[] { 0, 0 }, new[] { 1, 1 }))).Code);
        await Task.Delay(50);
        Assert.False(Settled(waiting));

        unsent.Value = 100; // 100 + 256 <= 512
        Assert.Equal(Counting(8, 8).ToArray(), Floats(RegionOf(await Await(waiting))));
        Assert.Equal(0, pair.ServerLeases.WaitingReads);
    }

    [Fact]
    public void TheGuard_ReadsAWebSocketsUnsentBytesFromTheSocketItsFramesAreWrittenTo()
    {
        // A server's end of a WebSocket: its frames are queued whole on the TCP socket below.
        var tcp = new TcpSocket { MaximumPendingSendBytes = 4096 };
        var bounded = Assert.IsAssignableFrom<IBoundedSendSocket>(new WSocket(tcp));

        Assert.Equal(4096, bounded.MaximumPendingSendBytes);
        Assert.Equal(0, bounded.PendingSendBytes);
    }

    [Fact]
    public async Task TheGuard_HasTheSocketsBound_OnTheEndOfAConnectionAcceptedOverWebSocket()
    {
        await using var cluster = await IntegrationCluster.StartAsync(
            async warehouse => await warehouse.Put("sys/lease-node", new LeaseWireNode()),
            useWebSocket: true).WaitAsync(Timeout);
        await WaitUntil(() => cluster.Server.Connections.Count == 1
            && cluster.Server.Connections.First().IsLeaseSessionOpen, "the node's end");
        var server = cluster.Server.Connections.First();

        Assert.IsType<WSocket>(server.Socket);
        Assert.Equal(8 * 1024 * 1024, server.LeaseGuardBound);
        Assert.Equal(0, server.LeaseUnsentBytes);
    }

    [Fact]
    public async Task TheGuard_QueuesOneReplyAloneOnASocketWithNothingUnsent_WhateverItsSize()
    {
        await using var pair = await StartPair();
        FakeUnsent(pair, bound: 64); // half of it is below the reply
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(8, 8), LeaseOwnership.Result);

        Assert.Equal(new[] { 8, 8 }, RegionOf(await Await(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 8, 8 }))).Shape);
    }

    [Fact]
    public async Task TheGuard_AnswersRateLimitExceededPastMaximumPendingLeaseReads_AndServesWaitingReadsInOrder()
    {
        await using var pair = await StartPair();
        var unsent = FakeUnsent(pair);
        pair.Server.MaximumPendingLeaseReads = 2;
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(8, 8), LeaseOwnership.Result);

        unsent.Value = 1000;
        var first = ReadRaw(pair, id, new[] { 0, 0 }, new[] { 1, 8 });
        var second = ReadRaw(pair, id, new[] { 1, 0 }, new[] { 1, 8 });
        await WaitUntil(() => pair.ServerLeases.WaitingReads == 2, "two reads to wait");

        var refused = await Failure(ReadRaw(pair, id, new[] { 2, 0 }, new[] { 1, 8 }));
        Assert.Equal(ErrorType.Management, refused.Type);
        Assert.Equal(ExceptionCode.RateLimitExceeded, refused.Code);
        Assert.Equal("2 lease reads of this connection are waiting already.", refused.Message);

        var order = new List<int>();
        _ = first.Then(_ => { lock (order) order.Add(1); });
        _ = second.Then(_ => { lock (order) order.Add(2); });

        unsent.Value = 0;
        await Await(first);
        await Await(second);

        // A reply can be awaited before its callbacks have run.
        await WaitUntil(() => { lock (order) return order.Count == 2; }, "both callbacks");
        Assert.Equal(new[] { 1, 2 }, order);
    }

    [Fact]
    public async Task TheGuard_AnswersLeaseNotFoundToAWaitingReadWhoseLeaseEndedMeanwhile()
    {
        await using var pair = await StartPair();
        var unsent = FakeUnsent(pair);
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(8, 8), LeaseOwnership.Result);

        unsent.Value = 1000;
        var waiting = ReadRaw(pair, id, new[] { 0, 0 }, new[] { 8, 8 });
        await WaitUntil(() => pair.ServerLeases.WaitingReads == 1, "the read to wait");
        pair.ServerLeases.EndOwnedLeases(new[] { id });

        unsent.Value = 0;
        Assert.Equal(ExceptionCode.LeaseNotFound, (await Failure(waiting)).Code);
    }

    // ---- loads ----

    [Fact]
    public async Task Loads_ShareOneReadWindowPerConnection_BetweenEveryLoadAndHandleRead()
    {
        await using var pair = await StartPair();
        pair.Client.LeaseReadWindow = 2;
        pair.Client.TensorChunkSize = 64;

        var a = Counting(16, 16);
        var b = Counting(12, 16);
        var ids = pair.ServerLeases.RegisterOwnedLeases(new object[] { a, b }, LeaseOwnership.Result);
        var handleA = HoldOnClient(pair, ids[0], a);
        var handleB = HoldOnClient(pair, ids[1], b);

        var reads = 0;
        var most = 0;
        pair.ClientLeases.ReadIssued = outstanding =>
        {
            reads++;
            most = Math.Max(most, outstanding);
        };

        var loadA = handleA.Load();
        var loadB = handleB.Load();
        var region = handleB.GetRegion(new[] { 2, 0 }, new[] { 4, 16 });

        Assert.Equal(a.ToArray(), Floats(await Await(loadA)));
        Assert.Equal(b.ToArray(), Floats(await Await(loadB)));
        Assert.Equal(b.ToArray().Skip(32).Take(64).ToArray(), Floats(await Await(region)));
        Assert.Equal(16 + 12 + 4, reads);
        Assert.Equal(2, most);
    }

    [Fact]
    public async Task Loads_FailWithTimeoutWhenAReadStalls_LeaveThePendingTable_AndIgnoreLateReplies()
    {
        await using var pair = await StartPair();
        pair.Client.LeaseStallTimeout = TimeSpan.FromMilliseconds(100);
        pair.Client.TensorChunkSize = 64;
        var tensor = Counting(8, 16);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var handle = HoldOnClient(pair, id, tensor);

        // The node answers late: after the holder gave up.
        pair.ServerLeases.ServeReadDelay = TimeSpan.FromMilliseconds(250);

        var error = await Failure(handle.Load());
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.Timeout, error.Code);
        Assert.Equal("A read of lease 1 had no reply for 100 ms.", error.Message);
        Assert.Equal(0, pair.ClientLeases.OutstandingReads);
        Assert.Equal(0, pair.Client.GetRuntimeMetrics().PendingRequests);

        await Task.Delay(300); // the late replies arrive and are ignored
        pair.ServerLeases.ServeReadDelay = TimeSpan.Zero;
        Assert.Equal(tensor.ToArray(), Floats(await Await(handle.Load())));
        Assert.True(pair.Client.IsConnected);
    }

    [Fact]
    public async Task Loads_FailWithTransferFailedWhenAReplyHasAnAgeOtherThan0()
    {
        await using var pair = await StartPair();
        var tensor = Counting(2, 3);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        pair.ServerLeases.ServeReadAge = 5;

        var error = await Failure(HoldOnClient(pair, id, tensor).Load());
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("Lease 1 was answered with age 5; a lease has one revision, 0.", error.Message);
    }

    [Fact]
    public async Task Loads_FailWithTransferFailedWhenAReadFails()
    {
        await using var pair = await StartPair();
        var handle = HoldOnClient(pair, 7, Counting(2, 3)); // the node owns no lease 7

        var error = await Failure(handle.Load());
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("Lease 7 could not be read: Lease 7 is not held on this connection.", error.Message);
    }

    [Fact]
    public async Task Reads_RefuseARegionOutsideTheHeadLocally()
    {
        await using var pair = await StartPair();
        var handle = HoldOnClient(pair, 1, Counting(2, 3));

        Assert.Equal("Lease 1 is Tensor<Float32>[2,3] and has no region of size [3,3] at offset [0,0].",
            (await Failure(handle.GetRegion(new[] { 0, 0 }, new[] { 3, 3 }))).Message);
    }

    // ---- LeaseEnded ----

    [Fact]
    public async Task LeaseEnded_FromTheOwner_FailsALoadInProgressWithTransferFailed()
    {
        await using var pair = await StartPair();
        var unsent = FakeUnsent(pair);
        var tensor = Counting(8, 8);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var handle = HoldOnClient(pair, id, tensor);

        unsent.Value = 1000;
        var load = handle.Load();
        await WaitUntil(() => pair.ServerLeases.WaitingReads > 0, "the reads to wait");
        pair.ServerLeases.EndOwnedLeases(new[] { id }, notify: true);

        var error = await Failure(load);
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("Lease 1 ended (released).", error.Message);
        Assert.True(handle.IsEnded);
        Assert.Null(handle.EndCode);
        Assert.Equal(0, pair.ClientLeases.OutstandingReads);

        unsent.Value = 0;
        await Task.Delay(50);
        Assert.Equal(0, pair.Client.GetRuntimeMetrics().PendingRequests);
    }

    [Fact]
    public async Task LeaseEnded_FromTheHolder_ReleasesTheOwnersLease()
    {
        await using var pair = await StartPair();
        var tensor = Counting(2, 3);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        Assert.Equal(24, pair.ServerLeases.OwnedResultBytes);
        var handle = HoldOnClient(pair, id, tensor);

        handle.Release();
        Assert.True(handle.IsReleased);
        await WaitUntil(() => pair.ServerLeases.OwnedCount == 0, "the release");
        Assert.Equal(0, pair.ServerLeases.OwnedResultBytes);

        handle.Dispose(); // once
        var error = await Failure(handle.Load());
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("Lease 1 was released.", error.Message);
    }

    [Fact]
    public async Task LeaseEnded_FromTheHolder_EndsAnArgumentLeaseToo_AWaitingReadAndALaterOneAreLeaseNotFound()
    {
        await using var pair = await StartPair();
        var unsent = FakeUnsent(pair);
        var call = new object();
        var id = pair.ServerLeases.RegisterOwnedLease(Counting(8, 8), LeaseOwnership.OfCall(call));

        // The holder is still reading the lease when it releases it.
        unsent.Value = 1000;
        var waiting = ReadRaw(pair, id, new[] { 0, 0 }, new[] { 8, 8 });
        await WaitUntil(() => pair.ServerLeases.WaitingReads == 1, "the read to wait");
        pair.ClientLeases.ReleaseIds(new[] { id });
        await WaitUntil(() => !pair.ServerLeases.OwnsLease(id), "the owner to end the lease");
        Assert.Equal(0, pair.ServerLeases.OwnedCount);

        unsent.Value = 0;
        var error = await Failure(waiting);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.LeaseNotFound, error.Code);
        Assert.Equal($"Lease {id} is not held on this connection.", error.Message);

        var later = await Failure(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 1, 1 }));
        Assert.Equal(ErrorType.Management, later.Type);
        Assert.Equal(ExceptionCode.LeaseNotFound, later.Code);
        Assert.Equal(0, pair.ServerLeases.WaitingReads);

        // The call the lease belonged to goes on, and ends with nothing left to end.
        Assert.True(pair.Server.IsConnected);
        Assert.Empty(pair.ServerLeases.EndCallLeases(call));
    }

    [Fact]
    public async Task LeaseEnded_IsNotSentForAnArgumentHandle_WhichEndsWithItsCall()
    {
        await using var pair = await StartPair();
        var tensor = Counting(2, 3);
        var call = new object();
        var id = pair.ClientLeases.RegisterOwnedLease(tensor, LeaseOwnership.OfCall(call));
        var handle = pair.ServerLeases.CreateHandle(new LeaseRef(id, TensorHead.Of(tensor)), LeaseKind.Argument);

        handle.Release();
        await Task.Delay(100);
        Assert.True(pair.ClientLeases.OwnsLease(id));

        Assert.Equal(new[] { id }, pair.ClientLeases.EndCallLeases(call));
        Assert.False(pair.ClientLeases.OwnsLease(id));
    }

    [Fact]
    public async Task LeaseEnded_IsSentWhenTheCallerGivesUp_EndingTheNodesHandles()
    {
        await using var pair = await StartPair();
        var tensor = Counting(2, 3);
        var call = new object();
        var id = pair.ClientLeases.RegisterOwnedLease(tensor, LeaseOwnership.OfCall(call));
        var handle = pair.ServerLeases.CreateHandle(new LeaseRef(id, TensorHead.Of(tensor)), LeaseKind.Argument);

        pair.ClientLeases.EndCallLeases(call, giveUp: true);
        await WaitUntil(() => handle.IsEnded, "the node to see the end");
        Assert.Null(handle.EndCode);
        Assert.Equal(ExceptionCode.TransferFailed, (await Failure(handle.GetRegion(new[] { 0, 0 }, new[] { 1, 1 }))).Code);
    }

    [Fact]
    public async Task LeaseEnded_IgnoresIdsItDoesNotKnow_AndANotificationItCannotRead()
    {
        await using var pair = await StartPair();
        var tensor = Counting(2, 3);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var handle = HoldOnClient(pair, id, tensor);

        void Send(byte[] value) => pair.Client.SendComposedNotification(EpPacketNotification.LeaseEnded, value);

        Send(Leases.ComposeLeaseEnded(new uint[] { 99, 100 }, null, pair.Client)); // 99: the node's parity, not live; 100: the client's own
        Send(Leases.ComposeLeaseEnded(new uint[] { 5 }, 1234, pair.Client)); // an unknown code
        Send(new byte[] { 0x4a, 0x01, 0x00 }); // not [Leases, Code]

        await Task.Delay(100);
        Assert.True(pair.Client.IsConnected);
        Assert.Equal(1, pair.ServerLeases.OwnedCount);
        Assert.Equal(tensor.ToArray(), Floats(await Await(handle.Load())));
    }

    [Fact]
    public async Task LeaseEnded_KeepsAnUnknownCodeAsItsNumber()
    {
        await using var pair = await StartPair();
        var tensor = Counting(2, 3);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var handle = HoldOnClient(pair, id, tensor);

        pair.ServerLeases.EndOwnedLeases(new[] { id }, code: 1234);
        await WaitUntil(() => handle.IsEnded, "the end");
        Assert.Equal((ushort)1234, handle.EndCode);
        Assert.Equal("Lease 1 ended (1234).", (await Failure(handle.Load())).Message);
    }

    // ---- idle deadlines ----

    [Fact]
    public async Task IdleDeadlines_EndAResultLeaseNobodyReads_WithLeaseEndedTimeout()
    {
        await using var pair = await StartPair();
        pair.Server.LeaseIdleTimeout = TimeSpan.FromMilliseconds(100);
        var tensor = Counting(2, 3);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var handle = HoldOnClient(pair, id, tensor);

        await WaitUntil(() => handle.IsEnded, "the idle timeout");
        Assert.Equal((ushort)ExceptionCode.Timeout, handle.EndCode);
        Assert.Equal(0, pair.ServerLeases.OwnedCount);

        var error = await Failure(handle.Load());
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("Lease 1 ended (Timeout).", error.Message);
    }

    [Fact]
    public async Task IdleDeadlines_StartAgainWithEachReadReply_AndStopWhileAReadWaitsOrACallNamesTheLease()
    {
        await using var pair = await StartPair();
        var unsent = FakeUnsent(pair);
        pair.Server.LeaseIdleTimeout = TimeSpan.FromMilliseconds(150);
        var tensor = Counting(8, 8);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);

        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(75);
            await Await(ReadRaw(pair, id, new[] { i, 0 }, new[] { 1, 8 }));
        }

        Assert.True(pair.ServerLeases.OwnsLease(id));

        // A read waiting behind the guard keeps it.
        unsent.Value = 1000;
        var waiting = ReadRaw(pair, id, new[] { 0, 0 }, new[] { 8, 8 });
        await Task.Delay(250);
        Assert.True(pair.ServerLeases.OwnsLease(id));
        unsent.Value = 0;
        await Await(waiting);

        // So does a call in progress that names it as a return to owner.
        var done = pair.ServerLeases.NameInCall(new[] { id });
        // The lease serves the copy made when it was registered (`LeaseCopies` `Results`).
        Assert.Equal(tensor.ToArray(), Floats(pair.ServerLeases.ResolveReturned(id)!));
        await Task.Delay(250);
        Assert.True(pair.ServerLeases.OwnsLease(id));

        done();
        await WaitUntil(() => !pair.ServerLeases.OwnsLease(id), "the deadline after the call");
        Assert.Null(pair.ServerLeases.ResolveReturned(id));
    }

    [Fact]
    public async Task IdleDeadlines_DoNotApplyToArgumentLeases()
    {
        await using var pair = await StartPair();
        pair.Client.LeaseIdleTimeout = TimeSpan.FromMilliseconds(50);
        var id = pair.ClientLeases.RegisterOwnedLease(Counting(2), LeaseOwnership.OfCall(new object()));

        await Task.Delay(150);
        Assert.True(pair.ClientLeases.OwnsLease(id));
    }

    // ---- owner bounds ----

    [Fact]
    public async Task OwnerBounds_RefuseResultLeasesPastMaximumLeasedBytes_MaximumLeases_AndTheWarehousesBound()
    {
        await using var pair = await StartPair();
        var leases = pair.ServerLeases;

        pair.Server.MaximumLeasedBytes = 100;
        leases.RegisterOwnedLease(Counting(16), LeaseOwnership.Result); // 64 bytes
        var bytes = Assert.Throws<RemoteParserLimitException>(() =>
            leases.RegisterOwnedLeases(new object[] { Counting(4), Counting(8) }, LeaseOwnership.Result));
        Assert.Equal("Leasing 48 more bytes would take the result leases of this connection past MaximumLeasedBytes (100).", bytes.Message);
        Assert.Equal(1, leases.OwnedCount); // none of the two

        pair.Server.MaximumLeasedBytes = 0;
        pair.Server.MaximumLeases = 2;
        leases.RegisterOwnedLease(Counting(1), LeaseOwnership.Result);
        var count = Assert.Throws<RemoteParserLimitException>(() => leases.RegisterOwnedLease(Counting(1), LeaseOwnership.Result));
        Assert.Equal("1 more lease would take the connection past MaximumLeases (2).", count.Message);

        // An argument lease counts against neither.
        leases.RegisterOwnedLease(Counting(1000), LeaseOwnership.OfCall(new object()));
        Assert.Equal(68, leases.OwnedResultBytes);

        pair.Server.MaximumLeases = 0;
        pair.Cluster.ServerWarehouse.Configuration.MaximumLeasedBytes = 80;
        var process = Assert.Throws<RemoteParserLimitException>(() => leases.RegisterOwnedLease(Counting(4), LeaseOwnership.Result));
        Assert.Equal("Leasing 16 more bytes would take the result leases of this process past MaximumLeasedBytes (80).", process.Message);
        Assert.Equal(68, pair.Cluster.ServerWarehouse.Configuration.LeasedBytes);
    }

    [Fact]
    public async Task OwnerBounds_CopyAResultLeaseWhenItIsRegistered_UnlessLeaseCopiesIsNone()
    {
        await using var pair = await StartPair();
        Assert.Equal(LeaseCopies.Results, pair.Server.LeaseCopies);

        // The default: a lease is a snapshot of the tensor as it was when it was registered.
        var tensor = Counting(2, 3);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);

        tensor.Span.Fill(-1);
        Assert.Equal(new float[] { 0, 1, 2, 3, 4, 5 }, Floats(RegionOf(await Await(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 2, 3 })))));

        // A node that gets its own lease back is given the copy, which is what the lease serves.
        var returned = Assert.IsType<Tensor<float>>(pair.ServerLeases.ResolveReturned(id));
        Assert.NotSame(tensor, returned);
        Assert.Equal(new float[] { 0, 1, 2, 3, 4, 5 }, returned.ToArray());

        // The copy counts as the reference did.
        Assert.Equal(24, pair.ServerLeases.OwnedResultBytes);

        // None is the operator's statement that nothing changes a returned tensor: by reference.
        pair.Server.LeaseCopies = LeaseCopies.None;
        var kept = Counting(2, 3);
        var byReference = pair.ServerLeases.RegisterOwnedLease(kept, LeaseOwnership.Result);
        Assert.Same(kept, pair.ServerLeases.ResolveReturned(byReference));

        kept.Span.Fill(-1);
        Assert.Equal(new float[] { -1, -1, -1, -1, -1, -1 },
            Floats(RegionOf(await Await(ReadRaw(pair, byReference, new[] { 0, 0 }, new[] { 2, 3 })))));
    }

    [Fact]
    public async Task OwnerBounds_CopyAnArgumentLeaseOnlyWhenLeaseCopiesIsAll_AndARaggedValueWhole()
    {
        await using var pair = await StartPair();
        var leases = pair.ServerLeases;

        // Whether the lease of a tensor serves that tensor itself.
        bool ByReference(Tensor tensor, LeaseOwnership ownership)
        {
            var id = leases.RegisterOwnedLease(tensor, ownership);
            var served = ReferenceEquals(tensor, Assert.Single(leases.OwnedTensors));
            leases.EndOwnedLeases(new[] { id });
            return served;
        }

        var call = LeaseOwnership.OfCall(new object());

        Assert.True(ByReference(Counting(2, 3), call));
        Assert.False(ByReference(Counting(2, 3), LeaseOwnership.Result));

        pair.Server.LeaseCopies = LeaseCopies.All;
        Assert.False(ByReference(Counting(2, 3), call));
        Assert.False(ByReference(Counting(2, 3), LeaseOwnership.Result));

        pair.Server.LeaseCopies = LeaseCopies.None;
        Assert.True(ByReference(Counting(2, 3), call));
        Assert.True(ByReference(Counting(2, 3), LeaseOwnership.Result));

        // A ragged result is copied whole, offsets and elements; a ragged argument is not.
        pair.Server.LeaseCopies = LeaseCopies.Results;
        var ragged = RaggedTensor<float>.FromRows(new float[] { 1 }, new float[] { 2, 3 });
        var raggedResult = leases.RegisterOwnedLease(ragged, LeaseOwnership.Result);
        Assert.NotSame(ragged.Values, Assert.Single(leases.OwnedTensors));
        Assert.NotSame(ragged, leases.ResolveReturned(raggedResult));
        leases.EndOwnedLeases(new[] { raggedResult });

        leases.RegisterOwnedLease(ragged, call);
        Assert.Same(ragged.Values, Assert.Single(leases.OwnedTensors));
    }

    [Fact]
    public async Task OwnerBounds_LeaseARectangularArrayAsItsContiguousCopy()
    {
        await using var pair = await StartPair();
        var array = new float[,] { { 1, 2, 3 }, { 4, 5, 6 } };
        var id = pair.ServerLeases.RegisterOwnedLease(array, LeaseOwnership.Result);

        array[0, 0] = -1;
        Assert.Equal("Lease 1: Tensor<Float32>[2,3]", pair.ServerLeases.OwnedLeaseRef(id).ToString());
        Assert.Equal(new float[] { 1, 2, 3, 4, 5, 6 }, Floats(RegionOf(await Await(ReadRaw(pair, id, new[] { 0, 0 }, new[] { 2, 3 })))));
        Assert.Equal(24, pair.ServerLeases.OwnedResultBytes);
    }

    [Fact]
    public async Task OwnerBounds_RegisterAllOfAMessagesLeasesOrNone()
    {
        await using var pair = await StartPair();
        var leases = pair.ServerLeases;
        var configuration = pair.Cluster.ServerWarehouse.Configuration;
        configuration.MaximumLeasedBytes = 1024;

        // A source that cannot be leased: nothing is registered.
        Assert.Throws<ArgumentException>(() => leases.RegisterOwnedLeases(new object[] { Counting(4, 4), "not a tensor" }, LeaseOwnership.Result));
        Assert.Equal(0, leases.OwnedCount);

        // An id that cannot be given after the first was: the first is taken back.
        var given = 0;
        leases.AllocateIdOverride = () =>
        {
            if (given++ == 1)
                throw new InvalidOperationException("Every lease id of this side is live.");
            return leases.AllocateIdCore();
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            leases.RegisterOwnedLeases(new object[] { Counting(4, 4), Counting(8, 8) }, LeaseOwnership.Result));
        Assert.Equal("Every lease id of this side is live.", error.Message);
        Assert.Equal(0, leases.OwnedCount);
        Assert.Equal(0, leases.OwnedResultBytes);
        Assert.Equal(0, leases.CountedLeases);

        // Its bytes left the process bound too: 1024 bytes fit again.
        leases.AllocateIdOverride = null;
        Assert.Equal(0, configuration.LeasedBytes);
        Assert.Single(leases.RegisterOwnedLeases(new object[] { Counting(16, 16) }, LeaseOwnership.Result));
    }

    [Fact]
    public async Task OwnerBounds_RefuseRegistrationOnAConnectionThatHasClosed()
    {
        await using var pair = await StartPair();
        pair.Client.Close();
        await WaitUntil(() => !pair.Server.IsConnected, "the node's close");

        var error = Assert.Throws<AsyncException>(() => pair.ServerLeases.RegisterOwnedLease(Counting(2, 3), LeaseOwnership.Result));
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("The connection has closed.", error.Message);
        Assert.Equal(0, pair.ServerLeases.OwnedCount);
    }

    // ---- loading the leased values of a call ----

    [Fact]
    public async Task LoadResult_LoadsReleasingEachLease_OrRefusesItAboveMaximumResultLoad()
    {
        await using var pair = await StartPair();
        var a = Counting(4, 4);
        var b = Counting(2, 2);

        var ids = pair.ServerLeases.RegisterOwnedLeases(new object[] { a, b }, LeaseOwnership.Result);
        var handles = new[] { HoldOnClient(pair, ids[0], a), HoldOnClient(pair, ids[1], b) };

        var tensors = await Await(pair.ClientLeases.LoadResult(handles));
        Assert.Equal(a.ToArray(), Floats(tensors[0]));
        Assert.Equal(b.ToArray(), Floats(tensors[1]));
        await WaitUntil(() => pair.ServerLeases.OwnedCount == 0, "the releases");

        pair.Client.MaximumResultLoad = 64;
        ids = pair.ServerLeases.RegisterOwnedLeases(new object[] { a, b }, LeaseOwnership.Result);
        handles = new[] { HoldOnClient(pair, ids[0], a), HoldOnClient(pair, ids[1], b) };

        var error = await Failure(pair.ClientLeases.LoadResult(handles));
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Equal("The leased result is 80 bytes, above MaximumResultLoad (64).", error.Message);
        await WaitUntil(() => pair.ServerLeases.OwnedCount == 0, "the releases");
    }

    [Fact]
    public async Task LoadResult_ReleasesTheRestWhenALoadFails()
    {
        await using var pair = await StartPair();
        var a = Counting(4, 4);
        var id = pair.ServerLeases.RegisterOwnedLease(a, LeaseOwnership.Result);
        var handles = new[] { HoldOnClient(pair, id, a), HoldOnClient(pair, 9, a) }; // the node owns no lease 9

        Assert.Equal(ExceptionCode.TransferFailed, (await Failure(pair.ClientLeases.LoadResult(handles))).Code);
        await WaitUntil(() => pair.ServerLeases.OwnedCount == 0, "the release of the other lease");
    }

    [Fact]
    public async Task LoadArguments_LoadsAfterAdmittingThemAgainstMaximumArgumentLoad()
    {
        await using var pair = await StartPair();
        var tensor = Counting(4, 4); // 64 bytes
        var call = new object();
        var id = pair.ClientLeases.RegisterOwnedLease(tensor, LeaseOwnership.OfCall(call));
        var handle = pair.ServerLeases.CreateHandle(new LeaseRef(id, TensorHead.Of(tensor)), LeaseKind.Argument);

        var loaded = await Await(pair.ServerLeases.LoadArguments(new[] { handle }));
        Assert.Equal(tensor.ToArray(), Floats(loaded.Tensors[0]));
        Assert.Equal(64, loaded.Admission.Bytes);
        Assert.Equal(64, pair.ServerLeases.AdmittedArgumentLoad);

        loaded.Admission.Release();
        pair.ServerLeases.EndHandles(new[] { handle });
        Assert.Equal(0, pair.ServerLeases.AdmittedArgumentLoad);
        Assert.True(handle.IsReleased);

        await Task.Delay(50);
        Assert.True(pair.ClientLeases.OwnsLease(id)); // nothing was sent
    }

    [Fact]
    public async Task AdmitArguments_FirstComeFirstServed_RefusingMoreThanTheBound_AndTimingOutAWait()
    {
        await using var pair = await StartPair();
        pair.Server.MaximumArgumentLoad = 150;
        pair.Server.LeaseStallTimeout = TimeSpan.FromMilliseconds(100);
        var leases = pair.ServerLeases;

        var above = await Failure(leases.AdmitArguments(151));
        Assert.Equal(ErrorType.Management, above.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, above.Code);
        Assert.Equal("The leased arguments of the call are 151 bytes, above MaximumArgumentLoad (150).", above.Message);

        var first = await Await(leases.AdmitArguments(100));
        var timeout = await Failure(leases.AdmitArguments(100));
        Assert.Equal(ErrorType.Management, timeout.Type);
        Assert.Equal(ExceptionCode.Timeout, timeout.Code);
        Assert.Equal("The call waited 100 ms for 100 bytes of argument load.", timeout.Message);

        var waiting = leases.AdmitArguments(100);
        var later = leases.AdmitArguments(10); // behind the one waiting, though it would fit
        await Task.Delay(20);
        Assert.False(Settled(later));

        first.Release();
        first.Release(); // once
        Assert.Equal(100, (await Await(waiting)).Bytes);
        Assert.Equal(10, (await Await(later)).Bytes);
        Assert.Equal(110, leases.AdmittedArgumentLoad);
    }

    /// <summary>A second client of the pair's node, and the node's end of its connection.</summary>
    static async Task<(EpConnection Client, EpConnection End)> ConnectAnother(Pair pair)
    {
        var warehouse = new Warehouse();
        warehouse.RegisterAuthenticationProvider(new TestClientAuthProvider());

        var client = await Task.Run(async () => await warehouse.Get<EpConnection>(
            $"ep://localhost:{pair.Cluster.Port}",
            new EpConnectionContext
            {
                AuthenticationMode = Esiur.Security.Authority.AuthenticationMode.InitializerIdentity,
                Identity = "tester",
                AuthenticationProtocol = Esiur.Security.Authority.Providers.PasswordAuthenticationProvider.ProtocolName,
                Domain = "test",
            })).WaitAsync(Timeout);

        await WaitUntil(() => pair.Cluster.Server.Connections.Count == 2
            && pair.Cluster.Server.Connections.All(end => end.IsLeaseSessionOpen), "the second connection");

        return (client, pair.Cluster.Server.Connections.First(end => end != pair.Server));
    }

    [Fact]
    public async Task AdmitArguments_AgainstTheProcessBoundToo_AcrossConnections_FirstComeFirstServed()
    {
        await using var pair = await StartPair();
        var (second, other) = await ConnectAnother(pair);

        try
        {
            pair.Cluster.ServerWarehouse.Configuration.MaximumArgumentLoad = 150;
            pair.Server.LeaseStallTimeout = TimeSpan.FromMilliseconds(100);
            other.LeaseStallTimeout = TimeSpan.FromMilliseconds(100);
            var a = pair.ServerLeases;
            var b = other.LeaseTables;

            // Alone above the process bound: refused at once, on any connection. Above both, the
            // connection's message.
            var above = await Failure(b.AdmitArguments(151));
            Assert.Equal(ErrorType.Management, above.Type);
            Assert.Equal(ExceptionCode.ParserLimitExceeded, above.Code);
            Assert.Equal("The leased arguments of the call are 151 bytes, above MaximumArgumentLoad of this process (150).",
                above.Message);
            other.MaximumArgumentLoad = 140;
            Assert.Equal("The leased arguments of the call are 151 bytes, above MaximumArgumentLoad (140).",
                (await Failure(b.AdmitArguments(151))).Message);
            other.MaximumArgumentLoad = 256L * 1024 * 1024;

            var first = await Await(a.AdmitArguments(100));
            Assert.Equal(100, a.ProcessArgumentLoad);
            Assert.Equal(100, b.ProcessArgumentLoad);

            // It fits its own connection and not the process: it waits, counted by its
            // connection, and times out.
            var timing = b.AdmitArguments(100);
            await Task.Delay(20);
            Assert.Equal(100, b.AdmittedArgumentLoad);
            var timeout = await Failure(timing);
            Assert.Equal(ErrorType.Management, timeout.Type);
            Assert.Equal(ExceptionCode.Timeout, timeout.Code);
            Assert.Equal("The call waited 100 ms for 100 bytes of argument load.", timeout.Message);
            Assert.Equal(0, b.AdmittedArgumentLoad);
            Assert.Equal(100, a.ProcessArgumentLoad);

            other.LeaseStallTimeout = TimeSpan.FromSeconds(30);
            pair.Server.LeaseStallTimeout = TimeSpan.FromSeconds(30);
            var waiting = b.AdmitArguments(100);
            var later = a.AdmitArguments(10); // behind the one waiting, though it would fit
            await Task.Delay(20);
            Assert.False(Settled(later));

            first.Release();
            first.Release(); // once
            Assert.Equal(100, (await Await(waiting)).Bytes);
            var small = await Await(later);
            Assert.Equal(10, small.Bytes);
            Assert.Equal(110, a.ProcessArgumentLoad);
            Assert.Equal(10, a.AdmittedArgumentLoad);
            Assert.Equal(100, b.AdmittedArgumentLoad);

            // A connection that closes gives back what the process counted for it.
            var behind = a.AdmitArguments(60);
            await Task.Delay(20);
            Assert.False(Settled(behind));
            second.Destroy();
            Assert.Equal(60, (await Await(behind)).Bytes);
            Assert.Equal(70, a.ProcessArgumentLoad);
            small.Release();
            Assert.Equal(60, a.ProcessArgumentLoad);

            // 0 is no bound.
            pair.Cluster.ServerWarehouse.Configuration.MaximumArgumentLoad = 0;
            Assert.Equal(100_000, (await Await(a.AdmitArguments(100_000))).Bytes);
        }
        finally
        {
            try { second.Destroy(); } catch { }
        }
    }

    // ---- sessions ----

    [Fact]
    public async Task Sessions_MakeEveryHandleDeadAtTheClose_EvenAfterTheSameConnectionObjectReconnects()
    {
        await using var pair = await StartPair();
        pair.Client.AutoReconnect = true;
        pair.Client.ReconnectInterval = 1;

        var tensor = Counting(2, 3);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var handle = HoldOnClient(pair, id, tensor);
        await Await(handle.Load());
        Assert.True(pair.ClientLeases.IsSessionHandle(handle));
        var token = pair.ClientLeases.SessionToken;
        Assert.True(pair.ClientLeases.IsSession(token));

        pair.Server.Destroy();
        await WaitUntil(() => handle.IsDead, "the client to see the close");
        Assert.False(pair.ClientLeases.IsSessionHandle(handle));
        Assert.False(pair.ClientLeases.IsSession(token));

        var error = await Failure(handle.Load());
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("Lease 1 belongs to a session that has closed.", error.Message);
        Assert.Equal(ExceptionCode.TransferFailed, (await Failure(handle.GetRegion(new[] { 0, 0 }, new[] { 1, 1 }))).Code);

        await WaitUntil(() => pair.Client.IsLeaseSessionOpen
            && pair.Cluster.Server.Connections.Any(c => !ReferenceEquals(c, pair.Server) && c.IsLeaseSessionOpen),
            "the new session", 10000);
        var server = pair.Cluster.Server.Connections.First(c => !ReferenceEquals(c, pair.Server));

        // The new session allocates from the start: lease 1 again, which the old handle must not end.
        Assert.Equal(1u, server.LeaseTables.RegisterOwnedLease(tensor, LeaseOwnership.Result));
        handle.Release();
        await Task.Delay(100);
        Assert.True(server.LeaseTables.OwnsLease(1));
        Assert.Equal(0, pair.ClientLeases.HeldCount);
        Assert.Throws<ArgumentException>(() => pair.ClientLeases.OwnedLeaseRef(1));
    }

    [Fact]
    public async Task Sessions_FailALoadInFlightWithTransferFailedAtTheClose()
    {
        await using var pair = await StartPair();
        var unsent = FakeUnsent(pair);
        var tensor = Counting(8, 8);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var handle = HoldOnClient(pair, id, tensor);

        unsent.Value = 1000;
        var load = handle.Load();
        await WaitUntil(() => pair.ServerLeases.WaitingReads > 0, "the reads to wait");
        pair.Client.Close();

        var error = await Failure(load);
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("Connection closed.", error.Message);
        Assert.Equal(0, pair.ClientLeases.OutstandingReads);
        await WaitUntil(() => pair.ServerLeases.OwnedCount == 0 && pair.ServerLeases.WaitingReads == 0, "the node");
    }

    // ---- forwarding leases ----

    [Fact]
    public async Task ForwardingLeases_ServeReadsFromAHandleOnAnotherConnection_AndPassItsEndOn()
    {
        // origin <- relay -> holder: the relay holds a lease of the origin and leases it on.
        await using var origin = await StartPair();
        await using var holder = await StartPair();
        var upstream = origin.Client;
        var downstream = holder.Client;

        var tensor = Counting(4, 8);
        var id = origin.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var upstreamHandle = upstream.LeaseTables.CreateHandle(new LeaseRef(id, TensorHead.Of(tensor)), LeaseKind.Result);

        var forwarded = downstream.LeaseTables.RegisterOwnedLease(upstreamHandle, LeaseOwnership.Result);
        Assert.Equal(2u, forwarded);
        Assert.Equal(0, downstream.LeaseTables.OwnedResultBytes); // a forwarding lease holds no elements
        Assert.Equal(1, downstream.LeaseTables.CountedLeases);
        var handle = holder.ServerLeases.CreateHandle(downstream.LeaseTables.OwnedLeaseRef(forwarded), LeaseKind.Result);

        Assert.Equal(new float[] { 10, 11, 12, 18, 19, 20 }, Floats(await Await(handle.GetRegion(new[] { 1, 2 }, new[] { 2, 3 }))));
        Assert.Equal(tensor.ToArray(), Floats(await Await(handle.Load())));

        // The origin ends its lease: the relay's forwarding lease ends, and the holder is told.
        origin.ServerLeases.EndOwnedLeases(new[] { id }, code: (ushort)ExceptionCode.Timeout);
        await WaitUntil(() => handle.IsEnded, "the end to reach the holder");
        Assert.Equal((ushort)ExceptionCode.Timeout, handle.EndCode);
        Assert.Equal(0, downstream.LeaseTables.OwnedCount);
        Assert.Equal(0, downstream.LeaseTables.CountedLeases);
    }

    [Fact]
    public async Task ForwardingLeases_ReleaseTheHandleTheyReadWhenTheyEnd()
    {
        await using var origin = await StartPair();
        await using var holder = await StartPair();

        var tensor = Counting(2, 2);
        var id = origin.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var upstreamHandle = origin.ClientLeases.CreateHandle(new LeaseRef(id, TensorHead.Of(tensor)), LeaseKind.Result);
        var forwarded = holder.ClientLeases.RegisterOwnedLease(upstreamHandle, LeaseOwnership.Result);
        var handle = holder.ServerLeases.CreateHandle(holder.ClientLeases.OwnedLeaseRef(forwarded), LeaseKind.Result);

        handle.Release();
        await WaitUntil(() => origin.ServerLeases.OwnedCount == 0, "the release to reach the origin");
        Assert.True(upstreamHandle.IsReleased);
    }

    [Fact]
    public async Task ForwardingLeases_EndWithTransferFailedWhenTheUpstreamConnectionCloses()
    {
        await using var origin = await StartPair();
        await using var holder = await StartPair();

        var tensor = Counting(2, 2);
        var id = origin.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var upstreamHandle = origin.ClientLeases.CreateHandle(new LeaseRef(id, TensorHead.Of(tensor)), LeaseKind.Result);
        var forwarded = holder.ClientLeases.RegisterOwnedLease(upstreamHandle, LeaseOwnership.Result);
        var handle = holder.ServerLeases.CreateHandle(holder.ClientLeases.OwnedLeaseRef(forwarded), LeaseKind.Result);

        origin.Client.Close();
        await WaitUntil(() => handle.IsEnded, "the end to reach the holder");
        Assert.Equal((ushort)ExceptionCode.TransferFailed, handle.EndCode);
        Assert.Equal(0, holder.ClientLeases.OwnedCount);
    }

    [Fact]
    public async Task ForwardingLeases_CountAgainstMaximumLeasesOfTheConnectionThatCausedThem()
    {
        await using var origin = await StartPair();
        await using var holder = await StartPair();

        var tensor = Counting(2, 2);
        var ids = origin.ServerLeases.RegisterOwnedLeases(new object[] { tensor, tensor }, LeaseOwnership.Result);
        var first = origin.ClientLeases.CreateHandle(new LeaseRef(ids[0], TensorHead.Of(tensor)), LeaseKind.Result);
        var second = origin.ClientLeases.CreateHandle(new LeaseRef(ids[1], TensorHead.Of(tensor)), LeaseKind.Result);

        // Composed into a call upstream on behalf of the holder's connection: it counts there.
        holder.Client.MaximumLeases = 1;
        origin.Client.LeaseTables.RegisterOwnedLease(first, LeaseOwnership.OfCall(new object()), countAgainst: holder.Client);
        Assert.Equal(0, origin.ClientLeases.CountedLeases);
        Assert.Equal(1, holder.ClientLeases.CountedLeases);

        var error = Assert.Throws<RemoteParserLimitException>(() =>
            origin.Client.LeaseTables.RegisterOwnedLease(second, LeaseOwnership.OfCall(new object()), countAgainst: holder.Client));
        Assert.Equal("1 more lease would take the connection past MaximumLeases (1).", error.Message);
    }

    [Fact]
    public async Task ForwardingLeases_RefuseAHandleThatIsNoLongerLive()
    {
        await using var origin = await StartPair();
        await using var holder = await StartPair();

        var tensor = Counting(2, 2);
        var id = origin.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var upstreamHandle = origin.ClientLeases.CreateHandle(new LeaseRef(id, TensorHead.Of(tensor)), LeaseKind.Result);
        upstreamHandle.Release();

        var error = Assert.Throws<AsyncException>(() => holder.ClientLeases.RegisterOwnedLease(upstreamHandle, LeaseOwnership.Result));
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("Lease 1: Tensor<Float32>[2,2] is no longer live; it cannot be forwarded.", error.Message);
    }

    // ---- handles ----

    [Fact]
    public async Task Handles_AreNotMadeForTheReceiversOwnIds_AndAnIdGivenAgainEndsTheOldHandle()
    {
        await using var pair = await StartPair();
        var head = new TensorHead(TruIdentifier.Float32, 2, 3);

        Assert.Throws<ArgumentException>(() => pair.ClientLeases.CreateHandle(new LeaseRef(2, head), LeaseKind.Result));
        Assert.Throws<ArgumentException>(() => pair.ClientLeases.CreateHandle(new LeaseRef(1, head, returned: true), LeaseKind.Result));

        var old = pair.ClientLeases.CreateHandle(new LeaseRef(1, head), LeaseKind.Result);
        var fresh = pair.ClientLeases.CreateHandle(new LeaseRef(1, head), LeaseKind.Result);
        Assert.True(old.IsEnded);
        Assert.False(fresh.IsEnded);
        Assert.Equal("Lease 1 ended (released).", (await Failure(old.Load())).Message);
        Assert.Equal(1, pair.ClientLeases.HeldCount);
    }

    [Fact]
    public async Task Handles_PinnedByARequestInFlight_AreReleasedWhenItEnds()
    {
        await using var pair = await StartPair();
        var tensor = Counting(2, 3);
        var id = pair.ServerLeases.RegisterOwnedLease(tensor, LeaseOwnership.Result);
        var handle = HoldOnClient(pair, id, tensor);

        pair.ClientLeases.PinHandles(new[] { handle });
        handle.Release();
        Assert.False(handle.IsReleased);
        await Task.Delay(50);
        Assert.True(pair.ServerLeases.OwnsLease(id));

        pair.ClientLeases.UnpinHandles(new[] { handle });
        Assert.True(handle.IsReleased);
        await WaitUntil(() => !pair.ServerLeases.OwnsLease(id), "the release");
    }

    [Fact]
    public async Task Handles_OfAGivenUpCall_AreReleasedById()
    {
        await using var pair = await StartPair();
        var ids = pair.ServerLeases.RegisterOwnedLeases(new object[] { Counting(2), Counting(3) }, LeaseOwnership.Result);

        // A Leased reply to a call the client gave up: its ids of the node's parity are released;
        // an id of the client's own parity is not the node's to end.
        pair.ClientLeases.ReleaseIds(new[] { ids[0], ids[1], 2u });
        await WaitUntil(() => pair.ServerLeases.OwnedCount == 0, "the releases");
    }

    // ---- settings ----

    [Fact]
    public async Task Settings_HaveTheDefaultsOfTheDocument_AndAreTakenFromTheContextAndTheServer()
    {
        var connection = new EpConnection();
        Assert.Equal(256L * 1024 * 1024, connection.MaximumArgumentLoad);
        Assert.Equal(256L * 1024 * 1024, connection.MaximumResultLoad);
        Assert.Equal(256L * 1024 * 1024, connection.MaximumLeasedBytes);
        Assert.Equal(1024, connection.MaximumLeases);
        Assert.Equal(TimeSpan.FromSeconds(60), connection.LeaseIdleTimeout);
        Assert.Equal(64, connection.MaximumPendingLeaseReads);
        Assert.Equal(LeaseCopies.Results, connection.LeaseCopies);
        Assert.Equal(4, connection.LeaseReadWindow);
        Assert.Equal(TimeSpan.FromSeconds(30), connection.LeaseStallTimeout);
        Assert.Equal(0, connection.InlineTensorLimit);
        // The process bounds, 1 GiB each (review-follow-ups.md, item 3); 0 is no bound.
        Assert.Equal(1L << 30, new WarehouseConfiguration().MaximumLeasedBytes);
        Assert.Equal(1L << 30, new WarehouseConfiguration().MaximumArgumentLoad);

        connection.ApplyLeaseSettings(new EpConnectionContext
        {
            InlineTensorLimit = 1000,
            MaximumLeases = 3,
            LeaseIdleTimeout = TimeSpan.FromMilliseconds(5),
            LeaseStallTimeout = TimeSpan.FromMilliseconds(7),
            LeaseReadWindow = 2,
            LeaseCopies = LeaseCopies.All,
        });
        Assert.Equal(1000, connection.InlineTensorLimit);
        Assert.Equal(3, connection.MaximumLeases);
        Assert.Equal(TimeSpan.FromMilliseconds(5), connection.LeaseIdleTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(7), connection.LeaseStallTimeout);
        Assert.Equal(2, connection.LeaseReadWindow);
        Assert.Equal(LeaseCopies.All, connection.LeaseCopies);
        Assert.Equal(64, connection.MaximumPendingLeaseReads); // left as it was

        // A server's value is the default of the connections it accepts, which may set their own.
        await using var pair = await StartPair(serverCreated: server => server.InlineTensorLimit = 1000);
        Assert.Equal(1000, pair.Server.InlineTensorLimit);
        Assert.Equal(0, pair.Client.InlineTensorLimit);
        pair.Server.InlineTensorLimit = 10;
        Assert.Equal(10, pair.Server.InlineTensorLimit);
    }
}
