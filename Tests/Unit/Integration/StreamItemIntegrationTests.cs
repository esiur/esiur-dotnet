namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Cryptography;
using Esiur.Stores;
using static TensorCallIntegrationTests;

[Export]
public class StreamedLabel : IRecord
{
    public string Text { get; set; } = "";
}

[Resource]
public partial class StreamItemModel
{
    public object?[] Items = Array.Empty<object?>();

    public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How many streams of <see cref="Pulled"/> were closed.</summary>
    public int Closed;

    [Export]
    public async IAsyncEnumerable<object?> Pulled()
    {
        try
        {
            foreach (var item in Items)
            {
                await Task.Yield();
                yield return item;
            }
        }
        finally
        {
            Interlocked.Increment(ref Closed);
        }
    }

    [Export]
    public object? First() => Items[0];

    [Export]
    public IEnumerable<object?> Pushed() => Items;

    /// <summary>A call that is not a stream: it sends the items as its chunks, and ends with the gate.</summary>
    [Export]
    public async Task<string> Chunks(InvocationContext context)
    {
        foreach (var item in Items)
            context.Chunk(item!);

        await Gate.Task;
        return "done";
    }
}

// The two messages of a stream that are lists, docs/stream-items.md: Chunk is [Value] and
// PullStream is [Execution], and what an application streams stays what it was.
[Collection("Integration")]
public class StreamItemIntegrationTests
{
    sealed class Running : IAsyncDisposable
    {
        public IntegrationCluster Cluster = null!;
        public StreamItemModel Model = null!;
        public EpResource Remote = null!;

        /// <summary>The caller's connection, and the end of it at the node it is connected to.</summary>
        public EpConnection Client = null!;
        public EpConnection Node = null!;

        /// <summary>The end at the node of the model: of the client's connection, or of the relay's.</summary>
        public EpConnection Origin = null!;

        public List<EpServer> Relays = new();
        public List<byte[]> Requests = null!;
        public List<byte[]> Replies = null!;

        public ushort Index(string function) => Remote.Instance.Definition.GetFunctionDefByName(function).Index;

        public AsyncStreamReply<object> Stream(string function)
            => Remote._InvokeStream<object>(Index(function), Array.Empty<object>());

        /// <summary>The callback id of the last call.</summary>
        public uint LastCall() => BitConverter.ToUInt32(
            Snapshot(Requests).Last(x => x[0] == (0x60 | (byte)EpPacketRequest.InvokeFunction)), 1);

        public byte[][] Sent(EpPacketRequest request)
            => Snapshot(Requests).Where(x => x[0] == (0x60 | (byte)request)).Select(x => x[5..]).ToArray();

        public byte[][] Chunks()
            => Snapshot(Replies).Where(x => x[0] == (0xA0 | (byte)EpPacketReply.Chunk)).Select(x => x[5..]).ToArray();

        /// <summary>Sends a chunk as given; without a value for null.</summary>
        public void SendChunk(uint callback, string? value)
            => Node.Send(new[] { (byte)(value == null ? 0x89 : 0xA9) }
                .Concat(BitConverter.GetBytes(callback)).Concat(Convert.FromHexString(value ?? "")).ToArray());

        public async ValueTask DisposeAsync()
        {
            Model.Gate.TrySetResult();
            if (Relays.Count > 0)
                try { Client.Destroy(); } catch { }
            foreach (var relay in Relays)
                try { relay.Destroy(); } catch { }
            await Cluster.DisposeAsync();
        }
    }

    static int _port = 16700;

    /// <summary>A client of the node of the model, directly or through a relay.</summary>
    static async Task<Running> Start(bool relayed = false, params object?[] items)
    {
        var model = new StreamItemModel { Items = items };
        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
            await warehouse.Put("sys/model", model)).WaitAsync(Timeout);
        var running = new Running
        {
            Cluster = cluster,
            Model = model,
            Client = cluster.Connection,
            Remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/model")).WaitAsync(Timeout),
            Node = Assert.Single(cluster.Server.Connections),
            Origin = Assert.Single(cluster.Server.Connections),
        };

