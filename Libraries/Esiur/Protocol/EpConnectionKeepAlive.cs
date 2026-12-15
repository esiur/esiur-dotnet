#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using Esiur.Core;
using Esiur.Data;
using Esiur.Misc;
using Esiur.Net.Packets;
using Esiur.Net.Sockets;

namespace Esiur.Protocol;

// Finding a connection that died without closing (docs/connection-state.md, "Keep-alive").
partial class EpConnection
{
    KeepAliveMonitor? _keepAlive;
    uint _keepAliveInterval = 30;
    uint _keepAliveTime = 30;

    /// <summary>
    /// Seconds from an answer of the node to the next <c>KeepAlive</c> a client sends it. 30;
    /// 0 turns keep-alive off. A change takes effect at once.
    /// </summary>
    public uint KeepAliveInterval
    {
        get => _keepAliveInterval;
        set
        {
            _keepAliveInterval = value;
            KeepAliveChanged();
        }
    }

    /// <summary>
    /// Seconds without any sign of the node, after a <c>KeepAlive</c>, for which a client takes the
    /// connection for lost. 30; 0 turns keep-alive off. Make it longer than any synchronous function
    /// of the node runs: the node answers nothing on the connection meanwhile.
    /// </summary>
    public uint KeepAliveTime
    {
        get => _keepAliveTime;
        set
        {
            _keepAliveTime = value;
            KeepAliveChanged();
        }
    }

    void KeepAliveChanged()
    {
        lock (_authenticationLifecycleLock)
        {
            // A session that is not ready yet starts with the new values.
            if (!_authenticated || Status != EpConnectionStatus.Connected)
                return;

            if (KeepAliveInterval == 0 || KeepAliveTime == 0)
                StopKeepAlive();
            else if (Volatile.Read(ref _keepAlive) is { } running)
                running.Reschedule();
            else
                StartKeepAlive();
        }
    }

    /// <summary>
    /// Starts asking the node for a sign of life, from the end of the handshake. Only a client
    /// does, and only of a node that lists the feature; no other connection has a timer.
    /// Called under <c>_authenticationLifecycleLock</c>, for the session that just became ready.
    /// </summary>
    void StartKeepAlive()
    {
        if (_authDirection != Esiur.Security.Authority.AuthenticationDirection.Initiator
            || Server != null
            || KeepAliveInterval == 0
            || KeepAliveTime == 0
            || !Supports(EpFeature.KeepAlive))
            return;

        var monitor = new KeepAliveMonitor(this);
        Interlocked.Exchange(ref _keepAlive, monitor)?.Stop();
        monitor.Start();
    }

    void StopKeepAlive() => Interlocked.Exchange(ref _keepAlive, null)?.Stop();

    /// <summary>Whether this connection has a keep-alive timer now. For tests.</summary>
    internal bool KeepAliveRunning => Volatile.Read(ref _keepAlive) != null;

