namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;

[Resource]
public partial class QuantizedNode
{
    [Export]
    QuantizedTensor? weights;

    [Export]
    public QuantizedTensor Echo(QuantizedTensor value) => value;
}

// docs/tensor-quantized.md, "Well-known TypeDefs": what a connection does with a definition that
// both ends have built in. The member-boundary checks are in QuantizedBoundaryIntegrationTests.
[Collection("Integration")]
public class QuantizedTensorIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static async Task<(IntegrationCluster Cluster, QuantizedNode Node, EpResource Remote)> StartAsync()
    {
        QuantizedNode? node = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse => node = await warehouse.Put("sys/quantized", new QuantizedNode()))
            .WaitAsync(Timeout);

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/quantized"))
            .WaitAsync(Timeout);

        return (cluster, node!, remote);
    }

    static async Task<object> Await(AsyncReply reply)
        => await Task.Run(async () => await reply).WaitAsync(Timeout);

    static QuantizedTensor PerChannel() => new()
    {
        Blocks = QuantizedTensor.PerAxis(2, 0),
        Scale = new Tensor<float>(new[] { 0.5f, 0.25f }, 2),
        Values = new Tensor<sbyte>(new sbyte[] { 1, -2, 3, -4, 5, -6 }, 2, 3),
    };

    // A request among the packets a side sent: 0x40 or 0x60 with the action.
    static bool IsRequest(byte[] packet, EpPacketRequest action)
        => packet.Length > 0 && packet[0] >> 6 == 1 && (packet[0] & 0x1F) == (byte)action;

    // The id 0xFFFFFFFFFFFFFF01 as a UInt64 TDU writes it.
    static bool NamesTheWellKnownId(byte[] packet)
    {
        var id = BitConverter.GetBytes(WellKnownTypeDefs.QuantizedTensorId);
        for (var i = 0; i + id.Length <= packet.Length; i++)
            if (packet.AsSpan(i, id.Length).SequenceEqual(id))
                return true;
        return false;
    }

    static bool IsTypeDefRequest(byte[] packet)
        => IsRequest(packet, EpPacketRequest.TypeDefById) || IsRequest(packet, EpPacketRequest.TypeDefByResourceId);

    [Fact]
    public async Task TheRemoteDefinition_DeclaresTheBuiltInRecord()
    {
        var cluster = await IntegrationCluster
            .StartAsync(async warehouse => await warehouse.Put("sys/quantized", new QuantizedNode()))
            .WaitAsync(Timeout);
        await using var _ = cluster;

        var sent = TensorCallIntegrationTests.Capture(cluster.Connection);
        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/quantized"))
            .WaitAsync(Timeout);

        var property = Assert.IsType<TruTypeDef>(remote.Instance.Definition.GetPropertyDefByName("Weights").ValueType);
        Assert.Same(WellKnownTypeDefs.QuantizedTensor, property.TypeDef);

        var argument = remote.Instance.Definition.GetFunctionDefByName("Echo").Arguments[0].Type;
        Assert.Same(WellKnownTypeDefs.QuantizedTensor, Assert.IsType<TruTypeDef>(argument).TypeDef);

        // Nothing was fetched for it, and the client's warehouse holds no copy: the one definition
        // asked for is the node's own.
        Assert.Same(WellKnownTypeDefs.QuantizedTensor, cluster.ClientWarehouse.GetLocalTypeDefById(WellKnownTypeDefs.QuantizedTensorId));
        var requests = TensorCallIntegrationTests.Snapshot(sent).Where(IsTypeDefRequest).ToArray();
        Assert.Single(requests);
        Assert.DoesNotContain(requests, NamesTheWellKnownId);
        Assert.DoesNotContain(cluster.ClientWarehouse.GetCachedRemoteTypeDefs(cluster.Connection.RemoteDomain),
            definition => WellKnownTypeDefs.IsWellKnown(definition.Id));
    }

    [Fact]
    public async Task TheRecord_CrossesAsArgumentAndResult()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = remote.Instance.Definition.GetFunctionDefByName("Echo").Index;
        var result = Assert.IsType<QuantizedTensor>(await Await(remote._Invoke(index, new object[] { PerChannel() })));

        Assert.Equal(new uint[] { 1, 0 }, result.Blocks);
        Assert.Equal(new[] { 0.5f, 0.25f }, Assert.IsType<Tensor<float>>(result.Scale).ToArray());
        Assert.Equal(new sbyte[] { 1, -2, 3, -4, 5, -6 }, Assert.IsType<Tensor<sbyte>>(result.Values).ToArray());
        Assert.Equal(new[] { 0.5f, -1f, 1.5f, -1f, 1.25f, -1.5f }, result.Dequantize().ToArray());
    }

    [Fact]
    public async Task AFetchOfAWellKnownId_IsRefusedWithoutARequest()
    {
        var (cluster, _, _) = await StartAsync();
        await using var _ = cluster;

        var sent = TensorCallIntegrationTests.Capture(cluster.Connection);
        var exception = await Assert.ThrowsAnyAsync<AsyncException>(async () =>
            await Task.Run(async () => await cluster.Connection.FetchTypeDef(WellKnownTypeDefs.QuantizedTensorId, null!)).WaitAsync(Timeout));

        AssertFromPeer(exception);

        // Nothing went on the wire: a request round trip would end the same way, so the packets
        // are what tells the two apart.
        await Task.Delay(100);
        Assert.DoesNotContain(TensorCallIntegrationTests.Snapshot(sent), IsTypeDefRequest);
    }

    const string FromPeer = "TypeDef 18446744073709551361 is well-known and is never taken from a peer.";

    static void AssertFromPeer(AsyncException exception)
    {
        Assert.Equal(ErrorType.Management, exception.Type);
        Assert.Equal(ExceptionCode.ParseError, exception.Code);
        Assert.Equal(FromPeer, exception.Message);
    }

    // ---- a peer's copy of a well-known definition is never taken --------------------------------

    // The legacy form of a definition: the kind, the id little-endian, the name.
    static byte[] LegacyPayload(ulong id)
    {
        var name = System.Text.Encoding.UTF8.GetBytes("Peer.Copy");
        return new byte[] { (byte)TypeDefKind.Record }.Concat(BitConverter.GetBytes(id))
            .Concat(new[] { (byte)name.Length }).Concat(name).Concat(new byte[16]).ToArray();
    }

    [Fact]
    public async Task APayloadWithAWellKnownId_IsRefusedByTheParser()
    {
        var (cluster, _, _) = await StartAsync();
        await using var _ = cluster;

        // The TypeDefById answer of the fixed definition, as a peer could send it back.
        var answer = WellKnownTypeDefs.GetInfo(WellKnownTypeDefs.QuantizedTensorId);
        AssertFromPeer(await Assert.ThrowsAnyAsync<AsyncException>(async () => await Task.Run(async () =>
            await RemoteTypeDef.Parse(new RemoteTypeDef(), cluster.Connection.RemoteDomain, answer, cluster.Connection, null!))
            .WaitAsync(Timeout)));

        AssertFromPeer(await Assert.ThrowsAnyAsync<AsyncException>(async () => await Task.Run(async () =>
            await RemoteTypeDef.Parse(new RemoteTypeDef(), cluster.Connection.RemoteDomain,
                LegacyPayload(WellKnownTypeDefs.QuantizedTensorId), cluster.Connection, null!))
            .WaitAsync(Timeout)));

        // The id is read from the payload before anything else is.
        Assert.True(EpConnection.TryReadTypeDefPayloadId(answer, cluster.ClientWarehouse, out var id));
        Assert.Equal(WellKnownTypeDefs.QuantizedTensorId, id);
        Assert.True(EpConnection.TryReadTypeDefPayloadId(LegacyPayload(7), cluster.ClientWarehouse, out id));
        Assert.Equal(7ul, id);
        Assert.False(EpConnection.TryReadTypeDefPayloadId(new byte[] { 0x91, 0x01 }, cluster.ClientWarehouse, out var unread));
        Assert.Equal(0ul, unread);
    }

    [Fact]
    public async Task ALinkTypeDefsReply_SkipsAPeersCopy_AndKeepsTheRest()
    {
        var (cluster, _, _) = await StartAsync();
        await using var _ = cluster;

        // The node never sends one; a forged reply holds the fixed definition beside the node's own.
        var own = cluster.ServerWarehouse.GetLocalTypeDefByType(typeof(QuantizedNode))!
            .Compose(cluster.Server.Connections.First());
        var answer = WellKnownTypeDefs.GetInfo(WellKnownTypeDefs.QuantizedTensorId);

        var definitions = await Task.Run(async () =>
            await cluster.Connection.ReadLinkDefinitions(new object[] { answer, own })).WaitAsync(Timeout);

        var definition = Assert.Single(definitions);
        Assert.EndsWith(nameof(QuantizedNode), definition.Name);
        Assert.Same(WellKnownTypeDefs.QuantizedTensor,
            Assert.IsType<TruTypeDef>(definition.GetPropertyDefByName("Weights").ValueType).TypeDef);

        // And the node leaves it out of its own answer.
        var linked = await Task.Run(async () => await cluster.Connection.GetLinkDefinitions("sys/quantized")).WaitAsync(Timeout);
        Assert.DoesNotContain(linked, x => WellKnownTypeDefs.IsWellKnown(x.Id) || x.Name == WellKnownTypeDefs.QuantizedTensorName);
    }

    [Fact]
    public async Task ASyncAnswer_TurnsAWellKnownMoveOrUpdate_IntoARemoval()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var _ = cluster;

        var domain = cluster.Connection.RemoteDomain;
        var server = cluster.Server.Connections.First();
        var nodeId = remote.Instance.Definition.Id;

        async Task<RemoteTypeDef> Cache(Type type)
        {
            var definition = new RemoteTypeDef();
            await Task.Run(async () => await RemoteTypeDef.Parse(definition, domain,
                cluster.ServerWarehouse.GetLocalTypeDefByType(type)!.Compose(server), cluster.Connection, null!))
                .WaitAsync(Timeout);
            return definition;
        }

        // A definition no answer below names: the rest of the cache is kept.
        var kept = await Cache(typeof(QuantizedBoundaryNode));
        var answer = WellKnownTypeDefs.GetInfo(WellKnownTypeDefs.QuantizedTensorId);

        foreach (var (info, removesNode) in new (TypeDefSyncInfo, bool)[]
        {
            // An update whose payload carries a well-known id.
            (new() { Updated = new() { new() { OldId = nodeId, NewId = nodeId + 1000, Definition = answer } } }, true),
            // An update to a well-known id.
            (new() { Updated = new() { new() { OldId = nodeId, NewId = WellKnownTypeDefs.QuantizedTensorId, Definition = answer } } }, true),
            // An update whose payload is not readable.
            (new() { Updated = new() { new() { OldId = nodeId, NewId = nodeId + 1000, Definition = new byte[] { 0x91 } } } }, true),
            // A move to a well-known id.
            (new() { Moved = new() { new() { OldId = nodeId, NewId = WellKnownTypeDefs.QuantizedTensorId } } }, true),
            // A move from one: there is nothing under it to remove.
            (new() { Moved = new() { new() { OldId = WellKnownTypeDefs.QuantizedTensorId, NewId = nodeId } } }, false),
        })
        {
            if (!cluster.ClientWarehouse.GetCachedRemoteTypeDefs(domain).Any(x => x.Id == nodeId))
                await Cache(typeof(QuantizedNode));
            var requested = cluster.ClientWarehouse.GetCachedRemoteTypeDefs(domain);
            Assert.Contains(requested, x => x.Id == nodeId);

            // Applied, not failed: a failure would drop the whole cache of the domain.
            Assert.True(await Task.Run(async () => await cluster.Connection.ApplyTypeDefSync(requested, info)).WaitAsync(Timeout));

            var after = cluster.ClientWarehouse.GetCachedRemoteTypeDefs(domain);
            Assert.DoesNotContain(after, x => WellKnownTypeDefs.IsWellKnown(x.Id));
            Assert.Contains(kept, after);
            Assert.Equal(!removesNode, after.Any(x => x.Id == nodeId));
        }
    }

    [Fact]
    public async Task ASyncRequest_ForAWellKnownId_IsAnsweredAsRemoved()
    {
        var (cluster, _, _) = await StartAsync();
        await using var _ = cluster;

        var entry = IndexedStructureCodec.ToMap(new TypeDefCacheEntry
        {
            Id = WellKnownTypeDefs.QuantizedTensorId,
            Name = WellKnownTypeDefs.QuantizedTensorName,
            Kind = TypeDefKind.Record,
            Version = 1,
            Signature = WellKnownTypeDefs.QuantizedTensor.Signature,
        });

        var result = await Await(cluster.Connection.SendRequest(EpPacketRequest.SyncTypeDefs, new object[] { new object[] { entry } }));
        var info = Codec.ParseIndexedType<TypeDefSyncInfo>(result);

        Assert.Equal(new[] { WellKnownTypeDefs.QuantizedTensorId }, info.Removed);
        Assert.Empty(info.Moved ?? new());
        Assert.Empty(info.Updated ?? new());
    }

    [Fact]
    public async Task TypeDefById_AnswersTheFixedBytes()
    {
        var (cluster, _, _) = await StartAsync();
        await using var _ = cluster;

        var answer = Assert.IsType<byte[]>(await Await(
            cluster.Connection.SendRequest(EpPacketRequest.TypeDefById, WellKnownTypeDefs.QuantizedTensorId)));

        Assert.Equal(WellKnownTypeDefs.GetInfo(WellKnownTypeDefs.QuantizedTensorId), answer);
    }
}
