namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Permissions;

[Resource]
public partial class RaggedNode : IRegionWriteHandler
{
    // Rows of 0 to 3 tokens of 2 values; 16 KiB of values, above the client's allocation limit.
    [Export, RegionWritable, TensorShape(-1, TensorShapeAttribute.Ragged, 2)]
    RaggedTensor<int> tokens = Make(new[] { 512, 1024, 0, 512 });

    // Small: sent inline.
    [Export, RegionWritable]
    RaggedTensor<float> small = RaggedTensor<float>.FromRows(new[] { 1f, 2f, 3f }, new[] { 4f });

    public int RegionWrites;

    // Called where the node checks a read of a property, before it answers (GetPropertyRegion among them).
    public Action? OnRead;

    public void RegionWriting(PropertyDef property, TensorRegion region, EpConnection sender) => RegionWrites++;

    // The rows of `tokens`: row r has lengths[r] entries of 2 values, entry e of row r holds (r, e).
    public static RaggedTensor<int> Make(int[] lengths)
    {
        var offsets = new uint[lengths.Length + 1];
        for (var i = 0; i < lengths.Length; i++)
            offsets[i + 1] = offsets[i] + (uint)lengths[i];

        var values = new Tensor<int>((int)offsets[^1], 2);
        for (var r = 0; r < lengths.Length; r++)
            for (var e = 0; e < lengths[r]; e++)
            {
                values[(int)offsets[r] + e, 0] = r;
                values[(int)offsets[r] + e, 1] = e;
            }

        return new RaggedTensor<int>(new[] { lengths.Length, RaggedTensor.RaggedSize, 2 }, new[] { offsets }, values);
    }

    [Export]
    public int CountEntries(RaggedTensor<float> batch) => batch.Values.Shape[0];

    [Export]
    public RaggedTensor<float> Grow(int rows) => RaggedTensor<float>.FromRows(
        Enumerable.Range(0, rows).Select(r => Enumerable.Repeat((float)r, r + 1).ToArray()).ToArray());

    [Export]
    public int Lengths([TensorShape(-1, TensorShapeAttribute.Ragged)] RaggedTensor<int> ids) => ids.Offsets[0][^1] == 0 ? 0 : ids.RowCount;

    [Export]
    public async AsyncReply<int> Leased(RaggedLease<float> batch)
    {
        var loaded = await batch.Load();
        return loaded.Values.Shape[0];
    }

    // The handle as the result: a return to owner when it holds a lease, the ragged value it wraps otherwise.
    [Export]
    public RaggedLease<float> PassOn(RaggedLease<float> batch) => batch;

    // A handle released here after its load is sent as its loaded copy.
    [Export]
    public async AsyncReply<RaggedLease<float>> LoadReleaseAndPassOn(RaggedLease<float> batch)
    {
        await batch.Load();
        batch.Release();
        return batch;
    }
}

