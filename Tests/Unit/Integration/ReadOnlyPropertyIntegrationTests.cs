using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Cryptography;
using Esiur.Security.Permissions;
using Esiur.Stores;

namespace Esiur.Tests.Unit.Integration;

[Resource]
public partial class ReadOnlyNode
{
    [Export] public int Writable { get; set; } = 1;
    [Export, ReadOnly] public int Attributed { get; set; } = 1;
    [Export(PropertyPermission.Read)] public int ReadPermission { get; set; } = 1;
    [Export] public int PrivateSetter { get; private set; } = 1;
    [Export] public int ProtectedSetter { get; protected set; } = 1;
    [Export] public int InternalSetter { get; internal set; } = 1;
    [Export] public int InitSetter { get; init; } = 1;
    [Export] public int GetterOnly => 1;

    // Written by a peer: the author says so, or exports a property that is private as a whole.
    [Export(PropertyPermission.Write)] public int WritePermission { get; set; } = 1;
    [Export(PropertyPermission.ReadWrite)] public int DeclaredWritable { get; private set; } = 1;
    [Export] int PrivateProperty { get; set; } = 1;

    // Generated properties carry the attributes of their fields.
    [Export, ReadOnly] int carried = 1;

    [Export, ReadOnly] public Tensor<float> Plain { get; set; } = new Tensor<float>(2, 2);

    // Region writable as well, which the definition does not refuse.
    [Export(PropertyPermission.Read), RegionWritable] public Tensor<float> Regions { get; set; } = new Tensor<float>(2, 2);
    [Export, RegionWritable] public Tensor<float> PrivateRegions { get; private set; } = new Tensor<float>(2, 2);
    [Export, RegionWritable] public Tensor<float> WritableRegions { get; set; } = new Tensor<float>(2, 2);

    public int PeekPrivateProperty => PrivateProperty;

    public void SetAll(int value)
    {
        Attributed = ReadPermission = PrivateSetter = ProtectedSetter = InternalSetter = value;
        Carried = value;
    }
}

[Resource]
public partial class OverridableNode
{
    [Export] public virtual int Attributed { get; set; } = 1;
    [Export] public virtual int ReadPermission { get; set; } = 1;
    [Export] public virtual int GetterOnly { get; set; } = 1;
}

[Resource]
public partial class OverridingNode : OverridableNode
{
    [Export, ReadOnly] public override int Attributed { get; set; } = 1;
    [Export(PropertyPermission.Read)] public override int ReadPermission { get; set; } = 1;
    [Export] public override int GetterOnly => base.GetterOnly;
}

