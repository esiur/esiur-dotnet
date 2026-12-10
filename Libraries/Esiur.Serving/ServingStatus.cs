using Esiur.Resource;

namespace Esiur.Serving;

/// <summary>
/// The load of a <see cref="Batcher{TInput, TResult}"/>, as a resource (docs/serving.md, "Status").
/// The node's author decides whether peers see it, by putting it in the warehouse. Every property
/// is read-only and has no setter, since a node lets a peer write any property that has one. A
/// property is set at most once each <see cref="BatcherOptions.StatusInterval"/>, and only when it
/// has changed; closing the batcher stops that and leaves the last values.
/// </summary>
[Resource]
public partial class ServingStatus
{
    readonly object gate = new();

    int queueDepth;
    readonly int queueLimit;
    int running;
    ulong completed, failed, refused, cancelled;
    double latencyP50, latencyP95, latencyP99, batchSize;

    internal ServingStatus(int queueLimit)
    {
        this.queueLimit = queueLimit;
    }

    /// <summary>Calls waiting.</summary>
    [Export("queueDepth")]
    public int QueueDepth { get { lock (gate) return queueDepth; } }

    /// <summary>The option <see cref="BatcherOptions.QueueLimit"/>.</summary>
    [Export("queueLimit")]
    public int QueueLimit => queueLimit;

    /// <summary>Calls in running batches.</summary>
    [Export("running")]
    public int Running { get { lock (gate) return running; } }

    /// <summary>Calls that got a result, since the start.</summary>
    [Export("completed")]
    public ulong Completed { get { lock (gate) return completed; } }

    /// <summary>Calls whose batch failed.</summary>
    [Export("failed")]
    public ulong Failed { get { lock (gate) return failed; } }

    /// <summary>Calls answered <c>Busy</c>.</summary>
    [Export("refused")]
    public ulong Refused { get { lock (gate) return refused; } }

    /// <summary>Calls that ended before their result: by a deadline, a cancel or a closed connection.</summary>
    [Export("cancelled")]
    public ulong Cancelled { get { lock (gate) return cancelled; } }

    /// <summary>
    /// The median of the milliseconds from entering the queue to the result, over the last 1,024
    /// completed calls; 0 before the first.
    /// </summary>
    [Export("latencyP50")]
    public double LatencyP50 { get { lock (gate) return latencyP50; } }

    /// <summary>The 95th percentile of the same.</summary>
    [Export("latencyP95")]
    public double LatencyP95 { get { lock (gate) return latencyP95; } }

    /// <summary>The 99th percentile of the same.</summary>
    [Export("latencyP99")]
    public double LatencyP99 { get { lock (gate) return latencyP99; } }

    /// <summary>The mean rows per batch, over the last 128 batches; 0 before the first.</summary>
    [Export("batchSize")]
    public double BatchSize { get { lock (gate) return batchSize; } }

    /// <summary>
    /// Sets the values that changed, and tells the peers that watch each of them.
    /// </summary>
    internal void Publish(in StatusSnapshot now)
    {
        List<string>? changed = null;

        lock (gate)
        {
            Set(ref queueDepth, now.QueueDepth, "queueDepth", ref changed);
            Set(ref running, now.Running, "running", ref changed);
            Set(ref completed, now.Completed, "completed", ref changed);
            Set(ref failed, now.Failed, "failed", ref changed);
            Set(ref refused, now.Refused, "refused", ref changed);
            Set(ref cancelled, now.Cancelled, "cancelled", ref changed);
            Set(ref latencyP50, now.LatencyP50, "latencyP50", ref changed);
            Set(ref latencyP95, now.LatencyP95, "latencyP95", ref changed);
            Set(ref latencyP99, now.LatencyP99, "latencyP99", ref changed);
            Set(ref batchSize, now.BatchSize, "batchSize", ref changed);
        }

        if (changed == null)
            return;

        var instance = Instance;
        if (instance == null)
            return;

        foreach (var name in changed)
        {
            try
            {
                instance.Modified(name);
            }
            catch (Exception ex)
            {
                // A peer that cannot be told does not stop the others, nor the batcher.
                Esiur.Misc.Global.Log(ex);
            }
        }
    }

    static void Set<T>(ref T field, T value, string name, ref List<string>? changed) where T : IEquatable<T>
    {
        if (field.Equals(value))
            return;

        field = value;
        (changed ??= new List<string>()).Add(name);
    }
}

/// <summary>The values of a <see cref="ServingStatus"/> at one moment.</summary>
internal readonly record struct StatusSnapshot(
    int QueueDepth,
    int Running,
    ulong Completed,
    ulong Failed,
    ulong Refused,
    ulong Cancelled,
    double LatencyP50,
    double LatencyP95,
    double LatencyP99,
    double BatchSize);
