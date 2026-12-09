using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Esiur.Data;

namespace Esiur.Resource;

public enum ResourceJournalEntryKind : byte
{
    PropertyModified = 0,
    EventOccurred = 1,

    /// <summary>
    /// A change to part of a tensor property. The value of the entry is a
    /// <see cref="TensorRegion"/> (docs/tensor-type.md, "Journaling region updates").
    /// </summary>
    PropertyRegionModified = 2,
}

/// <summary>An ordered, optionally retained resource change.</summary>
public sealed class ResourceJournalEntry
{
    public ResourceCursor Cursor { get; }
    public DateTime RecordedAt { get; }
    public ResourceJournalEntryKind Kind { get; }
    public ushort MemberIndex { get; }
    public object Value { get; }

    /// <summary>
    /// On a region entry that is being appended: the whole value of the property after the
    /// change. It is the live value and is valid only during the append; a store that cannot
    /// retain the region records a copy of it as a whole-value entry instead. Null on every
    /// entry read from a journal.
    /// </summary>
    public object WholeValue { get; }

    public ResourceJournalEntry(
        ResourceCursor cursor,
        DateTime recordedAt,
        ResourceJournalEntryKind kind,
        ushort memberIndex,
        object value)
        : this(cursor, recordedAt, kind, memberIndex, value, null)
    {
    }

    public ResourceJournalEntry(
        ResourceCursor cursor,
        DateTime recordedAt,
        ResourceJournalEntryKind kind,
        ushort memberIndex,
        object value,
        object wholeValue)
    {
        WholeValue = wholeValue;
        Cursor = cursor;
        RecordedAt = recordedAt.Kind == DateTimeKind.Utc
            ? recordedAt
            : recordedAt.ToUniversalTime();
        Kind = kind;
        MemberIndex = memberIndex;
        Value = value;
    }
}

/// <summary>Filters a bounded resource-journal query.</summary>
public sealed class ResourceJournalQuery
{
    public ResourceCursor After { get; set; }
    public ulong? ThroughRevision { get; set; }
    public DateTime? FromTime { get; set; }
    public DateTime? ToTime { get; set; }
    /// <summary>
    /// <see cref="ResourceJournalEntryKind.PropertyModified"/> selects whole values and regions:
    /// a reader that follows a property must see both.
    /// <see cref="ResourceJournalEntryKind.PropertyRegionModified"/> is not a filter.
    /// </summary>
    public ResourceJournalEntryKind? Kind { get; set; }
    public ushort? MemberIndex { get; set; }
    public int Limit { get; set; } = 1000;

    /// <summary>
    /// Asks for the whole value of the property <see cref="MemberIndex"/> as of
    /// <see cref="ThroughRevision"/>, or as of the high watermark when that is absent, instead of
    /// the entries. The page then holds at most one entry, of kind
    /// <see cref="ResourceJournalEntryKind.PropertyModified"/>, with the cursor and time of the
    /// change that produced the value; <see cref="After"/>, the time bounds, <see cref="Kind"/>
    /// and <see cref="Limit"/> are ignored.
    /// </summary>
    public bool State { get; set; }

    internal const string RegionFilterMessage =
        "`PropertyRegionModified` is not a journal filter; `PropertyModified` selects whole values and regions.";

    internal const string StateMemberMessage =
        "A state query names one property with `MemberIndex`.";

    internal void EnsureValid()
    {
        if (State)
        {
            if (!MemberIndex.HasValue)
                throw new ArgumentException(StateMemberMessage);
        }
        else if (Kind == ResourceJournalEntryKind.PropertyRegionModified)
        {
            throw new ArgumentException(RegionFilterMessage);
        }
    }
}

/// <summary>A journal page and the stream boundaries used to read it.</summary>
public sealed class ResourceJournalPage
{
    public ResourceCursor OldestAvailable { get; }
    public ResourceCursor HighWatermark { get; }
    public ResourceCursor Next { get; }
    public bool CursorExpired { get; }
    public bool HasMore { get; }
    public ResourceJournalEntry[] Entries { get; }

