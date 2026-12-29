using System.Net.Sockets;
using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;
using Esiur.Tests.Unit.Integration;

namespace Esiur.Tests.Unit;

/// <summary>
/// Values nested deeper than a stack holds, as the bytes a hostile peer would send: no composer is
/// asked to write them. Run by <see cref="StackProbe"/>, each in a process of its own.
/// </summary>
internal static class NestedValueScenarios
{
    public static readonly string[] Shapes =
    {
        "list", "resource-list", "record-list", "typed-list", "tuple", "map", "dynamic-map", "typedef",
    };

    /// <summary><paramref name="depth"/> values, each the only item of the one around it.</summary>
    public static byte[] Nest(string shape, int depth)
    {
        // The header without the length bits, what comes before the inner value and what follows it.
        (byte Identifier, byte[] Before, byte[] After) level = shape switch
        {
            "list" => (0x42, Array.Empty<byte>(), Array.Empty<byte>()),
            "resource-list" => (0x43, Array.Empty<byte>(), Array.Empty<byte>()),
            "record-list" => (0x44, Array.Empty<byte>(), Array.Empty<byte>()),
            // TypedList<Dynamic>: its own type is two levels deep whatever it holds.
            "typed-list" => (0x80, new byte[] { 0x48, 0x01 }, Array.Empty<byte>()),
            // Tuple2<Dynamic, Dynamic>, the second null.
            "tuple" => (0x80, new byte[] { 0x50, 0x01, 0x01 }, new byte[] { 0x00 }),
            // TypedMap<UInt8, Dynamic>: one key, 0; the values are a block of their own.
            "map" => (0x80, new byte[] { 0x51, 0x03, 0x01, 0xC9, 0x02, 0x08, 0x00 }, Array.Empty<byte>()),
            // Map: one key, 0, and its value.
            "dynamic-map" => (0x46, new byte[] { 0x08, 0x00 }, Array.Empty<byte>()),
            "typedef" => (0x81, Array.Empty<byte>(), Array.Empty<byte>()),
            _ => throw new ArgumentException(shape),
        };

        // An empty list, or an empty map where only a map is taken.
        var core = shape == "typedef" ? new byte[] { 0x88, 0x05, 0x51, 0x03, 0x01, 0xC1, 0xC1 } : new byte[] { 0x42 };

        var fronts = new List<byte[]>(depth);
        long length = core.Length;

        for (var i = 1; i < depth; i++)
        {
            var front = level.Before;

            if (shape == "map")
                front = front.Concat(Header(0xC1, length)).ToArray();

            length += front.Length + level.After.Length;
            var header = Header(level.Identifier, length);
            length += header.Length;
            fronts.Add(header.Concat(front).ToArray());
        }

        var value = new byte[length];
        var at = 0;

        for (var i = fronts.Count - 1; i >= 0; i--)
        {
            fronts[i].CopyTo(value, at);
            at += fronts[i].Length;
        }

        core.CopyTo(value, at);
        at += core.Length;

        for (var i = 0; i < fronts.Count; i++)
        {
            level.After.CopyTo(value, at);
            at += level.After.Length;
        }

        return value;
    }

    static byte[] Header(byte identifier, long length)
    {
        var bytes = new List<byte>();
        for (var rest = length; rest > 0; rest >>= 8)
            bytes.Insert(0, (byte)rest);
        bytes.Insert(0, (byte)(identifier | bytes.Count << 3));
        return bytes.ToArray();
    }

    /// <summary>Parses the value in every way a connection does; each has to refuse it.</summary>
    public static void Run(string shape, int depth)
    {
        var value = Nest(shape, depth);
        var warehouse = new Warehouse();

        // What is asked for is the refusal of the depth and not of the length.
        Refuses("sync", () => Codec.ParseSync(value, 0, warehouse));
        Refuses("sync, without a warehouse", () => Codec.ParseSync(value, 0, null));
        Refuses("async", () => Failure(Codec.ParseAsync(value, 0, null, null)));
        Refuses("async, framed", () => Failure(Codec.Parse(PlainTdu.Parse(value, 0, (uint)value.Length), null, null)));
    }

    static void Failure(object parsed) => Assert.IsAssignableFrom<AsyncReply>(parsed).Wait(10_000);

    static void Refuses(string how, Action parse)
    {
        Exception? refusal = null;
        try { parse(); }
        catch (Exception exception) { refusal = exception; }

        for (var cause = refusal; cause != null; cause = cause.InnerException)
            if (cause is ParserLimitException)
                return;

        throw new InvalidOperationException($"The {how} parser gave {refusal?.ToString() ?? "a value"}.");
    }

