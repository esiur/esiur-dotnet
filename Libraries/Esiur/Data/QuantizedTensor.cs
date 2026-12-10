#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Esiur.Core;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Data;

/// <summary>
/// The codes of <see cref="QuantizedTensor.Packing"/> (docs/tensor-quantized.md, "Packing"). Codes
/// 4 to 255 are reserved; a record with one still decodes and validates by the reduced rules, and
/// only <see cref="QuantizedTensor.Dequantize"/> refuses it. <c>Packing</c> is a <c>byte</c>, not an
/// enum, so it composes as <c>UInt8</c> and an unknown code keeps its value.
/// </summary>
public static class QuantizedPacking
{
    /// <summary><c>Values</c> holds one element per element.</summary>
    public const byte None = 0;

    /// <summary>4 bits, two's complement, -8 to 7; the first element in the low nibble.</summary>
    public const byte Int4 = 1;

    /// <summary>4 bits, 0 to 15; the first element in the low nibble.</summary>
    public const byte UInt4 = 2;

    /// <summary>
    /// OCP MX FP4: 1 sign, 2 exponent bits with bias 1, 1 fraction bit; ±0.5 to ±6, no NaN or
    /// infinity. The first element in the low nibble.
    /// </summary>
    public const byte Float4E2M1 = 3;

    /// <summary>The name of a code as the messages of "Validation" write it: <c>Int4</c>, or <c>9</c> for an unknown one.</summary>
    internal static string NameOf(byte packing) => packing switch
    {
        Int4 => "Int4",
        UInt4 => "UInt4",
        Float4E2M1 => "Float4E2M1",
        _ => packing.ToString(),
    };

    internal static bool IsKnown(byte packing) => packing <= Float4E2M1;
}

/// <summary>
/// A <see cref="QuantizedTensor"/> that breaks a rule of "Validation" (docs/tensor-quantized.md).
/// The message is the rule's, the same in every library.
/// </summary>
public sealed class QuantizedTensorException : InvalidOperationException
{
    public QuantizedTensorException(string message) : base(message)
    {
    }
}

/// <summary>
/// An integer field of a <see cref="QuantizedTensor"/> that did not arrive as an integer type
/// (<see cref="QuantizedTensor.NoteField"/>): what it decoded to, and the bytes of its TDU. It is
/// what the record keeps for that field as a peer sent it. Rule 0 refuses it whatever it holds,
/// and the composer writes the bytes again.
/// </summary>
internal sealed class WireField
{
    /// <summary>What the TDU decoded to.</summary>
    internal readonly object Value;

    /// <summary>The TDU, complete.</summary>
    internal readonly byte[] Bytes;

    internal WireField(object value, byte[] bytes)
    {
        Value = value;
        Bytes = bytes;
    }

    public override string? ToString() => Value.ToString();
}

/// <summary>
/// <c>Esiur.QuantizedTensor</c> (docs/tensor-quantized.md): quantized values and the parameters
/// that give them meaning, <c>real[i] = (Values[i] - ZeroPoint[j]) × Scale[j]</c>. A well-known
/// record: every library has its definition built in (TypeDef <c>0xFFFFFFFFFFFFFF01</c>,
/// <see cref="WellKnownTypeDefs.QuantizedTensor"/>), so it travels without a definition fetch.
/// <para>
/// The properties are named as on the wire and are the six fields of the definition, in its
/// order; the class has no other public property, so <c>System.Text.Json</c> writes exactly the
/// six keys. The definition is frozen at 4.0: a later form is a new definition with a new id,
/// never a change to this one.
/// </para>
/// <para>
/// A record is checked by <see cref="Validate()"/> where a value meets a member, never by the
/// parser, and it is not copied when it is set: it must not be changed in place afterwards.
/// </para>
/// </summary>
public sealed class QuantizedTensor : IRecord
{
    uint[]? blocks;
    byte packing;
    Tensor? scale;
    Tensor? values;
    uint width;
    Tensor? zeroPoint;

    // The six fields as a peer sent them, in the order of the definition, when one of them does
    // not fit its property (a Packing of 300 or sent as a float, a Width of Null, a ZeroPoint that
    // is a string, ...): the property then holds its default, and the rules, the composer and
    // Dequantize read these values instead, so the record is judged by what was sent. A field that
    // does fit is kept here as its property holds it. Setting any property drops them.
    object?[]? wire;

    /// <summary>
    /// One item per dimension of the logical shape: the elements one scale covers along that
    /// dimension, or 0 when one scale covers all of it. Null when the scale is per tensor
    /// (<see cref="PerAxis"/> and <see cref="Blocked"/> give the lists of the other two common
    /// forms). A list of zeros means what null means and is kept as it is.
    /// </summary>
    public uint[]? Blocks { get => blocks; set { blocks = value; wire = null; } }

    /// <summary>How <see cref="Values"/> is packed (<see cref="QuantizedPacking"/>); 0 when it is not.</summary>
    public byte Packing { get => packing; set { packing = value; wire = null; } }

    /// <summary>
    /// The scale: a tensor of <c>Float16</c>, <c>BFloat16</c>, <c>Float32</c> or <c>Float64</c>
    /// with one element per block: the logical shape without the dimensions whose block is 0, and
    /// <c>ceil(D[d] / Blocks[d])</c> in each of the others.
    /// </summary>
    public Tensor? Scale { get => scale; set { scale = value; wire = null; } }

    /// <summary>The quantized values: a tensor of <c>Int8</c>, <c>UInt8</c>, <c>Int16</c>, <c>UInt16</c>, <c>Int32</c> or an FP8 type.</summary>
    public Tensor? Values { get => values; set { values = value; wire = null; } }

