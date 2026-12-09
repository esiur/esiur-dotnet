#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;

namespace Esiur.Data;

/// <summary>
/// The conversions <see cref="RuntimeCaster"/> makes to and from tensors (docs/tensor-type.md,
/// "Tooling"):
/// <list type="number">
/// <item>The element type is never converted.</item>
/// <item>A list of numbers becomes a rank-1 tensor, with the scalar rules per element.</item>
/// <item>A rank-1 tensor becomes a list of the same element type.</item>
/// <item>Nothing else converts: no change of rank, no flattening.</item>
/// </list>
/// A rectangular array (<c>T[,]</c>) is a tensor in CLR clothing, so it converts to and from a
/// tensor of the same element type and rank.
/// <para>
/// A ragged tensor (docs/tensor-ragged.md, "Casting") takes rule 2r: a list becomes the ragged
/// value of a declared ragged tensor, which needs the declaration to say which dimensions are
/// ragged (<see cref="ConformToDeclared"/>). A dense tensor is not a ragged value, a ragged value
/// is not a tensor, and a ragged value converts to no list.
/// </para>
/// </summary>
internal static class TensorCaster
{
    /// <summary>
    /// Handles a conversion that has a tensor or a rectangular array on either side. Returns
    /// false when neither side is one; throws <see cref="InvalidCastException"/> when one is and
    /// the rules above do not allow the conversion.
    /// </summary>
    internal static bool TryConvert(object value, Type toType, RuntimeCastOptions options, out object? result)
    {
        result = null;

        if (TryConvertRagged(value, toType, out result))
            return true;

        var fromType = value.GetType();
        var tensor = value as Tensor;
        var fromRectangular = tensor == null && Tensor.IsRectangularArrayType(fromType);

        var toTensorElement = GetTensorElement(toType);
        var toRectangular = toTensorElement == null && Tensor.IsRectangularArrayType(toType);

        if (tensor == null && !fromRectangular && toTensorElement == null && !toRectangular)
            return false;

        // Text and untyped targets are not conversions of the elements.
        if (toType == typeof(string))
            return false;

        if (tensor != null)
        {
            if (toTensorElement != null)
            {
                // Same element type would have been assignable, so this is rule 1.
                throw ElementMismatch(tensor.ToString(), $"Tensor<{toTensorElement}>");
            }

            if (toRectangular)
            {
                RequireElement(tensor, toType.GetElementType()!, toType);

                if (tensor.Rank != toType.GetArrayRank())
                    throw new InvalidCastException(
                        $"Cannot convert {tensor} to {Describe(toType)}: the rank of a tensor is never changed.");

                result = tensor.ToRectangularArray();
                return true;
            }

            var listElement = GetListElement(toType);

            if (listElement != null)
            {
                // Rule 3. A list of another element type, nullable ones included, is rule 1.
                RequireElement(tensor, listElement, toType);

                if (tensor.Rank != 1)
                    throw new InvalidCastException(
                        $"Cannot convert {tensor} to {Describe(toType)}: only a tensor of rank 1 converts to a list.");

                var array = tensor.ToRectangularArray();
                result = toType.IsArray ? array : Activator.CreateInstance(toType, array);
                return true;
            }

            throw new InvalidCastException($"Cannot convert {tensor} to {Describe(toType)}.");
        }

        if (fromRectangular)
        {
            var array = (Array)value;
            var element = Tensor.GetElementIdentifier(fromType.GetElementType())!.Value;

            if (toTensorElement != null)
            {
                if (toTensorElement != element)
                    throw ElementMismatch(Describe(fromType), $"Tensor<{toTensorElement}>");

                result = Tensor.FromArray(array);
                return true;
            }

            // Another rectangular array type, or anything else: rules 1 and 4.
            throw new InvalidCastException($"Cannot convert {Describe(fromType)} to {Describe(toType)}.");
        }

        if (toTensorElement != null)
        {
            // Rule 2. Raw data is not a list of numbers, except as the bytes it already is.
            if (value is byte[] bytes)
            {
                if (toTensorElement != TruIdentifier.UInt8)
                    throw ElementMismatch("raw data", $"Tensor<{toTensorElement}>");

                result = new Tensor<byte>(bytes, bytes.Length);
                return true;
            }

            if (value is IList list)
            {
                result = FromList(list, toTensorElement.Value, options);
                return true;
            }

            throw new InvalidCastException($"Cannot convert {Describe(fromType)} to Tensor<{toTensorElement}>.");
        }

        // A list where a rectangular array is declared would be a change of rank.
        throw new InvalidCastException(
            $"Cannot convert {Describe(fromType)} to {Describe(toType)}: the rank of a tensor is never changed.");
    }

