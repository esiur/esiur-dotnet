# Quantized tensors: `Float8` elements and the `QuantizedTensor` record

Status: implemented in all four libraries. Workstream B of `ml-roadmap.md`. Where this design was
silent, the implementations settled the point, and the text below says how.

Changed on 2026-12-10 by `pre-freeze-changes.md`: the record has six fields (`Blocks` replaces
`Axis` and `BlockSize`), `Scale` is declared `Dynamic` and may be `Float16`, `BFloat16`, `Float32`
or `Float64`, and rule 0 goes by wire type. The text below is the record as it now stands;
decisions 3 and 8 say what they were. All four libraries have the change; esiur-ts produced the
fixture.

A wire change, and part of the baseline of protocol version 2 (see "Compatibility"). Applies to all
four libraries.

Names below are written in .NET style (`PascalCase`); TypeScript uses the same names in
`camelCase` where they are members, Python in `snake_case`, Go in `PascalCase`. One exception: the
fields of `QuantizedTensor` are named `Blocks`, `Packing`, `Scale`, `Values`, `Width`
and `ZeroPoint` in every library, in its built-in definition, in its class and in its JSON form,
because the TypeScript and Python record codecs read and set a field by its wire name
(`bag[pt.name]`, `getattr(value, prop.name)`) and the names are part of the fixed `TypeDefInfo`.

## Decisions for the owner

Accepted as recommended by the owner on 2026-12-09, all ten. Items 1 and 10 are the owner's
decisions 1 and 3 of `ml-roadmap.md`. Item 2 is the question the roadmap leaves to whichever of B, C
and F runs first: where well-known records live and how a library ships a type definition it did
not get from a peer. The FP8 element types (items 4 and 5, and item 10 for Python) do not depend
on items 1 to 3 and were built first; the record, the well-known definitions and the conversions
followed. Item 6 (packing) and items 7 to 9 are about the record and depend on items 1 and 3.

1. **Container for quantized values: a record** (roadmap decision 1). Scale, zero point, blocks
   and packing travel in a well-known record, `QuantizedTensor`, beside the tensor of
   quantized values. The tensor descriptor is not changed. The alternatives, parameters in the
   descriptor (element bit 7) and annotations alone, are compared under "Choice of form". The
   descriptor form has one real advantage, an update of values and scale in one region and one
   revision; open question 1 keeps it reachable. Recommended: the record.
2. **How a library knows the record without a peer: a reserved range of 64-bit TypeDef ids.**
   TypeDef ids `0xFFFFFFFFFFFFFF00` to `0xFFFFFFFFFFFFFFFF` are reserved for **well-known
   definitions**, which every library builds into its type table with the same id, name, members
   and order. `QuantizedTensor` is `0xFFFFFFFFFFFFFF01`; `0x…FF00` stays unused. A well-known
   definition is referenced as `LocalType64`, and is never fetched, cached per domain or synced. No
   id counter moves in any library, and no existing id changes meaning. Alternatives:
   * small ids (1 to 31) with every counter starting at 32: a reference is 2 bytes instead of 9,
     but six counters move in four libraries (Python and Go have two each), explicit small ids in
     Python and Go become errors, and every fixture entry that uses a small id is regenerated:
     `LeasedLayer` is TypeDef id 1 in `leasedCalls` and `leasedReplies` of `tensor-v1.json`, and
     `Point` is id 1 in `ts-typedef-vectors.json`. A preview peer would also decode `LocalType8 1`
     as its own first type instead of failing;
   * a TRU of its own for "well-known definition nn": it spends one of `0x4C`–`0x4F`, which the
     roadmap keeps unassigned, and a parser and composer case in four libraries;
   * no well-known record: each application declares its own. It costs nothing in the libraries,
     but a contract cannot name "a quantized tensor" the same way twice, and Python and Go cannot
     decode a record from a peer's definitions today.

   Recommended: the reserved range. Seven extra bytes per record value are nothing beside the
   tensor it carries. C and F use the same range if they choose records.
3. **The fields: six, in a fixed order.** `Blocks`, `Packing`, `Scale`, `Values`, `Width`,
   `ZeroPoint`. Changed on 2026-12-10 by `pre-freeze-changes.md`; the decision of 2026-12-09 was
   seven fields, with `Axis` (`UInt8?`) and `BlockSize` (`UInt32`) where `Blocks` is now. `Blocks`
   has one block size per dimension, so one rule covers the three forms the seven fields had (per
   tensor, per axis, blocked along one axis) and blocks in two or more dimensions, the block-wise
   FP8 weight checkpoints (`weight_block_size [128, 128]`, a scale of shape `[out/128, in/128]`),
   which the seven fields could only carry with each scale repeated 128 times. The roadmap names
   four fields; blocks (ONNX `QuantizeLinear` from opset 21, GPTQ and AWQ group-wise weights, the
   MX formats) and `Packing` with `Width` (packed 4-bit values) are in the record because a
   well-known definition is frozen at 4.0: a later form is a new definition with a new id, never a
   changed one. The order is the one fixed by the table under "`QuantizedTensor`", which happens
   to be alphabetical; every library builds the definition by hand in that order, and a later
   well-known definition fixes its own order the same way, not by sorting. The id stays
   `0xFFFFFFFFFFFFFF01`: no release contains the seven-field definition.
4. **Which E4M3.** `Float8E4M3 = 0x1A` is the E4M3 of the OCP 8-bit floating point specification:
   bias 7, no infinities, NaN only at `S.1111.111`, largest finite 448. PyTorch and ONNX call it
   `float8_e4m3fn` and `FLOAT8E4M3FN`; ml_dtypes also has a different, IEEE-like `float8_e4m3` with
   infinities, which is not this type. The identifier keeps the name the roadmap reserved; the JSON
   `dtype` is `float8_e4m3fn`, so the text names the variant exactly, and Python refuses
   `float8_e4m3` by name. `Float8E5M2 = 0x1B` is OCP E5M2 (`float8_e5m2`). The FNUZ variants (bias
   8 and 16, NaN `0x80`) are not element types and are refused, never mapped. The alternative
   renames the identifier `Float8E4M3FN` in four libraries, which is free to do now. Recommended:
   keep `Float8E4M3`.
5. **Narrowing is non-saturating by default.** A library function that narrows a binary64 or
   `Float32` number to FP8 rounds to nearest even, once, and follows the OCP non-saturating mode:
   overflow and infinity become NaN in E4M3 and an infinity in E5M2. This is the IEEE behaviour of
   the other float elements (a `BFloat16` overflows to infinity) and the default of ml_dtypes.
   Every library has a narrowing helper from binary64 that takes `saturate`, which clamps to the
   largest finite value (a `Float32` widens to binary64 exactly, so the same helper serves it);
   shorthands without the flag (.NET's explicit casts, Go's `Float8E4M3From(float32)`) use the
   default. The ONNX conversion in Python passes `saturate = true`, ONNX's default. The default is
   also what a library applies on its own, in two places: the JSON nested-array reader, and Casting
   rule 2 of `tensor-type.md` (a list of numbers given for a declared FP8 tensor), on the sender and
   on the receiver. Both exist only in .NET and TypeScript; Python and Go port neither and refuse a
   list for a declared tensor, as they do today. The alternative, saturating by default as ONNX does, makes `1000` in a JSON
   array or in such a list read as 448 without a word. Recommended: non-saturating by default (open
   question 4).
6. **Sub-byte elements are not element types.** Packed 4-bit values travel as `UInt8` with the
   packing named in `Packing` (`Int4`, `UInt4`, `Float4E2M1`), packed along the last dimension with
   each row padded to a whole byte, and the logical length of that dimension in `Width`. This keeps
   the roadmap's recommendation (no sub-byte element type, no change to "content length = product of
   sizes"). The alternative, packing the flat sequence as ONNX `raw_data` does, makes a row of odd
   width start in the middle of a byte, so no region of `Values` is a row. Recommended: rows padded
   to a byte; the ONNX conversion repacks.
7. **`Values` and `ZeroPoint` are declared `Dynamic`.** The tensor descriptor requires an element
   type, and these two fields hold tensors of several element types. The record is checked by rules
   of its own when it is set or sent and when it reaches a member ("Validation"). The alternative,
   an "any element" tensor declaration, is a codec change in four libraries and in `Accepts`; it is
   worth it only if C or F needs it too. Recommended: `Dynamic`.
8. **`Scale` is a tensor of `Float16`, `BFloat16`, `Float32` or `Float64`**, and the field is
   declared `Dynamic`, as `Values` and `ZeroPoint` are. Changed on 2026-12-10 by
   `pre-freeze-changes.md`; the decision of 2026-12-09 was `Float32` only, declared
   `Tensor<Float32>`, which narrowed the binary64 scales of PyTorch and lost the type of an ONNX
   `Float16` or `BFloat16` scale. A scale now keeps its type and its bits. All four widen to
   binary64 exactly, so dequantization has one rule for them ("Dequantization").
