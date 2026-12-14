#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Esiur.Data;

namespace Esiur.Protocol;

/// <summary>
/// A rank-1 <c>UInt8</c> tensor whose elements are read on demand from a file or a seekable
/// stream (docs/file-transfer.md, decisions 3 and 4): what a function returns, or a .NET caller
/// passes, to send a file without loading it. Made by <see cref="TensorLease.FromFile"/> and
/// <see cref="TensorLease.FromStream"/>.
/// <para>
/// On the wire it is a tensor <c>UInt8[Length]</c> like any other: always sent as a head and
/// served by a lease, whatever its size, and inline as an empty tensor when it has no element.
/// It is valid where a head is (an argument of a call, a field or element of a record or tuple
/// that is one, the return value); anywhere else it cannot be composed.
/// </para>
/// <para>
/// <b>Snapshot.</b> A source is never copied (<see cref="EpConnection.LeaseCopies"/> does not
/// apply to it). Whoever makes one vouches that its bytes do not change while it is leased. A
/// file is opened once, with <see cref="FileShare.Read"/>, so that writers are refused where the
/// system enforces it (Windows); elsewhere it is the caller's word. A stream is the caller's word
/// alone. A read past the end of a
/// file that became shorter than its recorded length fails that read with
/// <c>TransferFailed</c> and ends the lease.
/// </para>
/// <para>
/// <b>Lifetime.</b> The first message that leases the source takes it over: the file, or the
/// stream unless it was given with <c>leaveOpen</c>, is closed exactly once, when the last lease
/// of it ends (released by the holder, <see cref="EpConnection.LeaseIdleTimeout"/>, the end of
/// the call for an argument, the close of the connection), or when the message fails before a
/// lease was made (a result that cannot be composed, a session that ended first, a call that
/// fails locally, an empty source sent inline). <see cref="Dispose"/> before it is sent closes
/// it; after, it does nothing. A source may be leased again while it is open, by a later
/// message or a return to its owner; each lease keeps it open.
/// </para>
/// </summary>
public sealed class TensorSource : IDisposable, IAsyncDisposable
{
    readonly SourceReader reader;
    readonly object sync = new();

    /// <summary>Leases (and local handles) that keep it open, besides the maker's own until it is sent.</summary>
    int refs = 1;
    bool claimed;
    bool closed;
    long served;

    TensorSource(SourceReader reader, long length)
    {
        if (length < 0 || length > int.MaxValue)
        {
            reader.Close();
            throw new ArgumentOutOfRangeException(nameof(length), length < 0
                ? "A length is 0 or more."
                : $"A source of {length} bytes is more than a tensor of this library holds (2^31 - 1 elements).");
        }

        this.reader = reader;
        Length = length;

        // A tensor without elements has no head: it is sent inline, as an empty tensor.
        Head = length > 0 ? new TensorHead(TruIdentifier.UInt8, (int)length) : null;
    }

    /// <summary>The number of bytes, which is the element count of the tensor.</summary>
    public long Length { get; }

    /// <summary>
    /// The head the source is sent with: <c>Tensor&lt;UInt8&gt;[Length]</c>; null for an empty
    /// source, which has no head and is sent inline as an empty tensor.
    /// </summary>
    public TensorHead? Head { get; }

    /// <summary>Whether the file or stream is closed (or, with <c>leaveOpen</c>, let go).</summary>
    public bool IsClosed
    {
        get { lock (sync) return closed; }
    }

    /// <summary>
    /// The highest offset served so far, reads by this side's own local handles included: the end
    /// of the furthest region read. It never goes back when a holder reads a region twice.
    /// </summary>
    public long ServedBytes => Interlocked.Read(ref served);

    /// <summary>
    /// Told <see cref="ServedBytes"/> and <see cref="Length"/> each time a read raises it, on the
    /// thread that completed the read. Progress of an upload for the caller that owns it.
    /// </summary>
    public Action<long, long>? Progress { get; set; }

    /// <summary>Closes the source if no message took it over yet; once it was sent, does nothing.</summary>
    public void Dispose()
    {
        bool close;

        lock (sync)
        {
            if (claimed || closed)
                return;

            claimed = true;
            close = --refs == 0;
            if (close)
                closed = true;
        }

        if (close)
            reader.Close();
    }

    /// <inheritdoc cref="Dispose"/>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }

    /// <summary><c>TensorSource: Tensor&lt;UInt8&gt;[1024]</c>.</summary>
    public override string ToString() => $"TensorSource: Tensor<UInt8>[{Length}]";

    // ---- made by TensorLease ----

