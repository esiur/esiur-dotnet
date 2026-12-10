/*
 
Copyright (c) 2017 Ahmed Kh. Zamil

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Esiur.Resource;

namespace Esiur.Protocol;
public class EpResourceQueueItem
{
    public enum DistributedResourceQueueItemType
    {
        Propery,
        Event,
        /// <summary>Something that has to happen in the order of the notifications.</summary>
        Action
    }

    public Action Action { get; }

    internal EpResourceQueueItem(Action action)
    {
        this.type = DistributedResourceQueueItemType.Action;
        Action = action;
    }

    DistributedResourceQueueItemType type;
    ushort index;
    object value;
    EpResource resource;
    ResourceCursor cursor;
    DateTime recordedAt;
    int[] regionOffset;
    ulong regionBase;

    public EpResourceQueueItem(
        EpResource resource,
        DistributedResourceQueueItemType type,
        object value,
        ushort index,
        ResourceCursor cursor,
        DateTime recordedAt,
        int[] regionOffset,
        ulong regionBase)
        : this(resource, type, value, index, cursor, recordedAt)
    {
        this.regionOffset = regionOffset;
        this.regionBase = regionBase;
    }

    public EpResourceQueueItem(
        EpResource resource,
        DistributedResourceQueueItemType type,
        object value,
        ushort index,
        ResourceCursor cursor,
        DateTime recordedAt)
    {
        this.resource = resource;
        this.index = index;
        this.type = type;
        this.value = value;
        this.cursor = cursor;
        this.recordedAt = recordedAt;
    }

    public EpResource Resource
    {
        get { return resource; }
    }
    public DistributedResourceQueueItemType Type
    {
        get { return type; }
    }

    public ushort Index
    {
        get { return index; }
    }

    public object Value
    {
        get { return value; }
    }

    /// <summary>
    /// Where the value goes in the property's tensor, when the item is a region update; null
    /// when the value is the whole property.
    /// </summary>
    public int[] RegionOffset => regionOffset;

    /// <summary>The age of the property a region update builds on.</summary>
    public ulong RegionBase => regionBase;

    public ResourceCursor Cursor => cursor;
    public DateTime RecordedAt => recordedAt;

    /// <summary>
    /// The parser's note: it decoded a well-known record in the value, which is then checked at
    /// any depth (docs/tensor-quantized.md, "Validation").
    /// </summary>
    internal bool WellKnown { get; set; }
}
