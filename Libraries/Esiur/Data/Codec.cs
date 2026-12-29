/*
 
Copyright (c) 2017 Ahmed Kh. Zamil

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Esiur.Core;
using Esiur.Resource;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Collections;
using Esiur.Protocol;

namespace Esiur.Data;

#nullable enable

public static class Codec
{

    //delegate AsyncReply AsyncParser(byte[] data, uint offset, uint length, EpConnection connection, uint[] requestSequence);

    delegate object AsyncParser(ParsedTdu tdu, EpConnection connection, uint[] requestSequence);
    delegate object SyncParser(ParsedTdu tdu, Warehouse warehouse);

    // A TDU this library has no parser for is refused by name, so that the caller can tell a
    // later addition of the protocol from damage (docs/protocol-compatibility.md).
    static NotSupportedException UnsupportedTdu(ParsedTdu tdu)
        => new NotSupportedException($"A {tdu.Class} TDU with index {tdu.Index} is not supported.");

    static SyncParser PickParser(ParsedTdu tdu, Warehouse warehouse)
    {
        if (tdu.Depth > 0)
            ParserGuard.EnsureValueDepth(warehouse, tdu.Depth);

        SyncParser[] table = tdu.Class switch
        {
            TduClass.Fixed => tdu.Exponent < FixedParsers.Length ? FixedParsers[tdu.Exponent] : null,
            TduClass.Dynamic => DynamicParsers,
            TduClass.Typed => TypedParsers,
            _ => ExtendedParsers,
        };

        return (table != null && tdu.Index < table.Length ? table[tdu.Index] : null) ?? throw UnsupportedTdu(tdu);
    }

    static AsyncParser PickAsyncParser(ParsedTdu tdu, EpConnection connection)
    {
        if (tdu.Depth > 0)
            ParserGuard.EnsureValueDepth(ParserGuard.GetWarehouse(connection), tdu.Depth);

        AsyncParser[] table = tdu.Class switch
        {
            TduClass.Fixed => tdu.Exponent < FixedAsyncParsers.Length ? FixedAsyncParsers[tdu.Exponent] : null,
            TduClass.Dynamic => DynamicAsyncParsers,
            TduClass.Typed => TypedAsyncParsers,
            _ => ExtendedAsyncParsers,
        };

        return (table != null && tdu.Index < table.Length ? table[tdu.Index] : null) ?? throw UnsupportedTdu(tdu);
    }

    static AsyncParser[][] FixedAsyncParsers = new AsyncParser[][]
    {
        new AsyncParser[]{
            DataDeserializer.NullParserAsync,
            DataDeserializer.BooleanFalseParserAsync,
            DataDeserializer.BooleanTrueParserAsync,
            DataDeserializer.NotModifiedParserAsync,
            DataDeserializer.InfinityParserAsync,
        },
        new AsyncParser[]{
            DataDeserializer.UInt8ParserAsync,
            DataDeserializer.Int8ParserAsync,
            DataDeserializer.Char8ParserAsync,
            DataDeserializer.LocalResourceParser8Async,
            DataDeserializer.ResourceParser8Async,
        },
        new AsyncParser[]{
            DataDeserializer.UInt16ParserAsync,
            DataDeserializer.Int16ParserAsync,
            DataDeserializer.Char16ParserAsync,
            DataDeserializer.LocalResourceParser16Async,
            DataDeserializer.ResourceParser16Async,
        },
        new AsyncParser[]{
            DataDeserializer.UInt32ParserAsync,
            DataDeserializer.Int32ParserAsync,
            DataDeserializer.Float32ParserAsync,
            DataDeserializer.LocalResourceParser32Async,
            DataDeserializer.ResourceParser32Async,
        },
        new AsyncParser[]{
            DataDeserializer.UInt64ParserAsync,
            DataDeserializer.Int64ParserAsync,
            DataDeserializer.Float64ParserAsync,
            DataDeserializer.DateTimeParserAsync,
        },
        new AsyncParser[]
        {
            DataDeserializer.UInt128ParserAsync, // uint 128
            DataDeserializer.Int128ParserAsync, // int 128
            DataDeserializer.Decimal128ParserAsync,
            DataDeserializer.UUIDParserAsync
        }
    };

    static AsyncParser[] DynamicAsyncParsers = new AsyncParser[]
    {
        DataDeserializer.RawDataParserAsync,
        DataDeserializer.StringParserAsync,
        DataDeserializer.ListParserAsync,
        DataDeserializer.ResourceListParserAsync,
        DataDeserializer.RecordListParserAsync,
        DataDeserializer.ResourceLinkParserAsync,
        DataDeserializer.MapParserAsync,
        // MapList (0x47) is reserved: no library composes one.
    };

    static AsyncParser[] TypedAsyncParsers = new AsyncParser[]
    {
        DataDeserializer.TypedParserAsync,
        DataDeserializer.TypeDefInfoParserAsync,
        DataDeserializer.TruParserAsync,
    };

    static AsyncParser[] ExtendedAsyncParsers = new AsyncParser[]
    {

    };

    static SyncParser[][] FixedParsers = new SyncParser[][]
{
        new SyncParser[]{
            DataDeserializer.NullParser,
            DataDeserializer.BooleanFalseParser,
            DataDeserializer.BooleanTrueParser,
            DataDeserializer.NotModifiedParser,
            DataDeserializer.InfinityParser,
        },
        new SyncParser[]{
            DataDeserializer.UInt8Parser,
            DataDeserializer.Int8Parser,
            DataDeserializer.Char8Parser,
            DataDeserializer.LocalResourceParser8,
            DataDeserializer.ResourceParser8,
        },
        new SyncParser[]{
            DataDeserializer.UInt16Parser,
            DataDeserializer.Int16Parser,
            DataDeserializer.Char16Parser,
            DataDeserializer.LocalResourceParser16,
            DataDeserializer.ResourceParser16,
        },
        new SyncParser[]{
            DataDeserializer.UInt32Parser,
            DataDeserializer.Int32Parser,
            DataDeserializer.Float32Parser,
            DataDeserializer.LocalResourceParser32,
            DataDeserializer.ResourceParser32,
        },
        new SyncParser[]{
            DataDeserializer.UInt64Parser,
            DataDeserializer.Int64Parser,
            DataDeserializer.Float64Parser,
            DataDeserializer.DateTimeParser,
        },
        new SyncParser[]
        {
            DataDeserializer.UInt128Parser, // uint 128
            DataDeserializer.Int128Parser, // int 128
            DataDeserializer.Decimal128Parser,
            DataDeserializer.UUIDParser
        }
};

    static SyncParser[] DynamicParsers = new SyncParser[]
    {
        DataDeserializer.RawDataParser,
        DataDeserializer.StringParser,
        DataDeserializer.ListParser,
        DataDeserializer.ResourceListParser,
        DataDeserializer.RecordListParser,
        DataDeserializer.ResourceLinkParser,
        DataDeserializer.MapParser,
        // MapList (0x47) is reserved: no library composes one.
    };

    static SyncParser[] TypedParsers = new SyncParser[]
    {
        DataDeserializer.TypedParser,
        DataDeserializer.TypeDefInfoParser,
        DataDeserializer.TruParser,
        //DataDeserializer.RecordParser,
        //DataDeserializer.TypedListParser,
        //DataDeserializer.TypedMapParser,
        //DataDeserializer.TupleParser,
        //DataDeserializer.EnumParser,
        //DataDeserializer.ConstantParser,
    };

    static SyncParser[] ExtendedParsers = new SyncParser[]
    {

    };

    /// <summary>
    /// Parse a value
    /// </summary>
    /// <param name="data">Bytes array</param>
    /// <param name="offset">Zero-indexed offset.</param>
    /// <param name="size">Output the number of bytes parsed</param>
    /// <param name="connection">EpConnection is required in case a structure in the array holds items at the other end.</param>
    /// <param name="dataType">DataType, in case the data is not prepended with DataType</param>
    /// <returns>Value</returns>
    public static AsyncReply<ParseResult<object>> ParseAsync(byte[] data, uint offset, EpConnection connection, uint[] requestSequence)
        => ParseAsync(data, offset, connection, requestSequence, 0);

    /// <summary>Parses a value that is inside <paramref name="depth"/> others.</summary>
    internal static AsyncReply<ParseResult<object>> ParseAsync(byte[] data, uint offset, EpConnection connection, uint[] requestSequence, int depth)
    {
        var rt = new AsyncReply<ParseResult<object>>();

        ParsedTdu.ParseAsync(data, offset, (uint)data.Length, connection).Then(tdu =>
        {
            if (tdu.Class == TduClass.Invalid)
                throw new NullReferenceException("DataType can't be parsed.");

            tdu.Depth = depth;
            object result;

            if (tdu.Class == TduClass.Fixed)
            {
                result = PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);

            }
            else if (tdu.Class == TduClass.Dynamic)
            {
                result = PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
            }
            else if (tdu.Class == TduClass.Typed)
            {
                result = PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
            }
            else // if (tt.Class == TDUClass.Extension)
            {
                result = PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
            }

            if (result is AsyncReply asyncReply)
            {
                asyncReply.Then(value =>
                {
                    rt.Trigger(new ParseResult<object>(value, (uint)tdu.TotalLength));
                }).Error(rt.TriggerError);
            }
            else
            {
                rt.Trigger(new ParseResult<object>(result, (uint)tdu.TotalLength));
            }
        }).Error(rt.TriggerError);

        return rt;

    }

    public static object ParseAsync(ParsedTdu tdu, EpConnection connection, uint[] requestSequence)
    {
        if (tdu.Class == TduClass.Invalid)
            throw new NullReferenceException("DataType can't be parsed.");

        if (tdu.Class == TduClass.Fixed)
        {
            return PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
        }
        else if (tdu.Class == TduClass.Dynamic)
        {
            return PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
        }
        else if (tdu.Class == TduClass.Typed)
        {
            return PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
        }
        else // if (tt.Class == TDUClass.Extension)
        {
            return PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
        }
    }

    public static object Parse(PlainTdu plainTdu, EpConnection connection, uint[] requestSequence)
    {
        var parsedTdu = ParsedTdu.Parse(plainTdu.Data, plainTdu.TduOffset, (uint)plainTdu.Ends, connection);

        if (parsedTdu is ParsedTdu tdu)
        {
            if (tdu.Class == TduClass.Invalid)
                throw new NullReferenceException("TDU can't be parsed.");

            if (tdu.Class == TduClass.Fixed)
            {
                return PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
            }
            else if (tdu.Class == TduClass.Dynamic)
            {
                return PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
            }
            else if (tdu.Class == TduClass.Typed)
            {
                return PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
            }
            else // if (tt.Class == TDUClass.Extension)
            {
                return PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
            }
        }
        else if (parsedTdu is AsyncReply<ParsedTdu> asyncReply)
        {
            var rt = new AsyncReply();
            asyncReply.Then(tdu =>
            {
                if (tdu.Class == TduClass.Invalid)
                    throw new NullReferenceException("TDU can't be parsed.");

                object result;

                if (tdu.Class == TduClass.Fixed)
                {
                    result = PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
                }
                else if (tdu.Class == TduClass.Dynamic)
                {
                    result = PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
                }
                else if (tdu.Class == TduClass.Typed)
                {
                    result = PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
                }
                else // if (tt.Class == TDUClass.Extension)
                {
                    result = PickAsyncParser(tdu, connection)(tdu, connection, requestSequence);
                }

                if (result is AsyncReply resultReply)
                {
                    resultReply.Then(rt.Trigger)
                               .Error(rt.TriggerError);
                }
                else
                {
                    rt.Trigger(result);
                }
            }).Error(rt.TriggerError);

            return rt;
        }

        throw new NotImplementedException();
    }

    public static object ParseSync(PlainTdu plainTdu, Warehouse warehouse)
    {
        var tdu = ParsedTdu.ParseSync(plainTdu.Data, plainTdu.TduOffset, plainTdu.Ends, warehouse);

        if (tdu.Class == TduClass.Invalid)
        {
            throw new Exception("Invalid TDU.");
        }
        else if (tdu.Class == TduClass.Fixed)
        {
            return PickParser(tdu, warehouse)(tdu, warehouse);
        }
        else if (tdu.Class == TduClass.Dynamic)
        {
            return PickParser(tdu, warehouse)(tdu, warehouse);
        }
        else if (tdu.Class == TduClass.Typed)
        {
            return PickParser(tdu, warehouse)(tdu, warehouse);
        }
        else // Extension
        {
            return PickParser(tdu, warehouse)(tdu, warehouse);
        }

    }

    public static object ParseSync(ParsedTdu tdu, Warehouse warehouse)
    {
        if (tdu.Class == TduClass.Fixed)
        {
            return PickParser(tdu, warehouse)(tdu, warehouse);
        }
        else if (tdu.Class == TduClass.Dynamic)
        {
            return PickParser(tdu, warehouse)(tdu, warehouse);
        }
        else if (tdu.Class == TduClass.Typed)
        {
            return PickParser(tdu, warehouse)(tdu, warehouse);
        }
        else // Extension
        {
            return PickParser(tdu, warehouse)(tdu, warehouse);
        }

    }


    /// <summary>
    /// Synchronously parses a single value from its IIP wire representation.
    /// </summary>
    /// <param name="data">Buffer containing the encoded value.</param>
    /// <param name="offset">Zero-based offset of the value within <paramref name="data"/>.</param>
    /// <param name="warehouse">Warehouse used to resolve typed structures (records, enums, ...).</param>
    /// <returns>A tuple of (number of bytes consumed, decoded value).</returns>
    public static (uint, object) ParseSync(byte[] data, uint offset, Warehouse warehouse)
        => ParseSync(data, offset, warehouse, 0);

    /// <summary>Parses a value that is inside <paramref name="depth"/> others.</summary>
    internal static (uint, object) ParseSync(byte[] data, uint offset, Warehouse warehouse, int depth)
    {
        var tdu = ParsedTdu.ParseSync(data, offset, (uint)data.Length, warehouse);

        if (tdu.Class == TduClass.Invalid)
            throw new NullReferenceException("DataType can't be parsed.");

        tdu.Depth = depth;

        if (tdu.Class == TduClass.Fixed)
        {
            return ((uint)tdu.TotalLength, PickParser(tdu, warehouse)(tdu, warehouse));
        }
        else if (tdu.Class == TduClass.Dynamic)
        {
            return ((uint)tdu.TotalLength, PickParser(tdu, warehouse)(tdu, warehouse));
        }
        else if (tdu.Class == TduClass.Typed)
        {
            return ((uint)tdu.TotalLength, PickParser(tdu, warehouse)(tdu, warehouse));
        }
        else
        {
            return ((uint)tdu.TotalLength, PickParser(tdu, warehouse)(tdu, warehouse));
        }
    }
    /// <summary>
    /// Check if a resource is local to a given connection.
    /// </summary>
    /// <param name="resource">Resource to check.</param>
    /// <param name="connection">EpConnection to check if the resource is local to it.</param>
    /// <returns>True, if the resource owner is the given connection, otherwise False.</returns>
    public static bool IsLocalResource(IResource resource, EpConnection connection)
    {
        if (resource == null)
            throw new NullReferenceException("Resource is null.");

        if (resource is EpResource)
            if (((EpResource)(resource)).ResourceConnection == connection)
                return true;

        return false;
    }

    public delegate Tdu Composer(object value, Warehouse warehouse, EpConnection connection);

    /// <summary>
    /// A composer whose Tdu may be deferred, the elements of its tensors not yet copied. What
    /// <see cref="Composers"/> holds is <see cref="ComposeSettled"/>, whose Tdu holds its bytes:
    /// a composer of the application may call it.
    /// </summary>
    sealed class DeferringComposer
    {
        internal readonly Composer Compose;

        internal DeferringComposer(Composer compose) => Compose = compose;

        internal Tdu ComposeSettled(object value, Warehouse warehouse, EpConnection connection)
            => Compose(value, warehouse, connection).Settled();
    }

    static Composer Settled(Composer compose) => new DeferringComposer(compose).ComposeSettled;

    public static Dictionary<Type, Composer> Composers = new Dictionary<Type, Composer>()
    {
        // Fixed
        [typeof(bool)] = DataSerializer.BoolComposer,
        [typeof(bool?)] = DataSerializer.BoolComposer,
        [typeof(NotModified)] = DataSerializer.NotModifiedComposer,
        [typeof(byte)] = DataSerializer.UInt8Composer,
        [typeof(byte?)] = DataSerializer.UInt8Composer,
        [typeof(sbyte)] = DataSerializer.Int8Composer,
        [typeof(sbyte?)] = DataSerializer.Int8Composer,
        [typeof(char)] = DataSerializer.Char16Composer,
        [typeof(char?)] = DataSerializer.Char16Composer,
        [typeof(short)] = DataSerializer.Int16Composer,
        [typeof(short?)] = DataSerializer.Int16Composer,
        [typeof(ushort)] = DataSerializer.UInt16Composer,
        [typeof(ushort?)] = DataSerializer.UInt16Composer,
        [typeof(int)] = DataSerializer.Int32Composer,
        [typeof(int?)] = DataSerializer.Int32Composer,
        [typeof(uint)] = DataSerializer.UInt32Composer,
        [typeof(uint?)] = DataSerializer.UInt32Composer,
        [typeof(float)] = DataSerializer.Float32Composer,
        [typeof(float?)] = DataSerializer.Float32Composer,
        [typeof(long)] = DataSerializer.Int64Composer,
        [typeof(long?)] = DataSerializer.Int64Composer,
        [typeof(ulong)] = DataSerializer.UInt64Composer,
        [typeof(ulong?)] = DataSerializer.UInt64Composer,
        [typeof(double)] = DataSerializer.Float64Composer,
        [typeof(double?)] = DataSerializer.Float64Composer,
        [typeof(DateTime)] = DataSerializer.DateTimeComposer,
        [typeof(DateTime?)] = DataSerializer.DateTimeComposer,
        [typeof(decimal)] = DataSerializer.Decimal128Composer,
        [typeof(decimal?)] = DataSerializer.Decimal128Composer,
        [typeof(byte[])] = DataSerializer.RawDataComposerFromArray,
        //[typeof(byte?[])] = DataSerializer.RawDataComposerFromArray,
        [typeof(List<byte>)] = DataSerializer.RawDataComposerFromList,
        //[typeof(List<byte?>)] = DataSerializer.RawDataComposerFromList,
        [typeof(string)] = DataSerializer.StringComposer,
        [typeof(ResourceLink)] = DataSerializer.ResourceLinkComposer,
        [typeof(Uuid)] = DataSerializer.UUIDComposer,
        // Special
        [typeof(object[])] = Settled(DataSerializer.ComposeList),
        [typeof(List<object>)] = Settled(DataSerializer.ComposeList),
        [typeof(VarList<object>)] = Settled(DataSerializer.ComposeList),
        [typeof(IResource[])] = Settled(DataSerializer.ComposeResourceList),
        [typeof(IResource?[])] = Settled(DataSerializer.ComposeResourceList),
        [typeof(List<IResource>)] = Settled(DataSerializer.ComposeResourceList),
        [typeof(List<IResource?>)] = Settled(DataSerializer.ComposeResourceList),
        [typeof(VarList<IResource>)] = Settled(DataSerializer.ComposeResourceList),
        [typeof(VarList<IResource?>)] = Settled(DataSerializer.ComposeResourceList),
        [typeof(IRecord[])] = Settled(DataSerializer.ComposeRecordList),
        [typeof(IRecord?[])] = Settled(DataSerializer.ComposeRecordList),
        [typeof(List<IRecord>)] = Settled(DataSerializer.ComposeRecordList),
        [typeof(List<IRecord?>)] = Settled(DataSerializer.ComposeRecordList),
        [typeof(VarList<IRecord>)] = Settled(DataSerializer.ComposeRecordList),
        [typeof(VarList<IRecord?>)] = Settled(DataSerializer.ComposeRecordList),
        [typeof(Map<object, object>)] = Settled(DataSerializer.ComposeMap),
        [typeof(Map<object?, object>)] = Settled(DataSerializer.ComposeMap),
        [typeof(Map<object, object?>)] = Settled(DataSerializer.ComposeMap),
        [typeof(Map<object?, object?>)] = Settled(DataSerializer.ComposeMap),
        [typeof(PropertyValue[])] = Settled(DataSerializer.ComposePropertyValueArray),
        // Sparse property delta for the reattach reply (index -> value/age/date).
        [typeof(Map<ushort, PropertyValue>)] = Settled(DataSerializer.ComposePropertyValueMap)
        // Typed
        // [typeof(bool[])] = (value, con) => DataSerializer.TypedListComposer((IEnumerable)value, typeof(bool), con),
        // [typeof(bool?[])] = (value, con) => (TransmissionDataUnitIdentifier.TypedList, new byte[] { (byte)value }),
        // [typeof(List<bool>)] = (value, con) => (TransmissionDataUnitIdentifier.TypedList, new byte[] { (byte)value }),
        // [typeof(List<bool?>)] = (value, con) => (TransmissionDataUnitIdentifier.TypedList, new byte[] { (byte)value }),

        // [typeof(byte?[])] = (value, con) => (TransmissionDataUnitIdentifier.TypedList, new byte[] { (byte)value }),
        // [typeof(List<bool?>)] = (value, con) => (TransmissionDataUnitIdentifier.TypedList, new byte[] { (byte)value }),

    };


    internal static Tdu
        ComposeInternal(object valueOrSource, Warehouse warehouse, EpConnection connection)
    {
        ParserGuard.EnsureCompositionStack();

        // Where a leased value may be (docs/tensor-arguments.md), the lease scope composes it.
        var leaseScope = Leases.CurrentScope;

        if (leaseScope != null)
            return Leases.ComposeInScope(leaseScope, valueOrSource, warehouse, connection);

        if (valueOrSource is LeaseRef)
            throw new InvalidOperationException(LeaseErrors.LeaseOutsideScope);

        return ComposeValue(valueOrSource, warehouse, connection);
    }

    /// <summary>
    /// Composes a value, the values inside it through <see cref="ComposeInternal"/>.
    /// </summary>
    internal static Tdu ComposeValue(object valueOrSource, Warehouse warehouse, EpConnection connection)
    {
        if (valueOrSource == null)
            return new Tdu(TduIdentifier.Null, null, 0, null, null);

        var type = valueOrSource.GetType();

        if (type.IsGenericType)
        {

            var genericType = type.GetGenericTypeDefinition();
            if (genericType == typeof(PropertyContext<>))
            {
                return ComposeProduced(((IPropertyContext)valueOrSource).GetValue(connection), warehouse, connection);
            }
            else if (genericType == typeof(Func<>))
            {
                var args = genericType.GetGenericArguments();
                if (args.Length == 2 && args[0] == typeof(EpConnection))
                {
                    //Func<EpConnection, EpConnection> a;
                    //a.Invoke()
                }
            }
        }

        if (valueOrSource is IUserType)
            return ComposeProduced(valueOrSource, warehouse, connection);

        return ComposePlain(valueOrSource, type, warehouse, connection);
    }

    /// <summary>
    /// Composes a value that code gave when asked. It may be a buffer used again for the next one,
    /// so the elements of its tensors are copied at once.
    /// </summary>
    static Tdu ComposeProduced(object value, Warehouse warehouse, EpConnection connection)
    {
        if (value is IUserType userType)
            value = userType.Get();

        if (value == null)
            return new Tdu(TduIdentifier.Null, null, 0, null, null);

        return ComposePlain(value, value.GetType(), warehouse, connection).Settled();
    }

    static Tdu ComposePlain(object valueOrSource, Type type, Warehouse warehouse, EpConnection connection)
    {
        if (valueOrSource is Tru)
        {
            return DataSerializer.TruComposer(valueOrSource, warehouse, connection);
        }
        else if (valueOrSource is Tensor)
        {
            return DataSerializer.ComposeTensor((Tensor)valueOrSource, connection);
        }
        else if (valueOrSource is RaggedTensor)
        {
            return DataSerializer.ComposeRagged((RaggedTensor)valueOrSource, connection);
        }
        else if (valueOrSource is TensorHead tensorHead)
        {
            return DataSerializer.TensorHeadComposer(tensorHead, connection);
        }
        else if (valueOrSource is LeasedComposite leasedComposite)
        {
            return Leases.ComposeComposite(leasedComposite, warehouse, connection);
        }
        else if (valueOrSource is WireField wireField)
        {
            // A field of a built-in record kept as a peer sent it: the bytes it arrived in.
            return new Tdu
            {
                Identifier = (TduIdentifier)wireField.Bytes[0],
                Class = (TduClass)(wireField.Bytes[0] >> 6),
                Composed = wireField.Bytes,
            };
        }
        else if (Tensor.IsRectangularArrayType(type))
        {
            // T[,] and T[,,] travel as tensors. The elements are copied once on the way; a
            // member that is sent often is better declared as Tensor<T>.
            return DataSerializer.ComposeTensor(Tensor.FromArray((Array)valueOrSource), connection);
        }
        else if (valueOrSource is Types.TypeDefInfo)
        {
            return DataSerializer.TypeDefComposer(valueOrSource, warehouse, connection);
        }
        else if (Composers.TryGetValue(type, out var composer))
        {
            // The containers of this library go into the value around them unwritten.
            return composer.Target is DeferringComposer container
                ? container.Compose(valueOrSource, warehouse, connection)
                : composer(valueOrSource, warehouse, connection);
        }
        else
        {
            if (Codec.ImplementsInterface(type, typeof(IResource)))
            {
                return DataSerializer.ResourceComposer(valueOrSource, warehouse, connection);
            }
            else if (Codec.ImplementsInterface(type, typeof(IRecord)))
            {
                return DataSerializer.ComposeRecord(valueOrSource, warehouse, connection);
            }
            else if (valueOrSource is IndexedStructure)
            {
                return DataSerializer.ComposeStructure(valueOrSource, warehouse, connection);
            }
            else if (type.IsGenericType)
            {
                var genericType = type.GetGenericTypeDefinition();
                if (genericType == typeof(List<>)
                    || genericType == typeof(VarList<>)
                    || genericType == typeof(IList<>))
                {
                    var args = type.GetGenericArguments();
                    //if (Composers.ContainsKey(args[0]))
                    //{
                    return DataSerializer.ComposeTypedList((IEnumerable)valueOrSource, args[0], warehouse, connection);
                    //}
                }
                else if (genericType == typeof(Map<,>))
                {
                    var args = type.GetGenericArguments();

                    return DataSerializer.ComposeTypedMap(valueOrSource, args[0], args[1], warehouse, connection);

                }
                else if (genericType == typeof(Dictionary<,>))
                {
                    var args = type.GetGenericArguments();

                    return DataSerializer.ComposeTypedDictionary(valueOrSource, args[0], args[1], warehouse, connection);

                }

                else if (genericType == typeof(ValueTuple<,>)
                      || genericType == typeof(ValueTuple<,,>)
                      || genericType == typeof(ValueTuple<,,,>)
                      || genericType == typeof(ValueTuple<,,,,>)
                      || genericType == typeof(ValueTuple<,,,,,>)
                      || genericType == typeof(ValueTuple<,,,,,,>)
                  )
                {
                    return DataSerializer.ComposeTuple(valueOrSource, warehouse, connection);
                }
            }
            else if (type.IsArray)
            {
                var elementType = type.GetElementType();

                //if (Composers.ContainsKey(elementType))
                //{
                return DataSerializer.ComposeTypedList((IEnumerable)valueOrSource, elementType, warehouse, connection);

                //}
            }
            else if (type.IsEnum)
            {
                return DataSerializer.EnumComposer(valueOrSource, warehouse, connection);
            }

        }

        return new Tdu(TduIdentifier.Null, null, 0, null, null);

    }


    /// <summary>
    /// Compose a variable
    /// </summary>
    /// <param name="value">Value to compose.</param>
    /// <param name="connection">EpConnection is required to check locality.</param>
    /// <param name="prependType">If True, prepend the DataType at the beginning of the output.</param>
    /// <returns>Array of bytes in the network byte order.</returns>
    /// <summary>
    /// Encodes a value to its self-describing IIP wire representation (a type-prefixed TDU).
    /// </summary>
    /// <param name="valueOrSource">The value to encode (may be null, which encodes as the Null TDU).</param>
    /// <param name="warehouse">Warehouse used to resolve type definitions for typed structures.</param>
    /// <param name="connection">Connection context, required when the value references remote resources; may be null for plain data.</param>
    /// <returns>The encoded bytes, including the leading type identifier.</returns>
    public static byte[] Compose(object valueOrSource, Warehouse warehouse, EpConnection connection)
    {
        var tdu = ComposeInternal(valueOrSource, warehouse, connection);
        // Refused before anything of its size is allocated.
        ParserGuard.EnsureRemotePacketSize(connection, (ulong)tdu.Length);
        return tdu.ToArray();
    }

    /// <summary>
    /// A packet: its header, the callback id of a request or a reply, and a value as
    /// <see cref="Compose"/> gives it, written once into the packet.
    /// </summary>
    internal static byte[] ComposePacket(byte header, uint? callbackId, object value, Warehouse warehouse, EpConnection connection)
    {
        var tdu = ComposeInternal(value, warehouse, connection);
        ParserGuard.EnsureRemotePacketSize(connection, (ulong)tdu.Length);
        return ToPacket(header, callbackId, tdu);
    }

    /// <summary>A packet around a composed value.</summary>
    internal static byte[] ToPacket(byte header, uint? callbackId, in Tdu value)
    {
        var packet = value.ToArray(callbackId.HasValue ? 5 : 1);
        packet[0] = header;

        if (callbackId.HasValue)
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(1), callbackId.Value);

        return packet;
    }

    /// <summary>
    /// Encodes a local indexed structure. This is equivalent to <see cref="Compose"/>, but
    /// makes the expected structure type explicit at call sites such as TypeDef and authentication.
    /// </summary>
    public static byte[] ComposeIndexedType<T>(T value, Warehouse warehouse, EpConnection connection)
        where T : IndexedStructure
        => Compose(value, warehouse, connection);

    /// <summary>
    /// Parses one indexed structure and returns both the consumed byte count and typed value.
    /// Unknown indexes are ignored and missing indexes retain their CLR defaults.
    /// </summary>
    public static (uint Size, T Value) ParseIndexedType<T>(byte[] data, uint offset, Warehouse warehouse)
        where T : IndexedStructure
    {
        var (size, value) = ParseSync(data, offset, warehouse);
        return (size, value is T typed ? typed : IndexedStructureCodec.FromMap<T>(value));
    }

    /// <summary>
    /// Parses an already framed TDU as an indexed structure.
    /// </summary>
    public static T ParseIndexedType<T>(PlainTdu tdu, Warehouse warehouse)
        where T : IndexedStructure
    {
        var value = ParseSync(tdu, warehouse);
        return value is T typed ? typed : IndexedStructureCodec.FromMap<T>(value);
    }

    /// <summary>
    /// Converts an indexed map already decoded by the codec to a typed structure without
    /// reparsing any wire data.
    /// </summary>
    public static T ParseIndexedType<T>(object indexedMap)
        where T : IndexedStructure
        => indexedMap is T typed ? typed : IndexedStructureCodec.FromMap<T>(indexedMap);

    public static bool IsAnonymous(Type type)
    {
        // Detect anonymous types
        var info = type.GetTypeInfo();
        var hasCompilerGeneratedAttribute = info.GetCustomAttributes(typeof(CompilerGeneratedAttribute), false).Count() > 0;
        var nameContainsAnonymousType = type.FullName.Contains("AnonymousType");
        return hasCompilerGeneratedAttribute && nameContainsAnonymousType;
    }


    public static Type? GetGenericType(Type type, Type ifaceType, int argument = 0)
    {
        if (ifaceType.IsAssignableFrom(type))
        {
            var col = type.GetInterfaces().Where(x => x.IsGenericType && x.GetGenericTypeDefinition() == ifaceType)
                                       .FirstOrDefault()?
                                       .GetGenericArguments()
                                       .FirstOrDefault() ?? null;

            return col;
        }
        else
            return null;
    }

    /// <summary>
    /// Check if a type implements an interface
    /// </summary>
    /// <param name="type">Sub-class type.</param>
    /// <param name="iface">Super-interface type.</param>
    /// <returns>True, if <paramref name="type"/> implements <paramref name="iface"/>.</returns>
    public static bool ImplementsInterface(Type type, Type iface)
    {
        while (type != null)
        {
            if (type == typeof(object))
                return false;

            if (type == iface)
                return true;

#if NETSTANDARD
            if (type.GetTypeInfo().GetInterfaces().Contains(iface))
                return true;

            type = type.GetTypeInfo().BaseType;
#else
                if (type.GetInterfaces().Contains(iface))
                    return true;
                type = type.BaseType;
#endif
        }

        return false;
    }

    public static bool InheritsClass(Type type, Type parent)
        => type.IsSubclassOf(parent);

    /// <summary>
    /// Check if a type inherits another type.
    /// </summary>
    /// <param name="childType">Child type.</param>
    /// <param name="parentType">Parent type.</param>
    /// <returns>True, if <paramref name="childType"/> inherits <paramref name="parentType"/>.</returns>
    private static bool HasParentType(Type childType, Type parentType)
    {
        while (childType != null)
        {
            if (childType == parentType)
                return true;
#if NETSTANDARD
            childType = childType.GetTypeInfo().BaseType;
#else
                childType = childType.BaseType;
#endif
        }

        return false;
    }
}