    /// <summary>
    /// Sends the value before any sign-in to a node that takes no anonymous session, and then signs
    /// in to see that the node is still there.
    /// </summary>
    public static async Task Handshake(string form, int depth)
    {
        await using var cluster = await IntegrationCluster.StartAsync(_ => Task.CompletedTask);
        Assert.False(cluster.Server.AllowUnauthorizedAccess);

        // The method of the packet (EpAuthPacket), 0x20 saying that a value follows.
        var (packet, value) = form switch
        {
            // The headers themselves.
            "initialize-anonymous" => ((byte)0x20, Nest("list", depth)),
            "initialize" => ((byte)(0x20 | (byte)AuthenticationMode.InitializerIdentity << 2), Nest("map", depth)),
            // Well-formed headers, the value in the authentication data of them.
            "authentication-data" => ((byte)(0x20 | (byte)AuthenticationMode.InitializerIdentity << 2),
                Headers(Nest("list", depth))),
            "handshake" => ((byte)((byte)EpAuthPacketMethod.Handshake | 0x20), Nest("list", depth)),
            "final-handshake" => ((byte)((byte)EpAuthPacketMethod.FinalHandshake | 0x20), Nest("tuple", depth)),
            "key-rotation" => ((byte)((byte)EpAuthPacketMethod.KeyRotation | 0x20), Nest("typed-list", depth)),
            // As many items as the limits let through, none inside another.
            "flat" => ((byte)((byte)EpAuthPacketMethod.Handshake | 0x20),
                Header(0x42, depth).Concat(Enumerable.Repeat((byte)0x01, depth)).ToArray()),
            "error" => ((byte)((byte)EpAuthPacketMethod.ErrorTerminate | 0x20), Nest("list", depth)),
            _ => throw new ArgumentException(form),
        };

        using (var client = new TcpClient())
        {
            await client.ConnectAsync("127.0.0.1", cluster.Port);
            var stream = client.GetStream();
            await stream.WriteAsync(new[] { packet }.Concat(value).ToArray());

            // Refused: the node ends the connection. What it can read may be answered in any way.
            var buffer = new byte[4096];
            try
            {
                while (await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(form == "flat" ? 2 : 20)) > 0)
                {
                }
            }
            catch (IOException)
            {
                // A reset is an end too.
            }
            catch (TimeoutException) when (form == "flat")
            {
            }
        }

        var warehouse = new Warehouse();
        warehouse.RegisterAuthenticationProvider(new TestClientAuthProvider());
        var connection = await Task.Run(async () => await warehouse.Get<EpConnection>(
            $"ep://localhost:{cluster.Port}", new EpConnectionContext
            {
                AuthenticationMode = AuthenticationMode.InitializerIdentity,
                Identity = "tester",
                Domain = "test",
                AuthenticationProtocol = PasswordAuthenticationProvider.ProtocolName,
            })).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(connection);
        connection.Destroy();
    }

    /// <summary>The headers of a client, with a value of our own as its authentication data.</summary>
    static byte[] Headers(byte[] authenticationData)
    {
        var headers = new Map<byte, object>
        {
            [(byte)EpAuthPacketHeader.Domain] = "test",
            [(byte)EpAuthPacketHeader.AuthenticationProtocol] = PasswordAuthenticationProvider.ProtocolName,
            [(byte)EpAuthPacketHeader.AuthenticationData] = new WireField(null!, authenticationData),
        };
        return Codec.Compose(headers, new Warehouse(), null);
    }

    /// <summary>Sends the value as each request of a signed-in client takes one.</summary>
    public static async Task Request(string shape, int depth)
    {
        await using var cluster = await IntegrationCluster.StartAsync(
            warehouse => LargeValueScenarios.Serve(warehouse, Array.Empty<LargeLeaf>()));
        var remote = (EpResource)await LargeValueScenarios.Await(cluster.Connection.Get("sys/large"));
        var value = new WireField(null!, Nest(shape, depth));
        var definition = remote.Instance.Definition;

        // An argument and a property value are refused by name, and the connection stays.
        await Refused(remote._Invoke(definition.GetFunctionDefByName("Describe").Index, new object[] { value }));
        await Refused(cluster.Connection.SendRequest(EpPacketRequest.SetProperty,
            remote.ResourceInstanceId, definition.GetPropertyDefByName("Value").Index, value));
        Assert.Equal("3", await LargeValueScenarios.Await(remote._Invoke(
            definition.GetFunctionDefByName("Describe").Index, new object[] { "3" })));

        static async Task Refused(AsyncReply reply)
        {
            var error = await Assert.ThrowsAnyAsync<AsyncException>(() => LargeValueScenarios.Await(reply));
            Assert.True(error.Code is ExceptionCode.ParserLimitExceeded or ExceptionCode.ParseError, error.ToString());
        }
    }

    /// <summary>Replies that complete one another, as the attaches of a chain of resources do.</summary>
    public static void Replies(string form, int count)
    {
        var replies = Enumerable.Range(0, count).Select(_ => new AsyncReply<int>()).ToArray();
        using var ended = new ManualResetEventSlim();
        var last = 0;
        var failed = form == "errors";

        for (var i = 0; i < count - 1; i++)
        {
            var next = replies[i + 1];

            if (form == "awaits")
                Follow(replies[i], next);
            else
                replies[i].Then(value => next.Trigger(value + 1)).Error(next.TriggerError);
        }

        replies[^1].Then(value => { last = value; ended.Set(); }).Error(_ => { last = count; ended.Set(); });

        if (failed)
            replies[0].TriggerError(new Exception("first"));
        else
            replies[0].Trigger(1);

        Assert.True(ended.Wait(20_000));
        Assert.Equal(count, last);

        static async void Follow(AsyncReply<int> reply, AsyncReply<int> next) => next.Trigger(await reply + 1);
    }
}
