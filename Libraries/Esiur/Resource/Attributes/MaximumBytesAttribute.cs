using System;

namespace Esiur.Resource
{
    /// <summary>
    /// Bounds the bytes of a leased tensor argument (docs/tensor-arguments.md, "Node", step 3): a
    /// head of more bytes than this is refused before any element is read, with Management
    /// <c>ParserLimitExceeded</c>. It applies to the argument itself, not to the fields of a record
    /// or the elements of a tuple that is the argument. 0 is no bound.
    /// <code>
    /// [Export]
    /// public float Sum([MaximumBytes(64 * 1024 * 1024)] Tensor&lt;float&gt; values) => ...;
    /// </code>
    /// The bound is this node's own; it is not part of the type definition.
    /// </summary>
    [AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false, Inherited = true)]
    public sealed class MaximumBytesAttribute : Attribute
    {
        /// <summary>The most bytes the argument may hold; 0 is no bound.</summary>
        public long Bytes { get; }

        public MaximumBytesAttribute(long bytes)
        {
            if (bytes < 0)
                throw new ArgumentOutOfRangeException(nameof(bytes), "A bound is 0 or more bytes.");

            Bytes = bytes;
        }
    }
}
