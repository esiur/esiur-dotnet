using Esiur.Core;

namespace Esiur.Serving;

/// <summary>The errors of a batcher, with the texts docs/serving.md gives them.</summary>
internal static class ServingErrors
{
    /// <summary>A call refused because the queue is full ("When the queue is full").</summary>
    internal static AsyncException QueueFull(int limit)
        => Busy($"The queue is full: {limit} calls are waiting.");

    /// <summary>A call refused because the batcher is closing or closed ("Stopping").</summary>
    internal static AsyncException Stopping()
        => Busy("The service is stopping.");

    /// <summary>An Execution error with code <c>Busy</c>, which reaches the caller as 52.</summary>
    static AsyncException Busy(string message)
        => new(ErrorType.Exception, (ushort)ExceptionCode.Busy, message);

    internal static InvalidOperationException WrongResultCount(int returned, int expected)
        => new($"The model returned {returned} results; {expected} were expected.");

    internal static InvalidOperationException NoResults(int expected)
        => new($"The model returned no results; {expected} were expected.");

    internal static InvalidOperationException WrongRows(int returned, int expected)
        => new($"The model returned {returned} rows; {expected} were expected.");

    internal static InvalidOperationException RankZero(int expected)
        => new($"The model returned a tensor of rank 0; {expected} rows were expected.");

    internal static InvalidOperationException NoTensor(int expected)
        => new($"The model returned no tensor; {expected} rows were expected.");

    internal static ArgumentException NoDimension()
        => new("A tensor of rank 0 has no dimension to join along.");

    internal static ArgumentException NegativeSize(int size)
        => new($"The size of an input cannot be negative: {size}.");
}
