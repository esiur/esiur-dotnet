#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Esiur.Core;
using Esiur.Data;
using Esiur.Misc;

namespace Esiur.Security.Authority.Providers;

/// <summary>
/// The node's side of session tokens (docs/session-token.md): the authentication protocol
/// <c>token-sha3-v1</c>, and the policy behind the <c>Token</c> request. Register it in the node's
/// warehouse and allow <see cref="ProtocolName"/> on the <c>EpServer</c>, next to the password
/// provider that signs users in the first time; the node then lists the feature
/// <c>SessionToken</c> and answers <c>Token</c>.
/// </summary>
/// <remarks>
/// <para>The handshake is the one of <c>password-sha3-v1</c> in <c>InitializerIdentity</c> mode,
/// run by <see cref="PasswordAuthenticationHandler"/>: the initiator's identity is the token id,
/// the stored hash is the token's verifier and the salt is empty. An id that is malformed,
/// unknown, expired, idle too long, revoked or of another domain gets a verifier of this
/// provider's own instead (<see cref="PasswordAuthenticationProvider.CreateUnknownAccountCredential(string, string)"/>),
/// so the handshake runs to its end and fails as a wrong password does.</para>
/// <para>After the handshake, <see cref="Login(Session)"/> looks the token up again, sets the
/// session's remote identity to the token's account, records the id in
/// <see cref="Session.TokenId"/> and copies the token's attributes into
/// <see cref="Session.Variables"/>.</para>
/// <para><see cref="ISessionTokenStore.Find(string)"/> is waited for during the handshake, which is
/// synchronous, for at most <see cref="SessionTokenOptions.LookupTimeout"/>: a store should answer
/// it from memory or a cache. Token ids are logged; secrets, verifiers and session keys never.</para>
/// </remarks>
public class SessionTokenAuthenticationProvider : PasswordAuthenticationProvider
{
    /// <summary>The name of the authentication protocol.</summary>
    public new const string ProtocolName = "token-sha3-v1";

    /// <summary>The longest label, in characters, a <c>Token</c> Issue may carry.</summary>
    public const int MaximumLabelLength = 128;

    /// <summary>The longest domain, in UTF-8 bytes, that is looked up.</summary>
    public const int MaximumDomainBytes = 512;

    /// <inheritdoc />
    public override string DefaultName => ProtocolName;

    /// <summary>Where the tokens are kept.</summary>
    public ISessionTokenStore Store { get; }

    /// <summary>The node's policy.</summary>
    public SessionTokenOptions Options { get; }

    readonly object _sessionsLock = new object();
    readonly Dictionary<string, HashSet<Session>> _sessions = new Dictionary<string, HashSet<Session>>(StringComparer.Ordinal);

    // The sessions each token was issued to, under the same lock.
    readonly Dictionary<string, HashSet<Session>> _issuedTo = new Dictionary<string, HashSet<Session>>(StringComparer.Ordinal);

