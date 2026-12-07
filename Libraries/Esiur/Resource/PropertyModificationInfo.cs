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
        ulong baseAge = 0)
    {
        Resource = resource;
        PropertyDef = propertyDef;
        Cursor = cursor;
        Age = cursor.Revision;
        RecordedAt = recordedAt;
        Value = value;
        Region = region;
        BaseAge = region != null ? baseAge : 0;
        SharedPacket = SharedPropertyPacket.For(resource, propertyDef, value, region, cursor, recordedAt, BaseAge);
    }

    public PropertyModificationInfo(IResource resource, PropertyDef propertyDef, object value, ulong age)
        : this(resource, propertyDef, value, new ResourceCursor(Guid.Empty, age), DateTime.UtcNow)
    {
    }
    
}

