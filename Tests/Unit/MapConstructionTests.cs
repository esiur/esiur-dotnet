using Esiur.Data;

namespace Esiur.Tests.Unit;

public sealed class MapConstructionTests
{
    [Fact]
    public void FromDictionary_CopiesTheEntriesAndTheComparer()
    {
        var source = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = "inbox",
            ["Count"] = 3,
        };

        var map = Map<string, object>.FromDictionary(source);

        Assert.Equal(2, map.Count);
        Assert.Equal("inbox", map["name"]);
        Assert.Equal(3, map["COUNT"]);

        // A copy: later changes to the source are not seen.
        source["Extra"] = true;
        Assert.False(map.ContainsKey("Extra"));
    }

    [Fact]
    public void Constructor_TakesAnyDictionary()
    {
        IDictionary<byte, string> source = new SortedDictionary<byte, string> { [2] = "b", [1] = "a" };

        var map = new Map<byte, string>(source);

        Assert.Equal("a", map[1]);
        Assert.Equal("b", map[2]);
        Assert.Throws<ArgumentNullException>(() => new Map<byte, string>(null!));
    }
}