// A peer cannot write a property its node declares read-only, whole or by a region.
[Collection("Integration")]
public class ReadOnlyPropertyIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    static int _relayPort = 15800;

    sealed class AllowPropertySetPermissions : IPermissionsManager
    {
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(
            IResource resource,
            Session session,
            ActionType action,
            MemberDef member,
            object inquirer = null!)
            => action == ActionType.SetProperty ? Ruling.Allowed : Ruling.DontCare;

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }

    sealed class DenyPropertySetPermissions : IPermissionsManager
    {
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(
            IResource resource,
            Session session,
            ActionType action,
            MemberDef member,
            object inquirer = null!)
            => action == ActionType.SetProperty ? Ruling.Denied : Ruling.DontCare;

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }

    static async Task<(IntegrationCluster Cluster, ReadOnlyNode Node)> StartClusterAsync(IPermissionsManager? permissions = null)
    {
        ReadOnlyNode? node = null;
        permissions ??= new AllowPropertySetPermissions();

        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            warehouse.RegisterManager(permissions);
            node = await warehouse.Put("sys/node", new ReadOnlyNode());
            node.Instance!.Managers.Add(permissions);
        }).WaitAsync(Timeout);

        return (cluster, node!);
    }

    static async Task<EpResource> AttachAsync(EpConnection connection, string path = "sys/node")
        => (EpResource)await Task.Run(async () => await connection.Get(path)).WaitAsync(Timeout);

    static ushort IndexOf(EpResource remote, string name)
        => remote.Instance.Definition.GetPropertyDefByName(name)!.Index;

    static Task Write(EpResource remote, string name, object value)
        => Task.Run(async () => await remote.SetResourcePropertyAsync(IndexOf(remote, name), value)).WaitAsync(Timeout);

    static Task WriteRegion(EpResource remote, string name)
        => Task.Run(async () => await remote.SetRegion(name, new[] { 0, 0 }, new Tensor<float>(new float[] { 9 }, 1, 1)))
            .WaitAsync(Timeout);

    static async Task AssertReadOnly(Func<Task> write)
    {
        var error = await Assert.ThrowsAsync<AsyncException>(write);
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ReadOnlyProperty, error.Code);
    }

    static object? ValueOf(ReadOnlyNode node, string name)
        => typeof(ReadOnlyNode).GetProperty(name)!.GetValue(node);

    [Theory]
    [InlineData("Attributed")]
    [InlineData("ReadPermission")]
    [InlineData("PrivateSetter")]
    [InlineData("ProtectedSetter")]
    [InlineData("InternalSetter")]
    [InlineData("InitSetter")]
    [InlineData("GetterOnly")]
    [InlineData("Carried")]
    public async Task APeer_CannotWriteAReadOnlyProperty(string name)
    {
        var (cluster, node) = await StartClusterAsync();
        await using var _ = cluster;
        var remote = await AttachAsync(cluster.Connection);

        await AssertReadOnly(() => Write(remote, name, 9));
        Assert.Equal(1, ValueOf(node, name));

        // And the definition the peer received says so.
        Assert.True(remote.Instance.Definition.GetPropertyDefByName(name)!.ReadOnly);
    }

    [Theory]
    [InlineData("Plain")]
    [InlineData("Regions")]
    [InlineData("PrivateRegions")]
    public async Task APeer_CannotWriteARegionOfAReadOnlyProperty(string name)
    {
        var (cluster, node) = await StartClusterAsync();
        await using var _ = cluster;
        var remote = await AttachAsync(cluster.Connection);
        var before = (Tensor<float>)ValueOf(node, name)!;

        await AssertReadOnly(() => WriteRegion(remote, name));
        Assert.Equal(0f, before[0, 0]);

        await AssertReadOnly(() => Write(remote, name, new Tensor<float>(2, 2)));
        Assert.Same(before, ValueOf(node, name));
    }

    [Theory]
    [InlineData("Writable")]
    [InlineData("WritePermission")]
    [InlineData("DeclaredWritable")]
    public async Task APeer_WritesAWritableProperty(string name)
    {
        var (cluster, node) = await StartClusterAsync();
        await using var _ = cluster;
        var remote = await AttachAsync(cluster.Connection);

        Assert.False(remote.Instance.Definition.GetPropertyDefByName(name)!.ReadOnly);
        await Write(remote, name, 9);
        Assert.Equal(9, ValueOf(node, name));
    }

    [Fact]
    public async Task APeer_WritesAnExportedPrivatePropertyAndARegionOfAWritableOne()
    {
        var (cluster, node) = await StartClusterAsync();
        await using var _ = cluster;
        var remote = await AttachAsync(cluster.Connection);

        await Write(remote, "PrivateProperty", 9);
        Assert.Equal(9, node.PeekPrivateProperty);

        await WriteRegion(remote, "WritableRegions");
        Assert.Equal(9f, node.WritableRegions[0, 0]);
    }

    [Fact]
    public async Task APeer_CannotWriteAPropertyAnOverrideDeclaresReadOnly()
    {
        OverridingNode? node = null;
        OverridableNode? parent = null;

        await using var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            var permissions = new AllowPropertySetPermissions();
            warehouse.RegisterManager(permissions);
            node = await warehouse.Put("sys/node", new OverridingNode());
            node.Instance!.Managers.Add(permissions);
            parent = await warehouse.Put("sys/parent", new OverridableNode());
            parent.Instance!.Managers.Add(permissions);
        }).WaitAsync(Timeout);

        var remote = await AttachAsync(cluster.Connection);
        await AssertReadOnly(() => Write(remote, "Attributed", 9));
        await AssertReadOnly(() => Write(remote, "ReadPermission", 9));
        Assert.Equal(1, node!.Attributed);
        Assert.Equal(1, node.ReadPermission);

        // An override that leaves the setter out declares nothing.
        await Write(remote, "GetterOnly", 9);
        Assert.Equal(9, node.GetterOnly);

        // Nor does the override reach the type it overrides.
        await Write(await AttachAsync(cluster.Connection, "sys/parent"), "Attributed", 9);
        Assert.Equal(9, parent!.Attributed);
    }

    [Fact]
    public async Task ADeniedPeer_IsToldOfThePermissionFirst()
    {
        var (cluster, node) = await StartClusterAsync(new DenyPropertySetPermissions());
        await using var _ = cluster;
        var remote = await AttachAsync(cluster.Connection);

        var error = await Assert.ThrowsAsync<AsyncException>(() => Write(remote, "Attributed", 9));
        Assert.Equal(ExceptionCode.SetPropertyDenied, error.Code);
        Assert.Equal(1, node.Attributed);
    }

    [Fact]
    public async Task LocalCodeAndAStore_StillSetAReadOnlyProperty()
    {
        var (cluster, node) = await StartClusterAsync();
        await using var _ = cluster;
        var remote = await AttachAsync(cluster.Connection);

        node.SetAll(5);
        Assert.Equal(5, node.Attributed);
        Assert.Equal(5, node.PrivateSetter);

        // A peer is told of a local change.
        var deadline = DateTime.UtcNow + Timeout;
        object? seen = null;
        while (DateTime.UtcNow < deadline)
        {
            remote.TryGetPropertyValue(IndexOf(remote, "Carried"), out seen);
            if (Convert.ToInt32(seen) == 5)
                break;
            await Task.Delay(20);
        }
        Assert.Equal(5, Convert.ToInt32(seen));

        // What a store does with the value it kept.
        foreach (var name in new[] { "Attributed", "ReadPermission", "PrivateSetter", "ProtectedSetter", "InternalSetter", "Carried" })
        {
            Assert.True(node.Instance!.LoadProperty(name, 1, DateTime.UtcNow, 7));
            Assert.Equal(7, ValueOf(node, name));
        }
    }

    [Fact]
    public async Task ARelay_RefusesAReadOnlyPropertyItselfAndForwardsAWritableOne()
    {
        var (origin, node) = await StartClusterAsync();
        await using var _ = origin;

        var relayWarehouse = origin.ClientWarehouse;
        var permissions = new AllowPropertySetPermissions();
        relayWarehouse.RegisterManager(permissions);

        var atRelay = await AttachAsync(origin.Connection);
        atRelay.Instance.Managers.Add(permissions);

        await relayWarehouse.Put("sys", new MemoryStore());
        EpServer server = null!;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                server = await relayWarehouse.Put("sys/server" + attempt, new EpServer
                {
                    Port = (ushort)Interlocked.Increment(ref _relayPort),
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

        EpConnection downstream = null!;
        try
        {
            downstream = await Task.Run(async () => await new Warehouse().Get<EpConnection>(
                $"ep://localhost:{server.Port}",
                new EpConnectionContext
                {
                    AuthenticationMode = AuthenticationMode.None,
                    EncryptionMode = EncryptionMode.None,
                })).WaitAsync(Timeout);

            var viaRelay = await AttachAsync(downstream, origin.Connection.Instance.Name + "/sys/node");

            await AssertReadOnly(() => Write(viaRelay, "Attributed", 9));
            await AssertReadOnly(() => WriteRegion(viaRelay, "Regions"));
            Assert.Equal(1, node.Attributed);
            Assert.Equal(0f, node.Regions[0, 0]);

            await Write(viaRelay, "Writable", 9);
            Assert.Equal(9, node.Writable);
            await WriteRegion(viaRelay, "WritableRegions");
            Assert.Equal(9f, node.WritableRegions[0, 0]);

            // The relay goes by the definition it holds: the origin would take these.
            foreach (var name in new[] { "Writable", "WritableRegions" })
                atRelay.Instance.Definition.GetPropertyDefByName(name)!.ReadOnly = true;

            await AssertReadOnly(() => Write(viaRelay, "Writable", 11));
            await AssertReadOnly(() => WriteRegion(viaRelay, "WritableRegions"));
            Assert.Equal(9, node.Writable);
        }
        finally
        {
            try { downstream?.Destroy(); } catch { }
            try { server.Destroy(); } catch { }
        }
    }
}
