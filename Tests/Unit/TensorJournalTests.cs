namespace Esiur.Tests.Unit;

using Esiur.Data;
using Esiur.Resource;
using Esiur.Tests.Unit.Integration;

// docs/tensor-type.md, "Journaling region updates": the buffer every store delegates to.
public class TensorJournalTests
{
    static readonly Guid Generation = Guid.Parse("00010203-0405-0607-0809-0a0b0c0d0e0f");
    static readonly DateTime Start = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);

    const ResourceJournalEntryKind Whole = ResourceJournalEntryKind.PropertyModified;
    const ResourceJournalEntryKind Event = ResourceJournalEntryKind.EventOccurred;
    const ResourceJournalEntryKind Region = ResourceJournalEntryKind.PropertyRegionModified;

    static ResourceCursor At(ulong revision) => new(Generation, revision);

    static DateTime Time(ulong revision) => Start.AddSeconds(revision);

    // The buffer keys a journal by the resource object and asks nothing of it.
    static IResource Resource() => new TensorJournalNode();

    static ResourceJournalEntry WholeEntry(ulong revision, object value, ushort index = 0)
        => new(At(revision), Time(revision), Whole, index, value);

    static ResourceJournalEntry EventEntry(ulong revision, object value, ushort index = 0)
        => new(At(revision), Time(revision), Event, index, value);

    // Changes one row of the live tensor in place and describes it as ModifiedRegion does.
    static ResourceJournalEntry RowEntry(ulong revision, Tensor<float> live, int row, float value, ushort index = 0)
    {
        var columns = live.Shape[1];
        live.Span.Slice(row * columns, columns).Fill(value);

        var region = new TensorRegion(new[] { row, 0 }, live.CopyRegion(new[] { row, 0 }, new[] { 1, columns }));
        return new(At(revision), Time(revision), Region, index, region, live);
    }

    static ResourceJournalEntry[] All(ResourceJournalBuffer buffer, IResource resource)
        => buffer.QueryJournal(resource, new ResourceJournalQuery { Limit = 10000 }).Entries;

    static ResourceJournalPage StateAt(
        ResourceJournalBuffer buffer, IResource resource, ulong? through, ushort index = 0)
        => buffer.QueryJournal(
            resource, new ResourceJournalQuery { State = true, MemberIndex = index, ThroughRevision = through });

    static float[] Elements(object value) => Assert.IsType<Tensor<float>>(value).ToArray();

    static (ResourceJournalEntryKind, ulong)[] Kinds(IEnumerable<ResourceJournalEntry> entries)
        => entries.Select(x => (x.Kind, x.Cursor.Revision)).ToArray();

    // ---- what is retained ----------------------------------------------------------------

    [Fact]
    public void ARegionAfterAWholeValue_IsRetainedAsARegion()
    {
        var buffer = new ResourceJournalBuffer();
        var resource = Resource();
        var live = new Tensor<float>(2, 3);

        Assert.True(buffer.AppendJournalEntry(resource, WholeEntry(1, live), true));
        Assert.True(buffer.AppendJournalEntry(resource, RowEntry(2, live, 1, 5), true));

        var entries = All(buffer, resource);
        Assert.Equal(new[] { (Whole, 1UL), (Region, 2UL) }, Kinds(entries));

        var region = Assert.IsType<TensorRegion>(entries[1].Value);
        Assert.Equal(new[] { 1, 0 }, region.Offset);
        Assert.Equal(new[] { 1, 3 }, region.Value.Shape);
        Assert.Equal(new float[] { 5, 5, 5 }, Elements(region.Value));

        // The live tensor went with the entry for the call only.
        Assert.Null(entries[1].WholeValue);
        Assert.Equal(Time(2), entries[1].RecordedAt);
    }

    [Fact]
    public void TheJournalKeepsItsOwnCopyOfATensor()
    {
        var buffer = new ResourceJournalBuffer();
        var resource = Resource();
        var live = new Tensor<float>(2, 3);
        var array = new float[,] { { 1, 2 }, { 3, 4 } };
        var text = "kept as it is";

        buffer.AppendJournalEntry(resource, WholeEntry(1, live), true);
        buffer.AppendJournalEntry(resource, WholeEntry(2, array, 1), true);
        buffer.AppendJournalEntry(resource, WholeEntry(3, text, 2), true);

        // Changed in place afterwards, as a node does before it publishes a region.
        live.Span.Fill(9);
        array[0, 0] = 9;

        var entries = All(buffer, resource);

        Assert.NotSame(live, entries[0].Value);
        Assert.Equal(new float[6], Elements(entries[0].Value));

        // A rectangular array is a tensor to every reader and is kept as one.
        var kept = Assert.IsType<Tensor<float>>(entries[1].Value);
        Assert.Equal(new[] { 2, 2 }, kept.Shape);
        Assert.Equal(new float[] { 1, 2, 3, 4 }, kept.ToArray());

        Assert.Same(text, entries[2].Value);
    }

    [Fact]
    public void ARegionWithNoWholeValueRetained_IsRecordedAsTheWholeValue()
    {
        var buffer = new ResourceJournalBuffer();
        var resource = Resource();
        var live = new Tensor<float>(2, 3);

        // The property was loaded from the store and never journaled whole. The tensor before
        // the change no longer exists, so the whole value after it is what the journal keeps.
        buffer.AppendJournalEntry(resource, RowEntry(1, live, 0, 4), true);
        buffer.AppendJournalEntry(resource, RowEntry(2, live, 1, 6), true);

        var entries = All(buffer, resource);
        Assert.Equal(new[] { (Whole, 1UL), (Region, 2UL) }, Kinds(entries));

        Assert.NotSame(live, entries[0].Value);
        Assert.Equal(new float[] { 4, 4, 4, 0, 0, 0 }, Elements(entries[0].Value));
        Assert.Null(entries[0].WholeValue);
    }

    [Fact]
    public void ARegionThatIsNoPartOfTheLastWholeValue_IsRecordedAsTheWholeValue()
    {
        var buffer = new ResourceJournalBuffer();
        var resource = Resource();
        var live = new Tensor<float>(2, 3);

        // The last whole value is not a tensor.
        buffer.AppendJournalEntry(resource, WholeEntry(1, "not a tensor"), true);
        buffer.AppendJournalEntry(resource, RowEntry(2, live, 1, 1), true);

        // It is a tensor the region lies outside of.
        buffer.AppendJournalEntry(resource, WholeEntry(3, new Tensor<float>(1, 3)), true);
        buffer.AppendJournalEntry(resource, RowEntry(4, live, 1, 2), true);

        // It has another element type.
        buffer.AppendJournalEntry(resource, WholeEntry(5, new Tensor<double>(2, 3)), true);
        buffer.AppendJournalEntry(resource, RowEntry(6, live, 1, 3), true);

        // And after each of them a region is a region again.
        buffer.AppendJournalEntry(resource, RowEntry(7, live, 0, 8), true);

        var entries = All(buffer, resource);
        Assert.Equal(
            new[] { (Whole, 1UL), (Whole, 2UL), (Whole, 3UL), (Whole, 4UL), (Whole, 5UL), (Whole, 6UL), (Region, 7UL) },
            Kinds(entries));

        Assert.Equal(new float[] { 0, 0, 0, 3, 3, 3 }, Elements(entries[5].Value));
        Assert.Equal(new float[] { 8, 8, 8, 3, 3, 3 }, Elements(StateAt(buffer, resource, null).Entries[0].Value));
    }

    [Fact]
    public void ARegionWithoutTheWholeValue_IsRefusedAndTheJournalIsUnchanged()
    {
        var buffer = new ResourceJournalBuffer();
        var resource = Resource();
        var live = new Tensor<float>(2, 3);

        buffer.OpenJournal(resource, "r", At(0));

        var region = new TensorRegion(new[] { 0, 0 }, live.CopyRegion(new[] { 0, 0 }, new[] { 1, 3 }));
        var alone = new ResourceJournalEntry(At(1), Time(1), Region, 0, region);

        Assert.Throws<ArgumentException>(() => buffer.AppendJournalEntry(resource, alone, true));
        Assert.Throws<ArgumentException>(() => buffer.AppendJournalEntry(
            resource, new ResourceJournalEntry(At(1), Time(1), Region, 0, "no region", live), true));

        var page = buffer.QueryJournal(resource, new ResourceJournalQuery());
        Assert.Equal(0UL, page.HighWatermark.Revision);
        Assert.Empty(page.Entries);

        // The revision was not taken.
        Assert.True(buffer.AppendJournalEntry(resource, WholeEntry(1, live), true));
        Assert.True(buffer.AppendJournalEntry(resource, new ResourceJournalEntry(At(2), Time(2), Region, 0, region), true));

        // An entry that is not retained is not looked at.
        Assert.True(buffer.AppendJournalEntry(resource, new ResourceJournalEntry(At(3), Time(3), Region, 4, region), false));
        Assert.Equal(3UL, buffer.QueryJournal(resource, new ResourceJournalQuery()).HighWatermark.Revision);
    }

    // ---- retention -----------------------------------------------------------------------

    [Fact]
    public void DiscardedRegions_AreFoldedIntoTheBase()
    {
        var buffer = new ResourceJournalBuffer(maximumEntriesPerResource: 2);
        var resource = Resource();
        var live = new Tensor<float>(2, 3);

        buffer.AppendJournalEntry(resource, WholeEntry(1, live), true);
        var handed = All(buffer, resource)[0].Value;

        buffer.AppendJournalEntry(resource, RowEntry(2, live, 0, 1), true);
        buffer.AppendJournalEntry(resource, RowEntry(3, live, 1, 2), true);   // discards the whole value
        buffer.AppendJournalEntry(resource, RowEntry(4, live, 0, 3), true);   // discards the first region

        Assert.Equal(new[] { (Region, 3UL), (Region, 4UL) }, Kinds(All(buffer, resource)));

        // Before the state the journal can still build.
        var expired = StateAt(buffer, resource, 1);
        Assert.True(expired.CursorExpired);
        Assert.Empty(expired.Entries);
        Assert.Equal(3UL, expired.OldestAvailable.Revision);
        Assert.Equal(4UL, expired.HighWatermark.Revision);

        // From the state just before the oldest retained entry on, every revision is there.
        var second = StateAt(buffer, resource, 2);
        Assert.False(second.CursorExpired);
        Assert.False(second.HasMore);
        Assert.Equal(At(2), second.Next);

        var entry = Assert.Single(second.Entries);
        Assert.Equal(Whole, entry.Kind);
        Assert.Equal(At(2), entry.Cursor);
        Assert.Equal(Time(2), entry.RecordedAt);
        Assert.Equal(new float[] { 1, 1, 1, 0, 0, 0 }, Elements(entry.Value));

        Assert.Equal(new float[] { 1, 1, 1, 2, 2, 2 }, Elements(StateAt(buffer, resource, 3).Entries[0].Value));
        Assert.Equal(At(3), StateAt(buffer, resource, 3).Entries[0].Cursor);
        Assert.Equal(new float[] { 3, 3, 3, 2, 2, 2 }, Elements(StateAt(buffer, resource, 4).Entries[0].Value));

        // Absent means the high watermark, and so does anything after it.
        foreach (var through in new ulong?[] { null, 99 })
        {
            var newest = StateAt(buffer, resource, through);
            Assert.Equal(At(4), newest.Next);
            Assert.Equal(At(4), newest.Entries[0].Cursor);
            Assert.Equal(live.ToArray(), Elements(newest.Entries[0].Value));
            Assert.NotSame(live, newest.Entries[0].Value);
        }

        // What a reader was handed is never written into: not the whole value that became the
        // base, and not a state that was built from the base.
        buffer.AppendJournalEntry(resource, RowEntry(5, live, 1, 7), true);   // folds revision 3 into the base

        Assert.Equal(new float[6], Elements(handed));
        Assert.Equal(new float[] { 1, 1, 1, 0, 0, 0 }, Elements(entry.Value));

        var third = StateAt(buffer, resource, 3);
        Assert.Equal(At(3), Assert.Single(third.Entries).Cursor);
        Assert.Equal(new float[] { 1, 1, 1, 2, 2, 2 }, Elements(third.Entries[0].Value));
        Assert.True(StateAt(buffer, resource, 2).CursorExpired);

        // A reader that follows the changes is told the same way.
        Assert.True(buffer.QueryJournal(resource, new ResourceJournalQuery { After = At(2) }).CursorExpired);
        Assert.False(buffer.QueryJournal(resource, new ResourceJournalQuery { After = At(3) }).CursorExpired);
    }

    [Fact]
    public void TheByteBound_DiscardsTheOldestEntries()
    {
        // A whole Tensor<Float32>[2,3] is 24 bytes and a row of it 12.
        var buffer = new ResourceJournalBuffer(maximumBytesPerResource: 40);
        var resource = Resource();
        var live = new Tensor<float>(2, 3);

        buffer.AppendJournalEntry(resource, WholeEntry(1, live), true);        // 24
        buffer.AppendJournalEntry(resource, RowEntry(2, live, 0, 1), true);    // 36
        Assert.Equal(new[] { (Whole, 1UL), (Region, 2UL) }, Kinds(All(buffer, resource)));

        buffer.AppendJournalEntry(resource, RowEntry(3, live, 1, 2), true);    // 48: the whole value goes
        Assert.Equal(new[] { (Region, 2UL), (Region, 3UL) }, Kinds(All(buffer, resource)));

        // Values that are not tensors count nothing.
        for (ulong revision = 4; revision < 20; revision++)
            buffer.AppendJournalEntry(resource, WholeEntry(revision, new string('x', 1000), 2), true);
        Assert.Equal(18, All(buffer, resource).Length);

        buffer.AppendJournalEntry(resource, RowEntry(20, live, 0, 3), true);   // 36
        buffer.AppendJournalEntry(resource, RowEntry(21, live, 1, 4), true);   // 48: revision 2 goes
        Assert.Equal(3UL, All(buffer, resource)[0].Cursor.Revision);
        Assert.Equal(live.ToArray(), Elements(StateAt(buffer, resource, null).Entries[0].Value));
        Assert.Equal(new float[] { 1, 1, 1, 0, 0, 0 }, Elements(StateAt(buffer, resource, 2).Entries[0].Value));

        // An entry larger than the bound is discarded at once and lives on as the base.
        var large = new Tensor<float>(4, 4);
        large.Span.Fill(5);
        buffer.AppendJournalEntry(resource, WholeEntry(22, large), true);

        var page = buffer.QueryJournal(resource, new ResourceJournalQuery());
        Assert.Empty(page.Entries);
        Assert.Equal(At(22), page.OldestAvailable);
        Assert.Equal(At(22), page.HighWatermark);
        Assert.True(buffer.QueryJournal(resource, new ResourceJournalQuery { After = At(21) }).CursorExpired);

        var state = Assert.Single(StateAt(buffer, resource, null).Entries);
        Assert.Equal(At(22), state.Cursor);
        Assert.Equal(large.ToArray(), Elements(state.Value));

        // The bases are not counted: a region is retained again.
        buffer.AppendJournalEntry(resource, RowEntry(23, large, 3, 1), true);
        Assert.Equal(new[] { (Region, 23UL) }, Kinds(All(buffer, resource)));
        Assert.Equal(1f, Elements(StateAt(buffer, resource, null).Entries[0].Value)[12]);
        Assert.Equal(5f, Elements(StateAt(buffer, resource, null).Entries[0].Value)[0]);
    }

    [Theory]
    [InlineData(0, 1L)]
    [InlineData(1, 0L)]
    public void TheBounds_ArePositive(int entries, long bytes)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceJournalBuffer(entries, bytes));

    // ---- reading -------------------------------------------------------------------------

    [Fact]
    public void TheFilterForProperties_SelectsWholeValuesAndRegions()
    {
        var buffer = new ResourceJournalBuffer();
        var resource = Resource();
        var live = new Tensor<float>(2, 3);

        // A property and an event with the same index: the kind keeps them apart.
        buffer.AppendJournalEntry(resource, WholeEntry(1, live), true);
        buffer.AppendJournalEntry(resource, EventEntry(2, "occurred"), true);
        buffer.AppendJournalEntry(resource, RowEntry(3, live, 1, 2), true);

        ulong[] Revisions(ResourceJournalEntryKind? kind) => buffer
            .QueryJournal(resource, new ResourceJournalQuery { Kind = kind, MemberIndex = 0 })
            .Entries.Select(x => x.Cursor.Revision).ToArray();

        Assert.Equal(new ulong[] { 1, 2, 3 }, Revisions(null));
        Assert.Equal(new ulong[] { 1, 3 }, Revisions(Whole));
        Assert.Equal(new ulong[] { 2 }, Revisions(Event));

        var filter = Assert.Throws<ArgumentException>(() => Revisions(Region));
        Assert.Equal(
            "`PropertyRegionModified` is not a journal filter; `PropertyModified` selects whole values and regions.",
            filter.Message);

        var member = Assert.Throws<ArgumentException>(() =>
            buffer.QueryJournal(resource, new ResourceJournalQuery { State = true }));
        Assert.Equal("A state query names one property with `MemberIndex`.", member.Message);

        // A state is that of the property, whatever an event of the same index says, and the
        // other arguments of a query are ignored.
        var state = buffer.QueryJournal(resource, new ResourceJournalQuery
        {
            State = true,
            MemberIndex = 0,
            Kind = Region,
            After = At(3),
            FromTime = Time(100),
            Limit = 0,
        });
        Assert.Equal(new float[] { 0, 0, 0, 2, 2, 2 }, Elements(Assert.Single(state.Entries).Value));
    }

    [Fact]
    public void AStateOfAValueThatIsNotATensor_IsTheLastValue()
    {
        var buffer = new ResourceJournalBuffer(maximumEntriesPerResource: 1);
        var resource = Resource();

        buffer.AppendJournalEntry(resource, WholeEntry(1, "a", 2), true);
        buffer.AppendJournalEntry(resource, WholeEntry(2, "b", 2), true);
        buffer.AppendJournalEntry(resource, WholeEntry(3, "c", 2), true);

        Assert.True(StateAt(buffer, resource, 1, 2).CursorExpired);

        var second = Assert.Single(StateAt(buffer, resource, 2, 2).Entries);
        Assert.Equal("b", second.Value);
        Assert.Equal(At(2), second.Cursor);

        Assert.Equal("c", Assert.Single(StateAt(buffer, resource, null, 2).Entries).Value);
    }

    [Fact]
    public void NoChangeUpToARevision_IsAnEmptyPageThatIsNotExpired()
    {
        var buffer = new ResourceJournalBuffer();
        var resource = Resource();

        buffer.AppendJournalEntry(resource, WholeEntry(1, new Tensor<float>(2, 3)), true);
        buffer.AppendJournalEntry(resource, EventEntry(2, "occurred", 1), true);
        buffer.AppendJournalEntry(resource, WholeEntry(3, new Tensor<float>(1), 1), true);

        // Property 1 was first changed at revision 3.
        var before = StateAt(buffer, resource, 2, 1);
        Assert.False(before.CursorExpired);
        Assert.Empty(before.Entries);
        Assert.Equal(At(2), before.Next);

        Assert.Single(StateAt(buffer, resource, 3, 1).Entries);

        // A property the journal never saw, and a journal nothing was appended to.
        Assert.Empty(StateAt(buffer, resource, null, 9).Entries);
        Assert.False(StateAt(buffer, resource, null, 9).CursorExpired);

        var untouched = StateAt(new ResourceJournalBuffer(), Resource(), null);
        Assert.Empty(untouched.Entries);
        Assert.False(untouched.CursorExpired);
    }
}
