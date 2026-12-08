namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using static Esiur.Tests.Unit.Integration.TensorCallIntegrationTests;

// Tensors above the limits as arguments and return values (docs/tensor-arguments.md), layer 3:
// how a call and its leases end. Each test here pins one end the spec names: a reply the caller
// cannot use, a result it cannot compose, a session that ended, a socket that is slow on one
// side or both, and a parameter declared as a lease that receives a tensor this side already has.
[Collection("Integration")]
public class TensorCallLifecycleIntegrationTests
{
    static uint LastCallback(EpConnection connection)
        => (uint)(int)typeof(EpConnection)
            .GetField("_callbackCounter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(connection)!;

    static byte[] Header(byte header, uint callback)
        => new[] { header, (byte)callback, (byte)(callback >> 8), (byte)(callback >> 16), (byte)(callback >> 24) };

    static byte[] ReplyPacket(EpPacketReply reply, uint callback, byte[] value)
        => Header((byte)(0xA0 | (byte)reply), callback).Concat(value).ToArray();

    static bool IsLeaseEnded(byte[] packet)
        => packet.Length > 0 && packet[0] >> 6 == 0 && (packet[0] & 0x1F) == (byte)EpPacketNotification.LeaseEnded;

    static bool IsLeasedReply(byte[] packet)
        => packet.Length > 0 && packet[0] >> 6 == 2 && (packet[0] & 0x1F) == (byte)EpPacketReply.Leased;

    sealed class Unsent
    {
        public long Value;
    }

    /// <summary>Makes a side's socket report <see cref="Unsent.Value"/> bytes unsent, against a bound of <paramref name="bound"/>.</summary>
    static Unsent FakeUnsent(EpConnection connection, long bound)
    {
        var unsent = new Unsent();
        EpConnection.LeaseDrainPollMilliseconds = 10;
        connection.StateDeliveryBound = bound;
        connection.LeaseUnsentBytesOverride = () => Interlocked.Read(ref unsent.Value);
        return unsent;
    }

    static TaskCompletionSource Gate(TensorCallIntegrationTests.Node node)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Model.Gate = gate;
        return gate;
    }

    // ---- a parameter declared as a lease ----------------------------------------------------

    [Fact]
    public async Task ATensorLeaseParameter_GetsAHandleThatHoldsNoLease_ForAnInlineArgument()
    {
        await using var node = await StartNode();
        var reads = CountReads(node.Server);

        // Below every limit: sent inline, whatever the parameter declares.
        Assert.Equal(9 + 10, Convert.ToDouble(await Await(node.Call("Corner", Counting(4, 8)))));

        Assert.Equal(0, reads.Value);
        var handle = Assert.IsAssignableFrom<TensorLease<float>>(Assert.Single(node.Model.Received));
        Assert.True(handle.IsLocal);
        Assert.True(handle.IsLoaded);
        Assert.Equal(0u, handle.LeaseId);
        Assert.False(handle.IsDead || handle.IsEnded || handle.IsReleased);

        // Releasing it does nothing; it stays readable.
        handle.Release();
        Assert.False(handle.IsReleased);
        Assert.Equal(Counting(4, 8).ToArray(), (await Await(handle.Load())).ToArray());

        // Returned, it is the tensor it wraps.
        Assert.Equal(Counting(4, 8).ToArray(), Floats((await Await(node.Call("PassBack", Counting(4, 8))))!));
        Assert.Equal(0, node.Server.LeaseTables.OwnedCount);
        Assert.Equal(0, node.Server.LeaseTables.HeldCount);
    }

    [Fact]
    public async Task AHandleReturnedToItsOwner_ReachesATensorLeaseParameter_AsTheOwnersOwnTensor()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        var clientReads = CountReads(node.Client);
        var serverReads = CountReads(node.Server);

