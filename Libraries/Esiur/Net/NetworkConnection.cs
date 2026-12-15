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
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Threading;
using Esiur.Misc;
using Esiur.Core;
using Esiur.Net.Sockets;

namespace Esiur.Net;

/// <summary>
/// Base class for a logical connection layered on top of an <see cref="ISocket"/>.
/// It owns the socket, forwards inbound buffers to <see cref="DataReceived"/>, and
/// exposes send helpers. Derived classes implement the protocol-specific framing.
/// </summary>
public abstract class NetworkConnection : IDestructible, INetworkReceiver<ISocket>
{
    private volatile ISocket sock;
    private DateTime lastAction;
    // The same moments on a clock that does not move when the date is set or summer time starts.
    private long lastActionTimestamp = Stopwatch.GetTimestamp();
    private long lastReceivedTimestamp = Stopwatch.GetTimestamp();

    private readonly object receiveLock = new object();
    private readonly Queue<PendingReceive> pendingReceives = new Queue<PendingReceive>();
    private volatile bool receiving;
    private long socketGeneration;
    // The end of the current socket's session was handled: what it still reports is ignored.
    private bool closeHandled;

    private readonly struct PendingReceive
    {
        public PendingReceive(ISocket sender, NetworkBuffer buffer, long generation)
        {
            Sender = sender;
            Buffer = buffer;
            Generation = generation;
        }

        public ISocket Sender { get; }
        public NetworkBuffer Buffer { get; }
        public long Generation { get; }
    }

    public delegate void NetworkConnectionEvent(NetworkConnection connection);

    public event NetworkConnectionEvent OnConnect;
    public event NetworkConnectionEvent OnClose;
    public event DestroyedEvent OnDestroy;

    public virtual void Destroy()
    {
        sock?.Destroy();
        Close();
        sock = null;

        OnClose = null;
        OnConnect = null;
        OnDestroy?.Invoke(this);
        OnDestroy = null;
    }

    public ISocket Socket => sock;

    public virtual void Assign(ISocket socket)
    {
        lock (receiveLock)
        {
            Touch();
            closeHandled = false;

            if (!ReferenceEquals(sock, socket))
            {
                socketGeneration++;
                pendingReceives.Clear();
            }

            sock = socket;
            sock.Receiver = this;
        }
    }

    /// <summary>
    /// Detaches the socket from this connection without closing it and returns it,
    /// so ownership can be handed to another connection (e.g. a protocol upgrade).
    /// </summary>
    public ISocket Unassign()
    {
        lock (receiveLock)
        {
            if (sock == null)
                return null;

            sock.Receiver = null;

            var detached = sock;
            sock = null;
            socketGeneration++;
            pendingReceives.Clear();
            return detached;
        }
    }

    /// <summary>Closes the connection.</summary>
    public virtual void Close() => CloseSocket();

    /// <summary>
    /// Ends the session at once: its socket is closed (<paramref name="graceful"/>) or dropped,
    /// and the end is handled before this returns, whether or not the peer ever answers the close.
    /// What the socket still delivers or reports is ignored. Does nothing for a session that ended.
    /// </summary>
    internal void Abandon(bool graceful)
    {
        ISocket abandoned;

        lock (receiveLock)
        {
            if (sock == null || closeHandled)
                return;

            abandoned = sock;
            closeHandled = true;
            pendingReceives.Clear();
        }

        try
        {
            if (graceful)
                abandoned.Close();
            else
                abandoned.Destroy();
        }
        catch (Exception ex)
        {
            Global.Log("NetworkConnection:Abandon", LogType.Debug, ex.Message);
        }

        EndSession();
    }

    private protected void CloseSocket()
    {
        try
        {
            sock?.Close();
        }
        catch (Exception ex)
        {
            Global.Log("NetworkConnection:Close", LogType.Error, ex.ToString());
        }
    }

    public DateTime LastAction => lastAction;

    private void Touch()
    {
        lastAction = DateTime.Now;
        Volatile.Write(ref lastActionTimestamp, Stopwatch.GetTimestamp());
    }

    /// <summary>Milliseconds since <see cref="LastAction"/>.</summary>
    internal double IdleMilliseconds
        => (Stopwatch.GetTimestamp() - Volatile.Read(ref lastActionTimestamp)) * (1000.0 / Stopwatch.Frequency);

    /// <summary>
    /// When bytes last came from the peer, also part of a packet, or the handling of received
    /// bytes last ended, since nothing is read before that; on the clock of CallDeadline.
    /// </summary>
    internal double LastReceivedAt
        => Volatile.Read(ref lastReceivedTimestamp) * (1000.0 / Stopwatch.Frequency);

    /// <summary>Received bytes are being handled; the socket reads no more until that ends.</summary>
    internal bool IsReceiving => receiving;

    public IPEndPoint RemoteEndPoint => sock != null ? (IPEndPoint)sock.RemoteEndPoint : null;

    public IPEndPoint LocalEndPoint => sock != null ? (IPEndPoint)sock.LocalEndPoint : null;

    public bool IsConnected => sock != null && sock.State == SocketState.Established;

