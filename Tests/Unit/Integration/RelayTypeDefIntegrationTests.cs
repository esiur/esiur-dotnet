using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Cryptography;
using Esiur.Stores;

namespace Esiur.Tests.Unit.Integration;

[Resource]
public partial class RelayProbe
{
    [Export] public int Alpha { get; set; }
    [Export] public string? Label { get; set; }

    [Export]
    public int Twice(int value) => value * 2;
}

// Registered at the relay before it relays anything, only to fill its id space.
[Resource] public partial class RelayFillerA { [Export] public int A { get; set; } }
[Resource] public partial class RelayFillerB { [Export] public int B { get; set; } }
[Resource] public partial class RelayFillerC { [Export] public int C { get; set; } }
[Resource] public partial class RelayFillerD { [Export] public int D { get; set; } }
[Resource] public partial class RelayFillerE { [Export] public int E { get; set; } }
[Resource] public partial class RelayFillerF { [Export] public int F { get; set; } }

// docs/typedef-sync.md: TypeDef ids belong to the node that assigns them. A relay that serves a
// resource it attached from another node must name the resource's type by the id its own
// warehouse gave the definition, and serve that id with TypeDefById, or the downstream peer
// resolves whatever class the relay registered under the upstream's id.
[Collection("Integration")]
public class RelayTypeDefIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    static int _relayPort = 15700;

    [Fact]
    public async Task ARelay_ServesARelayedTypeUnderItsOwnId_WhenTheUpstreamIdNamesAnotherClassThere()
    {
        await using var origin = await IntegrationCluster.StartAsync(
            async warehouse => await warehouse.Put("sys/probe", new RelayProbe { Alpha = 7, Label = "origin" }),
            populateClient: warehouse =>
            {
                // The relay's own types take the low ids, so the id the origin gives RelayProbe
                // names one of these at the relay.
                foreach (var type in new[]
                {
                    typeof(RelayFillerA), typeof(RelayFillerB), typeof(RelayFillerC),
                    typeof(RelayFillerD), typeof(RelayFillerE), typeof(RelayFillerF),
                    typeof(MemoryStore), typeof(EpServer),
                })
                    warehouse.GetLocalTypeDefByType(type);
                return Task.CompletedTask;
            }).WaitAsync(Timeout);

        var relayWarehouse = origin.ClientWarehouse;
        var upstreamId = origin.ServerWarehouse.GetLocalTypeDefByType(typeof(RelayProbe))!.Id;

        // The relay attaches the origin's resource itself first.
        var atRelay = (EpResource)await Task.Run(async () => await origin.Connection.Get("sys/probe")).WaitAsync(Timeout);
        var relayed = (RemoteTypeDef)atRelay.Instance.Definition;
        Assert.Equal(upstreamId, relayed.Id);
        Assert.NotEqual(0u, relayed.LocalTypeDefId);

        // The precondition of the bug: the ids differ, and the upstream id names another class here.
        Assert.NotEqual(upstreamId, (ulong)relayed.LocalTypeDefId);
        var sameIdAtRelay = relayWarehouse.GetLocalTypeDefById(upstreamId);
        Assert.NotNull(sameIdAtRelay);
        Assert.NotEqual(relayed.Name, sameIdAtRelay!.Name);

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

        var downstreamWarehouse = new Warehouse();
        EpConnection downstream = null!;
        try
        {
            downstream = await Task.Run(async () => await downstreamWarehouse.Get<EpConnection>(
                $"ep://localhost:{server.Port}",
                new EpConnectionContext
                {
                    AuthenticationMode = AuthenticationMode.None,
                    EncryptionMode = EncryptionMode.None,
                })).WaitAsync(Timeout);

            var viaRelay = (EpResource)await Task.Run(async () =>
                await downstream.Get(origin.Connection.Instance.Name + "/sys/probe")).WaitAsync(Timeout);
            var definition = (RemoteTypeDef)viaRelay.Instance.Definition;

            // The attach reply named the type by the relay's id, TypeDefById at the relay answered
            // with the relayed definition, and the definition it sent carries that id.
            Assert.Equal((ulong)relayed.LocalTypeDefId, definition.Id);
            Assert.Equal(relayed.Name, definition.Name);
            Assert.Equal(relayed.Signature, definition.Signature);
            Assert.Same(relayed, relayWarehouse.GetLocalTypeDefById(definition.Id));

            // The downstream peer reads the origin's values through the right members.
            Assert.True(viaRelay.TryGetPropertyValue(definition.GetPropertyDefByName("Alpha")!.Index, out var alpha));
            Assert.Equal(7, Convert.ToInt32(alpha));
            Assert.True(viaRelay.TryGetPropertyValue(definition.GetPropertyDefByName("Label")!.Index, out var label));
            Assert.Equal("origin", label);

            var twice = await Task.Run(async () =>
                await viaRelay._Invoke(definition.GetFunctionDefByName("Twice")!.Index, new object[] { 21 })).WaitAsync(Timeout);
            Assert.Equal(42, Convert.ToInt32(twice));
        }
        finally
        {
            try { downstream?.Destroy(); } catch { }
            try { server.Destroy(); } catch { }
        }
    }
}
