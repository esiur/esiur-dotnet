namespace Esiur.Tests.Unit.Integration;

using System.Collections;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Cryptography;
using Esiur.Stores;
using static TensorCallIntegrationTests;
using Record = Esiur.Data.Record;

[Export]
public enum DynamicShade { Light = 10, Dark = 20 }

[Export]
public class DynamicPart : IRecord
{
    public int Id { get; set; }
    public long Total { get; set; }
    public string? Label { get; set; }
    public int? Rank { get; set; }
    public int[] Codes { get; set; } = Array.Empty<int>();
    public DynamicShade Shade { get; set; }
    public DynamicPart? Child { get; set; }
    public DynamicPart[] Parts { get; set; } = Array.Empty<DynamicPart>();

    /// <summary>A field whose declaration does not say which record it holds.</summary>
    public IRecord? Any { get; set; }
}

[Export]
public class DynamicNote : IRecord
{
    public string? Text { get; set; }
}

[Resource]
public partial class DynamicRecordModel
{
    public static DynamicPart Make(int id) => new()
    {
        Id = id,
        Total = 5_000_000_000L + id,
        Label = $"part {id}",
        Codes = new[] { id, id + 1 },
        Shade = DynamicShade.Dark,
    };

    /// <summary>A record with every kind of field: nested, a list of records, one that is null, an enum.</summary>
    public static DynamicPart Tree(int id)
    {
        var part = Make(id);
        part.Child = Make(id + 1);
        part.Child.Rank = 4;
        part.Parts = new[] { Make(id + 2), Make(id + 3) };
        part.Any = new DynamicNote { Text = $"note {id}" };
        return part;
    }

    [Export] DynamicPart part = Tree(1);
    [Export] DynamicPart[] parts = { Tree(10), Make(20) };
    [Export] IRecord any = new DynamicNote { Text = "any" };
    [Export] public event ResourceEventHandler<DynamicPart>? Made;

    [Export] public DynamicPart Next(int id) => Tree(id);
    [Export] public void Raise(int id) => Made?.Invoke(Tree(id));

    /// <summary>What the node bound the argument to.</summary>
    [Export] public string Describe(DynamicPart value) => Show(value);
    [Export] public string DescribeAll(DynamicPart[] values) => string.Join(";", values.Select(Show));
    [Export] public string DescribeAny(object value) => value is IRecord record ? Show(record) : $"not a record: {value}";

    [Export]
    public async IAsyncEnumerable<DynamicPart> Sequence(int count)
    {
        for (var i = 1; i <= count; i++)
        {
            await Task.Yield();
            yield return Tree(i);
        }
    }

    public static string Show(IRecord? value) => value switch
    {
        null => "null",
        DynamicNote note => $"Note({note.Text})",
        DynamicPart p => $"Part({p.Id}|{p.Total}|{p.Label}|{p.Rank?.ToString() ?? "null"}|{string.Join("+", p.Codes)}"
            + $"|{(int)p.Shade}|{Show(p.Child)}|{string.Join("+", p.Parts.Select(Show))}|{Show(p.Any)})",
        _ => value.GetType().Name,
    };
}

// Types of the relay's and the client's own, so that the ids of the origin name something else there.
[Export] public class DynamicFillerA : IRecord { public string? A { get; set; } }
[Export] public class DynamicFillerB : IRecord { public string? B { get; set; } }
[Export] public class DynamicFillerC : IRecord { public string? C { get; set; } }
[Export] public class DynamicFillerD : IRecord { public string? D { get; set; } }
[Export] public class DynamicFillerE : IRecord { public string? E { get; set; } }
[Export] public class DynamicFillerF : IRecord { public string? F { get; set; } }

// Records received without a class of their own (Esiur.Data.Record), sent again: by a client as an
// argument, and by a relay in every place a member gives one.
[Collection("Integration")]
public class DynamicRecordIntegrationTests
{
    static int _port = 16200;

    static Task Fill(Warehouse warehouse)
    {
        foreach (var type in new[]
        {
            typeof(DynamicFillerA), typeof(DynamicFillerB), typeof(DynamicFillerC), typeof(DynamicFillerD),
            typeof(DynamicFillerE), typeof(DynamicFillerF), typeof(MemoryStore), typeof(EpServer),
        })
            warehouse.GetLocalTypeDefByType(type);
        return Task.CompletedTask;
    }

