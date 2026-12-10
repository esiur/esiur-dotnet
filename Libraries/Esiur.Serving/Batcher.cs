using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;

namespace Esiur.Serving;

/// <summary>
/// Makes batchers of tensors (docs/serving.md, "Two forms").
/// </summary>
public static class Batcher
{
    /// <summary>
    /// A batcher that joins the tensors of the waiting calls along dimension 0, calls
    /// <paramref name="model"/> once with the joined tensor, and cuts its result at the same rows.
    /// An input counts for its first size; inputs run together only when they agree on every size
    /// but the first. The model runs on a thread of the pool, not on the thread that reads the
    /// connection.
    /// </summary>
    public static Batcher<Tensor<TIn>, Tensor<TOut>> ForTensors<TIn, TOut>(
        Func<Tensor<TIn>, CancellationToken, Tensor<TOut>> model, BatcherOptions? options = null)
        where TIn : unmanaged
        where TOut : unmanaged
    {
        if (model == null)
            throw new ArgumentNullException(nameof(model));

        return ForTensorsCore<TIn, TOut>((batch, cancellation) => Task.FromResult(model(batch, cancellation)), options);
    }

    /// <summary>
    /// A batcher that joins the tensors of the waiting calls along dimension 0, awaits
    /// <paramref name="model"/> once with the joined tensor, and cuts its result at the same rows.
    /// An input counts for its first size; inputs run together only when they agree on every size
    /// but the first.
    /// </summary>
    public static Batcher<Tensor<TIn>, Tensor<TOut>> ForTensors<TIn, TOut>(
        Func<Tensor<TIn>, CancellationToken, Task<Tensor<TOut>>> model, BatcherOptions? options = null)
        where TIn : unmanaged
        where TOut : unmanaged
    {
        if (model == null)
            throw new ArgumentNullException(nameof(model));

        return ForTensorsCore(model, options);
    }

    static Batcher<Tensor<TIn>, Tensor<TOut>> ForTensorsCore<TIn, TOut>(
        Func<Tensor<TIn>, CancellationToken, Task<Tensor<TOut>>> model, BatcherOptions? options)
        where TIn : unmanaged
        where TOut : unmanaged
    {
        var element = Tensor.GetElementIdentifier(typeof(TIn))
            ?? throw new NotSupportedException($"{typeof(TIn).FullName} cannot be a tensor element type.");
        if (Tensor.GetElementIdentifier(typeof(TOut)) == null)
            throw new NotSupportedException($"{typeof(TOut).FullName} cannot be a tensor element type.");

        options ??= new BatcherOptions();
        var size = options.Size;
        var key = options.Key;

        Func<Tensor<TIn>, int> rowsOf = size != null ? input => size(input) : input => input.Shape[0];

        return new Batcher<Tensor<TIn>, Tensor<TOut>>(
            async (inputs, cancellation) =>
            {
                var rows = new int[inputs.Count];
                var total = 0L;
                for (var i = 0; i < rows.Length; i++)
                    total += rows[i] = inputs[i].Shape[0];

                var expected = (int)Math.Min(total, int.MaxValue);

                // One call needs no copy either way.
                var joined = inputs.Count == 1 ? inputs[0] : TensorBatch.Join(inputs);
                var result = await model(joined, cancellation).ConfigureAwait(false);

                if (result == null)
                    throw ServingErrors.NoTensor(expected);
                if (result.Rank == 0)
                    throw ServingErrors.RankZero(expected);
                if (result.Shape[0] != total)
                    throw ServingErrors.WrongRows(result.Shape[0], expected);

                return inputs.Count == 1 ? new[] { result } : TensorBatch.Split(result, rows);
            },
            options,
            check: input =>
            {
                if (input == null)
                    throw new ArgumentNullException(nameof(input));
                if (input.Rank == 0)
                    throw ServingErrors.NoDimension();
            },
            size: rowsOf,
            key: input =>
            {
                var shape = new TensorKey(element, input.Shape);
                return key != null ? (shape, key(input)) : shape;
            });
    }

    /// <summary>The element type and the sizes after the first: tensors that can be joined.</summary>
    sealed class TensorKey : IEquatable<TensorKey>
    {
        readonly TruIdentifier element;
        readonly int[] trailing;

