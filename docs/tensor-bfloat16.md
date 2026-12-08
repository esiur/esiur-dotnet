# `BFloat16` tensor elements

Status: implemented, not released. Workstream A of `ml-roadmap.md`. A wire change, and part of the
baseline of protocol version 2 (see "Compatibility"). Applies to all four libraries.

Names below are written in .NET style (`PascalCase`); the other libraries use their own casing.

## Why

Most training and much inference runs in bfloat16. Before this change such a tensor had to be
converted to `Float32`, which doubles its size, or to `Float16`, which loses range (bf16 has the
exponent of `Float32`; `Float16` overflows above 65504), before it was sent.

## Goals and non-goals

Goals:

* A thirteenth tensor element type, carried as the bits it has, with no conversion on the way.
* Conversions to and from `Float32` in each library, for code that computes with the values.

Non-goals:

* Arithmetic on bf16 values. Every library widens to `Float32` and computes there.
* A typed list of `BFloat16`, or a `BFloat16` value on its own. As with `Float16`, the type exists
  only as the element of a tensor.
* The 8-bit float types and quantisation parameters, which are workstream B.

## Wire

`BFloat16 = 0x19`. A primitive TRU identifier, valid only as a tensor element type, like `Float16`
(`tensor-type.md`, "Type descriptor"). It is taken from the range `protocol-compatibility.md`
reserved for new numeric element types.

An element is 2 bytes: the upper 16 bits of the IEEE-754 binary32 bit pattern of the value,
little-endian. That is 1 sign bit, 8 exponent bits with bias 127, and 7 fraction bits. The same
rules hold for it as for every other element: row-major, no padding, never nullable.

`Tensor<BFloat16>[2, 3]` is `49 19 02 02 00 00 00 03 00 00 00`. The value 1.0 is `80 3F`.

A parser rejects `0x19` anywhere but as the element of a tensor: as a TRU value of its own, as the
element of a typed list or the value of a typed map, and inside a tuple. It is the same check as
for `Float16`, and all four libraries give the same message for both, naming the type:
`BFloat16 is valid only as the element type of a tensor.`

## Semantics

**Bit patterns travel unchanged.** A tensor of `BFloat16` is sent, stored, sliced by a region and
written back as its bytes. No library converts it to another element type, and a declaration of
`Tensor<BFloat16>` accepts no other element type (rule 1 of "Casting" in `tensor-type.md`). Every
NaN payload, both zeros and the subnormals survive the round trip.

**Narrowing**, from `Float32` or from a binary64 number, is a library function and never happens on
the wire. It rounds to nearest, ties to even, once:

* A value at or above `2^128 - 2^119` in magnitude (halfway between the largest finite bf16,
  `0x7F7F`, and `2^128`) becomes an infinity of its sign.
* Below `2^-126` the result is subnormal, in units of `2^-133`; half the smallest subnormal goes to
  a zero that keeps its sign.
* A binary64 number is rounded to bf16 directly, not through `Float32`, which would round twice.
  A number of another kind (a 64-bit integer, a `decimal`, a Python `int` or `Fraction`) is first
  converted to binary64, as a JSON number is; above `2^53` that is a rounding of its own.
* A NaN stays a NaN of its sign, and keeps the top 7 bits of its fraction, read from its bits (a
  binary64 NaN is not converted to `Float32` first, which would quiet a signalling NaN). If those
  bits are zero, the lowest fraction bit is set so that the result is not an infinity. A library
  that cannot see the payload of a NaN (JavaScript numbers, JSON) writes the quiet NaN `0x7FC0`.

**Widening** to `Float32` is exact: the bits shifted left by 16.

### JSON

`dtype` is `bfloat16`. The object form carries the bytes as for every element. In the nested-array
form a number is read as binary64 and narrowed to bf16 by the rules above. Python and Go have no
JSON form of a tensor yet; their narrowing from binary64 is checked against the `jsonNested`
vectors instead.

