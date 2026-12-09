#nullable enable
using System;
using System.Collections.Generic;
using Esiur.Core;
using Esiur.Protocol;

namespace Esiur.Data.Types;

/// <summary>
/// The well-known definitions (docs/tensor-quantized.md, "Well-known definitions"): TypeDefs every
/// library carries built in, with an id in the reserved range <c>0xFFFFFFFFFFFFFF00</c> to
/// <c>0xFFFFFFFFFFFFFFFF</c>, and a name, a kind and members fixed by the protocol documents, not
/// derived by reflection. The table is one per process and independent of any warehouse: every
/// warehouse resolves the ids and the types of the table to the same instances, so a declared and
/// a received well-known record match by reference.
/// <para>
/// A well-known definition is referenced as <c>LocalType64</c>, on a connection or not, and is
/// never fetched, cached per domain or synced. Its <c>TypeDefInfo</c> is a fixed constant, which is
/// what <c>TypeDefById</c> answers.
/// </para>
/// <para>
/// A well-known definition is frozen at 4.0: peers know it from their library, not from each
/// other, so its fields are never changed. A later form is a new definition with a new id.
/// </para>
/// </summary>
public static class WellKnownTypeDefs
{
    /// <summary>The first TypeDef id of the range reserved for well-known definitions.</summary>
    public const ulong FirstId = 0xFFFFFFFFFFFFFF00;

    /// <summary>The last TypeDef id of the reserved range.</summary>
    public const ulong LastId = 0xFFFFFFFFFFFFFFFF;

    /// <summary>The id of <c>Esiur.QuantizedTensor</c>.</summary>
    public const ulong QuantizedTensorId = 0xFFFFFFFFFFFFFF01;

    /// <summary>The name of the well-known record <see cref="Data.QuantizedTensor"/>.</summary>
    public const string QuantizedTensorName = "Esiur.QuantizedTensor";

    // The fixed TypeDefInfo of Esiur.QuantizedTensor (docs/tensor-quantized.md, "The fixed
    // TypeDefInfo"), as the wellKnown section of tensor-v1.json pins it. These bytes are the
    // constant: no library composes its own.

    // The canonical form of docs/typedef-sync.md: Id 0 and no Signature.
    const string QuantizedTensorCanonical =
        "910149900146510301c91008000801080208040806080708080809d1012e09010800491545736975722e5175616e7469" +
        "7a656454656e736f72080152010b8824510301c90c080008010802080308040805c911080049044178697309008a0183" +
        "09000900c826c90c080008010802080308040805c91608014909426c6f636b53697a6509008a010809000900c824c90c" +
        "080008010802080308040805c914080249075061636b696e6709008a010309000900c824c90c08000801080208030804" +
        "0805c914080349055363616c6509008a03490aff09000900c823c90c080008010802080308040805c913080449065661" +
        "6c75657309008a010109000900c822c90c080008010802080308040805c91208054905576964746809008a0108090009" +
        "00c826c90c080008010802080308040805c916080649095a65726f506f696e7409008a010109000900424242";

    // The TypeDefById answer: the id and the signature in place.
    const string QuantizedTensorAnswer =
        "91015b900158510301c91208000801080208040806080708080809080ad1013e09012001ffffffffffffff4915457369" +
        "75722e5175616e74697a656454656e736f72080152010b8824510301c90c080008010802080308040805c91108004904" +
        "4178697309008a018309000900c826c90c080008010802080308040805c91608014909426c6f636b53697a6509008a01" +
        "0809000900c824c90c080008010802080308040805c914080249075061636b696e6709008a010309000900c824c90c08" +
        "0008010802080308040805c914080349055363616c6509008a03490aff09000900c823c90c0800080108020803080408" +
        "05c9130804490656616c75657309008a010109000900c822c90c080008010802080308040805c9120805490557696474" +
        "6809008a010809000900c826c90c080008010802080308040805c916080649095a65726f506f696e7409008a01010900" +
        "090042424220c9ca59f651860602";

    // SHA-256 of the canonical form, its first 8 bytes read little-endian (docs/typedef-sync.md).
    const ulong QuantizedTensorSignature = 0x02068651F659CAC9;

    static readonly Lazy<WellKnownTypeDef> quantizedTensor = new(() => new WellKnownTypeDef(
        QuantizedTensorId,
        QuantizedTensorName,
        typeof(QuantizedTensor),
        new (string, Tru)[]
        {
            // The order of the table in docs/tensor-quantized.md, "QuantizedTensor". Frozen.
            ("Axis", new TruPrimitive(TruIdentifier.UInt8, true, typeof(byte?))),
            ("BlockSize", new TruPrimitive(TruIdentifier.UInt32, false, typeof(uint))),
            ("Packing", new TruPrimitive(TruIdentifier.UInt8, false, typeof(byte))),
            ("Scale", new TruTensor(TruIdentifier.Float32, false)),
            ("Values", new TruPrimitive(TruIdentifier.Dynamic, false, typeof(object))),
            ("Width", new TruPrimitive(TruIdentifier.UInt32, false, typeof(uint))),
            ("ZeroPoint", new TruPrimitive(TruIdentifier.Dynamic, false, typeof(object))),
        },
        FromHex(QuantizedTensorCanonical),
        FromHex(QuantizedTensorAnswer),
        QuantizedTensorSignature));

