using System.Reflection;
using Esiur.Data;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;

namespace Esiur.Tests.Unit;

/// <summary>
/// The fixed functions of session tokens (docs/session-token.md, "Conformance vectors"): the id
/// text, the secret, the verifier, a whole <c>token-sha3-v1</c> handshake with fixed nonces, and
/// the bytes of one <c>Token</c> Issue. The expected values were computed apart from this library
/// (Python's hashlib) and are what esiur-ts must produce too.
/// </summary>
public class SessionTokenTests
{
    // ---- the vectors ----------------------------------------------------------------------

    internal static readonly byte[] VectorSessionKey = Enumerable.Range(0, 64).Select(x => (byte)x).ToArray();
    internal static readonly byte[] VectorIdBytes = Convert.FromHexString("fbffbf00112233445566778899aabbcc");
    internal const string VectorIdText = "-_-_ABEiM0RVZneImaq7zA";
    internal const string VectorSecret = "973db98266eaf86831a7940d5ab4d88698a922bd54fc288e1929e70fc1ab77e6";
    internal const string VectorVerifier = "c76f38ba14598e10038d709748e9a8b69c8aa6edd1dfd2fb3df6e161102fb4e2";

    static readonly byte[] InitiatorNonce = Enumerable.Range(0x20, 20).Select(x => (byte)x).ToArray();
    static readonly byte[] ResponderNonce = Enumerable.Range(0x40, 20).Select(x => (byte)x).ToArray();
    const string ResponderChallenge = "d6be480d953384c4723110fb4bf4530a4874ac5317d4faae0b8c095cb3c76e3f";
    const string InitiatorChallenge = "adf63453417c7bc1c68d94bf451c7b9a44d7ba412a9cc30a00663eba075df3ae";
    const string HandshakeSessionKey = "ae0ff60a6a92a14a71188b86ad05eae59d230ddada9557a1ae82994f3cc30a1e"
                                     + "2f4cbf8093896e3dfa078657dfb2ad272b90b2841a1176ceacd05ca3b708fa79";

    static string Hex(byte[] value) => Convert.ToHexString(value).ToLowerInvariant();

