using System;
using System.Globalization;

namespace Esiur.Data;

/// <summary>
/// IEEE-754 half-precision number. The library targets netstandard2.0, which has no
/// <c>System.Half</c>, so tensors of this element type use this struct. It is two bytes and
/// holds the bit pattern unchanged; arithmetic is done after converting to <see cref="float"/>.
/// </summary>
public readonly struct Float16 : IEquatable<Float16>, IComparable<Float16>
{
    readonly ushort bits;

    Float16(ushort bits)
    {
        this.bits = bits;
    }

    /// <summary>The IEEE-754 binary16 bit pattern.</summary>
    public ushort Bits => bits;

    public static Float16 FromBits(ushort bits) => new Float16(bits);

    public static readonly Float16 Zero = new Float16(0x0000);
    public static readonly Float16 NaN = new Float16(0x7E00);
    public static readonly Float16 PositiveInfinity = new Float16(0x7C00);
    public static readonly Float16 NegativeInfinity = new Float16(0xFC00);

    public bool IsNaN => (bits & 0x7C00) == 0x7C00 && (bits & 0x03FF) != 0;
    public bool IsInfinity => (bits & 0x7FFF) == 0x7C00;

    /// <summary>Converts with round-to-nearest-even; values out of range become infinity.</summary>
    public static explicit operator Float16(float value) => new Float16(SingleToHalfBits(value));

    /// <summary>Converts with round-to-nearest-even; values out of range become infinity.</summary>
    public static explicit operator Float16(double value) => new Float16(DoubleToHalfBits(value));

    /// <summary>Exact: every half-precision value is a single-precision value.</summary>
    public static implicit operator float(Float16 value) => HalfBitsToSingle(value.bits);

    public static implicit operator double(Float16 value) => HalfBitsToSingle(value.bits);

    /// <summary>Compares bit patterns, so a NaN equals itself and <c>0</c> differs from <c>-0</c>.</summary>
    public bool Equals(Float16 other) => bits == other.bits;

    public override bool Equals(object obj) => obj is Float16 other && Equals(other);

    public override int GetHashCode() => bits;

    public int CompareTo(Float16 other) => ((float)this).CompareTo((float)other);

    public static bool operator ==(Float16 left, Float16 right) => left.Equals(right);

    public static bool operator !=(Float16 left, Float16 right) => !left.Equals(right);

    public override string ToString() => ((float)this).ToString(CultureInfo.InvariantCulture);

    static unsafe float HalfBitsToSingle(ushort half)
    {
        uint sign = (uint)(half >> 15) & 1;
        uint exponent = (uint)(half >> 10) & 0x1F;
        uint mantissa = (uint)half & 0x3FF;
        uint single;

        if (exponent == 0)
        {
            if (mantissa == 0)
            {
                single = sign << 31;
            }
            else
            {
                // Subnormal half: shift the mantissa up until its leading one is the
                // implicit bit of a normal single.
                var shifts = -1;
                do
                {
                    shifts++;
                    mantissa <<= 1;
                }
                while ((mantissa & 0x400) == 0);

                mantissa &= 0x3FF;
                single = (sign << 31) | (uint)((127 - 15 - shifts) << 23) | (mantissa << 13);
            }
        }
        else if (exponent == 31)
        {
            single = (sign << 31) | 0x7F800000 | (mantissa << 13);
        }
        else
        {
            single = (sign << 31) | ((exponent - 15 + 127) << 23) | (mantissa << 13);
        }

        return *(float*)&single;
    }

    static unsafe ushort DoubleToHalfBits(double value)
    {
        var single = (float)value;

        // Rounding twice, to single and then to half, can land on the wrong side of a tie. Where
        // the single is inexact it is replaced by the truncated value with its last bit set
        // (round to odd), which leaves the half that follows correctly rounded.
        if (!double.IsNaN(value) && (double)single != value)
        {
            uint bits = *(uint*)&single;

            if (Math.Abs((double)single) > Math.Abs(value))
                bits--;

            bits |= 1;
            single = *(float*)&bits;
        }

        return SingleToHalfBits(single);
    }

    static unsafe ushort SingleToHalfBits(float value)
    {
        uint single = *(uint*)&value;
        uint sign = (single >> 16) & 0x8000;
        int exponent = (int)((single >> 23) & 0xFF);
        uint mantissa = single & 0x7FFFFF;

        if (exponent == 255)
        {
            if (mantissa == 0)
                return (ushort)(sign | 0x7C00);

            // Keep it a NaN even when the payload's top ten bits are zero.
            var payload = mantissa >> 13;
            return (ushort)(sign | 0x7C00 | (payload == 0 ? 1 : payload));
        }

        int halfExponent = exponent - 127 + 15;

        if (halfExponent >= 31)
            return (ushort)(sign | 0x7C00);

        if (halfExponent <= 0)
        {
            if (halfExponent < -10)
                return (ushort)sign;

            // Result is subnormal: make the leading one explicit, then round what is shifted out.
            mantissa |= 0x800000;
            int shift = 14 - halfExponent;
            uint result = mantissa >> shift;
            uint remainder = mantissa & ((1u << shift) - 1);
            uint halfway = 1u << (shift - 1);

            if (remainder > halfway || (remainder == halfway && (result & 1) != 0))
                result++;

            return (ushort)(sign | result);
        }

        uint normal = (uint)(halfExponent << 10) | (mantissa >> 13);
        uint rest = mantissa & 0x1FFF;

        // A carry out of the mantissa increments the exponent, which is the correct result,
        // including the step from the largest finite value to infinity.
        if (rest > 0x1000 || (rest == 0x1000 && (normal & 1) != 0))
            normal++;

        return (ushort)(sign | normal);
    }
}
