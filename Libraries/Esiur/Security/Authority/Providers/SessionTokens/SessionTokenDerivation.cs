#nullable enable
using System;
using System.Text;
using Esiur.Misc;

namespace Esiur.Security.Authority.Providers;

/// <summary>
/// The values of a session token that both sides compute (docs/session-token.md, "Wire"):
/// the id and its text, the secret, and the verifier. Nothing here is sent or stored by itself;
/// these are the fixed functions both libraries must agree on byte for byte.
/// </summary>
public static class SessionTokenDerivation
{
    /// <summary>The length, in bytes, of a token id.</summary>
    public const int IdLength = 16;

    /// <summary>The length, in characters, of a token id written as base64url without padding.</summary>
    public const int IdTextLength = 22;

    /// <summary>The length, in bytes, of a secret and of a verifier.</summary>
    public const int SecretLength = 32;

    /// <summary>The ASCII label in front of the secret's input.</summary>
    public const string SecretLabel = "esiur-session-token-v1";

    /// <summary>The ASCII label in front of the verifier's input.</summary>
    public const string VerifierLabel = "esiur-token-verifier-v1";

    static readonly byte[] SecretLabelBytes = Encoding.ASCII.GetBytes(SecretLabel);
    static readonly byte[] VerifierLabelBytes = Encoding.ASCII.GetBytes(VerifierLabel);

    /// <summary>16 random bytes from the library's secure generator.</summary>
    public static byte[] NewIdBytes() => Global.GenerateBytes(IdLength);

    /// <summary>
    /// <c>Secret = SHA3-256("esiur-session-token-v1" ‖ SessionKey ‖ IdBytes)</c>.
    /// <paramref name="sessionKey"/> is the key the authentication of the session that asked for
    /// the token produced; <paramref name="idBytes"/> are the 16 bytes of the id, not its text.
    /// </summary>
    public static byte[] DeriveSecret(byte[] sessionKey, byte[] idBytes)
    {
        if (sessionKey == null || sessionKey.Length == 0)
            throw new ArgumentException("A session key is needed.", nameof(sessionKey));
        if (idBytes == null || idBytes.Length != IdLength)
            throw new ArgumentException($"A token id is {IdLength} bytes.", nameof(idBytes));

        var input = new byte[SecretLabelBytes.Length + sessionKey.Length + idBytes.Length];
        try
        {
            Buffer.BlockCopy(SecretLabelBytes, 0, input, 0, SecretLabelBytes.Length);
            Buffer.BlockCopy(sessionKey, 0, input, SecretLabelBytes.Length, sessionKey.Length);
            Buffer.BlockCopy(idBytes, 0, input, SecretLabelBytes.Length + sessionKey.Length, idBytes.Length);
            return PasswordAuthenticationHandler.ComputeSha3(input);
        }
        finally
        {
            Array.Clear(input, 0, input.Length);
        }
    }

    /// <summary><c>Verifier = SHA3-256("esiur-token-verifier-v1" ‖ Secret)</c>.</summary>
    public static byte[] DeriveVerifier(byte[] secret)
    {
        if (secret == null || secret.Length != SecretLength)
            throw new ArgumentException($"A token secret is {SecretLength} bytes.", nameof(secret));

        var input = new byte[VerifierLabelBytes.Length + secret.Length];
        try
        {
            Buffer.BlockCopy(VerifierLabelBytes, 0, input, 0, VerifierLabelBytes.Length);
            Buffer.BlockCopy(secret, 0, input, VerifierLabelBytes.Length, secret.Length);
            return PasswordAuthenticationHandler.ComputeSha3(input);
        }
        finally
        {
            Array.Clear(input, 0, input.Length);
        }
    }

    /// <summary>The id as 22 characters of base64url (RFC 4648 §5) without padding.</summary>
    public static string EncodeId(byte[] idBytes)
    {
        if (idBytes == null || idBytes.Length != IdLength)
            throw new ArgumentException($"A token id is {IdLength} bytes.", nameof(idBytes));

        return Convert.ToBase64String(idBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Reads an id written by <see cref="EncodeId(byte[])"/>. Only the canonical text is
    /// accepted: 22 characters of the base64url alphabet whose last character carries no bits
    /// beyond the 16 bytes, so that each id has exactly one text.
    /// </summary>
    public static bool TryDecodeId(string? text, out byte[] idBytes)
    {
        idBytes = Array.Empty<byte>();

        if (text == null || text.Length != IdTextLength)
            return false;

        var chars = new char[24];
        for (var i = 0; i < IdTextLength; i++)
        {
            var c = text[i];
            if (c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9')
                chars[i] = c;
            else if (c == '-')
                chars[i] = '+';
            else if (c == '_')
                chars[i] = '/';
            else
                return false;
        }

        // 22 characters hold 132 bits; the last one's low 4 bits must be zero.
        var last = text[IdTextLength - 1];
        if ("AQgw".IndexOf(last) < 0)
            return false;

        chars[22] = '=';
        chars[23] = '=';

        try
        {
            idBytes = Convert.FromBase64CharArray(chars, 0, chars.Length);
            return idBytes.Length == IdLength;
        }
        catch (FormatException)
        {
            idBytes = Array.Empty<byte>();
            return false;
        }
    }

    /// <summary>
    /// The proof <c>token-sha3-v1</c> uses where <c>password-sha3-v1</c> uses
    /// <c>SHA3(password ‖ salt)</c>: the verifier of the secret. The responder's salt must be
    /// empty; anything else is not this protocol and gives <c>null</c>, which fails the handshake.
    /// </summary>
    internal static byte[]? ProveSecret(byte[]? secret, byte[]? salt)
    {
        if (secret == null || secret.Length != SecretLength || salt == null || salt.Length != 0)
            return null;

        return DeriveVerifier(secret);
    }
}
