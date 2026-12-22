using System;

namespace Esiur.Resource;

/// <summary>
/// Runtime configuration owned by a Warehouse instance.
/// </summary>
public sealed class WarehouseConfiguration
{
    public RateControlConfiguration RateControl { get; set; } = new RateControlConfiguration();
    public ParserConfiguration Parser { get; set; } = new ParserConfiguration();
    public ResourceAttachmentConfiguration ResourceAttachments { get; set; } = new ResourceAttachmentConfiguration();
    public ConnectionConfiguration Connections { get; set; } = new ConnectionConfiguration();
    public EncryptionConfiguration Encryption { get; set; } = new EncryptionConfiguration();

    /// <summary>
    /// Bytes of the result leases the process holds, on all connections of this warehouse
    /// (docs/tensor-arguments.md, "Limits and memory bounds"). A result lease past it is not
    /// created and the call is answered with the Execution error <c>ParserLimitExceeded</c>.
    /// Default 1 GiB; zero disables the limit.
    /// </summary>
    public long MaximumLeasedBytes { get; set; } = 1L << 30;

    /// <summary>
    /// Bytes of the leased arguments being loaded or held by the calls in progress, on all
    /// connections of this warehouse together (docs/tensor-arguments.md, "Limits and memory
    /// bounds"), beside <c>MaximumArgumentLoad</c> of each connection, which admits a call first.
    /// A call that alone is above it is answered Management <c>ParserLimitExceeded</c> before any
    /// read; one that fits alone but not beside the others waits, first come first served across
    /// the connections, and is answered Management <c>Timeout</c> after the connection's
    /// <c>LeaseStallTimeout</c>. Default 1 GiB; zero disables the limit.
    /// </summary>
    public long MaximumArgumentLoad { get; set; } = 1L << 30;

    /// <summary>The count and the queue of <see cref="MaximumArgumentLoad"/>.</summary>
    internal Esiur.Protocol.ProcessArgumentLoads ArgumentLoads { get; } = new();

    long leasedBytes;

    /// <summary>Bytes of the result leases held now, on all connections of this warehouse.</summary>
    internal long LeasedBytes => System.Threading.Interlocked.Read(ref leasedBytes);

    /// <summary>Counts <paramref name="bytes"/> of result leases; false, counting nothing, past <see cref="MaximumLeasedBytes"/>.</summary>
    internal bool ReserveLeasedBytes(long bytes)
    {
        if (bytes <= 0)
            return true;

        while (true)
        {
            var current = System.Threading.Interlocked.Read(ref leasedBytes);
            var bound = MaximumLeasedBytes;

            if (bound > 0 && current + bytes > bound)
                return false;

            if (System.Threading.Interlocked.CompareExchange(ref leasedBytes, current + bytes, current) == current)
                return true;
        }
    }

    /// <summary>Takes back what <see cref="ReserveLeasedBytes"/> counted.</summary>
    internal void ReleaseLeasedBytes(long bytes)
    {
        if (bytes <= 0)
            return;

        while (true)
        {
            var current = System.Threading.Interlocked.Read(ref leasedBytes);
            var next = Math.Max(0, current - bytes);

            if (System.Threading.Interlocked.CompareExchange(ref leasedBytes, next, current) == current)
                return;
        }
    }
}

/// <summary>
/// Bounds encrypted transport records before any peer-controlled allocation occurs.
/// A value of zero disables the limit.
/// </summary>
public sealed class EncryptionConfiguration
{
    public uint MaximumRecordSize { get; set; } = 8 * 1024 * 1024 + 1024;
}

/// <summary>
/// Limits memory and object amplification while parsing untrusted packets.
/// A value of zero disables the corresponding limit.
/// </summary>
public sealed class ParserConfiguration
{
    /// <summary>Default maximum nesting depth for TRU type metadata.</summary>
    public const int DefaultMaximumTypeMetadataDepth = 64;

    /// <summary>Default maximum nesting depth of a value.</summary>
    public const int DefaultMaximumValueDepth = 128;

    /// <summary>Maximum declared TDU payload retained for one packet.</summary>
    public uint MaximumPacketSize { get; set; } = 8 * 1024 * 1024;