        var handle = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 4, 8 })))!;
        Assert.Equal(9 + 10, Convert.ToDouble(await Await(node.Call("Corner", handle))));

        Assert.Equal(0, clientReads.Value);
        Assert.Equal(0, serverReads.Value);
        var local = Assert.IsAssignableFrom<TensorLease>(Assert.Single(node.Model.Received));
        Assert.True(local.IsLocal);

        // The caller's handle is still the caller's to release.
        Assert.Equal(1, node.Server.LeaseTables.OwnedCount);
        handle.Release();
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the release to reach the node");
    }

    // ---- replies the caller cannot use ------------------------------------------------------

    [Fact]
    public async Task AReplyCodeTheCallerDoesNotKnow_OrAReplyItCannotRead_EndsTheCallsArgumentLeases()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        var gate = Gate(node);

        var forgeries = new (Func<uint, byte[]> Packet, ExceptionCode Code)[]
        {
            // A reply of a later version, 0x0E, with no value.
            (callback => Header(0x80 | 0x0E, callback), ExceptionCode.NotSupported),
            // A Progress whose value is no list.
            (callback => ReplyPacket(EpPacketReply.Progress, callback,
                Codec.Compose((byte)5, node.Cluster.ServerWarehouse, node.Server)), ExceptionCode.ParseError),
        };

        foreach (var (packet, code) in forgeries)
        {
            var calls = node.Model.Calls;
            var call = node.Call("Sum", Counting(16, 16));
            var callback = LastCallback(node.Client);

            // The node read the argument and runs the function, which waits.
            await WaitUntil(() => node.Model.Calls == calls + 1, "the call to run");
            Assert.Equal(1, node.Client.LeaseTables.OwnedCount);

            node.Server.Send(packet(callback));

            var error = await Failure(call);
            Assert.Equal(ErrorType.Management, error.Type);
            Assert.Equal(code, error.Code);

            // Its argument lease ended with it, not at the close.
            await WaitUntil(() => node.Client.LeaseTables.OwnedCount == 0, "the argument lease to end", 2000);
        }

        node.Model.Gate = null;
        gate.SetResult();
        Assert.True(node.Client.IsConnected);
        Assert.Equal(Triangle(256), Convert.ToDouble(await Await(node.Call("Sum", Counting(16, 16)))));
    }

    [Fact]
    public async Task AResultThatCannotBeComposed_IsAnswered_AndItsCallStillEnds()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;

        var error = await Failure(node.Call("Broken", Counting(16, 16)));

        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Contains("The weights cannot be read.", error.Message);
        Assert.Equal(1, node.Model.Calls);

        // The call's admission and argument handle were freed with it.
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0
            && node.Server.LeaseTables.AdmittedArgumentLoad == 0, "the call to end", 2000);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);

        // The connection's admission has all of its room for the next call.
        node.Server.MaximumArgumentLoad = 1500;
        Assert.Equal(Triangle(256), Convert.ToDouble(await Await(node.Call("Sum", Counting(16, 16)))));
    }

    // ---- idle deadlines ---------------------------------------------------------------------

    [Fact]
    public async Task AResultLeasePassedBackMoreOftenThanLeaseIdleTimeout_StaysAlive_AndOneNobodyUses_Ends()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        node.Server.LeaseIdleTimeout = TimeSpan.FromMilliseconds(300);
        var reads = CountReads(node.Client);

        var forgotten = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 8, 8 })))!;
        var passed = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 8, 8 })))!;

        // About a second of calls, each a return to owner that reads nothing.
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(120);
            Assert.Equal(Triangle(64), Convert.ToDouble(await Await(node.Call("Sum", passed))));
        }

        await WaitUntil(() => forgotten.IsEnded, "the idle timeout of the lease nobody used");
        Assert.Equal((ushort)ExceptionCode.Timeout, forgotten.EndCode);
        Assert.False(passed.IsEnded);
        Assert.True(node.Server.LeaseTables.OwnsLease(passed.LeaseId));
        Assert.Equal(0, reads.Value);

        passed.Release();
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the release to reach the node");
    }

    // ---- from the side that accepted the connection -----------------------------------------

    [Fact]
    public async Task AnEightMiBArgumentAndASixteenMiBResult_AtTheDefaultLimits_FromTheSideThatAcceptedTheConnection()
    {
        await using var node = await StartNode(modelOnClient: true);
        var onClient = (EpResource)await Task.Run(async () => await node.Server.Get("sys/model")).WaitAsync(Timeout);
        ushort Index(string function) => onClient.Instance.Definition.GetFunctionDefByName(function).Index;
        var sent = Capture(node.Server);

        Assert.Equal(Triangle(2048 * 1024),
            Convert.ToDouble(await Await(onClient._Invoke(Index("Sum"), new object[] { Counting(2048, 1024) }))));

        // The side that accepted the connection leases under odd ids.
        var packet = Snapshot(sent).First(p => p[0] >> 5 == 3 && (p[0] & 0x1F) == (byte)EpPacketRequest.InvokeFunction);
        var call = await Leases.ReadCallRequest(packet, 5, (uint)packet.Length, 2,
            new CallReadOptions { SenderParity = LeaseParity.Odd, Connection = node.Client });
        Assert.Equal(1u, Assert.Single(call.Leases).LeaseId % 2);
        Assert.Equal(0, node.Server.LeaseTables.OwnedCount);
        await WaitUntil(() => node.Client.LeaseTables.HeldCount == 0, "the client to end its argument handle");

        // Its results are the client's, under even ids.
        var handle = (TensorLease)(await Await(onClient._InvokeLeased(Index("Make"), new object[] { 4096, 1024 })))!;
        Assert.Equal(0u, handle.LeaseId % 2);
        Assert.Equal(Triangle(4096 * 1024), SumOf(await Await(handle.Load())));
        handle.Release();

        Assert.Equal(Triangle(4096 * 1024),
            SumOf((Tensor)(await Await(onClient._Invoke(Index("Make"), new object[] { 4096, 1024 })))!));
        await WaitUntil(() => node.Client.LeaseTables.OwnedCount == 0, "the client's result leases to end");
        Assert.Equal(3, node.ClientModel!.Calls);
    }

    // ---- slow sockets -----------------------------------------------------------------------

    [Fact]
    public async Task ACallOverASlowHolderSocket_DropsNoReadReply_AndCompletes()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        node.Server.TensorChunkSize = 1024;
        var unsent = FakeUnsent(node.Client, bound: 4096); // half: 2 KiB
        unsent.Value = 1500;

        var reply = node.Call("Sum", Counting(64, 64));
        await WaitUntil(() => node.Client.LeaseTables.WaitingReads > 0, "a read to wait behind the guard");
        Interlocked.Exchange(ref unsent.Value, 0);

        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(reply)));
        Assert.Equal(0, node.Client.LeaseTables.WaitingReads);
    }

    [Fact]
    public async Task TwoLoadsInOppositeDirections_OverSlowSocketsOnBothSides_BothComplete()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        node.Server.InlineTensorLimit = 64;
        node.Client.TensorChunkSize = 1024;
        node.Server.TensorChunkSize = 1024;
        var client = FakeUnsent(node.Client, bound: 4096);
        var server = FakeUnsent(node.Server, bound: 4096);

        // Both sockets report a backlog from the start: every read reply waits behind its guard.
        client.Value = 1500;
        server.Value = 1500;

        var sum = node.Call("Sum", Counting(64, 64)); // the node loads from the client
        var make = node.Call("Make", 64, 64); // the client loads from the node

        // Each side holds a read of the other's while it reads from the other: a waiting read
        // stops neither side's reader.
        await WaitUntil(() => node.Client.LeaseTables.WaitingReads > 0 && node.Server.LeaseTables.WaitingReads > 0,
            "both sides to hold a read at once");

        // Then each socket reports a backlog half of the time, out of step with the other.
        var flipping = Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                Interlocked.Exchange(ref client.Value, i % 2 == 0 ? 0 : 1500);
                Interlocked.Exchange(ref server.Value, i % 2 == 0 ? 1500 : 0);
                await Task.Delay(15);
            }

            Interlocked.Exchange(ref client.Value, 0);
            Interlocked.Exchange(ref server.Value, 0);
        });

        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(sum)));
        Assert.Equal(Counting(64, 64).ToArray(), Floats((await Await(make))!));
        await flipping;
    }

    // ---- stalls and closes ------------------------------------------------------------------

    [Fact]
    public async Task AnOwnerThatStopsAnsweringReads_FailsTheCallWithTimeout_AndLaterCallsProceed()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        node.Server.LeaseStallTimeout = TimeSpan.FromMilliseconds(300);
        var unsent = FakeUnsent(node.Client, bound: 1024);
        unsent.Value = 10_000; // the caller's guard holds every read reply

        var error = await Failure(node.Call("Sum", Counting(64, 64)));
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.Timeout, error.Code);
        Assert.Equal(0, node.Model.Calls);

        Interlocked.Exchange(ref unsent.Value, 0);
        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(node.Call("Sum", Counting(64, 64)))));
        Assert.Equal(0, node.Server.LeaseTables.OutstandingReads);
        Assert.True(node.Client.IsConnected);
    }

    [Fact]
    public async Task TheConnectionClosingWhileTheCallerLoadsAResult_FailsTheCall_AndEmptiesBothTables()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        var unsent = FakeUnsent(node.Server, bound: 1024);
        unsent.Value = 10_000; // the node's guard holds every read reply

        var reply = node.Call("Make", 64, 64);
        await WaitUntil(() => node.Server.LeaseTables.WaitingReads > 0, "the caller to read");

        node.Server.Close();

        var error = await Failure(reply);
        Assert.Equal(ErrorType.Management, error.Type);
        await WaitUntil(() => !node.Client.IsConnected, "the caller to see the close");
        Assert.Equal(0, node.Client.LeaseTables.HeldCount);
        Assert.Equal(0, node.Client.LeaseTables.OutstandingReads);
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the node's table to empty");
    }

    [Fact]
    public async Task AClose_FailsEveryLoadInFlight_AndStartsNoneOfTheQueuedReads()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        node.Client.LeaseReadWindow = 1;
        node.Client.TensorChunkSize = 16;

        var a = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 8, 8 })))!;
        var b = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 8, 8 })))!;
        var unsent = FakeUnsent(node.Server, bound: 1024);
        unsent.Value = 10_000; // the node's guard holds every read
        var reads = CountReads(node.Client);

        // 16 reads of 16 bytes each, one at a time: one is sent, the rest wait in the queue.
        var loadA = Failure(a.Load());
        var loadB = Failure(b.Load());
        await WaitUntil(() => node.Server.LeaseTables.WaitingReads > 0, "the first read to wait");
        Assert.Equal(1, reads.Value);

        node.Client.Close();

        foreach (var error in new[] { await loadA, await loadB })
        {
            Assert.Equal(ExceptionCode.TransferFailed, error.Code);
            Assert.Equal("Connection closed.", error.Message);
        }

        Assert.Equal(1, reads.Value);
        Assert.Equal(0, node.Client.LeaseTables.OutstandingReads);
    }

    [Fact]
    public async Task ALoadOfManyChunks_PlansEachAsTheWindowSendsIt_NotAllAtTheStart()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        node.Client.LeaseReadWindow = 1;
        node.Client.TensorChunkSize = 4; // one element a read

        var handle = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 512, 512 })))!;
        var unsent = FakeUnsent(node.Server, bound: 1024);
        unsent.Value = 10_000; // the node's guard holds every read

        // 262144 reads: the 1 MiB destination is allocated and one read is sent. A plan of every
        // chunk at the start would take tens of megabytes before the first read.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var load = handle.Load();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 4 * 1024 * 1024, $"Starting the load allocated {allocated} bytes.");

        handle.Release();
        Assert.Equal(ExceptionCode.TransferFailed, (await Failure(load)).Code);
        Assert.Equal(0, node.Client.LeaseTables.OutstandingReads);
    }

    [Fact]
    public async Task AResultThatResolvesAfterTheCallerHasGone_LeasesNothing()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        node.Server.LeaseIdleTimeout = TimeSpan.Zero; // a lease left behind would never end
        var gate = Gate(node);

        var reply = node.Call("Make", 64, 64);
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");
        node.Client.Close();
        await Failure(reply);
        await WaitUntil(() => !node.Server.IsConnected, "the node to see the close");

        node.Model.Gate = null;
        gate.SetResult();
        await Task.Delay(200);

        Assert.Equal(0, node.Server.LeaseTables.OwnedCount);
        Assert.Equal(0, node.Server.LeaseTables.OwnedResultBytes);

        // Nothing is registered on a table whose connection closed.
        var refused = Assert.Throws<AsyncException>(() =>
            node.Server.LeaseTables.RegisterOwnedLease(Counting(64, 64), LeaseOwnership.Result));
        Assert.Equal(ExceptionCode.TransferFailed, refused.Code);
    }

    // ---- events and stream items ------------------------------------------------------------

    [Fact]
    public async Task AReplayedHistoricalEventTheSubscribersLimitsRefuse_IsSkipped_AndTheRestAreReplayed()
    {
        await using var node = await StartNode(clientConfiguration: configuration =>
        {
            configuration.Parser.MaximumAllocationSize = 16 * 1024;
            configuration.Parser.MaximumPacketSize = 64 * 1024;
        });
        node.Server.EnableRuntimeMetrics();
        var refusals = new List<EpEventRefusal>();
        node.Server.OnEventRefused += refusal => { lock (refusals) refusals.Add(refusal); };
        var before = node.Remote.Instance.Cursor;

        node.Model.Remember(Counting(4));
        node.Model.Remember(Counting(64, 128)); // 32 KiB, above the subscriber's 16 KiB
        node.Model.Remember(Counting(8));

        var received = new List<Tensor>();
        await Task.Run(async () => await node.Remote.OnFromAsync("History", before,
            value => { lock (received) received.Add((Tensor)value); })).WaitAsync(Timeout);

        await WaitUntil(() => { lock (received) return received.Count == 2; }, "the two that fit");
        await Task.Delay(100);
        Assert.Equal(new[] { new[] { 4 }, new[] { 8 } }, received.Select(tensor => tensor.Shape.ToArray()).ToArray());
        var refusal = Assert.Single(refusals);
        Assert.Equal(node.Remote.Instance.Definition.GetEventDefByName("History").Index, refusal.EventIndex);
        Assert.Equal(1L, node.Server.GetRuntimeMetrics().RefusedEvents);
        Assert.Equal(2L, node.Server.GetRuntimeMetrics().SentEvents);
        Assert.True(node.Client.IsConnected);
    }

    [Fact]
    public async Task APushStreamWhoseChunkCannotBeSent_EndsItsArgumentLeasesAndAdmission()
    {
        await using var node = await StartNode(clientConfiguration: configuration =>
        {
            configuration.Parser.MaximumAllocationSize = 64 * 1024;
            configuration.Parser.MaximumPacketSize = 128 * 1024;
        });
        node.Client.InlineTensorLimit = 64;

        var stream = node.Remote._InvokeStream<Tensor<float>>(node.Index("RowsOf"), new object[] { Counting(16, 16), 64 });
        var error = await Failure(stream);

        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the argument handle to end");
        Assert.Equal(0, node.Server.LeaseTables.AdmittedArgumentLoad);
        Assert.Equal(1, node.Model.Calls);
        await WaitUntil(() => node.Client.LeaseTables.OwnedCount == 0, "the argument lease to end");
        Assert.True(node.Client.IsConnected);
    }
}
