namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;

[Resource]
public partial class TensorJournalNode
{
    [Export]
    [Historical]
    Tensor<float> weights = new Tensor<float>(3, 4);

    [Export]
    [Historical]
    float[,] grid = new float[2, 3];

    [Export]
    [Historical]
    int level;

    // Not historical: its changes take revisions and leave nothing in the journal.
    [Export]
    Tensor<float> plain = new Tensor<float>(2);

    public void FillRow(int row, float value)
    {
        var columns = weights.Shape[1];
        weights.Data.Span.Slice(row * columns, columns).Fill(value);
        Instance!.ModifiedRegion(nameof(Weights), new[] { row, 0 }, new[] { 1, columns });
    }

    public void SetCell(int row, int column, float value)
    {
        grid[row, column] = value;
        Instance!.ModifiedRegion(nameof(Grid), new[] { row, column }, new[] { 1, 1 });
    }

    public void FillPlain(float value)
    {
        plain.Data.Span.Fill(value);
        Instance!.ModifiedRegion(nameof(Plain), new[] { 0 }, new[] { 2 });
    }
}

// docs/tensor-type.md, "Journaling region updates", through an instance and over a connection.
[Collection("Integration")]
public class TensorJournalIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    const ResourceJournalEntryKind Whole = ResourceJournalEntryKind.PropertyModified;
    const ResourceJournalEntryKind Region = ResourceJournalEntryKind.PropertyRegionModified;

    static async Task<(IntegrationCluster Cluster, TensorJournalNode Node, EpResource Remote)> StartAsync(
        int capacity = 10000)
    {
        TensorJournalNode? node = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse => node = await warehouse.Put("sys/journal", new TensorJournalNode()),
                resourceJournalCapacity: capacity)
            .WaitAsync(Timeout);

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/journal"))
            .WaitAsync(Timeout);

        return (cluster, node!, remote);
    }

    static async Task<ResourceJournalPage> Query(EpResource remote, ResourceJournalQuery query)
        => await Task.Run(async () => await remote.QueryJournal(query)).WaitAsync(Timeout);

    static async Task<string> ErrorOf(EpResource remote, ResourceJournalQuery query)
        => (await Assert.ThrowsAsync<AsyncException>(() => Query(remote, query))).Message;

    static ushort IndexOf(TensorJournalNode node, string name)
        => node.Instance!.Definition.GetPropertyDefByName(name).Index;

    static float[] Elements(object value) => Assert.IsType<Tensor<float>>(value).ToArray();

    static Tensor<float> Counting(params int[] shape)
    {
        var tensor = new Tensor<float>(shape);
        for (var i = 0; i < tensor.Length; i++)
            tensor.Span[i] = i;
        return tensor;
    }

    [Fact]
    public async Task Regions_AreJournaledAsRegionsAndReadOverTheConnection()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var weights = IndexOf(node, "Weights");
        var start = node.Instance!.Cursor;

        node.Weights = Counting(3, 4);
        var whole = node.Instance.Age;

        node.FillRow(1, 7);
        node.Level = 4;
        node.FillRow(2, 9);
        var last = node.Instance.Age;

        // The same page from the instance and over the connection.
        var query = new ResourceJournalQuery { After = start, Kind = Whole, MemberIndex = weights };

        foreach (var page in new[] { node.Instance.QueryJournal(query), await Query(remote, query) })
        {
            Assert.False(page.CursorExpired);
            Assert.Equal(last, page.HighWatermark.Revision);
            Assert.Equal(
                new[] { (Whole, whole), (Region, whole + 1), (Region, whole + 3) },
                page.Entries.Select(x => (x.Kind, x.Cursor.Revision)).ToArray());

            // The whole value as it was at its revision: the rows that changed in place
            // afterwards are not in it.
            Assert.Equal(Counting(3, 4).ToArray(), Elements(page.Entries[0].Value));

            var first = Assert.IsType<TensorRegion>(page.Entries[1].Value);
            Assert.Equal(new[] { 1, 0 }, first.Offset);
            Assert.Equal(new[] { 1, 4 }, first.Value.Shape);
            Assert.Equal(new float[] { 7, 7, 7, 7 }, Elements(first.Value));

            var second = Assert.IsType<TensorRegion>(page.Entries[2].Value);
            Assert.Equal(new[] { 2, 0 }, second.Offset);
            Assert.Equal(new float[] { 9, 9, 9, 9 }, Elements(second.Value));

            Assert.All(page.Entries, entry => Assert.Equal(weights, entry.MemberIndex));
            Assert.All(page.Entries, entry => Assert.Null(entry.WholeValue));
        }

        // Without a filter the page has the other historical property between them.
        var all = await Query(remote, new ResourceJournalQuery { After = start });
        Assert.Equal(
            new[] { Whole, Region, Whole, Region },
            all.Entries.Select(x => x.Kind).ToArray());
        Assert.Equal(IndexOf(node, "Level"), all.Entries[2].MemberIndex);
    }

    [Fact]
    public async Task TheStateAtARevision_IsTheWholeValueWithTheRegionsUpToIt()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var weights = IndexOf(node, "Weights");
        var level = IndexOf(node, "Level");
        var start = node.Instance!.Age;

        node.Weights = Counting(3, 4);   // start + 1
        node.FillRow(1, 7);              // start + 2
        node.Level = 4;                  // start + 3
        node.FillRow(2, 9);              // start + 4

        async Task<ResourceJournalPage> State(ushort index, ulong? through)
            => await Query(remote, new ResourceJournalQuery { State = true, MemberIndex = index, ThroughRevision = through });

        var expected = new (ulong? Through, ulong Revision, float[] Elements)[]
        {
            (start + 1, start + 1, new float[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 }),
            (start + 2, start + 2, new float[] { 0, 1, 2, 3, 7, 7, 7, 7, 8, 9, 10, 11 }),
            (start + 3, start + 2, new float[] { 0, 1, 2, 3, 7, 7, 7, 7, 8, 9, 10, 11 }),
            (start + 4, start + 4, new float[] { 0, 1, 2, 3, 7, 7, 7, 7, 9, 9, 9, 9 }),
            (null, start + 4, new float[] { 0, 1, 2, 3, 7, 7, 7, 7, 9, 9, 9, 9 }),
        };

        foreach (var (through, revision, elements) in expected)
        {
            var page = await State(weights, through);
            Assert.False(page.CursorExpired);
            Assert.False(page.HasMore);
            Assert.Equal(through ?? start + 4, page.Next.Revision);

            // One entry, a whole value, with the cursor of the change that produced it.
            var entry = Assert.Single(page.Entries);
            Assert.Equal(Whole, entry.Kind);
            Assert.Equal(weights, entry.MemberIndex);
            Assert.Equal(revision, entry.Cursor.Revision);
            Assert.Equal(elements, Elements(entry.Value));
        }

        // A reader with no state takes one and follows the changes from the cursor it is given.
        var taken = await State(weights, start + 1);
        var copy = Assert.IsType<Tensor<float>>(taken.Entries[0].Value);

        var changes = await Query(remote, new ResourceJournalQuery { After = taken.Next, Kind = Whole, MemberIndex = weights });
        foreach (var change in changes.Entries)
            copy.AssignRegion(Assert.IsType<TensorRegion>(change.Value));

        Assert.Equal(node.Weights.ToArray(), copy.ToArray());

        // A value that is not a tensor has a state too; before its first change the journal
        // holds nothing of it, which is not the same as expired.
        Assert.Equal(4, Convert.ToInt32(Assert.Single((await State(level, null)).Entries).Value));

        var before = await State(level, start + 2);
        Assert.Empty(before.Entries);
        Assert.False(before.CursorExpired);
    }

    [Fact]
    public async Task ARegionOfAPropertyNeverJournaledWhole_IsJournaledAsTheWholeValue()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var grid = IndexOf(node, "Grid");
        var start = node.Instance!.Cursor;

        node.SetCell(1, 2, 5);
        node.SetCell(0, 0, 1);

        var page = await Query(remote, new ResourceJournalQuery { After = start, MemberIndex = grid, Kind = Whole });
        Assert.Equal(new[] { Whole, Region }, page.Entries.Select(x => x.Kind).ToArray());

        // A rectangular array is a tensor in the journal as it is on the wire.
        var whole = Assert.IsType<Tensor<float>>(page.Entries[0].Value);
        Assert.Equal(new[] { 2, 3 }, whole.Shape);
        Assert.Equal(new float[] { 0, 0, 0, 0, 0, 5 }, whole.ToArray());

        var region = Assert.IsType<TensorRegion>(page.Entries[1].Value);
        Assert.Equal(new[] { 0, 0 }, region.Offset);
        Assert.Equal(new float[] { 1 }, Elements(region.Value));

        var state = await Query(remote, new ResourceJournalQuery { State = true, MemberIndex = grid });
        Assert.Equal(new float[] { 1, 0, 0, 0, 0, 5 }, Elements(Assert.Single(state.Entries).Value));
    }

    [Fact]
    public async Task APropertyThatIsNotHistorical_LeavesNothingAndHasNoState()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        var plain = IndexOf(node, "Plain");
        var start = node.Instance!.Cursor;

        node.FillPlain(3);
        node.Plain = new Tensor<float>(2);

        var page = await Query(remote, new ResourceJournalQuery { After = start });
        Assert.Empty(page.Entries);
        Assert.Equal(start.Revision + 2, page.HighWatermark.Revision);

        // An error and not an empty page, which would read as "never modified".
        var message = await ErrorOf(remote, new ResourceJournalQuery { State = true, MemberIndex = plain });
        Assert.Contains("Property `Plain` is not historical, so the journal holds no state of it.", message);

        var local = Assert.Throws<InvalidOperationException>(() =>
            node.Instance.QueryJournal(new ResourceJournalQuery { State = true, MemberIndex = plain }));
        Assert.Equal("Property `Plain` is not historical, so the journal holds no state of it.", local.Message);
    }

    [Fact]
    public async Task AQueryThatAsksForWhatAJournalDoesNotAnswer_IsAnError()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var _ = cluster;

        Assert.Contains(
            "`PropertyRegionModified` is not a journal filter; `PropertyModified` selects whole values and regions.",
            await ErrorOf(remote, new ResourceJournalQuery { Kind = Region }));

        Assert.Contains(
            "A state query names one property with `MemberIndex`.",
            await ErrorOf(remote, new ResourceJournalQuery { State = true }));

        Assert.Contains(
            "has no property with index 200.",
            await ErrorOf(remote, new ResourceJournalQuery { State = true, MemberIndex = 200 }));

        // The connection is as it was.
        node.FillRow(0, 1);
        var page = await Query(remote, new ResourceJournalQuery { State = true, MemberIndex = IndexOf(node, "Weights") });
        Assert.Equal(1f, Elements(Assert.Single(page.Entries).Value)[0]);
    }

    [Fact]
    public async Task BeforeTheRetainedRange_TheStateIsExpired()
    {
        var (cluster, node, remote) = await StartAsync(capacity: 2);
        await using var _ = cluster;

        var weights = IndexOf(node, "Weights");
        var start = node.Instance!.Cursor;

        node.Weights = Counting(3, 4);   // discarded: the base
        node.FillRow(0, 1);              // discarded: folded into the base
        node.FillRow(1, 2);
        node.FillRow(2, 3);

        var following = await Query(remote, new ResourceJournalQuery { After = start });
        Assert.True(following.CursorExpired);
        Assert.Equal(new[] { Region, Region }, following.Entries.Select(x => x.Kind).ToArray());
        Assert.Equal(start.Revision + 3, following.OldestAvailable.Revision);

        var expired = await Query(remote, new ResourceJournalQuery
        {
            State = true, MemberIndex = weights, ThroughRevision = start.Revision + 1,
        });
        Assert.True(expired.CursorExpired);
        Assert.Empty(expired.Entries);

        // What the reader does then: the state just before the oldest retained entry, and the
        // entries from there.
        var oldest = await Query(remote, new ResourceJournalQuery
        {
            State = true, MemberIndex = weights, ThroughRevision = following.OldestAvailable.Revision - 1,
        });
        Assert.False(oldest.CursorExpired);

        var copy = Assert.IsType<Tensor<float>>(Assert.Single(oldest.Entries).Value);
        Assert.Equal(new float[] { 1, 1, 1, 1, 4, 5, 6, 7, 8, 9, 10, 11 }, copy.ToArray());

        var changes = await Query(remote, new ResourceJournalQuery { After = oldest.Next, Kind = Whole, MemberIndex = weights });
        Assert.False(changes.CursorExpired);

        foreach (var change in changes.Entries)
            copy.AssignRegion(Assert.IsType<TensorRegion>(change.Value));

        Assert.Equal(node.Weights.ToArray(), copy.ToArray());
    }
}