        if (relayed)
        {
            var relay = cluster.ClientWarehouse;
            await relay.Put("sys", new MemoryStore());
            for (var attempt = 0; running.Relays.Count == 0; attempt++)
                try
                {
                    running.Relays.Add(await relay.Put("sys/server" + attempt, new EpServer
                    {
                        Port = (ushort)Interlocked.Increment(ref _port),
                        AllowUnauthorizedAccess = true,
                        AllowedAuthenticationProviders = Array.Empty<string>(),
                        AllowedEncryptionProviders = Array.Empty<string>(),
                    }));
                }
                catch when (attempt < 20)
                {
                    // The port is taken on this host: try the next one.
                }

            var server = running.Relays[0];
            running.Client = await new Warehouse().Get<EpConnection>($"ep://localhost:{server.Port}", new EpConnectionContext
            {
                AuthenticationMode = AuthenticationMode.None,
                EncryptionMode = EncryptionMode.None,
            });
            await WaitUntil(() => server.Connections.Count == 1 && running.Client.IsLeaseSessionOpen, "the relay's end");
            running.Node = server.Connections.First();
            running.Remote = (EpResource)await Task.Run(async () =>
                await running.Client.Get(cluster.Connection.Instance.Name + "/sys/model")).WaitAsync(Timeout);
        }

