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

    /// <summary>The error of a call its caller cancelled (docs/call-deadline.md, "Cancel").</summary>
    internal static AsyncException Cancelled()
        => new AsyncException(ErrorType.Management, (ushort)ExceptionCode.Cancelled, LeaseErrors.Cancelled);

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
/// is read off the connection. Its timer does nothing until the request turns out to carry a
/// deadline. It is also what ends the call when its caller cancels it (<see cref="Cancel"/>,
/// docs/call-deadline.md, "Cancel"): a deadline and a cancel end a call the same way, once, each
/// with its own error. The result of the call and its end both claim the answer here, so one of
/// them gives it.
/// </summary>
internal sealed class ServedDeadline
{
    const int Open = 0;
    // Ended by its deadline or by a cancel, and answered so.
    const int HasPassed = 1;
    const int HasEnded = 2;

    readonly object sync = new object();
    // Held while something is sent for the call before its end, deadline or none, and while the
    // deadline or a cancel ends it, so that what is sent before the end is sent before the answer.
    readonly object sending = new object();
    readonly double arrivedAt;
    readonly Action<AsyncException> answer;
    readonly Action? done;
    int state;
    int milliseconds;
    int doneRan;
    volatile bool set;
    // Set only under the lock of sending, with the change to HasPassed.
    volatile bool cancelled;
    DeadlineTimer? timer;
    List<Action>? whenPassed = new List<Action>();

    /// <param name="arrivedAt">When the request was read off the connection, by <see cref="CallDeadline.Now"/>.</param>
    /// <param name="answer">
    /// Answers the call with the error that ended it: <c>DeadlineExceeded</c>, with the
    /// <c>Deadline</c> the request carried, or <c>Cancelled</c>; run at most once.
    /// </param>
    /// <param name="done">
    /// Runs once the call is answered or ended, whichever way: it is no longer in progress and
    /// cannot be cancelled any more.
    /// </param>
    internal ServedDeadline(double arrivedAt, Action<AsyncException> answer, Action? done = null)
    {
        this.arrivedAt = arrivedAt;
        this.answer = answer;
        this.done = done;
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
        {
            // Cancelled meanwhile: there is nothing left to time.
            if (Volatile.Read(ref state) != Open)
                return;

            timer = DeadlineTimer.Start(arrivedAt + milliseconds, Pass);
        }
    }

    /// <summary>Whether the call has a deadline.</summary>
    internal bool IsSet => set;

    /// <summary>Whether the deadline or a cancel ended the call, which is then answered.</summary>
    internal bool Passed => Volatile.Read(ref state) == HasPassed;

    /// <summary>Whether a cancel, not the deadline, ended the call.</summary>
    internal bool Cancelled => Passed && cancelled;

    /// <summary>The target of the call, once it is known: what the managers of a cancel are asked about.</summary>
    internal (Esiur.Resource.IResource? Resource, Esiur.Data.Types.MemberDef? Member) Target { get; set; }

    double Left => arrivedAt + milliseconds - CallDeadline.Now;

    /// <summary>What is left of the deadline, zero once it has passed; null for a call without one.</summary>
    internal TimeSpan? TimeLeft
        => set ? TimeSpan.FromTicks((long)(Math.Max(Left, 0) * TimeSpan.TicksPerMillisecond)) : (TimeSpan?)null;

    /// <summary>
    /// Whether the deadline has passed, by the clock, or a cancel ended the call: a timer that is
    /// late does not let a late result through. The call is ended here if its deadline is due.
    /// </summary>
    internal bool Check()
    {
        if (set && Volatile.Read(ref state) == Open && Left <= 0)
            Pass();

        return Passed;
    }

    /// <summary>
    /// Ends the call another way: whoever asks may answer it, and neither the deadline nor a
    /// cancel does any more. False when the deadline or a cancel has ended the call, and it is
    /// answered. Asking twice is allowed.
    /// </summary>
    internal bool TryEnd()
    {
        if (Check())
            return false;

        var was = Interlocked.CompareExchange(ref state, HasEnded, Open);
        if (was == HasPassed)
            return false;

        if (was == Open)
            Release();

        return true;
    }

    /// <summary>The call has ended another way: what the deadline would have told is let go with it.</summary>
    void Release()
    {
        StopTimer();
        lock (sync)
            whenPassed?.Clear();

        Done();
    }

    /// <summary>
    /// What is sent for the call is its ending reply: neither its deadline nor a cancel answers it
    /// any more, though the deadline may have passed meanwhile. Within <see cref="SendPart"/>,
    /// before the reply is sent; false when the call has been answered already.
    /// </summary>
    internal bool Answered()
    {
        var was = Interlocked.CompareExchange(ref state, HasEnded, Open);
        if (was == Open)
            Release();

        return was != HasPassed;
    }

    /// <summary>The deadline: the call is answered, then everything that works for it is told.</summary>
    internal void Pass() => End(CallDeadline.Exceeded(milliseconds), false, null);

    /// <summary>
    /// Its caller cancels the call (docs/call-deadline.md, "Cancel"): it ends as at its deadline,
    /// with <c>Cancelled</c>. False when the call has already ended or been answered, its deadline
    /// included when it has passed by the clock and its timer is late: that ends it here. False
    /// too, and nothing is done, when <paramref name="refuse"/>, asked under the lock that what
    /// is sent for the call takes, says the call is no longer one to cancel this way.
    /// </summary>
    internal bool Cancel(Func<bool>? refuse = null)
    {
        if (Check())
            return false;

        return End(CallDeadline.Cancelled(), true, refuse);
    }

    /// <summary>Ends the call once: it is answered, then everything that works for it is told.</summary>
    bool End(AsyncException error, bool cancel, Func<bool>? refuse)
    {
        lock (sending)
        {
            if (Volatile.Read(ref state) != Open || refuse?.Invoke() == true)
                return false;

            cancelled = cancel;
            if (Interlocked.CompareExchange(ref state, HasPassed, Open) != Open)
            {
                cancelled = false;
                return false;
            }

            StopTimer();
            Run(() => answer(error));
        }

        Done();

        Action[] told;
        lock (sync)
        {
            told = whenPassed!.ToArray();
            whenPassed = null;
        }

        foreach (var action in told)
            Run(action);

        return true;
    }

    void Done()
    {
        if (done != null && Interlocked.Exchange(ref doneRan, 1) == 0)
            Run(done);
    }

    /// <summary>
    /// Sends an item, progress or a warning of the call, one at a time; false, and nothing is
    /// sent, when its deadline or a cancel has answered it: nothing follows the ending reply.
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

    /// <summary>
    /// Runs <paramref name="action"/> when the deadline or a cancel ends the call, after the
    /// answer; at once when one has. Never once the call has ended another way.
    /// </summary>
    internal void WhenPassed(Action action)
    {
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
