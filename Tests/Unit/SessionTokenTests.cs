using System.Reflection;
using System.Text.Json;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;

namespace Esiur.Tests.Unit;

/// <summary>
/// Session tokens without a connection (docs/session-token.md): what is no id, secret or key, and
/// every handshake that fails. The values that go right are in the shared fixture, and
/// <see cref="TensorConformanceFixtureTests"/> checks them.
/// </summary>
public class SessionTokenTests
{
    // ---- the vectors, the first of the fixture --------------------------------------------

    static readonly JsonElement Vector = TensorConformanceFixtureTests.Fixture.GetProperty("tokenHandshakes")[0];
    static readonly JsonElement Derived = TensorConformanceFixtureTests.Fixture.GetProperty("tokenDerivations")[0];

    static byte[] BytesOf(JsonElement entry, string property) => Convert.FromHexString(entry.GetProperty(property).GetString()!);

    static readonly byte[] VectorSessionKey = BytesOf(Derived, "sessionKey");
    static readonly byte[] VectorIdBytes = BytesOf(Derived, "idBytes");
    static readonly string VectorIdText = Vector.GetProperty("id").GetString()!;
    static readonly string VectorSecret = Vector.GetProperty("secret").GetString()!;
    static readonly string VectorVerifier = Vector.GetProperty("verifier").GetString()!;
    static readonly byte[] InitiatorNonce = BytesOf(Vector, "initiatorNonce");
    static readonly byte[] ResponderNonce = BytesOf(Vector, "responderNonce");

    static string Hex(byte[] value) => Convert.ToHexString(value).ToLowerInvariant();

    [Fact]
    public void ANewIdIsWrittenAs22CharactersOfBase64UrlWithoutPadding()
    {
        var id = SessionTokenDerivation.NewIdBytes();
        Assert.Equal(16, id.Length);
        var text = SessionTokenDerivation.EncodeId(id);
        Assert.Equal(22, text.Length);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", text);
    }

    [Fact]
    public void NoTextIsNoId() => Assert.False(SessionTokenDerivation.TryDecodeId(null, out _));

    [Fact]
    public void TheLabelKeepsTheSecretApartFromAPlainHashOfTheSameInput()
        => Assert.NotEqual(Hex(SessionTokenDerivation.DeriveSecret(VectorSessionKey, VectorIdBytes)),
            Hex(PasswordAuthenticationHandler.ComputeSha3(VectorSessionKey.Concat(VectorIdBytes).ToArray())));

    [Fact]
    public void TheDerivationsRefuseWhatIsNotAKeyAnIdOrASecret()
    {
        Assert.Throws<ArgumentException>(() => SessionTokenDerivation.DeriveSecret(Array.Empty<byte>(), VectorIdBytes));
        Assert.Throws<ArgumentException>(() => SessionTokenDerivation.DeriveSecret(VectorSessionKey, new byte[15]));
        Assert.Throws<ArgumentException>(() => SessionTokenDerivation.DeriveVerifier(new byte[31]));
    }

    // ---- the handshake ------------------------------------------------------------------

