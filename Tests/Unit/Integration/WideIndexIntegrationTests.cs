namespace Esiur.Tests.Unit.Integration;

using System.Reflection;
using System.Reflection.Emit;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Permissions;

// A member is named by a 16-bit index, numbered within its kind. Index 299 is the one to watch:
// cut to a byte it is 43, the index of another member.
[Collection("Integration")]
public class WideIndexIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    const int Wide = 299;
    const int Aliased = Wide & 0xFF;

    static async Task<(IntegrationCluster Cluster, WideNode Node, EpResource Remote)> StartAsync()
    {
        WideNode? node = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse =>
            {
                var permissions = new AllowPropertySetPermissions();
                warehouse.RegisterManager(permissions);

                node = await warehouse.Put("sys/wide", new WideNode());
                node.Instance!.Managers.Add(permissions);
            })
            .WaitAsync(Timeout);

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/wide"))
            .WaitAsync(Timeout);

        return (cluster, node!, remote);
    }

    sealed class AllowPropertySetPermissions : IPermissionsManager
    {
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(IResource resource, Session session, ActionType action, MemberDef member, object inquirer = null!)
            => action == ActionType.SetProperty ? Ruling.Allowed : Ruling.DontCare;

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }

    static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;

        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}.");
            await Task.Delay(10);
        }
    }

    static object? Held(EpResource remote, ushort index)
        => remote.TryGetPropertyValue(index, out var value) ? value : null;

    // A proxy holds an integer in the width it arrived in.
    static int Number(EpResource remote, ushort index) => Convert.ToInt32(Held(remote, index));

    [Fact]
    public async Task EveryMember_HasItsOwnIndexOnBothSides()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        foreach (var definition in new[] { node.Instance!.Definition, remote.Instance.Definition })
        {
            Assert.Equal(301, definition.Properties.Length);
            Assert.Equal(300, definition.Functions.Length);
            Assert.Equal(300, definition.Events.Length);

            Assert.Equal(Enumerable.Range(0, 301), definition.Properties.Select(x => (int)x.Index).Order());
            Assert.Equal(Enumerable.Range(0, 300), definition.Functions.Select(x => (int)x.Index).Order());
            Assert.Equal(Enumerable.Range(0, 300), definition.Events.Select(x => (int)x.Index).Order());

            Assert.Equal(299, definition.GetPropertyDefByName("P299").Index);
            Assert.Equal(300, definition.GetPropertyDefByName("ZTensor").Index);
            Assert.Equal(299, definition.GetFunctionDefByName("F299").Index);
            Assert.Equal(299, definition.GetEventDefByName("E299").Index);

            Assert.Equal("P299", definition.GetPropertyDefByIndex(299).Name);
            Assert.Equal("P043", definition.GetPropertyDefByIndex(43).Name);
        }
    }

    [Fact]
    public async Task AProperty_PastTheFirstByteIsModifiedAndSet()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        node.Set(Wide, 7);
        await WaitUntilAsync(() => Number(remote, Wide) == 7, "the modification of property 299");

        Assert.Equal(0, Number(remote, Aliased));
        Assert.Equal(node.Instance!.GetAge(Wide), remote.Instance.GetAge(Wide));

        await Task.Run(async () => await remote.SetResourcePropertyAsync(Wide, 9)).WaitAsync(Timeout);

        Assert.Equal(9, node.Get(Wide));
        Assert.Equal(0, node.Get(Aliased));

        await WaitUntilAsync(() => Number(remote, Wide) == 9, "the value the client set");
    }

    [Fact]
    public async Task AFunction_PastTheFirstByteIsInvoked()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var wide = remote.Instance.Definition.GetFunctionDefByName("F299");

        var result = await Task.Run(async () => await remote._Invoke(wide.Index, new object[] { 1000 })).WaitAsync(Timeout);

        // F043 would have answered 1043.
        Assert.Equal(1299, Convert.ToInt32(result));
    }

    [Fact]
    public async Task AnEvent_PastTheFirstByteIsDelivered()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var wide = new List<int>();
        var aliased = new List<int>();

        remote.On("E299", value => { lock (wide) wide.Add(Convert.ToInt32(value)); });
        remote.On("E043", value => { lock (aliased) aliased.Add(Convert.ToInt32(value)); });

        node.Raise(Wide, 5);
        node.Raise(Aliased, 6);

        await WaitUntilAsync(() => { lock (wide) lock (aliased) return wide.Count == 1 && aliased.Count == 1; }, "both events");

        Assert.Equal(new[] { 5 }, wide);
        Assert.Equal(new[] { 6 }, aliased);
    }

    [Fact]
    public async Task ARegionAndTheJournal_NameAPropertyPastTheFirstByte()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        const ushort tensor = 300;

        // The first region of a property the journal holds nothing of is recorded whole.
        node.FillTensorRow(0, 1f);
        node.FillTensorRow(1, 4f);

        await WaitUntilAsync(
            () => Held(remote, tensor) is Tensor<float> held && held.Span[2] == 4f,
            "the regions of property 300");

        Assert.Equal(new[] { 1f, 1f, 4f, 4f }, ((Tensor<float>)Held(remote, tensor)!).ToArray());

        node.Set(Wide, 3);

        // The journal, asked for one member by its index.
        var regions = await Task.Run(async () => await remote.QueryJournal(new ResourceJournalQuery
        {
            After = new ResourceCursor(remote.Instance.Generation, 0),
            MemberIndex = tensor,
        })).WaitAsync(Timeout);

        Assert.Equal(2, regions.Entries.Length);
        Assert.Equal(ResourceJournalEntryKind.PropertyModified, regions.Entries[0].Kind);
        Assert.Equal(tensor, regions.Entries[0].MemberIndex);

        var region = regions.Entries[1];
        Assert.Equal(ResourceJournalEntryKind.PropertyRegionModified, region.Kind);
        Assert.Equal(tensor, region.MemberIndex);

        var whole = await Task.Run(async () => await remote.QueryJournal(new ResourceJournalQuery
        {
            After = new ResourceCursor(remote.Instance.Generation, 0),
            MemberIndex = Wide,
        })).WaitAsync(Timeout);

        var modification = Assert.Single(whole.Entries);
        Assert.Equal((ushort)Wide, modification.MemberIndex);
        Assert.Equal(3, Convert.ToInt32(modification.Value));

        var state = await Task.Run(async () => await remote.QueryJournal(new ResourceJournalQuery
        {
            MemberIndex = tensor,
            State = true,
        })).WaitAsync(Timeout);

        Assert.Equal(new[] { 1f, 1f, 4f, 4f }, Assert.IsType<Tensor<float>>(Assert.Single(state.Entries).Value).ToArray());
    }

    [Fact]
    public async Task TheStateOfAResource_CarriesPropertiesPastTheFirstByte()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        node.Set(Wide, 11);
        node.Set(Aliased, 12);
        await WaitUntilAsync(() => Number(remote, Wide) == 11 && Number(remote, Aliased) == 12, "both modifications");

        // The whole state again, as a reattach gives it: a list keyed by index.
        Assert.True(await Task.Run(async () => await cluster.Connection.Resynchronize(remote)).WaitAsync(Timeout));

        Assert.Equal(11, Number(remote, Wide));
        Assert.Equal(12, Number(remote, Aliased));

        var state = node.Instance!.SerializeAfter(0);
        Assert.Equal(11, Convert.ToInt32(state[Wide].Value));
        Assert.Equal(12, Convert.ToInt32(state[(ushort)Aliased].Value));
    }

    [Fact]
    public void AnIndex_IsSentInTheFewestBytes()
    {
        // The same bytes as before for the first 256 members; one more byte after them.
        Assert.Equal(
            Codec.Compose((byte)255, Warehouse.Default, null),
            Codec.Compose((ushort)255, Warehouse.Default, null));

        Assert.Equal(
            Codec.Compose((byte)255, Warehouse.Default, null).Length + 1,
            Codec.Compose((ushort)256, Warehouse.Default, null).Length);

        var (_, parsed) = Codec.ParseSync(Codec.Compose((ushort)65535, Warehouse.Default, null), 0, Warehouse.Default);
        Assert.Equal(65535, Convert.ToInt32(parsed));
    }

    // The properties a create request carries are keyed by index; esiur-ts sends the same bytes.
    [Theory]
    [InlineData(3, "880b510601c90103c903490161")]
    [InlineData(300, "880d510601c903812c01c903490161")]
    public void ThePropertiesOfACreateRequest_AreKeyedBy16BitIndexes(int index, string hex)
    {
        var map = new Map<ushort, object> { [(ushort)index] = "a" };
        var bytes = Codec.Compose(map, Warehouse.Default, null);

        Assert.Equal(hex.Replace(" ", ""), Convert.ToHexString(bytes).ToLowerInvariant());

        var (_, parsed) = Codec.ParseSync(bytes, 0, Warehouse.Default);
        var read = Assert.IsType<Map<ushort, object>>(parsed);
        Assert.Equal("a", read[(ushort)index]);
    }

    static Type TypeWithConstants(string name, int count)
    {
        var module = AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.Run)
            .DefineDynamicModule(name);

        var type = module.DefineType(name, TypeAttributes.Public | TypeAttributes.Class);
        var export = new CustomAttributeBuilder(typeof(ExportAttribute).GetConstructor(Type.EmptyTypes)!, Array.Empty<object>());

        type.SetCustomAttribute(export);

        for (var i = 0; i < count; i++)
            type.DefineField($"C{i:000}", typeof(int), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal)
                .SetConstant(i);

        return type.CreateType();
    }

    // The limit of the other kinds, 65536, is past what a .NET type can declare (65535 methods),
    // so it is reached only by a definition a peer sends.
    [Fact]
    public void AType_HasAtMost256Constants()
    {
        var full = LocalTypeDef.GetHierarchy(TypeWithConstants("FullNode", LocalTypeDef.MaximumConstants));
        var constants = full[MemberTypes.Field];

        Assert.Equal(256, constants.Count);
        Assert.Equal(256, constants.Select(x => x.Index).Distinct().Count());
        Assert.Equal(255, constants.Max(x => x.Index));

        var exception = Assert.Throws<InvalidOperationException>(
            () => LocalTypeDef.GetHierarchy(TypeWithConstants("OverfullNode", LocalTypeDef.MaximumConstants + 1)));

        Assert.Equal("OverfullNode has more than 256 constants.", exception.Message);
    }
}
