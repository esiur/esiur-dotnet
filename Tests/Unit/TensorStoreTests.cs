namespace Esiur.Tests.Unit;

using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Resource;
using Esiur.Stores;
using Esiur.Tests.Unit.Integration;

// docs/tensor-type.md, "Stores": the stored form of a tensor, and what a store is told about a
// region update.
public class TensorStoreTests
{
    sealed record Call(string Kind, string Property, object Value, TensorRegion? Region, ulong? Age, DateTime? Date);

    sealed class RegionStore : MemoryStore, IStore, IRegionStore
    {
        public readonly List<Call> Calls = new();

        public new bool Modify(IResource resource, PropertyDef propertyDef, object value, ulong? age, DateTime? dateTime)
        {
            Calls.Add(new Call("modify", propertyDef.Name, value, null, age, dateTime));
            return true;
        }

        public bool ModifyRegion(IResource resource, PropertyDef propertyDef, TensorRegion region, object whole, ulong? age, DateTime? dateTime)
        {
            Calls.Add(new Call("region", propertyDef.Name, whole, region, age, dateTime));
            return true;
        }
    }

    sealed class PlainStore : MemoryStore, IStore
    {
        public readonly List<Call> Calls = new();

        public new bool Modify(IResource resource, PropertyDef propertyDef, object value, ulong? age, DateTime? dateTime)
        {
            Calls.Add(new Call("modify", propertyDef.Name, value, null, age, dateTime));
            return true;
        }
    }

    static async Task<TensorJournalNode> NodeIn(IStore store)
    {
        var warehouse = new Warehouse();
        await warehouse.Put("sys", store);
        return await warehouse.Put("sys/node", new TensorJournalNode());
    }

    static ushort IndexOf(TensorJournalNode node, string name)
        => node.Instance!.Definition.GetPropertyDefByName(name).Index;

    [Fact]
    public async Task ARegion_GoesToARegionStoreWithTheWholeValue()
    {
        var store = new RegionStore();
        var node = await NodeIn(store);
        store.Calls.Clear();

        node.FillRow(1, 5f);

        var call = Assert.Single(store.Calls);
        var index = IndexOf(node, nameof(TensorJournalNode.Weights));

        Assert.Equal("region", call.Kind);
        Assert.Equal(nameof(TensorJournalNode.Weights), call.Property);

        // The whole value is the live one, with the change in it; the region is a copy.
        Assert.Same(node.Weights, call.Value);
        Assert.Equal(new[] { 1, 0 }, call.Region!.Offset);
        Assert.Equal(new[] { 1, 4 }, call.Region.Value.Shape);
        Assert.Equal(new[] { 5f, 5f, 5f, 5f }, Assert.IsType<Tensor<float>>(call.Region.Value).ToArray());

        Assert.Equal(node.Instance!.GetAge(index), call.Age);
        Assert.Equal(node.Instance.GetModificationDate(index), call.Date);
    }

    [Fact]
    public async Task ARegionOfARectangularArray_GoesToARegionStore()
    {
        var store = new RegionStore();
        var node = await NodeIn(store);
        store.Calls.Clear();

        node.SetCell(1, 2, 9f);

        var call = Assert.Single(store.Calls);

        Assert.Equal("region", call.Kind);
        Assert.Same(node.Grid, call.Value);
        Assert.Equal(new[] { 1, 2 }, call.Region!.Offset);
        Assert.Equal(new[] { 9f }, Assert.IsType<Tensor<float>>(call.Region.Value).ToArray());
    }

    [Fact]
    public async Task AWholeValue_GoesToModifyOnARegionStore()
    {
        var store = new RegionStore();
        var node = await NodeIn(store);
        store.Calls.Clear();

        var replacement = new Tensor<float>(3, 4);
        node.Weights = replacement;
        node.Level = 3;

        Assert.Equal(new[] { "modify", "modify" }, store.Calls.Select(x => x.Kind));
        Assert.Same(replacement, store.Calls[0].Value);
        Assert.Equal(3, store.Calls[1].Value);
    }

    [Fact]
    public async Task AStoreWithoutRegions_IsGivenTheWholeValueForEachRegion()
    {
        var store = new PlainStore();
        var node = await NodeIn(store);
        store.Calls.Clear();

        node.FillRow(0, 1f);
        node.FillRow(2, 2f);

        Assert.Equal(2, store.Calls.Count);
        Assert.All(store.Calls, call =>
        {
            Assert.Equal("modify", call.Kind);
            Assert.Same(node.Weights, call.Value);
        });
        Assert.True(store.Calls[1].Age > store.Calls[0].Age);
    }

