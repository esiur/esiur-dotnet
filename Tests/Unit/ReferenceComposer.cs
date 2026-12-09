using System.Collections;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit;

/// <summary>
/// The containers composed as they were before nested tensors were written once (4.0.0-preview.1):
/// every item is composed to its own array, clipped, framed again and appended. It is slow and
/// plain, and <see cref="SeveralTensorsTests"/> holds the library to its bytes. Do not bring it up
/// to date with the library: it changes only when the wire does.
/// </summary>
internal static class ReferenceComposer
{
    sealed class Scope
    {
        public readonly List<uint> Ids = new();
    }

    [ThreadStatic]
    static Scope? scope;

    public static byte[] Compose(object? value, Warehouse warehouse) => Value(value, warehouse).Composed;

    public static byte[] ComposeCall(object?[] target, object arguments, Warehouse warehouse)
    {
        var items = target.Select(x => Value(x, warehouse)).ToList();

        scope = new Scope();
        uint[] leases;
        try
        {
            items.Add(arguments is Map<byte, object> indexed
                ? Value(indexed, warehouse)
                : List(((IEnumerable)arguments).Cast<object?>().Select(x => Value(x, warehouse)).ToList()));
            leases = scope.Ids.ToArray();
        }
        finally
        {
            scope = null;
        }

        items.Add(Value(leases.Length == 0 ? null : leases, warehouse));
        return List(items).Composed;
    }

    public static byte[] ComposeLeasedReply(object result, Warehouse warehouse)
    {
        scope = new Scope();
        Tdu tdu;
        uint[] leases;
        try
        {
            tdu = Value(result, warehouse);
            leases = scope.Ids.ToArray();
        }
        finally
        {
            scope = null;
        }

        return List(new[] { tdu, Value(leases, warehouse) }).Composed;
    }

    static Tdu List(IReadOnlyList<Tdu> items)
    {
        var rt = new List<byte>();
        Tdu? previous = null;

        foreach (var tdu in items)
        {
            if (previous != null && !tdu.Head && tdu.MatchType(previous.Value))
                rt.AddRange(Again(tdu, TduIdentifier.TypeContinuation));
            else
                rt.AddRange(tdu.Composed);

            previous = tdu.Head ? null : tdu;
        }

        return new Tdu(TduIdentifier.List, rt.ToArray(), (uint)rt.Count, null, null);
    }

    static byte[] Again(Tdu tdu, TduIdentifier identifier)
    {
        var content = tdu.Composed.Clip(tdu.ContentOffset, (uint)tdu.Composed.Length - tdu.ContentOffset);
        return new Tdu(identifier, content, (ulong)content.Length, null, null).Composed;
    }

