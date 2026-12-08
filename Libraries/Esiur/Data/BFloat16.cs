using System;
using System.Globalization;

namespace Esiur.Data;

/// <summary>
/// The bfloat16 number of machine learning: the upper 16 bits of an IEEE-754 single, so it has the
/// range of <see cref="float"/> and 8 bits of precision. Valid only as a tensor element type
/// (docs/tensor-bfloat16.md). It is two bytes and holds the bit pattern unchanged; arithmetic is
/// done after converting to <see cref="float"/>.
/// </summary>
public readonly struct BFloat16 : IEquatable<BFloat16>, IComparable<BFloat16>
{
    readonly ushort bits;

    BFloat16(ushort bits)
    {
        this.bits = bits;
    }

    /// <summary>The bit pattern: the upper half of the bit pattern of a <see cref="float"/>.</summary>
    public ushort Bits => bits;

    public static BFloat16 FromBits(ushort bits) => new BFloat16(bits);

    public static readonly BFloat16 Zero = new BFloat16(0x0000);
    public static readonly BFloat16 NaN = new BFloat16(0x7FC0);
    public static readonly BFloat16 PositiveInfinity = new BFloat16(0x7F80);
    public static readonly BFloat16 NegativeInfinity = new BFloat16(0xFF80);

    public bool IsNaN => (bits & 0x7F80) == 0x7F80 && (bits & 0x007F) != 0;
    public bool IsInfinity => (bits & 0x7FFF) == 0x7F80;

    /// <summary>
    /// Converts with round-to-nearest-even; values out of range become infinity. A NaN keeps its
    /// sign and the top seven bits of its payload.
    /// </summary>
    public static explicit operator BFloat16(float value) => new BFloat16(SingleToBFloat16Bits(value));

    /// <summary>Converts with one round-to-nearest-even, not two through <see cref="float"/>.</summary>
    public static explicit operator BFloat16(double value) => new BFloat16(DoubleToBFloat16Bits(value));

    /// <summary>Exact: every bfloat16 value is a single-precision value.</summary>
    public static unsafe implicit operator float(BFloat16 value)
    {
        uint single = (uint)value.bits << 16;
        return *(float*)&single;
    }

    public static implicit operator double(BFloat16 value) => (float)value;

    /// <summary>Compares bit patterns, so a NaN equals itself and <c>0</c> differs from <c>-0</c>.</summary>
    public bool Equals(BFloat16 other) => bits == other.bits;

    public override bool Equals(object obj) => obj is BFloat16 other && Equals(other);

    public override int GetHashCode() => bits;

    public int CompareTo(BFloat16 other) => ((float)this).CompareTo((float)other);

    public static bool operator ==(BFloat16 left, BFloat16 right) => left.Equals(right);

    public static bool operator !=(BFloat16 left, BFloat16 right) => !left.Equals(right);

    public override string ToString() => ((float)this).ToString(CultureInfo.InvariantCulture);

    static unsafe ushort DoubleToBFloat16Bits(double value)
    {
        if (double.IsNaN(value))
        {
            // From the bits, not through (float), which quiets a signalling NaN: the sign and the
            // top seven bits of the fraction, the lowest set when those are all zero.
            var bits = (ulong)BitConverter.DoubleToInt64Bits(value);
            var payload = (ushort)((bits >> 45) & 0x7F);
            return (ushort)(((bits >> 48) & 0x8000) | 0x7F80 | (payload == 0 ? 1u : payload));
        }

        var single = (float)value;

        // Rounding twice, to single and then to bfloat16, can land on the wrong side of a tie.
        // Where the single is inexact it is replaced by the truncated value with its last bit set
        // (round to odd), which leaves the bfloat16 that follows correctly rounded.
        if ((double)single != value)
        {
            uint bits = *(uint*)&single;

            if (Math.Abs((double)single) > Math.Abs(value))
                bits--;

            bits |= 1;
            single = *(float*)&bits;
        }

        return SingleToBFloat16Bits(single);
    }

    static unsafe ushort SingleToBFloat16Bits(float value)
    {
        uint single = *(uint*)&value;

        if ((single & 0x7F800000) == 0x7F800000 && (single & 0x007FFFFF) != 0)
        {
            // Keep it a NaN even when the payload's top seven bits are zero.
            var nan = (ushort)(single >> 16);
            return (nan & 0x007F) == 0 ? (ushort)(nan | 1) : nan;
        }

        // Round to nearest even on the 16 bits shifted out. A carry out of the fraction increments
        // the exponent, which is the correct result, including the step from the largest finite
        // value to infinity; subnormals round the same way, since the exponents are those of a
        // single.
        uint rest = single & 0xFFFF;
        uint result = single >> 16;

        if (rest > 0x8000 || (rest == 0x8000 && (result & 1) != 0))
            result++;

        return (ushort)result;
    }
}
