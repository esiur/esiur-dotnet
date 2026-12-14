using Esiur.Resource;
using Esiur.Stores;

namespace Esiur.Tests.Unit;

/// <summary>
/// <see cref="Instance.Link"/> is the store's <see cref="IStore.Link(IResource)"/>, which starts
/// with the store's name, and <see cref="Warehouse.Get{T}(string, IResourceContext)"/> resolves it.
/// </summary>
public sealed class ResourceLinkTests
{
    [Fact]
    public async Task MemoryStoreLink_StartsWithStoreName_AndResolves()
    {
        var warehouse = new Warehouse();
        await warehouse.Put("sys", new MemoryStore());
        var resource = await warehouse.Put("sys/folder/item", new Esiur.Resource.Resource());

        Assert.Equal("sys/folder/item", resource.Instance.Link);
        Assert.Same(resource, await warehouse.Get<IResource>(resource.Instance.Link));
    }

    [Fact]
    public async Task TemporaryStoreLink_StartsWithStoreName_AndResolves()
    {
        var warehouse = new Warehouse();
        var store = await warehouse.Put("tmp", new TemporaryStore());
        var resource = await warehouse.Put("tmp/item", new Esiur.Resource.Resource());

        Assert.Equal($"tmp/{resource.Instance.Id}", resource.Instance.Link);
        Assert.Same(resource, await warehouse.Get<IResource>(resource.Instance.Link));
        Assert.Same(resource, await warehouse.Get<IResource>("tmp/item"));
        GC.KeepAlive(store);
    }

    [Fact]
    public async Task MemoryStoreChildren_AreFoundByPathBelowTheStore()
    {
        var warehouse = new Warehouse();
        var store = await warehouse.Put("sys", new MemoryStore());
        var child = await warehouse.Put("sys/child", new Esiur.Resource.Resource());
        await warehouse.Put("sys/child/grandchild", new Esiur.Resource.Resource());

        var children = await store.Instance.Children<IResource>();

        Assert.Equal(new IResource[] { child }, children);
    }

    [Fact]
    public async Task StoreLink_IsItsName()
    {
        var warehouse = new Warehouse();
        var store = await warehouse.Put("sys", new MemoryStore());

        Assert.Equal("sys", store.Instance.Link);
        Assert.Same(store, await warehouse.Get<IResource>(store.Instance.Link));
    }
}
