#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Esiur.Core;
using Esiur.Data;
using Esiur.Misc;

namespace Esiur.Protocol;

/// <summary>The clock and the error of the deadlines of calls (docs/call-deadline.md), the same on both sides.</summary>
internal static class CallDeadline
{
    /// <summary>The largest <c>Deadline</c>: the longest timer JavaScript has.</summary>
    internal const int Maximum = int.MaxValue;

    /// <summary>Milliseconds of a clock that never goes back.</summary>
    internal static double Now => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);

    /// <summary>The error of a call whose request carried <paramref name="milliseconds"/> as its <c>Deadline</c>.</summary>
    internal static AsyncException Exceeded(int milliseconds)
        => new AsyncException(ErrorType.Management, (ushort)ExceptionCode.DeadlineExceeded,
            LeaseErrors.DeadlineExceeded(milliseconds));

    /// <summary>
    /// The deadline of <see cref="EpCallOptions"/> as a request carries it, null for none, which
    /// an infinite one is too; a fraction of a millisecond is dropped.
    /// </summary>
    /// <exception cref="AsyncException">
    /// <c>DeadlineExceeded</c> for one that has passed, <c>ParseError</c> for one above the largest.
    /// </exception>
    internal static int? MillisecondsOf(TimeSpan? deadline)
    {
        if (deadline == null || deadline == Timeout.InfiniteTimeSpan)
            return null;

        var ticks = deadline.Value.Ticks;

        if (ticks > (long)Maximum * TimeSpan.TicksPerMillisecond)
            throw new AsyncException(ErrorType.Management, (ushort)ExceptionCode.ParseError, LeaseErrors.Deadline);

        if (ticks < TimeSpan.TicksPerMillisecond)
            throw Exceeded(0);

        return (int)(ticks / TimeSpan.TicksPerMillisecond);
    }
}

/// <summary>
/// Runs a callback once <see cref="CallDeadline.Now"/> reaches a time, never before: a timer may
/// fire early by a fraction of a millisecond.
/// </summary>
internal sealed class DeadlineTimer
{
    readonly Timer timer;
    readonly double endsAt;
    readonly Action callback;
    int stopped;

    DeadlineTimer(double endsAt, Action callback)
    {
        this.endsAt = endsAt;
        this.callback = callback;
        // Made without a state, a timer is its own, and stays alive until it is disposed.
        timer = new Timer(_ => Fire());
    }

    internal static DeadlineTimer Start(double endsAt, Action callback)
    {
        var started = new DeadlineTimer(endsAt, callback);
        started.Arm();
        return started;
    }

    void Arm()
    {
        var left = Math.Min(Math.Max(Math.Ceiling(endsAt - CallDeadline.Now), 0), CallDeadline.Maximum);

        try
        {
            timer.Change((long)left, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // Stopped meanwhile.
        }
    }

    void Fire()
    {
        if (Volatile.Read(ref stopped) == 1)
            return;

        if (CallDeadline.Now < endsAt)
        {
            Arm();
            return;
        }

        Stop();

        try
        {
            callback();
        }
        catch (Exception ex)
        {
            Global.Log(ex);
        }
    }

    internal void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) == 0)
            timer.Dispose();
    }
}

/// <summary>
/// The deadline of one call this node serves (docs/call-deadline.md, "Node"), made as the request
/// is read off the connection. It does nothing until the request turns out to carry a deadline.
/// The result of the call and its deadline both claim the answer here, so one of them gives it.
/// </summary>
internal sealed class ServedDeadline
{
    const int Open = 0;
    const int HasPassed = 1;
    const int HasEnded = 2;

    readonly object sync = new object();
    // Held while something is sent for the call before its end, deadline or none, and while the
    // deadline ends it, so that what is sent before the end is sent before the answer.
    readonly object sending = new object();
    readonly double arrivedAt;
    readonly Action<int> answer;
    int state;
    int milliseconds;
    volatile bool set;
    DeadlineTimer? timer;
    List<Action>? whenPassed = new List<Action>();

