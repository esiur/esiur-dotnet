namespace Esiur.Serving;

/// <summary>
/// How soon a call to a <see cref="Batcher{TInput, TResult}"/> runs (docs/serving.md, "Priority").
/// Priorities are strict: a waiting call of a higher priority always goes first. The function that
/// hands its arguments to the batcher decides, by the caller, by an argument, or by which
/// function was called.
/// </summary>
public enum Priority
{
    /// <summary>Runs when no call of a higher priority waits; refused first when the queue is full.</summary>
    Low,

    /// <summary>The default.</summary>
    Normal,

    /// <summary>Runs before every waiting call of a lower priority.</summary>
    High,
}
