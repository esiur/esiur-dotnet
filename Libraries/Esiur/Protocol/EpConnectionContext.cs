using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;
using Esiur.Security.Cryptography;
using Esiur.Security.Membership;
using Esiur.Security.Permissions;
using System;
using System.Collections.Generic;
using System.Text;

namespace Esiur.Protocol;

public class EpConnectionContext : IResourceContext
{
    // A stack trace and a source name tell a peer how the node is built; a host that wants them
    // while it is developed asks for them.
    public ExceptionLevel ExceptionLevel { get; set; }
        = ExceptionLevel.Code | ExceptionLevel.Message;

    /// <summary>
    /// Whether the node this connection is opened to may use this node's resources through it:
    /// attach to them, query them, call them, create and delete them. Off unless asked for, so
    /// that connecting to a node hands it nothing; see <see cref="EpConnection.ServeRequests"/>.
    /// </summary>
    public bool ServeRequests { get; set; }

    //public Func<AuthorizationRequest, AsyncReply<object>> Authenticator { get; set; }
    //public Func<AuthorizationRequest, AsyncReply<object>> Authenticator { get; set; }

    public AuthenticationMode AuthenticationMode { get; set; } = AuthenticationMode.None;
    public string Identity { get; set; }

    /// <summary>
    /// Expected responder identity for responder-authenticated and dual-identity
    /// protocols. Leaving this unset accepts any responder identity trusted by the
    /// selected authentication provider for the requested domain.
    /// </summary>
    public string ResponderIdentity { get; set; }

    public string AuthenticationProtocol { get; set; }
        = PasswordAuthenticationProvider.ProtocolName;

    /// <summary>
    /// The provider of this connection's credentials, in place of the one the warehouse has
    /// registered under <see cref="AuthenticationProtocol"/>; for example a
    /// <see cref="SessionTokenCredentialProvider"/> holding this connection's token. The protocol
    /// offered is the provider's <see cref="IAuthenticationProvider.DefaultName"/>.
    /// </summary>
    public IAuthenticationProvider AuthenticationProvider { get; set; }

    /// <summary>
    /// Controls whether the authenticated session key must protect EP traffic.
    /// </summary>
    public EncryptionMode EncryptionMode { get; set; } = EncryptionMode.None;

    /// <summary>
    /// Encryption provider protocol names offered to the responder, in preference order.
    /// </summary>
    public string[] EncryptionProviders { get; set; } = new[] { "aes-gcm" };

    public bool AutoReconnect { get; set; } = false;

    /// <summary>Delay between reconnect attempts, in seconds.</summary>
    public uint ReconnectInterval { get; set; } = 5;

    /// <summary>See <see cref="EpConnection.KeepAliveInterval"/>: seconds, 0 turns keep-alive off.</summary>
    public uint KeepAliveInterval { get; set; } = 30;

    /// <summary>See <see cref="EpConnection.KeepAliveTime"/>: seconds, 0 turns keep-alive off.</summary>
    public uint KeepAliveTime { get; set; } = 30;

    /// <summary>
    /// Maximum time allowed for authentication, encryption setup, and any required
    /// protected key rotation. A non-positive value disables the deadline.
    /// </summary>
    public TimeSpan AuthenticationTimeout { get; set; } = TimeSpan.FromSeconds(30);

    // Tensors above the limits as arguments and return values (docs/tensor-arguments.md). Each
    // one left null keeps the default of EpConnection.

    /// <summary>See <see cref="EpConnection.InlineTensorLimit"/>.</summary>
    public long? InlineTensorLimit { get; set; }

    /// <summary>See <see cref="EpConnection.MaximumArgumentLoad"/>.</summary>
    public long? MaximumArgumentLoad { get; set; }

    /// <summary>See <see cref="EpConnection.MaximumResultLoad"/>.</summary>
    public long? MaximumResultLoad { get; set; }

    /// <summary>See <see cref="EpConnection.MaximumLeasedBytes"/>.</summary>
    public long? MaximumLeasedBytes { get; set; }

    /// <summary>See <see cref="EpConnection.MaximumLeases"/>.</summary>
    public int? MaximumLeases { get; set; }

    /// <summary>See <see cref="EpConnection.LeaseIdleTimeout"/>.</summary>
    public TimeSpan? LeaseIdleTimeout { get; set; }

    /// <summary>See <see cref="EpConnection.MaximumPendingLeaseReads"/>.</summary>
    public int? MaximumPendingLeaseReads { get; set; }

    /// <summary>See <see cref="EpConnection.LeaseCopies"/>.</summary>
    public LeaseCopies? LeaseCopies { get; set; }

    /// <summary>See <see cref="EpConnection.LeaseReadWindow"/>.</summary>
    public int? LeaseReadWindow { get; set; }

    /// <summary>See <see cref="EpConnection.LeaseStallTimeout"/>.</summary>
    public TimeSpan? LeaseStallTimeout { get; set; }

    //public string Username { get; set; }

    /// <summary>
    /// Uses WebSocket transport when set. The absolute <c>ws</c> or <c>wss</c>
    /// URI can include the endpoint path and query string.
    /// </summary>
    public Uri WebSocketUri { get; set; }

    // public string Password { get; set; }

    //public string Token { get; set; }

    //public ulong TokenIndex { get; set; }

    public string Domain { get; set; }

    public Map<string, object> Attributes {  get; set; }

    public Map<string, object> Properties { get; set; }

    public ulong Age { get; }
}
