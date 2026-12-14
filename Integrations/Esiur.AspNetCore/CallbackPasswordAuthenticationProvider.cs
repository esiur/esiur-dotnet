using Esiur.Core;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;
using System.Text;

namespace Esiur.AspNetCore;

/// <summary>
/// Server-side <c>password-sha3-v1</c> authentication that looks credentials up through a
/// callback (or an override of <see cref="FindCredential(string, string)"/>). This is the provider
/// <see cref="EsiurBuilder.UsePasswordAuthentication(Func{string, string, PasswordHash?})"/>
/// registers; derive from it to add your own <see cref="Login(Session)"/> or
/// <see cref="Logout(Session)"/> while keeping its handling of unknown accounts.
/// </summary>
/// <remarks>
/// An identity or a domain longer than <see cref="MaximumIdentityBytes"/> or
/// <see cref="MaximumDomainBytes"/> UTF-8 bytes is refused before any lookup. An account the
/// lookup does not find is answered with
/// <see cref="PasswordAuthenticationProvider.CreateUnknownAccountCredential(string, string)"/>,
/// so that an unknown identity and a wrong password are indistinguishable to the peer. A found
/// credential must be a 32-byte hash and a 32-byte salt, as
/// <see cref="PasswordAuthenticationProvider.CreateCredential(byte[])"/> makes them.
/// </remarks>
public class CallbackPasswordAuthenticationProvider
    : PasswordAuthenticationProvider
{
    private const int CredentialLength = 32;
    private const int SaltLength = 32;

    /// <summary>The longest identity, in UTF-8 bytes, that is looked up.</summary>
    public const int MaximumIdentityBytes = 512;

    /// <summary>The longest domain, in UTF-8 bytes, that is looked up.</summary>
    public const int MaximumDomainBytes = 512;

    private readonly Func<string, string, PasswordHash?>? findCredential;

    /// <summary>
    /// Creates a provider that looks credentials up with <paramref name="findCredential"/>,
    /// which receives the identity and the domain and returns <c>null</c> for an unknown account.
    /// It runs on the connection's receive path, so it must be fast and must not block.
    /// </summary>
    public CallbackPasswordAuthenticationProvider(
        Func<string, string, PasswordHash?> findCredential)
    {
        ArgumentNullException.ThrowIfNull(findCredential);
        this.findCredential = findCredential;
    }

    /// <summary>
    /// For a derived provider that overrides <see cref="FindCredential(string, string)"/>.
    /// </summary>
    protected CallbackPasswordAuthenticationProvider()
    {
    }

    /// <summary>
    /// Looks up the stored credential of an account; <c>null</c> when there is none. The
    /// default calls the callback given to the constructor.
    /// </summary>
    protected virtual PasswordHash? FindCredential(string identity, string domain)
        => findCredential != null
            ? findCredential(identity, domain)
            : throw new InvalidOperationException(
                $"Override {nameof(FindCredential)} or pass a callback to the constructor.");

    /// <inheritdoc />
    public sealed override PasswordHash GetHostedAccountCredential(
        string identity,
        string domain)
    {
        identity ??= string.Empty;
        domain ??= string.Empty;

        // Match PPAP's identity bounds before invoking application code or allocating
        // dummy-HMAC input for attacker-controlled handshake values.
        if (Encoding.UTF8.GetByteCount(identity) > MaximumIdentityBytes
            || Encoding.UTF8.GetByteCount(domain) > MaximumDomainBytes)
            return default;

        var credential = FindCredential(identity, domain);
        if (credential is null)
            return CreateUnknownAccountCredential(identity, domain);

        if (credential.Value.Hash is null || credential.Value.Salt is null)
        {
            throw new InvalidOperationException(
                "A password credential must contain both a hash and a salt.");
        }

        if (credential.Value.Hash.Length != CredentialLength
            || credential.Value.Salt.Length != SaltLength)
        {
            throw new InvalidOperationException(
                $"A {ProtocolName} credential must contain a "
                + $"{CredentialLength}-byte hash and a {SaltLength}-byte salt.");
        }

        return new PasswordHash(
            (byte[])credential.Value.Hash.Clone(),
            (byte[])credential.Value.Salt.Clone());
    }

    /// <summary>
    /// Accepts every session whose handshake succeeded. Override to refuse one: see
    /// <see cref="IAuthenticationProvider.Login(Session)"/>.
    /// </summary>
    public override AsyncReply<bool> Login(Session session) => new(true);

    /// <inheritdoc />
    public override AsyncReply<bool> Logout(Session session) => new(true);
}
