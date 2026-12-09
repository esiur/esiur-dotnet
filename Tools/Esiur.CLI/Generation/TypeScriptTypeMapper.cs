using Esiur.Data;
using Esiur.Data.Types;

namespace Esiur.CLI.Generation;

/// <summary>
/// Maps a wire-level <see cref="Tru"/> type representation onto the closest
/// TypeScript type that esiur-ts's runtime actually decodes it into (e.g.
/// 64-bit integers become `bigint`, not `number` — see
/// esiur-ts/src/data/DataDeserializer.ts) so generated stubs match runtime
/// values, not just wire shape.
/// </summary>
public static class TypeScriptTypeMapper
{
    /// <param name="names">Maps a referenced TypeDef's id to the identifier name
    /// it was declared under (see <see cref="TypeScriptStubGenerator"/>) — a
    /// TypeDef's own <c>Name</c> is often a fully-qualified CLR name like
    /// <c>MyApp.Server.Counter</c>, not a valid TypeScript identifier.</param>
    public static string Map(Tru? type, IReadOnlyDictionary<ulong, string> names)
    {
        if (type is null) return "unknown";
        var mapped = MapCore(type, names);
        return type.Nullable && mapped != "void" ? $"{mapped} | null" : mapped;
    }

    static string MapCore(Tru type, IReadOnlyDictionary<ulong, string> names) => type switch
    {
        // esiur-ts has the well-known record built in, as its QuantizedTensor class (exported
        // from "esiur"); no interface is generated for it.
        TruTypeDef { TypeDef.Id: WellKnownTypeDefs.QuantizedTensorId } => "QuantizedTensor",
        TruTypeDef { TypeDef: not null } reference =>
            names.TryGetValue(reference.TypeDef.Id, out var name) ? name : "unknown",
        TruTypeDef => "unknown",
        // esiur-ts decodes every tensor as its `Tensor` class (exported from "esiur"), whose
        // element type and shape are runtime values. The declared ones go into the member's
        // documentation comment: see DescribeTensors.
        TruTensor => "Tensor",
        // A ragged tensor is esiur-ts's `RaggedTensor` class (exported from "esiur"), documented
        // the same way (docs/tensor-ragged.md, ".NET").
        TruRagged => "RaggedTensor",
        TruComposite composite => MapComposite(composite, names),
        TruPrimitive primitive => MapPrimitive(primitive.Identifier),
        _ => "unknown",
    };

    static string MapComposite(TruComposite composite, IReadOnlyDictionary<ulong, string> names) =>
        composite.Identifier switch
        {
            TruIdentifier.TypedList => $"{Map(composite.SubTypes[0], names)}[]",
            TruIdentifier.TypedMap =>
                $"Map<{Map(composite.SubTypes[0], names)}, {Map(composite.SubTypes[1], names)}>",
            TruIdentifier.Tuple2 or TruIdentifier.Tuple3 or TruIdentifier.Tuple4
                or TruIdentifier.Tuple5 or TruIdentifier.Tuple6 or TruIdentifier.Tuple7 =>
                $"[{string.Join(", ", composite.SubTypes.Select(sub => Map(sub, names)))}]",
            _ => "unknown",
        };

    static string MapPrimitive(TruIdentifier identifier) => identifier switch
    {
        TruIdentifier.Void => "void",
        TruIdentifier.Dynamic => "unknown",
        TruIdentifier.Bool => "boolean",
        TruIdentifier.Char => "string",
        TruIdentifier.UInt8 or TruIdentifier.Int8
            or TruIdentifier.UInt16 or TruIdentifier.Int16
            or TruIdentifier.UInt32 or TruIdentifier.Int32
            or TruIdentifier.Float16 or TruIdentifier.BFloat16
            or TruIdentifier.Float8E4M3 or TruIdentifier.Float8E5M2
            or TruIdentifier.Float32 or TruIdentifier.Float64 => "number",
        // esiur-ts decodes 64-bit integers as `bigint` to avoid precision loss.
        TruIdentifier.Int64 or TruIdentifier.UInt64 => "bigint",
        // esiur-ts decodes Decimal as its own Decimal128 class (exported from "esiur").
        TruIdentifier.Decimal => "Decimal128",
        TruIdentifier.String => "string",
        TruIdentifier.DateTime => "Date",
        TruIdentifier.RawData => "Uint8Array",
        TruIdentifier.Resource => "unknown",
        TruIdentifier.Record => "unknown",
        TruIdentifier.List => "unknown[]",
        TruIdentifier.Map => "Map<unknown, unknown>",
        _ => "unknown",
    };