        internal TensorKey(TruIdentifier element, IReadOnlyList<int> shape)
        {
            this.element = element;
            trailing = new int[shape.Count - 1];
            for (var i = 0; i < trailing.Length; i++)
                trailing[i] = shape[i + 1];
        }

        public bool Equals(TensorKey? other)
            => other != null && other.element == element && other.trailing.AsSpan().SequenceEqual(trailing);

        public override bool Equals(object? obj) => Equals(obj as TensorKey);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(element);
            foreach (var size in trailing)
                hash.Add(size);
            return hash.ToHashCode();
        }
    }
}

/// <summary>
/// Batches the calls of a function to a model (docs/serving.md). The function keeps its
/// ordinary declaration; its body hands its input to <see cref="RunAsync(TInput, InvocationContext, Priority)"/>
/// and waits. The waiting calls of one key run together, up to
/// <see cref="BatcherOptions.MaximumBatchSize"/> rows, highest priority first and oldest first
/// within one. The model takes a list of inputs and returns a list of results, in order and of the
/// same length. A synchronous model runs on a thread of the pool, not on the thread that reads the
/// connection; an asynchronous one is awaited.
/// </summary>
public sealed class Batcher<TInput, TResult>
{
    enum CallState
    {
        /// <summary>Entering: its size and key are known, it is not in the queue yet.</summary>
        New,
        Waiting,
        Running,
        /// <summary>Answered: a result, a failure, or <c>Busy</c>.</summary>
        Done,
        /// <summary>Ended before its result, by a deadline, a cancel or a closed connection.</summary>
        Ended,
    }

    sealed class Call
    {
        internal readonly TInput Input;
        internal readonly Priority Priority;
        internal readonly CancellationToken Token;
        internal readonly EpConnection? Connection;
        internal readonly TaskCompletionSource<TResult> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Size;
        internal object Key = NoKey;
        internal long Sequence;
        internal long EnteredAt;
        internal CallState State;
        internal RunningBatch? Batch;

        internal CancellationTokenRegistration Registration;
        internal Esiur.Net.NetworkConnection.NetworkConnectionEvent? Closed;
        internal DestroyedEvent? Destroyed;

        internal Call(TInput input, Priority priority, CancellationToken token, EpConnection? connection)
        {
            Input = input;
            Priority = priority;
            Token = token;
            Connection = connection;
        }
    }

    sealed class RunningBatch
    {
        internal readonly List<Call> Calls = new();
        internal readonly CancellationTokenSource Cancellation = new();
        internal long Rows;

        /// <summary>Calls of the batch that have not ended; at 0 the batch's cancellation is signalled.</summary>
        internal int Live;
    }

    sealed class KeyGroup
    {
        internal readonly List<Call> Members = new();
        internal long Rows;
        internal long OldestAt;
        internal Call First = null!;
    }

    /// <summary>The key of inputs that have none: a <see cref="Dictionary{TKey, TValue}"/> takes no null.</summary>
    static readonly object NoKey = new();

    const int LatencyWindow = 1024;
    const int BatchWindow = 128;

    readonly Func<IReadOnlyList<TInput>, CancellationToken, Task<IReadOnlyList<TResult>>> model;
    readonly Action<TInput>? check;
    readonly Func<TInput, int> sizeOf;
    readonly Func<TInput, object?>? keyOf;

    readonly int maximumBatchSize;
    readonly TimeSpan maximumDelay;
    readonly int queueLimit;
    readonly int concurrency;
    readonly TimeProvider time;

    readonly object gate = new();
    readonly List<Call> waiting = new();
    readonly HashSet<RunningBatch> running = new();
    long sequence;
    int runningCalls;
    ulong completed, failed, refused, cancelled;

    readonly double[] latencies = new double[LatencyWindow];
    int latencyCount, latencyNext;
    readonly long[] batchRows = new long[BatchWindow];
    int batchCount, batchNext;

    readonly ITimer statusTimer;
    ITimer? delayTimer;
    ITimer? limitTimer;

    /// <summary>Set by <see cref="CloseAsync"/>: new calls are refused.</summary>
    bool closing;

    /// <summary>Set at the time limit of <see cref="CloseAsync"/>, or once it is done: nothing starts.</summary>
    bool closed;

