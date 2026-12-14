#nullable enable
using System;
using Esiur.Data;

namespace Esiur.Security.Authority.Providers;

/// <summary>
/// A session token as the node keeps it (docs/session-token.md, "Concepts"). The verifier is
/// equivalent to the token until it expires or is revoked: keep it as you keep password hashes,
/// and never log it.
/// </summary>
public sealed class SessionTokenRecord
{
    /// <summary>The id: 16 random bytes written as 22 characters of base64url. Not secret.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>32 bytes; what the handshake uses in the place of the salted password hash.</summary>
    public byte[] Verifier { get; set; } = Array.Empty<byte>();

    /// <summary>The account of the session that asked for the token.</summary>
    public string Identity { get; set; } = string.Empty;

    /// <summary>The domain of the session that asked for the token.</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>When the token was made (UTC).</summary>
    public DateTime Issued { get; set; }

    /// <summary>When the token stops working (UTC). Moves only by <c>Renew</c>, which makes a new token.</summary>
    public DateTime Expiry { get; set; }

    /// <summary>The last login with the token (UTC); <see cref="Issued"/> until then. The idle timeout counts from here.</summary>
    public DateTime LastUsed { get; set; }

    /// <summary>Text from the caller, such as "Chrome on Windows"; at most 128 characters.</summary>
    public string? Label { get; set; }

    /// <summary>
    /// A map the application owns. Never sent; copied into <c>Session.Variables</c> at each login
    /// with the token, and carried to the new token by <c>Renew</c>.
    /// </summary>
    public Map<string, object>? Attributes { get; set; }

    /// <summary>A copy that shares nothing mutable with this record.</summary>
    public SessionTokenRecord Clone() => new SessionTokenRecord
    {
        Id = Id,
        Verifier = (byte[])Verifier.Clone(),
        Identity = Identity,
        Domain = Domain,
        Issued = Issued,
        Expiry = Expiry,
        LastUsed = LastUsed,
        Label = Label,
        Attributes = Attributes == null ? null : new Map<string, object>(Attributes),
    };
}
