using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Resource;
using Esiur.Stores;
using Esiur.Stores.MongoDB;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace Esiur.Tests.MongoDB;

// docs/tensor-type.md, "Stores": a tensor in a document, and the deferred write of a tensor that
// region updates change. Nothing here needs a server: the write to the collection is replaced.
public class LayerNode : IResource
{
    [Export]
    public Tensor<float> Weights { get; set; } = new Tensor<float>(3, 4);

    [Export]
    public float[,] Grid { get; set; } = new float[2, 3];

    [Export]
    public int Level { get; set; }

    public Instance? Instance { get; set; }

    public event DestroyedEvent? OnDestroy;

    public AsyncReply<bool> Handle(ResourceOperation operation, IResourceContext? context = null) => new(true);

    public void Destroy() => OnDestroy?.Invoke(this);

    public void FillRow(int row, float value)
    {
        Weights.Span.Slice(row * 4, 4).Fill(value);
        Instance!.ModifiedRegion(nameof(Weights), new[] { row, 0 }, new[] { 1, 4 });
    }

    public void SetCell(int row, int column, float value)
    {
        Grid[row, column] = value;
        Instance!.ModifiedRegion(nameof(Grid), new[] { row, column }, new[] { 1, 1 });
    }

    public void SetLevel(int value)
    {
        Level = value;
        Instance!.Modified(nameof(Level));
    }

    public void Replace(Tensor<float> weights)
    {
        Weights = weights;
        Instance!.Modified(nameof(Weights));
    }
}

public sealed record Write(IResource Resource, string Property, BsonValue Value, ulong? Age, DateTime? Date);

// The store with the write to its collection replaced.
public sealed class RecordingMongoStore : MongoDBStore
{
    public readonly List<Write> Writes = new();
    public Action<string>? BeforeWrite;

    protected override void WriteValue(IResource resource, string propertyName, BsonValue value, ulong? age, DateTime? dateTime)
    {
        BeforeWrite?.Invoke(propertyName);

        lock (Writes)
            Writes.Add(new Write(resource, propertyName, value, age, dateTime));
    }
}

// Gives the modifications of a resource in a warehouse to a store that is not in one.
sealed class ForwardingStore(MongoDBStore target) : MemoryStore, IStore, IRegionStore
{
    public new bool Modify(IResource resource, PropertyDef propertyDef, object value, ulong? age, DateTime? dateTime)
        => target.Modify(resource, propertyDef, value, age, dateTime);

    public bool ModifyRegion(IResource resource, PropertyDef propertyDef, TensorRegion region, object whole, ulong? age, DateTime? dateTime)
        => target.ModifyRegion(resource, propertyDef, region, whole, age, dateTime);
}

static class Nodes
{
    public static async Task<LayerNode> InAsync(IStore store)
    {
        var warehouse = new Warehouse();
        await warehouse.Put("sys", store);
        return await warehouse.Put("sys/node", new LayerNode());
    }

    public static PropertyDef Property(this LayerNode node, string name)
        => node.Instance!.Definition.GetPropertyDefByName(name);

    public static ulong? Age(this LayerNode node, string name)
        => node.Instance!.GetAge(node.Property(name).Index);

    public static float[] Elements(BsonValue value)
    {
        Assert.True(TensorBson.TryParse(value, out var tensor));
        return Assert.IsType<Tensor<float>>(tensor).ToArray();
    }
}

public class TensorBsonTests
{
    [Fact]
    public void ATensor_IsOneBinaryValueOfItsOwnSubtype()
    {
        var tensor = new Tensor<float>(new[] { 1f, 2f, 3f, 4f, 5f, 6f }, 2, 3);

        var value = TensorBson.Compose(tensor);

        Assert.Equal(BsonBinarySubType.UserDefined, value.SubType);
        Assert.Equal(tensor.Compose(), value.Bytes);

        Assert.True(TensorBson.TryParse(value, out var read));
        Assert.Equal(new[] { 2, 3 }, read.Shape);
        Assert.Equal(tensor.ToArray(), Assert.IsType<Tensor<float>>(read).ToArray());
    }

    [Fact]
    public void ARectangularArray_IsStoredAsTheTensorItIs()
    {
        var array = new double[,] { { 1, 2 }, { 3, 4 }, { 5, 6 } };

        var value = TensorBson.Compose(array);

        Assert.Equal(new Tensor<double>(new double[] { 1, 2, 3, 4, 5, 6 }, 3, 2).Compose(), value.Bytes);
        Assert.True(TensorBson.IsTensor(array));
        Assert.True(TensorBson.IsTensor(new Tensor<byte>(1)));

        Assert.False(TensorBson.IsTensor(new[] { 1.0, 2.0 }));
        Assert.False(TensorBson.IsTensor(new byte[] { 1 }));
        Assert.False(TensorBson.IsTensor(null));
        Assert.Throws<ArgumentException>(() => TensorBson.Compose(new[] { 1.0, 2.0 }));
        Assert.Throws<ArgumentException>(() => TensorBson.Compose(null!));
    }