### Each library

| | .NET | TypeScript | Python | Go |
|---|---|---|---|---|
| Identifier | `TruIdentifier.BFloat16` | `TruIdentifier.BFloat16` | `TruIdentifier.BFLOAT16` | `TruBFloat16` |
| Descriptor | `Tru.FromType(typeof(Tensor<BFloat16>))` | `t.bf16` | `t.bf16` | `T.BF16` |
| Element | `BFloat16` struct, beside `Float16` | `Uint16Array` of bit patterns | an `ndarray` of `ml_dtypes.bfloat16` with NumPy and `ml_dtypes`, otherwise a `Tensor` of bit patterns | `BFloat16` (a `uint16`), beside `Float16` |
| Conversions | casts to and from `float` and `double` | `toBFloat16Bits`, `fromBFloat16Bits`, `bfloat16FromFloat32`, `bfloat16ToFloat32` | `bfloat16_bits`, `bfloat16_value`, `bfloat16_from_float32_bits` | `BFloat16From`, `BFloat16FromFloat64`, `.Float32()` |

In TypeScript a `UInt16` tensor and a `BFloat16` tensor both hold a `Uint16Array`; the tensor's
`element` says which, as it already does for `Bool` and `UInt8`.

In Python, NumPy has no bf16. A received tensor is handed to NumPy as `ml_dtypes.bfloat16` when
`ml_dtypes` can be imported (the optional extra `ml`), and otherwise stays a `Tensor`. It is never
handed over as `<u2`, which would read back as integers and be sent as `UInt16`.

## Compatibility

Baseline of protocol version 2, under rule 2 of `ml-roadmap.md`: nothing is negotiated, no feature
number is used, and every library reads and writes it. A peer from a preview of 4.0 made before
this change rejects a descriptor with `0x19` as an element outside the table, which is the accepted
cost of a preview. `protocol-compatibility.md` lists `0x19` as assigned and no longer reserved.

## Conformance

`tensor-v1.json`, from `tools/gen-tensor-fixture.mjs` in esiur-ts. `BFloat16` joins the element
list of the generator, so it has the entries every element has: descriptors, tensors at ranks 0, 1
and 3 and empty, the JSON form, nested arrays at ranks 0 to 3. In addition:

* `bfloat16-special-values`: a NaN with payload, both infinities, `-0.0` and the smallest
  subnormal, in the binary and the JSON sections;
* `bfloat16-ties-to-even`, `bfloat16-rounds-once`, `bfloat16-overflow-is-infinity`,
  `bfloat16-subnormals`, `bfloat16-negative-zero` in `jsonNested`;
* `bfloat16-descriptor-outside-tensor`, `bfloat16-list-descriptor`, `bfloat16-list-value` in
  `rejects`;
* `bfloat16-equal-shapes` among the lists of tensors, `bfloat16-one-past-the-edge` in
  `regionRejects`, a region copy and assignment in `regions`, and `region-bfloat16` in
  `notifications`.

The live exchange is a function that doubles a bf16 tensor, called across runtimes with 1, -2, a
NaN with payload, the smallest subnormal, -0 and the largest finite value, and a bf16 property
read by the other side:

* esiur-ts and .NET in both directions: a TypeScript client calls a .NET node
  (`interop/tensor.test.ts`), and a .NET client reads and calls a TypeScript node
  (`interop/server.test.ts`);
* esiur-ts and Python in both directions, through Python's interop tests;
* esiur-ts and Go in both directions, through Go's interop tests. There the function negates: it
  takes 1, a NaN with payload, +Infinity, -0 and the smallest subnormal, and gives them back with
  only the sign bit changed.

## Open questions

None that block. `System.Numerics.BFloat16` may appear in a future runtime; the library keeps its
own struct because `Libraries/Esiur` targets `netstandard2.0`, as it did for `Float16`.
