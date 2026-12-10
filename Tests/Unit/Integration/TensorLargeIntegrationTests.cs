namespace Esiur.Tests.Unit.Integration;

using System.Reflection;
using System.Runtime.InteropServices;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Permissions;

[Resource]
public partial class TensorLargeNode : IRegionWriteHandler
{
    public const int Rows = 64;
    public const int Columns = 256;

    // 65536 bytes: above the allocation limit the tests give the client.
    [Export, RegionWritable]
    Tensor<float> weights = new Tensor<float>(Rows, Columns);

    // Writable as a whole, and not by regions.
    [Export]
    Tensor<float> plain = new Tensor<float>(2, 3);

    [Export]
    int counter;

    /// <summary>When set, the resource refuses region writes with this message.</summary>
    public string? Refusal;

    public int RegionWrites;

    public void RegionWriting(PropertyDef property, TensorRegion region, EpConnection sender)
    {
        if (Refusal != null)
            throw new InvalidOperationException(Refusal);

        RegionWrites++;
    }

    public void FillRows(int row, int count, float value)
    {
        weights.Data.Span.Slice(row * Columns, count * Columns).Fill(value);
        Instance!.ModifiedRegion(nameof(Weights), new[] { row, 0 }, new[] { count, Columns });
    }

    public float[] Snapshot() => weights.ToArray();
}