    [Fact]
    public void TheSubtype_SurvivesADocument()
    {
        var tensor = new Tensor<short>(new short[] { -1, 2, 3 }, 3);
        var document = new BsonDocument { { "value", TensorBson.Compose(tensor) }, { "bytes", new byte[] { 1, 2, 3 } } };

        var read = BsonSerializer.Deserialize<BsonDocument>(document.ToBson());

        Assert.True(TensorBson.TryParse(read["value"], out var parsed));
        Assert.Equal(tensor.ToArray(), Assert.IsType<Tensor<short>>(parsed).ToArray());

        // A byte[] property is a binary value too, of the driver's subtype.
        Assert.False(TensorBson.TryParse(read["bytes"], out _));
    }

    [Fact]
    public void WhatIsNotATensor_IsNotRead()
    {
        Assert.False(TensorBson.TryParse(new BsonString("tensor"), out _));
        Assert.False(TensorBson.TryParse(BsonNull.Value, out _));
        Assert.False(TensorBson.TryParse(new BsonBinaryData(new Tensor<float>(2).Compose()), out _));

        // The subtype of a tensor on bytes that are not one.
        var exception = Assert.Throws<FormatException>(
            () => TensorBson.TryParse(new BsonBinaryData(new byte[] { 1, 2, 3 }, TensorBson.SubType), out _));

        Assert.Equal("The bytes are not a stored tensor.", exception.Message);
    }

    // docs/tensor-ragged.md, "Stored form": the subtype is shared, and the descriptor byte after
    // the TDU header tells a ragged value from a tensor.
    [Fact]
    public void ARaggedTensor_SharesTheSubtypeAndIsToldApartByItsDescriptor()
    {
        var ragged = RaggedTensor<int>.FromRows(new[] { 1, 2, 3 }, new int[0], new[] { 4 });
        var tensor = new Tensor<int>(new[] { 1, 2, 3, 4 }, 2, 2);

        Assert.True(TensorBson.IsTensor(ragged));

        var value = TensorBson.Compose(ragged);
        Assert.Equal(TensorBson.SubType, value.SubType);
        Assert.Equal(ragged.Compose(), value.Bytes);
        Assert.True(TensorBson.IsStoredRagged(value.Bytes));
        Assert.False(TensorBson.IsStoredRagged(tensor.Compose()));
        Assert.False(TensorBson.IsStoredRagged(new byte[] { 1, 2, 3 }));
        Assert.False(TensorBson.IsStoredRagged(new byte[0]));

        var document = new BsonDocument { { "ragged", value }, { "tensor", TensorBson.Compose(tensor) } };
        var read = BsonSerializer.Deserialize<BsonDocument>(document.ToBson());

        Assert.True(TensorBson.TryParseValue(read["ragged"], out var parsedRagged));
        var back = Assert.IsType<RaggedTensor<int>>(parsedRagged);
        Assert.Equal("Ragged<Int32>[3,~]", back.ToString());
        Assert.Equal(new uint[] { 0, 3, 3, 4 }, back.Offsets[0]);
        Assert.Equal(new[] { 1, 2, 3, 4 }, back.Values.ToArray());

        Assert.True(TensorBson.TryParseValue(read["tensor"], out var parsedTensor));
        Assert.Equal(tensor.ToArray(), Assert.IsType<Tensor<int>>(parsedTensor).ToArray());

        Assert.False(TensorBson.TryParseValue(new BsonBinaryData(ragged.Compose()), out _));
        Assert.False(TensorBson.TryParseValue(BsonNull.Value, out _));

        // TryParse reads tensors only: a ragged value is not one.
        var exception = Assert.Throws<FormatException>(() => TensorBson.TryParse(read["ragged"], out _));
        Assert.Equal("The bytes are not a stored tensor.", exception.Message);
    }

    [Fact]
    public void BytesThatSayRaggedAndAreNot_AreRefused()
    {
        var bytes = RaggedTensor<int>.FromRows(new[] { 1, 2 }).Compose();
        Array.Resize(ref bytes, bytes.Length - 1);

        Assert.True(TensorBson.IsStoredRagged(bytes));

        var exception = Assert.Throws<FormatException>(
            () => TensorBson.TryParseValue(new BsonBinaryData(bytes, TensorBson.SubType), out _));

        Assert.Equal("The bytes are not a stored ragged tensor.", exception.Message);
    }
}

