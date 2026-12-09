namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.RateLimiting;
using System.Diagnostics;
using static TensorCallIntegrationTests;

/// <summary>A record above the limits of the tests that read one, and slow to read.</summary>
[Export]
public class SlowLayer : IRecord
{
    [Export("label")]
    public string Label
    {
        get
        {
            Thread.Sleep(800);
            return "slow";
        }
        set { }
    }

    [Export("weights")]
    public Tensor<float> Weights
    {
        get => Counting(64, 64);
        set { }
    }
}

[Resource]
public partial class DeadlineModel
{
    int calls;
    int items;

    public int Calls => Volatile.Read(ref calls);

    /// <summary>The items the streams made.</summary>
    public int Items => Volatile.Read(ref items);

    /// <summary>The context of the last call that has one.</summary>
    public volatile InvocationContext? Context;

    /// <summary>The same, of a static function.</summary>
    public static volatile InvocationContext? StaticContext;

    /// <summary>What the last read of a lease failed with.</summary>
    public volatile Exception? ReadError;

    public volatile bool CleanedUp;

    public volatile TaskCompletionSource? Gate;

    /// <summary>Whether a stream registers a callback that throws when it is cancelled.</summary>
    public volatile bool ThrowsWhenCancelled;

    public volatile DeadlineModel? Sibling;

    public volatile float[]? LoadedRead;

    async Task Enter(InvocationContext? context = null)
    {
        if (context != null)
            Context = context;

        var gate = Gate;
        Interlocked.Increment(ref calls);
        if (gate != null)
            await gate.Task;
    }

    [Export]
    public async Task<int> Add(int x, InvocationContext context)
    {
        await Enter(context);
        return x + 1;
    }

    [Export]
    public async AsyncReply<int> Refuse()
    {
        await Enter();
        throw new InvalidOperationException("The model refuses.");
    }

    [Export]
    public async Task<int> Wait(int milliseconds)
    {
        await Task.Delay(milliseconds);
        return milliseconds;
    }

    [Export]
    public int Block()
    {
        Interlocked.Increment(ref calls);
        Thread.Sleep(500);
        return 1;
    }

    [Export]
    public async AsyncReply<Tensor<float>> Make(int rows)
    {
        await Enter();
        return Counting(rows, 64);
    }

    [Export]
    public async AsyncReply<double> Sum(Tensor<float> x)
    {
        await Enter();
        return SumOf(x);
    }

    [Export]
    public async AsyncReply<int> Read(TensorLease<float> x)
    {
        Interlocked.Increment(ref calls);
        try
        {
            await x.GetRegion(new[] { 0, 0 }, new[] { 1, 1 });
        }
        catch (Exception ex)
        {
            ReadError = ex;
        }

        if (Gate is { } gate)
            await gate.Task;
        return 1;
    }

    /// <summary>Loads the first lease, and reads of both once the gate opens.</summary>
    [Export]
    public async AsyncReply<int> ReadLater(TensorLease<float> loaded, TensorLease<float> x)
    {
        await loaded.Load();
        await Enter();
        LoadedRead = (await loaded.GetRegion(new[] { 0, 1 }, new[] { 1, 1 })).ToArray();
        try
        {
            await x.GetRegion(new[] { 0, 1 }, new[] { 1, 1 });
        }
        catch (Exception ex)
        {
            ReadError = ex;
        }

        try
        {
            await x.Load();
            ReadError = null;
        }
        catch (Exception)
        {
        }

        return 1;
    }

    [Export]
    public double SumBoth(Tensor<float> a, Tensor<float> b)
    {
        Interlocked.Increment(ref calls);
        return SumOf(a) + SumOf(b);
    }

    [Export]
    public int Sleep(int milliseconds)
    {
        Thread.Sleep(milliseconds);
        return milliseconds;
    }

    /// <summary>A resource a client has not attached.</summary>
    [Export]
    public DeadlineModel? Other() => Sibling;

    [Export]
    public IEnumerable<SlowLayer> SlowItems()
    {
        yield return new SlowLayer();
    }

    /// <summary>Sends an item above the tests' limits, slow to compose if asked, then waits for the gate.</summary>
    [Export]
    public async Task<int> Refused(bool slow, Tensor<float> x, InvocationContext context)
    {
        context.Chunk(slow ? new SlowLayer() : Counting(64, 64));
        await Enter(context);
        return 1;
    }

    /// <summary>A stream one of whose items, slow to compose, is sent by another thread before it starts.</summary>
    [Export]
    public IEnumerable<int> EarlyItem(InvocationContext context)
    {
        var sending = Task.Run(() => context.Chunk(new SlowLayer()));
        Thread.Sleep(250);
        return Enumerate();

        IEnumerable<int> Enumerate()
        {
            Interlocked.Increment(ref calls);
            yield return 1;
            sending.Wait();
            yield return 2;
        }
    }

    /// <summary>Sends an item of a call that does not stream.</summary>
    [Export]
    public AsyncReply<int> SlowChunk()
    {
        var reply = new AsyncReply<int>();
        Task.Run(async () =>
        {
            await Task.Delay(50);
            reply.TriggerChunk(new SlowLayer());
        });
        return reply;
    }

    [Export]
    [RateControl("deadline")]
    public int Rated() => Interlocked.Increment(ref calls);

    [Export]
    public static int Twice(int x, InvocationContext context)
    {
        StaticContext = context;
        return 2 * x;
    }

    /// <summary>A pull stream that waits for the gate before its second item.</summary>
    [Export]

