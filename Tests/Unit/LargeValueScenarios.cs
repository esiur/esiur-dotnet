using System.Collections;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Permissions;
using Esiur.Tests.Unit.Integration;
using Record = Esiur.Data.Record;

namespace Esiur.Tests.Unit;

[Export]
public enum LargeShade { Light = 10, Dark = 20 }

[Export]
public class LargeItem : IRecord
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public LargeShade Shade { get; set; }
}

/// <summary>A record that can be inside another of its kind, and inside itself.</summary>
[Export]
public class LargeNode : IRecord
{
    public int Id { get; set; }
    public LargeNode? Next { get; set; }
}

[Resource]
public partial class LargeLeaf
{
    [Export] public int Id { get; set; }
}

[Resource]
public partial class LargeLink
{
    [Export] public int Id { get; set; }
    [Export] public LargeLink? Next { get; set; }
}

/// <summary>Takes and gives lists in every place a value travels.</summary>
[Resource]
public partial class LargeValues
{
    /// <summary>The resources of a list of them, over and over.</summary>
    public LargeLeaf[] Leaves = Array.Empty<LargeLeaf>();

    [Export] object? value;
    [Export] public event ResourceEventHandler<object>? Made;

    /// <summary>Arguments whose type is declared.</summary>
    [Export] public string DescribeStrings(string[] values) => LargeValueScenarios.Show(values);
    [Export] public string DescribeMap(Map<string, string> values) => LargeValueScenarios.Show(values);
    [Export] public string[] Strings(int count) => (string[])LargeValueScenarios.Make("strings", count, Leaves);

    [Export] public string Describe(object value) => LargeValueScenarios.Show(value);
    [Export] public object Make(string shape, int count) => LargeValueScenarios.Make(shape, count, Leaves);
    [Export] public void Raise(string shape, int count) => Made?.Invoke(LargeValueScenarios.Make(shape, count, Leaves));

    /// <summary>The bytes as the value they are, whatever a composer thinks of them.</summary>
    [Export] public object Raw(byte[] value) => new WireField(null!, value);

    [Export] public object Nested(string form, int depth) => LargeValueScenarios.Nested(form, depth);

    [Export]
    public async IAsyncEnumerable<object> Stream(string shape, int count)
    {
        for (var i = 0; i < 2; i++)
        {
            await Task.Yield();
            yield return LargeValueScenarios.Make(shape, count, Leaves);
        }
    }
}

/// <summary>
/// Lists of a given length through every place a value travels, between a node and a client. Run by
/// <see cref="StackProbe"/>, each in a process of its own.
/// </summary>
internal static class LargeValueScenarios
{
    public static readonly string[] Shapes =
    {
        "strings", "dynamic", "records", "enums", "lists-of-strings", "long-inner-lists", "resources",
        "resource-list", "string-map", "record-map",
    };

    public static object Make(string shape, int count, IReadOnlyList<IResource> leaves) => shape switch
    {
        "strings" => Enumerable.Range(0, count).Select(i => "s" + i).ToArray(),
        "dynamic" => Enumerable.Range(0, count).Select(i => i % 3 == 0 ? (object)("d" + i) : i % 3 == 1 ? new[] { "x" } : i).ToArray(),
        "records" => Enumerable.Range(0, count).Select(Item).ToArray(),
        "enums" => Enumerable.Range(0, count).Select(i => i % 2 == 0 ? LargeShade.Light : LargeShade.Dark).ToArray(),
        "lists-of-strings" => Enumerable.Range(0, count).Select(i => new[] { "a" + i, "b" }).ToArray(),
        "long-inner-lists" => Enumerable.Range(0, 2).Select(i => Enumerable.Range(0, count).Select(j => $"{i}.{j}").ToArray()).ToArray(),
        "resources" => Enumerable.Range(0, count).Select(i => leaves[i % leaves.Count]).Cast<object>().ToArray() switch
        {
            // Of the node's own class where there is one.
            { } items when leaves[0] is LargeLeaf => items.Cast<LargeLeaf>().ToArray(),
            var items => items,
        },
        "resource-list" => Enumerable.Range(0, count).Select(i => leaves[i % leaves.Count]).ToArray(),
        "string-map" => Mapped(count, i => "v" + i),
        "record-map" => Mapped(count, Item),
        _ => throw new ArgumentException(shape),
    };

