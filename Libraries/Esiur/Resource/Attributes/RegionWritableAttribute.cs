using System;

namespace Esiur.Resource
{
    /// <summary>
    /// Lets a client change a part of a tensor property by sending that part
    /// (docs/tensor-region-writes.md). A region write does not go through the property's setter,
    /// so it is refused unless the property carries this attribute. The property has to be
    /// writable by a client in the first place.
    /// </summary>
    [AttributeUsage(
        AttributeTargets.Property |
        AttributeTargets.Field,
        AllowMultiple = false,
        Inherited = true)]
    public sealed class RegionWritableAttribute : Attribute
    {

    }
}