    internal static TensorSource OpenFile(string path)
    {
        if (path == null)
            throw new ArgumentNullException(nameof(path));

        // Opened once, for reading, refusing writers where the system enforces sharing. No
        // buffer: every read is a region the lease serves once.
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);

        long length;
        try
        {
            length = file.Length;
        }
        catch
        {
            file.Dispose();
            throw;
        }

        return new TensorSource(new StreamReader(file, 0, leaveOpen: false), length);
    }

    internal static TensorSource OverStream(Stream stream, long length, bool leaveOpen)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("A source stream must be readable and seekable.", nameof(stream));

        var origin = stream.Position;

        if (length < 0 || origin + length > stream.Length)
            throw new ArgumentOutOfRangeException(nameof(length),
                $"The stream has {stream.Length - origin} bytes after its position, not {length}.");

        return new TensorSource(new StreamReader(stream, origin, leaveOpen), length);
    }

    // ---- the lease table's side ----

    /// <summary>Taken by a lease, or a local handle: false when it is closed.</summary>
    internal bool Acquire()
    {
        lock (sync)
        {
            if (closed)
                return false;

            // The first lease takes over the maker's own reference.
            if (!claimed)
                claimed = true;
            else
                refs++;

            return true;
        }
    }

    /// <summary>Given back by a lease that ended, or a local handle; the last one closes the source.</summary>
    internal void Release()
    {
        lock (sync)
        {
            if (closed || --refs > 0)
                return;

            closed = true;
        }

        reader.Close();
    }

    /// <summary>Whether no message took it over yet.</summary>
    internal bool IsClaimed
    {
        get { lock (sync) return claimed; }
    }

    /// <summary>
    /// Reads <paramref name="count"/> bytes at <paramref name="offset"/>. Fails when the source is
    /// closed, or ends before them. The exception is for the local log; the peer is told only that
    /// the source could not be read.
    /// </summary>
    internal async Task<byte[]> ReadAsync(long offset, int count)
    {
        if (offset < 0 || count < 0 || offset + count > Length)
            throw new ArgumentOutOfRangeException(nameof(offset),
                $"No region of {count} bytes at {offset} in a source of {Length}.");

        var buffer = new byte[count];

        if (count > 0)
            await reader.ReadExactly(offset, buffer).ConfigureAwait(false);

        var end = offset + count;
        long seen;

        while ((seen = Interlocked.Read(ref served)) < end)
        {
            if (Interlocked.CompareExchange(ref served, end, seen) == seen)
            {
                Progress?.Invoke(end, Length);
                break;
            }
        }

        return buffer;
    }

    /// <summary>Count of times the file or stream was closed; 0 or 1. For tests.</summary>
    internal int ClosedCount => reader.ClosedCount;

    // ---- readers ----

    abstract class SourceReader
    {
        int closedCount;

        internal int ClosedCount => Volatile.Read(ref closedCount);

        internal abstract Task ReadExactly(long offset, byte[] buffer);

        internal void Close()
        {
            Interlocked.Increment(ref closedCount);
            CloseCore();
        }

        protected abstract void CloseCore();

        protected static EndOfStreamException Shorter(long offset)
            => new($"The source ended at {offset}, before the length it had when it was leased.");
    }

    /// <summary>
    /// A seekable stream, or the one handle of a file, read one region at a time: a stream has one
    /// position. The library targets netstandard2.0, which has no positional read
    /// (<c>RandomAccess</c>); the reads of a window wait for each other here, and a local disk
    /// answers them far faster than a link takes them (docs/file-transfer.md, "Decisions made in
    /// the .NET implementation").
    /// </summary>
    sealed class StreamReader : SourceReader
    {
        readonly Stream stream;
        readonly long origin;
        readonly bool leaveOpen;
        readonly SemaphoreSlim one = new(1, 1);

        internal StreamReader(Stream stream, long origin, bool leaveOpen)
        {
            this.stream = stream;
            this.origin = origin;
            this.leaveOpen = leaveOpen;
        }

        internal override async Task ReadExactly(long offset, byte[] buffer)
        {
            await one.WaitAsync().ConfigureAwait(false);

            try
            {
                stream.Seek(origin + offset, SeekOrigin.Begin);

                var done = 0;
                while (done < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer, done, buffer.Length - done).ConfigureAwait(false);
                    if (read == 0)
                        throw Shorter(offset + done);

                    done += read;
                }
            }
            finally
            {
                one.Release();
            }
        }

        protected override void CloseCore()
        {
            if (!leaveOpen)
                stream.Dispose();
        }
    }
}
