#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Esiur.Core;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Data;

// Tensors above the limits as arguments and return values (docs/tensor-arguments.md): the values
// of call requests and of `Leased` replies, with their `Leases`, the bodies of `GetLeaseRegion`
// and `LeaseEnded`, and the rule that decides which tensors are leased. This file reads and
// writes; the lease tables, serving and loading are the connection's.

/// <summary>
/// The value of a call request or of a <c>Leased</c> reply breaks a rule of
/// docs/tensor-arguments.md ("Call requests", "Where a head is valid"). The message is answered
/// with the Management error <c>ParseError</c>, or its request fails with it.
/// </summary>
public class CallValueException : Exception
{
    public CallValueException(string message) : base(message) { }
}

/// <summary>The texts of the errors of leases, the same in every library.</summary>
public static class LeaseErrors
{
    /// <summary>The <c>Arguments</c> of a call are neither a <c>List</c> nor a <c>TypedMap&lt;UInt8, Dynamic&gt;</c>.</summary>
    public const string Arguments = "The arguments must be a list or an indexed map.";

    /// <summary>The <c>Leases</c> item is neither <c>Null</c> nor a <c>TypedList&lt;UInt32&gt;</c>.</summary>
    public const string LeasesType = "Leases must be a TypedList<UInt32> or null.";

    /// <summary>The <c>Leases</c> item is a list without ids.</summary>
    public const string LeasesEmpty = "Leases is an empty list; it is null when there is no head.";

    /// <summary>An id of 0.</summary>
    public const string LeaseZero = "0 is not a lease id.";

    /// <summary>A <c>Leased</c> reply whose value has no head.</summary>
    public const string NoHead = "A Leased reply holds no head; a result without one is Completed.";

    /// <summary>The value of a call request or a <c>Leased</c> reply that is not a list.</summary>
    public const string NotAList = "The value of a call request or of a Leased reply is a list.";

    /// <summary>A lease composed anywhere but in a call request or a <c>Leased</c> reply.</summary>
    public const string LeaseOutsideScope =
        "A leased tensor is composed only as an argument of a call or as the value of a Leased reply.";

    /// <summary>A lease composed in a call request or a <c>Leased</c> reply, where no head may be.</summary>
    public const string MisplacedLease =
        "A leased tensor is an argument, the value of a Leased reply, or a field or element of a record or tuple that is one; it cannot be inside anything else.";

    /// <summary>A <see cref="TensorHead"/> composed in a call request or a <c>Leased</c> reply.</summary>
    public const string HeadWithoutLease =
        "A tensor head that no lease serves is neither an argument nor a returned value.";

    /// <summary>The arguments given to a composer are no list and no indexed map.</summary>
    public const string ArgumentsToCompose =
        "The arguments of a call are an array, or a Map of argument index to value.";

    /// <summary>An id of the sender's parity named twice.</summary>
    public static string LeaseRepeated(uint leaseId) => $"Lease {leaseId} is named twice.";

    /// <summary>Heads, and <c>Leases</c> is <c>Null</c>.</summary>
    public static string LeasesNull(int heads) => $"Leases is null beside {heads} {(heads == 1 ? "head" : "heads")}.";

    /// <summary>As many ids as heads, but not.</summary>
    public static string LeasesCount(int ids, int heads)
        => $"Leases names {ids} {(ids == 1 ? "id" : "ids")} for {heads} {(heads == 1 ? "head" : "heads")}.";

    /// <summary>The <c>Deadline</c> of a call request is no integer in its range (docs/call-deadline.md).</summary>
    public const string Deadline = "The deadline must be an integer from 0 to 2147483647.";

    /// <summary>A call whose deadline passed, by the <c>Deadline</c> its request carried.</summary>
    public static string DeadlineExceeded(int milliseconds) => $"The deadline of {milliseconds} ms passed.";

    /// <summary>A call its caller cancelled (docs/call-deadline.md, "Cancel").</summary>
    public const string Cancelled = "The call was cancelled.";

    /// <summary>A request with fewer items than a call has.</summary>
    public static string CallItems(int items, int needed) => $"A call request has {needed} items; this one has {items}.";

    /// <summary>An indexed map whose keys and values differ in number.</summary>
    public static string MapCounts(int keys, int values)
        => $"The arguments map has {keys} {(keys == 1 ? "key" : "keys")} and {values} {(values == 1 ? "value" : "values")}.";

    /// <summary>An indexed map that names an argument twice.</summary>
    public static string ArgumentRepeated(int index) => $"Argument {index} is given twice.";

    /// <summary><c>GetLeaseRegion</c> with an id that is no live lease of the receiver on the connection.</summary>
    public static string LeaseNotFound(uint leaseId) => $"Lease {leaseId} is not held on this connection.";

    /// <summary><c>GetLeaseRegion</c> with a region the leased tensor does not have.</summary>
    public static string LeaseRegion(uint leaseId, TensorHead head, IReadOnlyList<int>? offset, IReadOnlyList<int>? size)
        => $"Lease {leaseId} is {head.DescribeWithValues()} and {TensorRegion.DescribeMissing(offset, size)}.";
}

/// <summary>The form of the <c>Arguments</c> of a call request.</summary>
public enum CallArgumentsForm : byte
{
    /// <summary>The positional <c>List</c>: item <i>i</i> is argument <i>i</i>.</summary>
    List,
    /// <summary>The <c>TypedMap&lt;UInt8, Dynamic&gt;</c> keyed by argument index.</summary>
    Map,
}

/// <summary>How a reader is told who sent the value and how it decodes what is not a head.</summary>
public sealed class CallReadOptions
{
    /// <summary>The parity of the ids the sender of the message allocates.</summary>
    public LeaseParity SenderParity { get; set; }

    /// <summary>The connection the message arrived on: its warehouse, limits and type definitions.</summary>
    public EpConnection? Connection { get; set; }

    public uint[]? RequestSequence { get; set; }
}

/// <summary>A call request as <see cref="Leases.ReadCallRequest"/> reads it.</summary>
public sealed class CallRequestRead
{
    /// <summary>The items before <c>Arguments</c>: <c>ResourceId</c> and <c>Index</c>, <c>TypeId</c> and <c>Index</c>, or <c>Name</c>.</summary>
    public object?[] Target { get; }

    public CallArgumentsForm Form { get; }

    /// <summary>
    /// The arguments: an <c>object[]</c> for the list form, a <c>Map&lt;byte, object&gt;</c> for the
    /// map form. A <see cref="LeaseRef"/> stands where a head was, and a <see cref="LeasedComposite"/>
    /// for a record or tuple that holds one.
    /// </summary>
    public object Arguments { get; }

    /// <summary>The leased values in the order of their heads in the bytes; <c>Leases[i].LeaseId</c> is <c>Leases</c> item <i>i</i>.</summary>
    public LeaseRef[] Leases { get; }

    /// <summary><c>Deadline</c>: the milliseconds from the arrival of the request; null for none (docs/call-deadline.md).</summary>
    public int? Deadline { get; }

    /// <summary>
    /// The parser's note: it decoded a well-known record while the arguments were read, so they
    /// may hold one at any depth (docs/tensor-quantized.md, "Validation").
    /// </summary>
    public bool WellKnown { get; }

    internal CallRequestRead(object?[] target, CallArgumentsForm form, object arguments, LeaseRef[] leases, int? deadline,
        bool wellKnown = false)
    {
        Target = target;
        Form = form;
        Arguments = arguments;
        Leases = leases;
        Deadline = deadline;
        WellKnown = wellKnown;
    }
}