    [Fact]
    public async Task ARefusedRegion_ReachesNoStore()
    {
        var store = new RegionStore();
        var node = await NodeIn(store);
        store.Calls.Clear();

        Assert.Throws<ArgumentException>(
            () => node.Instance!.ModifiedRegion(nameof(TensorJournalNode.Weights), new[] { 3, 0 }, new[] { 1, 4 }));

        Assert.Empty(store.Calls);
    }

    [Fact]
    public void TheMemoryStore_IsNotARegionStore()
    {
        Assert.False(new MemoryStore() is IRegionStore);
    }

    [Fact]
    public async Task ReadProperty_GivesTheValueWithItsAgeAndDate()
    {
        var node = await NodeIn(new MemoryStore());
        var definition = node.Instance!.Definition.GetPropertyDefByName(nameof(TensorJournalNode.Weights));

        node.FillRow(1, 5f);
        node.FillRow(2, 6f);

        object? value = null;
        ulong? age = null;
        DateTime? date = null;

        Assert.True(node.Instance.ReadProperty(definition, (v, a, d) => (value, age, date) = (v, a, d)));

        Assert.Same(node.Weights, value);
        Assert.Equal(node.Instance.GetAge(definition.Index), age);
        Assert.Equal(node.Instance.GetModificationDate(definition.Index), date);
        Assert.NotNull(age);

        Assert.Throws<ArgumentNullException>(() => node.Instance.ReadProperty(null!, (_, _, _) => { }));
        Assert.Throws<ArgumentNullException>(() => node.Instance.ReadProperty(definition, null!));
    }

    static void AssertNotStored(byte[] bytes)
        => Assert.Equal(
            "The bytes are not a stored tensor.",
            Assert.Throws<FormatException>(() => Tensor.Parse(bytes)).Message);

    [Fact]
    public void Parse_ReadsWhatComposeGives()
    {
        var tensor = new Tensor<double>(new[] { 1.5, -2, double.NaN, 0, 4, 5 }, 2, 3);

        var stored = tensor.Compose();
        var read = Assert.IsType<Tensor<double>>(Tensor.Parse(stored));

        Assert.Equal(new[] { 2, 3 }, read.Shape);
        Assert.Equal(tensor.ToArray(), read.ToArray());

        // The stored form is what a connection sends.
        Assert.Equal(Codec.Compose(tensor, Warehouse.Default, null), stored);

        // What is read owns its elements.
        read.Span[0] = 99;
        Assert.Equal(tensor.ToArray(), Assert.IsType<Tensor<double>>(Tensor.Parse(stored)).ToArray());
    }

    [Fact]
    public void Parse_ReadsATensorWithoutElements()
    {
        var read = Assert.IsType<Tensor<int>>(Tensor.Parse(new Tensor<int>(0, 3).Compose()));

        Assert.Equal(new[] { 0, 3 }, read.Shape);
        Assert.Equal(0, read.Length);
    }

    [Fact]
    public void Parse_RefusesWhatIsNotOneTensor()
    {
        var stored = new Tensor<float>(new[] { 1f, 2f, 3f, 4f }, 2, 2).Compose();

        Assert.Throws<ArgumentNullException>(() => Tensor.Parse(null!));

        AssertNotStored(Array.Empty<byte>());
        AssertNotStored(Codec.Compose(new[] { 1f, 2f, 3f, 4f }, Warehouse.Default, null));
        AssertNotStored(Codec.Compose(7, Warehouse.Default, null));
        AssertNotStored(Codec.Compose("tensor", Warehouse.Default, null));
        AssertNotStored(Codec.Compose(null, Warehouse.Default, null));
        AssertNotStored(Codec.Compose(new object[] { new Tensor<float>(2) }, Warehouse.Default, null));

        // One byte more, and two tensors back to back.
        AssertNotStored(stored.Append((byte)0).ToArray());
        AssertNotStored(stored.Concat(stored).ToArray());

        // Every prefix.
        for (var length = 1; length < stored.Length; length++)
            AssertNotStored(stored.AsSpan(0, length).ToArray());
    }
}
