using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;

namespace Esiur.Resource;

/// <summary>
/// Implemented by a resource that wants to see a region write before it is applied
/// (docs/tensor-region-writes.md). The method runs inside the journal lock of the resource,
/// with the tensor as it is before the write. An exception refuses the write, and its message
/// is what the client receives. The region must not be kept.
/// </summary>
public interface IRegionWriteHandler
{
    void RegionWriting(PropertyDef property, TensorRegion region, EpConnection sender);
}
