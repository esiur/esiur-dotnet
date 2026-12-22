using System.Threading.Channels;
using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;
using Esiur.Serving;
using Esiur.Tests.Unit.Integration;
using static Esiur.Tests.Unit.Integration.TensorCallIntegrationTests;

namespace Esiur.Tests.Unit.Serving;

/// <summary>
/// A model served behind a batcher: <c>classify</c> takes rows <c>[n, 4]</c> and gives, for each
/// row, its sum and its first value, <c>[n, 2]</c>. Each batch waits until a test lets it finish,
/// unless <see cref="Hold"/> is off.
/// </summary>
[Resource]
public partial class ServedClassifier
{
    internal sealed record Run(Tensor<float> Batch, CancellationToken Token, TaskCompletionSource Release);

    readonly Channel<Run> started = Channel.CreateUnbounded<Run>();
    internal readonly Batcher<Tensor<float>, Tensor<float>> Batcher;
    internal readonly List<int> Rows = new();
    internal volatile bool Hold = true;

    public ServedClassifier(BatcherOptions options)
    {
        Batcher = Esiur.Serving.Batcher.ForTensors<float, float>(async (batch, token) =>
        {
            var run = new Run(batch, token, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            lock (Rows)
                Rows.Add(batch.Shape[0]);
            started.Writer.TryWrite(run);

            if (Hold)
                await run.Release.Task;

            var result = new Tensor<float>(batch.Shape[0], 2);
            for (var row = 0; row < batch.Shape[0]; row++)
            {
                result[row, 0] = batch[row, 0] + batch[row, 1] + batch[row, 2] + batch[row, 3];
                result[row, 1] = batch[row, 0];
            }
            return result;
        }, options);
    }

    internal async Task<Run> Next() => await started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));

    [Export("classify")]
    [return: TensorShape(-1, 2)]
    public Task<Tensor<float>> Classify([TensorShape(-1, 4)] Tensor<float> rows, InvocationContext context)
        => Batcher.RunAsync(rows, context);

    /// <summary>Raises a <c>Busy</c> of its own, as it is (docs/serving.md, "Decisions", 2).</summary>
    [Export]
    public int RaiseBusy() => throw new AsyncException(ErrorType.Management, (ushort)ExceptionCode.Busy, "Try another node.");

    [Export]
    public async Task<int> RaiseBusyLater()
    {
        await Task.Yield();
        throw new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.Busy, "Try another node later.");
    }

    [Export]
    public AsyncReply<int> RaiseBusyReply()
    {
        var reply = new AsyncReply<int>();
        reply.TriggerError(new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.Busy, "Try another node, replied."));
        return reply;
    }

    [Export]
    public int RaisePlain() => throw new InvalidOperationException("A plain failure.");
}

// A served model between clients and a node (docs/serving.md): batching across clients, Busy, and
// the end of a call while it waits and while its batch runs.
[Collection("Integration")]
public class ServingIntegrationTests
{
    static readonly TimeSpan Patience = TensorCallIntegrationTests.Timeout;

    sealed class Node : IAsyncDisposable
    {
        public IntegrationCluster Cluster = null!;
        public ServedClassifier Model = null!;
        public EpResource Remote = null!;
        public readonly List<(Warehouse Warehouse, EpConnection Connection)> Others = new();

        public ushort Index(string function) => Remote.Instance.Definition.GetFunctionDefByName(function).Index;

        public AsyncReply Classify(Tensor<float> rows, EpCallOptions? options = null)
            => Classify(Remote, rows, options);

        public AsyncReply Classify(EpResource remote, Tensor<float> rows, EpCallOptions? options = null)
            => options == null
                ? remote._Invoke(Index("classify"), new object[] { rows })
                : remote._Invoke(Index("classify"), new object[] { rows }, options);

