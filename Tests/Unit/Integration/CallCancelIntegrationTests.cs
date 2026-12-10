namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Permissions;
using Esiur.Security.RateLimiting;
using System.Diagnostics;
using static TensorCallIntegrationTests;

/// <summary>A static function that waits for a gate, to be cancelled.</summary>
[Resource]
public partial class CancelModel
{
    public static volatile TaskCompletionSource? Gate;

    public static volatile InvocationContext? Context;

    [Export]
    public static async Task<int> Twice(int x, InvocationContext context)
    {
        Context = context;
        if (Gate is { } gate)
            await gate.Task;
        return 2 * x;
    }
}

/// <summary>Refuses <c>TerminateExecution</c> when asked to, or takes its time to judge it.</summary>
sealed class TerminatePermissions : IPermissionsManager
{
    public volatile bool Refuse;

    public volatile int Delay;

    public Map<string, object> Settings { get; } = new();

    public Ruling Applicable(IResource resource, Session session, ActionType action, MemberDef member,
        object inquirer = null!)
    {
        if (action != ActionType.TerminateExecution)
            return Ruling.DontCare;

        if (Delay > 0)
            Thread.Sleep(Delay);

        return Refuse ? Ruling.Denied : Ruling.DontCare;
    }

    public bool Initialize(Map<string, object> settings, IResource resource) => true;
}

// Cancelling a call that is not a stream with TerminateExecution (docs/call-deadline.md, "Cancel"),
// between a client and a node. Ask sends a call with no cancel of the client's own, and Terminate
// the request, so that what the node does is seen.
[Collection("Integration")]
public class CallCancelIntegrationTests
{
    static readonly TimeSpan Patience = TensorCallIntegrationTests.Timeout;

    sealed class CancelNode : IAsyncDisposable
    {
        public IntegrationCluster Cluster = null!;
        public DeadlineModel Model = null!;
        public EpResource Remote = null!;
        public TerminatePermissions Managers = null!;

        /// <summary>The packets the node sent and those the client sent.</summary>
        public List<byte[]> NodeSent = null!, ClientSent = null!;

        public EpConnection Client => Cluster.Connection;
        public EpConnection Server = null!;

        public ushort Index(string function) => Remote.Instance.Definition.GetFunctionDefByName(function).Index;

        /// <summary>Calls a function with no cancel of the client's own, and gives its callback id.</summary>
        public (AsyncReply Reply, uint Id) Ask(string function, params object[] arguments)
        {
            var before = CallIds().Length;
            var reply = Remote._Invoke(Index(function), arguments);
            return (reply, CallIds()[before]);
        }

        public AsyncReply Call(string function, CancellationToken token, params object[] arguments)
            => Remote._Invoke(Index(function), arguments, new EpCallOptions { CancellationToken = token });

        /// <summary>The ids of the calls the client sent.</summary>
        public uint[] CallIds()
            => Snapshot(ClientSent)
                .Where(packet => packet[0] >> 5 == 3 && IsCall((EpPacketRequest)(packet[0] & 0x1F)))
                .Select(packet => BitConverter.ToUInt32(packet, 1))
                .ToArray();

        /// <summary>The ids of the calls the TerminateExecution requests the client sent name.</summary>
        public uint[] Terminations()
            => Snapshot(ClientSent)
                .Where(packet => packet[0] == (0x60 | (byte)EpPacketRequest.TerminateExecution))
                .Select(packet => (uint)Convert.ToUInt64(Codec.ParseSync(packet, 5, Cluster.ClientWarehouse).Item2))
                .ToArray();

        /// <summary>The ids of the TerminateExecution requests the client sent.</summary>
        public uint[] TerminationIds()
            => Snapshot(ClientSent)
                .Where(packet => packet[0] == (0x60 | (byte)EpPacketRequest.TerminateExecution))
                .Select(packet => BitConverter.ToUInt32(packet, 1))
                .ToArray();

