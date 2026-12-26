namespace Esiur.Tests.Unit;

using Esiur.Data;
using Esiur.Resource;

[Export]
public class NullabilitySure : IRecord
{
    public string First { get; set; } = "";
    public string Second { get; set; } = "";
    public string Third { get; set; } = "";
    public string[] Many { get; set; } = [];
}

[Export]
public class NullabilityMixed : IRecord
{
    public string First { get; set; } = "";
    public string Second { get; set; } = "";
    public string Third { get; set; } = "";
    public string? Maybe { get; set; }
}

[Resource]
public partial class NullabilityService
{
    [Export] public string Sure(int id) => "";
    [Export] public string Certain(int id) => "";
    // Two sure arguments, so that the compiler writes on the result itself that it may be null.
    [Export] public string? Maybe(string first, string second) => null;
}

// Tru.FromType gives every caller of a warehouse the same object for a type. A definition that sets
// whether its own member may be null sets it on a copy: on the shared object, the last definition
// made would say it for every member of that type in the warehouse.
public class SharedTypeNullabilityTests
{
    static bool Nullable(Warehouse warehouse, Type type, string property)
        => warehouse.GetLocalTypeDefByType(type).Properties.Single(x => x.Name == property).ValueType.Nullable;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhetherAPropertyMayBeNull_IsItsOwn_WhicheverDefinitionIsMadeFirst(bool mixedFirst)
    {
        var warehouse = new Warehouse();
        foreach (var type in mixedFirst ? new[] { typeof(NullabilityMixed), typeof(NullabilitySure) } : [typeof(NullabilitySure), typeof(NullabilityMixed)])
            warehouse.GetLocalTypeDefByType(type);

        Assert.True(Nullable(warehouse, typeof(NullabilityMixed), nameof(NullabilityMixed.Maybe)));
        foreach (var name in new[] { nameof(NullabilityMixed.First), nameof(NullabilityMixed.Second), nameof(NullabilityMixed.Third) })
        {
            Assert.False(Nullable(warehouse, typeof(NullabilityMixed), name), name);
            Assert.False(Nullable(warehouse, typeof(NullabilitySure), name), name);
        }
    }

    [Fact]
    public void WhetherAFunctionsResultMayBeNull_IsItsOwn()
    {
        var functions = new Warehouse().GetLocalTypeDefByType(typeof(NullabilityService)).Functions;
        bool Result(string name) => functions.Single(x => x.Name == name).ReturnType.Nullable;

        Assert.True(Result(nameof(NullabilityService.Maybe)));
        Assert.False(Result(nameof(NullabilityService.Sure)));
        Assert.False(Result(nameof(NullabilityService.Certain)));
    }

    [Fact]
    public void WhatADefinitionSets_LeavesTheSharedTypeAsItWas()
    {
        var warehouse = new Warehouse();
        var before = (Tru.FromType(typeof(string), warehouse)!.Nullable, ((TruComposite)Tru.FromType(typeof(string[]), warehouse)!).SubTypes[0].Nullable);
        warehouse.GetLocalTypeDefByType(typeof(NullabilityMixed));
        warehouse.GetLocalTypeDefByType(typeof(NullabilitySure));
        var mixed = warehouse.GetLocalTypeDefByType(typeof(NullabilityMixed)).Properties;

        Assert.Equal(before, (Tru.FromType(typeof(string), warehouse)!.Nullable, ((TruComposite)Tru.FromType(typeof(string[]), warehouse)!).SubTypes[0].Nullable));
        Assert.NotSame(mixed[0].ValueType, mixed[1].ValueType);
        Assert.NotSame(Tru.FromType(typeof(string), warehouse), mixed[0].ValueType);
    }
}