    public virtual AsyncReply<bool> SendAsync(byte[] message, int offset, int length)
    {
        var socket = sock;
        if (socket == null)
            return new AsyncReply<bool>(false);

        try
        {
            Touch();
            return socket.SendAsync(message, offset, length);
        }
        catch (Exception ex)
        {
            // Sends fail routinely when the peer drops, so this is logged at debug level
            // rather than thrown, but it is no longer swallowed silently.
            Global.Log("NetworkConnection:SendAsync", LogType.Debug, ex.Message);
            return new AsyncReply<bool>(false);
        }
    }

    /// <summary>
    /// Queues a buffer that nothing changes after this call. A socket that can keeps the array
    /// itself and skips its defensive copy. A refusal by the socket is returned as a failed
    /// reply and not swallowed, because the caller has to know the data was not queued.
    /// </summary>
    internal AsyncReply<bool> SendOwnedAsync(byte[] message)
    {
        var socket = sock;
        if (socket == null)
            return new AsyncReply<bool>(false);

        try
        {
            Touch();

            if (socket is IOwnedSendSocket owned)
                return owned.SendOwnedAsync(message);

            try
            {
                return socket.SendAsync(message, 0, message.Length);
            }
            catch (NotImplementedException)
            {
                // A socket without an asynchronous send reports nothing about completion.
                socket.Send(message);
                return new AsyncReply<bool>(true);
            }
        }
        catch (Exception ex)
        {
            var failed = new AsyncReply<bool>();
            failed.TriggerError(ex);
            return failed;
        }
    }

    public virtual void Send(byte[] msg)
    {
        try
        {
            sock?.Send(msg);
            Touch();
        }
        catch (Exception ex)
        {
            Global.Log("NetworkConnection:Send", LogType.Debug, ex.Message);
        }
    }

    public virtual void Send(byte[] msg, int offset, int length)
    {
        try
        {
            sock?.Send(msg, offset, length);
            Touch();
        }
        catch (Exception ex)
        {
            Global.Log("NetworkConnection:Send", LogType.Debug, ex.Message);
        }
    }

    public virtual void Send(string data)
    {
        Send(Encoding.UTF8.GetBytes(data));
    }

    public void NetworkClose(ISocket socket)
    {
        lock (receiveLock)
        {
            if (!ReferenceEquals(socket, sock) || closeHandled)
                return;

            closeHandled = true;
            pendingReceives.Clear();
        }

        EndSession();
    }

    private void EndSession()
    {
        // Taken first: an accepted connection is removed from its warehouse by Disconnected, which
        // destroys it and clears its events, and its server still has to hear of the close.
        var closed = OnClose;
        Disconnected();
        closed?.Invoke(this);
    }

    public void NetworkConnect(ISocket socket)
    {
        lock (receiveLock)
            if (!ReferenceEquals(socket, sock))
                return;

        Connected();
        OnConnect?.Invoke(this);
    }

    protected abstract void DataReceived(NetworkBuffer buffer);
    protected abstract void Connected();
    protected abstract void Disconnected();

    public void NetworkReceive(ISocket sender, NetworkBuffer buffer)
    {
        try
        {
            bool drain;
            lock (receiveLock)
            {
                // A callback can outlive Unassign/Assign. Only the socket that currently
                // owns this connection may enqueue work for its protocol parser.
                if (!ReferenceEquals(sender, sock) || closeHandled || sender.State == SocketState.Closed)
                    return;

                Touch();
                Volatile.Write(ref lastReceivedTimestamp, Stopwatch.GetTimestamp());
                pendingReceives.Enqueue(new PendingReceive(sender, buffer, socketGeneration));

                if (receiving)
                    return;

                receiving = true;
                drain = true;
            }

            if (drain)
                DrainReceiveQueue();
        }
        catch (Exception ex)
        {
            Global.Log("NetworkConnection:NetworkReceive", LogType.Warning, ex.ToString());
        }
    }

    private void DrainReceiveQueue()
    {
        while (true)
        {
            PendingReceive pending = default;
            var found = false;

            lock (receiveLock)
            {
                while (pendingReceives.Count > 0)
                {
                    var candidate = pendingReceives.Dequeue();
                    if (ReferenceEquals(candidate.Sender, sock)
                        && candidate.Generation == socketGeneration)
                    {
                        pending = candidate;
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    Volatile.Write(ref lastReceivedTimestamp, Stopwatch.GetTimestamp());
                    receiving = false;
                    return;
                }
            }

            try
            {
                while (IsCurrentReceive(pending)
                    && pending.Buffer.Available > 0
                    && !pending.Buffer.Protected)
                {
                    DataReceived(pending.Buffer);
                }
            }
            catch (Exception ex)
            {
                // Keep the queue usable after a protocol parser fails. Any work already
                // queued for a replacement socket can still be drained safely.
                Global.Log("NetworkConnection:NetworkReceive", LogType.Warning, ex.ToString());
            }
        }
    }

    private bool IsCurrentReceive(PendingReceive pending)
    {
        lock (receiveLock)
        {
            if (!ReferenceEquals(pending.Sender, sock)
                || pending.Generation != socketGeneration)
                return false;

            try
            {
                return pending.Sender.State != SocketState.Closed;
            }
            catch
            {
                return false;
            }
        }
    }
}