        /// <summary>The replies of the node to one request.</summary>
        public EpPacketReply[] RepliesTo(uint id)
            => Snapshot(NodeSent)
                .Where(packet => packet[0] >> 6 == 2 && BitConverter.ToUInt32(packet, 1) == id)
                .Select(packet => (EpPacketReply)(packet[0] & 0x1F))
                .ToArray();

        /// <summary>The order in which the node sent its replies, by request id.</summary>
        public uint[] ReplyOrder()
            => Snapshot(NodeSent)
                .Where(packet => packet[0] >> 6 == 2)
                .Select(packet => BitConverter.ToUInt32(packet, 1))
                .ToArray();

        public TaskCompletionSource Hold()
            => Model.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync()
        {
            Model.Gate?.TrySetResult();
            CancelModel.Gate?.TrySetResult();
            return Cluster.DisposeAsync();
        }
    }

    static bool IsCall(EpPacketRequest request)
        => request == EpPacketRequest.InvokeFunction || request == EpPacketRequest.StaticCall
           || request == EpPacketRequest.ProcedureCall;

    static async Task<CancelNode> Start()
    {
        DeadlineModel model = null!;
        var managers = new TerminatePermissions();
        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            warehouse.RegisterPermissionsManager(managers);
            warehouse.AddRatePolicy(new BurstRatePolicy("deadline")
            {
                PermitLimit = 1,
                Period = TimeSpan.FromMilliseconds(500),
                QueueLimit = 1,
            });
            model = await warehouse.Put("sys/deadline", new DeadlineModel());
            await warehouse.Put("sys/cancel", new CancelModel());
        }).WaitAsync(Patience);

        await WaitUntil(() => cluster.Server.Connections.Count == 1
            && cluster.Server.Connections.First().IsLeaseSessionOpen && cluster.Connection.IsLeaseSessionOpen, "the node's end");
        cluster.Connection.AutoReconnect = false;
        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/deadline")).WaitAsync(Patience);
        var server = cluster.Server.Connections.First();
        CancelModel.Gate = null;
        CancelModel.Context = null;

        return new CancelNode
        {
            Cluster = cluster,
            Model = model,
            Remote = remote,
            Managers = managers,
            Server = server,
            NodeSent = Capture(server),
            ClientSent = Capture(cluster.Connection),
        };
    }

    /// <summary>Sends <c>TerminateExecution</c> for the call <paramref name="id"/>.</summary>
    static AsyncReply Terminate(CancelNode node, uint id)
    {
        Assert.InRange(id, 0u, 255u);
        return node.Client.SendComposedRequest(EpPacketRequest.TerminateExecution, new byte[] { 0x08, (byte)id }).Reply;
    }

    static async Task IsCancelled(AsyncReply reply)
    {
        var error = await Failure(reply);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.Cancelled, error.Code);
        Assert.Equal("The call was cancelled.", error.Message);
    }

    static async Task IsNotAllowed(AsyncReply reply)
    {
        var error = await Failure(reply);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.NotAllowed, error.Code);
    }

    static int Served(EpConnection connection)
    {
        var served = (System.Collections.IDictionary)typeof(EpConnection)
            .GetField("_servedCalls", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(connection)!;
        lock (typeof(EpConnection)
            .GetField("_invocationsLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(connection)!)
            return served.Count;
    }

    static int Pending(EpConnection connection)
    {
        var requests = typeof(EpConnection)
            .GetField("_requests", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(connection)!;
        return (int)requests.GetType().GetProperty("Count")!.GetValue(requests)!;
    }

    static Tensor<float> Big() => Counting(64, 64); // 16 KiB

    static readonly EpPacketReply[] Refused = { EpPacketReply.PermissionError };

    // ---- the node --------------------------------------------------------------------------

    [Fact]
    public async Task ARunningFunction_IsCancelled_AnsweredOnceBeforeTheRequest_AndItsLateResultIsDropped()
    {
        await using var node = await Start();
        node.Server.InlineTensorLimit = 1024;
        var gate = node.Hold();
        var (reply, id) = node.Ask("Add", 1);
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");
        var context = node.Model.Context!;
        Assert.False(context.CancellationToken.IsCancellationRequested);

        var terminated = Terminate(node, id);
        Assert.Null(await Await(terminated));
        await IsCancelled(reply);
        Assert.True(context.CancellationToken.IsCancellationRequested);
        Assert.True(context.Cancelled);
        Assert.Throws<Exception>(() => context.Progress(1, 2));

        // The call is answered before the request.
        var order = node.ReplyOrder();
        Assert.True(Array.IndexOf(order, id) < Array.LastIndexOf(order, node.TerminationIds().Single()));
        Assert.Equal(0, Served(node.Server));

        gate.SetResult();
        await Task.Delay(50);
        Assert.Equal(Refused, node.RepliesTo(id));
        // A second one finds no call in progress.
        await IsNotAllowed(Terminate(node, id));
    }

    [Fact]
    public async Task ALeasedResultThatComesAfterACancel_IsDroppedUnleased()
    {
        await using var node = await Start();
        node.Server.InlineTensorLimit = 1024;
        var gate = node.Hold();
        var (reply, id) = node.Ask("Make", 64);
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");

        await Await(Terminate(node, id));
        await IsCancelled(reply);
        gate.SetResult();
        await Task.Delay(100);
        Assert.Equal(0, node.Server.LeaseTables.OwnedCount);
        Assert.Equal(Refused, node.RepliesTo(id));
    }

    [Fact]
    public async Task AStaticCall_IsCancelled()
    {
        await using var node = await Start();
        var gate = CancelModel.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = (EpResource)await Task.Run(async () => await node.Client.Get("sys/cancel")).WaitAsync(Patience);
        var definition = cancel.Instance.Definition;
        var reply = node.Client.StaticCall(definition.Id, definition.GetFunctionDefByName("Twice").Index, new object[] { 2 },
            new EpCallOptions());
        await WaitUntil(() => CancelModel.Context != null, "the call to run");
        var id = node.CallIds().Single();

        await Await(Terminate(node, id));
        await IsCancelled(reply);
        Assert.True(CancelModel.Context!.CancellationToken.IsCancellationRequested);
        Assert.True(CancelModel.Context.Cancelled);
        gate.SetResult();
        await Task.Delay(20);
        Assert.Equal(Refused, node.RepliesTo(id));
    }

    [Fact]
    public async Task AProcedure_IsCancelled()
    {
        await using var node = await Start();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InvocationContext? context = null;
        Func<InvocationContext, Task<int>> wait = async given =>
        {
            context = given;
            await gate.Task;
            return 1;
        };
        node.Cluster.Server.Calls.Add("wait", new EpServer.CallInfo
        {
            Delegate = wait,
            Definition = FunctionDef.MakeFunctionDef(node.Cluster.ServerWarehouse, typeof(DeadlineModel), wait.Method, 0, "wait", null),
        });

        var reply = node.Client.CallWith("wait", Array.Empty<object>(), new EpCallOptions());
        await WaitUntil(() => context != null, "the call to run");
        var id = node.CallIds().Single();
        await Await(Terminate(node, id));
        await IsCancelled(reply);
        Assert.True(context!.CancellationToken.IsCancellationRequested);
        gate.SetResult();
        await Task.Delay(20);
        Assert.Equal(Refused, node.RepliesTo(id));
    }

    [Fact]
    public async Task ACallLoadingItsArguments_StopsLoading_AndDoesNotRun()
    {
        await using var node = await Start();
        node.Client.InlineTensorLimit = 1024;
        node.Client.LeaseTables.ServeReadDelay = TimeSpan.FromSeconds(3);
        var reads = CountReads(node.Server);
        var (reply, id) = node.Ask("Sum", Big());
        await WaitUntil(() => reads.Value > 0, "the node to read");

        await Await(Terminate(node, id));
        await IsCancelled(reply);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0
            && node.Server.LeaseTables.AdmittedArgumentLoad == 0, "the node to drop its handles", 2000);
        await Task.Delay(100);
        Assert.Equal(0, node.Model.Calls);
        Assert.Equal(Refused, node.RepliesTo(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallWaitingForAdmission_LeavesTheQueue_AndTheNextOneGoesOn(bool process)
    {
        await using var node = await Start();
        node.Client.InlineTensorLimit = 1024;
        if (process)
            node.Cluster.ServerWarehouse.Configuration.MaximumArgumentLoad = 24 * 1024;
        else
            node.Server.MaximumArgumentLoad = 24 * 1024;

        var gate = node.Hold();
        var first = node.Remote._Invoke(node.Index("Sum"), new object[] { Big() });
        await WaitUntil(() => node.Model.Calls == 1, "the first call to run");
        var second = node.Ask("Sum", Big());
        var third = node.Ask("Sum", Big());
        await Task.Delay(100);
        Assert.Equal(1, node.Model.Calls);

        await Await(Terminate(node, second.Id));
        await IsCancelled(second.Reply);
        gate.SetResult();
        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(first)));
        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(third.Reply)));
        Assert.Equal(2, node.Model.Calls);
        await WaitUntil(() => node.Server.LeaseTables.AdmittedArgumentLoad == 0
            && node.Server.LeaseTables.HeldCount == 0, "the admissions to end");
        Assert.Equal(Refused, node.RepliesTo(second.Id));
    }

    [Fact]
    public async Task ACallARatePolicyDelays_IsCancelled_AndNeverRuns()
    {
        await using var node = await Start();
        await Await(node.Remote._Invoke(node.Index("Rated"), Array.Empty<object>()));

        var (reply, id) = node.Ask("Rated");
        await Task.Delay(50);
        await Await(Terminate(node, id));
        await IsCancelled(reply);
        await Task.Delay(800);
        Assert.Equal(1, node.Model.Calls);
        Assert.Equal(Refused, node.RepliesTo(id));
    }

    [Fact]
    public async Task ACallbackIdWithNoCallInProgress_IsNotAllowed()
    {
        await using var node = await Start();
        await IsNotAllowed(Terminate(node, 200));

        var (reply, id) = node.Ask("Add", 1);
        Assert.Equal(2, Convert.ToInt32(await Await(reply)));
        await IsNotAllowed(Terminate(node, id));
        Assert.Equal(new[] { EpPacketReply.Completed }, node.RepliesTo(id));
        Assert.Equal(0, Served(node.Server));
    }

    [Fact]
    public async Task ACallWhoseManagersRefuseTheRequest_GoesOn()
    {
        await using var node = await Start();
        node.Managers.Refuse = true;
        var gate = node.Hold();
        var (reply, id) = node.Ask("Add", 1);
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");

        await IsNotAllowed(Terminate(node, id));
        Assert.False(node.Model.Context!.CancellationToken.IsCancellationRequested);
        gate.SetResult();
        Assert.Equal(2, Convert.ToInt32(await Await(reply)));
        Assert.Equal(new[] { EpPacketReply.Completed }, node.RepliesTo(id));
    }

    [Fact]
    public async Task ARunningStream_EndsAsItAlwaysHas_Completed()
    {
        await using var node = await Start();
        node.Hold();
        var items = node.Remote._InvokeStream<int>(node.Index("Count"), Array.Empty<object>(), new EpCallOptions())
            .GetAsyncEnumerator();
        Assert.True(await Task.Run(async () => await items.MoveNextAsync()).WaitAsync(Patience));
        var id = node.CallIds().Single();

        Assert.Null(await Await(Terminate(node, id)));
        node.Model.Gate!.SetResult();
        await WaitUntil(() => node.Model.CleanedUp, "the source to be closed");
        await Task.Delay(20);
        Assert.Equal(new[] { EpPacketReply.Stream, EpPacketReply.Chunk, EpPacketReply.Completed }, node.RepliesTo(id));
        Assert.False(node.Model.Context!.Cancelled);
        Assert.Equal(0, Served(node.Server));
    }

    [Fact]
    public async Task ACallWhoseDeadlinePassesWhileTheManagersJudgeTheRequest_IsAnsweredOnce()
    {
        await using var node = await Start();
        node.Hold();
        node.Client.IgnoreDeadlines = true;
        var reply = node.Remote._Invoke(node.Index("Add"), new object[] { 1 },
            new EpCallOptions { Deadline = TimeSpan.FromMilliseconds(300) });
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");
        var id = node.CallIds().Single();

        // The deadline passes while the managers judge the request.
        node.Managers.Delay = 500;
        await IsNotAllowed(Terminate(node, id));
        Assert.Equal(ExceptionCode.DeadlineExceeded, (await Failure(reply)).Code);
        Assert.Equal(Refused, node.RepliesTo(id));
        Assert.False(node.Model.Context!.Cancelled);
    }

    [Fact]
    public async Task ACallCancelledBeforeItsDeadline_IsAnsweredOnce()
    {
        await using var node = await Start();
        var gate = node.Hold();
        node.Client.IgnoreDeadlines = true;
        var reply = node.Remote._Invoke(node.Index("Add"), new object[] { 1 },
            new EpCallOptions { Deadline = TimeSpan.FromMilliseconds(150) });
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");
        var id = node.CallIds().Single();

        await Await(Terminate(node, id));
        await IsCancelled(reply);
        await Task.Delay(250);
        gate.SetResult();
        await Task.Delay(20);
        Assert.True(node.Model.Context!.Cancelled);
        Assert.Equal(Refused, node.RepliesTo(id));
    }

    // ---- the caller ------------------------------------------------------------------------

    [Fact]
    public async Task ACaller_FailsTheCallAtOnce_SendsTerminateExecution_AndTheNodeStopsTheFunction()
    {
        await using var node = await Start();
        var gate = node.Hold();
        using var cancel = new CancellationTokenSource();
        var reply = node.Call("Add", cancel.Token, 1);
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");
        var id = node.CallIds().Single();

        cancel.Cancel();
        Assert.True(reply.Failed);
        await IsCancelled(reply);
        Assert.Equal(new[] { id }, node.Terminations());
        await WaitUntil(() => node.Model.Context!.CancellationToken.IsCancellationRequested, "the function to be told");
        await WaitUntil(() => Pending(node.Client) == 0, "the answer to the request");
        gate.SetResult();
        await Task.Delay(20);
        Assert.Equal(Refused, node.RepliesTo(id));

        node.Model.Gate = null;
        Assert.Equal(5, Convert.ToInt32(await Await(node.Remote._Invoke(node.Index("Add"), new object[] { 4 }))));
    }

    [Fact]
    public async Task ATokenAlreadyCancelled_SendsNothing_AndAnInvalidDeadlineIsReportedFirst()
    {
        await using var node = await Start();
        var cancelled = new CancellationToken(true);

        await IsCancelled(node.Call("Add", cancelled, 1));
        await IsCancelled(node.Remote._InvokeStream<int>(node.Index("Count"), Array.Empty<object>(),
            new EpCallOptions { CancellationToken = cancelled }));

        var error = await Failure(node.Remote._Invoke(node.Index("Add"), new object[] { 1 },
            new EpCallOptions { CancellationToken = cancelled, Deadline = TimeSpan.Zero }));
        Assert.Equal(ExceptionCode.DeadlineExceeded, error.Code);

        Assert.Empty(Snapshot(node.ClientSent));
        Assert.Equal(0, Pending(node.Client));
    }

    [Fact]
    public async Task ACancelAfterTheAnswer_SendsNothing()
    {
        await using var node = await Start();
        using var cancel = new CancellationTokenSource();
        Assert.Equal(2, Convert.ToInt32(await Await(node.Call("Add", cancel.Token, 1))));
        cancel.Cancel();
        Assert.Empty(node.Terminations());
        Assert.Equal(0, Pending(node.Client));
    }

    [Fact]
    public async Task ACancel_EndsTheArgumentLeases_SoANodeThatLoadsStops()
    {
        await using var node = await Start();
        // A node that may not cancel the call: only the leases stop it.
        node.Managers.Refuse = true;
        node.Client.InlineTensorLimit = 1024;
        node.Client.LeaseTables.ServeReadDelay = TimeSpan.FromSeconds(3);
        var reads = CountReads(node.Server);
        using var cancel = new CancellationTokenSource();
        var reply = node.Call("Sum", cancel.Token, Big());
        await WaitUntil(() => reads.Value > 0, "the node to read");

        cancel.Cancel();
        await IsCancelled(reply);
        Assert.Contains(Snapshot(node.ClientSent), packet => packet[0] >> 6 == 0
            && (packet[0] & 0x1F) == (byte)EpPacketNotification.LeaseEnded);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the node to drop its handles", 2500);
        Assert.Equal(0, node.Model.Calls);
    }

    [Fact]
    public async Task ACallCancelledWhileTheHandlesOfAnotherConnectionLoad_SendsNothing()
    {
        await using var node = await Start();
        await using var other = await Start();
        other.Server.InlineTensorLimit = 1024;
        var handle = await Await(other.Remote._InvokeLeased(other.Index("Make"), new object[] { 64 }));
        other.Server.LeaseTables.ServeReadDelay = TimeSpan.FromMilliseconds(500);

        using var cancel = new CancellationTokenSource();
        var reply = node.Call("Sum", cancel.Token, handle!);
        await Task.Delay(100);
        cancel.Cancel();
        await IsCancelled(reply);
        await Task.Delay(700);
        Assert.Empty(node.CallIds());
        Assert.Empty(node.Terminations());
        Assert.Equal(0, node.Model.Calls);
    }

    [Fact]
    public async Task ACaller_IgnoresNotAllowed_AndTheLateReply_LeavingNothingUnobserved()
    {
        var unobserved = new List<string>();
        EventHandler<UnobservedTaskExceptionEventArgs> seen = (_, e) =>
        {
            foreach (var inner in e.Exception.Flatten().InnerExceptions)
                if (inner is AsyncException { Code: ExceptionCode.Cancelled or ExceptionCode.NotAllowed })
                    lock (unobserved)
                        unobserved.Add(inner.ToString());
        };

        TaskScheduler.UnobservedTaskException += seen;
        try
        {
            await IgnoreTheAnswers();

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

    static async Task IgnoreTheAnswers()
    {
        await using var node = await Start();
        node.Managers.Refuse = true;
        var gate = node.Hold();
        using var cancel = new CancellationTokenSource();
        var reply = node.Call("Add", cancel.Token, 1);
        await WaitUntil(() => node.Model.Calls == 1, "the call to run");
        var id = node.CallIds().Single();

        cancel.Cancel();
        await IsCancelled(reply);
        await WaitUntil(() => Pending(node.Client) == 0, "the answer to the request");
        Assert.Equal(Refused, node.RepliesTo(node.TerminationIds().Single()));
        gate.SetResult();
        await WaitUntil(() => node.RepliesTo(id).Length == 1, "the late reply");
        Assert.Equal(new[] { EpPacketReply.Completed }, node.RepliesTo(id));
        Assert.True(node.Client.IsConnected);

        node.Model.Gate = null;
        Assert.Equal(5, Convert.ToInt32(await Await(node.Remote._Invoke(node.Index("Add"), new object[] { 4 }))));
    }

    [Fact]
    public async Task ACaller_EndsAStream_WhichTheNodeEndsCompleted()
    {
        await using var node = await Start();
        var gate = node.Hold();
        using var cancel = new CancellationTokenSource();
        var items = node.Remote._InvokeStream<int>(node.Index("Count"), Array.Empty<object>(),
            new EpCallOptions { CancellationToken = cancel.Token }).GetAsyncEnumerator();
        Assert.True(await Task.Run(async () => await items.MoveNextAsync()).WaitAsync(Patience));
        var id = node.CallIds().Single();

        cancel.Cancel();
        var error = await Assert.ThrowsAsync<AsyncException>(async () =>
            await Task.Run(async () => await items.MoveNextAsync()).WaitAsync(Patience));
        Assert.Equal(ExceptionCode.Cancelled, error.Code);
        Assert.Equal(new[] { id }, node.Terminations());

        await WaitUntil(() => node.RepliesTo(id).Contains(EpPacketReply.Completed), "the end of the stream");
        gate.SetResult();
        await WaitUntil(() => node.Model.CleanedUp, "the source to be closed");
        await WaitUntil(() => Pending(node.Client) == 0, "every request to be answered");
        Assert.Equal(new[] { EpPacketReply.Stream, EpPacketReply.Chunk, EpPacketReply.Completed }, node.RepliesTo(id));
    }

    // ---- a relay ---------------------------------------------------------------------------

    [Fact]
    public async Task ARelay_PassesACancelOn_ToTheCallItSentOn()
    {
        await using var relay = await StartRelay();
        var upstream = Capture(relay.Upstream);
        var origin = Capture(relay.Origin.Server);
        var gate = relay.Origin.Model.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cancel = new CancellationTokenSource();
        var reply = relay.ViaRelay._Invoke(relay.Index("Make"), new object[] { 2, 2 },
            new EpCallOptions { CancellationToken = cancel.Token });
        await WaitUntil(() => relay.Origin.Model.Calls == 1, "the call to reach the origin");
        var sentOn = BitConverter.ToUInt32(Snapshot(upstream)
            .First(packet => packet[0] == (0x60 | (byte)EpPacketRequest.InvokeFunction)), 1);

        cancel.Cancel();
        await IsCancelled(reply);

        // The relay is told, and tells the origin, which answers the call it was sent Cancelled.
        await WaitUntil(() => Snapshot(upstream).Any(packet =>
            packet[0] == (0x60 | (byte)EpPacketRequest.TerminateExecution)), "the relay to cancel the call it sent on");
        await WaitUntil(() => Snapshot(origin).Any(packet => packet[0] >> 6 == 2
            && BitConverter.ToUInt32(packet, 1) == sentOn), "the origin to answer");
        var answer = Snapshot(origin).First(packet => packet[0] >> 6 == 2 && BitConverter.ToUInt32(packet, 1) == sentOn);
        Assert.Equal(EpPacketReply.PermissionError, (EpPacketReply)(answer[0] & 0x1F));

        gate.SetResult();
        await WaitUntil(() => Pending(relay.Upstream) == 0, "the relay's requests to be answered");
        await Task.Delay(50);
        Assert.Single(Snapshot(origin), packet => packet[0] >> 6 == 2 && BitConverter.ToUInt32(packet, 1) == sentOn);
    }

    [Fact]
    public async Task ARelay_DoesNotPassItsDeadlineOn_AsACancel()
    {
        await using var relay = await StartRelay();
        relay.Downstream.IgnoreDeadlines = true;
        var upstream = Capture(relay.Upstream);
        var gate = relay.Origin.Model.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reply = relay.ViaRelay._Invoke(relay.Index("Make"), new object[] { 2, 2 },
            new EpCallOptions { Deadline = TimeSpan.FromMilliseconds(400) });
        Assert.Equal(ExceptionCode.DeadlineExceeded, (await Failure(reply)).Code);
        await Task.Delay(200);
        gate.SetResult();
        Assert.DoesNotContain(Snapshot(upstream), packet => packet[0] == (0x60 | (byte)EpPacketRequest.TerminateExecution));
    }
}