// docs/tensor-ragged.md over a live connection: properties, heads, rows, calls and leases.
[Collection("Integration")]
public class RaggedIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    sealed class AllowPropertySetPermissions : IPermissionsManager
    {
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(IResource resource, Session session, ActionType action, MemberDef member, object inquirer = null!)
        {
            if (action == ActionType.GetProperty)
                (resource as RaggedNode)?.OnRead?.Invoke();

            return action == ActionType.SetProperty ? Ruling.Allowed : Ruling.DontCare;
        }

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }

    static async Task<(IntegrationCluster Cluster, RaggedNode Node, EpResource Remote)> StartAsync(uint clientAllocation = 4096,
        uint clientPacket = 0)
    {
        RaggedNode? node = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse =>
                {
                    var permissions = new AllowPropertySetPermissions();
                    warehouse.RegisterManager(permissions);
                    node = await warehouse.Put("sys/ragged", new RaggedNode());
                    node.Instance!.Managers.Add(permissions);
                },
                populateClient: warehouse =>
                {
                    warehouse.Configuration.Parser.MaximumAllocationSize = clientAllocation;
                    if (clientPacket > 0)
                        warehouse.Configuration.Parser.MaximumPacketSize = clientPacket;
                    return Task.CompletedTask;
                })
            .WaitAsync(Timeout);

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/ragged")).WaitAsync(Timeout);
        return (cluster, node!, remote);
    }

    static Task<T> Run<T>(Func<AsyncReply<T>> request) => Task.Run(async () => await request()).WaitAsync(Timeout);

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

    static object? Value(EpResource remote, string name)
    {
        Assert.True(remote.TryGetPropertyValue(remote.Instance.Definition.GetPropertyDefByName(name).Index, out var value));
        return value;
    }

    static string Describe(RaggedTensor ragged)
        => $"{ragged} {string.Join("|", ragged.Offsets.Select(list => string.Join(",", list)))} " +
           string.Join(",", ((Tensor<int>)ragged.Values).ToArray());

    [Fact]
    public async Task ASmallRaggedProperty_IsInlineAndALargeOneAHeadWithItsOffsets()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var small = Assert.IsType<RaggedTensor<float>>(Value(remote, "Small"));
        Assert.Equal("Ragged<Float32>[2,~]", small.ToString());
        Assert.Equal(new[] { 1f, 2f, 3f, 4f }, small.Values.ToArray());

        Assert.Null(Value(remote, "Tokens"));
        var head = remote.GetTensorHead("Tokens");
        Assert.NotNull(head!.Ragged);
        Assert.Equal("Ragged<Int32>[4,~,2] with values Tensor<Int32>[2048,2]", head.DescribeWithValues());
        Assert.Equal(new uint[] { 0, 512, 1536, 1536, 2048 }, head.Ragged!.Offsets[0]);

        var loaded = await Run(() => remote.LoadRagged<int>("Tokens"));
        Assert.Equal(Describe(node.Tokens), Describe(loaded));
        Assert.Same(loaded, Value(remote, "Tokens"));
    }

    [Fact]
    public async Task AWholeRaggedValue_ReachesTheProxy()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        node.Small = RaggedTensor<float>.FromRows(new[] { 9f }, new float[0], new[] { 7f, 8f });

        await TensorCallIntegrationTests.WaitUntil(
            () => Value(remote, "Small") is RaggedTensor<float> { RowCount: 3 }, "the new value");

        var held = (RaggedTensor<float>)Value(remote, "Small")!;
        Assert.Equal(new uint[] { 0, 1, 1, 3 }, held.Offsets[0]);
        Assert.Equal(new[] { 9f, 7f, 8f }, held.Values.ToArray());
    }

    [Fact]
    public async Task GetRows_ReadsARunOfTheValuesOfAnUnloadedProperty()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var rows = await Run(() => remote.GetRows<int>("Tokens", 2, 2));
        Assert.Equal(Describe(node.Tokens.Rows(2, 2)), Describe(rows));
        Assert.Equal(new uint[] { 0, 0, 512 }, rows.Offsets[0]);

        // No rows and rows without elements need no read.
        var none = await Run(() => remote.GetRows<int>("Tokens", 2, 1));
        Assert.Equal("Ragged<Int32>[1,~,2]", none.ToString());

        var outside = await ErrorOf(() => remote.GetRows("Tokens", 1, 4));
        Assert.Equal("Property `Tokens` has 4 rows; GetRows cannot read 4 rows from row 1.", outside.Message);
    }

    [Fact]
    public async Task GetRows_ReadsAgainWhenTheOffsetsChangeAndALoadedCopyAnswersItself()
    {
        var (cluster, node, remote) = await StartAsync(clientAllocation: 0);
        await using var _ = cluster;

        // Loaded inline: the copy answers.
        var rows = await Run(() => remote.GetRows<int>("Tokens", 3, 1));
        Assert.Equal(Describe(node.Tokens.Rows(3, 1)), Describe(rows));

        node.Tokens = RaggedNode.Make(new[] { 1, 2 });
        await TensorCallIntegrationTests.WaitUntil(
            () => Value(remote, "Tokens") is RaggedTensor<int> { RowCount: 2 }, "the new offsets");

        var after = await Run(() => remote.GetRows<int>("Tokens", 1, 1));
        Assert.Equal(new uint[] { 0, 2 }, after.Offsets[0]);
        Assert.Equal(new[] { 1, 0, 1, 1 }, after.Values.ToArray());
    }

    [Fact]
    public async Task SetRows_WritesRowsOfTheSameLengthsAndRefusesOthers()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var given = RaggedNode.Make(new[] { 1024, 0 });
        for (var i = 0; i < given.Values.Length; i++)
            given.Values.Span[i] = -i;

        var revision = await Run(() => remote.SetRows("Tokens", 1, given));
        Assert.Equal(node.Instance!.GetAge(remote.Instance.Definition.GetPropertyDefByName("Tokens").Index), revision);
        Assert.Equal(Describe(given), Describe(node.Tokens.Rows(1, 2)));
        Assert.Equal(1, node.RegionWrites);

        // As lists, by rule 2r: row 3 holds 512 entries, not 2.
        var wrong = Assert.Throws<ArgumentException>(() => remote.SetRows("Tokens", 3,
            new List<object> { new List<object> { new List<object> { 1, 2 }, new List<object> { 3, 4 } } }));
        Assert.Equal("Item [0] has 2 entries where the offsets of `Tokens` give 512; SetRows keeps the row lengths.", wrong.Message);

        // A region of another element type is refused with the ragged description.
        var element = Assert.Throws<ArgumentException>(() => remote.SetRegion("Small", new[] { 0 }, new Tensor<int>(1)));
        Assert.Equal(
            "Property `Small` is Ragged<Float32>[2,~] with values Tensor<Float32>[4] and cannot take a region of Tensor<Int32>.",
            element.Message);
    }

    [Fact]
    public async Task RaggedArgumentsAndResults_TravelInlineAndLeased()
    {
        var (cluster, node, remote) = await StartAsync(clientAllocation: 0);
        await using var _ = cluster;

        var connection = cluster.Connection;
        ushort Function(string name) => remote.Instance.Definition.GetFunctionDefByName(name).Index;

        var batch = RaggedTensor<float>.FromRows(new[] { 1f, 2f }, new[] { 3f }, new float[0]);
        Assert.Equal(3, Convert.ToInt32(await TensorCallIntegrationTests.Await(remote._Invoke(Function("CountEntries"), new object[] { batch }))));

        // Leased: the inline limit makes every value with elements a lease, the offsets stay inline.
        connection.InlineTensorLimit = 1;
        Assert.Equal(3, Convert.ToInt32(await TensorCallIntegrationTests.Await(remote._Invoke(Function("CountEntries"), new object[] { batch }))));
        Assert.Equal(3, Convert.ToInt32(await TensorCallIntegrationTests.Await(remote._Invoke(Function("Leased"), new object[] { batch }))));

        // A list for a ragged parameter becomes its ragged value (rule 2r).
        var lists = new List<object> { new List<object> { 1, 2, 3 }, new List<object>() };
        Assert.Equal(2, Convert.ToInt32(await TensorCallIntegrationTests.Await(remote._Invoke(Function("Lengths"), new object[] { lists }))));

        // A result of the node, leased by its own inline limit.
        cluster.Server.Connections.First().InlineTensorLimit = 1;
        var grown = Assert.IsAssignableFrom<RaggedTensor>(await TensorCallIntegrationTests.Await(remote._Invoke(Function("Grow"), new object[] { 3 })));
        Assert.Equal(new uint[] { 0, 1, 3, 6 }, grown.Offsets[0]);
    }

    [Fact]
    public async Task GetRows_ReadsAgainWhenTheDefinitionChangesWhileTheRowsAreRead()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        // The definition changes (here to itself) after the run was computed and before the
        // node answers: the read is of the old layout and is made again.
        var layout = TypeDefLayout.Of(remote.Instance.Definition);
        var reads = 0;
        node.OnRead = () =>
        {
            if (Interlocked.Increment(ref reads) == 1)
                remote.RebindDefinition(layout);
        };

        var rows = await Run(() => remote.GetRows<int>("Tokens", 2, 2));
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.Equal(Describe(node.Tokens.Rows(2, 2)), Describe(rows));
    }

    [Fact]
    public async Task ARaggedHandle_PassedOnAsItsLoadedCopy_IsTheRaggedValue()
    {
        var (cluster, _, remote) = await StartAsync(clientAllocation: 0);
        await using var __ = cluster;

        var connection = cluster.Connection;
        ushort Function(string name) => remote.Instance.Definition.GetFunctionDefByName(name).Index;
        var batch = RaggedTensor<float>.FromRows(new[] { 1f, 2f }, new[] { 3f }, new float[0]);

        // Inline: the parameter's handle holds no lease, and passing it on sends the ragged value it wraps.
        var inline = Assert.IsType<RaggedTensor<float>>(
            await TensorCallIntegrationTests.Await(remote._Invoke(Function("PassOn"), new object[] { batch })));
        Assert.Equal(new uint[] { 0, 2, 3, 3 }, inline.Offsets[0]);
        Assert.Equal(new[] { 1f, 2f, 3f }, inline.Values.ToArray());

        // Leased, loaded and released by the node: its loaded copy is sent, with its offsets.
        connection.InlineTensorLimit = 1;
        var copy = Assert.IsType<RaggedTensor<float>>(
            await TensorCallIntegrationTests.Await(remote._Invoke(Function("LoadReleaseAndPassOn"), new object[] { batch })));
        Assert.NotSame(batch, copy);
        Assert.Equal(new uint[] { 0, 2, 3, 3 }, copy.Offsets[0]);
        Assert.Equal(new[] { 1f, 2f, 3f }, copy.Values.ToArray());

        // Leased and returned to its owner: the caller's own value.
        Assert.Same(batch, await TensorCallIntegrationTests.Await(remote._Invoke(Function("PassOn"), new object[] { batch })));
    }

    [Fact]
    public async Task ARaggedHandleReturnedToItsOwner_CountsItsOffsetsInRule6()
    {
        // The client takes packets of 16 KiB; the node any.
        var (cluster, _, remote) = await StartAsync(clientAllocation: 0, clientPacket: 16384);
        await using var __ = cluster;

        cluster.Connection.InlineTensorLimit = 1;
        ushort Function(string name) => remote.Instance.Definition.GetFunctionDefByName(name).Index;

        // 2500 rows of one entry: 10004 bytes of offsets, above half the client's packet limit.
        var batch = RaggedTensor<float>.FromRows(Enumerable.Range(0, 2500).Select(r => new[] { (float)r }).ToArray());
        Assert.Equal(10004, batch.OffsetBytes);

        // The node reads the lease as its argument, and the offsets travel to it inline.
        Assert.Equal(2500, Convert.ToInt32(await TensorCallIntegrationTests.Await(
            remote._Invoke(Function("CountEntries"), new object[] { batch }))));

        // Returned to its owner, the LeaseRef carries the offsets back: rule 6 refuses the reply.
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => TensorCallIntegrationTests.Await(
            remote._Invoke(Function("PassOn"), new object[] { batch })));
        Assert.Contains("whatever is leased", refused.Message);
    }
}