    public async IAsyncEnumerable<int> Count(InvocationContext context)
    {
        Interlocked.Increment(ref calls);
        Context = context;
        if (ThrowsWhenCancelled)
            context.CancellationToken.Register(() => throw new InvalidOperationException("The callback throws."));
        try
        {
            yield return Interlocked.Increment(ref items);
            if (Gate is { } gate)
                await gate.Task;
            while (true)
                yield return Interlocked.Increment(ref items);
        }
        finally
        {
            CleanedUp = true;
        }
    }

    /// <summary>A push stream with no end that the caller may halt.</summary>
    [Export]
    [Stream(StreamMode.Push, Pausable = true)]
    public AsyncReply<int> Ticks(InvocationContext context)
    {
        Interlocked.Increment(ref calls);
        Context = context;
        var reply = new AsyncReply<int>();

        Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(20, context.CancellationToken);
                    await context.WaitWhileHaltedAsync();
                    reply.TriggerChunk(Interlocked.Increment(ref items));
                }
            }
            catch (OperationCanceledException)
            {
                // What it makes after its end goes nowhere.
                reply.TriggerChunk(-1);
                reply.Trigger(0);
                CleanedUp = true;
            }
        });

        return reply;
    }

    /// <summary>A push stream with no end, over a tensor the node holds for it.</summary>
    [Export]
    public IEnumerable<int> Flood(Tensor<float> x)
    {
        Interlocked.Increment(ref calls);
        try
        {
            while (true)
            {
                yield return Interlocked.Increment(ref items);
                Thread.Sleep(2);
            }
        }
        finally
        {
            CleanedUp = true;
        }
    }
}

/// <summary>A handler that sends an item and then has no such function.</summary>
[Resource]
public partial class NoFunctionModel : IDynamicResourceFunctionHandler
{
    [Export]
    public int Any() => 1;

    public AsyncReply InvokeResourceFunctionAsync(ushort index, object arguments, InvocationContext context)
    {
        context.Chunk(Counting(64, 64));
        return null!;
    }
}

// Call deadlines (docs/call-deadline.md) between a client and a node. Both sides watch a deadline,
// so most tests make one of them ignore it, to see what the other does.
[Collection("Integration")]
public class CallDeadlineIntegrationTests
{
    static readonly TimeSpan Patience = TensorCallIntegrationTests.Timeout;

    sealed class DeadlineNode : IAsyncDisposable
    {
        public IntegrationCluster Cluster = null!;
        public DeadlineModel Model = null!;
        public EpResource Remote = null!;

        /// <summary>The packets the node sent and those the client sent.</summary>
        public List<byte[]> NodeSent = null!, ClientSent = null!;

        public EpConnection Client => Cluster.Connection;
        public EpConnection Server = null!;

        public uint Id => Remote.ResourceInstanceId;

        public ushort Index(string function) => Remote.Instance.Definition.GetFunctionDefByName(function).Index;

        public AsyncReply Call(string function, int deadline, params object[] arguments)
            => Remote._Invoke(Index(function), arguments, Within(deadline));

        public AsyncStreamReply<int> Stream(string function, int deadline, params object[] arguments)
            => Remote._InvokeStream<int>(Index(function), arguments, Within(deadline));

        /// <summary>The replies of the node to its calls, by the id of the call.</summary>
        public Dictionary<uint, List<EpPacketReply>> Replies()
            => Snapshot(NodeSent)
                .Where(packet => packet[0] >> 6 == 2)
                .GroupBy(packet => BitConverter.ToUInt32(packet, 1))
                .ToDictionary(group => group.Key, group => group.Select(packet => (EpPacketReply)(packet[0] & 0x1F)).ToList());

        public EpPacketReply[] AllReplies() => Replies().Values.SelectMany(replies => replies).ToArray();

        /// <summary>The <c>Deadline</c> of the calls the client sent.</summary>
        public async Task<int?[]> Deadlines()
            => (await CallsIn(ClientSent, Server)).Select(call => call.Deadline).ToArray();

        public TaskCompletionSource Hold()
            => Model.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync()
        {
            Model.Gate?.TrySetResult();
            return Cluster.DisposeAsync();
        }
    }

    static EpCallOptions Within(int milliseconds) => new() { Deadline = TimeSpan.FromMilliseconds(milliseconds) };

