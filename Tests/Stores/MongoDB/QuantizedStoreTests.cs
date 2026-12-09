using Esiur.Core;
using Esiur.Data;
using Esiur.Resource;

namespace Esiur.Tests.MongoDB;

public class QuantizedNode : IResource
{
    [Export]
    public QuantizedTensor? Weights { get; set; }

    [Export]
    public int Level { get; set; }

    public Instance? Instance { get; set; }

    public event DestroyedEvent? OnDestroy;

    public AsyncReply<bool> Handle(ResourceOperation operation, IResourceContext? context = null) => new(true);

    public void Destroy() => OnDestroy?.Invoke(this);
}

// docs/tensor-quantized.md, "Properties, regions, the journal and storage": a well-known record has
// no stored form in this version, and a resource that declares one is refused before anything is
// written.
[Collection("Console")]
public class MongoDBStoreQuantizedTests
{
    [Fact]
    public async Task AResourceWithAQuantizedTensorProperty_IsRefused()
    {
        var store = new RecordingMongoStore();
        var warehouse = new Warehouse();
        await warehouse.Put("sys", store);

        var output = new StringWriter();
        var console = Console.Out;
        Console.SetOut(output);
        try
        {
            // The store logs the refusal and answers false; the warehouse then refuses the put.
            var exception = await Assert.ThrowsAnyAsync<Exception>(async () =>
                await warehouse.Put("sys/node", new QuantizedNode()));
            Assert.Equal("Store failed to put the resource.", exception.Message);
        }
        finally
        {
            Console.SetOut(console);
        }

        Assert.Contains(
            "System.NotSupportedException: Property `Weights` of type Esiur.QuantizedTensor has no stored form.",
            output.ToString());
        Assert.Empty(store.Writes);

        store.Destroy();
    }
}
