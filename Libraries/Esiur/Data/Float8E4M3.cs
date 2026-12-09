using System;
using System.Globalization;

namespace Esiur.Data;

/// <summary>
/// The E4M3 8-bit float of the OCP 8-bit floating point specification (<c>float8_e4m3fn</c> in
/// PyTorch, ml_dtypes and ONNX): 1 sign bit, 4 exponent bits with bias 7, 3 fraction bits, no
/// infinities, NaN only at <c>S.1111.111</c>, largest finite value 448. Valid only as a tensor
/// element type (docs/tensor-quantized.md). It is one byte and holds the bit pattern unchanged;
/// arithmetic is done after converting to <see cref="float"/> or <see cref="double"/>.
/// </summary>
public readonly struct Float8E4M3 : IEquatable<Float8E4M3>, IComparable<Float8E4M3>
{
    readonly byte bits;

    Float8E4M3(byte bits)
    {
        this.bits = bits;
    }

    /// <summary>The bit pattern.</summary>
    public byte Bits => bits;

    public static Float8E4M3 FromBits(byte bits) => new Float8E4M3(bits);

    public static readonly Float8E4M3 Zero = new Float8E4M3(0x00);
    public static readonly Float8E4M3 NegativeZero = new Float8E4M3(0x80);
    public static readonly Float8E4M3 NaN = new Float8E4M3(0x7F);
    /// <summary>448, the largest finite value.</summary>
    public static readonly Float8E4M3 MaxValue = new Float8E4M3(0x7E);
    /// <summary>-448.</summary>
    public static readonly Float8E4M3 MinValue = new Float8E4M3(0xFE);
    /// <summary>2^-6, the smallest normal value.</summary>
    public static readonly Float8E4M3 SmallestNormal = new Float8E4M3(0x08);
    /// <summary>2^-9, the smallest subnormal value.</summary>
    public static readonly Float8E4M3 Epsilon = new Float8E4M3(0x01);

    public bool IsNaN => (bits & 0x7F) == 0x7F;

    /// <summary>
    /// Narrows by the default rule of docs/tensor-quantized.md ("Narrowing"): round to nearest,
    /// ties to even, once; a magnitude above 464 and an infinity become the NaN of the sign.
    /// </summary>
    public static explicit operator Float8E4M3(float value) => FromDouble(value, false);

    /// <summary>Narrows the <see cref="double"/> directly, never through <see cref="float"/>, by the default rule.</summary>
    public static explicit operator Float8E4M3(double value) => FromDouble(value, false);

    /// <summary>Exact: every E4M3 value is a single-precision value. <c>S.1111.111</c> is the quiet NaN of sign S.</summary>
    public static unsafe implicit operator float(Float8E4M3 value)
    {
        if (value.IsNaN)
        {
            uint nan = ((uint)(value.bits & 0x80) << 24) | 0x7FC00000;
            return *(float*)&nan;
        }

        return (float)ToDoubleBits(value.bits);
    }

    /// <summary>Exact. <c>S.1111.111</c> is the quiet NaN of sign S.</summary>
    public static unsafe implicit operator double(Float8E4M3 value)
    {
        if (value.IsNaN)
        {
            ulong nan = ((ulong)(value.bits & 0x80) << 56) | 0x7FF8000000000000UL;
            return *(double*)&nan;
        }

        return ToDoubleBits(value.bits);
    }

    /// <summary>
    /// Narrows a <see cref="float"/>, which widens to <see cref="double"/> exactly first. With
    /// <paramref name="saturate"/> an overflow and an infinity become ±448 instead of NaN.
    /// </summary>
    public static Float8E4M3 FromSingle(float value, bool saturate) => FromDouble(value, saturate);

    /// <summary>
    /// Narrows a <see cref="double"/> directly, rounded to nearest, ties to even, once
    /// (docs/tensor-quantized.md, "Narrowing"). A magnitude above 464 and an infinity become the
    /// NaN of the sign, or ±448 with <paramref name="saturate"/>; 2^-10 and below become a zero of
    /// the sign; a NaN becomes the NaN of its sign, whatever its payload and the flag.
    /// </summary>
    public static Float8E4M3 FromDouble(double value, bool saturate) => new Float8E4M3(Narrow(value, saturate));

    /// <summary>Compares bit patterns, so a NaN equals itself and <c>0</c> differs from <c>-0</c>.</summary>
    public bool Equals(Float8E4M3 other) => bits == other.bits;

    public override bool Equals(object obj) => obj is Float8E4M3 other && Equals(other);

    public override int GetHashCode() => bits;

    public int CompareTo(Float8E4M3 other) => ((float)this).CompareTo((float)other);

    public static bool operator ==(Float8E4M3 left, Float8E4M3 right) => left.Equals(right);

    public static bool operator !=(Float8E4M3 left, Float8E4M3 right) => !left.Equals(right);

    public override string ToString() => ((float)this).ToString(CultureInfo.InvariantCulture);

    static double ToDoubleBits(byte bits)
    {
        int exponent = (bits >> 3) & 0xF;
        int fraction = bits & 0x7;
        double magnitude = exponent == 0
            ? fraction * Pow2(-9)
            : (8 + fraction) * Pow2(exponent - 10);
        return (bits & 0x80) != 0 ? -magnitude : magnitude;
    }

    static byte Narrow(double value, bool saturate)
    {
        var raw = (ulong)BitConverter.DoubleToInt64Bits(value);
        var sign = (byte)((raw >> 56) & 0x80);

        if (double.IsNaN(value))
            return (byte)(sign | 0x7F);

        var magnitude = Math.Abs(value);

        if (magnitude == 0)
            return sign;

        // 464 is halfway between the largest finite value, 448, and 480; the tie goes to 448.
        if (magnitude > 464)
            return (byte)(sign | (saturate ? 0x7E : 0x7F));

        // Below 2^-6 the result is subnormal: a count of 2^-9 units. A count that rounds up to 8
        // is the smallest normal number, which is the same bits. Scaling by 512 is exact.
        if (magnitude < 0.015625)
            return (byte)(sign | (int)Math.Round(magnitude * 512, MidpointRounding.ToEven));

        // A normal double, so its exponent field is the exponent. Scaling by a power of two is
        // exact; the significand lands in [8, 16].
        int exponent = (int)((raw >> 52) & 0x7FF) - 1023;
        int significand = (int)Math.Round(magnitude * Pow2(3 - exponent), MidpointRounding.ToEven);

        if (significand == 16)
        {
            significand = 8;
            exponent++;
        }

        return (byte)(sign | ((exponent + 7) << 3) | (significand - 8));
    }

    // 2^n for a normal exponent, exact (Math.Pow is not specified to be).
    static double Pow2(int n) => BitConverter.Int64BitsToDouble((long)(1023 + n) << 52);
}