    /// <summary>With <paramref name="nodeOnly"/> the client does not watch its own deadlines, so the node's answer is seen.</summary>
    static async Task<DeadlineNode> Start(bool nodeOnly = false)
    {
        DeadlineModel model = null!;
        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            warehouse.AddRatePolicy(new BurstRatePolicy("deadline")
            {
                PermitLimit = 1,
                Period = TimeSpan.FromMilliseconds(500),
                QueueLimit = 1,
            });
            model = await warehouse.Put("sys/deadline", new DeadlineModel());
            await warehouse.Put("sys/nofunction", new NoFunctionModel());
            model.Sibling = await warehouse.Put("sys/sibling", new DeadlineModel());
        }).WaitAsync(Patience);

        await WaitUntil(() => cluster.Server.Connections.Count == 1
            && cluster.Server.Connections.First().IsLeaseSessionOpen && cluster.Connection.IsLeaseSessionOpen, "the node's end");
        cluster.Connection.AutoReconnect = false;
        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/deadline")).WaitAsync(Patience);
        var server = cluster.Server.Connections.First();
        cluster.Connection.IgnoreDeadlines = nodeOnly;

        return new DeadlineNode
        {
            Cluster = cluster,
            Model = model,
            Remote = remote,
            Server = server,
            NodeSent = Capture(server),
            ClientSent = Capture(cluster.Connection),
        };
    }

    static async Task Exceeds(AsyncReply reply, int milliseconds)
    {
        var error = await Failure(reply);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.DeadlineExceeded, error.Code);
        Assert.Contains($"The deadline of {milliseconds} ms passed.", error.Message);
    }

    static async Task<bool> Next(IAsyncEnumerator<int> items)
        => await Task.Run(async () => await items.MoveNextAsync()).WaitAsync(Patience);

    static async Task Exceeds(IAsyncEnumerator<int> items)
        => Assert.Equal(ExceptionCode.DeadlineExceeded,
            (await Assert.ThrowsAsync<AsyncException>(async () => await Next(items))).Code);

    /// <summary>Sends a call with a deadline that nothing checks here.</summary>
    static AsyncReply SendRaw(DeadlineNode node, EpPacketRequest action, object[] target, object[] arguments, int deadline)
        => node.Client.SendComposedRequest(action,
            Leases.ComposeCallRequest(target, arguments, new CallComposeOptions { Deadline = deadline }).Value).Reply;

    /// <summary>As <c>EpServer.MapCall</c>, which cannot make a definition without a type.</summary>
    static void Map(DeadlineNode node, string name, Delegate handler)
        => node.Cluster.Server.Calls.Add(name, new EpServer.CallInfo
        {
            Delegate = handler,
            Definition = FunctionDef.MakeFunctionDef(node.Cluster.ServerWarehouse, typeof(DeadlineModel), handler.Method, 0, name, null),
        });

    static Tensor<float> Big() => Counting(64, 64); // 16 KiB

    static readonly EpPacketReply[] Refused = { EpPacketReply.PermissionError };

    // ---- the caller ------------------------------------------------------------------------

    [Fact]
    public async Task ADeadlineThatPassedOrIsTooLong_FailsHere_AndSendsNothing()
    {
        await using var node = await Start();

        foreach (var passed in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-3), TimeSpan.FromTicks(1) })
        {
            var options = new EpCallOptions { Deadline = passed };
            await Exceeds(node.Remote._Invoke(node.Index("Add"), new object[] { 1 }, options), 0);
            await Exceeds(node.Remote._InvokeStream<int>(node.Index("Count"), Array.Empty<object>(), options).GetAsyncEnumerator());
        }

        var error = await Failure(node.Remote._Invoke(node.Index("Add"), new object[] { 1 },
            new EpCallOptions { Deadline = TimeSpan.FromMilliseconds(int.MaxValue + 1L) }));
        Assert.Contains(LeaseErrors.Deadline, error.Message);

        Assert.Empty(Snapshot(node.ClientSent));
        Assert.Equal(0, node.Model.Calls);
    }

    [Fact]
    public async Task EveryCallThatTakesOptions_SendsItsDeadline_AndOneWithoutSendsNone()
    {
        await using var node = await Start();
        var typeId = node.Remote.Instance.Definition.Id;
        var add = node.Index("Add");
        var options = Within(60_000);
        InvocationContext? procedure = null;
        Func<int, InvocationContext, int> triple = (x, context) =>
        {
            procedure = context;
            return 3 * x;
        };
        Map(node, "triple", triple);

        Assert.Equal(2, Convert.ToInt32(await Await(node.Remote._Invoke(add, new object[] { 1 }, options))));
        Assert.Equal(2, Convert.ToInt32(await Await(
            node.Client.InvokeWith(node.Id, add, new Map<byte, object> { [0] = 1 }, options))));
        await using (var items = node.Stream("Count", 60_000).GetAsyncEnumerator())
            Assert.True(await Next(items));
        await using (var items = node.Client.InvokeStreamWith<int>(node.Id, node.Index("Count"),
                         Array.Empty<object>(), StreamMode.Pull, options).GetAsyncEnumerator())
            Assert.True(await Next(items));
        await Await(node.Remote._Invoke(add, new object[] { 1 }));

        Assert.Equal(new int?[] { 60_000, 60_000, 60_000, 60_000, null }, await node.Deadlines());
        Assert.Null(node.Model.Context!.TimeLeft);

        Assert.Equal(8, Convert.ToInt32(await Await(
            node.Client.StaticCall(typeId, node.Index("Twice"), new object[] { 4 }, options))));
        Assert.InRange(DeadlineModel.StaticContext!.TimeLeft!.Value.TotalMilliseconds, 40_000, 60_000);
        Assert.Equal(12, Convert.ToInt32(await Await(node.Client.CallWith("triple", new object[] { 4 }, options))));
        Assert.InRange(procedure!.TimeLeft!.Value.TotalMilliseconds, 40_000, 60_000);

        foreach (var action in new[] { EpPacketRequest.StaticCall, EpPacketRequest.ProcedureCall })
        {
            var packet = Snapshot(node.ClientSent).Single(x => x[0] == (0x60 | (byte)action));
            Assert.Equal(60_000, (await Leases.ReadCallRequest(packet, 5, (uint)packet.Length, Leases.CallTargetCount(action),
                new CallReadOptions { SenderParity = LeaseParity.Even, Connection = node.Server })).Deadline);
        }
    }

    [Fact]
    public async Task ACaller_GivesUpOnTime_AgainstANodeThatIgnoresTheDeadline_AndForgetsTheLateReply()
    {
        await using var node = await Start();
        node.Server.IgnoreDeadlines = true;
        node.Client.InlineTensorLimit = 1024;
        node.Server.InlineTensorLimit = 1024;
        var gate = node.Hold();

        var watch = Stopwatch.StartNew();
        await Exceeds(node.Call("Add", 500, 1), 500);
        Assert.InRange(watch.ElapsedMilliseconds, 499, 10_000);
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");

        // Its argument leases end, and the leases of its late result are released.
        await Exceeds(node.Call("Sum", 500, Big()), 500);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
        await Exceeds(node.Call("Make", 500, 64), 500);
        await WaitUntil(() => node.Model.Calls == 3, "the calls to run");
        gate.SetResult();
        await WaitUntil(() => node.AllReplies().Contains(EpPacketReply.Leased), "the late result");
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the caller to release the late result");
        Assert.Equal(0, node.Client.LeaseTables.HeldCount);

        node.Model.Gate = null;
        Assert.Equal(5, Convert.ToInt32(await Await(node.Call("Add", 60_000, 4))));
    }

    [Fact]
    public async Task ThePullOfAStream_FailsAtTheCaller_AgainstANodeThatIgnoresTheDeadline()
    {
        await using var node = await Start();
        node.Server.IgnoreDeadlines = true;
        node.Hold();
        var items = node.Stream("Count", 800).GetAsyncEnumerator();
        Assert.True(await Next(items));
        await Exceeds(items);
    }

    [Fact]
    public async Task TheLoadOfALeasedResult_CountsAgainstTheDeadline()
    {
        await using var node = await Start();
        node.Server.InlineTensorLimit = 1024;
        node.Server.LeaseTables.ServeReadDelay = TimeSpan.FromSeconds(5);

        await Exceeds(node.Call("Make", 1000, 64), 1000);
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the caller to release the result", 2500);
        Assert.Equal(0, node.Client.LeaseTables.HeldCount);
        Assert.Contains(EpPacketReply.Leased, node.AllReplies());
        Assert.DoesNotContain(EpPacketReply.PermissionError, node.AllReplies());
    }

    [Fact]
    public async Task ACallThatLoadsHandlesFirst_SendsWhatIsLeft_OrFailsWithoutSending()
    {
        await using var node = await Start();
        await using var other = await Start();
        other.Server.InlineTensorLimit = 1024;
        other.Server.LeaseTables.ServeReadDelay = TimeSpan.FromMilliseconds(400);

        async Task<object> Handle()
            => (await Await(other.Remote._InvokeLeased(other.Index("Make"), new object[] { 64 })))!;

        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(node.Call("Sum", 60_000, await Handle()))));
        Assert.InRange(Assert.Single(await node.Deadlines())!.Value, 40_000, 59_700);

        await Exceeds(node.Call("Sum", 150, await Handle()), 150);
        await Task.Delay(600);
        Assert.Single(await node.Deadlines());
        Assert.Equal(1, node.Model.Calls);
    }

    [Fact]
    public async Task AReplyBeforeTheDeadline_IsTheAnswer_AndACloseEndsTheCall()
    {
        await using var node = await Start();
        var gate = node.Hold();
        var call = node.Call("Add", 1500, 1);
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");
        gate.SetResult();
        Assert.Equal(2, Convert.ToInt32(await Await(call)));
        var token = node.Model.Context!.CancellationToken;
        await Task.Delay(1700);
        Assert.Equal(new[] { EpPacketReply.Completed }, node.AllReplies());
        Assert.False(token.IsCancellationRequested);

        node.Hold();
        call = node.Call("Add", 60_000, 1);
        await WaitUntil(() => node.Model.Calls == 2, "the call to run");
        node.Client.Destroy();
        Assert.NotEqual(ExceptionCode.DeadlineExceeded, (await Failure(call)).Code);
    }

    [Fact]
    public async Task AnInfiniteDeadline_IsNone()
    {
        await using var node = await Start();
        Assert.Equal(2, Convert.ToInt32(await Await(node.Remote._Invoke(node.Index("Add"), new object[] { 1 },
            new EpCallOptions { Deadline = System.Threading.Timeout.InfiniteTimeSpan }))));
        Assert.Equal(new int?[] { null }, await node.Deadlines());
    }

    [Fact]
    public async Task ADeadlineThatPassesWhileTheArgumentsAreLookedThrough_LeavesNoHandlePinned()
    {
        await using var node = await Start();
        node.Server.InlineTensorLimit = 1024;
        var handle = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 64 })))!;

        // The record takes longer than the deadline to look through.
        await Exceeds(node.Call("Sum", 200, handle, new SlowLayer()), 200);
        Assert.Equal(0, handle.Record.Pins);
        handle.Release();
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the release", 3000);
        Assert.Single(await node.Deadlines()); // of Make
    }

    [Fact]
    public async Task WhatAResultNeedsToBeRead_CountsAgainstTheDeadline()
    {
        await using var node = await Start();

        // Its reply holds a resource to attach, which the node does not come to.
        var call = node.Call("Other", 800);
        var sleep = node.Remote._Invoke(node.Index("Sleep"), new object[] { 3000 });
        await Exceeds(call, 800);
        Assert.Contains(EpPacketReply.Completed, node.AllReplies());
        Assert.Equal(3000, Convert.ToInt32(await Await(sleep)));
    }

    // ---- the node --------------------------------------------------------------------------

    [Fact]
    public async Task ADeadlineOfZero_IsAnsweredAsItArrives_BeforeItsTargetIsLookedUp()
    {
        await using var node = await Start();

        await Exceeds(SendRaw(node, EpPacketRequest.InvokeFunction,
            new object[] { node.Id, node.Index("Add") }, new object[] { 1 }, 0), 0);

        // No resource, procedure or type.
        await Exceeds(SendRaw(node, EpPacketRequest.InvokeFunction, new object[] { 4_000_000u, (ushort)0 }, Array.Empty<object>(), 0), 0);
        await Exceeds(SendRaw(node, EpPacketRequest.ProcedureCall, new object[] { "none" }, Array.Empty<object>(), 0), 0);
        await Exceeds(SendRaw(node, EpPacketRequest.StaticCall, new object[] { 0xFFFF_FFFFul, (ushort)0 }, Array.Empty<object>(), 0), 0);

        Assert.Equal(0, node.Model.Calls);
        Assert.Equal(4, node.Replies().Count);
        Assert.All(node.Replies().Values, replies => Assert.Equal(Refused, replies));
    }

    [Fact]
    public async Task ADeadlineThatIsNone_IsAnsweredParseError()
    {
        await using var node = await Start();
        var value = Leases.ComposeCallRequest(new object[] { node.Id, node.Index("Add") },
            new object[] { 1 }, new CallComposeOptions { Deadline = 250 }).Value;
        Assert.Equal(new byte[] { 0x08, 0xfa }, value[^2..]);
        value[^2] = 0x09; // Int8, -6

        var error = await Failure(node.Client.SendComposedRequest(EpPacketRequest.InvokeFunction, value).Reply);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParseError, error.Code);
        Assert.Contains(LeaseErrors.Deadline, error.Message);
        Assert.Equal(0, node.Model.Calls);
    }

    [Fact]
    public async Task ACallThatWaitsPastItsDeadlineForAdmission_IsAnsweredThen_AndNeverRuns()
    {
        await using var node = await Start(nodeOnly: true);
        node.Client.InlineTensorLimit = 1024;
        node.Server.MaximumArgumentLoad = 24 * 1024;
        var gate = node.Hold();
        var first = node.Remote._Invoke(node.Index("Sum"), new object[] { Big() });
        await WaitUntil(() => node.Model.Calls == 1, "the first call to run");

        await Exceeds(node.Call("Sum", 200, Big()), 200);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 1, "the second call's handle to end");
        Assert.Equal(16 * 1024, node.Server.LeaseTables.AdmittedArgumentLoad);

        gate.SetResult();
        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(first)));
        await WaitUntil(() => node.Server.LeaseTables.AdmittedArgumentLoad == 0, "the first call to end");
        await Task.Delay(50);
        Assert.Equal(1, node.Model.Calls);
        Assert.Equal(2, node.AllReplies().Length);
    }

    [Fact]
    public async Task ACallThatLoadsPastItsDeadline_StopsItsReads_AndNeverRuns()
    {
        await using var node = await Start(nodeOnly: true);
        node.Client.InlineTensorLimit = 1024;
        node.Client.LeaseTables.ServeReadDelay = TimeSpan.FromSeconds(5);

        await Exceeds(node.Call("Sum", 300, Big()), 300);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0
            && node.Server.LeaseTables.AdmittedArgumentLoad == 0, "the node to drop the call", 2500);
        await Task.Delay(100);
        Assert.Equal(0, node.Model.Calls);
        Assert.Equal(Refused, node.AllReplies());
        await WaitUntil(() => node.Client.LeaseTables.OwnedCount == 0, "the caller to end its lease");
    }

    [Fact]
    public async Task ACallARatePolicyDelaysPastItsDeadline_IsAnsweredThen_AndNeverRuns()
    {
        await using var node = await Start(nodeOnly: true);
        await Await(node.Remote._Invoke(node.Index("Rated"), Array.Empty<object>()));

        await Exceeds(node.Call("Rated", 100), 100);
        await Task.Delay(1200);
        Assert.Equal(1, node.Model.Calls);
        Assert.Equal(2, node.AllReplies().Length);
    }

    [Fact]
    public async Task ARunningFunction_IsTold_ItsLateResultIsDroppedUnleased_AndItsHandlesEndAsItReturns()
    {
        await using var node = await Start(nodeOnly: true);
        node.Client.InlineTensorLimit = 1024;
        node.Server.InlineTensorLimit = 1024;
        var gate = node.Hold();
        var calls = new[]
        {
            node.Call("Add", 1500, 1), node.Call("Refuse", 1500), node.Call("Make", 1500, 64), node.Call("Sum", 1500, Big()),
        };
        await WaitUntil(() => node.Model.Calls == 4, "the calls to run");
        var context = node.Model.Context!;
        Assert.False(context.CancellationToken.IsCancellationRequested);
        Assert.InRange(context.TimeLeft!.Value.TotalMilliseconds, 0, 1500);
        context.Progress(1, 2);

        foreach (var call in calls)
            await Exceeds(call, 1500);
        await WaitUntil(() => context.CancellationToken.IsCancellationRequested, "the signal");
        Assert.Equal(TimeSpan.Zero, context.TimeLeft);
        Assert.ThrowsAny<Exception>(() => context.Progress(2, 2));

        // The function may still use its tensor.
        Assert.Equal(1, node.Server.LeaseTables.HeldCount);
        Assert.Equal(16 * 1024, node.Server.LeaseTables.AdmittedArgumentLoad);

        gate.SetResult();
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0
            && node.Server.LeaseTables.AdmittedArgumentLoad == 0, "the function to return");
        await Task.Delay(100);
        Assert.Equal(0, node.Server.LeaseTables.OwnedCount);
        Assert.Equal(4, node.Replies().Count);
        Assert.All(node.Replies().Values, replies => Assert.Equal(Refused, replies.Where(x => x != EpPacketReply.Progress)));
    }

    [Fact]
    public async Task WhatARunningFunctionReadsFromALease_FailsAtTheDeadline()
    {
        await using var node = await Start(nodeOnly: true);
        node.Client.InlineTensorLimit = 1024;
        node.Client.LeaseTables.ServeReadDelay = TimeSpan.FromSeconds(5);
        var gate = node.Hold();

        await Exceeds(node.Call("Read", 1000, Big()), 1000);
        await WaitUntil(() => node.Model.ReadError != null, "the read to fail", 2500);
        // Its handle stays until it returns.
        Assert.Equal(1, node.Server.LeaseTables.HeldCount);
        gate.SetResult();
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the function to return");
        Assert.Equal(Refused, node.AllReplies());
    }

    [Fact]
    public async Task AfterTheDeadline_AFunctionReadsWhatItLoaded_AndNothingMore()
    {
        await using var node = await Start(nodeOnly: true);
        node.Client.InlineTensorLimit = 1024;
        var gate = node.Hold();
        var call = node.Call("ReadLater", 1500, Big(), Big());
        await WaitUntil(() => node.Model.Calls == 1, "the function to load one");
        await Exceeds(call, 1500);
        var reads = CountReads(node.Server);
        gate.SetResult();
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the function to return");

        Assert.Equal(new[] { 1f }, node.Model.LoadedRead);
        Assert.Equal(ExceptionCode.TransferFailed, Assert.IsType<AsyncException>(node.Model.ReadError).Code);
        Assert.Equal(0, reads.Value);
    }

    [Fact]
    public async Task ACallStoppedWhileItLoads_SendsNoOtherRead()
    {
        await using var node = await Start(nodeOnly: true);
        node.Client.InlineTensorLimit = 1024;
        node.Client.LeaseTables.ServeReadDelay = TimeSpan.FromSeconds(3);
        node.Server.LeaseReadWindow = 1;
        var reads = CountReads(node.Server);

        await Exceeds(node.Call("SumBoth", 500, Big(), Big()), 500);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the node to drop the call", 2000);
        Assert.Equal(1, reads.Value);
    }

    [Theory]
    [InlineData("SlowItems")]
    [InlineData("SlowChunk")]
    public async Task AnItemThePeersLimitsRefuseAfterTheDeadline_IsTheOnlyAnswer(string function)
    {
        await using var node = await Start(nodeOnly: true);
        node.Server.Session.RemoteHeaders.MaximumAllocationSize = 2000;

        if (function == "SlowItems")
            await Assert.ThrowsAsync<AsyncException>(async () => await Next(node.Stream(function, 400).GetAsyncEnumerator()));
        else
            Assert.Equal(ExceptionCode.ParserLimitExceeded, (await Failure(node.Call(function, 400))).Code);

        await Task.Delay(100);
        Assert.Equal(new[] { EpPacketReply.ExecutionError },
            node.Replies()[CallbackOf(node.ClientSent)].Where(x => x != EpPacketReply.Stream));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(400, true)] // passes while the item is composed
    [InlineData(1200, false)] // passes after it is refused
    public async Task ACallWhoseItemWasRefused_IsAnsweredOnce_AndEndsWhenItsFunctionReturns(int? deadline, bool slow)
    {
        await using var node = await Start(nodeOnly: true);
        node.Client.InlineTensorLimit = 1024;
        node.Server.Session.RemoteHeaders.MaximumAllocationSize = 2000;
        var gate = node.Hold();

        var error = await Failure(node.Remote._Invoke(node.Index("Refused"), new object[] { slow, Big() },
            new EpCallOptions { Deadline = deadline is int ms ? TimeSpan.FromMilliseconds(ms) : null }));
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        await WaitUntil(() => node.Model.Calls == 1, "the function to go on");
        await Task.Delay(slow || deadline == null ? 100 : 1500);

        // The function may still use its tensor.
        Assert.Equal(1, node.Server.LeaseTables.HeldCount);
        Assert.Equal(16 * 1024, node.Server.LeaseTables.AdmittedArgumentLoad);
        Assert.Equal(new[] { EpPacketReply.ExecutionError }, node.AllReplies());

        gate.SetResult();
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0
            && node.Server.LeaseTables.AdmittedArgumentLoad == 0, "the function to return");
        await Task.Delay(100);
        Assert.Equal(new[] { EpPacketReply.ExecutionError }, node.AllReplies());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(60_000)]
    public async Task AnItemRefusedOnAnotherThreadAsItsStreamStarts_IsTheOnlyAnswer(int? deadline)
    {
        await using var node = await Start();
        node.Server.Session.RemoteHeaders.MaximumAllocationSize = 2000;
        var items = node.Remote._InvokeStream<int>(node.Index("EarlyItem"), Array.Empty<object>(),
            new EpCallOptions { Deadline = deadline is int ms ? TimeSpan.FromMilliseconds(ms) : null }).GetAsyncEnumerator();

        var error = await Assert.ThrowsAsync<AsyncException>(async () =>
        {
            while (await Next(items))
            {
            }
        });
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        await Task.Delay(300);
        Assert.Equal(new[] { EpPacketReply.ExecutionError }, node.AllReplies());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(60_000)]
    public async Task AnItemRefusedOfAFunctionThereIsNoneOf_IsTheOnlyAnswer(int? deadline)
    {
        await using var node = await Start();
        var remote = (EpResource)await Task.Run(async () => await node.Client.Get("sys/nofunction")).WaitAsync(Patience);
        node.Server.Session.RemoteHeaders.MaximumAllocationSize = 2000;
        lock (node.NodeSent)
            node.NodeSent.Clear();

        var error = await Failure(remote._Invoke(remote.Instance.Definition.GetFunctionDefByName("Any").Index,
            Array.Empty<object>(), new EpCallOptions { Deadline = deadline is int ms ? TimeSpan.FromMilliseconds(ms) : null }));
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        await Task.Delay(100);
        Assert.Equal(new[] { EpPacketReply.ExecutionError }, node.AllReplies());
    }

    [Fact]
    public async Task AFunctionThatHeldTheThread_IsAnsweredOnce()
    {
        await using var node = await Start(nodeOnly: true);
        await Exceeds(node.Call("Block", 300), 300);
        await Task.Delay(400);
        Assert.Equal(1, node.Model.Calls);
        Assert.Equal(Refused, node.AllReplies());
    }

    [Fact]
    public async Task AProcedure_IsToldToo()
    {
        await using var node = await Start(nodeOnly: true);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InvocationContext? context = null;
        Func<InvocationContext, Task<int>> wait = async given =>
        {
            context = given;
            await gate.Task;
            return 1;
        };
        Map(node, "wait", wait);

        await Exceeds(node.Client.CallWith("wait", Array.Empty<object>(), Within(600)), 600);
        await WaitUntil(() => context!.CancellationToken.IsCancellationRequested, "the signal");
        gate.SetResult();
        await Task.Delay(50);
        Assert.Equal(Refused, node.AllReplies());
    }

    [Fact]
    public async Task AFunctionWhoseConnectionClosed_IsToldAtTheDeadline_AndNobodyIsAnswered()
    {
        await using var node = await Start();
        node.Hold();
        var call = node.Call("Add", 2000, 1);
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");
        node.Client.Destroy();
        await Failure(call);
        await WaitUntil(() => !node.Server.IsConnected, "the node's close");

        // The close cancels nothing that it did not.
        Assert.False(node.Model.Context!.CancellationToken.IsCancellationRequested);
        await WaitUntil(() => node.Model.Context!.CancellationToken.IsCancellationRequested, "the deadline");
        Assert.Empty(node.AllReplies());
    }

    [Fact]
    public async Task OfAnAnswerAndADeadlineThatRace_ExactlyOneIsSent()
    {
        await using var node = await Start(nodeOnly: true);
        var answered = 0;

        for (var round = 0; round < 2; round++)
        {
            // Then with the timers of both sides.
            node.Client.IgnoreDeadlines = round == 0;
            var calls = Enumerable.Range(0, 100).Select(i => node.Call("Wait", 40 + i % 25, 30 + i % 31)).ToArray();

            foreach (var call in calls)
            {
                try
                {
                    await Await(call);
                }
                catch (AsyncException ex)
                {
                    Assert.Equal(ExceptionCode.DeadlineExceeded, ex.Code);
                }
            }

            answered += calls.Length;
            await WaitUntil(() => node.Replies().Count == answered, "every call to be answered");
        }

        await Task.Delay(150);
        Assert.All(node.Replies().Values, replies => Assert.Single(replies));
        Assert.Equal(7, Convert.ToInt32(await Await(node.Call("Wait", 60_000, 7))));
    }

    // ---- streams ---------------------------------------------------------------------------

    /// <summary>The id of the first call among what a client sent.</summary>
    static uint CallbackOf(List<byte[]> sent)
        => BitConverter.ToUInt32(Snapshot(sent).First(x => x[0] == (0x60 | (byte)EpPacketRequest.InvokeFunction)), 1);

    [Fact]
    public async Task AHaltedStream_EndsAtItsDeadline()
    {
        await using var node = await Start(nodeOnly: true);
        var stream = node.Stream("Ticks", 1500);
        var items = stream.GetAsyncEnumerator();
        Assert.True(await Next(items));
        await Await(stream.Halt());

        await Assert.ThrowsAsync<AsyncException>(async () =>
        {
            while (await Next(items))
            {
            }
        });
        await WaitUntil(() => node.Model.CleanedUp, "the source to stop");
        await Task.Delay(50);
        var replies = node.Replies()[CallbackOf(node.ClientSent)];
        Assert.Equal(replies.Count - 1, replies.IndexOf(EpPacketReply.PermissionError));
    }

    [Fact]
    public async Task APullStream_EndsAtItsDeadline_WhateverItsSourceWaitsFor()
    {
        await using var node = await Start(nodeOnly: true);
        var gate = node.Hold();
        var items = node.Stream("Count", 1200).GetAsyncEnumerator();
        Assert.True(await Next(items));

        await Exceeds(items);
        await WaitUntil(() => node.Model.Context!.CancellationToken.IsCancellationRequested, "the signal");

        // An item it was making is not sent.
        gate.SetResult();
        await WaitUntil(() => node.Model.CleanedUp, "the source to be disposed");
        await Task.Delay(50);
        Assert.Equal(new[] { EpPacketReply.Stream, EpPacketReply.Chunk, EpPacketReply.PermissionError },
            node.Replies()[CallbackOf(node.ClientSent)]);
    }

    [Fact]
    public async Task APushStream_EndsAtItsDeadline_GivesBackItsLeases_AndSendsNoItemAfter()
    {
        await using var node = await Start(nodeOnly: true);
        node.Client.InlineTensorLimit = 1024;
        var items = node.Stream("Flood", 1200, Big()).GetAsyncEnumerator();
        var seen = 0;

        var error = await Assert.ThrowsAsync<AsyncException>(async () =>
        {
            while (await Next(items))
                seen++;
        });

        Assert.Equal(ExceptionCode.DeadlineExceeded, error.Code);
        Assert.True(seen > 0);
        await WaitUntil(() => node.Model.CleanedUp, "the source to be disposed");
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0
            && node.Server.LeaseTables.AdmittedArgumentLoad == 0, "the argument to be given back");
        var made = node.Model.Items;
        await Task.Delay(50);
        Assert.Equal(made, node.Model.Items);

        var replies = node.Replies()[CallbackOf(node.ClientSent)];
        Assert.Equal(replies.Count - 1, replies.IndexOf(EpPacketReply.PermissionError));
    }

    [Fact]
    public async Task AStreamWhoseCancellationCallbackThrows_IsDisposedAllTheSame()
    {
        await using var node = await Start(nodeOnly: true);
        node.Model.ThrowsWhenCancelled = true;
        var items = node.Stream("Count", 800).GetAsyncEnumerator();
        Assert.True(await Next(items));
        await WaitUntil(() => node.Model.CleanedUp, "the source to be disposed", 4000);
    }

    [Fact]
    public async Task AStreamTerminatedAsItsDeadlinePasses_IsAnsweredOnce()
    {
        await using var node = await Start(nodeOnly: true);
        var items = node.Stream("Count", 1000).GetAsyncEnumerator();
        Assert.True(await Next(items));
        var id = CallbackOf(node.ClientSent);
        Assert.InRange(id, 0u, 255u);
        var invocations = (System.Collections.IDictionary)typeof(EpConnection)
            .GetField("_invocations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(node.Server)!;

        // The deadline has answered, and before it ends the stream, the caller terminates it.
        AsyncReply? terminated = null;
        var capture = node.Server.PacketSent!;
        node.Server.PacketSent = packet =>
        {
            capture(packet);
            if (packet[0] != (0xA0 | (byte)EpPacketReply.PermissionError) || terminated != null)
                return;

            terminated = node.Client.SendComposedRequest(EpPacketRequest.TerminateExecution, new byte[] { 0x08, (byte)id }).Reply;
            SpinWait.SpinUntil(() => invocations.Count == 0, 5000);
            Thread.Sleep(100);
        };

        await WaitUntil(() => terminated != null, "the termination");
        await Await(terminated!);
        await WaitUntil(() => node.Model.CleanedUp, "the source to be disposed");
        await Task.Delay(50);
        Assert.Equal(new[] { EpPacketReply.Stream, EpPacketReply.Chunk, EpPacketReply.PermissionError }, node.Replies()[id]);
    }

    [Fact]
    public async Task AStreamThatIsTerminatedFirst_IsNotAnsweredByItsDeadline()
    {
        await using var node = await Start(nodeOnly: true);
        var stream = node.Stream("Count", 1500);
        Assert.True(await Next(stream.GetAsyncEnumerator()));
        await Await(stream.Terminate());
        await Task.Delay(1700);
        Assert.DoesNotContain(EpPacketReply.PermissionError, node.AllReplies());
    }

    // ---- a relay ---------------------------------------------------------------------------

    static AsyncReply CallVia(Relay relay, string function, int deadline, params object[] arguments)
        => relay.ViaRelay._Invoke(relay.Index(function), arguments, Within(deadline));

    [Fact]
    public async Task ARelay_SendsWhatIsLeft_AndACallWithoutADeadlineHasNone()
    {
        await using var relay = await StartRelay();
        var sent = Capture(relay.Upstream);
        await Await(CallVia(relay, "Make", 60_000, 2, 2));
        await Await(relay.Call("Make", 2, 2));

        var calls = await CallsIn(sent, relay.Origin.Server);
        Assert.Equal(2, calls.Length);
        Assert.InRange(calls[0].Deadline!.Value, 40_000, 59_999);
        Assert.Null(calls[1].Deadline);
    }

    [Fact]
    public async Task ARelay_EndsItsCallItself_WhenTheOriginIgnoresTheDeadline()
    {
        await using var relay = await StartRelay(downstreamInline: 1024, upstreamInline: 1024);
        relay.Origin.Server.IgnoreDeadlines = true;
        relay.Downstream.IgnoreDeadlines = true;
        relay.Origin.Server.LeaseTables.ServeReadDelay = TimeSpan.Zero;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        relay.Origin.Model.Gate = gate;

        var call = CallVia(relay, "Sum", 1500, Counting(64, 64));
        await WaitUntil(() => relay.Origin.Model.Calls == 1, "the origin to run it");
        Assert.Equal(ExceptionCode.DeadlineExceeded, (await Failure(call)).Code);

        gate.SetResult();
        await WaitUntil(() => relay.RelayEnd.LeaseTables.HeldCount == 0 && relay.Upstream.LeaseTables.OwnedCount == 0
            && relay.Origin.Server.LeaseTables.HeldCount == 0, "every lease to end");
    }

    [Fact]
    public async Task ARelayWithLessThanAMillisecondLeft_SendsNothingOn()
    {
        await using var relay = await StartRelay();
        relay.Downstream.IgnoreDeadlines = true;
        var sent = Capture(relay.Upstream);
        await Exceeds(CallVia(relay, "Make", 1, 2, 2), 1);
        await Task.Delay(100);
        Assert.Empty(await CallsIn(sent, relay.Origin.Server));
        Assert.Equal(0, relay.Origin.Model.Calls);
    }

    // ---- what is left behind ---------------------------------------------------------------

    [Fact]
    public async Task NoDeadlineLeavesAnExceptionUnobserved()
    {
        var unobserved = new List<string>();
        EventHandler<UnobservedTaskExceptionEventArgs> seen = (_, e) =>
        {
            foreach (var inner in e.Exception.Flatten().InnerExceptions)
                if (inner is AsyncException { Code: ExceptionCode.DeadlineExceeded })
                    lock (unobserved)
                        unobserved.Add(inner.ToString());
        };

        TaskScheduler.UnobservedTaskException += seen;
        try
        {
            await LeaveDeadlinesBehind();

            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(50);
            }

            lock (unobserved)
                Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= seen;
        }
    }

    static async Task LeaveDeadlinesBehind()
    {
        await using var node = await Start();
        node.Hold();
        await Exceeds(node.Call("Add", 100, 1), 100);

        foreach (var nodeOnly in new[] { true, false })
        {
            // A call and a stream nobody waits for, and a stream whose source still waits.
            node.Client.IgnoreDeadlines = nodeOnly;
            node.Call("Add", 100, 1);
            node.Stream("Count", 100);
            var items = node.Stream("Count", 600).GetAsyncEnumerator();
            Assert.True(await Next(items));
            await Exceeds(items);
        }
    }
}
