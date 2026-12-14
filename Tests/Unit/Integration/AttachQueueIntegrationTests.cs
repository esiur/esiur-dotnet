using Esiur.Core;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit.Integration;

/// <summary>
/// Attaches above <c>MaximumPendingAttachmentsPerConnection</c> wait for a slot instead of failing.
/// </summary>
[Collection("Integration")]
public class AttachQueueIntegrationTests
{
    const int Count = 24;

    [Fact]
    public async Task TopLevelFetches_BeyondThePendingLimit_AreQueued()
    {
        await using var cluster = await Start();
        cluster.ClientWarehouse.Configuration.ResourceAttachments.MaximumPendingAttachmentsPerConnection = 2;

        var fetches = Enumerable.Range(0, Count)
            .Select(index => Task.Run(async () => (IResource)await cluster.Connection.Get($"sys/item{index}")))
            .ToArray();

        var resources = await Task.WhenAll(fetches).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.All(resources, Assert.NotNull);
        Assert.Equal(Count, resources.Distinct().Count());
    }

    [Fact]
    public async Task AReplyWithManyReferences_BeyondThePendingLimit_Completes()
    {
        await using var cluster = await Start();
        cluster.ClientWarehouse.Configuration.ResourceAttachments.MaximumPendingAttachmentsPerConnection = 2;

        var directory = (EpResource)await Task.Run(async () => (IResource)await cluster.Connection.Get("sys/directory"))
            .WaitAsync(TimeSpan.FromSeconds(5));

        var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = directory._Invoke(
            directory.Instance.Definition.GetFunctionDefByName(nameof(DirectoryResource.All)).Index,
            Array.Empty<object>());
        reply.Then(result => completion.TrySetResult(result));
        reply.Error(ex => completion.TrySetException(ex));

        var items = Assert.IsAssignableFrom<System.Collections.IEnumerable>(
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Equal(Count, items.Cast<object>().Count(item => item is IResource));
    }

    [Fact]
    public async Task TheAttachedLimit_StillRefuses()
    {
        await using var cluster = await Start();
        cluster.ClientWarehouse.Configuration.ResourceAttachments.MaximumPendingAttachmentsPerConnection = 2;
        cluster.ClientWarehouse.Configuration.ResourceAttachments.MaximumAttachedResourcesPerConnection = 4;

        var fetches = Enumerable.Range(0, Count)
            .Select(index => Task.Run(async () =>
            {
                try
                {
                    await cluster.Connection.Get($"sys/item{index}");
                    return (ExceptionCode?)null;
                }
                catch (AsyncException ex)
                {
                    return ex.Code;
                }
            }))
            .ToArray();

        var outcomes = await Task.WhenAll(fetches).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Contains(outcomes, outcome => outcome == ExceptionCode.AttachmentLimitExceeded);
        Assert.InRange(outcomes.Count(outcome => outcome == null), 1, 4);
    }

    static Task<IntegrationCluster> Start()
        => IntegrationCluster.StartAsync(async warehouse =>
        {
            var items = new List<RateLimitedResource>();
            for (var index = 0; index < Count; index++)
                items.Add(await warehouse.Put($"sys/item{index}", new RateLimitedResource()));

            await warehouse.Put("sys/directory", new DirectoryResource { Items = items.ToArray() });
        }).WaitAsync(TimeSpan.FromSeconds(10));
}

[Resource]
public partial class DirectoryResource
{
    public RateLimitedResource[] Items { get; set; } = Array.Empty<RateLimitedResource>();

    [Export]
    public RateLimitedResource[] All() => Items;
}