    /// <summary>The logical size of the last dimension when <see cref="Packing"/> is not 0; 0 otherwise.</summary>
    public uint Width { get => width; set { width = value; wire = null; } }

    /// <summary>A tensor of the shape of <see cref="Scale"/>, or null for zero.</summary>
    public Tensor? ZeroPoint { get => zeroPoint; set { zeroPoint = value; wire = null; } }

    /// <summary>
    /// The <see cref="Blocks"/> of a per-axis record: one scale per element along
    /// <paramref name="axis"/> of a logical shape of <paramref name="rank"/> dimensions, 1 at
    /// <paramref name="axis"/> and 0 elsewhere. <see cref="Scale"/> then has rank 1 and the size of
    /// that dimension. A per-tensor record has <see cref="Blocks"/> null.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><c>Axis 3 is outside rank 2.</c></exception>
    public static uint[] PerAxis(int rank, int axis)
    {
        var result = Blocked(rank, axis, 1);
        for (var d = 0; d < result.Length; d++)
            if (d != axis)
                result[d] = 0;
        return result;
    }

    /// <summary>
    /// The <see cref="Blocks"/> of a record blocked along one axis: one scale per
    /// <paramref name="blockSize"/> elements along <paramref name="axis"/> and per element along
    /// every other dimension, <paramref name="blockSize"/> at <paramref name="axis"/> and 1
    /// elsewhere. <see cref="Scale"/> then has the logical shape except at
    /// <paramref name="axis"/>, where it is <c>ceil(D / blockSize)</c>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <c>Axis 3 is outside rank 2.</c> or <c>Block size 0 is not from 1 to 4294967295.</c>
    /// </exception>
    public static uint[] Blocked(int rank, int axis, uint blockSize)
    {
        // The messages are those of esiur-ts, with no parameter name appended.
        if (axis < 0 || axis >= rank)
            throw new ArgumentOutOfRangeException($"Axis {axis} is outside rank {rank}.", (Exception?)null);
        if (blockSize < 1)
            throw new ArgumentOutOfRangeException($"Block size {blockSize} is not from 1 to {uint.MaxValue}.", (Exception?)null);

        var result = new uint[rank];
        for (var d = 0; d < rank; d++)
            result[d] = d == axis ? blockSize : 1;
        return result;
    }

    /// <summary>
    /// The fields as a peer sent them, in the order of the definition, when one of them does not
    /// fit its property; null when every field fits (the properties are then the record).
    /// </summary>
    internal object?[]? WireFields => wire;

    // The fields the rules read: as sent, or the properties.
    object?[] Fields() => wire ?? new object?[] { blocks, packing, scale, values, width, zeroPoint };

    /// <summary>
    /// The record of the six decoded field values of <c>Esiur.QuantizedTensor</c>, in the order of
    /// the definition, as the parser or a lease left them. A value that fits its property is set
    /// there, in the property's type; when one does not, the property keeps its default and that
    /// value is kept as it came, so the record is checked, composed and dequantized by what was
    /// sent, not by a converted or defaulted copy.
    /// </summary>
    internal static QuantizedTensor FromFields(IReadOnlyList<object?> fields)
    {
        if (fields.Count != 6)
            throw new ArgumentException($"{WellKnownTypeDefs.QuantizedTensorName} has 6 fields, not {fields.Count}.", nameof(fields));

        var record = new QuantizedTensor();
        var kept = fields.ToArray();
        var fits = true;

        // An integer field fits when rule 0 passes it: sent as an integer type of any width, and
        // in range. Null fits only Blocks; in the other two it is kept, and rule 0 refuses it.
        if (fields[0] != null)
        {
            if (BlocksOf(fields[0], out var b))
                kept[0] = record.blocks = b;
            else
                fits = false;
        }

        if (InRange(fields[1], byte.MaxValue, out var p))
            kept[1] = record.packing = (byte)p;
        else
            fits = false;

        if (fields[2] is Tensor s)
            record.scale = s;
        else if (fields[2] != null)
            fits = false;

        if (fields[3] is Tensor v)
            record.values = v;
        else if (fields[3] != null)
            fits = false;

        if (InRange(fields[4], uint.MaxValue, out var w))
            kept[4] = record.width = (uint)w;
        else
            fits = false;

        if (fields[5] is Tensor z)
            record.zeroPoint = z;
        else if (fields[5] != null)
            fits = false;

        // A field that passed is kept in its declared type and one that did not as it was sent, so
        // a relay writes the first as the declaration says and the second as it arrived.
        if (!fits)
            record.wire = kept;

        return record;
    }

    // A value sent as an integer type of any width, Int128 and UInt128 included, from 0 to max.
    static bool InRange(object? value, ulong max, out ulong result)
    {
        result = 0;
        if (!IntegerOf(value, out var integer) || integer.Sign < 0 || integer > max)
            return false;
        result = (ulong)integer;
        return true;
    }

    // The value of a field that was sent as an integer type, of any width. False for anything
    // else, whatever its value: a float, a decimal, a Bool, a string, Null (rule 0 goes by the wire
    // type first, and the decoded value has the CLR type of the TDU it came as).
    static bool IntegerOf(object? value, out BigInteger integer)
    {
        integer = BigInteger.Zero;
        switch (value)
        {
            case sbyte x: integer = x; return true;
            case byte x: integer = x; return true;
            case short x: integer = x; return true;
            case ushort x: integer = x; return true;
            case int x: integer = x; return true;
            case uint x: integer = x; return true;
            case long x: integer = x; return true;
            case ulong x: integer = x; return true;
            case Int128 x: integer = ((BigInteger)unchecked((long)x.MSB) << 64) + x.LSB; return true;
            case UInt128 x: integer = ((BigInteger)x.MSB << 64) + x.LSB; return true;
            default: return false;
        }
    }