/// <summary>
/// The target of a call request as <see cref="Leases.ReadCallTarget"/> reads it, its
/// <c>Arguments</c> and <c>Leases</c> not read yet (<see cref="Leases.ReadCallArguments"/>).
/// </summary>
public sealed class CallTargetRead
{
    /// <summary>The items before <c>Arguments</c>: <c>ResourceId</c> and <c>Index</c>, <c>TypeId</c> and <c>Index</c>, or <c>Name</c>.</summary>
    public object?[] Target { get; }

    /// <summary>
    /// <c>Deadline</c>: the milliseconds from the arrival of the request; null for none, and for
    /// a request whose <c>Leases</c> or <c>Deadline</c> breaks a rule, which
    /// <see cref="Leases.ReadCallArguments"/> refuses.
    /// </summary>
    public int? Deadline { get; }

    internal ParsedTdu ArgumentsItem { get; }
    internal ParsedTdu LeasesItem { get; }
    internal CallReadOptions Options { get; }

    /// <summary>Why <c>Leases</c> or <c>Deadline</c> is refused, when it was read with the target.</summary>
    internal Exception? Refusal { get; }

    internal CallTargetRead(object?[] target, ParsedTdu argumentsItem, ParsedTdu leasesItem, int? deadline,
        Exception? refusal, CallReadOptions options)
    {
        Target = target;
        ArgumentsItem = argumentsItem;
        LeasesItem = leasesItem;
        Deadline = deadline;
        Refusal = refusal;
        Options = options;
    }
}

/// <summary>A <c>Leased</c> reply as <see cref="Leases.ReadLeasedReply"/> reads it.</summary>
public sealed class LeasedReplyRead
{
    /// <summary>The result: a <see cref="LeaseRef"/>, or a <see cref="LeasedComposite"/> holding some.</summary>
    public object? Value { get; }

    /// <summary>The leased values in the order of their heads in the bytes; at least one.</summary>
    public LeaseRef[] Leases { get; }

    /// <summary>The parser's note: it decoded a well-known record while the reply was read.</summary>
    public bool WellKnown { get; }

    internal LeasedReplyRead(object? value, LeaseRef[] leases, bool wellKnown = false)
    {
        Value = value;
        Leases = leases;
        WellKnown = wellKnown;
    }
}

/// <summary>A composed call request or <c>Leased</c> reply, and the lease ids of its heads in byte order.</summary>
public sealed class ComposedLeases
{
    /// <summary>The value of the message: the bytes after its header and callback id.</summary>
    public byte[] Value { get; }

    /// <summary><c>Leases</c>: the id of every head, in the order of the heads in <see cref="Value"/>. Empty without heads.</summary>
    public uint[] Leases { get; }

    internal ComposedLeases(byte[] value, uint[] leases)
    {
        Value = value;
        Leases = leases;
    }
}

/// <summary>What a composer of call values composes with.</summary>
public sealed class CallComposeOptions
{
    public Warehouse? Warehouse { get; set; }

    /// <summary>The connection the message is for: its peer's limits bound what is composed.</summary>
    public EpConnection? Connection { get; set; }

    /// <summary>The parity of the sender; when given, an id of it named twice is refused here.</summary>
    public LeaseParity? SenderParity { get; set; }

    /// <summary><c>Deadline</c> of a call request: the milliseconds left; null leaves it out (docs/call-deadline.md).</summary>
    public int? Deadline { get; set; }
}

/// <summary>
/// What <see cref="Leases.PlanLeases"/> decides: which items are leased, and whether sender rule 6
/// refuses the message (docs/tensor-ragged.md, "Leases").
/// </summary>
public sealed class LeasePlan
{
    internal LeasePlan(bool[] leased, bool refused)
    {
        Leased = leased;
        Refused = refused;
    }

    /// <summary>For each item, whether it is leased.</summary>
    public bool[] Leased { get; }

    /// <summary>Whether sender rule 6 refuses the message: the offsets do not fit, whatever is leased.</summary>
    public bool Refused { get; }
}

/// <summary>What a sender decides with (docs/tensor-arguments.md, "Sender: head or inline").</summary>
public sealed class LeaseChoiceLimits
{
    /// <summary>The peer's <c>MaximumAllocationSize</c>; 0 is no limit.</summary>
    public ulong MaximumAllocationSize { get; set; }

    /// <summary>The peer's <c>MaximumPacketSize</c>; 0 is no limit.</summary>
    public ulong MaximumPacketSize { get; set; }

    /// <summary>The sender's <c>InlineTensorLimit</c>; 0 is unset.</summary>
    public long InlineTensorLimit { get; set; }

    /// <summary>Bytes of tensor elements the message holds inline besides these tensors.</summary>
    public long AlreadyInline { get; set; }
}

/// <summary>The value of <c>GetLeaseRegion</c> (docs/tensor-arguments.md, "Request: GetLeaseRegion").</summary>
public sealed class LeaseRegionRequest
{
    public uint LeaseId { get; }
    public int[] Offset { get; }
    public int[] Size { get; }

    internal LeaseRegionRequest(uint leaseId, int[] offset, int[] size)
    {
        LeaseId = leaseId;
        Offset = offset;
        Size = size;
    }
}

/// <summary>The value of <c>LeaseEnded</c> (docs/tensor-arguments.md, "Notification: LeaseEnded").</summary>
public sealed class LeaseEndedValue
{
    /// <summary>The ids that end.</summary>
    public uint[] Leases { get; }

    /// <summary>The exception code, kept as its number when this library does not know it; null for a release.</summary>
    public ushort? Code { get; }

    internal LeaseEndedValue(uint[] leases, ushort? code)
    {
        Leases = leases;
        Code = code;
    }
}

/// <summary>
/// Reads and writes the values of docs/tensor-arguments.md: call requests with <c>Arguments</c>
/// and <c>Leases</c>, <c>Leased</c> replies, <c>GetLeaseRegion</c> and <c>LeaseEnded</c>, and
/// decides which tensors of a message are leased.
/// </summary>
public static class Leases
{
    /// <summary>The parity of an id: that of the side that allocated it.</summary>
    public static LeaseParity ParityOf(uint leaseId) => LeaseRef.ParityOf(leaseId);

    /// <summary>The parity of the ids a side allocates, from whether it opened the connection.</summary>
    public static LeaseParity ParityOfSide(bool openedConnection) => LeaseRef.ParityOfSide(openedConnection);