    public ResourceJournalPage(
        ResourceCursor oldestAvailable,
        ResourceCursor highWatermark,
        ResourceCursor next,
        bool cursorExpired,
        bool hasMore,
        ResourceJournalEntry[] entries)
    {
        OldestAvailable = oldestAvailable;
        HighWatermark = highWatermark;
        Next = next;
        CursorExpired = cursorExpired;
        HasMore = hasMore;
        Entries = entries ?? Array.Empty<ResourceJournalEntry>();
    }
}

/// <summary>
/// Optional store capability for persisting historical property changes and
/// event occurrences. The resource instance owns ordering; the store owns
/// retention and persistence.
/// <para>
/// A store that retains region entries keeps them readable: for every historical property it
/// can produce the whole value as of any revision a reader can still reach, from the state just
/// before the oldest retained entry up to the high watermark, and answers a
/// <see cref="ResourceJournalQuery.State"/> query with it. It may record a whole value in place
/// of a region at any time. It copies every tensor it retains: the live one is changed in place
/// afterwards.
/// </para>
/// </summary>
public interface IResourceJournalStore
{
    ResourceCursor OpenJournal(
        IResource resource,
        string resourceKey,
        ResourceCursor proposedCursor);
    bool AppendJournalEntry(IResource resource, ResourceJournalEntry entry, bool retain);
    ResourceJournalPage QueryJournal(IResource resource, ResourceJournalQuery query);
    void RemoveJournal(IResource resource);
}

/// <summary>
/// Bounded in-memory implementation for volatile stores and tests. Persistent
/// stores can implement <see cref="IResourceJournalStore"/> with their own
/// transactional backend while preserving the same protocol contract.
/// <para>
/// Region entries stay readable through a base per property: the whole value as of the last
/// discarded entry of that property (docs/tensor-type.md, "Readable regions").
/// </para>
/// </summary>
public sealed class ResourceJournalBuffer : IResourceJournalStore
{
    /// <summary>The default bound on the tensor bytes of the retained entries of a resource.</summary>
    public const long DefaultMaximumBytesPerResource = 64L * 1024 * 1024;

    // What the journal holds about one property beside its retained entries.
    sealed class Member
    {
        // The whole value as of the last discarded entry of the property.
        public bool HasBase;
        public object Base;
        public ResourceCursor BaseCursor;
        public DateTime BaseRecordedAt;

        // Whether Base is a copy that only the buffer holds. A discarded whole value becomes
        // the base as it is, and it may have been handed to a reader, so it is copied before
        // the first region is written into it.
        public bool BaseOwned;

        // Whether a whole value was retained for the property, as an entry or as the base, and
        // what tensor it is. A region is retained as a region only when it fits that tensor.
        public bool HasWhole;
        public TruIdentifier Element;
        public int[] Shape;
    }

    sealed class State
    {
        public ResourceCursor Head;
        public ulong DiscardedThroughRevision;
        public long TensorBytes;
        public readonly LinkedList<ResourceJournalEntry> Entries = new();
        public readonly Dictionary<ushort, Member> Members = new();
    }

    sealed class ResourceReferenceComparer : IEqualityComparer<IResource>
    {
        public bool Equals(IResource x, IResource y) => ReferenceEquals(x, y);
        public int GetHashCode(IResource obj) => RuntimeHelpers.GetHashCode(obj);
    }

    readonly object sync = new();
    readonly Dictionary<IResource, State> states =
        new(new ResourceReferenceComparer());
    readonly int maximumEntriesPerResource;
    readonly long maximumBytesPerResource;