    /// <param name="arrivedAt">When the request was read off the connection, by <see cref="CallDeadline.Now"/>.</param>
    /// <param name="answer">Answers the call with <c>DeadlineExceeded</c>; run at most once.</param>
    internal ServedDeadline(double arrivedAt, Action<int> answer)
    {
        this.arrivedAt = arrivedAt;
        this.answer = answer;
    }

    /// <summary>The request carries this <c>Deadline</c>.</summary>
    internal void Start(int milliseconds)
    {
        this.milliseconds = milliseconds;
        set = true;

        if (Left <= 0)
        {
            Pass();
            return;
        }

        lock (sync)
            timer = DeadlineTimer.Start(arrivedAt + milliseconds, Pass);
    }

    /// <summary>Whether the call has a deadline.</summary>
    internal bool IsSet => set;

    /// <summary>Whether the deadline ended the call, which is then answered.</summary>
    internal bool Passed => Volatile.Read(ref state) == HasPassed;

    double Left => arrivedAt + milliseconds - CallDeadline.Now;

    /// <summary>What is left of the deadline, zero once it has passed; null for a call without one.</summary>
    internal TimeSpan? TimeLeft
        => set ? TimeSpan.FromTicks((long)(Math.Max(Left, 0) * TimeSpan.TicksPerMillisecond)) : (TimeSpan?)null;

    /// <summary>
    /// Whether the deadline has passed, by the clock: a timer that is late does not let a late
    /// result through. The call is ended here if it is due.
    /// </summary>
    internal bool Check()
    {
        if (set && Volatile.Read(ref state) == Open && Left <= 0)
            Pass();

        return Passed;
    }

    /// <summary>
    /// Ends the call another way: whoever asks may answer it, and the deadline does not any more.
    /// False when the deadline has passed, and the call is answered. Asking twice is allowed.
    /// </summary>
    internal bool TryEnd()
    {
        if (!set)
            return true;

        if (Check())
            return false;

        if (Interlocked.CompareExchange(ref state, HasEnded, Open) == HasPassed)
            return false;

        Release();
        return true;
    }

    /// <summary>The call has ended another way: what the deadline would have told is let go with it.</summary>
    void Release()
    {
        StopTimer();
        lock (sync)
            whenPassed?.Clear();
    }

    /// <summary>
    /// What is sent for the call is its ending reply: its deadline does not answer it any more,
    /// though it may have passed meanwhile. Within <see cref="SendPart"/>, before the reply is sent;
    /// false when the deadline has answered already.
    /// </summary>
    internal bool Answered()
    {
        if (!set)
            return true;

        var was = Interlocked.CompareExchange(ref state, HasEnded, Open);
        if (was == Open)
            Release();

        return was != HasPassed;
    }

    /// <summary>The deadline: the call is answered, then everything that works for it is told.</summary>
    internal void Pass()
    {
        lock (sending)
        {
            if (Interlocked.CompareExchange(ref state, HasPassed, Open) != Open)
                return;

            StopTimer();
            Run(() => answer(milliseconds));
        }

        Action[] told;
        lock (sync)
        {
            told = whenPassed!.ToArray();
            whenPassed = null;
        }

        foreach (var action in told)
            Run(action);
    }

    /// <summary>
    /// Sends an item, progress or a warning of the call, one at a time; false, and nothing is
    /// sent, when its deadline has answered it: nothing follows the ending reply.
    /// </summary>
    internal bool SendPart(Action send)
    {
        lock (sending)
        {
            if (Passed)
                return false;

            send();
            return true;
        }
    }

    /// <summary>Runs <paramref name="action"/> at the deadline, after the answer; at once when it has passed.</summary>
    internal void WhenPassed(Action action)
    {
        if (!set)
            return;

        lock (sync)
        {
            if (whenPassed != null)
            {
                if (Volatile.Read(ref state) != HasEnded)
                    whenPassed.Add(action);
                return;
            }
        }

        Run(action);
    }

    void StopTimer()
    {
        lock (sync)
            timer?.Stop();
    }

    static void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Global.Log(ex);
        }
    }
}
