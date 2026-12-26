/*
 
Copyright (c) 2017 Ahmed Kh. Zamil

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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Esiur.Net.Sockets;
using Esiur.Misc;
using System.Threading;
using Esiur.Data;
using Esiur.Core;
using System.Net;
using Esiur.Resource;
using Esiur.Security.Membership;
using System.Threading.Tasks;
using Esiur.Data.Types;
using Esiur.Net;
using Esiur.Security.Authority;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Esiur.Protocol;

public class EpServer : NetworkServer<EpConnection>, IResource
{
    /// <summary>
    /// Raised after an accepted connection has completed authentication and is
    /// ready for bidirectional resource access. Unlike <see cref="ClientConnected"/>,
    /// this never exposes a half-completed handshake to applications.
    /// </summary>
    public event EpConnection.ReadyEvent ConnectionReady;

    /// <summary>
    /// Raised when an accepted connection is removed from the server.
    /// </summary>
    public event Action<EpConnection> ConnectionDisconnected;

    sealed class PeerAttemptWindow
    {
        public DateTime StartedUtc;
        public int Count;
    }

    readonly object _peerConnectionsLock = new object();
    readonly Dictionary<IPAddress, int> _peerConnectionCounts = new Dictionary<IPAddress, int>();
    readonly Dictionary<EpConnection, IPAddress?> _admittedConnections =
        new Dictionary<EpConnection, IPAddress?>();
    readonly Dictionary<IPAddress, PeerAttemptWindow> _peerAttemptWindows =
        new Dictionary<IPAddress, PeerAttemptWindow>();
    readonly PeerAttemptWindow _globalAttemptWindow = new PeerAttemptWindow();
    uint _attemptSweepSequence;


    //[Attribute]
    public string IP
    {
        get;
        set;
    }

    /// <summary>
    /// Authentication provider protocol names that incoming connections may negotiate.
    /// Providers must also be registered with the server Warehouse. An empty list denies
    /// authenticated negotiation; anonymous access remains controlled separately by
    /// <see cref="AllowUnauthorizedAccess"/>.
    /// </summary>
    public string[] AllowedAuthenticationProviders { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Encryption provider protocol names that incoming connections may negotiate.
    /// Providers must also be registered with the server Warehouse.
    /// </summary>
    public string[] AllowedEncryptionProviders { get; set; } = Array.Empty<string>();

    /// <summary>
    /// The origins whose pages may open a WebSocket to this server, as a browser sends them in
    /// <c>Origin</c>: <c>https://app.example.com</c>. <c>null</c>, the default, accepts any. With
    /// a list, an upgrade from another origin is refused; one with no <c>Origin</c>, which is
    /// any client that is not a browser, is accepted. Set it on a server a browser can reach
    /// that accepts unauthenticated peers, or any page the user visits can connect to it.
    /// </summary>
    public string[] AllowedOrigins { get; set; }

    /// <summary>Whether a WebSocket upgrade that names <paramref name="origin"/> may proceed.</summary>
    public bool IsOriginAllowed(string origin)
    {
        var allowed = AllowedOrigins;
        if (allowed == null || string.IsNullOrEmpty(origin))
            return true;
        foreach (var candidate in allowed)
            if (string.Equals(candidate, origin, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// The session-token provider of this node (docs/session-token.md): the one registered in
    /// the server's warehouse under <c>token-sha3-v1</c>, when that protocol is also allowed in
    /// <see cref="AllowedAuthenticationProviders"/>; otherwise <c>null</c>. With one, the node lists
    /// the feature <c>SessionToken</c> and answers <c>Token</c>; without, it answers
    /// <c>Token</c> with <c>NotSupported</c>.
    /// </summary>
    public Esiur.Security.Authority.Providers.SessionTokenAuthenticationProvider? SessionTokenProvider
        => (AllowedAuthenticationProviders ?? Array.Empty<string>()).Contains(
               Esiur.Security.Authority.Providers.SessionTokenAuthenticationProvider.ProtocolName, StringComparer.Ordinal)
            ? Instance?.Warehouse?.TryGetAuthenticationProvider(
                  Esiur.Security.Authority.Providers.SessionTokenAuthenticationProvider.ProtocolName)
              as Esiur.Security.Authority.Providers.SessionTokenAuthenticationProvider
            : null;

    /// <summary>
    /// Rejects incoming sessions that do not request authenticated encryption.
    /// </summary>
    public bool RequireEncryption { get; set; }

    /// <summary>
    /// A tensor of more bytes than this is sent to every peer as a head, without its elements,
    /// whatever the peer allows (docs/tensor-large.md), and an argument or a return value above it
    /// is leased (docs/tensor-arguments.md). 0, the default, leaves the decision to the limits each
    /// peer advertises. It is the default of <see cref="EpConnection.InlineTensorLimit"/> on the
    /// connections this server accepts.
    /// </summary>
    public long InlineTensorLimit { get; set; }

    /// <summary>
    /// Maximum time an incoming connection may spend authenticating, negotiating
    /// encryption, and completing required protected key rotation.
    /// </summary>
    public TimeSpan AuthenticationTimeout { get; set; } = TimeSpan.FromSeconds(30);

    //[Attribute]
    public bool AllowUnauthorizedAccess { get; set; }

    //IMembership membership;

    //[Attribute]
    //public IMembership Membership
    //{
    //    get => membership;
    //    set
    //    {
    //        //if (membership != null)
    //        //    membership.Authorization -= Membership_Authorization;

    //        membership = value;

    //        //if (membership != null)
    //        //    membership.Authorization += Membership_Authorization;
    //    }
    //}

    //[Attribute]
    //public string MembershipProvider { get; set; }

    //private void Membership_Authorization(AuthorizationIndication indication)
    //{
    //    lock (Connections.SyncRoot)
    //        foreach (var connection in Connections)
    //            if (connection.Session == indication.Session)
    //                connection.ProcessAuthorization(indication.Results);
    //}

    //[Attribute]
    public EntryPoint EntryPoint
    {
        get;
        set;
    }

    /// <summary>
    /// Native TCP port. Defaults to <see cref="EpProtocol.DefaultPort"/>;
    /// explicitly set zero to request an ephemeral port from the OS.
    /// </summary>
    public ushort Port
    {
        get;
        set;
    } = EpProtocol.DefaultPort;

    /// <summary>
    /// Controls whether warehouse initialization opens Esiur's native TCP listener.
    /// Disable this when an external host, such as ASP.NET Core, supplies connections.
    /// </summary>
    public bool EnableTcpListener { get; set; } = true;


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

    
    public Instance Instance
    {
        get;
        set;
    }


    public AsyncReply<bool> Handle(ResourceOperation operation, IResourceContext context = null)

    {
        if (operation == ResourceOperation.Initialize)
        {
            if (!EnableTcpListener)
                return new AsyncReply<bool>(true);

            TcpSocket listener;

            if (IP != null)
                listener = new TcpSocket(new IPEndPoint(IPAddress.Parse(IP), Port));
            else
                listener = new TcpSocket(new IPEndPoint(IPAddress.Any, Port));

            Start(listener);
        }
        else if (operation == ResourceOperation.Terminate)
        {
            Stop();
        }
        else if (operation == ResourceOperation.SystemReloading)
        {
            Handle(ResourceOperation.Terminate);
            Handle(ResourceOperation.Initialize);
        }

        return new AsyncReply<bool>(true);
    }



    protected override void ClientConnected(EpConnection connection)
    {
        //Task.Delay(10000).ContinueWith((x) =>
        //{
        //    Console.WriteLine("By bye");
        //    // Remove me from here
        //    connection.Close();
        //    one = true;
        //});

    }

    public override void Add(EpConnection connection)
        => TryAdd(connection);

    /// <summary>
    /// Applies admission controls, configures, and tracks an accepted EP connection.
    /// The connection must already have its socket assigned so peer-based policies can
    /// inspect the actual remote endpoint.
    /// </summary>
    /// <returns><see langword="true"/> when the connection was admitted.</returns>
    public bool TryAdd(EpConnection connection)
    {
        if (connection == null)
            throw new ArgumentNullException(nameof(connection));

        if (connection.Socket == null)
            throw new InvalidOperationException(
                "Assign a socket before adding an EP connection to the server.");

        if (!TryAdmitConnection(connection, out var rejectionReason))
        {
            Global.Log(
                "EpServer:ConnectionLimit",
                LogType.Debug,
                $"Rejected connection from {connection.RemoteEndPoint?.Address}: {rejectionReason}");
            connection.Close();
            return false;
        }

        try
        {
            connection.Handle(ResourceOperation.Configure,
                            new EpServerConnectionContext()
                            {
                                Server = this,
                                Warehouse = Instance.Warehouse
                            });

            connection.ExceptionLevel = ExceptionLevel;
            connection.PublicErrorMessage = PublicErrorMessage;
            connection.AuthenticationTimeout = AuthenticationTimeout;
            connection.RestartAuthenticationDeadline();
            connection.OnReady += AcceptedConnectionReady;
            base.Add(connection);
            return true;
        }
        catch
        {
            ReleaseConnection(connection);
            connection.Close();
            throw;
        }
    }

    public override void Remove(EpConnection connection)
    {
        try
        {
            connection.OnReady -= AcceptedConnectionReady;
            base.Remove(connection);
        }
        finally
        {
            ReleaseConnection(connection);
        }
    }

    private void AcceptedConnectionReady(EpConnection connection)
        => ConnectionReady?.Invoke(connection);

    private bool TryAdmitConnection(EpConnection connection, out string rejectionReason)
    {
        rejectionReason = null;
        var address = NormalizeAddress(connection.RemoteEndPoint?.Address);

        lock (_peerConnectionsLock)
        {
            var configuration = Instance.Warehouse.Configuration.Connections;
            var now = DateTime.UtcNow;

            if (_admittedConnections.ContainsKey(connection))
            {
                rejectionReason = "connection is already admitted";
                return false;
            }

            if (configuration.MaximumConnectionAttempts > 0
                && configuration.ConnectionAttemptWindow > TimeSpan.Zero)
            {
                if (now - _globalAttemptWindow.StartedUtc
                    >= configuration.ConnectionAttemptWindow)
                {
                    _globalAttemptWindow.StartedUtc = now;
                    _globalAttemptWindow.Count = 0;
                }

                if (_globalAttemptWindow.Count >= configuration.MaximumConnectionAttempts)
                {
                    rejectionReason = "global connection-attempt rate reached";
                    return false;
                }

                _globalAttemptWindow.Count++;
            }

            var globalLimit = configuration.MaximumConnections;
            if (globalLimit > 0 && _admittedConnections.Count >= globalLimit)
            {
                rejectionReason = "global concurrent-connection limit reached";
                return false;
            }

            if (address == null)
            {
                _admittedConnections[connection] = null;
                return true;
            }

            if (++_attemptSweepSequence % 256 == 0)
            {
                foreach (var expired in _peerAttemptWindows
                    .Where(entry => now - entry.Value.StartedUtc
                        >= configuration.ConnectionAttemptWindow)
                    .Select(entry => entry.Key)
                    .ToArray())
                    _peerAttemptWindows.Remove(expired);
            }

            if (configuration.MaximumConnectionAttemptsPerIpAddress > 0
                && configuration.ConnectionAttemptWindow > TimeSpan.Zero)
            {
                if (!_peerAttemptWindows.TryGetValue(address, out var attempts)
                    || now - attempts.StartedUtc >= configuration.ConnectionAttemptWindow)
                {
                    attempts = new PeerAttemptWindow
                    {
                        StartedUtc = now,
                    };
                    _peerAttemptWindows[address] = attempts;
                }

                if (attempts.Count
                    >= configuration.MaximumConnectionAttemptsPerIpAddress)
                {
                    rejectionReason = "per-IP connection-attempt rate reached";
                    return false;
                }

                attempts.Count++;
            }

            var count = _peerConnectionCounts.TryGetValue(address, out var current)
                ? current
                : 0;
            var limit = configuration.MaximumConnectionsPerIpAddress;

            if (limit > 0 && count >= limit)
            {
                rejectionReason = "per-IP concurrent-connection limit reached";
                return false;
            }

            _peerConnectionCounts[address] = count + 1;
            _admittedConnections[connection] = address;
            return true;
        }
    }

    private void ReleaseConnection(EpConnection connection)
    {
        lock (_peerConnectionsLock)
        {
            if (!_admittedConnections.TryGetValue(connection, out var address))
                return;

            _admittedConnections.Remove(connection);

            if (address == null)
                return;

            if (!_peerConnectionCounts.TryGetValue(address, out var count))
                return;

            if (count <= 1)
                _peerConnectionCounts.Remove(address);
            else
                _peerConnectionCounts[address] = count - 1;
        }
    }

    private static IPAddress NormalizeAddress(IPAddress address)
        => address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;

    internal int GetConnectionCount(IPAddress address)
    {
        address = NormalizeAddress(address);
        lock (_peerConnectionsLock)
            return address != null && _peerConnectionCounts.TryGetValue(address, out var count)
                ? count
                : 0;
    }

    protected override void ClientDisconnected(EpConnection connection)
    {
        ConnectionDisconnected?.Invoke(connection);
    }

    public KeyList<string, CallInfo?> Calls { get; } = new KeyList<string, CallInfo?>();

    public struct CallInfo
    {
        public FunctionDef Definition;
        public Delegate Delegate;
    }

    /// <summary>
    /// Registers the procedure <paramref name="call"/>, which clients run with
    /// <see cref="EpConnection.Call(string, object[])"/>. The handler is called as a function of a
    /// resource is: a last parameter of type <see cref="EpConnection"/> or
    /// <see cref="InvocationContext"/> is supplied by the server.
    /// </summary>
    /// <exception cref="InvalidOperationException">The server is not in a warehouse yet.</exception>
    /// <exception cref="ArgumentException">
    /// The handler is not one method called with the delegate's own parameters: several handlers
    /// in one delegate, an extension method taken from an instance, or a compiled expression.
    /// </exception>
    public EpServer MapCall(string call, Delegate handler)
    {
        if (handler == null)
            throw new ArgumentNullException(nameof(handler));

        if (Instance == null)
            throw new InvalidOperationException(
                $"Cannot map `{call}`: put the server in a warehouse first.");

        // A call invokes handler.Method on handler.Target, which these delegates do not amount to.
        if (handler.GetInvocationList().Length != 1 ||
            handler.Method.GetParameters().Length != handler.GetType().GetMethod("Invoke").GetParameters().Length)
            throw new ArgumentException(
                $"Cannot map `{call}`: the handler must be a single method or lambda.", nameof(handler));

        var fd = FunctionDef.MakeFunctionDef(Instance.Warehouse, null, handler.Method, 0, call, null);
        Calls.Add(call, new CallInfo() { Delegate = handler, Definition = fd });
        return this;
    }

}
