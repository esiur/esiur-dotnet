namespace Esiur.Tests.Unit.Integration;

using System.Reflection;
using System.Text.Json;
using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;

[Resource]
public partial class LeaseScriptProbe
{
    int calls;

    public int Calls => Volatile.Read(ref calls);

    [Export]
    public double Take(Tensor<float> x)
    {
        Interlocked.Increment(ref calls);
        return x.Shape[0];
    }
}

// The leaseScripts and leaseChoices sections of tensor-v1.json (docs/tensor-arguments.md,
// "Conformance") replayed against live connections over loopback TCP.
//
// A script is the packets a side receives from its peer, in order, with the outcome it expects.
// The peer is made inert to requests, so that only the script answers; its packets are written to
// the socket as they are. An owner and a node are the side that accepted the connection (odd ids),
// a caller the side that opened it (even ids). A node script calls function 0 of resource 7 with
// callback 5; a caller script makes that call itself, with every tensor leased.
//
// A choice is a call the client composes against the limits the node advertised at the handshake:
// the tensors it leases are the ones the choice names.
[Collection("Integration")]
public class LeaseScriptIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static readonly JsonElement Fixture = JsonDocument.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "ConformanceFixtures", "tensor-v1.json"))).RootElement;

    static JsonElement Entry(string section, string name)
        => Fixture.GetProperty(section).EnumerateArray().Single(entry => entry.GetProperty("name").GetString() == name);

    public static IEnumerable<object[]> Names(string section)
        => Fixture.GetProperty(section).EnumerateArray().Select(entry => new object[] { entry.GetProperty("name").GetString()! });

    static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    static T Field<T>(EpConnection connection, string name)
        => (T)typeof(EpConnection).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;

    static void SetField(EpConnection connection, string name, object value)
        => typeof(EpConnection).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(connection, value);

    /// <summary>A reply the side waits for under <paramref name="callbackId"/>, as if it had sent the request.</summary>
    static AsyncReply ExpectReply(EpConnection connection, uint callbackId)
    {
        var reply = new AsyncReply();
        Field<KeyList<uint, AsyncReply>>(connection, "_requests").Add(callbackId, reply);
        return reply;
    }

    static uint CallbackOf(byte[] packet) => BitConverter.ToUInt32(packet, 1);

    /// <summary>A float tensor of <paramref name="shape"/> whose element i is i + 0.5, as the owner's leases of the scripts.</summary>
    static Tensor<float> OwnerTensor(int[] shape)
    {
        var length = shape.Aggregate(1, (total, size) => total * size);
        return new Tensor<float>(Enumerable.Range(0, length).Select(i => i + 0.5f).ToArray(), shape);
    }

    static async Task<(IntegrationCluster Cluster, LeaseScriptProbe Probe, EpConnection Server)> StartPair(
        Action<WarehouseConfiguration>? server = null)
    {
        LeaseScriptProbe? probe = null;

        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            server?.Invoke(warehouse.Configuration);

            // The scripts call resource 7.
            typeof(Warehouse).GetField("_resourceCounter", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(warehouse, 6);
            probe = await warehouse.Put("sys/probe", new LeaseScriptProbe());
        }).WaitAsync(Timeout);

        Assert.Equal(7u, probe!.Instance!.Id);

        await TensorCallIntegrationTests.WaitUntil(() => cluster.Server.Connections.Count == 1
            && cluster.Server.Connections.First().IsLeaseSessionOpen
            && cluster.Connection.IsLeaseSessionOpen, "the node's end");

        return (cluster, probe, cluster.Server.Connections.First());
    }

    [Fact]
    public void EveryScriptAndChoice_IsReplayed()
    {
        Assert.Equal(15, Names("leaseScripts").Count());
        Assert.Equal(21, Names("leaseChoices").Count());
    }

    [Theory]
    [MemberData(nameof(Names), "leaseScripts")]
    public async Task LeaseScript(string name)
    {
        var script = Entry("leaseScripts", name);
        var side = script.GetProperty("side").GetString();
        var opened = script.GetProperty("opened").GetBoolean();

        var (cluster, probe, server) = await StartPair();
        await using var __ = cluster;

        var self = opened ? cluster.Connection : server;
        var peer = opened ? server : cluster.Connection;

        // Only the script answers the side's requests.
        SetField(peer, "_rateControlBlocked", 1);

        var limits = script.GetProperty("limits");
        var parser = cluster.ServerWarehouse.Configuration.Parser;
        if (limits.GetProperty("maximumAllocationSize").GetInt64() > 0)
            parser.MaximumAllocationSize = limits.GetProperty("maximumAllocationSize").GetUInt32();
        if (limits.GetProperty("maximumPacketSize").GetInt64() > 0)
            parser.MaximumPacketSize = limits.GetProperty("maximumPacketSize").GetUInt32();

        var leases = script.GetProperty("leases").EnumerateArray().ToArray();
        foreach (var lease in leases)
        {
            Assert.Equal("float32", lease.GetProperty("dtype").GetString());
            var id = lease.GetProperty("leaseId").GetUInt32();
            self.LeaseTables.NextId = id;
            // A ragged lease (docs/tensor-ragged.md, "Leases"): a shape with "~" and its offsets.
            if (lease.TryGetProperty("offsets", out var offsets))
            {
                var raggedShape = lease.GetProperty("shape").EnumerateArray()
                    .Select(size => size.ValueKind == JsonValueKind.String ? RaggedTensor.RaggedSize : size.GetInt32())
                    .ToArray();
                var offsetLists = offsets.EnumerateArray()
                    .Select(list => list.EnumerateArray().Select(x => x.GetUInt32()).ToArray())
                    .ToArray();
                var valuesShape = RaggedTensor.CheckParts(RaggedTensor.DescriptorOf(TruIdentifier.Float32, raggedShape), offsetLists);
                var ragged = new RaggedTensor<float>(raggedShape, offsetLists, new Tensor<float>(valuesShape));
                Assert.Equal(id, self.LeaseTables.RegisterOwnedLease(ragged, LeaseOwnership.Result));
                continue;
            }

            var shape = lease.GetProperty("shape").EnumerateArray().Select(size => size.GetInt32()).ToArray();
            Assert.Equal(id, self.LeaseTables.RegisterOwnedLease(OwnerTensor(shape), LeaseOwnership.Result));
        }

        var sent = TensorCallIntegrationTests.Capture(self);
        var steps = script.GetProperty("steps").EnumerateArray().ToArray();
        var expected = script.GetProperty("expect");
        var kind = expected.GetProperty("kind").GetString();

        var lastPeerRequest = steps
            .Where(step => step.GetProperty("from").GetString() == "peer")
            .Select(step => Convert.FromHexString(step.GetProperty("packet").GetString()!))
            .LastOrDefault(packet => packet[0] >> 6 == 1);

        AsyncReply? reply = kind == "error" && expected.GetProperty("on").GetString() == "reply"
            ? ExpectReply(peer, CallbackOf(lastPeerRequest!))
            : null;
        AsyncReply? call = null;
        Tensor<float>? argument = null;

        // A node script's call is answered under callback 5; its first read uses callback 1.
        if (side == "node")
        {
            call = ExpectReply(peer, 5);
            SetField(self, "_callbackCounter", 0);
        }

        byte[][] Sent()
        {
            lock (sent)
                return sent.ToArray();
        }

        var compared = 0;
        for (var i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            var packet = step.GetProperty("packet").GetString()!;

            if (step.GetProperty("from").GetString() == "self")
            {
                if (side == "caller" && i == 0)
                {
                    // The caller's call: function 0 of resource 7, callback 5, its tensor leased.
                    SetField(self, "_callbackCounter", 4);
                    self.InlineTensorLimit = 1;
                    argument = new Tensor<float>(2, 3);
                    call = self.SendInvoke(7, 0, new object[] { argument });
                }

                var index = compared;
                await TensorCallIntegrationTests.WaitUntil(() => Sent().Length > index, $"the side to send step {i}");
                Assert.Equal(packet, Hex(Sent()[compared]));
                compared++;
            }
            else
            {
                peer.Send(Convert.FromHexString(packet));
                await Task.Delay(20);
            }
        }

        switch (kind)
        {
            case "error":
            {
                var error = await TensorCallIntegrationTests.Failure(
                    expected.GetProperty("on").GetString() == "reply" ? reply! : call!);
                Assert.Equal(expected.GetProperty("errorType").GetString() == "Management"
                    ? ErrorType.Management
                    : ErrorType.Exception, error.Type);
                Assert.Equal(expected.GetProperty("code").GetInt32(), (int)error.Code);

                var message = expected.GetProperty("message");
                if (message.ValueKind != JsonValueKind.Null)
                    Assert.Equal(message.GetString(), error.Message);

                if (side == "node")
                    Assert.Equal(0, probe.Calls);
                break;
            }
            case "reply":
            {
                var index = compared;
                await TensorCallIntegrationTests.WaitUntil(() => Sent().Length > index, "the reply");
                Assert.Equal(expected.GetProperty("packet").GetString(), Hex(Sent()[compared]));
                break;
            }
            case "ownTensor":
                Assert.Same(argument, await TensorCallIntegrationTests.Await(call!));
                Assert.Equal(0, self.LeaseTables.OwnedCount);
                break;
            case "ignored":
                await Task.Delay(50);
                Assert.Equal(compared, Sent().Length);
                Assert.True(self.IsConnected);
                Assert.Equal(leases.Length, self.LeaseTables.OwnedCount);
                break;
            default:
                throw new Xunit.Sdk.XunitException($"Unknown outcome {kind}.");
        }
    }

    // ---- leaseChoices --------------------------------------------------------------------------

    /// <summary>
    /// A choice that a call can show: one about the attach reply of properties
    /// (<c>alreadyInline</c>), or a tensor of 2 GiB, is checked against the rule alone by
    /// TensorConformanceFixtureTests.
    /// </summary>
    static bool Live(JsonElement entry)
        => entry.GetProperty("limits").GetProperty("alreadyInline").GetInt64() == 0
           && entry.GetProperty("byteLengths").EnumerateArray().All(bytes => bytes.GetInt64() <= 64L * 1024 * 1024);

    [Theory]
    [MemberData(nameof(Names), "leaseChoices")]
    public async Task LeaseChoice(string name)
    {
        var entry = Entry("leaseChoices", name);
        var limits = entry.GetProperty("limits");
        var byteLengths = entry.GetProperty("byteLengths").EnumerateArray().Select(bytes => bytes.GetInt64()).ToArray();
        var leased = entry.GetProperty("leased").EnumerateArray().Select(value => value.GetBoolean()).ToArray();

        var offsetBytes = entry.TryGetProperty("offsetBytes", out var offsets)
            ? offsets.EnumerateArray().Select(bytes => bytes.GetInt64()).ToArray()
            : null;

        // The rule itself, as the sender applies it.
        var plan = Leases.PlanLeases(byteLengths, offsetBytes, new LeaseChoiceLimits
        {
            MaximumAllocationSize = limits.GetProperty("maximumAllocationSize").GetUInt64(),
            MaximumPacketSize = limits.GetProperty("maximumPacketSize").GetUInt64(),
            InlineTensorLimit = limits.GetProperty("inlineTensorLimit").GetInt64(),
            AlreadyInline = limits.GetProperty("alreadyInline").GetInt64(),
        });
        Assert.Equal(leased, plan.Leased);
        Assert.Equal(entry.TryGetProperty("refused", out var refused) && refused.GetBoolean(), plan.Refused);

        // A ragged choice is replayed with ragged values by RaggedLeaseIntegrationTests.
        if (!Live(entry) || offsetBytes != null)
            return;

        // The node advertises the limits of the choice at the handshake; 0 is the default here,
        // and the choices that name 0 are the ones no limit changes.
        var allocation = limits.GetProperty("maximumAllocationSize").GetUInt32();
        var packet = limits.GetProperty("maximumPacketSize").GetUInt32();
        var (cluster, _, server) = await StartPair(configuration =>
        {
            configuration.Parser.MaximumAllocationSize = allocation == 0 ? 256u * 1024 * 1024 : allocation;
            configuration.Parser.MaximumPacketSize = packet == 0 ? 256u * 1024 * 1024 : packet;
        });
        await using var __ = cluster;

        var client = cluster.Connection;
        client.InlineTensorLimit = limits.GetProperty("inlineTensorLimit").GetInt64();
        var sent = TensorCallIntegrationTests.Capture(client);

        // Function 1 of the probe does not exist: the node answers MethodNotFound once it has the
        // target, before it reads the arguments, and the call's leases end with that answer.
        var tensors = byteLengths.Select(bytes => (object)new Tensor<byte>((int)bytes)).ToArray();
        var error = await TensorCallIntegrationTests.Failure(client.SendInvoke(7, 1, tensors));
        Assert.Equal(ExceptionCode.MethodNotFound, error.Code);
        Assert.Equal(0, client.LeaseTables.OwnedCount);

        byte[] call;
        lock (sent)
            call = sent.Single(bytes => bytes[0] == (0x60 | (byte)EpPacketRequest.InvokeFunction));

        var read = await Leases.ReadCallRequest(call, 5, (uint)call.Length, 2,
            new CallReadOptions { SenderParity = LeaseParity.Even, Connection = server });
        var arguments = (object[])read.Arguments;

        Assert.Equal(leased, arguments.Select(argument => argument is LeaseRef).ToArray());
        Assert.Equal(leased.Count(value => value), read.Leases.Length);
    }
}
