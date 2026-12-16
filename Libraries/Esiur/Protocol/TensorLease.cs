#nullable enable
using System;
using System.IO;
using System.Threading;
using Esiur.Core;
using Esiur.Data;

namespace Esiur.Protocol;

/// <summary>
/// A tensor this side holds a lease on (docs/tensor-arguments.md, "Concepts", handle): the head,
/// and the elements read from the owner on demand. A function that declares a
/// <see cref="TensorLease{T}"/> parameter, or a caller that asks for handles, gets one in place
/// of a loaded tensor.
/// <para>
/// A handle belongs to the session it was received on: one connection from its opening to its
/// close. Once that session has closed it is dead: reading it fails with
/// <see cref="ExceptionCode.TransferFailed"/> and releasing it sends nothing, even if the same
/// connection object has reconnected. A result handle that is never released ends at the owner
/// by its idle timeout.
/// </para>
/// </summary>
public abstract class TensorLease : IDisposable
{
    internal readonly HeldLease Record;

    private protected TensorLease(HeldLease record)
    {
        Record = record;
    }

    /// <summary>The lease id the owner gave the tensor on this connection.</summary>
    public uint LeaseId => Record.Id;

    /// <summary>
    /// The element type and the shape of the leased tensor; for a ragged lease, of its values
    /// tensor, with <see cref="TensorHead.Ragged"/> holding the descriptor and the offsets.
    /// </summary>
    public TensorHead Head => Record.Head;

    /// <summary>The connection the lease was received on.</summary>
    public EpConnection Connection => Record.Owner.Connection;

    /// <summary>Whether the session the lease was received on has closed.</summary>
    public bool IsDead => Record.Session.Ended;

    /// <summary>Whether this side released the lease.</summary>
    public bool IsReleased => Record.State == HeldLeaseState.Released;

    /// <summary>Whether the owner ended the lease, or the session closed.</summary>
    public bool IsEnded => Record.State == HeldLeaseState.Ended || Record.Session.Ended;

    /// <summary>
    /// The exception code the owner ended the lease with: null for none, or while it is live. A
    /// code this library does not know is kept as its number.
    /// </summary>
    public ushort? EndCode => Record.EndCode;

    /// <summary>Whether the whole tensor has been loaded; reads are then answered from the copy.</summary>
    public bool IsLoaded => Record.Loaded != null;

    /// <summary>
    /// Whether this handle holds no lease: the parameter that declares it received a tensor this
    /// side already had, an argument sent inline or a lease of this side's own returned to it. It
    /// is loaded, its <see cref="LeaseId"/> is 0, and releasing it does nothing.
    /// </summary>
    public bool IsLocal => Record.State == HeldLeaseState.Local;

    /// <summary>
    /// Reads a region of the tensor: one read, or the chunks of one box. Once the handle is
    /// loaded, the region is copied from the loaded tensor. The result is the caller's own.
    /// </summary>
    public AsyncReply<Tensor> GetRegion(int[] offset, int[] size)
        => Record.Owner.ReadRegion(Record, this, offset, size);

    /// <summary>
    /// Loads the whole tensor, in chunks of the connection's chunk size, in row-major order,
    /// within the connection's read window. A second call while loading shares the load; a call
    /// after it gives the loaded tensor. <paramref name="progress"/> is called with the bytes
    /// received and the bytes in total.
    /// </summary>
    public AsyncReply<Tensor> Load(Action<long, long>? progress = null)
        => Record.Owner.LoadWhole(Record, this, progress);

    /// <summary>
    /// Ends the lease: the owner may free the tensor. Sends <c>LeaseEnded</c> for a result lease
    /// of a live session; an argument lease ends with its call and sends nothing. A loaded copy
    /// stays readable. Releasing twice, or a dead handle, does nothing.
    /// </summary>
    public void Release()
    {
        // A local handle over a source of this side lets the source go once.
        if (Record.Source != null)
        {
            if (Interlocked.Exchange(ref Record.SourceReleased, 1) == 0)
                Record.Source.Release();
            return;
        }

        Record.Owner.Release(Record);
    }

