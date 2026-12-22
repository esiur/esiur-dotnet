using Esiur.Security.Permissions;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Esiur.Security.RateLimiting;

/// <summary>Whose requests a <see cref="BurstRatePolicy"/> counts together.</summary>
public enum RatePartition
{
    /// <summary>
    /// The account a session authenticated as, on however many connections; the address of a
    /// peer that did not authenticate. Opening another connection does not start a new count.
    /// </summary>
    Peer,

    /// <summary>The peer's address, whatever account it uses.</summary>
    Address,

    /// <summary>
    /// Each connection on its own. A peer multiplies its allowance by the connections it opens,
    /// and starts again by reconnecting: for limits that only smooth a well-behaved client.
    /// </summary>
    Connection,
}

/// <summary>
/// Per-peer, per-member token-bucket policy with bounded delayed reservations.
/// </summary>
public sealed class BurstRatePolicy : RatePolicy
{
    sealed class Bucket
    {
        public readonly object Sync = new object();
        public double Tokens;
        public long LastTimestamp;
        public int Queued;

        public Bucket(double tokens, long timestamp)
        {
            Tokens = tokens;
            LastTimestamp = timestamp;
        }
    }

    sealed class ConnectionBuckets
    {
        public readonly ConcurrentDictionary<string, Bucket> Values
            = new ConcurrentDictionary<string, Bucket>(StringComparer.Ordinal);
    }

    readonly ConditionalWeakTable<object, ConnectionBuckets> _connections
        = new ConditionalWeakTable<object, ConnectionBuckets>();

    readonly ConcurrentDictionary<string, ConnectionBuckets> _partitions
        = new ConcurrentDictionary<string, ConnectionBuckets>(StringComparer.Ordinal);

    // What every peer past MaximumPartitions shares.
    readonly ConnectionBuckets _overflow = new ConnectionBuckets();

    /// <summary>
    /// Whose requests are counted together. <see cref="RatePartition.Peer"/> by default.
    /// </summary>
    public RatePartition Partition { get; set; } = RatePartition.Peer;

    /// <summary>
    /// How many accounts and addresses are counted apart. Those that have their whole allowance
    /// back are forgotten first; past the limit the rest share one count, so that peers with
    /// many addresses cannot grow the table without bound. 65536 by default.
    /// </summary>
    public int MaximumPartitions { get; set; } = 65536;

    /// <summary>
    /// Number of permits replenished during each period.
    /// </summary>
    public int PermitLimit { get; set; } = 100;

    /// <summary>
    /// Replenishment period for <see cref="PermitLimit"/>.
    /// </summary>
    public TimeSpan Period { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Additional permits available for an immediate burst.
    /// </summary>
    public int BurstLimit { get; set; }

    /// <summary>
    /// Maximum number of delayed reservations per peer and member.
    /// Further requests are denied until queue positions become available.
    /// </summary>
    public int QueueLimit { get; set; }

    public BurstRatePolicy()
    {
    }

    public BurstRatePolicy(string name) : base(name)
    {
    }

    public override Ruling Applicable(RateControlContext context)
    {
        Validate();

        var capacity = checked(PermitLimit + BurstLimit);
        var now = Stopwatch.GetTimestamp();
        var key = $"{(int)context.Action}:{context.Member.Fullname}";
        var buckets = BucketsOf(context, now, capacity);
        var bucket = buckets.Values.GetOrAdd(key, _ => new Bucket(capacity, now));

        TimeSpan delay;

        lock (bucket.Sync)
        {
            Replenish(bucket, now, capacity);

            if (bucket.Tokens >= 1d)
            {
                bucket.Tokens -= 1d;
                return Ruling.Allowed;
            }

            if (QueueLimit == 0 || bucket.Queued >= QueueLimit)
                return Ruling.Denied;

            bucket.Tokens -= 1d;
            bucket.Queued++;

            var seconds = -bucket.Tokens * Period.TotalSeconds / PermitLimit;
            delay = TimeSpan.FromSeconds(Math.Max(0d, seconds));
            context.Delay = delay;
        }

        _ = ReleaseQueuePositionAsync(bucket, delay);
        return Ruling.Allowed;
    }

    ConnectionBuckets BucketsOf(RateControlContext context, long now, int capacity)
    {
        var partition = PartitionKey(context);
        if (partition == null)
            return _connections.GetValue(context.Connection, _ => new ConnectionBuckets());

        if (_partitions.TryGetValue(partition, out var known))
            return known;

        if (MaximumPartitions > 0 && _partitions.Count >= MaximumPartitions)
        {
            Prune(now, capacity);
            if (_partitions.Count >= MaximumPartitions)
                return _overflow;
        }

        return _partitions.GetOrAdd(partition, _ => new ConnectionBuckets());
    }

    string? PartitionKey(RateControlContext context)
    {
        if (Partition == RatePartition.Connection)
            return null;

        var identity = context.Session.RemoteIdentity;
        if (Partition == RatePartition.Peer && context.Session.Authenticated && !string.IsNullOrEmpty(identity))
            return "id:" + identity;

        // A connection with no address, as in a test or over a transport that has none, is
        // counted on its own.
        var address = context.Connection.RemoteEndPoint?.Address;
        return address == null ? null : "ip:" + address;
    }

    // A bucket that has its whole allowance back and nothing queued is what a new one would be.
    void Prune(long now, int capacity)
    {
        foreach (var entry in _partitions)
        {
            var idle = true;
            foreach (var bucket in entry.Value.Values.Values)
            {
                lock (bucket.Sync)
                {
                    Replenish(bucket, now, capacity);
                    if (bucket.Queued > 0 || bucket.Tokens < capacity)
                    {
                        idle = false;
                        break;
                    }
                }
            }

            if (idle)
                _partitions.TryRemove(entry.Key, out _);
        }
    }

    void Validate()
    {
        if (PermitLimit <= 0)
            throw new InvalidOperationException("PermitLimit must be greater than zero.");
        if (Period <= TimeSpan.Zero)
            throw new InvalidOperationException("Period must be greater than zero.");
        if (BurstLimit < 0)
            throw new InvalidOperationException("BurstLimit cannot be negative.");
        if (QueueLimit < 0)
            throw new InvalidOperationException("QueueLimit cannot be negative.");
        if (MaximumPartitions < 0)
            throw new InvalidOperationException("MaximumPartitions cannot be negative.");
    }

    void Replenish(Bucket bucket, long now, int capacity)
    {
        var elapsedTicks = now - bucket.LastTimestamp;
        if (elapsedTicks <= 0)
            return;

        var elapsedSeconds = (double)elapsedTicks / Stopwatch.Frequency;
        var replenished = elapsedSeconds * PermitLimit / Period.TotalSeconds;
        bucket.Tokens = Math.Min(capacity, bucket.Tokens + replenished);
        bucket.LastTimestamp = now;
    }

    static async Task ReleaseQueuePositionAsync(Bucket bucket, TimeSpan delay)
    {
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay).ConfigureAwait(false);

        lock (bucket.Sync)
        {
            if (bucket.Queued > 0)
                bucket.Queued--;
        }
    }
}