    /// <summary>A value with another inside it, and so on; a depth of 0 is a value inside itself.</summary>
    public static object Nested(string form, int depth)
    {
        if (form == "records")
        {
            var last = new LargeNode();
            var node = last;
            for (var i = 1; i < depth; i++)
                node = new LargeNode { Id = i, Next = node };
            if (depth == 0)
                last.Next = last;
            return node;
        }

        var inner = new object[1];
        var list = inner;
        for (var i = 1; i < depth; i++)
            list = new object[] { list };
        if (depth == 0)
            inner[0] = inner;
        return list;
    }

    /// <summary>Values too deep to be sent, as an argument and as a result: each call fails, and nothing else.</summary>
    public static async Task Compose(string form, int depth)
    {
        await using var cluster = await IntegrationCluster.StartAsync(
            warehouse => Serve(warehouse, Array.Empty<LargeLeaf>()));
        var remote = (EpResource)(await Await(cluster.Connection.Get("sys/large")))!;
        AsyncReply Call(string name, params object[] arguments)
            => remote._Invoke(remote.Instance.Definition.GetFunctionDefByName(name).Index, arguments);

        var value = Nested(form, depth);
        Assert.ThrowsAny<InvalidOperationException>(() => Codec.Compose(value, new Warehouse(), null));
        await Assert.ThrowsAnyAsync<Exception>(async () => await Await(Call("Describe", value)));

        var error = await Assert.ThrowsAnyAsync<AsyncException>(() => Await(Call("Nested", form, depth)));
        Assert.Contains("cannot be sent", error.Message);
        Assert.Equal("3", await Await(Call("Describe", "3")));
    }

    static LargeItem Item(int i) => new() { Id = i, Name = "n" + i, Shade = i % 2 == 0 ? LargeShade.Light : LargeShade.Dark };

    static Map<string, T> Mapped<T>(int count, Func<int, T> value)
    {
        var map = new Map<string, T>();
        for (var i = 0; i < count; i++)
            map.Add("k" + i, value(i));
        return map;
    }

    /// <summary>The number of items, and a hash of all of them in their order, in the same form on both sides.</summary>
    public static string Show(object? value)
    {
        var hash = 17L;
        var count = 0;

        foreach (var item in Items(value))
        {
            count++;
            foreach (var character in Text(item))
                hash = unchecked(hash * 31 + character);
        }

        return value is string text ? text : $"{count}:{hash}";

        static IEnumerable Items(object? value) => value is IMap map ? map.Serialize() : value as IEnumerable ?? Array.Empty<object>();
    }

    static string Text(object? item) => item switch
    {
        null => "null",
        string text => text,
        Record record => $"{record["Id"]}|{record["Name"]}|{Convert.ToInt32(record["Shade"])}",
        LargeItem record => $"{record.Id}|{record.Name}|{(int)record.Shade}",
        EpResource resource => "leaf" + Id(resource),
        LargeLeaf leaf => "leaf" + leaf.Id,
        Enum shade => Convert.ToInt32(shade).ToString(),
        IEnumerable items => Show(items),
        _ => item.ToString()!,
    };

    static int Id(EpResource resource)
    {
        Assert.True(resource.TryGetPropertyValue(resource.Instance.Definition.GetPropertyDefByName("Id").Index, out var id));
        return Convert.ToInt32(id);
    }

    internal static async Task<object?> Await(AsyncReply reply)
        => await Task.Run(async () => await reply).WaitAsync(TimeSpan.FromSeconds(60));

    static async Task Raise(Warehouse warehouse, int count)
    {
        // The default limits hold a list of 65,536 items; above it the peers agree on more.
        if (count > 10_000)
        {
            warehouse.Configuration.Parser.MaximumCollectionItems = 4 * count;
            warehouse.Configuration.Parser.MaximumAllocationSize = 64 * 1024 * 1024;
            warehouse.Configuration.Parser.MaximumPacketSize = 64 * 1024 * 1024;
        }

        await Task.CompletedTask;
    }

    /// <summary>A node with the resource, whose properties a client may set.</summary>
    internal static async Task<LargeValues> Serve(Warehouse warehouse, LargeLeaf[] leaves)
    {
        var permissions = new AllowPropertySetPermissions();
        warehouse.RegisterManager(permissions);
        var node = await warehouse.Put("sys/large", new LargeValues { Leaves = leaves });
        node.Instance!.Managers.Add(permissions);
        return node;
    }