    /// <summary>True when any type reachable from <paramref name="type"/> maps to Decimal128,
    /// so the emitter knows whether to import it.</summary>
    public static bool UsesDecimal128(Tru? type) => type switch
    {
        null => false,
        TruPrimitive primitive => primitive.Identifier == TruIdentifier.Decimal,
        TruComposite composite => composite.SubTypes.Any(UsesDecimal128),
        _ => false,
    };

    /// <summary>True when any type reachable from <paramref name="type"/> is the well-known
    /// <c>Esiur.QuantizedTensor</c>, so the emitter knows whether to import it.</summary>
    public static bool UsesQuantizedTensor(Tru? type) => type switch
    {
        null => false,
        TruTypeDef { TypeDef.Id: WellKnownTypeDefs.QuantizedTensorId } => true,
        TruComposite composite => composite.SubTypes.Any(UsesQuantizedTensor),
        _ => false,
    };

    /// <summary>True when any type reachable from <paramref name="type"/> is a tensor, so the
    /// emitter knows whether to import <c>Tensor</c>.</summary>
    public static bool UsesTensor(Tru? type) => type switch
    {
        null => false,
        TruTensor => true,
        TruComposite composite => composite.SubTypes.Any(UsesTensor),
        _ => false,
    };

    /// <summary>True when any type reachable from <paramref name="type"/> is a ragged tensor, so
    /// the emitter knows whether to import <c>RaggedTensor</c>.</summary>
    public static bool UsesRaggedTensor(Tru? type) => type switch
    {
        null => false,
        TruRagged => true,
        TruComposite composite => composite.SubTypes.Any(UsesRaggedTensor),
        _ => false,
    };

    /// <summary>
    /// The wire type of a declaration that involves a tensor or a ragged tensor, for example
    /// <c>Tensor&lt;Float32&gt;[*,768]</c>, <c>Tensor&lt;Float32&gt;[768][]</c> or
    /// <c>Ragged&lt;Int32&gt;[*,~,768]</c>, or null when it involves none. The TypeScript type says
    /// only <c>Tensor</c> or <c>RaggedTensor</c>, so this is what tells the reader of a generated
    /// stub which element type and shape the member takes.
    /// </summary>
    public static string? DescribeTensors(Tru? type)
        => UsesTensor(type) || UsesRaggedTensor(type) ? Describe(type!) : null;

    static string Describe(Tru type)
    {
        // A tensor or ragged descriptor prints itself, nullable marker included.
        if (type is TruTensor tensor)
            return tensor.ToString();

        if (type is TruRagged ragged)
            return ragged.ToString();

        var text = type switch
        {
            TruComposite { Identifier: TruIdentifier.TypedList } list => $"{Describe(list.SubTypes[0])}[]",
            TruComposite { Identifier: TruIdentifier.TypedMap } map =>
                $"Map<{Describe(map.SubTypes[0])}, {Describe(map.SubTypes[1])}>",
            TruComposite tuple => $"({string.Join(", ", tuple.SubTypes.Select(Describe))})",
            TruTypeDef { TypeDef: not null } reference => reference.TypeDef.Name,
            _ => type.Identifier.ToString(),
        };

        return type.Nullable ? text + "?" : text;
    }
}
