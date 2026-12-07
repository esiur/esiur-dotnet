using System;
using Esiur.Data;
using Esiur.Data.Types;

namespace Esiur.Resource;

/// <summary>
/// Optional store capability: a store that can do better with a change to part of a tensor than
/// write the whole tensor again (docs/tensor-type.md, "Stores").
/// </summary>
public interface IRegionStore
{
    /// <summary>
    /// Called in place of <see cref="IStore.Modify"/> when part of a tensor property was changed
    /// and published with <c>Instance.ModifiedRegion</c>. It is called inside the instance's
    /// journal lock, like <see cref="IStore.Modify"/>.
    /// </summary>
    /// <param name="region">The part that changed. Its elements are a copy and stay as they are.</param>
    /// <param name="whole">
    /// The whole value after the change: the live tensor or rectangular array, valid only during
    /// the call.
    /// </param>
    /// <param name="age">The revision the update took.</param>
    bool ModifyRegion(
        IResource resource,
        PropertyDef propertyDef,
        TensorRegion region,
        object whole,
        ulong? age,
        DateTime? dateTime);
}
