namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Permissions;
using System.Net;
using System.Net.Sockets;

[Resource]
public partial class TensorNode
{
    [Export]
    [TensorShape(-1, 4)]
    Tensor<float> embeddings = new Tensor<float>(0, 4);

    [Export]
    Tensor<byte> image = new Tensor<byte>(0);

    [Export]
    public Tensor<float> Scale([TensorShape(-1, 4)] Tensor<float> input, float factor)
    {
        var result = new Tensor<float>(input.Shape.ToArray());
        for (var i = 0; i < input.Length; i++)
            result.Span[i] = input.Span[i] * factor;
        return result;
    }

    [Export]
    [return: TensorShape(2)]
    public Tensor<float> Vector(int length) => new Tensor<float>(length);

    [Export]
    [AutoDelivery]
    [TensorShape(3)]
    public event ResourceEventHandler<Tensor<float>>? Sample;

    public void Raise(Tensor<float> value) => Sample?.Invoke(value);
}

// docs/tensor-type.md, "Shape validation" and "Compatibility": the checks a codec test cannot
// reach, because they sit at the boundaries of a live connection.
[Collection("Integration")]
public class TensorIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static async Task<(IntegrationCluster Cluster, TensorNode Node, EpResource Remote)> StartAsync()
    {
        TensorNode? node = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse =>
            {
                // Setting a property over the wire is denied unless a manager allows it.
                var permissions = new AllowPropertySetPermissions();
                warehouse.RegisterManager(permissions);

                node = await warehouse.Put("sys/tensor", new TensorNode());
                node.Instance!.Managers.Add(permissions);
            })
            .WaitAsync(Timeout);

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/tensor"))
            .WaitAsync(Timeout);

        return (cluster, node!, remote);
    }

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

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(20);
        }
    }

    static ushort PropertyIndex(EpResource remote, string name)
        => remote.Instance.Definition.GetPropertyDefByName(name).Index;

    static ushort FunctionIndex(EpResource remote, string name)
        => remote.Instance.Definition.GetFunctionDefByName(name).Index;

    static async Task<object> Await(AsyncReply reply)
        => await Task.Run(async () => await reply).WaitAsync(Timeout);

    static async Task<string> ErrorOf(AsyncReply reply)
    {
        var exception = await Assert.ThrowsAsync<AsyncException>(() => Await(reply));
        return exception.Message;
    }

    // ---- values over a connection -------------------------------------------------------

    [Fact]
    public async Task Property_TravelsWithItsShapeAndTheClientKnowsTheDeclaration()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var declared = Assert.IsType<TruTensor>(
            remote.Instance.Definition.GetPropertyDefByName("Embeddings").ValueType);
        Assert.Equal(new[] { TruTensor.FreeSize, 4u }, declared.Sizes);

        var index = PropertyIndex(remote, "Embeddings");
        Assert.True(remote.TryGetPropertyValue(index, out var initial));
        Assert.Equal(new[] { 0, 4 }, Assert.IsType<Tensor<float>>(initial).Shape);

        node.Embeddings = new Tensor<float>(new float[] { 1, 2, 3, 4, 5, 6, 7, 8 }, 2, 4);

        await WaitUntilAsync(() =>
            remote.TryGetPropertyValue(index, out var value) && value is Tensor<float> { Length: 8 });

        remote.TryGetPropertyValue(index, out var updated);
        var tensor = Assert.IsType<Tensor<float>>(updated);
        Assert.Equal(new[] { 2, 4 }, tensor.Shape);
        Assert.Equal(new float[] { 1, 2, 3, 4, 5, 6, 7, 8 }, tensor.ToArray());
    }

    [Fact]
    public async Task Property_ALargeTensorArrivesIntact()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        // 3 MiB of elements: far above the collection-items limit, below the allocation limit.
        var data = new byte[3 * 1024 * 1024];
        new Random(7).NextBytes(data);
        node.Image = new Tensor<byte>(data, 3, 1024, 1024);

        var index = PropertyIndex(remote, "Image");
        await WaitUntilAsync(() =>
            remote.TryGetPropertyValue(index, out var value) && value is Tensor<byte> { Length: > 0 });

        remote.TryGetPropertyValue(index, out var received);
        var tensor = Assert.IsType<Tensor<byte>>(received);
        Assert.Equal(new[] { 3, 1024, 1024 }, tensor.Shape);
        Assert.True(tensor.Span.SequenceEqual(data));
    }

    [Fact]
    public async Task Function_TakesAndReturnsTensors()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var input = new Tensor<float>(new float[] { 1, 2, 3, 4 }, 1, 4);
        var result = await Await(remote._Invoke(FunctionIndex(remote, "Scale"), new object[] { input, 2f }));

        var tensor = Assert.IsType<Tensor<float>>(result);
        Assert.Equal(new[] { 1, 4 }, tensor.Shape);
        Assert.Equal(new float[] { 2, 4, 6, 8 }, tensor.ToArray());
    }

    [Fact]
    public async Task Event_CarriesATensor()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var received = new List<object>();
        remote.On("Sample", value => { lock (received) received.Add(value); });
        await Task.Delay(200);

        node.Raise(new Tensor<float>(new float[] { 1, 2, 3 }, 3));

        await WaitUntilAsync(() => { lock (received) return received.Count == 1; });
        Assert.Equal(new float[] { 1, 2, 3 }, Assert.IsType<Tensor<float>>(received[0]).ToArray());
    }

    // ---- shape validation: sender -------------------------------------------------------

    [Fact]
    public async Task Send_ANodeRefusesAPropertyValueItsDeclarationDoesNotAccept()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var modified = 0;
        remote.Instance.PropertyModified += _ => Interlocked.Increment(ref modified);

        var exception = Assert.Throws<ArgumentException>(() => node.Embeddings = new Tensor<float>(2, 5));

        Assert.Equal(
            "Property `Embeddings` is declared Tensor<Float32>[*,4] and cannot hold Tensor<Float32>[2,5].",
            exception.Message);

        // A valid value after it is the only thing the client sees.
        node.Embeddings = new Tensor<float>(1, 4);
        await WaitUntilAsync(() => Volatile.Read(ref modified) == 1);
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref modified));
    }

    [Fact]
    public async Task Send_ANodeRefusesAnEventArgumentItsDeclarationDoesNotAccept()
    {
        var (cluster, node, _) = await StartAsync();
        await using var __ = cluster;

        var exception = Assert.Throws<ArgumentException>(() => node.Raise(new Tensor<float>(4)));

        Assert.Contains("Event `Sample` is declared Tensor<Float32>[3]", exception.Message);
        Assert.Contains("Tensor<Float32>[4]", exception.Message);
    }

    [Fact]
    public async Task Send_AClientRefusesBeforeTransmission()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var property = Assert.Throws<ArgumentException>(() =>
            remote.SetResourcePropertyAsync(PropertyIndex(remote, "Embeddings"), new Tensor<float>(1, 5)));
        Assert.Contains("Property `Embeddings` is declared Tensor<Float32>[*,4]", property.Message);

        var argument = Assert.Throws<ArgumentException>(() =>
            remote._Invoke(FunctionIndex(remote, "Scale"), new object[] { new Tensor<double>(1, 4), 2f }));
        Assert.Equal(
            "Argument `input` of `Scale` is declared Tensor<Float32>[*,4] and cannot hold Tensor<Float64>[1,4].",
            argument.Message);

        var indexed = Assert.Throws<ArgumentException>(() =>
            remote._Invoke(
                FunctionIndex(remote, "Scale"),
                new Map<byte, object> { [0] = new Tensor<float>(4), [1] = 2f }));
        Assert.Contains("cannot hold Tensor<Float32>[4]", indexed.Message);
    }

    // ---- shape validation: receiver -----------------------------------------------------

    [Fact]
    public async Task Receive_ANodeAnswersABadPropertyValueWithAnError()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var index = PropertyIndex(remote, "Embeddings");

        // SendSetProperty is the wire request without the client's own check.
        var message = await ErrorOf(
            cluster.Connection.SendSetProperty(remote.ResourceInstanceId, index, new Tensor<float>(1, 5)));

        Assert.Contains("Property `Embeddings` is declared Tensor<Float32>[*,4]", message);
        Assert.Contains("Tensor<Float32>[1,5]", message);
        Assert.Equal(new[] { 0, 4 }, node.Embeddings.Shape);

        await Await(cluster.Connection.SendSetProperty(
            remote.ResourceInstanceId, index, new Tensor<float>(new float[] { 9, 8, 7, 6 }, 1, 4)));
        Assert.Equal(new float[] { 9, 8, 7, 6 }, node.Embeddings.ToArray());
    }

    [Fact]
    public async Task Receive_ANodeAnswersABadArgumentWithAnError()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var message = await ErrorOf(cluster.Connection.SendInvoke(
            remote.ResourceInstanceId,
            FunctionIndex(remote, "Scale"),
            new object[] { new Tensor<float>(2, 3), 2f }));

        Assert.Contains("Argument `input` of `Scale` is declared Tensor<Float32>[*,4]", message);
        Assert.Contains("Tensor<Float32>[2,3]", message);
    }

    [Fact]
    public async Task Send_ANodeAnswersABadReturnValueWithAnError()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var index = FunctionIndex(remote, "Vector");

        var valid = await Await(remote._Invoke(index, new object[] { 2 }));
        Assert.Equal(new[] { 2 }, Assert.IsType<Tensor<float>>(valid).Shape);

        var message = await ErrorOf(remote._Invoke(index, new object[] { 3 }));
        Assert.Contains("Return value of `Vector` is declared Tensor<Float32>[2]", message);
        Assert.Contains("Tensor<Float32>[3]", message);
    }

    // ---- protocol version ---------------------------------------------------------------

    static byte[] Initialize(object? version)
    {
        // An anonymous, unencrypted Initialize: one method byte with the "has data" bit, then
        // the session headers.
        var headers = new SessionHeaders { Domain = "raw", Version = version };
        var composed = Codec.ComposeIndexedType(headers, new Warehouse(), null);
        return new[] { (byte)((byte)EpAuthPacketMethod.Initialize | 0x20) }.Concat(composed).ToArray();
    }

    static async Task<byte[]> ExchangeAsync(int port, byte[] request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Timeout);

        var stream = client.GetStream();
        await stream.WriteAsync(request);

        var buffer = new byte[4096];
        var received = new List<byte>();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        try
        {
            // The first packet answers the Initialize; a refusal is followed by a close.
            var read = await stream.ReadAsync(buffer, cancel.Token);
            received.AddRange(buffer.Take(read));
        }
        catch (OperationCanceledException)
        {
        }

        return received.ToArray();
    }

    static string RefusalOf(byte[] reply)
    {
        Assert.NotEmpty(reply);
        Assert.Equal((byte)((byte)EpAuthPacketMethod.ErrorTerminate | 0x20), reply[0]);
        var (_, message) = Codec.ParseSync(reply, 1, new Warehouse());
        return Assert.IsType<string>(message);
    }

    [Fact]
    public async Task Version_ANodeRefusesAPeerThatDoesNotDeclareOne()
    {
        await using var cluster = await IntegrationCluster
            .StartAsync(_ => Task.CompletedTask, anonymous: true)
            .WaitAsync(Timeout);

        var message = RefusalOf(await ExchangeAsync(cluster.Port, Initialize(version: null)));

        Assert.Equal(
            "Protocol version mismatch: this peer speaks version 2 and the remote peer speaks version 1.",
            message);
    }

    [Fact]
    public async Task Version_ANodeRefusesANewerPeer()
    {
        await using var cluster = await IntegrationCluster
            .StartAsync(_ => Task.CompletedTask, anonymous: true)
            .WaitAsync(Timeout);

        var message = RefusalOf(await ExchangeAsync(cluster.Port, Initialize(version: 3)));

        Assert.Contains("this peer speaks version 2", message);
        Assert.Contains("remote peer speaks version 3", message);
    }

    [Fact]
    public async Task Version_ANodeAcceptsItsOwnVersion()
    {
        await using var cluster = await IntegrationCluster
            .StartAsync(_ => Task.CompletedTask, anonymous: true)
            .WaitAsync(Timeout);

        var reply = await ExchangeAsync(cluster.Port, Initialize(version: EpConnection.ProtocolVersion));

        Assert.NotEmpty(reply);
        Assert.Equal((byte)((byte)EpAuthPacketMethod.SessionEstablished | 0x20), reply[0]);
    }

    [Fact]
    public async Task Version_AClientRefusesANodeThatDoesNotDeclareOne()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // A node from before the version header: it establishes the session and says nothing
        // about its protocol version.
        var node = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            var buffer = new byte[4096];
            await socket.ReceiveAsync(buffer);

            var headers = Codec.ComposeIndexedType(new SessionHeaders { Domain = "old" }, new Warehouse(), null);
            await socket.SendAsync(
                new[] { (byte)((byte)EpAuthPacketMethod.SessionEstablished | 0x20) }.Concat(headers).ToArray());

            // Hold the socket open until the client has gone.
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await socket.ReceiveAsync(buffer, cancel.Token); }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
        });

        var warehouse = new Warehouse();

        var exception = await Assert.ThrowsAnyAsync<Exception>(() =>
            Task.Run(async () => await warehouse.Get<EpConnection>(
                $"ep://localhost:{port}",
                new EpConnectionContext { AuthenticationMode = AuthenticationMode.None }))
            .WaitAsync(Timeout));

        Assert.Contains(
            "Protocol version mismatch: this peer speaks version 2 and the remote peer speaks version 1.",
            exception.ToString());

        await node.WaitAsync(Timeout);

        try { await warehouse.Close(); } catch { }
    }
}
