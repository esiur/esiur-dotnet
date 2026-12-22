using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Esiur.Core;
using Esiur.Data;
using Esiur.Misc;
using Esiur.Resource;

namespace Esiur.Net.Sockets;

public class TcpSocket : ISocket, IOwnedSendSocket, IBoundedSendSocket
{
    private sealed class PendingSend
    {
        public byte[] Buffer;
        public int Offset;
        public int Count;
        public AsyncReply<bool> Reply;
    }

    private readonly struct SendReplyCompletion
    {
        public SendReplyCompletion(AsyncReply<bool> reply, bool result, Exception error)
        {
            Reply = reply;
            Result = result;
            Error = error;
        }

        public AsyncReply<bool> Reply { get; }
        public bool Result { get; }
        public Exception Error { get; }
    }

    public INetworkReceiver<ISocket> Receiver { get; set; }
    public event DestroyedEvent OnDestroy;

    private Socket sock;
    private byte[] receiveBuffer;
    private NetworkBuffer receiveNetworkBuffer = new NetworkBuffer();

    private readonly object stateLock = new object();
    private readonly object sendLock = new object();

    private readonly Queue<PendingSend> sendQueue = new Queue<PendingSend>();

    private SocketAsyncEventArgs receiveArgs;
    private SocketAsyncEventArgs sendArgs;

    private PendingSend currentSend;
    private long pendingSendBytes;
    private long maximumPendingSendBytes = 16 * 1024 * 1024;
    private bool sendInProgress;
    private bool began;
    private bool held;
    private bool destroyed;
    private bool closeNotified;

    // One operation writes at most this much, so that a long buffer on a slow link shows progress.
    private const int MaximumWrite = 256 * 1024;

    private int bytesSent;
    private long writtenBytes;
    private int bytesReceived;

    private SocketState state = SocketState.Initial;

    public Socket Socket => sock;
    public SocketState State => state;
    public int BytesSent => bytesSent;
    public int BytesReceived => bytesReceived;
    public long PendingSendBytes => Interlocked.Read(ref pendingSendBytes);
    long IBoundedSendSocket.WrittenBytes => Interlocked.Read(ref writtenBytes);

