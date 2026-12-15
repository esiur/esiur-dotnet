#nullable enable
using System;
using Esiur.Data;

namespace Esiur.Security.Authority.Providers;

/// <summary>The action of a <c>Token</c> request, its first item on the wire.</summary>
public enum SessionTokenAction : byte
{
    Issue = 0,
    Renew = 1,
    Revoke = 2,
}

/// <summary>
/// What <see cref="SessionTokenOptions.CanIssue"/> is asked about: an <c>Issue</c>, or the new
/// token of a <c>Renew</c>.
/// </summary>
public sealed class SessionTokenRequest
{
    /// <summary><see cref="SessionTokenAction.Issue"/> or <see cref="SessionTokenAction.Renew"/>.</summary>
    public SessionTokenAction Action { get; internal set; }

    /// <summary>The lifetime the caller asked for; <c>null</c> for the node's default.</summary>
    public TimeSpan? RequestedLifetime { get; internal set; }

    /// <summary>The lifetime the token will have, after the node's policy. The callback may shorten it.</summary>
    public TimeSpan Lifetime { get; set; }

    /// <summary>The caller's label (Issue) or the old token's (Renew).</summary>
    public string? Label { get; internal set; }

    /// <summary>For a Renew, the id of the token being replaced.</summary>
    public string? RenewedId { get; internal set; }

    /// <summary>
    /// The attributes the new token starts with: none for an Issue, the old token's for a Renew.
    /// The callback may set them, for example to record what the session acts as.
    /// </summary>
    public Map<string, object>? Attributes { get; set; }
}

/// <summary>The node's policy for session tokens (docs/session-token.md, "Semantics", "Node").</summary>
public sealed class SessionTokenOptions
{
    /// <summary>The lifetime of a token whose caller asked for none. 8 hours.</summary>
    public TimeSpan DefaultLifetime { get; set; } = TimeSpan.FromHours(8);

    /// <summary>The longest lifetime given; a longer request gets this. 30 days.</summary>
    public TimeSpan MaximumLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// When set, a token not used to log in for this long is refused, as an expired one is.
    /// Counted from <see cref="SessionTokenRecord.LastUsed"/>. None by default.
    /// </summary>
    public TimeSpan? IdleTimeout { get; set; }

    /// <summary>
    /// The most tokens one account holds. An Issue beyond it removes the token used longest ago
    /// instead of refusing. 16; 0 or less means no limit.
    /// </summary>
    public int MaximumTokensPerIdentity { get; set; } = 16;

    /// <summary>Whether revoking a token closes the sessions opened with it. On by default.</summary>
    public bool CloseSessionsOnRevoke { get; set; } = true;

    /// <summary>
    /// Whether revoking a token also closes the session it was issued to
    /// (<see cref="Session.IssuedTokenId"/>), usually the password session that signed in. Off by
    /// default: that session proved the password and does not depend on the token. Turn it on when
    /// a token stands for a whole sign-in, so that signing out in one tab of a browser also signs
    /// out the tab that typed the password. Applies to a <c>Revoke</c> request and to the node's
    /// own <c>Revoke</c> and <c>RevokeAll</c>, whatever <see cref="CloseSessionsOnRevoke"/> says;
    /// not to a token that expires or is removed to make room.
    /// </summary>
    public bool CloseIssuingSessionOnRevoke { get; set; }

    /// <summary>
    /// Asked before a token is issued or renewed, with the session that asks and the request;
    /// <c>false</c>, or an exception, answers <c>AccessDenied</c>. Every authenticated session
    /// with a session key may have tokens when this is not set.
    /// </summary>
    public Func<Session, SessionTokenRequest, bool>? CanIssue { get; set; }

    /// <summary>
    /// <c>Token</c> requests a connection may send in a minute, apart from its calls; one beyond
    /// is answered <c>RateLimitExceeded</c> and counts as a rate-control denial. 10; 0 or less
    /// means no limit.
    /// </summary>
    public int RequestsPerMinute { get; set; } = 10;

    /// <summary>
    /// How long a handshake waits for <see cref="ISessionTokenStore.Find(string)"/>; a lookup that
    /// takes longer is answered as an unknown id. 5 seconds.
    /// </summary>
    public TimeSpan LookupTimeout { get; set; } = TimeSpan.FromSeconds(5);

    internal void Validate()
    {
        if (DefaultLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(DefaultLifetime), "The default lifetime must be positive.");
        if (MaximumLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(MaximumLifetime), "The maximum lifetime must be positive.");
        if (IdleTimeout is { } idle && idle <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(IdleTimeout), "The idle timeout must be positive when set.");
        if (LookupTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(LookupTimeout), "The lookup timeout must be positive.");
    }
}
