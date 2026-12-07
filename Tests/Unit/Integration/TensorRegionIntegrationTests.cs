namespace Esiur.Tests.Unit.Integration;

using System.Runtime.InteropServices;
using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Sockets;
using Esiur.Protocol;
using Esiur.Resource;

[Resource]
public partial class TensorRegionNode
{
    [Export]
    Tensor<float> weights = new Tensor<float>(3, 4);

    // A rectangular array is a tensor to the peer; a region of it is published the same way.
    [Export]
    float[,] grid = new float[2, 3];

    [Export]
    int counter;

    [Export]
    Tensor<float>? missing;

    /// <summary>Changes one row in place and publishes only that row.</summary>
    public void FillRow(int row, float value)
    {
        var columns = weights.Shape[1];
        weights.Data.Span.Slice(row * columns, columns).Fill(value);
        Instance!.ModifiedRegion(nameof(Weights), new[] { row, 0 }, new[] { 1, columns });
    }

    public void SetCell(int row, int column, float value)
    {
        grid[row, column] = value;
        Instance!.ModifiedRegion(nameof(Grid), new[] { row, column }, new[] { 1, 1 });
    }

    /// <summary>Changes the tensor without telling anyone, as a node with a bug would.</summary>
    public void ReplaceSilently(Tensor<float> value) => weights = value;
}