    /// <summary>Releases the lease (<see cref="Release"/>).</summary>
    public void Dispose() => Release();

    /// <summary><c>Lease 2: Tensor&lt;Float32&gt;[2048,1024]</c>, or <c>Lease 2: Ragged&lt;Float32&gt;[2,~,1024]</c>.</summary>
    public override string ToString() => $"Lease {Record.Id}: {Record.Head}";

    /// <summary>
    /// A file to send as a rank-1 <c>UInt8</c> tensor without loading it (docs/file-transfer.md):
    /// the return value of a function, or an argument of a call this side makes. The file is
    /// opened now, once, for reading with <see cref="FileShare.Read"/>, and its length is the
    /// tensor's. Whoever calls this vouches that the file does not change while it is leased;
    /// the path must come from the application, never from a peer. See <see cref="TensorSource"/>
    /// for when the file is closed.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The file is above 2^31 - 1 bytes.</exception>
    public static TensorSource FromFile(string path) => TensorSource.OpenFile(path);

    /// <summary>
    /// <paramref name="length"/> bytes of a readable, seekable stream from its position now, sent
    /// as a rank-1 <c>UInt8</c> tensor and read on demand (see <see cref="FromFile"/>). The stream
    /// is disposed when the source closes, unless <paramref name="leaveOpen"/>; with it, the
    /// caller may dispose the stream once <see cref="TensorSource.IsClosed"/> is true. Whoever
    /// calls this vouches that those bytes do not change while they are leased.
    /// </summary>
    public static TensorSource FromStream(Stream stream, long length, bool leaveOpen = false)
        => TensorSource.OverStream(stream, length, leaveOpen);

    /// <summary>The handle of a lease, typed by the element type of its head.</summary>
    internal static TensorLease Create(HeldLease record) => record.Head.Ragged != null ? CreateRagged(record) : record.Head.ElementType switch
    {
        TruIdentifier.Bool => new TensorLease<bool>(record),
        TruIdentifier.UInt8 => new TensorLease<byte>(record),
        TruIdentifier.Int8 => new TensorLease<sbyte>(record),
        TruIdentifier.UInt16 => new TensorLease<ushort>(record),
        TruIdentifier.Int16 => new TensorLease<short>(record),
        TruIdentifier.UInt32 => new TensorLease<uint>(record),
        TruIdentifier.Int32 => new TensorLease<int>(record),
        TruIdentifier.Float32 => new TensorLease<float>(record),
        TruIdentifier.UInt64 => new TensorLease<ulong>(record),
        TruIdentifier.Int64 => new TensorLease<long>(record),
        TruIdentifier.Float64 => new TensorLease<double>(record),
        TruIdentifier.Float16 => new TensorLease<Float16>(record),
        TruIdentifier.BFloat16 => new TensorLease<BFloat16>(record),
        TruIdentifier.Float8E4M3 => new TensorLease<Float8E4M3>(record),
        TruIdentifier.Float8E5M2 => new TensorLease<Float8E5M2>(record),
        _ => throw new ArgumentException($"{record.Head.ElementType} is not a tensor element type."),
    };

