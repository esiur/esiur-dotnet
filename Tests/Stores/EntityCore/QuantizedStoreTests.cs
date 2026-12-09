using Esiur.Core;
using Esiur.Data;
using Esiur.Resource;
using Esiur.Stores.EntityCore;

namespace Esiur.Tests.EntityCore;

public class QuantizedEntityResource : IResource
{
    public int Id { get; set; }

    [Export]
    public QuantizedTensor? Weights { get; set; }

    public Instance? Instance { get; set; }

    public event DestroyedEvent? OnDestroy;

    public AsyncReply<bool> Handle(ResourceOperation operation, IResourceContext? context = null) => new(true);

    public void Destroy() => OnDestroy?.Invoke(this);
}

// docs/tensor-quantized.md, "Properties, regions, the journal and storage": a well-known record has
// no stored form in this version, and a resource that declares one is refused before anything is
// kept.
public sealed class QuantizedEntityStoreTests
{
    [Fact]
    public async Task AResourceWithAQuantizedTensorProperty_IsRefused()
    {
        var warehouse = new Warehouse();
        await warehouse.Put("database", new EntityStore());

        var resource = new QuantizedEntityResource();
        var exception = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await warehouse.Put("database/node", resource));

        Assert.Equal("Property `Weights` of type Esiur.QuantizedTensor has no stored form.", exception.Message);
        Assert.Null(await warehouse.Get<IResource>("database/node"));
    }
}
