using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;

namespace Esiur.Tests.Unit;

// The clock of a deadline (docs/call-deadline.md), and who answers the call it belongs to.
public class CallDeadlineClockTests
{
    [Fact]
    public async Task ADeadline_AnswersOnce_NeverBeforeItsTime_ThenTellsWhoAsked()
    {
        var answers = new List<(int Milliseconds, double At)>();
        var told = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = CallDeadline.Now;
        var deadline = new ServedDeadline(arrived, milliseconds =>
        {
            lock (answers)
                answers.Add((milliseconds, CallDeadline.Now));
        });

        Assert.Null(deadline.TimeLeft);
        Assert.False(deadline.IsSet);
        deadline.WhenPassed(() => throw new InvalidOperationException("It has no deadline yet."));

        deadline.Start(150);
        deadline.WhenPassed(() => throw new InvalidOperationException("One that throws does not stop the others."));
        deadline.WhenPassed(() =>
        {
            lock (answers)
                told.TrySetResult(answers.Count);
        });
        Assert.True(deadline.TimeLeft > TimeSpan.Zero && deadline.TimeLeft <= TimeSpan.FromMilliseconds(150));

        Assert.Equal(1, await told.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(deadline.Passed && deadline.Check());
        Assert.False(deadline.TryEnd());
        deadline.Pass();
        Assert.Equal(TimeSpan.Zero, deadline.TimeLeft);

        var answer = Assert.Single(answers);
        Assert.Equal(150, answer.Milliseconds);
        Assert.True(answer.At >= arrived + 150);

        // Asked once it has passed: at once.
        var late = false;
        deadline.WhenPassed(() => late = true);
        Assert.True(late);
    }

    [Fact]
    public async Task ADeadlineThatEndedAnotherWay_AnswersAndTellsNothing()
    {
        var answers = 0;
        var deadline = new ServedDeadline(CallDeadline.Now, _ => Interlocked.Increment(ref answers));
        deadline.Start(500);
        deadline.WhenPassed(() => Interlocked.Increment(ref answers));

        Assert.True(deadline.TryEnd());
        Assert.True(deadline.TryEnd());
        await Task.Delay(700);

        Assert.False(deadline.Check());
        Assert.Equal(0, answers);

        // 0 has passed as it arrives.
        var none = new ServedDeadline(CallDeadline.Now, milliseconds => answers = milliseconds + 100);
        none.Start(0);
        Assert.True(none.Passed);
        Assert.Equal(100, answers);
    }

    [Fact]
    public void LatenessIsJudgedByTheClock_NotByTheTimer()
    {
        // Read off the connection 300 ms ago; whether or not the timer had its turn.
        var answers = new List<int>();
        var deadline = new ServedDeadline(CallDeadline.Now - 300, answers.Add);
        deadline.Start(250);

        Assert.False(deadline.TryEnd());
        Assert.Equal(new[] { 250 }, answers);
    }

    [Fact]
    public async Task OfAResultAndADeadlineAtOnce_ExactlyOneAnswers()
    {
        for (var i = 0; i < 200; i++)
        {
            var answers = 0;
            var deadline = new ServedDeadline(CallDeadline.Now, _ => Interlocked.Increment(ref answers));
            deadline.Start(60_000);
            var start = new ManualResetEventSlim();

            var passing = Task.Run(() =>
            {
                start.Wait();
                deadline.Pass();
            });
            var ending = Task.Run(() =>
            {
                start.Wait();
                if (deadline.TryEnd())
                    Interlocked.Increment(ref answers);
            });

            start.Set();
            await Task.WhenAll(passing, ending).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, answers);
        }
    }

    [Fact]
    public async Task WhatACallSends_IsSentBeforeItsDeadlineAnswers_OrNotAtAll()
    {
        for (var i = 0; i < 100; i++)
        {
            var sent = new List<string>();
            var deadline = new ServedDeadline(CallDeadline.Now, _ => sent.Add("answer"));
            deadline.Start(60_000);
            var start = new ManualResetEventSlim();
            var parts = Task.Run(() =>
            {
                start.Wait();
                while (deadline.SendPart(() => sent.Add("part")))
                    Thread.Yield();
            });

            start.Set();
            await Task.Yield();
            deadline.Pass();
            await parts.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(sent.Count - 1, sent.IndexOf("answer"));
        }
    }

    [Fact]
    public async Task ACallAnsweredWithWhatItSends_IsNotAnsweredByItsDeadline_EvenAfterIt()
    {
        var answers = 0;
        var told = 0;
        var deadline = new ServedDeadline(CallDeadline.Now, _ => Interlocked.Increment(ref answers));
        deadline.Start(100);
        deadline.WhenPassed(() => Interlocked.Increment(ref told));

        Assert.True(deadline.SendPart(() =>
        {
            Thread.Sleep(250);
            deadline.Answered();
        }));
        await Task.Delay(100);

        Assert.False(deadline.Check());
        Assert.True(deadline.TryEnd());
        Assert.Equal((0, 0), (answers, told));
    }

    [Fact]
    public async Task ATimerThatIsStopped_DoesNotRun_AndOneThatFiresEarlyIsSetAgain()
    {
        var ran = 0;
        var stopped = DeadlineTimer.Start(CallDeadline.Now + 100, () => Interlocked.Increment(ref ran));
        stopped.Stop();
        stopped.Stop();

        for (var i = 0; i < 20; i++)
        {
            var endsAt = CallDeadline.Now + 5 + i * 0.3;
            var at = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            DeadlineTimer.Start(endsAt, () => at.TrySetResult(CallDeadline.Now));
            Assert.True(await at.Task.WaitAsync(TimeSpan.FromSeconds(10)) >= endsAt);
        }

        await Task.Delay(200);
        Assert.Equal(0, ran);
    }

    [Fact]
    public void ADeadlineOfTheOptions_IsWholeMilliseconds_OrIsRefused()
    {
        Assert.Null(CallDeadline.MillisecondsOf(null));
        Assert.Null(CallDeadline.MillisecondsOf(Timeout.InfiniteTimeSpan));
        Assert.Equal(250, CallDeadline.MillisecondsOf(TimeSpan.FromMilliseconds(250)));
        Assert.Equal(1, CallDeadline.MillisecondsOf(TimeSpan.FromTicks(19_999)));
        Assert.Equal(int.MaxValue, CallDeadline.MillisecondsOf(TimeSpan.FromMilliseconds(int.MaxValue)));

        foreach (var passed in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.FromTicks(9_999), TimeSpan.MinValue })
        {
            var error = Assert.Throws<AsyncException>(() => CallDeadline.MillisecondsOf(passed));
            Assert.Equal(ErrorType.Management, error.Type);
            Assert.Equal(ExceptionCode.DeadlineExceeded, error.Code);
            Assert.Equal(50, (int)error.Code);
        }

        foreach (var long_ in new[] { TimeSpan.FromMilliseconds(int.MaxValue) + TimeSpan.FromTicks(1), TimeSpan.MaxValue })
            Assert.Contains(LeaseErrors.Deadline,
                Assert.Throws<AsyncException>(() => CallDeadline.MillisecondsOf(long_)).Message);

        Assert.Throws<ArgumentOutOfRangeException>(() => Leases.ComposeCallRequest(
            new object[] { 7u, (ushort)0 }, Array.Empty<object>(), new CallComposeOptions { Deadline = -1 }));
    }
}
