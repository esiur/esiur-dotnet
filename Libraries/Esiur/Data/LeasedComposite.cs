#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Data;

/// <summary>
/// A record or a tuple whose fields or elements may be leased (docs/tensor-arguments.md, "Where a
/// head is valid", positions 6 and 8): its type and its values, one of them or more a
/// <see cref="LeaseRef"/>.
/// <para>
/// A CLR record or value tuple has typed members, which cannot hold a lease; this holds the values
/// until a later layer replaces each lease with a loaded tensor or a handle
/// (<see cref="Materialize"/>). A reader returns one for a record or tuple in a position that
/// leases and holds a head; one without a head is returned as the record or tuple itself. A
/// composer is given one to write a record or tuple with leased members: its own type is written,
/// and each lease as its head, in the complete typed form.
/// </para>
/// </summary>
public abstract class LeasedComposite
{
    readonly object?[] values;

    private protected LeasedComposite(object?[] values)
    {
        this.values = values ?? throw new ArgumentNullException(nameof(values));
    }

    /// <summary>The values of the fields or elements, in declaration order.</summary>
    public IReadOnlyList<object?> Values => values;

    /// <summary>The leases among <see cref="Values"/>, in order.</summary>
    public IEnumerable<LeaseRef> Leases => values.OfType<LeaseRef>();

    /// <summary>
    /// The record or tuple with every lease replaced by what <paramref name="resolve"/> gives for
    /// it: the value a CLR type can hold.
    /// </summary>
    public object Materialize(Func<LeaseRef, object?> resolve)
    {
        if (resolve == null)
            throw new ArgumentNullException(nameof(resolve));

        var resolved = new object?[values.Length];

        for (var i = 0; i < values.Length; i++)
            resolved[i] = values[i] is LeaseRef lease ? resolve(lease) : values[i];

        return Create(resolved);
    }

    private protected abstract object Create(object?[] resolved);

    /// <summary>The same record or tuple type with <paramref name="values"/> as its members.</summary>
    internal abstract LeasedComposite With(object?[] values);

    /// <summary>The declared type of member <paramref name="index"/>.</summary>
    private protected abstract Tru? DeclaredType(int index);

    /// <summary>The descriptor of the record or tuple itself.</summary>
    private protected abstract Tru Descriptor(Warehouse warehouse);

    /// <summary>
    /// Composes the record or tuple as the general composer composes one: each member through
    /// <see cref="Codec.ComposeInternal"/>, a member the declaration describes written as
    /// <c>TypeOfTarget</c>. A lease is a head, written in full.
    /// </summary>
    internal Tdu Compose(Warehouse warehouse, EpConnection? connection)
    {
        var rt = new List<byte>(values.Length * 4);

        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var tdu = Codec.ComposeInternal(value!, warehouse, connection!);
            var valueTru = tdu.Head ? null : Tru.FromType(value?.GetType()!, warehouse);

            // A head is written in full, even where the declared member fixes every size.
            if (!tdu.Head && tdu.Class == TduClass.Typed
                && DataSerializer.DeclaredTypeDescribes(DeclaredType(i)!, valueTru!, tdu))
            {
                var length = (uint)tdu.Composed.Length - tdu.ContentOffset;
                tdu = new Tdu(TduIdentifier.TypeOfTarget,
                    tdu.Composed.Clip(tdu.ContentOffset, length), length, null, null);
            }

            rt.AddRange(tdu.Composed);
        }

        return new Tdu(TduIdentifier.Typed, rt.ToArray(), (uint)rt.Count, Descriptor(warehouse), connection);
    }
}

/// <summary>A record whose fields may be leased; see <see cref="LeasedComposite"/>.</summary>
public sealed class LeasedRecord : LeasedComposite
{
    /// <summary>The record type.</summary>
    public TypeDef TypeDef { get; }

    public LeasedRecord(TypeDef typeDef, params object?[] fields)
        : base(fields)
    {
        TypeDef = typeDef ?? throw new ArgumentNullException(nameof(typeDef));

        if (typeDef.Kind != TypeDefKind.Record)
            throw new ArgumentException($"{typeDef.Name} is not a record type.", nameof(typeDef));

        if (fields.Length != typeDef.Properties.Length)
            throw new ArgumentException(
                $"{typeDef.Name} has {typeDef.Properties.Length} fields; {fields.Length} values were given.",
                nameof(fields));
    }

    /// <summary>The value of the field named <paramref name="name"/>.</summary>
    public object? this[string name]
    {
        get
        {
            for (var i = 0; i < TypeDef.Properties.Length; i++)
                if (TypeDef.Properties[i].Name == name)
                    return Values[i];

            throw new KeyNotFoundException($"{TypeDef.Name} has no field {name}.");
        }
    }

    private protected override object Create(object?[] resolved)
        => DataDeserializer.CreateRecord(TypeDef, resolved!);

    internal override LeasedComposite With(object?[] values) => new LeasedRecord(TypeDef, values);

    private protected override Tru? DeclaredType(int index) => TypeDef.Properties[index].ValueType;

    private protected override Tru Descriptor(Warehouse warehouse) => new TruTypeDef(false, TypeDef);

    public override string ToString() => $"{TypeDef.Name} with {Leases.Count()} leased";
}

/// <summary>A tuple whose elements may be leased; see <see cref="LeasedComposite"/>.</summary>
public sealed class LeasedTuple : LeasedComposite
{
    readonly Tru[] types;

    /// <summary>The declared type of each element.</summary>
    public IReadOnlyList<Tru> Types => types;

    public LeasedTuple(Tru[] types, params object?[] elements)
        : base(elements)
    {
        this.types = types ?? throw new ArgumentNullException(nameof(types));

        if (types.Length < 2 || types.Length > 7)
            throw new ArgumentException("A tuple has 2 to 7 elements.", nameof(types));

        if (elements.Length != types.Length)
            throw new ArgumentException(
                $"The tuple declares {types.Length} elements; {elements.Length} values were given.",
                nameof(elements));
    }

    internal static TruIdentifier IdentifierOf(int count) => count switch
    {
        2 => TruIdentifier.Tuple2,
        3 => TruIdentifier.Tuple3,
        4 => TruIdentifier.Tuple4,
        5 => TruIdentifier.Tuple5,
        6 => TruIdentifier.Tuple6,
        7 => TruIdentifier.Tuple7,
        _ => throw new NotSupportedException("Tuples with more than 7 or less than 2 elements are not supported."),
    };

    // Each element is typed as declared, or as what replaced a lease when the declared type
    // cannot hold it (a handle in place of a tensor).
    private protected override object Create(object?[] resolved)
        => DataDeserializer.CreateTuple(
            resolved.Select((value, i) =>
            {
                var declared = types[i].RuntimeType ?? typeof(object);
                return value == null || declared.IsInstanceOfType(value) ? declared : value.GetType();
            }).ToArray(),
            resolved!);

    private protected override Tru? DeclaredType(int index) => types[index];

    internal override LeasedComposite With(object?[] values) => new LeasedTuple(types, values);

    private protected override Tru Descriptor(Warehouse warehouse)
        => new TruComposite(IdentifierOf(types.Length), false, types, null);

    public override string ToString() => $"Tuple{types.Length} with {Leases.Count()} leased";
}