    static Tdu Value(object? value, Warehouse warehouse)
    {
        if (value is IUserType user)
            value = user.Get();

        if (value == null)
            return new Tdu(TduIdentifier.Null, null, 0, null, null);

        var type = value.GetType();

        switch (value)
        {
            case LeaseRef lease:
                scope!.Ids.Add(lease.LeaseId);
                return DataSerializer.TensorHeadComposer(lease.Head, null);

            case Tensor tensor:
            {
                var content = new byte[tensor.ByteLength];
                tensor.CopyBytesTo(content);
                return new Tdu(TduIdentifier.Typed, content, (ulong)content.Length, TruTensor.ForValue(tensor), null);
            }

            case RaggedTensor ragged:
            {
                var content = new byte[ragged.ContentLength];
                ragged.WriteContent(content);
                return new Tdu(TduIdentifier.Typed, content, (ulong)content.Length, ragged.Descriptor, null);
            }

            case TensorHead head:
                return DataSerializer.TensorHeadComposer(head, null);

            case LeasedRecord record:
                return Members(record.Values, record.TypeDef.Properties.Select(x => x.ValueType).ToArray(),
                    new TruTypeDef(false, record.TypeDef), warehouse);

            case LeasedTuple tuple:
                return Members(tuple.Values, tuple.Types.ToArray(),
                    new TruComposite(LeasedTuple.IdentifierOf(tuple.Types.Count), false, tuple.Types.ToArray(), null), warehouse);
        }

        if (Tensor.IsRectangularArrayType(type))
            return Value(Tensor.FromArray((Array)value), warehouse);

        if (type == typeof(object[]) || type == typeof(List<object>))
            return Frame(TduIdentifier.List, Dynamic((IEnumerable)value, warehouse), null);

        if (type == typeof(IRecord[]) || type == typeof(List<IRecord>))
            return Frame(TduIdentifier.RecordList, Dynamic((IEnumerable)value, warehouse), null);

        if (value is Map<object, object> map && type == typeof(Map<object, object>))
        {
            var rt = new List<byte>();
            foreach (var el in map.Serialize())
                rt.AddRange(Value(el, warehouse).Composed);
            return new Tdu(TduIdentifier.Map, rt.ToArray(), (uint)rt.Count, null, null);
        }

        if (value is PropertyValue[] properties)
        {
            var rt = new List<byte>();
            foreach (var pv in properties)
            {
                rt.AddRange(Value(pv.Age, warehouse).Composed);
                rt.AddRange(Value(pv.Date, warehouse).Composed);
                rt.AddRange(Value(pv.Value, warehouse).Composed);
            }
            return new Tdu(TduIdentifier.RawData, rt.ToArray(), (uint)rt.Count, null, null);
        }

        if (value is Map<ushort, PropertyValue> delta)
        {
            var rt = new List<byte>();
            foreach (var kv in delta)
            {
                rt.AddRange(Value(kv.Key, warehouse).Composed);
                rt.AddRange(Value(kv.Value.Age, warehouse).Composed);
                rt.AddRange(Value(kv.Value.Date, warehouse).Composed);
                rt.AddRange(Value(kv.Value.Value, warehouse).Composed);
            }
            return new Tdu(TduIdentifier.RawData, rt.ToArray(), (uint)rt.Count, null, null);
        }

        if (Codec.Composers.TryGetValue(type, out var leaf))
            return leaf(value, warehouse, null);

        if (value is IRecord)
        {
            var tru = (TruTypeDef)Tru.FromType(type, warehouse);
            var wire = (value as QuantizedTensor)?.WireFields;
            var definitions = tru.TypeDef.Properties;
            return Members(definitions.Select((x, i) => wire != null ? wire[i] : x.PropertyInfo.GetValue(value)),
                definitions.Select(x => x.ValueType).ToArray(), tru, warehouse);
        }

        if (value is IndexedStructure structure)
        {
            var fields = IndexedStructureCodec.ToMap(structure);
            return MapOf(fields, fields.GetKeys(), fields.GetValues(), typeof(byte), typeof(object), warehouse);
        }

        if (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition();
            var arguments = type.GetGenericArguments();

            if (definition == typeof(List<>))
                return Typed((IEnumerable)value, arguments[0], warehouse);
            if (definition == typeof(Map<,>))
                return MapOf(value, ((IMap)value).GetKeys(), ((IMap)value).GetValues(), arguments[0], arguments[1], warehouse);
            if (definition == typeof(Dictionary<,>))
                return MapOf(value, ((IDictionary)value).Keys, ((IDictionary)value).Values, arguments[0], arguments[1], warehouse);

            // A tuple.
            var members = type.GetFields();
            var types = members.Select(x => Tru.FromType(x.FieldType, warehouse)).ToArray();
            return Members(members.Select(x => x.GetValue(value)), types,
                new TruComposite(LeasedTuple.IdentifierOf(types.Length), false, types, type), warehouse);
        }

        if (type.IsArray)
            return Typed((IEnumerable)value, type.GetElementType()!, warehouse);

        throw new NotSupportedException(type.FullName);
    }

    // A dynamic container, whose content the constructor of a Tdu copies.
    static Tdu Frame(TduIdentifier identifier, byte[] content, Tru? metadata) =>
        new(identifier, content, (uint)content.Length, metadata, null);

