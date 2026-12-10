namespace Esiur.Tests.Unit.Integration;

using System.Reflection;
using System.Text.Json;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Cryptography;
using Esiur.Security.Permissions;
using Esiur.Stores;

[Resource]
public partial class QuantizedBoundaryNode
{
    readonly AsyncReply<QuantizedTensor?> never = new();
    int taken;

    /// <summary>The calls of <see cref="Take"/> whose function ran.</summary>
    public int Taken => Volatile.Read(ref taken);

    /// <summary>What <see cref="Take"/> was given last.</summary>
    public object? Received;

    /// <summary>What <see cref="Give"/> returns.</summary>
    public QuantizedTensor? Poison;

    [Export]
    QuantizedTensor? weights;

    [Export]
    Tensor<Float8E4M3>? small;

    [Export]
    Tensor<Float8E5M2>? wide;

    [Export]
    public QuantizedTensor? Take(QuantizedTensor? value)
    {
        Interlocked.Increment(ref taken);
        Received = value;
        return value;
    }

    [Export]
    public QuantizedTensor? Give() => Poison;

    /// <summary>A call that is never answered, so that a reply can be forged for it.</summary>
    [Export]
    public AsyncReply<QuantizedTensor?> Hang() => never;

    [Export]
    public int Count(object[] items) => items.Length;

    [Export]
    public QuantizedTensor NegateAndDouble(QuantizedTensor value) => QuantizedLive.NegateAndDouble(value);

    [Export]
    [AutoDelivery]
    public event ResourceEventHandler<QuantizedTensor?>? Sample;

    public void Raise(QuantizedTensor? value) => Sample?.Invoke(value);

    /// <summary>The property's field, set without a notification: what an attach then sends.</summary>
    public void Hold(QuantizedTensor? value) => weights = value;

    /// <summary>The FP8 property's field, set without a notification.</summary>
    public void HoldSmall(Tensor<Float8E4M3>? value) => small = value;

    // ---- a record inside another value (docs/tensor-quantized.md, "Validation") ----

    int takenAny;

    /// <summary>The calls of <see cref="TakeAny"/> whose function ran.</summary>
    public int TakenAny => Volatile.Read(ref takenAny);

    /// <summary>What <see cref="Wrapped"/> returns and <see cref="AnyItems"/> yields second.</summary>
    public object? Result;

    [Export]
    object? anything;

    [Export]
    public int TakeAny(object? value)
    {
        Interlocked.Increment(ref takenAny);
        Received = value;
        return 1;
    }

    [Export]
    public object? Wrapped() => Result;

    [Export]
    public IEnumerable<object?> AnyItems()
    {
        yield return "first";
        yield return Result;
        yield return "never";
    }

    [Export]
    [AutoDelivery]
    public event ResourceEventHandler<object?>? Notes;

    public void Note(object? value) => Notes?.Invoke(value);

    /// <summary>The dynamic property's field, set without a notification: what an attach then sends.</summary>
    public void HoldAnything(object? value) => anything = value;
}

/// <summary>A record of an application with a <c>QuantizedTensor</c> in a field.</summary>
[Export]
public class QuantizedHolder : IRecord
{
    [Export("inner")]
    public object? Inner { get; set; }

    [Export("label")]
    public string Label { get; set; } = "held";
}

/// <summary>The function of the live exchange of docs/tensor-quantized.md, "Conformance".</summary>
public static class QuantizedLive
{
    /// <summary>
    /// The record with every FP8 element of <c>Values</c> negated (only the sign bit changes, so
    /// the result is exact) and every scale doubled; other values are returned as they are.
    /// </summary>
    public static QuantizedTensor NegateAndDouble(QuantizedTensor value)
    {
        value.Validate();

        Tensor? values = value.Values switch
        {
            Tensor<Float8E4M3> e4m3 => new Tensor<Float8E4M3>(
                e4m3.ToArray().Select(x => Float8E4M3.FromBits((byte)(x.Bits ^ 0x80))).ToArray(), e4m3.Shape.ToArray()),
            Tensor<Float8E5M2> e5m2 => new Tensor<Float8E5M2>(
                e5m2.ToArray().Select(x => Float8E5M2.FromBits((byte)(x.Bits ^ 0x80))).ToArray(), e5m2.Shape.ToArray()),
            var other => other,
        };

        return new QuantizedTensor
        {
            Blocks = value.Blocks,
            Packing = value.Packing,
            Scale = new Tensor<float>(((Tensor<float>)value.Scale!).ToArray().Select(x => x * 2).ToArray(), value.Scale.Shape.ToArray()),
            Values = values,
            Width = value.Width,
            ZeroPoint = value.ZeroPoint,
        };
    }
}

