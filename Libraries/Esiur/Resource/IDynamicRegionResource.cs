using Esiur.Core;
using Esiur.Data;

namespace Esiur.Resource;

/// <summary>
/// The region operations of a dynamic resource (docs/tensor-region-writes.md and
/// docs/tensor-large.md). A dynamic resource that does not implement it refuses region writes,
/// and its tensors are read only from the value it serializes.
/// </summary>
public interface IDynamicRegionResource : IDynamicResource
{
    /// <summary>Writes a region and answers with the revision the write was given.</summary>
    AsyncReply<ulong> SetResourcePropertyRegionAsync(ushort index, TensorRegion region, ulong? baseAge);

    /// <summary>
    /// Reads a region of a tensor this resource does not hold. The reply has to be triggered in
    /// the order in which the resource applies the modifications it receives.
    /// </summary>
    AsyncReply<TensorRegionRead> GetResourcePropertyRegionAsync(ushort index, int[] offset, int[] size);
}

/// <summary>A region and the age its property had when the elements were read.</summary>
public sealed class TensorRegionRead
{
    public ulong Age { get; }
    public Tensor Value { get; }

    public TensorRegionRead(ulong age, Tensor value)
    {
        Age = age;
        Value = value;
    }
}
