#nullable enable
using System;
using Esiur.Core;
using Esiur.Data;

namespace Esiur.Protocol;

/// <summary>
/// A <see cref="TensorLease"/> of a ragged value of <typeparamref name="T"/>
/// (docs/tensor-ragged.md, "Leases"). Its <see cref="TensorLease.Head"/> is the head of the values
/// tensor, with <see cref="TensorHead.Ragged"/> holding the descriptor and the offsets, which came
/// with the head. <see cref="TensorLease.GetRegion"/> reads regions of the values tensor;
/// <see cref="Load"/> gives the ragged value. As a parameter of an exported function it receives
/// the handle instead of the loaded value; the type definition names it <c>Ragged&lt;T&gt;</c>, as
/// it names a <see cref="RaggedTensor{T}"/> parameter.
/// </summary>
public sealed class RaggedLease<T> : TensorLease where T : unmanaged
{
    internal RaggedLease(HeldLease record) : base(record)
    {
    }

    /// <summary>The descriptor and the offsets of the leased value.</summary>
    public RaggedHead RaggedHead => Record.Head.Ragged!;

    /// <summary>Reads a region of the values tensor (see <see cref="TensorLease.GetRegion"/>).</summary>
    public new AsyncReply<Tensor<T>> GetRegion(int[] offset, int[] size) => Typed<T>(base.GetRegion(offset, size));

    /// <summary>
    /// Loads the whole value: its values tensor, in chunks as <see cref="TensorLease.Load"/> loads
    /// a tensor, under the offsets of the head.
    /// </summary>
    public new AsyncReply<RaggedTensor<T>> Load(Action<long, long>? progress = null)
    {
        var reply = new AsyncReply<RaggedTensor<T>>();
        var source = base.Load(progress);

        source.Then(values =>
        {
            try
            {
                reply.Trigger((RaggedTensor<T>)RaggedTensor.OfHead(Record.Head.Ragged!, values));
            }
            catch (Exception exception)
            {
                reply.TriggerError(exception);
            }
        }).Error(ex => reply.TriggerError(ex));

        source.Progress((type, value, max) => reply.TriggerProgress(type, value, max));

        return reply;
    }
}
