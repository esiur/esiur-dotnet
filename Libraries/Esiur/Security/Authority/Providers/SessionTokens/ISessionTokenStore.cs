#nullable enable
using Esiur.Core;
using Esiur.Data;

namespace Esiur.Security.Authority.Providers;

/// <summary>
/// Where a node keeps its session tokens (docs/session-token.md, "API").
/// <see cref="InMemorySessionTokenStore"/> keeps them in memory; a durable store is the
/// application's. Every method may answer later, except that <see cref="Find(string)"/> is waited
/// for during a handshake (see <see cref="SessionTokenAuthenticationProvider"/>), so it should
/// answer from memory or a cache.
/// </summary>
/// <remarks>
/// The store keeps records as they are given; the policy (lifetimes, expiry, the idle timeout,
/// the per-identity cap, which identity may see which token) is the provider's. A store must not
/// log verifiers.
/// </remarks>
public interface ISessionTokenStore
{
    /// <summary>Adds a token; <c>false</c> when its id is already there.</summary>
    AsyncReply<bool> Add(SessionTokenRecord token);

    /// <summary>The token with this id, expired or not; <c>null</c> when there is none.</summary>
    AsyncReply<SessionTokenRecord?> Find(string id);

    /// <summary>Sets <see cref="SessionTokenRecord.LastUsed"/>; <c>false</c> when there is no such token.</summary>
    AsyncReply<bool> Touch(string id, System.DateTime lastUsed);

    /// <summary>
    /// Removes <paramref name="oldId"/> and adds <paramref name="token"/> in one step, for
    /// <c>Renew</c>; <c>false</c>, and nothing changed, when <paramref name="oldId"/> is not there
    /// or the new id is.
    /// </summary>
    AsyncReply<bool> Replace(string oldId, SessionTokenRecord token);

    /// <summary>Removes a token; the number removed, 0 or 1.</summary>
    AsyncReply<int> Remove(string id);

    /// <summary>Removes every token of an account; the number removed.</summary>
    AsyncReply<int> RemoveAll(string identity, string domain);

    /// <summary>The tokens of an account, expired ones included.</summary>
    AsyncReply<SessionTokenRecord[]> List(string identity, string domain);

    /// <summary>Replaces a token's attributes; <c>false</c> when there is no such token.</summary>
    AsyncReply<bool> SetAttributes(string id, Map<string, object> attributes);
}
