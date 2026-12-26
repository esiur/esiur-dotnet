using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

namespace Esiur.Data.Types;

public class EventDef : MemberDef
{

    public override string ToString()
    {
        return $"{Name}: {ArgumentType}";
    }

    public bool AutoDelivered { get; set; }

    // Compatibility for existing subscription paths while callers migrate to AutoDelivered.
    public bool Subscribable
    {
        get => !AutoDelivered;
        set => AutoDelivered = !value;
    }

    public bool Historical { get; set; }

    public OrderingControl OrderingControl { get; set; }

    public EventInfo EventInfo { get; set; }

    public Tru ArgumentType { get; set; }

    public static async AsyncReply<ParseResult<EventDef>> ParseAsync(
        byte[] data, uint offset, ushort index, bool inherited,
        EpConnection connection, ulong[] requestSequence)
    {
        var originalOffset = offset;
        var hasAnnotations = (data[offset] & 0x10) != 0;
        var subscribable = (data[offset++] & 0x08) != 0;
        var name = data.GetString(offset + 1, data[offset]);
        offset += (uint)data[offset] + 1;

        var argumentType = await Tru.ParseAsync(data, offset, connection, requestSequence);
        offset += argumentType.Size;

        Map<string, string> annotations = null;
        if (hasAnnotations)
        {
            var (size, value) = Codec.ParseSync(data, offset, null);
            annotations = value as Map<string, string>;
            offset += size;
        }

        return new ParseResult<EventDef>(new EventDef
        {
            Index = index,
            Name = name,
            Inherited = inherited,
            ArgumentType = argumentType.Value,
            Subscribable = subscribable,
            Annotations = annotations,
        }, offset - originalOffset);
    }

    

    //public static async AsyncReply<ParseResult<EventDef>> ParseAsync(byte[] data, uint offset, ushort index, bool inherited, EpConnection connection, ulong[] requestSequence)
    //{
    //    var oOffset = offset;

    //    var hasAnnotation = ((data[offset] & 0x10) == 0x10);
    //    var subscribable = ((data[offset++] & 0x8) == 0x8);

    //    var name = data.GetString(offset + 1, data[offset]);
    //    offset += (uint)data[offset] + 1;

    //    var argType = await Tru.ParseAsync(data, offset, connection, requestSequence);

    //    offset += argType.Size;

    //    // Annotation ?
    //    Map<string, string> annotations = null;

    //    if (hasAnnotation) 
    //    {
    //        var (len, anns) = Codec.ParseSync(data, offset, null);

    //        if (anns is Map<string, string> map)
    //            annotations = map;

    //        offset += len;
    //    }

    //    return new ParseResult<EventDef>(new EventDef()
    //    {
    //        Index = index,
    //        Name = name,
    //        Inherited = inherited,
    //        ArgumentType = argType.Value,
    //        AutoDelivered = !subscribable,
    //        Annotations = annotations
    //    }, offset - oOffset);
    //}

    //public byte[] Compose(EpConnection connection)
    //{
    //    var name = Name.ToBytes();

    //    var hdr = Inherited ? (byte)0x80 : (byte)0;

    //    if (Subscribable)
    //        hdr |= 0x8;

    //    if (Annotations != null)
    //    {
    //        var exp = Codec.Compose(Annotations, connection.Instance.Warehouse, connection); //(  DC.ToBytes(Annotation);
    //        hdr |= 0x50;
    //        return new BinaryList()
    //                .AddUInt8(hdr)
    //                .AddUInt8((byte)name.Length)
    //                .AddUInt8Array(name)
    //                .AddUInt8Array(ArgumentType.Compose(connection))
    //                .AddInt32(exp.Length)
    //                .AddUInt8Array(exp)
    //                .ToArray();
    //    }
    //    else
    //        hdr |= 0x40;

    //    return new BinaryList()
    //            .AddUInt8(hdr)
    //            .AddUInt8((byte)name.Length)
    //            .AddUInt8Array(name)
    //            .AddUInt8Array(ArgumentType.Compose(connection))
    //            .ToArray();
    //}


