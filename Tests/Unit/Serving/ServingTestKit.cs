using System.Net;
using System.Threading.Channels;
using Esiur.Core;
using Esiur.Net;
using Esiur.Net.Sockets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Serving;

namespace Esiur.Tests.Unit.Serving;

/// <summary>A clock and timers that move only when a test moves them (docs/serving.md, "Tests").</summary>
internal sealed class ManualTime : TimeProvider
{
    readonly object gate = new();
    readonly List<ManualTimer> timers = new();
    long now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (gate)
            return now;
    }

    public override DateTimeOffset GetUtcNow()
        => new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock on, firing every timer that falls due on the way, in order.</summary>
    public void Advance(TimeSpan by)
    {
        long target;
        lock (gate)
            target = now + by.Ticks;

        while (true)
        {
            ManualTimer? next = null;

            lock (gate)
            {
                foreach (var timer in timers)
                    if (timer.DueAt is { } due && due <= target && (next == null || due < next.DueAt))
                        next = timer;

                if (next == null)
                {
                    now = target;
                    return;
                }

                now = Math.Max(now, next.DueAt!.Value);
                next.DueAt = next.Period > TimeSpan.Zero ? now + next.Period.Ticks : null;
            }

            next.Fire();
        }
    }

    /// <summary>Timers that would fire.</summary>
    public int Armed
    {
        get
        {
            lock (gate)
                return timers.Count(x => x.DueAt != null);
        }
    }

    internal sealed class ManualTimer : ITimer
    {
        readonly ManualTime owner;
        readonly TimerCallback callback;
        readonly object? state;

        internal long? DueAt;
        internal TimeSpan Period;

        internal ManualTimer(ManualTime owner, TimerCallback callback, object? state)
        {
            this.owner = owner;
            this.callback = callback;
            this.state = state;
            lock (owner.gate)
                owner.timers.Add(this);
        }

        internal void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.now + dueTime.Ticks;
                Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
            }

            return true;
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                DueAt = null;
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// A model whose batches wait until the test lets them finish. It records each batch and the token
/// it was given; by default a result is ten times its input.
/// </summary>
internal sealed class HeldModel
{
    internal sealed record Run(int[] Inputs, CancellationToken Token, TaskCompletionSource<IReadOnlyList<int>> Release)
    {
        public void Complete() => Release.TrySetResult(Inputs.Select(x => x * 10).ToArray());
    }

    readonly Channel<Run> started = Channel.CreateUnbounded<Run>();

    public readonly List<int[]> Batches = new();

    public async Task<IReadOnlyList<int>> Invoke(IReadOnlyList<int> inputs, CancellationToken token)
    {
        var run = new Run(inputs.ToArray(), token,
            new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously));

        lock (Batches)
            Batches.Add(run.Inputs);

        started.Writer.TryWrite(run);
        return await run.Release.Task;
    }

    /// <summary>The next batch the model is given.</summary>
    public async Task<Run> Next()
        => await started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>Whether a batch has started that <see cref="Next"/> has not taken; waits a little first.</summary>
    public async Task<bool> Started()
    {
        await Task.Delay(60);
        return started.Reader.TryPeek(out _);
    }

    public Batcher<int, int> Batcher(BatcherOptions options, ManualTime time)
    {
        options.TimeProvider = time;
        return new Batcher<int, int>(Invoke, options);
    }
}

/// <summary>A socket that only knows whether it is open, for a connection that serves no one.</summary>
internal sealed class FakeSocket : ISocket
{
    public event DestroyedEvent? OnDestroy;

    public SocketState State { get; set; } = SocketState.Established;
    public INetworkReceiver<ISocket> Receiver { get; set; } = null!;
    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 1);
    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 2);

    /// <summary>Closing does not tell the connection, as when its close is missed.</summary>
    public bool Silent { get; set; }

    public AsyncReply<bool> SendAsync(byte[] message, int offset, int length) => new(true);
    public void Send(byte[] message) { }
    public void Send(byte[] message, int offset, int length) { }

    public void Close()
    {
        if (State == SocketState.Closed)
            return;

        State = SocketState.Closed;
        if (!Silent)
            Receiver?.NetworkClose(this);
    }

    public AsyncReply<bool> Connect(string hostname, ushort port) => new(true);
    public bool Begin() => true;
    public AsyncReply<bool> BeginAsync() => new(true);
    public AsyncReply<ISocket> AcceptAsync() => new((ISocket)null!);
    public ISocket Accept() => null!;
    public void Hold() { }
    public void Unhold() { }

    public void Destroy()
    {
        Close();
        OnDestroy?.Invoke(this);
        OnDestroy = null;
    }
}

/// <summary>A call as a node serves it: an invocation context with a deadline and a connection.</summary>
internal sealed class ServedCallFixture
{
    static uint ids;

    public readonly FakeSocket Socket = new();
    public readonly EpConnection Connection = new();
    public readonly ServedDeadline Deadline = new(CallDeadline.Now, _ => { });
    public readonly InvocationContext Context;

    public ServedCallFixture(EpConnection? connection = null)
    {
        if (connection != null)
        {
            Connection = connection;
        }
        else
        {
            Connection.Assign(Socket);
        }

        Context = new InvocationContext(Connection, Interlocked.Increment(ref ids));
        Context.BindDeadline(Deadline);
    }
}
