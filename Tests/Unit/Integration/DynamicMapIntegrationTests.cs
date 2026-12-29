using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit.Integration;

[Resource]
public partial class DynamicMapLeaf
{
    [Export] public int Id { get; set; }
}

[Resource]
public partial class DynamicMapNode
{
    public DynamicMapLeaf? Leaf;
    public object? Received;

    [Export] public object Echo(object value) => Received = value;

    /// <summary>The leaf as a value, as a key, and in a map and a list inside the map.</summary>
    [Export]
    public object Leaves() => new Map<object, object>
    {
        ["leaf"] = Leaf!,
        [Leaf!] = "key",
        ["map"] = new Map<object, object> { ["leaf"] = Leaf! },
        ["list"] = new object[] { 1, Leaf! },
    };
}

/// <summary>A dynamic map (TDU 0x46) as an argument and as a result: read by the asynchronous parser.</summary>
[Collection("Integration")]
public class DynamicMapIntegrationTests
{
    static async Task<object> Await(AsyncReply reply)
        => await Task.Run(async () => await reply).WaitAsync(TimeSpan.FromSeconds(10));

    static async Task<(IntegrationCluster Cluster, DynamicMapNode Node, EpResource Remote)> StartAsync()
    {
        var node = new DynamicMapNode();
        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            node.Leaf = await warehouse.Put("sys/leaf", new DynamicMapLeaf { Id = 7 });
            await warehouse.Put("sys/maps", node);
        });
        return (cluster, node, (EpResource)await Await(cluster.Connection.Get("sys/maps")));
    }

    static AsyncReply Call(EpResource remote, string name, params object[] arguments)
        => remote._Invoke(remote.Instance.Definition.GetFunctionDefByName(name).Index, arguments);

    [Fact]
    public async Task AMap_TravelsAsAnArgumentAndAResult()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var result = await Await(Call(remote, "Echo", new Map<object, object>
        {
            ["a"] = 1,
            ["none"] = null!,
            ["inner"] = new Map<object, object> { ["b"] = "c" },
        }));

        foreach (var value in new[] { node.Received, result })
        {
            var map = Assert.IsType<Map<object, object>>(value);
            Assert.Equal(new object[] { "a", "none", "inner" }, map.Keys);
            Assert.Equal(1, Convert.ToInt32(map["a"]));
            Assert.Null(map["none"]);
            Assert.Equal("c", Assert.IsType<Map<object, object>>(map["inner"])["b"]);
        }
    }

    [Fact]
    public async Task AResourceInAMap_IsResolved()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var map = Assert.IsType<Map<object, object>>(await Await(Call(remote, "Leaves")));
        var leaf = Assert.IsAssignableFrom<EpResource>(map["leaf"]);

        Assert.Equal("sys/leaf", leaf.ResourceLink);
        Assert.Equal("key", map[leaf]);
        Assert.Same(leaf, Assert.IsType<Map<object, object>>(map["map"])["leaf"]);
        Assert.Same(leaf, ((System.Collections.IEnumerable)map["list"]).Cast<object>().Last());

        // The other way it is the node's own.
        await Await(Call(remote, "Echo", new Map<object, object> { ["leaf"] = leaf }));
        Assert.Same(node.Leaf, Assert.IsType<Map<object, object>>(node.Received)["leaf"]);
    }

    [Theory]
    [InlineData("4e03000901")]
    [InlineData("4e03490161")]
    public async Task AMalformedMap_FailsTheCallOnly(string hex)
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var error = await Assert.ThrowsAsync<AsyncException>(
            () => Await(Call(remote, "Echo", new WireField(null!, Convert.FromHexString(hex)))));

        Assert.Equal(ExceptionCode.ParseError, error.Code);
        Assert.Null(node.Received);
        Assert.Equal("still here", await Await(Call(remote, "Echo", "still here")));
    }

    [Fact]
    public async Task AMapOverTheItemLimitOfTheNode_FailsTheCallOnly()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        // Lowered after the client was told.
        cluster.ServerWarehouse.Configuration.Parser.MaximumCollectionItems = 7;

        AsyncReply Echo(int count)
        {
            var map = new Map<object, object>();
            for (var i = 0; i < count; i++)
                map.Add(i, "v");
            return Call(remote, "Echo", map);
        }

        await Await(Echo(3));
        node.Received = null;

        var error = await Assert.ThrowsAsync<AsyncException>(() => Await(Echo(4)));
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Null(node.Received);
        await Await(Echo(3));
    }
}