    /// <summary>
    /// The items before <c>Arguments</c> in a call request (docs/tensor-arguments.md, "Call
    /// requests"): <c>ResourceId</c> and <c>Index</c> of <c>InvokeFunction</c>, <c>TypeId</c> and
    /// <c>Index</c> of <c>StaticCall</c>, <c>Name</c> of <c>ProcedureCall</c>.
    /// </summary>
    public static int CallTargetCount(EpPacketRequest request) => request switch
    {
        EpPacketRequest.InvokeFunction => 2,
        EpPacketRequest.StaticCall => 2,
        EpPacketRequest.ProcedureCall => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(request),
            $"Request 0x{(byte)request:X} is not a call with a target this library reads."),
    };

    /// <summary>Whether <c>Leased</c> may answer <paramref name="request"/>: a call (docs/tensor-arguments.md, "Reply: Leased").</summary>
    public static bool IsLeasedAnswerable(EpPacketRequest request)
        => request == EpPacketRequest.InvokeFunction
           || request == EpPacketRequest.StaticCall
           || request == EpPacketRequest.ProcedureCall
           || request == EpPacketRequest.IndirectCall;

    /// <summary>
    /// The exception a failed read gives, without the wrappers an <see cref="AsyncReply"/> chain
    /// adds around it.
    /// </summary>
    public static Exception Unwrap(Exception exception)
    {
        while (exception is AsyncException wrapper
               && wrapper.Type == ErrorType.Exception
               && wrapper.Code == 0
               && wrapper.InnerException != null)
            exception = wrapper.InnerException;

        return exception;
    }

    // ---- reading ---------------------------------------------------------------------------

    static async AsyncReply<object?> Settle(object? parsed)
    {
        if (parsed is AsyncReply reply)
            return await reply;

        return parsed;
    }

    static void TakeTypeOf(ref ParsedTdu current, ParsedTdu previous)
    {
        current.Class = previous.Class;
        current.Identifier = previous.Identifier;
        current.Index = previous.Index;
        current.Metadata = previous.Metadata;
    }

    static void TakeDeclared(ref ParsedTdu current, Tru declared)
    {
        current.Class = TduClass.Typed;
        current.Identifier = TduIdentifier.Typed;
        current.Metadata = declared;
        current.Index = (int)TduIdentifier.Typed & 0x7;
    }

    /// <summary>The item TDUs of a block, their short forms not resolved, their values not read.</summary>
    static async AsyncReply<List<ParsedTdu>> BlockItems(byte[] data, uint start, uint ends, EpConnection? connection)
    {
        var items = new List<ParsedTdu>();
        var warehouse = connection?.ParsingWarehouse;

        for (var at = start; at < ends;)
        {
            var current = await ParsedTdu.ParseAsync(data, at, ends, connection!);

            if (current.Class == TduClass.Invalid || current.TotalLength == 0)
                throw new Exception("Unknown type.");

            items.Add(current);
            ParserGuard.EnsureCollectionCount(warehouse, items.Count, 8);
            at += (uint)current.TotalLength;
        }

        return items;
    }

    /// <summary>The item TDUs of the list at <paramref name="offset"/>.</summary>
    static async AsyncReply<List<ParsedTdu>> ListItems(byte[] data, uint offset, uint ends, EpConnection? connection)
    {
        var tdu = await ParsedTdu.ParseAsync(data, offset, ends, connection!);

        if (tdu.Class == TduClass.Invalid)
            throw new Exception("DataType can't be parsed.");

        if (tdu.Identifier != TduIdentifier.List)
            throw new CallValueException(LeaseErrors.NotAList);

        return await BlockItems(data, tdu.PayloadOffset, tdu.PayloadOffset + (uint)tdu.PayloadLength, connection);
    }

    static bool IsUInt32List(ParsedTdu tdu)
        => tdu.Class == TduClass.Typed
           && tdu.Identifier == TduIdentifier.Typed
           && tdu.Metadata is TruComposite list
           && list.Identifier == TruIdentifier.TypedList
           && list.SubTypes.Length > 0
           && list.SubTypes[0].Identifier == TruIdentifier.UInt32
           && !list.SubTypes[0].Nullable;

    static bool IsIndexedMap(ParsedTdu tdu)
        => tdu.Class == TduClass.Typed
           && tdu.Identifier == TduIdentifier.Typed
           && tdu.Metadata is TruComposite map
           && map.Identifier == TruIdentifier.TypedMap
           && map.SubTypes.Length > 1
           && map.SubTypes[0].Identifier == TruIdentifier.UInt8
           && map.SubTypes[1].Identifier == TruIdentifier.Dynamic;

    // TypedMap (0x51) falls between Tuple2 and Tuple3: the tuples are named, not a range.
    internal static bool IsTuple(TruIdentifier identifier)
        => identifier is TruIdentifier.Tuple2 or TruIdentifier.Tuple3 or TruIdentifier.Tuple4
            or TruIdentifier.Tuple5 or TruIdentifier.Tuple6 or TruIdentifier.Tuple7;

    /// <summary>
    /// The value of a <c>Deadline</c> item, an integer of any width, and null for <c>Null</c>
    /// (docs/call-deadline.md, "Wire").
    /// </summary>
    /// <exception cref="CallValueException">Any other value.</exception>
    static int? ReadDeadlineItem(ParsedTdu item)
    {
        var signed = false;

        switch (item.Identifier)
        {
            case TduIdentifier.Null:
                return null;
            case TduIdentifier.UInt8:
            case TduIdentifier.UInt16:
            case TduIdentifier.UInt32:
            case TduIdentifier.UInt64:
            case TduIdentifier.UInt128:
                break;
            case TduIdentifier.Int8:
            case TduIdentifier.Int16:
            case TduIdentifier.Int32:
            case TduIdentifier.Int64:
            case TduIdentifier.Int128:
                signed = true;
                break;
            default:
                throw new CallValueException(LeaseErrors.Deadline);
        }

        // Little-endian: what a 32-bit integer does not hold is out of range, and a negative
        // value has the top bit of its width.
        var length = (int)item.PayloadLength;
        ulong value = 0;

        for (var i = length - 1; i >= 0; i--)
        {
            var part = item.Data[item.PayloadOffset + (uint)i];

            if ((i >= 4 && part != 0) || (signed && i == length - 1 && part >= 0x80))
                throw new CallValueException(LeaseErrors.Deadline);

            if (i < 4)
                value = (value << 8) | part;
        }

        if (value > int.MaxValue)
            throw new CallValueException(LeaseErrors.Deadline);

        return (int)value;
    }

    static uint[] Numbers(object? values)
        => values is uint[] ids
            ? ids
            : ((IEnumerable)values!).Cast<object>().Select(Convert.ToUInt32).ToArray();

    /// <summary>
    /// The ids of a <c>Leases</c> item, null for <c>Null</c>, checked against every rule that
    /// needs no heads: its type, an empty list, the id 0, and an id of the sender's parity named
    /// twice.
    /// </summary>
    static async AsyncReply<uint[]?> ReadLeasesItem(ParsedTdu item, ParsedTdu previous, CallReadOptions options)
    {
        if (item.Identifier == TduIdentifier.TypeContinuation)
            TakeTypeOf(ref item, previous);

        if (item.Identifier == TduIdentifier.Null)
            return null;

        if (!IsUInt32List(item))
            throw new CallValueException(LeaseErrors.LeasesType);

        var ids = Numbers(await Settle(Codec.ParseAsync(item, options.Connection!, options.RequestSequence!)));

        if (ids.Length == 0)
            throw new CallValueException(LeaseErrors.LeasesEmpty);

        var own = new HashSet<uint>();

        foreach (var id in ids)
        {
            if (id == 0)
                throw new CallValueException(LeaseErrors.LeaseZero);

            // A return to owner may repeat.
            if (ParityOf(id) != options.SenderParity)
                continue;

            if (!own.Add(id))
                throw new CallValueException(LeaseErrors.LeaseRepeated(id));
        }

        return ids;
    }

    /// <summary>Pairs the heads of one message with its ids, in byte order.</summary>
    sealed class HeadCounter
    {
        readonly uint[]? ids;
        readonly LeaseParity senderParity;

        internal readonly List<LeaseRef> Leases = new();
        internal int Count;

        internal HeadCounter(uint[]? ids, LeaseParity senderParity)
        {
            this.ids = ids;
            this.senderParity = senderParity;
        }

        /// <summary>What stands where the head was: its lease, or null when the ids ran out (an error later).</summary>
        internal LeaseRef? Take(TensorHead head, int? argument, int? member)
        {
            var at = Count++;

            if (ids == null || at >= ids.Length)
                return null;

            var id = ids[at];
            var lease = new LeaseRef(id, head, argument, member, ParityOf(id) != senderParity);
            Leases.Add(lease);
            return lease;
        }

        /// <summary>The rules between the heads and the ids (docs/tensor-arguments.md, "Rules for positions 5-8").</summary>
        internal void Check()
        {
            if (ids == null)
            {
                if (Count > 0)
                    throw new CallValueException(LeaseErrors.LeasesNull(Count));
            }
            else if (ids.Length != Count)
            {
                throw new CallValueException(LeaseErrors.LeasesCount(ids.Length, Count));
            }
        }
    }

    /// <summary>What a reader does with a head it finds where a head may be.</summary>
    delegate LeaseRef? HeadReader(TensorHead head, int? member);

    /// <summary>
    /// Decodes one item where a leased value may be (docs/tensor-arguments.md, "Where a head is
    /// valid"): an argument of a call, or the value of a <c>Leased</c> reply. The item may be a
    /// head; a record or tuple may hold heads as fields or elements, one level down and no deeper.
    /// Anything else, and everything inside, is decoded as the general parser decodes it, which
    /// never reads a head. A head is recognized only in its complete typed form, so
    /// <paramref name="current"/> is looked at before a continuation takes the type of
    /// <paramref name="previous"/>.
    /// </summary>
    static async AsyncReply<object?> LeasedItem(ParsedTdu current, ParsedTdu? previous, CallReadOptions options, HeadReader onHead)
    {
        // A ragged head is valid wherever a head is (docs/tensor-ragged.md, "Heads").
        if (TensorHead.TryRead(current, out var head, allowRagged: true, options.Connection?.ParsingWarehouse))
            return onHead(head!, null);

        if (current.Identifier == TduIdentifier.TypeContinuation && previous != null)
            TakeTypeOf(ref current, previous.Value);

        if (current.Class == TduClass.Typed && current.Identifier == TduIdentifier.Typed)
        {
            if (current.Metadata is TruTypeDef record && record.TypeDef?.Kind == TypeDefKind.Record)
                return await ReadRecord(current, record.TypeDef, options, onHead);

            if (current.Metadata is TruComposite tuple && IsTuple(tuple.Identifier))
                return await ReadTuple(current, tuple.SubTypes, options, onHead);
        }

        return await Settle(Codec.ParseAsync(current, options.Connection!, options.RequestSequence!));
    }

    /// <summary>A record in a position that leases: a field may be a head, in its complete typed form only.</summary>
    static async AsyncReply<object?> ReadRecord(ParsedTdu tdu, TypeDef typeDef, CallReadOptions options, HeadReader onHead)
    {
        var connection = options.Connection;
        var properties = typeDef.Properties;
        ParserGuard.EnsureCollectionCount(connection?.ParsingWarehouse, properties.Length, IntPtr.Size);

        var values = new object?[properties.Length];
        var leased = false;
        ParsedTdu? previous = null;

        var offset = tdu.PayloadOffset;
        var ends = offset + (uint)tdu.PayloadLength;

        // The integer fields of the built-in record are judged by the type they were sent as.
        var quantized = ReferenceEquals(typeDef, WellKnownTypeDefs.QuantizedTensor);

        for (var i = 0; i < properties.Length; i++)
        {
            var current = await ParsedTdu.ParseAsync(tdu.Data, offset, ends, connection!);
            current.Depth = tdu.Depth + 1;

            if (current.Class == TduClass.Invalid)
                throw new Exception("Unknown type.");

            // It is read before a short form takes another's type.
            if (TensorHead.TryRead(current, out var head, allowRagged: true, connection?.ParsingWarehouse))
            {
                values[i] = onHead(head!, i);
                leased = true;
            }
            else
            {
                var ownType = current.Identifier != TduIdentifier.TypeContinuation
                    && current.Identifier != TduIdentifier.TypeOfTarget;

                if (current.Identifier == TduIdentifier.TypeContinuation && previous != null)
                    TakeTypeOf(ref current, previous.Value);
                else if (current.Identifier == TduIdentifier.TypeOfTarget)
                    TakeDeclared(ref current, properties[i].ValueType);

                values[i] = await Settle(Codec.ParseAsync(current, connection!, options.RequestSequence!));

                if (quantized && ownType)
                    values[i] = QuantizedTensor.NoteField(i, values[i], tdu.Data, offset, current.TotalLength);
            }

            if (current.TotalLength == 0)
                throw new Exception("Error while parsing structured data");

            offset += (uint)current.TotalLength;
            previous = current;
        }

        if (!leased)
            return DataDeserializer.CreateRecord(typeDef, values!);

        // The note of a decoded well-known record, as the record parser makes it.
        if (WellKnownTypeDefs.IsWellKnown(typeDef))
            WellKnownTypeDefs.NoteRecordDecoded();

        return new LeasedRecord(typeDef, values);
    }

    /// <summary>A tuple in a position that leases: an element may be a head, in its complete typed form only.</summary>
    static async AsyncReply<object?> ReadTuple(ParsedTdu tdu, Tru[] types, CallReadOptions options, HeadReader onHead)
    {
        var connection = options.Connection;
        ParserGuard.EnsureCollectionCount(connection?.ParsingWarehouse, types.Length, IntPtr.Size);

        var values = new object?[types.Length];
        var leased = false;
        ParsedTdu? previous = null;

        var offset = tdu.PayloadOffset;
        var ends = offset + (uint)tdu.PayloadLength;

        for (var i = 0; i < types.Length; i++)
        {
            var current = await ParsedTdu.ParseAsync(tdu.Data, offset, ends, connection!);
            current.Depth = tdu.Depth + 1;

            if (current.Class == TduClass.Invalid)
                throw new Exception("Unknown type.");

            if (TensorHead.TryRead(current, out var head, allowRagged: true, connection?.ParsingWarehouse))
            {
                values[i] = onHead(head!, i);
                leased = true;
            }
            else
            {
                if (current.Identifier == TduIdentifier.TypeContinuation && previous != null)
                    TakeTypeOf(ref current, previous.Value);
                else if (current.Identifier == TduIdentifier.TypeOfTarget)
                    TakeDeclared(ref current, types[i]);

                values[i] = await Settle(Codec.ParseAsync(current, connection!, options.RequestSequence!));
            }

            if (current.TotalLength == 0)
                throw new Exception("Error while parsing structured data");

            offset += (uint)current.TotalLength;
            previous = current;
        }

        return leased
            ? new LeasedTuple(types, values)
            : DataDeserializer.CreateTuple(types.Select(x => x.RuntimeType).ToArray(), values!);
    }

    /// <summary>The items of a block, each where a leased value may be.</summary>
    static async AsyncReply<List<object?>> ReadLeasedItems(
        byte[] data, uint start, uint ends, CallReadOptions options, Func<int, int> argumentAt, HeadCounter counter)
    {
        var items = await BlockItems(data, start, ends, options.Connection);
        var values = new List<object?>(items.Count);
        ParsedTdu? previous = null;

        foreach (var current in items)
        {
            var argument = argumentAt(values.Count);
            values.Add(await LeasedItem(current, previous, options,
                (head, member) => counter.Take(head, argument, member)));

            // The next continuation takes the type this item resolved to, not its short form:
            // the composers chain a run of one type as continuations of its first item.
            var resolved = current;
            if (!TensorHead.TryRead(current, out _, allowRagged: true, options.Connection?.ParsingWarehouse)
                && current.Identifier == TduIdentifier.TypeContinuation && previous != null)
                TakeTypeOf(ref resolved, previous.Value);
            previous = resolved;
        }

        return values;
    }

    /// <summary><c>Arguments</c>: a positional <c>List</c> or a <c>TypedMap&lt;UInt8, Dynamic&gt;</c>, heads in positions 5 and 6.</summary>
    static async AsyncReply<(CallArgumentsForm Form, object Value)> ReadArguments(
        ParsedTdu item, HeadCounter counter, CallReadOptions options)
    {
        var connection = options.Connection;
        var ends = item.PayloadOffset + (uint)item.PayloadLength;

        if (item.Identifier == TduIdentifier.List)
        {
            var list = await ReadLeasedItems(item.Data, item.PayloadOffset, ends, options, at => at, counter);
            return (CallArgumentsForm.List, list.ToArray());
        }

        if (!IsIndexedMap(item))
            throw new CallValueException(LeaseErrors.Arguments);

        var tru = (TruComposite)item.Metadata;

        var keysTdu = await ParsedTdu.ParseAsync(item.Data, item.PayloadOffset, ends, connection!);
        if (keysTdu.Class == TduClass.Invalid)
            throw new Exception("Unknown type.");

        var valuesStart = keysTdu.PayloadOffset + (uint)keysTdu.PayloadLength;
        var valuesTdu = await ParsedTdu.ParseAsync(item.Data, valuesStart, ends, connection!);
        if (valuesTdu.Class == TduClass.Invalid)
            throw new Exception("Unknown type.");

        var keys = ((IEnumerable)(await Settle(DataDeserializer.TypedArrayParserAsync2(
                keysTdu, tru.SubTypes[0], connection!, options.RequestSequence!)))!)
            .Cast<object>()
            .Select(Convert.ToInt32)
            .ToArray();

        var seen = new HashSet<int>();
        foreach (var key in keys)
            if (!seen.Add(key))
                throw new CallValueException(LeaseErrors.ArgumentRepeated(key));

        var values = await ReadLeasedItems(
            valuesTdu.Data,
            valuesTdu.PayloadOffset,
            valuesTdu.PayloadOffset + (uint)valuesTdu.PayloadLength,
            options,
            // A value without its key: the counts disagree.
            at => at < keys.Length ? keys[at] : throw new CallValueException(LeaseErrors.MapCounts(keys.Length, at + 1)),
            counter);

        if (values.Count != keys.Length)
            throw new CallValueException(LeaseErrors.MapCounts(keys.Length, values.Count));

        ParserGuard.EnsureCollectionCount(connection?.ParsingWarehouse, keys.Length, 16);

        var map = new Map<byte, object>();
        for (var i = 0; i < keys.Length; i++)
            map.Add((byte)keys[i], values[i]!);

        return (CallArgumentsForm.Map, map);
    }

    /// <summary>
    /// Reads the value of a call request (docs/tensor-arguments.md, "Call requests"): the list
    /// <c>[target..., Arguments, Leases]</c> at <paramref name="offset"/>, items after
    /// <c>Leases</c> ignored. <c>Arguments</c> is the positional <c>List</c> or the
    /// <c>TypedMap&lt;UInt8, Dynamic&gt;</c>; each argument may be a head, and so may each field
    /// of a record or element of a tuple that is an argument, nothing deeper. Every head becomes a
    /// <see cref="LeaseRef"/> with the id <c>Leases</c> names for it in byte order.
    /// <para>
    /// The reply fails with a <see cref="CallValueException"/> when a rule of the value or of
    /// <c>Leases</c> is broken, and with another error when an item cannot be decoded (a head
    /// where none may be among them). Both are parse errors; a <see cref="ParserLimitException"/>
    /// is a value above this side's limits.
    /// </para>
    /// </summary>
    /// <param name="targetCount">The items before <c>Arguments</c> (<see cref="CallTargetCount"/>).</param>
    public static async AsyncReply<CallRequestRead> ReadCallRequest(
        byte[] data, uint offset, uint ends, int targetCount, CallReadOptions options)
        => await ReadCallArguments(await ReadCallTarget(data, offset, ends, targetCount, options));

    /// <summary>
    /// The first half of <see cref="ReadCallRequest"/>: the items of the call request at
    /// <paramref name="offset"/> and its target, decoded; <c>Arguments</c> and <c>Leases</c>
    /// located and not read. <c>Deadline</c>, which counts from now on, is read when the request
    /// has it, and <c>Leases</c> then is checked before it (docs/call-deadline.md). A node resolves the target and applies its managers between the two
    /// halves, so that nothing in the arguments is decoded for a call it refuses
    /// (docs/tensor-arguments.md, "Node", step 1).
    /// </summary>
    /// <exception cref="CallValueException">The value is no list, or has too few items.</exception>
    public static async AsyncReply<CallTargetRead> ReadCallTarget(
        byte[] data, uint offset, uint ends, int targetCount, CallReadOptions options)
    {
        var connection = options.Connection;
        var items = await ListItems(data, offset, ends, connection);

        if (items.Count < targetCount + 2)
            throw new CallValueException(LeaseErrors.CallItems(items.Count, targetCount + 2));

        var target = new object?[targetCount];

        for (var i = 0; i < targetCount; i++)
        {
            var current = items[i];

            if (current.Identifier == TduIdentifier.TypeContinuation && i > 0)
            {
                TakeTypeOf(ref current, items[i - 1]);
                items[i] = current;
            }

            target[i] = await Settle(Codec.ParseAsync(current, connection!, options.RequestSequence!));
        }

        int? deadline = null;
        Exception? refusal = null;

        if (items.Count > targetCount + 2)
        {
            try
            {
                // Told in the order of the items: what is wrong with Leases comes first.
                await ReadLeasesItem(items[targetCount + 1], items[targetCount], options);
                deadline = ReadDeadlineItem(items[targetCount + 2]);
            }
            catch (Exception ex)
            {
                refusal = Unwrap(ex);
            }
        }

        return new CallTargetRead(target, items[targetCount], items[targetCount + 1], deadline, refusal, options);
    }

    /// <summary>
    /// The second half of <see cref="ReadCallRequest"/>: <c>Leases</c> and <c>Arguments</c> of a
    /// call whose target <see cref="ReadCallTarget"/> read. Fails as <see cref="ReadCallRequest"/>
    /// does.
    /// </summary>
    public static async AsyncReply<CallRequestRead> ReadCallArguments(CallTargetRead call)
    {
        var options = call.Options;

        if (call.Refusal != null)
            throw call.Refusal;

        var decodedBefore = WellKnownTypeDefs.RecordsDecoded;

        // The ids first: they are paired with the heads as the heads are read.
        var ids = await ReadLeasesItem(call.LeasesItem, call.ArgumentsItem, options);
        var counter = new HeadCounter(ids, options.SenderParity);

        var (form, arguments) = await ReadArguments(call.ArgumentsItem, counter, options);
        counter.Check();

        return new CallRequestRead(call.Target, form, arguments, counter.Leases.ToArray(), call.Deadline,
            WellKnownTypeDefs.RecordsDecoded != decodedBefore);
    }

    /// <summary>
    /// Reads the value of a <c>Leased</c> reply (docs/tensor-arguments.md, "Reply: Leased"): the
    /// list <c>[Value, Leases]</c> at <paramref name="offset"/>, items after <c>Leases</c>
    /// ignored. The value may be a head, or a record or tuple with heads as fields or elements; it
    /// has at least one. Fails as <see cref="ReadCallRequest"/> does.
    /// </summary>
    public static async AsyncReply<LeasedReplyRead> ReadLeasedReply(byte[] data, uint offset, uint ends, CallReadOptions options)
    {
        var decodedBefore = WellKnownTypeDefs.RecordsDecoded;
        var items = await ListItems(data, offset, ends, options.Connection);

        if (items.Count < 2)
            throw new CallValueException(LeaseErrors.CallItems(items.Count, 2));

        var ids = await ReadLeasesItem(items[1], items[0], options);
        var counter = new HeadCounter(ids, options.SenderParity);
        var value = await LeasedItem(items[0], null, options, (head, member) => counter.Take(head, null, member));

        if (counter.Count == 0)
            throw new CallValueException(LeaseErrors.NoHead);

        counter.Check();
        return new LeasedReplyRead(value, counter.Leases.ToArray(), WellKnownTypeDefs.RecordsDecoded != decodedBefore);
    }

    // ---- composing -------------------------------------------------------------------------

    /// <summary>The values being composed where a leased value may be, on this thread.</summary>
    internal sealed class LeaseScope
    {
        /// <summary>The lease ids of the heads written so far, in byte order.</summary>
        internal readonly List<uint> Ids = new();

        /// <summary>For every value being composed, outermost first: the heads written directly inside it.</summary>
        internal readonly List<int> Frames = new();
    }

    [ThreadStatic]
    static LeaseScope? currentScope;

    internal static LeaseScope? CurrentScope => currentScope;

    /// <summary>
    /// Composes what <paramref name="compose"/> composes through <see cref="Codec.ComposeInternal"/>
    /// where a leased value may be: each such value may be a <see cref="LeaseRef"/>, or a
    /// <see cref="LeasedComposite"/> with leases as fields or elements, and nothing deeper. The ids
    /// come back in the order of the heads in the bytes.
    /// </summary>
    static (T Result, uint[] Leases) ComposeLeased<T>(Func<T> compose)
    {
        var outer = currentScope;
        var scope = new LeaseScope();
        currentScope = scope;

        try
        {
            return (compose(), scope.Ids.ToArray());
        }
        finally
        {
            currentScope = outer;
        }
    }

    /// <summary>
    /// Composes a value inside a lease scope: a lease as its head, in the complete typed form, at
    /// the value or one level down in a record or tuple; anything else as the general composer
    /// does, refusing a lease deeper inside it.
    /// </summary>
    internal static Tdu ComposeInScope(LeaseScope scope, object value, Warehouse warehouse, EpConnection connection)
    {
        var depth = scope.Frames.Count;

        if (value is LeaseRef lease)
        {
            if (depth > 1)
                throw new InvalidOperationException(LeaseErrors.MisplacedLease);

            // One level down: the value around it has to be a record or a tuple, checked when it ends.
            if (depth == 1)
                scope.Frames[0]++;

            scope.Ids.Add(lease.LeaseId);
            return DataSerializer.TensorHeadComposer(lease.Head, connection);
        }

        if (value is TensorHead)
            throw new InvalidOperationException(LeaseErrors.HeadWithoutLease);

        scope.Frames.Add(0);
        int heads;
        Tdu tdu;

        try
        {
            tdu = Codec.ComposeValue(value, warehouse, connection);
        }
        finally
        {
            heads = scope.Frames[scope.Frames.Count - 1];
            scope.Frames.RemoveAt(scope.Frames.Count - 1);
        }

        if (heads > 0 && !(depth == 0 && HoldsMembers(tdu)))
            throw new InvalidOperationException(LeaseErrors.MisplacedLease);

        return tdu;
    }

    /// <summary>A record or a tuple: what may hold a head one level down.</summary>
    static bool HoldsMembers(Tdu tdu)
        => tdu.Identifier == TduIdentifier.Typed
           && (tdu.Metadata is TruTypeDef
               || (tdu.Metadata is TruComposite composite && IsTuple(composite.Identifier)));

    internal static Tdu ComposeComposite(LeasedComposite composite, Warehouse warehouse, EpConnection connection)
        => composite.Compose(warehouse, connection);

    static void CheckComposedIds(uint[] leases, LeaseParity? senderParity)
    {
        if (senderParity == null)
            return;

        var own = new HashSet<uint>();

        foreach (var id in leases)
        {
            if (ParityOf(id) != senderParity.Value)
                continue;

            if (!own.Add(id))
                throw new InvalidOperationException(LeaseErrors.LeaseRepeated(id));
        }
    }

    /// <summary><c>Leases</c>: <c>Null</c> without heads, never an empty list.</summary>
    static Tdu LeasesItem(uint[] leases, Warehouse warehouse, EpConnection? connection)
        => Codec.ComposeInternal(leases.Length == 0 ? null! : leases, warehouse, connection!);

    /// <summary>The <c>Arguments</c> of a call, its heads where they may be. Run inside <see cref="ComposeLeased"/>.</summary>
    static Tdu ComposeArguments(object arguments, Warehouse warehouse, EpConnection? connection)
    {
        if (arguments is Map<byte, object> indexed)
            // TypedMap<UInt8, Dynamic>, the values being where a head may be.
            return DataSerializer.ComposeTypedMap(indexed, typeof(byte), typeof(object), warehouse, connection!);

        if (arguments is IList<object> list)
        {
            var items = new TduBuffer(source: list);
            var count = 0;

            foreach (var argument in list)
            {
                ParserGuard.EnsureRemoteCollectionCount(connection, ++count, 8);
                items.AddItem(Codec.ComposeInternal(argument!, warehouse, connection!));
            }

            return Tdu.Of(TduIdentifier.List, null, items, null);
        }

        throw new ArgumentException(LeaseErrors.ArgumentsToCompose, nameof(arguments));
    }

    static Warehouse WarehouseOf(CallComposeOptions? options)
        => options?.Warehouse ?? options?.Connection?.ParsingWarehouse ?? Warehouse.Default;

    /// <summary>
    /// Composes the value of a call request (docs/tensor-arguments.md, "Call requests"):
    /// <c>[target..., Arguments, Leases]</c>. <paramref name="arguments"/> is an <c>object[]</c>
    /// (the positional <c>List</c>) or a <c>Map&lt;byte, object&gt;</c> of argument index to value
    /// (the indexed <c>TypedMap&lt;UInt8, Dynamic&gt;</c>). An argument may be a
    /// <see cref="LeaseRef"/>, or a <see cref="LeasedComposite"/> holding some; a lease is written
    /// as its head, in the complete typed form, and its id goes into <c>Leases</c> in byte order.
    /// <c>Leases</c> is <c>Null</c> when there is no head. <c>Deadline</c> follows when
    /// <paramref name="options"/> give one.
    /// </summary>
    /// <param name="target">The items before <c>Arguments</c>, e.g. <c>[resourceId, index]</c>.</param>
    /// <exception cref="InvalidOperationException">A lease anywhere else, or a <see cref="TensorHead"/> that is no lease.</exception>
    /// <exception cref="RemoteParserLimitException">The peer's limits refuse what is inline.</exception>
    public static ComposedLeases ComposeCallRequest(object?[] target, object arguments, CallComposeOptions? options = null)
    {
        var (value, leases) = ComposeCall(target, arguments, options);
        return new ComposedLeases(value.ToArray(), leases);
    }

    /// <summary>The whole packet of a call request, its value written once into it.</summary>
    internal static byte[] ComposeCallPacket(byte header, uint callbackId, object?[] target, object arguments, CallComposeOptions options)
        => Codec.ToPacket(header, callbackId, ComposeCall(target, arguments, options).Value);

    static (Tdu Value, uint[] Leases) ComposeCall(object?[] target, object arguments, CallComposeOptions? options)
    {
        var warehouse = WarehouseOf(options);
        var connection = options?.Connection;

        var items = new TduBuffer();

        foreach (var item in target)
            items.AddItem(Codec.ComposeInternal(item!, warehouse, connection!));

        var (composed, leases) = ComposeLeased(() => ComposeArguments(arguments, warehouse, connection));
        CheckComposedIds(leases, options?.SenderParity);

        items.AddItem(composed);
        items.AddItem(LeasesItem(leases, warehouse, connection));

        if (options?.Deadline is int deadline)
        {
            if (deadline < 0)
                throw new ArgumentOutOfRangeException(nameof(options), LeaseErrors.Deadline);

            items.AddItem(Codec.ComposeInternal((uint)deadline, warehouse, connection!));
        }

        var value = Tdu.Of(TduIdentifier.List, null, items, null);
        ParserGuard.EnsureRemotePacketSize(connection, (ulong)value.Length);
        return (value, leases);
    }

    /// <summary>
    /// Composes the value of a <c>Leased</c> reply (docs/tensor-arguments.md, "Reply: Leased"):
    /// <c>[Value, Leases]</c>. The result may be a <see cref="LeaseRef"/>, or a
    /// <see cref="LeasedComposite"/> holding some, and holds at least one.
    /// </summary>
    /// <exception cref="InvalidOperationException">The result holds no lease (it is sent as
    /// <c>Completed</c>), or holds one where a head may not be.</exception>
    public static ComposedLeases ComposeLeasedReply(object result, CallComposeOptions? options = null)
    {
        var (value, leases) = ComposeLeasedValue(result, options);
        return new ComposedLeases(value.ToArray(), leases);
    }

    /// <summary>The whole packet of a <c>Leased</c> reply, its value written once into it.</summary>
    internal static byte[] ComposeLeasedPacket(byte header, uint callbackId, object result, CallComposeOptions options)
        => Codec.ToPacket(header, callbackId, ComposeLeasedValue(result, options).Value);

    static (Tdu Value, uint[] Leases) ComposeLeasedValue(object result, CallComposeOptions? options)
    {
        var warehouse = WarehouseOf(options);
        var connection = options?.Connection;

        var (tdu, leases) = ComposeLeased(() => Codec.ComposeInternal(result, warehouse, connection!));

        if (leases.Length == 0)
            throw new InvalidOperationException(LeaseErrors.NoHead);

        CheckComposedIds(leases, options?.SenderParity);

        var items = new TduBuffer();
        items.AddItem(tdu);
        items.AddItem(LeasesItem(leases, warehouse, connection));

        var value = Tdu.Of(TduIdentifier.List, null, items, null);
        ParserGuard.EnsureRemotePacketSize(connection, (ulong)value.Length);
        return (value, leases);
    }

    // ---- which tensors are leased ----------------------------------------------------------

    /// <summary>
    /// Which of a message's tensors are leased (docs/tensor-arguments.md, "Sender: head or
    /// inline", rules 1 to 3; the rule of docs/tensor-large.md, "Node: head or inline", applied
    /// to a message): one above the peer's allocation limit or above the inline limit; then, while
    /// the tensors left inline pass half of the peer's packet limit, the largest, the earlier first
    /// among equals. A tensor without elements (0 bytes) is never leased.
    /// </summary>
    /// <param name="byteLengths">The bytes of the elements of each tensor, in byte order.</param>
    /// <returns>For each tensor, whether it is leased.</returns>
    public static bool[] ChooseLeases(IReadOnlyList<long> byteLengths, LeaseChoiceLimits limits)
        => PlanLeases(byteLengths, null, limits).Leased;

    /// <summary>
    /// <see cref="ChooseLeases"/> with ragged values (docs/tensor-ragged.md, "Leases"). An item is
    /// a tensor (offset bytes 0) or a ragged value: <paramref name="byteLengths"/> its element
    /// bytes, what a lease moves, and <paramref name="offsetBytes"/> the bytes of its offsets,
    /// which stay inline when it is leased. Rules 1 to 3, and the largest-first order of rule 2,
    /// use the content length, the sum of the two; an item without elements is passed over by them
    /// and its offsets count as inline.
    /// <para>
    /// Rule 6 refuses the message when one item's offsets are above the smaller of the peer's
    /// allocation limit and half its packet limit, or when rule 2 has leased every item with
    /// elements and the offsets left inline (of the leased ragged values and of those without
    /// elements) still pass half the packet limit. <see cref="LeaseChoiceLimits.AlreadyInline"/>
    /// takes part in rule 2 and not in rule 6, which counts the offsets alone.
    /// </para>
    /// </summary>
    /// <param name="offsetBytes">The offset bytes of each item, or null when every item is a tensor.</param>
    public static LeasePlan PlanLeases(IReadOnlyList<long> byteLengths, IReadOnlyList<long>? offsetBytes, LeaseChoiceLimits limits)
    {
        var allocation = limits.MaximumAllocationSize;
        var packet = limits.MaximumPacketSize;
        var inlineLimit = limits.InlineTensorLimit;
        var half = packet / 2;
        var leased = new bool[byteLengths.Count];

        long OffsetsOf(int index) => offsetBytes == null || index >= offsetBytes.Count ? 0 : offsetBytes[index];

        // Rule 6, its first half: offsets that no packet carries.
        long offsetsTotal = 0;

        for (var index = 0; index < byteLengths.Count; index++)
        {
            var offsets = OffsetsOf(index);
            offsetsTotal += offsets;

            if ((allocation > 0 && (ulong)offsets > allocation) || (packet > 0 && (ulong)offsets > half))
                return new LeasePlan(leased, true);
        }

        var inline = new List<(int Index, long Bytes)>();
        var total = limits.AlreadyInline;

        for (var index = 0; index < byteLengths.Count; index++)
        {
            var elements = byteLengths[index];
            var offsets = OffsetsOf(index);

            if (elements <= 0)
            {
                total += offsets;
                continue;
            }

            var bytes = elements + offsets;

            if ((allocation > 0 && (ulong)bytes > allocation) || (inlineLimit > 0 && bytes > inlineLimit))
            {
                leased[index] = true;
                total += offsets;
                continue;
            }

            inline.Add((index, bytes));
            total += bytes;
        }

        if (packet == 0 || total <= 0 || (ulong)total <= half)
            return new LeasePlan(leased, false);

        // Largest first; among equals the earlier, as a stable sort leaves them.
        foreach (var (index, bytes) in inline.OrderByDescending(x => x.Bytes))
        {
            leased[index] = true;
            total -= bytes - OffsetsOf(index);

            if (total <= 0 || (ulong)total <= half)
                return new LeasePlan(leased, false);
        }

        // Rule 6, its second half: everything with elements is leased and the offsets still pass half.
        return new LeasePlan(leased, offsetsTotal > 0 && (ulong)offsetsTotal > half);
    }

    // ---- region reads: GetPropertyRegion and GetLeaseRegion --------------------------------

    static uint[] ToWire(IReadOnlyList<int> indexes)
    {
        var wire = new uint[indexes.Count];

        for (var i = 0; i < wire.Length; i++)
        {
            if (indexes[i] < 0)
                throw new ArgumentOutOfRangeException(nameof(indexes), "An index of a region is not negative.");

            wire[i] = (uint)indexes[i];
        }

        return wire;
    }

    /// <summary>The indexes of a region as the receiver uses them, or null when it is not a list of numbers an index can hold.</summary>
    internal static int[]? ReadIndexes(object? value)
    {
        if (!(value is IEnumerable items) || value is string)
            return null;

        var indexes = new List<int>();

        foreach (var item in items)
        {
            if (item == null)
                return null;

            ulong index;

            try
            {
                index = Convert.ToUInt64(item);
            }
            catch (Exception)
            {
                return null;
            }

            if (index > int.MaxValue)
                return null;

            indexes.Add((int)index);
        }

        return indexes.ToArray();
    }

    /// <summary>
    /// Composes the value of <c>GetLeaseRegion</c>: <c>[LeaseId, Offset, Size]</c>,
    /// <c>LeaseId</c> unsigned in the fewest bytes and <c>Size</c> written as a continuation of
    /// <c>Offset</c> (the tail <c>GetPropertyRegion</c> shares).
    /// </summary>
    public static byte[] ComposeLeaseRegionRequest(uint leaseId, IReadOnlyList<int> offset, IReadOnlyList<int> size,
        EpConnection? connection = null)
        => Codec.Compose(new object[] { leaseId, ToWire(offset), ToWire(size) },
            connection?.ParsingWarehouse ?? Warehouse.Default, connection!);

    /// <summary>
    /// Reads the value of <c>GetLeaseRegion</c>. The id is not checked against anything here: an
    /// id the receiver holds no lease under, 0 included, is answered <c>LeaseNotFound</c> by the
    /// connection.
    /// </summary>
    /// <exception cref="CallValueException">An item is missing or not of its type (a <c>ParseError</c>).</exception>
    public static LeaseRegionRequest ReadLeaseRegionRequest(byte[] data, uint offset, Warehouse? warehouse = null)
    {
        var (_, value) = Codec.ParseSync(data, offset, warehouse ?? Warehouse.Default);

        if (!(value is object[] items) || items.Length < 3)
            throw new CallValueException("GetLeaseRegion has three items: LeaseId, Offset and Size.");

        if (!TryUnsigned(items[0], out var leaseId) || leaseId > uint.MaxValue)
            throw new CallValueException("The LeaseId of GetLeaseRegion is an unsigned integer.");

        var regionOffset = ReadIndexes(items[1]);
        var regionSize = ReadIndexes(items[2]);

        if (regionOffset == null || regionSize == null)
            throw new CallValueException("The Offset and Size of GetLeaseRegion are lists of indexes.");

        return new LeaseRegionRequest((uint)leaseId, regionOffset, regionSize);
    }

    /// <summary>An integer that is not negative, of any width.</summary>
    internal static bool TryUnsigned(object? value, out ulong number)
    {
        switch (value)
        {
            case byte v: number = v; return true;
            case ushort v: number = v; return true;
            case uint v: number = v; return true;
            case ulong v: number = v; return true;
            case sbyte v when v >= 0: number = (ulong)v; return true;
            case short v when v >= 0: number = (ulong)v; return true;
            case int v when v >= 0: number = (ulong)v; return true;
            case long v when v >= 0: number = (ulong)v; return true;
            default: number = 0; return false;
        }
    }

    /// <summary>
    /// Composes the reply of a region read, <c>GetPropertyRegion</c> or <c>GetLeaseRegion</c>:
    /// <c>[Age, Value]</c>, <c>Age</c> 0 for a lease, which has one revision.
    /// </summary>
    public static byte[] ComposeRegionReply(ulong age, Tensor region, EpConnection? connection = null)
        => Codec.Compose(new object[] { age, region }, connection?.ParsingWarehouse ?? Warehouse.Default, connection!);

    /// <summary>
    /// Reads the decoded reply of a region read. A head as the <c>Value</c> never gets here: the
    /// general parser refuses it (docs/tensor-arguments.md, "Room for F, Q2 and I").
    /// </summary>
    /// <exception cref="CallValueException">It is not <c>[Age, Tensor]</c>; a ragged <c>Value</c>
    /// with the message of docs/tensor-ragged.md ("Heads").</exception>
    public static (ulong Age, Tensor Value) ReadRegionReply(object? value)
    {
        // A ragged value decodes, and is refused before the region is looked at.
        if (value is IList list && list.Count >= 2 && list[1] is RaggedTensor ragged)
            throw new CallValueException(RaggedTensor.RegionValueMessage(ragged));
        if (!(value is IList items) || items.Count < 2 || !(items[1] is Tensor region))
            throw new CallValueException("The reply to a region read carried no tensor.");

        if (!TryUnsigned(items[0], out var age))
            throw new CallValueException("The age of a region read is an unsigned integer.");

        return (age, region);
    }

    // ---- LeaseEnded ------------------------------------------------------------------------

    /// <summary>
    /// Composes the value of <c>LeaseEnded</c>: <c>[Leases, Code]</c>, <c>Code</c> unsigned in the
    /// fewest bytes or <c>Null</c>.
    /// </summary>
    public static byte[] ComposeLeaseEnded(IReadOnlyList<uint> leases, ushort? code, EpConnection? connection = null)
        => Codec.Compose(new object?[] { leases.ToArray(), code }, connection?.ParsingWarehouse ?? Warehouse.Default, connection!);

    /// <summary>
    /// Reads the value of <c>LeaseEnded</c>. An id the receiver does not know is the connection's
    /// to ignore; a code it does not know is kept as its number.
    /// </summary>
    /// <exception cref="CallValueException">An item is missing or not of its type (the notification is dropped).</exception>
    public static LeaseEndedValue ReadLeaseEnded(byte[] data, uint offset, uint ends, Warehouse? warehouse = null)
    {
        warehouse ??= Warehouse.Default;

        var tdu = ParsedTdu.ParseSync(data, offset, ends, warehouse);

        if (tdu.Class == TduClass.Invalid)
            throw new Exception("DataType can't be parsed.");

        if (tdu.Identifier != TduIdentifier.List)
            throw new CallValueException("LeaseEnded is a list: Leases and Code.");

        var listEnds = tdu.PayloadOffset + (uint)tdu.PayloadLength;
        var first = ParsedTdu.ParseSync(data, tdu.PayloadOffset, listEnds, warehouse);

        if (first.Class == TduClass.Invalid || !IsUInt32List(first))
            throw new CallValueException("The Leases of LeaseEnded is a TypedList<UInt32>.");

        var leases = Numbers(Codec.ParseSync(first, warehouse));

        var at = tdu.PayloadOffset + (uint)first.TotalLength;

        if (at >= listEnds)
            throw new CallValueException("LeaseEnded has two items: Leases and Code.");

        var second = ParsedTdu.ParseSync(data, at, listEnds, warehouse);

        if (second.Class == TduClass.Invalid)
            throw new CallValueException("The Code of LeaseEnded is a UInt16 or null.");

        if (second.Identifier == TduIdentifier.Null)
            return new LeaseEndedValue(leases, null);

        var code = Codec.ParseSync(second, warehouse);

        if (!TryUnsigned(code, out var number) || number > ushort.MaxValue)
            throw new CallValueException("The Code of LeaseEnded is a UInt16 or null.");

        return new LeaseEndedValue(leases, (ushort)number);
    }
}