// docs/tensor-type.md, "Region updates" and "Delivery", over a live connection.
[Collection("Integration")]
public class TensorRegionIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static async Task<(IntegrationCluster Cluster, TensorRegionNode Node, EpResource Remote)> StartAsync(
        bool encrypted = false)
    {
        TensorRegionNode? node = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse => node = await warehouse.Put("sys/region", new TensorRegionNode()),
                encrypted: encrypted)
            .WaitAsync(Timeout);

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/region"))
            .WaitAsync(Timeout);

        return (cluster, node!, remote);
    }

    static async Task WaitUntilAsync(Func<bool> condition, string what = "the condition")
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    static bool Holds(EpResource remote, ushort index, int expected)
        => remote.TryGetPropertyValue(index, out var value) && value != null && Convert.ToInt32(value) == expected;

    static ushort IndexOf(EpResource remote, string name)
        => remote.Instance.Definition.GetPropertyDefByName(name).Index;

    static Tensor<float> Held(EpResource remote, ushort index)
    {
        Assert.True(remote.TryGetPropertyValue(index, out var value));
        return Assert.IsType<Tensor<float>>(value);
    }

    static float[] BufferOf(Tensor<float> tensor)
    {
        Assert.True(MemoryMarshal.TryGetArray<float>(tensor.Data, out var segment));
        return segment.Array!;
    }

    static EpConnection ServerConnection(IntegrationCluster cluster)
        => Assert.Single(cluster.Server.Connections);

    // ---- a region travels ----------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARegion_IsAppliedInPlaceAndTheTensorObjectIsReplaced(bool encrypted)
    {
        var (cluster, node, remote) = await StartAsync(encrypted);
        await using var _ = cluster;

        var index = IndexOf(remote, "Weights");
        var before = Held(remote, index);
        var buffer = BufferOf(before);

        var seen = new List<object>();
        await Task.Run(async () => await remote.OnAsync(":Weights", value => { lock (seen) seen.Add(value); }))
            .WaitAsync(Timeout);

        node.FillRow(1, 7);

        // The elements change in the buffer first, then the object is replaced and the
        // listeners are told; wait for the last of the three.
        await WaitUntilAsync(() => { lock (seen) return seen.Count == 1; }, "the region");

        var after = Held(remote, index);

        // A new object, so that code comparing references sees a change, over the same buffer,
        // so that no element outside the region was copied.
        Assert.NotSame(before, after);
        Assert.Same(buffer, BufferOf(after));
        Assert.Equal(new[] { 3, 4 }, after.Shape);
        Assert.Equal(new float[] { 0, 0, 0, 0, 7, 7, 7, 7, 0, 0, 0, 0 }, after.ToArray());

        // It took a revision like any modification, and the listener got the new object.
        Assert.Equal(node.Instance!.GetAge(index), remote.Instance.GetAge(index));
        lock (seen)
            Assert.Same(after, Assert.Single(seen));

        // Regions arrive in the order they were published.
        node.FillRow(0, 1);
        node.FillRow(2, 3);
        node.FillRow(1, 2);

        await WaitUntilAsync(() => { lock (seen) return seen.Count == 4; }, "the last region");
        Assert.Equal(new float[] { 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3 }, Held(remote, index).ToArray());
        Assert.Same(buffer, BufferOf(Held(remote, index)));
    }

    [Fact]
    public async Task ARegionOfARectangularArray_IsPublishedTheSameWay()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = IndexOf(remote, "Grid");

        node.SetCell(1, 2, 5);

        await WaitUntilAsync(() => Held(remote, index).Span[5] == 5, "the cell");
        Assert.Equal(new float[] { 0, 0, 0, 0, 0, 5 }, Held(remote, index).ToArray());
    }

    [Fact]
    public async Task ModifiedRegion_RefusesWhatIsNotARegionOfTheTensor()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var instance = node.Instance!;
        var age = instance.Age;

        var outside = Assert.Throws<ArgumentException>(() =>
            instance.ModifiedRegion("Weights", new[] { 3, 0 }, new[] { 1, 4 }));
        Assert.Equal(
            "Property `Weights` is Tensor<Float32>[3,4] and has no region of size [1,4] at offset [3,0].",
            outside.Message);

        var rank = Assert.Throws<ArgumentException>(() =>
            instance.ModifiedRegion("Weights", new[] { 0 }, new[] { 3 }));
        Assert.Equal(
            "Property `Weights` is Tensor<Float32>[3,4] and has no region of size [3] at offset [0].",
            rank.Message);

        var array = Assert.Throws<ArgumentException>(() =>
            instance.ModifiedRegion("Grid", new[] { 0, 3 }, new[] { 1, 1 }));
        Assert.Equal(
            "Property `Grid` is Tensor<Float32>[2,3] and has no region of size [1,1] at offset [0,3].",
            array.Message);

        var none = Assert.Throws<ArgumentException>(() =>
            instance.ModifiedRegion("Missing", new[] { 0 }, new[] { 1 }));
        Assert.Equal("Property `Missing` holds no tensor to take a region of.", none.Message);

        var scalar = Assert.Throws<ArgumentException>(() =>
            instance.ModifiedRegion("Counter", new int[0], new int[0]));
        Assert.Equal("Property `Counter` holds no tensor to take a region of.", scalar.Message);

        Assert.Throws<ArgumentException>(() => instance.ModifiedRegion("Nothing", new[] { 0 }, new[] { 1 }));

        // Nothing was published and no revision was taken.
        Assert.Equal(age, instance.Age);
    }

    // ---- a receiver never guesses --------------------------------------------------------

    [Fact]
    public async Task ARegionThatDoesNotFitTheCopy_IsDiscardedAndTheResourceReattached()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = IndexOf(remote, "Weights");
        var counter = IndexOf(remote, "Counter");

        node.Counter = 5;
        await WaitUntilAsync(() => Holds(remote, counter, 5), "the counter");

        // The node's tensor grows without a notification, then a region is published that lies
        // outside the copy the client holds.
        var grown = new Tensor<float>(5, 4);
        for (var i = 0; i < grown.Length; i++)
            grown.Span[i] = i;

        node.ReplaceSilently(grown);
        node.FillRow(4, 9);

        await WaitUntilAsync(() => Held(remote, index).Shape[0] == 5, "the whole tensor");

        var recovered = Held(remote, index);
        Assert.Equal(new[] { 5, 4 }, recovered.Shape);
        Assert.Equal(
            new float[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 9, 9, 9, 9 },
            recovered.ToArray());
        Assert.Equal(node.Instance!.GetAge(index), remote.Instance.GetAge(index));

        // The rest of the resource is as it was, and regions apply again.
        Assert.True(Holds(remote, counter, 5));

        node.FillRow(0, -1);
        await WaitUntilAsync(() => Held(remote, index).Span[0] == -1, "a region after the recovery");
        Assert.Equal(-1f, Held(remote, index).Span[3]);
        Assert.Equal(4f, Held(remote, index).Span[4]);

        // Whole modifications still arrive after the attachment was replaced.
        node.Counter = 6;
        await WaitUntilAsync(() => Holds(remote, counter, 6), "the counter again");
    }

    [Fact]
    public async Task ARegionWithAnotherElementType_IsDiscardedAndTheWholeValueKept()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = IndexOf(remote, "Weights");
        var property = remote.Instance.Definition.GetPropertyDefByName("Weights");

        node.FillRow(2, 4);
        await WaitUntilAsync(() => Held(remote, index).Span[8] == 4, "the region");

        // As a peer that broke the rule would send it: doubles into a tensor of floats.
        await WaitUntilAsync(
            () => remote.Instance.GetAge(index) == node.Instance!.GetAge(index), "the revision of the region");

        var cursor = new ResourceCursor(remote.Instance.Generation, remote.Instance.Age + 1);
        remote._UpdatePropertyRegionByIndex(
            index,
            remote.Instance.GetAge(index) ?? 0,
            new[] { 0, 0 },
            new Tensor<double>(new double[] { 1, 1, 1, 1 }, 1, 4),
            cursor,
            DateTime.UtcNow);

        // Not applied; the node is asked for the state and answers with what it has.
        await Task.Delay(200);
        Assert.Equal(new float[] { 0, 0, 0, 0, 0, 0, 0, 0, 4, 4, 4, 4 }, Held(remote, index).ToArray());

        node.FillRow(0, 8);
        await WaitUntilAsync(() => Held(remote, index).Span[0] == 8, "a region after the recovery");
        Assert.Equal(new float[] { 8, 8, 8, 8, 0, 0, 0, 0, 4, 4, 4, 4 }, Held(remote, index).ToArray());
    }

    // ---- a region builds on one revision ---------------------------------------------------

    [Fact]
    public async Task ARegion_NamesTheRevisionItBuildsOn()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = IndexOf(remote, "Weights");

        var published = new List<PropertyModificationInfo>();
        var relayed = new List<PropertyModificationInfo>();

        node.Instance!.PropertyModified += info => { lock (published) published.Add(info); };
        remote.Instance.PropertyModified += info => { lock (relayed) relayed.Add(info); };

        var attached = node.Instance.GetAge(index) ?? 0;

        node.FillRow(0, 1);
        var first = node.Instance.GetAge(index)!.Value;

        node.Counter = 3;

        node.FillRow(1, 2);
        var second = node.Instance.GetAge(index)!.Value;

        await WaitUntilAsync(() => { lock (relayed) return relayed.Count == 3; }, "the updates");

        // What a proxy raises for whoever is attached to it is what the node raised.
        foreach (var raised in new[] { published, relayed })
        {
            PropertyModificationInfo[] seen;
            lock (raised)
                seen = raised.ToArray();

            Assert.Equal(3, seen.Length);

            Assert.NotNull(seen[0].Region);
            Assert.Equal(attached, seen[0].BaseAge);
            Assert.Equal(first, seen[0].Cursor.Revision);

            // A whole value builds on nothing.
            Assert.Null(seen[1].Region);
            Assert.Equal(0UL, seen[1].BaseAge);

            // The base is the last revision of this property, not of the resource: the
            // counter took a revision in between.
            Assert.NotNull(seen[2].Region);
            Assert.Equal(first, seen[2].BaseAge);
            Assert.Equal(second, seen[2].Cursor.Revision);
            Assert.True(second > first + 1);
        }
    }

    [Fact]
    public async Task ARegionThatBuildsOnAnotherRevision_IsDiscardedAndTheWholeValueFetched()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = IndexOf(remote, "Weights");

        node.FillRow(2, 4);
        await WaitUntilAsync(
            () => remote.Instance.GetAge(index) == node.Instance!.GetAge(index), "the region");

        // As a copy that missed that update would be: the old elements at an older revision.
        // The shape and the element type are right, so nothing else would refuse the next region.
        var behind = Held(remote, index);
        behind.Span.Slice(8, 4).Clear();
        remote.Instance.SetAge(index, node.Instance!.GetAge(index) - 1);

        node.FillRow(0, 8);

        await WaitUntilAsync(
            () => remote.Instance.GetAge(index) == node.Instance.GetAge(index), "the whole value");

        // Row 2 is back: the region was not applied to the old elements, the whole value was
        // asked for. It came as a whole value, so the proxy holds another buffer.
        var recovered = Held(remote, index);
        Assert.Equal(new float[] { 8, 8, 8, 8, 0, 0, 0, 0, 4, 4, 4, 4 }, recovered.ToArray());
        Assert.NotSame(BufferOf(behind), BufferOf(recovered));

        // Regions apply again, to the new buffer.
        node.FillRow(1, 5);
        await WaitUntilAsync(
            () => remote.Instance.GetAge(index) == node.Instance.GetAge(index), "a region after the recovery");
        Assert.Equal(new float[] { 8, 8, 8, 8, 5, 5, 5, 5, 4, 4, 4, 4 }, Held(remote, index).ToArray());
        Assert.Same(BufferOf(recovered), BufferOf(Held(remote, index)));
    }

    [Fact]
    public async Task AReconnectThatLeftTheCopyBehind_IsRepairedByTheReattach()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        cluster.Connection.AutoReconnect = true;
        cluster.Connection.ReconnectInterval = 1;

        var index = IndexOf(remote, "Weights");
        var counter = IndexOf(remote, "Counter");
        var server = ServerConnection(cluster);
        var socket = Assert.IsAssignableFrom<TcpSocket>(server.Socket);

        // Two regions wait in the socket; the third does not fit below the high mark and is
        // skipped; a later modification of another property does fit.
        socket.Hold();

        node.FillRow(0, 1);
        var packet = server.OutstandingStateBytes;

        node.FillRow(1, 2);
        Assert.Equal(packet * 2, server.OutstandingStateBytes);

        server.StateDeliveryBound = packet * 59 / 10;

        node.FillRow(2, 3);
        Assert.True(server.IsPropertyStale(node, index));

        node.Counter = 5;
        Assert.False(server.IsPropertyStale(node, counter));

        // A low mark of zero: the whole value is never sent on this connection.
        server.StateDeliveryBound = 2;
        socket.Unhold();

        await WaitUntilAsync(() => Holds(remote, counter, 5), "the counter");
        Assert.True(server.IsPropertyStale(node, index));

        // The connection is lost with the property still stale. The client has seen a revision
        // after the one it missed, so its cursor says nothing is missing. The reattach names
        // the age of the tensor itself, and the node answers with the row that changed since
        // (docs/tensor-reattach.md, "A copy that is behind").
        var before = BufferOf(Held(remote, index));
        server.Destroy();

        await WaitUntilAsync(() => !cluster.Connection.IsConnected, "the connection to drop");
        await WaitUntilAsync(() => cluster.Connection.IsConnected, "the connection to return");

        node.Counter = 6;
        await WaitUntilAsync(() => Holds(remote, counter, 6), "the attachment to be live again");

        Assert.Equal(new float[] { 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3 }, Held(remote, index).ToArray());
        Assert.Equal(node.Instance!.GetAge(index), remote.Instance.GetAge(index));

        // The row was written into the buffer the proxy already held: no whole value came.
        Assert.Same(before, BufferOf(Held(remote, index)));

        // The next region builds on the revision the copy is now at.
        node.FillRow(0, 9);

        await WaitUntilAsync(
            () => remote.Instance.GetAge(index) == node.Instance.GetAge(index), "the next region");
        Assert.Equal(new float[] { 9, 9, 9, 9, 2, 2, 2, 2, 3, 3, 3, 3 }, Held(remote, index).ToArray());
        Assert.Same(before, BufferOf(Held(remote, index)));
    }

    // ---- slow subscribers ----------------------------------------------------------------

    [Fact]
    public async Task ASlowPeer_GetsTheWholeValueOnceInsteadOfTheRegionsItMissed()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = IndexOf(remote, "Weights");
        var server = ServerConnection(cluster);
        var socket = Assert.IsAssignableFrom<TcpSocket>(server.Socket);

        server.EnableRuntimeMetrics();

        var before = Held(remote, index);

        // The peer stops reading: nothing leaves the socket.
        socket.Hold();

        node.FillRow(0, 1);

        var packet = server.OutstandingStateBytes;
        Assert.True(packet > 0);
        Assert.Equal(0, server.StalePropertyCount);

        // Marks of one and a half packets and three quarters of one: a second region does not
        // fit below the high mark, and the count is below the low mark once the first is written.
        server.StateDeliveryBound = packet * 3;
        Assert.Equal(packet * 3 / 2, server.StateHighMark);
        Assert.Equal(packet * 3 / 4, server.StateLowMark);

        node.FillRow(1, 2);
        Assert.Equal(1, server.StalePropertyCount);
        Assert.True(server.IsPropertyStale(node, index));

        var outstanding = server.OutstandingStateBytes;

        // While stale, its notifications are skipped: nothing more is queued.
        node.FillRow(2, 3);
        node.FillRow(0, 4);
        Assert.Equal(outstanding, server.OutstandingStateBytes);
        Assert.Equal(3, server.GetRuntimeMetrics().ConflatedNotifications);

        // Other properties are judged on their own.
        var counter = IndexOf(remote, "Counter");
        Assert.False(server.IsPropertyStale(node, counter));

        // The peer reads again. The first region arrives, then the whole value, once.
        socket.Unhold();

        await WaitUntilAsync(() => server.StalePropertyCount == 0 && server.OutstandingStateBytes == 0, "the flush");
        await WaitUntilAsync(() => Held(remote, index).Span[8] == 3, "the whole value");

        var after = Held(remote, index);
        Assert.Equal(new float[] { 4, 4, 4, 4, 2, 2, 2, 2, 3, 3, 3, 3 }, after.ToArray());
        Assert.Equal(node.Instance!.GetAge(index), remote.Instance.GetAge(index));

        // It came as a whole value: the proxy holds another buffer now.
        Assert.NotSame(BufferOf(before), BufferOf(after));

        // The property is live again and regions apply to the new buffer.
        server.StateDeliveryBound = null;
        node.FillRow(1, 6);
        await WaitUntilAsync(() => Held(remote, index).Span[4] == 6, "a region after the flush");
        Assert.Same(BufferOf(after), BufferOf(Held(remote, index)));
        Assert.Equal(3, server.GetRuntimeMetrics().ConflatedNotifications);
    }

    [Fact]
    public async Task TheRuleCoversEveryPropertyType()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var counter = IndexOf(remote, "Counter");
        var server = ServerConnection(cluster);
        var socket = Assert.IsAssignableFrom<TcpSocket>(server.Socket);

        // No property notification fits below the high mark: the last modification of a burst
        // used to be the one that was lost, and the peer stayed behind until the next change.
        server.StateDeliveryBound = 8;
        server.EnableRuntimeMetrics();
        socket.Hold();

        for (var i = 1; i <= 20; i++)
            node.Counter = i;

        socket.Unhold();

        await WaitUntilAsync(() => Holds(remote, counter, 20), "the last value");
        await WaitUntilAsync(() => server.StalePropertyCount == 0, "the property to be live");

        // Twenty modifications, far fewer packets.
        var metrics = server.GetRuntimeMetrics();
        Assert.True(metrics.ConflatedNotifications >= 18, $"{metrics.ConflatedNotifications} conflated");
        Assert.True(metrics.SentPropertyModifications <= 3, $"{metrics.SentPropertyModifications} sent");
        Assert.Equal(node.Instance!.GetAge(counter), remote.Instance.GetAge(counter));
    }

    [Fact]
    public async Task AReattachOfAnAttachedResource_ReturnsWhatWasSkipped()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = IndexOf(remote, "Weights");
        var server = ServerConnection(cluster);

        // Stale, and nothing will flush it: the first region stays queued above the low mark,
        // because the socket is held.
        var socket = Assert.IsAssignableFrom<TcpSocket>(server.Socket);
        socket.Hold();

        node.FillRow(0, 1);
        server.StateDeliveryBound = server.OutstandingStateBytes * 3;

        node.FillRow(1, 2);
        Assert.True(server.IsPropertyStale(node, index));

        // The client asks for the state again; the reply carries the whole tensor and the
        // property is live from the reply on.
        var resynchronized = cluster.Connection.Resynchronize(remote);
        socket.Unhold();

        Assert.True(await Task.Run(async () => await resynchronized).WaitAsync(Timeout));

        await WaitUntilAsync(() => Held(remote, index).Span[4] == 2, "the whole value");
        Assert.Equal(new float[] { 1, 1, 1, 1, 2, 2, 2, 2, 0, 0, 0, 0 }, Held(remote, index).ToArray());

        server.StateDeliveryBound = null;
        await WaitUntilAsync(() => !server.IsPropertyStale(node, index), "the property to be live");

        node.FillRow(2, 3);
        await WaitUntilAsync(() => Held(remote, index).Span[8] == 3, "a region after the reattach");
    }
}