    /// <summary>The definition of <see cref="Data.QuantizedTensor"/>, <c>Esiur.QuantizedTensor</c>.</summary>
    public static LocalTypeDef QuantizedTensor => quantizedTensor.Value;

    /// <summary>Whether <paramref name="id"/> is in the range reserved for well-known definitions.</summary>
    public static bool IsWellKnown(ulong id) => id >= FirstId;

    /// <summary>Whether <paramref name="typeDef"/> is one of the built-in well-known definitions.</summary>
    public static bool IsWellKnown(TypeDef? typeDef) => typeDef is WellKnownTypeDef;

    /// <summary>The definitions of the table.</summary>
    public static IEnumerable<LocalTypeDef> All
    {
        get
        {
            yield return QuantizedTensor;
        }
    }

    /// <summary>The well-known definition with this id, or null when the id is not one this library has.</summary>
    public static LocalTypeDef? GetById(ulong id)
        => id == QuantizedTensorId ? QuantizedTensor : null;

    /// <summary>The well-known definition of a CLR type, or null when the type is not one.</summary>
    public static LocalTypeDef? GetByType(Type? type)
        => type == typeof(QuantizedTensor) ? QuantizedTensor : null;

    /// <summary>The well-known definition of this name, or null.</summary>
    public static LocalTypeDef? GetByName(string? name)
        => name == QuantizedTensorName ? QuantizedTensor : null;

    /// <summary>
    /// The definition a reference to an id in the reserved range stands for. A reader calls it
    /// before the warehouse and before any fetch.
    /// </summary>
    /// <exception cref="Exception">
    /// <c>TypeDef 18446744073709551361 is well-known and is referenced as LocalType64.</c> for a
    /// remote reference, and <c>TypeDef 18446744073709551362 is reserved and not known here.</c> for
    /// an id with no built-in definition.
    /// </exception>
    internal static LocalTypeDef Resolve(ulong id, bool remote)
    {
        if (remote)
            throw new Exception($"TypeDef {id} is well-known and is referenced as LocalType64.");

        return GetById(id) ?? throw new Exception($"TypeDef {id} is reserved and not known here.");
    }

    /// <summary>
    /// The fixed <c>TypeDefInfo</c> of a well-known definition in its canonical form (<c>Id</c> 0,
    /// no <c>Signature</c>), from which its signature is computed; null for an id with none.
    /// </summary>
    public static byte[]? GetCanonicalInfo(ulong id)
        => GetById(id) is WellKnownTypeDef definition ? (byte[])definition.Canonical.Clone() : null;

    /// <summary>
    /// The fixed <c>TypeDefInfo</c> of a well-known definition as <c>TypeDefById</c> answers it;
    /// null for an id with none.
    /// </summary>
    public static byte[]? GetInfo(ulong id)
        => GetById(id) is WellKnownTypeDef definition ? (byte[])definition.Answer.Clone() : null;

    /// <summary>
    /// The error of a definition for an id in the reserved range that a peer sent or would be
    /// asked for: a library takes nothing from a peer for a well-known id.
    /// </summary>
    internal static AsyncException FromPeerError(ulong id) => new WellKnownFromPeerException(id);

    /// <summary>The error of a registration that would take an id in the reserved range.</summary>
    internal static Exception ReservedIdError(ulong id)
        => new InvalidOperationException($"TypeDef id {id} is reserved for well-known definitions.");

    /// <summary>The error of a local definition that would take the name of a well-known one.</summary>
    internal static Exception ReservedNameError(string name)
        => new InvalidOperationException($"TypeDef name {name} is reserved for a well-known definition.");

    static byte[] FromHex(string hex)
    {
        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        return bytes;
    }
}

/// <summary>A definition for an id in the reserved range, refused when a peer sends it or would be asked for it.</summary>
internal sealed class WellKnownFromPeerException : AsyncException
{
    internal WellKnownFromPeerException(ulong id)
        : base(ErrorType.Management, (ushort)ExceptionCode.ParseError,
            $"TypeDef {id} is well-known and is never taken from a peer.")
    {
    }
}

/// <summary>
/// A well-known definition: a <see cref="LocalTypeDef"/> with a fixed id that no warehouse
/// registers, answered from its fixed <c>TypeDefInfo</c>.
/// </summary>
internal sealed class WellKnownTypeDef : LocalTypeDef
{
    internal readonly byte[] Canonical;
    internal readonly byte[] Answer;

    internal WellKnownTypeDef(ulong id, string name, Type definedType, (string Name, Tru Type)[] fields,
        byte[] canonical, byte[] answer, ulong signature)
        : base(id, name, TypeDefKind.Record, definedType, fields)
    {
        Canonical = canonical;
        Answer = answer;
        _signature = signature;
    }

    /// <summary>The pinned signature, never computed from a <c>TypeDefInfo</c> this library composes.</summary>
    public override ulong Signature => _signature;

    /// <summary>The fixed <c>TypeDefInfo</c>, never built by <c>TypeDefInfo.FromTypeDef</c>.</summary>
    public override byte[] Compose(EpConnection connection) => (byte[])Answer.Clone();
}
