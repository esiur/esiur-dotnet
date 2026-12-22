using System;
using System.Collections.Concurrent;
using Esiur.Resource;

#nullable enable

namespace Esiur.Data;

/// <summary>
/// The closed generic and array types made for the type metadata of received values.
/// The runtime keeps every such type for the life of the process, and a peer chooses the
/// metadata, so the number made for peers is bounded: past
/// <see cref="ParserConfiguration.MaximumWireTypes"/> a shape that was not seen before is
/// refused. The types of this node's own definitions are known beforehand and are not counted.
/// </summary>
internal static class WireTypes
{
    readonly struct Key : IEquatable<Key>
    {
        readonly Type? definition;
        readonly Type[] arguments;

        public Key(Type? definition, Type[] arguments)
        {
            this.definition = definition;
            this.arguments = arguments;
        }

        public bool Equals(Key other)
        {
            if (!ReferenceEquals(definition, other.definition) || arguments.Length != other.arguments.Length)
                return false;
            for (var i = 0; i < arguments.Length; i++)
                if (!ReferenceEquals(arguments[i], other.arguments[i]))
                    return false;
            return true;
        }

        public override bool Equals(object? obj) => obj is Key other && Equals(other);

        public override int GetHashCode()
        {
            var hash = definition?.GetHashCode() ?? 17;
            foreach (var argument in arguments)
                hash = unchecked(hash * 31 + (argument?.GetHashCode() ?? 0));
            return hash;
        }
    }

    static readonly ConcurrentDictionary<Key, Type> types = new ConcurrentDictionary<Key, Type>();
    static int made;

    /// <summary>How many types were made for received metadata, for diagnostics and tests.</summary>
    internal static int Made => System.Threading.Volatile.Read(ref made);

    /// <summary>The closed type of <paramref name="definition"/> over <paramref name="arguments"/>.</summary>
    public static Type MakeGeneric(Type definition, Type[] arguments, Warehouse? warehouse)
    {
        var key = new Key(definition, (Type[])arguments.Clone());
        return types.TryGetValue(key, out var type)
            ? type
            : Add(key, warehouse, () => definition.MakeGenericType(arguments));
    }

    /// <summary>The array type of <paramref name="element"/>.</summary>
    public static Type MakeArray(Type element, Warehouse? warehouse)
    {
        var key = new Key(null, new[] { element });
        return types.TryGetValue(key, out var type)
            ? type
            : Add(key, warehouse, () => element.MakeArrayType());
    }

    /// <summary>
    /// Notes a type of this node's own definitions, and those it is made of, so that receiving
    /// its metadata does not count.
    /// </summary>
    public static void Know(Type? type)
    {
        if (type == null)
            return;

        if (type.IsArray && type.GetArrayRank() == 1 && type.GetElementType() is Type element)
        {
            types.TryAdd(new Key(null, new[] { element }), type);
            Know(element);
        }
        else if (type.IsConstructedGenericType)
        {
            var arguments = type.GetGenericArguments();
            types.TryAdd(new Key(type.GetGenericTypeDefinition(), arguments), type);
            foreach (var argument in arguments)
                Know(argument);
        }
    }

    static Type Add(Key key, Warehouse? warehouse, Func<Type> make)
    {
        var limit = warehouse?.Configuration.Parser.MaximumWireTypes
                    ?? ParserConfiguration.DefaultMaximumWireTypes;

        if (limit > 0 && System.Threading.Volatile.Read(ref made) >= limit)
            throw new ParserLimitException(
                $"The type metadata names a shape that was not seen before, and {limit} were already made for received values.");

        var type = make();
        if (types.TryAdd(key, type))
            System.Threading.Interlocked.Increment(ref made);
        return type;
    }
}