        running.Requests = Capture(running.Client);
        running.Replies = Capture(running.Node);
        return running;
    }

    static async Task<List<object?>> All(AsyncStreamReply<object> stream)
    {
        var received = new List<object?>();
        await using var items = stream.GetAsyncEnumerator();
        while (await items.MoveNextAsync().AsTask().WaitAsync(Timeout))
            received.Add(items.Current);
        return received;
    }

    static async Task<AsyncException> FailureOf(Func<Task> work)
        => await Assert.ThrowsAsync<AsyncException>(work);

    static void AssertParseError(AsyncException error, string message)
        => Assert.Equal((ErrorType.Management, ExceptionCode.ParseError, message), (error.Type, error.Code, error.Message));

    /// <summary>A value as text, with numbers as they are at any width.</summary>
    static string Text(object? value) => value switch
    {
        null => "null",
        string text => $"'{text}'",
        bool flag => flag ? "true" : "false",
        System.Collections.IEnumerable list => "[" + string.Join(",", list.Cast<object?>().Select(Text)) + "]",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    // What is no list, what is one, and what looks like the message itself.
    static object?[] Odd() => new object?[]
    {
        5, "Hello", null, Array.Empty<object>(), new object[] { 1, 2 }, new object[] { new object[] { 1, 2 } },
        new object?[] { null }, new object[] { Array.Empty<object>() }, new object?[] { 5, null }, true, new[] { 7, 8 },
    };

    const string OddText = "5 'Hello' null [] [1,2] [[1,2]] [null] [[]] [5,null] true [7,8]";

    [Theory]
    [InlineData("Pulled", false)]
    [InlineData("Pushed", false)]
    [InlineData("Pulled", true)]
    [InlineData("Pushed", true)]
    public async Task TheItemsOfAStream_AreWhatTheFunctionGave_EachInAListOnTheWire(string function, bool relayed)
    {
        await using var running = await Start(relayed, Odd());

        Assert.Equal(OddText, string.Join(" ", (await All(running.Stream(function))).Select(Text)));

        var chunks = running.Chunks();
        Assert.Equal(Odd().Length, chunks.Length);
        for (var i = 0; i < chunks.Length; i++)
        {
            // Exactly one item, the value as it is written anywhere else.
            var tdu = PlainTdu.Parse(chunks[i], 0, (uint)chunks[i].Length);
            Assert.Equal(TduIdentifier.List, tdu.Identifier);
            Assert.Equal((ulong)chunks[i].Length, tdu.TotalLength);
            Assert.Equal(
                Convert.ToHexString(Codec.Compose(Odd()[i]!, running.Cluster.ServerWarehouse, null!)),
                Convert.ToHexString(chunks[i][(int)tdu.PayloadOffset..]));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsTensorsAndResources_KeepTheirOrder(bool relayed)
    {
        await using var running = await Start(relayed);
        running.Model.Items = new object?[]
        {
            // The first waits for its type to be fetched, and the others for it.
            new StreamedLabel { Text = "kept" }, "between", Counting(2, 3), running.Model, "last",
        };

        var items = await All(running.Stream("Pushed"));

        Assert.Equal(5, items.Count);
        Assert.Equal("kept", LabelOf(items[0]!));
        Assert.Equal("between", items[1]);
        Assert.Equal(15, SumOf((Tensor)items[2]!));
        Assert.Same(running.Remote, items[3]);
        Assert.Equal("last", items[4]);
        Assert.All(running.Chunks(), chunk => Assert.Equal((byte)TduIdentifier.List, (byte)(chunk[0] & 0xC7)));
    }

    /// <summary>The text of the record the caller read: of its class, or one of a type it only fetched.</summary>
    static object? LabelOf(object record)
        => record is StreamedLabel label ? label.Text : Assert.IsAssignableFrom<Record>(record).Values.Single();

    [Fact]
    public async Task APullStream_IsPulledWithAListOfItsCallbackId()
    {
        await using var running = await Start(false, 1);
        Assert.Single(await All(running.Stream("Pulled")));

        var id = running.LastCall();
        var pulls = running.Sent(EpPacketRequest.PullStream);
        Assert.Equal(2, pulls.Length);
        Assert.All(pulls, pull => Assert.Equal(
            Convert.ToHexString(Codec.Compose(new object[] { id }, Warehouse.Default, null!)), Convert.ToHexString(pull)));
    }

    [Fact]
    public async Task TheOtherRequestsAboutAnExecution_StayABareId()
    {
        await using var running = await Start(false, 1, 2, 3);
        var stream = running.Stream("Pulled");
        await using (var items = stream.GetAsyncEnumerator())
            Assert.True(await items.MoveNextAsync().AsTask().WaitAsync(Timeout));

        // Leaving the stream before its end terminates it.
        await WaitUntil(() => running.Sent(EpPacketRequest.TerminateExecution).Length == 1, "the stream to be terminated");
        Assert.Equal(
            Convert.ToHexString(Codec.Compose(running.LastCall(), Warehouse.Default, null!)),
            Convert.ToHexString(running.Sent(EpPacketRequest.TerminateExecution)[0]));
    }

    [Fact]
    public async Task APullThatIsNoListOfAnId_IsAnsweredParseError_AndTheStreamGoesOn()
    {
        await using var running = await Start(false, "first", "second");
        var stream = running.Stream("Pulled");
        await using var items = stream.GetAsyncEnumerator();
        Assert.True(await items.MoveNextAsync().AsTask().WaitAsync(Timeout));
        var id = running.LastCall();

        foreach (var value in new object?[]
                 {
                     id, Array.Empty<object>(), new object[] { "5" }, new object?[] { null }, new object[] { -1 },
                     new object[] { id + 0.5 }, new[] { id },
                 })
            AssertParseError(
                await Failure(running.Client.SendRequest(EpPacketRequest.PullStream, new[] { value! })),
                StreamItems.PullError);

        var unknown = await Failure(running.Client.SendRequest(
            EpPacketRequest.PullStream, StreamItems.ComposePull(uint.MaxValue)));
        Assert.Equal((ErrorType.Management, ExceptionCode.NotAllowed), (unknown.Type, unknown.Code));

        // A later version's item, a count say, is ignored: one item is produced for one request.
        await Await(running.Client.SendRequest(EpPacketRequest.PullStream, new object[] { new object[] { id, 16 } }));
        Assert.True(await items.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal("second", items.Current);
        Assert.True(running.Client.IsConnected);
    }

    [Theory]
    [InlineData(null)]             // no value
    [InlineData("490548656c6c6f")] // a text
    [InlineData("00")]             // null
    [InlineData("42")]             // an empty list
    [InlineData("880448080102")]   // a typed list
    public async Task AChunkThatIsNoListWithAValue_EndsItsStream_AfterTheItemsBeforeIt(string? value)
    {
        await using var running = await Start(false, "kept");
        var stream = running.Stream("Pulled");
        await using var items = stream.GetAsyncEnumerator();
        Assert.True(await items.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal("kept", items.Current);

        running.SendChunk(running.LastCall(), value);
        await WaitUntil(() => stream.Failed, "the stream to fail");
        AssertParseError(
            await FailureOf(() => items.MoveNextAsync().AsTask().WaitAsync(Timeout)), StreamItems.ItemError);

        Assert.True(running.Client.IsConnected);
        Assert.Equal(new object[] { "kept" }, await All(running.Stream("Pushed")));
    }

    [Fact]
    public async Task TheChunksOfACallThatIsNoStream_AreReadTheSame()
    {
        await using var running = await Start(false, "part", new object[] { 1, 2 }, Array.Empty<object>());
        var received = new List<object?>();
        var call = running.Remote._Invoke(running.Index("Chunks"), Array.Empty<object>());
        call.Chunk(item => { lock (received) received.Add(item); });

        await WaitUntil(() => { lock (received) return received.Count == 3; }, "the chunks");
        Assert.Equal("'part' [1,2] []", string.Join(" ", received.Select(Text)));
        Assert.Equal(3, running.Chunks().Length);

        running.Model.Gate.SetResult();
        Assert.Equal("done", await Await(call));
    }

    [Fact]
    public async Task AMalformedChunkOfACallThatIsNoStream_EndsTheCall()
    {
        await using var running = await Start();
        var call = running.Remote._Invoke(running.Index("Chunks"), Array.Empty<object>());
        running.SendChunk(running.LastCall(), "0805");
        AssertParseError(await Failure(call), StreamItems.ItemError);
        Assert.True(running.Client.IsConnected);
    }

    [Fact]
    public async Task ItemsAfterTheValue_AreNotEvenDecoded()
    {
        await using var running = await Start();
        var received = new List<object?>();
        var call = running.Remote._Invoke(running.Index("Chunks"), Array.Empty<object>());
        call.Chunk(item => { lock (received) received.Add(item); });

        // The second item is a head, which no item may be, and claims more than there is.
        running.SendChunk(running.LastCall(), "4a09" + "490548656c6c6f" + "880b");
        await WaitUntil(() => { lock (received) return received.Count == 1; }, "the chunk");
        Assert.Equal("Hello", received[0]);

        // A value that runs past its list.
        running.SendChunk(running.LastCall(), "4a03" + "490548");
        var error = await Failure(call);
        Assert.Equal((ErrorType.Management, ExceptionCode.ParseError), (error.Type, error.Code));
        Assert.True(running.Client.IsConnected);
    }

    [Fact]
    public async Task TheDepthOfAnItem_CountsFromItsValue()
    {
        // Three lists in one another, which is what the caller takes, and then four.
        await using var running = await Start(false,
            new object[] { new object[] { Array.Empty<object>() } },
            new object[] { new object[] { new object[] { Array.Empty<object>() } } });
        running.Cluster.ClientWarehouse.Configuration.Parser.MaximumValueDepth = 3;

        await using var items = running.Stream("Pulled").GetAsyncEnumerator();
        Assert.True(await items.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal("[[[]]]", Text(items.Current));

        var error = await FailureOf(() => items.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal((ErrorType.Management, ExceptionCode.ParserLimitExceeded), (error.Type, error.Code));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnItemTheCallerCannotTake_StopsTheSourceAtTheNode(bool relayed)
    {
        await using var running = await Start(relayed, "kept", "never asked for");
        var requests = relayed ? Capture(running.Cluster.Connection) : running.Requests;
        var stream = running.Stream("Pulled");
        await using var items = stream.GetAsyncEnumerator();
        Assert.True(await items.MoveNextAsync().AsTask().WaitAsync(Timeout));

        // The node of the model sends one that the connection next to it cannot read.
        var id = BitConverter.ToUInt32(
            Snapshot(requests).Last(x => x[0] == (0x60 | (byte)EpPacketRequest.InvokeFunction)), 1);
        running.Origin.Send(new[] { (byte)0xA9 }.Concat(BitConverter.GetBytes(id))
            .Concat(Convert.FromHexString("490548656c6c6f")).ToArray());

        await WaitUntil(() => stream.Failed, "the stream to fail");
        AssertParseError(
            await FailureOf(() => items.MoveNextAsync().AsTask().WaitAsync(Timeout)), StreamItems.ItemError);
        await WaitUntil(() => running.Model.Closed == 1, "the source to be closed");

        Assert.Single(Snapshot(requests), x => x[0] == (0x60 | (byte)EpPacketRequest.TerminateExecution));
        Assert.True(running.Client.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheChunksOfACallThatIsNoStream_ArriveInOrderBeforeItsResult(bool relayed)
    {
        // The first waits for its type to be fetched, and the others and the result for it.
        await using var running = await Start(relayed, new StreamedLabel { Text = "kept" }, new object[] { 1, 2 }, "last");
        running.Model.Gate.SetResult();
        var received = new List<object?>();
        var call = running.Remote._Invoke(running.Index("Chunks"), Array.Empty<object>(), new EpCallOptions
        {
            // Set before the request is sent, as the chunks may come before this thread goes on.
            ChunkReceived = item => { lock (received) received.Add(item); },
        });

        Assert.Equal("done", await Await(call));
        lock (received)
        {
            Assert.Equal(3, received.Count);
            Assert.Equal("kept", LabelOf(received[0]!));
            Assert.Equal("[1,2] 'last'", string.Join(" ", received.Skip(1).Select(Text)));
        }
    }

    [Fact]
    public async Task ARelayedChunkAboveTheLimitsOfTheCaller_EndsTheCallOnce()
    {
        await using var running = await Start(true, "first", new string('x', 3000), "dropped");
        running.Node.Session.RemoteHeaders.MaximumPacketSize = 2000;
        running.Model.Gate.SetResult();
        var received = new List<object?>();
        var call = running.Remote._Invoke(running.Index("Chunks"), Array.Empty<object>(), new EpCallOptions
        {
            ChunkReceived = item => { lock (received) received.Add(item); },
        });

        var error = await Failure(call);
        Assert.Equal((ErrorType.Exception, ExceptionCode.ParserLimitExceeded), (error.Type, error.Code));
        Assert.Equal("first", Assert.Single(received));

        // A later call is answered after whatever the first one would still have sent.
        running.Node.Session.RemoteHeaders.MaximumPacketSize = 0;
        running.Model.Items = new object?[] { "next" };
        Assert.Equal("next", await Await(running.Remote._Invoke(running.Index("First"), Array.Empty<object>())));
        Assert.Equal(
            new[] { EpPacketReply.Chunk, EpPacketReply.ExecutionError, EpPacketReply.Completed },
            Snapshot(running.Replies).Where(x => (x[0] & 0xC0) == 0x80).Select(x => (EpPacketReply)(x[0] & 0x1F)));
    }

    [Fact]
    public async Task AResourceARelayMeetsInAResult_IsPutInItsWarehouse_AndReachesTheCaller()
    {
        await using var running = await Start(true);
        running.Model.Items = new object?[]
        {
            await running.Cluster.ServerWarehouse.Put("sys/other", new StreamItemModel { Items = new object?[] { "other" } }),
        };

        var other = Assert.IsAssignableFrom<EpResource>(
            await Await(running.Remote._Invoke(running.Index("First"), Array.Empty<object>())));
        Assert.Equal("other", await Await(other._Invoke(running.Index("First"), Array.Empty<object>())));
    }
}