    /// <summary>
    /// Maximum number of unsent bytes retained by this socket. This bounds the
    /// copies made by <see cref="Send(byte[], int, int)"/> and
    /// <see cref="SendAsync(byte[], int, int)"/> when a peer is slow.
    /// </summary>
    public long MaximumPendingSendBytes
    {
        get => Interlocked.Read(ref maximumPendingSendBytes);
        set
        {
            if (value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value));

            Interlocked.Exchange(ref maximumPendingSendBytes, value);
        }
    }

    public IPEndPoint LocalEndPoint => sock.LocalEndPoint as IPEndPoint;
    public IPEndPoint RemoteEndPoint => sock.RemoteEndPoint as IPEndPoint;

    public TcpSocket()
    {
        sock = CreateSocket();
        receiveBuffer = new byte[Math.Max(sock.ReceiveBufferSize, 8192)];
    }

    public TcpSocket(string hostname, ushort port) : this()
    {
        Connect(hostname, port);
    }

    public TcpSocket(IPEndPoint localEndPoint)
    {
        sock = CreateSocket();
        receiveBuffer = new byte[Math.Max(sock.ReceiveBufferSize, 8192)];

        try
        {
            HoldPortExclusively(sock);
            sock.Bind(localEndPoint);
            sock.Listen(ushort.MaxValue);
        }
        catch
        {
            sock.Dispose();
            throw;
        }

        state = SocketState.Listening;
    }

    public TcpSocket(Socket socket)
    {
        if (socket == null)
            throw new ArgumentNullException(nameof(socket));

        sock = socket;
        ConfigureSocket(sock);
        receiveBuffer = new byte[Math.Max(sock.ReceiveBufferSize, 8192)];

        if (sock.Connected)
            state = SocketState.Established;
    }

    private static Socket CreateSocket()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        ConfigureSocket(s);
        return s;
    }

    private static void ConfigureSocket(Socket s)
    {
        s.NoDelay = true;

        try { s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch { }

        // Outside Windows only. There it lets a server bind its port while a connection of this
        // library still uses that port. On Windows it would let any other socket share the port,
        // without an error.
        if (!IsWindows)
            try { s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); } catch { }
    }

    private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    /// <summary>
    /// Keeps the port of a listener to it on Windows, where by default another socket may listen on
    /// the same port of a more specific address and take its connections. Call it before the bind.
    /// The port is free again when the listener is closed, whatever its connections do.
    /// </summary>
    internal static void HoldPortExclusively(Socket listener)
    {
        if (IsWindows)
            listener.ExclusiveAddressUse = true;
    }

    public AsyncReply<bool> Connect(string hostname, ushort port)
    {
        var rt = new AsyncReply<bool>();
        Socket connectingSocket;

        lock (stateLock)
        {
            if (destroyed  || state == SocketState.Closed)
            {
                if (destroyed)
                {
                    rt.Trigger(false);
                    return rt;
                }

                ResetForReconnect_NoLock();
            }

            if (state == SocketState.Established)
            {
                rt.Trigger(true);
                return rt;
            }

            if (state == SocketState.Connecting)
            {
                rt.Trigger(false);
                return rt;
            }

            state = SocketState.Connecting;
            connectingSocket = sock;
        }

        try
        {
            var args = new SocketAsyncEventArgs();
            args.RemoteEndPoint = new DnsEndPoint(hostname, port);
            args.UserToken = new KeyValuePair<Socket, AsyncReply<bool>>(connectingSocket, rt);
            args.Completed += ConnectCompleted;

            bool pending = connectingSocket.ConnectAsync(args);
            if (!pending)
                ProcessConnect(args);
        }
        catch (Exception ex)
        {
            SafeClose(ex, false, connectingSocket);
            rt.TriggerError(ex);
        }

        return rt;
    }

    private void ConnectCompleted(object sender, SocketAsyncEventArgs e)
    {
        ProcessConnect(e);
    }

    private void ProcessConnect(SocketAsyncEventArgs e)
    {
        var context = (KeyValuePair<Socket, AsyncReply<bool>>)e.UserToken;
        var connectingSocket = context.Key;
        var rt = context.Value;

        try
        {
            lock (stateLock)
            {
                if (!ReferenceEquals(sock, connectingSocket))
                {
                    rt.Trigger(false);
                    return;
                }
            }

            if (e.SocketError == SocketError.Success)
            {
                lock (stateLock)
                {
                    if (destroyed || state == SocketState.Closed ||
                        !ReferenceEquals(sock, connectingSocket))
                    {
                        rt?.Trigger(false);
                        return;
                    }

                    state = SocketState.Established;
                }

                Receiver?.NetworkConnect(this);
                Begin();
                rt?.Trigger(true);
            }
            else
            {
                var ex = new SocketException((int)e.SocketError);
                SafeClose(ex, false, connectingSocket);
                rt?.TriggerError(ex);
            }
        }
        finally
        {
            e.Dispose();
        }
    }

    public bool Begin()
    {
        lock (stateLock)
        {
            if (destroyed || state != SocketState.Established || began)
                return false;

            began = true;
        }

        StartReceiveLoop();
        return true;
    }

    public AsyncReply<bool> BeginAsync()
    {
        return new AsyncReply<bool>(Begin());
    }

    public void Send(byte[] message)
    {
        if (message == null)
            throw new ArgumentNullException(nameof(message));

        Send(message, 0, message.Length);
    }

    public void Send(byte[] message, int offset, int length)
    {
        if (message == null)
            throw new ArgumentNullException(nameof(message));

        ValidateRange(message, offset, length);

        if (length == 0)
            return;

        if (destroyed || state != SocketState.Established)
            return;

        List<SendReplyCompletion> completions = null;
        Exception sendError = null;

        lock (sendLock)
        {
            if (destroyed || state != SocketState.Established)
                return;

            EnsureSendCapacity_NoLock(length);

            var copy = new byte[length];
            Buffer.BlockCopy(message, offset, copy, 0, length);

            sendQueue.Enqueue(new PendingSend
            {
                Buffer = copy,
                Offset = 0,
                Count = copy.Length,
                Reply = null
            });
            Interlocked.Add(ref pendingSendBytes, length);

            TryStartNextSend_NoLock(ref completions, ref sendError);
        }

        FinishSendWork(completions, sendError);
    }

    public AsyncReply<bool> SendAsync(byte[] message, int offset, int length)
        => QueueAsync(message, offset, length, copy: true);

    /// <summary>
    /// Queues a buffer the caller gives up, without the defensive copy. See
    /// <see cref="IOwnedSendSocket"/>.
    /// </summary>
    AsyncReply<bool> IOwnedSendSocket.SendOwnedAsync(byte[] message)
        => QueueAsync(message, 0, message?.Length ?? 0, copy: false);

    AsyncReply<bool> QueueAsync(byte[] message, int offset, int length, bool copy)
    {
        var rt = new AsyncReply<bool>();

        if (message == null)
            throw new ArgumentNullException(nameof(message));

        ValidateRange(message, offset, length);

        if (length == 0)
        {
            rt.Trigger(true);
            return rt;
        }

        if (destroyed || state != SocketState.Established)
        {
            rt.Trigger(false);
            return rt;
        }

        List<SendReplyCompletion> completions = null;
        Exception sendError = null;

        lock (sendLock)
        {
            if (destroyed || state != SocketState.Established)
            {
                rt.Trigger(false);
                return rt;
            }

            try
            {
                EnsureSendCapacity_NoLock(length);
            }
            catch (Exception ex)
            {
                rt.TriggerError(ex);
                return rt;
            }

            var queued = message;
            var queuedOffset = offset;

            if (copy)
            {
                queued = new byte[length];
                queuedOffset = 0;
                Buffer.BlockCopy(message, offset, queued, 0, length);
            }

            sendQueue.Enqueue(new PendingSend
            {
                Buffer = queued,
                Offset = queuedOffset,
                Count = length,
                Reply = rt
            });
            Interlocked.Add(ref pendingSendBytes, length);

            TryStartNextSend_NoLock(ref completions, ref sendError);
        }

        FinishSendWork(completions, sendError);

        return rt;
    }

    public ISocket Accept()
    {
        while (true)
        {
            Socket s;

            try
            {
                s = sock.Accept();
            }
            catch (SocketException ex) when (IsConnectionAcceptError(ex.SocketErrorCode))
            {
                // One connection failed, or there is no room for one right now. The listener
                // is as good as it was, and a peer must not be able to end it this way.
                PauseAfterAcceptError(ex.SocketErrorCode);
                continue;
            }
            catch
            {
                state = SocketState.Closed;
                return null;
            }

            try
            {
                return new TcpSocket(s);
            }
            catch
            {
                // The peer left before its socket was set up.
                try { s.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// Whether an error of Accept concerns the connection being accepted, or a shortage that
    /// passes, and not the listening socket.
    /// </summary>
    internal static bool IsConnectionAcceptError(SocketError error)
    {
        switch (error)
        {
            case SocketError.ConnectionAborted:
            case SocketError.ConnectionReset:
            case SocketError.TimedOut:
            case SocketError.HostUnreachable:
            case SocketError.NetworkUnreachable:
            case SocketError.NetworkDown:
            case SocketError.TooManyOpenSockets:
            case SocketError.NoBufferSpaceAvailable:
                return true;
            default:
                return false;
        }
    }

    /// <summary>Waits when Accept failed for want of handles or buffers, so that it is not retried in a tight loop.</summary>
    internal static void PauseAfterAcceptError(SocketError error)
    {
        if (error == SocketError.TooManyOpenSockets || error == SocketError.NoBufferSpaceAvailable)
            Thread.Sleep(50);
    }

    public async AsyncReply<ISocket> AcceptAsync()
    {
        try
        {
            var s = await Task<Socket>.Factory.FromAsync(sock.BeginAccept, sock.EndAccept, null);
            return new TcpSocket(s);
        }
        catch
        {
            state = SocketState.Closed;
            return null;
        }
    }

    public void Hold()
    {
        lock (sendLock)
            held = true;
    }

    public void Unhold()
    {
        List<SendReplyCompletion> completions = null;
        Exception sendError = null;

        lock (sendLock)
        {
            held = false;
            TryStartNextSend_NoLock(ref completions, ref sendError);
        }

        FinishSendWork(completions, sendError);
    }

    public void Close()
    {
        SafeClose(null, true);
    }

    public void Destroy()
    {
        if (destroyed)
            return;

        destroyed = true;
        SafeClose(null, true);

        try
        {
            if (receiveArgs != null)
            {
                receiveArgs.Completed -= IOCompleted;
                receiveArgs.Dispose();
                receiveArgs = null;
            }
        }
        catch { }

        try
        {
            if (sendArgs != null)
            {
                sendArgs.Completed -= IOCompleted;
                sendArgs.Dispose();
                sendArgs = null;
            }
        }
        catch { }

        OnDestroy?.Invoke(this);
        OnDestroy = null;
    }

    private void StartReceiveLoop()
    {
        if (receiveArgs != null)
            return;

        receiveArgs = new SocketAsyncEventArgs();
        receiveArgs.SetBuffer(receiveBuffer, 0, receiveBuffer.Length);
        receiveArgs.UserToken = sock;
        receiveArgs.Completed += IOCompleted;

        StartReceive();
    }

    private void StartReceive()
    {
        var receivingSocket = sock;

        try
        {
            if (destroyed || state != SocketState.Established)
                return;

            // A read that ends at once is handled here, in a loop: a peer that always has more to
            // say would otherwise take a step deeper into the stack with each read.
            while (!receivingSocket.ReceiveAsync(receiveArgs))
            {
                if (!ProcessReceive(receiveArgs) || destroyed || state != SocketState.Established)
                    return;
            }
        }
        catch (Exception ex)
        {
            SafeClose(ex, true, receivingSocket);
        }
    }

    private void IOCompleted(object sender, SocketAsyncEventArgs e)
    {
        if (!ReferenceEquals(e.UserToken, sock))
            return;

        switch (e.LastOperation)
        {
            case SocketAsyncOperation.Receive:
                if (ProcessReceive(e))
                    StartReceive();
                break;

            case SocketAsyncOperation.Send:
                ProcessSend(e);
                break;
        }
    }

    /// <summary>Hands over what a read gave; false when the socket was closed instead.</summary>
    private bool ProcessReceive(SocketAsyncEventArgs e)
    {
        try
        {
            if (e.SocketError != SocketError.Success)
            {
                SafeClose(new SocketException((int)e.SocketError), true, e.UserToken as Socket);
                return false;
            }

            if (e.BytesTransferred <= 0)
            {
                SafeClose(null, true, e.UserToken as Socket);
                return false;
            }

            Interlocked.Add(ref bytesReceived, e.BytesTransferred);
            receiveNetworkBuffer.Write(e.Buffer, (uint)e.Offset, (uint)e.BytesTransferred);
            Receiver?.NetworkReceive(this, receiveNetworkBuffer);
            return true;
        }
        catch (Exception ex)
        {
            SafeClose(ex, true, e.UserToken as Socket);
            return false;
        }
    }

    private void TryStartNextSend_NoLock(
        ref List<SendReplyCompletion> completions,
        ref Exception sendError)
    {
        if (held || destroyed || state != SocketState.Established || sendInProgress)
            return;

        sendInProgress = true;
        PumpSendQueue_NoLock(ref completions, ref sendError);
    }

    private void PumpSendQueue_NoLock(
        ref List<SendReplyCompletion> completions,
        ref Exception sendError)
    {
        while (true)
        {
            if (held || destroyed || state != SocketState.Established)
            {
                sendInProgress = false;
                return;
            }

            if (currentSend == null)
            {
                if (sendQueue.Count == 0)
                {
                    sendInProgress = false;
                    return;
                }

                currentSend = sendQueue.Dequeue();
            }

            if (sendArgs == null)
            {
                sendArgs = new SocketAsyncEventArgs();
                sendArgs.UserToken = sock;
                sendArgs.Completed += IOCompleted;
            }

            sendArgs.SetBuffer(currentSend.Buffer, currentSend.Offset,
                Math.Min(currentSend.Count, MaximumWrite));

            bool pending;
            try
            {
                pending = sock.SendAsync(sendArgs);
            }
            catch (Exception ex)
            {
                var reply = currentSend?.Reply;
                currentSend = null;
                sendInProgress = false;
                QueueSendCompletion(ref completions, reply, false, ex);
                FailPendingSends_NoLock(ex, ref completions);
                sendError = ex;
                return;
            }

            if (pending)
            {
                return;
            }

            if (!ProcessSendCompletion_NoLock(
                    sendArgs,
                    ref completions,
                    ref sendError))
                return;
        }
    }

    private void ProcessSend(SocketAsyncEventArgs e)
    {
        List<SendReplyCompletion> completions = null;
        Exception sendError = null;

        lock (sendLock)
        {
            if (ProcessSendCompletion_NoLock(
                    e,
                    ref completions,
                    ref sendError))
                PumpSendQueue_NoLock(ref completions, ref sendError);
        }

        FinishSendWork(completions, sendError);
    }

    private bool ProcessSendCompletion_NoLock(
        SocketAsyncEventArgs e,
        ref List<SendReplyCompletion> completions,
        ref Exception sendError)
    {
        try
        {
            if (currentSend == null)
            {
                sendInProgress = false;
                return false;
            }

            if (e.SocketError != SocketError.Success)
            {
                var ex = new SocketException((int)e.SocketError);
                QueueSendCompletion(ref completions, currentSend.Reply, false, ex);
                currentSend = null;
                sendInProgress = false;
                FailPendingSends_NoLock(ex, ref completions);
                sendError = ex;
                return false;
            }

            if (e.BytesTransferred <= 0)
            {
                var ex = new SocketException((int)SocketError.ConnectionReset);
                QueueSendCompletion(ref completions, currentSend.Reply, false, ex);
                currentSend = null;
                sendInProgress = false;
                FailPendingSends_NoLock(ex, ref completions);
                sendError = ex;
                return false;
            }

            Interlocked.Add(ref bytesSent, e.BytesTransferred);
            Interlocked.Add(ref writtenBytes, e.BytesTransferred);
            Interlocked.Add(ref pendingSendBytes, -e.BytesTransferred);

            currentSend.Offset += e.BytesTransferred;
            currentSend.Count -= e.BytesTransferred;

            if (currentSend.Count > 0)
            {
                return true;
            }

            QueueSendCompletion(ref completions, currentSend.Reply, true, null);
            currentSend = null;
            return true;
        }
        catch (Exception ex)
        {
            QueueSendCompletion(ref completions, currentSend?.Reply, false, ex);
            currentSend = null;
            sendInProgress = false;
            FailPendingSends_NoLock(ex, ref completions);
            sendError = ex;
            return false;
        }
    }

    private void FailPendingSends_NoLock(
        Exception ex,
        ref List<SendReplyCompletion> completions)
    {
        while (sendQueue.Count > 0)
        {
            var item = sendQueue.Dequeue();
            QueueSendCompletion(ref completions, item.Reply, false, ex);
        }

        Interlocked.Exchange(ref pendingSendBytes, 0);
    }

    private bool CloseDueToSendError(Exception ex)
    {
        bool notify = false;

        lock (stateLock)
        {
            if (state == SocketState.Closed)
                return false;

            state = SocketState.Closed;
            notify = !closeNotified;
            closeNotified = true;
        }

        try { sock.Shutdown(SocketShutdown.Both); } catch { }
        try { sock.Close(); } catch { }
        try { sock.Dispose(); } catch { }

        Global.Log(ex);

        return notify;
    }

    private void FinishSendWork(
        List<SendReplyCompletion> completions,
        Exception sendError)
    {
        var notify = sendError != null && CloseDueToSendError(sendError);

        CompleteSendReplies(completions);

        if (notify)
        {
            try { Receiver?.NetworkClose(this); }
            catch (Exception e) { Global.Log(e); }
        }
    }

    private static void QueueSendCompletion(
        ref List<SendReplyCompletion> completions,
        AsyncReply<bool> reply,
        bool result,
        Exception error)
    {
        if (reply == null)
            return;

        completions ??= new List<SendReplyCompletion>();
        completions.Add(new SendReplyCompletion(reply, result, error));
    }

    private static void CompleteSendReplies(List<SendReplyCompletion> completions)
    {
        if (completions == null)
            return;

        foreach (var completion in completions)
        {
            try
            {
                if (completion.Error != null)
                    completion.Reply.TriggerError(completion.Error);
                else
                    completion.Reply.Trigger(completion.Result);
            }
            catch (Exception ex)
            {
                Global.Log(ex);
            }
        }
    }

    private void SafeClose(Exception ex, bool notifyReceiver, Socket expectedSocket = null)
    {
        bool notify = false;
        List<SendReplyCompletion> completions = null;
        Socket socketToClose;

        lock (stateLock)
        {
            if (expectedSocket != null && !ReferenceEquals(sock, expectedSocket))
                return;

            if (state == SocketState.Closed)
                return;

            state = SocketState.Closed;
            notify = notifyReceiver && !closeNotified;
            closeNotified = true;
            socketToClose = sock;
        }

        lock (sendLock)
        {
            sendInProgress = false;

            if (ex != null)
            {
                QueueSendCompletion(ref completions, currentSend?.Reply, false, ex);
                currentSend = null;
                FailPendingSends_NoLock(ex, ref completions);
            }
            else
            {
                QueueSendCompletion(ref completions, currentSend?.Reply, false, null);
                currentSend = null;
                while (sendQueue.Count > 0)
                {
                    var item = sendQueue.Dequeue();
                    QueueSendCompletion(ref completions, item.Reply, false, null);
                }
            }

            Interlocked.Exchange(ref pendingSendBytes, 0);
        }

        try { socketToClose.Shutdown(SocketShutdown.Both); } catch { }
        try { socketToClose.Close(); } catch { }
        try { socketToClose.Dispose(); } catch { }

        CompleteSendReplies(completions);

        if (ex != null)
            Global.Log(ex);

        if (notify)
        {
            try { Receiver?.NetworkClose(this); }
            catch (Exception e) { Global.Log(e); }
        }
    }

    /// <summary>
    /// Esiur 2 allowed callers to invoke Connect after Close. Recreate all
    /// per-connection state so that existing clients retain that behavior.
    /// </summary>
    private void ResetForReconnect_NoLock()
    {
        DisposeEventArgs(ref receiveArgs);
        DisposeEventArgs(ref sendArgs);

        sock = CreateSocket();
        receiveBuffer = new byte[Math.Max(sock.ReceiveBufferSize, 8192)];
        receiveNetworkBuffer = new NetworkBuffer();
        began = false;
        held = false;
        closeNotified = false;
    }

    private void DisposeEventArgs(ref SocketAsyncEventArgs args)
    {
        if (args == null)
            return;

        try
        {
            args.Completed -= IOCompleted;
            args.Dispose();
        }
        catch { }

        args = null;
    }

    private static void ValidateRange(byte[] message, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > message.Length - length)
            throw new ArgumentOutOfRangeException();
    }

    private void EnsureSendCapacity_NoLock(int length)
    {
        var limit = Interlocked.Read(ref maximumPendingSendBytes);
        var pending = Interlocked.Read(ref pendingSendBytes);

        if (length > limit - pending)
        {
            throw new InvalidOperationException(
                $"The socket send queue exceeded its {limit}-byte limit.");
        }
    }
}