        /// <summary>Another client of the node, with a connection of its own.</summary>
        public async Task<(EpConnection Connection, EpResource Remote)> Connect()
        {
            var warehouse = new Warehouse();
            warehouse.RegisterAuthenticationProvider(new TestClientAuthProvider());
            var connection = await Task.Run(async () => await warehouse.Get<EpConnection>(
                $"ep://localhost:{Cluster.Port}", new EpConnectionContext
                {
                    AuthenticationMode = AuthenticationMode.InitializerIdentity,
                    Identity = "tester",
                    AuthenticationProtocol = PasswordAuthenticationProvider.ProtocolName,
                    Domain = "test",
                    AutoReconnect = false,
                })).WaitAsync(Patience);
            Others.Add((warehouse, connection));
            var remote = (EpResource)await Task.Run(async () => await connection.Get("sys/served")).WaitAsync(Patience);
            return (connection, remote);
        }

        public async ValueTask DisposeAsync()
        {
            Model.Hold = false;
            await Model.Batcher.CloseAsync(TimeSpan.Zero);
            foreach (var (_, connection) in Others)
                try { connection.Destroy(); } catch { }
            await Cluster.DisposeAsync();
        }
    }

    static async Task<Node> Start(BatcherOptions? options = null)
    {
        options ??= new BatcherOptions();
        options.StatusInterval = TimeSpan.FromMilliseconds(20);
        var model = new ServedClassifier(options);

        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            await warehouse.Put("sys/served", model);
            await warehouse.Put("sys/served/status", model.Batcher.Status);
        }).WaitAsync(Patience);

        await WaitUntil(() => cluster.Server.Connections.Count == 1, "the node's end");
        cluster.Connection.AutoReconnect = false;
        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/served")).WaitAsync(Patience);
        return new Node { Cluster = cluster, Model = model, Remote = remote };
    }

    /// <summary><paramref name="count"/> rows whose first value is <paramref name="first"/>, then one more each.</summary>
    static Tensor<float> Rows(float first, int count)
        => new(Enumerable.Range(0, count).SelectMany(i => new[] { first + i, 1f, 1f, 1f }).ToArray(), count, 4);

    static void IsClassified(object? result, float first, int count)
    {
        var tensor = Assert.IsType<Tensor<float>>(result);
        Assert.Equal(new[] { count, 2 }, tensor.Shape);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(first + i + 3, tensor[i, 0]);
            Assert.Equal(first + i, tensor[i, 1]);
        }
    }

    static async Task IsBusy(AsyncReply reply, string message)
    {
        var error = await Failure(reply);
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(52, (int)error.Code);
        Assert.Equal(ExceptionCode.Busy, error.Code);
        Assert.Equal(message, error.Message);
    }

    static async Task Ended(AsyncReply reply, ExceptionCode code)
    {
        var error = await Failure(reply);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public async Task CallsOfSeveralClientsAtOnce_RunInOneBatch()
    {
        await using var node = await Start();
        var first = node.Classify(Rows(100, 1));
        var held = await node.Model.Next();

        var clients = new List<EpResource>();
        for (var i = 0; i < 3; i++)
            clients.Add((await node.Connect()).Remote);

        var calls = clients.Select((remote, i) => node.Classify(remote, Rows(i * 10, i + 1))).ToList();
        calls.Add(node.Classify(Rows(50, 2)));
        await WaitUntil(() => node.Model.Batcher.Status.QueueDepth == 4, "the calls to wait");

        held.Release.SetResult();
        IsClassified(await Await(first), 100, 1);

        var batch = await node.Model.Next();
        Assert.Equal(1 + 2 + 3 + 2, batch.Batch.Shape[0]);
        batch.Release.SetResult();

        for (var i = 0; i < 3; i++)
            IsClassified(await Await(calls[i]), i * 10, i + 1);
        IsClassified(await Await(calls[3]), 50, 2);

        lock (node.Model.Rows)
            Assert.Equal(new[] { 1, 8 }, node.Model.Rows);
    }

    [Fact]
    public async Task AFullQueue_ReachesTheCaller_AsBusy52()
    {
        await using var node = await Start(new BatcherOptions { QueueLimit = 1 });
        var running = node.Classify(Rows(0, 1));
        var held = await node.Model.Next();
        var waiting = node.Classify(Rows(1, 1));
        await WaitUntil(() => node.Model.Batcher.Status.QueueDepth == 1, "the call to wait");

        await IsBusy(node.Classify(Rows(2, 1)), "The queue is full: 1 calls are waiting.");

        held.Release.SetResult();
        (await node.Model.Next()).Release.SetResult();
        IsClassified(await Await(running), 0, 1);
        IsClassified(await Await(waiting), 1, 1);
    }

    [Fact]
    public async Task AStoppingService_IsBusy()
    {
        await using var node = await Start();
        node.Model.Hold = false;
        await node.Model.Batcher.CloseAsync(TimeSpan.FromSeconds(5));
        await IsBusy(node.Classify(Rows(0, 1)), "The service is stopping.");
    }

    // ---- the end of a call ---------------------------------------------------------------

    public enum Ending { Deadline, Cancel, Close }

    /// <summary>Calls with an ending of the kind asked for, from a client of its own for a close.</summary>
    static async Task<(AsyncReply Reply, Func<Task> End)> Ask(Node node, Tensor<float> rows, Ending ending)
    {
        switch (ending)
        {
            case Ending.Deadline:
                return (node.Classify(rows, new EpCallOptions { Deadline = TimeSpan.FromMilliseconds(400) }),
                    () => Task.Delay(800));
            case Ending.Cancel:
            {
                var cancel = new CancellationTokenSource();
                return (node.Classify(rows, new EpCallOptions { CancellationToken = cancel.Token }),
                    () => { cancel.Cancel(); return Task.CompletedTask; });
            }
            default:
            {
                var (connection, remote) = await node.Connect();
                return (node.Classify(remote, rows), () => { connection.Destroy(); return Task.CompletedTask; });
            }
        }
    }

    static async Task Check(AsyncReply reply, Ending ending)
    {
        if (ending == Ending.Deadline)
            await Ended(reply, ExceptionCode.DeadlineExceeded);
        else if (ending == Ending.Cancel)
            await Ended(reply, ExceptionCode.Cancelled);
        else
            await Failure(reply);
    }

    [Theory]
    [InlineData(Ending.Deadline)]
    [InlineData(Ending.Cancel)]
    [InlineData(Ending.Close)]
    public async Task ACallThatEndsWhileItWaits_NeverReachesTheModel(Ending ending)
    {
        await using var node = await Start();
        var running = node.Classify(Rows(0, 1));
        var held = await node.Model.Next();

        var (ended, end) = await Ask(node, Rows(10, 3), ending);
        var other = node.Classify(Rows(20, 2));
        await WaitUntil(() => node.Model.Batcher.Status.QueueDepth == 2, "the calls to wait");

        await end();
        await Check(ended, ending);
        await WaitUntil(() => node.Model.Batcher.Status.Cancelled == 1, "the call to leave the queue");
        Assert.Equal(1, node.Model.Batcher.Status.QueueDepth);

        held.Release.SetResult();
        var next = await node.Model.Next();
        Assert.Equal(2, next.Batch.Shape[0]);
        next.Release.SetResult();

        IsClassified(await Await(running), 0, 1);
        IsClassified(await Await(other), 20, 2);
    }

    [Theory]
    [InlineData(Ending.Deadline)]
    [InlineData(Ending.Cancel)]
    [InlineData(Ending.Close)]
    public async Task ACallThatEndsWhileItsBatchRuns_TheOthersGetTheirResults(Ending ending)
    {
        await using var node = await Start();
        var running = node.Classify(Rows(0, 1));
        var held = await node.Model.Next();

        var (ended, end) = await Ask(node, Rows(10, 3), ending);
        var other = node.Classify(Rows(20, 2));
        await WaitUntil(() => node.Model.Batcher.Status.QueueDepth == 2, "the calls to wait");
        held.Release.SetResult();
        IsClassified(await Await(running), 0, 1);

        var both = await node.Model.Next();
        Assert.Equal(5, both.Batch.Shape[0]);

        await end();
        await Check(ended, ending);
        await WaitUntil(() => node.Model.Batcher.Status.Cancelled == 1, "the call to end");
        Assert.False(both.Token.IsCancellationRequested);

        both.Release.SetResult();
        IsClassified(await Await(other), 20, 2);
        await WaitUntil(() => node.Model.Batcher.Status.Completed == 2, "the results");
    }

    [Theory]
    [InlineData(Ending.Deadline)]
    [InlineData(Ending.Cancel)]
    [InlineData(Ending.Close)]
    public async Task WhenTheOnlyCallOfABatchEnds_ItsCancellationIsSignalled(Ending ending)
    {
        await using var node = await Start();
        var (ended, end) = await Ask(node, Rows(10, 3), ending);
        var run = await node.Model.Next();

        await end();
        await Check(ended, ending);
        await WaitUntil(() => run.Token.IsCancellationRequested, "the batch to be signalled");
    }

    // ---- the status ----------------------------------------------------------------------

    [Fact]
    public async Task TheStatus_IsAttachedByAPeer_AndFollowsTheLoad()
    {
        await using var node = await Start(new BatcherOptions { QueueLimit = 7 });
        var status = (EpResource)await Task.Run(async () => await node.Cluster.Connection.Get("sys/served/status")).WaitAsync(Patience);
        var definition = status.Instance.Definition;

        object? Value(string name)
        {
            Assert.True(status.TryGetPropertyValue(definition.GetPropertyDefByName(name).Index, out var value));
            return value;
        }

        Assert.Equal(
            new[] { "batchSize", "cancelled", "completed", "failed", "latencyP50", "latencyP95", "latencyP99",
                "queueDepth", "queueLimit", "refused", "running" },
            definition.Properties.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal));
        Assert.All(definition.Properties, x => Assert.True(x.ReadOnly));
        Assert.Equal(7, Convert.ToInt32(Value("queueLimit")));
        Assert.Equal(0, Convert.ToInt32(Value("queueDepth")));

        var running = node.Classify(Rows(0, 2));
        var held = await node.Model.Next();
        var waiting = node.Classify(Rows(5, 1));
        await WaitUntil(() => Convert.ToInt32(Value("queueDepth")) == 1 && Convert.ToInt32(Value("running")) == 1,
            "the peer to see the load");

        held.Release.SetResult();
        (await node.Model.Next()).Release.SetResult();
        await Await(running);
        await Await(waiting);

        await WaitUntil(() => Convert.ToUInt64(Value("completed")) == 2 && Convert.ToInt32(Value("queueDepth")) == 0,
            "the peer to see the results");
        Assert.True(Convert.ToDouble(Value("latencyP50")) > 0);
        Assert.Equal(1.5, Convert.ToDouble(Value("batchSize")));
    }

    // ---- an error a function raises (docs/serving.md, "Decisions", 2) ----------------------

    [Theory]
    [InlineData("RaiseBusy", "Try another node.")]
    [InlineData("RaiseBusyLater", "Try another node later.")]
    [InlineData("RaiseBusyReply", "Try another node, replied.")]
    public async Task AnErrorAFunctionRaises_KeepsItsCode_AndItsMessageAlone(string function, string message)
    {
        await using var node = await Start();
        var error = await Failure(node.Remote._Invoke(node.Index(function), Array.Empty<object>()));
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.Busy, error.Code);
        Assert.Equal(message, error.Message);

        // The node can still hide the code or the message.
        var server = node.Cluster.Server.Connections.First();
        server.ExceptionLevel = ExceptionLevel.Message;
        error = await Failure(node.Remote._Invoke(node.Index(function), Array.Empty<object>()));
        Assert.Equal((ExceptionCode)0, error.Code);
        Assert.Equal(message, error.Message);

        server.ExceptionLevel = ExceptionLevel.Code | ExceptionLevel.Source | ExceptionLevel.Trace;
        error = await Failure(node.Remote._Invoke(node.Index(function), Array.Empty<object>()));
        Assert.Equal(ExceptionCode.Busy, error.Code);
        Assert.Equal("", error.Message);
    }

    [Fact]
    public async Task AnyOtherError_IsAnsweredAsBefore()
    {
        await using var node = await Start();
        var error = await Failure(node.Remote._Invoke(node.Index("RaisePlain"), Array.Empty<object>()));
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal((ExceptionCode)0, error.Code);
        Assert.Contains("A plain failure.", error.Message);
        // The arguments are never echoed back (CHANGELOG, "A failed call no longer echoes its arguments").
        Assert.DoesNotContain("Arguments: ", error.Message);
        // Nor is where it was thrown, unless ExceptionLevel asks for the trace.
        Assert.DoesNotContain(nameof(ServedClassifier.RaisePlain), error.Message);
    }
}