    /// <param name="maximumEntriesPerResource">Retained entries of one resource.</param>
    /// <param name="maximumBytesPerResource">
    /// Tensor bytes of the retained entries of one resource, whole values and regions; the bases
    /// are not counted. The oldest entries are discarded when either bound is exceeded.
    /// </param>
    public ResourceJournalBuffer(
        int maximumEntriesPerResource = 10000,
        long maximumBytesPerResource = DefaultMaximumBytesPerResource)
    {
        if (maximumEntriesPerResource < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumEntriesPerResource));
        if (maximumBytesPerResource < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumBytesPerResource));
        this.maximumEntriesPerResource = maximumEntriesPerResource;
        this.maximumBytesPerResource = maximumBytesPerResource;
    }

    public ResourceCursor OpenJournal(
        IResource resource,
        string resourceKey,
        ResourceCursor proposedCursor)
    {
        if (resource == null) throw new ArgumentNullException(nameof(resource));
        lock (sync)
        {
            if (states.TryGetValue(resource, out var existing))
                return existing.Head;

            var generation = proposedCursor.Generation == Guid.Empty
                ? Guid.NewGuid()
                : proposedCursor.Generation;
            var cursor = new ResourceCursor(generation, proposedCursor.Revision);
            states.Add(resource, new State { Head = cursor });
            return cursor;
        }
    }

    public bool AppendJournalEntry(IResource resource, ResourceJournalEntry entry, bool retain)
    {
        if (resource == null) throw new ArgumentNullException(nameof(resource));
        if (entry == null) throw new ArgumentNullException(nameof(entry));

        lock (sync)
        {
            if (!states.TryGetValue(resource, out var state))
            {
                state = new State { Head = new ResourceCursor(entry.Cursor.Generation, 0) };
                states.Add(resource, state);
            }

            if (state.Head.Generation != entry.Cursor.Generation ||
                entry.Cursor.Revision <= state.Head.Revision)
                return false;

            // Before the head moves: an entry that cannot be retained leaves the journal as it was.
            var retained = retain ? Retained(state, entry) : null;

            state.Head = entry.Cursor;

            if (retained != null)
            {
                state.Entries.AddLast(retained);
                state.TensorBytes += TensorBytesOf(retained);
            }

            while (state.Entries.Count > maximumEntriesPerResource ||
                   state.TensorBytes > maximumBytesPerResource)
                Discard(state);

            return true;
        }
    }

    // The entry as the journal keeps it: with its own copy of a tensor, and with a whole value
    // in place of a region that has nothing retained to apply to.
    static ResourceJournalEntry Retained(State state, ResourceJournalEntry entry)
    {
        if (entry.Kind == ResourceJournalEntryKind.EventOccurred)
            return entry;

        if (entry.Kind == ResourceJournalEntryKind.PropertyModified)
        {
            var value = OwnCopy(entry.Value);
            Describe(MemberOf(state, entry.MemberIndex), value);

            return ReferenceEquals(value, entry.Value) && entry.WholeValue == null
                ? entry
                : new ResourceJournalEntry(
                    entry.Cursor, entry.RecordedAt, ResourceJournalEntryKind.PropertyModified, entry.MemberIndex, value);
        }

        if (!(entry.Value is TensorRegion region))
            throw new ArgumentException("The value of a region entry is a TensorRegion.", nameof(entry));

        var member = MemberOf(state, entry.MemberIndex);

        if (member.HasWhole
            && member.Shape != null
            && member.Element == region.Value.ElementType
            && TensorRegion.Fits(member.Shape, region.OffsetArray, region.Value.ShapeArray))
        {
            // The elements of a region are a copy made for it; nothing changes them afterwards.
            return entry.WholeValue == null
                ? entry
                : new ResourceJournalEntry(
                    entry.Cursor, entry.RecordedAt, ResourceJournalEntryKind.PropertyRegionModified, entry.MemberIndex, region);
        }

        // Nothing retained that the region applies to: the property was never journaled whole,
        // or not as a tensor this region is part of. The tensor before the change is gone,
        // since the change is made in place before it is published, so the whole value after
        // it is recorded instead.
        var whole = OwnCopy(entry.WholeValue);
        if (!(whole is Tensor || whole is RaggedTensor) || ReferenceEquals(whole, entry.WholeValue))
            throw new ArgumentException(
                "A region entry is appended with the whole value of the property, which is recorded " +
                "when the journal holds no whole value for the region to apply to.",
                nameof(entry));

        Describe(member, whole);

        return new ResourceJournalEntry(
            entry.Cursor, entry.RecordedAt, ResourceJournalEntryKind.PropertyModified, entry.MemberIndex, whole);
    }

    static Member MemberOf(State state, ushort index)
    {
        if (!state.Members.TryGetValue(index, out var member))
            state.Members.Add(index, member = new Member());

        return member;
    }

    // A ragged value is described by its values tensor, which its regions address
    // (docs/tensor-ragged.md, "Journal").
    static void Describe(Member member, object whole)
    {
        var tensor = whole as Tensor ?? (whole as RaggedTensor)?.Values;

        member.HasWhole = true;
        member.Element = tensor?.ElementType ?? default;
        member.Shape = tensor?.ShapeArray;
    }

    // A tensor is changed in place after it is published, so the journal keeps its own copy. A
    // rectangular array is a tensor to every reader and is kept as one. Any other value is kept
    // by reference, as it always was.
    static object OwnCopy(object value)
    {
        if (value is Tensor tensor)
            return CopyOf(tensor);

        if (value is RaggedTensor ragged)
            return ragged.Copy();

        if (value != null && Tensor.IsRectangularArrayType(value.GetType()))
            return Tensor.FromArray((Array)value);

        return value;
    }

    static Tensor CopyOf(Tensor tensor) => tensor.CopyRegion(new int[tensor.Rank], tensor.ShapeArray);

    // A whole value a region is written into: a tensor or a ragged value.
    static object CopyOf(object whole) => whole is RaggedTensor ragged ? ragged.Copy() : CopyOf((Tensor)whole);

    static void AssignRegion(object whole, TensorRegion region)
    {
        if (whole is RaggedTensor ragged)
            ragged.AssignRegion(region);
        else
            ((Tensor)whole).AssignRegion(region);
    }

    static long TensorBytesOf(ResourceJournalEntry entry) => entry.Value switch
    {
        Tensor tensor => tensor.ByteLength,
        // A ragged value counts its content: its offsets and its elements.
        RaggedTensor ragged => ragged.ContentLength,
        TensorRegion region => region.Value.ByteLength,
        // The tensors of a QuantizedTensor count toward the bound as a tensor value does
        // (docs/tensor-quantized.md, "Properties, regions, the journal and storage").
        QuantizedTensor quantized => (quantized.Scale?.ByteLength ?? 0)
                                     + (quantized.Values?.ByteLength ?? 0)
                                     + (quantized.ZeroPoint?.ByteLength ?? 0),
        _ => 0,
    };

    // Discards the oldest entry. What it says about its property goes into the base, so the
    // regions that stay retained still have a whole value to apply to.
    static void Discard(State state)
    {
        var entry = state.Entries.First.Value;

        state.Entries.RemoveFirst();
        state.TensorBytes -= TensorBytesOf(entry);
        state.DiscardedThroughRevision = Math.Max(state.DiscardedThroughRevision, entry.Cursor.Revision);

        if (entry.Kind == ResourceJournalEntryKind.EventOccurred)
            return;

        var member = MemberOf(state, entry.MemberIndex);

        if (entry.Kind == ResourceJournalEntryKind.PropertyModified)
        {
            member.Base = entry.Value;
            member.BaseOwned = false;
        }
        else
        {
            // A base exists: a region is retained only after a whole value of its property.
            var whole = member.Base;

            if (!member.BaseOwned)
            {
                whole = CopyOf(whole);
                member.Base = whole;
                member.BaseOwned = true;
            }

            AssignRegion(whole, (TensorRegion)entry.Value);
        }

        member.HasBase = true;
        member.BaseCursor = entry.Cursor;
        member.BaseRecordedAt = entry.RecordedAt;
    }

    public ResourceJournalPage QueryJournal(IResource resource, ResourceJournalQuery query)
    {
        if (resource == null) throw new ArgumentNullException(nameof(resource));
        query ??= new ResourceJournalQuery();
        query.EnsureValid();

        var limit = Math.Max(1, Math.Min(query.Limit, 10000));

        lock (sync)
        {
            var proposed = new ResourceCursor(Guid.NewGuid(), 0);
            if (!states.TryGetValue(resource, out var state))
            {
                state = new State { Head = proposed };
                states.Add(resource, state);
            }

            if (query.State)
                return QueryState(state, query);

            var after = query.After;
            var generationMismatch = after.Generation != Guid.Empty &&
                                     after.Generation != state.Head.Generation;
            var expired = generationMismatch ||
                          (!generationMismatch &&
                           after.Revision < state.DiscardedThroughRevision);

            if (generationMismatch)
                after = new ResourceCursor(state.Head.Generation, 0);

            IEnumerable<ResourceJournalEntry> filtered = state.Entries
                .Where(entry => entry.Cursor.Revision > after.Revision);

            if (query.ThroughRevision.HasValue)
                filtered = filtered.Where(entry => entry.Cursor.Revision <= query.ThroughRevision.Value);
            if (query.FromTime.HasValue)
                filtered = filtered.Where(entry => entry.RecordedAt >= query.FromTime.Value.ToUniversalTime());
            if (query.ToTime.HasValue)
                filtered = filtered.Where(entry => entry.RecordedAt <= query.ToTime.Value.ToUniversalTime());
            if (query.Kind == ResourceJournalEntryKind.PropertyModified)
                filtered = filtered.Where(entry => entry.Kind != ResourceJournalEntryKind.EventOccurred);
            else if (query.Kind.HasValue)
                filtered = filtered.Where(entry => entry.Kind == query.Kind.Value);
            if (query.MemberIndex.HasValue)
                filtered = filtered.Where(entry => entry.MemberIndex == query.MemberIndex.Value);

            var selected = filtered.Take(limit + 1).ToArray();
            var hasMore = selected.Length > limit;
            var entries = hasMore ? selected.Take(limit).ToArray() : selected;
            var next = entries.Length == 0 ? after : entries[entries.Length - 1].Cursor;

            return new ResourceJournalPage(
                OldestOf(state),
                state.Head,
                next,
                expired,
                hasMore,
                entries);
        }
    }

    static ResourceCursor OldestOf(State state) => state.Entries.First?.Value.Cursor ?? state.Head;

    // The whole value of one property as of a revision: the base, then the retained entries of
    // the property up to that revision. Next is the cursor to follow the changes from.
    static ResourceJournalPage QueryState(State state, ResourceJournalQuery query)
    {
        var index = query.MemberIndex.Value;
        var through = Math.Min(query.ThroughRevision ?? state.Head.Revision, state.Head.Revision);
        var next = new ResourceCursor(state.Head.Generation, through);

        // Before the state the journal can still build.
        if (through < state.DiscardedThroughRevision)
            return new ResourceJournalPage(
                OldestOf(state), state.Head, next, true, false, Array.Empty<ResourceJournalEntry>());

        var found = false;
        object value = null;
        var cursor = default(ResourceCursor);
        var recordedAt = default(DateTime);

        // Whether value is a tensor made for this reply, which regions can be written into.
        var own = false;
        var shared = false;

        if (state.Members.TryGetValue(index, out var member) && member.HasBase)
        {
            found = true;
            value = member.Base;
            cursor = member.BaseCursor;
            recordedAt = member.BaseRecordedAt;
            shared = member.BaseOwned;
        }

        foreach (var entry in state.Entries)
        {
            if (entry.Cursor.Revision > through)
                break;

            if (entry.MemberIndex != index || entry.Kind == ResourceJournalEntryKind.EventOccurred)
                continue;

            if (entry.Kind == ResourceJournalEntryKind.PropertyModified)
            {
                value = entry.Value;
                own = false;
                shared = false;
            }
            else
            {
                if (!own)
                {
                    value = CopyOf(value);
                    own = true;
                    shared = false;
                }

                AssignRegion(value, (TensorRegion)entry.Value);
            }

            found = true;
            cursor = entry.Cursor;
            recordedAt = entry.RecordedAt;
        }

        // The base the buffer writes later regions into is never handed out.
        if (shared)
            value = CopyOf(value);

        // No entry and not expired: the journal holds no change of the property up to there.
        var entries = found
            ? new[] { new ResourceJournalEntry(cursor, recordedAt, ResourceJournalEntryKind.PropertyModified, index, value) }
            : Array.Empty<ResourceJournalEntry>();

        return new ResourceJournalPage(OldestOf(state), state.Head, next, false, false, entries);
    }

    public void RemoveJournal(IResource resource)
    {
        if (resource == null) return;
        lock (sync) states.Remove(resource);
    }
}
