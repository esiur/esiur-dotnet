#nullable enable
using System;

namespace Esiur.Security.Authority.Providers;

/// <summary>
/// The client's side of <c>token-sha3-v1</c>: connects with a <see cref="SessionToken"/>
/// instead of a password. Give it in <c>EpConnectionContext.AuthenticationProvider</c> (or
/// register it in the client's warehouse), with <c>AuthenticationProtocol</c> set to
/// <c>token-sha3-v1</c>, <c>AuthenticationMode</c> to <c>InitializerIdentity</c> and
/// <c>Identity</c> to the token's id (or left null, which takes the id from here).
/// </summary>
/// <remarks>
/// A connection that renews its token through <c>EpConnection.RenewToken()</c> replaces
/// <see cref="Token"/> here, so its reconnects use the new one; one that revokes it clears it, so
/// its reconnects fail as with a wrong password. An application that keeps the token elsewhere
/// (another tab, a file) sets <see cref="Token"/> when it reads a newer one.
/// </remarks>
public class SessionTokenCredentialProvider : PasswordAuthenticationProvider
{
    SessionToken? _token;

    public SessionTokenCredentialProvider(SessionToken? token)
    {
        _token = token;
    }

    /// <inheritdoc />
    public override string DefaultName => SessionTokenAuthenticationProvider.ProtocolName;

    /// <summary>The token to connect with; <c>null</c> fails the next handshake.</summary>
    public SessionToken? Token
    {
        get => _token;
        set
        {
            _token = value;
            TokenChanged?.Invoke(this, value);
        }
    }

    /// <summary>Raised when <see cref="Token"/> is replaced, by a renewal or a revocation among others.</summary>
    public event Action<SessionTokenCredentialProvider, SessionToken?>? TokenChanged;

    /// <summary>A token authenticates an initiator; every other mode fails the handshake.</summary>
    protected internal override bool SupportsMode(AuthenticationMode mode)
        => mode == AuthenticationMode.InitializerIdentity;

    /// <summary>Every credential handed to a handshake is a copy, which the handler overwrites.</summary>
    protected internal override bool CredentialsAreCopies => true;

    /// <inheritdoc />
    protected internal override byte[]? ProveCredential(byte[] credential, byte[] salt)
        => SessionTokenDerivation.ProveSecret(credential, salt);

    /// <summary>The secret of the token, when <paramref name="identity"/> is its id.</summary>
    public override byte[]? GetSelfCredential(string identity, string domain, string hostname)
    {
        var token = _token;
        return token != null && string.Equals(token.Id, identity, StringComparison.Ordinal)
            ? (byte[])token.Secret.Clone()
            : null;
    }

    /// <summary>The token's id and secret, for a context that names no identity.</summary>
    public override IdentityPassword GetSelfIdentityAndCredential(string domain, string hostname)
    {
        var token = _token;
        return token == null
            ? new IdentityPassword()
            : new IdentityPassword(token.Id, (byte[])token.Secret.Clone());
    }
}