    /// <summary>
    /// Gives a value that is about to be sent the form its declaration has on the wire, by rules
    /// 2 and 3: a list of numbers becomes the rank-1 tensor of the declared element type, and a
    /// rank-1 tensor becomes a list where a list of its element type is declared. Anything else
    /// is returned as it is, for the shape check and the receiver to judge. Doing this on the
    /// sending side keeps the rules independent of what the receiving library converts.
    /// Throws <see cref="InvalidCastException"/> when an item of a list does not convert.
    /// </summary>
    internal static object? ConformToDeclared(Tru? declared, object? value)
    {
        if (value == null || declared == null)
            return value;

        if (declared is TruRagged ragged)
        {
            // Rule 2r: a list becomes the ragged value of the declaration. A ragged value, and a
            // dense tensor (rule 4), a rectangular array among them, are left for the shape check.
            if (value is RaggedTensor || value is Tensor || value is Array { Rank: > 1 } || value is string || !(value is IList list))
                return value;

            try
            {
                return RaggedTensor.FromList(ragged, list);
            }
            catch (RaggedListException exception)
            {
                throw new InvalidCastException(
                    $"Cannot convert a list to {TruRagged.DeclaredText(ragged)}: {exception.Message}.", exception);
            }
        }

        // A ragged value converts to no list (docs/tensor-ragged.md, "Casting", decision 8).
        if (value is RaggedTensor raggedValue && declared is TruComposite { Identifier: TruIdentifier.TypedList })
            throw new InvalidCastException(
                $"Cannot convert {raggedValue} to {TruRagged.DeclaredText(declared)}: a ragged value converts to no list.");

        if (declared is TruTensor declaration)
        {
            // Tensors and rectangular arrays are composed as tensors already.
            if (value is Tensor || Tensor.IsRectangularArrayType(value.GetType()))
                return value;

            if (value is byte[] bytes)
                return declaration.ElementType == TruIdentifier.UInt8 ? new Tensor<byte>(bytes, bytes.Length) : value;

            return value is IList list
                ? FromList(list, declaration.ElementType, RuntimeCastOptions.Default)
                : value;
        }

        if (value is Tensor tensor
            && tensor.Rank == 1
            && declared is TruComposite { Identifier: TruIdentifier.TypedList } listType
            && listType.SubTypes[0] is TruPrimitive { Nullable: false } element
            && element.Identifier == tensor.ElementType)
            return tensor.ToRectangularArray();

        return value;
    }

    /// <summary>Whether a type is a tensor, a ragged tensor or a rectangular array of a tensor element type.</summary>
    internal static bool Involves(Type type)
        => typeof(Tensor).IsAssignableFrom(type)
           || typeof(RaggedTensor).IsAssignableFrom(type)
           || Tensor.IsRectangularArrayType(type);

    /// <summary>
    /// The conversions with a ragged tensor on either side: none, but to the same type. A list
    /// becomes a ragged value only against a declaration, which says which dimensions are ragged
    /// (<see cref="ConformToDeclared"/>); a CLR type does not.
    /// </summary>
    static bool TryConvertRagged(object value, Type toType, out object? result)
    {
        result = null;

        var toRagged = toType == typeof(RaggedTensor)
                       || (toType.IsGenericType && toType.GetGenericTypeDefinition() == typeof(RaggedTensor<>));

        if (value is RaggedTensor ragged)
        {
            if (toType == typeof(string) || toType == typeof(object))
                return false;

            if (toRagged)
                throw ElementMismatch(ragged.ToString(), Describe(toType));

            if (GetListElement(toType) != null)
                throw new InvalidCastException(
                    $"Cannot convert {ragged} to {Describe(toType)}: a ragged value converts to no list.");

            throw new InvalidCastException($"Cannot convert {ragged} to {Describe(toType)}.");
        }

        if (!toRagged)
            return false;

        // Rule 4: a dense tensor is not a ragged value; a list needs the declaration.
        if (value is Tensor tensor)
            throw new InvalidCastException($"Cannot convert {tensor} to {Describe(toType)}: a tensor is not a ragged tensor.");

        throw new InvalidCastException(
            $"Cannot convert {Describe(value.GetType())} to {Describe(toType)} without its declared shape.");
    }