    /// <summary>The handle of a ragged lease, typed by its element type.</summary>
    static TensorLease CreateRagged(HeldLease record) => record.Head.ElementType switch
    {
        TruIdentifier.Bool => new RaggedLease<bool>(record),
        TruIdentifier.UInt8 => new RaggedLease<byte>(record),
        TruIdentifier.Int8 => new RaggedLease<sbyte>(record),
        TruIdentifier.UInt16 => new RaggedLease<ushort>(record),
        TruIdentifier.Int16 => new RaggedLease<short>(record),
        TruIdentifier.UInt32 => new RaggedLease<uint>(record),
        TruIdentifier.Int32 => new RaggedLease<int>(record),
        TruIdentifier.Float32 => new RaggedLease<float>(record),
        TruIdentifier.UInt64 => new RaggedLease<ulong>(record),
        TruIdentifier.Int64 => new RaggedLease<long>(record),
        TruIdentifier.Float64 => new RaggedLease<double>(record),
        TruIdentifier.Float16 => new RaggedLease<Float16>(record),
        TruIdentifier.BFloat16 => new RaggedLease<BFloat16>(record),
        TruIdentifier.Float8E4M3 => new RaggedLease<Float8E4M3>(record),
        TruIdentifier.Float8E5M2 => new RaggedLease<Float8E5M2>(record),
        _ => throw new ArgumentException($"{record.Head.ElementType} is not a tensor element type."),
    };

    /// <summary>
    /// A handle that holds no lease, over a ragged value this side has: what a parameter declaring
    /// a <see cref="RaggedLease{T}"/> receives for an inline argument or a return to owner. A value
    /// without elements has no head, so it has no handle either.
    /// </summary>
    internal static TensorLease Local(RaggedTensor value, ConnectionLeases owner)
    {
        var record = new HeldLease(0, TensorHead.Of(value), LeaseKind.Argument, new LeaseSession(), owner)
        {
            State = HeldLeaseState.Local,
            Loaded = value.Values,
        };

        return Create(record);
    }

    /// <summary>
    /// A handle that holds no lease, over a tensor this side has (<see cref="IsLocal"/>): what a
    /// parameter declaring a <see cref="TensorLease{T}"/> receives for an inline argument or a
    /// return to owner.
    /// </summary>
    internal static TensorLease Local(Tensor tensor, ConnectionLeases owner)
    {
        var record = new HeldLease(0, TensorHead.OfLocal(tensor), LeaseKind.Argument, new LeaseSession(), owner)
        {
            State = HeldLeaseState.Local,
            Loaded = tensor,
        };

        return Create(record);
    }

    /// <summary>
    /// A handle that holds no lease, over a source of this side's own that a peer returned to it:
    /// reads go to the source, and the handle keeps it open until it is released.
    /// </summary>
    internal static TensorLease Local(TensorSource source, ConnectionLeases owner)
    {
        var record = new HeldLease(0, source.Head!, LeaseKind.Argument, new LeaseSession(), owner)
        {
            State = HeldLeaseState.Local,
            Source = source,
        };

        return Create(record);
    }

    private protected static AsyncReply<Tensor<T>> Typed<T>(AsyncReply<Tensor> source) where T : unmanaged
    {
        var reply = new AsyncReply<Tensor<T>>();

        source.Then(tensor =>
        {
            if (tensor is Tensor<T> typed)
                reply.Trigger(typed);
            else
                reply.TriggerError(new InvalidCastException($"{tensor} is not a tensor of {typeof(T).Name}."));
        }).Error(ex => reply.TriggerError(ex));

        source.Progress((type, value, max) => reply.TriggerProgress(type, value, max));

        return reply;
    }
}

/// <summary>
/// A <see cref="TensorLease"/> of a tensor of <typeparamref name="T"/>. As a parameter of an
/// exported function it receives the handle instead of the loaded tensor; the type definition
/// names it <c>Tensor&lt;T&gt;</c>, as it names a <see cref="Tensor{T}"/> parameter.
/// </summary>
public sealed class TensorLease<T> : TensorLease where T : unmanaged
{
    internal TensorLease(HeldLease record) : base(record)
    {
    }

    /// <inheritdoc cref="TensorLease.GetRegion"/>
    public new AsyncReply<Tensor<T>> GetRegion(int[] offset, int[] size) => Typed<T>(base.GetRegion(offset, size));

    /// <inheritdoc cref="TensorLease.Load"/>
    public new AsyncReply<Tensor<T>> Load(Action<long, long>? progress = null) => Typed<T>(base.Load(progress));
}