public class MongoDBStoreTensorTests
{
    [Fact]
    public void TheStore_ComposesAndParsesATensor()
    {
        var store = new RecordingMongoStore();
        var tensor = new Tensor<float>(new[] { 1f, 2f }, 2);

        var composed = store.Compose(tensor);
        Assert.Equal(BsonBinarySubType.UserDefined, Assert.IsType<BsonBinaryData>(composed).SubType);

        var parsed = store.Parse(composed);
        Assert.True(parsed.Ready);
        Assert.Equal(tensor.ToArray(), Assert.IsType<Tensor<float>>(parsed.Result).ToArray());

        // Other values are as they were.
        Assert.Equal(new BsonInt32(7), store.Compose(7));
        Assert.Equal(7, store.Parse(new BsonInt32(7)).Result);
        Assert.Equal(new byte[] { 1, 2 }, store.Parse(store.Compose(new byte[] { 1, 2 })).Result);

        store.Destroy();
    }

    [Fact]
    public async Task AWholeValue_IsWrittenAtOnce()
    {
        var store = new RecordingMongoStore();
        var node = await Nodes.InAsync(new ForwardingStore(store));
        store.Writes.Clear();

        var replacement = new Tensor<float>(new[] { 1f, 2f }, 2);
        node.Replace(replacement);
        node.SetLevel(3);

        Assert.Equal(new[] { "Weights", "Level" }, store.Writes.Select(x => x.Property));
        Assert.Equal(new[] { 1f, 2f }, Nodes.Elements(store.Writes[0].Value));
        Assert.Equal(node.Age("Weights"), store.Writes[0].Age);
        Assert.Equal(new BsonInt32(3), store.Writes[1].Value);

        store.Destroy();
    }

    [Fact]
    public async Task Regions_AreWrittenOnceAndWhole()
    {
        var store = new RecordingMongoStore { TensorFlushInterval = TimeSpan.FromHours(1) };
        var node = await Nodes.InAsync(new ForwardingStore(store));
        store.Writes.Clear();

        for (var i = 0; i < 300; i++)
            node.FillRow(i % 3, i);

        node.SetCell(1, 2, 9f);

        // Nothing is written by a region update.
        Assert.Empty(store.Writes);

        store.FlushTensors();

        Assert.Equal(new[] { "Grid", "Weights" }, store.Writes.Select(x => x.Property).Order());

        var weights = store.Writes.Single(x => x.Property == "Weights");
        Assert.Equal(node.Weights.ToArray(), Nodes.Elements(weights.Value));
        Assert.Equal(node.Age("Weights"), weights.Age);
        Assert.Equal(node.Instance!.GetModificationDate(node.Property("Weights").Index), weights.Date);

        var grid = store.Writes.Single(x => x.Property == "Grid");
        Assert.Equal(new[] { 0f, 0f, 0f, 0f, 0f, 9f }, Nodes.Elements(grid.Value));

        // And nothing more until the next region.
        store.FlushTensors();
        Assert.Equal(2, store.Writes.Count);

        node.FillRow(0, -1f);
        store.FlushTensors();
        Assert.Equal(3, store.Writes.Count);
        Assert.Equal(node.Weights.ToArray(), Nodes.Elements(store.Writes[2].Value));

        store.Destroy();
    }

    [Fact]
    public async Task Regions_AreWrittenWhenTheIntervalHasPassed()
    {
        var store = new RecordingMongoStore { TensorFlushInterval = TimeSpan.FromMilliseconds(40) };
        var node = await Nodes.InAsync(new ForwardingStore(store));
        store.Writes.Clear();

        node.FillRow(1, 5f);
        node.FillRow(2, 6f);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (store.Writes)
                if (store.Writes.Count > 0)
                    break;

            await Task.Delay(10);
        }

        Write write;
        lock (store.Writes)
            write = Assert.Single(store.Writes);

        Assert.Equal(node.Weights.ToArray(), Nodes.Elements(write.Value));
        Assert.Equal(node.Age("Weights"), write.Age);

        store.Destroy();
    }

    [Fact]
    public async Task AWholeValue_ReplacesAPendingWrite()
    {
        var store = new RecordingMongoStore { TensorFlushInterval = TimeSpan.FromHours(1) };
        var node = await Nodes.InAsync(new ForwardingStore(store));
        store.Writes.Clear();

        node.FillRow(1, 5f);
        node.Replace(new Tensor<float>(new[] { 7f }, 1));

        Assert.Single(store.Writes);

        store.FlushTensors();

        Assert.Single(store.Writes);
        Assert.Equal(new[] { 7f }, Nodes.Elements(store.Writes[0].Value));

        store.Destroy();
    }

    [Fact]
    public async Task TheStore_WritesWhatIsPendingWhenItIsDestroyed()
    {
        var store = new RecordingMongoStore { TensorFlushInterval = TimeSpan.FromHours(1) };
        var node = await Nodes.InAsync(new ForwardingStore(store));
        store.Writes.Clear();

        node.FillRow(1, 5f);
        store.Destroy();

        Assert.Equal(node.Weights.ToArray(), Nodes.Elements(Assert.Single(store.Writes).Value));

        // A store that is gone takes no more.
        node.FillRow(2, 6f);
        store.FlushTensors();
        Assert.Single(store.Writes);
    }

    [Fact]
    public async Task AResource_IsWrittenBeforeItGoesAway()
    {
        var store = new RecordingMongoStore { TensorFlushInterval = TimeSpan.FromHours(1) };
        var node = await Nodes.InAsync(new ForwardingStore(store));
        store.Writes.Clear();

        node.FillRow(1, 5f);
        node.Destroy();

        Assert.Equal("Weights", Assert.Single(store.Writes).Property);

        store.Destroy();
    }
}