    static async Task<(IntegrationCluster Cluster, DynamicRecordModel Model, EpResource Remote)> Origin()
    {
        DynamicRecordModel model = null!;
        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
            model = await warehouse.Put("sys/model", new DynamicRecordModel()),
            populateClient: Fill).WaitAsync(Timeout);
        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/model")).WaitAsync(Timeout);
        return (cluster, model, remote);
    }

    sealed class Relay : IAsyncDisposable
    {
        public IntegrationCluster Cluster = null!;
        public DynamicRecordModel Model = null!;
        public EpServer Server = null!;
        public EpConnection Downstream = null!;
        public EpResource Remote = null!;

        public async ValueTask DisposeAsync()
        {
            try { Downstream?.Destroy(); } catch { }
            try { Server?.Destroy(); } catch { }
            await Cluster.DisposeAsync();
        }
    }

    static async Task<Relay> StartRelay()
    {
        var (cluster, model, _) = await Origin();
        var relay = new Relay { Cluster = cluster, Model = model };

        try
        {
            await cluster.ClientWarehouse.Put("sys", new MemoryStore());

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    relay.Server = await cluster.ClientWarehouse.Put("sys/server" + attempt, new EpServer
                    {
                        Port = (ushort)Interlocked.Increment(ref _port),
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

            relay.Downstream = await Task.Run(async () => await new Warehouse().Get<EpConnection>(
                $"ep://localhost:{relay.Server.Port}", new EpConnectionContext
                {
                    AuthenticationMode = AuthenticationMode.None,
                    EncryptionMode = EncryptionMode.None,
                })).WaitAsync(Timeout);
            relay.Remote = (EpResource)await Task.Run(async () =>
                await relay.Downstream.Get(cluster.Connection.Instance.Name + "/sys/model")).WaitAsync(Timeout);
            return relay;
        }
        catch
        {
            await relay.DisposeAsync();
            throw;
        }
    }

    static object? Property(EpResource remote, string name)
    {
        Assert.True(remote.TryGetPropertyValue(remote.Instance.Definition.GetPropertyDefByName(name)!.Index, out var value));
        return value;
    }

    static Task<object?> Call(EpResource remote, string function, params object[] arguments)
        => Await(remote._Invoke(remote.Instance.Definition.GetFunctionDefByName(function)!.Index, arguments));

    /// <summary>A received record, in the form <see cref="DynamicRecordModel.Show"/> gives the same one.</summary>
    static string Show(object? value)
    {
        if (value == null)
            return "null";

        var record = Assert.IsType<Record>(value);

        if (record.TypeDef.Name.EndsWith(nameof(DynamicNote)))
            return $"Note({record["Text"]})";

        Assert.EndsWith(nameof(DynamicPart), record.TypeDef.Name);
        return $"Part({record["Id"]}|{record["Total"]}|{record["Label"]}|{record["Rank"] ?? "null"}"
            + $"|{string.Join("+", ((IEnumerable)record["Codes"]).Cast<object>())}|{Convert.ToInt32(record["Shade"])}"
            + $"|{Show(record["Child"])}|{ShowAll(record["Parts"], "+")}|{Show(record["Any"])})";
    }

    static string ShowAll(object? values, string separator = ";")
        => string.Join(separator, ((IEnumerable)values!).Cast<object>().Select(Show));

    static string Tree(int id) => DynamicRecordModel.Show(DynamicRecordModel.Tree(id));

    static string Parts => Tree(10) + ";" + DynamicRecordModel.Show(DynamicRecordModel.Make(20));

    [Fact]
    public async Task AClient_PassesAReceivedRecordBack()
    {
        var (cluster, _, remote) = await Origin();
        await using var _ = cluster;

        var part = Property(remote, "Part");
        Assert.Equal(Tree(1), Show(part));
        Assert.Equal(Tree(1), await Call(remote, "Describe", part!));
        Assert.Equal(Tree(1), await Call(remote, "DescribeAny", part!));
        Assert.Equal("Note(any)", await Call(remote, "DescribeAny", Property(remote, "Any")!));

        // As the peer's own type, whose id names another type of this side.
        Assert.NotNull(cluster.ClientWarehouse.GetLocalTypeDefById(((Record)part!).TypeDef.Id));
    }

    [Fact]
    public async Task AClient_ChangesAReceivedRecord_AndPassesItBack()
    {
        var (cluster, _, remote) = await Origin();
        await using var _ = cluster;

        var part = (Record)Property(remote, "Part")!;
        part["Label"] = "changed";
        part["Rank"] = 9;
        part["Shade"] = 10;
        part["Child"] = null!;

        var expected = DynamicRecordModel.Tree(1);
        expected.Label = "changed";
        expected.Rank = 9;
        expected.Shade = DynamicShade.Light;
        expected.Child = null;
        Assert.Equal(DynamicRecordModel.Show(expected), await Call(remote, "Describe", part));
    }

    [Fact]
    public async Task AClient_PassesAListOfReceivedRecords()
    {
        var (cluster, _, remote) = await Origin();
        await using var _ = cluster;

        var parts = Property(remote, "Parts")!;
        Assert.Equal(Parts, await Call(remote, "DescribeAll", parts));

        // A list of the CLR type, which does not say which record its items are.
        var records = ((IEnumerable)parts).Cast<Record>().ToList();
        Assert.Equal(Parts, await Call(remote, "DescribeAll", records));
        Assert.Equal(Parts, await Call(remote, "DescribeAll", new object[] { records.ToArray() }));
    }

    [Fact]
    public async Task ARelay_ServesRecordsItHasNoClassFor_InProperties()
    {
        await using var relay = await StartRelay();
        Assert.Equal(Tree(1), Show(Property(relay.Remote, "Part")));
        Assert.Equal(Parts, ShowAll(Property(relay.Remote, "Parts")));
        Assert.Equal("Note(any)", Show(Property(relay.Remote, "Any")));

        relay.Model.Part = DynamicRecordModel.Tree(30);
        await WaitUntil(() => Show(Property(relay.Remote, "Part")) == Tree(30), "the new value");
    }

    [Fact]
    public async Task ARelay_PassesRecordsOn_AsArgumentsAndResults()
    {
        await using var relay = await StartRelay();
        var result = await Call(relay.Remote, "Next", 5);
        Assert.Equal(Tree(5), Show(result));
        Assert.Equal(Tree(5), await Call(relay.Remote, "Describe", result!));
        Assert.Equal(Parts, await Call(relay.Remote, "DescribeAll", Property(relay.Remote, "Parts")!));
    }

    [Fact]
    public async Task ARelay_PassesRecordsOn_InEvents()
    {
        await using var relay = await StartRelay();
        var seen = new List<object?>();
        await Await(relay.Remote.OnAsync("Made", value =>
        {
            lock (seen)
                seen.Add(value);
        }));

        await Call(relay.Remote, "Raise", 7);
        await WaitUntil(() => { lock (seen) return seen.Count == 1; }, "the event");
        Assert.Equal(Tree(7), Show(seen[0]));
    }

    [Fact]
    public async Task ARelay_PassesRecordsOn_AsTheItemsOfAStream()
    {
        await using var relay = await StartRelay();
        var items = new List<string>();
        var stream = relay.Remote._InvokeStream<object>(
            relay.Remote.Instance.Definition.GetFunctionDefByName("Sequence")!.Index, new object[] { 3 });

        await using var source = stream.GetAsyncEnumerator();
        while (await source.MoveNextAsync().AsTask().WaitAsync(Timeout))
            items.Add(Show(source.Current));

        Assert.Equal(new[] { Tree(1), Tree(2), Tree(3) }, items);
    }

    [Fact]
    public void ADynamicRecord_IsWrittenAsTheRecordOfItsClass()
    {
        var warehouse = new Warehouse();

        Record Dynamic(IRecord value)
        {
            var record = new Record(warehouse.GetLocalTypeDefByType(value.GetType()));
            // Not in the order of the definition, which is the one that counts.
            foreach (var property in record.TypeDef.Properties.Reverse())
            {
                var field = property.PropertyInfo.GetValue(value);
                record[property.Name] = field is IRecord nested ? Dynamic(nested) : field!;
            }
            return record;
        }

        var part = DynamicRecordModel.Tree(1);
        Assert.Equal(Codec.Compose(part, warehouse, null), Codec.Compose(Dynamic(part), warehouse, null));
    }
}
