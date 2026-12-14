using Esiur.Core;
using Esiur.Resource;

namespace Esiur.Tests.Unit.Integration;

/// <summary>
/// An attach whose snapshot cannot be taken, because a property getter throws, is answered with
/// an error. The connection stays open and the resource attaches once the getter works again.
/// </summary>
[Collection("Integration")]
public class AttachFailureIntegrationTests
{
    [Fact]
    public async Task ThrowingGetter_FailsTheAttach_AndKeepsTheConnection()
    {
        ThrowingGetterResource? broken = null;
        await using var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            broken = await warehouse.Put("sys/broken", new ThrowingGetterResource { Fail = true });
            await warehouse.Put("sys/working", new RateLimitedResource());
        }).WaitAsync(TimeSpan.FromSeconds(10));

        var exception = await Assert.ThrowsAsync<AsyncException>(async () =>
            await Get(cluster, "sys/broken"));
        Assert.Equal(ErrorType.Exception, exception.Type);
        Assert.Equal(ExceptionCode.GeneralFailure, exception.Code);
        Assert.Contains("Property `Value` of `sys/broken` could not be read.", exception.Message);
        Assert.Contains("The value cannot be read.", exception.Message);
        Assert.DoesNotContain("0x10", exception.Message);

        // Asking again is answered again: nothing of the first attach was left pending.
        await Assert.ThrowsAsync<AsyncException>(async () =>
            await Get(cluster, "sys/broken"));

        // The connection is still usable.
        Assert.NotNull(await Get(cluster, "sys/working"));

        broken!.Fail = false;
        var attached = await Get(cluster, "sys/broken");
        Assert.NotNull(attached);
        Assert.Equal(7, Convert.ToInt32(attached.Instance.GetPropertyValueOrDefault(nameof(ThrowingGetterResource.Value))));
    }

    [Fact]
    public async Task ThrowingGetter_WithCodeOnlyExceptions_NamesThePropertyButNotTheError()
    {
        await using var cluster = await IntegrationCluster.StartAsync(
            async warehouse => await warehouse.Put("sys/broken", new ThrowingGetterResource { Fail = true }),
            serverCreated: server => server.ExceptionLevel = ExceptionLevel.Code)
            .WaitAsync(TimeSpan.FromSeconds(10));

        var exception = await Assert.ThrowsAsync<AsyncException>(async () =>
            await Get(cluster, "sys/broken"));

        Assert.Equal(ExceptionCode.GeneralFailure, exception.Code);
        Assert.Contains("Property `Value` of `sys/broken` could not be read.", exception.Message);
        Assert.DoesNotContain("The value cannot be read.", exception.Message);
        Assert.DoesNotContain("ThrowingGetterResource", exception.Message);
    }

    static Task<IResource> Get(IntegrationCluster cluster, string path)
        => Task.Run(async () => (IResource)await cluster.Connection.Get(path))
            .WaitAsync(TimeSpan.FromSeconds(5));
}

[Resource]
public partial class ThrowingGetterResource
{
    public bool Fail { get; set; }

    [Export]
    public int Value
    {
        get => Fail ? throw new InvalidOperationException("The value cannot be read.") : 7;
        set { }
    }
}