    sealed class AllowPropertySetPermissions : IPermissionsManager
    {
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(IResource resource, Session session, ActionType action, MemberDef member, object inquirer = null!)
            => action == ActionType.SetProperty ? Ruling.Allowed : Ruling.DontCare;

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }

    public static async Task Run(string shape, int count)
    {
        const int leafCount = 40;
        LargeValues node = null!;

        await using var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            await Raise(warehouse, count);
            var leaves = new LargeLeaf[leafCount];
            for (var i = 0; i < leafCount; i++)
                leaves[i] = await warehouse.Put("sys/leaf" + i, new LargeLeaf { Id = i });
            node = await Serve(warehouse, leaves);
        }, populateClient: warehouse => Raise(warehouse, count));

        var remote = (EpResource)(await Await(cluster.Connection.Get("sys/large")))!;
        var definition = remote.Instance.Definition;
        AsyncReply Call(string name, params object[] arguments)
            => remote._Invoke(definition.GetFunctionDefByName(name).Index, arguments);

        var expected = Show(Make(shape, count, node.Leaves));

        // A result. The resources a client gives are those it was given.
        var result = await Await(Call("Make", shape, count));
        Assert.Equal(expected, Show(result));
        var given = shape is "resources" or "resource-list"
            ? Make(shape, count, ((IEnumerable)result!).Cast<IResource>().Take(leafCount).ToArray())
            : Make(shape, count, Array.Empty<IResource>());

        // An argument: the node fetches the record types of the client while it reads the list.
        Assert.Equal(expected, await Await(Call("Describe", given)));

        if (shape == "strings")
        {
            Assert.Equal(expected, await Await(Call("DescribeStrings", given)));
            Assert.Equal(expected, Show(await Await(Call("Strings", count))));
        }

        if (shape == "string-map")
            Assert.Equal(expected, await Await(Call("DescribeMap", given)));

        // A property, written by the client and by the node, and read by an attach.
        var property = definition.GetPropertyDefByName("Value").Index;
        await Await(cluster.Connection.SendRequest(Net.Packets.EpPacketRequest.SetProperty,
            remote.ResourceInstanceId, property, given));
        Assert.Equal(expected, Show(node.Value));

        node.Value = null;
        node.Value = Make(shape, count, node.Leaves);
        await TensorCallIntegrationTests.WaitUntil(
            () => remote.TryGetPropertyValue(property, out var now) && Show(now) == expected, "the property", 60_000);

        // An event.
        var occurred = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Await(remote.OnAsync("Made", value => occurred.TrySetResult(value)));
        await Await(Call("Raise", shape, count));
        Assert.Equal(expected, Show(await occurred.Task.WaitAsync(TimeSpan.FromSeconds(60))));

        // The items of a stream.
        var items = new List<string>();
        var stream = remote._InvokeStream<object>(
            definition.GetFunctionDefByName("Stream").Index, new object[] { shape, count });
        await Task.Run(async () =>
        {
            await foreach (var item in stream)
                items.Add(Show(item));
        }).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(new[] { expected, expected }, items);

        // The attach of a client that comes later.
        var late = new Warehouse();
        await Raise(late, count);
        late.RegisterAuthenticationProvider(new TestClientAuthProvider());
        var second = await Task.Run(async () => await late.Get<EpConnection>($"ep://localhost:{cluster.Port}",
            new EpConnectionContext
            {
                AuthenticationMode = Esiur.Security.Authority.AuthenticationMode.InitializerIdentity,
                Identity = "tester",
                Domain = "test",
                AuthenticationProtocol = Esiur.Security.Authority.Providers.PasswordAuthenticationProvider.ProtocolName,
            }));
        var again = (EpResource)(await Await(second.Get("sys/large")))!;
        Assert.True(again.TryGetPropertyValue(property, out var attached));
        Assert.Equal(expected, Show(attached));
        second.Destroy();
    }

    /// <summary>Resources that each refer to the next: the attach of the first ends when the last one has.</summary>
    public static async Task ResourceChain(int count)
    {
        await using var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            LargeLink? next = null;
            for (var i = count - 1; i >= 0; i--)
                next = await warehouse.Put("sys/link" + i, new LargeLink { Id = i, Next = next });
        });

        var first = (EpResource)(await Await(cluster.Connection.Get("sys/link0")))!;
        var length = 0;

        for (var link = first; link != null; length++)
            link = link.TryGetPropertyValue(link.Instance.Definition.GetPropertyDefByName("Next").Index, out var next)
                ? next as EpResource
                : null;

        Assert.Equal(count, length);
    }
}