    [Fact]
    public void TheIdIsWrittenAs22CharactersOfBase64UrlWithoutPadding()
    {
        Assert.Equal(VectorIdText, SessionTokenDerivation.EncodeId(VectorIdBytes));
        Assert.True(SessionTokenDerivation.TryDecodeId(VectorIdText, out var decoded));
        Assert.Equal(VectorIdBytes, decoded);

        var id = SessionTokenDerivation.NewIdBytes();
        Assert.Equal(16, id.Length);
        var text = SessionTokenDerivation.EncodeId(id);
        Assert.Equal(22, text.Length);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-_-_ABEiM0RVZneImaq7z")]        // 21
    [InlineData("-_-_ABEiM0RVZneImaq7zA=")]      // 23
    [InlineData("-_-_ABEiM0RVZneImaq7zA==")]     // padded
    [InlineData("+/+/ABEiM0RVZneImaq7zA")]       // base64, not base64url
    [InlineData("-_-_ABEiM0RVZneImaq7zB")]       // bits beyond the 16 bytes
    [InlineData("-_-_ABEiM0RVZneImaq7z.")]
    public void OnlyTheCanonicalTextOfAnIdIsRead(string? text)
        => Assert.False(SessionTokenDerivation.TryDecodeId(text, out _));

    [Fact]
    public void TheSecretAndTheVerifierMatchTheVectors()
    {
        var secret = SessionTokenDerivation.DeriveSecret(VectorSessionKey, VectorIdBytes);
        Assert.Equal(VectorSecret, Hex(secret));
        Assert.Equal(VectorVerifier, Hex(SessionTokenDerivation.DeriveVerifier(secret)));

        // The label keeps the secret apart from a plain hash of the same input.
        Assert.NotEqual(VectorSecret, Hex(PasswordAuthenticationHandler.ComputeSha3(VectorSessionKey.Concat(VectorIdBytes).ToArray())));
    }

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

    internal static SessionTokenRecord VectorRecord(DateTime now) => new()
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
        SessionTokenAuthenticationProvider node, SessionToken token, string? identity = VectorIdText)
    {
        var client = new SessionTokenCredentialProvider(token);
        var initiator = client.CreateAuthenticationHandler(new AuthenticationContext
        {
            Direction = AuthenticationDirection.Initiator,
            Mode = AuthenticationMode.InitializerIdentity,
            Domain = "test",
            HostName = "localhost",
            InitiatorIdentity = identity,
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

    [Fact]
    public async Task AHandshakeWithFixedNonces_MatchesTheVectorItemForItem()
    {
        var store = new InMemorySessionTokenStore();
        await store.Add(VectorRecord(DateTime.UtcNow));
        var node = new SessionTokenAuthenticationProvider(store);
        var token = new SessionToken(VectorIdText, Convert.FromHexString(VectorSecret), DateTime.UtcNow.AddHours(1));

        var (initiator, responder) = VectorPair(node, token);
        Assert.Equal("token-sha3-v1", initiator.Protocol);
        Assert.Equal("token-sha3-v1", responder.Protocol);

        // Initiator: [nonce, id].
        var first = initiator.Process(null);
        Assert.Equal(AuthenticationRuling.InProgress, first.Ruling);
        var firstData = DataOf(first);
        Assert.Equal(2, firstData.Length);
        Assert.Equal(Hex(InitiatorNonce), Hex((byte[])firstData[0]));
        Assert.Equal(VectorIdText, firstData[1]);

        // Responder: [nonce, empty salt, SHA3(responderNonce ‖ verifier ‖ initiatorNonce)].
        var second = responder.Process(firstData);
        Assert.Equal(AuthenticationRuling.InProgress, second.Ruling);
        var secondData = DataOf(second);
        Assert.Equal(3, secondData.Length);
        Assert.Equal(Hex(ResponderNonce), Hex((byte[])secondData[0]));
        Assert.Empty((byte[])secondData[1]);
        Assert.Equal(ResponderChallenge, Hex((byte[])secondData[2]));

        // Initiator: [SHA3(initiatorNonce ‖ verifier ‖ responderNonce)] and the session key.
        var third = initiator.Process(secondData);
        Assert.Equal(AuthenticationRuling.Succeeded, third.Ruling);
        var thirdData = DataOf(third);
        Assert.Single(thirdData);
        Assert.Equal(InitiatorChallenge, Hex((byte[])thirdData[0]));
        Assert.Equal(HandshakeSessionKey, Hex(third.SessionKey));
        Assert.Equal(VectorIdText, third.LocalIdentity);

        // Responder: the same key; the remote identity is the id until Login maps it.
        var fourth = responder.Process(thirdData);
        Assert.Equal(AuthenticationRuling.Succeeded, fourth.Ruling);
        Assert.Equal(HandshakeSessionKey, Hex(fourth.SessionKey));
        Assert.Equal(VectorIdText, fourth.RemoteIdentity);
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

    // ---- the request ----------------------------------------------------------------------

    internal static readonly DateTime VectorExpiry = new DateTime(2026, 12, 14, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AnIssueAndItsReply_HaveTheseBytes()
    {
        var warehouse = new Warehouse();

        // Request 0xD with a value (0x60 | 0x0D), callback 7: [0, 28800, "Chrome on Windows"].
        var request = Codec.ComposePacket(0x60 | 0x0D, 7,
            new object[] { (byte)0, (uint)28800, "Chrome on Windows" }, warehouse, null);

        // Reply Completed with a value (0xA0 | 0x00), callback 7: [Id, Expiry].
        var reply = Codec.ComposePacket(0xA0 | 0x00, 7,
            new object[] { VectorIdText, VectorExpiry }, warehouse, null);

        // Reply to a Revoke: [Count].
        var revoke = Codec.ComposePacket(0xA0 | 0x00, 7, new object[] { (uint)1 }, warehouse, null);

        Assert.Equal(IssueRequestBytes, Hex(request));
        Assert.Equal(IssueReplyBytes, Hex(reply));
        Assert.Equal(RevokeReplyBytes, Hex(revoke));
    }

    internal const string IssueRequestBytes = "6d070000004a18080010807049114368726f6d65206f6e2057696e646f7773";
    internal const string IssueReplyBytes = "a0070000004a2149162d5f2d5f414245694d3052565a6e65496d6171377a41230060a7d51c5adf08";
    internal const string RevokeReplyBytes = "a0070000004a020801";
}
