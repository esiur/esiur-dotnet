#nullable enable
using System;
using System.Collections.Generic;

namespace Esiur.Resource;

/// <summary>
/// Where a tensor property changed since its last whole-value modification
/// (docs/tensor-reattach.md, "The change log"): boxes and the revision of each, and no elements.
/// A reattach uses it to answer a proxy with the elements that changed since the age of its copy.
/// The log may be coarse: a box that is too large or too new only makes a proxy receive
/// elements it already holds.
/// </summary>
public sealed class RegionLog
{
    public readonly struct Entry
    {
        public readonly ulong Revision;
        public readonly int[] Offset;
        public readonly int[] Size;

        public Entry(ulong revision, int[] offset, int[] size)
        {
            Revision = revision;
            Offset = offset;
            Size = size;
        }
    }

    readonly List<Entry> entries = new();

    /// <summary>The revision from which the log is complete.</summary>
    public ulong Floor { get; }

    /// <summary>The boxes, oldest first.</summary>
    public IReadOnlyList<Entry> Entries => entries;

    public RegionLog(ulong floor)
    {
        Floor = floor;
    }

    /// <summary>
    /// Records a region update. A box inside the new one is dropped; a box that contains the
    /// new one is kept in its place with the new revision. Above <paramref name="maximum"/>
    /// boxes the two oldest become their bounding box.
    /// </summary>
    public void Add(ulong revision, int[] offset, int[] size, int maximum)
    {
        offset = (int[])offset.Clone();
        size = (int[])size.Clone();

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];

            if (Contains(offset, size, entry.Offset, entry.Size))
            {
                entries.RemoveAt(i);
            }
            else if (Contains(entry.Offset, entry.Size, offset, size))
            {
                // No box contains another, so this is the only one that can.
                offset = entry.Offset;
                size = entry.Size;
                entries.RemoveAt(i);
                break;
            }
        }

        entries.Add(new Entry(revision, offset, size));

        while (entries.Count > Math.Max(maximum, 1))
        {
            var first = entries[0];
            var second = entries[1];

            entries.RemoveRange(0, 2);

            Bound(first.Offset, first.Size, second.Offset, second.Size, out var mergedOffset, out var mergedSize);
            var mergedRevision = second.Revision;

            for (var i = entries.Count - 1; i >= 0; i--)
            {
                if (!Contains(mergedOffset, mergedSize, entries[i].Offset, entries[i].Size))
                    continue;

                if (entries[i].Revision > mergedRevision)
                    mergedRevision = entries[i].Revision;

                entries.RemoveAt(i);
            }

            var at = 0;
            while (at < entries.Count && entries[at].Revision < mergedRevision)
                at++;

            entries.Insert(at, new Entry(mergedRevision, mergedOffset, mergedSize));
        }
    }

    /// <summary>
    /// The boxes a copy at <paramref name="age"/> is missing, at most <paramref name="maximumBoxes"/>
    /// of them. Null when the copy has to be sent whole: it is older than the floor, or the boxes
    /// cover more than half of the tensor.
    /// </summary>
    public List<(int[] Offset, int[] Size)>? Since(ulong age, IReadOnlyList<int> shape, int maximumBoxes)
    {
        if (age < Floor)
            return null;

        var boxes = new List<(int[] Offset, int[] Size)>();

        foreach (var entry in entries)
            if (entry.Revision > age)
                boxes.Add((entry.Offset, entry.Size));

        if (boxes.Count == 0)
            return null;

        maximumBoxes = Math.Max(maximumBoxes, 1);

        // Nearest first: the pair whose bounding box is the smallest.
        while (boxes.Count > maximumBoxes)
        {
            var bestI = 0;
            var bestJ = 1;
            var bestVolume = long.MaxValue;

            for (var i = 0; i < boxes.Count; i++)
            {
                for (var j = i + 1; j < boxes.Count; j++)
                {
                    Bound(boxes[i].Offset, boxes[i].Size, boxes[j].Offset, boxes[j].Size, out _, out var boundSize);
                    var volume = Volume(boundSize);

                    if (volume < bestVolume)
                    {
                        bestVolume = volume;
                        bestI = i;
                        bestJ = j;
                    }
                }
            }

            Bound(boxes[bestI].Offset, boxes[bestI].Size, boxes[bestJ].Offset, boxes[bestJ].Size,
                out var mergedOffset, out var mergedSize);

            boxes.RemoveAt(bestJ);
            boxes[bestI] = (mergedOffset, mergedSize);

            for (var i = boxes.Count - 1; i >= 0; i--)
                if (i != bestI && Contains(mergedOffset, mergedSize, boxes[i].Offset, boxes[i].Size))
                {
                    boxes.RemoveAt(i);
                    if (i < bestI)
                        bestI--;
                }
        }

        long covered = 0;

        foreach (var box in boxes)
            covered += Volume(box.Size);

        long total = 1;

        foreach (var extent in shape)
            total *= extent;

        // A delta is never larger than the value it replaces.
        if (covered * 2 > total)
            return null;

        return boxes;
    }

    static long Volume(int[] size)
    {
        long volume = 1;

        foreach (var extent in size)
            volume *= extent;

        return volume;
    }

    static bool Contains(int[] outerOffset, int[] outerSize, int[] innerOffset, int[] innerSize)
    {
        if (outerOffset.Length != innerOffset.Length)
            return false;

        for (var i = 0; i < outerOffset.Length; i++)
            if (innerOffset[i] < outerOffset[i]
                || (long)innerOffset[i] + innerSize[i] > (long)outerOffset[i] + outerSize[i])
                return false;

        return true;
    }

    static void Bound(int[] aOffset, int[] aSize, int[] bOffset, int[] bSize, out int[] offset, out int[] size)
    {
        offset = new int[aOffset.Length];
        size = new int[aOffset.Length];

        for (var i = 0; i < offset.Length; i++)
        {
            var start = Math.Min(aOffset[i], bOffset[i]);
            var end = Math.Max(aOffset[i] + aSize[i], bOffset[i] + bSize[i]);

            offset[i] = start;
            size[i] = end - start;
        }
    }
}
