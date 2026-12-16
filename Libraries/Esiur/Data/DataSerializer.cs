using Esiur.Core;
using Esiur.Data.Gvwie;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Microsoft.CodeAnalysis;
using System;
using System.Runtime.InteropServices;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Text;

namespace Esiur.Data;

public static class DataSerializer
{
    public delegate byte[] Serializer(object value);

    public static Tdu Int32Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        var v = (int)value;

        if (v >= sbyte.MinValue && v <= sbyte.MaxValue)
        {
            return new Tdu(TduIdentifier.Int8, new byte[] { (byte)(sbyte)v }, 1, null, null);
        }
        else if (v >= short.MinValue && v <= short.MaxValue)
        {
            // Fits in 2 bytes
            var rt = new byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(rt, (short)v);
            return new Tdu(TduIdentifier.Int16, rt, 2, null, null);
        }
        else
        {
            // Use full 4 bytes
            var rt = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(rt, v);
            return new Tdu(TduIdentifier.Int32, rt, 4, null, null);
        }
    }



    public static Tdu UInt32Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        var v = (uint)value;

        if (v <= byte.MaxValue)
        {
            // Fits in 1 byte
            return new Tdu(TduIdentifier.UInt8, new byte[] { (byte)v }, 1, null, null);
        }
        else if (v <= ushort.MaxValue)
        {
            // Fits in 2 bytes
            var rt = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(rt, (ushort)v);
            return new Tdu(TduIdentifier.UInt16, rt, 2, null, null);
        }
        else
        {
            // Use full 4 bytes
            var rt = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(rt, v);
            return new Tdu(TduIdentifier.UInt32, rt, 4, null, null);
        }
    }

    public static Tdu Int16Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        var v = (short)value;

        if (v >= sbyte.MinValue && v <= sbyte.MaxValue)
        {
            // Fits in 1 byte
            return new Tdu(TduIdentifier.Int8, new byte[] { (byte)(sbyte)v }, 1, null, null);
        }
        else
        {
            // Use full 2 bytes
            var rt = new byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(rt, v);
            return new Tdu(TduIdentifier.Int16, rt, 2, null, null);
        }
    }

    public static Tdu UInt16Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        var v = (ushort)value;

        if (v <= byte.MaxValue)
        {
            // Fits in 1 byte
            return new Tdu(TduIdentifier.UInt8, new byte[] { (byte)v }, 1, null, null);
        }
        else
        {
            // Use full 2 bytes
            var rt = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(rt, v);
            return new Tdu(TduIdentifier.UInt16, rt, 2, null, null);
        }
    }


    public static unsafe Tdu Float32Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        float v = (float)value;

        // Special IEEE-754 values
        if (float.IsNaN(v) || float.IsInfinity(v))
        {
            return new Tdu(TduIdentifier.Infinity, new byte[0], 0, null, null);
        }

        // If v is an exact integer, prefer smallest signed width up to Int32
        if (v == Math.Truncate(v))
        {
            // Note: casts are safe because we check bounds first.
            if (v >= sbyte.MinValue && v <= sbyte.MaxValue)
            {
                return new Tdu(TduIdentifier.Int8, new byte[] { (byte)(sbyte)v }, 1, null, null);
            }

            if (v >= short.MinValue && v <= short.MaxValue)
            {
                var rt = new byte[2];
                fixed (byte* ptr = rt)
                    *((short*)ptr) = (short)v;
                return new Tdu(TduIdentifier.Int16, rt, 2, null, null);
            }
        }

        // Default: Float32
        {
            var rt = new byte[4];
            fixed (byte* ptr = rt)
                *((float*)ptr) = v;
            return new Tdu(TduIdentifier.Float32, rt, 4, null, null);
        }
    }


    public unsafe static Tdu Float64Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        double v = (double)value;

        // Special IEEE-754 values
        if (double.IsNaN(v) || double.IsInfinity(v))
        {
            return new Tdu(TduIdentifier.Infinity, new byte[0], 0, null, null);
        }

        // If v is an exact integer, choose the smallest signed width
        if (v == Math.Truncate(v))
        {
            if (v >= sbyte.MinValue && v <= sbyte.MaxValue)
                return new Tdu(TduIdentifier.Int8, new byte[] { (byte)(sbyte)v }, 1, null, null);

            if (v >= short.MinValue && v <= short.MaxValue)
            {
                var rt = new byte[2];

                fixed (byte* ptr = rt)
                    *((short*)ptr) = (short)v;

                return new Tdu(TduIdentifier.Int16, rt, 2, null, null);
            }

            if (v >= int.MinValue && v <= int.MaxValue)
            {
                var rt = new byte[4];

                fixed (byte* ptr = rt)
                    *((int*)ptr) = (int)v;

                return new Tdu(TduIdentifier.Int32, rt, 4, null, null);
            }

            // If it's integral but outside Int64 range, fall through to Float64.
        }

        // Try exact Float32 (decimal subset of doubles)
        var f = (float)v;
        if ((double)f == v)
        {
            var rt = new byte[4];

            fixed (byte* ptr = rt)
                *((float*)ptr) = f;

            return new Tdu(TduIdentifier.Float32, rt, 4, null, null);
        }

        // Default: Float64
        {
            var rt = new byte[8];
            fixed (byte* ptr = rt)
                *((double*)ptr) = v;
            return new Tdu(TduIdentifier.Float64, rt, 8, null, null);
        }
    }
    public static Tdu Int64Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        var v = (long)value;

        if (v >= sbyte.MinValue && v <= sbyte.MaxValue)
        {
            // Fits in 1 byte
            return new Tdu(TduIdentifier.Int8, new byte[] { (byte)(sbyte)v }, 1, null, null);
        }
        else if (v >= short.MinValue && v <= short.MaxValue)
        {
            // Fits in 2 bytes
            var rt = new byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(rt, (short)v);
            return new Tdu(TduIdentifier.Int16, rt, 2, null, null);
        }
        else if (v >= int.MinValue && v <= int.MaxValue)
        {
            // Fits in 4 bytes
            var rt = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(rt, (int)v);
            return new Tdu(TduIdentifier.Int32, rt, 4, null, null);
        }
        else
        {
            // Use full 8 bytes
            var rt = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(rt, v);
            return new Tdu(TduIdentifier.Int64, rt, 8, null, null);
        }
    }

    public static Tdu UInt64Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        var v = (ulong)value;

        if (v <= byte.MaxValue)
        {
            // Fits in 1 byte
            return new Tdu(TduIdentifier.UInt8, new byte[] { (byte)v }, 1, null, null);
        }
        else if (v <= ushort.MaxValue)
        {
            // Fits in 2 bytes
            var rt = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(rt, (ushort)v);
            return new Tdu(TduIdentifier.UInt16, rt, 2, null, null);
        }
        else if (v <= uint.MaxValue)
        {
            // Fits in 4 bytes
            var rt = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(rt, (uint)v);
            return new Tdu(TduIdentifier.UInt32, rt, 4, null, null);
        }
        else
        {
            // Use full 8 bytes
            var rt = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(rt, v);
            return new Tdu(TduIdentifier.UInt64, rt, 8, null, null);
        }
    }


    public static Tdu DateTimeComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        var v = ((DateTime)value).ToUniversalTime().Ticks;
        var rt = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(rt, v);
        return new Tdu(TduIdentifier.DateTime, rt, 8, null, null);
    }

    //public static unsafe TDU Decimal128Composer(object value, Warehouse warehouse, EpConnection connection)
    //{
    //    var v = (decimal)value;
    //    var rt = new byte[16];
    //    fixed (byte* ptr = rt)
    //        *((decimal*)ptr) = v;

    //    return new TDU(TDUIdentifier.Decimal128, rt, 16);
    //}

    public static unsafe Tdu Decimal128Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        var v = (decimal)value;

        // Prefer smallest exact signed integer if no fractional part
        int[] bits = decimal.GetBits(v);
        int flags = bits[3];
        int scale = (flags >> 16) & 0x7F;

        if (scale == 0)
        {
            if (v >= sbyte.MinValue && v <= sbyte.MaxValue)
                return new Tdu(TduIdentifier.Int8, new byte[] { (byte)(sbyte)v }, 1, null, null);

            if (v >= short.MinValue && v <= short.MaxValue)
            {
                var b = new byte[2];
                BinaryPrimitives.WriteInt16LittleEndian(b, (short)v);
                return new Tdu(TduIdentifier.Int16, b, 2, null, null);
            }

            if (v >= int.MinValue && v <= int.MaxValue)
            {
                var b = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(b, (int)v);
                return new Tdu(TduIdentifier.Int32, b, 4, null, null);
            }

            if (v >= long.MinValue && v <= long.MaxValue)
            {
                var b = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(b, (long)v);
                return new Tdu(TduIdentifier.Int64, b, 8, null, null);
            }
            // else fall through (needs 96+ bits)
        }

        // Try exact Float32 (4 bytes)
        // Exactness test: decimal -> float -> decimal must equal original
        float f = (float)v;
        if ((decimal)f == v)
        {
            var rt = new byte[4];

            fixed (byte* ptr = rt)
                *((float*)ptr) = f;

            return new Tdu(TduIdentifier.Float32, rt, 4, null, null);
        }

        // Try exact Float64 (8 bytes)
        double d = (double)v;
        if ((decimal)d == v)
        {
            var rt = new byte[8];

            fixed (byte* ptr = rt)
                *((double*)ptr) = d;

            return new Tdu(TduIdentifier.Float64, rt, 8, null, null);
        }

        {
            // Fallback: full .NET decimal (16 bytes): lo, mid, hi, flags (scale/sign)
            var rt = new byte[16];

            fixed (byte* ptr = rt)
                *((decimal*)ptr) = v;

            return new Tdu(TduIdentifier.Decimal128, rt, 16, null, null);
        }
    }

    public static Tdu StringComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        var b = Encoding.UTF8.GetBytes((string)value);
        ParserGuard.EnsureRemoteAllocation(
            connection,
            ParserGuard.MultiplySaturated((ulong)b.LongLength, 2),
            "string");

        return new Tdu(TduIdentifier.String, b, (uint)b.Length, null, null);
    }

    public static Tdu ResourceLinkComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        var b = Encoding.UTF8.GetBytes((ResourceLink)value);
        ParserGuard.EnsureRemoteAllocation(
            connection,
            ParserGuard.MultiplySaturated((ulong)b.LongLength, 2),
            "resource link");

        return new Tdu(TduIdentifier.ResourceLink, b, (uint)b.Length, null, null);
    }


    public static Tdu EnumComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, null, 0, null, null);

        var valueType = value.GetType();

        var typeDef = warehouse.GetLocalTypeDefByType(valueType);

        //var intVal = Convert.ChangeType(value, (value as Enum).GetTypeCode());
        var intVal = Convert.ToInt32((Enum)value);//, (value as Enum).GetTypeCode());

        //var ct = typeDef.Constants.FirstOrDefault(x => x.Value.Equals(intVal));
        var ct = typeDef.Constants.FirstOrDefault(x => Convert.ToInt32(x.Value) == intVal);

        if (ct == null)
            return new Tdu(TduIdentifier.Null, null, 0, null, null);


        return new Tdu(TduIdentifier.Typed, new byte[] { checked((byte)ct.Index) }, 1,
            Tru.FromType(valueType, warehouse), connection);

    }

    public static Tdu UInt8Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        return new Tdu(TduIdentifier.UInt8,
            new byte[] { (byte)value }, 1, null, null);
    }

    public static Tdu Int8Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        return new Tdu(TduIdentifier.Int8,
            new byte[] { (byte)(sbyte)value }, 1, null, null);
    }

    public static Tdu Char8Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        return new Tdu(TduIdentifier.Int8,
            new byte[] { (byte)(char)value }, 1, null, null);
    }

    public static Tdu Char16Composer(object value, Warehouse warehouse, EpConnection connection)
    {
        var v = (char)value;
        var rt = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(rt, v);
        return new Tdu(TduIdentifier.Char16, rt, 2, null, null);
    }

    public static Tdu BoolComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        if ((bool)value)
        {
            return new Tdu(TduIdentifier.True, null, 0, null, null);
        }
        else
        {
            return new Tdu(TduIdentifier.False, null, 0, null, null);
        }
    }


    public static Tdu NotModifiedComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        return new Tdu(TduIdentifier.NotModified, null, 0, null, null);
    }

    public static Tdu RawDataComposerFromArray(object value, Warehouse warehouse, EpConnection connection)
    {
        var b = (byte[])value;
        ParserGuard.EnsureRemoteAllocation(connection, (ulong)b.LongLength, "raw data");
        return new Tdu(TduIdentifier.RawData, b, (uint)b.Length, null, null);
    }

    public static Tdu RawDataComposerFromList(dynamic value, Warehouse warehouse, EpConnection connection)
    {
        var b = value as List<byte>;
        ParserGuard.EnsureRemoteAllocation(connection, (ulong)b.Count, "raw data");
        return new Tdu(TduIdentifier.RawData, b.ToArray(), (uint)b.Count, null, null);
    }

    //public static (TDUIdentifier, byte[]) ListComposerFromArray(dynamic value, EpConnection connection)
    //{
    //    var rt = new List<byte>();
    //    var array = (object[])value;

    //    for (var i = 0; i < array.Length; i++)
    //        rt.AddRange(Codec.Compose(array[i], connection));

    //    return (TDUIdentifier.List, rt.ToArray());
    //}

    // The composers of values that may hold tensors come in two forms. ComposeX is for the composers
    // around it: its Tdu may be deferred, the elements of its tensors not yet copied. XComposer is
    // for anyone else: its Tdu holds its bytes.

    public static Tdu ListComposer(object value, Warehouse warehouse, EpConnection connection)
        => ComposeList(value, warehouse, connection).Settled();

    internal static Tdu ComposeList(object value, Warehouse warehouse, EpConnection connection)
    {
        var items = DynamicItems((IEnumerable)value, warehouse, connection);

        if (items == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        return Tdu.Of(TduIdentifier.List, null, items, null);
    }

    public static byte[] TypedArrayComposer(IEnumerable value, Tru tru, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return null;

        return PackedItems(value, tru, connection)
            ?? TypedItems(value, tru, warehouse, connection).ToArray();
    }

    /// <summary>
    /// The content of a typed list whose elements are packed numbers, or null for any other, whose
    /// content is <see cref="TypedItems"/>. The peer's limits are checked here for both.
    /// </summary>
    static byte[] PackedItems(IEnumerable value, Tru tru, EpConnection connection)
    {
        byte[] composed;

        if (value is ICollection collection)
            ParserGuard.EnsureRemoteCollectionCount(connection, collection.Count, GetTypedArrayElementSize(tru));

        if (tru.Identifier == TruIdentifier.Int32)
        {
            composed = GroupInt32Codec.Encode((IList<int>)value);
        }
        else if (tru.Identifier == TruIdentifier.Int64)
        {
            composed = GroupInt64Codec.Encode((IList<long>)value);
        }
        else if (tru.Identifier == TruIdentifier.Int16)
        {
            composed = GroupInt16Codec.Encode((IList<short>)value);
        }
        else if (tru.Identifier == TruIdentifier.UInt32)
        {
            composed = GroupUInt32Codec.Encode((IList<uint>)value);
        }
        else if (tru.Identifier == TruIdentifier.UInt64)
        {
            composed = GroupUInt64Codec.Encode((IList<ulong>)value);
        }
        else if (tru.Identifier == TruIdentifier.UInt16)
        {
            composed = GroupUInt16Codec.Encode((IList<ushort>)value);
        }
        else if (tru.Identifier == TruIdentifier.Float32 && !tru.Nullable)
        {
            composed = ComposePackedFloat32(value);
        }
        else if (tru.Identifier == TruIdentifier.Float64 && !tru.Nullable)
        {
            composed = ComposePackedFloat64(value);
        }
        else
        {
            return null;
        }

        return composed;
    }

    /// <summary>The content of a typed list, item by item.</summary>
    static TduBuffer TypedItems(IEnumerable value, Tru tru, Warehouse warehouse, EpConnection connection)
    {
        var rt = new TduBuffer(source: value);

        foreach (var i in value)
        {
            var tdu = Codec.ComposeInternal(i, warehouse, connection);

            // Structures are deliberately schema-less and therefore have no TRU of their
            // own; their composed value is a typed byte/dynamic map.
            var currentTru = tdu.Head || IndexedStructureCodec.ContainsStructure(i?.GetType())
                ? null
                : DescriptorOf(i, tdu, warehouse);

            rt.AddItem(tdu, tdu.Class == TduClass.Typed && DeclaredTypeDescribes(tru, currentTru, tdu));
        }

        return rt;
    }

    public static Tdu TypedListComposer(IEnumerable value, Type type, Warehouse warehouse, EpConnection connection)
        => ComposeTypedList(value, type, warehouse, connection).Settled();

    internal static Tdu ComposeTypedList(IEnumerable value, Type type, Warehouse warehouse, EpConnection connection)
    {
        var elementTru = Tru.FromType(type, warehouse);

        // Local structures and other schema-less CLR types intentionally have no TRU.
        // Preserve them as a dynamic list; the indexed binder reconstructs the requested
        // collection type after parsing.
        if (elementTru == null)
            return ComposeList(value, warehouse, connection);

        // A float array is written straight into the TDU: one allocation and one copy.
        if (!elementTru.Nullable)
        {
            if (value is float[] floats && elementTru.Identifier == TruIdentifier.Float32)
                return ComposePackedList(MemoryMarshal.AsBytes(floats.AsSpan()), floats.Length, sizeof(float), elementTru, value.GetType(), connection);

            if (value is double[] doubles && elementTru.Identifier == TruIdentifier.Float64)
                return ComposePackedList(MemoryMarshal.AsBytes(doubles.AsSpan()), doubles.Length, sizeof(double), elementTru, value.GetType(), connection);
        }

        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        var composed = PackedItems(value, elementTru, connection);
        var items = composed == null ? TypedItems(value, elementTru, warehouse, connection) : null;

        var metadata = new TruComposite(TruIdentifier.TypedList, false,
                                    new Tru[] { elementTru }, value.GetType());

        return items != null
            ? Tdu.Of(TduIdentifier.Typed, metadata, items, connection)
            : new Tdu(TduIdentifier.Typed, composed, (uint)composed.Length, metadata, connection);
    }

    // One of the values of PropertyValue[] or of its map, bounded as a packet of its own.
    static void AddPropertyItem(TduBuffer rt, object value, Warehouse warehouse, EpConnection connection)
    {
        var tdu = Codec.ComposeInternal(value, warehouse, connection);
        ParserGuard.EnsureRemotePacketSize(connection, (ulong)tdu.Length);
        rt.Add(tdu);
    }

    public static Tdu PropertyValueArrayComposer(object value, Warehouse warehouse, EpConnection connection)
        => ComposePropertyValueArray(value, warehouse, connection).Settled();

    internal static Tdu ComposePropertyValueArray(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        var rt = new TduBuffer();
        var ar = value as PropertyValue[];

        foreach (var pv in ar)
        {
            AddPropertyItem(rt, pv.Age, warehouse, connection);
            AddPropertyItem(rt, pv.Date, warehouse, connection);
            AddPropertyItem(rt, pv.Value, warehouse, connection);
        }

        return Tdu.Of(TduIdentifier.RawData, null, rt, null);
    }

    /// <summary>
    /// Composes a sparse property delta (index -> value/age/date) used by the reattach reply, as
    /// a flat sequence of (index, age, date, value) TDUs per modified property. PropertyValue is
    /// not a self-describing type, so this dedicated composer is used instead of the generic map
    /// path. Mirrors <see cref="PropertyValueArrayComposer"/> with a leading property index.
    /// </summary>
    public static Tdu PropertyValueMapComposer(object value, Warehouse warehouse, EpConnection connection)
        => ComposePropertyValueMap(value, warehouse, connection).Settled();

    internal static Tdu ComposePropertyValueMap(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        var rt = new TduBuffer();
        var map = (Map<ushort, PropertyValue>)value;

        foreach (var kv in map)
        {
            AddPropertyItem(rt, kv.Key, warehouse, connection);          // property index (u8)
            AddPropertyItem(rt, kv.Value.Age, warehouse, connection);    // age
            AddPropertyItem(rt, kv.Value.Date, warehouse, connection);   // modification date
            AddPropertyItem(rt, kv.Value.Value, warehouse, connection);  // value
        }

        return Tdu.Of(TduIdentifier.RawData, null, rt, null);
    }

    public static Tdu TypedMapComposer(object value, Type keyType, Type valueType, Warehouse warehouse, EpConnection connection)
        => ComposeTypedMap(value, keyType, valueType, warehouse, connection).Settled();

    internal static Tdu ComposeTypedMap(object value, Type keyType, Type valueType, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        var map = (IMap)value;

        return ComposeEntries(value, map.GetKeys(), map.GetValues(), keyType, valueType, warehouse, connection);
    }

    public static Tdu TypedDictionaryComposer(object value, Type keyType, Type valueType, Warehouse warehouse, EpConnection connection)
        => ComposeTypedDictionary(value, keyType, valueType, warehouse, connection).Settled();

    internal static Tdu ComposeTypedDictionary(object value, Type keyType, Type valueType, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        var map = (IDictionary)value;

        return ComposeEntries(value, map.Keys, map.Values, keyType, valueType, warehouse, connection);
    }

    // The keys, then the values, each as the content of a typed list.
    static Tdu ComposeEntries(object value, IEnumerable keys, IEnumerable values, Type keyType, Type valueType,
        Warehouse warehouse, EpConnection connection)
    {
        var kt = Tru.FromType(keyType, warehouse);
        var vt = Tru.FromType(valueType, warehouse);
        var rt = new TduBuffer();

        AddEntries(rt, keys, kt, warehouse, connection);
        AddEntries(rt, values, vt, warehouse, connection);

        return Tdu.Of(TduIdentifier.Typed,
            new TruComposite(TruIdentifier.TypedMap, false, new Tru[] { kt, vt }, value.GetType()), rt, connection);
    }

    static void AddEntries(TduBuffer rt, IEnumerable value, Tru tru, Warehouse warehouse, EpConnection connection)
    {
        var packed = PackedItems(value, tru, connection);

        if (packed != null)
            rt.AddContent(packed, TduIdentifier.TypeOfTarget);
        else
            rt.AddContent(TypedItems(value, tru, warehouse, connection), TduIdentifier.TypeOfTarget);
    }

    public static byte[] DynamicArrayComposer(IEnumerable value, Warehouse warehouse, EpConnection connection)
        => DynamicItems(value, warehouse, connection)?.ToArray();

    /// <summary>The content of a dynamic list, item by item.</summary>
    static TduBuffer DynamicItems(IEnumerable value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return null;

        // Pre-size the buffer from the element count (when known) to avoid repeated
        // reallocations as items are appended. 4 bytes/element is a rough hint.
        var knownCount = value is ICollection collection ? collection.Count : -1;
        if (knownCount >= 0)
            ParserGuard.EnsureRemoteCollectionCount(connection, knownCount, IntPtr.Size);
        var rt = new TduBuffer(knownCount >= 0 ? Math.Min(knownCount, int.MaxValue / 8) * 4 : 16, value);

        var count = 0;

        foreach (var i in value)
        {
            if (knownCount < 0)
                ParserGuard.EnsureRemoteCollectionCount(connection, ++count, IntPtr.Size);

            rt.AddItem(Codec.ComposeInternal(i, warehouse, connection));
        }

        return rt;
    }

    public static Tdu ResourceListComposer(object value, Warehouse warehouse, EpConnection connection)
        => ComposeResourceList(value, warehouse, connection).Settled();

    internal static Tdu ComposeResourceList(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        return Tdu.Of(TduIdentifier.ResourceList, null, DynamicItems((IEnumerable)value, warehouse, connection), null);
    }

    public static Tdu RecordListComposer(object value, Warehouse warehouse, EpConnection connection)
        => ComposeRecordList(value, warehouse, connection).Settled();

    internal static Tdu ComposeRecordList(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        return Tdu.Of(TduIdentifier.RecordList, null, DynamicItems((IEnumerable)value, warehouse, connection), null);
    }


    public static unsafe Tdu ResourceComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        var resource = (IResource)value;

        if (resource.Instance == null || resource.Instance.IsDestroyed)
        {
            return new Tdu(TduIdentifier.Null, null, 0, null, null);
        }

        if (Codec.IsLocalResource(resource, connection))
        {
            var rid = (resource as EpResource).ResourceInstanceId;

            if (rid <= 0xFF)
                return new Tdu(TduIdentifier.LocalResource8, new byte[] { (byte)rid }, 1, null, null);
            else if (rid <= 0xFFFF)
            {
                var rt = new byte[2];
                fixed (byte* ptr = rt)
                    *((ushort*)ptr) = (ushort)rid;

                return new Tdu(TduIdentifier.LocalResource16, rt, 2, null, null);
            }
            else
            {
                var rt = new byte[4];
                fixed (byte* ptr = rt)
                    *((uint*)ptr) = rid;
                return new Tdu(TduIdentifier.LocalResource32, rt, 4, null, null);
            }
        }
        else
        {

            connection._cache.Add(value as IResource, DateTime.UtcNow);

            var rid = resource.Instance.Id;

            if (rid <= 0xFF)
                return new Tdu(TduIdentifier.RemoteResource8, new byte[] { (byte)rid }, 1, null, null);
            else if (rid <= 0xFFFF)
            {
                var rt = new byte[2];
                fixed (byte* ptr = rt)
                    *((ushort*)ptr) = (ushort)rid;

                return new Tdu(TduIdentifier.RemoteResource16, rt, 2, null, null);
            }
            else
            {
                var rt = new byte[4];
                fixed (byte* ptr = rt)
                    *((uint*)ptr) = rid;
                return new Tdu(TduIdentifier.RemoteResource32, rt, 4, null, null);
            }
        }
    }

    public static Tdu MapComposer(object value, Warehouse warehouse, EpConnection connection)
        => ComposeMap(value, warehouse, connection).Settled();

    internal static Tdu ComposeMap(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 1, null, null);

        var rt = new TduBuffer();
        var map = (IMap)value;
        var serialized = map.Serialize();
        ParserGuard.EnsureRemoteCollectionCount(connection, serialized.Length, IntPtr.Size);

        foreach (var el in serialized)
        {
            var tdu = Codec.ComposeInternal(el, warehouse, connection);
            ParserGuard.EnsureRemotePacketSize(connection, (ulong)tdu.Length);
            rt.Add(tdu);
        }

        return Tdu.Of(TduIdentifier.Map, null, rt, null);
    }

    /// <summary>
    /// Whether a container may leave out an element's descriptor (the <c>TypeOfTarget</c> form)
    /// because the type it declares for that element already says everything.
    /// <para>
    /// For every type but one, a descriptor derived from the value's CLR type is the whole type.
    /// A tensor's shape lives in the descriptor that travels with the value, so the declared
    /// descriptor describes it only when it fixes every size and equals the value's.
    /// </para>
    /// </summary>
    internal static bool DeclaredTypeDescribes(Tru declared, Tru valueClrTru, Tdu tdu)
    {
        if (declared == null)
            return false;

        if (tdu.Metadata is TruTensor valueTensor)
            return declared is TruTensor declaredTensor
                   && declaredTensor.IsFixed
                   && declaredTensor.Match(valueTensor);

        // A ragged value likewise, when the declaration fixes every size that is not ragged: its
        // offsets are in its content, so nothing is lost (docs/tensor-ragged.md, "Inside other values").
        if (tdu.Metadata is TruRagged valueRagged)
            return declared is TruRagged declaredRagged
                   && declaredRagged.IsFixed
                   && declaredRagged.Match(valueRagged);

        return valueClrTru != null && declared.Match(valueClrTru);
    }

    /// <summary>
    /// Composes a tensor: the Typed TDU whose metadata is the value's own descriptor, with every
    /// size fixed, and whose content is the elements alone, little-endian and row-major.
    /// </summary>
    public static Tdu TensorComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        return ComposeTensor((Tensor)value, connection).Settled();
    }

    internal static Tdu ComposeTensor(Tensor tensor, EpConnection connection)
    {
        var byteLength = (ulong)tensor.ByteLength;

        // A tensor is one object whatever its element count, so it is bounded by the peer's
        // allocation limit and not by its collection-item limit.
        ParserGuard.EnsureRemoteAllocation(connection, byteLength, "tensor");

        if (byteLength >= TduContent.Threshold)
            return Tdu.Defer(TduIdentifier.Typed, TruTensor.ForValue(tensor), tensor, connection);

        var tdu = Tdu.CreateTyped(TruTensor.ForValue(tensor), byteLength, connection, out var contentOffset);
        tensor.CopyBytesTo(tdu.Composed.AsSpan(contentOffset, (int)byteLength));
        return tdu;
    }

    /// <summary>
    /// Composes a ragged tensor (docs/tensor-ragged.md, "Value"): the Typed TDU whose metadata is
    /// the value's own descriptor, every size fixed or ragged, and whose content is the offsets of
    /// each ragged dimension, outermost first, then the elements, written straight into a buffer
    /// of the final size. It is one object, bounded by the peer's allocation limit with its
    /// content length (offsets and elements).
    /// </summary>
    public static Tdu RaggedComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        return ComposeRagged((RaggedTensor)value, connection).Settled();
    }

    internal static Tdu ComposeRagged(RaggedTensor ragged, EpConnection connection)
    {
        var contentLength = (ulong)ragged.ContentLength;

        ParserGuard.EnsureRemoteAllocation(connection, contentLength, "ragged tensor");

        if (contentLength >= TduContent.Threshold)
            return Tdu.Defer(TduIdentifier.Typed, ragged.Descriptor, ragged, connection);

        var tdu = Tdu.CreateTyped(ragged.Descriptor, contentLength, connection, out var contentOffset);
        ragged.WriteContent(tdu.Composed.AsSpan(contentOffset, (int)contentLength));
        return tdu;
    }

    /// <summary>
    /// Composes a tensor head: the tensor's descriptor and no elements (docs/tensor-large.md). A
    /// ragged head is its ragged descriptor and its offsets, and no elements
    /// (docs/tensor-ragged.md, "Heads").
    /// </summary>
    public static Tdu TensorHeadComposer(TensorHead head, EpConnection connection)
    {
        if (head.Ragged != null)
        {
            var contentLength = (ulong)head.Ragged.ContentLength;
            ParserGuard.EnsureRemoteAllocation(connection, contentLength, "ragged tensor head");

            var ragged = Tdu.CreateTyped(head.Ragged.Descriptor, contentLength, connection, out var contentOffset);
            RaggedTensor.WriteOffsets(head.Ragged.Offsets, ragged.Composed.AsSpan(contentOffset, (int)contentLength));
            ragged.Head = true;
            return ragged;
        }

        var tdu = Tdu.CreateTyped(head.Descriptor, 0, connection, out _);
        tdu.Head = true;
        return tdu;
    }

    /// <summary>
    /// Content of a <c>TypedList&lt;Float32&gt;</c> with a non-nullable element: the raw
    /// little-endian elements. Bit patterns are kept, so NaN and both infinities survive.
    /// </summary>
    static byte[] ComposePackedFloat32(IEnumerable value)
    {
        if (!(value is float[] array))
        {
            var list = new List<float>();
            foreach (var item in value)
                list.Add(item is float f ? f : Convert.ToSingle(item));
            array = list.ToArray();
        }

        var composed = new byte[array.Length * sizeof(float)];
        MemoryMarshal.AsBytes(array.AsSpan()).CopyTo(composed);

        if (!BitConverter.IsLittleEndian)
            Tensor.SwapElements(composed, sizeof(float));

        return composed;
    }

    /// <summary>
    /// The whole <c>TypedList</c> TDU of a float array, with the elements copied once, from the
    /// array into their place in the TDU.
    /// </summary>
    static Tdu ComposePackedList(ReadOnlySpan<byte> elements, int count, int elementSize, Tru elementTru, Type listType, EpConnection connection)
    {
        ParserGuard.EnsureRemoteCollectionCount(connection, count, elementSize);

        var metadata = new TruComposite(TruIdentifier.TypedList, false, new Tru[] { elementTru }, listType);
        var tdu = Tdu.CreateTyped(metadata, (ulong)elements.Length, connection, out var contentOffset);
        var content = tdu.Composed.AsSpan(contentOffset, elements.Length);

        elements.CopyTo(content);

        if (!BitConverter.IsLittleEndian)
            Tensor.SwapElements(content, elementSize);

        return tdu;
    }

    /// <summary>The <c>Float64</c> counterpart of <see cref="ComposePackedFloat32"/>.</summary>
    static byte[] ComposePackedFloat64(IEnumerable value)
    {
        if (!(value is double[] array))
        {
            var list = new List<double>();
            foreach (var item in value)
                list.Add(item is double d ? d : Convert.ToDouble(item));
            array = list.ToArray();
        }

        var composed = new byte[array.Length * sizeof(double)];
        MemoryMarshal.AsBytes(array.AsSpan()).CopyTo(composed);

        if (!BitConverter.IsLittleEndian)
            Tensor.SwapElements(composed, sizeof(double));

        return composed;
    }

    static int GetTypedArrayElementSize(Tru tru)
        => tru.Identifier switch
        {
            TruIdentifier.Int16 or TruIdentifier.UInt16 => 2,
            TruIdentifier.Int32 or TruIdentifier.UInt32 => 4,
            TruIdentifier.Int64 or TruIdentifier.UInt64 => 8,
            TruIdentifier.Float32 when !tru.Nullable => 4,
            TruIdentifier.Float64 when !tru.Nullable => 8,
            _ => IntPtr.Size
        };

    /// <summary>
    /// Composes an indexed CLR structure using the compatible Map&lt;byte, object&gt; wire shape.
    /// </summary>
    public static Tdu StructureComposer(object value, Warehouse warehouse, EpConnection connection)
        => ComposeStructure(value, warehouse, connection).Settled();

    internal static Tdu ComposeStructure(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, Array.Empty<byte>(), 0, null, null);

        var map = IndexedStructureCodec.ToMap((IndexedStructure)value);
        return ComposeTypedMap(map, typeof(byte), typeof(object), warehouse, connection);
    }

    /// <summary>
    /// Carries a TRU as a self-framed value, allowing it to appear in dynamic structure fields.
    /// </summary>
    public static Tdu TruComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        var data = ((Tru)value).Compose(connection);
        return new Tdu(TduIdentifier.TRU, data, (ulong)data.Length, null, connection);
    }

    /// <summary>
    /// Carries a TypeDefInfo in the dedicated TypeDef slot. Its payload remains an indexed
    /// structure so new fields can be added without changing this outer framing.
    /// </summary>
    public static Tdu TypeDefComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        var structure = StructureComposer(value, warehouse, connection);
        return new Tdu(TduIdentifier.TypeDef, structure.Composed,
                       (ulong)structure.Composed.Length, null, connection);
    }

    public static unsafe Tdu UUIDComposer(object value, Warehouse warehouse, EpConnection connection)
    {
        return new Tdu(TduIdentifier.UUID, ((Uuid)value).Data, 16, null, null);

    }

    /// <summary>
    /// The type of a composed value, to compare with the one declared for it. The CLR type of a
    /// <see cref="Record"/> does not say which record it is; what it was written as does.
    /// </summary>
    static Tru DescriptorOf(object value, in Tdu tdu, Warehouse warehouse)
        => value is Record ? tdu.Metadata : Tru.FromType(value?.GetType(), warehouse);

    /// <summary>
    /// Adds a field of a record or an element of a tuple: without its descriptor when the
    /// <paramref name="declared"/> type says everything.
    /// </summary>
    internal static void AddMember(TduBuffer rt, in Tdu tdu, object value, Tru declared, Warehouse warehouse)
    {
        // A field kept as a peer sent it is its own bytes, whatever the declaration says.
        if (value is WireField)
        {
            rt.Add(tdu);
            return;
        }

        var tru = tdu.Head ? null : DescriptorOf(value, tdu, warehouse);

        // A head is written in full, even where the declared member fixes every size.
        if (!tdu.Head && tdu.Class == TduClass.Typed && DeclaredTypeDescribes(declared, tru, tdu))
            rt.AddContent(tdu, TduIdentifier.TypeOfTarget);
        else
            rt.Add(tdu);
    }

    public static Tdu RecordComposer(object value, Warehouse warehouse, EpConnection connection)
        => ComposeRecord(value, warehouse, connection).Settled();

    internal static Tdu ComposeRecord(object value, Warehouse warehouse, EpConnection connection)
    {
        var rt = new TduBuffer();
        var record = (IRecord)value;

        // A record without a class of its own: its definition says what it is, and not its CLR type.
        var dynamicRecord = value as Record;

        var recordTru = dynamicRecord != null
            ? new TruTypeDef(false, dynamicRecord.TypeDef)
            : Tru.FromType(value.GetType(), warehouse);

        TypeDef typeDef = null;

        if (dynamicRecord != null)
        {
            typeDef = dynamicRecord.TypeDef;
        }
        else if (recordTru is TruTypeDef recordTypeDefTru)
        {
            // @TODO need to enhance performance, maybe cache this in the connection or something
            typeDef = recordTypeDefTru.TypeDef;// recordTru.type;// .GetTypeDef(warehouse, connection.RemoteDomain);
        }
        else
        {
            throw new Exception("Unsupported.");
        }


        // A built-in record that holds a field as a peer sent it (one that does not fit its
        // property) is written with those fields, so a relay passes on what it was given.
        var wire = (record as QuantizedTensor)?.WireFields;

        // A getter that computes its value may change the tensor another field gave, before or after.
        var stored = true;

        if (dynamicRecord == null)
            foreach (var property in typeDef.Properties)
                stored &= property.StoresValue;

        for (var i = 0; i < typeDef.Properties.Length; i++)
        {
            var pt = typeDef.Properties[i];
            var propValue = dynamicRecord != null ? dynamicRecord[pt.Name]
                : wire != null ? wire[i]
                : pt.PropertyInfo.GetValue(record, null);

            var tdu = Codec.ComposeInternal(propValue, warehouse, connection);

            if (!stored)
                tdu = tdu.Settled();

            AddMember(rt, tdu, propValue, pt.ValueType, warehouse);
        }

        // @TODO: serialize metadata type Id to byte, ushort or uint depending on size.
        return Tdu.Of(TduIdentifier.Typed, recordTru, rt, connection);

    }

    public static byte[] HistoryComposer(KeyList<PropertyDef, PropertyValue[]> history, Warehouse warehouse,
                                        EpConnection connection, bool prependLength = false)
    {
        //@TODO:Test
        var rt = new BinaryList();

        for (var i = 0; i < history.Count; i++)
            rt.AddUInt16(history.Keys.ElementAt(i).Index)
              .AddUInt8Array(Codec.Compose(history.Values.ElementAt(i), warehouse, connection));

        if (prependLength)
            rt.InsertInt32(0, rt.Length);

        return rt.ToArray();
    }

    public static Tdu TupleComposer(object value, Warehouse warehouse, EpConnection connection)
        => ComposeTuple(value, warehouse, connection).Settled();

    internal static Tdu ComposeTuple(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value == null)
            return new Tdu(TduIdentifier.Null, new byte[0], 0, null, null);

        var fields = value.GetType().GetFields();
        var list = fields.Select(x => x.GetValue(value)).ToArray();
        var trus = fields.Select(x => Tru.FromType(x.FieldType, warehouse)).ToArray();


        var rt = new TduBuffer();

        for (var i = 0; i < fields.Length; i++)
            AddMember(rt, Codec.ComposeInternal(list[i], warehouse, connection), list[i], trus[i], warehouse);

        var truIdentifier = trus.Length switch
        {
            2 => TruIdentifier.Tuple2,
            3 => TruIdentifier.Tuple3,
            4 => TruIdentifier.Tuple4,
            5 => TruIdentifier.Tuple5,
            6 => TruIdentifier.Tuple6,
            7 => TruIdentifier.Tuple7,
            _ => throw new NotSupportedException("Tuples with more than 7 or less than 2 elements are not supported.")
        };

        return Tdu.Of(TduIdentifier.Typed, new TruComposite(truIdentifier, false, trus, value.GetType()), rt, connection);

    }


}


