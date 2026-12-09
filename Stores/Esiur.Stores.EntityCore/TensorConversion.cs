using System;
using System.Linq;
using System.Runtime.InteropServices;
using Esiur.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Esiur.Stores.EntityCore;

/// <summary>
/// Keeps a <see cref="Tensor{T}"/> in a binary column as its stored form: the descriptor and the
/// elements in one value, the bytes <see cref="Tensor.Compose"/> gives
/// (docs/tensor-type.md, "Stores").
/// </summary>
public sealed class TensorConverter<T> : ValueConverter<Tensor<T>, byte[]> where T : unmanaged
{
    public TensorConverter()
        : base(tensor => tensor.Compose(), bytes => Read(bytes))
    {
    }

    static Tensor<T> Read(byte[] bytes)
    {
        var tensor = Tensor.Parse(bytes);

        return tensor as Tensor<T> ?? throw new InvalidCastException(
            $"The column holds {tensor} and the property is Tensor<{Tensor.GetElementIdentifier(typeof(T))}>; " +
            "the element type of a tensor is never converted.");
    }
}

/// <summary>
/// Compares tensors by shape and elements and snapshots them by copy. A tensor is changed in
/// place, so the comparison by reference a context makes without this would never see a change.
/// The cost is the context's: it keeps a copy of each tracked tensor and compares all of it
/// whenever it detects changes.
/// </summary>
public sealed class TensorComparer<T> : ValueComparer<Tensor<T>> where T : unmanaged
{
    public TensorComparer()
        : base((left, right) => AreEqual(left, right), tensor => HashOf(tensor), tensor => Copy(tensor))
    {
    }

    static bool AreEqual(Tensor<T> left, Tensor<T> right)
    {
        if (ReferenceEquals(left, right))
            return true;

        if (left == null || right == null)
            return false;

        // By bytes: a NaN equals itself and a negative zero is not a zero, which is what
        // "the stored value is the same" means.
        return left.Shape.SequenceEqual(right.Shape)
            && MemoryMarshal.AsBytes(left.Span).SequenceEqual(MemoryMarshal.AsBytes(right.Span));
    }

    static int HashOf(Tensor<T> tensor)
    {
        if (tensor == null)
            return 0;

        var hash = new HashCode();

        foreach (var size in tensor.Shape)
            hash.Add(size);

        hash.AddBytes(MemoryMarshal.AsBytes(tensor.Span));

        return hash.ToHashCode();
    }

    static Tensor<T> Copy(Tensor<T> tensor)
        => tensor == null ? null : new Tensor<T>(tensor.ToArray(), tensor.Shape.ToArray());
}

/// <summary>
/// Keeps a <see cref="RaggedTensor{T}"/> in a binary column as its stored form: the descriptor,
/// the offsets and the elements in one value, the bytes <see cref="RaggedTensor.Compose"/> gives
/// (docs/tensor-ragged.md, "Stored form").
/// </summary>
public sealed class RaggedTensorConverter<T> : ValueConverter<RaggedTensor<T>, byte[]> where T : unmanaged
{
    public RaggedTensorConverter()
        : base(tensor => tensor.Compose(), bytes => Read(bytes))
    {
    }

    static RaggedTensor<T> Read(byte[] bytes)
    {
        var tensor = RaggedTensor.Parse(bytes);

        return tensor as RaggedTensor<T> ?? throw new InvalidCastException(
            $"The column holds {tensor} and the property is RaggedTensor<{Tensor.GetElementIdentifier(typeof(T))}>; " +
            "the element type of a tensor is never converted.");
    }
}

/// <summary>
/// Compares ragged tensors by shape, offsets and elements and snapshots them by copy, as
/// <see cref="TensorComparer{T}"/> does for a tensor: the elements of a ragged tensor are changed
/// in place (a region of its values tensor), which a comparison by reference would never see.
/// </summary>
public sealed class RaggedTensorComparer<T> : ValueComparer<RaggedTensor<T>> where T : unmanaged
{
    public RaggedTensorComparer()
        : base((left, right) => AreEqual(left, right), tensor => HashOf(tensor), tensor => Copy(tensor))
    {
    }

