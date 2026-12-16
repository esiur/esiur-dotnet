using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;

namespace Esiur.Tests.Unit;

// The token sections (docs/session-token.md, "Conformance vectors"). Which of the requests a node
// refuses is checked against one, in SessionTokenIntegrationTests.
public partial class TensorConformanceFixtureTests
{
    static string Text(JsonElement entry, string property) => entry.GetProperty(property).GetString()!;

    [Theory]
    [MemberData(nameof(Names), "tokenDerivations")]
    public void TokenDerivation(string name)
    {
        var entry = Entry("tokenDerivations", name);
        var idBytes = Bytes(entry, "idBytes");

        Assert.Equal(Text(entry, "id"), SessionTokenDerivation.EncodeId(idBytes));
        Assert.True(SessionTokenDerivation.TryDecodeId(Text(entry, "id"), out var decoded));
        Assert.Equal(idBytes, decoded);

        var secret = SessionTokenDerivation.DeriveSecret(Bytes(entry, "sessionKey"), idBytes);
        Assert.Equal(Text(entry, "secret"), Hex(secret));
        Assert.Equal(Text(entry, "verifier"), Hex(SessionTokenDerivation.DeriveVerifier(secret)));
    }

    [Theory]
    [MemberData(nameof(Names), "tokenIdRejects")]
    public void TokenIdReject(string name)
        => Assert.False(SessionTokenDerivation.TryDecodeId(Text(Entry("tokenIdRejects", name), "text"), out _));

    /// <summary>Each side is given the message of the fixture, not the one the other side made.</summary>
    [Theory]
    [MemberData(nameof(Names), "tokenHandshakes")]
    public async Task TokenHandshake(string name)
    {
        var entry = Entry("tokenHandshakes", name);
        var id = Text(entry, "id");
        var domain = Text(entry, "domain");
        var messages = entry.GetProperty("messages").EnumerateArray().Select(x => x.GetString()!).ToArray();

        var store = new InMemorySessionTokenStore();
        await store.Add(new SessionTokenRecord
        {
            Id = id,
            Verifier = Bytes(entry, "verifier"),
            Identity = "tester",
            Domain = domain,
            Issued = DateTime.UtcNow,
            Expiry = DateTime.UtcNow.AddHours(1),
            LastUsed = DateTime.UtcNow,
        });
        var token = new SessionToken(id, Bytes(entry, "secret"), DateTime.UtcNow.AddHours(1));

        var initiator = new SessionTokenCredentialProvider(token).CreateAuthenticationHandler(new AuthenticationContext
        {
            Direction = AuthenticationDirection.Initiator,
            Mode = AuthenticationMode.InitializerIdentity,
            Domain = domain,
            HostName = "localhost",
            InitiatorIdentity = id,
        });
        var responder = new SessionTokenAuthenticationProvider(store).CreateAuthenticationHandler(new AuthenticationContext
        {
            Direction = AuthenticationDirection.Responder,
            Mode = AuthenticationMode.InitializerIdentity,
            Domain = domain,
        });
        SetNonce(initiator, "initiatorNonce");
        SetNonce(responder, "responderNonce");

        void SetNonce(IAuthenticationHandler handler, string property)
            => typeof(PasswordAuthenticationHandler)
                .GetField("_localNonce", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(handler, Bytes(entry, property));

        static string Composed(AuthenticationResult result)
            => Hex(Codec.Compose(result.AuthenticationData, Warehouse.Default, null));

        Assert.Equal("token-sha3-v1", initiator.Protocol);
        Assert.Equal("token-sha3-v1", responder.Protocol);

        Assert.Equal(messages[0], Composed(initiator.Process(null)));
        Assert.Equal(messages[1], Composed(responder.Process(Parse(Convert.FromHexString(messages[0])))));

        var third = initiator.Process(Parse(Convert.FromHexString(messages[1])));
        Assert.Equal(AuthenticationRuling.Succeeded, third.Ruling);
        Assert.Equal(messages[2], Composed(third));
        Assert.Equal(Text(entry, "sessionKey"), Hex(third.SessionKey));
        Assert.Equal(id, third.LocalIdentity);

        // The remote identity is the id until Login maps it.
        var last = responder.Process(Parse(Convert.FromHexString(messages[2])));
        Assert.Equal(AuthenticationRuling.Succeeded, last.Ruling);
        Assert.Equal(Text(entry, "sessionKey"), Hex(last.SessionKey));
        Assert.Equal(id, last.RemoteIdentity);
    }

    public static IEnumerable<object[]> ComposedTokenRequests()
        => Names("tokenRequests").Where(x => Entry("tokenRequests", (string)x[0]).GetProperty("composed").GetBoolean());

    [Theory]
    [MemberData(nameof(ComposedTokenRequests))]
    public void TokenRequest(string name)
    {
        var entry = Entry("tokenRequests", name);
        var arguments = entry.GetProperty("arguments").EnumerateArray().Select((x, at) => x.ValueKind switch
        {
            JsonValueKind.Null => null!,
            JsonValueKind.String => x.GetString()!,
            _ => at == 0 ? (object)x.GetByte() : x.GetUInt32(),
        }).ToArray();

        Assert.Equal(JsonValueKind.Null, entry.GetProperty("error").ValueKind);
        Assert.Equal(Text(entry, "packet"), Hex(Codec.ComposePacket((byte)(0x60 | (byte)EpPacketRequest.Token),
            entry.GetProperty("callbackId").GetUInt32(), arguments, Warehouse.Default, null)));
    }

    [Theory]
    [MemberData(nameof(Names), "tokenReplies")]
    public void TokenReply(string name)
    {
        var entry = Entry("tokenReplies", name);
        var values = entry.TryGetProperty("count", out var count)
            ? new object[] { count.GetUInt32() }
            : new object[]
            {
                Text(entry, "id"),
                DateTime.Parse(Text(entry, "expiry"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            };
        var data = Bytes(entry, "packet");

        Assert.Equal(Hex(data), Hex(Codec.ComposePacket((byte)(0xA0 | (byte)EpPacketReply.Completed),
            entry.GetProperty("callbackId").GetUInt32(), values, Warehouse.Default, null)));

        var read = (object[])Parse(data[5..]);
        if (values.Length == 1)
            Assert.Equal((uint)values[0], Convert.ToUInt32(Assert.Single(read)));
        else
            Assert.Equal(values, read);
    }
}