    static Tdu Members(IEnumerable<object?> values, Tru?[] declared, Tru descriptor, Warehouse warehouse)
    {
        var rt = new List<byte>();

        var i = 0;

        // Each field is composed before the next is read: a getter may reuse what it gives.
        foreach (var value in values)
        {
            var tdu = Value(value, warehouse);
            var tru = tdu.Head ? null : Tru.FromType(value?.GetType()!, warehouse);

            if (!tdu.Head && tdu.Class == TduClass.Typed && DataSerializer.DeclaredTypeDescribes(declared[i]!, tru!, tdu))
                rt.AddRange(Again(tdu, TduIdentifier.TypeOfTarget));
            else
                rt.AddRange(tdu.Composed);

            i++;
        }

        return Frame(TduIdentifier.Typed, rt.ToArray(), descriptor);
    }

    static Tdu Typed(IEnumerable value, Type elementType, Warehouse warehouse)
    {
        var tru = Tru.FromType(elementType, warehouse);
        if (tru == null)
            return Frame(TduIdentifier.List, Dynamic(value, warehouse), null);

        return Frame(TduIdentifier.Typed, Array(value, tru, warehouse),
            new TruComposite(TruIdentifier.TypedList, false, new[] { tru }, value.GetType()));
    }

    static Tdu MapOf(object value, IEnumerable keys, IEnumerable values, Type keyType, Type valueType, Warehouse warehouse)
    {
        var kt = Tru.FromType(keyType, warehouse);
        var vt = Tru.FromType(valueType, warehouse);
        var content = Frame(TduIdentifier.TypeOfTarget, Array(keys, kt, warehouse), null).Composed
            .Concat(Frame(TduIdentifier.TypeOfTarget, Array(values, vt, warehouse), null).Composed).ToArray();

        return Frame(TduIdentifier.Typed, content, new TruComposite(TruIdentifier.TypedMap, false, new[] { kt, vt }, value.GetType()));
    }

    internal static byte[] Array(IEnumerable value, Tru tru, Warehouse warehouse)
    {
        switch (tru.Identifier)
        {
            case TruIdentifier.Int16 or TruIdentifier.UInt16 or TruIdentifier.Int32 or TruIdentifier.UInt32
                or TruIdentifier.Int64 or TruIdentifier.UInt64:
            case TruIdentifier.Float32 or TruIdentifier.Float64 when !tru.Nullable:
                // Packed numbers: no items, so nothing that changed.
                return DataSerializer.TypedArrayComposer(value, tru, warehouse, null);
        }

        var rt = new List<byte>();
        Tdu? previous = null;

        foreach (var i in value)
        {
            var tdu = Value(i, warehouse);
            var current = tdu.Head || IndexedStructureCodec.ContainsStructure(i?.GetType()!)
                ? null
                : Tru.FromType(i?.GetType()!, warehouse);

            if (!tdu.Head && tdu.Class == TduClass.Typed && DataSerializer.DeclaredTypeDescribes(tru, current!, tdu))
                rt.AddRange(Again(tdu, TduIdentifier.TypeOfTarget));
            else if (previous != null && !tdu.Head && tdu.MatchType(previous.Value))
                rt.AddRange(Again(tdu, TduIdentifier.TypeContinuation));
            else
                rt.AddRange(tdu.Composed);

            previous = tdu.Head ? null : tdu;
        }

        return rt.ToArray();
    }

    internal static byte[] Dynamic(IEnumerable value, Warehouse warehouse)
    {
        // Each item is composed before the next is asked for: a source may reuse what it gives.
        var items = new List<Tdu>();
        foreach (var item in value)
            items.Add(Value(item, warehouse));

        return items.Count == 0 ? System.Array.Empty<byte>() : Contents(List(items));
    }

    static byte[] Contents(Tdu tdu) => tdu.Composed.Clip(tdu.ContentOffset, (uint)tdu.Composed.Length - tdu.ContentOffset);
}