// docs/tensor-large.md and docs/tensor-region-writes.md over a live connection.
[Collection("Integration")]
public class TensorLargeIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    const int ClientAllocationLimit = 16 * 1024;

    sealed class AllowPropertySetPermissions : IPermissionsManager
    {
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(
            IResource resource,
            Session session,
            ActionType action,
            MemberDef member,
            object inquirer = null!)
            => action == ActionType.SetProperty ? Ruling.Allowed : Ruling.DontCare;

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }

    static async Task<(IntegrationCluster Cluster, TensorLargeNode Node)> StartClusterAsync(
        int clientAllocationLimit = ClientAllocationLimit,
        Action<EpServer>? serverCreated = null)
    {
        TensorLargeNode? node = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse =>
                {
                    var permissions = new AllowPropertySetPermissions();
                    warehouse.RegisterManager(permissions);

                    node = await warehouse.Put("sys/large", new TensorLargeNode());
                    node.Instance!.Managers.Add(permissions);
                },
                serverCreated: serverCreated,
                populateClient: warehouse =>
                {
                    if (clientAllocationLimit > 0)
                        warehouse.Configuration.Parser.MaximumAllocationSize = (uint)clientAllocationLimit;
                    return Task.CompletedTask;
                })
            .WaitAsync(Timeout);

        return (cluster, node!);
    }

    static async Task<EpResource> AttachAsync(IntegrationCluster cluster)
        => (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/large")).WaitAsync(Timeout);

    static async Task<(IntegrationCluster Cluster, TensorLargeNode Node, EpResource Remote)> StartAsync(
        int clientAllocationLimit = ClientAllocationLimit)
    {
        var (cluster, node) = await StartClusterAsync(clientAllocationLimit);
        return (cluster, node, await AttachAsync(cluster));
    }

    static Task<T> Run<T>(Func<AsyncReply<T>> request)
        => Task.Run(async () => await request()).WaitAsync(Timeout);

    static async Task<Exception> ErrorOf<T>(Func<AsyncReply<T>> request)
    {
        try
        {
            await Run(request);
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new Xunit.Sdk.XunitException("The request did not fail.");
    }

    static async Task WaitUntilAsync(Func<bool> condition, string what = "the condition")
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    static ushort IndexOf(EpResource remote, string name)
        => remote.Instance.Definition.GetPropertyDefByName(name).Index;

    static object? Value(EpResource remote, string name)
    {
        Assert.True(remote.TryGetPropertyValue(IndexOf(remote, name), out var value));
        return value;
    }

    static bool InStep(EpResource remote, TensorLargeNode node, string name)
    {
        var index = IndexOf(remote, name);
        return remote.Instance.GetAge(index) == node.Instance!.GetAge(index);
    }

    // ---- heads ---------------------------------------------------------------------------

    [Fact]
    public async Task ATensorAboveThePeersLimit_AttachesAsAHeadAndTheRestIsThere()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        Assert.Null(Value(remote, "Weights"));

        var head = remote.GetTensorHead("Weights");
        Assert.NotNull(head);
        Assert.Equal(TruIdentifier.Float32, head!.ElementType);
        Assert.Equal(new[] { TensorLargeNode.Rows, TensorLargeNode.Columns }, head.Shape);
        Assert.Equal(TensorLargeNode.Rows * TensorLargeNode.Columns * 4, head.ByteLength);

        // The small tensor and the counter came with their values.
        Assert.IsType<Tensor<float>>(Value(remote, "Plain"));
        Assert.Null(remote.GetTensorHead("Plain"));

        node.Counter = 3;
        await WaitUntilAsync(() => Convert.ToInt32(Value(remote, "Counter")) == 3, "the counter");
    }

    [Fact]
    public async Task ARegionOfAnUnloadedTensor_IsReadWithoutTheRest()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        node.FillRows(5, 2, 4.5f);
        await WaitUntilAsync(() => InStep(remote, node, "Weights"), "the region notification");

        // Unloaded: the age advanced and the property still reads as null.
        Assert.Null(Value(remote, "Weights"));

        var rows = await Run(() => remote.GetRegion<float>("Weights", new[] { 4, 0 }, new[] { 4, TensorLargeNode.Columns }));

        Assert.Equal(new[] { 4, TensorLargeNode.Columns }, rows.Shape);
        Assert.Equal(0f, rows[0, 0]);
        Assert.Equal(4.5f, rows[1, 10]);
        Assert.Equal(4.5f, rows[2, 255]);
        Assert.Equal(0f, rows[3, 0]);

        var missing = await ErrorOf(() => remote.GetRegion("Weights", new[] { 63, 0 }, new[] { 2, 4 }));
        Assert.Contains("has no region of size [2,4] at offset [63,0]", missing.Message);

        var none = await ErrorOf(() => remote.GetRegion("Counter", new[] { 0 }, new[] { 1 }));
        Assert.Contains("holds no tensor to take a region of", none.Message);
    }

    [Fact]
    public async Task ARegionTooLargeForTheReply_IsRefusedAndASmallerOneIsNot()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        // 32 rows are 32 KiB, twice what the client accepts in one value.
        var refused = await ErrorOf(() => remote.GetRegion("Weights", new[] { 0, 0 }, new[] { 32, TensorLargeNode.Columns }));
        var exception = Assert.IsType<AsyncException>(refused);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, exception.Code);

        var rows = await Run(() => remote.GetRegion("Weights", new[] { 0, 0 }, new[] { 16, TensorLargeNode.Columns }));
        Assert.Equal(16 * TensorLargeNode.Columns, rows.Length);
    }

    [Fact]
    public async Task LoadTensor_FetchesTheChunksAndKeepsTheCopyLive()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        node.FillRows(0, 64, 1);
        node.FillRows(10, 3, 2);

        long last = 0, total = 0;
        var calls = 0;

        var loaded = await Run(() => remote.LoadTensor<float>("Weights", (done, all) =>
        {
            last = done;
            total = all;
            calls++;
        }));

        await WaitUntilAsync(() => InStep(remote, node, "Weights"), "the copy to be current");

        Assert.Equal(node.Snapshot(), loaded.ToArray());
        Assert.Same(loaded, Value(remote, "Weights"));
        Assert.Null(remote.GetTensorHead("Weights"));

        // 64 KiB in chunks of 16 KiB.
        Assert.Equal(4, calls);
        Assert.Equal(65536, total);
        Assert.Equal(total, last);

        // From here a region is applied to the copy like to any loaded tensor.
        Assert.True(MemoryMarshal.TryGetArray<float>(loaded.Data, out var buffer));

        node.FillRows(20, 1, 9);
        await WaitUntilAsync(() => InStep(remote, node, "Weights"), "a region after the load");

        var current = Assert.IsType<Tensor<float>>(Value(remote, "Weights"));
        Assert.Equal(node.Snapshot(), current.ToArray());
        Assert.True(MemoryMarshal.TryGetArray<float>(current.Data, out var after));
        Assert.Same(buffer.Array, after.Array);

        // A loaded property answers a region from the copy.
        var row = await Run(() => remote.GetRegion<float>("Weights", new[] { 20, 0 }, new[] { 1, 2 }));
        Assert.Equal(new float[] { 9, 9 }, row.ToArray());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task ALoadWhileTheNodeWrites_EndsWithTheNodesTensor(int seed)
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var random = new Random(seed);
        var stop = false;

        var writer = Task.Run(() =>
        {
            var value = 1f;

            while (!Volatile.Read(ref stop))
            {
                var row = random.Next(TensorLargeNode.Rows);
                var count = 1 + random.Next(Math.Min(4, TensorLargeNode.Rows - row));
                node.FillRows(row, count, value++);

                // Paced, so that the proxy is given regions and not the whole value of a
                // property that went stale under a flood.
                Thread.Sleep(random.Next(3));
            }
        });

        Tensor<float> loaded;

        try
        {
            await Task.Delay(5);
            loaded = await Run(() => remote.LoadTensor<float>("Weights"));
            await Task.Delay(10);
        }
        finally
        {
            Volatile.Write(ref stop, true);
            await writer.WaitAsync(Timeout);
        }

        await WaitUntilAsync(() => InStep(remote, node, "Weights"), "the copy to be current");

        var copy = Assert.IsType<Tensor<float>>(Value(remote, "Weights"));
        Assert.Equal(node.Snapshot(), copy.ToArray());
    }

    [Fact]
    public async Task ATensorWithinTheBound_IsLoadedBeforeTheAttachCompletes()
    {
        var (cluster, node) = await StartClusterAsync();
        await using var _ = cluster;

        node.FillRows(3, 1, 6);
        cluster.Connection.MaximumTensorSize = 1024 * 1024;

        var remote = await AttachAsync(cluster);

        var loaded = Assert.IsType<Tensor<float>>(Value(remote, "Weights"));
        Assert.Equal(node.Snapshot(), loaded.ToArray());
        Assert.Null(remote.GetTensorHead("Weights"));
    }

    [Fact]
    public async Task ANewTensorForALoadedProperty_IsLoadedAgain()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var first = await Run(() => remote.LoadTensor<float>("Weights"));

        var replacement = new Tensor<float>(TensorLargeNode.Rows, TensorLargeNode.Columns);
        replacement.Data.Span.Fill(3);
        node.Weights = replacement;

        await WaitUntilAsync(
            () => InStep(remote, node, "Weights")
                  && Value(remote, "Weights") is Tensor<float> held
                  && !ReferenceEquals(held, first)
                  && remote.GetTensorHead("Weights") == null,
            "the new tensor");

        Assert.Equal(node.Snapshot(), ((Tensor<float>)Value(remote, "Weights")!).ToArray());
    }

    [Fact]
    public async Task ARegionTooLargeToSend_IsFetchedIntoTheLoadedTensor()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var loaded = await Run(() => remote.LoadTensor<float>("Weights"));
        Assert.True(MemoryMarshal.TryGetArray<float>(loaded.Data, out var buffer));

        // 40 rows are 40 KiB: the notification carries a head, and the proxy reads the box.
        node.FillRows(8, 40, 7);

        await WaitUntilAsync(
            () => InStep(remote, node, "Weights")
                  && Value(remote, "Weights") is Tensor<float> held
                  && held[47, 255] == 7,
            "the box");

        var current = (Tensor<float>)Value(remote, "Weights")!;
        Assert.Equal(node.Snapshot(), current.ToArray());
        Assert.True(MemoryMarshal.TryGetArray<float>(current.Data, out var after));
        Assert.Same(buffer.Array, after.Array);
    }

    [Fact]
    public async Task UnloadTensor_ReturnsThePropertyToItsHead()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        await Run(() => remote.LoadTensor("Weights"));
        remote.UnloadTensor("Weights");

        Assert.Null(Value(remote, "Weights"));
        Assert.NotNull(remote.GetTensorHead("Weights"));

        node.FillRows(1, 1, 2);
        await WaitUntilAsync(() => InStep(remote, node, "Weights"), "a region while unloaded");
        Assert.Null(Value(remote, "Weights"));

        var again = await Run(() => remote.LoadTensor<float>("Weights"));
        Assert.Equal(node.Snapshot(), again.ToArray());
    }

    [Fact]
    public async Task TheNodesInlineLimit_MakesASmallTensorAHead()
    {
        var (cluster, node) = await StartClusterAsync(clientAllocationLimit: 0, serverCreated: server => server.InlineTensorLimit = 16);
        await using var _ = cluster;

        var remote = await AttachAsync(cluster);

        // 24 bytes, above the node's 16.
        Assert.Null(Value(remote, "Plain"));
        Assert.Equal(new[] { 2, 3 }, remote.GetTensorHead("Plain")!.Shape);

        var plain = await Run(() => remote.LoadTensor<float>("Plain"));
        Assert.Equal(new float[6], plain.ToArray());
    }

    // ---- region writes -------------------------------------------------------------------

    static Tensor<float> Row(float value)
    {
        var row = new Tensor<float>(1, TensorLargeNode.Columns);
        row.Data.Span.Fill(value);
        return row;
    }

    [Fact]
    public async Task ARegionWrite_ChangesTheNodeAndComesBackAsANotification()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var loaded = await Run(() => remote.LoadTensor<float>("Weights"));
        var index = IndexOf(remote, "Weights");

        var revision = await Run(() => remote.SetRegion("Weights", new[] { 7, 0 }, Row(5)));

        Assert.Equal(node.Instance!.GetAge(index), revision);
        Assert.Equal(5f, node.Weights[7, 100]);
        Assert.Equal(0f, node.Weights[8, 0]);
        Assert.Equal(1, node.RegionWrites);

        // The writer's copy changes by the notification, like every other subscriber's.
        await WaitUntilAsync(() => remote.Instance.GetAge(index) == revision, "the notification of the write");
        Assert.Equal(node.Snapshot(), ((Tensor<float>)Value(remote, "Weights")!).ToArray());
        Assert.Equal(revision, remote.GetAge("Weights"));
    }

    [Fact]
    public async Task AWriteOfAnEmptyRegion_IsAWrite_ItTakesARevisionAndComesBackAsANotification()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        await Run(() => remote.LoadTensor<float>("Weights"));
        var index = IndexOf(remote, "Weights");
        var before = node.Snapshot();
        var age = node.Instance!.GetAge(index);
        var empty = new Tensor<float>(0, TensorLargeNode.Columns);

        // No row from row 7 on, and at the end of the tensor: both fit (docs/tensor-region-writes.md).
        var revision = await Run(() => remote.SetRegion("Weights", new[] { 7, 0 }, empty));
        Assert.True(revision > age);
        Assert.Equal(node.Instance.GetAge(index), revision);
        Assert.Equal(1, node.RegionWrites);
        Assert.Equal(before, node.Snapshot());
        await WaitUntilAsync(() => remote.Instance.GetAge(index) == revision, "the notification of the empty write");
        Assert.Equal(before, ((Tensor<float>)Value(remote, "Weights")!).ToArray());

        var atTheEnd = await Run(() => remote.SetRegion("Weights", new[] { TensorLargeNode.Rows, 0 }, empty));
        Assert.True(atTheEnd > revision);
        await WaitUntilAsync(() => remote.Instance.GetAge(index) == atTheEnd, "the notification of the second empty write");

        // A conditional one is conditional, and one past the end does not fit.
        var conflict = Assert.IsType<AsyncException>(
            await ErrorOf(() => remote.SetRegion("Weights", new[] { 0, 0 }, empty, baseAge: revision)));
        Assert.Equal(ExceptionCode.RevisionConflict, conflict.Code);
        var outside = Assert.Throws<ArgumentException>(
            () => { remote.SetRegion("Weights", new[] { TensorLargeNode.Rows + 1, 0 }, empty); });
        Assert.Contains("has no region of size [0,256] at offset [65,0]", outside.Message);
        Assert.Equal(atTheEnd, node.Instance.GetAge(index));
        Assert.Equal(2, node.RegionWrites);
    }

    [Fact]
    public async Task AReadOfAnEmptyRegion_AnswersATensorOfNoElements_AndOnePastTheEndIsRefused()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        foreach (var (offset, size) in new[]
        {
            (new[] { 4, 0 }, new[] { 0, TensorLargeNode.Columns }),
            (new[] { 4, 8 }, new[] { 2, 0 }),
            (new[] { TensorLargeNode.Rows, TensorLargeNode.Columns }, new[] { 0, 0 }),
        })
        {
            var region = await Run(() => remote.GetRegion<float>("Weights", offset, size));
            Assert.Equal(size, region.Shape);
            Assert.Equal(0, region.Length);
        }

        var past = await ErrorOf(() => remote.GetRegion("Weights", new[] { TensorLargeNode.Rows + 1, 0 },
            new[] { 0, TensorLargeNode.Columns }));
        Assert.Contains("has no region of size [0,256] at offset [65,0].", past.Message);
    }

    [Fact]
    public async Task AConditionalWrite_LosesAgainstAnotherModificationAndSucceedsOnRetry()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = IndexOf(remote, "Weights");
        var seen = remote.GetAge("Weights");

        // Somebody else changes the property after the copy the writer looked at.
        node.FillRows(0, 1, 1);

        var conflict = Assert.IsType<AsyncException>(
            await ErrorOf(() => remote.SetRegion("Weights", new[] { 2, 0 }, Row(8), baseAge: seen)));

        Assert.Equal(ExceptionCode.RevisionConflict, conflict.Code);
        Assert.Contains($"is at revision {node.Instance!.GetAge(index)} and the write builds on revision {seen}", conflict.Message);
        Assert.Equal(0f, node.Weights[2, 0]);

        await WaitUntilAsync(() => InStep(remote, node, "Weights"), "the other modification");

        var revision = await Run(() => remote.SetRegion("Weights", new[] { 2, 0 }, Row(8), baseAge: remote.GetAge("Weights")));

        Assert.Equal(node.Instance.GetAge(index), revision);
        Assert.Equal(8f, node.Weights[2, 255]);
    }

    [Fact]
    public async Task ARegionWrite_IsRefusedWhereThePropertyOrTheResourceSaysSo()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var cell = new Tensor<float>(new float[] { 1 }, 1, 1);

        var notWritable = await ErrorOf(() => remote.SetRegion("Plain", new[] { 0, 0 }, cell));
        Assert.Contains("Property `Plain` does not accept region writes.", notWritable.Message);
        Assert.Equal(0f, node.Plain[0, 0]);

        node.Refusal = "Rows are frozen.";
        var refused = await ErrorOf(() => remote.SetRegion("Weights", new[] { 0, 0 }, Row(1)));
        Assert.Contains("Rows are frozen.", refused.Message);
        Assert.Equal(0f, node.Weights[0, 0]);
        node.Refusal = null;

        // Checked by the proxy before anything is sent, with the node's messages.
        var outside = Assert.Throws<ArgumentException>(
            () => { remote.SetRegion("Weights", new[] { 64, 0 }, Row(1)); });
        Assert.Contains("has no region of size [1,256] at offset [64,0]", outside.Message);

        var wrongType = Assert.Throws<ArgumentException>(
            () => { remote.SetRegion("Weights", new[] { 0, 0 }, new Tensor<double>(1, 1)); });
        Assert.Contains("cannot take a region of Tensor<Float64>", wrongType.Message);

        Assert.Equal(0, node.RegionWrites);
    }

    // ---- reattach ------------------------------------------------------------------------

    [Fact]
    public async Task AReattach_BringsTheRowsThatChangedAndNotTheTensor()
    {
        // No allocation limit on the client: the tensor is inline, and so are the boxes.
        var (cluster, node, remote) = await StartAsync(clientAllocationLimit: 0);
        await using var _ = cluster;

        cluster.Connection.AutoReconnect = true;
        cluster.Connection.ReconnectInterval = 1;

        var index = IndexOf(remote, "Weights");
        var before = Assert.IsType<Tensor<float>>(Value(remote, "Weights"));
        Assert.True(MemoryMarshal.TryGetArray<float>(before.Data, out var buffer));

        node.FillRows(1, 1, 1);
        await WaitUntilAsync(() => InStep(remote, node, "Weights"), "the first region");

        var infos = new List<PropertyModificationInfo>();
        remote.Instance.PropertyModified += info =>
        {
            if (info.Name == "Weights")
                lock (infos)
                    infos.Add(info);
        };

        Assert.Single(cluster.Server.Connections).Destroy();
        await WaitUntilAsync(() => !cluster.Connection.IsConnected, "the connection to drop");

        // Two rows change while the proxy is away.
        node.FillRows(30, 1, 2);
        node.FillRows(50, 2, 3);

        await WaitUntilAsync(() => cluster.Connection.IsConnected, "the connection to return");
        await WaitUntilAsync(() => InStep(remote, node, "Weights"), "the delta");

        var after = Assert.IsType<Tensor<float>>(Value(remote, "Weights"));
        Assert.Equal(node.Snapshot(), after.ToArray());

        // The boxes were written into the buffer the proxy held: the tensor did not travel.
        Assert.True(MemoryMarshal.TryGetArray<float>(after.Data, out var held));
        Assert.Same(buffer.Array, held.Array);

        PropertyModificationInfo delta;
        lock (infos)
            delta = Assert.Single(infos);

        Assert.NotNull(delta.Regions);
        Assert.Equal(2, delta.Regions.Count);
        Assert.Null(delta.Region);

        // And the copy is live again.
        node.FillRows(0, 1, 4);
        await WaitUntilAsync(() => InStep(remote, node, "Weights"), "a region after the reattach");
        Assert.Equal(node.Snapshot(), ((Tensor<float>)Value(remote, "Weights")!).ToArray());
        Assert.NotNull(node.Instance!.GetRegionLog(index));
    }

    // ---- a definition that changes (docs/typedef-sync.md, "Rebinding in place") -----------

    static void EditProperties(TypeDef definition, Action<List<PropertyDef>> edit)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var list = (List<PropertyDef>)typeof(TypeDef).GetField("_properties", hidden)!.GetValue(definition)!;
        edit(list);
        list.Sort((x, y) => x.Index.CompareTo(y.Index));
        typeof(TypeDef).GetField("_signature", hidden)!.SetValue(definition, 0UL);
    }

    // As a build that declares the two properties in the other order.
    static void SwapProperties(TypeDef definition, string a, string b)
        => EditProperties(definition, list =>
        {
            var first = list.Single(x => x.Name == a);
            var second = list.Single(x => x.Name == b);
            (first.Index, second.Index) = (second.Index, first.Index);
        });

    static void Rebind(EpResource remote, Action<TypeDef> change)
    {
        var previous = TypeDefLayout.Of(remote.Instance.Definition);
        change(remote.Instance.Definition);
        remote.RebindDefinition(previous);
    }

    [Fact]
    public async Task ARenumberedDefinition_KeepsAHeadWithItsProperty()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var head = remote.GetTensorHead("Weights");
        Assert.NotNull(head);

        Rebind(remote, definition => SwapProperties(definition, "Weights", "Counter"));

        Assert.Same(head, remote.GetTensorHead("Weights"));
        Assert.Null(remote.GetTensorHead("Counter"));
        Assert.Null(remote.GetTensorHead("Plain"));
    }

    [Fact]
    public async Task ARemovedProperty_LeavesItsHeadToNoOther()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        Assert.NotNull(remote.GetTensorHead("Weights"));

        // Another property takes the index of the removed one.
        Rebind(remote, definition => EditProperties(definition,
            list => list.Single(x => x.Name == "Weights").Name = "Biases"));

        Assert.Null(remote.GetTensorHead("Biases"));
        Assert.Null(remote.GetTensorHead("Plain"));
        Assert.Null(remote.GetTensorHead("Counter"));
        Assert.Equal(new[] { 2, 3 }, Assert.IsType<Tensor<float>>(Value(remote, "Plain")).Shape.ToArray());
    }

    [Fact]
    public async Task ALoadInFlightWhenTheDefinitionChanges_FailsAndWritesNothing()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var counter = Value(remote, "Counter");
        var chunks = 0;

        // The definition changes between the first chunk and the rest.
        var error = await ErrorOf(() => remote.LoadTensor("Weights", (done, total) =>
        {
            Assert.True(done < total);
            if (Interlocked.Increment(ref chunks) == 1)
                Rebind(remote, definition => SwapProperties(definition, "Weights", "Counter"));
        }));

        Assert.Contains("definition", error.Message);

        // A request answered after the chunks that were in flight: none of them was taken.
        await Run(() => cluster.Connection.Get("sys/large"));
        Assert.Equal(1, Volatile.Read(ref chunks));
        Assert.NotNull(remote.GetTensorHead("Weights"));
        Assert.Null(Value(remote, "Weights"));
        Assert.Equal(counter, Value(remote, "Counter"));
    }

    [Fact]
    public async Task ARenumberedDefinition_KeepsTheLoadedPropertyLoadedAfterAReconnect()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        cluster.Connection.AutoReconnect = true;
        cluster.Connection.ReconnectInterval = 1;

        node.FillRows(0, TensorLargeNode.Rows, 7);
        await Run(() => remote.LoadTensor("Weights"));
        var index = IndexOf(remote, "Weights");

        // The node comes back as a build that numbers its properties differently.
        Assert.Single(cluster.Server.Connections).Destroy();
        await WaitUntilAsync(() => !cluster.Connection.IsConnected, "the connection to drop");
        node.FillRows(3, 1, 9);
        SwapProperties(node.Instance!.Definition, "Weights", "Counter");
        await WaitUntilAsync(() => IndexOf(remote, "Weights") != index, "the new definition");

        // The whole reattach brought a head, which is loaded because LoadTensor was called for it.
        await WaitUntilAsync(() => remote.GetTensorHead("Weights") == null
            && Value(remote, "Weights") is Tensor<float> held
            && held.ToArray().SequenceEqual(node.Snapshot()), "the tensor to load again");
    }
}
