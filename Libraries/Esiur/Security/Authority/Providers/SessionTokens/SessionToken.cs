#nullable enable
using System;

namespace Esiur.Security.Authority.Providers;

/// <summary>
/// A session token as the client keeps it: the id, the secret and the expiry
/// (docs/session-token.md, "Semantics", "Client"). The secret signs in as the account until the
/// token expires or is revoked; keep it as you would keep a password, and never log it.
/// </summary>
public sealed class SessionToken
{
    public SessionToken(string id, byte[] secret, DateTime expiry)
    {
        if (!SessionTokenDerivation.TryDecodeId(id, out _))
            throw new ArgumentException("A token id is 22 characters of base64url.", nameof(id));
        if (secret == null || secret.Length != SessionTokenDerivation.SecretLength)
            throw new ArgumentException($"A token secret is {SessionTokenDerivation.SecretLength} bytes.", nameof(secret));

        Id = id;
        Secret = (byte[])secret.Clone();
        Expiry = expiry;
    }

    /// <summary>The id: what the handshake names in place of the account. Not secret.</summary>
    public string Id { get; }

    /// <summary>The 32-byte secret, computed from the session key of the session that asked for the token.</summary>
    public byte[] Secret { get; }

    /// <summary>When the node stops accepting the token (UTC).</summary>
    public DateTime Expiry { get; }

    /// <summary>Overwrites the secret, for a token the application is done with.</summary>
    public void Clear() => Array.Clear(Secret, 0, Secret.Length);

    /// <summary>The id and the expiry only: the secret is never part of the text.</summary>
    public override string ToString() => $"{Id} (expires {Expiry:u})";
}
