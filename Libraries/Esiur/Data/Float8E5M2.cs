using System;
using System.Globalization;

namespace Esiur.Data;

/// <summary>
/// The E5M2 8-bit float of the OCP 8-bit floating point specification (<c>float8_e5m2</c>): 1
/// sign bit, 5 exponent bits with bias 15, 2 fraction bits, the upper byte of an IEEE-754
/// binary16. It has infinities (<c>7C</c>, <c>FC</c>) and NaNs, and its largest finite value is
/// 57344. Valid only as a tensor element type (docs/tensor-quantized.md). It is one byte and holds
/// the bit pattern unchanged; arithmetic is done after converting to <see cref="float"/> or
/// <see cref="double"/>.
/// </summary>
public readonly struct Float8E5M2 : IEquatable<Float8E5M2>, IComparable<Float8E5M2>
{
    readonly byte bits;

    Float8E5M2(byte bits)
    {
        this.bits = bits;
    }

    /// <summary>The bit pattern: the upper byte of the bit pattern of a binary16.</summary>
    public byte Bits => bits;

    public static Float8E5M2 FromBits(byte bits) => new Float8E5M2(bits);

    public static readonly Float8E5M2 Zero = new Float8E5M2(0x00);
    public static readonly Float8E5M2 NegativeZero = new Float8E5M2(0x80);
    public static readonly Float8E5M2 NaN = new Float8E5M2(0x7E);
    public static readonly Float8E5M2 PositiveInfinity = new Float8E5M2(0x7C);
    public static readonly Float8E5M2 NegativeInfinity = new Float8E5M2(0xFC);
    /// <summary>57344, the largest finite value.</summary>
    public static readonly Float8E5M2 MaxValue = new Float8E5M2(0x7B);
    /// <summary>-57344.</summary>
    public static readonly Float8E5M2 MinValue = new Float8E5M2(0xFB);
    /// <summary>2^-14, the smallest normal value.</summary>
    public static readonly Float8E5M2 SmallestNormal = new Float8E5M2(0x04);
    /// <summary>2^-16, the smallest subnormal value.</summary>
    public static readonly Float8E5M2 Epsilon = new Float8E5M2(0x01);

    public bool IsNaN => (bits & 0x7C) == 0x7C && (bits & 0x03) != 0;
    public bool IsInfinity => (bits & 0x7F) == 0x7C;

    /// <summary>
    /// Narrows by the default rule of docs/tensor-quantized.md ("Narrowing"): round to nearest,
    /// ties to even, once; a magnitude of 61440 or more becomes the infinity of the sign.
    /// </summary>
    public static explicit operator Float8E5M2(float value) => FromDouble(value, false);

    /// <summary>Narrows the <see cref="double"/> directly, never through <see cref="float"/> or binary16, by the default rule.</summary>
    public static explicit operator Float8E5M2(double value) => FromDouble(value, false);

    /// <summary>Exact: the value of the binary16 whose upper byte this is, NaN payload included.</summary>
    public static implicit operator float(Float8E5M2 value) => Float16.FromBits((ushort)(value.bits << 8));

    /// <summary>Exact: the value of the binary16 whose upper byte this is, NaN payload included.</summary>
    public static implicit operator double(Float8E5M2 value) => (float)value;

    /// <summary>
    /// Narrows a <see cref="float"/>, which widens to <see cref="double"/> exactly first. With
    /// <paramref name="saturate"/> an overflow and an infinity become ±57344.
    /// </summary>
    public static Float8E5M2 FromSingle(float value, bool saturate) => FromDouble(value, saturate);

    /// <summary>
    /// Narrows a <see cref="double"/> directly, rounded to nearest, ties to even, once
    /// (docs/tensor-quantized.md, "Narrowing"). A magnitude of 61440 or more and an infinity
    /// become the infinity of the sign, or ±57344 with <paramref name="saturate"/>; 2^-17 and below
    /// become a zero of the sign; a NaN becomes the quiet NaN of its sign, <c>7E</c> or <c>FE</c>,
    /// whatever its payload and the flag.
    /// </summary>
    public static Float8E5M2 FromDouble(double value, bool saturate) => new Float8E5M2(Narrow(value, saturate));

    /// <summary>Compares bit patterns, so a NaN equals itself and <c>0</c> differs from <c>-0</c>.</summary>
    public bool Equals(Float8E5M2 other) => bits == other.bits;

    public override bool Equals(object obj) => obj is Float8E5M2 other && Equals(other);

    public override int GetHashCode() => bits;

    public int CompareTo(Float8E5M2 other) => ((float)this).CompareTo((float)other);

    public static bool operator ==(Float8E5M2 left, Float8E5M2 right) => left.Equals(right);

    public static bool operator !=(Float8E5M2 left, Float8E5M2 right) => !left.Equals(right);

    public override string ToString() => ((float)this).ToString(CultureInfo.InvariantCulture);

    static byte Narrow(double value, bool saturate)
    {
        var raw = (ulong)BitConverter.DoubleToInt64Bits(value);
        var sign = (byte)((raw >> 56) & 0x80);

        if (double.IsNaN(value))
            return (byte)(sign | 0x7E);

        var magnitude = Math.Abs(value);

        if (magnitude == 0)
            return sign;

        // 61440 is halfway between the largest finite value, 57344, and 2^16.
        if (magnitude >= 61440)
            return (byte)(sign | (saturate ? 0x7B : 0x7C));

        // Below 2^-14 the result is subnormal: a count of 2^-16 units. A count that rounds up to 4
        // is the smallest normal number, which is the same bits. Scaling by 65536 is exact.
        if (magnitude < 0.00006103515625)
            return (byte)(sign | (int)Math.Round(magnitude * 65536, MidpointRounding.ToEven));

        // A normal double, so its exponent field is the exponent. Scaling by a power of two is
        // exact; the significand lands in [4, 8].
        int exponent = (int)((raw >> 52) & 0x7FF) - 1023;
        int significand = (int)Math.Round(magnitude * Pow2(2 - exponent), MidpointRounding.ToEven);

        if (significand == 8)
        {
            significand = 4;
            exponent++;
        }

        return (byte)(sign | ((exponent + 15) << 2) | (significand - 4));
    }

    // 2^n for a normal exponent, exact (Math.Pow is not specified to be).
    static double Pow2(int n) => BitConverter.Int64BitsToDouble((long)(1023 + n) << 52);
}