    static bool AreEqual(RaggedTensor<T> left, RaggedTensor<T> right)
    {
        if (ReferenceEquals(left, right))
            return true;

        if (left == null || right == null)
            return false;

        if (!left.Shape.SequenceEqual(right.Shape) || left.Offsets.Length != right.Offsets.Length)
            return false;

        for (var i = 0; i < left.Offsets.Length; i++)
            if (!left.Offsets[i].AsSpan().SequenceEqual(right.Offsets[i]))
                return false;

        // By bytes, as for a tensor.
        return left.Values.Shape.SequenceEqual(right.Values.Shape)
            && MemoryMarshal.AsBytes(left.Values.Span).SequenceEqual(MemoryMarshal.AsBytes(right.Values.Span));
    }

    static int HashOf(RaggedTensor<T> tensor)
    {
        if (tensor == null)
            return 0;

        var hash = new HashCode();

        foreach (var size in tensor.Shape)
            hash.Add(size);

        foreach (var list in tensor.Offsets)
            hash.AddBytes(MemoryMarshal.AsBytes(list.AsSpan()));

        hash.AddBytes(MemoryMarshal.AsBytes(tensor.Values.Span));

        return hash.ToHashCode();
    }

    static RaggedTensor<T> Copy(RaggedTensor<T> tensor)
        => tensor == null ? null : (RaggedTensor<T>)tensor.Copy();
}

public static class EsiurTensorExtensions
{
    /// <summary>
    /// Maps every <see cref="Tensor{T}"/> and <see cref="RaggedTensor{T}"/> property of the model
    /// to a binary column. Call it from
    /// <c>DbContext.ConfigureConventions</c>: a tensor is a class, and a model that is not told
    /// it is a value takes it for an entity.
    /// </summary>
    public static ModelConfigurationBuilder UseEsiurTensors(this ModelConfigurationBuilder configurationBuilder)
    {
        if (configurationBuilder == null)
            throw new ArgumentNullException(nameof(configurationBuilder));

        foreach (var identifier in Enum.GetValues<TruIdentifier>())
        {
            if (!Tensor.IsElementType(identifier))
                continue;

            var element = Tensor.GetElementClrType(identifier);

            configurationBuilder
                .Properties(typeof(Tensor<>).MakeGenericType(element))
                .HaveConversion(
                    typeof(TensorConverter<>).MakeGenericType(element),
                    typeof(TensorComparer<>).MakeGenericType(element));

            configurationBuilder
                .Properties(typeof(RaggedTensor<>).MakeGenericType(element))
                .HaveConversion(
                    typeof(RaggedTensorConverter<>).MakeGenericType(element),
                    typeof(RaggedTensorComparer<>).MakeGenericType(element));
        }

        return configurationBuilder;
    }

    /// <summary>Maps one tensor property to a binary column.</summary>
    public static PropertyBuilder<Tensor<T>> HasTensorConversion<T>(this PropertyBuilder<Tensor<T>> propertyBuilder)
        where T : unmanaged
    {
        if (propertyBuilder == null)
            throw new ArgumentNullException(nameof(propertyBuilder));

        return propertyBuilder.HasConversion(new TensorConverter<T>(), new TensorComparer<T>());
    }

    /// <summary>Maps one ragged tensor property to a binary column.</summary>
    public static PropertyBuilder<RaggedTensor<T>> HasRaggedTensorConversion<T>(this PropertyBuilder<RaggedTensor<T>> propertyBuilder)
        where T : unmanaged
    {
        if (propertyBuilder == null)
            throw new ArgumentNullException(nameof(propertyBuilder));

        return propertyBuilder.HasConversion(new RaggedTensorConverter<T>(), new RaggedTensorComparer<T>());
    }
}
