#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
    // not fit its property (an Axis of 300, a ZeroPoint that is a string, ...): the property then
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

        if (fields[0] != null)
        {
            if (WholeNumber(fields[0], byte.MaxValue, out var a))
                record.axis = (byte)a;
            else
                fits = false;
        }

        if (WholeNumber(fields[1] ?? 0u, uint.MaxValue, out var b))
            record.blockSize = (uint)b;
        else
            fits = false;

        if (WholeNumber(fields[2] ?? (byte)0, byte.MaxValue, out var p))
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

        if (WholeNumber(fields[5] ?? 0u, uint.MaxValue, out var w))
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

    // An integer of any CLR width, or a whole float, from 0 to max.
    static bool WholeNumber(object? value, ulong max, out ulong result)
    {
        result = 0;
        var number = Num.Of(value);
        if (!number.IsNumber || number.Value < 0 || number.Value != Math.Floor(number.Value) || number.Value > max)
            return false;
        result = value is ulong u ? u : (ulong)number.Value;
        return true;
    }

    /// <summary>
    /// Checks the record by the rules of "Validation" (docs/tensor-quantized.md), in their order,
    /// from the element types and shapes alone: no element is read. For a packing code this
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

    /// <summary>
    /// A number field as the rules read it, whatever TDU a peer wrote it as: an integer of any
    /// width or a float is a number; Null is <see cref="IsNull"/>; anything else (a string, a
    /// boolean, a list) is not a number and compares as NaN, as it does in esiur-ts.
    /// </summary>
    readonly struct Num
    {
        public readonly bool IsNull;
        public readonly bool IsNumber;
        public readonly double Value;
        public readonly string Text;

        Num(bool isNull, bool isNumber, double value, string text)
        {
            IsNull = isNull;
            IsNumber = isNumber;
            Value = value;
            Text = text;
        }

        public static Num Of(object? value) => value switch
        {
            null => new Num(true, false, double.NaN, "null"),
            sbyte x => Integer(x, x.ToString(CultureInfo.InvariantCulture)),
            byte x => Integer(x, x.ToString(CultureInfo.InvariantCulture)),
            short x => Integer(x, x.ToString(CultureInfo.InvariantCulture)),
            ushort x => Integer(x, x.ToString(CultureInfo.InvariantCulture)),
            int x => Integer(x, x.ToString(CultureInfo.InvariantCulture)),
            uint x => Integer(x, x.ToString(CultureInfo.InvariantCulture)),
            long x => Integer(x, x.ToString(CultureInfo.InvariantCulture)),
            ulong x => Integer(x, x.ToString(CultureInfo.InvariantCulture)),
            char x => Integer(x, ((int)x).ToString(CultureInfo.InvariantCulture)),
            float x => Integer(x, Format(x)),
            double x => Integer(x, Format(x)),
            string x => new Num(false, false, double.NaN, x),
            bool x => new Num(false, false, double.NaN, x ? "true" : "false"),
            _ => new Num(false, false, double.NaN, NameOf(value)),
        };

        static Num Integer(double value, string text) => new Num(false, !double.IsNaN(value), value, text);

        /// <summary>Whether the field is the number 0 (Null counts as 0 for the fields that default to it).</summary>
        public bool IsZero => IsNull || (IsNumber && Value == 0);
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

    // Whether a number names a dimension of a shape of this rank.
    static bool IsDimension(Num number, int rank)
        => number.IsNumber && number.Value >= 0 && number.Value < rank && number.Value == Math.Floor(number.Value);

    // The rules, over the seven fields in the order of the definition: Axis, BlockSize, Packing,
    // Scale, Values, Width, ZeroPoint. A number field is read whatever TDU it came as, and the
    // logical shape is kept in doubles, so a width or a block size past the range of an int is
    // checked with its real value.
    static string? Check(object?[] fields)
    {
        var axis = Num.Of(fields[0]);
        var blockSize = Num.Of(fields[1]);
        var packing = Num.Of(fields[2]);
        var width = Num.Of(fields[5]);

        // Rule 1: the element of Values.
        var values = ShapeOf(fields[4], out var valuesOther);
        if (values == null)
            return Fail($"`Values` must be a tensor of a quantized element type, not {valuesOther ?? "Null"}.");
        if (!IsQuantizedElement(values.Value.Element))
            return Fail($"`Values` must be a tensor of a quantized element type, not {values.Value.Element}.");

        // Rule 2: the packing and the width.
        var code = packing.IsZero ? 0 : packing.IsNumber && packing.Value >= 1 && packing.Value <= QuantizedPacking.Float4E2M1
            && packing.Value == Math.Floor(packing.Value) ? (int)packing.Value : -1;
        var known = code >= 0;
        var named = "packing " + (known ? QuantizedPacking.NameOf((byte)code) : packing.Text);
        var logical = values.Value.Shape.Select(x => (double)x).ToArray();

        if (code != QuantizedPacking.None)
        {
            if (values.Value.Element != TruIdentifier.UInt8 || values.Value.Shape.Length == 0)
                return Fail($"`Values` with {named} must be a tensor of UInt8 of rank 1 or more, not {values.Value.Text}.");

            var last = values.Value.Shape[values.Value.Shape.Length - 1];
            var widthValue = width.IsNull ? 0 : width.Value;
            var widthText = width.IsNull ? "0" : width.Text;

            if (known)
            {
                var bytes = Math.Ceiling(widthValue / 2);
                if (last != bytes)
                    return Fail($"`Values` with {named} and width {widthText} must have {Format(bytes)} in its last dimension, not {last}.");
            }
            else if (width.IsZero && last != 0)
            {
                return Fail($"`Width` 0 with {named} needs 0 in the last dimension of `Values`, not {last}.");
            }

            logical[logical.Length - 1] = widthValue;
        }
        else if (!width.IsZero)
        {
            return Fail($"`Width` must be 0 without a packing, not {width.Text}.");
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

        if (!axis.IsNull && axis.IsNumber && axis.Value >= logical.Length)
            return Fail($"`Axis` {axis.Text} is outside values of rank {logical.Length}.");

        if (!known)
            return null;

        // Rule 4: the scale has one of the three forms, chosen by its rank and the block size.
        var scaleShape = scale.Value.Shape;

        if (scaleShape.Length == 0)
        {
            if (!axis.IsNull || !blockSize.IsZero)
                return Fail("`Scale` of rank 0 must have a null `Axis` and block size 0.");
        }
        else if (axis.IsNull)
        {
            return Fail($"`Scale` of rank {scaleShape.Length} needs an `Axis`.");
        }
        else if (!IsDimension(axis, logical.Length))
        {
            // A negative, fractional or non-numeric axis names no dimension.
            return Fail($"`Axis` {axis.Text} is outside values of rank {logical.Length}.");
        }
        else if (blockSize.IsZero)
        {
            var along = logical[(int)axis.Value];
            if (scaleShape.Length != 1 || scaleShape[0] != along)
                return Fail($"`Scale` is {scale.Value.Text} and the values have {Format(along)} along axis {axis.Text}.");
        }
        else
        {
            var at = (int)axis.Value;
            var size = blockSize.IsNumber ? blockSize.Value : double.NaN;
            var needed = logical.Select((x, i) => i == at ? Math.Ceiling(x / size) : x).ToArray();

            if (scaleShape.Length != needed.Length || scaleShape.Where((x, i) => x != needed[i]).Any())
                return Fail($"`Scale` is {scale.Value.Text}; block size {blockSize.Text} on axis {axis.Text} of " +
                            $"{Join(logical)} needs {Join(needed)}.");
        }

        // Rule 5: the zero point.
        var zeroPoint = ShapeOf(fields[6], out var zeroPointOther);

        if (code == QuantizedPacking.Float4E2M1)
            return zeroPoint == null && zeroPointOther == null
                ? null
                : Fail("`ZeroPoint` must be null with packing Float4E2M1.");

        var element = code switch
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

        // The fields as the rules read them: what a peer sent when one did not fit its property.
        var packingField = Num.Of(fields[2]);
        if (!packingField.IsZero && !(packingField.IsNumber && packingField.Value == Math.Floor(packingField.Value)
                                      && packingField.Value >= 1 && packingField.Value <= QuantizedPacking.Float4E2M1))
            throw new NotSupportedException($"Packing {packingField.Text} is not known here.");

        var packing = packingField.IsZero ? QuantizedPacking.None : (byte)packingField.Value;
        var values = (Tensor)fields[4]!;
        var scale = (Tensor)fields[3]!;
        var zeroPoint = fields[6] as Tensor;

        var logical = values.Shape.ToArray();
        var width = 0;
        if (packing != QuantizedPacking.None)
        {
            var widthField = Num.Of(fields[5]);
            var widthValue = widthField.IsNull ? 0 : widthField.Value;
            // A width the rules pass is whole unless a peer sent it as a fraction; it cannot be a size.
            if (widthValue != Math.Floor(widthValue) || widthValue > int.MaxValue)
                throw new NotSupportedException($"QuantizedTensor `Width` {widthField.Text} is not a size here.");
            width = (int)widthValue;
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

        var axisField = Num.Of(fields[0]);
        var axis = axisField.IsNull ? 0 : (int)axisField.Value;
        // A double, so a block size past the range of an int (sent as UInt64) keeps its value.
        var blockSizeField = Num.Of(fields[1]);
        var blockSize = blockSizeField.IsZero ? 0.0 : blockSizeField.Value;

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
        // 255, a block size past UInt32) stays in the record's wire fields, as from the parser.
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
