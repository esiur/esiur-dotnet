using Esiur.Data;
using System;
using System.Reflection;

namespace Esiur.Resource
{
    /// <summary>
    /// Declares the shape of a tensor or ragged tensor property, event argument, function
    /// parameter or return value. One size per dimension; a negative size leaves that dimension
    /// free, except <see cref="Ragged"/> (<c>int.MinValue</c>), which marks a ragged dimension of a
    /// <see cref="RaggedTensor{T}"/> member and is an error on any other. Without this attribute a
    /// <see cref="Tensor{T}"/> or <see cref="RaggedTensor{T}"/> member accepts any rank, and a
    /// rectangular array member (<c>T[,]</c>) accepts any sizes of its own rank.
    /// <code>
    /// [Export, TensorShape(-1, 768)] Tensor&lt;float&gt; embeddings;
    ///
    /// [Export]
    /// [return: TensorShape(768)]
    /// public Tensor&lt;float&gt; Embed(string text) => ...;
    ///
    /// [Export, TensorShape(-1, TensorShapeAttribute.Ragged, 768)] RaggedTensor&lt;float&gt; tokens;
    /// </code>
    /// The shape becomes part of the type definition, so a peer can validate values against it
    /// and the definition's signature changes when it changes.
    /// </summary>
    [AttributeUsage(
        AttributeTargets.Property |
        AttributeTargets.Field |
        AttributeTargets.Event |
        AttributeTargets.Parameter |
        AttributeTargets.ReturnValue,
        AllowMultiple = false,
        Inherited = true)]
    public sealed class TensorShapeAttribute : Attribute
    {
        /// <summary>
        /// The size that marks a ragged dimension (docs/tensor-ragged.md): <c>int.MinValue</c>,
        /// the same as <see cref="RaggedTensor.RaggedSize"/>. It is no longer a free size.
        /// </summary>
        public const int Ragged = RaggedTensor.RaggedSize;

        /// <summary>
        /// Size of each dimension; a negative value is a free dimension, except <see cref="Ragged"/>
        /// (<c>int.MinValue</c>), which marks a ragged one.
        /// </summary>
        public int[] Shape { get; }

        public TensorShapeAttribute(params int[] shape)
        {
            Shape = shape ?? Array.Empty<int>();
        }

        /// <summary>
        /// Narrows the descriptor derived from a member's CLR type by the shape declared on the
        /// member. Returns <paramref name="tru"/> unchanged when the member has no attribute.
        /// </summary>
        internal static Tru Apply(Tru tru, ICustomAttributeProvider member, string memberName)
        {
            if (member == null)
                return tru;

            var declared = member.GetCustomAttributes(typeof(TensorShapeAttribute), true);

            if (declared.Length == 0)
                return tru;

            var shape = ((TensorShapeAttribute)declared[0]).Shape;

            if (tru is TruRagged ragged)
            {
                try
                {
                    return TruRagged.Declare(ragged.ElementType, ragged.Nullable, shape);
                }
                catch (ArgumentException exception)
                {
                    throw new Exception($"TensorShapeAttribute on `{memberName}`: {exception.Message.Split(new[] { " (Parameter" }, StringSplitOptions.None)[0]}");
                }
            }

            if (!(tru is TruTensor tensor))
                throw new Exception(
                    $"TensorShapeAttribute on `{memberName}` requires a Tensor<T>, a RaggedTensor<T> or a rectangular array type.");

            if (Array.IndexOf(shape, Ragged) >= 0)
                throw new Exception(
                    $"TensorShapeAttribute on `{memberName}` marks a ragged dimension (TensorShapeAttribute.Ragged); " +
                    "a tensor has none. Declare a RaggedTensor<T>, or use -1 for a free size.");

            if (shape.Length > Tensor.MaximumRank)
                throw new Exception(
                    $"TensorShapeAttribute on `{memberName}` declares {shape.Length} dimensions; the maximum is {Tensor.MaximumRank}.");

            // A rectangular array fixes the rank by its CLR type; Tensor<T> leaves it free.
            if (!tensor.AnyRank && shape.Length != tensor.Rank)
                throw new Exception(
                    $"TensorShapeAttribute on `{memberName}` declares {shape.Length} dimensions; its type has {tensor.Rank}.");

            return TruTensor.Declare(tensor.ElementType, tensor.Nullable, shape);
        }
    }
}