public class TensorFlushQueueTests
{
    sealed class Harness : IDisposable
    {
        public readonly List<(PropertyDef Property, object Content, ulong? Age)> Writes = new();
        public Action? BeforeSnapshot;
        public Action? BeforeWrite;
        public readonly TensorFlushQueue Queue;

        public Harness()
        {
            Queue = new TensorFlushQueue(
                () => TimeSpan.FromHours(1),
                value =>
                {
                    BeforeSnapshot?.Invoke();
                    return ((Tensor<float>)value).ToArray();
                },
                (resource, property, content, age, date) =>
                {
                    BeforeWrite?.Invoke();
                    Writes.Add((property, content, age));
                });
        }

        public void Dispose() => Queue.Dispose();
    }

    [Fact]
    public async Task APropertyMarkedManyTimes_IsWrittenOnceWithItsAge()
    {
        using var harness = new Harness();
        var node = await Nodes.InAsync(new MemoryStore());
        var weights = node.Property("Weights");

        for (var i = 0; i < 10; i++)
        {
            node.FillRow(i % 3, i);
            harness.Queue.MarkDirty(node, weights);
        }

        Assert.Equal(1, harness.Queue.Pending);

        harness.Queue.Flush();

        var write = Assert.Single(harness.Writes);
        Assert.Same(weights, write.Property);
        Assert.Equal(node.Weights.ToArray(), (float[])write.Content);
        Assert.Equal(node.Age("Weights"), write.Age);
        Assert.Equal(0, harness.Queue.Pending);
    }

    [Fact]
    public async Task ContentOlderThanWhatWasWritten_IsNotWritten()
    {
        using var harness = new Harness();
        var node = await Nodes.InAsync(new MemoryStore());
        var weights = node.Property("Weights");

        node.FillRow(1, 5f);
        harness.Queue.MarkDirty(node, weights);

        // A whole value of a later revision is written between the read of the content and its write.
        var later = node.Age("Weights")!.Value + 1;
        var whole = 0;

        harness.BeforeSnapshot = () => harness.Queue.WriteNow(node, weights, later, () => whole++);

        harness.Queue.Flush();

        Assert.Equal(1, whole);
        Assert.Empty(harness.Writes);

        // Content of that revision is not written again either; later content is.
        harness.BeforeSnapshot = null;
        node.FillRow(1, 6f);
        Assert.Equal(later, node.Age("Weights"));
        harness.Queue.MarkDirty(node, weights);
        harness.Queue.Flush();
        Assert.Empty(harness.Writes);

        node.FillRow(1, 7f);
        harness.Queue.MarkDirty(node, weights);
        harness.Queue.Flush();
        Assert.Single(harness.Writes);
    }

    [Fact]
    public async Task AWriteThatFails_IsTriedAgain()
    {
        using var harness = new Harness();
        var node = await Nodes.InAsync(new MemoryStore());
        var weights = node.Property("Weights");

        node.FillRow(1, 5f);
        harness.Queue.MarkDirty(node, weights);

        harness.BeforeWrite = () => throw new InvalidOperationException("The server is away.");
        harness.Queue.Flush();

        Assert.Empty(harness.Writes);
        Assert.Equal(1, harness.Queue.Pending);

        harness.BeforeWrite = null;
        harness.Queue.Flush();

        Assert.Single(harness.Writes);
        Assert.Equal(0, harness.Queue.Pending);
    }

    [Fact]
    public async Task OneResource_CanBeWrittenByItself()
    {
        using var harness = new Harness();
        var first = await Nodes.InAsync(new MemoryStore());
        var second = await Nodes.InAsync(new MemoryStore());

        first.FillRow(0, 1f);
        second.FillRow(0, 2f);
        harness.Queue.MarkDirty(first, first.Property("Weights"));
        harness.Queue.MarkDirty(second, second.Property("Weights"));

        harness.Queue.Flush(first);

        Assert.Equal(first.Weights.ToArray(), (float[])Assert.Single(harness.Writes).Content);
        Assert.Equal(1, harness.Queue.Pending);
    }
}
