using System;
using System.Collections.Generic;
using System.Text;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Resource;

public struct PropertyModificationInfo
{
    public readonly IResource Resource;
    public readonly PropertyDef PropertyDef;
    public string Name => PropertyDef.Name;
    public readonly ulong Age;
    public ulong Revision => Cursor.Revision;
    public readonly ResourceCursor Cursor;
    public readonly DateTime RecordedAt;
    public object Value;

    /// <summary>
    /// The part of the tensor that changed, when the modification is a region update; null for
    /// a whole-value modification. <see cref="Value"/> is the whole value in both cases, so a
    /// consumer that does not know regions stays correct.
    /// </summary>
    public readonly TensorRegion Region;

    /// <summary>
    /// The boxes a reattach wrote into the tensor at once (docs/tensor-reattach.md), for a
    /// consumer that redraws only what changed; null otherwise. <see cref="Region"/> is null then.
    /// </summary>
    public readonly IReadOnlyList<TensorRegion> Regions;

    /// <summary>
    /// Where the region is, also when its elements were not sent; null for a whole value.
    /// </summary>
    public readonly int[] RegionOffset;

    /// <summary>
    /// Set on a proxy when the node sent the tensor, or the region, without its elements
    /// (docs/tensor-large.md): the shape of what changed. The elements are read with
    /// <c>GetRegion</c> or <c>LoadTensor</c>.
    /// </summary>
    public readonly TensorHead Head;

    /// <summary>
    /// The age the property had before a region update: the revision the region builds on. A
    /// receiver applies the region only to a copy of that age. Zero for a whole-value
    /// modification, and for a property that was never modified before.
    /// </summary>
    public readonly ulong BaseAge;

    // One packet for every connection, when the value is a tensor or a region.
    internal readonly SharedPropertyPacket SharedPacket;

    public PropertyModificationInfo(
        IResource resource,
        PropertyDef propertyDef,
        object value,
        ResourceCursor cursor,
        DateTime recordedAt)
        : this(resource, propertyDef, value, cursor, recordedAt, null)
    {
    }

    public PropertyModificationInfo(
        IResource resource,
        PropertyDef propertyDef,
        object value,
        ResourceCursor cursor,
        DateTime recordedAt,
        TensorRegion region,
        ulong baseAge = 0,
        int[] regionOffset = null,
        IReadOnlyList<TensorRegion> regions = null,
        TensorHead head = null)
    {
        Resource = resource;
        PropertyDef = propertyDef;
        Cursor = cursor;
        Age = cursor.Revision;
        RecordedAt = recordedAt;
        Value = value;
        Region = region;
        Regions = regions;
        Head = head;
        RegionOffset = region != null ? region.OffsetArray : head != null ? regionOffset : null;
        BaseAge = RegionOffset != null ? baseAge : 0;
        SharedPacket = SharedPropertyPacket.For(
            resource, propertyDef, value, region, cursor, recordedAt, BaseAge, head, RegionOffset);
    }

    public PropertyModificationInfo(IResource resource, PropertyDef propertyDef, object value, ulong age)
        : this(resource, propertyDef, value, new ResourceCursor(Guid.Empty, age), DateTime.UtcNow)
    {
    }
    
}

