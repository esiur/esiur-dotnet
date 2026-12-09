#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Esiur.Core;
using Esiur.Data.Types;
using Esiur.Protocol;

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
/// <c>Esiur.QuantizedTensor</c> (docs/tensor-quantized.md): quantized values and the parameters
/// that give them meaning, <c>real[i] = (Values[i] - ZeroPoint[j]) × Scale[j]</c>. A well-known
/// record: every library has its definition built in (TypeDef <c>0xFFFFFFFFFFFFFF01</c>,
/// <see cref="WellKnownTypeDefs.QuantizedTensor"/>), so it travels without a definition fetch.
/// <para>
/// The properties are named as on the wire and are the seven fields of the definition, in its
/// order; the class has no other public property, so <c>System.Text.Json</c> writes exactly the
/// seven keys. The definition is frozen at 4.0: a later form is a new definition with a new id,
/// never a change to this one.
/// </para>
/// <para>
/// A record is checked by <see cref="Validate()"/> where a value meets a member, never by the
/// parser, and it is not copied when it is set: it must not be changed in place afterwards.
/// </para>
/// </summary>
public sealed class QuantizedTensor : IRecord
{
    byte? axis;
    uint blockSize;
    byte packing;
    Tensor<float>? scale;
    Tensor? values;
    uint width;
    Tensor? zeroPoint;

    // The seven fields as a peer sent them, in the order of the definition, when one of them does
    // not fit its property (an Axis of 300, a BlockSize of Null, a ZeroPoint that is a string, ...):
    // the property then
    // holds its default, and the rules, the composer and Dequantize read these values instead, so
    // the record is judged by what was sent. Setting any property drops them.
    object?[]? wire;

    /// <summary>The dimension of the logical shape the scale runs along; null when the scale is per tensor.</summary>
    public byte? Axis { get => axis; set { axis = value; wire = null; } }

    /// <summary>Elements per block along <see cref="Axis"/> for blocked quantization; 0 when not blocked.</summary>
    public uint BlockSize { get => blockSize; set { blockSize = value; wire = null; } }

    /// <summary>How <see cref="Values"/> is packed (<see cref="QuantizedPacking"/>); 0 when it is not.</summary>
    public byte Packing { get => packing; set { packing = value; wire = null; } }

    /// <summary>The scale: rank 0 (per tensor), 1 (per axis) or the logical rank (blocked).</summary>
    public Tensor<float>? Scale { get => scale; set { scale = value; wire = null; } }

    /// <summary>The quantized values: a tensor of <c>Int8</c>, <c>UInt8</c>, <c>Int16</c>, <c>UInt16</c>, <c>Int32</c> or an FP8 type.</summary>
    public Tensor? Values { get => values; set { values = value; wire = null; } }

    /// <summary>The logical size of the last dimension when <see cref="Packing"/> is not 0; 0 otherwise.</summary>
    public uint Width { get => width; set { width = value; wire = null; } }

    /// <summary>A tensor of the shape of <see cref="Scale"/>, or null for zero.</summary>
    public Tensor? ZeroPoint { get => zeroPoint; set { zeroPoint = value; wire = null; } }

    /// <summary>
    /// The fields as a peer sent them, in the order of the definition, when one of them does not
    /// fit its property; null when every field fits (the properties are then the record).
    /// </summary>
    internal object?[]? WireFields => wire;

    // The fields the rules read: as sent, or the properties.
    object?[] Fields() => wire ?? new object?[] { axis, blockSize, packing, scale, values, width, zeroPoint };

    /// <summary>
    /// The record of the seven decoded field values of <c>Esiur.QuantizedTensor</c>, in the order of
    /// the definition, as the parser or a lease left them. A value that fits its property is set
    /// there; when one does not, the property keeps its default and the values are kept as they
    /// came, so the record is checked, composed and dequantized by what was sent, not by a
    /// converted or defaulted copy.
    /// </summary>
    internal static QuantizedTensor FromFields(IReadOnlyList<object?> fields)
    {
        if (fields.Count != 7)
            throw new ArgumentException($"{WellKnownTypeDefs.QuantizedTensorName} has 7 fields, not {fields.Count}.", nameof(fields));

        var record = new QuantizedTensor();
        var fits = true;

        // An integer field fits when rule 0 passes it: an integer of any type, or an integral float,
        // in range. Null fits only Axis; in the other three it is kept, and rule 0 refuses it.
        if (fields[0] != null)
        {
            if (InRange(fields[0], byte.MaxValue, out var a))
                record.axis = (byte)a;
            else
                fits = false;
        }

        if (InRange(fields[1], uint.MaxValue, out var b))
            record.blockSize = (uint)b;
        else
            fits = false;

        if (InRange(fields[2], byte.MaxValue, out var p))
            record.packing = (byte)p;
        else
            fits = false;

        if (fields[3] is Tensor<float> s)
            record.scale = s;
        else if (fields[3] != null)
            fits = false;

        if (fields[4] is Tensor v)
            record.values = v;
        else if (fields[4] != null)
            fits = false;

        if (InRange(fields[5], uint.MaxValue, out var w))
            record.width = (uint)w;
        else
            fits = false;

        if (fields[6] is Tensor z)
            record.zeroPoint = z;
        else if (fields[6] != null)
            fits = false;

        if (!fits)
            record.wire = fields.ToArray();

        return record;
    }

