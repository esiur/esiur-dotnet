using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Tests.Unit.Integration;

namespace Esiur.Tests.Unit;

/// <summary>
/// What a peer sends, or a function returns, never uses up the stack: not with many items, not
/// with items inside items, and not with replies that complete one another. What could end the
/// process is run in one of its own (<see cref="StackProbe"/>).
/// </summary>
[Collection("Integration")]
public class StackSafetyTests
{
    public static TheoryData<string, int> LargeValues()
    {
        var cases = new TheoryData<string, int>();
        foreach (var shape in LargeValueScenarios.Shapes)
            foreach (var count in new[] { 1_500, 10_000, 100_000 })
                cases.Add(shape, count);
        return cases;
    }

    public static TheoryData<string> NestedShapes() => new(NestedValueScenarios.Shapes);

    // ---------------------------------------------------------------- many items

    /// <summary>An argument, a result, a property, an event, the items of a stream and an attach.</summary>
    [Theory]
    [MemberData(nameof(LargeValues))]
    public Task Large_collections_travel_everywhere_a_value_does(string shape, int count)
        => StackProbe.Run("values", shape, count.ToString());

    /// <summary>
    /// The default limit is 65,536 items. The client here may send more, and the node refuses it:
    /// once, by name, and on a connection that goes on.
    /// </summary>
    [Theory]
    [InlineData("strings")]
    [InlineData("records")]
    [InlineData("string-map")]
    [InlineData("dynamic")]
    public async Task A_list_over_the_limit_is_refused_and_the_connection_stays(string shape)
    {
        await using var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            // Told to the client as it connects, and lowered behind its back.
            warehouse.Configuration.Parser.MaximumCollectionItems = 1_000_000;
            await LargeValueScenarios.Serve(warehouse, Array.Empty<LargeLeaf>());
        });
        var remote = (EpResource)(await LargeValueScenarios.Await(cluster.Connection.Get("sys/large")))!;
        cluster.ServerWarehouse.Configuration.Parser.MaximumCollectionItems = new ParserConfiguration().MaximumCollectionItems;
        Assert.Equal(65_536, cluster.ServerWarehouse.Configuration.Parser.MaximumCollectionItems);

        var describe = remote.Instance.Definition.GetFunctionDefByName("Describe").Index;
        AsyncReply Describe(int count) => remote._Invoke(describe,
            new[] { LargeValueScenarios.Make(shape, count, Array.Empty<IResource>()) });

        var reply = Describe(65_537);
        var failures = 0;
        reply.Error(_ => Interlocked.Increment(ref failures));
        var error = await Assert.ThrowsAnyAsync<AsyncException>(() => LargeValueScenarios.Await(reply));
        Assert.Contains("65536-item limit", error.Message);

        Assert.Equal(LargeValueScenarios.Show(LargeValueScenarios.Make(shape, 65_536, Array.Empty<IResource>())),
            await LargeValueScenarios.Await(Describe(65_536)));
        Assert.Equal(1, failures);
    }

    // ---------------------------------------------------------------- items inside items

    [Theory]
    [MemberData(nameof(NestedShapes))]
    public Task A_deeply_nested_value_is_refused_by_every_parser(string shape)
        => StackProbe.Run("nested", shape, "20000");

    /// <summary>A node that takes no anonymous session, before anyone signed in.</summary>
    [Theory]
    [InlineData("initialize-anonymous", 20_000)]
    [InlineData("initialize", 20_000)]
    [InlineData("authentication-data", 20_000)]
    [InlineData("handshake", 20_000)]
    [InlineData("final-handshake", 20_000)]
    [InlineData("key-rotation", 20_000)]
    [InlineData("error", 20_000)]
    [InlineData("flat", 60_000)]
    [InlineData("flat", 100_000)]
    public Task A_value_sent_before_authentication_does_not_end_the_node(string form, int size)
        => StackProbe.Run("handshake", form, size.ToString());

    [Theory]
    [MemberData(nameof(NestedShapes))]
    public Task A_deeply_nested_argument_or_property_fails_the_request_only(string shape)
        => StackProbe.Run("request", shape, "20000");

    [Theory]
    [InlineData("list")]
    [InlineData("typed-list")]
    [InlineData("tuple")]
    [InlineData("map")]
    [InlineData("dynamic-map")]
    public void The_depth_of_a_value_is_limited_to_the_level(string shape)
    {
        var warehouse = new Warehouse();
        Assert.Equal(ParserConfiguration.DefaultMaximumValueDepth, warehouse.Configuration.Parser.MaximumValueDepth);

        var deepest = NestedValueScenarios.Nest(shape, ParserConfiguration.DefaultMaximumValueDepth);
        Assert.Equal((uint)deepest.Length, Codec.ParseSync(deepest, 0, warehouse).Item1);
        Assert.NotNull(Codec.ParseAsync(deepest, 0, null, null).Wait(10_000).Value);

        var deeper = NestedValueScenarios.Nest(shape, ParserConfiguration.DefaultMaximumValueDepth + 1);
        var error = Assert.Throws<ParserLimitException>(() => Codec.ParseSync(deeper, 0, warehouse));
        Assert.Contains("nested 129 levels deep", error.Message);

        warehouse.Configuration.Parser.MaximumValueDepth = 3;
        Codec.ParseSync(NestedValueScenarios.Nest(shape, 3), 0, warehouse);
        Assert.Throws<ParserLimitException>(() => Codec.ParseSync(NestedValueScenarios.Nest(shape, 4), 0, warehouse));
    }

    [Fact]
    public void Without_a_depth_limit_the_stack_is_the_limit()
    {
        var warehouse = new Warehouse();
        warehouse.Configuration.Parser.MaximumValueDepth = 0;

        Codec.ParseSync(NestedValueScenarios.Nest("list", 400), 0, warehouse);
        var error = Assert.Throws<ParserLimitException>(
            () => Codec.ParseSync(NestedValueScenarios.Nest("list", 200_000), 0, warehouse));
        Assert.Contains("the stack of the thread", error.Message);
    }

    /// <summary>A result deeper than the client takes: the call fails, and the next one does not.</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("typed-list")]
    public async Task A_deeply_nested_result_fails_the_call_only(string shape)
    {
        await using var cluster = await IntegrationCluster.StartAsync(
            warehouse => LargeValueScenarios.Serve(warehouse, Array.Empty<LargeLeaf>()));
        var remote = (EpResource)(await LargeValueScenarios.Await(cluster.Connection.Get("sys/large")))!;
        var raw = remote.Instance.Definition.GetFunctionDefByName("Raw").Index;

        var error = await Assert.ThrowsAnyAsync<AsyncException>(() => LargeValueScenarios.Await(
            remote._Invoke(raw, new object[] { NestedValueScenarios.Nest(shape, 200) })));
        Assert.Contains("nested 129 levels deep", error.Message);

        Assert.NotNull(await LargeValueScenarios.Await(
            remote._Invoke(raw, new object[] { NestedValueScenarios.Nest(shape, 100) })));
    }

    /// <summary>Records inside records, whose definition the node has to fetch from the client.</summary>
    [Fact]
    public async Task Nested_records_are_limited_as_lists_are()
    {
        await using var cluster = await IntegrationCluster.StartAsync(
            warehouse => LargeValueScenarios.Serve(warehouse, Array.Empty<LargeLeaf>()));
        var remote = (EpResource)(await LargeValueScenarios.Await(cluster.Connection.Get("sys/large")))!;
        var describe = remote.Instance.Definition.GetFunctionDefByName("Describe").Index;
        Task<object?> Describe(int depth) => LargeValueScenarios.Await(
            remote._Invoke(describe, new[] { LargeValueScenarios.Nested("records", depth) }));

        // The null at the end is a level too.
        Assert.NotNull(await Describe(127));
        var error = await Assert.ThrowsAnyAsync<AsyncException>(() => Describe(128));
        Assert.Contains("nested 129 levels deep", error.Message);
    }

    [Theory]
    [InlineData("list", 0)]
    [InlineData("list", 100_000)]
    [InlineData("records", 0)]
    [InlineData("records", 100_000)]
    public Task A_value_too_deep_to_be_sent_fails_the_call(string form, int depth)
        => StackProbe.Run("compose", form, depth.ToString());

    // ---------------------------------------------------------------- elements that come late or fail

    /// <summary>
    /// A type the peer does not know fails the call. The reply of the descriptor had nobody to
    /// tell, and the caller waited for ever.
    /// </summary>
    [Theory]
    // A value of the type, a list of them, and a list whose second item is one.
    [InlineData("88 03 41 FA 00")]
    [InlineData("88 04 48 41 FA C1")]
    [InlineData("88 08 48 01 08 01 88 02 41 FA")]
    public async Task A_result_of_an_unknown_type_fails_the_call(string hex)
    {
        await using var cluster = await IntegrationCluster.StartAsync(
            warehouse => LargeValueScenarios.Serve(warehouse, Array.Empty<LargeLeaf>()));
        var remote = (EpResource)(await LargeValueScenarios.Await(cluster.Connection.Get("sys/large")))!;
        var definition = remote.Instance.Definition;

        var failures = 0;
        var reply = remote._Invoke(definition.GetFunctionDefByName("Raw").Index,
            new object[] { Convert.FromHexString(hex.Replace(" ", "")) });
        reply.Error(_ => Interlocked.Increment(ref failures));

        await Assert.ThrowsAnyAsync<AsyncException>(() => LargeValueScenarios.Await(reply));
        Assert.Equal("3", await LargeValueScenarios.Await(remote._Invoke(
            definition.GetFunctionDefByName("Describe").Index, new object[] { "3" })));
        Assert.Equal(1, failures);
    }

    [Fact]
    public void A_bag_keeps_the_order_of_items_that_come_late()
    {
        var late = Enumerable.Range(0, 5).Select(_ => new AsyncReply()).ToArray();
        var bag = new AsyncBag<object> { ArrayType = typeof(string) };
        for (var i = 0; i < late.Length; i++)
        {
            bag.Add("now" + i);
            bag.Add(late[i]);
        }

        bag.Seal();
        Assert.False(bag.Ready);
        foreach (var i in new[] { 3, 0, 4, 2, 1 })
            late[i].Trigger("late" + i);

        Assert.Equal(new[] { "now0", "late0", "now1", "late1", "now2", "late2", "now3", "late3", "now4", "late4" },
            Assert.IsType<string[]>(bag.Result));
    }

    [Fact]
    public void A_bag_fails_once_when_items_do()
    {
        var late = Enumerable.Range(0, 4).Select(_ => new AsyncReply()).ToArray();
        var bag = new AsyncBag<object> { ArrayType = typeof(string) };
        var failures = new List<string>();
        bag.Error(error => failures.Add(error.Message));
        foreach (var reply in late)
            bag.Add(reply);
        bag.Seal();

        late[0].Trigger("fits");
        // An item of another type is the failure of the bag, not of the one who delivers it.
        late[1].Trigger(5);
        late[2].TriggerError(new Exception("second"));
        late[3].Trigger("too late");

        Assert.Single(failures);
        Assert.NotEqual("second", failures[0]);
    }

    // ---------------------------------------------------------------- chains

    [Theory]
    [InlineData("replies")]
    [InlineData("errors")]
    [InlineData("awaits")]
    public Task Replies_that_complete_one_another_do_not_use_up_the_stack(string form)
        => StackProbe.Run("replies", form, "50000");

    /// <summary>Within the 4,096 attached resources a connection may have.</summary>
    [Fact]
    public Task A_chain_of_resources_is_attached() => StackProbe.Run("chain", "3000");

    [Theory]
    [InlineData("tcp")]
    [InlineData("tls")]
    public Task A_socket_that_always_has_bytes_waiting_is_read_in_a_loop(string transport)
        => StackProbe.Run("flood", transport, "20000");
}
