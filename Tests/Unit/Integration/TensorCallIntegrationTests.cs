namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;
using Esiur.Security.Cryptography;
using Esiur.Stores;

[Export]
public class CallLayer : IRecord
{
    [Export("label")]
    public string Label { get; set; } = "";

    [Export("weights")]
    public Tensor<float> Weights { get; set; } = null!;
}

[Resource]
public partial class LeaseCallModel
{
    int calls;
    int pulled;

    public int Calls => Volatile.Read(ref calls);

    /// <summary>The items <see cref="Rows"/> began to make.</summary>
    public int Pulled => Volatile.Read(ref pulled);

    /// <summary>Calls wait for it while set.</summary>
    public TaskCompletionSource? Gate;

    public readonly List<object> Received = new();
    public readonly List<Tensor> RegionReads = new();

    void Count(params object[] received)
    {
        Interlocked.Increment(ref calls);
        lock (Received)
            Received.AddRange(received);
    }

    async Task WaitGate()
    {
        var gate = Gate;
        if (gate != null)
            await gate.Task;
    }

    [Export]
    [AutoDelivery]
    public event ResourceEventHandler<Tensor<float>>? Ticks;

    public void Tick(Tensor<float> value) => Ticks?.Invoke(value);

    [Export]
    public async AsyncReply<double> Sum(Tensor<float> x)
    {
        Count(x);
        await WaitGate();
        return TensorCallIntegrationTests.SumOf(x);
    }

    [Export]
    public async AsyncReply<Tensor<float>> Make(int rows, int columns)
    {
        Count();
        await WaitGate();
        return TensorCallIntegrationTests.Counting(rows, columns);
    }

    [Export]
    public Tensor<float> Echo(Tensor<float> x)
    {
        Count(x);
        return x;
    }

    /// <summary>The weights the model serves and keeps training.</summary>
    [Export]
    Tensor<float> weights = TensorCallIntegrationTests.Counting(2, 2);

    /// <summary>The property's own tensor, not a copy of it.</summary>
    [Export]
    public Tensor<float> Current()
    {
        Count();
        return weights;
    }

    [Export]
    public double Three(Tensor<float> a, Tensor<float> b, Tensor<float> c)
    {
        Count(a, b, c);
        return TensorCallIntegrationTests.SumOf(a) + 1000 * TensorCallIntegrationTests.SumOf(b)
            + 1_000_000 * TensorCallIntegrationTests.SumOf(c);
    }

    [Export]
    public async AsyncReply<double> Corner(TensorLease<float> x)
    {
        Count(x);
        var region = await x.GetRegion(new[] { 1, 1 }, new[] { 1, 2 });
        lock (RegionReads)
            RegionReads.Add(region);
        return region.Span[0] + region.Span[1];
    }

    [Export]
    public TensorLease<float> PassBack(TensorLease<float> x)
    {
        Count(x);
        return x;
    }

    [Export]
    public double Shaped([TensorShape(-1, 4)] Tensor<float> x)
    {
        Count(x);
        return TensorCallIntegrationTests.SumOf(x);
    }

    [Export]
    public double Bounded([MaximumBytes(1024)] Tensor<float> x)
    {
        Count(x);
        return TensorCallIntegrationTests.SumOf(x);
    }

    [Export]
    public double Layer(CallLayer layer)
    {
        Count(layer);
        return TensorCallIntegrationTests.SumOf(layer.Weights) + layer.Label.Length;
    }

    [Export]
    public CallLayer MakeLayer(int rows)
    {
        Count();
        return new CallLayer { Label = "made", Weights = TensorCallIntegrationTests.Counting(rows, 16) };
    }

    [Export]
    public (Tensor<float>, string) Pair(int rows)
    {
        Count();
        return (TensorCallIntegrationTests.Counting(rows, 16), "pair");
    }

    [Export]
    public IEnumerable<Tensor<float>> Rows(int count)
    {
        Count();
        Interlocked.Increment(ref pulled);
        yield return TensorCallIntegrationTests.Counting(1, 4);
        Interlocked.Increment(ref pulled);
        yield return TensorCallIntegrationTests.Counting(count, 1024);
        Interlocked.Increment(ref pulled);
        yield return TensorCallIntegrationTests.Counting(1, 4);
    }

    /// <summary>The sources <see cref="SourceOf"/> made.</summary>
    public readonly List<TensorSource> Sources = new();

    /// <summary>A UInt8 tensor read on demand from a stream (docs/file-transfer.md).</summary>
    [Export]
    public TensorSource SourceOf(int length)
    {
        var source = TensorLease.FromStream(new MemoryStream(FileTransferIntegrationTests.Pattern(length)), length);
        lock (Sources)
            Sources.Add(source);
        return source;
    }

    [Export]
    public long ByteSum(Tensor<byte> x)
    {
        Count(x);
        long total = 0;
        foreach (var value in x.Span)
            total += value;
        return total;
    }

    [Export]
    public double Fail(Tensor<float> x)
    {
        throw new InvalidOperationException("The model refuses.");
    }

    /// <summary>A record whose field cannot be read: its result cannot be composed.</summary>
    [Export]
    public BrokenLayer Broken(Tensor<float> x)
    {
        Count(x);
        return new BrokenLayer();
    }

    [Export]
    public IEnumerable<Tensor<float>> RowsOf(Tensor<float> x, int count)
    {
        Count(x);
        yield return TensorCallIntegrationTests.Counting(1, 4);
        yield return TensorCallIntegrationTests.Counting(count, 1024);
        yield return TensorCallIntegrationTests.Counting(1, 4);
    }

    [Export]
    [Historical]
    public event ResourceEventHandler<Tensor<float>>? History;

    public void Remember(Tensor<float> value) => History?.Invoke(value);
}

[Export]
public class BrokenLayer : IRecord
{
    [Export("weights")]
    public Tensor<float> Weights => throw new InvalidOperationException("The weights cannot be read.");
}