    public static EventDef MakeEventDef(Warehouse warehouse, Type type, EventInfo ei, ushort index, string name, TypeDef schema)
    {

        if (!ei.EventHandlerType.IsGenericType)
            throw new Exception($"Unsupported event handler type in event `{type.Name}.{ei.Name}`");

        if (ei.EventHandlerType.GetGenericTypeDefinition() != typeof(ResourceEventHandler<>)
            && ei.EventHandlerType.GetGenericTypeDefinition() != typeof(CustomResourceEventHandler<>))
            throw new Exception($"Unsupported event handler type in event `{type.Name}.{ei.Name}`");


        var argType = ei.EventHandlerType.GenericTypeArguments[0];
        // @TODO: need to check if the type is remote
        var evtType = Tru.FromType(argType, warehouse);

        if (evtType == null)
            throw new Exception($"Unsupported type `{argType}` in event `{type.Name}.{ei.Name}`");

        evtType = TensorShapeAttribute.Apply(evtType, ei, $"{type.Name}.{ei.Name}");
        // The cache's object is every definition's: the flags below are set on this one's own.
        evtType = evtType.Copy();

        var annotationAttrs = ei.GetCustomAttributes<AnnotationAttribute>(true);
        var autoDeliveryAttr = ei.GetCustomAttribute<AutoDeliveryAttribute>(true);
        var historicalAttr = ei.GetCustomAttribute<HistoricalAttribute>(true);
        var orderingAttr = ei.GetCustomAttribute<OrderingAttribute>(true);

        //evtType.Nullable =  new NullabilityInfoContext().Create(ei).ReadState is NullabilityState.Nullable;

        var nullableAttr = ei.GetCustomAttributes().FirstOrDefault(x => x.GetType().Name == "System.Runtime.CompilerServices.NullableAttribute");// .GetCustomAttribute<NullableAttribute>(true);
        var nullableContextAttr = ei.GetCustomAttributes().FirstOrDefault(x => x.GetType().Name == "System.Runtime.CompilerServices.NullableContextAttribute");// ei.GetCustomAttribute<NullableContextAttribute>(true);


        var nullableAttrFlags = (nullableAttr?.GetType().GetField("NullableFlags")?.GetValue(nullableAttr) as byte[] ?? new byte[0]).ToList();
        var nullableContextAttrFlag = (byte)(nullableContextAttr?.GetType().GetField("Flag")?.GetValue(nullableContextAttr) ?? (byte)0);

        //var flags = nullableAttr?.Flags?.ToList() ?? new List<byte>();
        //var flags = ((byte[])nullableAttr?.NullableFlags ?? new byte[0]).ToList();

        // skip the eventHandler class
        if (nullableAttrFlags.Count > 1)
            nullableAttrFlags = nullableAttrFlags.Skip(1).ToList();

        if (nullableContextAttrFlag == 2)
        {
            if (nullableAttrFlags.Count == 1)
                evtType.SetNotNull(nullableAttrFlags.FirstOrDefault());
            else
                evtType.SetNotNull(nullableAttrFlags);
        }
        else
        {
            if (nullableAttrFlags.Count == 1)
                evtType.SetNull(nullableAttrFlags.FirstOrDefault());
            else
                evtType.SetNull(nullableAttrFlags);
        }

        Map<string, string> annotations = null;

        if (annotationAttrs != null && annotationAttrs.Count() > 0)
        {
            annotations = new Map<string, string>();
            foreach (var attr in annotationAttrs)
                annotations.Add(attr.Key, attr.Value);
        }


        return DefinitionAttributeReader.Apply(ei, new EventDef()
        {
            Definition = schema,
            Name = name,
            ArgumentType = evtType,
            Index = index,
            Inherited = ei.DeclaringType != type,
            Annotations = annotations,
            EventInfo = ei,
            MemberPolicyAttributes = Attribute.GetCustomAttributes(ei, true),
            AutoDelivered = autoDeliveryAttr != null,
            Historical = historicalAttr != null,
            OrderingControl = orderingAttr?.Control ?? OrderingControl.Strict,
        });
    }

}
