using Esiur.Core;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Esiur.Security.Authority.Providers
{
    public class PasswordAuthenticationProvider : IAuthenticationProvider
    {
        /// <summary>
        /// Canonical protocol name used for registration and EP negotiation.
        /// </summary>
        public const string ProtocolName = "password-sha3-v1";

        public virtual string DefaultName => ProtocolName;

        /// <summary>
        /// Whether a handshake in <paramref name="mode"/> may run; one in another mode fails.
        /// Every mode of <c>password-sha3-v1</c> by default.
        /// </summary>
        protected internal virtual bool SupportsMode(AuthenticationMode mode) => true;

        /// <summary>
        /// Whether the credentials this provider hands a handshake are copies it does not keep,
        /// so that the handler may overwrite them when it is disposed. <c>false</c> by default: a
        /// password provider may hand out the arrays of its own cache.
        /// </summary>
        protected internal virtual bool CredentialsAreCopies => false;

        /// <summary>
        /// What the side that knows the credential computes from it and the peer's salt, where
        /// <c>password-sha3-v1</c> computes <c>SHA3-256(credential ‖ salt)</c>. <c>null</c> fails
        /// the handshake. A protocol that reuses this handshake (<c>token-sha3-v1</c>) overrides it.
        /// </summary>
        protected internal virtual byte[] ProveCredential(byte[] credential, byte[] salt)
        {
            if (credential == null || salt == null)
                return null;

            var material = new byte[credential.Length + salt.Length];
            try
            {
                Buffer.BlockCopy(credential, 0, material, 0, credential.Length);
                Buffer.BlockCopy(salt, 0, material, credential.Length, salt.Length);
                return PasswordAuthenticationHandler.ComputeSha3(material);
            }
            finally
            {
                Array.Clear(material, 0, material.Length);
            }
        }

        /// <summary>
        /// Creates the salted credential stored by a server for the
        /// <c>password-sha3-v1</c> protocol. Call this once during account enrollment,
        /// persist the returned hash and salt, and discard the plaintext password.
        /// The hash is a password-equivalent protocol verifier and must be protected
        /// from disclosure, logs, and client-visible data.
        /// </summary>
        public static PasswordHash CreateCredential(byte[] password)
        {
            if (password == null)
                throw new ArgumentNullException(nameof(password));
            if (password.Length == 0)
                throw new ArgumentException("A password cannot be empty.", nameof(password));

            var salt = new byte[32];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(salt);

            var material = new byte[password.Length + salt.Length];
            try
            {
                Buffer.BlockCopy(password, 0, material, 0, password.Length);
                Buffer.BlockCopy(salt, 0, material, password.Length, salt.Length);
                return new PasswordHash(
                    PasswordAuthenticationHandler.ComputeSha3(material),
                    salt);
            }
            finally
            {
                Array.Clear(material, 0, material.Length);
            }
        }

        // Provider-local secrets for the credentials of unknown accounts, made on first use.
        byte[] unknownVerifierKey;
        byte[] unknownSaltKey;

        /// <summary>
        /// A credential for an account that does not exist, for
        /// <see cref="GetHostedAccountCredential(string, string)"/> to return in place of
        /// "no account", so that the handshake with an unknown identity runs and fails exactly as
        /// one with a wrong password does and the two cannot be told apart.
        /// </summary>
        /// <remarks>
        /// The hash and the salt are HMAC-SHA256 values of the domain and the identity under two
        /// random keys held by this provider instance: the same identity gets the same credential
        /// for as long as the provider lives (so retries look like a real account), different
        /// identities get unrelated ones (a single shared dummy would itself mark unknown users),
        /// and nobody without the keys can compute them. No password matches them. Bound the length
        /// of the identity and the domain before calling this with peer-supplied values.
        /// </remarks>
        protected PasswordHash CreateUnknownAccountCredential(string identity, string domain)
        {
            if (unknownVerifierKey == null || unknownSaltKey == null)
            {
                var verifierKey = new byte[32];
                var saltKey = new byte[32];
                using (var random = RandomNumberGenerator.Create())
                {
                    random.GetBytes(verifierKey);
                    random.GetBytes(saltKey);
                }

                System.Threading.Interlocked.CompareExchange(ref unknownVerifierKey, verifierKey, null);
                System.Threading.Interlocked.CompareExchange(ref unknownSaltKey, saltKey, null);
            }

            var context = EncodeAccount(identity, domain);
            try
            {
                using (var verifier = new HMACSHA256(unknownVerifierKey))
                using (var salt = new HMACSHA256(unknownSaltKey))
                    return new PasswordHash(verifier.ComputeHash(context), salt.ComputeHash(context));
            }
            finally
            {
                Array.Clear(context, 0, context.Length);
            }
        }

        // Length-prefixed domain then identity, so that no two pairs encode alike.
        static byte[] EncodeAccount(string identity, string domain)
        {
            var identityBytes = Encoding.UTF8.GetBytes(identity ?? string.Empty);
            var domainBytes = Encoding.UTF8.GetBytes(domain ?? string.Empty);
            var context = new byte[4 + domainBytes.Length + 4 + identityBytes.Length];

            WriteInt32LittleEndian(context, 0, domainBytes.Length);
            Buffer.BlockCopy(domainBytes, 0, context, 4, domainBytes.Length);
            WriteInt32LittleEndian(context, 4 + domainBytes.Length, identityBytes.Length);
            Buffer.BlockCopy(identityBytes, 0, context, 8 + domainBytes.Length, identityBytes.Length);

            return context;
        }

        static void WriteInt32LittleEndian(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        public IAuthenticationHandler CreateAuthenticationHandler(AuthenticationContext context)
        {
            var authHandler = new PasswordAuthenticationHandler(context.Mode, 
                context.Direction,
                context.InitiatorIdentity,
                context.ResponderIdentity,
                context.HostName, 
                context.Domain,
                this);

            return authHandler;
        }

        /// <summary>
        /// Length of the salt sent for an account that does not exist, so that the answer to its
        /// name is the one a wrong password gets and a peer cannot tell which names exist. Set it
        /// to the length of the salts of the real accounts. Zero answers an unknown name with a
        /// failure at once.
        /// </summary>
        public virtual int DecoySaltLength { get; set; } = 16;

        public virtual PasswordHash GetHostedAccountCredential(string identity, string domain)
        {
            return new PasswordHash();
        }

        public virtual IdentityPassword GetSelfIdentityAndCredential(string domain, string hostname)
        {
            return new IdentityPassword();
        }

        public virtual byte[] GetSelfCredential(string identity, string domain, string hostname)
        {
            return null;
        }

        /// <summary>
        /// Asked after the handshake succeeded and before the session is usable; answer
        /// <c>false</c> (or fail) to refuse it. The default accepts every authenticated session.
        /// </summary>
        public virtual AsyncReply<bool> Login(Session session)
        {
            return new AsyncReply<bool>(true);
        }

        /// <summary>
        /// Told when an established session ends. The reply is not waited for.
        /// </summary>
        public virtual AsyncReply<bool> Logout(Session session)
        {
            return new AsyncReply<bool>(true);
        }
    }
}