// Tensors above the limits as arguments and return values (docs/tensor-arguments.md), layer 3:
// the call flow between a client and a node over loopback TCP. The client opened the connection
// and leases its arguments under even ids; the node's end accepted it and leases its results under
// odd ids. Small limits keep most tests fast; the first ones use the default limits.
[Collection("Integration")]
public class TensorCallIntegrationTests
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    internal static double SumOf(Tensor tensor)
    {
        var total = 0.0;
        foreach (var value in ((Tensor<float>)tensor).ToArray())
            total += value;
        return total;
    }

    /// <summary>A float tensor of <paramref name="shape"/> whose element i is i.</summary>
    internal static Tensor<float> Counting(params int[] shape)
    {
        var length = 1;
        foreach (var size in shape)
            length *= size;

        var data = new float[length];
        for (var i = 0; i < length; i++)
            data[i] = i;

        return new Tensor<float>(data, shape);
    }

    /// <summary>The sum of 0 .. n-1.</summary>
    internal static double Triangle(long n) => n * (n - 1) / 2.0;

    internal static float[] Floats(object tensor) => ((Tensor<float>)tensor).ToArray();

    internal sealed class Node : IAsyncDisposable
    {
        internal Node(IntegrationCluster cluster, LeaseCallModel model, EpResource remote, EpConnection server)
        {
            Cluster = cluster;
            Model = model;
            Remote = remote;
            Server = server;
        }

        public IntegrationCluster Cluster { get; }
        public LeaseCallModel Model { get; }
        public EpResource Remote { get; }

        /// <summary>The client's connection: it opened the connection.</summary>
        public EpConnection Client => Cluster.Connection;

        /// <summary>The node's end of the client's connection.</summary>
        public EpConnection Server { get; }

        /// <summary>A model the client's warehouse serves to the node, with <c>modelOnClient</c>.</summary>
        public LeaseCallModel? ClientModel { get; init; }

        public ushort Index(string function) => Remote.Instance.Definition.GetFunctionDefByName(function).Index;

        public AsyncReply Call(string function, params object[] arguments) => Remote._Invoke(Index(function), arguments);

        public async ValueTask DisposeAsync()
        {
            EpConnection.LeaseDrainPollMilliseconds = 50;
            await Cluster.DisposeAsync();
        }
    }

    internal static async Task<Node> StartNode(
        Action<WarehouseConfiguration>? serverConfiguration = null,
        Action<WarehouseConfiguration>? clientConfiguration = null,
        bool modelOnClient = false)
    {
        LeaseCallModel? model = null;
        LeaseCallModel? clientModel = null;

        var cluster = await IntegrationCluster.StartAsync(
            async warehouse =>
            {
                serverConfiguration?.Invoke(warehouse.Configuration);
                warehouse.GetLocalTypeDefByType(typeof(CallLayer));
                model = await warehouse.Put("sys/model", new LeaseCallModel());
            },
            populateClient: async warehouse =>
            {
                clientConfiguration?.Invoke(warehouse.Configuration);
                warehouse.GetLocalTypeDefByType(typeof(CallLayer));

                if (modelOnClient)
                {
                    await warehouse.Put("sys", new MemoryStore());
                    clientModel = await warehouse.Put("sys/model", new LeaseCallModel());
                }
            }).WaitAsync(Timeout);

        await WaitUntil(() => cluster.Server.Connections.Count == 1
            && cluster.Server.Connections.First().IsLeaseSessionOpen
            && cluster.Connection.IsLeaseSessionOpen, "the node's end");

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/model")).WaitAsync(Timeout);
        return new Node(cluster, model!, remote, cluster.Server.Connections.First()) { ClientModel = clientModel };
    }

    internal static async Task WaitUntil(Func<bool> condition, string what = "the condition", int timeoutMs = 10000)
    {
        var started = DateTime.UtcNow;

        while (!condition())
        {
            if ((DateTime.UtcNow - started).TotalMilliseconds > timeoutMs)
                throw new Xunit.Sdk.XunitException($"Timed out waiting for {what}.");

            await Task.Delay(5);
        }
    }

    internal static async Task<object?> Await(AsyncReply reply)
        => await Task.Run(async () => await reply).WaitAsync(Timeout);

    internal static async Task<T> Await<T>(AsyncReply<T> reply)
        => await Task.Run(async () => await reply).WaitAsync(Timeout);

    /// <summary>The error a reply fails with; a reply that succeeds fails the test.</summary>
    internal static async Task<AsyncException> Failure(AsyncReply reply)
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

    /// <summary>Counts the lease reads a side sends.</summary>
    internal static StrongBox CountReads(EpConnection connection)
    {
        var counter = new StrongBox();
        connection.LeaseTables.ReadIssued = _ => Interlocked.Increment(ref counter.Value);
        return counter;
    }

    internal sealed class StrongBox
    {
        public int Value;
    }

    /// <summary>The packets a side sends from now on, whole; keep-alives left out.</summary>
    internal static List<byte[]> Capture(EpConnection connection)
    {
        var sent = new List<byte[]>();
        connection.PacketSent = packet =>
        {
            if (packet.Length > 0 && packet[0] >> 6 == 1 && (packet[0] & 0x1F) == (byte)EpPacketRequest.KeepAlive)
                return;

            lock (sent)
                sent.Add((byte[])packet.Clone());
        };
        return sent;
    }

    internal static byte[][] Snapshot(List<byte[]> sent)
    {
        lock (sent)
            return sent.ToArray();
    }

    /// <summary>The call requests among <paramref name="sent"/>, read as a node reads them.</summary>
    internal static async Task<CallRequestRead[]> CallsIn(List<byte[]> sent, EpConnection reader)
    {
        var calls = new List<CallRequestRead>();

        foreach (var packet in Snapshot(sent))
        {
            if (packet[0] >> 5 != 3 || (packet[0] & 0x1F) != (byte)EpPacketRequest.InvokeFunction)
                continue;

            // 0x60 | action, the callback id, then the value.
            calls.Add(await Leases.ReadCallRequest(packet, 5, (uint)packet.Length, 2,
                new CallReadOptions { SenderParity = LeaseParity.Even, Connection = reader }));
        }

        return calls.ToArray();
    }

    // ---- at the default limits --------------------------------------------------------------

    [Fact]
    public async Task AnEightMiBArgument_IsLeasedAndReadAtTheNode_InTheListAndTheMapForm()
    {
        await using var node = await StartNode();
        var reads = CountReads(node.Server);
        var x = Counting(2048, 1024);

        Assert.Equal(Triangle(x.Length), Convert.ToDouble(await Await(node.Call("Sum", x))));
        Assert.True(reads.Value >= 2, "an 8 MiB argument is read in regions of at most 4 MiB");

        var map = node.Remote._Invoke(node.Index("Sum"), new Map<byte, object> { [0] = x });
        Assert.Equal(Triangle(x.Length), Convert.ToDouble(await Await(map)));

        Assert.Equal(2, node.Model.Calls);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the node to end its argument handles");
        Assert.Equal(0, node.Server.LeaseTables.AdmittedArgumentLoad);
    }

    [Fact]
    public async Task ASixteenMiBResult_IsLeasedLoadedAtTheCallerAndReleased()
    {
        await using var node = await StartNode();
        var reads = CountReads(node.Client);

        var result = Floats((await Await(node.Call("Make", 4096, 1024)))!);

        Assert.Equal(4096 * 1024, result.Length);
        Assert.Equal(0f, result[0]);
        Assert.Equal(4096 * 1024 - 1, result[^1]);
        Assert.True(reads.Value >= 4);
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the result lease to be released");
        Assert.Equal(0, node.Client.LeaseTables.HeldCount);
    }

    [Fact]
    public async Task AnEightMiBArgument_ComesBackAsALeasedResult()
    {
        await using var node = await StartNode();
        var x = Counting(2048, 1024);

        var result = Floats((await Await(node.Call("Echo", x)))!);

        Assert.Equal(x.ToArray(), result);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the result lease to be released");
    }

    // ---- positions 5 to 8 -------------------------------------------------------------------

    [Fact]
    public async Task TwoHeads_WithAnInlineTensorBetweenThem_AreLeasedInByteOrder()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        var sent = Capture(node.Client);

        var a = Counting(4, 8);
        var b = Counting(2);
        var c = Counting(8, 4);

        Assert.Equal(Triangle(32) + 1000 * 1 + 1_000_000 * Triangle(32),
            Convert.ToDouble(await Await(node.Call("Three", a, b, c))));

        var call = Assert.Single(await CallsIn(sent, node.Client));
        var arguments = (object[])call.Arguments;
        Assert.Equal(new uint[] { 2, 4 }, call.Leases.Select(lease => lease.LeaseId).ToArray());
        Assert.IsType<LeaseRef>(arguments[0]);
        Assert.IsType<Tensor<float>>(arguments[1]);
        Assert.IsType<LeaseRef>(arguments[2]);
        Assert.Equal(new int?[] { 0, 2 }, call.Leases.Select(lease => lease.Argument).ToArray());

        Assert.Equal(new[] { a.ToArray(), b.ToArray(), c.ToArray() },
            node.Model.Received.Select(tensor => Floats(tensor)).ToArray());
    }

    [Fact]
    public async Task ARecordFieldOfAnArgumentAndOfAResult_AndATupleElementOfAResult_AreLeased()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        node.Server.InlineTensorLimit = 64;
        var sent = Capture(node.Client);

        var weights = Counting(16, 16);
        Assert.Equal(Triangle(256) + 2,
            Convert.ToDouble(await Await(node.Call("Layer", new CallLayer { Label = "ab", Weights = weights }))));

        var call = Assert.Single(await CallsIn(sent, node.Server));
        var lease = Assert.Single(call.Leases);
        Assert.Equal(0, lease.Argument);
        Assert.Equal(1, lease.Member);

        var made = await Await(node.Call("MakeLayer", 8));
        var madeWeights = made is CallLayer typed
            ? typed.Weights
            : (Tensor)((Record)made!)["weights"];
        Assert.Equal(Counting(8, 16).ToArray(), Floats(madeWeights));

        var pair = (await Await(node.Call("Pair", 8)))!;
        var first = pair.GetType().GetField("Item1")!.GetValue(pair)!;
        Assert.Equal(Counting(8, 16).ToArray(), Floats(first));
        Assert.Equal("pair", pair.GetType().GetField("Item2")!.GetValue(pair));

        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the result leases to be released");
    }

    [Fact]
    public async Task AnInlineArgumentAboveTheNodesAllocationLimit_IsAnsweredManagementParserLimitExceeded()
    {
        await using var node = await StartNode();

        // The client composed against the limit the node advertised at the handshake.
        node.Cluster.ServerWarehouse.Configuration.Parser.MaximumAllocationSize = 16 * 1024;
        var error = await Failure(node.Client.SendRequest(EpPacketRequest.InvokeFunction,
            node.Remote.ResourceInstanceId, node.Index("Sum"), new object[] { Counting(64, 128) }, null!));

        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Equal(0, node.Model.Calls);
    }

    // ---- handles ----------------------------------------------------------------------------

    [Fact]
    public async Task ATensorLeaseParameter_GetsTheHandle_WhichReadsOneRegion()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        var reads = CountReads(node.Server);

        Assert.Equal(9 + 10, Convert.ToDouble(await Await(node.Call("Corner", Counting(4, 8)))));

        Assert.Equal(1, reads.Value);
        var handle = Assert.IsAssignableFrom<TensorLease>(Assert.Single(node.Model.Received));
        Assert.False(handle.IsLoaded);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);

        // It ended with its call.
        Assert.Equal(ExceptionCode.TransferFailed,
            (await Failure(handle.GetRegion(new[] { 0, 0 }, new[] { 1, 1 }))).Code);
    }

    [Fact]
    public async Task TheHandleApi_GivesTheCallerHandles_ReadInPartsAndThenReleased()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        var reads = CountReads(node.Client);

        var handle = Assert.IsAssignableFrom<TensorLease>(
            await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 64, 64 })));

        Assert.Equal(0, reads.Value);
        Assert.Equal("Tensor<Float32>[64,64]", handle.Head.ToString());
        Assert.Equal(new float[] { 64 * 3 + 5, 64 * 3 + 6 },
            Floats((await Await(handle.GetRegion(new[] { 3, 5 }, new[] { 1, 2 })))!));
        Assert.Equal(1, node.Server.LeaseTables.OwnedCount);

        handle.Release();
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the release to reach the node");
    }

    [Fact]
    public async Task AHandle_IsReturnedToItsOwner_WithNoLeaseReadOnTheWire()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        var clientReads = CountReads(node.Client);
        var serverReads = CountReads(node.Server);

        var handle = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 16, 16 })))!;
        Assert.Equal(Triangle(256), Convert.ToDouble(await Await(node.Call("Sum", handle))));

        Assert.Equal(0, clientReads.Value);
        Assert.Equal(0, serverReads.Value);
        Assert.False(handle.IsLoaded);

        // The handle is still the caller's to release.
        Assert.Equal(1, node.Server.LeaseTables.OwnedCount);
        handle.Release();
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the release to reach the node");
    }

    [Fact]
    public async Task AReturnedArgumentLease_ResolvesToTheCallersOwnTensor()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        var x = Counting(4, 8);

        var result = await Await(node.Call("PassBack", x));

        Assert.Same(x, result);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the node to end its argument handles");
    }

    // ---- LeaseCopies: a lease is a snapshot ----------------------------------------------------

    [Fact]
    public async Task AResultLease_GivesTheOldBytesOfAPropertysOwnTensor_WrittenWhileTheCallerLoads()
    {
        await using var node = await StartNode();
        Assert.Equal(LeaseCopies.Results, node.Server.LeaseCopies);
        var weights = Counting(64, 64);
        node.Model.Weights = weights;
        node.Server.InlineTensorLimit = 1024;

        var handle = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Current"), Array.Empty<object>())))!;
        Assert.NotSame(weights, Assert.Single(node.Server.LeaseTables.OwnedTensors));

        // The caller has read the first row; the model trains on, in place, and then replaces the property.
        Assert.Equal(new float[] { 0, 1, 2, 3 }, Floats((await Await(handle.GetRegion(new[] { 0, 0 }, new[] { 1, 4 })))!));
        weights.Span.Fill(-1);
        node.Model.Weights = Counting(2, 2);
        Assert.Equal(new float[] { 4092, 4093, 4094, 4095 },
            Floats((await Await(handle.GetRegion(new[] { 63, 60 }, new[] { 1, 4 })))!));
        Assert.Equal(Triangle(64 * 64), SumOf((await Await(handle.Load()))!));
        handle.Release();
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the release to reach the node");

        // The same through a plain call: the write lands when the caller sends the first read of
        // its load, after the lease was registered and before any element of it was served.
        var next = Counting(64, 64);
        node.Model.Weights = next;
        var written = 0;
        node.Client.LeaseTables.ReadIssued = _ =>
        {
            if (Interlocked.Exchange(ref written, 1) == 0)
                next.Span.Fill(-1);
        };

        Assert.Equal(Triangle(64 * 64), SumOf((Tensor)(await Await(node.Call("Current")))!));
        Assert.Equal(1, written);
        Assert.Equal(new float[] { -1, -1 }, next.ToArray().Take(2));
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the result lease to be released");
    }

    [Fact]
    public async Task AResultLease_IsServedByReference_WithLeaseCopiesNone()
    {
        await using var node = await StartNode();
        node.Server.LeaseCopies = LeaseCopies.None;
        var weights = Counting(64, 64);
        node.Model.Weights = weights;
        node.Server.InlineTensorLimit = 1024;

        var handle = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Current"), Array.Empty<object>())))!;
        Assert.Same(weights, Assert.Single(node.Server.LeaseTables.OwnedTensors));

        // The operator's statement was false here, and the caller reads what was written.
        weights.Span.Fill(-1);
        Assert.Equal(new float[] { -1, -1, -1, -1 }, Floats((await Await(handle.GetRegion(new[] { 0, 0 }, new[] { 1, 4 })))!));
        handle.Release();
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the release to reach the node");
    }

    [Fact]
    public async Task AnArgumentLease_IsNotCopiedByDefault_AndIsCopiedWithLeaseCopiesAll()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 1024;
        Assert.Equal(LeaseCopies.Results, node.Client.LeaseCopies);
        var argument = Counting(64, 64);

        // The lease lives as long as its call: the function waits, and the caller's table is read.
        node.Model.Gate = new TaskCompletionSource();
        var first = node.Call("Sum", argument);
        await WaitUntil(() => node.Model.Calls == 1, "the function to run");
        Assert.Same(argument, Assert.Single(node.Client.LeaseTables.OwnedTensors));
        node.Model.Gate.SetResult();
        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(first)));
        await WaitUntil(() => node.Client.LeaseTables.OwnedCount == 0, "the argument lease to end");

        node.Client.LeaseCopies = LeaseCopies.All;
        node.Model.Gate = new TaskCompletionSource();
        var second = node.Call("Sum", argument);
        await WaitUntil(() => node.Model.Calls == 2, "the function to run again");
        var served = Assert.Single(node.Client.LeaseTables.OwnedTensors);
        Assert.NotSame(argument, served);
        Assert.Equal(argument.ToArray(), Floats(served!));
        node.Model.Gate.SetResult();
        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(second)));
        await WaitUntil(() => node.Client.LeaseTables.OwnedCount == 0, "the argument lease to end");
    }

    // ---- refusals before any read -----------------------------------------------------------

    [Fact]
    public async Task AHeadTheDeclaredShapeRefuses_OrAboveTheDeclaredMaximum_IsRefusedBeforeAnyRead()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        var reads = CountReads(node.Server);

        // Sent past the caller's own check, as another library's caller may.
        var shape = await Failure(node.Client.SendInvoke(node.Remote.ResourceInstanceId, node.Index("Shaped"),
            new object[] { Counting(4, 8) }));
        Assert.Equal(ErrorType.Exception, shape.Type);
        Assert.Equal(ExceptionCode.RuntimeException, shape.Code);
        Assert.Equal("Argument `x` of `Shaped` is declared Tensor<Float32>[*,4] and cannot hold Tensor<Float32>[4,8].",
            shape.Message);

        var bound = await Failure(node.Call("Bounded", Counting(32, 32)));
        Assert.Equal(ErrorType.Management, bound.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, bound.Code);
        Assert.Equal("Argument `x` of `Bounded` is declared at most 1024 bytes and cannot hold Tensor<Float32>[32,32] (4096 bytes).",
            bound.Message);

        Assert.Equal(0, reads.Value);
        Assert.Equal(0, node.Model.Calls);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);

        // Within the bound, it is read.
        Assert.Equal(Triangle(64), Convert.ToDouble(await Await(node.Call("Bounded", Counting(8, 8)))));
    }

    [Fact]
    public async Task ArgumentsAboveMaximumArgumentLoad_AndAResultAboveMaximumResultLoad_AreRefused()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        node.Server.InlineTensorLimit = 64;
        node.Server.MaximumArgumentLoad = 1000;
        node.Client.MaximumResultLoad = 1000;

        var arguments = await Failure(node.Call("Sum", Counting(16, 16)));
        Assert.Equal(ExceptionCode.ParserLimitExceeded, arguments.Code);
        Assert.Contains("MaximumArgumentLoad", arguments.Message);
        Assert.Equal(0, node.Model.Calls);

        var result = await Failure(node.Call("Make", 16, 16));
        Assert.Equal(ExceptionCode.ParserLimitExceeded, result.Code);
        Assert.Contains("MaximumResultLoad", result.Message);

        // Released at once, unread.
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the refused result to be released");
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
    }

    [Fact]
    public async Task AResultHeadTheDeclaredReturnTypeRefuses_IsRefusedBeforeAnyRead()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        var reads = CountReads(node.Client);

        var declared = node.Remote.Instance.Definition.GetFunctionDefByName("Shaped").Arguments[0].Type;
        var error = await Failure(node.Client.InvokeWith(node.Remote.ResourceInstanceId, node.Index("Make"),
            new object[] { 16, 8 }, new EpCallOptions { ReturnType = declared, FunctionName = "Make" }));

        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.RuntimeException, error.Code);
        Assert.Equal("Return value of `Make` is declared Tensor<Float32>[*,4] and cannot hold Tensor<Float32>[16,8].",
            error.Message);
        Assert.Equal(0, reads.Value);
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the refused result to be released");
    }

    // ---- argument admission -----------------------------------------------------------------

    [Fact]
    public async Task ACall_WaitsWhileOtherLoadsFillMaximumArgumentLoad_FirstComeFirstServed()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        node.Server.MaximumArgumentLoad = 1500;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Model.Gate = gate;

        // 1024 bytes each: the first is admitted and held by its call, the second waits.
        var first = node.Call("Sum", Counting(16, 16));
        await WaitUntil(() => node.Model.Calls == 1, "the first call to run");
        var second = node.Call("Sum", Counting(16, 16));
        await Task.Delay(200);

        Assert.Equal(1, node.Model.Calls);
        Assert.False(second.Ready || second.Failed);

        node.Model.Gate = null;
        gate.SetResult();

        Assert.Equal(Triangle(256), Convert.ToDouble(await Await(first)));
        Assert.Equal(Triangle(256), Convert.ToDouble(await Await(second)));
        Assert.Equal(2, node.Model.Calls);
        await WaitUntil(() => node.Server.LeaseTables.AdmittedArgumentLoad == 0, "the admissions to be released");
    }

    [Fact]
    public async Task ACallThatWaitsLongerThanLeaseStallTimeout_IsAnsweredTimeout()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        node.Server.MaximumArgumentLoad = 1500;
        node.Server.LeaseStallTimeout = TimeSpan.FromMilliseconds(300);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Model.Gate = gate;

        var first = node.Call("Sum", Counting(16, 16));
        await WaitUntil(() => node.Model.Calls == 1, "the first call to run");

        var error = await Failure(node.Call("Sum", Counting(16, 16)));
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.Timeout, error.Code);
        Assert.Equal(1, node.Model.Calls);

        node.Model.Gate = null;
        gate.SetResult();
        Assert.Equal(Triangle(256), Convert.ToDouble(await Await(first)));
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
    }

    // ---- result leases at the node ----------------------------------------------------------

    [Fact]
    public async Task AResultPastMaximumLeasedBytesOrMaximumLeases_IsRefusedWithExecutionParserLimitExceeded()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        node.Server.MaximumLeasedBytes = 2048;

        var bytes = await Failure(node.Call("Make", 32, 32));
        Assert.Equal(ErrorType.Exception, bytes.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, bytes.Code);

        node.Server.MaximumLeasedBytes = 0;
        node.Server.MaximumLeases = 1;
        var held = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 4, 8 })))!;

        var count = await Failure(node.Call("Make", 4, 8));
        Assert.Equal(ErrorType.Exception, count.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, count.Code);

        held.Release();
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the release to reach the node");
        Assert.Equal(Counting(4, 8).ToArray(), Floats((await Await(node.Call("Make", 4, 8)))!));
    }

    [Fact]
    public async Task AResultLeaseNobodyReads_EndsAtLeaseIdleTimeout()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        node.Server.LeaseIdleTimeout = TimeSpan.FromMilliseconds(300);

        var handle = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 4, 8 })))!;
        Assert.Equal(1, node.Server.LeaseTables.OwnedCount);

        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the idle timeout");
        await WaitUntil(() => handle.IsEnded, "LeaseEnded to reach the caller");

        var error = await Failure(handle.GetRegion(new[] { 0, 0 }, new[] { 1, 1 }));
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
    }

    // ---- stalls, give-ups and closes --------------------------------------------------------

    [Fact]
    public async Task ACallerThatGivesUpWhileTheNodeLoads_EndsItsLeases_AndTheFunctionDoesNotRun()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        node.Client.LeaseTables.ServeReadDelay = TimeSpan.FromSeconds(2);
        var sent = Capture(node.Client);

        var call = node.Call("Sum", Counting(16, 16));
        call.Timeout(200);

        var error = await Failure(call);
        Assert.Equal(ExceptionCode.Timeout, error.Code);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);

        // LeaseEnded tells the node at once: it drops the call long before its read would be
        // answered, not when the read fails.
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0
            && node.Server.LeaseTables.AdmittedArgumentLoad == 0, "the node to drop the call", 1000);
        Assert.Contains(Snapshot(sent), IsLeaseEnded);

        await Task.Delay(2500);
        Assert.Equal(0, node.Model.Calls);
        Assert.True(node.Client.IsConnected);
    }

    static bool IsLeaseEnded(byte[] packet)
        => packet.Length > 0 && packet[0] >> 6 == 0 && (packet[0] & 0x1F) == (byte)EpPacketNotification.LeaseEnded;

    static bool IsLeasedReply(byte[] packet)
        => packet.Length > 0 && packet[0] >> 6 == 2 && (packet[0] & 0x1F) == (byte)EpPacketReply.Leased;

    [Fact]
    public async Task TheLeasesOfALeasedReplyToACallTheCallerGaveUp_AreReleased()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        node.Server.LeaseIdleTimeout = TimeSpan.FromSeconds(60);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Model.Gate = gate;
        var nodeSent = Capture(node.Server);
        var clientSent = Capture(node.Client);

        var call = node.Call("Make", 16, 16);
        call.Timeout(200);
        Assert.Equal(ExceptionCode.Timeout, (await Failure(call)).Code);

        node.Model.Gate = null;
        gate.SetResult();

        // The node leased its result and answered Leased; the caller, which gave the call up,
        // released it with LeaseEnded, long before the lease's idle timeout.
        await WaitUntil(() => Snapshot(nodeSent).Any(IsLeasedReply), "the node to answer Leased");
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the reply's leases to be released", 3000);
        Assert.Contains(Snapshot(clientSent), IsLeaseEnded);
        Assert.Equal(0, node.Client.LeaseTables.HeldCount);
    }

    [Fact]
    public async Task AConnectionThatClosesMidLoad_FailsTheCall_AndEmptiesBothTables()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;
        node.Client.LeaseTables.ServeReadDelay = TimeSpan.FromSeconds(1);

        var call = node.Call("Sum", Counting(16, 16));
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 1, "the node to hold the argument");

        node.Client.Close();

        var error = await Failure(call);
        Assert.Equal(ErrorType.Management, error.Type);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the node to clear its table");
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
        Assert.Equal(0, node.Server.LeaseTables.AdmittedArgumentLoad);
        Assert.Equal(0, node.Model.Calls);
    }

    [Fact]
    public async Task AHandleOfASessionThatClosed_FailsLocally_AndItsReleaseSendsNothing_AfterTheConnectionReconnects()
    {
        await using var node = await StartNode();
        node.Server.InlineTensorLimit = 64;
        node.Client.AutoReconnect = true;
        node.Client.ReconnectInterval = 1;

        var handle = (TensorLease)(await Await(node.Remote._InvokeLeased(node.Index("Make"), new object[] { 4, 8 })))!;
        var old = node.Server;

        old.Destroy();
        await WaitUntil(() => handle.IsDead, "the session to end");

        var error = await Failure(handle.GetRegion(new[] { 0, 0 }, new[] { 1, 1 }));
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);

        // The same connection object, in a new session.
        await WaitUntil(() => node.Client.IsLeaseSessionOpen
            && node.Cluster.Server.Connections.Any(c => !ReferenceEquals(c, old) && c.IsLeaseSessionOpen),
            "the new session", 15000);
        var sent = Capture(node.Client);

        handle.Release();
        await Task.Delay(100);
        Assert.DoesNotContain(Snapshot(sent), IsLeaseEnded);

        // Sent as an argument, it fails the call locally.
        var call = await Failure(node.Client.SendInvoke(node.Remote.ResourceInstanceId, node.Index("Sum"), new object[] { handle }));
        Assert.Equal(ExceptionCode.TransferFailed, call.Code);
        Assert.Equal($"Lease {handle.LeaseId} belongs to a session that has closed.", call.Message);
    }

    // ---- events and stream items ------------------------------------------------------------

    static async Task<EpConnection> ConnectAnother(Node node, Action<WarehouseConfiguration>? configuration = null)
    {
        var warehouse = new Warehouse();
        configuration?.Invoke(warehouse.Configuration);
        warehouse.RegisterAuthenticationProvider(new TestClientAuthProvider());

        return await Task.Run(async () => await warehouse.Get<EpConnection>(
            $"ep://localhost:{node.Cluster.Port}",
            new EpConnectionContext
            {
                AuthenticationMode = AuthenticationMode.InitializerIdentity,
                Identity = "tester",
                AuthenticationProtocol = PasswordAuthenticationProvider.ProtocolName,
                Domain = "test",
            })).WaitAsync(Timeout);
    }

    [Fact]
    public async Task AnEventTheSubscribersLimitsRefuse_IsSkippedOnItsConnection_AndTheOthersReceiveIt()
    {
        await using var node = await StartNode(clientConfiguration: configuration =>
        {
            configuration.Parser.MaximumAllocationSize = 64 * 1024;
            configuration.Parser.MaximumPacketSize = 128 * 1024;
        });
        var other = await ConnectAnother(node);

        try
        {
            var small = new List<object>();
            var large = new List<object>();
            node.Remote.On("Ticks", value => { lock (small) small.Add(value); });
            var otherRemote = (EpResource)await Task.Run(async () => await other.Get("sys/model")).WaitAsync(Timeout);
            otherRemote.On("Ticks", value => { lock (large) large.Add(value); });
            await Task.Delay(200);

            var refusals = new List<EpEventRefusal>();
            node.Server.EnableRuntimeMetrics();
            node.Server.OnEventRefused += refusal => { lock (refusals) refusals.Add(refusal); };

            node.Model.Tick(Counting(256, 256));
            node.Model.Tick(Counting(2, 2));

            await WaitUntil(() => { lock (large) return large.Count == 2; }, "the other subscriber");
            await WaitUntil(() => { lock (small) return small.Count == 1; }, "the small event");

            Assert.Equal(new float[] { 0, 1, 2, 3 }, Floats(small[0]));
            var refusal = Assert.Single(refusals);
            Assert.Equal(node.Model.Instance!.Id, refusal.ResourceId);
            Assert.Equal(1L, node.Server.GetRuntimeMetrics().RefusedEvents);
            Assert.True(node.Client.IsConnected);
        }
        finally
        {
            other.Destroy();
        }
    }

    [Fact]
    public async Task AStreamItemThatDoesNotFit_EndsTheStreamWithParserLimitExceeded_AndStopsIt()
    {
        await using var node = await StartNode(clientConfiguration: configuration =>
        {
            configuration.Parser.MaximumAllocationSize = 64 * 1024;
            configuration.Parser.MaximumPacketSize = 128 * 1024;
        });

        var items = new List<object>();
        var stream = node.Remote._InvokeStream<Tensor<float>>(node.Index("Rows"), new object[] { 64 });
        stream.Chunk(item => { lock (items) items.Add(item); });

        var error = await Failure(stream);
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Single(items);

        await Task.Delay(200);
        Assert.Equal(2, node.Model.Pulled);
        Assert.True(node.Client.IsConnected);
    }

    // ---- a call whose value names a lease wrongly -------------------------------------------

    [Fact]
    public async Task AReturnToOwnerOfAnIdTheNodeDoesNotHold_IsAnsweredTransferFailed()
    {
        await using var node = await StartNode();

        var error = await Failure(node.Call("Sum", new LeaseRef(99, new TensorHead(TruIdentifier.Float32, 2, 3))));

        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.Equal("Lease 99 is not held on this connection.", error.Message);
        Assert.Equal(0, node.Model.Calls);
    }

    [Fact]
    public async Task AFunctionThatThrows_EndsTheArgumentLeases()
    {
        await using var node = await StartNode();
        node.Client.InlineTensorLimit = 64;

        var error = await Failure(node.Call("Fail", Counting(16, 16)));

        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Contains("The model refuses.", error.Message);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the node to end its argument handles");
        Assert.Equal(0, node.Server.LeaseTables.AdmittedArgumentLoad);
    }

    // ---- a relay ----------------------------------------------------------------------------

    /// <summary>
    /// origin &lt;- relay -&gt; downstream: the relay's warehouse holds its connection to the origin,
    /// so the origin's model is served downstream through it, beside a model of the relay's own.
    /// </summary>
    internal sealed class Relay : IAsyncDisposable
    {
        public Node Origin { get; init; } = null!;
        public EpServer Server { get; init; } = null!;
        public Warehouse DownstreamWarehouse { get; init; } = null!;
        public EpConnection Downstream { get; init; } = null!;
        public EpConnection RelayEnd { get; init; } = null!;
        public EpResource ViaRelay { get; init; } = null!;
        public LeaseCallModel Local { get; init; } = null!;

        /// <summary>The relay's connection to the origin.</summary>
        public EpConnection Upstream => Origin.Client;

        public ushort Index(string function) => ViaRelay.Instance.Definition.GetFunctionDefByName(function).Index;

        public AsyncReply Call(string function, params object[] arguments) => ViaRelay._Invoke(Index(function), arguments);

        public async ValueTask DisposeAsync()
        {
            try { Downstream.Destroy(); } catch { }
            try { Server.Destroy(); } catch { }
            await Origin.DisposeAsync();
        }
    }

    static int _relayPort = 15400;

    internal static async Task<Relay> StartRelay(long? downstreamInline = null, long? upstreamInline = null)
    {
        var origin = await StartNode();
        if (upstreamInline is long originInline)
            origin.Server.InlineTensorLimit = originInline;

        var relayWarehouse = origin.Cluster.ClientWarehouse;
        await relayWarehouse.Put("sys", new MemoryStore());
        var local = await relayWarehouse.Put("sys/local", new LeaseCallModel());

        EpServer server = null!;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                server = await relayWarehouse.Put("sys/server" + attempt, new EpServer
                {
                    Port = (ushort)Interlocked.Increment(ref _relayPort),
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

        var downstreamWarehouse = new Warehouse();
        downstreamWarehouse.GetLocalTypeDefByType(typeof(CallLayer));
        var downstream = await downstreamWarehouse.Get<EpConnection>(
            $"ep://localhost:{server.Port}",
            new EpConnectionContext
            {
                AuthenticationMode = AuthenticationMode.None,
                EncryptionMode = EncryptionMode.None,
            });
        if (downstreamInline is long inline)
            downstream.InlineTensorLimit = inline;

        await WaitUntil(() => server.Connections.Count == 1
            && server.Connections.First().IsLeaseSessionOpen
            && downstream.IsLeaseSessionOpen, "the relay's end");
        var relayEnd = server.Connections.First();
        if (upstreamInline is long relayInline)
            relayEnd.InlineTensorLimit = relayInline;

        var viaRelay = (EpResource)await Task.Run(async () =>
            await downstream.Get(origin.Client.Instance.Name + "/sys/model")).WaitAsync(Timeout);

        return new Relay
        {
            Origin = origin,
            Server = server,
            DownstreamWarehouse = downstreamWarehouse,
            Downstream = downstream,
            RelayEnd = relayEnd,
            ViaRelay = viaRelay,
            Local = local,
        };
    }

    [Fact]
    public async Task ARelay_NamesARelayedResourceByItsOwnTypeDefId()
    {
        await using var relay = await StartRelay();
        var relayWarehouse = relay.Origin.Cluster.ClientWarehouse;
        var atRelay = (RemoteTypeDef)relay.Origin.Remote.Instance.Definition;
        var downstream = (RemoteTypeDef)relay.ViaRelay.Instance.Definition;

        // The origin's id is of the origin's id space; the relay serves the definition under the
        // id its own warehouse gave it, and that id finds the same definition at the relay.
        Assert.NotEqual(0u, atRelay.LocalTypeDefId);
        Assert.Equal(atRelay.LocalTypeDefId, downstream.Id);
        Assert.Same(atRelay, relayWarehouse.GetLocalTypeDefById(downstream.Id));
        Assert.Equal(atRelay.Name, downstream.Name);
        Assert.Equal(atRelay.Signature, downstream.Signature);

        var result = await Await(relay.Call("Sum", Counting(4, 4)));
        Assert.NotNull(result);
    }

    [Fact]
    public async Task ARelay_ForwardsALeasedArgumentAndALeasedResult_WithoutLoadingThem()
    {
        await using var relay = await StartRelay(downstreamInline: 1024, upstreamInline: 1024);
        var relayReads = CountReads(relay.Upstream);
        var relayReadsDown = CountReads(relay.RelayEnd);
        var upstreamSent = Capture(relay.Upstream);

        // What only forwarding does: the call goes upstream before the relay reads anything of
        // its argument, and the Leased reply goes downstream before it reads anything of the
        // result. A relay that loaded either would have read first.
        var readsDownBeforeTheCall = -1;
        var readsUpBeforeTheReply = -1;
        var capture = relay.Upstream.PacketSent!;
        relay.Upstream.PacketSent = packet =>
        {
            if (packet[0] >> 5 == 3 && (packet[0] & 0x1F) == (byte)EpPacketRequest.InvokeFunction)
                Interlocked.CompareExchange(ref readsDownBeforeTheCall, Volatile.Read(ref relayReadsDown.Value), -1);
            capture(packet);
        };
        relay.RelayEnd.PacketSent = packet =>
        {
            if (IsLeasedReply(packet))
                Interlocked.CompareExchange(ref readsUpBeforeTheReply, Volatile.Read(ref relayReads.Value), -1);
        };

        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(relay.Call("Sum", Counting(64, 64)))));
        var result = Floats((await Await(relay.Call("Make", 64, 64)))!);
        Assert.Equal(Triangle(64 * 64), result.Sum(value => (double)value));

        Assert.Equal(0, readsDownBeforeTheCall);
        Assert.Equal(0, readsUpBeforeTheReply);

        // The relay forwarded each read: the elements passed through it, read for the next hop.
        Assert.True(relayReadsDown.Value > 0);
        Assert.True(relayReads.Value > 0);

        // The call went upstream with the argument leased on, not loaded at the relay.
        var call = (await CallsIn(upstreamSent, relay.Origin.Server)).First();
        Assert.Single(call.Leases);
        Assert.Equal(0, relay.RelayEnd.LeaseTables.AdmittedArgumentLoad);
        // Every lease it gave reads a handle, not a tensor of its own.
        Assert.Equal(0, relay.RelayEnd.LeaseTables.OwnedResultBytes);
        Assert.Equal(2, relay.Origin.Model.Calls);

        await WaitUntil(() => relay.Origin.Server.LeaseTables.OwnedCount == 0
            && relay.RelayEnd.LeaseTables.OwnedCount == 0, "every lease to end");
        await WaitUntil(() => relay.Upstream.LeaseTables.OwnedCount == 0
            && relay.Upstream.LeaseTables.HeldCount == 0
            && relay.RelayEnd.LeaseTables.HeldCount == 0, "the relay's tables to empty");
    }

    [Fact]
    public async Task ARelay_PassesAHandleBackToTheOrigin_AsTheOriginsOwnId()
    {
        await using var relay = await StartRelay(upstreamInline: 1024);

        var handle = Assert.IsAssignableFrom<TensorLease>(
            await Await(relay.ViaRelay._InvokeLeased(relay.Index("Make"), new object[] { 64, 64 })));
        var originReads = CountReads(relay.Upstream);
        var downstreamReads = CountReads(relay.RelayEnd);

        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(relay.Call("Sum", handle))));

        Assert.Equal(0, originReads.Value);
        Assert.Equal(0, downstreamReads.Value);
        handle.Release();
        await WaitUntil(() => relay.Origin.Server.LeaseTables.OwnedCount == 0, "the release to reach the origin");
        await WaitUntil(() => relay.RelayEnd.LeaseTables.OwnedCount == 0, "the relay's forwarding lease to end");
    }

    [Fact]
    public async Task ARelay_ChecksAndAdmitsAForwardingLeaseReturnedToIt_BeforeLoadingItForAFunctionOfItsOwn()
    {
        await using var relay = await StartRelay(upstreamInline: 1024);
        var local = (EpResource)await Task.Run(async () => await relay.Downstream.Get("sys/local")).WaitAsync(Timeout);
        var sum = local.Instance.Definition.GetFunctionDefByName("Sum").Index;

        // A forwarding lease of the relay's, which reads the origin's result.
        var handle = Assert.IsAssignableFrom<TensorLease>(
            await Await(relay.ViaRelay._InvokeLeased(relay.Index("Make"), new object[] { 64, 64 })));
        var upstreamReads = CountReads(relay.Upstream);

        // 16 KiB to load through the upstream connection: above the bound, nothing is read.
        relay.RelayEnd.MaximumArgumentLoad = 8 * 1024;
        var refused = await Failure(local._Invoke(sum, new object[] { handle }));
        Assert.Equal(ErrorType.Management, refused.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, refused.Code);
        Assert.Equal("The leased arguments of the call are 16384 bytes, above MaximumArgumentLoad (8192).",
            refused.Message);
        Assert.Equal(0, upstreamReads.Value);
        Assert.Equal(0, relay.Local.Calls);

        relay.RelayEnd.MaximumArgumentLoad = 64 * 1024;
        Assert.Equal(Triangle(64 * 64), Convert.ToDouble(await Await(local._Invoke(sum, new object[] { handle }))));
        Assert.True(upstreamReads.Value > 0);
        await WaitUntil(() => relay.RelayEnd.LeaseTables.AdmittedArgumentLoad == 0, "the admission to be released");

        // Read for the call, and not kept in the handle the lease forwards.
        var forward = Assert.IsAssignableFrom<TensorLease>(relay.RelayEnd.LeaseTables.ResolveReturned(handle.LeaseId));
        Assert.False(forward.IsLoaded);

        handle.Release();
        await WaitUntil(() => relay.Origin.Server.LeaseTables.OwnedCount == 0, "the release to reach the origin");
    }

    [Fact]
    public async Task ARelay_PassesAnUpstreamErrorToTheDownstreamCaller()
    {
        await using var relay = await StartRelay(downstreamInline: 1024);

        var failed = await Failure(relay.Call("Fail", Counting(4)));
        Assert.Equal(ErrorType.Exception, failed.Type);
        Assert.Equal(ExceptionCode.RuntimeException, failed.Code);

        // The origin's refusal reaches the downstream caller with its own type and code.
        relay.Origin.Server.MaximumArgumentLoad = 1024;
        var refused = await Failure(relay.Call("Sum", Counting(64, 64)));
        Assert.Equal(ErrorType.Management, refused.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, refused.Code);
        Assert.Contains("MaximumArgumentLoad", refused.Message);

        await WaitUntil(() => relay.Downstream.LeaseTables.OwnedCount == 0
            && relay.RelayEnd.LeaseTables.HeldCount == 0
            && relay.Upstream.LeaseTables.OwnedCount == 0, "every lease to end");
    }

    [Fact]
    public async Task ARelay_RefusesAForwardingLeasePastTheDownstreamConnectionsMaximumLeases_BeforeSendingUpstream()
    {
        await using var relay = await StartRelay(downstreamInline: 1024);
        relay.RelayEnd.MaximumLeases = 1;
        var calls = relay.Origin.Model.Calls;

        var refused = await Failure(relay.Call("Three", Counting(32, 64), Counting(4), Counting(32, 64)));

        Assert.Equal(ErrorType.Management, refused.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, refused.Code);
        Assert.Equal(calls, relay.Origin.Model.Calls);
        Assert.Equal(0, relay.Upstream.LeaseTables.OwnedCount);
    }
}