// docs/tensor-quantized.md, "Validation" and "Heads and leases", over a live connection: every
// outcome of a record that breaks its own rules at the member boundary, on send and on receipt,
// with the records of the fixture's quantizedRejects section; and the K positions of a valid one.
[Collection("Integration")]
public class QuantizedBoundaryIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static readonly JsonElement Fixture = ReadFixture();

    static JsonElement ReadFixture()
    {
        var location = Path.Combine(AppContext.BaseDirectory, "ConformanceFixtures", "tensor-v1.json");
        using var document = JsonDocument.Parse(File.ReadAllText(location));
        return document.RootElement.Clone();
    }

    public static IEnumerable<object[]> RejectedRecords()
        => Fixture.GetProperty("quantizedRejects").EnumerateArray()
            .Where(x => x.GetProperty("kind").GetString() == "record")
            .Select(x => new object[] { x.GetProperty("name").GetString()! });

    static JsonElement Reject(string name)
        => Fixture.GetProperty("quantizedRejects").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);

    sealed class Quantized : IAsyncDisposable
    {
        public required IntegrationCluster Cluster { get; init; }
        public required QuantizedBoundaryNode Node { get; init; }
        public required QuantizedBoundaryNode Poisoned { get; init; }
        public required EpResource Remote { get; init; }

        public EpConnection Client => Cluster.Connection;
        public EpConnection Server => Cluster.Server.Connections.First();

        public ushort Function(string name) => Remote.Instance.Definition.GetFunctionDefByName(name).Index;
        public ushort Property(string name) => Remote.Instance.Definition.GetPropertyDefByName(name).Index;

        public object? Value(string property)
        {
            Remote.TryGetPropertyValue(Property(property), out var value);
            return value;
        }

        public async ValueTask DisposeAsync() => await Cluster.DisposeAsync();
    }

    sealed class AllowPropertySetPermissions : IPermissionsManager
    {
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(IResource resource, Session session, ActionType action, MemberDef member,
            object inquirer = null!)
            => action == ActionType.SetProperty ? Ruling.Allowed : Ruling.DontCare;

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }

    static async Task<Quantized> StartAsync(QuantizedTensor? poisoned = null)
    {
        QuantizedBoundaryNode? node = null;
        QuantizedBoundaryNode? held = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse =>
            {
                // Setting a property over the wire is denied unless a manager allows it.
                var permissions = new AllowPropertySetPermissions();
                warehouse.RegisterManager(permissions);
                warehouse.GetLocalTypeDefByType(typeof(QuantizedHolder));

                node = await warehouse.Put("sys/quantized", new QuantizedBoundaryNode());
                node.Instance!.Managers.Add(permissions);

                // A resource whose property already holds the record when it is attached.
                held = await warehouse.Put("sys/poisoned", new QuantizedBoundaryNode());
                held.Hold(poisoned);
            }, populateClient: warehouse =>
            {
                warehouse.GetLocalTypeDefByType(typeof(QuantizedHolder));
                return Task.CompletedTask;
            })
            .WaitAsync(Timeout);

        await TensorCallIntegrationTests.WaitUntil(() => cluster.Server.Connections.Count == 1
            && cluster.Server.Connections.First().IsLeaseSessionOpen
            && cluster.Connection.IsLeaseSessionOpen, "the node's end");

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/quantized"))
            .WaitAsync(Timeout);

        return new Quantized { Cluster = cluster, Node = node!, Poisoned = held!, Remote = remote };
    }

    static Task<object?> Await(AsyncReply reply) => TensorCallIntegrationTests.Await(reply);

    static Task<AsyncException> Failure(AsyncReply reply) => TensorCallIntegrationTests.Failure(reply);

    static void AssertRefusal(AsyncException error, string message)
    {
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.RuntimeException, error.Code);
        Assert.Equal(message, error.Message);
    }

    static uint LastCallback(EpConnection connection)
        => (uint)(int)typeof(EpConnection)
            .GetField("_callbackCounter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection)!;

    static byte[] ReplyPacket(EpPacketReply reply, uint callback, byte[] value)
        => new[] { (byte)(0x80 | 0x20 | (byte)reply), (byte)callback, (byte)(callback >> 8), (byte)(callback >> 16), (byte)(callback >> 24) }
            .Concat(value).ToArray();

    /// <summary>A notification as the node composes one, sent from its end without its checks.</summary>
    static void Notify(Quantized q, EpPacketNotification action, ulong revision, ushort index, object? value)
    {
        var cursor = q.Node.Instance!.Cursor;
        var composed = Codec.Compose(
            new object?[] { q.Remote.ResourceInstanceId, cursor.Generation.ToByteArray(), revision, DateTime.UtcNow, index, value },
            q.Cluster.ServerWarehouse, q.Server);
        q.Server.Send(new[] { (byte)(0x20 | (byte)action) }.Concat(composed).ToArray());
    }

    static QuantizedTensor PerChannel(int rows = 2, int columns = 3) => new()
    {
        Blocks = QuantizedTensor.PerAxis(2, 0),
        Scale = new Tensor<float>(Enumerable.Range(0, rows).Select(i => 0.5f / (i + 1)).ToArray(), rows),
        Values = new Tensor<sbyte>(Enumerable.Range(0, rows * columns).Select(i => (sbyte)(i % 251 - 125)).ToArray(), rows, columns),
    };

    static QuantizedTensor Read(string hex)
        => Assert.IsType<QuantizedTensor>(Codec.ParseSync(Convert.FromHexString(hex), 0, Warehouse.Default).Item2);

    static void AssertSame(QuantizedTensor expected, object? actual)
    {
        var record = Assert.IsType<QuantizedTensor>(actual);
        Assert.Equal(expected.Blocks, record.Blocks);
        Assert.Equal(expected.Packing, record.Packing);
        Assert.Equal(expected.Width, record.Width);
        Assert.Equal(Bytes(expected.Scale), Bytes(record.Scale));
        Assert.Equal(Bytes(expected.Values), Bytes(record.Values));
        Assert.Equal(Bytes(expected.ZeroPoint), Bytes(record.ZeroPoint));
    }

    static string? Bytes(Tensor? tensor)
    {
        if (tensor == null)
            return null;

        var bytes = new byte[tensor.ByteLength];
        tensor.CopyBytesTo(bytes);
        return $"{tensor}:{Convert.ToHexString(bytes)}";
    }

    // ---- every outcome of a record that breaks a rule ------------------------------------------

    [Theory]
    [MemberData(nameof(RejectedRecords))]
    public async Task ARecordThatBreaksARule_IsRefusedAtEveryMemberBoundary(string name)
    {
        var entry = Reject(name);
        var message = entry.GetProperty("message").GetString()!;
        var hex = entry.GetProperty("hex").GetString()!;
        var record = Read(hex);

        var outcomes = entry.GetProperty("outcomes");
        Assert.Equal("refused", outcomes.GetProperty("send").GetString());
        Assert.Equal("attachFails", outcomes.GetProperty("attachReply").GetString());
        Assert.Equal("dropped", outcomes.GetProperty("notification").GetString());
        foreach (var position in new[] { "argument", "writtenProperty", "returnValue", "reply" })
        {
            Assert.Equal(nameof(ErrorType.Exception), outcomes.GetProperty(position).GetProperty("errorType").GetString());
            Assert.Equal((int)ExceptionCode.RuntimeException, outcomes.GetProperty(position).GetProperty("code").GetInt32());
        }
        Assert.True(outcomes.GetProperty("reply").GetProperty("local").GetBoolean());

        await using var q = await StartAsync(poisoned: record);
        var valid = PerChannel();
        q.Node.Weights = valid;
        await TensorCallIntegrationTests.WaitUntil(() => q.Value("Weights") is QuantizedTensor, "the valid record");

        // ---- send: refused before anything is stored, journaled or sent.
        var modified = 0;
        q.Remote.Instance.PropertyModified += _ => Interlocked.Increment(ref modified);

        Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() => q.Node.Weights = record).Message);
        q.Node.Hold(valid);
        Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() => q.Node.Raise(record)).Message);
        Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() =>
            q.Remote._Invoke(q.Function("Take"), new object[] { record })).Message);
        Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() =>
            q.Remote._Invoke(q.Function("Take"), new Map<byte, object> { [0] = record })).Message);
        Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() =>
            q.Remote.SetResourcePropertyAsync(q.Property("Weights"), record)).Message);

        // The connection's own call fails locally.
        AssertRefusal(await Failure(q.Client.InvokeWith(q.Remote.ResourceInstanceId, q.Function("Take"),
            new object[] { record }, new EpCallOptions())), message);
        Assert.Equal(0, q.Node.Taken);

        // ---- receipt at the node: an argument, in either form, and a written property.
        AssertRefusal(await Failure(q.Client.SendRequest(EpPacketRequest.InvokeFunction,
            q.Remote.ResourceInstanceId, q.Function("Take"), new object[] { record }, null!)), message);
        AssertRefusal(await Failure(q.Client.SendRequest(EpPacketRequest.InvokeFunction,
            q.Remote.ResourceInstanceId, q.Function("Take"), new Map<byte, object> { [0] = record }, null!)), message);
        Assert.Equal(0, q.Node.Taken);

        AssertRefusal(await Failure(q.Client.SendSetProperty(q.Remote.ResourceInstanceId, q.Property("Weights"), record)), message);
        Assert.Same(valid, q.Node.Weights);

        // ---- a return value on the node.
        q.Node.Poison = record;
        AssertRefusal(await Failure(q.Remote._Invoke(q.Function("Give"), Array.Empty<object>())), message);

        // ---- a reply: failed locally.
        var hang = q.Remote._Invoke(q.Function("Hang"), Array.Empty<object>());
        q.Server.Send(ReplyPacket(EpPacketReply.Completed, LastCallback(q.Client), Convert.FromHexString(hex)));
        AssertRefusal(await Failure(hang), message);

        // ---- notifications: dropped, the property keeps its value, nothing is asked again.
        var sent = TensorCallIntegrationTests.Capture(q.Client);
        var events = new List<object?>();
        q.Remote.On("Sample", value => { lock (events) events.Add(value); });
        await Task.Delay(200);

        var revision = q.Node.Instance!.Cursor.Revision + 1000;
        Notify(q, EpPacketNotification.PropertyModified, revision, q.Property("Weights"), record);
        Notify(q, EpPacketNotification.EventOccurred, revision, q.Remote.Instance.Definition.GetEventDefByName("Sample").Index, record);

        // A valid one after them is applied: the refused ones were taken in order and dropped.
        var next = PerChannel(3, 2);
        Notify(q, EpPacketNotification.PropertyModified, revision + 1, q.Property("Weights"), next);
        Notify(q, EpPacketNotification.EventOccurred, revision + 1, q.Remote.Instance.Definition.GetEventDefByName("Sample").Index, next);

        await TensorCallIntegrationTests.WaitUntil(() => { lock (events) return events.Count == 1; }, "the valid event");
        await TensorCallIntegrationTests.WaitUntil(() => q.Value("Weights") is QuantizedTensor { Values.Length: 6 } r
            && r.Values.Shape.SequenceEqual(new[] { 3, 2 }), "the valid notification");
        AssertSame(next, q.Value("Weights"));
        Assert.Equal(1, Volatile.Read(ref modified));
        lock (events)
            AssertSame(next, Assert.Single(events));

        await Task.Delay(100);
        Assert.DoesNotContain(TensorCallIntegrationTests.Snapshot(sent), packet => packet[0] >> 5 == 3
            && (packet[0] & 0x1F) is (byte)EpPacketRequest.ReattachResource or (byte)EpPacketRequest.AttachResource);

        // ---- an attach reply: the attach of that resource fails.
        AssertRefusal(await Failure(q.Client.Get("sys/poisoned")), message);

        // The connection is as it was.
        Assert.True(q.Client.IsConnected);
        AssertSame(valid, Assert.IsType<QuantizedTensor>(await Await(q.Remote._Invoke(q.Function("Take"), new object[] { valid }))));
    }

    // ---- a record inside another value ---------------------------------------------------------

    // The record of nested-in-list: Values of Float32, refused by rule 1.
    static (QuantizedTensor Record, string Message) Broken()
    {
        var entry = Reject("nested-in-list");
        var list = Assert.IsAssignableFrom<System.Collections.IEnumerable>(
            Codec.ParseSync(Convert.FromHexString(entry.GetProperty("hex").GetString()!), 0, Warehouse.Default).Item2);
        return (Assert.IsType<QuantizedTensor>(Assert.Single(list.Cast<object>())), entry.GetProperty("message").GetString()!);
    }

    /// <summary>
    /// A value with <paramref name="record"/> inside it, in each container the check of a received
    /// value walks, and two levels down.
    /// </summary>
    static object Wrap(string container, QuantizedTensor record) => container switch
    {
        "list" => new object[] { 1, record },
        "map" => new Map<string, object> { ["first"] = 1, ["second"] = record },
        "tuple" => ("a", record),
        "record" => new QuantizedHolder { Inner = record },
        "deep" => new object[] { new Map<string, object> { ["k"] = new QuantizedHolder { Inner = record } } },
        _ => throw new ArgumentOutOfRangeException(nameof(container)),
    };

    public static IEnumerable<object[]> Containers()
        => new[] { "list", "map", "tuple", "record", "deep" }.Select(x => new object[] { x });

    [Theory]
    [MemberData(nameof(Containers))]
    public async Task ARecordInsideAValue_IsRefusedOnReceiptAtEveryRequestBoundary_AndSentUnchecked(string container)
    {
        var (broken, message) = Broken();
        await using var q = await StartAsync();

        // Sending checks the top level only: nothing throws on the caller, and the node refuses
        // an argument; the function is not called.
        AssertRefusal(await Failure(q.Remote._Invoke(q.Function("TakeAny"), new object[] { Wrap(container, broken) })), message);
        AssertRefusal(await Failure(q.Remote._Invoke(q.Function("TakeAny"), new Map<byte, object> { [0] = Wrap(container, broken) })), message);
        Assert.Equal(0, q.Node.TakenAny);

        // A value written by SetProperty: nothing is stored.
        AssertRefusal(await Failure(q.Client.SendSetProperty(q.Remote.ResourceInstanceId, q.Property("Anything"),
            Wrap(container, broken))), message);
        Assert.Null(q.Node.Anything);

        // A reply: the node sends it, and it fails its request locally.
        q.Node.Result = Wrap(container, broken);
        AssertRefusal(await Failure(q.Remote._Invoke(q.Function("Wrapped"), Array.Empty<object>())), message);

        // The same value with a record that passes goes through each of them.
        Assert.Equal(1, Convert.ToInt32(await Await(q.Remote._Invoke(q.Function("TakeAny"), new object[] { Wrap(container, PerChannel()) }))));
        Assert.Equal(1, q.Node.TakenAny);
        // (A record of the client's definition, written to the property, cannot be published by
        // the node to its subscribers: the setter fails whatever the record holds. That step is
        // left out for the containers that hold one.)
        if (container is not ("record" or "deep"))
        {
            await Await(q.Client.SendSetProperty(q.Remote.ResourceInstanceId, q.Property("Anything"), Wrap(container, PerChannel())));
            Assert.NotNull(q.Node.Anything);
        }
        q.Node.Result = Wrap(container, PerChannel());
        Assert.NotNull(await Await(q.Remote._Invoke(q.Function("Wrapped"), Array.Empty<object>())));
        Assert.True(q.Client.IsConnected);
    }

    [Theory]
    [MemberData(nameof(Containers))]
    public async Task ARecordInsideAValue_DropsAPropertyModifiedAndAnEvent_AndFailsTheAttach(string container)
    {
        var (broken, message) = Broken();
        await using var q = await StartAsync();
        var sent = TensorCallIntegrationTests.Capture(q.Client);
        var changes = 0;
        var occurrences = new List<object?>();
        var index = q.Property("Anything");
        q.Remote.Instance.PropertyModified += info =>
        {
            if (info.PropertyDef.Index == index)
                Interlocked.Increment(ref changes);
        };
        q.Remote.On("Notes", value => { lock (occurrences) occurrences.Add(value); });
        await Task.Delay(100);

        q.Node.Anything = Wrap(container, broken);
        q.Node.Note(Wrap(container, broken));
        q.Node.Note("after");
        await TensorCallIntegrationTests.WaitUntil(() => { lock (occurrences) return occurrences.Count == 1; }, "the next event");
        await Task.Delay(50);
        lock (occurrences)
            Assert.Equal("after", Assert.Single(occurrences));
        Assert.Equal(0, Volatile.Read(ref changes));
        Assert.Null(q.Value("Anything"));

        // The next value that passes is applied, and nothing was asked again.
        q.Node.Anything = Wrap(container, PerChannel());
        await TensorCallIntegrationTests.WaitUntil(() => Volatile.Read(ref changes) == 1, "the next value");
        Assert.NotNull(q.Value("Anything"));
        Assert.DoesNotContain(TensorCallIntegrationTests.Snapshot(sent), packet => packet[0] >> 5 == 3
            && (packet[0] & 0x1F) is (byte)EpPacketRequest.ReattachResource or (byte)EpPacketRequest.AttachResource);

        // A resource whose property holds the value cannot be attached.
        q.Poisoned.HoldAnything(Wrap(container, broken));
        AssertRefusal(await Failure(q.Client.Get("sys/poisoned")), message);
        Assert.True(q.Client.IsConnected);
    }

    [Theory]
    [MemberData(nameof(Containers))]
    public async Task ARecordInsideAStreamItem_EndsTheStreamWithItsError_TheItemsBeforeItStayDelivered(string container)
    {
        var (broken, message) = Broken();
        await using var q = await StartAsync();

        foreach (var item in new object[] { Wrap(container, broken), broken })
        {
            q.Node.Result = item;
            var items = new List<object?>();
            var stream = q.Remote._InvokeStream<object>(q.Function("AnyItems"), Array.Empty<object>());
            stream.Chunk(value => { lock (items) items.Add(value); });

            AssertRefusal(await Failure(stream), message);
            lock (items)
                Assert.Equal("first", Assert.Single(items));
        }

        q.Node.Result = Wrap(container, PerChannel());
        var good = new List<object?>();
        await Task.Run(async () =>
        {
            await foreach (var value in q.Remote._InvokeStream<object>(q.Function("AnyItems"), Array.Empty<object>()))
                good.Add(value);
        }).WaitAsync(Timeout);
        Assert.Equal(3, good.Count);
        Assert.True(q.Client.IsConnected);
    }

    [Fact]
    public async Task OfTwoRecordsInsideAValue_TheFirstInTheOrderOfTheBytesGivesTheMessage()
    {
        var (broken, message) = Broken();
        await using var q = await StartAsync();
        var other = new QuantizedTensor { Values = new Tensor<sbyte>(new sbyte[] { 1, 2, 3 }, 3) };
        const string scaleNull = "QuantizedTensor `Scale` must not be null.";
        Assert.Equal(scaleNull, QuantizedTensor.DescribeInvalid(other));

        AssertRefusal(await Failure(q.Remote._Invoke(q.Function("TakeAny"),
            new object[] { new object[] { PerChannel(), new object[] { other }, broken } })), scaleNull);
        AssertRefusal(await Failure(q.Remote._Invoke(q.Function("TakeAny"),
            new object[] { new object[] { broken, new object[] { other } } })), message);
        AssertRefusal(await Failure(q.Remote._Invoke(q.Function("TakeAny"),
            new object[] { new QuantizedHolder { Inner = broken, Label = "x" } })), message);
        Assert.Equal(0, q.Node.TakenAny);
    }

    [Fact]
    public async Task AMessageIsWalkedOnlyWhenTheParserDecodedAWellKnownRecordInIt()
    {
        await using var q = await StartAsync();
        var reader = new CallReadOptions { SenderParity = LeaseParity.Even, Connection = q.Server };

        async Task<bool> Noted(object value)
        {
            var composed = Codec.Compose(new object?[] { q.Remote.ResourceInstanceId, q.Function("TakeAny"),
                new object[] { value }, null }, q.Cluster.ClientWarehouse, q.Client);
            return (await Leases.ReadCallRequest(composed, 0, (uint)composed.Length, 2, reader)).WellKnown;
        }

        // With a record two lists down, the note is set, every time.
        Assert.True(await Noted(new object[] { 1, new object[] { PerChannel() } }));

        // Without one it is not, though another message decoded at the same time may set it: the
        // note may be coarser than one message, never finer.
        var plain = new object[] { 1, new object[] { 2, 3 }, new Map<string, object> { ["k"] = "v" } };
        var unset = false;
        for (var attempt = 0; attempt < 50 && !unset; attempt++)
            unset = !await Noted(plain);
        Assert.True(unset);

        Assert.Equal(1, Convert.ToInt32(await Await(q.Remote._Invoke(q.Function("TakeAny"), new object[] { plain }))));
    }

    [Fact]
    public async Task ARelay_ForwardsARecordInsideAValueUnchecked_AndTheNodeAndTheCallerRefuseIt()
    {
        await using var relay = await StartRelayAsync();
        var (broken, message) = Broken();

        AssertRefusal(await Failure(relay.ViaRelay._Invoke(relay.Function("TakeAny"), new object[] { new object[] { broken } })), message);
        Assert.Equal(0, relay.Origin.Node.TakenAny);

        relay.Origin.Node.Result = new object[] { broken };
        AssertRefusal(await Failure(relay.ViaRelay._Invoke(relay.Function("Wrapped"), Array.Empty<object>())), message);
        Assert.True(relay.Downstream.IsConnected);
    }

    [Fact]
    public async Task AReattachReplyThatHoldsARefusedRecord_FailsAndKeepsTheProxyAsItWas()
    {
        await using var q = await StartAsync();
        var valid = PerChannel();
        q.Node.Weights = valid;
        await TensorCallIntegrationTests.WaitUntil(() => q.Value("Weights") is QuantizedTensor, "the valid record");

        var entry = Reject("scale-null");
        q.Node.Hold(Read(entry.GetProperty("hex").GetString()!));
        var cursor = q.Remote.Instance.Cursor;

        var sent = TensorCallIntegrationTests.Capture(q.Client);
        var answered = TensorCallIntegrationTests.Capture(q.Server);
        var error = await Failure(q.Client.Reattach("sys/quantized", new ResourceCursor(Guid.Empty, 0), q.Remote));
        AssertRefusal(error, entry.GetProperty("message").GetString()!);

        // The reconnect loop tells a refusal from other failures by the inner exception.
        Assert.True(QuantizedTensor.IsRefusal(error));
        Assert.IsType<QuantizedTensorException>(error.InnerException);

        AssertSame(valid, q.Value("Weights"));
        Assert.Equal(cursor, q.Remote.Instance.Cursor);
        Assert.Equal(new ResourceCursor(Guid.Empty, 0), q.Remote.ReattachCursor);

        // It is no longer attached here, and the node was told to detach it.
        Assert.False(IsAttached(q.Client, q.Remote));
        await TensorCallIntegrationTests.WaitUntil(() => Detached(sent, q.Client).Contains(q.Remote.ResourceInstanceId), "the detach");

        // So, once the node has taken the detach, its next modification does not reach the proxy
        // and starts no attach of its own.
        var detach = TensorCallIntegrationTests.Snapshot(sent).Single(packet => IsRequest(packet, EpPacketRequest.DetachResource));
        await TensorCallIntegrationTests.WaitUntil(() => TensorCallIntegrationTests.Snapshot(answered).Any(packet => packet[0] >> 6 == 2
            && (packet[0] & 0x1F) == (byte)EpPacketReply.Completed
            && BitConverter.ToUInt32(packet, 1) == BitConverter.ToUInt32(detach, 1)), "the node to take the detach");
        var attaches = Attaches(sent);
        q.Node.Weights = PerChannel(3, 2);
        await Task.Delay(300);
        AssertSame(valid, q.Value("Weights"));
        Assert.Equal(attaches, Attaches(sent));
    }

    static int Attaches(List<byte[]> sent)
        => TensorCallIntegrationTests.Snapshot(sent).Count(packet => IsRequest(packet, EpPacketRequest.AttachResource)
            || IsRequest(packet, EpPacketRequest.ReattachResource));

    static bool IsRequest(byte[] packet, EpPacketRequest action)
        => packet.Length > 0 && packet[0] >> 6 == 1 && (packet[0] & 0x1F) == (byte)action;

    /// <summary>The resource ids of the DetachResource requests among <paramref name="sent"/>.</summary>
    static uint[] Detached(List<byte[]> sent, EpConnection connection)
        => TensorCallIntegrationTests.Snapshot(sent)
            .Where(packet => IsRequest(packet, EpPacketRequest.DetachResource))
            .Select(packet => Convert.ToUInt32(Codec.ParseSync(packet, 5, connection.Instance!.Warehouse).Item2))
            .ToArray();

    static bool IsAttached(EpConnection connection, EpResource resource)
    {
        var attached = (KeyList<uint, WeakReference<EpResource>>)typeof(EpConnection)
            .GetField("_attachedResources", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
        lock (attached)
            return attached.Any(kv => kv.Value.TryGetTarget(out var held) && ReferenceEquals(held, resource));
    }

    [Fact]
    public async Task AReconnect_SkipsAResourceWhoseRecordIsRefused_AndRestoresTheOthers()
    {
        var nodes = new QuantizedBoundaryNode[3];
        var cluster = await IntegrationCluster
            .StartAsync(async warehouse =>
            {
                for (var i = 0; i < nodes.Length; i++)
                    nodes[i] = await warehouse.Put("sys/q" + i, new QuantizedBoundaryNode());
            })
            .WaitAsync(Timeout);
        await using var _ = cluster;

        var valid = PerChannel();
        foreach (var node in nodes)
            node.Weights = valid;

        // Attached in order: the one to be refused first, so that a loop that stopped at it would
        // leave the others behind.
        var proxies = new EpResource[nodes.Length];
        for (var i = 0; i < nodes.Length; i++)
            proxies[i] = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/q" + i)).WaitAsync(Timeout);

        object? ValueOf(EpResource proxy)
        {
            proxy.TryGetPropertyValue(proxy.Instance.Definition.GetPropertyDefByName("Weights").Index, out var value);
            return value;
        }

        await TensorCallIntegrationTests.WaitUntil(() => proxies.All(x => ValueOf(x) is QuantizedTensor), "the valid records");

        cluster.Connection.AutoReconnect = true;
        cluster.Connection.ReconnectInterval = 1;
        var sent = TensorCallIntegrationTests.Capture(cluster.Connection);

        Assert.Single(cluster.Server.Connections).Destroy();
        await TensorCallIntegrationTests.WaitUntil(() => !cluster.Connection.IsConnected, "the connection to drop");

        // While the proxies are away, the first resource is replaced by one whose record breaks a
        // rule (a new generation, so its whole state is sent), and the others change.
        var refused = Reject("scale-null");
        cluster.ServerWarehouse.Remove(nodes[0]);
        var replaced = new QuantizedBoundaryNode();
        replaced.Hold(Read(refused.GetProperty("hex").GetString()!));
        replaced = await cluster.ServerWarehouse.Put("sys/q0", replaced);

        var next = PerChannel(3, 2);
        nodes[1].Weights = next;
        nodes[2].Weights = next;

        await TensorCallIntegrationTests.WaitUntil(() => cluster.Connection.IsConnected, "the connection to return");
        await TensorCallIntegrationTests.WaitUntil(() => ValueOf(proxies[1]) is QuantizedTensor { Values.Length: 6 } a
            && a.Values.Shape.SequenceEqual(new[] { 3, 2 })
            && ValueOf(proxies[2]) is QuantizedTensor { Values.Length: 6 } b
            && b.Values.Shape.SequenceEqual(new[] { 3, 2 }), "the other resources to be restored");

        // The refused one keeps what it had, is not attached, and the node was told to detach it.
        AssertSame(valid, ValueOf(proxies[0]));
        Assert.False(IsAttached(cluster.Connection, proxies[0]));
        Assert.True(IsAttached(cluster.Connection, proxies[1]));
        Assert.True(IsAttached(cluster.Connection, proxies[2]));
        await TensorCallIntegrationTests.WaitUntil(() => Detached(sent, cluster.Connection).Contains(replaced.Instance!.Id),
            "the detach of the refused resource");

        // Once the node has taken the detach, its next modification of the resource starts no attach.
        await Task.Delay(300);
        var attaches = Attaches(sent);
        replaced.Weights = PerChannel(4, 2);
        await Task.Delay(300);
        Assert.Equal(attaches, Attaches(sent));
        AssertSame(valid, ValueOf(proxies[0]));
    }

    [Fact]
    public async Task AResynchronizationThatHoldsARefusedRecord_FailsWhole_AndIsNotAskedAgain()
    {
        await using var q = await StartAsync();
        var valid = PerChannel();
        var before = new Tensor<Float8E4M3>(new byte[] { 0x38, 0x40 }.Select(Float8E4M3.FromBits).ToArray(), 2);
        q.Node.Weights = valid;
        q.Node.Small = before;
        await TensorCallIntegrationTests.WaitUntil(() => q.Value("Weights") is QuantizedTensor
            && q.Value("Small") is Tensor<Float8E4M3>, "the properties");

        // The node's state changes without a word: a new Small, and a record that breaks a rule.
        q.Node.HoldSmall(new Tensor<Float8E4M3>(new byte[] { 0xC0, 0xB8 }.Select(Float8E4M3.FromBits).ToArray(), 2));
        q.Node.Hold(Read(Reject("scale-null").GetProperty("hex").GetString()!));

        var sent = TensorCallIntegrationTests.Capture(q.Client);
        var small = q.Value("Small");

        // A modification of Small could not be applied: the proxy asks for the whole state.
        q.Remote._ValueNotDecoded(q.Property("Small"), q.Remote.Instance.Cursor.Revision + 1);

        bool Resynchronizing() => (bool)typeof(EpResource)
            .GetField("_resynchronizing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(q.Remote)!;

        await TensorCallIntegrationTests.WaitUntil(() => TensorCallIntegrationTests.Snapshot(sent)
            .Any(packet => IsRequest(packet, EpPacketRequest.ReattachResource)) && !Resynchronizing(), "the resynchronization to end");
        await Task.Delay(300);

        // Nothing of the snapshot was taken: not the record, and not the new Small beside it.
        Assert.Same(small, q.Value("Small"));
        Assert.Equal(new byte[] { 0x38, 0x40 }, ((Tensor<Float8E4M3>)q.Value("Small")!).ToArray().Select(x => x.Bits));
        AssertSame(valid, q.Value("Weights"));

        // And it is not asked for again on its own.
        Assert.Single(TensorCallIntegrationTests.Snapshot(sent), packet => IsRequest(packet, EpPacketRequest.ReattachResource));
        Assert.True(q.Client.IsConnected);
    }

    // ---- K: heads in positions 6 and 8 ---------------------------------------------------------

    [Fact]
    public async Task ARecordAboveTheInlineLimit_IsLeasedBothWays_AndArrivesValidatedAndLoaded()
    {
        await using var q = await StartAsync();
        q.Client.InlineTensorLimit = 64;
        q.Server.InlineTensorLimit = 64;
        var calls = TensorCallIntegrationTests.Capture(q.Client);
        var nodeReads = TensorCallIntegrationTests.CountReads(q.Server);
        var clientReads = TensorCallIntegrationTests.CountReads(q.Client);

        var record = PerChannel(16, 32);
        var result = await Await(q.Remote._Invoke(q.Function("Take"), new object[] { record }));

        // The call carried Values as a head, position 6.
        var call = Assert.Single(await TensorCallIntegrationTests.CallsIn(calls, q.Client));
        var leased = Assert.IsType<LeasedRecord>(((object[])call.Arguments)[0]);
        Assert.Same(WellKnownTypeDefs.QuantizedTensor, leased.TypeDef);
        Assert.IsType<LeaseRef>(leased["Values"]);
        Assert.Equal(new int?[] { 3 }, call.Leases.Select(lease => lease.Member).ToArray());

        // The node bound the whole record, and the caller got the whole record back (position 8).
        AssertSame(record, q.Node.Received);
        AssertSame(record, result);
        Assert.True(nodeReads.Value >= 1);
        Assert.True(clientReads.Value >= 1);
        await TensorCallIntegrationTests.WaitUntil(() => q.Server.LeaseTables.OwnedCount == 0, "the result lease to end");
    }

    [Fact]
    public async Task UnderTheHandleApi_FromLeasedMakesTheRecordWhole()
    {
        await using var q = await StartAsync();
        q.Server.InlineTensorLimit = 64;

        var record = PerChannel(16, 32);
        q.Node.Poison = record;
        var result = Assert.IsType<LeasedRecord>(await Await(q.Remote._InvokeLeased(q.Function("Give"), Array.Empty<object>())));
        var handle = Assert.IsAssignableFrom<TensorLease>(result["Values"]);

        var whole = await Task.Run(async () => await QuantizedTensor.FromLeased(result)).WaitAsync(Timeout);
        AssertSame(record, whole);

        handle.Release();
        await TensorCallIntegrationTests.WaitUntil(() => q.Server.LeaseTables.OwnedCount == 0, "the result lease to end");
    }

    // A record whose Values is Float32: refused by rule 1 from the head alone.
    static LeasedRecord Refused(uint lease, TensorHead head) => new(WellKnownTypeDefs.QuantizedTensor,
        null, (byte)0, new Tensor<float>(new[] { 1f }, Array.Empty<int>()), new LeaseRef(lease, head), 0u, null);

    const string Rule1 = "QuantizedTensor `Values` must be a tensor of a quantized element type, not Float32.";

    [Fact]
    public async Task ALeasedArgumentThatBreaksARule_IsRefusedFromItsHeads_BeforeAnythingIsLoaded()
    {
        await using var q = await StartAsync();
        q.Client.InlineTensorLimit = 64;
        var nodeReads = TensorCallIntegrationTests.CountReads(q.Server);

        var record = new QuantizedTensor
        {
            Scale = new Tensor<float>(new[] { 1f }, Array.Empty<int>()),
            Values = new Tensor<float>(32, 32),
        };

        // A relay's forward skips the caller's own check, so the record reaches the node.
        var calls = TensorCallIntegrationTests.Capture(q.Client);
        AssertRefusal(await Failure(q.Client.InvokeWith(q.Remote.ResourceInstanceId, q.Function("Take"),
            new object[] { record }, new EpCallOptions { Forward = true })), Rule1);

        Assert.IsType<LeaseRef>(Assert.IsType<LeasedRecord>(
            ((object[])Assert.Single(await TensorCallIntegrationTests.CallsIn(calls, q.Client)).Arguments)[0])["Values"]);
        Assert.Equal(0, nodeReads.Value);
        Assert.Equal(0, q.Node.Taken);
        await TensorCallIntegrationTests.WaitUntil(() => q.Client.LeaseTables.OwnedCount == 0, "the argument lease to end");
    }

    [Fact]
    public async Task ALeasedReplyThatBreaksARule_FailsLocally_BeforeAnythingIsLoaded()
    {
        foreach (var handleApi in new[] { false, true })
        {
            await using var q = await StartAsync();
            var reads = TensorCallIntegrationTests.CountReads(q.Client);

            var hang = handleApi
                ? q.Remote._InvokeLeased(q.Function("Hang"), Array.Empty<object>())
                : q.Remote._Invoke(q.Function("Hang"), Array.Empty<object>());

            var value = Leases.ComposeLeasedReply(
                Refused(1, new TensorHead(TruIdentifier.Float32, new[] { 32, 32 })),
                new CallComposeOptions { Connection = q.Server, SenderParity = LeaseParity.Odd }).Value;
            q.Server.Send(ReplyPacket(EpPacketReply.Leased, LastCallback(q.Client), value));

            AssertRefusal(await Failure(hang), Rule1);
            Assert.Equal(0, reads.Value);
            await TensorCallIntegrationTests.WaitUntil(() => q.Client.LeaseTables.HeldCount == 0, "the handles to be released");
            Assert.True(q.Client.IsConnected);
        }
    }

    // ---- a relay ---------------------------------------------------------------------------------

    /// <summary>
    /// origin &lt;- relay -&gt; downstream: the relay's warehouse holds its connection to the
    /// origin, so the origin's resource is served downstream through it.
    /// </summary>
    sealed class Relayed : IAsyncDisposable
    {
        public required Quantized Origin { get; init; }
        public required EpServer Server { get; init; }
        public required EpConnection Downstream { get; init; }
        public required EpConnection RelayEnd { get; init; }
        public required EpResource ViaRelay { get; init; }

        /// <summary>The relay's connection to the origin.</summary>
        public EpConnection Upstream => Origin.Client;

        public ushort Function(string name) => ViaRelay.Instance.Definition.GetFunctionDefByName(name).Index;
        public ushort Property(string name) => ViaRelay.Instance.Definition.GetPropertyDefByName(name).Index;

        public async ValueTask DisposeAsync()
        {
            try { Downstream.Destroy(); } catch { }
            try { Server.Destroy(); } catch { }
            await Origin.DisposeAsync();
        }
    }

    static int _relayPort = 15700;

    static async Task<Relayed> StartRelayAsync()
    {
        var origin = await StartAsync();

        var relayWarehouse = origin.Cluster.ClientWarehouse;
        await relayWarehouse.Put("sys", new MemoryStore());

        // A write to the relayed resource is the relay's to allow.
        var permissions = new AllowPropertySetPermissions();
        relayWarehouse.RegisterManager(permissions);
        origin.Remote.Instance.Managers.Add(permissions);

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

        var downstream = await new Warehouse().Get<EpConnection>(
            $"ep://localhost:{server.Port}",
            new EpConnectionContext
            {
                AuthenticationMode = AuthenticationMode.None,
                EncryptionMode = EncryptionMode.None,
            });

        await TensorCallIntegrationTests.WaitUntil(() => server.Connections.Count == 1
            && server.Connections.First().IsLeaseSessionOpen
            && downstream.IsLeaseSessionOpen, "the relay's end");

        var viaRelay = (EpResource)await Task.Run(async () =>
            await downstream.Get(origin.Client.Instance!.Name + "/sys/quantized")).WaitAsync(Timeout);

        return new Relayed
        {
            Origin = origin,
            Server = server,
            Downstream = downstream,
            RelayEnd = server.Connections.First(),
            ViaRelay = viaRelay,
        };
    }

    [Fact]
    public async Task ARelay_ForwardsAnArgumentUnchecked_AndTheBindingNodesMessageComesBack()
    {
        await using var relay = await StartRelayAsync();
        var entry = Reject("scale-null");
        var message = entry.GetProperty("message").GetString()!;
        var record = Read(entry.GetProperty("hex").GetString()!);

        var upstreamSent = TensorCallIntegrationTests.Capture(relay.Upstream);
        int Forwarded() => TensorCallIntegrationTests.Snapshot(upstreamSent).Count(packet => IsRequest(packet, EpPacketRequest.InvokeFunction));

        // Inline, from a caller that does not check: the relay passes it on, the origin refuses it,
        // and its message arrives as it was written.
        AssertRefusal(await Failure(relay.Downstream.SendRequest(EpPacketRequest.InvokeFunction,
            relay.ViaRelay.ResourceInstanceId, relay.Function("Take"), new object[] { record }, null!)), message);
        Assert.Equal(1, Forwarded());

        // Leased: the relay forwards the heads, and the origin refuses them before loading anything.
        relay.Downstream.InlineTensorLimit = 64;
        var leased = new QuantizedTensor
        {
            Scale = new Tensor<float>(new[] { 1f }, Array.Empty<int>()),
            Values = new Tensor<float>(32, 32),
        };
        AssertRefusal(await Failure(relay.Downstream.InvokeWith(relay.ViaRelay.ResourceInstanceId, relay.Function("Take"),
            new object[] { leased }, new EpCallOptions { Forward = true })), Rule1);
        Assert.Equal(2, Forwarded());

        Assert.Equal(0, relay.Origin.Node.Taken);
        Assert.True(relay.Downstream.IsConnected);
    }

    // ---- rule 0: integer fields sent as other types ---------------------------------------------

    public static IEnumerable<object[]> FieldRecords()
        => Fixture.GetProperty("quantizedFields").EnumerateArray()
            .Select(x => new object[] { x.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(FieldRecords))]
    public async Task AnIntegerField_IsJudgedByTheTypeItWasSentAs_AtTheNode_DirectlyAndThroughARelay(string name)
    {
        var entry = Fixture.GetProperty("quantizedFields").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        var message = entry.GetProperty("message").ValueKind == JsonValueKind.String
            ? entry.GetProperty("message").GetString()
            : null;
        var record = Read(entry.GetProperty("hex").GetString()!);

        await using var relay = await StartRelayAsync();
        var q = relay.Origin;

        if (message == null)
        {
            // Accepted: the field came as an integer type, so the node takes the record with it
            // read by value, as it would with the declared type, and answers with it.
            var echoed = Assert.IsType<QuantizedTensor>(await Await(q.Client.SendRequest(EpPacketRequest.InvokeFunction,
                q.Remote.ResourceInstanceId, q.Function("Take"), new object[] { record }, null!)));
            Assert.Null(QuantizedTensor.DescribeInvalid(echoed));
            Assert.Equal(1, q.Node.Taken);
            var received = Assert.IsType<QuantizedTensor>(q.Node.Received);
            Assert.Equal(record.Dequantize().ToArray(), received.Dequantize().ToArray());
            return;
        }

        // Sent unchecked as an argument, in either form: the node refuses it with rule 0's message.
        AssertRefusal(await Failure(q.Client.SendRequest(EpPacketRequest.InvokeFunction,
            q.Remote.ResourceInstanceId, q.Function("Take"), new object[] { record }, null!)), message);
        AssertRefusal(await Failure(q.Client.SendRequest(EpPacketRequest.InvokeFunction,
            q.Remote.ResourceInstanceId, q.Function("Take"), new Map<byte, object> { [0] = record }, null!)), message);

        // The caller's own call refuses it before sending.
        AssertRefusal(await Failure(q.Client.InvokeWith(q.Remote.ResourceInstanceId, q.Function("Take"),
            new object[] { record }, new EpCallOptions())), message);

        // Through a relay, which forwards it unchecked and as it was received: the origin's message
        // comes back unchanged.
        var upstreamSent = TensorCallIntegrationTests.Capture(relay.Upstream);
        AssertRefusal(await Failure(relay.Downstream.SendRequest(EpPacketRequest.InvokeFunction,
            relay.ViaRelay.ResourceInstanceId, relay.Function("Take"), new object[] { record }, null!)), message);
        Assert.Equal(1, TensorCallIntegrationTests.Snapshot(upstreamSent).Count(packet => IsRequest(packet, EpPacketRequest.InvokeFunction)));

        Assert.Equal(0, q.Node.Taken);
        Assert.True(q.Client.IsConnected);
        Assert.True(relay.Downstream.IsConnected);
    }

    [Fact]
    public async Task ARelay_PassesOnAResultUnchecked_AndTheCallerRefusesIt()
    {
        await using var relay = await StartRelayAsync();
        var entry = Reject("scale-null");

        // The origin checks its own return values, so the record is forged as its reply to the
        // relay's forwarded call.
        var upstreamSent = TensorCallIntegrationTests.Capture(relay.Upstream);
        var relaySent = TensorCallIntegrationTests.Capture(relay.RelayEnd);
        var hang = relay.ViaRelay._Invoke(relay.Function("Hang"), Array.Empty<object>());

        byte[] forwarded = null!;
        await TensorCallIntegrationTests.WaitUntil(() =>
            (forwarded = TensorCallIntegrationTests.Snapshot(upstreamSent)
                .FirstOrDefault(packet => IsRequest(packet, EpPacketRequest.InvokeFunction))!) != null, "the forwarded call");
        var callback = BitConverter.ToUInt32(forwarded, 1);
        relay.Origin.Server.Send(ReplyPacket(EpPacketReply.Completed, callback, Convert.FromHexString(entry.GetProperty("hex").GetString()!)));

        AssertRefusal(await Failure(hang), entry.GetProperty("message").GetString()!);

        // The relay answered with the record, not with an error of its own: the caller refused it.
        var replies = TensorCallIntegrationTests.Snapshot(relaySent).Where(packet => packet[0] >> 6 == 2).ToArray();
        Assert.Contains(replies, packet => (packet[0] & 0x1F) == (byte)EpPacketReply.Completed);
        Assert.DoesNotContain(replies, packet => (packet[0] & 0x1F) == (byte)EpPacketReply.ExecutionError);
    }

    [Fact]
    public async Task ARelay_ChecksAWriteToARelayedResource()
    {
        await using var relay = await StartRelayAsync();
        var valid = PerChannel();
        relay.Origin.Node.Weights = valid;

        var entry = Reject("scale-null");
        var upstreamSent = TensorCallIntegrationTests.Capture(relay.Upstream);

        AssertRefusal(await Failure(relay.Downstream.SendSetProperty(relay.ViaRelay.ResourceInstanceId,
            relay.Property("Weights"), Read(entry.GetProperty("hex").GetString()!))), entry.GetProperty("message").GetString()!);

        // The relay's own proxy refused it: nothing went on to the origin.
        Assert.DoesNotContain(TensorCallIntegrationTests.Snapshot(upstreamSent), packet => IsRequest(packet, EpPacketRequest.SetProperty));
        Assert.Same(valid, relay.Origin.Node.Weights);
    }

    // ---- the live exchange ---------------------------------------------------------------------

    static Tensor<float> Scalar(float value) => new(new[] { value }, Array.Empty<int>());

    [Fact]
    public async Task NegateAndDouble_ReturnsFp8RecordsExactly()
    {
        await using var q = await StartAsync();

        // 1, NaN, -0, the largest finite value and the smallest subnormal.
        var e4m3 = new QuantizedTensor
        {
            Scale = Scalar(0.25f),
            Values = new Tensor<Float8E4M3>(new byte[] { 0x38, 0x7F, 0x80, 0x7E, 0x01 }.Select(Float8E4M3.FromBits).ToArray(), 5),
        };
        var e5m2 = new QuantizedTensor
        {
            Blocks = QuantizedTensor.PerAxis(2, 1),
            Scale = new Tensor<float>(new[] { 0.5f, 3f, 1e-3f, 7f, 0.125f }, 5),
            Values = new Tensor<Float8E5M2>(new byte[] { 0x3C, 0x7E, 0x80, 0x7B, 0x01 }.Select(Float8E5M2.FromBits).ToArray(), 1, 5),
        };

        var first = Assert.IsType<QuantizedTensor>(await Await(q.Remote._Invoke(q.Function("NegateAndDouble"), new object[] { e4m3 })));
        Assert.Equal(new byte[] { 0xB8, 0xFF, 0x00, 0xFE, 0x81 },
            Assert.IsType<Tensor<Float8E4M3>>(first.Values).ToArray().Select(x => x.Bits).ToArray());
        Assert.Equal(new[] { 0.5f }, Assert.IsType<Tensor<float>>(first.Scale).ToArray());
        Assert.Null(first.Blocks);

        var second = Assert.IsType<QuantizedTensor>(await Await(q.Remote._Invoke(q.Function("NegateAndDouble"), new object[] { e5m2 })));
        Assert.Equal(new byte[] { 0xBC, 0xFE, 0x00, 0xFB, 0x81 },
            Assert.IsType<Tensor<Float8E5M2>>(second.Values).ToArray().Select(x => x.Bits).ToArray());
        Assert.Equal(new[] { 1f, 6f, 2e-3f, 14f, 0.25f }, Assert.IsType<Tensor<float>>(second.Scale).ToArray());
        Assert.Equal(new uint[] { 0, 1 }, second.Blocks);
    }

    [Fact]
    public async Task Fp8AndQuantizedProperties_AreReadByTheOtherSide()
    {
        await using var q = await StartAsync();

        q.Node.Small = new Tensor<Float8E4M3>(new byte[] { 0x38, 0xC0, 0x7E, 0x7F }.Select(Float8E4M3.FromBits).ToArray(), 4);
        q.Node.Wide = new Tensor<Float8E5M2>(new byte[] { 0x3C, 0xC0, 0x7B, 0x7C, 0x7E }.Select(Float8E5M2.FromBits).ToArray(), 5);
        var record = Read("88294601ffffffffffffff000800880749" + "0a000000803e880f491a020200000002000000" + "38c0307e080000");
        q.Node.Weights = record;

        await TensorCallIntegrationTests.WaitUntil(() => q.Value("Small") is Tensor<Float8E4M3>
            && q.Value("Wide") is Tensor<Float8E5M2> && q.Value("Weights") is QuantizedTensor, "the properties");

        Assert.Equal(new byte[] { 0x38, 0xC0, 0x7E, 0x7F }, ((Tensor<Float8E4M3>)q.Value("Small")!).ToArray().Select(x => x.Bits));
        Assert.Equal(new byte[] { 0x3C, 0xC0, 0x7B, 0x7C, 0x7E }, ((Tensor<Float8E5M2>)q.Value("Wide")!).ToArray().Select(x => x.Bits));
        AssertSame(record, q.Value("Weights"));
        Assert.Equal(new[] { 0.25f, -0.5f, 0.125f, 112f }, ((QuantizedTensor)q.Value("Weights")!).Dequantize().ToArray());
    }
}