    static bool IsIntegerType(Type? type)
        => type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort)
           || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong)
           || type == typeof(Int128) || type == typeof(UInt128);

    // What a typed list of an integer type decodes to: an array (or a list) of that type.
    static bool IsIntegerList(object value)
    {
        var type = value.GetType();
        var element = type.IsArray && type.GetArrayRank() == 1
            ? type.GetElementType()
            : type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)
                ? type.GetGenericArguments()[0]
                : null;

        return IsIntegerType(element);
    }

    /// <summary>
    /// Rule 0 goes by the type a field was sent as, and the composer of this library does not
    /// keep that type: it writes a float that holds an integer as an integer. So a reader notes
    /// each integer field of the record (<c>Blocks</c>, <c>Packing</c>, <c>Width</c>) that arrived
    /// as anything but an integer type, or for <c>Blocks</c> anything but <c>Null</c> or a typed
    /// list of one, with the bytes of its TDU: the field is then a <see cref="WireField"/>, which
    /// rule 0 refuses and the composer writes again as it arrived, so the node that binds a
    /// record a relay passed on refuses it with the same message. <c>Null</c> is not noted; it is
    /// written as it is read.
    /// </summary>
    /// <param name="index">The field, in the order of the definition.</param>
    /// <param name="value">What the field's TDU decoded to.</param>
    /// <param name="data">The buffer the TDU is in, complete with its own type.</param>
    internal static object? NoteField(int index, object? value, byte[] data, uint offset, ulong length)
    {
        if (value == null)
            return null;

        var integer = index switch
        {
            0 => IsIntegerList(value),
            1 or 4 => IntegerOf(value, out _),
            _ => true,
        };

        return integer ? value : new WireField(value, data.Clip(offset, (uint)length));
    }

    // Blocks as rule 0 passes it: a typed list of an integer type, which decodes to an array of
    // that type, every item from 0 to 4294967295. False for a list of any other type, a plain
    // list whatever its items, and any value that is not a list.
    static bool BlocksOf(object? value, out uint[] result)
    {
        result = Array.Empty<uint>();

        if (value == null)
            return false;

        // By the exact type: to the runtime an int[] is a uint[] too, and an sbyte[] a byte[].
        if (value.GetType() == typeof(uint[]))
        {
            result = (uint[])value;
            return true;
        }

        if (!IsIntegerList(value))
            return false;

        var items = new List<uint>();
        foreach (var item in (System.Collections.IEnumerable)value)
        {
            if (!InRange(item, uint.MaxValue, out var block))
                return false;
            items.Add((uint)block);
        }

        result = items.ToArray();
        return true;
    }

    // The integer fields after rule 0, each in the range of its declared type.
    readonly struct IntegerFields
    {
        public readonly uint[]? Blocks;
        public readonly byte Packing;
        public readonly uint Width;

        public IntegerFields(uint[]? blocks, byte packing, uint width)
        {
            Blocks = blocks;
            Packing = packing;
            Width = width;
        }
    }

    // Rule 0 for Packing or Width: sent as an integer type and from 0 to max. An integer out of
    // range is named in decimal; anything else (a float whatever its value, a decimal, a Bool, a
    // string, Null) gets the message with no tail, the same in every library.
    static string? IntegerField(string name, object? value, ulong max, out ulong result)
    {
        result = 0;
        var range = "an integer from 0 to " + max.ToString(CultureInfo.InvariantCulture);

        if (!IntegerOf(value, out var integer))
            return Fail($"`{name}` must be {range}.");

        if (integer.Sign < 0 || integer > max)
            return Fail($"`{name}` must be {range}, not {integer.ToString(CultureInfo.InvariantCulture)}.");

        result = (ulong)integer;
        return null;
    }

    // Rule 0 of "Validation": Packing, Width and Blocks, in that order, by the type each was sent
    // as and then by value.
    static string? CheckIntegers(object?[] fields, out IntegerFields integers)
    {
        integers = default;

        var message = IntegerField("Packing", fields[1], byte.MaxValue, out var packing);
        if (message != null)
            return message;
        message = IntegerField("Width", fields[4], uint.MaxValue, out var width);
        if (message != null)
            return message;

        uint[]? blocks = null;
        if (fields[0] != null && !BlocksOf(fields[0], out blocks))
            return Fail($"`Blocks` must be null or a list of integers from 0 to {uint.MaxValue}.");

        integers = new IntegerFields(blocks, (byte)packing, (uint)width);
        return null;
    }


    /// <summary>
    /// Checks the record by the rules of "Validation" (docs/tensor-quantized.md), in their order,
    /// from the element types and shapes alone: no element is read. Rule 0 comes first:
    /// <c>Packing</c> (0 to 255) and <c>Width</c> (0 to 4294967295) hold integers in range and
    /// <c>Blocks</c> is null or a list of integers from 0 to 4294967295, each sent as an integer
    /// type of any width (the record's wire fields keep the type a peer sent; a float, a decimal,
    /// a <c>Bool</c> or a string is refused whatever its value). For a packing code this
    /// library does not know, the check is reduced to rule 1, <c>Values</c> of <c>UInt8</c> with
    /// rank 1 or more, <c>Width</c> 0 only for an empty last dimension, and rule 3.
    /// </summary>
    /// <exception cref="QuantizedTensorException">The message of the first rule that fails.</exception>
    public void Validate()
    {
        var message = Check(Fields());
        if (message != null)
            throw new QuantizedTensorException(message);
    }

    /// <summary>
    /// Checks a <c>QuantizedTensor</c> received with heads (docs/tensor-arguments.md) before any
    /// lease is loaded: a field that is a <see cref="LeaseRef"/>, a <see cref="TensorLease"/> or a
    /// <see cref="TensorHead"/> is checked by the element and shape of its head.
    /// </summary>
    /// <exception cref="ArgumentException">The record is not a <c>QuantizedTensor</c>.</exception>
    /// <exception cref="QuantizedTensorException">The message of the first rule that fails.</exception>
    public static void Validate(LeasedRecord record)
    {
        var message = Check(record);
        if (message != null)
            throw new QuantizedTensorException(message);
    }

    /// <summary>
    /// The check of "Validation" at the member boundary, for a value that meets a member at the
    /// top level: the rule's message when <paramref name="value"/> is a <c>QuantizedTensor</c>, or
    /// a <see cref="LeasedRecord"/> of one, that breaks a rule; null for any other value, which
    /// this check does not look into: the send-side check, and the receipt check of a message in
    /// which the parser decoded no well-known record (<see cref="DescribeInvalidDeep"/> walks the
    /// others).
    /// </summary>
    public static string? DescribeInvalid(object? value) => value switch
    {
        QuantizedTensor record => Check(record.Fields()),
        LeasedRecord leased when WellKnownTypeDefs.IsWellKnown(leased.TypeDef)
            && leased.TypeDef.Id == WellKnownTypeDefs.QuantizedTensorId => Check(leased),
        _ => null,
    };

    /// <summary>
    /// Throws the rule's message when <paramref name="value"/> is a <c>QuantizedTensor</c> (or a
    /// <see cref="LeasedRecord"/> of one) that breaks a rule: the send-side check of "Validation".
    /// </summary>
    /// <exception cref="QuantizedTensorException">The message of the first rule that fails.</exception>
    internal static void Refuse(object? value)
    {
        var message = DescribeInvalid(value);
        if (message != null)
            throw new QuantizedTensorException(message);
    }

    /// <summary>
    /// The failure of a request whose top-level value is a <c>QuantizedTensor</c> that breaks a
    /// rule (docs/tensor-quantized.md, "Validation"): Execution <c>RuntimeException</c> with the
    /// rule's message, the <see cref="QuantizedTensorException"/> kept as the inner exception;
    /// null when the value passes or is not such a record.
    /// </summary>
    internal static AsyncException? RefusalOf(object? value)
    {
        var message = DescribeInvalid(value);
        return message == null ? null : Refusal(new QuantizedTensorException(message));
    }

    /// <summary>
    /// The check of "Validation" for a value this side received (docs/tensor-quantized.md, "A
    /// record inside another value"): every <c>QuantizedTensor</c> in <paramref name="value"/>, at
    /// any depth, in the order of the bytes, the first that breaks a rule giving the message; null
    /// when every one passes. The walk goes through the items of a list, the values of a map (not
    /// its keys), the elements of a tuple and the fields of a record, and through nothing else: a
    /// tensor, a typed list of numbers, a resource and a lease hold no record. A
    /// <c>QuantizedTensor</c> is checked, not walked.
    /// <para>
    /// A receiver calls this only for a message in which the parser decoded a well-known record
    /// (<see cref="WellKnownTypeDefs.RecordsDecoded"/>); any other message needs
    /// <see cref="DescribeInvalid"/> at most.
    /// </para>
    /// </summary>
    /// <param name="warehouse">
    /// The warehouse whose definitions give the order of the fields of a record of a CLR type; with
    /// none, the order its properties are declared in.
    /// </param>
    public static string? DescribeInvalidDeep(object? value, Warehouse? warehouse = null)
    {
        // A stack of its own: the nesting of a received value is bounded by its bytes only.
        var stack = new Stack<object>();

        void Push(IEnumerable items)
        {
            var list = new List<object>();
            foreach (var item in items)
                if (item != null)
                    list.Add(item);
            for (var i = list.Count - 1; i >= 0; i--)
                stack.Push(list[i]);
        }

        if (value != null)
            stack.Push(value);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            string? message;

            switch (current)
            {
                case QuantizedTensor record:
                    message = Check(record.Fields());
                    if (message != null)
                        return message;
                    break;
                case LeasedRecord leased when ReferenceEquals(leased.TypeDef, WellKnownTypeDefs.QuantizedTensor):
                    message = Check(leased);
                    if (message != null)
                        return message;
                    break;
                case LeasedComposite composite:
                    Push(composite.Values);
                    break;
                case string:
                case Tensor:
                case RaggedTensor:
                case TensorHead:
                case LeaseRef:
                case TensorLease:
                case IResource:
                    break;
                case Record dynamicRecord:
                    Push(dynamicRecord.Select(field => field.Value));
                    break;
                case IRecord typedRecord:
                    Push(FieldsOfRecord(typedRecord, warehouse));
                    break;
                case IDictionary map:
                    Push(map.Values);
                    break;
                case Array array:
                    if (!HoldsNoRecord(array.GetType().GetElementType()!))
                        Push(array);
                    break;
                case IList list:
                    Push(list);
                    break;
                default:
                    if (ElementsOfTuple(current) is { } elements)
                        Push(elements);
                    break;
            }
        }

        return null;
    }

    /// <summary>
    /// <see cref="DescribeInvalid"/>, or <see cref="DescribeInvalidDeep"/> when the parser decoded
    /// a well-known record since <paramref name="decodedBefore"/>, a value of
    /// <see cref="WellKnownTypeDefs.RecordsDecoded"/> read before the message was decoded.
    /// </summary>
    internal static string? DescribeInvalidReceived(object? value, long decodedBefore, Warehouse? warehouse)
        => WellKnownTypeDefs.RecordsDecoded != decodedBefore
            ? DescribeInvalidDeep(value, warehouse)
            : DescribeInvalid(value);

    /// <summary>
    /// The failure of a request that received <paramref name="value"/> (docs/tensor-quantized.md,
    /// "Validation"): Execution <c>RuntimeException</c> with the message of the first
    /// <c>QuantizedTensor</c> in it that breaks a rule, at the top level or, when the parser
    /// decoded a well-known record since <paramref name="decodedBefore"/>, at any depth.
    /// </summary>
    internal static AsyncException? RefusalOfReceived(object? value, long decodedBefore, Warehouse? warehouse)
    {
        var message = DescribeInvalidReceived(value, decodedBefore, warehouse);
        return message == null ? null : Refusal(new QuantizedTensorException(message));
    }

    /// <summary><see cref="RefusalOfReceived"/> for a value the parser noted, or not, itself.</summary>
    internal static AsyncException? RefusalOfReceived(object? value, bool nested, Warehouse? warehouse)
    {
        var message = nested ? DescribeInvalidDeep(value, warehouse) : DescribeInvalid(value);
        return message == null ? null : Refusal(new QuantizedTensorException(message));
    }

    // An array of numbers, of booleans, of enums or of strings holds no record.
    static bool HoldsNoRecord(Type element)
        => element.IsPrimitive || element.IsEnum || element == typeof(string) || element == typeof(decimal)
           || element == typeof(DateTime) || (element.IsValueType && Nullable.GetUnderlyingType(element) is { } inner
               && (inner.IsPrimitive || inner.IsEnum));

    // The fields of a record of a CLR type, in the order of its definition when the warehouse has
    // it, and otherwise in the order its readable properties are declared.
    static IEnumerable<object?> FieldsOfRecord(IRecord record, Warehouse? warehouse)
    {
        var type = record.GetType();
        TypeDef? definition = null;

        if (warehouse != null)
        {
            try
            {
                definition = (Tru.FromType(type, warehouse) as TruTypeDef)?.TypeDef;
            }
            catch
            {
                // A type with no definition here is walked by its properties.
            }
        }

        var properties = definition != null && definition.Properties.All(p => p.PropertyInfo != null)
            ? definition.Properties.Select(p => p.PropertyInfo)
            : type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.MetadataToken);

        var fields = new List<object?>();

        foreach (var property in properties)
        {
            try
            {
                fields.Add(property.GetValue(record));
            }
            catch
            {
                // A field that cannot be read holds nothing to check.
            }
        }

        return fields;
    }

    // The elements of a ValueTuple or a Tuple, in order; null for any other value.
    static IEnumerable<object?>? ElementsOfTuple(object value)
    {
        var type = value.GetType();

        if (!type.IsGenericType)
            return null;

        var name = type.GetGenericTypeDefinition().FullName;

        if (name != null && name.StartsWith("System.ValueTuple`", StringComparison.Ordinal))
            return type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .OrderBy(f => f.Name == "Rest" ? int.MaxValue : int.Parse(f.Name.Substring(4), CultureInfo.InvariantCulture))
                .Select(f => f.GetValue(value));

        if (name != null && name.StartsWith("System.Tuple`", StringComparison.Ordinal))
            return type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(p => p.Name == "Rest" || p.Name.StartsWith("Item", StringComparison.Ordinal))
                .OrderBy(p => p.Name == "Rest" ? int.MaxValue : int.Parse(p.Name.Substring(4), CultureInfo.InvariantCulture))
                .Select(p => p.GetValue(value));

        return null;
    }

    /// <summary>The <see cref="AsyncException"/> that carries a <see cref="QuantizedTensorException"/>.</summary>
    internal static AsyncException Refusal(QuantizedTensorException exception)
        => new AsyncException(exception); // ErrorType.Exception, ExceptionCode.RuntimeException

    /// <summary>Whether an error is the refusal of a <c>QuantizedTensor</c> by its rules.</summary>
    internal static bool IsRefusal(Exception? error)
        => error is QuantizedTensorException || error?.InnerException is QuantizedTensorException;

    // The fields of a leased record, as the peer sent them, in the order of the definition.
    static object?[] FieldsOf(LeasedRecord record)
        => new[] { record["Blocks"], record["Packing"], record["Scale"], record["Values"], record["Width"],
                   record["ZeroPoint"] };

    static string? Check(LeasedRecord record)
    {
        if (record == null)
            throw new ArgumentNullException(nameof(record));

        if (!ReferenceEquals(record.TypeDef, WellKnownTypeDefs.QuantizedTensor))
            throw new ArgumentException($"{record.TypeDef.Name} is not {WellKnownTypeDefs.QuantizedTensorName}.", nameof(record));

        return Check(FieldsOf(record));
    }


    // A number as esiur-ts writes it in a message: whole numbers below 1e21 in full, others in the
    // shortest form that reads back, NaN and the infinities by name, and no negative zero.
    static string Format(double value)
    {
        if (double.IsNaN(value))
            return "NaN";
        if (double.IsInfinity(value))
            return value > 0 ? "Infinity" : "-Infinity";
        if (value == 0)
            return "0";
        if (value == Math.Floor(value) && Math.Abs(value) < 1e21)
            return value.ToString("F0", CultureInfo.InvariantCulture);
        return value.ToString("R", CultureInfo.InvariantCulture).Replace("E+", "e+").Replace("E-", "e-");
    }

    // The element type and shape of a tensor field, from the tensor or from a head.
    readonly struct FieldShape
    {
        public readonly TruIdentifier Element;
        public readonly int[] Shape;

        public FieldShape(TruIdentifier element, int[] shape)
        {
            Element = element;
            Shape = shape;
        }

        /// <summary>The tensor named by its descriptor: <c>Tensor&lt;Int8&gt;[3]</c>.</summary>
        public string Text => new TruTensor(Element, false, Shape.Select(x => (uint)x).ToArray()).ToString();
    }

    // What a tensor field holds. Null for a Null field and for anything that is not a tensor; a
    // ragged value is then named by its descriptor in `named`, and any other value sets `other`:
    // it has no name that is the same in every library, so its message has no tail.
    static FieldShape? ShapeOf(object? field, out string? named, out bool other)
    {
        named = null;
        other = false;

        switch (field)
        {
            case null:
                return null;
            // A ragged value arrives from the wire in a `Dynamic` field, and a ragged head is named
            // as the ragged value it stands for, never by its values tensor: by its descriptor, the
            // same in every library (docs/tensor-ragged.md, "Inside other values").
            case RaggedTensor ragged:
                named = ragged.ToString();
                return null;
            case TensorHead { Ragged: not null } raggedHead:
                named = raggedHead.ToString();
                return null;
            case LeaseRef { Head.Ragged: not null } raggedLease:
                named = raggedLease.Head.ToString();
                return null;
            case TensorLease { Head.Ragged: not null } raggedHandle:
                named = raggedHandle.Head.ToString();
                return null;
            case Tensor tensor:
                return new FieldShape(tensor.ElementType, tensor.Shape.ToArray());
            case TensorHead head:
                return new FieldShape(head.ElementType, head.Shape.ToArray());
            case LeaseRef lease:
                return new FieldShape(lease.Head.ElementType, lease.Head.Shape.ToArray());
            case TensorLease handle:
                return new FieldShape(handle.Head.ElementType, handle.Head.Shape.ToArray());
            default:
                other = true;
                return null;
        }
    }


    static bool IsQuantizedElement(TruIdentifier element) => element switch
    {
        TruIdentifier.Int8 or TruIdentifier.UInt8 or TruIdentifier.Int16 or TruIdentifier.UInt16
            or TruIdentifier.Int32 or TruIdentifier.Float8E4M3 or TruIdentifier.Float8E5M2 => true,
        _ => false,
    };

    static string Fail(string message) => "QuantizedTensor " + message;

    static string Join(IEnumerable<double> sizes) => "[" + string.Join(",", sizes.Select(Format)) + "]";

    static bool IsScaleElement(TruIdentifier element) => element switch
    {
        TruIdentifier.Float16 or TruIdentifier.BFloat16 or TruIdentifier.Float32 or TruIdentifier.Float64 => true,
        _ => false,
    };

    // The shape `Scale` has for these blocks of the logical shape: every dimension whose block is
    // 0 dropped, and ceil(D[d] / Blocks[d]) in each that is left. Null blocks give rank 0.
    static double[] ScaleShapeOf(double[] logical, uint[]? blocks)
    {
        var shape = new List<double>();
        if (blocks != null)
            for (var d = 0; d < logical.Length; d++)
                if (blocks[d] != 0)
                    shape.Add(Math.Ceiling(logical[d] / blocks[d]));
        return shape.ToArray();
    }

    // The rules, over the six fields in the order of the definition: Blocks, Packing, Scale,
    // Values, Width, ZeroPoint. Rule 0 reads the integer fields by the type they came as, and the
    // logical shape is kept in doubles, so a width past the range of an int is checked with its
    // real value.
    static string? Check(object?[] fields)
    {
        // Rule 0: the integer fields, by the type they were sent as and then by value.
        var integers = CheckIntegers(fields, out var fieldsRead);
        if (integers != null)
            return integers;

        var blocks = fieldsRead.Blocks;
        var packing = fieldsRead.Packing;
        var width = fieldsRead.Width;

        // Rule 1: the element of Values.
        var values = ShapeOf(fields[3], out var valuesNamed, out var valuesOther);
        if (values == null)
            return valuesOther
                ? Fail("`Values` must be a tensor of a quantized element type.")
                : Fail($"`Values` must be a tensor of a quantized element type, not {valuesNamed ?? "Null"}.");
        if (!IsQuantizedElement(values.Value.Element))
            return Fail($"`Values` must be a tensor of a quantized element type, not {values.Value.Element}.");

        // Rule 2: the packing and the width.
        var known = QuantizedPacking.IsKnown(packing);
        var named = "packing " + QuantizedPacking.NameOf(packing);
        var logical = values.Value.Shape.Select(x => (double)x).ToArray();

        if (packing != QuantizedPacking.None)
        {
            if (values.Value.Element != TruIdentifier.UInt8 || values.Value.Shape.Length == 0)
                return Fail($"`Values` with {named} must be a tensor of UInt8 of rank 1 or more, not {values.Value.Text}.");

            var last = values.Value.Shape[values.Value.Shape.Length - 1];

            if (known)
            {
                var bytes = Math.Ceiling(width / 2.0);
                if (last != bytes)
                    return Fail($"`Values` with {named} and width {width} must have {Format(bytes)} in its last dimension, not {last}.");
            }
            else if (width == 0 && last != 0)
            {
                return Fail($"`Width` 0 with {named} needs 0 in the last dimension of `Values`, not {last}.");
            }

            logical[logical.Length - 1] = width;
        }
        else if (width != 0)
        {
            return Fail($"`Width` must be 0 without a packing, not {width}.");
        }

        // Rule 3: a scale of a floating element, and a block for each dimension. The field is
        // declared Dynamic, so a decoded record can hold anything here; a scale of another element
        // is refused, never converted.
        const string elements = "Float16, BFloat16, Float32 or Float64";
        var scale = ShapeOf(fields[2], out var scaleNamed, out var scaleOther);
        if (scale == null)
            return scaleOther
                ? Fail($"`Scale` must be a tensor of {elements}.")
                : scaleNamed == null
                    ? Fail("`Scale` must not be null.")
                    : Fail($"`Scale` must be a tensor of {elements}, not {scaleNamed}.");
        if (!IsScaleElement(scale.Value.Element))
            return Fail($"`Scale` must be a tensor of {elements}, not {scale.Value.Text}.");

        if (blocks != null && blocks.Length != logical.Length)
            return Fail($"`Blocks` has {blocks.Length} items and the values have rank {logical.Length}.");

        if (!known)
            return null;

        // Rule 4: one scale per block.
        var scaleShape = scale.Value.Shape;
        var needed = ScaleShapeOf(logical, blocks);

        if (scaleShape.Length != needed.Length || scaleShape.Where((x, i) => x != needed[i]).Any())
            return Fail($"`Scale` is {scale.Value.Text}; blocks " +
                        (blocks == null ? "null" : "[" + string.Join(",", blocks) + "]") +
                        $" of {Join(logical)} need {Join(needed)}.");

        // Rule 5: the zero point.
        var zeroPoint = ShapeOf(fields[5], out var zeroPointNamed, out var zeroPointOther);
        var zeroPointInvalid = zeroPointNamed != null || zeroPointOther;

        if (packing == QuantizedPacking.Float4E2M1)
            return zeroPoint == null && !zeroPointInvalid
                ? null
                : Fail("`ZeroPoint` must be null with packing Float4E2M1.");

        var element = packing switch
        {
            QuantizedPacking.Int4 => TruIdentifier.Int8,
            QuantizedPacking.UInt4 => TruIdentifier.UInt8,
            _ => values.Value.Element,
        };

        if (zeroPointInvalid
            || (zeroPoint != null
                && (zeroPoint.Value.Element != element || !zeroPoint.Value.Shape.SequenceEqual(scaleShape))))
            return Fail($"`ZeroPoint` must be null or a tensor of {element} with shape {Join(scaleShape.Select(x => (double)x))}.");

        return null;
    }

    /// <summary>
    /// The real values, <c>(Values[i] - ZeroPoint[j]) × Scale[j]</c>, as a <c>Float32</c> tensor
    /// of the logical shape (docs/tensor-quantized.md, "Dequantization"), whatever the element of
    /// <see cref="Scale"/>. Evaluated in one order, so the bits are those of every library: value
    /// and zero point widened to <c>double</c> and subtracted (exact), multiplied by the scale
    /// widened to <c>double</c> (exact for all four scale elements; one rounding), and the product
    /// rounded once to <c>float</c>, nearest even. Packed 4-bit values are unpacked first.
    /// </summary>
    /// <exception cref="QuantizedTensorException">The record breaks a rule of "Validation".</exception>
    /// <exception cref="NotSupportedException"><c>Packing 9 is not known here.</c></exception>
    public Tensor<float> Dequantize()
    {
        var fields = Fields();
        var message = Check(fields);
        if (message != null)
            throw new QuantizedTensorException(message);

        // The integer fields as rule 0 read them, from what a peer sent when one did not fit its property.
        CheckIntegers(fields, out var integers);
        var packing = integers.Packing;
        if (!QuantizedPacking.IsKnown(packing))
            throw new NotSupportedException($"Packing {packing} is not known here.");

        var values = Loaded(fields[3], "Values")!;
        var scale = Loaded(fields[2], "Scale")!;
        var zeroPoint = Loaded(fields[5], "ZeroPoint");
        var logical = values.Shape.ToArray();
        var width = 0;
        if (packing != QuantizedPacking.None)
        {
            // A width the rules pass may still be past the range of an int; it cannot be a size.
            if (integers.Width > int.MaxValue)
                throw new NotSupportedException($"QuantizedTensor `Width` {integers.Width} is not a size here.");
            width = (int)integers.Width;
            logical[logical.Length - 1] = width;
        }

        var result = new Tensor<float>(logical);
        var count = result.Length;

        // The value at a flat index of the logical shape.
        Func<int, double> valueAt;

        if (packing == QuantizedPacking.None)
        {
            valueAt = NumbersOf(values);
        }
        else
        {
            var bytes = ((Tensor<byte>)values).Data;
            var rowBytes = (width + 1) / 2;
            Func<int, double> decode = packing switch
            {
                QuantizedPacking.Int4 => code => code >= 8 ? code - 16 : code,
                QuantizedPacking.UInt4 => code => code,
                _ => Float4E2M1ToDouble,
            };

            valueAt = index =>
            {
                var row = index / width;
                var column = index - row * width;
                var b = bytes.Span[row * rowBytes + (column >> 1)];
                return decode((column & 1) != 0 ? b >> 4 : b & 0x0F);
            };
        }

        var scaleAt = NumbersOf(scale);
        var zeroAt = zeroPoint == null ? (_ => 0.0) : NumbersOf(zeroPoint);

        // j from i: the dimensions whose block is 0 dropped, floor(i[d] / Blocks[d]) in the others.
        // Each kept dimension is its stride in the logical shape, its size, its block and its
        // stride in the scale. A block is a UInt32 and may pass the range of an int; the index it
        // divides does not, so the division is done in long.
        var rank = logical.Length;
        var blocks = integers.Blocks;
        var kept = new List<(int Stride, int Size, long Block, int ScaleStride)>();

        if (blocks != null)
        {
            var strides = new int[rank];
            for (int d = rank - 1, stride = 1; d >= 0; d--)
            {
                strides[d] = stride;
                stride *= logical[d];
            }

            for (int d = rank - 1, stride = 1; d >= 0; d--)
            {
                if (blocks[d] == 0)
                    continue;
                kept.Add((strides[d], logical[d], blocks[d], stride));
                stride *= (int)((logical[d] + (long)blocks[d] - 1) / blocks[d]);
            }
        }

        int ScaleIndex(int index)
        {
            var j = 0;
            foreach (var (stride, size, block, scaleStride) in kept)
                j += (int)(index / stride % size / block) * scaleStride;
            return j;
        }

        var output = result.Span;

        for (var i = 0; i < count; i++)
        {
            var j = ScaleIndex(i);
            // double throughout, then one rounding to float, nearest even.
            output[i] = (float)((valueAt(i) - zeroAt(j)) * scaleAt(j));
        }

        return result;
    }

    // A field whose elements are here; a handle has to go through FromLeased.
    static Tensor? Loaded(object? field, string name) => field switch
    {
        null => null,
        Tensor tensor => tensor,
        _ => throw new InvalidOperationException($"QuantizedTensor `{name}` is a lease; load the record with FromLeased first."),
    };

    /// <summary>
    /// A record received under the handle API (<see cref="EpConnection.InvokeLeased"/>, caller
    /// step 5 of docs/tensor-arguments.md), a <see cref="LeasedRecord"/> with a
    /// <see cref="TensorLease"/> in each field that was a head, made whole: it is validated against
    /// the heads first, so a record that fails loads nothing, then each leased field is loaded, the
    /// loads running together. The result has no handle left in it; the handles stay the caller's
    /// to release.
    /// </summary>
    /// <exception cref="ArgumentException">The record is not a <c>QuantizedTensor</c>.</exception>
    /// <exception cref="QuantizedTensorException">
    /// The message of <see cref="Validate()"/>, or a field that is a <see cref="LeaseRef"/>, which has
    /// no handle to load it from.
    /// </exception>
    public static async AsyncReply<QuantizedTensor> FromLeased(LeasedRecord record)
    {
        Validate(record);

        // Every load is started before any is awaited.
        var scale = Load(record["Scale"], "Scale");
        var values = Load(record["Values"], "Values");
        var zeroPoint = Load(record["ZeroPoint"], "ZeroPoint");

        // The integer fields are kept as sent: one that does not fit its property (a packing code
        // above 255, a block past UInt32, a Null width) stays in the record's wire fields, as from
        // the parser, and rule 0 refuses it.
        return FromFields(new object?[]
        {
            record["Blocks"], record["Packing"], await scale, await values, record["Width"], await zeroPoint,
        });
    }

    static AsyncReply<object?> Load(object? field, string name)
    {
        switch (field)
        {
            case TensorLease handle:
                var reply = new AsyncReply<object?>();
                handle.Load().Then(tensor => reply.Trigger(tensor)).Error(ex => reply.TriggerError(ex));
                return reply;
            case LeaseRef or TensorHead:
                throw new QuantizedTensorException(
                    $"QuantizedTensor `{name}` is a lease reference with no handle to load it from.");
            default:
                // A tensor, Null, or a value the rules let through as it was sent.
                return new AsyncReply<object?>(field);
        }
    }


    // A reader of a tensor's elements as numbers, every element type widened exactly.
    static Func<int, double> NumbersOf(Tensor tensor) => tensor switch
    {
        Tensor<sbyte> t => i => t.Data.Span[i],
        Tensor<byte> t => i => t.Data.Span[i],
        Tensor<short> t => i => t.Data.Span[i],
        Tensor<ushort> t => i => t.Data.Span[i],
        Tensor<int> t => i => t.Data.Span[i],
        Tensor<uint> t => i => t.Data.Span[i],
        Tensor<long> t => i => t.Data.Span[i],
        Tensor<ulong> t => i => t.Data.Span[i],
        Tensor<float> t => i => t.Data.Span[i],
        Tensor<double> t => i => t.Data.Span[i],
        Tensor<Float16> t => i => t.Data.Span[i],
        Tensor<BFloat16> t => i => t.Data.Span[i],
        Tensor<Float8E4M3> t => i => t.Data.Span[i],
        Tensor<Float8E5M2> t => i => t.Data.Span[i],
        Tensor<bool> t => i => t.Data.Span[i] ? 1 : 0,
        _ => throw new NotSupportedException($"{tensor.ElementType} is not a tensor element type."),
    };

    // OCP MX FP4 (E2M1): 1 sign bit, 2 exponent bits with bias 1, 1 fraction bit.
    static double Float4E2M1ToDouble(int code)
    {
        var sign = (code & 0x8) != 0 ? -1.0 : 1.0;
        var exponent = (code >> 1) & 0x3;
        var fraction = code & 0x1;
        return exponent == 0
            ? sign * fraction * 0.5
            : sign * (1 + fraction / 2.0) * (1 << exponent) / 2;
    }
}