    // An integer of any CLR width, Int128 and UInt128 included, or an integral float, from 0 to max.
    static bool InRange(object? value, ulong max, out ulong result)
    {
        result = 0;
        if (!IntegerOf(value, out var integer) || integer.Sign < 0 || integer > max)
            return false;
        result = (ulong)integer;
        return true;
    }

    // The value of a field as an integer, whatever type a peer wrote it as: an integer type of any
    // width, or a finite float whose value is an integer. False for anything else, Null included.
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
            case BigInteger x: integer = x; return true;
            case decimal x when x == decimal.Truncate(x): integer = new BigInteger(x); return true;
            case float x: return Integral(x, out integer);
            case double x: return Integral(x, out integer);
            case Float16 x: return Integral(x, out integer);
            case BFloat16 x: return Integral(x, out integer);
            default: return false;
        }
    }

    static bool Integral(double value, out BigInteger integer)
    {
        integer = BigInteger.Zero;
        if (double.IsNaN(value) || double.IsInfinity(value) || value != Math.Floor(value))
            return false;
        integer = new BigInteger(value);
        return true;
    }

    // The integer fields after rule 0, each in the range of its declared type.
    readonly struct IntegerFields
    {
        public readonly byte? Axis;
        public readonly uint BlockSize;
        public readonly byte Packing;
        public readonly uint Width;

        public IntegerFields(byte? axis, uint blockSize, byte packing, uint width)
        {
            Axis = axis;
            BlockSize = blockSize;
            Packing = packing;
            Width = width;
        }
    }

    // Rule 0 for one field: an integer from 0 to max whatever type it came as, or Null where the
    // field is nullable. The message names an integer out of range in decimal, Null as Null, and
    // any other value by its text (which the fixture does not pin).
    static string? IntegerField(string name, object? value, ulong max, bool nullable, out ulong? result)
    {
        result = null;
        var range = (nullable ? "null or " : "") + "an integer from 0 to " + max.ToString(CultureInfo.InvariantCulture);

        if (value == null)
            return nullable ? null : Fail($"`{name}` must be {range}, not Null.");

        if (IntegerOf(value, out var integer))
        {
            if (integer.Sign >= 0 && integer <= max)
            {
                result = (ulong)integer;
                return null;
            }

            return Fail($"`{name}` must be {range}, not {integer.ToString(CultureInfo.InvariantCulture)}.");
        }

        return Fail($"`{name}` must be {range}, not {TextOf(value)}.");
    }

    // Rule 0 of "Validation": Axis, BlockSize, Packing and Width, in that order, by value.
    static string? CheckIntegers(object?[] fields, out IntegerFields integers)
    {
        integers = default;

        var message = IntegerField("Axis", fields[0], byte.MaxValue, true, out var axis);
        if (message != null)
            return message;
        message = IntegerField("BlockSize", fields[1], uint.MaxValue, false, out var blockSize);
        if (message != null)
            return message;
        message = IntegerField("Packing", fields[2], byte.MaxValue, false, out var packing);
        if (message != null)
            return message;
        message = IntegerField("Width", fields[5], uint.MaxValue, false, out var width);
        if (message != null)
            return message;

        integers = new IntegerFields(axis == null ? null : (byte)axis.Value, (uint)blockSize!.Value, (byte)packing!.Value,
            (uint)width!.Value);
        return null;
    }

    // A value that is neither an integer nor Null, as a rule-0 message names it: a string as
    // itself, a boolean as true or false, a float in the form esiur-ts writes a number, anything
    // else by the kind of value (Array, Map, ...).
    static string TextOf(object value) => value switch
    {
        string x => x,
        bool x => x ? "true" : "false",
        float x => Format(x),
        double x => Format(x),
        Float16 x => Format(x),
        BFloat16 x => Format(x),
        decimal x => x.ToString(CultureInfo.InvariantCulture),
        _ => NameOf(value),
    };

    /// <summary>
    /// Checks the record by the rules of "Validation" (docs/tensor-quantized.md), in their order,
    /// from the element types and shapes alone: no element is read. Rule 0 comes first: <c>Axis</c>
    /// (null or 0 to 255), <c>BlockSize</c> (0 to 4294967295), <c>Packing</c> (0 to 255) and
    /// <c>Width</c> (0 to 4294967295) hold integers in range, of whatever type a peer sent them as
    /// (the record's wire fields keep that type). For a packing code this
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
    /// this check does not look into (a record nested in another value is not checked).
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

    /// <summary>The <see cref="AsyncException"/> that carries a <see cref="QuantizedTensorException"/>.</summary>
    internal static AsyncException Refusal(QuantizedTensorException exception)
        => new AsyncException(exception); // ErrorType.Exception, ExceptionCode.RuntimeException

    /// <summary>Whether an error is the refusal of a <c>QuantizedTensor</c> by its rules.</summary>
    internal static bool IsRefusal(Exception? error)
        => error is QuantizedTensorException || error?.InnerException is QuantizedTensorException;

    // The fields of a leased record, as the peer sent them, in the order of the definition.
    static object?[] FieldsOf(LeasedRecord record)
        => new[] { record["Axis"], record["BlockSize"], record["Packing"], record["Scale"], record["Values"],
                   record["Width"], record["ZeroPoint"] };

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

    // The name a message gives a value that is not a tensor: the kind of value esiur-ts decodes
    // the same TDU to (string, number, bigint, boolean, Array, Map, Date), or the CLR type's name.
    static string NameOf(object value) => value switch
    {
        string => "string",
        bool => "boolean",
        long or ulong => "bigint",
        sbyte or byte or short or ushort or int or uint or char or float or double => "number",
        DateTime => "Date",
        System.Collections.IDictionary => "Map",
        System.Collections.IEnumerable => "Array",
        _ => value.GetType().Name,
    };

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

    // Null for a Null field; for anything that is not a tensor, the name of its kind in `other`.
    static FieldShape? ShapeOf(object? field, out string? other)
    {
        other = null;

        switch (field)
        {
            case null:
                return null;
            // A ragged value arrives from the wire in a `Dynamic` field, and a ragged head is named
            // as the ragged value it stands for, never by its values tensor: by its descriptor, the
            // same in every library (docs/tensor-ragged.md, "Inside other values").
            case RaggedTensor ragged:
                other = ragged.ToString();
                return null;
            case TensorHead { Ragged: not null } raggedHead:
                other = raggedHead.ToString();
                return null;
            case LeaseRef { Head.Ragged: not null } raggedLease:
                other = raggedLease.Head.ToString();
                return null;
            case TensorLease { Head.Ragged: not null } raggedHandle:
                other = raggedHandle.Head.ToString();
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
                other = NameOf(field);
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

    // The rules, over the seven fields in the order of the definition: Axis, BlockSize, Packing,
    // Scale, Values, Width, ZeroPoint. Rule 0 reads the four integer fields whatever TDU they came
    // as, and the logical shape is kept in doubles, so a width past the range of an int is checked
    // with its real value.
    static string? Check(object?[] fields)
    {
        // Rule 0: the integer fields, whatever integer type they were decoded as.
        var integers = CheckIntegers(fields, out var fieldsRead);
        if (integers != null)
            return integers;

        var axis = fieldsRead.Axis;
        var blockSize = fieldsRead.BlockSize;
        var packing = fieldsRead.Packing;
        var width = fieldsRead.Width;

        // Rule 1: the element of Values.
        var values = ShapeOf(fields[4], out var valuesOther);
        if (values == null)
            return Fail($"`Values` must be a tensor of a quantized element type, not {valuesOther ?? "Null"}.");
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

        // Rule 3: a scale, and an axis inside the values.
        var scale = ShapeOf(fields[3], out var scaleOther);
        if (scale == null)
            return scaleOther == null
                ? Fail("`Scale` must not be null.")
                : Fail($"`Scale` must be a tensor of Float32, not {scaleOther}.");
        // The field is declared Tensor<Float32>; another element, which only a head of a leased
        // record can name here, is refused rather than widened.
        if (scale.Value.Element != TruIdentifier.Float32)
            return Fail($"`Scale` must be a tensor of Float32, not {scale.Value.Text}.");

        if (axis != null && axis.Value >= logical.Length)
            return Fail($"`Axis` {axis.Value} is outside values of rank {logical.Length}.");

        if (!known)
            return null;

        // Rule 4: the scale has one of the three forms, chosen by its rank and the block size.
        var scaleShape = scale.Value.Shape;

        if (scaleShape.Length == 0)
        {
            if (axis != null || blockSize != 0)
                return Fail("`Scale` of rank 0 must have a null `Axis` and block size 0.");
        }
        else if (axis == null)
        {
            return Fail($"`Scale` of rank {scaleShape.Length} needs an `Axis`.");
        }
        else if (blockSize == 0)
        {
            var along = logical[axis.Value];
            if (scaleShape.Length != 1 || scaleShape[0] != along)
                return Fail($"`Scale` is {scale.Value.Text} and the values have {Format(along)} along axis {axis.Value}.");
        }
        else
        {
            var at = (int)axis.Value;
            var needed = logical.Select((x, i) => i == at ? Math.Ceiling(x / blockSize) : x).ToArray();

            if (scaleShape.Length != needed.Length || scaleShape.Where((x, i) => x != needed[i]).Any())
                return Fail($"`Scale` is {scale.Value.Text}; block size {blockSize} on axis {axis.Value} of " +
                            $"{Join(logical)} needs {Join(needed)}.");
        }

        // Rule 5: the zero point.
        var zeroPoint = ShapeOf(fields[6], out var zeroPointOther);

        if (packing == QuantizedPacking.Float4E2M1)
            return zeroPoint == null && zeroPointOther == null
                ? null
                : Fail("`ZeroPoint` must be null with packing Float4E2M1.");

        var element = packing switch
        {
            QuantizedPacking.Int4 => TruIdentifier.Int8,
            QuantizedPacking.UInt4 => TruIdentifier.UInt8,
            _ => values.Value.Element,
        };

        if (zeroPointOther != null
            || (zeroPoint != null
                && (zeroPoint.Value.Element != element || !zeroPoint.Value.Shape.SequenceEqual(scaleShape))))
            return Fail($"`ZeroPoint` must be null or a tensor of {element} with shape {Join(scaleShape.Select(x => (double)x))}.");

        return null;
    }

    /// <summary>
    /// The real values, <c>(Values[i] - ZeroPoint[j]) × Scale[j]</c>, as a <c>Float32</c> tensor
    /// of the logical shape (docs/tensor-quantized.md, "Dequantization"). Evaluated in one order,
    /// so the bits are those of every library: value and zero point widened to <c>double</c> and
    /// subtracted (exact), multiplied by the scale widened to <c>double</c> (one rounding), and the
    /// product rounded once to <c>float</c>, nearest even. Packed 4-bit values are unpacked first.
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

        var values = (Tensor)fields[4]!;
        var scale = (Tensor)fields[3]!;
        var zeroPoint = fields[6] as Tensor;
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

        // Strides of the logical shape and of the scale, for j from i.
        var rank = logical.Length;
        var strides = new int[rank];
        for (int d = rank - 1, stride = 1; d >= 0; d--)
        {
            strides[d] = stride;
            stride *= logical[d];
        }

        var scaleShape = scale.Shape.ToArray();
        var scaleStrides = new int[scaleShape.Length];
        for (int d = scaleShape.Length - 1, stride = 1; d >= 0; d--)
        {
            scaleStrides[d] = stride;
            stride *= scaleShape[d];
        }

        var axis = integers.Axis ?? 0;
        // A double, so the block a value falls in is floor(i / BlockSize) for any UInt32 block size.
        var blockSize = (double)integers.BlockSize;

        int ScaleIndex(int index)
        {
            if (scaleShape.Length == 0)
                return 0; // per tensor

            var along = index / strides[axis] % logical[axis];
            if (blockSize == 0)
                return along; // per axis

            var j = 0; // blocked: i with i[Axis] replaced by floor(i[Axis] / BlockSize)
            for (var d = 0; d < rank; d++)
            {
                var at = index / strides[d] % logical[d];
                j += (d == axis ? (int)Math.Floor(at / blockSize) : at) * scaleStrides[d];
            }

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

        // The numbers are kept as sent: one that does not fit its property (a packing code above
        // 255, a block size past UInt32, a Null width) stays in the record's wire fields, as from
        // the parser, and rule 0 refuses it.
        return FromFields(new object?[]
        {
            record["Axis"], record["BlockSize"], record["Packing"], await scale, await values, record["Width"],
            await zeroPoint,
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
