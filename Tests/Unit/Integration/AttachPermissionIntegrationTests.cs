using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Permissions;

namespace Esiur.Tests.Unit.Integration;

/// <summary>
/// An attach applies the <c>GetProperty</c> ruling per property, as property notifications do: a
/// property the session may not read is sent as null, and its getter does not run.
/// </summary>
[Collection("Integration")]
public class AttachPermissionIntegrationTests
{
    [Fact]
    public async Task Attach_SendsADeniedPropertyAsNull_WithoutReadingIt()
    {
        await using var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            var permissions = new HiddenPropertyPermissions();
            warehouse.RegisterManager(permissions);
            var resource = await warehouse.Put("sys/guarded", new GuardedResource());
            resource.Instance!.Managers.Add(permissions);
        }).WaitAsync(TimeSpan.FromSeconds(10));

        var remote = await Task.Run(async () => (IResource)await cluster.Connection.Get("sys/guarded"))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("visible", remote.Instance.GetPropertyValueOrDefault(nameof(GuardedResource.Visible)));
        Assert.Null(remote.Instance.GetPropertyValueOrDefault(nameof(GuardedResource.Secret)));
        Assert.Equal(0UL, remote.Instance.GetAge(
            remote.Instance.Definition.GetPropertyDefByName(nameof(GuardedResource.Secret)).Index));
    }

    sealed class HiddenPropertyPermissions : IPermissionsManager
    {
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(
            IResource resource,
            Session session,
            ActionType action,
            MemberDef member,
            object inquirer = null!)
        {
            if (action == ActionType.Attach)
                return Ruling.Allowed;
            if (action == ActionType.GetProperty)
                return member?.Name == nameof(GuardedResource.Secret) ? Ruling.Denied : Ruling.Allowed;
            return Ruling.DontCare;
        }

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }
}

[Resource]
public partial class GuardedResource
{
    [Export]
    public string Visible { get; set; } = "visible";

    // Throws if read: a denied property must not be read at all.
    [Export]
    public string Secret
    {
        get => throw new InvalidOperationException("A denied property was read.");
        set { }
    }
}
