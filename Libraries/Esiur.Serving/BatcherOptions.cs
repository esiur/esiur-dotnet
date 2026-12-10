namespace Esiur.Serving;

/// <summary>
/// The options of a <see cref="Batcher{TInput, TResult}"/> (docs/serving.md, "Options"). They are
/// read once, when the batcher is made.
/// </summary>
public sealed class BatcherOptions
{
    /// <summary>
    /// Rows in one batch, 32 by default. A single call with more rows runs alone.
    /// </summary>
    public int MaximumBatchSize { get; set; } = 32;

    /// <summary>
    /// How long a free model waits for a batch to fill, counted from the oldest waiting call of a
    /// key. Zero, the default, starts a batch as soon as the model is free, with whatever waits.
    /// </summary>
    public TimeSpan MaximumDelay { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Calls that may wait, 256 by default. Those in a running batch are not counted. A call that
    /// finds the queue full is refused with <c>Busy</c>, or takes the place of a waiting call of a
    /// lower priority, which is refused instead.
    /// </summary>
    public int QueueLimit { get; set; } = 256;

    /// <summary>Batches that may run at once, 1 by default.</summary>
    public int Concurrency { get; set; } = 1;

    /// <summary>
    /// How many rows an input counts for; called once, as a call enters the queue. By default 1
    /// for each call, and the first size of the tensor for <see cref="Batcher.ForTensors{TIn, TOut}(Func{Data.Tensor{TIn}, CancellationToken, Data.Tensor{TOut}}, BatcherOptions?)"/>.
    /// A size that throws, or is negative, fails that call and no other.
    /// </summary>
    public Func<object, int>? Size { get; set; }

    /// <summary>
    /// Inputs run together only if their keys are equal (<see cref="object.Equals(object, object)"/>);
    /// called once, as a call enters the queue. By default every input has the same key. For
    /// tensors the element type and the sizes after the first are always part of the key, and
    /// this one is added to them. A key that throws fails that call and no other.
    /// </summary>
    public Func<object, object?>? Key { get; set; }

    /// <summary>
    /// How often, at most, a property of <see cref="ServingStatus"/> is set; 500 ms by default.
    /// It is set only when it has changed.
    /// </summary>
    public TimeSpan StatusInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The clock and the timers of the batcher; the tests give one they control.</summary>
    internal TimeProvider? TimeProvider { get; set; }
}