    bool finished;
    TaskCompletionSource? closeCompletion;

    /// <summary>
    /// A batcher of an asynchronous model, which is awaited with the inputs of a batch and a token
    /// that is signalled when every call of the batch has ended.
    /// </summary>
    public Batcher(Func<IReadOnlyList<TInput>, CancellationToken, Task<IReadOnlyList<TResult>>> model,
        BatcherOptions? options = null)
        : this(model ?? throw new ArgumentNullException(nameof(model)), options ?? new BatcherOptions(),
            check: null, size: null, key: null)
    {
    }

    /// <summary>
    /// A batcher of a synchronous model, which runs on a thread of the pool with the inputs of a
    /// batch and a token that is signalled when every call of the batch has ended.
    /// </summary>
    public Batcher(Func<IReadOnlyList<TInput>, CancellationToken, IReadOnlyList<TResult>> model,
        BatcherOptions? options = null)
        : this(Synchronous(model ?? throw new ArgumentNullException(nameof(model))), options ?? new BatcherOptions(),
            check: null, size: null, key: null)
    {
    }

    internal Batcher(Func<IReadOnlyList<TInput>, CancellationToken, Task<IReadOnlyList<TResult>>> model,
        BatcherOptions options, Action<TInput>? check, Func<TInput, int>? size, Func<TInput, object?>? key)
    {
        if (options.MaximumBatchSize < 1)
            throw new ArgumentOutOfRangeException(nameof(options), options.MaximumBatchSize,
                "MaximumBatchSize has to be at least 1.");
        if (options.MaximumDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), options.MaximumDelay,
                "MaximumDelay cannot be negative.");
        if (options.QueueLimit < 1)
            throw new ArgumentOutOfRangeException(nameof(options), options.QueueLimit,
                "QueueLimit has to be at least 1.");
        if (options.Concurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(options), options.Concurrency,
                "Concurrency has to be at least 1.");
        if (options.StatusInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), options.StatusInterval,
                "StatusInterval has to be above 0.");

        this.model = model;
        this.check = check;

        var givenSize = options.Size;
        var givenKey = options.Key;

        if (size != null)
            sizeOf = size;
        else if (givenSize != null)
            sizeOf = input => givenSize(input!);
        else
            sizeOf = _ => 1;

        if (key != null)
            keyOf = key;
        else if (givenKey != null)
            keyOf = input => givenKey(input!);

        maximumBatchSize = options.MaximumBatchSize;
        maximumDelay = options.MaximumDelay;
        queueLimit = options.QueueLimit;
        concurrency = options.Concurrency;
        time = options.TimeProvider ?? TimeProvider.System;

        Status = new ServingStatus(queueLimit);
        statusTimer = time.CreateTimer(_ => PublishStatus(), null, options.StatusInterval, options.StatusInterval);
    }

    static Func<IReadOnlyList<TInput>, CancellationToken, Task<IReadOnlyList<TResult>>> Synchronous(
        Func<IReadOnlyList<TInput>, CancellationToken, IReadOnlyList<TResult>> model)
        // A batch already runs on a thread of the pool.
        => (inputs, cancellation) => Task.FromResult(model(inputs, cancellation));

    /// <summary>
    /// The load of this batcher, as a resource. The node's author puts it in the warehouse for
    /// peers to see it.
    /// </summary>
    public ServingStatus Status { get; }

    /// <summary>
    /// Runs <paramref name="input"/> in a batch, for the call <paramref name="context"/> serves,
    /// and gives its result. The call leaves the queue, or its result is dropped, when its
    /// deadline passes, its caller cancels it, or its connection closes; the task is then
    /// cancelled, and the node has answered the call already, or cannot. This never throws as it
    /// is called: a refusal (<c>Busy</c>, 52), like any failure, is in the task it returns. A null
    /// <paramref name="context"/> is such a failure.
    /// </summary>
    public Task<TResult> RunAsync(TInput input, InvocationContext context, Priority priority = Priority.Normal)
    {
        if (context == null)
            return Task.FromException<TResult>(new ArgumentNullException(nameof(context)));

        return Enter(input, context.CancellationToken, context.Connection, priority);
    }

    /// <summary>
    /// Runs <paramref name="input"/> in a batch for code that is not serving a call, and gives its
    /// result. The call leaves the queue, or its result is dropped, when
    /// <paramref name="cancellationToken"/> is cancelled; the task is then cancelled. This never
    /// throws as it is called: a refusal (<c>Busy</c>, 52), like any failure, is in the task it
    /// returns.
    /// </summary>
    public Task<TResult> RunAsync(TInput input, CancellationToken cancellationToken, Priority priority = Priority.Normal)
        => Enter(input, cancellationToken, null, priority);

    /// <summary>
    /// Refuses new calls with <c>Busy</c> ("The service is stopping.") and lets those waiting and
    /// running finish. When <paramref name="timeLimit"/> passes first, the calls still waiting or
    /// running are refused the same way, the cancellation of the running batches is signalled, and
    /// the task completes without waiting for their models. Either way the status stops changing.
    /// <see cref="Timeout.InfiniteTimeSpan"/> waits for as long as it takes. Closing again gives
    /// the same task.
    /// </summary>
    public Task CloseAsync(TimeSpan timeLimit)
    {
        if (timeLimit < TimeSpan.Zero && timeLimit != Timeout.InfiniteTimeSpan)
            return Task.FromException(new ArgumentOutOfRangeException(nameof(timeLimit), timeLimit,
                "The time limit cannot be negative."));

        Task task;
        bool finish;

        lock (gate)
        {
            if (closeCompletion != null)
                return closeCompletion.Task;

            closing = true;
            closeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            task = closeCompletion.Task;
            finish = Idle;
        }

        if (finish)
        {
            Finish();
            return task;
        }

        if (timeLimit != Timeout.InfiniteTimeSpan)
        {
            var timer = time.CreateTimer(_ => ForceClose(), null, timeLimit, Timeout.InfiniteTimeSpan);
            lock (gate)
            {
                if (!finished)
                {
                    limitTimer = timer;
                    timer = null;
                }
            }

            timer?.Dispose();
        }

        return task;
    }

    // ---- entering ------------------------------------------------------------------------

    Task<TResult> Enter(TInput input, CancellationToken token, EpConnection? connection, Priority priority)
    {
        Call call;

        try
        {
            if (priority < Priority.Low || priority > Priority.High)
                throw new ArgumentOutOfRangeException(nameof(priority), priority, "There is no such priority.");

            call = new Call(input, priority, token, connection);

            if (token.IsCancellationRequested)
            {
                lock (gate)
                    cancelled++;
                return Task.FromCanceled<TResult>(token);
            }

            // Called once, as the call enters; one that throws fails this call and no other.
            check?.Invoke(input);

            var size = sizeOf(input);
            if (size < 0)
                throw ServingErrors.NegativeSize(size);

            call.Size = size;
            call.Key = keyOf?.Invoke(input) ?? NoKey;
        }
        catch (Exception ex)
        {
            return Task.FromException<TResult>(ex);
        }

        try
        {
            Watch(call);

            // A connection that closed before the batcher listened.
            if (connection != null && !connection.IsConnected)
                End(call);

            Call? displaced = null;
            AsyncException? refusal = null;

            lock (gate)
            {
                // Ended while it was being watched.
                if (call.State != CallState.New)
                    return call.Completion.Task;

                if (closing)
                {
                    refusal = ServingErrors.Stopping();
                }
                else if (waiting.Count >= queueLimit)
                {
                    // The newest waiting call of the lowest priority makes room for one of a higher
                    // priority (docs/serving.md, "Decisions", 4); otherwise this one is refused.
                    displaced = LeastImportant();
                    if (displaced == null || displaced.Priority >= call.Priority)
                    {
                        displaced = null;
                        refusal = ServingErrors.QueueFull(queueLimit);
                    }
                    else
                    {
                        waiting.Remove(displaced);
                        displaced.State = CallState.Done;
                        refused++;
                    }
                }

                if (refusal != null)
                {
                    call.State = CallState.Done;
                    refused++;
                }
                else
                {
                    call.Sequence = sequence++;
                    call.EnteredAt = time.GetTimestamp();
                    call.State = CallState.Waiting;
                    waiting.Add(call);
                }
            }

            if (refusal != null)
            {
                Unwatch(call);
                call.Completion.TrySetException(refusal);
                return call.Completion.Task;
            }

            if (displaced != null)
            {
                Unwatch(displaced);
                displaced.Completion.TrySetException(ServingErrors.QueueFull(queueLimit));
            }

            Schedule();
            return call.Completion.Task;
        }
        catch (Exception ex)
        {
            // Nothing above throws by design; whatever does fails this call.
            End(call);
            call.Completion.TrySetException(ex);
            return call.Completion.Task;
        }
    }

    /// <summary>The newest waiting call of the lowest priority; null when none waits.</summary>
    Call? LeastImportant()
    {
        Call? least = null;
        foreach (var call in waiting)
            if (least == null || call.Priority < least.Priority
                || (call.Priority == least.Priority && call.Sequence > least.Sequence))
                least = call;
        return least;
    }

    /// <summary>
    /// Listens for the end of a call: its token, which fires at its deadline and at a cancel, and
    /// the close of its connection, to <c>OnClose</c> and to <c>OnDestroy</c>, since the connection
    /// of a server's caller raises only the second.
    /// </summary>
    void Watch(Call call)
    {
        if (call.Connection is { } connection)
        {
            call.Closed = _ => End(call);
            call.Destroyed = _ => End(call);
            connection.OnClose += call.Closed;
            connection.OnDestroy += call.Destroyed;
        }

        if (call.Token.CanBeCanceled)
            call.Registration = call.Token.Register(static state =>
            {
                var (batcher, ended) = ((Batcher<TInput, TResult>, Call))state!;
                batcher.End(ended);
            }, (this, call));
    }

    void Unwatch(Call call)
    {
        call.Registration.Unregister();

        if (call.Connection is { } connection)
        {
            connection.OnClose -= call.Closed;
            connection.OnDestroy -= call.Destroyed;
        }
    }

    /// <summary>
    /// A call ended before its result: by its deadline, a cancel or its connection closing. It
    /// leaves the queue, or its result is dropped; a batch all of whose calls have ended is
    /// signalled. The task of the call is cancelled: the node has answered the call already, or
    /// cannot.
    /// </summary>
    bool End(Call call)
    {
        RunningBatch? signal = null;
        bool left;

        lock (gate)
        {
            switch (call.State)
            {
                case CallState.New:
                    left = false;
                    break;
                case CallState.Waiting:
                    waiting.Remove(call);
                    left = true;
                    break;
                case CallState.Running:
                    left = false;
                    if (--call.Batch!.Live == 0)
                        signal = call.Batch;
                    break;
                default:
                    return false;
            }

            call.State = CallState.Ended;
            cancelled++;
        }

        Unwatch(call);
        call.Completion.TrySetCanceled(call.Token.IsCancellationRequested ? call.Token : default);

        if (signal != null)
            Signal(signal);

        if (left)
            Schedule();

        return true;
    }

    static void Signal(RunningBatch batch)
    {
        try
        {
            batch.Cancellation.Cancel();
        }
        catch (Exception ex)
        {
            // What the model runs when it is told does not reach the calls.
            Esiur.Misc.Global.Log(ex);
        }
    }

    // ---- forming batches -----------------------------------------------------------------

    /// <summary>Starts every batch that may start, and sets the timer of the next one that waits for its delay.</summary>
    void Schedule()
    {
        List<RunningBatch>? started = null;
        List<Call>? gone = null;
        bool finish;

        lock (gate)
        {
            if (!closed)
            {
                var now = time.GetTimestamp();

                if (running.Count < concurrency)
                    gone = Disconnected();

                while (running.Count < concurrency && Form(now) is { } batch)
                {
                    running.Add(batch);
                    runningCalls += batch.Calls.Count;
                    batchRows[batchNext] = batch.Rows;
                    batchNext = (batchNext + 1) % BatchWindow;
                    batchCount = Math.Min(batchCount + 1, BatchWindow);
                    (started ??= new List<RunningBatch>()).Add(batch);
                }

                ArmDelay(now);
            }

            finish = closing && Idle;
        }

        if (gone != null)
            foreach (var call in gone)
            {
                Unwatch(call);
                call.Completion.TrySetCanceled();
            }

        if (started != null)
            foreach (var batch in started)
                _ = Task.Run(() => ExecuteAsync(batch));

        if (finish)
            Finish();
    }

    /// <summary>
    /// Takes out of the queue the calls whose connection has closed, as a batch forms; a closed
    /// connection is looked at again here, in case its close was missed.
    /// </summary>
    List<Call>? Disconnected()
    {
        List<Call>? gone = null;

        for (var i = waiting.Count - 1; i >= 0; i--)
        {
            var call = waiting[i];
            if (call.Connection == null || call.Connection.IsConnected)
                continue;

            waiting.RemoveAt(i);
            call.State = CallState.Ended;
            cancelled++;
            (gone ??= new List<Call>()).Add(call);
        }

        return gone;
    }

    /// <summary>
    /// The next batch (docs/serving.md, "Forming a batch"), or null when no key is ready. Of the
    /// first call of each ready key, the one of the highest priority, then the oldest, is chosen
    /// and fixes the key; the waiting calls of that key are added, highest priority first and
    /// oldest first within one, while they fit. One that does not fit is skipped.
    /// </summary>
    RunningBatch? Form(long now)
    {
        if (waiting.Count == 0)
            return null;

        var groups = Groups();
        Call? chosen = null;

        foreach (var group in groups.Values)
            if (Ready(group, now) && (chosen == null || Before(group.First, chosen)))
                chosen = group.First;

        if (chosen == null)
            return null;

        var members = groups[chosen.Key].Members;
        members.Sort((a, b) => Before(a, b) ? -1 : Before(b, a) ? 1 : 0);

        var batch = new RunningBatch();
        batch.Calls.Add(chosen);
        batch.Rows = chosen.Size;

        foreach (var call in members)
        {
            if (call == chosen || batch.Rows + call.Size > maximumBatchSize)
                continue;

            batch.Calls.Add(call);
            batch.Rows += call.Size;
        }

        foreach (var call in batch.Calls)
        {
            waiting.Remove(call);
            call.State = CallState.Running;
            call.Batch = batch;
        }

        batch.Live = batch.Calls.Count;
        return batch;
    }

    Dictionary<object, KeyGroup> Groups()
    {
        var groups = new Dictionary<object, KeyGroup>();

        // The queue is in the order of arrival: the first of a key is its oldest.
        foreach (var call in waiting)
        {
            if (!groups.TryGetValue(call.Key, out var group))
            {
                group = new KeyGroup { OldestAt = call.EnteredAt, First = call };
                groups.Add(call.Key, group);
            }
            else if (Before(call, group.First))
            {
                group.First = call;
            }

            group.Members.Add(call);
            group.Rows += call.Size;
        }

        return groups;
    }

    /// <summary>A key is ready when its calls add up to a batch, or its oldest has waited the delay.</summary>
    bool Ready(KeyGroup group, long now)
        => group.Rows >= maximumBatchSize || time.GetElapsedTime(group.OldestAt, now) >= maximumDelay;

    /// <summary>Whether <paramref name="a"/> runs before <paramref name="b"/>: a higher priority, then older.</summary>
    static bool Before(Call a, Call b)
        => a.Priority > b.Priority || (a.Priority == b.Priority && a.Sequence < b.Sequence);

    /// <summary>Wakes the batcher when the oldest call of a key that waits for its delay has waited it.</summary>
    void ArmDelay(long now)
    {
        if (maximumDelay == TimeSpan.Zero)
            return;

        var due = Timeout.InfiniteTimeSpan;

        if (running.Count < concurrency && waiting.Count > 0)
            foreach (var group in Groups().Values)
            {
                var left = maximumDelay - time.GetElapsedTime(group.OldestAt, now);
                if (left < TimeSpan.Zero)
                    left = TimeSpan.Zero;
                if (due == Timeout.InfiniteTimeSpan || left < due)
                    due = left;
            }

        if (due == Timeout.InfiniteTimeSpan && delayTimer == null)
            return;

        delayTimer ??= time.CreateTimer(_ => Schedule(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        delayTimer.Change(due, Timeout.InfiniteTimeSpan);
    }

    // ---- running batches -----------------------------------------------------------------

    async Task ExecuteAsync(RunningBatch batch)
    {
        var inputs = new TInput[batch.Calls.Count];
        for (var i = 0; i < inputs.Length; i++)
            inputs[i] = batch.Calls[i].Input;

        IReadOnlyList<TResult>? results = null;
        Exception? error = null;

        try
        {
            results = await model(inputs, batch.Cancellation.Token).ConfigureAwait(false);

            if (results == null)
                error = ServingErrors.NoResults(inputs.Length);
            else if (results.Count != inputs.Length)
                error = ServingErrors.WrongResultCount(results.Count, inputs.Length);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var answered = new List<int>(inputs.Length);

        lock (gate)
        {
            var now = time.GetTimestamp();

            running.Remove(batch);
            runningCalls -= batch.Calls.Count;

            for (var i = 0; i < batch.Calls.Count; i++)
            {
                var call = batch.Calls[i];

                // Ended while the batch ran: its result is dropped.
                if (call.State != CallState.Running)
                    continue;

                call.State = CallState.Done;
                answered.Add(i);

                if (error != null)
                {
                    failed++;
                }
                else
                {
                    completed++;
                    latencies[latencyNext] = time.GetElapsedTime(call.EnteredAt, now).TotalMilliseconds;
                    latencyNext = (latencyNext + 1) % LatencyWindow;
                    latencyCount = Math.Min(latencyCount + 1, LatencyWindow);
                }
            }
        }

        foreach (var i in answered)
        {
            var call = batch.Calls[i];
            Unwatch(call);

            if (error != null)
                call.Completion.TrySetException(error);
            else
                call.Completion.TrySetResult(results![i]);
        }

        // The cancellation is not disposed: a call that ended, or closing, may still signal it,
        // and it holds no timer.
        Schedule();
    }

    // ---- closing -------------------------------------------------------------------------

    bool Idle => waiting.Count == 0 && running.Count == 0;

    /// <summary>The time limit of <see cref="CloseAsync"/> passed: what still waits or runs is refused.</summary>
    void ForceClose()
    {
        var refusedCalls = new List<Call>();
        var signalled = new List<RunningBatch>();

        lock (gate)
        {
            if (closed)
                return;

            closed = true;

            foreach (var call in waiting)
            {
                call.State = CallState.Done;
                refused++;
                refusedCalls.Add(call);
            }

            waiting.Clear();

            foreach (var batch in running)
            {
                foreach (var call in batch.Calls)
                {
                    if (call.State != CallState.Running)
                        continue;

                    call.State = CallState.Done;
                    refused++;
                    refusedCalls.Add(call);
                }

                signalled.Add(batch);
            }
        }

        foreach (var call in refusedCalls)
        {
            Unwatch(call);
            call.Completion.TrySetException(ServingErrors.Stopping());
        }

        foreach (var batch in signalled)
            Signal(batch);

        Finish();
    }

    /// <summary>Closing is done: the timers stop, the status keeps its last values.</summary>
    void Finish()
    {
        ITimer? delay, limit;
        TaskCompletionSource? completion;

        lock (gate)
        {
            if (finished)
                return;

            finished = true;
            closed = true;
            delay = delayTimer;
            limit = limitTimer;
            completion = closeCompletion;
        }

        statusTimer.Dispose();
        delay?.Dispose();
        limit?.Dispose();
        completion?.TrySetResult();
    }

    // ---- status --------------------------------------------------------------------------

    void PublishStatus()
    {
        StatusSnapshot snapshot;

        lock (gate)
        {
            if (finished)
                return;

            var sorted = new double[latencyCount];
            Array.Copy(latencies, sorted, latencyCount);
            Array.Sort(sorted);

            double meanRows = 0;
            for (var i = 0; i < batchCount; i++)
                meanRows += batchRows[i];
            if (batchCount > 0)
                meanRows /= batchCount;

            snapshot = new StatusSnapshot(waiting.Count, runningCalls, completed, failed, refused, cancelled,
                Percentile(sorted, 50), Percentile(sorted, 95), Percentile(sorted, 99), meanRows);
        }

        Status.Publish(snapshot);
    }

    /// <summary>The nearest-rank percentile of sorted values; 0 for none.</summary>
    internal static double Percentile(double[] sorted, int percent)
    {
        if (sorted.Length == 0)
            return 0;

        var rank = (int)Math.Ceiling(percent / 100.0 * sorted.Length);
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }
}