    static void SetNonce(IAuthenticationHandler handler, byte[] nonce)
        => typeof(PasswordAuthenticationHandler)
            .GetField("_localNonce", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(handler, nonce.Clone());

    static object[] DataOf(AuthenticationResult result) => ((List<object>)result.AuthenticationData).ToArray();

    static SessionTokenRecord VectorRecord(DateTime now) => new()
    {
        Id = VectorIdText,
        Verifier = Convert.FromHexString(VectorVerifier),
        Identity = "tester",
        Domain = "test",
        Issued = now,
        Expiry = now.AddHours(1),
        LastUsed = now,
    };

    static (IAuthenticationHandler Initiator, IAuthenticationHandler Responder) VectorPair(
        SessionTokenAuthenticationProvider node, SessionToken token)
    {
        var client = new SessionTokenCredentialProvider(token);
        var initiator = client.CreateAuthenticationHandler(new AuthenticationContext
        {
            Direction = AuthenticationDirection.Initiator,
            Mode = AuthenticationMode.InitializerIdentity,
            Domain = "test",
            HostName = "localhost",
            InitiatorIdentity = VectorIdText,
        });
        var responder = node.CreateAuthenticationHandler(new AuthenticationContext
        {
            Direction = AuthenticationDirection.Responder,
            Mode = AuthenticationMode.InitializerIdentity,
            Domain = "test",
        });

        SetNonce(initiator, InitiatorNonce);
        SetNonce(responder, ResponderNonce);
        return (initiator, responder);
    }

    public static IEnumerable<object[]> UnusableTokens()
    {
        var now = DateTime.UtcNow;
        yield return new object[] { "unknown", null! };
        var expired = VectorRecord(now.AddHours(-2));
        yield return new object[] { "expired", expired };
        var otherDomain = VectorRecord(now);
        otherDomain.Domain = "elsewhere";
        yield return new object[] { "another domain", otherDomain };
    }

    [Theory]
    [MemberData(nameof(UnusableTokens))]
    public async Task AnUnusableId_RunsTheWholeHandshakeAndFailsAsAWrongSecretDoes(string what, SessionTokenRecord? stored)
    {
        var store = new InMemorySessionTokenStore();
        if (stored != null)
            await store.Add(stored);
        var node = new SessionTokenAuthenticationProvider(store);
        var right = new SessionToken(VectorIdText, Convert.FromHexString(VectorSecret), DateTime.UtcNow.AddHours(1));

        var (initiator, responder) = VectorPair(node, right);
        var reply = responder.Process(DataOf(initiator.Process(null)));

        // The same answer as for a known id: a nonce, an empty salt and a 32-byte challenge.
        Assert.True(reply.Ruling == AuthenticationRuling.InProgress, what);
        var data = DataOf(reply);
        Assert.Equal(3, data.Length);
        Assert.Empty((byte[])data[1]);
        Assert.Equal(32, ((byte[])data[2]).Length);

        // The initiator finds the challenge wrong, as it does for a wrong secret.
        Assert.Equal(AuthenticationRuling.Failed, initiator.Process(data).Ruling);

        // And a wrong secret for a usable id looks the same up to there.
        var good = new InMemorySessionTokenStore();
        await good.Add(VectorRecord(DateTime.UtcNow));
        var wrong = new SessionToken(VectorIdText, new byte[32], DateTime.UtcNow.AddHours(1));
        var (wrongInitiator, wrongResponder) = VectorPair(new SessionTokenAuthenticationProvider(good), wrong);
        var wrongReply = wrongResponder.Process(DataOf(wrongInitiator.Process(null)));
        Assert.Equal(AuthenticationRuling.InProgress, wrongReply.Ruling);
        Assert.Equal(3, DataOf(wrongReply).Length);
        Assert.Equal(AuthenticationRuling.Failed, wrongInitiator.Process(DataOf(wrongReply)).Ruling);
    }

    [Fact]
    public void AnUnknownId_GetsTheSameDummyVerifierEachTime()
    {
        var node = new SessionTokenAuthenticationProvider(new InMemorySessionTokenStore());
        var first = node.GetHostedAccountCredential(VectorIdText, "test");
        var second = node.GetHostedAccountCredential(VectorIdText, "test");
        var other = node.GetHostedAccountCredential(SessionTokenDerivation.EncodeId(new byte[16]), "test");

        Assert.Equal(first.Hash, second.Hash);
        Assert.NotEqual(first.Hash, other.Hash);
        Assert.Empty(first.Salt);
        Assert.Equal(32, first.Hash.Length);
    }

    [Theory]
    [InlineData(AuthenticationMode.ResponderIdentity)]
    [InlineData(AuthenticationMode.DualIdentity)]
    public void EveryModeButInitializerIdentity_FailsTheHandshake(AuthenticationMode mode)
    {
        var node = new SessionTokenAuthenticationProvider(new InMemorySessionTokenStore());
        var responder = node.CreateAuthenticationHandler(new AuthenticationContext
        {
            Direction = AuthenticationDirection.Responder,
            Mode = mode,
            Domain = "test",
        });

        Assert.Equal(AuthenticationRuling.Failed,
            responder.Process(new object[] { InitiatorNonce, VectorIdText }).Ruling);

        var client = new SessionTokenCredentialProvider(
            new SessionToken(VectorIdText, Convert.FromHexString(VectorSecret), DateTime.UtcNow.AddHours(1)));
        var initiator = client.CreateAuthenticationHandler(new AuthenticationContext
        {
            Direction = AuthenticationDirection.Initiator,
            Mode = mode,
            Domain = "test",
            InitiatorIdentity = VectorIdText,
        });
        Assert.Equal(AuthenticationRuling.Failed, initiator.Process(null).Ruling);
    }

    [Fact]
    public void ASaltThatIsNotEmpty_FailsTheInitiator()
    {
        var client = new SessionTokenCredentialProvider(
            new SessionToken(VectorIdText, Convert.FromHexString(VectorSecret), DateTime.UtcNow.AddHours(1)));
        var initiator = client.CreateAuthenticationHandler(new AuthenticationContext
        {
            Direction = AuthenticationDirection.Initiator,
            Mode = AuthenticationMode.InitializerIdentity,
            Domain = "test",
            InitiatorIdentity = VectorIdText,
        });
        SetNonce(initiator, InitiatorNonce);
        initiator.Process(null);

        Assert.Equal(AuthenticationRuling.Failed,
            initiator.Process(new object[] { ResponderNonce, new byte[] { 1 }, new byte[32] }).Ruling);
    }

    [Fact]
    public void ThePasswordProtocol_IsUnchanged()
    {
        var provider = new PasswordAuthenticationProvider();
        Assert.Equal("password-sha3-v1", provider.DefaultName);
        var handler = provider.CreateAuthenticationHandler(new AuthenticationContext
        {
            Direction = AuthenticationDirection.Responder,
            Mode = AuthenticationMode.DualIdentity,
        });
        Assert.Equal("password-sha3-v1", handler.Protocol);
    }

    [Fact]
    public void TheClientsTokenNeverShowsItsSecretAsText()
    {
        var token = new SessionToken(VectorIdText, Convert.FromHexString(VectorSecret), new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc));
        Assert.DoesNotContain(VectorSecret[..8], token.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(VectorIdText, token.ToString());
    }
}