    static TruIdentifier? GetTensorElement(Type type)
        => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Tensor<>)
            ? Tensor.GetElementIdentifier(type.GetGenericArguments()[0])
            : null;

    static Type? GetListElement(Type type)
    {
        if (type.IsArray)
            return type.GetArrayRank() == 1 ? type.GetElementType() : null;

        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)
            ? type.GetGenericArguments()[0]
            : null;
    }

    static void RequireElement(Tensor tensor, Type element, Type toType)
    {
        if (element != tensor.ElementClrType)
            throw ElementMismatch(tensor.ToString(), Describe(toType));
    }

    static InvalidCastException ElementMismatch(string? from, string to)
        => new InvalidCastException(
            $"Cannot convert {from} to {to}: the element type of a tensor is never converted.");

    static string Describe(Type type)
    {
        if (type.IsArray)
        {
            var element = Tensor.GetElementIdentifier(type.GetElementType());
            var name = element?.ToString() ?? type.GetElementType()!.Name;

            return type.GetArrayRank() == 1
                ? $"a list of {name}"
                : $"{name}[{new string(',', type.GetArrayRank() - 1)}]";
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            var argument = type.GetGenericArguments()[0];
            return $"a list of {Tensor.GetElementIdentifier(argument)?.ToString() ?? argument.Name}";
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(RaggedTensor<>))
            return $"Ragged<{Tensor.GetElementIdentifier(type.GetGenericArguments()[0])}>";

        return type.Name;
    }

    static Tensor FromList(IList list, TruIdentifier element, RuntimeCastOptions options) => element switch
    {
        TruIdentifier.Bool => Build<bool>(list, options),
        TruIdentifier.UInt8 => Build<byte>(list, options),
        TruIdentifier.Int8 => Build<sbyte>(list, options),
        TruIdentifier.UInt16 => Build<ushort>(list, options),
        TruIdentifier.Int16 => Build<short>(list, options),
        TruIdentifier.UInt32 => Build<uint>(list, options),
        TruIdentifier.Int32 => Build<int>(list, options),
        TruIdentifier.Float32 => Build<float>(list, options),
        TruIdentifier.UInt64 => Build<ulong>(list, options),
        TruIdentifier.Int64 => Build<long>(list, options),
        TruIdentifier.Float64 => Build<double>(list, options),
        TruIdentifier.Float16 => Build<Float16>(list, options),
        TruIdentifier.BFloat16 => Build<BFloat16>(list, options),
        TruIdentifier.Float8E4M3 => Build<Float8E4M3>(list, options),
        TruIdentifier.Float8E5M2 => Build<Float8E5M2>(list, options),
        _ => throw new InvalidCastException($"{element} is not a tensor element type."),
    };

    static Tensor<T> Build<T>(IList list, RuntimeCastOptions options) where T : unmanaged
    {
        // An array of the element type is wrapped, as the Tensor<T> constructor does.
        if (list is T[] same)
            return new Tensor<T>(same, same.Length);

        var data = new T[list.Count];

        for (var i = 0; i < data.Length; i++)
        {
            var item = list[i];

            if (item is T typed)
            {
                data[i] = typed;
                continue;
            }

            if (item == null)
                throw new InvalidCastException(
                    $"Cannot convert a list to Tensor<{Tensor.GetElementIdentifier(typeof(T))}>: item {i} is null.");

            try
            {
                data[i] = (T)ConvertElement(item, typeof(T), options);
            }
            catch (Exception ex)
            {
                throw new InvalidCastException(
                    $"Cannot convert a list to Tensor<{Tensor.GetElementIdentifier(typeof(T))}>: " +
                    $"item {i} ({item.GetType().Name}) does not convert. {ex.Message}", ex);
            }
        }

        return new Tensor<T>(data, data.Length);
    }

    internal static object ConvertElement(object item, Type elementType, RuntimeCastOptions options)
    {
        // Float16, BFloat16 and the FP8 types are not among the caster's numeric types: an item of
        // one is widened to float first (exactly), and such a target goes through double. An FP8
        // target is narrowed by the default rule of docs/tensor-quantized.md ("Narrowing"):
        // rounded once from the double, an overflow becoming NaN (E4M3) or an infinity (E5M2).
        if (item is Float16 half)
            item = (float)half;
        else if (item is BFloat16 brain)
            item = (float)brain;
        else if (item is Float8E4M3 e4m3)
            item = (float)e4m3;
        else if (item is Float8E5M2 e5m2)
            item = (float)e5m2;

        if (elementType == typeof(Float16))
            return (Float16)(double)RuntimeCaster.Cast(item, typeof(double), options)!;

        if (elementType == typeof(BFloat16))
            return (BFloat16)(double)RuntimeCaster.Cast(item, typeof(double), options)!;

        if (elementType == typeof(Float8E4M3))
            return (Float8E4M3)(double)RuntimeCaster.Cast(item, typeof(double), options)!;

        if (elementType == typeof(Float8E5M2))
            return (Float8E5M2)(double)RuntimeCaster.Cast(item, typeof(double), options)!;

        return RuntimeCaster.Cast(item, elementType, options)!;
    }
}
