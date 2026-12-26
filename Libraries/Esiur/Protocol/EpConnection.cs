/*
 
Copyright (c) 2017-2025 Ahmed Kh. Zamil

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Misc;
using Esiur.Net;
using Esiur.Net.Http;
using Esiur.Net.Packets;
using Esiur.Net.Packets.Http;
using Esiur.Net.Sockets;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Cryptography;
using Esiur.Security.Membership;
using Esiur.Security.Permissions;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Esiur.Protocol;

public partial class EpConnection : NetworkConnection, IStore
{


    public delegate void ProtocolGeneralHandler(EpConnection connection, ParsedTdu dataType, byte[] data);

    public delegate void ProtocolRequestReplyHandler(EpConnection connection, uint callbackId, ParsedTdu dataType, byte[] data);

    // Delegates
    public delegate void ReadyEvent(EpConnection sender);
    public delegate void ErrorEvent(EpConnection sender, byte errorCode, string errorMessage);
    public delegate void ResumedEvent(EpConnection sender);

    // Events

    /// <summary>
    /// Ready event is raised when autoReconnect is enabled and the connection is restored.
    /// </summary>
    public event ResumedEvent OnResumed;

    /// <summary>
    /// Ready event is raised when the connection is fully established.
    /// </summary>
    public event ReadyEvent OnReady;

    /// <summary>
    /// Error event
    /// </summary>
    public event ErrorEvent OnError;


    // Fields
    bool _invalidCredentials = false;
    // Whether the peer has sent the Initialize of its handshake. A connection that accepts is
    // made for one socket, so this is not reset.
    bool _initializeReceived;

    enum OutboundProtectionState : byte
    {
        Plaintext,
        Encrypted,
        Closed,
    }

    const int EncryptedRecordHeaderSize = 4;
    readonly object _encryptionSendLock = new object();
    NetworkBuffer _decryptedReceiveBuffer = new NetworkBuffer();
    OutboundProtectionState _outboundProtectionState = OutboundProtectionState.Plaintext;
    volatile bool _decryptInbound;
    string[] _offeredEncryptionProviders = Array.Empty<string>();

    DateTime? _lastKeepAliveReceived;


    EpPacket _packet; //= new EpPacket();
    EpAuthPacket _authPacket;// = new EpAuthPacket();


    Session _session;

    AsyncReply<bool> _openReply;
    readonly object _connectLifecycleLock = new object();
    long _connectAttemptGeneration;
    bool _isDestroyed;
    bool _connectAttemptIsRetrying;
    CancellationTokenSource _connectRetryCancellation;
    volatile bool _autoReconnect;
    // The application closed the connection: nothing reconnects until it connects again.
    volatile bool _closedByApplication;
    // The socket whose transport is being opened; not assigned yet.
    ISocket _connectingSocket;

    bool _authenticated;
    bool _authenticationHandshakeSucceeded;
    bool _authenticationKeyRotationStarted;
    bool _authenticationKeyRotationSucceeded;

    IAuthenticationProvider _authenticationProvider;
    AuthenticationContext _authenticationContext;
    IAuthenticationHandler _disposedAuthenticationHandler;
    readonly object _authenticationLifecycleLock = new object();
    CancellationTokenSource _authenticationDeadlineCancellation;
    long _authenticationAttemptGeneration;

    string _hostname;
    ushort _port = EpProtocol.DefaultPort;

    bool _initialPacket = true;
    AuthenticationDirection _authDirection = AuthenticationDirection.Responder;

    Map<ulong, RemoteTypeDef> _remoteTypeDefs = new Map<ulong, RemoteTypeDef>();

    // Properties

    public DateTime LoginDate { get; private set; }

    /// <summary>
    /// Distributed server responsible for this connection, usually for incoming connections.
    /// </summary>
    /// 
    EpServer _server;
    Warehouse _serverWarehouse;

    public EpServer Server => _server;
    internal Warehouse ParsingWarehouse => Instance?.Warehouse ?? _serverWarehouse ?? Warehouse.Default;
    //public EpServer Server
    //{
    //    get => _server;
    //    internal set
    //    {
    //        _server = value;
    //        if (_authPacket == null)
    //            _authPacket = new EpAuthPacket(value.Instance.Warehouse);
    //        if (_packet == null)
    //            _packet = new EpPacket(value.Instance.Warehouse);
    //    }
    //}


    /// <summary>
    /// The session related to this connection.
    /// </summary>
    public Session Session => _session;

    /// <summary>
    /// True after authenticated encryption is active in both directions.
    /// </summary>
    public bool IsEncrypted => _session?.EncryptionActive ?? false;

    [Export]
    public virtual EpConnectionStatus Status { get; private set; }

    [Export]
    public virtual uint Jitter { get; private set; }

    // Attributes

    //[Attribute]
    // A stack trace and a source name tell a peer how the node is built; a host that wants them
    // while it is developed asks for them.
    public ExceptionLevel ExceptionLevel { get; set; }
        = ExceptionLevel.Code | ExceptionLevel.Message;

    /// <summary>
    /// Names the errors whose text a peer may read although <see cref="ExceptionLevel"/> leaves
    /// messages out. It is given the exception a call failed with and answers the text to send, or
    /// null to send none. Asked only when <see cref="ExceptionLevel"/> has no <c>Message</c>, on
    /// whatever thread the call failed; one that throws sends nothing. An answer is sent as it is,
    /// so answer with texts known in advance rather than with any exception's own message.
    /// </summary>
    public Func<Exception, string> PublicErrorMessage { get; set; }

    /// <summary>
    /// On a connection this node opened: whether the node it is opened to may use this node's
    /// resources through it. Off unless asked for. A node that connects out is a client of the
    /// other, and without this the other could attach to whatever this warehouse holds, the
    /// resources of its other connections included, by trying ids in turn. With it off the
    /// requests that concern resources are answered <c>NotAllowed</c>; type definitions, the
    /// leases of this node's own calls and keep-alives are still served, as a call needs them.
    /// A connection a server accepted always serves, under the server's managers.
    /// </summary>
    public bool ServeRequests { get; set; }

    // The requests a node answers for the calls it makes itself, whatever it serves.
    static bool ConcernsOwnCalls(EpPacketRequest request)
        => request == EpPacketRequest.GetLeaseRegion
        || request == EpPacketRequest.TypeDefIdsByNames
        || request == EpPacketRequest.TypeDefById
        || request == EpPacketRequest.LinkTypeDefs
        || request == EpPacketRequest.SyncTypeDefs
        || request == EpPacketRequest.KeepAlive
        || request == EpPacketRequest.PullStream
        || request == EpPacketRequest.TerminateExecution
        || request == EpPacketRequest.HaltExecution
        || request == EpPacketRequest.ResumeExecution;



    /// <summary>
    /// Whether a client connection that was lost is opened again, every
    /// <see cref="ReconnectInterval"/> seconds until it succeeds. Only <see cref="Close"/>,
    /// <see cref="Destroy"/> and refused credentials end that.
    /// </summary>
    //[Attribute]
    public bool AutoReconnect
    {
        get => _autoReconnect;
        set
        {
            AsyncReply<bool> canceledReply = null;
            CancellationTokenSource retryCancellation = null;

            lock (_connectLifecycleLock)
            {
                _autoReconnect = value;
                if (value || !_connectAttemptIsRetrying)
                    return;

                _connectAttemptIsRetrying = false;
                retryCancellation = _connectRetryCancellation;
                _connectRetryCancellation = null;

                var pending = Volatile.Read(ref _openReply);
                if (pending != null
                    && ReferenceEquals(
                        Interlocked.CompareExchange(ref _openReply, null, pending),
                        pending))
                {
                    Status = EpConnectionStatus.Closed;
                    canceledReply = pending;
                }
            }

            CancelAndDispose(retryCancellation);
            TriggerOpenError(
                canceledReply,
                new AsyncException(
                    ErrorType.Management,
                    0,
                    "Automatic reconnect was canceled."));
        }
    }

    //[Attribute]
    public uint ReconnectInterval { get; set; } = 5;

    //[Attribute]
    //public string Username { get; set; }

    /// <summary>
    /// Full WebSocket endpoint used by outbound connections. When null, EP uses
    /// its native TCP transport (except on browser runtimes).
    /// </summary>
    public Uri WebSocketUri { get; set; }

    // Test seam for verifying the same fresh-socket policy used by native TCP and
    // FrameworkWebSocket reconnects without expanding the public API.
    internal Func<ISocket> ClientSocketFactory { get; set; }

    //[Attribute]
    //public string Password { get; set; }

    //[Attribute]
    //public string Token { get; set; }

    //[Attribute]
    //public ulong TokenIndex { get; set; }

    //[Attribute]
    //public string Domain { get; set; }

    string _remoteDomain, _localDomain;

    public string RemoteDomain
    {
        get => _remoteDomain;
        set
        {
            _remoteDomain = value;
            _session.RemoteHeaders.Domain = value;
        }
    }

    public string LocalDomain
    {
        get => _localDomain;
        set
        {
            _localDomain = value;
            _session.LocalHeaders.Domain = value;
        }

    }

    public bool Remove(IResource resource)
    {
        // nothing to do
        return true;
    }




    /// <summary>
    /// Send data to the other end as parameters
    /// </summary>
    /// <param name="values">Values will be converted to bytes then sent.</param>
    internal SendList SendParams(AsyncReply<object[]> reply = null)
    {
        return new SendList(this, reply);
    }

    /// <summary>
    /// Send raw data through the connection.
    /// </summary>
    /// <param name="data">Data to send.</param>
    public override void Send(byte[] data)
    {
#if VERBOSE
            Console.WriteLine("Client: {0}", data.Length);
#endif

        lock (_encryptionSendLock)
        {
            if (_outboundProtectionState == OutboundProtectionState.Closed)
                return;

            PacketSent?.Invoke(data);
            Global.Counters["Ep Sent Packets"]++;
            var metrics = _runtimeMetrics;
            if (metrics != null)
            {
                Interlocked.Add(ref metrics.SentBytes, data.LongLength);
                Interlocked.Increment(ref metrics.SentPackets);
            }

            if (_outboundProtectionState == OutboundProtectionState.Encrypted)
                base.Send(ComposeEncryptedRecord(data));
            else
                base.Send(data);
        }
    }

    public override void Send(byte[] data, int offset, int length)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));
        if (offset < 0 || length < 0 || offset > data.Length - length)
            throw new ArgumentOutOfRangeException(nameof(offset));

        var message = new byte[length];
        Buffer.BlockCopy(data, offset, message, 0, length);
        Send(message);
    }

    public override AsyncReply<bool> SendAsync(byte[] message, int offset, int length)
    {
        if (message == null)
            throw new ArgumentNullException(nameof(message));
        if (offset < 0 || length < 0 || offset > message.Length - length)
            throw new ArgumentOutOfRangeException(nameof(offset));

        lock (_encryptionSendLock)
        {
            if (_outboundProtectionState == OutboundProtectionState.Closed)
                return new AsyncReply<bool>(false);
            if (_outboundProtectionState == OutboundProtectionState.Plaintext)
                return base.SendAsync(message, offset, length);

            var plaintext = new byte[length];
            Buffer.BlockCopy(message, offset, plaintext, 0, length);
            var record = ComposeEncryptedRecord(plaintext);
            return base.SendAsync(record, 0, record.Length);
        }
    }

    byte[] ComposeEncryptedRecord(byte[] plaintext)
    {
        var cipher = _session?.SymetricCipher
            ?? throw new InvalidOperationException("Session encryption is active without a cipher.");
        var provider = _session.EncryptionProvider
            ?? throw new InvalidOperationException("Session encryption is active without a provider.");
        var maximumRecordSize = ParsingWarehouse.Configuration.Encryption.MaximumRecordSize;
        var remoteMaximumRecordSize = _session?.RemoteMaximumEncryptedRecordSize ?? 0;

        if (maximumRecordSize > 0
            && (ulong)plaintext.LongLength + provider.MaximumRecordOverhead > maximumRecordSize)
            throw new ParserLimitException(
                $"Encrypted record would exceed the {maximumRecordSize}-byte limit.");
        if (remoteMaximumRecordSize > 0
            && (ulong)plaintext.LongLength + provider.MaximumRecordOverhead > remoteMaximumRecordSize)
            throw new RemoteParserLimitException(
                $"Encrypted record would exceed the peer's advertised {remoteMaximumRecordSize}-byte limit.");

        var protectedPayload = cipher.Encrypt(plaintext);

        if (maximumRecordSize > 0 && protectedPayload.Length > maximumRecordSize)
            throw new InvalidOperationException(
                $"Encryption provider `{provider.DefaultName}` exceeded its declared record overhead.");
        if (remoteMaximumRecordSize > 0 && protectedPayload.Length > remoteMaximumRecordSize)
            throw new RemoteParserLimitException(
                $"Encrypted record of {protectedPayload.Length} bytes exceeds the peer's advertised {remoteMaximumRecordSize}-byte limit.");
        if (protectedPayload.Length > int.MaxValue - EncryptedRecordHeaderSize)
            throw new ParserLimitException("Encrypted record exceeds the runtime allocation limit.");

        var record = new byte[EncryptedRecordHeaderSize + protectedPayload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(record.AsSpan(0, EncryptedRecordHeaderSize),
                                              (uint)protectedPayload.Length);
        Buffer.BlockCopy(protectedPayload, 0, record, EncryptedRecordHeaderSize, protectedPayload.Length);
        return record;
    }

    /// <summary>
    /// KeyList to store user variables related to this connection.
    /// </summary>
    public KeyList<string, object> Variables { get; } = new KeyList<string, object>();

    /// <summary>
    /// IResource interface.
    /// </summary>
    public Instance Instance
    {
        get;
        set;
    }

    /// <summary>
    /// Assign a socket to the connection.
    /// </summary>
    /// <param name="socket">Any socket that implements ISocket.</param>
    public override void Assign(ISocket socket)
    {
        base.Assign(socket);

        _session.LocalHeaders.IPAddress = socket.RemoteEndPoint.Address.GetAddressBytes();

        if (socket.State == SocketState.Established &&
            _authDirection == AuthenticationDirection.Initiator)
        {
            // Outbound sockets normally finish connecting before they are assigned a
            // receiver, so no NetworkConnect callback is delivered. Enter the same
            // lifecycle path explicitly to start the deadline and generation guard.
            Connected();
        }
    }

    private void Declare()
    {
        if (_authDirection != AuthenticationDirection.Initiator)
            return;

        if (RequiresAuthenticationKeyRotation()
            && _session.EncryptionMode == EncryptionMode.None)
        {
            RejectEncryption("Authentication key rotation requires encrypted transport protection.");
            return;
        }

        if (_session.EncryptionMode != EncryptionMode.None)
        {
            try
            {
                PrepareEncryptionOffer();
            }
            catch (Exception ex)
            {
                _invalidCredentials = true;
                FailPendingOpen(new AsyncException(
                    ErrorType.Management,
                    0,
                    ex.Message));
                CloseTransport();
                return;
            }
        }

        PopulateLocalLimitHeaders();
        var headers = _session.LocalHeaders.Copy();

        // Anonymous sessions still exchange typed records. They therefore
        // need a non-empty schema namespace just like authenticated sessions;
        // otherwise the responder cannot cache a fetched RemoteTypeDef.
        if (string.IsNullOrWhiteSpace(headers.Domain))
            headers.Domain = _remoteDomain ?? _hostname ?? "anonymous";

        if (_session.AuthenticationMode != AuthenticationMode.None)
        {
            if (_session.AuthenticationHandler == null)
                throw new Exception("Authentication handler must be assigned for the session.");

            var initAuthResult = _session.AuthenticationHandler.Process(null);

            if (initAuthResult.Ruling == AuthenticationRuling.Failed)
            {
                // No credential to offer (a provider without the password, a token that was
                // revoked or cleared): the open fails as for wrong credentials, and a reconnect
                // does not try again.
                _invalidCredentials = true;
                FailPendingOpen(new AsyncException(
                    ErrorType.Management,
                    (ushort)ExceptionCode.AccessDenied,
                    "Authentication initialization failed."));
                CloseTransport();
                return;
            }

            if (initAuthResult.Ruling == AuthenticationRuling.Succeeded)
            {
                AdoptSessionKey(initAuthResult);
                _session.LocalIdentity = initAuthResult.LocalIdentity;
                _session.RemoteIdentity = initAuthResult.RemoteIdentity;
            }

            headers.AuthenticationProtocol = _session.AuthenticationHandler.Protocol;
            headers.AuthenticationData = initAuthResult.AuthenticationData;
            headers.Domain = _remoteDomain;

        }

        SendAuthHeaders((EpAuthPacketMethod)(
              (byte)EpAuthPacketMethod.Initialize
            | ((byte)_session.AuthenticationMode & 0x3) << 2
            | ((byte)_session.EncryptionMode & 0x3)), headers);
    }

    void PopulateLocalLimitHeaders()
    {
        var configuration = ParsingWarehouse.Configuration;
        _session.LocalHeaders.Version = ProtocolVersion;
        var features = new List<ushort>(LocalFeaturesOverride ?? LocalFeatures);
        if (LocalFeaturesOverride == null && Server?.SessionTokenProvider != null)
            features.Add((ushort)EpFeature.SessionToken);
        _session.LocalHeaders.Features = features.ToArray();
        _session.LocalHeaders.MaximumPacketSize = configuration.Parser.MaximumPacketSize;
        _session.LocalHeaders.MaximumAllocationSize = configuration.Parser.MaximumAllocationSize;
        _session.LocalHeaders.MaximumCollectionItems = configuration.Parser.MaximumCollectionItems;
        _session.LocalHeaders.MaximumTypeMetadataDepth = configuration.Parser.MaximumTypeMetadataDepth;
        _session.LocalHeaders.MaximumEncryptedRecordSize = configuration.Encryption.MaximumRecordSize;
    }

    void PrepareEncryptionOffer()
    {
        if (_session.AuthenticationMode == AuthenticationMode.None)
            throw new InvalidOperationException(
                "Session-key encryption requires an authenticated session.");
        if (_session.EncryptionMode != EncryptionMode.EncryptWithSessionKey
            && _session.EncryptionMode != EncryptionMode.EncryptWithSessionKeyAndAddress)
            throw new InvalidOperationException($"Unsupported encryption mode `{_session.EncryptionMode}`.");

        var warehouse = Instance?.Warehouse ?? _serverWarehouse ?? Warehouse.Default;
        var configured = _offeredEncryptionProviders ?? Array.Empty<string>();
        if (configured.Length == 0)
            configured = warehouse.GetEncryptionProviderNames();

        var offered = configured
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .Where(x => warehouse.TryGetEncryptionProvider(x) != null)
            .ToArray();

        if (offered.Length == 0)
            throw new InvalidOperationException(
                "Encryption was requested but none of the offered providers are registered.");

        _offeredEncryptionProviders = offered;
        _session.LocalHeaders.SupportedCiphers = offered;
        _session.LocalHeaders.CipherType = null;
        _session.LocalHeaders.CipherNonce = Global.GenerateBytes(32);
    }

    bool NegotiateEncryptionAsResponder(SessionHeaders localHeaders)
    {
        _session.EncryptionMode = _authPacket.EncryptionMode;

        if (_session.EncryptionMode == EncryptionMode.None)
        {
            if (Server?.RequireEncryption == true)
                return RejectEncryption("This server requires an encrypted authenticated session.");

            return true;
        }

        if (_session.EncryptionMode != EncryptionMode.EncryptWithSessionKey
            && _session.EncryptionMode != EncryptionMode.EncryptWithSessionKeyAndAddress)
            return RejectEncryption("The requested encryption mode is not supported.");
        if (_authPacket.AuthMode == AuthenticationMode.None)
            return RejectEncryption("Session-key encryption requires authentication.");

        var offered = _session.RemoteHeaders.SupportedCiphers ?? Array.Empty<string>();
        var allowed = Server?.AllowedEncryptionProviders ?? Array.Empty<string>();
        var selected = offered.FirstOrDefault(name =>
            !string.IsNullOrWhiteSpace(name)
            && allowed.Contains(name, StringComparer.Ordinal)
            && _serverWarehouse.TryGetEncryptionProvider(name) != null);

        if (selected == null)
            return RejectEncryption("No mutually supported encryption provider is available.");
        if (_session.RemoteHeaders.CipherNonce == null
            || _session.RemoteHeaders.CipherNonce.Length < 16
            || _session.RemoteHeaders.CipherNonce.Length > 64)
            return RejectEncryption("The initiator did not supply a valid cipher nonce.");

        _session.EncryptionProvider = _serverWarehouse.GetEncryptionProvider(selected);
        _session.LocalHeaders.SupportedCiphers = allowed
            .Where(name => _serverWarehouse.TryGetEncryptionProvider(name) != null)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        _session.LocalHeaders.CipherType = selected;
        _session.LocalHeaders.CipherNonce = Global.GenerateBytes(32);

        localHeaders.SupportedCiphers = _session.LocalHeaders.SupportedCiphers;
        localHeaders.CipherType = selected;
        localHeaders.CipherNonce = _session.LocalHeaders.CipherNonce;
        return true;
    }

    bool AcceptEncryptionAsInitiator()
    {
        if (_session.EncryptionMode == EncryptionMode.None)
            return _session.RemoteHeaders.CipherType == null
                || RejectEncryption("The responder selected encryption that was not requested.");

        var selected = _session.RemoteHeaders.CipherType;
        if (string.IsNullOrWhiteSpace(selected)
            || !_offeredEncryptionProviders.Contains(selected, StringComparer.Ordinal))
            return RejectEncryption("The responder did not select an offered encryption provider.");
        if (_session.RemoteHeaders.CipherNonce == null
            || _session.RemoteHeaders.CipherNonce.Length < 16
            || _session.RemoteHeaders.CipherNonce.Length > 64)
            return RejectEncryption("The responder did not supply a valid cipher nonce.");

        var provider = Instance?.Warehouse.TryGetEncryptionProvider(selected);
        if (provider == null)
            return RejectEncryption($"Encryption provider `{selected}` is not registered locally.");

        _session.EncryptionProvider = provider;
        return true;
    }

    /// <summary>
    /// The wire protocol this library speaks. It is sent in <see cref="SessionHeaders.Version"/>
    /// and a peer with a different one is refused during the handshake, so a mixed deployment
    /// fails with a clear reason instead of at the first value it cannot parse. Version 1 is
    /// every release that did not send the header; 2 added tensors and packed float lists
    /// (docs/tensor-type.md).
    /// </summary>
    public const int ProtocolVersion = 2;

    /// <summary>The protocol version a peer declared; a missing header means version 1.</summary>
    internal static long ReadProtocolVersion(object value)
    {
        switch (value)
        {
            case null: return 1;
            case byte or sbyte or short or ushort or int or uint or long:
                return Convert.ToInt64(value);
            case ulong unsigned:
                return unsigned > long.MaxValue ? -1 : (long)unsigned;
            default:
                // Not an integer: no version this library knows.
                return -1;
        }
    }

    bool AcceptRemoteProtocolVersion()
    {
        var declared = _session.RemoteHeaders.Version;
        var remote = ReadProtocolVersion(declared);

        if (remote == ProtocolVersion)
            return true;

        var message = remote < 0
            ? $"Protocol version mismatch: this peer speaks version {ProtocolVersion} and the remote peer sent a version that is not an integer."
            : $"Protocol version mismatch: this peer speaks version {ProtocolVersion} and the remote peer speaks version {remote}.";

        _invalidCredentials = true;

        try
        {
            SendAuthMessage(EpAuthPacketMethod.ErrorTerminate, message);
        }
        catch (Exception ex)
        {
            Global.Log("EpConnection:ProtocolVersion", LogType.Warning, ex.Message);
        }

        FailPendingOpen(new AsyncException(ErrorType.Management, 0, message));
        Task.Delay(100).ContinueWith(_ => CloseTransport());
        return false;
    }

    bool RejectEncryption(string message)
    {
        _invalidCredentials = true;

        try
        {
            SendAuthMessage(EpAuthPacketMethod.ErrorMustEncrypt, message);
        }
        catch (Exception ex)
        {
            Global.Log("EpConnection:EncryptionNegotiation", LogType.Warning, ex.Message);
        }

        FailPendingOpen(new AsyncException(ErrorType.Management, 0, message));
        Task.Delay(100).ContinueWith(_ => CloseTransport());
        return false;
    }

    bool RequiresAuthenticationKeyRotation()
        => _session?.AuthenticationHandler is IAuthenticationKeyRotationHandler handler
           && handler.RequiresKeyRotation;

    void MarkAuthenticationHandshakeSucceeded()
    {
        _authenticationHandshakeSucceeded = true;

        // A required protected post-authentication exchange is part of session
        // authentication, not an optional follow-up. Keep the public session state
        // false until that exchange has committed and readiness is published.
        _session.Authenticated = !RequiresAuthenticationKeyRotation();
    }

    void BeginAuthenticationKeyRotation()
    {
        if (_authDirection != AuthenticationDirection.Initiator)
        {
            FailAuthenticationKeyRotation("Only the connection initiator can begin authentication key rotation.");
            return;
        }

        if (_session?.AuthenticationHandler is not IAuthenticationKeyRotationHandler handler
            || !handler.RequiresKeyRotation)
        {
            FailAuthenticationKeyRotation("The authentication handler does not support required key rotation.");
            return;
        }

        if (_session.EncryptionMode == EncryptionMode.None || !_session.EncryptionActive)
        {
            FailAuthenticationKeyRotation("Authentication key rotation requires active encrypted transport protection.");
            return;
        }

        if (_authenticationKeyRotationStarted)
        {
            FailAuthenticationKeyRotation("Authentication key rotation was started more than once.");
            return;
        }

        _authenticationKeyRotationStarted = true;

        AuthenticationKeyRotationResult result;
        try
        {
            result = handler.BeginKeyRotation();
        }
        catch (Exception ex)
        {
            FailAuthenticationKeyRotation(ex.Message);
            return;
        }

        HandleAuthenticationKeyRotationResult(result);
    }

    void ProcessAuthenticationKeyRotation(object data)
    {
        if (_session?.AuthenticationHandler is not IAuthenticationKeyRotationHandler handler
            || !handler.RequiresKeyRotation)
        {
            FailAuthenticationKeyRotation("Unexpected authentication key-rotation message.");
            return;
        }

        if (_session.EncryptionMode == EncryptionMode.None || !_session.EncryptionActive)
        {
            FailAuthenticationKeyRotation("Authentication key rotation was received outside encrypted transport protection.");
            return;
        }

        if (_authDirection == AuthenticationDirection.Initiator
            && !_authenticationKeyRotationStarted)
        {
            FailAuthenticationKeyRotation("Authentication key rotation was not initiated locally.");
            return;
        }

        _authenticationKeyRotationStarted = true;

        AuthenticationKeyRotationResult result;
        try
        {
            result = handler.ProcessKeyRotation(data);
        }
        catch (Exception ex)
        {
            FailAuthenticationKeyRotation(ex.Message);
            return;
        }

        HandleAuthenticationKeyRotationResult(result);
    }

    void HandleAuthenticationKeyRotationResult(AuthenticationKeyRotationResult result)
    {
        if (result == null)
        {
            FailAuthenticationKeyRotation("The authentication key-rotation handler returned no result.");
            return;
        }

        if (result.Ruling == AuthenticationKeyRotationRuling.Failed)
        {
            FailAuthenticationKeyRotation(result.Error);
            return;
        }

        if (result.Ruling == AuthenticationKeyRotationRuling.InProgress)
        {
            _authenticationKeyRotationSucceeded = false;
            SendAuthData(EpAuthPacketMethod.KeyRotation, result.Data);
            return;
        }

        if (result.Ruling != AuthenticationKeyRotationRuling.Succeeded)
        {
            FailAuthenticationKeyRotation("The authentication key-rotation handler returned an invalid ruling.");
            return;
        }

        _authenticationKeyRotationSucceeded = true;

        if (_authDirection == AuthenticationDirection.Initiator)
        {
            // A final action is required even when it carries no data. It tells the
            // responder to commit its side of the rotation and acknowledge readiness.
            SendAuthData(EpAuthPacketMethod.KeyRotation, result.Data);
        }
        else
        {
            AuthenticatonCompleted(() =>
                SendAuthData(EpAuthPacketMethod.KeyRotationEstablished, result.Data));
        }
    }

    void FailAuthenticationKeyRotation(string error)
    {
        var localMessage = string.IsNullOrWhiteSpace(error)
            ? "Authentication key rotation failed."
            : error;
        const string peerMessage = "Authentication key rotation failed.";

        // Handler failures can contain store, account, or concurrency details. Keep
        // those details in local diagnostics while returning a uniform error to the
        // peer so this trust-boundary failure cannot become an information oracle.
        Global.Log("EpConnection:AuthenticationKeyRotation", LogType.Warning, localMessage);

        _invalidCredentials = true;
        _authenticationHandshakeSucceeded = false;
        if (_session != null)
            _session.Authenticated = false;

        try
        {
            SendAuthMessage(EpAuthPacketMethod.ErrorTerminate, peerMessage);
        }
        catch (Exception ex)
        {
            Global.Log("EpConnection:AuthenticationKeyRotation", LogType.Warning, ex.Message);
        }

        FailPendingOpen(new AsyncException(ErrorType.Management, 0, localMessage));
        Task.Delay(100).ContinueWith(_ => CloseTransport());
    }

    void PrepareSessionEncryption()
    {
        if (_session.EncryptionMode == EncryptionMode.None || _session.SymetricCipher != null)
            return;
        if (_session.Key == null || _session.Key.Length == 0)
            throw new InvalidOperationException(
                "The authentication provider did not derive a session key for encryption.");
        if (_session.EncryptionProvider == null)
            throw new InvalidOperationException("No encryption provider was negotiated.");

        var initiator = _authDirection == AuthenticationDirection.Initiator;
        var initiatorNonce = initiator
            ? _session.LocalHeaders.CipherNonce
            : _session.RemoteHeaders.CipherNonce;
        var responderNonce = initiator
            ? _session.RemoteHeaders.CipherNonce
            : _session.LocalHeaders.CipherNonce;
        var initiatorAddress = initiator
            ? _session.RemoteHeaders.IPAddress
            : _session.LocalHeaders.IPAddress;
        var responderAddress = initiator
            ? _session.LocalHeaders.IPAddress
            : _session.RemoteHeaders.IPAddress;
        var offeredProtocols = initiator
            ? _offeredEncryptionProviders
            : _session.RemoteHeaders.SupportedCiphers;
        var authenticationProtocol = initiator
            ? _session.AuthenticationHandler?.Protocol
            : _session.RemoteHeaders.AuthenticationProtocol;

        _session.SymetricCipher = _session.EncryptionProvider.CreateCipher(new EncryptionContext
        {
            Key = _session.Key,
            Direction = _authDirection,
            Mode = _session.EncryptionMode,
            Protocol = initiator
                ? _session.RemoteHeaders.CipherType
                : _session.LocalHeaders.CipherType,
            OfferedProtocols = offeredProtocols?.ToArray() ?? Array.Empty<string>(),
            AuthenticationMode = _session.AuthenticationMode,
            AuthenticationProtocol = authenticationProtocol,
            Domain = initiator ? _remoteDomain : _session.RemoteHeaders.Domain,
            InitiatorNonce = initiatorNonce,
            ResponderNonce = responderNonce,
            InitiatorAddress = initiatorAddress,
            ResponderAddress = responderAddress,
        });
    }

    void EnableInboundEncryption()
    {
        if (_session.SymetricCipher == null)
            throw new InvalidOperationException("Cannot enable encryption before creating a cipher.");

        lock (_encryptionSendLock)
        {
            _decryptInbound = true;
            _session.EncryptionActive =
                _outboundProtectionState == OutboundProtectionState.Encrypted;
        }
    }

    void EnableEncryption(Action firstProtectedSend = null)
    {
        if (_session.SymetricCipher == null)
            throw new InvalidOperationException("Cannot enable encryption before creating a cipher.");

        lock (_encryptionSendLock)
        {
            _decryptInbound = true;
            _outboundProtectionState = OutboundProtectionState.Encrypted;
            _session.EncryptionActive = true;
            firstProtectedSend?.Invoke();
        }
    }

    void SendPlaintextAndEnableEncryption(Action finalPlaintextSend, Action firstProtectedSend)
    {
        if (_session.SymetricCipher == null)
            throw new InvalidOperationException("Cannot enable encryption before creating a cipher.");

        lock (_encryptionSendLock)
        {
            finalPlaintextSend();
            _decryptInbound = true;
            _outboundProtectionState = OutboundProtectionState.Encrypted;
            _session.EncryptionActive = true;
            firstProtectedSend();
        }
    }

    void SetSessionKey(byte[] key)
    {
        // Authentication providers own their result buffers. Keep a private copy so
        // disconnect cleanup cannot erase a provider-wide or cached shared secret.
        var replacement = key == null ? null : (byte[])key.Clone();
        if (_session.Key != null)
            Array.Clear(_session.Key, 0, _session.Key.Length);
        _session.Key = replacement;
    }

    void AdoptSessionKey(AuthenticationResult result)
    {
        if (result == null)
            throw new ArgumentNullException(nameof(result));

        try
        {
            SetSessionKey(result.SessionKey);
        }
        finally
        {
            result.ClearSessionKey();
        }
    }

    void CompletePendingOpen()
    {
        var pending = Interlocked.Exchange(ref _openReply, null);
        if (pending == null)
            return;

        try
        {
            pending.Trigger(true);
        }
        catch (Exception ex)
        {
            Global.Log(ex);
        }
    }

    void FailPendingOpen(Exception exception)
    {
        var pending = Interlocked.Exchange(ref _openReply, null);
        TriggerOpenError(pending, exception);
    }

    static void TriggerOpenError(AsyncReply<bool> pending, Exception exception)
    {
        if (pending == null)
            return;

        try { pending.TriggerError(exception); }
        catch (Exception ex) { Global.Log(ex); }
    }

    void BeginPlaintextHandshake()
    {
        lock (_encryptionSendLock)
        {
            _outboundProtectionState = OutboundProtectionState.Plaintext;
            _decryptInbound = false;
            _decryptedReceiveBuffer = new NetworkBuffer();
            _authenticationHandshakeSucceeded = false;
            _authenticationKeyRotationStarted = false;
            _authenticationKeyRotationSucceeded = false;
            if (_session != null)
                _session.EncryptionActive = false;
        }
    }

    void DisposeAuthenticationHandler()
    {
        var handler = _session?.AuthenticationHandler;
        if (handler == null || ReferenceEquals(handler, _disposedAuthenticationHandler)
            || handler is not IDisposable disposable)
            return;

        _disposedAuthenticationHandler = handler;
        try
        {
            disposable.Dispose();
        }
        catch (Exception ex)
        {
            Global.Log("EpConnection:AuthenticationHandler", LogType.Warning, ex.Message);
        }
    }

    internal void RestartAuthenticationDeadline()
    {
        CancellationTokenSource previous;
        CancellationTokenSource cancellation = null;
        long generation = 0;
        TimeSpan timeout = default;

        lock (_authenticationLifecycleLock)
        {
            previous = _authenticationDeadlineCancellation;
            _authenticationDeadlineCancellation = null;

            if (AuthenticationTimeout > TimeSpan.Zero && !_authenticated)
            {
                cancellation = new CancellationTokenSource();
                _authenticationDeadlineCancellation = cancellation;
                generation = Volatile.Read(ref _authenticationAttemptGeneration);
                timeout = AuthenticationTimeout;
            }
        }

        CancelAndDispose(previous);
        if (cancellation != null)
            _ = EnforceAuthenticationDeadlineAsync(cancellation, generation, timeout);
    }

    async Task EnforceAuthenticationDeadlineAsync(
        CancellationTokenSource cancellation,
        long generation,
        TimeSpan timeout)
    {
        try
        {
            await Task.Delay(timeout, cancellation.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var ownsCancellation = false;
        var timedOut = false;
        lock (_authenticationLifecycleLock)
        {
            if (ReferenceEquals(_authenticationDeadlineCancellation, cancellation))
            {
                ownsCancellation = true;
                _authenticationDeadlineCancellation = null;
                timedOut = generation == Volatile.Read(ref _authenticationAttemptGeneration)
                    && !_authenticated;

                // Winning the deadline makes this attempt terminal before the lock is
                // released. A delayed Warehouse callback can no longer publish it ready.
                if (timedOut)
                    Interlocked.Increment(ref _authenticationAttemptGeneration);
            }
        }

        // Only the path that atomically removed the source owns disposal. Restart
        // and cancellation paths dispose sources they removed themselves.
        if (ownsCancellation)
            cancellation.Dispose();

        if (!timedOut)
            return;

        const string message = "Authentication did not complete before the configured deadline.";
        Global.Log("EpConnection:AuthenticationTimeout", LogType.Warning, message);
        FailPendingOpen(new AsyncException(ErrorType.Management, 0, message));
        CloseTransport();
    }

    void CancelAuthenticationDeadline()
    {
        CancellationTokenSource cancellation;
        lock (_authenticationLifecycleLock)
        {
            cancellation = _authenticationDeadlineCancellation;
            _authenticationDeadlineCancellation = null;
        }

        CancelAndDispose(cancellation);
    }

    void EndAuthenticationAttempt()
    {
        CancellationTokenSource cancellation;
        lock (_authenticationLifecycleLock)
        {
            cancellation = _authenticationDeadlineCancellation;
            _authenticationDeadlineCancellation = null;
            Interlocked.Increment(ref _authenticationAttemptGeneration);
        }

        CancelAndDispose(cancellation);
    }

    static void CancelAndDispose(CancellationTokenSource cancellation)
    {
        if (cancellation == null)
            return;

        try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
        try { cancellation.Dispose(); } catch (ObjectDisposedException) { }
    }

    bool TryPublishAuthenticationReady(
        long generation,
        Action beforeReady,
        out Exception publicationError)
    {
        publicationError = null;

        lock (_authenticationLifecycleLock)
        {
            if (generation != Volatile.Read(ref _authenticationAttemptGeneration)
                || !IsConnected
                || _authenticated)
                return false;

            try
            {
                // The protected completion frame must be queued before application
                // traffic is accepted. Holding the lifecycle lock also arbitrates it
                // atomically against the authentication deadline.
                beforeReady?.Invoke();
            }
            catch (Exception ex)
            {
                publicationError = ex;
                Interlocked.Increment(ref _authenticationAttemptGeneration);
                return false;
            }

            // Some sockets report closure synchronously from Send. The lifecycle lock
            // is re-entrant, so that callback may have invalidated this generation.
            if (generation != Volatile.Read(ref _authenticationAttemptGeneration)
                || !IsConnected)
                return false;

            _session.Authenticated = true;
            _authenticationHandshakeSucceeded = false;
            _authenticated = true;
            return true;
        }
    }

    void DisposeSessionEncryption()
    {
        lock (_encryptionSendLock)
        {
            _outboundProtectionState = OutboundProtectionState.Closed;
            _decryptInbound = false;
            _decryptedReceiveBuffer = new NetworkBuffer();

            if (_session?.SymetricCipher is IDisposable disposable)
                disposable.Dispose();

            if (_session != null)
            {
                _session.SymetricCipher = null;
                _session.EncryptionProvider = null;
                _session.EncryptionActive = false;
                SetSessionKey(null);
            }
        }
    }

    /// <summary>
    /// Create a new distributed connection. 
    /// </summary>
    /// <param name="socket">Socket to transfer data through.</param>
    /// <param name="authenticationHandler">Authentication handler for the session.</param>
    /// <param name="headers">Initial local session headers.</param>
    public EpConnection(ISocket socket, IAuthenticationHandler authenticationHandler, SessionHeaders headers)
    {
        _session = new Session();

        //if (authenticationHandler.Type != AuthenticationType.Initiator)
        //    throw new Exception(""
        //session.AuthenticationType = AuthenticationMode.Initiator;
        _session.LocalHeaders = headers;

        if (authenticationHandler != null)
        {
            _session.AuthenticationHandler = authenticationHandler;
            //session.AuthenticationMode = authenticationHandler.Mode;
        }

        //this.localPasswordOrToken = DC.ToBytes(password);

        init();

        Assign(socket);
    }

    //public EpConnection(ISocket socket, string domain, ulong tokenIndex, string token)
    //{
    //    this.session = new Session();


    //    session.AuthenticationType = AuthenticationType.Client;
    //    session.LocalHeaders[EpAuthPacketHeader.Domain] = domain;
    //    session.LocalHeaders[EpAuthPacketHeader.TokenIndex] = tokenIndex;
    //    session.LocalMethod = AuthenticationMethod.Credentials;
    //    session.RemoteMethod = AuthenticationMethod.None;
    //    this.localPasswordOrToken = DC.ToBytes(token);

    //    init();

    //    Assign(socket);
    //}


    /// <summary>
    /// Create a new instance of a distributed connection
    /// </summary>
    public EpConnection()
    {
        _session = new Session();
        //session.AuthenticationType = AuthenticationMode.Responder;
        //session.AuthenticationResponder = authenticationResponder;

        //authenticationResponder.Initiate(session);
        init();
    }



    public string Link(IResource resource)
    {
        if (resource is EpResource)
        {
            var r = resource as EpResource;
            if (r.Instance.Store == this)
                return this.Instance.Name + "/" + r.ResourceInstanceId;
        }

        return null;
    }


    /// <summary>
    /// Enables or disables retaining delivered resource queue items for diagnostics.
    /// Capture is disabled by default.
    /// </summary>
    public void SetFinishedQueueCapture(bool enabled)
    {
        _queue.SetProcessedCapture(enabled);
    }

    /// <summary>
    /// Atomically returns and removes the retained delivered resource queue items.
    /// </summary>
    public List<AsyncQueueItem<EpResourceQueueItem>> GetFinishedQueue()
    {
        return _queue.DrainProcessed();
    }

    void init()
    {
        //var q = queue;
        _queue.Then((x) =>
        {
            if (x.Type == EpResourceQueueItem.DistributedResourceQueueItemType.Action)
                x.Action();
            else if (x.Type == EpResourceQueueItem.DistributedResourceQueueItemType.Event)
            {
                // Checked before the occurrence reaches a proxy's own handlers.
                if (x.Resource._AcceptsEvent(x.Index, x.Value, x.WellKnown))
                    x.Resource._EmitEventByIndex(x.Index, x.Value, x.Cursor, x.RecordedAt);
            }
            else if (x.RegionOffset != null)
                x.Resource._UpdatePropertyRegionByIndex(x.Index, x.RegionBase, x.RegionOffset, x.Value, x.Cursor, x.RecordedAt);
            else
                x.Resource._UpdatePropertyByIndex(x.Index, x.Value, x.Cursor, x.RecordedAt, x.WellKnown);
        }).Error(e =>
        {
            // do nothing
            //Console.WriteLine("Queue is empty");
            throw e;
        });

        // set local nonce
        //session.LocalHeaders[EpAuthPacketHeader.Nonce] = Global.GenerateBytes(32);

    }

    /// <summary>
    /// Maximum time allowed for authentication, encryption setup, and any required
    /// protected key rotation. A non-positive value disables the deadline.
    /// </summary>
    public TimeSpan AuthenticationTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Closes the connection for good: pending requests fail, <c>OnClose</c> is raised before this
    /// returns whether or not the peer answers the close, an open in progress fails, and
    /// <see cref="AutoReconnect"/> does not open it again. <see cref="Connect"/> and
    /// <see cref="Reconnect"/> still do.
    /// </summary>
    public override void Close()
    {
        if (Server != null)
        {
            CloseSocket();
            return;
        }

        AsyncReply<bool> pending;
        CancellationTokenSource retryCancellation;
        ISocket connecting;

        lock (_connectLifecycleLock)
        {
            _closedByApplication = true;
            _connectAttemptGeneration++;
            _connectAttemptIsRetrying = false;
            retryCancellation = _connectRetryCancellation;
            _connectRetryCancellation = null;
            connecting = _connectingSocket;
            _connectingSocket = null;
            pending = Interlocked.Exchange(ref _openReply, null);
            if (pending != null)
                Status = EpConnectionStatus.Closed;
        }

        CancelAndDispose(retryCancellation);
        if (connecting != null)
            DestroyStaleSocket(connecting);

        CloseTransport();
        // A connection closed while it waited to reconnect had no session left to end.
        _suspendedResources.Clear();

        TriggerOpenError(pending, new AsyncException(
            ErrorType.Management,
            0,
            "The connection was closed before it finished opening."));
    }

    /// <summary>
    /// Ends this session as a lost connection: with <see cref="AutoReconnect"/>, a client opens it
    /// again. A client does not wait for its peer to answer the close.
    /// </summary>
    void CloseTransport()
    {
        if (Server == null && _authDirection == AuthenticationDirection.Initiator)
            Abandon(graceful: true);
        else
            CloseSocket();
    }

    public override void Destroy()
    {
        CancellationTokenSource retryCancellation;
        ISocket connecting;
        lock (_connectLifecycleLock)
        {
            connecting = _connectingSocket;
            _connectingSocket = null;
            _isDestroyed = true;
            _connectAttemptGeneration++;
            _autoReconnect = false;
            _connectAttemptIsRetrying = false;
            retryCancellation = _connectRetryCancellation;
            _connectRetryCancellation = null;
            Status = EpConnectionStatus.Closed;
        }

        CancelAndDispose(retryCancellation);
        FailPendingOpen(new AsyncException(
            ErrorType.Management,
            0,
            "The connection was destroyed before it finished opening."));
        if (connecting != null)
            DestroyStaleSocket(connecting);
        StopKeepAlive();
        TerminateInvocations();
        LeaseTables.Close();
        UnsubscribeAll();
        EndAuthenticationAttempt();
        DisposeAuthenticationHandler();
        DisposeSessionEncryption();
        this.OnReady = null;
        this.OnError = null;
        base.Destroy();
    }


    private uint processPacket(byte[] msg, uint offset, uint ends, NetworkBuffer data, int chunkId)
    {
        if (_authenticated)
        {
            var rt = _packet.Parse(msg, offset, ends);

            if (rt <= 0)
            {
                var size = ends - offset;
                data.HoldFor(msg, offset, size, size + (uint)(-rt));
                return ends;
            }
            else
            {
                offset += (uint)rt;

                var metrics = _runtimeMetrics;
                if (metrics != null)
                {
                    Interlocked.Increment(ref metrics.ReceivedPackets);
                    if (_packet.Method == EpPacketMethod.Request)
                        Interlocked.Increment(ref metrics.ReceivedRequests);
                    else if (_packet.Method == EpPacketMethod.Reply)
                    {
                        Interlocked.Increment(ref metrics.ReceivedReplies);
                        if (_packet.Reply == EpPacketReply.PermissionError ||
                            _packet.Reply == EpPacketReply.ExecutionError ||
                            _packet.Reply == EpPacketReply.Warning)
                            Interlocked.Increment(ref metrics.ReceivedErrors);
                    }
                    else if (_packet.Method == EpPacketMethod.Notification)
                    {
                        Interlocked.Increment(ref metrics.ReceivedNotifications);
                        if (_packet.Notification == EpPacketNotification.PropertyModified ||
                            _packet.Notification == EpPacketNotification.PropertyRegionModified)
                            Interlocked.Increment(ref metrics.ReceivedPropertyModifications);
                        else if (_packet.Notification == EpPacketNotification.EventOccurred)
                            Interlocked.Increment(ref metrics.ReceivedEvents);
                    }
                }

                var failedMethod = _packet.Method;
                var failedCallback = _packet.CallbackId;
                var failedCode = failedMethod == EpPacketMethod.Request ? (byte)_packet.Request
                    : failedMethod == EpPacketMethod.Reply ? (byte)_packet.Reply
                    : failedMethod == EpPacketMethod.Notification ? (byte)_packet.Notification
                    : (byte)0;

                try
                {

                if (_packet.Tdu == null && _packet.Method == EpPacketMethod.Request)
                {
                    // Every request is answered (docs/protocol-compatibility.md).
                    if (_packet.Request == EpPacketRequest.Token)
                        EpRequestToken(_packet.CallbackId, null);
                    else if (Enum.IsDefined(typeof(EpPacketRequest), _packet.Request))
                        SendError(ErrorType.Management, _packet.CallbackId, (ushort)ExceptionCode.ParseError,
                            $"Request 0x{(byte)_packet.Request:X2} needs arguments.");
                    else
                        SendError(ErrorType.Management, _packet.CallbackId, (ushort)ExceptionCode.NotSupported,
                            $"Request 0x{(byte)_packet.Request:X2} is not supported.");
                    return offset;
                }

                if (_packet.Tdu == null &&
                    _packet.Method != EpPacketMethod.Reply &&
                    _packet.Method != EpPacketMethod.Extension)
                    return offset;

#if VERBOSE
                Console.WriteLine("Incoming: " +  _packet + " " + _packet.CallbackId);
#endif
                if (_packet.Method == EpPacketMethod.Notification)
                {

                    var dt = _packet.Tdu.Value;

                    switch (_packet.Notification)
                    {
                        // Invoke
                        case EpPacketNotification.PropertyModified:
                            EpNotificationPropertyModified(dt);
                            break;
                        case EpPacketNotification.PropertyRegionModified:
                            EpNotificationPropertyModified(dt, region: true);
                            break;
                        case EpPacketNotification.EventOccurred:
                            EpNotificationEventOccurred(dt);
                            break;
                        // Manage
                        case EpPacketNotification.ResourceDestroyed:
                            EpNotificationResourceDestroyed(dt);
                            break;
                        case EpPacketNotification.ResourceReassigned:
                            EpNotificationResourceReassigned(dt);
                            break;
                        case EpPacketNotification.ResourceMoved:
                            EpNotificationResourceMoved(dt);
                            break;
                        case EpPacketNotification.SystemFailure:
                            EpNotificationSystemFailure(dt);
                            break;
                        // Handled at the connection level, outside the queue that orders the
                        // notifications of resources (docs/tensor-arguments.md, "LeaseEnded").
                        case EpPacketNotification.LeaseEnded:
                            LeaseTables.ReceiveLeaseEnded(dt);
                            break;
                    }
                }
                else if (_packet.Method == EpPacketMethod.Request)
                {
                    if (IsRateControlBlocked)
                        return offset;

                    var dt = _packet.Tdu.Value;

                    if (_authDirection == AuthenticationDirection.Initiator
                        && !ServeRequests
                        && !ConcernsOwnCalls(_packet.Request))
                    {
                        SendError(ErrorType.Management, _packet.CallbackId,
                            (ushort)ExceptionCode.NotAllowed,
                            "This connection does not serve requests.");
                        return offset;
                    }

                    switch (_packet.Request)
                    {
                        // A lease read concerns the connection and no resource, so a client
                        // serves the leases of its calls; no manager sees it
                        // (docs/tensor-arguments.md, "Request: GetLeaseRegion").
                        case EpPacketRequest.GetLeaseRegion:
                            LeaseTables.ServeRead(_packet.CallbackId, dt);
                            break;
                        // Invoke
                        case EpPacketRequest.InvokeFunction:
                            EpRequestInvokeFunction(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.SetProperty:
                            EpRequestSetProperty(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.Subscribe:
                            EpRequestSubscribe(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.Unsubscribe:
                            EpRequestUnsubscribe(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.QueryResourceJournal:
                            EpRequestQueryResourceJournal(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.SetPropertyRegion:
                            EpRequestSetPropertyRegion(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.GetPropertyRegion:
                            EpRequestGetPropertyRegion(_packet.CallbackId, dt);
                            break;
                        // Inquire
                        case EpPacketRequest.TypeDefIdsByNames:
                            EpRequestTypeDefIdsByNames(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.TypeDefById:
                            EpRequestTypeDefById(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.TypeDefByResourceId:
                            EpRequestTypeDefByResourceId(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.Query:
                            EpRequestQueryResources(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.LinkTypeDefs:
                            EpRequestLinkTypeDefs(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.Token:
                            EpRequestToken(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.GetResourceIdByLink:
                            EpRequestGetResourceIdByLink(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.SyncTypeDefs:
                            EpRequestSyncTypeDefs(_packet.CallbackId, dt);
                            break;
                        // Manage
                        case EpPacketRequest.AttachResource:
                            EpRequestAttachResource(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.ReattachResource:
                            EpRequestReattachResource(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.DetachResource:
                            EpRequestDetachResource(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.CreateResource:
                            EpRequestCreateResource(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.DeleteResource:
                            EpRequestDeleteResource(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.MoveResource:
                            EpRequestMoveResource(_packet.CallbackId, dt);
                            break;
                        // Static
                        case EpPacketRequest.KeepAlive:
                            EpRequestKeepAlive(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.ProcedureCall:
                            EpRequestProcedureCall(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.StaticCall:
                            EpRequestStaticCall(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.PullStream:
                            EpRequestPullStream(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.TerminateExecution:
                            EpRequestTerminateExecution(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.HaltExecution:
                            EpRequestHaltExecution(_packet.CallbackId, dt);
                            break;
                        case EpPacketRequest.ResumeExecution:
                            EpRequestResumeExecution(_packet.CallbackId, dt);
                            break;
                        default:
                            // A request this library does not know is answered, so that a
                            // peer that sends a later addition is told and does not wait.
                            SendError(ErrorType.Management, _packet.CallbackId, (ushort)ExceptionCode.NotSupported,
                                $"Request 0x{(byte)_packet.Request:X2} is not supported.");
                            break;
                    }
                }
                else if (_packet.Method == EpPacketMethod.Reply)
                {
                    var dt = _packet.Tdu;

                    switch (_packet.Reply)
                    {
                        case EpPacketReply.Completed:
                            EpReplyCompleted(_packet.CallbackId, dt);
                            break;
                        case EpPacketReply.Leased:
                            EpReplyLeased(_packet.CallbackId, dt);
                            break;
                        case EpPacketReply.Stream:
                            EpReplyStream(_packet.CallbackId);
                            break;
                        case EpPacketReply.Propagated:
                            if (dt.HasValue)
                                EpReplyPropagated(_packet.CallbackId, dt.Value);
                            break;
                        case EpPacketReply.PermissionError:
                            EpReplyError(_packet.CallbackId, dt, ErrorType.Management);
                            break;
                        case EpPacketReply.ExecutionError:
                            EpReplyError(_packet.CallbackId, dt, ErrorType.Exception);
                            break;

                        case EpPacketReply.Progress:
                            if (dt.HasValue)
                                EpReplyProgress(_packet.CallbackId, dt.Value);
                            break;

                        case EpPacketReply.Chunk:
                            EpReplyChunk(_packet.CallbackId, dt);
                            break;

                        case EpPacketReply.Warning:
                            if (dt.HasValue)
                                EpReplyWarning(_packet.CallbackId, dt.Value);
                            break;

                        default:
                            // A reply this library does not know never leaves its request
                            // pending (docs/protocol-compatibility.md).
                            EpReplyUnknown(_packet.CallbackId, (byte)_packet.Reply);
                            break;
                    }
                }
                else if (_packet.Method == EpPacketMethod.Extension)
                {
                    EpExtensionAction(_packet.Extension, _packet.Tdu);
                }

                }
                catch (Exception ex) when (!(ex is ParserLimitException)
                    && !(ex is CryptographicException)
                    && !(ex is InvalidDataException))
                {
                    PacketFailed(failedMethod, failedCallback, failedCode, ex);
                }
            }
        }
        else
        {
            // check if the request through Websockets
            if (_initialPacket)
            {
                var available = ends - offset;
                var matchesGetPrefix = available > 0 && msg[offset] == 'G' &&
                                       (available < 2 || msg[offset + 1] == 'E') &&
                                       (available < 3 || msg[offset + 2] == 'T');

                if (matchesGetPrefix && available < 3)
                {
                    data.HoldFor(msg, offset, available, 3);
                    return ends;
                }

                _initialPacket = false;

                if (available >= 3 &&
                    msg[offset] == 'G' && msg[offset + 1] == 'E' && msg[offset + 2] == 'T')
                {
                    // Parse with http packet
                    var req = new HttpRequestPacket();
                    long pSize;
                    try
                    {
                        pSize = req.Parse(msg, offset, ends);
                    }
                    catch (Exception exception) when (
                        exception is InvalidDataException ||
                        exception is ParserLimitException ||
                        exception is ArgumentException)
                    {
                        Global.Log(exception);
                        pSize = 0;
                    }

                    if (pSize > 0)
                    {
                        // check for WS upgrade

                        if (HttpConnection.IsWebsocketRequest(req))
                        {

                            Socket?.Unhold();

                            if (_server != null && !_server.IsOriginAllowed(req.Headers["Origin"]))
                            {
                                var refusal = new HttpResponsePacket
                                {
                                    Number = HttpResponseCode.Forbidden,
                                    Text = "This origin may not connect."
                                };
                                refusal.Compose(HttpComposeOption.AllCalculateLength);
                                Send(refusal.Data);
                                CloseTransport();
                                return ends;
                            }

                            var res = new HttpResponsePacket();
                            HttpConnection.Upgrade(
                                req,
                                res,
                                new[] { FrameworkWebSocket.SubProtocol },
                                out var selectedSubProtocol);

                            if (selectedSubProtocol != FrameworkWebSocket.SubProtocol)
                            {
                                res = new HttpResponsePacket
                                {
                                    Number = HttpResponseCode.BadRequest,
                                    Text = "The EP WebSocket subprotocol is required."
                                };
                                res.Compose(HttpComposeOption.AllCalculateLength);
                                Send(res.Data);
                                CloseTransport();
                                return ends;
                            }

                            res.Compose(HttpComposeOption.AllCalculateLength);
                            Send(res.Data);
                            // replace my socket with websockets
                            var tcpSocket = this.Unassign();
                            var wsSocket = new WSocket(tcpSocket);
                            this.Assign(wsSocket);
                        }
                        else
                        {

                            var res = new HttpResponsePacket();
                            res.Number = HttpResponseCode.BadRequest;
                            res.Compose(HttpComposeOption.AllCalculateLength);
                            Send(res.Data);
                            CloseTransport();
                            return ends;
                        }
                    }
                    else if (pSize < 0)
                    {
                        _initialPacket = true;
                        var requiredLength = (ulong)available + (ulong)(-pSize);
                        if (requiredLength > uint.MaxValue)
                            throw new ParserLimitException("HTTP upgrade request is too large.");

                        data.HoldFor(msg, offset, available, (uint)requiredLength);
                        return ends;
                    }
                    else
                    {
                        var res = new HttpResponsePacket
                        {
                            Number = HttpResponseCode.BadRequest
                        };
                        res.Compose(HttpComposeOption.AllCalculateLength);
                        Send(res.Data);
                    }

                    // switching completed
                    return (uint)msg.Length;
                }
            }

            var rt = _authPacket.Parse(msg, offset, ends);

            if (rt <= 0)
            {
                data.HoldFor(msg, ends + (uint)(-rt));
                return ends;
            }
            else
            {
                offset += (uint)rt;

#if VERBOSE
                Console.WriteLine($"AuthPacket: RT: {rt} {authPacket.ToString()}");
#endif

                if (_authPacket.Command == EpAuthPacketCommand.Initialize && _authDirection == AuthenticationDirection.Initiator)
                    throw new Exception("Bad authentication packet received. Connection is initiator but received an initialization packet.");

                if (_authPacket.Command == EpAuthPacketCommand.Acknowledge && _authDirection == AuthenticationDirection.Responder)
                    throw new Exception("Bad authentication packet received. Connection is responder but received an acknowledge packet.");

                if (_authPacket.Command == EpAuthPacketCommand.Initialize)
                {
                    // A handshake has one Initialize. A second one would start the exchange again
                    // with what the first left behind: another try at the credentials under the
                    // same deadline, and other headers under a handler already chosen.
                    if (_initializeReceived)
                        throw new Exception("Bad authentication packet received. The handshake was already initialized.");
                    _initializeReceived = true;

                    var remoteHeaders = new SessionHeaders();
                    object remoteAuthData = null;

                    if (_authPacket.Tdu != null)
                    {
                        remoteHeaders = Codec.ParseIndexedType<SessionHeaders>(
                            _authPacket.Tdu.Value,
                            _serverWarehouse);
                        remoteAuthData = remoteHeaders.AuthenticationData;
                        remoteHeaders.AuthenticationData = null;
                    }

                    _session.RemoteHeaders = remoteHeaders;
                    if (!AcceptRemoteProtocolVersion())
                        return offset;
                    // Responder-side connections do not pass through the
                    // outbound EpConnectionContext path that initializes
                    // _remoteDomain. Keep the peer schema namespace from the
                    // authentication headers so typed records sent from the
                    // initiator can register and resolve their TypeDefs.
                    _remoteDomain = string.IsNullOrWhiteSpace(remoteHeaders.Domain)
                        ? $"anonymous:{RemoteEndPoint?.Address}"
                        : remoteHeaders.Domain;
                    _session.AuthenticationMode = _authPacket.AuthMode;
                    PopulateLocalLimitHeaders();
                    var localHeaders = _session.LocalHeaders.Copy();

                    if (!NegotiateEncryptionAsResponder(localHeaders))
                        return offset;

                    if (_authPacket.AuthMode == AuthenticationMode.None)
                    {
                        if (!(Server?.AllowUnauthorizedAccess ?? false))
                        {
                            SendAuthMessage(EpAuthPacketMethod.ErrorTerminate, "Unauthorized access not allowed.");
                            _invalidCredentials = true;
                            //CloseTransport();
                            return offset;
                        }

                        SendAuthHeaders(EpAuthPacketMethod.SessionEstablished, localHeaders);

                        _session.Authenticated = true;
                        _session.LocalIdentity = null;
                        _session.RemoteIdentity = null;
                        AuthenticatonCompleted();

                        return offset;
                    }

                    var authenticationProtocol = _session.RemoteHeaders.AuthenticationProtocol;
                    var allowedAuthenticationProviders =
                        Server?.AllowedAuthenticationProviders ?? Array.Empty<string>();
                    var provider = !string.IsNullOrWhiteSpace(authenticationProtocol)
                                   && allowedAuthenticationProviders.Contains(
                                       authenticationProtocol,
                                       StringComparer.Ordinal)
                        ? _serverWarehouse?.TryGetAuthenticationProvider(authenticationProtocol)
                        : null;

                    if (provider == null)
                    {
                        SendAuthHeaders(EpAuthPacketMethod.NotSupported, localHeaders);
                        _invalidCredentials = true;
                        CloseTransport();
                        return offset;
                    }

                    var handler = provider.CreateAuthenticationHandler(new AuthenticationContext()
                    {
                        Direction = AuthenticationDirection.Responder,
                        Mode = _authPacket.AuthMode,
                        Domain = _session.RemoteHeaders.Domain,
                        Materials = new AuthenticationMaterial[] { new AuthenticationMaterial() { Type = AuthenticationMaterialType.Data, Value = remoteAuthData } }
                    });

                    if (handler == null)
                    {
                        SendAuthHeaders(EpAuthPacketMethod.NotSupported, localHeaders);
                        _invalidCredentials = true;
                        CloseTransport();
                        return offset;
                    }

                    // set auth handler for the session
                    _session.AuthenticationHandler = handler;

                    if (RequiresAuthenticationKeyRotation()
                        && _session.EncryptionMode == EncryptionMode.None)
                    {
                        RejectEncryption("Authentication key rotation requires encrypted transport protection.");
                        return offset;
                    }

                    var authResult = handler.Process(remoteAuthData);


                    // send acknowledgements

                    localHeaders.AuthenticationData = authResult.AuthenticationData;

                    if (authResult.Ruling == AuthenticationRuling.Failed)
                    {
                        SendAuthHeaders(EpAuthPacketMethod.Denied, localHeaders);
                        _invalidCredentials = true;
                        Task.Delay(100).ContinueWith(x => CloseTransport());

                    }
                    else if (authResult.Ruling == AuthenticationRuling.InProgress)
                    {
                        SendAuthHeaders(EpAuthPacketMethod.ProceedToHandshake, localHeaders);
                    }
                    else if (authResult.Ruling == AuthenticationRuling.Succeeded)
                    {
                        MarkAuthenticationHandshakeSucceeded();
                        _session.LocalIdentity = authResult.LocalIdentity;
                        _session.RemoteIdentity = authResult.RemoteIdentity;
                        AdoptSessionKey(authResult);

                        try
                        {
                            PrepareSessionEncryption();
                        }
                        catch (Exception ex)
                        {
                            RejectEncryption(ex.Message);
                            return offset;
                        }

                        Action establishSession = () =>
                        {
                            // The initiator needs the selected provider and responder nonce
                            // before it can construct its cipher, so this acknowledgement is
                            // intentionally the final plaintext packet in a one-step handshake.
                            if (_session.EncryptionMode != EncryptionMode.None)
                            {
                                SendPlaintextAndEnableEncryption(
                                    () => SendAuthHeaders(EpAuthPacketMethod.SessionEstablished, localHeaders),
                                    () => SendAuth(EpAuthPacketMethod.Established));
                            }
                            else
                                SendAuthHeaders(EpAuthPacketMethod.SessionEstablished, localHeaders);
                        };

                        if (RequiresAuthenticationKeyRotation())
                            establishSession();
                        else
                            AuthenticatonCompleted(establishSession);
                    }
                }
                else if (_authPacket.Command == EpAuthPacketCommand.Acknowledge)
                {
                    // Anonymous (None-mode) success: the responder establishes the session directly
                    // via SessionEstablished, without a handshake exchange. Complete the connection so
                    // the pending open request resolves. (Previously this was only handled inside the
                    // ProceedToHandshake branch, so a direct SessionEstablished left the initiator hung.)
                    if (_session.AuthenticationMode == AuthenticationMode.None
                        && _authPacket.Method == EpAuthPacketMethod.SessionEstablished)
                    {
                        var remoteHeaders = new SessionHeaders();
                        if (_authPacket.Tdu != null)
                        {
                            remoteHeaders = Codec.ParseIndexedType<SessionHeaders>(
                                _authPacket.Tdu.Value,
                                ParsingWarehouse);
                            remoteHeaders.AuthenticationData = null;
                        }
                        _session.RemoteHeaders = remoteHeaders;
                        if (!AcceptRemoteProtocolVersion())
                            return offset;

                        _session.Authenticated = true;
                        _session.LocalIdentity = null;
                        _session.RemoteIdentity = null;
                        SetSessionKey(null);
                        AuthenticatonCompleted();
                        return offset;
                    }

                    if (_session.AuthenticationMode != AuthenticationMode.None
                        && _authPacket.Method == EpAuthPacketMethod.SessionEstablished)
                    {
                        var remoteHeaders = new SessionHeaders();
                        object remoteAuthData = null;

                        if (_authPacket.Tdu != null)
                        {
                            remoteHeaders = Codec.ParseIndexedType<SessionHeaders>(
                                _authPacket.Tdu.Value,
                                Instance.Warehouse);
                            remoteAuthData = remoteHeaders.AuthenticationData;
                            remoteHeaders.AuthenticationData = null;
                        }

                        _session.RemoteHeaders = remoteHeaders;
                        if (!AcceptRemoteProtocolVersion())
                            return offset;
                        if (!AcceptEncryptionAsInitiator())
                            return offset;

                        if (_session.Key == null)
                        {
                            var authResult = _session.AuthenticationHandler.Process(remoteAuthData);
                            if (authResult.Ruling != AuthenticationRuling.Succeeded)
                            {
                                _invalidCredentials = true;
                                FailPendingOpen(new AsyncException(
                                    ErrorType.Management,
                                    0,
                                    "Authentication did not produce a session key."));
                                Task.Delay(100).ContinueWith(_ => CloseTransport());
                                return offset;
                            }

                            AdoptSessionKey(authResult);
                            _session.LocalIdentity = authResult.LocalIdentity;
                            _session.RemoteIdentity = authResult.RemoteIdentity;
                        }

                        MarkAuthenticationHandshakeSucceeded();

                        try
                        {
                            PrepareSessionEncryption();
                            if (_session.EncryptionMode != EncryptionMode.None)
                                EnableInboundEncryption();
                        }
                        catch (Exception ex)
                        {
                            RejectEncryption(ex.Message);
                            return offset;
                        }

                        if (_session.EncryptionMode == EncryptionMode.None)
                            AuthenticatonCompleted();

                        return offset;
                    }

                    if (_authPacket.Method == EpAuthPacketMethod.ProceedToHandshake
                        || _authPacket.Method == EpAuthPacketMethod.ProceedToFinalHandshake)
                    {
                        var remoteHeaders = new SessionHeaders();
                        object remoteAuthData = null;

                        if (_authPacket.Tdu != null)
                        {
                            remoteHeaders = Codec.ParseIndexedType<SessionHeaders>(
                                _authPacket.Tdu.Value,
                                Instance.Warehouse);
                            remoteAuthData = remoteHeaders.AuthenticationData;
                            remoteHeaders.AuthenticationData = null;
                        }

                        _session.RemoteHeaders = remoteHeaders;
                        if (!AcceptRemoteProtocolVersion())
                            return offset;

                        if (!AcceptEncryptionAsInitiator())
                            return offset;

                        if (_session.AuthenticationMode == AuthenticationMode.None)
                        {
                            if (_authPacket.Method == EpAuthPacketMethod.SessionEstablished)
                            {
                                _session.Authenticated = true;
                                _session.LocalIdentity = null;
                                _session.RemoteIdentity = null;
                                SetSessionKey(null);
                                AuthenticatonCompleted();
                            }
                            else
                            {
                                _invalidCredentials = true;
                                Task.Delay(100).ContinueWith(x => CloseTransport());
                            }

                            return offset;
                        }

                        var authResult = _session.AuthenticationHandler.Process(remoteAuthData);

                        if (authResult.Ruling == AuthenticationRuling.Failed)
                        {
                            SendAuth(EpAuthPacketMethod.ErrorTerminate);
                            _invalidCredentials = true;
                            Task.Delay(100).ContinueWith(x => CloseTransport());
                            return offset;
                        }
                        else if (authResult.Ruling == AuthenticationRuling.InProgress)
                        {
                            if (_authPacket.Method == EpAuthPacketMethod.ProceedToHandshake)
                            {
                                SendAuthData(EpAuthPacketMethod.Handshake,
                                              authResult.AuthenticationData);
                            }
                            else
                            {
                                throw new Exception("Bad protocol sequence.");
                            }
                        }
                        else if (authResult.Ruling == AuthenticationRuling.Succeeded)
                        {
                            MarkAuthenticationHandshakeSucceeded();
                            AdoptSessionKey(authResult);
                            _session.LocalIdentity = authResult.LocalIdentity;
                            _session.RemoteIdentity = authResult.RemoteIdentity;

                            try
                            {
                                PrepareSessionEncryption();

                                // The final handshake is the initiator's last plaintext
                                // packet. Arm inbound protection first so a fast responder
                                // cannot race its encrypted Established response ahead of
                                // this state transition. Outbound protection remains
                                // plaintext until Established is received.
                                if (_session.EncryptionMode != EncryptionMode.None)
                                    EnableInboundEncryption();
                            }
                            catch (Exception ex)
                            {
                                RejectEncryption(ex.Message);
                                return offset;
                            }

                            // send final handshake with data
                            SendAuthData(EpAuthPacketMethod.FinalHandshake,
                                        authResult.AuthenticationData);

                            //if (_authPacket.Method == EpAuthPacketMethod.SessionEstablished)
                            //{
                            //    AuthenticatonCompleted(authResult.LocalIdentity, authResult.RemoteIdentity);
                            //}
                            //else if (_authPacket.Method == EpAuthPacketMethod.ProceedToEstablishSession
                            //        || _authPacket.Method == EpAuthPacketMethod.FinalHandshake)
                            //{
                            //    // Send establish request

                            //    SendAuthData(EpAuthPacketMethod.FinalHandshake,
                            //                    authResult.AuthenticationData);
                            //}

                        }
                    }
                    else if (_authPacket.Method == EpAuthPacketMethod.Denied)
                    {
                        var errorMessage = "Authentication error.";
                        if (_authPacket.Tdu != null)
                        {
                            var parsed = Codec.ParseSync(_authPacket.Tdu.Value, ParsingWarehouse);
                            if (parsed is string parsedErrorMsg)
                                errorMessage = parsedErrorMsg;
                        }

                        _invalidCredentials = true;
                        OnError?.Invoke(this, _authPacket.ErrorCode, errorMessage);
                        FailPendingOpen(new AsyncException(
                            ErrorType.Management,
                            _authPacket.ErrorCode,
                            errorMessage));

                    }
                }
                else if (_authPacket.Command == EpAuthPacketCommand.Action)
                {

                    object authData = null;

                    if (_authPacket.Tdu != null)
                    {
                        var parsed = Codec.ParseSync(_authPacket.Tdu.Value, ParsingWarehouse);
                        authData = parsed;
                    }

                    if (_authPacket.Method == EpAuthPacketMethod.Handshake
                        || _authPacket.Method == EpAuthPacketMethod.FinalHandshake)
                    {
                        var authResult = _session.AuthenticationHandler.Process(authData);

                        if (authResult.Ruling == AuthenticationRuling.Failed)
                        {
                            SendAuth(EpAuthPacketMethod.ErrorTerminate);
                            _invalidCredentials = true;
                            Task.Delay(100).ContinueWith(x => CloseTransport());
                        }
                        else if (authResult.Ruling == AuthenticationRuling.InProgress)
                        {
                            SendAuthData(EpAuthPacketMethod.Handshake, authResult.AuthenticationData);
                        }
                        else if (authResult.Ruling == AuthenticationRuling.Succeeded)
                        {
                            MarkAuthenticationHandshakeSucceeded();
                            AdoptSessionKey(authResult);
                            _session.LocalIdentity = authResult.LocalIdentity;
                            _session.RemoteIdentity = authResult.RemoteIdentity;

                            if (_authDirection == AuthenticationDirection.Responder
                                && _authPacket.Method == EpAuthPacketMethod.FinalHandshake)
                            {
                                try
                                {
                                    PrepareSessionEncryption();
                                }
                                catch (Exception ex)
                                {
                                    RejectEncryption(ex.Message);
                                    return offset;
                                }

                                Action establishSession = () =>
                                {
                                    if (_session.EncryptionMode != EncryptionMode.None)
                                    {
                                        EnableEncryption(() =>
                                        {
                                            if (authResult.AuthenticationData != null)
                                                SendAuthData(EpAuthPacketMethod.FinalHandshake,
                                                             authResult.AuthenticationData);

                                            // The completion packet is protected and confirms that
                                            // both peers derived the same transcript-bound key.
                                            SendAuth(EpAuthPacketMethod.Established);
                                        });
                                    }
                                    else
                                    {
                                        if (authResult.AuthenticationData != null)
                                            SendAuthData(EpAuthPacketMethod.FinalHandshake,
                                                         authResult.AuthenticationData);
                                        SendAuth(EpAuthPacketMethod.Established);
                                    }
                                };

                                if (RequiresAuthenticationKeyRotation())
                                    establishSession();
                                else
                                {
                                    // Registration and receive readiness must complete before the
                                    // initiator is allowed to send its first application request.
                                    AuthenticatonCompleted(establishSession);
                                }
                            }
                            else if (_authDirection == AuthenticationDirection.Initiator)
                            {
                                try
                                {
                                    PrepareSessionEncryption();

                                    // An arbitrary-round handler may reach success on an
                                    // Action packet rather than an Acknowledge packet. This
                                    // final action is still the last plaintext initiator
                                    // packet, so inbound decryption must be armed before it
                                    // is sent to avoid racing the protected response.
                                    if (_session.EncryptionMode != EncryptionMode.None)
                                        EnableInboundEncryption();
                                }
                                catch (Exception ex)
                                {
                                    RejectEncryption(ex.Message);
                                    return offset;
                                }

                                // Send the terminal action even when it carries no data;
                                // it is the responder's signal to finalize authentication.
                                SendAuthData(EpAuthPacketMethod.FinalHandshake,
                                             authResult.AuthenticationData);
                            }
                            else if (authResult.AuthenticationData != null)
                            {
                                SendAuthData(EpAuthPacketMethod.FinalHandshake,
                                             authResult.AuthenticationData);
                            }

                        }
                    }
                    else if (_authPacket.Method == EpAuthPacketMethod.KeyRotation)
                    {
                        ProcessAuthenticationKeyRotation(authData);
                    }
                }
                else if (_authPacket.Command == EpAuthPacketCommand.Event)
                {
                    if (_authPacket.Method == EpAuthPacketMethod.ErrorTerminate
                        || _authPacket.Method == EpAuthPacketMethod.ErrorMustEncrypt
                        || _authPacket.Method == EpAuthPacketMethod.ErrorRetry)
                    {
                        var errorMessage = "Authentication error.";
                        if (_authPacket.Tdu != null)
                        {
                            var parsed = Codec.ParseSync(_authPacket.Tdu.Value, ParsingWarehouse);
                            if (parsed is string parsedErrorMsg)
                                errorMessage = parsedErrorMsg;
                        }

                        _invalidCredentials = true;
                        OnError?.Invoke(this, _authPacket.ErrorCode, errorMessage);
                        FailPendingOpen(new AsyncException(
                            ErrorType.Management,
                            _authPacket.ErrorCode,
                            errorMessage));

                        Task.Delay(100).ContinueWith(x => CloseTransport());
                    }
                    else if (_authPacket.Method == EpAuthPacketMethod.Established)
                    {
                        if (_authenticationHandshakeSucceeded)
                        {
                            if (_session.EncryptionMode != EncryptionMode.None)
                                EnableEncryption();

                            if (RequiresAuthenticationKeyRotation())
                                BeginAuthenticationKeyRotation();
                            else
                                AuthenticatonCompleted();
                        }
                        else
                        {
                            _invalidCredentials = true;
                            OnError?.Invoke(this, _authPacket.ErrorCode, "Authentication error.");
                            FailPendingOpen(new AsyncException(ErrorType.Management, _authPacket.ErrorCode, "Authentication error."));
                            Task.Delay(100).ContinueWith(x => CloseTransport());
                        }
                    }
                    else if (_authPacket.Method == EpAuthPacketMethod.KeyRotationEstablished)
                    {
                        if (_authDirection != AuthenticationDirection.Initiator
                            || !RequiresAuthenticationKeyRotation()
                            || _session.EncryptionMode == EncryptionMode.None
                            || !_session.EncryptionActive
                            || !_authenticationKeyRotationStarted
                            || !_authenticationKeyRotationSucceeded)
                        {
                            FailAuthenticationKeyRotation(
                                "Unexpected authentication key-rotation completion event.");
                        }
                        else
                        {
                            AuthenticatonCompleted();
                        }
                    }
                    else if (_authPacket.Method == EpAuthPacketMethod.IndicationEstablished)
                    {
                        // @TODO: handle multi-factor authentication indication
                    }
                }
            }

        }

        return offset;

    }



    /// <summary>
    /// The handshake succeeded. The authentication provider's
    /// <see cref="IAuthenticationProvider.Login(Session)"/> is asked first; the session is
    /// published (and <paramref name="beforeReady"/> sends the completion frame) only when it
    /// answers <c>true</c>. A <c>false</c> answer, an error or no reply refuses the session: a
    /// responder answers <see cref="EpAuthPacketMethod.ErrorTerminate"/>, as for wrong
    /// credentials, and both sides fail the pending open and close.
    /// </summary>
    void AuthenticatonCompleted(Action beforeReady = null)
    {
        var generation = Volatile.Read(ref _authenticationAttemptGeneration);

        // What revoking a session token closes (docs/session-token.md, decision 7).
        _session.CloseConnection = CloseTransport;
        var provider = _session.AuthenticationHandler?.Provider;

        if (provider == null)
        {
            PublishAuthentication(generation, beforeReady);
            return;
        }

        AsyncReply<bool> login;

        try
        {
            login = provider.Login(_session);
        }
        catch (Exception ex)
        {
            RefuseLogin(generation, provider, ex);
            return;
        }

        if (login == null)
        {
            RefuseLogin(generation, provider, null);
            return;
        }

        login.Then(accepted =>
        {
            if (accepted)
                PublishAuthentication(generation, beforeReady);
            else
                RefuseLogin(generation, provider, null);
        }).Error(ex => RefuseLogin(generation, provider, ex));
    }

    void RefuseLogin(long generation, IAuthenticationProvider provider, Exception error)
    {
        // An attempt that already expired or closed has nothing left to refuse.
        if (generation != Volatile.Read(ref _authenticationAttemptGeneration) || !IsConnected)
            return;

        // The provider's reason stays in local diagnostics; the peer is told what it is told
        // for wrong credentials, so a refusal is no oracle about the account.
        const string peerMessage = "Authentication error.";
        Global.Log("EpConnection:Login", LogType.Warning,
            $"`{provider.DefaultName}` refused the session of `{_session.RemoteIdentity}`."
            + (error != null ? " " + error : ""));

        _invalidCredentials = true;
        _session.Authenticated = false;

        if (_authDirection == AuthenticationDirection.Responder)
        {
            try
            {
                SendAuthMessage(EpAuthPacketMethod.ErrorTerminate, peerMessage);
            }
            catch (Exception ex)
            {
                Global.Log("EpConnection:Login", LogType.Warning, ex.Message);
            }
        }

        FailPendingOpen(new AsyncException(ErrorType.Management,
            (ushort)ExceptionCode.AccessDenied, "The session was refused by the authentication provider."));
        Task.Delay(100).ContinueWith(_ => CloseTransport());
    }

    void PublishAuthentication(long generation, Action beforeReady)
    {
        if (this.Instance == null)
        {
            Server.Instance.Warehouse.Put(
                Server.Instance.Link + "/" + this.GetHashCode().ToString().Replace("/", "_"), this)
                .Then(x =>
                {
                    if (!TryPublishAuthenticationReady(
                            generation,
                            beforeReady,
                            out var publicationError))
                    {
                        // Warehouse.Put assigns Instance before its asynchronous work
                        // completes. Remove a connection whose attempt expired or was
                        // disconnected so the late completion cannot retain it.
                        if (generation != Volatile.Read(ref _authenticationAttemptGeneration)
                            || !IsConnected)
                            Instance?.Warehouse?.Remove(this);

                        if (publicationError != null)
                        {
                            Instance?.Warehouse?.Remove(this);
                            Global.Log("EpConnection:AuthenticationReady", LogType.Warning,
                                publicationError.ToString());
                            FailPendingOpen(publicationError);
                            CloseTransport();
                        }

                        return;
                    }

                    CancelAuthenticationDeadline();
                    Status = EpConnectionStatus.Connected;
                    CompletePendingOpen();
                    LoginDate = DateTime.Now;
                    OnReady?.Invoke(this);

                }).Error(x =>
                {
                    if (generation == Volatile.Read(ref _authenticationAttemptGeneration))
                    {
                        FailPendingOpen(x);
                        CloseTransport();
                    }
                });
        }
        else
        {
            if (!TryPublishAuthenticationReady(
                    generation,
                    beforeReady,
                    out var publicationError))
            {
                if (publicationError != null)
                {
                    Global.Log("EpConnection:AuthenticationReady", LogType.Warning,
                        publicationError.ToString());
                    FailPendingOpen(publicationError);
                    CloseTransport();
                }

                return;
            }

            CancelAuthenticationDeadline();

            lock (_authenticationLifecycleLock)
            {
                // The session ended meanwhile, and its end was handled.
                if (generation != Volatile.Read(ref _authenticationAttemptGeneration))
                    return;

                Status = EpConnectionStatus.Connected;
                StartKeepAlive();
            }

            LoginDate = DateTime.Now;

            OnReady?.Invoke(this);

            // Validate the cached type definitions of this domain before anything depends on their
            // ids (docs/typedef-sync.md); a failed sync drops the cache and carries on.
            SyncTypeDefCache().Then(_ =>
            {
                var proxyTypes = Instance.Warehouse.GetProxyTypesByDomain(_remoteDomain);

                if (proxyTypes != null)
                {
                    var typeDefNames = new List<string>();


                    foreach (var kk in proxyTypes)
                    {
                        foreach (var kv in kk.Value)
                        {
                            typeDefNames.Add(kv.Key);
                        }
                    }

                    if (typeDefNames.Count > 0)
                    {
                        GetTypeDefIds(typeDefNames.ToArray()).Then(ids =>
                        {
                            var bag = new AsyncBag<object>();
                            foreach (var id in ids)
                                bag.Add(FetchTypeDef(id, null));

                            bag.Seal();

                            bag.Then((o) =>
                            {
                                CompletePendingOpen();
                            });
                        }).Error(ex =>
                        {
                            FailPendingOpen(ex);
                            // do nothing, proxies won't work but connection is established
                        });
                    }
                    else
                    {
                        CompletePendingOpen();
                    }
                }
                else
                {
                    CompletePendingOpen();
                }
            });

        }
    }
    //private void ProcessClientAuth(byte[] data)
    //{
    //    if (authPacket.Command == EpAuthPacketCommand.Acknowledge)
    //    {
    //        // if there is a mismatch in authentication
    //        if (session.LocalMethod != authPacket.RemoteMethod
    //            || session.RemoteMethod != authPacket.LocalMethod)
    //        {
    //            openReply?.TriggerError(new Exception("Peer refused authentication method."));
    //            openReply = null;
    //        }

    //        // Parse remote headers

    //        var dataType = authPacket.DataType.Value;

    //        var (_, parsed) = Codec.ParseSync(dataType, Instance.Warehouse);

    //        var rt = (Map<byte, object>)parsed;

    //        session.RemoteHeaders = rt.Select(x => new KeyValuePair<EpAuthPacketHeader, object>((EpAuthPacketHeader)x.Key, x.Value));

    //        if (session.LocalMethod == AuthenticationMethod.None)
    //        {
    //            // send establish
    //            SendParams()
    //                        .AddUInt8((byte)EpAuthPacketAction.EstablishNewSession)
    //                        .Done();
    //        }
    //        else if (session.LocalMethod == AuthenticationMethod.Credentials
    //                || session.LocalMethod == AuthenticationMethod.Token)
    //        {
    //            var remoteNonce = (byte[])session.RemoteHeaders[EpAuthPacketHeader.Nonce];
    //            var localNonce = (byte[])session.LocalHeaders[EpAuthPacketHeader.Nonce];

    //            // send our hash
    //            var hashFunc = SHA256.Create();
    //            // local nonce + password or token + remote nonce
    //            var challenge = hashFunc.ComputeHash(new BinaryList()
    //                                                .AddUInt8Array(localNonce)
    //                                                .AddUInt8Array(localPasswordOrToken)
    //                                                .AddUInt8Array(remoteNonce)
    //                                                .ToArray());

    //            SendParams()
    //                .AddUInt8((byte)EpAuthPacketAction.AuthenticateHash)
    //                .AddUInt8((byte)EpAuthPacketHashAlgorithm.SHA256)
    //                .AddUInt16((ushort)challenge.Length)
    //                .AddUInt8Array(challenge)
    //                .Done();
    //        }

    //    }
    //    else if (authPacket.Command == EpAuthPacketCommand.Action)
    //    {
    //        if (authPacket.Action == EpAuthPacketAction.AuthenticateHash)
    //        {
    //            var remoteNonce = (byte[])session.RemoteHeaders[EpAuthPacketHeader.Nonce];
    //            var localNonce = (byte[])session.LocalHeaders[EpAuthPacketHeader.Nonce];

    //            // check if the server knows my password
    //            var hashFunc = SHA256.Create();

    //            var challenge = hashFunc.ComputeHash(new BinaryList()
    //                                                    .AddUInt8Array(remoteNonce)
    //                                                    .AddUInt8Array(localPasswordOrToken)
    //                                                    .AddUInt8Array(localNonce)
    //                                                    .ToArray());


    //            if (challenge.SequenceEqual(authPacket.Challenge))
    //            {
    //                // send establish request
    //                SendParams()
    //                            .AddUInt8((byte)EpAuthPacketAction.EstablishNewSession)
    //                            .Done();
    //            }
    //            else
    //            {
    //                SendParams()
    //                            .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                            .AddUInt8((byte)ExceptionCode.ChallengeFailed)
    //                            .AddUInt16(16)
    //                            .AddString("Challenge Failed")
    //                            .Done();

    //            }
    //        }
    //    }
    //    else if (authPacket.Command == EpAuthPacketCommand.Event)
    //    {
    //        if (authPacket.Event == EpAuthPacketEvent.ErrorTerminate
    //            || authPacket.Event == EpAuthPacketEvent.ErrorMustEncrypt
    //            || authPacket.Event == EpAuthPacketEvent.ErrorRetry)
    //        {
    //            invalidCredentials = true;
    //            openReply?.TriggerError(new AsyncException(ErrorType.Management, authPacket.ErrorCode, authPacket.Message));
    //            openReply = null;
    //            OnError?.Invoke(this, authPacket.ErrorCode, authPacket.Message);
    //            CloseTransport();
    //        }
    //        else if (authPacket.Event == EpAuthPacketEvent.IndicationEstablished)
    //        {
    //            session.Id = authPacket.SessionId;
    //            session.AuthorizedAccount = authPacket.AccountId.GetString(0, (uint)authPacket.AccountId.Length);

    //            ready = true;
    //            Status = EpConnectionStatus.Connected;


    //            // put it in the warehouse

    //            if (this.Instance == null)
    //            {
    //                Server.Instance.Warehouse.Put(Server + "/" + session.AuthorizedAccount.Replace("/", "_"), this)
    //                    .Then(x =>
    //                {
    //                    openReply?.Trigger(true);
    //                    OnReady?.Invoke(this);
    //                    openReply = null;


    //                }).Error(x =>
    //                {
    //                    openReply?.TriggerError(x);
    //                    openReply = null;
    //                });
    //            }
    //            else
    //            {
    //                openReply?.Trigger(true);
    //                openReply = null;

    //                OnReady?.Invoke(this);
    //            }

    //            // start perodic keep alive timer
    //            keepAliveTimer.Start();

    //        }
    //        else if (authPacket.Event == EpAuthPacketEvent.IAuthPlain)
    //        {
    //            var dataType = authPacket.DataType.Value;
    //            var (_, parsed) = Codec.ParseSync(dataType, Instance.Warehouse);
    //            var rt = (Map<byte, object>)parsed;

    //            var headers = rt.Select(x => new KeyValuePair<EpAuthPacketIAuthHeader, object>((EpAuthPacketIAuthHeader)x.Key, x.Value));
    //            var iAuthRequest = new AuthorizationRequest(headers);

    //            if (Authenticator == null)
    //            {
    //                SendParams()
    //                 .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                 .AddUInt8((byte)ExceptionCode.NotSupported)
    //                 .AddUInt16(13)
    //                 .AddString("Not supported")
    //                 .Done();
    //            }
    //            else
    //            {
    //                Authenticator(iAuthRequest).Then(response =>
    //                {
    //                    SendParams()
    //                        .AddUInt8((byte)EpAuthPacketAction.IAuthPlain)
    //                        .AddUInt32((uint)headers[EpAuthPacketIAuthHeader.Reference])
    //                        .AddUInt8Array(Codec.Compose(response, this.Instance.Warehouse, this))
    //                        .Done();
    //                })
    //                .Timeout(iAuthRequest.Timeout * 1000,
    //                    () =>
    //                    {
    //                        SendParams()
    //                            .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                            .AddUInt8((byte)ExceptionCode.Timeout)
    //                            .AddUInt16(7)
    //                            .AddString("Timeout")
    //                            .Done();
    //                    });
    //            }
    //        }
    //        else if (authPacket.Event == EpAuthPacketEvent.IAuthHashed)
    //        {
    //            var dataType = authPacket.DataType.Value;
    //            var (_, parsed) = Codec.ParseSync(dataType, Instance.Warehouse);
    //            var rt = (Map<byte, object>)parsed;


    //            var headers = rt.Select(x => new KeyValuePair<EpAuthPacketIAuthHeader, object>((EpAuthPacketIAuthHeader)x.Key, x.Value));
    //            var iAuthRequest = new AuthorizationRequest(headers);

    //            if (Authenticator == null)
    //            {
    //                SendParams()
    //                 .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                 .AddUInt8((byte)ExceptionCode.NotSupported)
    //                 .AddUInt16(13)
    //                 .AddString("Not supported")
    //                 .Done();
    //            }
    //            else
    //            {

    //                Authenticator(iAuthRequest).Then(response =>
    //                {
    //                    var sha = SHA256.Create();
    //                    var hash = sha.ComputeHash(new BinaryList()
    //                        .AddUInt8Array((byte[])session.LocalHeaders[EpAuthPacketHeader.Nonce])
    //                        .AddUInt8Array(Codec.Compose(response, this.Instance.Warehouse, this))
    //                        .AddUInt8Array((byte[])session.RemoteHeaders[EpAuthPacketHeader.Nonce])
    //                        .ToArray());

    //                    SendParams()
    //                        .AddUInt8((byte)EpAuthPacketAction.IAuthHashed)
    //                        .AddUInt32((uint)headers[EpAuthPacketIAuthHeader.Reference])
    //                        .AddUInt8((byte)EpAuthPacketHashAlgorithm.SHA256)
    //                        .AddUInt16((ushort)hash.Length)
    //                        .AddUInt8Array(hash)
    //                        .Done();
    //                })
    //                .Timeout(iAuthRequest.Timeout * 1000,
    //                    () =>
    //                    {
    //                        SendParams()
    //                            .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                            .AddUInt8((byte)ExceptionCode.Timeout)
    //                            .AddUInt16(7)
    //                            .AddString("Timeout")
    //                            .Done();
    //                    });
    //            }
    //        }
    //        else if (authPacket.Event == EpAuthPacketEvent.IAuthEncrypted)
    //        {
    //            throw new NotImplementedException("IAuthEncrypted not implemented.");
    //        }
    //    }
    //}

    //private void ProcessHostAuth(byte[] data)
    //{
    //    if (authPacket.Command == EpAuthPacketCommand.Initialize)
    //    {
    //        // Parse headers

    //        var dataType = authPacket.DataType.Value;

    //        var (_, parsed) = Codec.ParseSync(dataType, Server.Instance.Warehouse);

    //        var rt = (Map<byte, object>)parsed;

    //        session.RemoteHeaders = rt.Select(x => new KeyValuePair<EpAuthPacketHeader, object>((EpAuthPacketHeader)x.Key, x.Value));

    //        session.RemoteMethod = authPacket.LocalMethod;


    //        if (authPacket.Initialization == EpAuthPacketInitialize.CredentialsNoAuth)
    //        {
    //            try
    //            {

    //                var username = (string)session.RemoteHeaders[EpAuthPacketHeader.Username];
    //                var domain = (string)session.RemoteHeaders[EpAuthPacketHeader.Domain];
    //                //var remoteNonce = (byte[])session.RemoteHeaders[EpAuthPacketHeader.Nonce];

    //                if (Server.Membership == null)
    //                {
    //                    var errMsg = DC.ToBytes("Membership not set.");

    //                    SendParams()
    //                        .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                        .AddUInt8((byte)ExceptionCode.GeneralFailure)
    //                        .AddUInt16((ushort)errMsg.Length)
    //                        .AddUInt8Array(errMsg)
    //                        .Done();
    //                }
    //                else Server.Membership.UserExists(username, domain).Then(x =>
    //                {
    //                    if (x != null)
    //                    {
    //                        session.AuthorizedAccount = x;

    //                        var localHeaders = session.LocalHeaders.Select(x => new KeyValuePair<byte, object>((byte)x.Key, x.Value));

    //                        SendParams()
    //                                    .AddUInt8((byte)EpAuthPacketAcknowledge.NoAuthCredentials)
    //                                    .AddUInt8Array(Codec.Compose(localHeaders, Server.Instance.Warehouse, this))
    //                                    .Done();
    //                    }
    //                    else
    //                    {
    //                        // Send user not found error
    //                        SendParams()
    //                                    .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                                    .AddUInt8((byte)ExceptionCode.UserOrTokenNotFound)
    //                                    .AddUInt16(14)
    //                                    .AddString("User not found")
    //                                    .Done();
    //                    }
    //                });
    //            }
    //            catch (Exception ex)
    //            {
    //                // Send the server side error
    //                var errMsg = DC.ToBytes(ex.Message);

    //                SendParams()
    //                    .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                    .AddUInt8((byte)ExceptionCode.GeneralFailure)
    //                    .AddUInt16((ushort)errMsg.Length)
    //                    .AddUInt8Array(errMsg)
    //                    .Done();
    //            }
    //        }
    //        else if (authPacket.Initialization == EpAuthPacketInitialize.TokenNoAuth)
    //        {
    //            try
    //            {
    //                if (Server.Membership == null)
    //                {
    //                    SendParams()
    //                                        .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                                        .AddUInt8((byte)ExceptionCode.UserOrTokenNotFound)
    //                                        .AddUInt16(15)
    //                                        .AddString("Token not found")
    //                                        .Done();
    //                }
    //                // Check if user and token exists
    //                else
    //                {
    //                    var tokenIndex = (ulong)session.RemoteHeaders[EpAuthPacketHeader.TokenIndex];
    //                    var domain = (string)session.RemoteHeaders[EpAuthPacketHeader.Domain];
    //                    //var nonce = (byte[])session.RemoteHeaders[EpAuthPacketHeader.Nonce];

    //                    Server.Membership.TokenExists(tokenIndex, domain).Then(x =>
    //                    {
    //                        if (x != null)
    //                        {
    //                            session.AuthorizedAccount = x;

    //                            var localHeaders = session.LocalHeaders.Select(x => new KeyValuePair<byte, object>((byte)x.Key, x.Value));

    //                            SendParams()
    //                                        .AddUInt8((byte)EpAuthPacketAcknowledge.NoAuthToken)
    //                                        .AddUInt8Array(Codec.Compose(localHeaders, this.Instance.Warehouse, this))
    //                                        .Done();

    //                        }
    //                        else
    //                        {
    //                            // Send token not found error.
    //                            SendParams()
    //                                        .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                                        .AddUInt8((byte)ExceptionCode.UserOrTokenNotFound)
    //                                        .AddUInt16(15)
    //                                        .AddString("Token not found")
    //                                        .Done();
    //                        }
    //                    });
    //                }
    //            }
    //            catch (Exception ex)
    //            {
    //                // Sender server side error.

    //                var errMsg = DC.ToBytes(ex.Message);

    //                SendParams()
    //                    .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                    .AddUInt8((byte)ExceptionCode.GeneralFailure)
    //                    .AddUInt16((ushort)errMsg.Length)
    //                    .AddUInt8Array(errMsg)
    //                    .Done();
    //            }
    //        }
    //        else if (authPacket.Initialization == EpAuthPacketInitialize.NoAuthNoAuth)
    //        {
    //            try
    //            {
    //                // Check if guests are allowed
    //                if (Server.Membership?.GuestsAllowed ?? true)
    //                {
    //                    var localHeaders = session.LocalHeaders.Select(x => new KeyValuePair<byte, object>((byte)x.Key, x.Value));

    //                    session.AuthorizedAccount = "g-" + Global.GenerateCode();

    //                    readyToEstablish = true;

    //                    SendParams()
    //                                .AddUInt8((byte)EpAuthPacketAcknowledge.NoAuthNoAuth)
    //                                .AddUInt8Array(Codec.Compose(localHeaders,Server.Instance.Warehouse, this))
    //                                .Done();
    //                }
    //                else
    //                {
    //                    // Send access denied error because the server does not allow guests.
    //                    SendParams()
    //                                .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                                .AddUInt8((byte)ExceptionCode.AccessDenied)
    //                                .AddUInt16(18)
    //                                .AddString("Guests not allowed")
    //                                .Done();
    //                }
    //            }
    //            catch (Exception ex)
    //            {
    //                // Send the server side error.
    //                var errMsg = DC.ToBytes(ex.Message);

    //                SendParams()
    //                    .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                    .AddUInt8((byte)ExceptionCode.GeneralFailure)
    //                    .AddUInt16((ushort)errMsg.Length)
    //                    .AddUInt8Array(errMsg)
    //                    .Done();
    //            }
    //        }

    //    }
    //    else if (authPacket.Command == EpAuthPacketCommand.Action)
    //    {
    //        if (authPacket.Action == EpAuthPacketAction.AuthenticateHash)
    //        {
    //            var remoteHash = authPacket.Challenge;
    //            AsyncReply<byte[]> reply = null;

    //            try
    //            {
    //                if (session.RemoteMethod == AuthenticationMethod.Credentials)
    //                {
    //                    reply = Server.Membership.GetPassword((string)session.RemoteHeaders[EpAuthPacketHeader.Username],
    //                                                  (string)session.RemoteHeaders[EpAuthPacketHeader.Domain]);
    //                }
    //                else if (session.RemoteMethod == AuthenticationMethod.Token)
    //                {
    //                    reply = Server.Membership.GetToken((ulong)session.RemoteHeaders[EpAuthPacketHeader.TokenIndex],
    //                                                  (string)session.RemoteHeaders[EpAuthPacketHeader.Domain]);
    //                }
    //                else
    //                {
    //                    throw new NotImplementedException("Authentication method unsupported.");
    //                }

    //                reply.Then((pw) =>
    //                {
    //                    if (pw != null)
    //                    {
    //                        var localNonce = (byte[])session.LocalHeaders[EpAuthPacketHeader.Nonce];
    //                        var remoteNonce = (byte[])session.RemoteHeaders[EpAuthPacketHeader.Nonce];

    //                        var hashFunc = SHA256.Create();
    //                        var hash = hashFunc.ComputeHash((new BinaryList())
    //                                                            .AddUInt8Array(remoteNonce)
    //                                                            .AddUInt8Array(pw)
    //                                                            .AddUInt8Array(localNonce)
    //                                                            .ToArray());

    //                        if (hash.SequenceEqual(remoteHash))
    //                        {
    //                            // send our hash
    //                            var localHash = hashFunc.ComputeHash((new BinaryList())
    //                                                .AddUInt8Array(localNonce)
    //                                                .AddUInt8Array(pw)
    //                                                .AddUInt8Array(remoteNonce)
    //                                                .ToArray());

    //                            SendParams()
    //                                .AddUInt8((byte)EpAuthPacketAction.AuthenticateHash)
    //                                .AddUInt8((byte)EpAuthPacketHashAlgorithm.SHA256)
    //                                .AddUInt16((ushort)localHash.Length)
    //                                .AddUInt8Array(localHash)
    //                                .Done();

    //                            readyToEstablish = true;
    //                        }
    //                        else
    //                        {
    //                            //Global.Log("auth", LogType.Warning, "U:" + RemoteUsername + " IP:" + Socket.RemoteEndPoint.Address.ToString() + " S:DENIED");
    //                            SendParams()
    //                                .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                                .AddUInt8((byte)ExceptionCode.AccessDenied)
    //                                .AddUInt16(13)
    //                                .AddString("Access Denied")
    //                                .Done();
    //                        }
    //                    }
    //                });
    //            }
    //            catch (Exception ex)
    //            {
    //                var errMsg = DC.ToBytes(ex.Message);

    //                SendParams()
    //                    .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                    .AddUInt8((byte)ExceptionCode.GeneralFailure)
    //                    .AddUInt16((ushort)errMsg.Length)
    //                    .AddUInt8Array(errMsg)
    //                    .Done();
    //            }
    //        }
    //        else if (authPacket.Action == EpAuthPacketAction.IAuthPlain)
    //        {
    //            var reference = authPacket.Reference;
    //            var dataType = authPacket.DataType.Value;

    //            var (_, value) = Codec.ParseSync(dataType, Instance.Warehouse);

    //            Server.Membership.AuthorizePlain(session, reference, value)
    //                .Then(x => ProcessAuthorization(x));


    //        }
    //        else if (authPacket.Action == EpAuthPacketAction.IAuthHashed)
    //        {
    //            var reference = authPacket.Reference;
    //            var value = authPacket.Challenge;
    //            var algorithm = authPacket.HashAlgorithm;

    //            Server.Membership.AuthorizeHashed(session, reference, algorithm, value)
    //                .Then(x => ProcessAuthorization(x));

    //        }
    //        else if (authPacket.Action == EpAuthPacketAction.IAuthEncrypted)
    //        {
    //            var reference = authPacket.Reference;
    //            var value = authPacket.Challenge;
    //            var algorithm = authPacket.PublicKeyAlgorithm;

    //            Server.Membership.AuthorizeEncrypted(session, reference, algorithm, value)
    //                .Then(x => ProcessAuthorization(x));
    //        }
    //        else if (authPacket.Action == EpAuthPacketAction.EstablishNewSession)
    //        {
    //            if (readyToEstablish)
    //            {

    //                if (Server.Membership == null)
    //                {
    //                    ProcessAuthorization(null);
    //                }
    //                else
    //                {
    //                    Server.Membership?.Authorize(session).Then(x =>
    //                    {
    //                        ProcessAuthorization(x);
    //                    });
    //                }

    //                //Global.Log("auth", LogType.Warning, "U:" + RemoteUsername + " IP:" + Socket.RemoteEndPoint.Address.ToString() + " S:AUTH");

    //            }
    //            else
    //            {
    //                SendParams()
    //                    .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //                    .AddUInt8((byte)ExceptionCode.GeneralFailure)
    //                    .AddUInt16(9)
    //                    .AddString("Not ready")
    //                    .Done();
    //            }
    //        }
    //    }
    //}

    //internal void ProcessAuthorization(AuthorizationResults results)
    //{
    //    if (results == null || results.Response == Security.Membership.AuthorizationResultsResponse.Success)
    //    {
    //        var r = new Random();
    //        session.Id = new byte[32];
    //        r.NextBytes(session.Id);
    //        var accountId = session.AuthorizedAccount.ToBytes();

    //        SendParams()
    //            .AddUInt8((byte)EpAuthPacketEvent.IndicationEstablished)
    //            .AddUInt8((byte)session.Id.Length)
    //            .AddUInt8Array(session.Id)
    //            .AddUInt8((byte)accountId.Length)
    //            .AddUInt8Array(accountId)
    //            .Done();

    //        if (this.Instance == null)
    //        {
    //            Server.Instance.Warehouse.Put(
    //                Server.Instance.Link + "/" + this.GetHashCode().ToString().Replace("/", "_"), this)
    //                .Then(x =>
    //            {
    //                ready = true;
    //                Status = EpConnectionStatus.Connected;
    //                openReply?.Trigger(true);
    //                openReply = null;
    //                OnReady?.Invoke(this);

    //                Server?.Membership?.Login(session);
    //                LoginDate = DateTime.Now;

    //            }).Error(x =>
    //            {
    //                openReply?.TriggerError(x);
    //                openReply = null;

    //            });
    //        }
    //        else
    //        {
    //            ready = true;
    //            Status = EpConnectionStatus.Connected;

    //            openReply?.Trigger(true);
    //            openReply = null;

    //            OnReady?.Invoke(this);
    //            Server?.Membership?.Login(session);
    //        }
    //    }
    //    else if (results.Response == Security.Membership.AuthorizationResultsResponse.Failed)
    //    {
    //        SendParams()
    //            .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //            .AddUInt8((byte)ExceptionCode.ChallengeFailed)
    //            .AddUInt16(21)
    //            .AddString("Authentication failed")
    //            .Done();
    //    }
    //    else if (results.Response == Security.Membership.AuthorizationResultsResponse.Expired)
    //    {
    //        SendParams()
    //            .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //            .AddUInt8((byte)ExceptionCode.Timeout)
    //            .AddUInt16(22)
    //            .AddString("Authentication expired")
    //            .Done();
    //    }
    //    else if (results.Response == Security.Membership.AuthorizationResultsResponse.ServiceUnavailable)
    //    {
    //        SendParams()
    //            .AddUInt8((byte)EpAuthPacketEvent.ErrorTerminate)
    //            .AddUInt8((byte)ExceptionCode.GeneralFailure)
    //            .AddUInt16(19)
    //            .AddString("Service unavailable")
    //            .Done();
    //    }
    //    else if (results.Response == Security.Membership.AuthorizationResultsResponse.IAuthPlain)
    //    {
    //        var args = new Map<EpAuthPacketIAuthHeader, object>()
    //        {
    //            [EpAuthPacketIAuthHeader.Reference] = results.Reference,
    //            [EpAuthPacketIAuthHeader.Destination] = results.Destination,
    //            [EpAuthPacketIAuthHeader.Trials] = results.Trials,
    //            [EpAuthPacketIAuthHeader.Clue] = results.Clue,
    //            [EpAuthPacketIAuthHeader.RequiredFormat] = results.RequiredFormat,
    //        }.Select(m => new KeyValuePair<byte, object>((byte)m.Key, m.Value));

    //        SendParams()
    //            .AddUInt8((byte)EpAuthPacketEvent.IAuthPlain)
    //            .AddUInt8Array(Codec.Compose(args, this.Instance.Warehouse, this))
    //            .Done();

    //    }
    //    else if (results.Response == Security.Membership.AuthorizationResultsResponse.IAuthHashed)
    //    {
    //        var args = new Map<EpAuthPacketIAuthHeader, object>()
    //        {
    //            [EpAuthPacketIAuthHeader.Reference] = results.Reference,
    //            [EpAuthPacketIAuthHeader.Destination] = results.Destination,
    //            [EpAuthPacketIAuthHeader.Expire] = results.Expire,
    //            //[EpAuthPacketIAuthHeader.Issue] = results.Issue,
    //            [EpAuthPacketIAuthHeader.Clue] = results.Clue,
    //            [EpAuthPacketIAuthHeader.RequiredFormat] = results.RequiredFormat,
    //        }.Select(m => new KeyValuePair<byte, object>((byte)m.Key, m.Value));

    //        SendParams()
    //            .AddUInt8((byte)EpAuthPacketEvent.IAuthHashed)
    //            .AddUInt8Array(Codec.Compose(args, Server.Instance.Warehouse, this))
    //            .Done();

    //    }
    //    else if (results.Response == Security.Membership.AuthorizationResultsResponse.IAuthEncrypted)
    //    {
    //        var args = new Map<EpAuthPacketIAuthHeader, object>()
    //        {
    //            [EpAuthPacketIAuthHeader.Destination] = results.Destination,
    //            [EpAuthPacketIAuthHeader.Expire] = results.Expire,
    //            [EpAuthPacketIAuthHeader.Clue] = results.Clue,
    //            [EpAuthPacketIAuthHeader.RequiredFormat] = results.RequiredFormat,
    //        }.Select(m => new KeyValuePair<byte, object>((byte)m.Key, m.Value));

    //        SendParams()
    //            .AddUInt8((byte)EpAuthPacketEvent.IAuthEncrypted)
    //            .AddUInt8Array(Codec.Compose(args, this.Instance.Warehouse, this))
    //            .Done();
    //    }
    //}

    /// <summary>
    /// When the bytes being handled were read off the connection: the deadline of a call counts
    /// from then, behind a function that holds the thread too (docs/call-deadline.md, "Node").
    /// </summary>
    double _receivedAt;

    protected override void DataReceived(NetworkBuffer data)
    {
        var msg = data.Read();
        if (msg == null)
            return;

        var metrics = _runtimeMetrics;
        if (metrics != null)
            Interlocked.Add(ref metrics.ReceivedBytes, msg.LongLength);

        _receivedAt = CallDeadline.Now;
        this.Socket.Hold();

        try
        {
            if (_decryptInbound)
                ProcessEncryptedRecords(msg, data);
            else
                ProcessPlainPackets(msg, data);
        }
        catch (ParserLimitException ex)
        {
            _invalidCredentials = true;
            Global.Log("EpConnection:ParserLimit", LogType.Warning, ex.Message);
            FailPendingOpen(new AsyncException(
                ErrorType.Management,
                0,
                "Session establishment exceeded a configured parser limit."));
            CloseTransport();
        }
        catch (CryptographicException ex)
        {
            _invalidCredentials = true;
            Global.Log("EpConnection:Encryption", LogType.Warning, ex.Message);
            FailPendingOpen(new AsyncException(
                ErrorType.Management,
                0,
                "Encrypted session validation failed."));
            CloseTransport();
        }
        catch (InvalidDataException ex)
        {
            _invalidCredentials = true;
            Global.Log("EpConnection:Encryption", LogType.Warning, ex.Message);
            FailPendingOpen(new AsyncException(
                ErrorType.Management,
                0,
                "Encrypted session framing is invalid."));
            CloseTransport();
        }
        catch (Exception ex)
        {
            Global.Log(ex);
            if (_decryptInbound)
            {
                _invalidCredentials = true;
                FailPendingOpen(new AsyncException(
                    ErrorType.Management,
                    0,
                    "Encrypted session processing failed."));
                CloseTransport();
            }
        }
        finally
        {
            this.Socket?.Unhold();
        }
    }

    void ProcessPlainPackets(byte[] msg, NetworkBuffer holdingBuffer)
    {
        uint offset = 0;
        var ends = (uint)msg.Length;
        var chunkId = (new Random()).Next(1000, 1000000);

        while (offset < ends)
        {
            var encryptionWasEnabled = _decryptInbound;
            offset = processPacket(msg, offset, ends, holdingBuffer, chunkId);

            // A handshake packet may switch the remainder of the same socket read to
            // encrypted records. Preserve that boundary even when TCP coalesces writes.
            if (!encryptionWasEnabled && _decryptInbound && offset < ends)
            {
                var remaining = new byte[ends - offset];
                Buffer.BlockCopy(msg, (int)offset, remaining, 0, remaining.Length);
                ProcessEncryptedRecords(remaining, holdingBuffer);
                return;
            }
        }
    }

    void ProcessEncryptedRecords(byte[] data, NetworkBuffer holdingBuffer)
    {
        uint offset = 0;
        var ends = (uint)data.Length;

        while (offset < ends)
        {
            var remaining = ends - offset;
            if (remaining < EncryptedRecordHeaderSize)
            {
                holdingBuffer.HoldFor(data, offset, remaining, EncryptedRecordHeaderSize);
                return;
            }

            var protectedLength = BinaryPrimitives.ReadUInt32BigEndian(
                data.AsSpan((int)offset, EncryptedRecordHeaderSize));
            var maximumRecordSize = ParsingWarehouse.Configuration.Encryption.MaximumRecordSize;

            if (maximumRecordSize > 0 && protectedLength > maximumRecordSize)
                throw new ParserLimitException(
                    $"Encrypted record of {protectedLength} bytes exceeds the {maximumRecordSize}-byte limit.");
            if (protectedLength > int.MaxValue)
                throw new ParserLimitException("Encrypted record exceeds the runtime allocation limit.");
            if (protectedLength > uint.MaxValue - EncryptedRecordHeaderSize)
                throw new InvalidDataException("Encrypted record length is invalid.");

            var totalLength = protectedLength + EncryptedRecordHeaderSize;
            if (remaining < totalLength)
            {
                holdingBuffer.HoldFor(data, offset, remaining, totalLength);
                return;
            }

            var protectedPayload = new byte[(int)protectedLength];
            Buffer.BlockCopy(data,
                             (int)offset + EncryptedRecordHeaderSize,
                             protectedPayload,
                             0,
                             protectedPayload.Length);

            var cipher = _session?.SymetricCipher
                ?? throw new InvalidDataException("Encrypted data arrived before cipher initialization.");
            var plaintext = cipher.Decrypt(protectedPayload);
            _decryptedReceiveBuffer.Write(plaintext);

            while (_decryptedReceiveBuffer.Available > 0 && !_decryptedReceiveBuffer.Protected)
            {
                var plainPacket = _decryptedReceiveBuffer.Read();
                if (plainPacket != null)
                    ProcessPlainPackets(plainPacket, _decryptedReceiveBuffer);
            }

            offset += totalLength;
        }
    }

    /// <summary>
    /// Resource interface
    /// </summary>
    /// <param name="trigger">Resource trigger.</param>
    /// <returns></returns>
    public AsyncReply<bool> Handle(ResourceOperation trigger, IResourceContext context = null)
    {
        if (trigger == ResourceOperation.Configure)
        {
            if (context is EpServerConnectionContext serverContext)
            {
                _server = serverContext.Server;
                _serverWarehouse = serverContext.Warehouse;
                _authPacket = new EpAuthPacket(_serverWarehouse);
                _packet = new EpPacket(_serverWarehouse);
            }
        }
        else if (trigger == ResourceOperation.Initialize)
        {
            if (_authPacket == null)
                _authPacket = new EpAuthPacket(Instance.Warehouse);
            if (_packet == null)
                _packet = new EpPacket(Instance.Warehouse);
        }
        else if (trigger == ResourceOperation.Open)
        {
            // @TODO: Need a better way to check for initiator or responder
            if (this.Server != null)
                return new AsyncReply<bool>(true);


            if (!Uri.TryCreate($"ep://{Instance.Name}", UriKind.Absolute, out var endpoint)
                || string.IsNullOrWhiteSpace(endpoint.Host))
                throw new FormatException("The EP endpoint is invalid.");

            var address = endpoint.Host;
            var port = ResolveEndpointPort(endpoint);

            // assign domain from hostname if not provided
            if (context is EpConnectionContext epContext)
            {
                var provider = epContext.AuthenticationProvider
                    ?? Instance.Warehouse.TryGetAuthenticationProvider(epContext.AuthenticationProtocol);

                _remoteDomain = epContext.Domain ?? address;

                _authenticationProvider = provider;
                _authenticationContext = provider == null
                    ? null
                    : new AuthenticationContext()
                    {
                        Direction = AuthenticationDirection.Initiator,
                        Domain = _remoteDomain,
                        HostName = address,
                        InitiatorIdentity = epContext.Identity,
                        ResponderIdentity = epContext.ResponderIdentity,
                        Mode = epContext.AuthenticationMode,
                    };

                _session.AuthenticationMode = epContext.AuthenticationMode;
                _session.EncryptionMode = epContext.EncryptionMode;
                _offeredEncryptionProviders = epContext.EncryptionProviders ?? Array.Empty<string>();
                _session.LocalIdentity = epContext.Identity;
                ReconnectInterval = epContext.ReconnectInterval;
                KeepAliveInterval = epContext.KeepAliveInterval;
                KeepAliveTime = epContext.KeepAliveTime;
                AuthenticationTimeout = epContext.AuthenticationTimeout;
                ApplyLeaseSettings(epContext);
                ExceptionLevel = epContext.ExceptionLevel;
                ServeRequests = epContext.ServeRequests;
                WebSocketUri = epContext.WebSocketUri;
                AutoReconnect = epContext.AutoReconnect;
                _hostname = address;
                _port = port;

                return Connect();

            }
            else if (_remoteDomain == null)
                _remoteDomain = address;

            return Connect(null, address, port, _remoteDomain);
        }

        return new AsyncReply<bool>(true);
    }

    internal static ushort ResolveEndpointPort(Uri endpoint)
    {
        if (endpoint == null)
            throw new ArgumentNullException(nameof(endpoint));

        if (endpoint.Port < 0)
            return EpProtocol.DefaultPort;

        if (endpoint.Port == 0 || endpoint.Port > ushort.MaxValue)
            throw new FormatException("The EP endpoint port must be from 1 through 65535.");

        return checked((ushort)endpoint.Port);
    }




    public AsyncReply<bool> Connect(ISocket socket = null, string hostname = null, ushort port = 0, string domain = null)
    {
        AsyncReply<bool> openReply;
        long attemptGeneration;
        bool canCreateReplacement;

        lock (_connectLifecycleLock)
        {
            if (_isDestroyed)
                throw new AsyncException(ErrorType.Exception, 0, "Connection was destroyed");
            if (IsConnected || Status == EpConnectionStatus.Connected)
                throw new AsyncException(ErrorType.Exception, 0, "Connection is already established");

            openReply = new AsyncReply<bool>();
            if (Interlocked.CompareExchange(ref _openReply, openReply, null) != null)
                throw new AsyncException(ErrorType.Exception, 0, "Connection in progress");

            attemptGeneration = ++_connectAttemptGeneration;
            _connectAttemptIsRetrying = false;
            _closedByApplication = false;

            try
            {
                Status = EpConnectionStatus.Connecting;

                // set auth direction to initiator
                _authDirection = AuthenticationDirection.Initiator;

                if (hostname != null)
                {
                    DisposeSessionEncryption();
                    _session = new Session();
                    _authDirection = AuthenticationDirection.Initiator;
                    _invalidCredentials = false;

                    _session.LocalHeaders.Domain = domain;
                    _hostname = hostname;
                }

                if (port > 0)
                    this._port = port;

                if (_session == null)
                    throw new AsyncException(ErrorType.Exception, 0, "Session not initialized");

                if (_authenticationProvider != null && _authenticationContext != null)
                {
                    DisposeAuthenticationHandler();
                    _session.AuthenticationHandler =
                        _authenticationProvider.CreateAuthenticationHandler(_authenticationContext);
                }

                BeginPlaintextHandshake();

                canCreateReplacement = socket == null;
                socket ??= CreateClientSocket();
            }
            catch
            {
                Interlocked.CompareExchange(ref _openReply, null, openReply);
                _connectAttemptIsRetrying = false;
                Status = EpConnectionStatus.Closed;
                throw;
            }
        }

        connectSocket(socket, canCreateReplacement, openReply, attemptGeneration);

        return openReply;
    }

    ISocket CreateClientSocket()
    {
        if (ClientSocketFactory != null)
            return ClientSocketFactory();
        if (WebSocketUri != null)
            return new FrameworkWebSocket(WebSocketUri);
        if (RuntimeInformation.OSDescription == "Browser")
        {
            return new FrameworkWebSocket(
                new UriBuilder("ws", _hostname, _port).Uri);
        }

        return new TcpSocket();
    }

    void connectSocket(
        ISocket socket,
        bool canCreateReplacement,
        AsyncReply<bool> expectedOpenReply,
        long attemptGeneration)
    {
        if (!IsCurrentConnectAttempt(expectedOpenReply, attemptGeneration))
        {
            DestroyStaleSocket(socket);
            return;
        }

        lock (_connectLifecycleLock)
            if (IsCurrentConnectAttemptLocked(expectedOpenReply, attemptGeneration))
                _connectingSocket = socket;

        // The transport opens, fails or runs out of time once.
        var settled = 0;
        var timeout = AuthenticationTimeout;
        var deadline = timeout > TimeSpan.Zero ? new CancellationTokenSource() : null;

        bool Settle()
        {
            if (Interlocked.Exchange(ref settled, 1) != 0)
                return false;

            lock (_connectLifecycleLock)
                if (ReferenceEquals(_connectingSocket, socket))
                    _connectingSocket = null;

            CancelAndDispose(deadline);
            return true;
        }

        void Failed(Exception exception, bool replaceable)
        {
            if (Settle())
                HandleSocketConnectFailure(
                    socket,
                    replaceable,
                    expectedOpenReply,
                    attemptGeneration,
                    exception);
        }

        if (deadline != null)
        {
            // A peer can accept a connection and never answer the WebSocket upgrade, which has
            // no limit of its own.
            _ = Task.Delay(timeout, deadline.Token).ContinueWith(
                _ => Failed(
                    new AsyncException(
                        ErrorType.Management,
                        (ushort)ExceptionCode.Timeout,
                        "The transport did not open before the configured deadline."),
                    canCreateReplacement),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
        }

        AsyncReply<bool> connectReply;
        try
        {
            connectReply = socket.Connect(this._hostname, this._port);
        }
        catch (Exception exception)
        {
            Failed(exception, canCreateReplacement);
            return;
        }

        connectReply.Then(connected =>
        {
            if (!connected)
            {
                Failed(
                    new AsyncException(
                        ErrorType.Management,
                        0,
                        "The socket did not establish a connection."),
                    canCreateReplacement);
                return;
            }

            if (!Settle())
            {
                DestroyStaleSocket(socket);
                return;
            }

            try
            {
                var staleAttempt = false;
                lock (_connectLifecycleLock)
                {
                    staleAttempt = !IsCurrentConnectAttemptLocked(
                        expectedOpenReply,
                        attemptGeneration);
                    if (!staleAttempt)
                    {
                        _connectAttemptIsRetrying = false;
                        Assign(socket);
                        // Some transports begin their receive loop as part of Connect
                        // and report false here to mean "already started". Preserve that
                        // valid contract; assignment/handshake failures still throw.
                        socket.Begin();
                    }
                }

                if (staleAttempt)
                    DestroyStaleSocket(socket);
            }
            catch (Exception exception)
            {
                // A connected transport that cannot be assigned or initialize the EP
                // handshake has a deterministic configuration/protocol failure. A new
                // socket cannot correct it. One that closed meanwhile (a node that accepts
                // and drops while it starts) is a lost connection, and a new one can.
                HandleSocketConnectFailure(
                    socket,
                    canCreateReplacement && socket.State != SocketState.Established,
                    expectedOpenReply,
                    attemptGeneration,
                    exception);
            }
        }).Error(exception => Failed(exception, canCreateReplacement));
    }

    void HandleSocketConnectFailure(
        ISocket socket,
        bool canCreateReplacement,
        AsyncReply<bool> expectedOpenReply,
        long attemptGeneration,
        Exception exception)
    {
        if (!IsCurrentConnectAttempt(expectedOpenReply, attemptGeneration))
        {
            DestroyStaleSocket(socket);
            return;
        }

        if (ReferenceEquals(Socket, socket))
            Unassign();

        DestroyStaleSocket(socket);

        CancellationTokenSource retryCancellation = null;
        CancellationTokenSource previousRetryCancellation = null;
        if (canCreateReplacement)
        {
            lock (_connectLifecycleLock)
            {
                if (_autoReconnect
                    && IsCurrentConnectAttemptLocked(expectedOpenReply, attemptGeneration))
                {
                    _connectAttemptIsRetrying = true;
                    retryCancellation = new CancellationTokenSource();
                    previousRetryCancellation = _connectRetryCancellation;
                    _connectRetryCancellation = retryCancellation;
                }
            }
        }

        CancelAndDispose(previousRetryCancellation);

        if (retryCancellation != null)
        {
            Global.Log(
                "EpConnection",
                LogType.Debug,
                $"Reconnecting with a fresh socket after: {exception.Message}");
            _ = RetryConnectSocketAsync(
                retryCancellation,
                expectedOpenReply,
                attemptGeneration);
            return;
        }

        FailConnectAttempt(expectedOpenReply, attemptGeneration, exception);
    }

    async Task RetryConnectSocketAsync(
        CancellationTokenSource retryCancellation,
        AsyncReply<bool> expectedOpenReply,
        long attemptGeneration)
    {
        try
        {
            await Task.Delay(
                TimeSpan.FromSeconds(ReconnectInterval),
                retryCancellation.Token);
        }
        catch (OperationCanceledException) when (retryCancellation.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            lock (_connectLifecycleLock)
            {
                if (ReferenceEquals(_connectRetryCancellation, retryCancellation))
                    _connectRetryCancellation = null;
            }

            retryCancellation.Dispose();
        }

        lock (_connectLifecycleLock)
        {
            if (!_autoReconnect
                || !IsCurrentConnectAttemptLocked(expectedOpenReply, attemptGeneration))
                return;
        }

        try
        {
            connectSocket(
                CreateClientSocket(),
                canCreateReplacement: true,
                expectedOpenReply,
                attemptGeneration);
        }
        catch (Exception retryException)
        {
            FailConnectAttempt(
                expectedOpenReply,
                attemptGeneration,
                retryException);
        }
    }

    bool IsCurrentConnectAttempt(
        AsyncReply<bool> expectedOpenReply,
        long attemptGeneration)
    {
        lock (_connectLifecycleLock)
            return IsCurrentConnectAttemptLocked(expectedOpenReply, attemptGeneration);
    }

    bool IsCurrentConnectAttemptLocked(
        AsyncReply<bool> expectedOpenReply,
        long attemptGeneration)
        => !_isDestroyed
           && _connectAttemptGeneration == attemptGeneration
           && ReferenceEquals(Volatile.Read(ref _openReply), expectedOpenReply);

    void FailConnectAttempt(
        AsyncReply<bool> expectedOpenReply,
        long attemptGeneration,
        Exception exception)
    {
        var ownsAttempt = false;
        CancellationTokenSource retryCancellation = null;
        lock (_connectLifecycleLock)
        {
            if (IsCurrentConnectAttemptLocked(expectedOpenReply, attemptGeneration))
            {
                ownsAttempt = ReferenceEquals(
                    Interlocked.CompareExchange(
                        ref _openReply,
                        null,
                        expectedOpenReply),
                    expectedOpenReply);

                if (ownsAttempt)
                {
                    Status = EpConnectionStatus.Closed;
                    _connectAttemptIsRetrying = false;
                    retryCancellation = _connectRetryCancellation;
                    _connectRetryCancellation = null;
                }
            }
        }

        if (!ownsAttempt)
            return;

        CancelAndDispose(retryCancellation);
        TriggerOpenError(expectedOpenReply, exception);
    }

    void DestroyStaleSocket(ISocket socket)
    {
        if (ReferenceEquals(Socket, socket))
            return;

        try { socket.Destroy(); } catch { }
    }

    public async AsyncReply<bool> Reconnect()
    {
        try
        {
            if (!await Connect())
                return false;

            var generation = Volatile.Read(ref _authenticationAttemptGeneration);
            bool SessionEnded() => !_authenticated
                || generation != Volatile.Read(ref _authenticationAttemptGeneration);

            try
            {

                var toBeRestored = new List<EpResource>();
                foreach (KeyValuePair<uint, WeakReference<EpResource>> kv in _suspendedResources)
                {
                    EpResource r;
                    if (kv.Value.TryGetTarget(out r))
                        toBeRestored.Add(r);
                }

                await RestoreResources(toBeRestored, SessionEnded).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Global.Log(ex);
            }

            if (SessionEnded())
                return false;
        }
        catch
        {
            return false;
        }

        OnResumed?.Invoke(this);

        return true;
    }


    /// <summary>
    /// Store interface.
    /// </summary>
    /// <param name="resource">Resource.</param>
    /// <returns></returns>
    public AsyncReply<bool> Put(IResource resource, string path)
    {
        if (Codec.IsLocalResource(resource, this))
            _neededResources.Add((resource as EpResource).ResourceInstanceId, (EpResource)resource);
        // else ... send it to the peer
        return new AsyncReply<bool>(true);
    }

    public bool Record(IResource resource, string propertyName, object value, ulong? age, DateTime? dateTime)
    {
        // nothing to do
        return true;
    }

    public bool Modify(IResource resource, PropertyDef propertyDef, object value, ulong? age, DateTime? dateTime)
    {
        // nothing to do
        return true;
    }

    public AsyncBag<T> Children<T>(IResource resource, string name) where T : IResource
    {
        throw new Exception("Not implemented");
    }



    protected override void Connected()
    {
        lock (_authenticationLifecycleLock)
            Interlocked.Increment(ref _authenticationAttemptGeneration);

        RestartAuthenticationDeadline();
        if (_authDirection == AuthenticationDirection.Initiator)
            Declare();
    }

    protected override void Disconnected()
    {
        // clean up
        var wasAuthenticated = _authenticated || (_session?.Authenticated ?? false);
        EndAuthenticationAttempt();
        TerminateInvocations();
        // Both lease tables end with the session, before the pending requests fail, so a load in
        // flight fails with TransferFailed and every handle of the session is dead from now on.
        LeaseTables.Close();
        DisposeSessionEncryption();
        _authenticated = false;
        _authenticationHandshakeSucceeded = false;
        if (_session != null)
            _session.Authenticated = false;
        Status = EpConnectionStatus.Closed;
        FailPendingOpen(new AsyncException(
            ErrorType.Management,
            0,
            "Connection closed before session establishment completed."));

        StopKeepAlive();
        _lastKeepAliveReceived = null;

        // Taken before they fail: a request that fails while still pending is a caller giving
        // up, and a call given up at the close has nothing left to end.
        AsyncReply[] pendingRequests;
        lock (_requests.SyncRoot)
        {
            pendingRequests = _requests.Values.ToArray();
            _requests.Clear();
        }

        lock (_callsLock)
            _calls.Clear();

        foreach (var x in pendingRequests)
        {
            try
            {
                x.TriggerError(new AsyncException(ErrorType.Management, 0, "Connection closed"));
            }
            catch (Exception ex)
            {
                Global.Log(ex);
            }
        }

        FailQueuedAttachments(new AsyncException(ErrorType.Management, 0, "Connection closed"));

        foreach (var x in _resourceRequests.Values)
        {
            try
            {
                x.Reply.TriggerError(new AsyncException(ErrorType.Management, 0, "Connection closed"));
            }
            catch (Exception ex)
            {
                Global.Log(ex);
            }
        }


        foreach (var x in _typeDefRequests.Values)
        {
            try
            {
                x.Reply.TriggerError(new AsyncException(ErrorType.Management, 0, "Connection closed"));
            }
            catch (Exception ex)
            {
                Global.Log(ex);
            }
        }


        _requests.Clear();
        _resourceRequests.Clear();
        _typeDefRequests.Clear();
        _resourcesFetchBlockedOn.Clear();
        _typeDefsFetchBlockedOn.Clear();

        foreach (var x in _attachedResources.Values)
        {
            EpResource r;
            if (x.TryGetTarget(out r))
            {
                r.Suspend();
                _suspendedResources[r.ResourceInstanceId] = x;
            }
        }
        // Every entry just moved to _suspendedResources — clear the old map too,
        // otherwise Reattach()'s "already attached" fast path
        // (`_attachedResources[id]?.TryGetTarget(...)`) finds the still-live
        // weak reference to the now-suspended resource and returns it
        // immediately, short-circuiting before _Reattach() ever runs — so a
        // reconnect never actually resets Status back to Attached/Published
        // or resubscribes events.
        _attachedResources.Clear();

        // Attachments requested by the peer belong to the socket session, even
        // when this endpoint initiated the connection.  Keeping them on a
        // bidirectional client connection makes the peer's first attachment
        // after reconnect fail with AlreadyAttached.
        UnsubscribeAll();

        if (Server != null)
        {
            _suspendedResources.Clear();

            Instance?.Warehouse?.Remove(this);

            if (wasAuthenticated)
            {
                _session.AuthenticationHandler?.Provider.Logout(_session);
                //Server.Membership?.Logout(_session);
            }

            _session.End();

            DisposeAuthenticationHandler();

        }
        else
        {
            // Dispose the handler from the completed/aborted attempt before a fast
            // reconnect can install a replacement handler on the same Session.
            DisposeAuthenticationHandler();

            if (AutoReconnect && !_invalidCredentials && !_closedByApplication)
            {
                _ = Task.Delay(TimeSpan.FromSeconds(ReconnectInterval))
                    .ContinueWith(completedDelay =>
                    {
                        lock (_connectLifecycleLock)
                        {
                            if (!_autoReconnect || _isDestroyed || _closedByApplication)
                                return;

                            _ = Reconnect();
                        }
                    });
            }
            else
            {
                _suspendedResources.Clear();
            }
        }


        _attachedResources.Clear();

    }

    public AsyncBag<T> Parents<T>(IResource resource, string name) where T : IResource
    {
        throw new NotImplementedException();
    }

    public AsyncReply<KeyList<PropertyDef, PropertyValue[]>> GetRecord(IResource resource, DateTime fromDate, DateTime toDate)
    {
        throw new NotImplementedException();
    }

    AsyncReply<bool> IStore.Remove(IResource resource)
    {
        // @TODO: this is called when no connection is possible
        return new AsyncReply<bool>(true);
    }

    public AsyncReply<bool> Remove(string path)
    {
        throw new NotImplementedException();
    }

    public AsyncReply<bool> Move(IResource resource, string newPath)
    {
        throw new NotImplementedException();
    }


}