    /// <summary>Nothing came from the node: the session is over, as when the transport closes.</summary>
    void KeepAliveLost(KeepAliveMonitor monitor, double silentFor)
    {
        // A session that ended meanwhile, or was replaced, is not this one's to end.
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _keepAlive, null, monitor), monitor))
            return;

        Global.Log("EpConnection:KeepAlive", LogType.Warning,
            $"Nothing came from `{_hostname}:{_port}` for {silentFor / 1000:0.#} s; the connection is taken for lost.");

        Abandon(graceful: false);
    }

    /// <summary>
    /// Asks at an interval and reports the node lost when nothing at all arrives for a time.
    /// Three things keep it from taking a live connection for a dead one. Everything received
    /// counts, and so does the socket writing out what was queued before the request, since a long
    /// transfer delays the answer. While this side handles what it received, it reads nothing, so
    /// that time is not the node's silence. And a deadline that fires late (the machine slept, or
    /// the process was starved) says nothing about the node, which is asked again.
    /// </summary>
    sealed class KeepAliveMonitor
    {
        /// <summary>A deadline that fires this much after its time was held back.</summary>
        const double LateMilliseconds = 2_000;

        readonly EpConnection connection;
        readonly Timer timer;
        // Held for the fields below only, never while a request is sent or the connection is ended.
        readonly object gate = new object();

        bool stopped;
        bool asking;
        // Grows with every request: an answer to an earlier one changes nothing.
        long round;
        double heardAt;
        double dueAt;
        double? sentAt;
        long writtenBefore;
        long unsentBefore;

        internal KeepAliveMonitor(EpConnection connection)
        {
            this.connection = connection;
            // A pool timer: it keeps no process running.
            timer = new Timer(_ => Fire());
        }

        internal void Start()
        {
            lock (gate)
                WaitForNext();
        }

        /// <summary>Counts the interval, or the time left for an answer, anew.</summary>
        internal void Reschedule()
        {
            lock (gate)
            {
                if (asking)
                    Arm(connection.KeepAliveTime * 1000.0);
                else
                    WaitForNext();
            }
        }

        internal void Stop()
        {
            lock (gate)
            {
                stopped = true;
                timer.Dispose();
            }
        }

        void WaitForNext()
        {
            asking = false;
            Arm(connection.KeepAliveInterval * 1000.0);
        }

        void Arm(double milliseconds)
        {
            if (stopped)
                return;

            milliseconds = Math.Min(Math.Max(milliseconds, 1), int.MaxValue);
            dueAt = CallDeadline.Now + milliseconds;
            timer.Change((long)Math.Ceiling(milliseconds), Timeout.Infinite);
        }

        void Fire()
        {
            double? lost = null;
            long asked = 0;
            uint interval = 0;

            lock (gate)
            {
                if (stopped)
                    return;

                if (!asking || !Judge(out lost))
                {
                    if (lost == null)
                        asked = BeginRound(out interval);
                }

                if (lost != null)
                {
                    stopped = true;
                    timer.Dispose();
                }
            }

            if (lost != null)
                connection.KeepAliveLost(this, lost.Value);
            else if (asked != 0)
                Ask(asked, interval);
        }

        /// <summary>
        /// Looks at a deadline that passed: <c>true</c> when it was moved, as the node gave a sign
        /// of life; otherwise the node is to be asked again, or is <paramref name="lost"/>.
        /// </summary>
        bool Judge(out double? lost)
        {
            lost = null;

            var now = CallDeadline.Now;
            var time = connection.KeepAliveTime * 1000.0;

            // Being turned off now.
            if (time <= 0)
                return true;

            heardAt = Math.Max(heardAt, connection.LastReceivedAt);
            if (connection.IsReceiving || WroteBacklog())
                heardAt = now;

            var silentFor = now - heardAt;

            // A timer may fire a fraction of a millisecond early.
            if (silentFor < time - 1)
            {
                Arm(time - silentFor);
                return true;
            }

            if (now - dueAt <= LateMilliseconds)
                lost = silentFor;

            return false;
        }

        long BeginRound(out uint interval)
        {
            var now = CallDeadline.Now;
            interval = sentAt == null ? 0 : (uint)Math.Min(uint.MaxValue, now - sentAt.Value);
            sentAt = now;
            heardAt = now;
            asking = true;
            NoteProgress();
            Arm(connection.KeepAliveTime * 1000.0);
            return ++round;
        }

        void Ask(long asked, uint interval)
        {
            try
            {
                connection.SendRequest(EpPacketRequest.KeepAlive, DateTime.UtcNow, interval)
                    .Then(reply =>
                    {
                        if (reply is object[] { Length: > 1 } items)
                            try { connection.Jitter = Convert.ToUInt32(items[1]); } catch { }
                        Answered(asked);
                    })
                    // An error is an answer too. One that fails because the connection closes
                    // finds this stopped.
                    .Error(_ => Answered(asked));
            }
            catch (Exception ex)
            {
                // Not sent: the deadline decides.
                Global.Log("EpConnection:KeepAlive", LogType.Debug, ex.Message);
            }
        }

        void Answered(long asked)
        {
            lock (gate)
                if (!stopped && asking && asked == round)
                    WaitForNext();
        }

        void NoteProgress()
        {
            var socket = connection.Socket as IBoundedSendSocket;
            writtenBefore = socket?.WrittenBytes ?? 0;
            unsentBefore = socket?.PendingSendBytes ?? 0;
        }

        /// <summary>
        /// Whether the socket wrote some of what was queued at the last look. Only a queue counts:
        /// the operating system takes small packets for a dead peer as readily as for a live one,
        /// until its buffer is full.
        /// </summary>
        bool WroteBacklog()
        {
            var queued = unsentBefore > 0;
            var written = writtenBefore;
            NoteProgress();
            return queued && writtenBefore > written;
        }
    }
}
