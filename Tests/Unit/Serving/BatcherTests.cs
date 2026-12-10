using Esiur.Core;
using Esiur.Data;
using Esiur.Resource;
using Esiur.Serving;
using Esiur.Stores;

namespace Esiur.Tests.Unit.Serving;

// The batcher of served models (docs/serving.md), with a clock the tests control ("Tests").
public class BatcherTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(Patience);

    static async Task<AsyncException> Refusal<T>(Task<T> task)
    {
        var error = await Assert.ThrowsAsync<AsyncException>(() => task.WaitAsync(Patience));
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.Busy, error.Code);
        Assert.Equal(52, (int)error.Code);
        return error;
    }

    static async Task IsCancelled<T>(Task<T> task)
        => await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Patience));

    /// <summary>Holds the model with one call, so that the next calls wait.</summary>
    static async Task<(Task<int> Call, HeldModel.Run Run)> Occupy(Batcher<int, int> batcher, HeldModel model, int input = -1)
    {
        var call = batcher.RunAsync(input, CancellationToken.None);
        var run = await model.Next();
        Assert.Equal(new[] { input }, run.Inputs);
        return (call, run);
    }

    // ---- forming a batch -----------------------------------------------------------------

    [Fact]
    public async Task WithNoDelay_ABatchStartsAtOnce_WithWhatWaits()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), time);

        var first = batcher.RunAsync(1, CancellationToken.None);
        var run = await model.Next();
        Assert.Equal(new[] { 1 }, run.Inputs);

        // Under load the calls gather while the batch runs.
        var waiting = Enumerable.Range(2, 5).Select(x => batcher.RunAsync(x, CancellationToken.None)).ToArray();
        Assert.False(await model.Started());

        run.Complete();
        Assert.Equal(10, await Within(first));

        var second = await model.Next();
        Assert.Equal(new[] { 2, 3, 4, 5, 6 }, second.Inputs);
        second.Complete();
        Assert.Equal(new[] { 20, 30, 40, 50, 60 }, await Within(Task.WhenAll(waiting)));
    }

    [Fact]
    public async Task ABatchStartsAtItsSize_BeforeTheDelay()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { MaximumBatchSize = 4, MaximumDelay = TimeSpan.FromSeconds(10) }, time);

        var calls = new List<Task<int>>();
        for (var i = 1; i <= 3; i++)
            calls.Add(batcher.RunAsync(i, CancellationToken.None));
        Assert.False(await model.Started());

        calls.Add(batcher.RunAsync(4, CancellationToken.None));
        var run = await model.Next();
        Assert.Equal(new[] { 1, 2, 3, 4 }, run.Inputs);
        run.Complete();
        Assert.Equal(new[] { 10, 20, 30, 40 }, await Within(Task.WhenAll(calls)));
    }

    [Fact]
    public async Task ABatchStartsAtTheDelay_CountedFromTheOldestCall()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { MaximumBatchSize = 8, MaximumDelay = TimeSpan.FromMilliseconds(100) }, time);

        var a = batcher.RunAsync(1, CancellationToken.None);
        time.Advance(TimeSpan.FromMilliseconds(60));
        var b = batcher.RunAsync(2, CancellationToken.None);
        time.Advance(TimeSpan.FromMilliseconds(39));
        Assert.False(await model.Started());

        time.Advance(TimeSpan.FromMilliseconds(1));
        var run = await model.Next();
        Assert.Equal(new[] { 1, 2 }, run.Inputs);
        run.Complete();
        Assert.Equal(new[] { 10, 20 }, await Within(Task.WhenAll(a, b)));

        // Each key counts from its own oldest call.
        var c = batcher.RunAsync(3, CancellationToken.None);
        time.Advance(TimeSpan.FromMilliseconds(99));
        Assert.False(await model.Started());
        time.Advance(TimeSpan.FromMilliseconds(1));
        (await model.Next()).Complete();
        Assert.Equal(30, await Within(c));
    }

    [Fact]
    public async Task AHigherPriorityGoesFirst_ThenTheOldest()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { MaximumBatchSize = 2 }, time);
        var (busy, run) = await Occupy(batcher, model);

        var low = batcher.RunAsync(1, CancellationToken.None, Priority.Low);
        var normal = batcher.RunAsync(2, CancellationToken.None);
        var high = batcher.RunAsync(3, CancellationToken.None, Priority.High);
        var normalToo = batcher.RunAsync(4, CancellationToken.None, Priority.Normal);
        var highToo = batcher.RunAsync(5, CancellationToken.None, Priority.High);

        run.Complete();
        var next = await model.Next();
        Assert.Equal(new[] { 3, 5 }, next.Inputs);
        next.Complete();

        next = await model.Next();
        Assert.Equal(new[] { 2, 4 }, next.Inputs);
        next.Complete();

        next = await model.Next();
        Assert.Equal(new[] { 1 }, next.Inputs);
        next.Complete();

        await Within(Task.WhenAll(busy, low, normal, high, normalToo, highToo));
    }

    [Fact]
    public async Task OnlyCallsOfOneKeyRunTogether()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { Key = x => (int)x % 2 }, time);
        var (busy, run) = await Occupy(batcher, model, 0);

        var calls = new[] { 1, 2, 3, 4, 5 }.Select(x => batcher.RunAsync(x, CancellationToken.None)).ToArray();
        // A call of a higher priority chooses the key.
        var high = batcher.RunAsync(6, CancellationToken.None, Priority.High);

        run.Complete();
        var next = await model.Next();
        Assert.Equal(new[] { 6, 2, 4 }, next.Inputs);
        next.Complete();

        next = await model.Next();
        Assert.Equal(new[] { 1, 3, 5 }, next.Inputs);
        next.Complete();

        await Within(Task.WhenAll(calls.Append(high).Append(busy)));
    }

    [Fact]
    public async Task ACallThatDoesNotFitIsSkipped_AndSmallerOnesAfterItAreAdded()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { MaximumBatchSize = 5, Size = x => (int)x }, time);
        var (busy, run) = await Occupy(batcher, model, 1);

        var three = batcher.RunAsync(3, CancellationToken.None);
        var four = batcher.RunAsync(4, CancellationToken.None);
        var two = batcher.RunAsync(2, CancellationToken.None);
        var zero = batcher.RunAsync(0, CancellationToken.None);

        run.Complete();
        var next = await model.Next();
        Assert.Equal(new[] { 3, 2, 0 }, next.Inputs);
        next.Complete();

        // The skipped call is now the oldest, and is not passed over again.
        var one = batcher.RunAsync(1, CancellationToken.None);
        next = await model.Next();
        Assert.Equal(new[] { 4, 1 }, next.Inputs);
        next.Complete();

        await Within(Task.WhenAll(busy, three, four, two, zero, one));
    }

    [Fact]
    public async Task ACallWithMoreRowsThanABatch_RunsAlone()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { MaximumBatchSize = 4, Size = x => (int)x }, time);
        var (busy, run) = await Occupy(batcher, model, 1);

        var large = batcher.RunAsync(10, CancellationToken.None);
        var small = batcher.RunAsync(1, CancellationToken.None);
        var empty = batcher.RunAsync(0, CancellationToken.None);

        run.Complete();
        var next = await model.Next();
        Assert.Equal(new[] { 10 }, next.Inputs);
        next.Complete();
        next = await model.Next();
        Assert.Equal(new[] { 1, 0 }, next.Inputs);
        next.Complete();

        Assert.Equal(new[] { 10, 100, 10, 0 }, await Within(Task.WhenAll(busy, large, small, empty)));
    }

    [Fact]
    public async Task BatchesRunUpToTheConcurrency()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { MaximumBatchSize = 1, Concurrency = 2 }, time);

        var calls = new[] { 1, 2, 3 }.Select(x => batcher.RunAsync(x, CancellationToken.None)).ToArray();
        var first = await model.Next();
        var second = await model.Next();
        Assert.False(await model.Started());

        first.Complete();
        var third = await model.Next();
        Assert.Equal(new[] { 3 }, third.Inputs);
        second.Complete();
        third.Complete();
        Assert.Equal(new[] { 10, 20, 30 }, await Within(Task.WhenAll(calls)));
    }

    // ---- a full queue --------------------------------------------------------------------

    [Fact]
    public async Task AFullQueue_RefusesTheNewCall()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { QueueLimit = 2 }, time);
        var (busy, run) = await Occupy(batcher, model);

        var a = batcher.RunAsync(1, CancellationToken.None);
        var b = batcher.RunAsync(2, CancellationToken.None);
        var refused = batcher.RunAsync(3, CancellationToken.None);
        var lowRefused = batcher.RunAsync(4, CancellationToken.None, Priority.Low);

        Assert.Equal("The queue is full: 2 calls are waiting.", (await Refusal(refused)).Message);
        await Refusal(lowRefused);

        run.Complete();
        var next = await model.Next();
        Assert.Equal(new[] { 1, 2 }, next.Inputs);
        next.Complete();
        await Within(Task.WhenAll(busy, a, b));

        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2UL, batcher.Status.Refused);
    }

    [Fact]
    public async Task AFullQueue_RefusesTheNewestWaitingCallOfTheLowestPriority_ForOneOfAHigher()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { QueueLimit = 3 }, time);
        var (busy, run) = await Occupy(batcher, model);

        var lowOld = batcher.RunAsync(1, CancellationToken.None, Priority.Low);
        var lowNew = batcher.RunAsync(2, CancellationToken.None, Priority.Low);
        var normal = batcher.RunAsync(3, CancellationToken.None);
        var high = batcher.RunAsync(4, CancellationToken.None, Priority.High);

        Assert.Equal("The queue is full: 3 calls are waiting.", (await Refusal(lowNew)).Message);

        // Of equal priority, the new call is refused.
        var low = batcher.RunAsync(5, CancellationToken.None, Priority.Low);
        await Refusal(low);

        run.Complete();
        var next = await model.Next();
        Assert.Equal(new[] { 4, 3, 1 }, next.Inputs);
        next.Complete();
        await Within(Task.WhenAll(busy, lowOld, normal, high));
    }

    // ---- cancellation --------------------------------------------------------------------

    public enum Ending { Deadline, Cancel, Close, Destroy, Token }

    static Task<int> Enter(Batcher<int, int> batcher, int input, Ending ending, out Action end)
    {
        if (ending == Ending.Token)
        {
            var source = new CancellationTokenSource();
            end = source.Cancel;
            return batcher.RunAsync(input, source.Token);
        }

        var call = new ServedCallFixture();
        end = ending switch
        {
            Ending.Deadline => call.Deadline.Pass,
            Ending.Cancel => () => Assert.True(call.Deadline.Cancel()),
            Ending.Close => call.Socket.Close,
            _ => () => { call.Socket.Silent = true; call.Connection.Destroy(); },
        };
        return batcher.RunAsync(input, call.Context);
    }

    [Theory]
    [InlineData(Ending.Deadline)]
    [InlineData(Ending.Cancel)]
    [InlineData(Ending.Close)]
    [InlineData(Ending.Destroy)]
    [InlineData(Ending.Token)]
    public async Task ACallThatEndsWhileItWaits_LeavesTheQueue_AndNeverReachesTheModel(Ending ending)
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), time);
        var (busy, run) = await Occupy(batcher, model);

        var before = batcher.RunAsync(1, CancellationToken.None);
        var ended = Enter(batcher, 2, ending, out var end);
        var after = batcher.RunAsync(3, CancellationToken.None);

        end();
        await IsCancelled(ended);

        run.Complete();
        var next = await model.Next();
        Assert.Equal(new[] { 1, 3 }, next.Inputs);
        next.Complete();
        await Within(Task.WhenAll(busy, before, after));

        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(1UL, batcher.Status.Cancelled);
        Assert.Equal(3UL, batcher.Status.Completed);
    }

    [Theory]
    [InlineData(Ending.Deadline)]
    [InlineData(Ending.Cancel)]
    [InlineData(Ending.Close)]
    [InlineData(Ending.Destroy)]
    [InlineData(Ending.Token)]
    public async Task ACallThatEndsWhileItsBatchRuns_HasItsResultDropped_AndTheOthersGetTheirs(Ending ending)
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), time);
        var (busy, run) = await Occupy(batcher, model);

        var ended = Enter(batcher, 1, ending, out var end);
        var other = batcher.RunAsync(2, CancellationToken.None);
        run.Complete();

        var both = await model.Next();
        Assert.Equal(new[] { 1, 2 }, both.Inputs);

        // The function returns as soon as its call ends; the batch goes on.
        end();
        await IsCancelled(ended);
        Assert.False(both.Token.IsCancellationRequested);

        both.Complete();
        Assert.Equal(20, await Within(other));
        await Within(busy);

        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(1UL, batcher.Status.Cancelled);
        Assert.Equal(2UL, batcher.Status.Completed);
    }

    [Fact]
    public async Task WhenEveryCallOfABatchHasEnded_ItsCancellationIsSignalled()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), time);

        var a = Enter(batcher, 1, Ending.Deadline, out var endA);
        var run = await model.Next();
        var b = Enter(batcher, 2, Ending.Cancel, out var endB);
        var c = Enter(batcher, 3, Ending.Close, out var endC);
        run.Complete();
        Assert.Equal(10, await Within(a));

        var batch = await model.Next();
        Assert.Equal(new[] { 2, 3 }, batch.Inputs);

        endB();
        Assert.False(batch.Token.IsCancellationRequested);
        endC();
        Assert.True(batch.Token.IsCancellationRequested);
        await IsCancelled(b);
        await IsCancelled(c);

        // What the model gives afterwards reaches no one, and the batcher goes on.
        batch.Complete();
        var d = batcher.RunAsync(4, CancellationToken.None);
        (await model.Next()).Complete();
        Assert.Equal(40, await Within(d));
    }

    [Fact]
    public async Task AConnectionThatHasClosed_IsSeenAfterSubscribing_AndAsABatchForms()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), time);

        // Closed before the batcher listened: nothing tells it but IsConnected.
        var closed = new ServedCallFixture();
        closed.Socket.Silent = true;
        closed.Socket.Close();
        await IsCancelled(batcher.RunAsync(1, closed.Context));

        var (busy, run) = await Occupy(batcher, model);
        var missed = new ServedCallFixture();
        var waits = batcher.RunAsync(2, missed.Context);
        var other = batcher.RunAsync(3, CancellationToken.None);

        // Closed without a word while it waits: the batch that forms leaves it out.
        missed.Socket.Silent = true;
        missed.Socket.Close();
        run.Complete();

        var next = await model.Next();
        Assert.Equal(new[] { 3 }, next.Inputs);
        await IsCancelled(waits);
        next.Complete();
        await Within(Task.WhenAll(busy, other));

        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2UL, batcher.Status.Cancelled);
    }

    [Fact]
    public async Task ACallWhoseTokenHasFired_NeverEnters()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), time);

        var call = new ServedCallFixture();
        call.Deadline.Pass();
        await IsCancelled(batcher.RunAsync(1, call.Context));
        await IsCancelled(batcher.RunAsync(2, new CancellationToken(true)));
        Assert.False(await model.Started());
    }

    [Fact]
    public async Task RunAsync_NeverThrows_ANullContextIsAFailure()
    {
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), new ManualTime());

        var task = batcher.RunAsync(1, (InvocationContext)null!);
        await Assert.ThrowsAsync<ArgumentNullException>(() => task);

        task = batcher.RunAsync(1, CancellationToken.None, (Priority)7);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => task);
    }

    // ---- failures ------------------------------------------------------------------------

    [Fact]
    public async Task AModelThatThrows_FailsEveryCallOfItsBatch()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), time);
        var (busy, run) = await Occupy(batcher, model);

        var a = batcher.RunAsync(1, CancellationToken.None);
        var b = batcher.RunAsync(2, CancellationToken.None);
        run.Complete();

        var failing = await model.Next();
        var error = new InvalidOperationException("The model failed.");
        failing.Release.SetException(error);

        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => a.WaitAsync(Patience)));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => b.WaitAsync(Patience)));

        // Not run again by themselves; the next call runs.
        var c = batcher.RunAsync(3, CancellationToken.None);
        var next = await model.Next();
        Assert.Equal(new[] { 3 }, next.Inputs);
        next.Complete();
        await Within(Task.WhenAll(busy, c));

        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2UL, batcher.Status.Failed);
        Assert.Equal(2UL, batcher.Status.Completed);
    }

    [Fact]
    public async Task AModelThatReturnsTooFewResults_FailsEveryCall_SayingWhatWasExpected()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), time);
        var (busy, run) = await Occupy(batcher, model);

        var a = batcher.RunAsync(1, CancellationToken.None);
        var b = batcher.RunAsync(2, CancellationToken.None);
        run.Complete();
        (await model.Next()).Release.SetResult(new[] { 10 });

        foreach (var call in new[] { a, b })
            Assert.Equal("The model returned 1 results; 2 were expected.",
                (await Assert.ThrowsAsync<InvalidOperationException>(() => call.WaitAsync(Patience))).Message);

        var c = batcher.RunAsync(3, CancellationToken.None);
        (await model.Next()).Release.SetResult(null!);
        Assert.Equal("The model returned no results; 1 were expected.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => c.WaitAsync(Patience))).Message);
        await Within(busy);
    }

    [Fact]
    public async Task ASizeOrKeyThatThrows_FailsThatCallAndNoOther()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions
        {
            Size = x => (int)x == 13 ? throw new ArgumentException("No size.") : (int)x == 14 ? -1 : 1,
            Key = x => (int)x == 15 ? throw new ArgumentException("No key.") : null,
        }, time);

        Assert.Equal("No size.", (await Assert.ThrowsAsync<ArgumentException>(() => batcher.RunAsync(13, CancellationToken.None))).Message);
        Assert.Equal("The size of an input cannot be negative: -1.",
            (await Assert.ThrowsAsync<ArgumentException>(() => batcher.RunAsync(14, CancellationToken.None))).Message);
        Assert.Equal("No key.", (await Assert.ThrowsAsync<ArgumentException>(() => batcher.RunAsync(15, CancellationToken.None))).Message);

        var fine = batcher.RunAsync(1, CancellationToken.None);
        (await model.Next()).Complete();
        Assert.Equal(10, await Within(fine));
    }

    [Fact]
    public async Task ASynchronousModel_RunsOnAThreadOfThePool()
    {
        var caller = Environment.CurrentManagedThreadId;
        var ran = -1;
        var batcher = new Batcher<int, int>((inputs, _) =>
        {
            ran = Environment.CurrentManagedThreadId;
            Assert.True(Thread.CurrentThread.IsThreadPoolThread);
            return inputs.Select(x => x + 1).ToArray();
        }, new BatcherOptions { TimeProvider = new ManualTime() });

        Assert.Equal(2, await Within(batcher.RunAsync(1, CancellationToken.None)));
        Assert.NotEqual(-1, ran);
    }

    // ---- tensors -------------------------------------------------------------------------

    [Fact]
    public async Task ForTensors_JoinsTheRows_AndCutsTheResultAtTheSameRows()
    {
        var time = new ManualTime();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shapes = new List<int[]>();
        var first = true;

        var batcher = Batcher.ForTensors<float, float>(async (batch, _) =>
        {
            lock (shapes)
                shapes.Add(batch.Shape.ToArray());
            if (first)
            {
                first = false;
                await gate.Task;
            }

            // [n, 3] -> [n, 2]: the sum and the first value of each row.
            var result = new Tensor<float>(batch.Shape[0], 2);
            for (var row = 0; row < batch.Shape[0]; row++)
            {
                result[row, 0] = batch[row, 0] + batch[row, 1] + batch[row, 2];
                result[row, 1] = batch[row, 0];
            }
            return result;
        }, new BatcherOptions { MaximumBatchSize = 4, TimeProvider = time });

        static Tensor<float> Rows(params float[] firsts)
            => new(firsts.SelectMany(x => new[] { x, x, x }).ToArray(), firsts.Length, 3);

        var busy = batcher.RunAsync(Rows(9), CancellationToken.None);
        await TensorCallWait(() => shapes.Count == 1);

        var a = batcher.RunAsync(Rows(1, 2), CancellationToken.None);
        var other = batcher.RunAsync(new Tensor<float>(new float[4], 1, 4), CancellationToken.None);
        var b = batcher.RunAsync(Rows(3), CancellationToken.None);
        var tooMany = batcher.RunAsync(Rows(4, 5), CancellationToken.None);
        var empty = batcher.RunAsync(new Tensor<float>(0, 3), CancellationToken.None);
        var scalar = batcher.RunAsync(new Tensor<float>(), CancellationToken.None);
        Assert.Equal("A tensor of rank 0 has no dimension to join along.",
            (await Assert.ThrowsAsync<ArgumentException>(() => scalar.WaitAsync(Patience))).Message);

        gate.SetResult();
        var results = await Within(Task.WhenAll(busy, a, b, empty, tooMany, other));

        // [1, 2] and [3] and the empty one run together; [4, 5] did not fit, and [1, 4], of
        // another key, came before it.
        Assert.Equal(new[] { new[] { 1, 3 }, new[] { 3, 3 }, new[] { 1, 4 }, new[] { 2, 3 } },
            shapes.Select(x => x));
        Assert.Equal(new[] { 2, 2 }, results[1].Shape);
        Assert.Equal(new float[] { 3, 1, 6, 2 }, results[1].ToArray());
        Assert.Equal(new float[] { 9, 3 }, results[2].ToArray());
        Assert.Equal(new[] { 0, 2 }, results[3].Shape);
        Assert.Equal(new float[] { 12, 4, 15, 5 }, results[4].ToArray());
        Assert.Equal(new[] { 1, 2 }, results[5].Shape);
    }

    static async Task TensorCallWait(Func<bool> condition)
    {
        var started = DateTime.UtcNow;
        while (!condition())
        {
            if (DateTime.UtcNow - started > Patience)
                throw new Xunit.Sdk.XunitException("Timed out.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task ForTensors_AResultWithTheWrongRows_FailsEveryCall()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var batcher = Batcher.ForTensors<int, int>(async (batch, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                await gate.Task;
                return batch;
            }
            return new Tensor<int>(batch.Shape[0] - 1, 1);
        }, new BatcherOptions { TimeProvider = new ManualTime() });

        var busy = batcher.RunAsync(new Tensor<int>(1, 1), CancellationToken.None);
        await TensorCallWait(() => calls == 1);
        var a = batcher.RunAsync(new Tensor<int>(2, 1), CancellationToken.None);
        var b = batcher.RunAsync(new Tensor<int>(1, 1), CancellationToken.None);
        gate.SetResult();
        await Within(busy);

        foreach (var call in new[] { a, b })
            Assert.Equal("The model returned 2 rows; 3 were expected.",
                (await Assert.ThrowsAsync<InvalidOperationException>(() => call.WaitAsync(Patience))).Message);

        var rankZero = Batcher.ForTensors<int, int>((batch, _) => new Tensor<int>(),
            new BatcherOptions { TimeProvider = new ManualTime() });
        Assert.Equal("The model returned a tensor of rank 0; 2 rows were expected.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => rankZero.RunAsync(new Tensor<int>(2), CancellationToken.None))).Message);

        var none = Batcher.ForTensors<int, int>((Tensor<int> batch, CancellationToken _) => (Tensor<int>)null!, new BatcherOptions { TimeProvider = new ManualTime() });
        Assert.Equal("The model returned no tensor; 2 rows were expected.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => none.RunAsync(new Tensor<int>(2), CancellationToken.None))).Message);
    }

    // ---- status --------------------------------------------------------------------------

    [Fact]
    public async Task TheStatus_ShowsTheLoad_AndChangesAtMostOnceAnInterval_OnlyWhatChanged()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { QueueLimit = 3, MaximumBatchSize = 2 }, time);
        var status = batcher.Status;

        var warehouse = new Warehouse();
        await warehouse.Put("sys", new MemoryStore());
        await warehouse.Put("sys/status", status);
        var changes = new List<string>();
        status.Instance!.PropertyModified += info =>
        {
            lock (changes)
                changes.Add(info.Name);
        };

        Assert.Equal(3, status.QueueLimit);
        Assert.Equal(0, status.QueueDepth);
        Assert.Equal(0d, status.LatencyP50);
        Assert.Equal(0d, status.BatchSize);

        var (busy, run) = await Occupy(batcher, model);
        var a = batcher.RunAsync(1, CancellationToken.None);
        var b = batcher.RunAsync(2, CancellationToken.None);
        var c = batcher.RunAsync(3, CancellationToken.None);
        await Refusal(batcher.RunAsync(4, CancellationToken.None));

        // Nothing is set before the interval.
        time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.Equal(0, status.QueueDepth);
        Assert.Empty(changes);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, status.QueueDepth);
        Assert.Equal(1, status.Running);
        Assert.Equal(1UL, status.Refused);
        Assert.Equal(1d, status.BatchSize);
        Assert.Equal(new[] { "batchSize", "queueDepth", "refused", "running" }, Sorted(changes));

        // Nothing changed: nothing is set.
        changes.Clear();
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Empty(changes);

        // Latencies of 300 ms and, for those that waited, 700 ms more.
        time.Advance(TimeSpan.FromMilliseconds(300));
        run.Complete();
        await Within(busy);
        var next = await model.Next();
        Assert.Equal(new[] { 1, 2 }, next.Inputs);
        time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(1, status.QueueDepth);
        Assert.Equal(2, status.Running);
        Assert.Equal(1UL, status.Completed);
        Assert.Equal(1300d, status.LatencyP50);
        Assert.Equal(1.5d, status.BatchSize);

        changes.Clear();
        next.Complete();
        await Within(Task.WhenAll(a, b));
        var last = await model.Next();
        last.Complete();
        await Within(c);
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(0, status.QueueDepth);
        Assert.Equal(0, status.Running);
        Assert.Equal(4UL, status.Completed);
        Assert.Equal(1500d, status.LatencyP50);
        Assert.Equal(1500d, status.LatencyP95);
        Assert.Equal(1500d, status.LatencyP99);
        Assert.Equal(4d / 3, status.BatchSize, 10);
        Assert.Equal(new[] { "batchSize", "completed", "latencyP50", "latencyP95", "latencyP99", "queueDepth", "running" },
            Sorted(changes));
    }

    static string[] Sorted(List<string> changes)
    {
        lock (changes)
            return changes.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public void ThePercentiles_AreOfTheNearestRank()
    {
        var values = Enumerable.Range(1, 100).Select(x => (double)x).ToArray();
        Assert.Equal(50, Batcher<int, int>.Percentile(values, 50));
        Assert.Equal(95, Batcher<int, int>.Percentile(values, 95));
        Assert.Equal(99, Batcher<int, int>.Percentile(values, 99));
        Assert.Equal(0, Batcher<int, int>.Percentile(Array.Empty<double>(), 50));
        Assert.Equal(7, Batcher<int, int>.Percentile(new double[] { 7 }, 99));
        Assert.Equal(1, Batcher<int, int>.Percentile(new double[] { 1, 2, 3, 4 }, 25));
        Assert.Equal(2, Batcher<int, int>.Percentile(new double[] { 1, 2, 3, 4 }, 50));
    }

    [Fact]
    public void TheStatusProperties_HaveNoSetter_AndTheNamesAndTypesOfTheDocument()
    {
        var expected = new Dictionary<string, Type>
        {
            ["queueDepth"] = typeof(int),
            ["queueLimit"] = typeof(int),
            ["running"] = typeof(int),
            ["completed"] = typeof(ulong),
            ["failed"] = typeof(ulong),
            ["refused"] = typeof(ulong),
            ["cancelled"] = typeof(ulong),
            ["latencyP50"] = typeof(double),
            ["latencyP95"] = typeof(double),
            ["latencyP99"] = typeof(double),
            ["batchSize"] = typeof(double),
        };

        var warehouse = new Warehouse();
        var definition = warehouse.GetLocalTypeDefByType(typeof(ServingStatus))!;
        Assert.Equal(expected.Keys.OrderBy(x => x, StringComparer.Ordinal),
            definition.Properties.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal));

        foreach (var property in definition.Properties)
        {
            Assert.Equal(expected[property.Name], property.PropertyInfo.PropertyType);
            Assert.Null(property.PropertyInfo.GetSetMethod(true));
            Assert.True(property.ReadOnly);
        }

        Assert.Empty(definition.Functions);
        Assert.Empty(definition.Events);
    }

    // ---- stopping ------------------------------------------------------------------------

    [Fact]
    public async Task Closing_RefusesNewCalls_AndLetsThoseWaitingAndRunningFinish()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions(), time);
        var (busy, run) = await Occupy(batcher, model);
        var waits = batcher.RunAsync(1, CancellationToken.None);

        var closing = batcher.CloseAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("The service is stopping.", (await Refusal(batcher.RunAsync(2, CancellationToken.None))).Message);
        Assert.False(closing.IsCompleted);

        run.Complete();
        var next = await model.Next();
        Assert.Equal(new[] { 1 }, next.Inputs);
        Assert.False(closing.IsCompleted);
        next.Complete();

        Assert.Equal(new[] { -10, 10 }, await Within(Task.WhenAll(busy, waits)));
        await closing.WaitAsync(Patience);
        Assert.Same(closing, batcher.CloseAsync(TimeSpan.Zero));
        await Refusal(batcher.RunAsync(3, CancellationToken.None));

        // The timer has stopped, and the last values stay.
        Assert.Equal(0, time.Armed);
        Assert.Equal(0UL, batcher.Status.Completed);
    }

    [Fact]
    public async Task AtTheTimeLimit_ClosingRefusesWhatStillWaitsAndRuns_AndSignalsTheBatch()
    {
        var time = new ManualTime();
        var model = new HeldModel();
        var batcher = model.Batcher(new BatcherOptions { MaximumBatchSize = 1 }, time);
        var (busy, run) = await Occupy(batcher, model);
        var waits = batcher.RunAsync(1, CancellationToken.None);
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(1, batcher.Status.QueueDepth);

        var closing = batcher.CloseAsync(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.False(closing.IsCompleted);
        Assert.False(run.Token.IsCancellationRequested);

        time.Advance(TimeSpan.FromMilliseconds(1));
        await closing.WaitAsync(Patience);
        Assert.True(run.Token.IsCancellationRequested);
        Assert.Equal("The service is stopping.", (await Refusal(busy)).Message);
        await Refusal(waits);

        // The model that returns late reaches no one, and nothing more starts.
        run.Complete();
        Assert.False(await model.Started());
        Assert.Equal(0, time.Armed);
        Assert.Equal(1, batcher.Status.QueueDepth);
    }

    [Fact]
    public async Task ClosingAnIdleBatcher_IsDoneAtOnce()
    {
        var time = new ManualTime();
        var batcher = new HeldModel().Batcher(new BatcherOptions(), time);
        await batcher.CloseAsync(Timeout.InfiniteTimeSpan).WaitAsync(Patience);
        Assert.Equal(0, time.Armed);
    }

    [Fact]
    public void TheOptions_AreChecked()
    {
        var model = new HeldModel();
        Assert.Throws<ArgumentOutOfRangeException>(() => new Batcher<int, int>(model.Invoke, new BatcherOptions { MaximumBatchSize = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Batcher<int, int>(model.Invoke, new BatcherOptions { QueueLimit = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Batcher<int, int>(model.Invoke, new BatcherOptions { Concurrency = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Batcher<int, int>(model.Invoke, new BatcherOptions { MaximumDelay = TimeSpan.FromTicks(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Batcher<int, int>(model.Invoke, new BatcherOptions { StatusInterval = TimeSpan.Zero }));
    }
}
