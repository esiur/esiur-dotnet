using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;

namespace Esiur.Tests.Unit.Integration;

/// <summary>
/// Session tokens over live connections (docs/session-token.md): issue with a password session,
/// sign in with the token, renew, revoke, and every refusal.
/// </summary>
[Collection("Integration")]
public class SessionTokenIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // What the initiator reports when the responder's challenge is wrong: for a wrong password,
    // and for a token id that is unknown, expired, idle, revoked or renewed alike.
    const string WrongSecret = "Connection closed before session establishment completed.";

    sealed class Node : IAsyncDisposable
    {
        public required IntegrationCluster Cluster { get; init; }
        public required SessionTokenAuthenticationProvider Provider { get; init; }
        public required InMemorySessionTokenStore Store { get; init; }
        public List<EpConnection> Clients { get; } = new();

        public EpConnection Password => Cluster.Connection;

        public async ValueTask DisposeAsync()
        {
            foreach (var client in Clients)
                try { client.Destroy(); } catch { }
            await Cluster.DisposeAsync();
        }
    }

    static async Task<Node> StartAsync(Action<SessionTokenOptions>? configure = null, bool anonymous = false,
        Func<InMemorySessionTokenStore, SessionTokenOptions, SessionTokenAuthenticationProvider>? create = null)
    {
        var store = new InMemorySessionTokenStore();
        var options = new SessionTokenOptions();
        configure?.Invoke(options);
        var provider = create?.Invoke(store, options) ?? new SessionTokenAuthenticationProvider(store, options);

        var cluster = await IntegrationCluster.StartAsync(async warehouse =>
            {
                warehouse.RegisterAuthenticationProvider(provider);
                await warehouse.Put("sys/item", new RateLimitedResource());
            },
            anonymous: anonymous,
            serverCreated: server => server.AllowedAuthenticationProviders =
                server.AllowedAuthenticationProviders.Append(SessionTokenAuthenticationProvider.ProtocolName).ToArray())
            .WaitAsync(Timeout);

        return new Node { Cluster = cluster, Provider = provider, Store = store };
    }

    static async Task<EpConnection> ConnectAsync(Node node, SessionTokenCredentialProvider credentials,
        bool autoReconnect = false)
    {
        var warehouse = new Warehouse();
        var connection = await Task.Run(async () => await warehouse.Get<EpConnection>(
            $"ep://localhost:{node.Cluster.Port}",
            new EpConnectionContext
            {
                AuthenticationMode = AuthenticationMode.InitializerIdentity,
                Identity = credentials.Token?.Id,
                Domain = "test",
                AuthenticationProvider = credentials,
                AutoReconnect = autoReconnect,
                ReconnectInterval = 1,
            })).WaitAsync(Timeout);
        node.Clients.Add(connection);
        return connection;
    }

    static Task<EpConnection> ConnectAsync(Node node, SessionToken token, bool autoReconnect = false)
        => ConnectAsync(node, new SessionTokenCredentialProvider(token), autoReconnect);

    static async Task<Exception> RefusedAsync(Func<Task> connect)
    {
        try
        {
            await connect().WaitAsync(Timeout);
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            return ex;
        }

        throw new Xunit.Sdk.XunitException("The connection was not refused.");
    }

    static async Task<AsyncException> ErrorOf(Func<Task> request)
    {
        try
        {
            await Task.Run(request).WaitAsync(Timeout);
        }
        catch (AsyncException ex)
        {
            return ex;
        }

        throw new Xunit.Sdk.XunitException("The request did not fail.");
    }

    static Task<AsyncException> RequestErrorOf(Func<AsyncReply> request)
        => ErrorOf(async () => { await request(); });

    static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    static async Task<Session> ServerSessionAsync(Node node, string tokenId)
    {
        Session? session = null;
        await WaitUntilAsync(() =>
            (session = node.Cluster.Server.Connections
                .Select(x => x.Session)
                .FirstOrDefault(x => x?.TokenId == tokenId && x.Authenticated)) != null,
            $"the session of {tokenId}");
        return session!;
    }

    static Task<SessionToken> Issue(EpConnection connection, TimeSpan? lifetime = null, string? label = null)
        => Task.Run(async () => await connection.RequestToken(lifetime, label));

    // ---- the feature ---------------------------------------------------------------------

    [Fact]
    public async Task ANodeWithAStore_ListsSessionToken()
    {
        await using var node = await StartAsync();

        Assert.True(node.Password.Supports(EpFeature.SessionToken));
        // The client has no store and does not list it.
        Assert.False(Assert.Single(node.Cluster.Server.Connections).Supports(EpFeature.SessionToken));
    }

    [Fact]
    public async Task APeerWithoutTheFeature_IsNeverSentToken()
    {
        await using var cluster = await IntegrationCluster.StartAsync(
            async warehouse => await warehouse.Put("sys/item", new RateLimitedResource())).WaitAsync(Timeout);

        Assert.False(cluster.Connection.Supports(EpFeature.SessionToken));

        // Refused here, with the caller's own message: the node, which answers
        // "Session tokens are not supported.", never saw a request.
        var issue = await ErrorOf(() => Issue(cluster.Connection));
        Assert.Equal(ExceptionCode.NotSupported, issue.Code);
        Assert.Contains("does not list the SessionToken feature", issue.Message);

        var renew = await ErrorOf(async () => await cluster.Connection.RenewToken());
        Assert.Equal(ExceptionCode.NotSupported, renew.Code);
        var revoke = await ErrorOf(async () => await cluster.Connection.RevokeToken());
        Assert.Equal(ExceptionCode.NotSupported, revoke.Code);
    }

    // ---- issue and sign in -----------------------------------------------------------------

    [Fact]
    public async Task ATokenFromAPasswordSession_SignsInAsTheAccountWithItsAttributes()
    {
        await using var node = await StartAsync();

        var token = await Issue(node.Password, TimeSpan.FromHours(1), "Chrome on Windows");
        Assert.Equal(22, token.Id.Length);
        Assert.Equal(32, token.Secret.Length);
        Assert.InRange(token.Expiry, DateTime.UtcNow.AddMinutes(59), DateTime.UtcNow.AddMinutes(61));

        // The node keeps the verifier of the secret the client computed, and not the secret.
        var record = (await node.Store.Find(token.Id))!;
        Assert.Equal(SessionTokenDerivation.DeriveVerifier(token.Secret), record.Verifier);
        Assert.Equal("tester", record.Identity);
        Assert.Equal("test", record.Domain);
        Assert.Equal("Chrome on Windows", record.Label);

        Assert.True(await node.Provider.SetAttributes(token.Id, new Map<string, object> { ["actingAs"] = "boss" }));

        var client = await ConnectAsync(node, token);
        Assert.NotNull(await Task.Run(async () => await client.Get("sys/item")).WaitAsync(Timeout));

        var session = await ServerSessionAsync(node, token.Id);
        Assert.Equal("tester", session.RemoteIdentity);
        Assert.Equal("boss", session.Variables["actingAs"]);
        Assert.Equal(64, session.Key.Length);

        // A password session is not a token session.
        var passwordSession = node.Cluster.Server.Connections.Select(x => x.Session).First(x => x.TokenId == null);
        Assert.Equal("tester", passwordSession.RemoteIdentity);

        // The login touched the token.
        Assert.True((await node.Store.Find(token.Id))!.LastUsed >= record.LastUsed);
    }

    [Fact]
    public async Task ATokenSession_CanItselfIssueAToken()
    {
        await using var node = await StartAsync();

        var first = await Issue(node.Password);
        var client = await ConnectAsync(node, first);
        var second = await Issue(client);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("tester", (await node.Store.Find(second.Id))!.Identity);
        await ConnectAsync(node, second);
    }

    [Fact]
    public async Task TheLifetime_IsTheNodesToCap()
    {
        await using var node = await StartAsync(options =>
        {
            options.DefaultLifetime = TimeSpan.FromHours(2);
            options.MaximumLifetime = TimeSpan.FromDays(14);
        });

        var byDefault = await Issue(node.Password);
        Assert.InRange(byDefault.Expiry, DateTime.UtcNow.AddHours(2).AddMinutes(-1), DateTime.UtcNow.AddHours(2).AddMinutes(1));

        var capped = await Issue(node.Password, TimeSpan.FromDays(100));
        Assert.InRange(capped.Expiry, DateTime.UtcNow.AddDays(14).AddMinutes(-1), DateTime.UtcNow.AddDays(14).AddMinutes(1));
    }

    [Fact]
    public async Task CanIssue_RefusesWithAccessDeniedAndMaySetAttributes()
    {
        var asked = new List<SessionTokenRequest>();
        await using var node = await StartAsync(options => options.CanIssue = (session, request) =>
        {
            asked.Add(request);
            request.Attributes = new Map<string, object> { ["remember"] = request.Label == "remember" };
            return request.Label != "refuse";
        });

        var refused = await ErrorOf(() => Issue(node.Password, label: "refuse"));
        Assert.Equal(ExceptionCode.AccessDenied, refused.Code);

        var token = await Issue(node.Password, label: "remember");
        Assert.Equal(true, (await node.Store.Find(token.Id))!.Attributes!["remember"]);
        Assert.All(asked, x => Assert.Equal(SessionTokenAction.Issue, x.Action));
    }

    // ---- renew -----------------------------------------------------------------------------

    [Fact]
    public async Task Renew_ReplacesTheTokenAndKeepsItsOpenSessions()
    {
        await using var node = await StartAsync();

        var old = await Issue(node.Password, TimeSpan.FromHours(3), "laptop");
        await node.Provider.SetAttributes(old.Id, new Map<string, object> { ["actingAs"] = "boss" });

        var credentials = new SessionTokenCredentialProvider(old);
        var client = await ConnectAsync(node, credentials);
        var other = await ConnectAsync(node, old);
        var session = await ServerSessionAsync(node, old.Id);

        var renewed = await Task.Run(async () => await client.RenewToken()).WaitAsync(Timeout);
        Assert.NotEqual(old.Id, renewed.Id);
        Assert.InRange(renewed.Expiry, DateTime.UtcNow.AddHours(3).AddMinutes(-1), DateTime.UtcNow.AddHours(3).AddMinutes(1));

        // The connection's own credentials now hold the new token.
        Assert.Same(renewed, credentials.Token);

        // The old token is gone; the new one has its label and attributes.
        Assert.Null(await node.Store.Find(old.Id));
        var record = (await node.Store.Find(renewed.Id))!;
        Assert.Equal("laptop", record.Label);
        Assert.Equal("boss", record.Attributes!["actingAs"]);

        // Both open sessions survive and are sessions of the new token.
        Assert.True(client.IsConnected);
        Assert.True(other.IsConnected);
        Assert.Equal(renewed.Id, session.TokenId);
        Assert.Equal(2, node.Provider.OpenSessions(renewed.Id));
        Assert.NotNull(await Task.Run(async () => await other.Get("sys/item")).WaitAsync(Timeout));

        // The old token is refused; the new one signs in.
        var refused = await RefusedAsync(() => ConnectAsync(node, old));
        Assert.Equal(WrongSecret, refused.Message);
        await ConnectAsync(node, renewed);
    }

    [Fact]
    public async Task RenewFromAPasswordSession_NeedsAnId()
    {
        await using var node = await StartAsync();

        var error = await ErrorOf(async () => await node.Password.RenewToken());
        Assert.Equal(ExceptionCode.UserOrTokenNotFound, error.Code);
    }

    // ---- revoke ----------------------------------------------------------------------------

    [Fact]
    public async Task RevokeWithNull_SignsOutAndClosesTheSessionsOfTheToken()
    {
        await using var node = await StartAsync();

        var token = await Issue(node.Password);
        var credentials = new SessionTokenCredentialProvider(token);
        var client = await ConnectAsync(node, credentials, autoReconnect: true);
        var other = await ConnectAsync(node, token);
        await ServerSessionAsync(node, token.Id);

        var count = await Task.Run(async () => await client.RevokeToken()).WaitAsync(Timeout);
        Assert.Equal(1, count);
        Assert.Null(credentials.Token);
        Assert.Null(await node.Store.Find(token.Id));

        // Both sessions of the token close; the password session stays.
        await WaitUntilAsync(() => !client.IsConnected && !other.IsConnected, "the token's sessions to close");
        Assert.True(node.Password.IsConnected);

        // The client does not come back with a token it no longer has.
        await Task.Delay(1500);
        Assert.False(client.IsConnected);

        var refused = await RefusedAsync(() => ConnectAsync(node, token));
        Assert.Equal(WrongSecret, refused.Message);
    }

    [Fact]
    public async Task RevokeById_FromAnotherSessionOfTheAccount_ClosesTheTokensSessions()
    {
        await using var node = await StartAsync();

        var token = await Issue(node.Password);
        var client = await ConnectAsync(node, token);
        await ServerSessionAsync(node, token.Id);

        Assert.Equal(1, await Task.Run(async () => await node.Password.RevokeToken(token.Id)).WaitAsync(Timeout));
        await WaitUntilAsync(() => !client.IsConnected, "the token's session to close");
        Assert.True(node.Password.IsConnected);
    }

    [Fact]
    public async Task WithCloseSessionsOnRevokeOff_TheSessionsStay()
    {
        await using var node = await StartAsync(options => options.CloseSessionsOnRevoke = false);

        var token = await Issue(node.Password);
        var client = await ConnectAsync(node, token);
        await ServerSessionAsync(node, token.Id);

        Assert.Equal(1, await Task.Run(async () => await node.Password.RevokeToken(token.Id)).WaitAsync(Timeout));
        await Task.Delay(500);
        Assert.True(client.IsConnected);
        Assert.NotNull(await Task.Run(async () => await client.Get("sys/item")).WaitAsync(Timeout));

        await RefusedAsync(() => ConnectAsync(node, token));
    }

    [Fact]
    public async Task RevokeAll_ByTheNode_ClosesEverySessionOfTheAccount()
    {
        await using var node = await StartAsync();

        var first = await Issue(node.Password);
        var second = await Issue(node.Password);
        var a = await ConnectAsync(node, first);
        var b = await ConnectAsync(node, second);
        await ServerSessionAsync(node, first.Id);
        await ServerSessionAsync(node, second.Id);

        Assert.Equal(2, await node.Provider.RevokeAll("tester", "test"));
        await WaitUntilAsync(() => !a.IsConnected && !b.IsConnected, "the sessions to close");
        Assert.Equal(0, node.Store.Count);
    }

    [Fact]
    public async Task ATokenOfAnotherIdentity_IsNotFound()
    {
        await using var node = await StartAsync();

        var now = DateTime.UtcNow;
        var foreign = new SessionTokenRecord
        {
            Id = SessionTokenDerivation.EncodeId(SessionTokenDerivation.NewIdBytes()),
            Verifier = new byte[32],
            Identity = "someone-else",
            Domain = "test",
            Issued = now,
            Expiry = now.AddHours(1),
            LastUsed = now,
        };
        await node.Store.Add(foreign);

        var renew = await RequestErrorOf(() => node.Password.SendRequest(EpPacketRequest.Token, (byte)1, foreign.Id));
        Assert.Equal(ExceptionCode.UserOrTokenNotFound, renew.Code);

        var revoke = await ErrorOf(async () => await node.Password.RevokeToken(foreign.Id));
        Assert.Equal(ExceptionCode.UserOrTokenNotFound, revoke.Code);

        // Answered exactly as an id nobody has.
        var unknown = await ErrorOf(async () => await node.Password.RevokeToken(SessionTokenDerivation.EncodeId(new byte[16])));
        Assert.Equal(revoke.Code, unknown.Code);
        Assert.Equal(revoke.Message, unknown.Message);

        Assert.NotNull(await node.Store.Find(foreign.Id));
    }

    [Fact]
    public async Task RevokeWithNullFromAPasswordSession_IsNotFound()
    {
        await using var node = await StartAsync();

        var error = await ErrorOf(async () => await node.Password.RevokeToken());
        Assert.Equal(ExceptionCode.UserOrTokenNotFound, error.Code);
        Assert.True(node.Password.IsConnected);
    }

    // ---- the session a token was issued to -----------------------------------------------------

    static Session PasswordSession(Node node)
        => node.Cluster.Server.Connections.Select(x => x.Session).Single(x => x.TokenId == null);

    static Task<SessionToken> RenewAs(EpConnection connection)
        => Task.Run(async () => await connection.RenewToken());

    [Fact]
    public async Task AnIssue_IsRecordedOnTheSessionThatAsked_AndTheLastOneCounts()
    {
        await using var node = await StartAsync();
        var session = PasswordSession(node);
        Assert.Null(session.IssuedTokenId);

        var first = await Issue(node.Password);
        Assert.Equal(first.Id, session.IssuedTokenId);
        Assert.Null(session.TokenId);

        var second = await Issue(node.Password);
        Assert.Equal(second.Id, session.IssuedTokenId);
        Assert.Equal(1, node.Provider.IssuedSessions());

        // A session opened with a token was issued none, until it asks for one of its own.
        var client = await ConnectAsync(node, second);
        var tokenSession = await ServerSessionAsync(node, second.Id);
        Assert.Null(tokenSession.IssuedTokenId);
        var own = await Issue(client);
        Assert.Equal(second.Id, tokenSession.TokenId);
        Assert.Equal(own.Id, tokenSession.IssuedTokenId);
        Assert.Equal(second.Id, session.IssuedTokenId);
    }

    [Fact]
    public async Task ARefusedIssue_LeavesTheRecordedTokenAsItWas()
    {
        var allow = true;
        await using var node = await StartAsync(options => options.CanIssue = (_, _) => allow);

        var token = await Issue(node.Password);
        allow = false;
        await ErrorOf(() => Issue(node.Password));
        Assert.Equal(token.Id, PasswordSession(node).IssuedTokenId);
        Assert.Equal(1, node.Provider.IssuedSessions());
    }

    [Fact]
    public async Task ARenewal_MovesTheRecordedToken_WhoeverAskedForIt()
    {
        await using var node = await StartAsync();
        var session = PasswordSession(node);
        var token = await Issue(node.Password);

        // From a session opened with it: that session stays a session of the token.
        var client = await ConnectAsync(node, token);
        var tokenSession = await ServerSessionAsync(node, token.Id);
        var renewed = await RenewAs(client);
        Assert.Equal(renewed.Id, session.IssuedTokenId);
        Assert.Null(session.TokenId);
        Assert.Equal(renewed.Id, tokenSession.TokenId);
        Assert.Null(tokenSession.IssuedTokenId);

        // From the password session itself, by id.
        await Task.Run(async () => await node.Password.SendRequest(EpPacketRequest.Token, (byte)1, renewed.Id))
            .WaitAsync(Timeout);
        var again = Assert.Single(await node.Provider.List("tester", "test"));
        Assert.NotEqual(renewed.Id, again.Id);
        Assert.Equal(again.Id, session.IssuedTokenId);
        Assert.Equal(again.Id, tokenSession.TokenId);
        Assert.Equal(1, node.Provider.IssuedSessions());
    }

    [Fact]
    public async Task ByDefault_ARevokeLeavesTheSessionTheTokenWasIssuedTo_AndItsRecord()
    {
        await using var node = await StartAsync();
        var session = PasswordSession(node);
        var token = await Issue(node.Password);

        Assert.Equal(1, await node.Provider.Revoke(token.Id));
        await Task.Delay(300);
        Assert.True(node.Password.IsConnected);
        Assert.Equal(token.Id, session.IssuedTokenId);

        // The token the session was not opened with is still not what a Revoke with no id means.
        await Issue(node.Password);
        var error = await ErrorOf(async () => await node.Password.RevokeToken());
        Assert.Equal(ExceptionCode.UserOrTokenNotFound, error.Code);
    }

    [Theory]
    [InlineData("client")]
    [InlineData("node")]
    [InlineData("all")]
    public async Task WithCloseIssuingSessionOnRevoke_TheWholeSignInEnds(string revokedBy)
    {
        await using var node = await StartAsync(options => options.CloseIssuingSessionOnRevoke = true);
        var token = await Issue(node.Password);
        var client = await ConnectAsync(node, token);
        await ServerSessionAsync(node, token.Id);
        // Renewed first: the new token still leads to the password session.
        var renewed = await RenewAs(client);

        var count = revokedBy switch
        {
            "client" => await Task.Run(async () => await client.RevokeToken()).WaitAsync(Timeout),
            "node" => await node.Provider.Revoke(renewed.Id),
            _ => await node.Provider.RevokeAll("tester", "test"),
        };

        Assert.Equal(1, count);
        await WaitUntilAsync(() => !client.IsConnected && !node.Password.IsConnected, "the sign-in to end");
        await WaitUntilAsync(() => node.Provider.IssuedSessions() == 0, "the sessions to be forgotten");
    }

    [Fact]
    public async Task WithCloseIssuingSessionOnRevoke_TheSessionThatRevokesGetsItsAnswer_AndOtherSignInsStay()
    {
        await using var node = await StartAsync(options => options.CloseIssuingSessionOnRevoke = true);
        var token = await Issue(node.Password);
        var other = await ConnectAsync(node, token);
        var otherToken = await Issue(other);
        var third = await ConnectAsync(node, otherToken);
        await ServerSessionAsync(node, otherToken.Id);

        Assert.Equal(1, await Task.Run(async () => await node.Password.RevokeToken(token.Id)).WaitAsync(Timeout));
        await WaitUntilAsync(() => !node.Password.IsConnected && !other.IsConnected, "the sign-in to end");
        Assert.True(third.IsConnected);
    }

    [Fact]
    public async Task WithCloseIssuingSessionOnRevoke_ATokenRemovedToMakeRoomClosesNothing()
    {
        await using var node = await StartAsync(options =>
        {
            options.CloseIssuingSessionOnRevoke = true;
            options.MaximumTokensPerIdentity = 1;
        });
        var session = PasswordSession(node);
        var first = await Issue(node.Password);
        var client = await ConnectAsync(node, first);
        await ServerSessionAsync(node, first.Id);

        var second = await Issue(client);
        Assert.Null(await node.Store.Find(first.Id));
        await Task.Delay(300);
        Assert.True(node.Password.IsConnected);
        Assert.Equal(first.Id, session.IssuedTokenId);

        Assert.Equal(1, await node.Provider.Revoke(second.Id));
        await WaitUntilAsync(() => !client.IsConnected, "the session the second was issued to");
        Assert.True(node.Password.IsConnected);
    }

    // A store that answers Add only after something else happened to the token it holds.
    sealed class SlowStore(InMemorySessionTokenStore inner) : ISessionTokenStore
    {
        public Func<SessionTokenRecord, Task>? Stored;
        public Func<Task>? Found;

        public AsyncReply<bool> Add(SessionTokenRecord token) => AddAsync(token);

        async AsyncReply<bool> AddAsync(SessionTokenRecord token)
        {
            var added = await inner.Add(token);
            if (Stored != null)
                await Stored(token);
            return added;
        }

        public AsyncReply<SessionTokenRecord?> Find(string id) => FindAsync(id);

        async AsyncReply<SessionTokenRecord?> FindAsync(string id)
        {
            var found = await inner.Find(id);
            if (Found != null)
                await Found();
            return found;
        }

        public AsyncReply<bool> Touch(string id, DateTime lastUsed) => inner.Touch(id, lastUsed);
        public AsyncReply<bool> Replace(string oldId, SessionTokenRecord token) => inner.Replace(oldId, token);
        public AsyncReply<int> Remove(string id) => inner.Remove(id);
        public AsyncReply<int> RemoveAll(string identity, string domain) => inner.RemoveAll(identity, domain);
        public AsyncReply<SessionTokenRecord[]> List(string identity, string domain) => inner.List(identity, domain);
        public AsyncReply<bool> SetAttributes(string id, Map<string, object> attributes) => inner.SetAttributes(id, attributes);
    }

    static Session AskingSession(List<bool> closed) => new()
    {
        Authenticated = true,
        RemoteIdentity = "tester",
        Key = new byte[64],
        CloseConnection = () => closed.Add(true),
    };

    [Fact]
    public async Task ARevokeWhileTheTokenIsBeingStored_StillClosesTheSessionThatAsked()
    {
        var store = new SlowStore(new InMemorySessionTokenStore());
        var provider = new SessionTokenAuthenticationProvider(store,
            new SessionTokenOptions { CloseIssuingSessionOnRevoke = true });
        store.Stored = async _ => Assert.Equal(1, await provider.RevokeAll("tester", ""));

        var closed = new List<bool>();
        await provider.Issue(AskingSession(closed), null, null);
        Assert.Single(closed);
    }

    [Fact]
    public async Task ASessionThatEndsWhileItsTokenIsBeingStored_IsNotKept()
    {
        var store = new SlowStore(new InMemorySessionTokenStore());
        var provider = new SessionTokenAuthenticationProvider(store);
        var session = AskingSession(new List<bool>());
        store.Stored = _ => { session.End(); return Task.CompletedTask; };

        var token = await provider.Issue(session, null, null);
        Assert.Equal(token.Id, session.IssuedTokenId);
        Assert.Equal(0, provider.IssuedSessions());

        // Nor one whose connection was gone before the store was asked.
        await provider.Issue(session, null, null);
        Assert.Equal(0, provider.IssuedSessions());
    }

    // The documented way to add a check: override Login and ask the base first.
    sealed class RefusingProvider(ISessionTokenStore store, SessionTokenOptions options)
        : SessionTokenAuthenticationProvider(store, options)
    {
        public override AsyncReply<bool> Login(Session session) => RefuseAsync(session);

        async AsyncReply<bool> RefuseAsync(Session session)
        {
            Assert.True(await base.Login(session));
            return false;
        }
    }

    [Fact]
    public async Task ALoginAnOverrideRefuses_IsForgotten()
    {
        await using var node = await StartAsync(create: (store, options) => new RefusingProvider(store, options));
        var token = await Issue(node.Password);

        for (var i = 0; i < 3; i++)
            await RefusedAsync(() => ConnectAsync(node, token));

        await WaitUntilAsync(() => node.Provider.OpenSessions(token.Id) == 0, "the refused sessions to be forgotten");
    }

    [Fact]
    public async Task ASessionThatEndsWhileItsTokenIsLookedUp_IsNotKept()
    {
        var store = new SlowStore(new InMemorySessionTokenStore());
        var provider = new SessionTokenAuthenticationProvider(store);
        var token = await provider.Issue(AskingSession(new List<bool>()), null, null);

        var session = new Session { Authenticated = true, RemoteIdentity = token.Id };
        store.Found = () =>
        {
            Assert.Equal(1, provider.OpenSessions(token.Id));
            session.End();
            return Task.CompletedTask;
        };

        await provider.Login(session);
        Assert.Equal(0, provider.OpenSessions(token.Id));

        // Nor one whose connection was gone before the login.
        store.Found = null;
        var gone = new Session { Authenticated = true, RemoteIdentity = token.Id };
        gone.End();
        Assert.False(await provider.Login(gone));
        Assert.Equal(0, provider.OpenSessions(token.Id));
    }

    [Fact]
    public async Task ALoginRefusedAfterARenewMovedIt_IsNotKeptUnderTheNewId()
    {
        var store = new SlowStore(new InMemorySessionTokenStore());
        var provider = new SessionTokenAuthenticationProvider(store);
        var asking = AskingSession(new List<bool>());
        var token = await provider.Issue(asking, null, null);

        SessionTokenRecord? renewed = null;
        store.Found = async () =>
        {
            store.Found = null;
            renewed = await provider.Renew(asking, token.Id);
            throw new InvalidOperationException("The store failed.");
        };

        var session = new Session { Authenticated = true, RemoteIdentity = token.Id };
        await Assert.ThrowsAnyAsync<Exception>(async () => await provider.Login(session));
        Assert.Equal(0, provider.OpenSessions(token.Id));
        Assert.Equal(0, provider.OpenSessions(renewed!.Id));
    }

    [Fact]
    public async Task ASessionThatEnds_IsForgotten_AndKeepsItsRecord()
    {
        await using var node = await StartAsync();
        var session = PasswordSession(node);
        var token = await Issue(node.Password);
        Assert.Equal(1, node.Provider.IssuedSessions());

        node.Password.Destroy();
        await WaitUntilAsync(() => node.Provider.IssuedSessions() == 0, "the session to be forgotten");
        Assert.Equal(token.Id, session.IssuedTokenId);
        Assert.NotNull(await node.Store.Find(token.Id));
    }

    [Fact]
    public async Task SetAttributes_LeavesTheLiveSessionsOfTheToken_WhichTheApplicationCanFind()
    {
        await using var node = await StartAsync();
        var token = await Issue(node.Password);
        await ConnectAsync(node, token);
        await ServerSessionAsync(node, token.Id);

        Assert.True(await node.Provider.SetAttributes(token.Id, new Map<string, object> { ["actingAs"] = "boss" }));

        var live = node.Cluster.Server.Connections.Select(x => x.Session)
            .Where(x => (x.TokenId ?? x.IssuedTokenId) == token.Id).ToArray();
        Assert.Equal(2, live.Length);
        Assert.All(live, x => Assert.False(x.Variables.ContainsKey("actingAs")));
    }

    // ---- refusals at login -------------------------------------------------------------------

    [Fact]
    public async Task AnUnknownId_FailsLikeAWrongPassword()
    {
        await using var node = await StartAsync();

        var unknown = new SessionToken(SessionTokenDerivation.EncodeId(SessionTokenDerivation.NewIdBytes()),
            new byte[32], DateTime.UtcNow.AddHours(1));
        var tokenError = await RefusedAsync(() => ConnectAsync(node, unknown));

        var wrongPassword = await RefusedAsync(async () =>
        {
            var warehouse = new Warehouse();
            warehouse.RegisterAuthenticationProvider(new WrongPasswordProvider());
            await warehouse.Get<EpConnection>($"ep://localhost:{node.Cluster.Port}", new EpConnectionContext
            {
                AuthenticationMode = AuthenticationMode.InitializerIdentity,
                Identity = "tester",
                Domain = "test",
            });
        });

        Assert.Equal(wrongPassword.GetType(), tokenError.GetType());
        Assert.Equal(wrongPassword.Message, tokenError.Message);
        Assert.Equal(WrongSecret, tokenError.Message);
    }

    [Fact]
    public async Task AnExpiredToken_IsRefused()
    {
        await using var node = await StartAsync();

        var token = await Issue(node.Password, TimeSpan.FromSeconds(1));
        await Task.Delay(1500);

        var refused = await RefusedAsync(() => ConnectAsync(node, token));
        Assert.Equal(WrongSecret, refused.Message);

        var renew = await RequestErrorOf(() => node.Password.SendRequest(EpPacketRequest.Token, (byte)1, token.Id));
        Assert.Equal(ExceptionCode.UserOrTokenNotFound, renew.Code);
    }

    [Fact]
    public async Task AnIdleToken_IsRefusedAndALoginKeepsItAlive()
    {
        await using var node = await StartAsync(options => options.IdleTimeout = TimeSpan.FromSeconds(1.5));

        var token = await Issue(node.Password);

        await Task.Delay(800);
        (await ConnectAsync(node, token)).Destroy();   // touches it

        await Task.Delay(800);
        (await ConnectAsync(node, token)).Destroy();   // still within the timeout of the last login

        await Task.Delay(2000);
        var refused = await RefusedAsync(() => ConnectAsync(node, token));
        Assert.Equal(WrongSecret, refused.Message);
    }

    // ---- policy ----------------------------------------------------------------------------

    [Fact]
    public async Task TheCapPerIdentity_RemovesTheTokenUsedLongestAgo()
    {
        await using var node = await StartAsync(options => options.MaximumTokensPerIdentity = 2);

        var first = await Issue(node.Password);
        await Task.Delay(20);
        var second = await Issue(node.Password);
        await Task.Delay(20);

        // Using the first makes the second the one used longest ago.
        (await ConnectAsync(node, first)).Destroy();
        await Task.Delay(20);

        var third = await Issue(node.Password);

        Assert.Equal(2, node.Store.Count);
        Assert.NotNull(await node.Store.Find(first.Id));
        Assert.Null(await node.Store.Find(second.Id));
        Assert.NotNull(await node.Store.Find(third.Id));
    }

    [Fact]
    public async Task AnAnonymousSession_GetsNoToken()
    {
        await using var node = await StartAsync(anonymous: true);

        Assert.True(node.Password.Supports(EpFeature.SessionToken));
        Assert.Null(node.Password.Session.RemoteIdentity);

        var issue = await RequestErrorOf(() => node.Password.SendRequest(EpPacketRequest.Token, (byte)0, null!, null!));
        Assert.Equal(ExceptionCode.AccessDenied, issue.Code);

        var renew = await RequestErrorOf(() => node.Password.SendRequest(EpPacketRequest.Token, (byte)1, null!));
        Assert.Equal(ExceptionCode.AccessDenied, renew.Code);

        var revoke = await RequestErrorOf(() => node.Password.SendRequest(EpPacketRequest.Token, (byte)2, null!));
        Assert.Equal(ExceptionCode.AccessDenied, revoke.Code);
    }

    [Fact]
    public async Task TheArguments_AreCheckedAndExtraItemsIgnored()
    {
        await using var node = await StartAsync(options => options.RequestsPerMinute = 0);
        var connection = node.Password;

        async Task<ExceptionCode> Code(params object[] args)
            => (await RequestErrorOf(() => connection.SendRequest(EpPacketRequest.Token, args))).Code;

        Assert.Equal(ExceptionCode.ParseError, await Code((byte)7, null!, null!));           // unknown action
        Assert.Equal(ExceptionCode.ParseError, await Code("issue", null!, null!));          // not a number
        Assert.Equal(ExceptionCode.ParseError, await Code((byte)0, null!));                 // too few
        Assert.Equal(ExceptionCode.ParseError, await Code((byte)0, "an hour", null!));      // lifetime not a number
        Assert.Equal(ExceptionCode.ParseError, await Code((byte)0, (uint)0, null!));        // no lifetime at all
        Assert.Equal(ExceptionCode.ParseError, await Code((byte)0, null!, 5));              // label not a string
        Assert.Equal(ExceptionCode.ParseError, await Code((byte)0, null!, new string('x', 129)));
        Assert.Equal(ExceptionCode.ParseError, await Code((byte)1, 5));                     // id not a string
        Assert.Equal(ExceptionCode.ParseError, await Code((byte)2));
        Assert.Equal(ExceptionCode.ParseError,
            (await RequestErrorOf(() => connection.SendRequest(EpPacketRequest.Token))).Code);

        // 128 characters, and items after the known ones, are accepted.
        var reply = (object[])await Task.Run(async () => await connection.SendRequest(EpPacketRequest.Token,
            (byte)0, (uint)60, new string('x', 128), "a later item", 42)).WaitAsync(Timeout);
        Assert.Equal(2, reply.Length);
        Assert.IsType<string>(reply[0]);
        Assert.IsType<DateTime>(reply[1]);

        var revoked = (object[])await Task.Run(async () => await connection.SendRequest(EpPacketRequest.Token,
            (byte)2, reply[0], "a later item")).WaitAsync(Timeout);
        Assert.Equal(1u, Convert.ToUInt32(Assert.Single(revoked)));

        Assert.True(connection.IsConnected);
    }

    public static IEnumerable<object[]> FixtureRequests() => TensorConformanceFixtureTests.Names("tokenRequests");

    /// <summary>The requests of the shared fixture, as bytes: which of them any node refuses.</summary>
    [Theory]
    [MemberData(nameof(FixtureRequests))]
    public async Task ARequestOfTheFixture_IsRefusedWhenItSaysSo(string name)
    {
        await using var node = await StartAsync();
        var entry = TensorConformanceFixtureTests.Fixture.GetProperty("tokenRequests").EnumerateArray()
            .Single(x => x.GetProperty("name").GetString() == name);
        var arguments = Convert.FromHexString(entry.GetProperty("packet").GetString()!)[5..];

        var answer = await Task.Run(async () =>
        {
            try
            {
                await node.Password.SendComposedRequest(EpPacketRequest.Token, arguments).Reply;
                return null;
            }
            catch (AsyncException ex)
            {
                return ex.Code.ToString();
            }
        }).WaitAsync(Timeout);

        // A password session: there is a token to issue, and none to renew or revoke.
        var accepted = entry.GetProperty("arguments").EnumerateArray().FirstOrDefault() is { ValueKind: System.Text.Json.JsonValueKind.Number } action
            && action.GetInt32() == 0 ? null : nameof(ExceptionCode.UserOrTokenNotFound);
        Assert.Equal(entry.GetProperty("error").GetString() ?? accepted, answer);
    }

    [Fact]
    public async Task Token_IsRateControlledApartFromCalls()
    {
        await using var node = await StartAsync(options => options.RequestsPerMinute = 3);

        for (var i = 0; i < 3; i++)
            await Issue(node.Password);

        var limited = await ErrorOf(() => Issue(node.Password));
        Assert.Equal(ExceptionCode.RateLimitExceeded, limited.Code);

        // Calls are not counted against it.
        Assert.NotNull(await Task.Run(async () => await node.Password.Get("sys/item")).WaitAsync(Timeout));
    }

    // ---- the client ------------------------------------------------------------------------

    [Fact]
    public async Task AReconnect_KeepsUsingTheToken_TheRenewedOneAfterARenew()
    {
        await using var node = await StartAsync();

        var token = await Issue(node.Password);
        var credentials = new SessionTokenCredentialProvider(token);
        var client = await ConnectAsync(node, credentials, autoReconnect: true);

        var first = await ServerSessionAsync(node, token.Id);
        node.Cluster.Server.Connections.First(x => x.Session == first).Close();

        var second = await ServerSessionAsync(node, token.Id);
        Assert.NotSame(first, second);
        await WaitUntilAsync(() => client.IsConnected, "the reconnect");

        var renewed = await Task.Run(async () => await client.RenewToken()).WaitAsync(Timeout);
        node.Cluster.Server.Connections.First(x => x.Session == second).Close();

        var third = await ServerSessionAsync(node, renewed.Id);
        Assert.NotSame(second, third);
        Assert.Equal("tester", third.RemoteIdentity);
    }

    sealed class WrongPasswordProvider : PasswordAuthenticationProvider
    {
        public override byte[] GetSelfCredential(string identity, string domain, string hostname)
            => new byte[] { 9, 9, 9 };
    }
}
