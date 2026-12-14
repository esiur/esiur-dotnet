#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Esiur.Data;

namespace Esiur.Protocol;

/// <summary>
/// A lease of bytes as a stream (docs/file-transfer.md, decision 6): copy it to a
/// <see cref="Stream"/>, or read it as one. For a rank-1 <c>UInt8</c> lease, a file.
/// </summary>
public static class TensorLeaseStreams
{
    /// <summary>
    /// Copies the lease to <paramref name="destination"/> in order. Reads run ahead in parallel
    /// under the connection's read window (<see cref="EpConnection.LeaseReadWindow"/> reads of the
    /// connection's chunk size), and are written in order, so at most window x chunk bytes are
    /// held here (4 MiB with the defaults). <paramref name="progress"/> is told the bytes written
    /// and the bytes in total after each write.
    /// <para>
    /// The handle is left as it is: a result handle is still the caller's to release, an argument
    /// handle ends with its call. When <paramref name="cancellationToken"/> is cancelled, or a read
    /// or a write fails, no more reads are sent and the copy fails at once; the reads already
    /// sent, at most a window of them, complete in the background and are dropped. Nothing is
    /// removed from <paramref name="destination"/>: a function that writes a file deletes what it
    /// wrote when the copy fails.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">The lease is not of rank 1.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="AsyncException">A read failed: <c>TransferFailed</c> when the lease ended or the connection closed.</exception>
    public static async Task CopyToAsync(this TensorLease<byte> lease, Stream destination,
        Action<long, long>? progress = null, CancellationToken cancellationToken = default)
    {
        if (destination == null)
            throw new ArgumentNullException(nameof(destination));

        var pipeline = new RegionPipeline(lease);
        long written = 0;

        while (true)
        {
            var next = await pipeline.NextAsync(cancellationToken).ConfigureAwait(false);
            if (next == null)
                return;

            var bytes = next.Value;

            await destination.WriteAsync(bytes.Array!, bytes.Offset, bytes.Count, cancellationToken).ConfigureAwait(false);
            written += bytes.Count;
            progress?.Invoke(written, pipeline.Length);
        }
    }

    /// <summary>
    /// The lease as a read-only, forward-only <see cref="Stream"/>, for code that takes one: reads
    /// run ahead as <see cref="CopyToAsync"/>'s do. <see cref="Stream.Length"/> is the lease's
    /// length and <see cref="Stream.Position"/> what was read; it cannot seek. A synchronous
    /// <see cref="Stream.Read(byte[], int, int)"/> blocks the calling thread until the bytes
    /// arrive: do not call it on a thread that delivers this connection's packets (in a callback
    /// of a reply). Disposing the stream releases the handle when <paramref name="releaseOnDispose"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The lease is not of rank 1.</exception>
    public static Stream AsStream(this TensorLease<byte> lease, bool releaseOnDispose = false)
        => new LeaseReadStream(lease, releaseOnDispose);

    /// <summary>
    /// Regions of a rank-1 lease in order, read up to a window ahead. One consumer at a time. The
    /// region being consumed and those in flight are at most a window together.
    /// </summary>
    sealed class RegionPipeline
    {
        readonly TensorLease<byte> lease;
        readonly int chunk;
        readonly int window;
        readonly Queue<Task<ArraySegment<byte>>> pending = new();
        long next;

        internal RegionPipeline(TensorLease<byte> lease)
        {
            this.lease = lease ?? throw new ArgumentNullException(nameof(lease));

            if (lease.Head.Rank != 1)
                throw new InvalidOperationException(
                    $"{lease} is not of rank 1; read it with GetRegion.");

            var connection = lease.Connection;
            Length = lease.Head.Shape[0];
            chunk = (int)Math.Max(1, Math.Min(connection.ChunkBytes, int.MaxValue));
            window = Math.Max(connection.LeaseReadWindow, 1);
        }

        internal long Length { get; }

        /// <summary>The next region, or null after the last one.</summary>
        internal async Task<ArraySegment<byte>?> NextAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Refilled here, after the previous region was consumed: the window holds it too.
            while (pending.Count < window && next < Length)
            {
                var size = (int)Math.Min(chunk, Length - next);
                pending.Enqueue(Read((int)next, size));
                next += size;
            }

            if (pending.Count == 0)
                return null;

            var read = pending.Dequeue();

            if (cancellationToken.CanBeCanceled)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
                    if (await Task.WhenAny(read, cancelled.Task).ConfigureAwait(false) != read)
                        throw new OperationCanceledException(cancellationToken);
            }

            return await read.ConfigureAwait(false);
        }

        async Task<ArraySegment<byte>> Read(int offset, int size)
        {
            var region = await lease.GetRegion(new[] { offset }, new[] { size });

            return MemoryMarshal.TryGetArray<byte>(region.Data, out var segment)
                ? segment
                : new ArraySegment<byte>(region.Data.ToArray());
        }
    }

    sealed class LeaseReadStream : Stream
    {
        readonly TensorLease<byte> lease;
        readonly RegionPipeline pipeline;
        readonly bool releaseOnDispose;
        ArraySegment<byte> current;
        long position;
        bool ended;
        int disposed;

        internal LeaseReadStream(TensorLease<byte> lease, bool releaseOnDispose)
        {
            this.lease = lease;
            this.releaseOnDispose = releaseOnDispose;
            pipeline = new RegionPipeline(lease);
        }

        public override bool CanRead => Volatile.Read(ref disposed) == 0;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => pipeline.Length;

        public override long Position
        {
            get => position;
            set => throw new NotSupportedException("A lease stream reads forward only.");
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref disposed) != 0)
                throw new ObjectDisposedException(nameof(LeaseReadStream));

            if (count == 0 || ended)
                return 0;

            if (current.Count == 0)
            {
                var next = await pipeline.NextAsync(cancellationToken).ConfigureAwait(false);
                if (next == null)
                {
                    ended = true;
                    return 0;
                }

                current = next.Value;
            }

            var taken = Math.Min(count, current.Count);
            Buffer.BlockCopy(current.Array!, current.Offset, buffer, offset, taken);
            current = new ArraySegment<byte>(current.Array!, current.Offset + taken, current.Count - taken);
            position += taken;
            return taken;
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
            => throw new NotSupportedException("A lease stream reads forward only.");

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0 && disposing && releaseOnDispose)
                lease.Release();

            base.Dispose(disposing);
        }
    }
}
