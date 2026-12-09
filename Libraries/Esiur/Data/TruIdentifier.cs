using System;
using System.Collections.Generic;
using System.Text;

namespace Esiur.Data
{
    public enum TruIdentifier
    {
        Void = 0x0,
        Dynamic = 0x1,
        Bool = 0x2,
        UInt8,
        Int8,
        Char,
        UInt16,
        Int16,
        UInt32,
        Int32,
        Float32,
        UInt64,
        Int64,
        Float64,
        DateTime,
        UInt128,
        Int128,
        Decimal,
        String,
        RawData,
        Resource,
        Record,
        List,
        Map,

        /// <summary>IEEE-754 half precision. Valid only as a tensor element type.</summary>
        Float16 = 0x18,

        /// <summary>bfloat16: the upper half of an IEEE-754 single. Valid only as a tensor element type.</summary>
        BFloat16 = 0x19,

        /// <summary>
        /// OCP E4M3 (<c>float8_e4m3fn</c>): bias 7, no infinities, NaN only at <c>S.1111.111</c>.
        /// Valid only as a tensor element type.
        /// </summary>
        Float8E4M3 = 0x1A,

        /// <summary>OCP E5M2 (<c>float8_e5m2</c>): the upper byte of a binary16. Valid only as a tensor element type.</summary>
        Float8E5M2 = 0x1B,

        //Enum = 0x44,
        //TypedResource = 0x45, // Followed by UUID
        //TypedRecord = 0x46, // Followed by UUID
        LocalType8 = 0x40,
        RemoteType8 = 0x41,
        LocalType16 = 0x42,
        RemoteType16 = 0x43,
        LocalType32 = 0x44,
        RemoteType32 = 0x45,
        LocalType64 = 0x46,
        RemoteType64 = 0x47,

        TypedList = 0x48, // Followed by element type

        /// <summary>
        /// N-dimensional array of one fixed-width element type. Followed by the element type,
        /// the rank and one UInt32 size per dimension (see docs/tensor-type.md).
        /// </summary>
        Tensor = 0x49,

        /// <summary>
        /// A ragged tensor (docs/tensor-ragged.md): one sub-type (the element), followed by the
        /// rank and one UInt32 size per dimension, <c>0xFFFFFFFE</c> marking a ragged one (see
        /// <see cref="TruRagged"/>).
        /// </summary>
        Ragged = 0x4A,

        Tuple2 = 0x50, // Followed by element type
        TypedMap = 0x51, // Followed by key type and value type
        Tuple3 = 0x58,
        Tuple4 = 0x60,
        Tuple5 = 0x68,
        Tuple6 = 0x70,
        Tuple7 = 0x78
    }

    public static class TruIdentifierExtensions
    {
        extension(TruIdentifier)
        {
            /// <summary>
            /// Whether an identifier is valid only as the element type of a tensor: <c>Float16</c>,
            /// <c>BFloat16</c>, <c>Float8E4M3</c> and <c>Float8E5M2</c>. None of them is a value of
            /// its own, the element of a typed list, the value of a typed map or a tuple item.
            /// </summary>
            public static bool IsTensorOnly(TruIdentifier identifier) => identifier switch
            {
                TruIdentifier.Float16 or TruIdentifier.BFloat16
                    or TruIdentifier.Float8E4M3 or TruIdentifier.Float8E5M2 => true,
                _ => false,
            };
        }
    }

}