9. **No region of a record.** A property of type `QuantizedTensor` is loaded and notified whole,
   and has no region and no head; the stores refuse a resource that has one in this version (see "Properties,
   regions, the journal and storage"). A contract that needs regions, large values or persistence
   declares the quantized values as a tensor property of their own and the parameters in a second
   property. A
   change of both is then two revisions (open question 1). The alternative extends the head
   positions of `tensor-large.md` and the region requests to a field of a record-typed property,
   which is a change to K's rules for every record. Recommended: no region of a record.
10. **`ml_dtypes` stays optional** (roadmap decision 3). It is already the extra `ml` of
    esiur-python, added by workstream A for `BFloat16`. esiur-python hands FP8 tensors to NumPy as
    `ml_dtypes.float8_e4m3fn` and `ml_dtypes.float8_e5m2` when it can import ml_dtypes, and keeps
    them as a `Tensor` otherwise, never as `uint8`. `torch` and `onnx` are never dependencies, not
    even optional ones: the conversions take and return NumPy arrays and PyTorch tensors, and import
    `torch` only inside the function that needs it. Recommended as written.

## Why

FP8 and int8 weights, activations and KV caches are standard for inference, and FP8 for parts of
training. Int8 and UInt8 elements travel today. Two things are missing:

* **FP8 elements.** An FP8 tensor has to be widened to `Float16` or `BFloat16`, twice its size,
  or sent as `UInt8`, which a receiver then reads as integers.
* **A place for the quantization parameters.** A quantized tensor is meaningless without its
  scale, and often its zero point and the axis the scale runs along. Today a contract invents its
  own record or a set of loose arguments, and every pair of peers agrees on it by hand. Open
  question 3 of `tensor-type.md` proposed member annotations. Those fit parameters fixed by the
  contract and fail for parameters that change with the value: a KV cache quantized per batch, a
  calibration that runs on the node, weights reloaded with new scales.

## Goals and non-goals

Goals:

* Two element types, `Float8E4M3` and `Float8E5M2`, carried as the bits they have.
* Conversions between FP8 and `Float32` and binary64 in each library, with one rounding rule.
* One record that every library knows without asking a peer, holding the values and their
  parameters, in the forms ONNX `QuantizeLinear` and PyTorch use: per tensor, per axis and blocked,
  in one dimension or several, with 4-bit values packed.
* A conversion in esiur-python between the record and PyTorch quantized tensors and ONNX
  `QuantizeLinear` / `DequantizeLinear` parameters, documented and tested.
* A rule for where a library keeps definitions it did not get from a peer, which C and F follow.

Non-goals (see "Deferred, and why that is safe" for each):

* Arithmetic on FP8 values. Every library widens and computes there. The libraries do not quantize
  or dequantize on the wire; `Dequantize` is a helper for code that wants it.
* FP8 as a value of its own or in a typed list. As `Float16` and `BFloat16`, the types exist only
  as tensor elements.
* The FNUZ variants, `float8_e4m3` (IEEE-like), `float8_e3m4`, `float8_e8m0fnu` and the other
  formats ml_dtypes has.
* Sub-byte element types (decision 6).
* Parameters in the tensor descriptor, and a convention for parameters in member annotations.
* A region of a record-typed property, or a head in a field of one (decision 9), and one revision
  for a change of values and scale.
* Validating the numbers: the codec never reads elements, so a negative or NaN scale travels.

## Choice of form

The roadmap leaves two forms open for the parameters. A third, annotations alone, is what open
question 3 of `tensor-type.md` proposed.

| | Record (`QuantizedTensor`) | Parameters in the descriptor | Annotations alone |
|---|---|---|---|
| Parameters that change with the value | yes | yes | no |
| A contract can state "Int8, per channel on axis 0" | no; it states `QuantizedTensor` | yes | yes, as text |
| Values and scale changed in one region and one revision | no: two properties, two revisions | yes | no |
| Codec change | none beyond well-known ids | every parser and composer, `Match`, `Accepts`, `TypeOfTarget`, `ToString` and its Go parser, `TensorHead`, lease heads, the chunk planner | none |
| Stored form, chunked-storage manifest, JSON | unchanged; the record is an ordinary record (which the stores refuse for now) | every one gains members | unchanged |
| Cost for tensors that are not quantized | none | every descriptor parser handles the variable part | none |

**Parameters in the descriptor.** The bits are reserved for it: `protocol-compatibility.md` keeps
element bit 7 and rank 9 to 254 for an extended descriptor. A descriptor
`49 | 0x80 + element | rank | sizes | parameters` would carry axis, a scale tensor and a zero-point
tensor. Two things weigh against it. First, the parameters change: a KV cache gets new scales with
every batch, so the descriptor of a declaration could only say that there are parameters, and the
value's descriptor would carry them. A value's descriptor is then no longer a few bytes that
`Match` compares and `TypeOfTarget` can drop; it is a value of its own, and every place that builds
a descriptor from element type and shape (the value composer, heads, lease heads, region
notifications, `TensorHead.Of`, in each of the four libraries) needs the parameters too. Second, a
region update would need a rule for parameter entries it covers in part, a new class of refusal,
and lease chunks would repeat parameter slices and need a check that the copies agree.

What only that form gives is the KV-cache append in one revision: new rows and their scales in one
`PropertyRegionModified`. With the record form, a contract that appends to a quantized cache uses
the split layout: a region of the values property and a region of the scales property, two
revisions, and a reader between them sees new values with an old scale entry (open question 1). Element bit 7 stays free, so the descriptor form
can still be added if that gap must be closed on the wire.

**Annotations alone** fail the KV cache and the calibration case and are text.

**The record** costs one well-known definition and the rule for shipping it, which C and F reuse.

## Wire

### Element types

| Element type | TRU id | Bytes | Format |
|---|---|---|---|
| `Float8E4M3` | `0x1A` | 1 | OCP E4M3: 1 sign bit, 4 exponent bits with bias 7, 3 fraction bits. No infinities. |
| `Float8E5M2` | `0x1B` | 1 | OCP E5M2: 1 sign bit, 5 exponent bits with bias 15, 2 fraction bits. The upper byte of an IEEE-754 binary16. |

Both are primitive TRU identifiers from the range `protocol-compatibility.md` reserved for new
numeric element types; `0x1C`–`0x1F` stay reserved. They are valid only as the element of a
tensor, like `Float16` and `BFloat16`. A parser rejects them as a TRU of their own, as the element
of a typed list, as the value of a typed map and inside a tuple, with the message every library
gives for the other two: `Float8E4M3 is valid only as the element type of a tensor.` (and
`Float8E5M2 ...`). The rules of every element hold: row-major, no padding, never nullable, content
length equal to the product of the sizes. An element is one byte, so endianness does not arise.

| Value | `Float8E4M3` | `Float8E5M2` |
|---|---|---|
| 1.0 | `38` | `3C` |
| 0.5 | `30` | `38` |
| -2.0 | `C0` | `C0` |
| largest finite | `7E` = 448 | `7B` = 57344 |
| smallest normal | `08` = 2^-6 | `04` = 2^-14 |
| smallest subnormal | `01` = 2^-9 | `01` = 2^-16 |
| -0.0 | `80` | `80` |
| +Infinity, -Infinity | none | `7C`, `FC` |
| NaN | `7F`, `FF` (only these) | `7D`, `7E`, `7F` and the same with the sign set |

`Tensor<Float8E4M3>[4]` holding 1, -2, 448 and NaN:

```
88 0B                       Typed, one length byte, 11 bytes follow
49 1A 01 04 00 00 00        Tensor<Float8E4M3>, rank 1, size 4
38 C0 7E 7F                 1   -2   448   NaN
```

`Tensor<Float8E5M2>[5]` holding 1, -2, 57344, +Infinity and NaN:

```
88 0C
49 1B 01 05 00 00 00
3C C0 7B 7C 7E
```

The declaration `Tensor<Float8E4M3>[*, 4096]` is `49 1A 02 FF FF FF FF 00 10 00 00`.

### Well-known definitions

A **well-known definition** is a TypeDef that every library carries built in, with an id in the
reserved range, a name, a kind and members fixed by the documents of this protocol, not derived by
reflection. Each node has them in its type table from the start, a Python or Go client without a
warehouse included.

| Id | Name | Kind | Defined by |
|---|---|---|---|
| `0xFFFFFFFFFFFFFF00` | unused | | |
| `0xFFFFFFFFFFFFFF01` | `Esiur.QuantizedTensor` | Record | this document |
| `0xFFFFFFFFFFFFFF02`–`…FF` | reserved | | F, if it chooses records (C chose a TRU, `0x4A`, in `tensor-ragged.md`) |

Rules:

* **References.** A writer writes a well-known definition as `LocalType64` and its id,
  `46 01 FF FF FF FF FF FF FF` (`C6 …` when nullable), on a connection or not. This changes .NET
  and TypeScript, which write their own definitions as `RemoteType` on a connection. "Local" is the
  accurate word: the id means the same definition to the receiver.
* **Reading.** A reader that meets `LocalType64` with an id in the range takes the definition from
  its built-in table, before the warehouse or registry and before any fetch. It never sends
  `TypeDefById` for it. An id in the range that it has no built-in for (a later well-known
  definition) is a parse error:
  `TypeDef 18446744073709551362 is reserved and not known here.` `RemoteType64` with an id in the
  range is a parse error too, since no conforming writer produces it and one reference has one
  encoding: `TypeDef 18446744073709551361 is well-known and is referenced as LocalType64.` A
  reference of a narrower width cannot carry such an id. A fetch asked for with an id in the range
  (TypeScript `fetchTypeDef`, and its equivalents) sends nothing and fails locally with Management
  `ParseError` and `TypeDef 18446744073709551361 is well-known and is never taken from a peer.`
* **Ids.** The id counters do not change: .NET `Warehouse._typeDefsCounter`, TypeScript
  `Warehouse.typeDefCounter`, Python `TypeRegistry` and `Warehouse._type_counter`, Go `TypeRegistry`
  and `Warehouse.typeCounter` count from 1 and never reach the range. An explicit id in the range
  (Python `register_record(..., id=)` and `add`, Go `RegisterRecord(..., id)` and `Add`, .NET
  `RegisterDynamicTypeDef`) is refused:
  `TypeDef id 18446744073709551361 is reserved for well-known definitions.` A local type, class or
  enum, with the name of a well-known definition is refused too:
  `TypeDef name Esiur.QuantizedTensor is reserved for a well-known definition.` TypeScript has no
  explicit-id registration, so there only the name check can fire. Every library already holds a full 64-bit id:
  .NET `TypeDef.Id` is `ulong`, TypeScript ids are `bigint`, Go `TruTypeDef.TypeID` is `uint64`,
  and Python's `TruTypeDef` accepts any id below 2^64. Go's `TypeDefById` handler is the one
  reader that narrows it today (see "Go").
* **`TypeDefById`** answers for a well-known id with the fixed `TypeDefInfo` below, as for any
  other id, so a peer that is not one of these libraries can still ask. No library sends it for an
  id in the range. The node answers it before it looks for a warehouse or registry, so a client
  without one answers too; an id in the range with no built-in definition is answered
  `TypeDefNotFound`. `TypeDefByResourceId` never returns one, since a well-known definition is never
  a resource type. `TypeDefIdsByNames` does not resolve the name of a well-known definition: its id
  needs no lookup.
* **`LinkTypeDefs`** never includes a well-known definition: the node leaves ids in the range out
  of the dependencies it returns, as the definition needs no fetch.
* **Sync and caching.** Well-known definitions are not cached per domain and never appear in
  `SyncTypeDefs` (`typedef-sync.md`); name and members are the same everywhere by definition. A
  library that receives a definition for an id in the range, from any request, takes nothing from
  it: it never parses it into a `RemoteTypeDef` or puts it in a domain cache, and uses its built-in.
  A `LinkTypeDefs` reply that carries one is read with that payload skipped. A `TypeDefById` or
  `TypeDefByResourceId` reply that carries one fails its request with Management `ParseError` and
  `TypeDef 18446744073709551361 is well-known and is never taken from a peer.` In `SyncTypeDefs`
  an id in the range counts as removed on both sides: a client never sends one, a move or update
  to or from one is taken as a removal and its bytes are never parsed, and a node answers a cache
  entry with such an id as removed.
* **Tools.** Schema export, the CLI and the type generators read the definition from their own
  library's built-in table, never over the wire.
* **Relays.** A relay forwards a well-known reference unchanged. It resolves the id to its own
  built-in definition, which is not a `RemoteTypeDef` of the upstream domain, so the .NET and
  TypeScript rule that rewrites a peer's definition to the downstream id does not apply.
* **Matching.** In .NET, `TruTypeDef.Match` compares the two `TypeDef` instances by reference
  (`otherComposite.TypeDef != TypeDef`; `TypeDef` defines no equality of its own). There is one
  built-in instance per process, and every reader resolves the id to it, so a declared and a
  received `QuantizedTensor` match. The other libraries compare by id, which is the same.
* **Signature.** A definition that references `QuantizedTensor` hashes the reference as every
  reference is hashed, `LocalType64` and `name64("Esiur.QuantizedTensor")`. The well-known
  definition's own `TypeDefInfo` is the fixed constant below, so its signature is the same in every
  library; the fixture pins the constant and the signature.

**The fixed `TypeDefInfo`.** Every library holds the definition as this constant and answers
`TypeDefById` from it, .NET and TypeScript included; it is never built by `TypeDefInfo.FromTypeDef`
or its equivalents, which in .NET would add `Namespace = "Esiur.Data"` from the CLR type.

| `TypeDefInfo` field | Value |
|---|---|
| `Version` (0x00) | 1 |
| `Id` (0x01) | `0xFFFFFFFFFFFFFF01` in the `TypeDefById` answer; 0 in the canonical form |
| `Name` (0x02) | `Esiur.QuantizedTensor` |
| `Kind` (0x04) | `Record` |
| `Properties` (0x06) | the six fields of the table under "`QuantizedTensor`", in its order |
| `Functions`, `Events`, `Constants` (0x07–0x09) | empty lists |
| `Signature` (0x0A) | the pinned signature, in the `TypeDefById` answer only |
| `Namespace`, `Parent` and every documentation and annotation field (0x03, 0x05, 0x20–0x25) | absent |

Each `PropertyDefInfo` has `Index` 0 to 5, `Name` the field name, `Flags` 0, `ValueType` the
declared TRU of the table, `OrderingControl` 0 (`Strict`), `HistoryControl` 0, and every other
member field, `DefaultValue` included, absent. The fixture pins two byte strings: the canonical
form of `typedef-sync.md` (`Id` 0, no `Signature`), from which the signature is computed, and the
`TypeDefById` answer.

The constant is the encoding esiur-ts composes: the outer structure and each `PropertyDefInfo` are
`TypedMap<UInt8, Dynamic>`, `Flags`, `OrderingControl` and `HistoryControl` are present with the
value 0, `Effects` (0x2C) is absent, and `Functions`, `Events` and `Constants` are empty lists. The
.NET composer writes a nested structure as a plain `Map` (0x46) and would give other bytes and
another signature, which is why no library composes it: each holds the two byte strings of the
fixture's `wellKnown` entry as hex. The signature is that of `typedef-sync.md`, the first 8 bytes of
the SHA-256 of the canonical form read little-endian: 6252933479135212530 (`0x56C6E1DEAC0073F2`).
The two byte strings and the signature were generated again on 2026-12-10 for the six fields; the
signature of the seven-field definition was 145951724519672521 (`0x02068651F659CAC9`).

### `QuantizedTensor`

Kind `Record`, name `Esiur.QuantizedTensor`, id `0xFFFFFFFFFFFFFF01`. Fields in this order:

| # | Field | Declared TRU | Bytes | Meaning |
|---|---|---|---|---|
| 0 | `Blocks` | `TypedList<UInt32>?` | `C8 08` | One item per dimension of the logical shape: the elements one scale covers along that dimension, or 0 when one scale covers all of it. `Null` when the scale is per tensor. |
| 1 | `Packing` | `UInt8` | `03` | How `Values` is packed (table below); 0 when it is not. |
| 2 | `Scale` | `Dynamic` | `01` | The scale: a tensor of `Float16`, `BFloat16`, `Float32` or `Float64`, of any rank. |
| 3 | `Values` | `Dynamic` | `01` | The quantized values: a tensor. |
| 4 | `Width` | `UInt32` | `08` | The logical size of the last dimension when `Packing` is not 0; 0 otherwise. |
| 5 | `ZeroPoint` | `Dynamic` | `01` | A tensor of the shape of `Scale`, or `Null` for zero. |

`Blocks` has the form of the `Offset` and `Size` of a region request: a list of `UInt32`, one per
dimension.

**The shape of `Scale`** is one rule. Take the logical shape `D` and drop every dimension whose
block is 0. Each dimension `d` that is left has the size `ceil(D[d] / Blocks[d])`. With `Blocks`
`Null` every dimension is dropped, and `Scale` has rank 0.

| Form | `Blocks` for values `[4, 6]` | `Scale` | With seven fields |
|---|---|---|---|
| Per tensor | `Null` | rank 0 | `Axis` `Null`, `BlockSize` 0 |
| Per axis 0 | `[1, 0]` | `[4]` | `Axis` 0, `BlockSize` 0 |
| Blocked by 4 along axis 1 | `[1, 4]` | `[4, 2]` | `Axis` 1, `BlockSize` 4 |
| Blocks of 2 by 3 | `[2, 3]` | `[2, 2]` | not possible |

The scale shapes of the three forms the seven fields had are unchanged. The last block along a
dimension may be short: values `[5, 7]` with blocks `[2, 3]` have a scale of `[3, 3]`.

* A list of zeros means what `Null` means, and its scale has rank 0. A writer sends `Null`: the
  helpers of every library (`QuantizedTensor.perAxis` and `blocked` in TypeScript, the conversions
  in Python) never produce a list of zeros. A library does not rewrite a record it was given: a
  record with `Blocks` `[0, 0]` validates, dequantizes as per tensor, and is composed again as
  `[0, 0]`, byte for byte, so a relay changes nothing.
* An empty list is a list with no item, so by rule 3 it is valid only for values of rank 0, where
  it means what `Null` means.
* A block larger than its dimension is valid and gives one scale along it (size 1, not dropped):
  values `[4, 6]` with blocks `[1, 8]` have a scale of `[4, 1]`.

The value of a `QuantizedTensor` is a record TDU as for every record (`Typed`, the reference, the
fields in order, no count, no names). `Scale`, `Values` and `ZeroPoint` are `Dynamic`, so each is
written in its complete typed form and never as `TypeOfTarget`: a reader needs nothing from the
declaration to decode them.
`Blocks` is `Null` (`00`) or follows the rule of every record field whose value has exactly its
declared type: `TypeOfTarget` with one length byte, then the content of a `TypedList<UInt32>`, so
`[1, 0]` is `C9 02 01 00` and `[1, 300]` is `C9 04 01 81 2C 01`. This is what the generic record
composer of every library writes (`DeclaredTypeDescribes` in .NET, `canUseTypeOfTarget` in
TypeScript); nothing is special to this record. A reader also takes the complete typed form
(`88 04 48 08 01 04` for `[1, 4]`) and a typed list of any other integer type (rule 0).
The two integer fields are written as their declared unsigned types, in the narrowest form that
holds the value: `UInt8` `08 nn` for `Packing` and for `Width` below 256,
as .NET writes `byte` and `uint` and Go `uint8` and `uint32`. TypeScript and Python numbers carry
no width and compose as signed `Int8` (`09 00`) by default, so their record composer casts these
two fields, and the items of `Blocks`, by the declared TRU (TypeScript's `UInt8` and `UInt32`
wrappers and `TypedList`, Python's `esiur.data.widths`); a field holds a plain `number` or `int`,
and `Blocks` a plain array or list of them. In .NET, `Packing` is a `byte`, not
an enum: an enum would compose as `Typed`, a reference to a counted enum TypeDef and a constant
index, and an undeclared code as `Null`. No enum TypeDef exists for packing in any library.

**Packing.**

| Code | Name | Each element | Order in a byte |
|---|---|---|---|
| 0 | none | `Values` holds one element per element | |
| 1 | `Int4` | 4 bits, two's complement, -8 to 7 | first element in the low nibble |
| 2 | `UInt4` | 4 bits, 0 to 15 | first element in the low nibble |
| 3 | `Float4E2M1` | OCP MX FP4: 1 sign, 2 exponent bits with bias 1, 1 fraction bit; ±0.5 to ±6, no NaN or infinity | first element in the low nibble |
| 4–255 | reserved | | |

With a packing, `Values` is a `Tensor<UInt8>` whose shape is the logical shape with the last
dimension replaced by `ceil(Width / 2)`. Each row along the last dimension starts on a byte; when
`Width` is odd, the high nibble of the last byte of a row is 0. The nibble order is that of ONNX
`raw_data` and PyTorch `float4_e2m1fn_x2`. The **logical shape** is the shape of `Values` without a
packing, and that shape with the last dimension set to `Width` with one.

A library that does not know a packing code still reads the record and validates it by the reduced
rules for an unknown code ("Validation"); only the helpers that unpack or dequantize refuse it, with
`Packing 9 is not known here.` A new packing code is not a change of the definition and can be
added after 4.0, since no rule that an older library applies depends on its element width.

**Dequantization**, for the helpers and the conversions; the wire never applies it. For each
element at index `i` of the logical shape, with `j` the index of its scale:

```
real[i] = (Values[i] - ZeroPoint[j]) × Scale[j]          ZeroPoint Null counts as 0
```

`j` is `i` without the dimensions whose block is 0, and with `floor(i[d] / Blocks[d])` in each of
the others. With `Blocks` `Null`, or all zeros, `j` is the only index of a rank-0 scale.

* Per tensor: `Blocks` is `Null`, `Scale` has rank 0.
* Per axis `a`: `Blocks` is 1 at `a` and 0 elsewhere, `Scale` has rank 1 and the logical size of
  dimension `a`, and `j = i[a]`.
* Blocked by `b` along `a`: `Blocks` is `b` at `a` and 1 elsewhere, `Scale` has the logical shape
  except at `a`, where it is `ceil(D[a] / b)`, and `j` is `i` with `i[a]` replaced by
  `floor(i[a] / b)`.
* Blocks in several dimensions: `Blocks` `[2, 3]` for values `[4, 6]`, `Scale` `[2, 2]`, and
  `j = [floor(i[0] / 2), floor(i[1] / 3)]`.

This is the formula of ONNX `DequantizeLinear` (opset 21 on) and of PyTorch's affine quantizers.
Every library evaluates it in one order, so for finite inputs the `Float32` bits are the same
everywhere: the value
and the zero point are widened to binary64 (exact for every element, FP8 included), subtracted
(exact: at most 33 significant bits), multiplied by the scale widened to binary64 (exact for
`Float16`, `BFloat16`, `Float32` and `Float64`; one binary64 rounding), and the product is rounded
once to `Float32`, nearest even. The result is `Float32` whatever the element of `Scale`. Computing in `Float32`
throughout gives other bits for `Int32` values once `|v - z|` passes 2^24 (16777217 - 0, scale 3:
50331648 in `Float32`, 50331652 by this rule), and is not conforming. ONNX computes in the scale's
type and can differ in the same way. For FP8 values `ZeroPoint` is normally `Null`. `ZeroPoint` `Null` and explicit zeros mean the
same; the Python conversions write `Null` when every zero point is 0. A NaN element or scale, or an
E5M2 infinity times a zero scale, gives a `Float32` NaN whose sign and payload are not specified;
tests compare such a result as NaN, and the `quantized` vectors contain none.

### Validation

The codec checks a `QuantizedTensor` only at the member boundary, where `tensor-type.md` ("Shape
validation") checks a tensor against its declaration; the helpers listed below check it too. The
parser never validates: a record
that breaks these rules decodes, and is refused only when it reaches a member. The parser only
notes that it decoded one ("A record inside another value", below). The check reads
shapes and element types, never elements. Where a field is a head or a lease handle (see "Heads
and leases"), its element and shape are taken from the head's descriptor, so a received record is
checked before any element is loaded, in K's node step 3 and caller step 4, and a record that
fails loads nothing. The same holds on send: `Validate()` in every library takes the element and
shape of a field that is a `TensorLease`, a `LeaseRef` or a head of a `LeasedRecord` from its
descriptor, so a record returned to its owner or forwarded under K's sender rule 4 is checked
without loading anything. A relay forwards a record it passes through unchecked; the node that
binds it checks it.

* **On send**, when the value is set or emitted, as the tensor shape check is: a property setter
  (.NET `Instance.EmitModification`), an event emit and the composing of a call's arguments throw,
  before anything is stored, journaled or sent. A function whose return value fails is answered
  with Execution `RuntimeException` and the rule's message. A proxy checks a value written to a
  remote property before it sends `SetProperty`, and throws. Only a top-level `QuantizedTensor`
  is checked: the property value, an argument, the return value, a written property value or an
  event argument that is itself the record. A record inside another value is sent as it is, and
  so is a stream item; the receiver's check below refuses them. A record is not copied when it is set, so it must not
  be changed in place afterwards, as a tensor kept by reference must not (`tensor-type.md`); a
  record changed that way is sent as it is, and the receiver's check below refuses it.
* **On receipt**, every `QuantizedTensor` in the value of an argument, a reply, a property, an
  event or a stream item is checked: the value itself, and a record inside it at any depth ("A
  record inside another value", below). Until 2026-12-10 only the top-level value was checked
  (`review-follow-ups.md`, item 5). The outcomes are the same wherever the record is:
  * an argument, or a value written by `SetProperty`, fails the request with Execution
    `RuntimeException` and the rule's message (as node step 3);
  * a reply fails its request locally with Execution `RuntimeException` and the same message and,
    if it was `Leased`, its result leases are released. In caller step 4 the checks run in this
    order: each head against the declaration, then this validation, then `MaximumResultLoad`, as
    the node runs its step 3 before its step 4. No field of the record declares a tensor since
    2026-12-10, so a head in `Scale` of the wrong element is refused by rule 3 of this validation,
    from the head's descriptor and before any read;
  * an attach or reattach reply fails the attach of that resource with the same message, and the
    proxy does not reattach on its own;
  * a `PropertyModified` is dropped and the property keeps its value; an event is dropped. Neither
    reattaches, since the node would send the same record again;
  * a stream item (`Chunk`) that is a record, or holds one, ends the stream at the caller with
    Execution `RuntimeException` and the rule's message, as a `Chunk` that cannot be decoded ends
    it. The items delivered before it stay delivered.

  Under the handle API (caller step 5) the same check runs on the record with its heads'
  descriptors, in all four libraries, and a failure fails the request the same way.
* **A record inside another value.** On receipt the check walks the value and validates every
  `QuantizedTensor` it finds, with the rules and messages below:
  * The walk goes through the items of a list, the values of a map, the elements of a tuple and
    the fields of a record, at any depth, and through nothing else. A typed list of numbers, a
    tensor, a ragged tensor, a resource and a lease hold no record. The keys of a map are not
    walked.
  * The records are checked in the order of the bytes, a container before what follows it, and
    the first that fails gives the message. A `QuantizedTensor` is validated and not walked: its
    own fields are covered by its rules.
  * **Cost.** The parser notes that it decoded a well-known record in the message. The boundary
    walks a value only when the note is set, so a message without the record costs one test. A
    library may keep the note more coarsely than per message and walk a value that holds no
    record; it never skips one that does.
  * A record inside another value never has a head for a field: a head is valid one level down
    at most (`tensor-arguments.md`, "Where a head is valid"), so this check loads nothing either.
  * **On send** nothing is walked: the top-level check stays, and a nested record a sender got
    wrong is refused by the receiver. A function that returns one is not answered with an error
    by its node; the caller fails the reply.
  * A relay still checks nothing, at any depth.
* A stored value or a value built in code is checked only when it is sent as above. `Dequantize`,
  `FromLeased` and the conversions call `Validate()` first, whatever the nesting.

What is checked on send is any top-level value that is a `QuantizedTensor`, and on receipt any
`QuantizedTensor` in the value, whatever the member declares,
`Dynamic` included. The refusal is an error whose message is the rule's text: .NET
`QuantizedTensorException` (an `InvalidOperationException`), TypeScript and Python
`QuantizedTensorError` (a `TensorDeclarationError`), Go `*data.QuantizedTensorError` (which
unwraps to a `TensorDeclarationError`); every path that already passes a declaration refusal on
as it is sends the rule's message unchanged. A raw property write on a connection (TypeScript
`EpConnection.set`) checks nothing, as for tensors. While a connection is restored, a resource whose
reattach reply fails the check is counted as failed and the other resources are still restored.

The rules are checked in the order below, and the first that fails gives the message. The messages
are the same in every library. A packing is named as in the table above (`Int4`, `UInt4`,
`Float4E2M1`), and an unknown one by its code (`packing 9`); a tensor is named by its descriptor as
`TruTensor.ToString()` writes it.

0. `Packing` and `Width` hold integers, and `Blocks` is `Null` or a list of integers, checked in
   that order: `Packing` is 0 to 255, `Width` 0 to 4294967295, and each item of `Blocks` 0 to
   4294967295. A field passes when it was sent as an integer type (`Int8` to `UInt64`, `Int128`,
   `UInt128`, or for `Blocks` a typed list of one of them) and its value is in range. A float, a
   decimal, a `Bool`, a string, any other value, and `Null` outside `Blocks`, do not.
   ``QuantizedTensor `Packing` must be an integer from 0 to 255, not 300.``
   ``QuantizedTensor `Packing` must be an integer from 0 to 255.``
   ``QuantizedTensor `Width` must be an integer from 0 to 4294967295, not -1.``
   ``QuantizedTensor `Width` must be an integer from 0 to 4294967295.``
   ``QuantizedTensor `Blocks` must be null or a list of integers from 0 to 4294967295.``
   Changed on 2026-12-10 by `pre-freeze-changes.md`: the rule of 2026-12-09 went by value, so a
   `Float32` 4 passed, and named a value that was not an integer by each library's own text.
   * The message with `, not N.` is for an integer type whose value is out of range, written in
     decimal. The message with no tail is for everything else, so every library says the same
     and the fixture pins it. The wire type is judged before the value: `Packing` sent as
     `Float32` 300 gets the message with no tail, never `not 300`, and so does `Float32` 1, which
     went through before. `Null` in `Packing` or `Width` gets the message with no tail (it was
     `not Null.`).
   * `Blocks` has one message for every failure: a value that is not a typed list of an integer
     type (a `TypedList<Float32>`, a plain `List`, whatever its items, a single integer, a
     string) and a typed list of integers with an item out of range (`TypedList<Int32>` `[-1, 1]`,
     `TypedList<UInt64>` `[1, 4294967296]`). No item is named.
   * A conforming writer sends the fields as their declared types ("`QuantizedTensor`"), but the
     parser decodes whatever a field holds, so a peer can send another integer type. `Width` sent
     as `UInt16` 3, `Packing` as `Int64` 1, or `Blocks` as `TypedList<UInt8>`, `TypedList<Int32>`
     or `TypedList<UInt64>`, is the record it would be with the declared types, and validates and
     dequantizes the same.
   * Every library sees what was sent. .NET and Go keep the record's wire fields. The TypeScript
     record parser notes, for a well-known record, each of these three fields that arrived as
     anything but an integer type (for `Blocks`, anything but `Null` or a typed list of one), and
     `validate` reads the note; Python tells `int` from `float` by type and refuses `bool` by
     name. The note holds while the field holds the decoded value; a field set in code since is
     judged by value.
   * A record built in code is judged by value where the language has no type to judge: a
     TypeScript `number` that is an integer in range passes, and one that is not gets the message
     with no tail. Fields typed `byte` or `uint32` (.NET, Go) always pass.
   * A relay composes a record it decoded as it was received: a field that passed is written in
     its declared type, and a noted field is written again with the bytes it arrived in, so the
     node that binds the record refuses it with the same message. Where a library cannot (in
     TypeScript, a typed list of integers with an item out of range, and a number where a tensor
     belongs in a `Dynamic` field, which keeps no width), what it writes is still refused with
     the same message.
1. `Values` is a tensor of `Int8`, `UInt8`, `Int16`, `UInt16`, `Int32`, `Float8E4M3` or
   `Float8E5M2`:
   ``QuantizedTensor `Values` must be a tensor of a quantized element type, not Float32.``
   (`not Null` when it is `Null`. A ragged value, which can arrive from the wire since `Values` is
   declared `Dynamic`, is named by its descriptor as `TruRagged.ToString()` writes it, the same in
   every library, and the fixture pins it:
   ``QuantizedTensor `Values` must be a tensor of a quantized element type, not Ragged<Int8>[2,~].``
   A ragged head there, or a lease handle of one, is named the same way, never as its values
   tensor (`tensor-ragged.md`, "Inside other values"). Any other value that is not a tensor, a
   number or a string for instance, gets the message with no tail, the same in every library
   since 2026-12-10, and the fixture pins it:
   ``QuantizedTensor `Values` must be a tensor of a quantized element type.``)
2. With a packing, `Values` is `UInt8` of rank 1 or more, and its last size is `ceil(Width / 2)`,
   so `Width` is 0 only for an empty packed tensor, whose last size is 0. Without a packing,
   `Width` is 0:
   ``QuantizedTensor `Values` with packing Int4 must be a tensor of UInt8 of rank 1 or more, not Tensor<Int8>[3].``
   ``QuantizedTensor `Values` with packing Int4 and width 7 must have 4 in its last dimension, not 3.``
   ``QuantizedTensor `Width` must be 0 without a packing, not 3.``
3. `Scale` is not `Null` and is a tensor of `Float16`, `BFloat16`, `Float32` or `Float64`. `Blocks`
   is `Null` or has one item per dimension of the logical shape:
   ``QuantizedTensor `Scale` must not be null.``
   ``QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64, not Tensor<Int8>[2].``
   ``QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64, not Ragged<Float32>[2,~].``
   ``QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64.``
   ``QuantizedTensor `Blocks` has 3 items and the values have rank 2.``
   The field is declared `Dynamic`, so a decoded record can hold anything here. A tensor of another
   element, a ragged value, and a head or lease handle of either, are named by their descriptor;
   any other value gets the message with no tail, as in rule 1. A scale of another element is
   refused, never converted. The `Scale` checks come before the `Blocks` count. The count is
   written `has N items` whatever N is, 0 and 1 included; an empty list for values of rank 2 is
   ``QuantizedTensor `Blocks` has 0 items and the values have rank 2.``
4. `Scale` has the shape of "The shape of `Scale`":
   ``QuantizedTensor `Scale` is Tensor<Float32>[4,1]; blocks [1,4] of [4,6] need [4,2].``
   ``QuantizedTensor `Scale` is Tensor<Float32>[3]; blocks null of [3] need [].``
   One message for every form: the scale by its descriptor, `Blocks` as a list with no spaces or
   `null` when it is `Null`, the logical shape (with `Width` as its last size under a packing),
   and the shape the rule gives, `[]` for rank 0. A list of zeros is written as it is:
   ``QuantizedTensor `Scale` is Tensor<Float32>[2]; blocks [0,0] of [2,3] need [].``
5. `ZeroPoint` is `Null` or a tensor of the shape of `Scale`. Its element is that of `Values`;
   with packing `Int4` it is `Int8`, with `UInt4` it is `UInt8`, and with `Float4E2M1` it is
   `Null`:
   ``QuantizedTensor `ZeroPoint` must be null or a tensor of Int8 with shape [2].``
   ``QuantizedTensor `ZeroPoint` must be null with packing Float4E2M1.``

Rules 2, 4 and 5 apply in full only to the packing codes the library knows (0 to 3 here). For an
unknown code the check is reduced to: rule 1; `Values` is `UInt8` of rank 1 or more (rule 2's
first message, ``... with packing 9 must be a tensor of UInt8 of rank 1 or more, not
Tensor<Int8>[3].``); `Width` is 0 only when the last size of `Values` is 0:
``QuantizedTensor `Width` 0 with packing 9 needs 0 in the last dimension of `Values`, not 3.``;
and rule 3, with the rank of `Values` as the logical rank for the count of `Blocks`. Rule 0 is
never reduced. The size of the last dimension otherwise, the
scale shape (rule 4) and the `ZeroPoint` are not checked; the helpers refuse the record.

### Bytes

Per-channel `Int8` weights of shape `[2, 3]`, values 1, -2, 3, -4, 5, -6, scales 0.5 and 0.25 along
axis 0, no zero point:

```
88 36                                   Typed, one length byte, 54 bytes follow
46 01 FF FF FF FF FF FF FF              LocalType64 0xFFFFFFFFFFFFFF01, Esiur.QuantizedTensor
C9 02 01 00                             Blocks     [1, 0]: TypeOfTarget, 2 bytes, TypedList<UInt32>
08 00                                   Packing    0
88 0F 49 0A 01 02 00 00 00              Scale      Tensor<Float32>[2]
      00 00 00 3F  00 00 80 3E                     0.5  0.25
88 11 49 04 02 02 00 00 00 03 00 00 00  Values     Tensor<Int8>[2,3]
      01 FE 03 FC 05 FA                            1 -2 3 -4 5 -6
08 00                                   Width      0
00                                      ZeroPoint  Null
```

56 bytes, of which 6 are the weights. The parameters cost 50 bytes per value, not per element.

Packed `Int4` of logical shape `[2, 3]`, rows 1, -2, 3 and -8, 7, 0, one scale of 0.125:

```
88 29                                   Typed, 41 bytes follow
46 01 FF FF FF FF FF FF FF              Esiur.QuantizedTensor
00                                      Blocks     Null
08 01                                   Packing    Int4
88 07 49 0A 00  00 00 00 3E             Scale      Tensor<Float32> rank 0: 0.125
88 0F 49 03 02 02 00 00 00 02 00 00 00  Values     Tensor<UInt8>[2,2]
      E1 03 78 00                                  (1,-2) (3,pad) (-8,7) (0,pad)
08 03                                   Width      3
00                                      ZeroPoint  Null
```

Per-tensor `Float8E4M3` values `[[1, -2], [0.5, 448]]` with scale 0.25:

```
88 29                                   Typed, 41 bytes follow
46 01 FF FF FF FF FF FF FF              Esiur.QuantizedTensor
00                                      Blocks     Null
08 00                                   Packing    0
88 07 49 0A 00  00 00 80 3E             Scale      0.25
88 0F 49 1A 02 02 00 00 00 02 00 00 00  Values     Tensor<Float8E4M3>[2,2]
      38 C0 30 7E                                  1 -2 0.5 448
08 00                                   Width      0
00                                      ZeroPoint  Null
```

A declaration of a member of type `QuantizedTensor` is `46 01 FF FF FF FF FF FF FF`, or `C6 …`
when nullable. In the signature of the definition that declares it, that reference is `46`
followed by `name64("Esiur.QuantizedTensor")`.

An `InvokeFunction` from the side that opened the connection, callback id 5, on resource 7,
function 0, whose one argument is a `QuantizedTensor` with `Values` a `Tensor<Int8>[4096,4096]`
(16 MiB) leased as 2 (position 6 of `tensor-arguments.md`) and a per-tensor scale inline:

```
60 05000000                             request 0x0, has value, callback id 5
4a 32                                   List, 50 bytes
   08 07                                ResourceId 7
   08 00                                Index 0
   4a 27                                Arguments: List, 39 bytes
      88 25 46 01ffffffffffffff         QuantizedTensor, 37 bytes
         00                             Blocks: Null
         08 00                          Packing: 0
         88 07 49 0a 00 0000803e        Scale 0.25
         88 0b 49 04 02 00100000 00100000      Values: head Tensor<Int8>[4096,4096]
         08 00                          Width: 0
         00                             ZeroPoint: Null
   88 03 48 08 02                       Leases: TypedList<UInt32> [2]
```

The same record as the value of a `Leased` reply (position 7), with `Values` (position 8) leased
as 1, is
`a3 05000000 4a 2c`, the 39 bytes of the record, and `88 03 48 08 01`.

## Semantics

### FP8 bit patterns travel unchanged

A tensor of `Float8E4M3` or `Float8E5M2` is sent, stored, sliced by a region, leased and written
back as its bytes. No library converts it to another element type, and a declaration of one
accepts no other, `UInt8` included (rule 1 of "Casting" in `tensor-type.md`); `Float8E4M3` is never
converted to `Float8E5M2`. Every NaN, both zeros and the subnormals survive. Rule 2 (a list of
numbers for a declared tensor) applies as for `Float16` and `BFloat16`: each number is narrowed by
the default rule below. Rule 3 never applies, since there is no list of FP8.

### Widening

Exact in both types. E5M2 is the upper byte of a binary16: widening is the byte shifted left by 8
and then the binary16 conversion each library already has for `Float16`, which keeps a NaN's
payload where that conversion does. E4M3 widens by its fields: exponent 0 is a subnormal
`m × 2^-9`, exponents 1 to 15 are `(1 + m/8) × 2^(e-7)`, and `S.1111.111` is a NaN of sign S (the
quiet NaN of the target type with that sign).

TypeScript has no binary16-to-`number` conversion, so it widens E5M2 by its fields too; the values
are the same. Its helpers return a JavaScript `NaN`, which carries no sign, so the sign of an E4M3
`S.1111.111` and of every E5M2 NaN is lost there.

### Narrowing

A library function. A library applies it on its own, with the default rule, in two places only:
the JSON nested-array reader, and Casting rule 2 (a list of numbers for a declared FP8 tensor), on
the sender and on the receiver alike. Both are in .NET and TypeScript only. From binary64, or from `Float32`, rounded to nearest, ties
to even, once:

| | `Float8E4M3` | `Float8E5M2` |
|---|---|---|
| Overflow threshold | above 464 in magnitude (464 itself rounds to 448, the even neighbour) | at or above 61440 (halfway between 57344 and 2^16) |
| Overflow, default | NaN of the sign: `7F`, `FF` | infinity of the sign: `7C`, `FC` |
| Overflow, `saturate` | ±448: `7E`, `FE` | ±57344: `7B`, `FB` |
| Infinity | as overflow | infinity, or ±57344 with `saturate` |
| Subnormal unit | 2^-9; half of it (2^-10) and below becomes zero of the sign | 2^-16; 2^-17 and below becomes zero of the sign |
| NaN | NaN of its sign: `7F` or `FF` | the quiet NaN of its sign: `7E` or `FE`, whatever the payload |
| NaN, sign not visible (JavaScript numbers) | `7F` | `7E` |

* **A binary64 number is narrowed to FP8 directly, never through `Float32` or `Float16`**, which
  would round twice. 1.0625 + 2^-30 is `39` in E4M3; through `Float32` it would be `38`.
  1.125 + 2^-20 is `3D` in E5M2; through `Float16` it would be `3C`. A `Float32` is widened to
  binary64 first, which is exact.
* A number of another kind (a 64-bit integer, a `decimal`, a Python `int`) is first converted to
  binary64, as for `BFloat16`. A Python `int` beyond binary64 is beyond every FP8 value and
  overflows.
* A function that builds an FP8 tensor from numbers when code calls it narrows by the default
  rule, as it rounds for `BFloat16` (Python `Tensor.from_values`). It is not a place where the
  library narrows on its own.
* In TypeScript a `Uint8Array` given where an FP8 tensor is declared is taken as FP8 bit patterns
  without conversion, as a `Uint16Array` is for `BFloat16`: the "typed array of the element type"
  case of Casting rule 2. Any other typed array is refused.
* `saturate` does not change NaN: a NaN stays a NaN.
* A NaN's payload is never carried into FP8, unlike the `BFloat16` rule (`tensor-bfloat16.md`),
  which keeps the top fraction bits. ml_dtypes, ONNX and NVIDIA's `cvt` ignore the payload
  (ml_dtypes 0.7.0 narrows binary64 `7FF0000000000001` and `7FF4000000000000` both to `7E`), and
  JavaScript cannot see it, so one result for every NaN is the only rule all four libraries can
  give.
* The sign of a NaN is kept where the library sees it, as ml_dtypes does (binary64
  `FFF8000000000000` is `FF` in E4M3 and `FE` in E5M2). Platform NaN constants differ in sign:
  .NET `double.NaN` and `float.NaN` have the sign bit set, so a cast of `double.NaN` gives `FF`,
  while Go `math.NaN()`, Python `float('nan')` and NumPy `nan` give `7F`. TypeScript's helper takes
  a `number`, whose NaN sign engines may canonicalise, and always gives `7F` or `7E`. Tests
  therefore build NaN inputs from bit patterns, never from these constants ("Conformance").

These are the OCP conversion rules in the non-saturating mode, and with `saturate` in the
saturating one. ONNX `Cast` and `QuantizeLinear` with `saturate = 1` give the saturating results;
ml_dtypes 0.7.0 gives the default ones (checked: 465 is `7F`, -1000 is `FF` in E4M3 and `E4` in
E5M2, 61440 is `7C`, a NaN with any payload is `7E` in E5M2). PyTorch's own `float8_e4m3fn` cast has differed between releases and is not
relied on: code that needs one rule calls the helper with the flag it wants.

### Heads and leases

A `QuantizedTensor` is a record, so it follows `tensor-arguments.md` without a rule of its own:

* As an argument of a call (position 5), its fields are position 6; as the value of a `Leased`
  reply (position 7), its fields are position 8. `Values` may then be a head served by a lease,
  and in practice it is the only field large enough to be one. `Scale` and `ZeroPoint` may be heads
  too, counted in byte order with the other heads of the message.
* One level only. Elsewhere every field is inline and bound by the limits, and a record that does
  not fit has the outcome K gives its position: inside another record, a tuple, a list or a map
  that is an argument or a result, the field is two levels deep, and as an argument the caller
  fails the call locally with Management `ParserLimitExceeded`, as a result the node answers
  Execution `ParserLimitExceeded` (K, sender rule 5); as an event argument it is refused for that
  connection and reported through `OnEventRefused`, and nothing is thrown; as a stream item
  (`Chunk`) it ends the
  stream with `ParserLimitExceeded`; as a property value it is inline, as "Properties, regions,
  the journal and storage" says. A model with many quantized layers is one
  call per layer, or a resource with one property per layer.
* The reader decides head positions from the record's definition, which for a well-known id is
  always resolved without a fetch. That makes `QuantizedTensor` the first record that Python and Go
  decode from a peer's message where the peer is .NET or TypeScript, today closed by the registry
  lookups of Python `_parse_leased_item` (`lim.types.by_id`) and Go `p.Types.ByID` in
  `data/leases.go` (see "Implementation notes").
* By default a received `QuantizedTensor` with a head arrives loaded, as K requires: the node
  checks the record against its rules from the heads' descriptors in its step 3 and loads the
  heads only if it passes, before binding (step 6), and a caller does the same in its step 4, so a
  `QuantizedTensor` parameter or result receives the `QuantizedTensor`, validated (.NET then
  materializes it through `LeasedComposite.Materialize`).
* Under the handle API (`InvokeLeased`, `staticCallLeased`, caller step 5) the record arrives
  with its heads unloaded, in the form K gives each library: .NET and Go hand over K's
  `LeasedRecord`; TypeScript and Python hand over the `QuantizedTensor` itself, with a
  `TensorLease` handle in each field that was a head. Each library adds one helper that takes that
  form: `QuantizedTensor.FromLeased(LeasedRecord)` in .NET (an `AsyncReply`),
  `data.QuantizedTensorFromLeased(ctx, *LeasedRecord)` in Go (a function, since Go has no static
  methods), `QuantizedTensor.fromLeased(record)` in TypeScript (a `Promise`) and the class
  coroutine `QuantizedTensor.from_leased(record)` in Python. It validates against the heads'
  descriptors first, loads the leased fields and returns a `QuantizedTensor` with no handle left in
  it. It does not release the handles; that stays with the caller. A field that is a `LeaseRef`,
  a head with no handle to load it through, is refused with
  ``QuantizedTensor `Values` is a lease reference with no handle to load it from.``, and in
  TypeScript and Python, where a record can hold handles, `Dequantize` on a record that still holds
  one is refused with ``QuantizedTensor `Values` is a lease; load the record with fromLeased
  first.`` (`from_leased` in Python).

A typed handle exists for each new element: `TensorLease<Float8E4M3>` and `TensorLease<Float8E5M2>`
in .NET, `*ep.TensorLease[data.Float8E4M3]` in Go, as for `BFloat16`. The TypeScript and Python
`TensorLease` is not generic per element and needs nothing.

### Properties, regions, the journal and storage

* **A property of type `QuantizedTensor`** is an ordinary record value, always inline; it is never
  a head (`tensor-large.md` makes only the value itself a head, and a record is not a tensor). Its
  tensors are not candidates in rule 2 of `tensor-large.md` ("Node: head or inline") and are not
  counted in its sum, which covers tensor values only. A record property therefore travels as any
  large non-tensor value does today: an attach or reattach reply that holds it and passes the
  peer's `MaximumPacketSize` fails on compose with `ParserLimitExceeded`, and a `PropertyModified`
  that the peer's limits refuse (`MaximumAllocationSize` for the value, `MaximumPacketSize` for the
  packet) leaves the property unfit (`tensor-type.md`, "Slow subscribers"). A record that can pass
  half a packet belongs in the split layout below. A test in each library pins the unfit case. `GetPropertyRegion`,
  `ModifiedRegion` and `EmitRegionModification` refuse it with the existing message,
  ``Property `Weights` holds no tensor to take a region of.``
* **The split layout** is for large or region-updated values: `Weights` declared
  `Tensor<Float8E4M3>[4096, 4096]`, and `WeightScales` declared `Tensor<Float32>[4096]`, with the
  axis fixed by the contract. `Weights` gets heads, region reads and writes, reattach deltas and
  chunked storage as any tensor property. A change of scale and a region of values are then two
  notifications and two revisions. This is the known limitation of the record form (open
  question 1).
* **Region updates of FP8 tensors** are unchanged: a region value has the property's element type
  (`tensor-type.md`, "Region updates"), and a mismatch is discarded and reattached.
* **The journal** keeps a record by reference (`tensor-type.md`) and a tensor property's regions as
  for any element type. Its byte bound counts the tensors inside a `QuantizedTensor`: .NET
  `ResourceJournalBuffer.TensorBytesOf` and TypeScript `tensorBytesOf` (`ResourceJournal.ts`)
  count only a top-level `Tensor` or `TensorRegion` today, and each gains a case that adds the
  content bytes of `Scale`, `Values` and `ZeroPoint`. Without it a
  `[Historical]` resource whose record property changes per batch would be bounded only by
  `maximumEntriesPerResource`, and `maximumBytesPerResource` would never trigger.
* **Stored form**: none in this version. The composed-TDU stored form of `tensor-type.md` is for
  tensors (`TensorBson`); `MongoDBStore.Compose` sends any other value to `BsonValue.Create`, which
  refuses a record class, and `EntityStore` has no mapping for it. Left alone, `MongoDBStore.Put`
  would catch that exception, log it and store none of the resource's properties, and
  `MongoDBStore.Record` and the modification path would throw into the store's caller on each
  change. So both stores refuse such a resource when it is put into them, before writing anything,
  with ``Property `Weights` of type Esiur.QuantizedTensor has no stored form.``, and the put fails
  as any store failure does. A test in each store pins it. A contract that needs persistence uses
  the split layout, whose two tensor properties are stored as any tensor. A stored form for
  well-known records is deferred.
* **Chunked storage** (`tensor-chunked-storage.md`, a proposal) applies to tensor properties only.
  Its manifest `dtype` takes the two new names and nothing else, since chunks are raw elements of
  size 1.

## JSON

* `dtype` is `float8_e4m3fn` for `Float8E4M3` and `float8_e5m2` for `Float8E5M2`, the names of
  PyTorch and ml_dtypes. The list of `dtype` names in `tensor-type.md` becomes fifteen.
* The object form carries the bytes as for every element:
  `{"dtype":"float8_e4m3fn","shape":[2,2],"data":"OMAwfg=="}`.
* In the nested-array form a number is read as binary64 and narrowed by the default rules above.
  `1000` reads as NaN in `Float8E4M3` and `-1e6` as -Infinity in `Float8E5M2`, as one at or above
  65520 reads as infinity in a `Float16` array. `-0` is negative zero. A reader that wants
  saturation reads the object form or converts itself.
* A `QuantizedTensor` serializes as any record does in .NET (`System.Text.Json`) and TypeScript
  (`JSON.stringify`), with the tensors in their object form; its member names are the wire names
  (see the naming note at the top). The class has no public property other than the six fields,
  in .NET as elsewhere, so both write exactly the six keys, `Blocks` as an array of numbers or
  `null`. Nothing more is specified: no
  reader is defined for the record, and the fixture pins no JSON text for it. For illustration, the
  first example under "Bytes":

```json
{"Blocks":[1,0],"Packing":0,"Scale":{"dtype":"float32","shape":[2],"data":"AAAAPwAAgD4="},"Values":{"dtype":"int8","shape":[2,3],"data":"Af4D/AX6"},"Width":0,"ZeroPoint":null}
```

Python and Go have no JSON form; they check the narrowing against the `jsonNested` vectors and the
`float8Narrowing` section, as for `BFloat16`.

* The LLM schema (`Schema/Llm`) names the type `Esiur.QuantizedTensor` and writes `Values` and
  `Scale` as it writes tensors, `dtype` and `shape` without elements. `TruTensor.ToString()` gives
  `Tensor<Float8E4M3>[*,768]` from the enum name with no change.

## Compatibility

Baseline of protocol version 2, under rule 2 of `ml-roadmap.md`: nothing is negotiated, no feature
number is used, and every library reads and writes both element types and the record. A peer from
an earlier preview of 4.0 rejects `0x1A` and `0x1B` as elements outside the table, and fails to
resolve TypeDef `0x…FF01`, which its own table does not have; it never decodes the record as
another type. That is the accepted cost of a preview.

`protocol-compatibility.md`:

* "Baseline": the two FP8 elements, the well-known definitions, the reserved id range and the
  `LocalType64` rule for it.
* "Reserved identifiers": `0x1A` and `0x1B` leave the table; `0x1C`–`0x1F` stay. A new row:
  "TypeDef ids `0xFFFFFFFFFFFFFF02`–`…FF`: well-known definitions (F)"; it said "(C, F)" until C
  chose a TRU (`tensor-ragged.md`).
* "Where each library stands": a row for the FP8 elements and one for `QuantizedTensor`.

After 4.0 a well-known definition is frozen. A new well-known definition is a new id in the range,
which an older peer refuses as unknown, so it needs a feature number. Changing the fields of
`QuantizedTensor` is never done: peers know the definition from their library, not from each
other, so a field change would be a silent mismatch. The rule is written into the definition's
comment in each library.

## Deferred, and why that is safe

Each item below can be added later without changing anything this design puts on the wire.

Two rows left this table on 2026-12-10, since the record now holds them (`pre-freeze-changes.md`):
blocks in two or more dimensions, and `Float16`, `BFloat16` and `Float64` scales. The E8M0 row no
longer needs a record.

| Deferred | How it would be added | Why this design does not block it |
|---|---|---|
| Sub-byte element types (int4, int2, FP4, FP6) as tensor elements | an extended descriptor (element bit 7) with a content-length rule `ceil(bits × count / 8)` | Packed 4-bit values already travel through `Packing`; "content length = product of sizes" is unchanged. |
| 2-bit, 6-bit and other packings | a new `Packing` code | Codes 4–255 are reserved; a code is not a change of the definition. |
| MX with E8M0 scales stored as E8M0 | `0x1C` as `Float8E8M0`, a new element type with its own feature | A new element is sent only to a peer that lists its feature, and such a peer accepts it in `Scale`, so it needs no new record. Until then E8M0 widens to `Float32` exactly, so MXFP8 and MXFP4 (packing 3) fit blocks of 32 along the last dimension at four times the scale size. MXFP6 fits too with its elements widened exactly (E2M3 to `Float8E4M3`, E3M2 to `Float8E5M2`, 8/6 of their size); a packed 6-bit form is the deferred row above. |
| NVFP4 two-level scales | a new well-known record with a second scale | The range has room; this record keeps its meaning. Folded into one `Float64` scale the two are exact (4 significant bits times 24), at eight bytes a block. |

| FNUZ and IEEE-like E4M3 | `0x1C`–`0x1F` | Each is a different byte meaning, so each would be its own identifier anyway. |
| Parameters in the descriptor | element bit 7 or rank 9–254 | Nothing here uses them. |
| A convention for static parameters in annotations | a later document | Annotations are already on the wire and in the signature; a convention adds no byte. |
| Values and scale in one revision | `tensor-type.md` open question 1, or the descriptor form | The split layout works today with two revisions. |
| Quantize/dequantize in .NET, TypeScript and Go beyond `Dequantize` | library functions | No wire involvement. |
| A `QuantizedTensor` more than one level deep with heads | K's one-level rule | K refuses it explicitly; inline travel within the limits works. |
| A changed `QuantizedTensor` | never; a new definition and id | The reserved range provides the id. |
| A stored form for `QuantizedTensor` properties | the composed record TDU under a BSON subtype of its own, and an `EntityStore` converter | The reserved id is the same in every process, so a stored record never needs id translation; nothing stored today has to change. |

## Implementation notes

The FP8 elements follow `BFloat16` file for file (`tensor-bfloat16.md`). The record and the
well-known ids are new. Common to all four:

* **Two fallthrough traps** would silently take a new element for `Float16` and are fixed, not
  extended: TypeScript `Tensor.ts` `elementWriter`'s `default:` branch, and Go `elementOf`, which
  has no `case Float16` and reaches `Float16` only through its final `return TruFloat16`. Python's
  `_NUMPY_KINDS` is not a trap (a missing `(kind, itemsize)` key already raises `TypeError`), but
  `ml_dtypes.float8_e5m2` has kind `f` and itemsize 1 (and `float8_e4m3fn` kind `V`), so FP8
  dtypes are mapped by name before it and no `("f", 1)` entry is added.
* **The tensor-only check** for `Float16` and `BFloat16` is a hard-coded pair in every library
  (.NET `Tru.cs:729` and `:880`, TypeScript `rejectFloat16OutsideTensor`, Python
  `ELEMENT_ONLY_TYPES`, Go `tru.go:300`). It becomes one set of four identifiers, named
  `TruIdentifier.IsTensorOnly(id)` in .NET, `isTensorOnly(id)` in TypeScript (a function, since a
  TypeScript enum holds no methods), `is_tensor_only(id)` over `ELEMENT_ONLY_TYPES` in Python and
  `TruIdentifier.IsTensorOnly()` in Go, so the next tensor-only type is one line.
* **A built-in table** of well-known definitions, one per process and independent of any warehouse
  or registry, consulted whether or not a connection has one: by TRU parsing before the warehouse
  or registry and before any fetch, by the record composer (which writes `LocalType64`), by K's
  lease-position code on both sides (sender and record-head reader), by the name lookups that
  signatures use, by `TypeDefById`, by the `LinkTypeDefs` handler (which leaves the range out),
  by the receiving side of every definition request (which never parses or caches an id in the
  range), and by registration (which refuses the range). The table holds the definition's
  `TypeDefInfo` as the fixed constant of "Well-known definitions", the bytes the `wellKnown`
  fixture pins, and every library answers `TypeDefById` from it.
* **A declaration** of a member of type `QuantizedTensor`, nullable or not, in each library's own
  way of declaring hosted members (table below), so a function or property of that type has the
  same signature in all four.
* **The record type** with the wire field names, its validation at the member boundary,
  `Dequantize`, and the `FromLeased` helper.

| | .NET | TypeScript | Python | Go |
|---|---|---|---|---|
| Identifier | `TruIdentifier.Float8E4M3`, `.Float8E5M2` | same | `TruIdentifier.FLOAT8_E4M3`, `.FLOAT8_E5M2` | `TruFloat8E4M3`, `TruFloat8E5M2` |
| Descriptor | `Tru.FromType(typeof(Tensor<Float8E4M3>))` | `t.f8e4m3`, `t.f8e5m2` | `t.f8e4m3`, `t.f8e5m2` | `T.F8E4M3`, `T.F8E5M2` |
| Element | `Float8E4M3`, `Float8E5M2` structs (one `byte`) | `Uint8Array` of bit patterns, told apart by `element` as for `UInt8` and `Bool` | `ndarray` of `ml_dtypes.float8_e4m3fn` / `float8_e5m2` with `ml_dtypes`, otherwise a `Tensor` | `Float8E4M3`, `Float8E5M2` (named `uint8`) |
| Narrowing | explicit casts from `float`/`double`, `FromDouble(double, bool saturate)` | `float8E4M3FromNumber(x, saturate?)`, `float8E4M3ToNumber(bits)` | `float8_e4m3_bits(x, saturate=False)`, `float8_e4m3_value(bits)` | `Float8E4M3FromFloat64(x, saturate)`, `.Float32()` |
| Record | `Esiur.Data.QuantizedTensor : IRecord` | `QuantizedTensor extends Record` | `esiur.data.QuantizedTensor` (dataclass) | `data.QuantizedTensor` |
| Record declaration | `Tru.FromType(typeof(QuantizedTensor))` (`QuantizedTensor?` nullable) | `t.quantizedTensor` | `t.quantized_tensor` | `T.QuantizedTensor`; `TruOf` maps `QuantizedTensor` to it and `*QuantizedTensor` to its nullable form |

The E5M2 functions are named alike.

### .NET

* `TruIdentifier.Float8E4M3 = 0x1A`, `Float8E5M2 = 0x1B`; `Data/Float8E4M3.cs` and
  `Data/Float8E5M2.cs`, `readonly struct` over `byte`, shaped like `BFloat16.cs` (`FromBits`,
  constants, explicit casts from `float` and `double` by the default rule, `FromSingle(float, bool
  saturate)` and `FromDouble(double, bool saturate)`, implicit casts to `float` and `double`,
  `Equals`, `CompareTo`). `FromDouble` narrows the `double` directly.
* `Tensor.cs`: `GetElementSize` (1-byte group), `GetElementClrType`, `GetTensorClrType`,
  `GetElementIdentifier`, `FromBytes`, `CopyFrom`, `CopyRegionFrom`; `CopyElements` already pins
  non-primitive structs. `TensorCaster`: `Build<Float8E4M3>`, `Build<Float8E5M2>` and
  `ConvertElement` through `double`. `TensorJsonConverter`: `GetDtype`, `GetElement`, `Fill`.
* `Tru.cs:729` and `:880`: the two `||` checks become `TruIdentifier.IsTensorOnly(id)`.
* `TensorLease.cs`, `Proxy/TypeDefGenerator.cs` (primitive names and `GetTensorElementName`, which
  throws for an unlisted element), `Tools/Esiur.CLI/Generation/TypeScriptTypeMapper.cs` (`number`).
  `Tru.FromType`, `TruTensor`, `TensorHead` and the EntityCore converter are generic over the enum
  and need no change.
* Well-known: `Data/Types/WellKnownTypeDefs.cs` builds the definitions by hand (name, fields,
  TRUs), not through `LocalTypeDef`'s reflection, so the name does not follow the namespace and the
  warehouse counter is not used. The record paths need a `LocalTypeDef` (`RecordParser`,
  `CreateRecord` and `RecordComposer` use `DefinedType` and `PropertyDef.PropertyInfo`, and
  `TruTypeDef.RuntimeType` and `Compose` handle only `LocalTypeDef` and `RemoteTypeDef`), and the
  only `LocalTypeDef` constructor reflects and calls `Warehouse.TryRegisterLocalTypeDef`, which
  takes the next counter id. So `LocalTypeDef` gains an internal constructor that takes the fixed
  id, name, kind, `Version` 1, `DefinedType = typeof(QuantizedTensor)` and the six `PropertyDef`s
  with explicit TRUs bound to their `PropertyInfo`, and registers nothing; a sealed subclass,
  `WellKnownTypeDef`, holds the fixed `TypeDefInfo` and the pinned signature and returns them from
  `Compose` and `Signature`. The table is the static class `WellKnownTypeDefs` (`IsWellKnown`,
  `GetById`, `GetByType`, `GetByName`, `QuantizedTensor`). The instance is static,
  one per process; `Warehouse.GetLocalTypeDefById` and `GetLocalTypeDefByType` return it before
  they consult the warehouse's own tables. `TruTypeDef.Compose` writes `LocalType64` for it; both
  `Tru` parse paths resolve the range before the Local/Remote branch, so the async path never calls
  `FetchTypeDef` for it; `EpConnectionProtocol` answers `TypeDefById` for it from the fixed
  `TypeDefInfo` constant, never through `TypeDefInfo.FromTypeDef` (which would add a `Namespace`),
  skips it in `SyncTypeDefs`, and leaves it out of the `LinkTypeDefs` reply
  (`LocalTypeDef.GetDependencies` resolves through `GetLocalTypeDefByType` and would otherwise
  return it); the client skips ids in the range before `RemoteTypeDef.Parse` in every definition
  reply, so none is cached per domain; `RegisterDynamicTypeDef` refuses the range.
* `Data/QuantizedTensor.cs`: `class QuantizedTensor : IRecord` with the six properties, since
  2026-12-10 (`uint[]? Blocks`, `byte Packing`, `Tensor? Scale`, `Tensor? Values`, `uint Width`,
  `Tensor? ZeroPoint`), `Validate()`, `Dequantize()` to `Tensor<float>` from any of the four scale
  elements, and `FromLeased(LeasedRecord)`. `Scale` is declared `Dynamic` in the definition and is
  the base `Tensor` in C#: a `Tensor<float>`, `Tensor<Half>`, `Tensor<BFloat16>` or
  `Tensor<double>`. `QuantizedTensor.PerAxis(rank, axis)` gives the `Blocks` of the per-axis form
  (1 at `axis`, 0 elsewhere) and `QuantizedTensor.Blocked(rank, axis, blockSize)` those of blocks
  along one axis (`blockSize` at `axis`, 1 elsewhere); both throw `ArgumentOutOfRangeException`
  with the messages of TypeScript's `RangeError` (`Axis 3 is outside rank 2.`, `Block size 0 is
  not from 1 to 4294967295.`). An all-zero `Blocks` is kept as it is, never rewritten to null. The
  codes are constants of a static class `QuantizedPacking`
  (`const byte Int4 = 1`, ...). The class has no public property besides the six fields, so
  `System.Text.Json` writes exactly the six keys, and there is no packing enum.
* Rule 0 by wire type: the decoder gives a `Float32` 4 as a `float`, so rule 0 goes by the CLR
  type of the decoded field. `sbyte` to `ulong` and Esiur's `Int128` and `UInt128` are integer
  types, judged by value; `float`, `double`, `decimal`, `bool`, `string` and everything else are
  refused with the message without a tail. `Blocks` passes as null, or as an array or `List<T>`
  of an integer type with every item from 0 to 4294967295 (the test is on the exact type: to the
  runtime an `int[]` is a `uint[]` too). The composer of this library writes a float that holds
  an integer as an integer, so the three record readers (`RecordParser`, `RecordParserAsync`,
  `Leases.ReadRecord`) note, for the built-in record only, each of `Blocks`, `Packing` and `Width`
  that arrived under its own type and is not an integer type (`QuantizedTensor.NoteField`): the
  field is then a `WireField`, the decoded value with the bytes of its TDU. Rule 0 refuses a
  `WireField`, and `ComposePlain` and `AddMember` write its bytes again, so a relay passes the
  field on as it arrived and the node gives the same message. A record that fails keeps its fields
  in `WireFields` (internal): those that pass in their declared types (`uint[]`, `byte`, `uint`),
  the others as sent; `RecordComposer` and the lease positions of a call compose from them.
  `Validate()` runs
  at the member boundary on a top-level value only, beside `TruTensor.DescribeMismatch` (which
  returns null for a record declaration): `Instance.EmitModification` and the event emit before
  storing or sending, argument composition, return values, and property apply; and on receipt in
  node step 3 and caller step 4. A received record with heads is a `LeasedRecord` there, and the
  same rules run on it with each head's element and shape taken from its descriptor, as
  `FromLeased` does, before any lease is loaded; `LeasedComposite.Materialize` runs only after the record passes, and argument binding and reply
  resolution receive the validated record. The parser does not call it.
* `ResourceJournalBuffer.TensorBytesOf` counts the tensor fields of a `QuantizedTensor`.
* `MongoDBStore` and `EntityStore` refuse, when a resource is put into them, a resource type with
  a property of type `QuantizedTensor` ("Properties, regions, the journal and storage").
* `TypeDefGenerator` maps a member of the well-known type to `Esiur.Data.QuantizedTensor` instead
  of generating a class; since `LinkTypeDefs` no longer returns the definition, it never meets it
  as a peer definition. The CLI's TypeScript generator (`TypeScriptTypeMapper`,
  `TypeScriptStubGenerator`) maps id `0xFFFFFFFFFFFFFF01` to `QuantizedTensor` imported from
  `esiur` and emits no interface for it: `Collect` skips ids in the reserved range, and
  `AssignNames` reserves each name it imports (`QuantizedTensor`, `Tensor`, `Decimal128`), so a
  peer type such as `MyApp.QuantizedTensor` falls back to its sanitized full name. A CLI test
  pins that case.

### TypeScript

* `TruIdentifier.ts`, `descriptors.ts` (`t.f8e4m3`, `t.f8e5m2`), `Tru.ts` (`tensorElementSize`,
  the tensor-only set replacing `rejectFloat16OutsideTensor`'s pair).
* `Tensor.ts`: `dataConstructor` maps both to `Uint8Array` (shared with `UInt8` and `Bool`, told
  apart by `element`); `DTYPES`; the narrowing and widening helpers, exported through
  `src/data/index.ts`; `elementWriter` gets explicit cases for `Float16` and both FP8 types, and
  its `default:` throws `RangeError` with `<Name> has no writer for its elements.`, unreachable
  for a valid element.
* `src/resource/QuantizedTensor.ts`: the record class, whose fields are declared in the order of
  the table (TypeScript keeps declaration order) and named in `PascalCase` as on the wire
  (`Blocks`, `Packing`, ...), so `recordCompose`, `setProperty` and `JSON.stringify` all use the
  wire names. The built-in definition is named `Esiur.QuantizedTensor` by hand (the warehouse
  otherwise uses `ctor.name`), and `recordCompose` writes its integer fields through `UInt8` and
  `UInt32`, and a `Blocks` array of integers in range through `TypedList<UInt32>`, by their
  declared TRU; that cast applies to the built-in record only, so user records
  keep their bytes. The built-in table is module-level (`src/data/wellKnown.ts`),
  because `EpConnection.warehouse` is optional: `recordCompose` (`resource/records.ts`) looks the
  value's class up in it before it calls `warehouse.getLocalTypeDefByType`, and the connection's
  `recordFields` returns the built-in's field names before its `!this.warehouse` check, so a client
  without a warehouse composes the record and leases a large `Values`. `getLocalTypeDefByType`
  also returns the built-in; `Tru.ts` composes it as `LocalType64` and parses the range before the
  warehouse and before `fetchTypeDef`; the `TypeDefById` handler answers it from the fixed
  constant; the `LinkTypeDefs` handler leaves it out. `t.quantizedTensor` in `descriptors.ts` is
  the `TruTypeDef` of the built-in. Every definition reply path (`LinkTypeDefs`, `TypeDefById`,
  `TypeDefByResourceId`, `SyncTypeDefs`) skips ids in the range before `parseTypeDefPayload` and
  never writes them to the `TypeDefSync` cache; Python and Go do the same wherever they parse a
  definition reply. `QuantizedTensor` is exported through `src/resource/index.ts`, so the package
  root has it for the CLI's generated `import type`. Validation runs at the member boundary, as the
  tensor shape check does, and `fromLeased(record)` takes a `QuantizedTensor` whose fields may be
  `TensorLease` handles.
* The six fields, since 2026-12-10: `Blocks: readonly number[] | null` (default `null`),
  `Packing: number` (0), `Scale: Tensor | TensorLease | null`, `Values`, `Width: number` (0) and
  `ZeroPoint`, with `QuantizedTensorInit` taking each as optional. `QuantizedTensor.perAxis(rank,
  axis)` gives the `Blocks` of the per-axis form (1 at `axis`, 0 elsewhere) and
  `QuantizedTensor.blocked(rank, axis, blockSize)` those of blocks along one axis (`blockSize` at
  `axis`, 1 elsewhere); both throw `RangeError` (`Axis 3 is outside rank 2.`, `Block size 0 is not
  from 1 to 4294967295.`). A decoded `Blocks` is a plain array of numbers. `dequantize()` takes
  any of the four scale elements and returns `Float32`.
* Rule 0 by wire type: `recordParser` and `recordParserAsync` (`data/DataDeserializer.ts`) note,
  for a well-known record only, each field declared an integer or a list of integers that did not
  arrive as one, with the bytes of its TDU; `src/data/wellKnown.ts` keeps the notes in a
  `WeakMap`, so the record has no extra property and `JSON.stringify` is unchanged
  (`wireFieldNote(record, name)` returns the note while the field still holds the decoded value).
  `validate()` refuses a noted field with the message with no tail before it looks at the value;
  `recordCompose` writes a noted field with the bytes it arrived in, and the copy the lease code
  makes of a record to put heads in it (`EpCallLeases.ts`) carries the notes over. Two limits: a
  note survives a field set in code to the very value it decoded to (the check is identity of the
  value), and a record built in code, `new QuantizedTensor({...decoded})` included, has no notes
  and is judged by value.
* `ResourceJournal.ts` `tensorBytesOf` counts the tensor fields of a `QuantizedTensor`.
* **A record inside another value** ("Validation"). The note is a count: both record parsers of
  `DataDeserializer.ts` call `noteWellKnownRecord()` for each well-known record they decode, and
  a receiver compares `wellKnownRecordsDecoded()` before and after it decodes a message
  (`readCallRequest` and `readLeasedReply` return it as `wellKnown`; `EpConnection` keeps it for
  the other messages in a `WeakSet` of decoded values). Two messages decoded at the same time can
  each see the other's record, which costs a walk and never misses one. `validateQuantizedDeep`
  walks with a stack of its own, so the depth of a value is not bounded by the call stack: arrays
  (lists and decoded tuples), `Map` values, `TypedTuple`, instances of `Record` (own properties
  and the accessors of their classes) and objects with no class, which is what a record of a
  definition with no class here decodes to. `validateQuantizedReceived(value, nested)` is the
  boundary's call. The stream item is checked in `replyChunk`.
* `tools/gen-tensor-fixture.mjs`: `ELEMENTS` and every per-element table (`elements()`, `ARRAYS`,
  `SAMPLES`, `SPECIALS`, the dtype map, `FLOAT_FORMATS`, `NESTED`, `nestedElements`, the region
  fill switch). `referenceFloatBits` assumes IEEE (an all-ones exponent is infinity, overflow is
  infinity) and gains an FP8 branch that implements "Narrowing", with a `saturate` flag; it takes
  the binary64 bits as a `bigint` so that the sign of a NaN reaches it, and has a widening of its
  own. A self-check compares it with the library on every bit pattern, on every midpoint and on the
  doubles either side of it, with and without `saturate`. For the record the generator has its own
  byte encoder, its own dequantization rounded by its own binary32 conversion, and its own
  SHA-256 of the canonical `TypeDefInfo`, which it also decodes member by member against the
  table of "The fixed `TypeDefInfo`".

### Python

* `data/tru.py`: `FLOAT8_E4M3 = 0x1A`, `FLOAT8_E5M2 = 0x1B`, `TENSOR_ELEMENTS`,
  `ELEMENT_ONLY_TYPES`. `data/typed.py`: `t.f8e4m3`, `t.f8e5m2`.
* `data/tensor.py`: `_FORMATS` gets `("B", "float8_e4m3fn", "float8_e4m3fn")` and
  `("B", "float8_e5m2", "float8_e5m2")`; `from_values`, `from_numpy`, `to_list`, `to_numpy`,
  `_array_element`, `tensor_value`. NumPy dtypes are mapped by **name** before the kind table:
  `bfloat16`, `float8_e4m3fn` and `float8_e5m2` map to their elements. `_NUMPY_KINDS` gets no
  `("f", 1)` entry. Any other 1-byte ml_dtypes type is refused with a message that names it:
  `float8_e4m3 is not an element type; Float8E4M3 is float8_e4m3fn.`, and
  `float8_e4m3fnuz is not an element type.` (likewise `float8_e5m2fnuz`, `float8_e4m3b11fnuz`,
  `float8_e3m4`, `float8_e8m0fnu`, `int4`, `uint4`, `float4_e2m1fn`), as an element of a
  `Tensor`; the ONNX conversion below accepts the three 4-bit types. Without ml_dtypes an FP8
  tensor stays a `Tensor` and is never handed over as `uint8`, which would be sent back as `UInt8`.
* `data/quantized.py`: `QuantizedTensor` (dataclass, six fields named as on the wire, `Blocks`,
  `Packing`, ..., since `_compose_defined` reads `getattr(value, prop.name)` and `set_property`
  uses `setattr`), `validate()`, `dequantize()` (NumPy, computed in `float64` by the rule of
  "Dequantization" and returned as `float32`, for any of the four scale elements),
  `from_leased(record)` (a `QuantizedTensor` whose fields may be `TensorLease` handles), and the
  conversions below. `data/typed.py` gains `t.quantized_tensor`, the `TruTypeDef` of the
  built-in, for hosted members.
* The six fields, since 2026-12-10: `Blocks: list[int] | None` (default `None`), `Packing: int`
  (0), `Scale`, `Values`, `Width: int` (0) and `ZeroPoint`. The static methods
  `QuantizedTensor.per_axis(rank, axis)` and `QuantizedTensor.blocked(rank, axis, block_size)`
  give the `Blocks` of the two common forms and raise `ValueError` (`Axis 3 is outside rank 2.`,
  `Block size 0 is not from 1 to 4294967295.`). A decoded `Blocks` is a plain `list` of `int`. In
  code it is a `list` or a `tuple`; an `ndarray` there is refused by rule 0. A list of zeros is
  kept as it is, never turned into `None`.
* `_compose_defined` (`data/codec.py`) writes `Packing` and `Width` through `esiur.data.widths`
  `UInt8` and `UInt32`, and a `Blocks` list or tuple of integers in range as a
  `TypedList<UInt32>`, by their declared TRU (`_declared_width`); that cast applies to the
  built-in record only.
* Rule 0 by wire type: `_parse_record` notes, for a well-known record only, each field declared
  an integer or a list of integers that did not arrive as one, with the bytes of its TDU;
  `data/wire_notes.py` keeps the notes in a `WeakKeyDictionary` keyed by the record, so the
  dataclass has no extra field (`wire_field_note(record, name)` returns the note while the field
  still holds the decoded object). `validate()` refuses a noted field with the message with no
  tail before it looks at the value; `_compose_defined` writes a noted field with the bytes it
  arrived in, and the copy the lease code makes of a record to put heads in it
  (`net/call_leases.py`) carries the notes over. A record built in code has no notes and is
  judged by value, as in TypeScript: an `int`, a NumPy integer or a `float` with an integral
  value in range passes and is written as the declared type (so `Packing=4.0` is the integer 4),
  a `bool` never passes, and neither does a `float` with a fraction, a `Decimal` or a string.
  Two limits: the note is held by identity, so a field set in code to another object of the same
  value is judged by value; and the general composer writes a Python `float` with an integral
  value as an integer, so this library cannot itself send `Packing` as a `Float32` 4.0 (the
  tests make those bytes by hand and take the others from the fixture).
* The built-in table is a module-level table (`data/wellknown.py`), not an entry of any
  `TypeRegistry`, because connections default to `registry=None`. It is consulted with or without
  a registry by `_compose_tdu`'s `definition_of` (today called only when `_TYPES.get()` is set),
  by `data/codec.py` before its refusal `Remote type definitions require a connection.`
  (`codec.py:985`), for `LocalType64` (and to refuse `RemoteType64` in the range), by
  `data/codec.py` `_parse_leased_item`, the reader of record heads in positions 6 and 8, which
  today takes the record branch only when `lim.types is not None` and resolves through
  `lim.types.by_id` (without it, a `Values` head is decoded as an inline tensor and fails), by
  `net/call_leases.py` `lease_positions` and `_record_definition` (which return `None` without a
  registry today), by the name lookup that `warehouse.py` uses for hosted-type signatures, and by
  `net/hosting.py` for `TypeDefById`, which answers with the fixed `TypeDefInfo` constant. The
  public `register_record` and `add` refuse the range.

**PyTorch.** `QuantizedTensor.from_torch(q)` and `.to_torch()`. torch is imported
when called. `to_torch()` accepts a record whose `Values` is `Int8`, `UInt8` or `Int32`, per
tensor (`Blocks` `Null` or all zeros) or per axis (one block of 1, the others 0; on rank 1 also
`[1]`), with no packing, and refuses every other, any other `Blocks` included, with
``to_torch: PyTorch has no quantized tensor for this record.`` `.to_float8()` is the inverse of
`from_float8`: for FP8 `Values` with `ZeroPoint` `Null` it returns the pair `(values, scale)` as
`torch` tensors, the scale in its own type and shape (the caller passes `blocks=record.Blocks`
to `from_float8` to get the record back), and refuses every other record with ``to_float8: the
record holds no FP8 values.`` `from_torch` has no `strict` parameter since 2026-12-10: it
guarded only the narrowing of the scale to `Float32`, which no longer happens.

| PyTorch | `QuantizedTensor` |
|---|---|
| `qscheme` per tensor (affine or symmetric) | `Scale` rank 0, `Blocks` `Null` |
| `qscheme` per channel (affine, symmetric) | `Scale` rank 1, `Blocks` 1 at `q_per_channel_axis()` and 0 elsewhere |
| `PER_CHANNEL_AFFINE_FLOAT_QPARAMS` | refused: the zero point is a float |
| `int_repr()` of `qint8`, `quint8`, `qint32` | `Values` `Int8`, `UInt8`, `Int32` |
| `q_scale()`, `q_per_channel_scales()` (binary64) | `Scale` `Float64`, with every bit PyTorch holds. `to_torch` widens a scale of another element exactly, so a record made from `Float32` scales comes back from PyTorch with a `Float64` scale of the same values |
| `q_zero_point()`, `q_per_channel_zero_points()` (int64) | `ZeroPoint` of the `Values` element; a value outside its range is refused; all zeros become `Null` |
| `torch.float8_e4m3fn`, `torch.float8_e5m2` tensor and a separate scale (the scaled-matmul convention: the real value is the element times the scale) | `from_float8(values, scale, axis=None, block_size=0, blocks=None)`: `axis` and `block_size` state the per-axis form and blocks along one axis (per-token-group scales), and `blocks` gives `Blocks` itself, for blocks in two or more dimensions (it is given without the other two). The scale keeps its type when it is `float16`, `bfloat16`, `float32` or `float64`; a Python number is a `Float64`. `ZeroPoint` `Null`. PyTorch has no quantized FP8 tensor type, so this is a pair, not a `qscheme` |
| `quint4x2`, `float4_e2m1fn_x2` | refused in this version (open question 5) |
| `torch.float8_e4m3fnuz`, `float8_e5m2fnuz` | refused by name |

FP8 tensors without quantization go to and from PyTorch through bytes, documented, not wrapped:
`torch.from_numpy(a.view(numpy.uint8)).view(torch.float8_e4m3fn)`, and
`t.view(torch.uint8).numpy().view(ml_dtypes.float8_e4m3fn)` back.

**ONNX `QuantizeLinear` / `DequantizeLinear`.** `QuantizedTensor.from_onnx(y, y_scale,
y_zero_point=None, axis=1, block_size=0, y_type=None)` and `.onnx_parameters()`,
which returns the arrays and attributes as a `dict`; onnx is not imported. Arrays come and go as
NumPy, in the form `onnx.numpy_helper.to_array` returns and `from_array` takes. For 4-bit `y` and
`y_zero_point` that form is unpacked, one element per value, in the logical shape:

* `from_onnx` accepts `ml_dtypes.int4`, `uint4` and `float4_e2m1fn` arrays (current onnx), and
  `int8` or `uint8` arrays of the values or 4-bit codes (older onnx) when `y_type` names the
  `TensorProto` type (22, 21 or 23), since such an array is otherwise read as `Int8` or `UInt8`.
  It packs the values into rows itself. Raw `raw_data` bytes are not accepted.
* `onnx_parameters()` returns 4-bit values and zero points as unpacked `ml_dtypes.int4`, `uint4`
  or `float4_e2m1fn` arrays in the logical shape, which `from_array` packs as ONNX does.
* The scale keeps its type: `onnx_parameters()` returns `y_scale` as a `float16`,
  `ml_dtypes.bfloat16`, `float32` or `float64` array, the element of `Scale`, with its bytes. The
  `scale_dtype` parameter is gone since 2026-12-10; the round-trip test compares the scale's
  dtype and bytes.
* ONNX has one `axis` and one `block_size`. `onnx_parameters()` states a record that is per
  tensor (`Blocks` `Null` or all zeros: `axis` 1, `block_size` 0), per axis (one block of 1, the
  others 0: that `axis`, `block_size` 0) or blocked along one axis (one block above 1 and every
  other 1: that `axis` and block; every block 1, on rank 2 or more, is `block_size` 1 on `axis` 1;
  on rank 1, `[1]` is per axis and `[n]` blocked on axis 0), and refuses every other with
  ``onnx_parameters: ONNX has one axis and one block size and cannot state blocks [2,3].`` (a
  `ValueError`, the blocks written as in rule 4).

| ONNX | `QuantizedTensor` |
|---|---|
| `y` of `int8` (3), `uint8` (2), `int16` (5), `uint16` (4), `int32` (6, `DequantizeLinear` only), `float8e4m3fn` (17), `float8e5m2` (19) | `Values` of the same element |
| `y` of `uint4` (21), `int4` (22), `float4e2m1` (23), unpacked as above | `Values` `UInt8` with packing 2, 1, 3, packed into rows by the helper. ONNX `raw_data` packs the flat sequence instead; for an even last dimension the bytes are the same |
| `float8e4m3fnuz` (18), `float8e5m2fnuz` (20), `int2`, `uint2`, `float6*` | refused by name |
| `y_scale` of `float16`, `bfloat16`, `float`, `double` | `Scale` of the same element, with its bytes |
| `y_scale` of `float8e8m0` | `Scale` `Float32`, which holds every one of its values; the type itself is lost. An integer array or a Python number becomes `Float64` |
| `y_zero_point` | `ZeroPoint`; absent or all zeros becomes `Null`. For `int4`/`uint4` (unpacked) it becomes `Int8`/`UInt8` |
| `axis` (default 1, negative counts from the end) | the dimension of `Blocks` that is not 0 (per axis) or not 1 (blocked), normalized to non-negative; an `axis` outside the rank of `y` is then refused. When the record is per tensor (next paragraph), `Blocks` is `Null` and `axis` is ignored, not normalized or checked |
| `block_size` | 0: `Blocks` is 1 at `axis` and 0 elsewhere (per axis). Above 0: `Blocks` is `block_size` at `axis` and 1 elsewhere, as `QuantizedTensor.blocked` gives. Ignored when the record is per tensor |
| `saturate` | not a field: an argument of `quantize_linear(x, ...)`, default `True` as in ONNX |
| `output_dtype` | implied by the `Values` element; `onnx_parameters()` returns it as the `TensorProto` id above |

**Per tensor or not.** `from_onnx` makes the record per tensor (`Scale` and `ZeroPoint` of rank
0, `Blocks` `Null`), as ONNX Runtime and the ONNX reference treat a one-element
scale, when `y_scale` is a scalar (rank 0), whatever `axis` and `block_size` are; or when
`y_scale` has shape `[1]`, `block_size` is 0, and `axis` is outside the rank of `y` or
`y.shape[axis]` is not 1. Otherwise `y_scale` keeps its shape and the record is per axis
(`block_size` 0) or blocked, and a scale of shape `[1]` stays rank 1. So a `y` of shape `[4]` with
`y_scale` `[1]`, `axis` 0 and `block_size` 4 is blocked on axis 0; with the default `axis` 1 the
same call is refused, since axis 1 is outside a `y` of rank 1. With `axis` 0 and `block_size` 0 on a
`y` of shape `[1, 3]` it is per axis. `onnx_parameters()` gives `y_scale` back in the record's
shape: rank 0 for a per-tensor record, so a `[1]` scale made per tensor comes back as a scalar.
A record whose `Blocks` is a list of zeros is per tensor to ONNX too, and comes back from
`from_onnx` with `Blocks` `Null`.

`onnx_parameters()` writes `y_zero_point` as zeros of the element type when `ZeroPoint` is `Null`,
since ONNX infers the output type from it.

`quantize_linear(x, scale, zero_point=None, axis=None, block_size=0, element=..., saturate=True)`
is a NumPy implementation of the `QuantizeLinear` formula, with the division in binary64. It
returns a `QuantizedTensor`, with `ZeroPoint` set as `from_onnx` sets it. `axis=None` is allowed
only with a rank-0 scale and `block_size` 0; otherwise it is refused with
``quantize_linear: a scale of rank 1 needs an axis.`` (with the scale's rank), and a given `axis`
is normalized and checked as in `from_onnx`. `from_float8` takes `axis` by the same rule. The
scale is never checked: a zero or negative scale is used as given, and it keeps its type as in
`from_onnx`.

* integer elements: `x / scale` in binary64, rounded to an integer, nearest even; plus the zero
  point; clamped to the element's range (`saturate` does not apply). An infinite quotient clamps;
  a NaN quotient (a NaN in `x` or `scale`, or 0 / 0) is refused with
  ``quantize_linear: x / scale is NaN at index 3.`` (the flat index of the first);
* FP8 elements: `x / scale` in binary64, plus the zero point widened to binary64, narrowed once by
  "Narrowing" with `saturate`; there is no rounding to an integer (0.3 with scale 1 is E4M3 `2A`,
  0.3125, not 0).

`element` names one of the seven `Values` elements of rule 1 (as a `t` type, a `TruIdentifier` or
a NumPy name; by default the element of `zero_point`, or `uint8` as in ONNX), and the result is
never packed.
4-bit output (`int4`, `uint4`, `float4_e2m1fn`) is not produced in this version and is refused
with a message that names it, since FP4 has no rule under "Narrowing" and no NaN or infinity for
the non-saturating mode. A caller with 4-bit values builds the record with `from_onnx`.

`dequantize()` is `DequantizeLinear` by the rule of "Dequantization". Both are tested against
hand-computed vectors. ONNX divides in the input's float type (`float32`) and PyTorch multiplies by
a `float32` reciprocal of the scale, so near a tie (a quotient of 2.50000001 is 3 here and 2 in
`float32`) they can give another integer. The tests against `torch.quantize_per_channel` (where
torch is importable in the dev environment) and the ONNX reference therefore allow a difference
of one quantum, and the hand-computed vectors keep their quotients away from ties.

### Go

* `data/tru.go`: `TruFloat8E4M3 = 0x1A`, `TruFloat8E5M2 = 0x1B`; the names map; the tensor-only
  set; `T.F8E4M3`, `T.F8E5M2`; `T.QuantizedTensor`, the `TruTypeDef` of the built-in.
* `ParseTensorType` (`data/tensor.go`) matches by `strings.EqualFold` on the enum name, which
  folds `bfloat16` to `BFloat16` but never `float8_e4m3fn` to `Float8E4M3`. The fixture test's
  `elementNamed` (used by `TestTensorRegions` and `TestRegionsATensorDoesNotHave` with the JSON
  `dtype`) therefore gets a dtype table first: `float8_e4m3fn` is `TruFloat8E4M3` and
  `float8_e5m2` is `TruFloat8E5M2`, then the enum-name match. `elementOf` and `dtypeName` in
  `data/lease_fixture_test.go` use the same table in both directions, since `dtypeName` lowercases
  the enum name today and would write `float8e4m3`.
* `data/convert.go` `TruOf` maps `QuantizedTensor` to `T.QuantizedTensor` and `*QuantizedTensor`
  to its nullable form, before its registry lookup; today a struct it does not find becomes
  `Dynamic`, and hosted members (`resource/hosted.go`) are typed through it.
* `data/tensor.go`: `type Float8E4M3 uint8`, `type Float8E5M2 uint8` with `.Float32()`,
  `Float8E4M3From(float32)` (the default rule; a `float32` widens to `float64` exactly, so
  saturation from one goes through the next function), `Float8E4M3FromFloat64(float64, saturate
  bool)`, the same for E5M2; `tensorElementSizes`; the `TensorElement` union; `elementOf`, which
  gets explicit `case Float16`, `case Float8E4M3` and `case Float8E5M2` and a default that panics
  (the union makes it unreachable), so an unlisted type is reported, never mapped to `Float16`;
  `Bytes()`
  cases for the two named byte types, since `[]uint8` is matched by its exact type;
  `decodeTensor`; `tensorGoTypes`; `data/tensorhead.go` (allocation) and `ep/leases.go`
  (`TensorLease`).
* `data/quantized.go`: `QuantizedTensor` with the six fields in order, since 2026-12-10 (`Blocks
  []uint32`, `Packing uint8`, `Scale AnyTensor`, `Values AnyTensor`, `Width uint32`, `ZeroPoint
  AnyTensor`), `Validate`, `Dequantize` (returning `(*Tensor[float32], error)`, for any of the
  four scale elements), the packing constants `QuantizedPackingNone` to
  `QuantizedPackingFloat4E2M1`, and the function `QuantizedTensorFromLeased(ctx, *LeasedRecord)`,
  since Go has no static methods. For the same reason the helpers of `Blocks` are the functions
  `QuantizedPerAxis(rank, axis)` (1 at `axis`, 0 elsewhere) and `QuantizedBlocked(rank, axis,
  blockSize)` (`blockSize` at `axis`, 1 elsewhere); both panic with the messages of TypeScript's
  `RangeError` (`Axis 3 is outside rank 2.`, `Block size 0 is not from 1 to 4294967295.`).
  `ValidateQuantized(value)` is the member-boundary check of a top-level value. `Scale` is an
  `AnyTensor`, as `Values` and `ZeroPoint` are, because the field is `Dynamic`: a received scale
  decodes to a `*Tensor[Float16]`, `*Tensor[BFloat16]`, `*Tensor[float32]` or `*Tensor[float64]`,
  and `Validate` refuses `nil` (rule 3).
* `Blocks` is `nil` for `Null`. An empty list that is not `nil` is composed as an empty list
  (`C1`, a `TypeOfTarget` with no content) and decodes to an empty list that is not `nil`, so the
  two stay apart as on the wire; a list of zeros is kept as it is. The definition declares the
  field `T.Nullable(T.List(T.U32))`.
* Rule 0 by wire type: a decoded field keeps the Go type the parser gave it, which says what was
  sent (`float32`, `Decimal`, `bool`, `string`, `[]any` for a plain `List`, `[]int32` for a
  `TypedList<Int32>`). `quantizedFromFields` sets a field that fits (an integer type in range, a
  typed list of integers in range, a tensor) in its Go field; when one does not, the record keeps
  all six as they were decoded, and `Validate`, the composer and `Dequantize` read those until an
  exported field is changed in code. Two things the Go types alone do not give are added by the
  record parser, for this record only (`quantizedDecodedField`, called from `recordValues` in
  `data/parse.go`, so the leased-record path has them too): a `TypedList<UInt8>` in `Blocks`
  decodes to the `[]uint8` that `RawData` decodes to, so it is widened to `[]uint32` there, where
  the TDU still tells them apart, and rule 0 refuses a `[]uint8`; and `Packing`, `Width` or
  `Blocks` that did not arrive as an integer or a list of integers in range is kept as a
  `sentField`, the decoded value with the bytes of its TDU, which the composer writes again as
  they arrived. Without it the composer, which writes a number in its narrowest form, would turn
  a `Float32` 1 into the `Int8` 1 that rule 0 takes. Go therefore composes every refused entry of
  `quantizedFields` again byte for byte, the three TypeScript cannot included; an accepted entry
  is composed again in its declared types. A record built in code has typed fields and always
  passes rule 0; in a `LeasedRecord` built in code the integer fields are judged by their Go
  type.
* The built-in table is a module-level table (`data/wellknown.go`), not an entry of any
  `TypeRegistry`, because `cfg.Registry` is nil by default; nothing is inserted into a registry.
  It is consulted with or without a registry by the composer's `DefinitionOf` (today called only
  when `c.Types != nil`), by `data/parse.go` `defined` before its refusal `Remote type definitions
  require a connection.`, by `RecordValues` and the record-head path of `data/leases.go` (which
  return false on a nil registry today), by the name lookup `warehouse.go` uses for hosted-type
  signatures, by `TruOf`, and by `ep/hosting.go` for `TypeDefById`, which answers with the fixed
  `TypeDefInfo` constant. The public `Add` and `RegisterRecord` refuse the range.
* `ep/hosting.go` `typeDefByID` reads the id with `integer()`, which goes through `data.ToInt64`
  and refuses any id at or above 2^63 with `The type id must be an integer.` It reads the id as a
  `uint64` instead, then looks in the built-in table before `warehouse.TypeByID`. A hosting test
  asks a Go node for `0xFFFFFFFFFFFFFF01` and gets the pinned answer.

### Cost

| | .NET | TypeScript | Python | Go |
|---|---|---|---|---|
| FP8 elements | 2 structs, ~12 switch sites | ~10 sites, 4 helpers | ~10 sites, 4 helpers, the ml_dtypes name mapping | 2 types, ~12 sites |
| Well-known ids | `LocalTypeDef` constructor, built-in table, compose, 2 parse paths, fixed `TypeDefInfo`, `TypeDefById`, `LinkTypeDefs` skip, sync skip, no caching of a received one, registration refusal | module table, compose and `recordFields` without a warehouse, parse, fixed `TypeDefInfo`, `TypeDefById`, `LinkTypeDefs` skip, no caching of a received one | module table, compose without a registry, codec, `_parse_leased_item`, lease positions, signature names, fixed `TypeDefInfo`, `TypeDefById` | module table, compose without a registry, parse, leases, `TruOf`, signature names, fixed `TypeDefInfo`, `TypeDefById` read as `uint64` |
| `QuantizedTensor` | class, validation at the member boundary, journal byte count, store refusal, generator and CLI mapping | class, `t.quantizedTensor`, integer casts in `recordCompose`, validation, journal byte count | dataclass, `t.quantized_tensor`, integer casts in `_compose_defined`, validation, PyTorch and ONNX conversions | struct, `T.QuantizedTensor`, validation |
| Tests | fixture element names, record vectors, lease-fixture ids as strings | generator (the largest part), fixture count read from the fixture, lease-fixture ids as strings | fixture count read from the fixture, conversions, lease-fixture ids as strings | fixture, `elementNamed` dtype table, lease-fixture ids as strings |

The order is the roadmap's: .NET and TypeScript together, then Python, then Go; within each, the
FP8 elements (items 4, 5 and 10) first, and the record, with its packing, after the owner answers
items 1 to 3.

## Conformance

`tensor-v1.json`, from `tools/gen-tensor-fixture.mjs` in esiur-ts, regenerated and copied to all
four libraries in one change, with the entry counts corrected to the regenerated file in
`tensor-type.md` ("Conformance"), `tensor-arguments.md` and `dotnet-parity-matrix.md`. The reserved
range leaves every counted TypeDef id, `LeasedLayer`'s id 1 included, as it is; the only change to
existing entries is the form of the K sections' TypeDef ids ("The record" below). The hard-coded
element count 13 in `test/conformance/tensor-fixtures.test.ts` (every `toBe(13)` element-count
assertion, nine places) and `tests/test_tensor_fixture.py` (two places) is
replaced by the count of elements read from the fixture, so the next element type changes no test
constant. "Thirteen" becomes "fifteen" in `tensor-type.md` and `tensor-chunked-storage.md`, where
it is a count; `tensor-bfloat16.md` ("A thirteenth tensor element type") and `ml-roadmap.md` ("a
thirteenth row") state BFloat16's own position and stay.

The regenerated file has 1019 entries: 593 in the sections of `tensor-type.md`, 318 in those of
`tensor-large.md`, `tensor-reattach.md`, `tensor-region-writes.md` and `tensor-arguments.md`, and 108
in the six sections of this design (`float8Narrowing` 51, `wellKnown` 5, `quantized` 16,
`quantizedAccepts` 3, `quantizedRejects` 24, `quantizedFields` 9). The element count the tests read is the number of
distinct elements in `tensors`, 15, and each test also checks it against its own library's element
types. `tensor-ragged.md` later added `values-ragged` to `quantizedRejects` (25) and brought the
file to 1146 entries, and `call-deadline.md` to 1166. `pre-freeze-changes.md` generated the
sections of the record again on 2026-12-10: `quantized` has 23 entries (16 before),
`quantizedRejects` 29 (25) and `quantizedFields` 29 (9); `wellKnown` (5), `quantizedAccepts` (3),
`leasedCalls` (26) and `leasedReplies` (9) keep their counts and change the bytes of the entries
that hold the definition or a record. No other section changed, and the file had 1197 entries.
`review-follow-ups.md` gave `nested-in-list` of `quantizedRejects` its message and added
`nested-in-map`, `nested-in-tuple` and `nested-in-record`: `quantizedRejects` has 32 entries (29
before), no other entry changed, and the file has 1200.

`tensor-type.md` also changes where this design changes what it says:

* the element table gains the two rows of "Element types";
* the paragraph under "Type descriptor" that makes `Float16` and `BFloat16` tensor-only names all
  four types;
* the Casting bullet "There is no list of `Float16` or `BFloat16`, so rule 3 never applies to them"
  covers the two FP8 types, and rule 2 says that a number given for an FP8 tensor is narrowed by
  the default rule of this design's "Narrowing", on the sender and on the receiver;
* the JSON nested-array sentence that an out-of-range float element "becomes an infinity" reads
  "an infinity, or NaN for `Float8E4M3`";
* the `dtype` list (see "JSON").

**The elements.** `Float8E4M3` and `Float8E5M2` join `ELEMENTS`, so they get every per-element
entry: descriptors, tensors at ranks 0, 1 and 3 and empty, the JSON form, nested arrays at ranks 0
to 3, regions, heads, region reads and writes, lease reads. The element names in the fixture are
the .NET enum names, which `TensorConformanceFixtureTests` parses with `Enum.Parse`. The test
helpers that turn an element name into a `dtype` by lowercasing it (Python `DTYPES` and
`DTYPE_NAMES` in `tests/test_tensor_leases.py`, TypeScript `DtypeName` and `ELEMENT_OF`, Go
`dtypeName` and `elementOf` in `data/lease_fixture_test.go`) read the library's own `dtype` table
instead, the one its JSON form uses. Named entries:

* `float8e4m3-special-values` (`7F`, `FF`, `00`, `80`, `01`, `07`, `08`, `7E`, `FE`) and
  `float8e5m2-special-values` (`7C`, `FC`, `7D`, `7E`, `7F`, `FF`, `00`, `80`, `01`, `04`, `7B`),
  tensors of shape `[9]` and `[11]` in that order, in `tensors` and `json` (`notifications` has no
  FP8 special-values entry);
* in `jsonNested`: `float8e4m3-ties-to-even` (1.0625 → `38`), `float8e4m3-rounds-once`
  (1.0625 + 2^-30 → `39`, where `Float32` would give `38`), `float8e4m3-464-is-max` (464 → `7E`),
  `float8e4m3-overflow-is-nan` (464.0001 and 465 → `7F`, -1000 → `FF`), `float8e4m3-subnormals`
  (2^-10 → `00`, 1.5 × 2^-10 → `01`, -2^-10 → `80`), `float8e5m2-rounds-once` (1.125 + 2^-20 →
  `3D`, where `Float16` would give `3C`), `float8e5m2-overflow-is-infinity` (61440 → `7C`, 61439 →
  `7B`, -1000 → `E4`), `float8e5m2-subnormals` (2^-17 → `00`, 2^-16 → `01`),
  `float8-negative-zero`. Each value was checked against ml_dtypes 0.7.0. A `jsonNested` entry has
  one element, so `float8-negative-zero` is the `Float8E4M3` entry (`[-0.0,0.0,-0,0]` →
  `80 00 80 00`) and `float8e5m2-negative-zero` is its `Float8E5M2` twin. Two entries carry a
  second value: `float8e4m3-ties-to-even` is `[1.0625, 1.1875]` → `38 3A`, and
  `float8e4m3-rounds-once` is `[1.0625 + 2^-30, 1.0625 - 2^-30]` → `39 38`. A Python test that
  reads these texts parses with `json.loads(..., parse_int=float)`, since `json.loads` reads the
  integer `-0` as `0` and loses its sign;
* a new section `float8Narrowing`: every row of the narrowing table and the inputs above, with
  `saturate` false and true (464 → `7E`; 465 → default `7F`, saturate `7E`; 61439 → `7B`;
  61440 → default `7C`, saturate `7B`; infinity; NaN), checked by the helpers of all four libraries, since Python and Go have no JSON
  form. Every input is given as its binary64 bit pattern in hex, and each test builds the number
  from those bits, never from a platform NaN constant. The NaN inputs, with and without `saturate`,
  are `7FF8000000000000` (E4M3 `7F`, E5M2 `7E`), `7FF0000000000001` (E4M3 `7F`, E5M2 `7E`) and
  `FFF8000000000000` (E4M3 `FF`, E5M2 `FE`); the
  last is marked `signVisible`, and TypeScript, whose numbers do not carry a NaN's sign reliably,
  skips the entries so marked. The section also holds one Casting rule 2 entry, checked by .NET
  and TypeScript only, on the sender and on the receiver: the list `[1, 465]` given for a declared
  `Tensor<Float8E4M3>` becomes `38 7F`.

  An entry carries both results:
  `{name, kind: "narrow", element, input, bits, saturateBits, signVisible}`, with `element`
  `Float8E4M3` or `Float8E5M2`, `input` 16 lowercase hex digits of the binary64 bits
  (big-endian), `bits` the default result and `saturateBits` the result with `saturate`, 2
  lowercase hex digits each, and `signVisible` on every entry, true only for `FFF8000000000000`.
  The rule-2 entry is told apart by its `kind`: `{name: "float8e4m3-casting-rule-2", kind: "cast",
  element, declared: "491a01ffffffff", list: [1, 465], dataHex: "387f"}`, `declared` being
  `Tensor<Float8E4M3>[*]`. Beside the inputs above, the section holds 1, ±448, 1e300, ±Infinity,
  the smallest and largest subnormal, the tie just below the smallest normal, 2^-10 + 2^-40,
  5e-324, ±0, -1e6, ±61440, 1.5 × 2^-16 and, for E5M2, a NaN with payload `7FF4000000000000`: 50
  narrowing entries and the rule-2 entry. It sits after `jsonReads`, and every input of an FP8
  `jsonNested` entry has an entry in it;
* in `rejects`: each element as a descriptor outside a tensor, as a list descriptor and as a list
  value (six entries); in `jsonRejects`: `float8_e4m3` and `float8_e4m3fnuz` as a `dtype`
  (`object-dtype-float8-e4m3` and `object-dtype-float8-e4m3fnuz`);
* `float8e4m3-equal-shapes` in `tensorLists`, `float8e5m2-one-past-the-edge` in `regionRejects`,
  `region-float8e4m3` in `notifications`, and `float8e4m3-3x4-interior` and
  `float8e5m2-3x4-interior` in `leaseReads`.

**The record.** Four new sections. Every TypeDef id in them is a decimal string, as `typeId`
already is: `JSON.parse` would round 18446744073709551361 to 18446744073709552000. The TypeDef ids
of the K sections (`record.typeDefId` and `records[].typeDefId` in `leasedCalls`,
`leasedReplies` and the others) become decimal strings too, in the existing entries as in the new
ones, so the field has one form in the file. The lease-fixture tests of each library change with
it: they parse the id as a 64-bit unsigned value from the string (.NET
`TensorConformanceFixtureTests`, which reads it with `GetInt32()` today; Go
`data/lease_fixture_test.go`, whose `TypeDefID uint64` field takes a `,string` tag; Python
`tests/test_tensor_leases.py`; the TypeScript fixture test), and resolve an id in the reserved
range from the built-in table, never from the fixture's `records`, `LeaseRecords`, `RECORDS` or a
test registry. Their describe and compare helpers write the id as its decimal string too (Python
`describe` and `comparable`, Go `describeLease` and `comparableLease`, TypeScript `describeLease`,
`comparableLease` and `typeDefId: string` in `LeaseValue`), so the existing record entries still
compare equal.

* `wellKnown`: for `0x…FF01`, the name, the two byte strings of "The fixed `TypeDefInfo`" (the
  canonical form and the `TypeDefById` answer) and the signature, which every library must
  produce from its built-in constant; the references `46 01 FF…FF` and `C6 01 FF…FF`; and
  `47 01 FF…FF` (`RemoteType64`) as a reject, with its message. Five entries, told apart by
  `kind`: `definition` (`typeDefId`, `typeName`, `fields` with each field's name and TRU in hex,
  `canonical`, `answer`, `signature` as a decimal string), `reference` (`hex`, `typeDefId`,
  `nullable`) twice, `signatureReference` (`hex`: `46` and `name64("Esiur.QuantizedTensor")`
  little-endian, `4663a11070e1c75ffe`) and `reject` (`hex`, `message`).
* `quantized`: records with their hex, fields and dequantized `Float32` values (bit patterns, by
  the evaluation order of "Dequantization"), which each library composes to the same bytes, reads
  back and dequantizes: the three examples under "Bytes"; per tensor `UInt8` with a zero point of
  128; per axis on the last axis; blocked (`[4, 6]`, blocks `[1, 4]`, scale `[4, 2]`);
  per-channel `Float8E5M2` on axis 1 of a rank-3 tensor; `Int16`; `Int32` with `|v - z|` above
  2^24 and a scale that is not a power of two; `UInt4` and `Float4E2M1` packing with an even width;
  a rank-0 `Values`; an empty `Values` with a rank-1 scale of size 0; an empty packed `Int4`
  `Values` `Tensor<UInt8>[2,0]` with `Width` 0 and a rank-0 scale; and an unknown packing code 9,
  `Values` `Tensor<UInt8>[2,3]`, `Width` 5, a rank-0 scale, `Blocks` and `ZeroPoint` `Null`, which
  passes the reduced check for an unknown code, round-trips to the same bytes and is refused by
  `Dequantize` with `Packing 9 is not known here.` No JSON text is pinned. A sixteenth entry,
  `per-axis-uint16`, covers the one `Values` element of rule 1 the list leaves out. The `Int32`
  entry has `ZeroPoint` 7 and a value 16777224, so `v - z` is 16777217, and scale 3 gives
  50331652. Seven entries were added on 2026-12-10: `blocks-2-by-3` (values `[4, 6]`, blocks
  `[2, 3]`, scale `[2, 2]`, with a zero point), `blocks-2-by-3-short-last-block` (values `[5, 7]`,
  scale `[3, 3]`), `blocks-rank-3-mixed` (values `[2, 3, 4]`, blocks `[0, 1, 2]`, scale `[3, 2]`),
  `blocks-all-zero` (blocks `[0, 0]`, a rank-0 scale, composed again as `[0, 0]`),
  `scale-float64` (scales 0.001 and 1/3, which `Float32` cannot hold), `scale-float16` and
  `scale-bfloat16`. 23 entries. An entry is `{name, hex, fields, dequantized, refusal}`: `fields`
  holds the six fields by name, `Blocks` as an array of numbers or `null`, a tensor field as
  `{dtype, shape, data}` with `data` the little-endian element
  bytes in hex, or `null`; `dequantized` is `{shape, data}` with the `Float32` bit patterns in hex,
  or `null` when `refusal` holds the message.
* `quantizedAccepts`: pairs of a declaration and a value that are accepted: a `QuantizedTensor`
  against a member declared `QuantizedTensor`, nullable and not, and `Null` against the nullable
  one. A value of another type for a `QuantizedTensor` member, or a `QuantizedTensor` for a tensor
  member, fails where argument binding fails for any mismatched record today, with each library's
  own message; this design adds no check for it and the fixture pins none. An entry is
  `{name, declared, value}`, both in hex.
* `quantizedRejects`: one record per message of "Validation", with its message and its outcome at
  the member boundary (as an argument or a written property: Execution `RuntimeException`; as a
  return value on the node: Execution `RuntimeException`; as a reply: the same, failed locally;
  in an attach reply: the attach fails; as a notification: dropped, no reattach), including, for unknown code 9, an
  `Int8` `Values` and a `Values` `Tensor<UInt8>[2,3]` with `Width` 0; a top-level invalid record
  refused on send, and the same record inside a list, a map, a tuple and another record, which a
  sender does not check and a receiver refuses; and the references
  `46 02 FF…FF` and `C6 02 FF…FF`
  (`TypeDef 18446744073709551362 is reserved and not known here.`), and, added by
  `tensor-ragged.md`, `values-ragged` (kind `record`, a `Values` of `Ragged<Int8>[2,~]`). On
  2026-12-10 the eight entries of the old rules 3 and 4 left (`axis-outside`,
  `scale-rank-0-with-axis`, `scale-rank-0-with-block-size`, `scale-rank-1-without-axis`,
  `scale-rank-2-without-axis`, `per-axis-scale-size`, `blocked-scale-shape`,
  `packing-9-axis-outside`) and twelve came: `scale-int8`, `scale-ragged`, `blocks-count`,
  `blocks-empty-rank-2`, `scale-shape-per-tensor`, `scale-shape-all-zero-blocks`,
  `scale-rank-0-with-blocks`, `scale-shape-per-axis`, `scale-shape-blocked`, `scale-shape-2-by-3`
  (a `Float64` scale), `scale-shape-packed` and `packing-9-blocks-count`, which made 29. 32
  entries since `review-follow-ups.md`, in three kinds:
  `record` (`hex`, `fields`, `message` with its `QuantizedTensor ` prefix, `outcomes`), `nested`
  (below) and `reference` (`hex`, `message`). `outcomes` is the same object on every record entry:
  `{"send":"refused", "argument":{"errorType":"Exception","code":0}, "writtenProperty":{…the
  same}, "returnValue":{…the same}, "reply":{"errorType":"Exception","code":0,"local":true},
  "attachReply":"attachFails", "notification":"dropped"}`, where `Exception` is the Execution
  error type and code 0 is `RuntimeException`.

  A `nested` entry is the record of `values-float32` inside another value, which a receiver
  refuses with that record's message:
  `{name, kind: "nested", container, hex, fields, message, records, outcomes}`.
  * `hex` is the whole value, and `container` says what it is:

    | `name` | `container` | The value in `hex` |
    |---|---|---|
    | `nested-in-list` | `list` | the `List` `[record]` |
    | `nested-in-map` | `map` | the dynamic `Map` (TDU `0x46`, `0x4E` with its length bits) `{"k": record}`. .NET has no parser for the dynamic `Map`: it composes and walks this value, and a message that carries it fails to decode there, as any dynamic `Map` does |
    | `nested-in-tuple` | `tuple` | `Tuple2<String, QuantizedTensor>` `("a", record)`, the record written as `TypeOfTarget` |
    | `nested-in-record` | `record` | the record `LeasedOuter` of the lease sections (`LocalType8`, TypeDef 2: `inner` `Dynamic`, `step` `String`) with `inner` the record and `step` `"x"` |

  * `fields` is the inner record, as on a `record` entry, and `message` its refusal with the
    `QuantizedTensor ` prefix (it was `null` until 2026-12-10, with a `reason`, when nothing
    checked a nested record).
  * `records` gives the record types the value needs besides the built-in one, in the form of
    the lease sections (`tensor-arguments.md`, "Conformance"): empty for three entries, the
    definition of `LeasedOuter` for `nested-in-record`. A library resolves it from the registry
    its lease tests already have.
  * `outcomes` is the same object on the four entries:
    `{"send":"notChecked", "argument":{"errorType":"Exception","code":0}, "writtenProperty":{…the
    same}, "returnValue":"notChecked", "reply":{"errorType":"Exception","code":0,"local":true},
    "attachReply":"attachFails", "notification":"dropped",
    "streamItem":{"errorType":"Exception","code":0,"local":true}}`. `send` and `returnValue` are
    `notChecked` because a sender checks the top level only; `streamItem` is the stream ending at
    the caller. A top-level record as a stream item has the same `streamItem` outcome, which the
    `record` entries do not repeat.
  * Each library decodes `hex`, finds the parser's note set, checks that its top-level check
    passes the value and that its check of a received value refuses it with `message`, and
    composes the value again to `hex`.

* `quantizedFields`: records whose fields are sent as other types (rule 0, and the messages with
  no tail of rules 1 and 3). An entry is
  `{name, hex, message, dequantized}`: `message` is the refusal, with its `QuantizedTensor `
  prefix, or `null` for a record that validates, whose `dequantized` (`{shape, data}`, as in
  `quantized`) then equals that of the `quantized` entry with the declared types. The record of
  each entry is decoded from `hex` and checked; its outcomes at the member boundary are those of
  `quantizedRejects`. A library that composes the decoded record again writes `hex`, or bytes
  that are refused with the same message (rule 0, on relays). 29 entries, in this order:
  * an integer out of range, named in decimal: `packing-uint16-300`, `width-uint64-2pow32`,
    `width-int8-minus-1`;
  * `Null`: `packing-null`, `width-null`;
  * a float, a decimal, a `Bool` and a string, each with the message with no tail:
    `packing-float32` (`Float32` 1), `packing-float32-300`, `packing-float64-fraction` (1.5),
    `width-float64` (3), `packing-decimal` (`Decimal128` 1), `packing-bool` (`True`), `width-bool`
    (`False`), `width-string` (`"3"`);
  * the order of the rule: `packing-and-width` (both wrong, `Packing` is named) and
    `width-and-blocks` (`Width` is named);
  * `Blocks`: `blocks-float32-list` (`TypedList<Float32>`), `blocks-list` (a plain `List` of two
    `UInt8`), `blocks-uint8` (a single `UInt8`), `blocks-string`, `blocks-int32-list-negative`
    (`[-1, 1]`) and `blocks-uint64-list-2pow32` (`[1, 4294967296]`);
  * the messages with no tail of rules 1 and 3: `values-uint8` (a `UInt8` 5 in `Values`) and
    `scale-string` (`"0.5"` in `Scale`);
  * accepted: `width-uint16`, `packing-int64-width-uint64`, `blocks-typed` (the complete typed
    form `88 04 48 08 01 04` instead of `TypeOfTarget`), `blocks-uint8-list`, `blocks-int32-list`
    and `blocks-uint64-list`.

In the K sections: `quantized-values-leased` in `leasedCalls` and `leasedReplies` (the two packets
under "Bytes"), with `records` empty since the definition is built in, and
`quantized-scale-and-values-leased` in both, whose `Scale`, not only `Values`, is a head:
`leasedCalls` grows from 23 to 25 entries and `leasedReplies` from 6 to 8, and no existing entry
changes beyond the form of its ids. The TypeScript fixture test also composes and reads every
lease entry that names no counted record with no warehouse, and the bytes must match. The value vocabulary of these sections gains four kinds for the
record's other fields: `{"null":true}`, `{"uint8":n}`, `{"uint32":n}` and, since 2026-12-10,
`{"uint32List":[n, ...]}` for `Blocks`, each written as its
declared TRU (the list as `TypeOfTarget`, "`QuantizedTensor`"). `quantized-values-leased` has
`Blocks` `Null`; `quantized-scale-and-values-leased` has `Blocks` `[1, 32]` and a `Float32` scale
head of `[4096, 128]`. Each library's lease-test reader and describer takes them: TypeScript `LeaseValue`
and `JournalValue` in `tensor-fixtures.test.ts`, Python `argument()` and `describe()` in
`tests/test_tensor_leases.py`, Go `describeLease`, and .NET `TensorConformanceFixtureTests`. The
`FromLeased` check needs no entry of its own: each library decodes the `quantized-values-leased`
packets under the handle API, serves each lease from the entry's tensor, builds the record with
`FromLeased` (from a `LeasedRecord` in .NET and Go and from a `QuantizedTensor` holding a
`TensorLease` in TypeScript and Python) and compares it with the matching `quantized` record.

In Python, the ONNX conversion adds vectors for 4-bit `y` given as `ml_dtypes` arrays and as
`int8`/`uint8` with `y_type`, for what `onnx_parameters()` returns for packed values, for an empty
4-bit `y` of shape `[2, 0]`, for each case of "Per tensor or not" (a scalar `y_scale` with
`block_size` 4; a `[1]` `y_scale` on a rank-1 `y` with the default `axis` 1; a `[1]` `y_scale` with
`block_size` 4 on a `y` of `[4]`, with `axis` 0 (blocked) and with the default `axis` 1
(refused); a `[1]` `y_scale` with `axis` 0 on a `y` of `[1, 3]`), for a scale of each of the
four elements coming back in its own type, a `Float64` scale with its bits, and for the records
ONNX cannot state (`blocks-2-by-3` and the like), which `onnx_parameters()` refuses.

**Live exchange.** A function on each side that takes a `QuantizedTensor` and returns it with
every FP8 `Values` element negated (only the sign bit changes, so the result is exact) and the
scale doubled, called with an E4M3 and an E5M2 record holding 1, NaN, -0, the largest finite value
and the smallest subnormal; once with per-channel `Int8` `Values` above `InlineTensorLimit`, so both
lease positions are exercised; and an FP8 tensor property and a `QuantizedTensor` property read by
the other side. Between esiur-ts and .NET in both directions (`interop/tensor.test.ts`,
`interop/server.test.ts`), and between esiur-ts and Python and Go in both directions through their
interop tests. **Interop milestone:** these are the first exchanges in which Python and Go decode a
record defined by the other side, from a client with no registry of its own; it proves the
well-known definition needs no fetch. In Python, `from_onnx(...).onnx_parameters()` is checked
against the `quantized` vectors, the `to_torch` round trip against those with `Int8`, `UInt8` or
`Int32` values per tensor or per axis, the `to_float8` round trip against the FP8 ones, and
`to_torch` refusal against one blocked vector.

Each library also tests, between two peers of its own, the send and receipt outcomes of
"Validation" and the handle API with `FromLeased`, and since `review-follow-ups.md` the receipt
outcomes of a record in a list, a map value, a tuple and a field of another record at every
boundary (argument, written property, reply, attach reply, `PropertyModified`, event), a stream
item that holds one and one that is one, the message of the first of two invalid records, and
that a message without the record is not walked. esiur-ts covers the most there: every outcome
with the order of the caller step 4 checks, the unfit case of a record property above the
client's allocation limit, the refusal of a region of a record property, a client with no
warehouse that composes and leases the record, and a relay that passes an invalid record through
unchecked while the origin and the caller check it.

## Open questions

1. **Values and scale in one revision.** With the split layout, a KV-cache append writes new rows of
   the values property and new entries of the scales property as two regions and two revisions, and
   a reader between them sees new values with an old scale. `tensor-type.md` open question 1
   (several regions in one revision) would close it for any pair of properties. If that is not
   enough, the descriptor form remains possible behind element bit 7, which this design leaves free.
2. **A contract that states the scheme.** A member declared `QuantizedTensor` says nothing about
   the element of `Values` or the shape of `Scale`. A documented annotation key (for example
   `esiur.quantization`) on a member would cost no bytes and be covered by the signature; it is left
   out because no codec or helper would read it. If a contract needs a checked statement, an "any
   element" declaration with a check on the record's fields is the next step; both are additions.
3. **`Float64` scales.** Closed on 2026-12-10 by `pre-freeze-changes.md`: `Scale` may be
   `Float64` (decision 8), so a PyTorch scale keeps its bits.
4. **E4M3 overflow default.** The default here is NaN, as in ml_dtypes, OCP's non-saturating mode
   and the `BFloat16` precedent. ONNX saturates by default. The default decides what a JSON
   nested array and a list of numbers sent for an FP8 tensor (Casting rule 2, on either side)
   become. If the owner prefers saturation before 4.0 is final, only the narrowing rule, the
   `jsonNested` vectors and the rule-2 entry of `float8Narrowing` change; after 4.0 it changes
   what a list sent for an FP8 tensor turns into between peers, so it is no longer only a library
   behaviour. Refusing out-of-range numbers in JSON and in such lists is a third option.
5. **Packed pairs in PyTorch.** `float4_e2m1fn_x2` is a tensor of pairs and `quint4x2` does not
   document its nibble order. The conversion refuses both today. Mapping `float4_e2m1fn_x2` for an
   even last dimension is straightforward once a use case asks for it.
6. **MX and NVFP4.** MXFP8 and MXFP4 fit with blocks of 32 along the last dimension and E8M0
   scales widened exactly to `Float32`; an E8M0 scale stored as such needs only the element
   `0x1C`. NVFP4's second, per-tensor scale folds into a `Float64` block scale exactly. A record
   with a second scale would be a new well-known record.
7. **Two-dimensional blocks.** Closed on 2026-12-10 by `pre-freeze-changes.md`: `Blocks` has a
   block size per dimension (decision 3), so block-wise FP8 weights (`weight_block_size
   [128, 128]`) travel with a scale of `[out/128, in/128]`.