    /// <summary>Maximum allocation produced by one decoded value.</summary>
    public uint MaximumAllocationSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>Maximum number of values decoded into one collection.</summary>
    public int MaximumCollectionItems { get; set; } = 65_536;

    /// <summary>
    /// Maximum number of nested TRU type-metadata nodes, including the root node.
    /// A value of zero disables the limit.
    /// </summary>
    public int MaximumTypeMetadataDepth { get; set; } = DefaultMaximumTypeMetadataDepth;

    /// <summary>
    /// Maximum number of values inside one another, including the outermost: the lists, maps,
    /// tuples and records of a received value. A value of zero disables the limit; a value that
    /// the stack of the thread cannot hold is refused all the same.
    /// </summary>
    public int MaximumValueDepth { get; set; } = DefaultMaximumValueDepth;

    /// <summary>
    /// Maximum type definitions a Warehouse keeps from peers. It keeps each one it receives for
    /// as long as it lives, so without a bound a peer could fill its memory with definitions.
    /// Past the limit a definition not seen before is refused. A value of zero disables the limit.
    /// </summary>
    public int MaximumRemoteTypeDefs { get; set; } = 16_384;

    /// <summary>Default for <see cref="MaximumWireTypes"/>.</summary>
    public const int DefaultMaximumWireTypes = 4096;

    /// <summary>
    /// Maximum number of generic and array types this process makes for the type metadata of
    /// received values: a typed list, map or tuple of a shape none of its own definitions has.
    /// The runtime never frees such a type, so without a bound a peer could have it make them
    /// until memory runs out. Past the limit a value of a new shape is refused; shapes seen
    /// before, and those of this node's definitions, are not. Counted for the process, since
    /// that is what holds the types. A value of zero disables the limit.
    /// </summary>
    public int MaximumWireTypes { get; set; } = DefaultMaximumWireTypes;
}

/// <summary>
/// Limits resources imported from, or attached by, one remote connection.
/// A value of zero disables the corresponding limit.
/// </summary>
public sealed class ResourceAttachmentConfiguration
{
    public int MaximumAttachedResourcesPerConnection { get; set; } = 4_096;
    public int MaximumPendingAttachmentsPerConnection { get; set; } = 128;
    public bool RejectDuplicateAttachments { get; set; } = true;
}

/// <summary>
/// Configures network connection admission limits.
/// A value of zero disables the corresponding limit.
/// </summary>
public sealed class ConnectionConfiguration
{
    /// <summary>Maximum concurrent connections admitted by one EP server.</summary>
    public int MaximumConnections { get; set; } = 1_024;

    public int MaximumConnectionsPerIpAddress { get; set; } = 64;

    /// <summary>
    /// Maximum calls one connection may have in progress at once, streams included. A call past
    /// it is answered <c>RateLimitExceeded</c>, so that a peer cannot have a node run, and hold
    /// the arguments of, as many calls as it can send.
    /// </summary>
    public int MaximumCallsPerConnection { get; set; } = 1_024;

    /// <summary>
    /// Maximum connection attempts admitted by one EP server during
    /// <see cref="ConnectionAttemptWindow"/>. This also bounds clients that rotate IP
    /// addresses. A value of zero disables the limit.
    /// </summary>
    public int MaximumConnectionAttempts { get; set; } = 4_096;

    /// <summary>
    /// Maximum connection attempts admitted from one IP during
    /// <see cref="ConnectionAttemptWindow"/>. This limits repeated pre-authentication
    /// cryptographic and identity-lookup work. A value of zero disables the limit.
    /// </summary>
    public int MaximumConnectionAttemptsPerIpAddress { get; set; } = 120;

    public TimeSpan ConnectionAttemptWindow { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Configures how repeated rate-control denials affect an EP connection.
/// </summary>
public sealed class RateControlConfiguration
{
    /// <summary>
    /// Number of denials within <see cref="DenialWindow"/> that blocks the connection.
    /// Set to zero to disable connection blocking.
    /// </summary>
    public int DenialsBeforeConnectionBlock { get; set; } = 5;

    /// <summary>
    /// Window in which denials are accumulated for connection blocking.
    /// </summary>
    public TimeSpan DenialWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Delay before a blocked connection is closed, allowing its final error reply to flush.
    /// </summary>
    public TimeSpan ConnectionBlockDelay { get; set; } = TimeSpan.FromMilliseconds(100);
}
