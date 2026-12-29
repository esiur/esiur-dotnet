using System.Collections;
using Esiur.Core;
using Esiur.Data;
using Esiur.Resource;

namespace Esiur.Tests.Unit;

/// <summary>
/// The dynamic map (TDU 0x46): a list of items, each key followed by its value. The bytes are those
/// esiur-ts and esiur-python write for the same values. Each case is read by the synchronous and by
/// the asynchronous parser.
/// </summary>
public class DynamicMapTests
{
    static byte[] Bytes(string hex) => Convert.FromHexString(hex);

    static string Hex(object value) =>
        Convert.ToHexString(Codec.Compose(value, Warehouse.Default, null)).ToLowerInvariant();

    static object? Sync(string hex, Warehouse? warehouse = null)
    {
        var data = Bytes(hex);
        var (size, value) = Codec.ParseSync(data, 0, warehouse ?? Warehouse.Default);
        Assert.Equal((uint)data.Length, size);
        return value;
    }

    static object? Async(string hex)
    {
        var data = Bytes(hex);
        var result = Codec.ParseAsync(data, 0, null, null).Wait(10_000);
        Assert.Equal((uint)data.Length, result.Size);
        return result.Value;
    }

    /// <summary>The value as each parser reads it.</summary>
    static object?[] Both(string hex) => new[] { Sync(hex), Async(hex) };

    static Map<object, object?>[] Maps(string hex) =>
        Both(hex).Select(x => (Map<object, object?>)Assert.IsType<Map<object, object>>(x)!).ToArray();

    static object?[] Items(object? value) => Assert.IsAssignableFrom<IEnumerable>(value).Cast<object?>().ToArray();

    /// <summary>Both parsers refuse the value, with the error or as what caused the one they raise.</summary>
    static void Refused<T>(string hex, string message) where T : Exception
    {
        foreach (var parse in new Func<object?>[] { () => Sync(hex), () => Async(hex) })
        {
            var error = Assert.ThrowsAny<Exception>(parse);
            Assert.Contains(message, Assert.IsType<T>(Leases.Unwrap(error)).Message);
        }
    }

    [Fact]
    public void ASimpleMap_IsRead()
    {
        foreach (var map in Maps("4e054901610901"))
        {
            Assert.Equal((sbyte)1, Assert.Single(map).Value);
            Assert.Equal((sbyte)1, map["a"]);
        }
    }

    [Fact]
    public void AnEmptyMap_IsRead()
    {
        foreach (var map in Maps("46"))
            Assert.Empty(map);
    }

    [Fact]
    public void ANullValue_IsKept()
    {
        foreach (var map in Maps("4e0449016100"))
        {
            Assert.True(map.ContainsKey("a"));
            Assert.Null(map["a"]);
        }
    }

    [Fact]
    public void MapsAndListsInsideOneAnother_AreRead()
    {
        // {"m": {"a": 1}, "l": [{"b": 2}, null]}
        foreach (var map in Maps("4e1749016d4e05490161090149016c4a084e05490162090200"))
        {
            Assert.Equal(new object[] { "m", "l" }, map.Keys);
            Assert.Equal((sbyte)1, Assert.IsType<Map<object, object>>(map["m"])["a"]);

            var list = Items(map["l"]);
            Assert.Equal(2, list.Length);
            Assert.Equal((sbyte)2, Assert.IsType<Map<object, object>>(list[0])["b"]);
            Assert.Null(list[1]);
        }

        // [{"a": 1}, {"b": 2}]
        foreach (var value in Both("4a0e4e0549016109014e054901620902"))
            Assert.Equal(new object[] { "a", "b" }, Items(value).Select(x => ((Map<object, object>)x!).Keys.Single()));
    }

    /// <summary>A value continues the type of its key, and a key that of the value before it.</summary>
    [Fact]
    public void ATypeContinuation_RefersToTheItemBefore()
    {
        // As esiur-ts writes it, and as this library does, which gives each item its type.
        const string continued = "4e1a8806480a0000c03fc80400002040c80400006040c80400009040";
        var full = Hex(new Map<object, object>
        {
            [new[] { 1.5f }] = new[] { 2.5f },
            [new[] { 3.5f }] = new[] { 4.5f },
        });

        foreach (var map in Maps(continued).Concat(Maps(full)))
        {
            Assert.Equal(new[] { 1.5f, 3.5f }, map.Keys.Select(x => Assert.IsType<float[]>(x).Single()));
            Assert.Equal(new[] { 2.5f, 4.5f }, map.Values.Select(x => Assert.IsType<float[]>(x).Single()));
        }
    }

    [Fact]
    public void ATypeContinuationWithNothingBefore_IsRefused()
    {
        Assert.ThrowsAny<Exception>(() => Sync("4e04c8000901"));
        Assert.ThrowsAny<Exception>(() => Async("4e04c8000901"));
    }

    [Fact]
    public void ANullKey_IsRefused() => Refused<InvalidDataException>("4e03000901", "null key");

    [Fact]
    public void AKeyWithoutAValue_IsRefused()
    {
        Refused<InvalidDataException>("4e03490161", "a key without a value");
        // {"a": 1, "b"}
        Refused<InvalidDataException>("4e084901610901490162", "a key without a value");
    }

    [Fact]
    public void ATruncatedMap_IsRefused()
    {
        Assert.ThrowsAny<Exception>(() => Sync("4e0549016109"));
        Assert.ThrowsAny<Exception>(() => Async("4e0549016109"));
    }

    /// <summary>JavaScript writes {5: "a", 5n: "b"} so, which its own parser reads as {5: "b"}.</summary>
    [Fact]
    public void TheLastValueOfARepeatedKey_Holds()
    {
        foreach (var map in Maps("4e0a09054901610905490162"))
            Assert.Equal("b", Assert.Single(map).Value);
    }

    [Fact]
    public void WhatTheComposerWrites_IsReadAndWrittenAlike()
    {
        var hex = Hex(new Map<object, object>
        {
            ["text"] = "x",
            [7] = new Map<object, object>(),
            ["typed"] = new Map<string, int> { ["n"] = 300 },
            ["list"] = new object[] { 1, null!, "y" },
        });

        foreach (var map in Maps(hex))
        {
            Assert.Equal(300, Assert.IsType<Map<string, int>>(map["typed"])["n"]);
            Assert.Equal(hex, Hex(map));
        }
    }

    [Fact]
    public void TheItemLimit_CountsKeysAndValues()
    {
        // {"a": 1, "b": 2}
        const string hex = "4e0a49016109014901620902";
        var warehouse = new Warehouse();

        warehouse.Configuration.Parser.MaximumCollectionItems = 4;
        Assert.Equal(2, Assert.IsType<Map<object, object>>(Sync(hex, warehouse)).Count);

        warehouse.Configuration.Parser.MaximumCollectionItems = 3;
        Assert.Throws<ParserLimitException>(() => Sync(hex, warehouse));
    }

    [Fact]
    public void TheAllocationLimit_Holds()
    {
        // {1: 2, 3: 4}: four references.
        const string hex = "4e080901090209030904";
        var warehouse = new Warehouse();

        warehouse.Configuration.Parser.MaximumAllocationSize = (uint)(4 * IntPtr.Size);
        Assert.Equal(2, Assert.IsType<Map<object, object>>(Sync(hex, warehouse)).Count);

        warehouse.Configuration.Parser.MaximumAllocationSize = (uint)(4 * IntPtr.Size - 1);
        Assert.Throws<ParserLimitException>(() => Sync(hex, warehouse));
    }
}