    public SessionTokenAuthenticationProvider(ISessionTokenStore store, SessionTokenOptions? options = null)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Options = options ?? new SessionTokenOptions();
        Options.Validate();
    }

    // ---- the handshake ----------------------------------------------------------------------

    /// <summary>A token authenticates an initiator; every other mode fails the handshake.</summary>
    protected internal override bool SupportsMode(AuthenticationMode mode)
        => mode == AuthenticationMode.InitializerIdentity;

    /// <summary>Every credential handed to a handshake is a copy, which the handler overwrites.</summary>
    protected internal override bool CredentialsAreCopies => true;

    /// <inheritdoc />
    protected internal override byte[]? ProveCredential(byte[] credential, byte[] salt)
        => SessionTokenDerivation.ProveSecret(credential, salt);

    /// <summary>
    /// The verifier of the token <paramref name="identity"/> names, with an empty salt; for an id
    /// that cannot be used, a verifier no secret matches, also with an empty salt.
    /// </summary>
    public sealed override PasswordHash GetHostedAccountCredential(string identity, string domain)
    {
        identity ??= string.Empty;
        domain ??= string.Empty;

        if (Encoding.UTF8.GetByteCount(identity) > MaximumDomainBytes
            || Encoding.UTF8.GetByteCount(domain) > MaximumDomainBytes)
            return default;

        SessionTokenRecord? token = null;

        if (SessionTokenDerivation.TryDecodeId(identity, out _))
        {
            try
            {
                token = Store.Find(identity).Wait((int)Options.LookupTimeout.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                Global.Log("SessionToken", LogType.Warning, $"Looking up token `{identity}` failed: {ex.Message}");
            }
        }

        if (token != null
            && token.Verifier != null
            && token.Verifier.Length == SessionTokenDerivation.SecretLength
            && IsUsable(token, domain, DateTime.UtcNow))
            return new PasswordHash((byte[])token.Verifier.Clone(), Array.Empty<byte>());

        var unknown = CreateUnknownAccountCredential(identity, domain);
        if (unknown.Salt != null)
            Array.Clear(unknown.Salt, 0, unknown.Salt.Length);
        return new PasswordHash(unknown.Hash, Array.Empty<byte>());
    }

    /// <summary>
    /// Asked once the handshake succeeded: the token is looked up again (a Revoke or a Renew may
    /// have come in between) and touched, and the session becomes a session of its account.
    /// Override to add a check, and call this first.
    /// </summary>
    public override AsyncReply<bool> Login(Session session) => LoginAsync(session);

    async AsyncReply<bool> LoginAsync(Session session)
    {
        var id = session?.RemoteIdentity;
        if (session == null || id == null)
            return false;

        // Tracked before the lookup, so that a Revoke after the lookup still finds the session,
        // and until the session ends, also when an override or a closed connection refuses it.
        if (!Track(id, session))
            return false;

        try
        {
            var token = await Store.Find(id);
            var now = DateTime.UtcNow;

            if (token == null || !IsUsable(token, DomainOf(session), now))
            {
                Untrack(session);
                return false;
            }

            await Store.Touch(id, now);

            session.TokenId = id;
            session.RemoteIdentity = token.Identity;

            if (token.Attributes != null)
                foreach (var attribute in token.Attributes)
                    session.Variables[attribute.Key] = attribute.Value;

            return true;
        }
        catch
        {
            Untrack(session);
            throw;
        }
    }

    /// <inheritdoc />
    public override AsyncReply<bool> Logout(Session session)
    {
        if (session != null)
            Untrack(session);
        return new AsyncReply<bool>(true);
    }

    // ---- what the application calls ---------------------------------------------------------

    /// <summary>The tokens of an account, as the store has them.</summary>
    public AsyncReply<SessionTokenRecord[]> List(string identity, string domain) => Store.List(identity, domain);

    /// <summary>
    /// Replaces a token's attributes. They reach a session at its next login with the token; the
    /// sessions open with it now, and the one it was issued to, keep the variables they have. To
    /// change those too, set them on the sessions whose <see cref="Session.TokenId"/> or
    /// <see cref="Session.IssuedTokenId"/> is the id.
    /// </summary>
    public AsyncReply<bool> SetAttributes(string id, Map<string, object> attributes) => Store.SetAttributes(id, attributes);

    /// <summary>
    /// Revokes a token, whatever its account, and closes the sessions opened with it when
    /// <see cref="SessionTokenOptions.CloseSessionsOnRevoke"/> is on, and the one it was issued to
    /// when <see cref="SessionTokenOptions.CloseIssuingSessionOnRevoke"/> is. The number revoked,
    /// 0 or 1.
    /// </summary>
    public async AsyncReply<int> Revoke(string id)
    {
        var count = await Store.Remove(id);
        CloseSessions(id);
        return count;
    }

    /// <summary>
    /// Revokes every token of an account, as when its password changes or it is disabled, and
    /// closes their sessions as <see cref="Revoke(string)"/> does. A password session that never
    /// asked for a token has none to find it by, and stays open.
    /// </summary>
    public async AsyncReply<int> RevokeAll(string identity, string domain)
    {
        var tokens = await Store.List(identity, domain);
        var count = await Store.RemoveAll(identity, domain);

        foreach (var token in tokens)
            CloseSessions(token.Id);

        return count;
    }

    // ---- the Token request ------------------------------------------------------------------

    internal async AsyncReply<SessionTokenRecord> Issue(Session session, uint? lifetimeSeconds, string? label)
    {
        RequireIdentity(session, needsKey: true);

        var requested = lifetimeSeconds == null ? (TimeSpan?)null : TimeSpan.FromSeconds(lifetimeSeconds.Value);
        var request = new SessionTokenRequest
        {
            Action = SessionTokenAction.Issue,
            RequestedLifetime = requested,
            Lifetime = Cap(requested ?? Options.DefaultLifetime),
            Label = label,
        };

        Authorize(session, request);

        var identity = session.RemoteIdentity;
        var domain = DomainOf(session);

        await MakeRoom(identity, domain);

        return await Add(session, identity, domain, request, null);
    }

    internal async AsyncReply<SessionTokenRecord> Renew(Session session, string? id)
    {
        RequireIdentity(session, needsKey: true);

        id ??= session.TokenId;
        if (id == null)
            throw NotFound();

        var identity = session.RemoteIdentity;
        var domain = DomainOf(session);
        var old = await Store.Find(id);

        if (old == null || !Owns(old, identity, domain) || !IsUsable(old, domain, DateTime.UtcNow))
            throw NotFound();

        var lifetime = old.Expiry - old.Issued;
        var request = new SessionTokenRequest
        {
            Action = SessionTokenAction.Renew,
            RequestedLifetime = lifetime,
            Lifetime = Cap(lifetime),
            Label = old.Label,
            RenewedId = id,
            Attributes = old.Attributes == null ? null : new Map<string, object>(old.Attributes),
        };

        Authorize(session, request);

        var token = await Add(session, identity, domain, request, id);
        MoveSessions(id, token.Id);
        return token;
    }

    internal async AsyncReply<(int Count, Session[] Sessions)> RevokeOwn(Session session, string? id)
    {
        RequireIdentity(session, needsKey: false);

        id ??= session.TokenId;
        if (id == null)
            throw NotFound();

        var token = await Store.Find(id);

        if (token == null
            || !Owns(token, session.RemoteIdentity, DomainOf(session))
            || !IsUsable(token, DomainOf(session), DateTime.UtcNow))
            throw NotFound();

        var count = await Store.Remove(id);
        return (count, TakeSessionsToClose(id));
    }

    // ---- policy -----------------------------------------------------------------------------

    bool IsUsable(SessionTokenRecord token, string domain, DateTime now)
    {
        if (!string.Equals(token.Domain ?? string.Empty, domain ?? string.Empty, StringComparison.Ordinal))
            return false;
        if (token.Expiry.ToUniversalTime() <= now)
            return false;
        if (Options.IdleTimeout is { } idle && now - token.LastUsed.ToUniversalTime() >= idle)
            return false;
        return true;
    }

    static bool Owns(SessionTokenRecord token, string identity, string domain)
        => string.Equals(token.Identity, identity, StringComparison.Ordinal)
           && string.Equals(token.Domain ?? string.Empty, domain ?? string.Empty, StringComparison.Ordinal);

    static string DomainOf(Session session) => session.RemoteHeaders?.Domain ?? string.Empty;

    TimeSpan Cap(TimeSpan lifetime) => lifetime > Options.MaximumLifetime ? Options.MaximumLifetime : lifetime;

    static void RequireIdentity(Session session, bool needsKey)
    {
        if (session == null
            || !session.Authenticated
            || string.IsNullOrEmpty(session.RemoteIdentity)
            || (needsKey && (session.Key == null || session.Key.Length == 0)))
            throw new AsyncException(ErrorType.Management, (ushort)ExceptionCode.AccessDenied,
                "Session tokens need an authenticated session with a session key.");
    }

    void Authorize(Session session, SessionTokenRequest request)
    {
        var allowed = true;

        if (Options.CanIssue != null)
        {
            try
            {
                allowed = Options.CanIssue(session, request);
            }
            catch (Exception ex)
            {
                Global.Log("SessionToken", LogType.Warning, $"CanIssue failed: {ex.Message}");
                allowed = false;
            }
        }

        request.Lifetime = Cap(request.Lifetime);

        if (!allowed || request.Lifetime <= TimeSpan.Zero)
            throw new AsyncException(ErrorType.Management, (ushort)ExceptionCode.AccessDenied,
                "The node refused the token.");
    }

    async AsyncReply<bool> MakeRoom(string identity, string domain)
    {
        var tokens = await Store.List(identity, domain);
        var now = DateTime.UtcNow;
        var live = new List<SessionTokenRecord>();

        // Tokens that can no longer sign in only take room.
        foreach (var token in tokens)
        {
            if (IsUsable(token, domain, now))
                live.Add(token);
            else
                await Store.Remove(token.Id);
        }

        var maximum = Options.MaximumTokensPerIdentity;
        if (maximum <= 0 || live.Count < maximum)
            return true;

        // The least recently used go first. Their open sessions stay open: an eviction makes
        // room, it does not sign anyone out.
        foreach (var token in live.OrderBy(x => x.LastUsed).ThenBy(x => x.Issued).Take(live.Count - maximum + 1))
        {
            Global.Log("SessionToken", LogType.Debug, $"Token `{token.Id}` of `{identity}` removed to make room.");
            await Store.Remove(token.Id);
        }

        return true;
    }

    async AsyncReply<SessionTokenRecord> Add(Session session, string identity, string domain,
        SessionTokenRequest request, string? replacing)
    {
        var now = DateTime.UtcNow;

        // A collision of 128 random bits does not happen; one retry covers a store that refuses
        // an id for another reason without looping on it.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var idBytes = SessionTokenDerivation.NewIdBytes();
            var secret = SessionTokenDerivation.DeriveSecret(session.Key, idBytes);
            byte[] verifier;

            try
            {
                verifier = SessionTokenDerivation.DeriveVerifier(secret);
            }
            finally
            {
                Array.Clear(secret, 0, secret.Length);
            }

            var token = new SessionTokenRecord
            {
                Id = SessionTokenDerivation.EncodeId(idBytes),
                Verifier = verifier,
                Identity = identity,
                Domain = domain,
                Issued = now,
                Expiry = now + request.Lifetime,
                LastUsed = now,
                Label = request.Label,
                Attributes = request.Attributes,
            };

            Array.Clear(idBytes, 0, idBytes.Length);

            // A session that renews the token it was opened with stays a session of that token
            // (MoveSessions); any other was given this one. Tracked before the token is stored,
            // so that a Revoke right after still finds the session.
            var given = replacing == null || session.TokenId != replacing;
            if (given)
                TrackIssued(token.Id, session);

            bool added;
            try
            {
                added = replacing == null
                    ? await Store.Add(token)
                    : await Store.Replace(replacing, token);
            }
            catch
            {
                UntrackIssued(token.Id, session);
                throw;
            }

            if (!added)
                UntrackIssued(token.Id, session);
            else if (given)
                RecordIssued(token.Id, session);

            if (added)
            {
                Global.Log("SessionToken", LogType.Debug, replacing == null
                    ? $"Token `{token.Id}` issued to `{identity}`."
                    : $"Token `{replacing}` of `{identity}` renewed as `{token.Id}`.");
                return token;
            }

            if (replacing != null)
                throw NotFound();
        }

        throw new AsyncException(ErrorType.Management, (ushort)ExceptionCode.GeneralFailure,
            "The token could not be stored.");
    }

    static AsyncException NotFound()
        => new AsyncException(ErrorType.Management, (ushort)ExceptionCode.UserOrTokenNotFound,
            "The token was not found.");

    // ---- the sessions opened with each token ------------------------------------------------

    /// <summary>Tracks a session as opened with a token; <c>false</c> when it already ended.</summary>
    bool Track(string id, Session session)
    {
        lock (_sessionsLock)
        {
            // The store may answer after the connection is gone; nothing would forget it then.
            if (!session.OnEnd(() => Forget(session)))
                return false;

            Untrack(session);
            if (!_sessions.TryGetValue(id, out var sessions))
                _sessions[id] = sessions = new HashSet<Session>();
            sessions.Add(session);
            session.OpenedTokenId = id;
            return true;
        }
    }

    void Untrack(Session session)
    {
        lock (_sessionsLock)
        {
            // Not the id the session logged in with: a Renew may have moved it meanwhile.
            var id = session.OpenedTokenId;
            session.OpenedTokenId = null;
            if (id != null && _sessions.TryGetValue(id, out var sessions)
                && sessions.Remove(session) && sessions.Count == 0)
                _sessions.Remove(id);
        }
    }

    void MoveSessions(string oldId, string newId)
    {
        lock (_sessionsLock)
        {
            MoveIssued(oldId, newId);

            if (!_sessions.TryGetValue(oldId, out var sessions))
                return;

            _sessions.Remove(oldId);

            if (!_sessions.TryGetValue(newId, out var target))
                _sessions[newId] = target = new HashSet<Session>();

            foreach (var session in sessions)
            {
                // A login with the old id still in flight fails its lookup; the others move.
                if (session.TokenId == oldId)
                    session.TokenId = newId;
                session.OpenedTokenId = newId;
                target.Add(session);
            }
        }
    }

    Session[] TakeSessions(string id)
    {
        lock (_sessionsLock)
        {
            if (!_sessions.TryGetValue(id, out var sessions))
                return Array.Empty<Session>();
            _sessions.Remove(id);
            foreach (var session in sessions)
                session.OpenedTokenId = null;
            return sessions.ToArray();
        }
    }

    Session[] TakeSessionsToClose(string id)
    {
        IEnumerable<Session> sessions = Options.CloseSessionsOnRevoke ? TakeSessions(id) : Array.Empty<Session>();
        if (Options.CloseIssuingSessionOnRevoke)
            sessions = sessions.Union(TakeIssued(id));
        return sessions.ToArray();
    }

    void CloseSessions(string id)
    {
        foreach (var session in TakeSessionsToClose(id))
            session.Close();
    }

    // ---- the session each token was issued to ------------------------------------------------

    void TrackIssued(string id, Session session)
    {
        lock (_sessionsLock)
        {
            // The store may answer after the connection is gone; nothing would forget it then.
            if (!session.OnEnd(() => Forget(session)))
                return;

            if (!_issuedTo.TryGetValue(id, out var sessions))
                _issuedTo[id] = sessions = new HashSet<Session>();
            sessions.Add(session);
            session.TrackedTokenIds.Add(id);
        }
    }

    void UntrackIssued(string id, Session session)
    {
        lock (_sessionsLock)
        {
            session.TrackedTokenIds.Remove(id);
            if (_issuedTo.TryGetValue(id, out var sessions) && sessions.Remove(session) && sessions.Count == 0)
                _issuedTo.Remove(id);
        }
    }

    void RecordIssued(string id, Session session)
    {
        lock (_sessionsLock)
        {
            var previous = session.IssuedTokenId;
            session.IssuedTokenId = id;
            if (previous != null && previous != id)
                UntrackIssued(previous, session);
        }
    }

    void MoveIssued(string oldId, string newId)
    {
        foreach (var session in TakeIssued(oldId))
        {
            if (session.IssuedTokenId == oldId)
                session.IssuedTokenId = newId;
            TrackIssued(newId, session);
        }
    }

    Session[] TakeIssued(string id)
    {
        lock (_sessionsLock)
        {
            if (!_issuedTo.TryGetValue(id, out var sessions))
                return Array.Empty<Session>();
            _issuedTo.Remove(id);
            foreach (var session in sessions)
                session.TrackedTokenIds.Remove(id);
            return sessions.ToArray();
        }
    }

    /// <summary>The session ended: it is no longer one opened with a token, or given one.</summary>
    void Forget(Session session)
    {
        lock (_sessionsLock)
        {
            Untrack(session);
            foreach (var id in session.TrackedTokenIds.ToArray())
                UntrackIssued(id, session);
        }
    }

    /// <summary>The sessions tracked as given a token, over all tokens. For tests and diagnostics.</summary>
    internal int IssuedSessions()
    {
        lock (_sessionsLock)
            return _issuedTo.Values.Sum(x => x.Count);
    }

    /// <summary>The sessions open with a token now. For tests and diagnostics.</summary>
    internal int OpenSessions(string id)
    {
        lock (_sessionsLock)
            return _sessions.TryGetValue(id, out var sessions) ? sessions.Count : 0;
    }
}
