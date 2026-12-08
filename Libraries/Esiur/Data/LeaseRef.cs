#nullable enable
using System;

namespace Esiur.Data;

/// <summary>
/// The low bit of the lease ids a side allocates (docs/tensor-arguments.md, "Lease ids"): even
/// for the side that opened the connection, odd for the side that accepted it.
/// </summary>
public enum LeaseParity : byte
{
    /// <summary>Ids 2, 4, 6, ...: the side that opened the connection.</summary>
    Even = 0,
    /// <summary>Ids 1, 3, 5, ...: the side that accepted the connection.</summary>
    Odd = 1,
}

/// <summary>
/// A tensor that travels as a head and is served by a lease (docs/tensor-arguments.md,
/// "Concepts"): the lease id its owner allocated, and the head, element type and shape.
/// <para>
/// A composer is given one in place of a tensor it is to lease
/// (<see cref="Leases.ComposeCallRequest"/>, <see cref="Leases.ComposeLeasedReply"/>) and writes
/// its head, collecting the ids in byte order. A reader puts one where it found a head, with its
/// position and whether the id is a return to owner (an id of the receiver's own parity); later
/// layers turn it into a handle or a loaded tensor. Nothing else composes or reads one: anywhere
/// else a head is a value that cannot be decoded.
/// </para>
/// </summary>
public sealed class LeaseRef
{
    /// <summary>The lease id: a non-zero <c>UInt32</c>, its low bit naming the side that allocated it.</summary>
    public uint LeaseId { get; }

    /// <summary>The element type and the shape of the leased tensor.</summary>
    public TensorHead Head { get; }

    /// <summary>
    /// The index of the argument that holds the head (its place in the <c>Arguments</c> list, or
    /// its key in the indexed map); null for the value of a <c>Leased</c> reply, and for one being
    /// composed.
    /// </summary>
    public int? Argument { get; }

    /// <summary>
    /// The field of the record or the element of the tuple that holds the head; null when the
    /// head is the argument or the value itself.
    /// </summary>
    public int? Member { get; }

    /// <summary>
    /// True when the id is of the receiver's parity: the receiver's own lease, sent back (a
    /// return to owner). Always false for a value being composed.
    /// </summary>
    public bool Returned { get; }

    public LeaseRef(uint leaseId, TensorHead head, int? argument = null, int? member = null, bool returned = false)
    {
        if (leaseId == 0)
            throw new ArgumentOutOfRangeException(nameof(leaseId), "A lease id is a non-zero UInt32; 0 is not one.");

        LeaseId = leaseId;
        Head = head ?? throw new ArgumentNullException(nameof(head));
        Argument = argument;
        Member = member;
        Returned = returned;
    }

    /// <summary>The parity of an id: that of the side that allocated it.</summary>
    public static LeaseParity ParityOf(uint leaseId) => (LeaseParity)(leaseId & 1);

    /// <summary>The parity of the ids a side allocates, from whether it opened the connection.</summary>
    public static LeaseParity ParityOfSide(bool openedConnection) => openedConnection ? LeaseParity.Even : LeaseParity.Odd;

    /// <summary><c>Lease 2: Tensor&lt;Float32&gt;[2048,1024]</c>.</summary>
    public override string ToString() => $"Lease {LeaseId}: {Head}";
}
