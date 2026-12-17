# Tensor values and region updates

Status: implemented, not released. Steps 1 to 6 of "Phasing" (the benchmark, the codec, the
tooling, region updates with their delivery, the journaling of regions, and the stores) are
implemented in .NET and TypeScript; step 7 covers Python and Go: the tensor, the region update,
protocol version 2 and the 16-bit member index; step 8, the release notes, is written; step 9 is
four further designs, in documents of their own, of which the three that change the wire are
implemented as part of protocol version 2 and the fourth is a proposal. A breaking protocol change
for the release after 3.2. Applies to the .NET and TypeScript implementations, which must stay wire compatible. The Dart
library is not part of this release (see "Phasing").

Names below are written in .NET style (`PascalCase`); the TypeScript library uses the same names in
`camelCase`.

## Why

Esiur has no value for a block of numbers. The closest thing is a typed list, and a typed list of
floats is encoded one element at a time:

* Only `Int16`/`Int32`/`Int64` lists and their unsigned forms have a packed form (the group-varint
  codecs in `Data/Gvwie`). Every other element type goes through the generic loop in
  `DataSerializer.TypedArrayComposer`, which composes each element as its own TDU.
* A `Float32` element therefore costs 5 bytes (identifier + 4), or 2 to 3 bytes when the value
  happens to be a whole number, because the scalar composer narrows it to `Int8` or `Int16`. The
  widths differ from element to element, so neither side can copy the data in one block. A
  768-dimension embedding measured with the 3.2 esiur-ts codec is 3,845 bytes against 3,072 bytes of
  raw data, and decoding it is 768 identifier dispatches and 768 boxed values.
* NaN, `+Infinity` and `-Infinity` all compose to the single `Infinity` TDU (`0x04`), so a list
  cannot carry them faithfully. Attention masks and loss values use all three.
* A list is one-dimensional. A matrix has to be flattened by convention, with its shape carried
  somewhere else.
* Elements count against `MaximumCollectionItems` (default 65,536). A default peer refuses a batch
  of 86 embeddings of 768 dimensions (66,048 elements), although it is only 258 KiB.
* A property change always sends the whole value. Changing one row of a matrix resends the matrix.

These are acceptable for the control data Esiur was built for and disqualifying for model weights,
embeddings, activations, images and sensor frames. This design adds one value type, the **tensor**,
and one notification, the **region update**, and packs the elements of float lists.

## Goals and non-goals

Goals:

* A tensor is one header and one contiguous block of little-endian elements. Composing and parsing
  are a bounds check and a block copy.
* The element type and the shape are part of the type descriptor, so a contract can state
  `Tensor<Float32>[*, 768]`, a peer can validate it, and the TypeDef signature changes when it
  changes.
* IEEE-754 bit patterns travel unchanged, including NaN payloads and signed infinities.
* A node can publish a change to part of a tensor property without resending the property.
* An existing `float[]` or `double[]` member gets the same packed elements without changing its
  type.

Non-goals:

* Compatibility with 3.2 peers. Both ends of a connection must run this release (see
  "Compatibility").

Non-goals that each need their own design:

* Tensors larger than one packet. The negotiated limits still apply (see "Limits").
* Compression, quantisation parameters, sparse tensors, strides or views, complex numbers,
  ragged shapes. (`bfloat16` was added later, in `tensor-bfloat16.md`, the FP8 elements and a
  record for quantisation parameters in `tensor-quantized.md`, and ragged shapes, a value of their
  own, `Ragged = 0x4A`, in `tensor-ragged.md`.)
* Region writes from a client (`SetProperty` stays whole-value). A function on the resource is the
  place where an owner validates and merges a partial update.
* Sending only the changed regions on reattach. Reattach sends the whole property. The region
  journal below holds what such a reply would need; the reply format is a separate change.

## Concepts

* **Tensor** - an element type, a shape, and the elements in row-major (C) order.
* **Element type** - one of the fixed-width primitives in the table below. Elements are never
  nullable.
* **Shape** - a list of 0 to 8 dimension sizes. Rank 0 is a single element. A size may be 0, which
  makes the tensor empty.
* **Declared shape** - the shape written in a contract. Each dimension is either a fixed size or
  free (`*`); the rank itself may be left free. A value's shape is always fully fixed.
* **Region** - a rectangular part of a tensor: an offset and a size per dimension.

| Element type | TRU id | Bytes | .NET | TypeScript | NumPy |
|--------------|--------|-------|------|------------|-------|
| `Bool`    | 0x02 | 1 | `bool`   | `Uint8Array`      | `bool`   |
| `UInt8`   | 0x03 | 1 | `byte`   | `Uint8Array`      | `uint8`  |
| `Int8`    | 0x04 | 1 | `sbyte`  | `Int8Array`       | `int8`   |
| `UInt16`  | 0x06 | 2 | `ushort` | `Uint16Array`     | `<u2`    |
| `Int16`   | 0x07 | 2 | `short`  | `Int16Array`      | `<i2`    |
| `UInt32`  | 0x08 | 4 | `uint`   | `Uint32Array`     | `<u4`    |
| `Int32`   | 0x09 | 4 | `int`    | `Int32Array`      | `<i4`    |
| `Float32` | 0x0A | 4 | `float`  | `Float32Array`    | `<f4`    |
| `UInt64`  | 0x0B | 8 | `ulong`  | `BigUint64Array`  | `<u8`    |
| `Int64`   | 0x0C | 8 | `long`   | `BigInt64Array`   | `<i8`    |
| `Float64` | 0x0D | 8 | `double` | `Float64Array`    | `<f8`    |
| `Float16` | 0x18 | 2 | `Float16` (new) | `Float16Array`, or `Uint16Array` of bit patterns | `<f2` |
| `BFloat16` | 0x19 | 2 | `BFloat16` | `Uint16Array` of bit patterns | `ml_dtypes.bfloat16` |
| `Float8E4M3` | 0x1A | 1 | `Float8E4M3` | `Uint8Array` of bit patterns | `ml_dtypes.float8_e4m3fn` |
| `Float8E5M2` | 0x1B | 1 | `Float8E5M2` | `Uint8Array` of bit patterns | `ml_dtypes.float8_e5m2` |

`BFloat16` is the upper half of a `Float32` bit pattern; it is specified in `tensor-bfloat16.md`.
`Float8E4M3` and `Float8E5M2` are the OCP 8-bit floats E4M3 (no infinities) and E5M2; they are
specified in `tensor-quantized.md`.
`Char`, `DateTime`, `Decimal`, the 128-bit integers and every reference type are not element types.

## Type descriptor

Two TRU identifiers are added here, a third, `BFloat16 = 0x19`, in `tensor-bfloat16.md`, and
`Float8E4M3 = 0x1A` and `Float8E5M2 = 0x1B` in `tensor-quantized.md`.

`Float16 = 0x18`. A primitive, valid only as a tensor element type in this version. A parser that
meets it anywhere else rejects the descriptor. `BFloat16`, `Float8E4M3` and `Float8E5M2` follow the
same rule, so four types are tensor-only. (The library targets `netstandard2.0`, which has no
`System.Half`, so .NET gets a small `Float16` struct with conversions.)

`Tensor = 0x49`. The identifier sits in the composite range with one sub-type (bit 6 set, bits 3-5
equal to 1), so the sub-type count that `(header >> 3) & 7` gives is still right. It is the only
composite with bytes after its sub-types, so a parser handles it before the general composite rule:
it reads the element byte itself, then the rank and the sizes. The element is one level of type
metadata below the tensor, as the element of a typed list is, so a tensor counts two levels against
`MaximumTypeMetadataDepth`. The shape follows the element type:

```
Tensor TRU = header | element TRU | rank | size[rank]

header   1 byte   0x49, or 0xC9 when the value may be null
element  1 byte   one of the element types above, never nullable
rank     UInt8    0 to 8, or 0xFF for "any rank" (no sizes follow)
size     UInt32   little-endian, one per dimension; 0xFFFFFFFF means free
```

`Tensor<Float32>[*, 768]` is `49 0A 02 FF FF FF FF 00 03 00 00`.

A free dimension and a free rank are valid only in a **declaration** (a member, argument or return
type inside a TypeDef). A parser rejects a rank above 8 other than 0xFF, an element type outside the
table, and a nullable element.

`Ragged = 0x4A`, a ragged tensor, has the layout of this descriptor with a ragged size marker
(`0xFFFFFFFE`, `~`) and a rank of 2 to 8; it is specified in `tensor-ragged.md`. A tensor
declaration accepts no ragged value and a ragged declaration no tensor, and a ragged descriptor is
not a tensor element type (``TRU 0x4a is not a tensor element type.``).

A declaration **accepts** a value when the element types are equal, the rank is equal or the
declared rank is free, and every declared size is equal to the value's or free. This is a separate
operation from `Tru.Match`, which stays an exact structural comparison because `Tru.Equals` is
defined by it and must remain symmetric.

## Value

A tensor value is the existing `Typed` TDU (`0x80`). Its metadata is the value's own tensor TRU,
with every size fixed, and its content is the elements and nothing else:

```
Typed TDU = identifier and length | Tensor TRU (all sizes fixed) | elements
```

* Content length must equal `product(sizes) * elementBytes` exactly. Anything else is a parse error.
  The product is computed with saturation, so a hostile shape cannot overflow it.
* Elements are little-endian, in row-major order, with no padding before or between them. A
  big-endian host swaps.
* `Bool` elements are one byte; zero is false and any other value is true.
* A null tensor is the `Null` TDU, as for every other value.

Carrying the shape in the metadata, instead of in a second header inside the content, keeps a value
self-describing in the same way as every other typed value: a tensor passed where the contract says
`Dynamic` needs nothing else to be decoded.

Example, `Tensor<Float32>[2, 3]` holding `0.5, 0.25, 1, 2, 3, 4`:

```
88 23                                  Typed, one length byte, 35 bytes follow
49 0A 02 02 00 00 00 03 00 00 00       Tensor<Float32>, rank 2, sizes 2 and 3
00 00 00 3F  00 00 80 3E  00 00 80 3F  0.5   0.25  1
00 00 00 40  00 00 40 40  00 00 80 40  2     3     4
```

The 768-dimension embedding from "Why" becomes 3 + 7 + 3,072 = 3,082 bytes, and 1,546 bytes as
`Float16`. The saving in bytes is modest; the point is that the receiver does one length check and
one copy.

No alignment padding is added. The data offset inside a receive buffer is not under the sender's
control, so padding could not guarantee alignment anyway. .NET and NumPy read unaligned blocks
directly; TypeScript copies the block into a fresh buffer, which is one `memcpy` and yields an
aligned typed array.

### Shape validation

A value that the declaration does not accept is rejected at the boundary:

* on send, before transmission, with an exception that names the member, the declared shape and the
  actual shape, in one form for all libraries:
  ``Argument `input` of `Scale` is declared Tensor<Float32>[*,4] and cannot hold Tensor<Float32>[2,3].``
  A property, an event and a return value start with ``Property `Embeddings` ``, ``Event `Sample` ``
  and ``Return value of `Vector` ``;
* on receive, as a failed argument or property value: the request is answered with an execution
  error naming the member, and a notification is dropped and the resource reattached (see "Region
  updates" for the same recovery). The copy keeps its last valid value until the answer arrives,
  and a value in that answer that breaks the declaration again is not applied either.

### Inside other values

A tensor is an ordinary typed value and can be a record field, a tuple element, a map value or a
list element. One rule is needed, because containers save space by leaving out an element's
descriptor: `TypeOfTarget` when the element has the type the container declares, and
`TypeContinuation` when it has the type of the previous element. For every other type the declared
descriptor is the whole type. For a tensor it is not: the shape lives in the value's descriptor.

* `TypeOfTarget` is used for a tensor only when the declared descriptor has every size fixed.
  Then the shape is known from the declaration and the content is the elements alone.
* `TypeContinuation` is used only when the value's descriptor equals the previous element's
  exactly, shape included.
* Otherwise the element is written as a complete typed value with its own descriptor.
* A tensor head (`tensor-large.md`) in the head positions 5-8 of `tensor-arguments.md` (an argument
  of a call, the value of a `Leased` reply, or a field or element of a record or tuple that is one)
  is always written as a complete typed value, never as `TypeOfTarget` or `TypeContinuation`, even
  where the declared descriptor has every size fixed or the previous element has the same shape. A
  reader recognizes a head only in the complete form.
* A ragged value (`tensor-ragged.md`, "Inside other values") is read the same way:
  `TypeOfTarget` only when the declared descriptor has a known rank, every size that is not ragged
  fixed, and matches the value's, since the offsets are in the content; `TypeContinuation` when the
  descriptors are equal, which two ragged values with different row lengths can be.

This applies in `TypedArrayComposer`, `TypedMapComposer`, `RecordComposer` and `TupleComposer`, the
four places that write `TypeOfTarget` today. Their current test compares the declared descriptor
with one derived from the value's CLR type and then strips the value's descriptor. For
`Tensor<float>` both sides are the same shapeless descriptor, so the shape would be lost.

## Limits

A tensor is bounded by the limits the peers already exchange in the session headers:

* its byte size by `MaximumAllocationSize` (default 4 MiB, about one million `Float32` elements),
  checked from the declared shape before anything is allocated;
* the packet that carries it by `MaximumPacketSize` (default 8 MiB).

It is **not** counted against `MaximumCollectionItems`. That limit bounds the number of objects a
peer can be made to allocate, and a tensor is one object whatever its element count.

The byte size is the product of the sizes and the element width, computed so that it cannot wrap: a
shape whose product passes 64 bits is refused, not reduced modulo 2^64 to something small. A size of
0 makes the tensor empty whatever the other sizes are. A size goes up to `0xFFFFFFFE` on the wire; a
library that indexes arrays with a signed 32-bit integer (.NET) refuses a value with a size above
2^31 - 1 as a parse error. With the default limits no such tensor fits a packet in any case.

The composer already knows the peer's limits and raises `RemoteParserLimitException` before sending
a value the peer would refuse; a tensor follows the same path. A deployment that moves larger blocks
raises the two limits on both sides. A tensor that does not fit the peer's limits as the state of
a property is sent without its elements and read in parts; that is `tensor-large.md`. As an
argument or a return value it is leased: it travels as a head and the receiver reads its elements
in chunks, under acceptance bounds of its own (`tensor-arguments.md`). As an event argument it is
still refused, on the sender: the connection whose peer would refuse it is skipped and the other
subscribers receive the event.

A ragged value (`tensor-ragged.md`, "Limits") is bounded the same way by its content length, its
offsets and its elements. Its head is not a few bytes: it carries the offsets, 4 bytes per row
and 4 more for one ragged dimension, and a head whose offsets do not fit the peer's limits is not sent.

## Several tensors in one call

A function often takes a set of tensors, as a model takes `input_ids`, `attention_mask` and
`pixel_values`. In order of preference:

**Separate arguments**, when the contract fixes the names. Each argument declares its own element
type and shape, and a call that breaks one is refused before the function runs.

```csharp
[Export]
[return: TensorShape(-1, 2)]
public Tensor<float> Infer(
    [TensorShape(-1, -1)] Tensor<long> inputIds,
    [TensorShape(-1, -1)] Tensor<long> attentionMask,
    [TensorShape(-1, 3, -1, -1)] Tensor<float> pixelValues) => ...;
```

**A record**, when the set travels together: several functions take it, or a function returns it.
Its fields declare their types in the same way. A Python or Go program has to register the record
before it can read one, since neither builds records from a peer's type definitions yet; .NET and
TypeScript do.

```csharp
[Export]
public class ModelInputs : IRecord
{
    [TensorShape(-1, -1)] public Tensor<long> InputIds { get; set; }
    [TensorShape(-1, -1)] public Tensor<long> AttentionMask { get; set; }
    [TensorShape(-1, 3, -1, -1)] public Tensor<float> PixelValues { get; set; }
}

[Export] public Tensor<float> Infer(ModelInputs inputs) => ...;
```

**A `Map<String, Tensor>`**, only when the names are not known until the call, such as the adapter
weights of a model the node did not choose. The declaration gives one tensor type for every value,
so it says nothing about a particular name.

```csharp
[Export] public void LoadAdapter(Map<string, Tensor<float>> weights) => ...;
```

The form also decides how much one call can carry (`tensor-arguments.md`, "Where a head is valid"
and "Sender: head or inline"):

* **Head positions.** A tensor that is an argument or the result, a field of a record that is one,
  or an element of a tuple that is one, can be leased: it travels as a head and the receiver reads
  its elements in chunks. Such tensors are not bounded together by `MaximumPacketSize`. The sender
  leases every tensor above the peer's `MaximumAllocationSize` (4 MiB by default), and then the
  largest of the rest until what stays inline is at most half of the peer's `MaximumPacketSize`
  (half of 8 MiB).
* **No option is needed**, in any of the four libraries: the sender leases and the receiver loads
  by itself, and the function and the caller see whole tensors. What bounds them is the receiver's
  `MaximumArgumentLoad` and `MaximumResultLoad` (256 MiB of leased tensors each). The handle,
  `TensorLease`, is for code that wants to read only a part.
* **Every other position.** A value of a map, an item of a list and anything deeper, such as a
  record inside a record, is not a head position. Those tensors are sent whole: each has to fit
  `MaximumAllocationSize` and all of them share one packet, and a call that does not fit fails
  with `ParserLimitExceeded`. A `QuantizedTensor` is a record, so its tensors are in head positions
  when it is itself an argument or the result, and not when it is a field of another record.
* **A tuple has to be a tuple.** An array in TypeScript, a list or plain tuple in Python and a
  slice in Go travel as a list. Use `typedTuple`, `TypedTuple` and `data.TypedTuple`; in .NET, a
  value tuple of 2 to 7 elements.

**A batch is one tensor, not a list of them.** Give it a leading free dimension, `[*, 768]` for
embeddings of 768. A list repeats a header for each item, cannot be leased and counts every item
against `MaximumCollectionItems`; "Benchmark" has the cost. A batch of rows of different length is
one ragged value (`tensor-ragged.md`).

Each library has the first form as a runnable example, a node and a client that work with those of
the other libraries: `Examples/Infer` in esiur-dotnet and `examples/infer` in the others.

## Mapping

| Library | Tensor | Notes |
|---------|--------|-------|
| .NET | `Esiur.Data.Tensor<T>` with `int[] Shape` and `Memory<T> Data` | Rectangular arrays (`T[,]`, `T[,,]`, up to rank 8) are declared and sent as tensors; see "Tooling". `float[]` stays a typed list. The name collides with `System.Numerics.Tensors.Tensor<T>`; conversions can be added for targets that have it. |
| TypeScript | `Tensor` with `shape: number[]` and `data` as the typed array from the table | 64-bit elements use the `BigInt` arrays. `Float16Array` where the runtime has it. |
| Python | `numpy.ndarray` when NumPy is installed (`esiur[numpy]`), otherwise `Tensor` over a `memoryview` | Parsing is `numpy.frombuffer(...).reshape(shape)`: a read-only view over the packet, no copy; `set_writable_tensors(True)` gives each received tensor its own writable buffer (one copy). `Tensor` also exports `__array__`, `__dlpack__` and, from Python 3.12, the buffer protocol; `esiur.data.torch_tensors` (`esiur[torch]`) converts to and from `torch.Tensor`. |
| Go | `Tensor[T]` with `Shape []int` and `Data []T` | |
| Dart | `Tensor` over the `dart:typed_data` lists | Planned; not implemented (see "Phasing"). |

A member is a tensor only when its contract says so. A list member stays a list, with the packed
elements described under "Typed lists of floats".

```csharp
[Resource]
public partial class Encoder
{
    // Shape is declared once, in the contract.
    [Export, TensorShape(-1, 768)] Tensor<float> embeddings;

    [Export] public Tensor<float> Embed(string text) => ...;
}
```

`TensorShape` takes `-1` for a free dimension. Without the attribute the declaration has a free
rank. `TensorShapeAttribute.Ragged` (`int.MinValue`) marks a ragged dimension of a
`RaggedTensor<T>` member (`tensor-ragged.md`); it is no longer a free size, as every negative size
was before, and on a `Tensor<T>` member it is an error when the type definition is built.

## Typed lists of floats

`TypedList<Float32>` and `TypedList<Float64>` change their content from one TDU per element to the
raw elements, little-endian, with nothing between them. The descriptor (`48 0A`, `48 0D`) and the
runtime types (`float[]`, `List<double>`, a `number[]` declared with `t.f32`) are unchanged.

* The element count is the content length divided by the element size. A length that is not a
  multiple of the element size is a parse error.
* NaN and both infinities now survive in a list, because elements are bit patterns and no longer
  pass through the scalar composer. The wire keeps the sign and payload of a NaN; whether a library
  does depends on its runtime type. .NET `float[]` and a TypeScript `Float32Array` keep them. A
  TypeScript `number[]` cannot, so esiur-ts writes every NaN that arrives as a number as the one
  quiet NaN (`7FC00000`, `7FF8000000000000`) and reads a list back as `number[]`. A value that needs
  its NaN payloads is a tensor.
* A list whose element type is nullable (`float?[]`) keeps the per-element encoding, since it has
  to be able to carry `Null`.
* Lists still count against `MaximumCollectionItems`. A block of numbers that outgrows that limit
  is a tensor.
* The key block and the value block of a `TypedMap` are composed as lists, so a map whose keys or
  values are `Float32` or `Float64` carries that block packed in the same way.

Other element types are not touched: the integer lists already have the group-varint form, and the
remaining ones (`Bool`, `Int8`, `Char`, `Decimal`, the 128-bit integers) are not what this design is
about.

## Region updates

A node that changes part of a tensor property can publish only that part.

### Notification: `PropertyRegionModified` (0x2)

Arguments, in order:

| # | field | type | meaning |
|---|-------|------|---------|
| 0 | `ResourceId` | UInt32 | as in `PropertyModified` |
| 1 | `Generation` | byte[] | as in `PropertyModified` |
| 2 | `Revision`   | UInt64 | as in `PropertyModified` |
| 3 | `RecordedAt` | DateTime | as in `PropertyModified` |
| 4 | `Index`      | UInt8 or UInt16 | property index, 0 to 65535, in the fewest bytes (see "Member indexes") |
| 5 | `Base`       | UInt64 | the property's age before this update: the revision the region builds on |
| 6 | `Offset`     | list of UInt32 | where the region starts, one entry per dimension |
| 7 | `Value`      | tensor | the new elements; its shape is the region's size |

The first five arguments are those of `PropertyModified`, so both notifications share their parsing
and their place in the connection's ordered queue. `Base` is written like `Revision`.

### Semantics

* The update assigns `Value` into the property's tensor at `Offset`. `Value` has the property's
  element type and rank, and `Offset + size` must lie inside the current shape in every dimension.
  A region update never changes the shape; a change of shape is an ordinary `PropertyModified`.
  A region with a size of 0 in some dimension is valid: it changes no element and takes a revision.
  That holds for a tensor property. On a ragged property (`tensor-ragged.md`) the region is one of
  its values tensor: `Value` has the element type and the rank of the values tensor, the region
  lies inside the values tensor, and the offsets change only by a whole value. A ragged `Value` is
  refused (`tensor-ragged.md`, "Heads").
* It takes a new revision exactly like a whole-value modification, and the property's age becomes
  that revision. Cursors, ordering and permission checks (`GetProperty` on the member, evaluated per
  notification) are unchanged.
* `Base` is the age the property had on the node just before the update, and 0 for a property that
  was never modified. A region is a change to that one revision of the tensor. A receiver applies it
  only to a copy it holds at exactly that age, in the generation of the notification, and the
  copy's age then becomes `Revision`. This is how a receiver finds out that it missed an update,
  whatever lost it. The revision cannot show it: it counts every modification and event of the
  resource, including members this peer may not read, so a gap in revisions is normal. The ages of
  one property form a chain with no gaps, each region naming the age before it, and every whole
  value the receiver gets (attach, reattach, `PropertyModified`) carries the age the next region
  builds on.
* The attach reply and the reattach reply always carry the whole property. A property whose age is
  after the reattach cursor is sent whole, whether it was changed by a whole-value modification or
  by region updates.
* A receiver that cannot apply an update (it holds the property at another age than `Base` or in
  another generation, it holds no value for the property, or the element type, rank or bounds do
  not fit) must not guess. It discards the update and reattaches the resource with
  a cursor no node generation matches, which the node answers with a full snapshot. This is the
  recovery the TypeDef rebinding in `typedef-sync.md` already uses. A library that does not
  implement reattach yet detaches and attaches again.
* The recovery, in full. The resource is attached while the proxy asks, so a node accepts a
  `ReattachResource` for a resource the connection already has attached and treats it as a
  replacement of that attachment: it is not a duplicate and does not count twice against the
  attachment limits. The proxy marks the property as unsynchronized and sends one request, however
  many updates fail while it is in flight. Until the property is whole again every region for it is
  discarded, and the newest discarded revision is remembered. From the snapshot the proxy takes
  every marked property, and of the others only those the node holds at a newer revision. If the
  snapshot's age of a marked property is older than a discarded revision, the snapshot was taken
  before that region and the proxy asks again. A whole-value `PropertyModified` clears the mark,
  since later regions build on it. The node dropped the event subscriptions with the old
  attachment, so the proxy subscribes again after the merge. A property whose value in the
  snapshot breaks its declaration keeps its last valid value and age, so each later region of it is
  discarded and asks again, until the node sends a whole value that is valid.
* The receiving proxy copies the region into the buffer it holds and replaces the tensor **object**
  with a new one over the same buffer. Code that compares references (a UI binding, a React hook)
  sees a change, and no element outside the region is copied. Code that needs the previous contents
  must copy them before the update arrives.

### Node side

```csharp
weights.Data.Span.Slice(row * cols, cols).Fill(0);          // change in place
Instance.ModifiedRegion(nameof(Weights), new[] { row, 0 }, new[] { 1, cols });
```

`ModifiedRegion` reads the property's current tensor, copies the region out, takes the next cursor
and raises the modification. It works on a `Tensor<T>`, on a rectangular array, and on a
`RaggedTensor<T>`, whose region is given in the coordinates of its values tensor and named by the
ragged messages of `tensor-ragged.md` ("Region requests and notifications"). A region that
is not one of the tensor is refused before anything is published, in one form for all libraries:
``Property `Weights` is Tensor<Float32>[2,3] and has no region of size [1,4] at offset [1,0].``
The same sentence covers an offset or size of the wrong rank. A property that holds no tensor
gives ``Property `Weights` holds no tensor to take a region of.`` `Tensor.CopyRegion` and
`Tensor.AssignRegion` are public and use the same text with the tensor as the subject
(`Tensor<Float32>[2,3] has no region of size [1,4] at offset [1,0].`).

What each consumer of a modification sees:

| Consumer | Receives |
|----------|----------|
| Every attached connection allowed to read the property | `PropertyRegionModified` |
| The store | the region when it implements `IRegionStore`, otherwise the whole tensor through `IStore.Modify` (see "Stores") |
| Journal, for a `[Historical]` property | a `PropertyRegionModified` entry with the region (next section) |

The region is copied out of the tensor once, inside `ModifiedRegion`, and that copy is shared by the
notifications and the journal entry. Nothing downstream keeps a reference into the live tensor.
The copy is made inside the journal lock, so two updates of the same elements reach a receiver in
the order their contents were read.

A modification carries both forms: `PropertyModificationInfo.Value` is the whole value, as for any
modification, and `PropertyModificationInfo.Region` is the `TensorRegion` (null for a whole-value
modification). A consumer that does not know regions stays correct, and a proxy that relays a
resource to further peers passes the region on. `PropertyModificationInfo.BaseAge` is the `Base`
of a region and 0 for a whole value; on a relaying proxy it is the age the proxy held when it
applied the region, which is the age the node named.

## Journaling region updates

A `[Historical]` tensor property journals a region update as a region, so a history of small
updates costs what the updates cost and not one whole tensor per revision.

### Entry

`ResourceJournalEntryKind` gains `PropertyRegionModified = 2`. The entry has the cursor, time and
member index of any property entry. Its value is a `TensorRegion`: an `Offset` and a `Value`, the
same two values as arguments 6 and 7 of the notification. In a `QueryResourceJournal` reply the
entry is the usual `[generation, revision, recordedAt, kind, memberIndex, value]` with `value` a
two-item list `[Offset, Value]`. An entry has no `Base`: a journal returns every retained entry of a
property in order, so between two entries a reader was given nothing is missing.

While a region entry is appended it also carries the live tensor (`ResourceJournalEntry.WholeValue`),
for the case below in which the store cannot keep the region. That reference is valid only during
the call and is never on an entry read from a journal.

A whole-value modification of the property stays a `PropertyModified` entry (kind 0). It is the
state that later region entries build on.

### Readable regions

A region says what changed, not what the tensor is. A journal that kept only regions would become
unreadable the moment retention discarded the whole value they apply to. The contract of
`IResourceJournalStore` therefore gains one rule:

> For every historical property, the store can produce the whole value as of any revision a reader
> can still reach: from the state just before the oldest retained entry up to the high watermark.

The value is one the journal was given. For a revision before the first change it recorded of a
property it has none, and says so (see "Reading").

`ResourceJournalBuffer`, which `MemoryStore`, `TemporaryStore` and `EntityStore` all delegate to,
meets the rule with a **base** per historical property: the whole value as of the last discarded
entry.

* **Append, whole value.** Retained as today. A tensor is copied (see "Copies").
* **Append, region.** Retained as a region when the buffer already holds a whole value for that
  property, either a retained entry or the base, and the region is part of it: that value is a
  tensor of the region's element type and the region lies inside its shape, or a ragged value
  whose values tensor is and does. Otherwise the property
  was loaded from the store and never journaled whole, or it was replaced without a modification
  by a tensor of another shape or element type, and the tensor before the update no longer exists,
  because `ModifiedRegion` is called after the change. The buffer then records a whole-value entry in place of the region, copied from the live
  tensor that came with the entry. A region entry that comes without it in that case is refused,
  and the journal is left as it was.
* **Discard, whole value.** It becomes the property's base.
* **Discard, region.** It is written into the base, into its values tensor when the base is a
  ragged value. A base always exists at this point, by the append rule.

A node that replaces a tensor with one of the same shape and element type and does not publish it
is not noticed: the journal goes on applying regions to the value it was last given whole, exactly
as an attached peer does.

The base is the buffer's private copy, made when the first region is folded into it. Values that
were handed to a reader are never modified: not an entry that later became the base, and not a
state, which is copied when it would otherwise be the base itself.

The cost is one whole copy per region-journaled property, however long the history. A store with an
append-only backend can meet the rule differently, by recording a whole value every N regions and
discarding only up to a whole value. Any store may record a whole value in place of a region at any
time, so a reader must handle both kinds for the same property.

### Copies

The in-memory journal keeps the reference `EmitModification` passes to it. That is harmless for an
immutable value and wrong for a buffer that is changed in place afterwards. A journal store copies
every tensor it retains and never holds a reference to a live one. A persistent store serializes the
value during the call, which is the same guarantee.

`ResourceJournalBuffer` copies a value that is a tensor, and keeps a rectangular array as a tensor,
which is what every reader over a connection sees anyway. A ragged value is copied whole, its
offsets and its elements, as a tensor is. The elements of a region are already a
copy, made by `ModifiedRegion`. A tensor inside another value (a list or a record) is kept by
reference, as every other value is.

### Retention

`ResourceJournalBuffer` bounds a journal by entry count (`maximumEntriesPerResource`, 10,000). With
tensors an entry can be megabytes, so the buffer gains `maximumBytesPerResource` (64 MiB by
default), counting the tensor bytes of retained entries, whole values and regions, and not the
bases. A ragged value counts its content bytes, offsets and elements; a region of one counts its
element bytes. The oldest entries are discarded when either bound is exceeded. An entry that is larger than
the byte bound on its own is discarded as it is appended: nothing is retained, a reader that follows
gets `CursorExpired`, and the value is the base, so its state is still there.

### Reading

**Following changes.** A reader that holds the state at cursor `c` queries with `After = c` and
receives the entries as recorded: a whole value replaces its copy, a region is written into it,
into its values tensor when the copy is a ragged value.
`CursorExpired` means what it means today: the reader's state is older than the journal can
continue from, and it takes a state first.

The `Kind` filter `PropertyModified` selects both property kinds. A reader has to filter by kind to
follow one property, because properties and events are numbered separately and a member index alone
is ambiguous, and it must not miss the regions. `PropertyRegionModified` is not accepted as a
filter; the query fails with:

    `PropertyRegionModified` is not a journal filter; `PropertyModified` selects whole values and regions.

**State at a revision.** `QueryResourceJournal` gains a tenth argument, `State` (Bool, absent means
false; `ResourceJournalQuery.State`). A state query names one property with `MemberIndex` and asks
for its whole value as of `ThroughRevision`, or as of the high watermark when that is absent or
later. `After`, the time bounds, `Kind` and `Limit` are ignored. A state query without `MemberIndex`
fails with ``A state query names one property with `MemberIndex`.``

The reply is the usual page. `Entries` holds at most one entry, of kind `PropertyModified`: the
whole value, with the cursor and time of the change that produced it. `Next` is the revision the
state is of, in the journal's generation: the cursor to follow the changes from. `HasMore` is
false.

* A property that is not `[Historical]` has no retained history, so a state query for it is an
  error and not an empty page: ``Property `Plain` is not historical, so the journal holds no
  state of it.`` An index that is no property of the resource is an error too.
* `ThroughRevision` before the reachable range, which is before the revision of the last discarded
  entry: `CursorExpired` is set and there is no entry.
* No entry and no `CursorExpired`: the journal holds no change of the property up to that
  revision. The property then had the value it had when the journal generation began, which the
  journal was never given. If the journal holds no later change of it either, that is its current
  value.
* The store builds the value from the base and the retained entries of the property up to the
  revision, so the work is bounded by what the journal retains. The value is the reader's: nothing
  writes into it afterwards.
* The permission check is the one for entries: `GetProperty` on the member.

These errors, and the filter error above, reach a peer as an error reply with the message.

This is what makes a region journal useful as a lineage. "The weights as of revision 1,000" is one
request, and a reader with no state starts by asking for the state at `OldestAvailable` and follows
the changes from there. It works the same for a historical property of any type; for a value that is
not a tensor the base is a reference and costs nothing.

## Delivery

Two properties of the current send path are harmless for small values and wrong for tensors.

### Composing once

`SendNotification` composes its arguments for each connection, copies the result into a
`BinaryList` and then into the packet array; the socket copies the packet again when it queues it
(`TcpSocket.Send`), and an encrypted connection builds a record from it. A 1 MiB region published to
100 subscribers is composed 100 times and copied several hundred.

A property notification whose value is a tensor or a region has the same bytes on every connection:
the resource id is the node's instance id, the cursor, time and index are shared, and a tensor
contains nothing that is relative to a connection (no resource reference, no TypeDef id). The
same holds for a ragged value and a ragged head (`tensor-ragged.md`), so a `PropertyModified`
whose value is one uses the shared packet too.

* The modification carries one **shared packet**, composed on first use and reused by every
  connection. It is written straight into a buffer of its final size, which is known from the shape.
* A connection does only what is its own: the permission check, a comparison of the packet size
  with the peer's limits, the encrypted record when the connection is encrypted, and the queueing.
* The shared packet is immutable, so the sockets get an internal send that queues it without the
  defensive copy. In .NET this is `IOwnedSendSocket`, implemented by `TcpSocket`; the other sockets
  still copy when they queue. Every property notification is queued this way, since a packet
  composed for one connection is not changed after it is queued either.
* Every other value keeps per-connection composition, because it may contain a resource reference,
  which is encoded relative to the connection.

### Slow subscribers

`TcpSocket` and `FrameworkWebSocket` bound their unsent data (`MaximumPendingSendBytes`, 16 MiB) and
throw when a send would exceed it. `NetworkConnection.Send` catches every exception and logs it at
debug level. So today a notification that does not fit is **dropped silently**: the connection stays
open and the subscriber is not told.

For a whole value that heals at the next modification. For a region it would never heal: every
later region would apply cleanly to a tensor that is missing one, and the subscriber's copy would be
wrong from then on. `Base` turns that into a detected loss, repaired by a reattach, which is the
right last resort and a poor routine: a reattach returns every property of the resource.

So on a connection the design makes a dropped state notification impossible, and leaves the
detection for what happens between connections:

1. A connection counts its **outstanding state bytes**: property notifications queued and not yet
   written, added on queueing and subtracted when `SendAsync` completes. No change to `ISocket`.
2. Each attached property is `Live` or `Stale` on a connection.
3. When queueing a property notification, whole or region, would take the count above the **high
   mark** (proposed: half the socket bound), it is not queued and the property becomes `Stale` on
   that connection. A refusal by the socket has the same effect.
4. While a property is `Stale`, its notifications are skipped on that connection.
5. When the count falls below the **low mark** (proposed: a quarter of the socket bound), each
   stale property is sent once as a `PropertyModified` with its whole current value and current
   cursor, inside `SynchronizeJournal`, and becomes `Live`. The journal lock places every later
   modification after it.

Details the rule leaves open, as implemented:

* The marks are fractions of the socket's own bound when the socket has one, and of 16 MiB
  otherwise.
* A flush pass stops when a whole value has taken the count to the low mark again, and the
  remaining stale properties wait for the next fall. One whole value can exceed the high mark; it
  is still sent, because skipping it would leave the property stale for good.
* The flush runs on a pool thread and takes the journal lock of each resource it recovers; it is
  never run by the thread that raised a modification, which holds the lock of another resource.
* A property that becomes stale while the count is already below the low mark (the socket was full
  of replies, or the notification alone is above the high mark) is flushed at once. If the socket
  refuses the whole value too, the connection tries again every 100 ms while it is open.
* A whole value that the peer's advertised limits refuse makes the property **unfit**: it stays
  stale, so no region reaches a copy that is behind, and it is tried again only when the property
  is next modified.
* The revision of the recovering `PropertyModified` is the property's own age, and its time the
  property's modification time, so the proxy records what the node holds.
* A reattach that returns a delta includes the properties that are stale on that connection,
  whatever their age, and makes them live.

esiur-ts follows the same rule with three differences that come from its transport. The count is
the socket's `bufferedAmount`, which includes requests and replies; they are never held back, but
they do move the count toward the marks. A WebSocket reports no drain, so a connection that has
stale properties looks at the count every 50 ms, and has no timer otherwise. And a notification
that is larger than the high mark on its own always goes stale first and arrives through the
flush, as a whole value.

The rule is kept per connection and ends with it. If a connection is lost while a property is
stale, the proxy may already have seen a later revision of another member, so the reattach delta,
the properties modified after its cursor, does not contain the stale one. For a tensor the
reattach closes this: the proxy names the age of each tensor it holds and the node answers by
that age and not by the cursor (`tensor-reattach.md`). For a value of another type the copy stays
behind until the property is next modified, unless the proxy names every age (open question 2).

A slow subscriber therefore receives fewer and larger updates and never a wrong tensor. Requests and
replies are not subject to the marks, so half of the socket bound stays available to them and a
burst of tensors cannot crowd out a reply. The rule covers every property type, which also fixes
the existing case of a dropped last modification that leaves a subscriber stale until the next
change. Nothing is added to the wire. `EpConnectionMetrics` gains `ConflatedNotifications`,
`OutstandingStateBytes` and `StaleProperties`.

Events are outside this rule: a dropped event stays dropped, as today, and a `[Historical]` event
can be recovered from the journal by cursor.

Lease read replies (`GetLeaseRegion`, `tensor-arguments.md`) are replies and are not counted by the
marks either. They are paced by the owner's sender guard instead: a lease read reply is queued only
while the socket's unsent bytes and the reply stay within half of the socket bound (or the socket
is empty), and otherwise waits in the owner's queue until the socket drains, so it is never dropped.

esiur-ts hands packets to `WebSocket.send`, which buffers without a bound that Esiur controls, so
its failure today is memory growth and not loss. It applies the same rule with the socket's
`bufferedAmount` as the count.

## Stores

`IStore.Modify` is called for every modification, inside the instance's journal lock, with the
whole value. What each store does with a tensor:

| Store | A whole value | A region |
|-------|---------------|----------|
| `MemoryStore`, `TemporaryStore` | nothing | nothing |
| `EntityStore` | nothing; the entity is persisted through the `DbContext`, in a binary column | the same: the context finds the change when it saves |
| `MongoDBStore` | a synchronous `UpdateOne` of `values.<name>`, the tensor as one binary value | marks the property; the whole tensor is written later, at most once per interval |

### Stored form

A stored tensor is its composed TDU: descriptor and elements in one binary value, the bytes a
connection sends for it.

| | .NET | TypeScript |
|-|------|------------|
| To bytes | `tensor.Compose()` gives `byte[]` | `tensor.compose()` gives `Uint8Array` |
| From bytes | `Tensor.Parse(byte[])` | `Tensor.parse(bytes)` |

Reading accepts exactly one tensor with a fixed shape that fills the whole array, and gives a tensor
that owns its elements. The bytes are the node's own, so no peer limit applies. Everything else (an
empty array, a float list, a list of tensors, one byte more or less) is refused with a
`FormatException` (.NET) or an `Error` (TypeScript) whose message is

    The bytes are not a stored tensor.

A ragged value (`tensor-ragged.md`, "Stored form") is stored the same way, as its composed TDU:
`RaggedTensor.Compose()` and `RaggedTensor.Parse(bytes)` (`compose()` and `RaggedTensor.parse`
in TypeScript), which refuses anything but one ragged value with a fixed descriptor that fills the
array with ``The bytes are not a stored ragged tensor.`` `Tensor.Parse` keeps refusing a ragged
value.

### Regions

A store may implement the optional `IRegionStore` (`IRegionStore` with `isRegionStore` in
TypeScript):

```csharp
public interface IRegionStore
{
    bool ModifyRegion(IResource resource, PropertyDef propertyDef,
                      TensorRegion region, object whole, ulong? age, DateTime? dateTime);
}
```

`Instance.ModifiedRegion` calls it when the store has it and `IStore.Modify` with the whole value
otherwise; exactly one of the two is called for a region update, and a refused region reaches
neither. `region` is the copy the notification and the journal share. `whole` is the live value,
a tensor, a rectangular array or a ragged value (whose values tensor `region` addresses), with the
change in it, valid during the call. The result is
ignored, as the result of `Modify` is.

A store that writes later must not keep `whole`. In .NET it reads the property when it writes, with
`Instance.ReadProperty(propertyDef, (value, age, date) => ...)`, which runs the reader inside the
journal lock, so the content and the age it is given belong together. The reader copies and does
nothing else. A TypeScript store reads the property and `getAge` in one turn, which is the same
guarantee.

On a relaying proxy the libraries differ, as they did before this step: esiur-ts gives a relayed
modification to the store of the proxy (`modifyRegion` for a region, `modify` otherwise);
esiur-dotnet gives a relayed modification to no store.

### EntityStore

A `Tensor<T>` property is kept in a binary column by `TensorConverter<T>`, with `TensorComparer<T>`
as its value comparer. A model is told so in one of two ways:

```csharp
protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    => configurationBuilder.UseEsiurTensors();            // every Tensor<T> property

modelBuilder.Entity<Layer>().Property(x => x.Weights).HasTensorConversion();   // one property
```

A model that is told neither has no mapping for a `Tensor<T>` property.

* A tensor is changed in place, so the comparer compares shape and bytes and snapshots by copy.
  That is how `SaveChanges` finds an element that changed, and it is the cost: a tracked tensor is
  held twice and compared whole each time the context detects changes. A model that cannot afford
  that keeps the tensor on a resource in another store.
* The comparison is by bytes: a NaN equals itself, and `-0.0` is not `0.0`.
* The element type is never converted. A column that holds another element type is refused when
  the row is read (`The column holds Tensor<Float64>[2] and the property is Tensor<Float32>; the
  element type of a tensor is never converted.`).
* A rectangular array property (`float[,]`) is not mapped; declare `Tensor<T>`.
* `EntityStore` is not a region store. It writes nothing on a modification, whole or region; the
  application's `SaveChanges` does.
* A `RaggedTensor<T>` property is kept the same way, in its stored form, by
  `RaggedTensorConverter<T>` with `RaggedTensorComparer<T>`; `UseEsiurTensors()` covers
  `RaggedTensor<T>` properties too.

The mapping is tested on SQLite (`Tests/Stores/EntityCore`). It uses nothing of a provider beyond
its `byte[]` column, and it has not been run against PostgreSQL or MySQL.

### MongoDBStore

A tensor, and a rectangular array, which is a tensor to every reader, is one `BsonBinaryData` with
the stored form as its bytes and the user-defined subtype `0x80` (`TensorBson`). The subtype is what
tells it from a `byte[]` property, which the driver writes with subtype 0. A value with that subtype
that is not a stored tensor is refused when the resource is loaded. A ragged value
(`tensor-ragged.md`) shares the subtype `0x80`; the descriptor byte after the TDU header tells it
from a tensor. A document is limited to
16 MiB, so a resource with several large tensors has to keep their total under that or put them on
child resources.

A binary value cannot be updated in part, so `ModifyRegion` does not write:

* It marks the property. Every marked property is written whole when `TensorFlushInterval`
  (1 s unless set) has passed since the first mark, so a property is written at most once per
  interval whatever the number of regions.
* The write reads the tensor and its age together with `Instance.ReadProperty`, copies it there, and
  sends it outside the lock. The stored value and the stored age always agree, and the age is never
  ahead of the content.
* A whole value is written at once, as before, and goes through the same queue: it replaces a
  pending write of its property, and content of an older revision that is already on its way is not
  written on top of it.
* What is marked is also written when the resource is destroyed, when the store is terminated or
  destroyed, and by `FlushTensors()`.
* A write that fails is logged and tried again after the next interval.

After a process that stops without a clean shutdown the stored tensor can be one interval old.
Storing a tensor in chunks, so that a region rewrites only the chunks it touches, is a later design
(`tensor-chunked-storage.md`).

The tests (`Tests/Stores/MongoDB`) replace the one method that writes to the collection
(`MongoDBStore.WriteValue`) and need no server. The `UpdateOne` itself and the loading of a stored
tensor by `Fetch` have not been run against a MongoDB server.

## Tooling

A new type has to exist everywhere a type is named, converted or printed.

### Generated code

* **.NET proxy generator.** `TypeDefGenerator.GetTypeName` maps a descriptor to a C# type name and
  had no case for an unknown composite. It names a tensor `Tensor<element>`, maps `Float16`, and
  restates the declared shape as `[TensorShape(...)]` on the generated property, parameter, return
  value (`[return: TensorShape(...)]`), event and record property. A declaration with a free rank
  gets no attribute. Only a member's own type can carry the attribute: the shape declared for the
  tensors inside a list, map or tuple has no place in C# and stays in the type definition, where
  the checks read it from.
* **.NET source generator.** A field exported from a `[Resource]` class gets a generated property
  of the same type. The generator wrote a rectangular array type the way compiler messages show it
  (`float[*,*]`), which is not C#; it writes `float[,]`.
* **TypeScript.** The descriptor helpers gain `t.f16` and `t.tensor(t.f32, [null, 768])`, with
  `null` for a free size. `esiur generate typescript` emits interfaces only, with no descriptors,
  and the `Tensor` class of esiur-ts carries its element type and shape as values and not as type
  parameters. So a tensor member is typed `Tensor` (imported from `"esiur"`), and the declared
  element type and shape go into the documentation comment of the member, where an editor shows
  them:

  ```ts
  /** Tensor<Float32>[*,768] */
  Embeddings: Tensor;
  /**
   * @param input Tensor<Float16>[*,4]
   * @returns Tensor<Float16>[]
   */
  Split(input: Tensor, parts: number): PromiseLike<Tensor[]>;
  ```

  Python gets the same helper, `t.tensor(t.f32, (None, 768))`.

### Rectangular arrays in .NET

`T[,]`, `T[,,]` and so on up to rank 8, with `T` an element type, are tensors in CLR clothing:

* `Tru.FromType` declares one as a tensor of its rank with every size free (`float[,]` is
  `Tensor<Float32>[*,*]`). `TensorShape` narrows the sizes and has to name the same number of
  dimensions; a different number is an error when the type definition is built.
* A value is sent as the tensor of its shape, and a received tensor is converted to the array type
  of the member. Each direction copies the elements once more than `Tensor<T>` does, so a member
  that is sent often is better declared as `Tensor<T>`.
* The conversion back to the array type happens wherever a received value is converted to the
  type of a member: an argument, a property, a record field, the items of a list. The items of a
  tuple are not converted at all, tensors or otherwise, so a tuple that holds a matrix declares it
  as `Tensor<T>`.
* A one-dimensional array stays a typed list.

### Casting

A value meets a declared type in two places: where the library converts a received value to the
type of a member (`RuntimeCaster` in .NET), and in the shape check at each boundary. For tensors:

1. The element type is never converted. A `Tensor<Float32>` where `Tensor<Float64>` is declared is
   an error. Converting megabytes silently would hide a contract mistake and its cost.
2. A list of numbers is accepted where a tensor is declared, as the rank-1 tensor of the declared
   element type, with the scalar conversion rules per item, so a dynamic client can pass a plain
   array. An item that is null or does not convert is an error that names its position. Raw data
   (`byte[]`) is not a list of numbers: it is accepted only as the `UInt8` tensor it already is.
   For a declared `Float8E4M3` or `Float8E5M2` tensor each number is narrowed by the default
   (non-saturating) rule of "Narrowing" in `tensor-quantized.md`, on the sender and on the
   receiver: `[1, 465]` becomes `38 7F`, 465 being NaN in E4M3.
3. A rank-1 tensor is accepted where a list of the same element type is declared. A list of
   another element type, a nullable one included, falls under rule 1.
4. Nothing else converts: no change of rank, no flattening.

Where a ragged tensor is declared (`tensor-ragged.md`, "Casting"), rule 2r applies where rule 2
does: a list of lists of numbers, or a list of tensors, becomes the ragged value of the declared
element type. A dense tensor given for a ragged declaration, and a ragged value given for a tensor
declaration, are refused by rule 4 with the message of the shape check; a ragged value given where
a list is declared is refused where rule 3 refuses a tensor, with the reason
``a ragged value converts to no list``.

The shape check treats a list given for a tensor as the tensor it becomes, so a list of three
numbers for a member declared `Tensor<Float32>[*,4]` is refused with the same message as a tensor
of shape `[3]`, on the sending side as well as the receiving one.

Rules 2 and 3 are applied by the sender, which knows the declaration from the type definition: a
client that calls a function or sets a property sends the tensor for the list, and the list for the
rank-1 tensor. The receiver applies them as well when it converts to the type of its member, so a
value from a library that sends what it was given is still accepted. In .NET a node's own values
need no conversion, since their CLR types are the declaration; in TypeScript, where a member can
hold anything, the node converts what it emits and returns in the same way.

Some consequences, the same in both libraries:

* A list given where the declared rank is neither free nor 1 is refused, as the rank-1 tensor it
  would be.
* A tensor given where a list is declared, and that rule 3 does not cover, is refused: another
  rank (`only a tensor of rank 1 converts to a list`) or another element type. A .NET client
  leaves that to the node; a TypeScript client refuses before sending.
* There is no list of `Float16`, `BFloat16`, `Float8E4M3` or `Float8E5M2`, so rule 3 never applies
  to them.
* Inside a list, map, tuple or record, rules 1 to 3 apply to each item in TypeScript. In .NET they
  apply on receive to the items of a list and the fields of a record, which is where it converts
  at all. The declared shape of a nested tensor is not validated: a tensor of another shape
  travels complete, as "Inside other values" describes.
* The messages name the member as the node's type definition does, since that is the definition a
  client checks against.

A node answers a value it cannot convert with an execution error, for an argument (`Cannot bind
the arguments of ...`) and for a property set alike. Before this change the conversion ran outside
the handler that reports failures, and the caller waited for its timeout.

### JSON

`ResourceJsonConverter` skipped every property whose value has a generic type, so a `Tensor<T>`
property would have been left out of the output without notice. A tensor is written as

```json
{ "dtype": "float32", "shape": [2, 3], "data": "AAAAPwAAgD4AAIA/AAAAQAAAQEAAAIBA" }
```

* `dtype` is one of `bool`, `uint8`, `int8`, `uint16`, `int16`, `uint32`, `int32`, `uint64`,
  `int64`, `float16`, `bfloat16`, `float32`, `float64`, `float8_e4m3fn`, `float8_e5m2`. The FP8
  names are those of PyTorch and ml_dtypes; `float8_e4m3` (ml_dtypes' IEEE-like E4M3) and the FNUZ
  names are not element types and are refused.
* `shape` is the list of sizes, empty for rank 0.
* `data` is the base64 (RFC 4648 section 4, padded) of the elements exactly as they travel:
  little-endian, row-major, a `Bool` as 0 or 1. Base64 is exact, where JSON numbers cannot express
  NaN or the infinities, and it is a third larger than the binary, where decimal text is several
  times larger.
* A writer emits the three members in that order, nothing else and no whitespace, so two libraries
  produce the same text for the same tensor. The example above is spaced for reading; what is
  written is `{"dtype":"float32","shape":[2,3],"data":"AAAAPwAAgD4AAIA/AAAAQAAAQEAAAIBA"}`.

A reader takes the members in any order and ignores others. It refuses:

* a missing member, also when the target declares the element type and only `dtype` is missing;
* a `dtype` that is not one of the fifteen names as spelled above, or that differs from the declared
  element type (rule 1 of casting);
* more than 8 sizes, a size that is not an integer from 0 to 4294967294, and a shape whose element
  count does not fit (.NET stops at 2^31 - 1 elements per dimension, as for the binary form);
* base64 that is not exactly the padded standard alphabet: whitespace, missing or stray padding and
  the URL alphabet are errors. The decoders that come with the runtimes skip whitespace, so both
  libraries bring their own check;
* data whose length is not the product of the shape times the element size.

Any nonzero `Bool` byte reads as true.

The reader also accepts nested arrays of numbers in place of the object, where the target declares
the element type; without one they are refused, since the numbers alone do not say what they are.

* The rank is the nesting depth along the first items: a bare number is rank 0, `[]` has shape
  `[0]` and `[[],[]]` has shape `[2,0]`.
* The arrays have to be rectangular, and at most 8 deep; a ninth level is refused even when it is
  empty. The object form is not accepted inside them.
* An integer element is a number with no fraction inside the range of its type. For the 64-bit
  types the range is the integers a JSON number carries exactly, up to 2^53 - 1 in magnitude;
  anything beyond needs the object form.
* A float element is any finite number. It is read as a double and then rounded to the element
  type once, to nearest even, so `Float16`, `BFloat16` and the FP8 types do not pass through `Float32` on the way. It becomes
  an infinity when it is out of range, or NaN for `Float8E4M3`, which has no infinity (the default
  rule of `tensor-quantized.md`), and `-0` is negative zero.
* A `Bool` element is `true`, `false` or a number, where zero is false.

In .NET the form belongs to the type: `Tensor` and `Tensor<T>` carry `TensorJsonConverter`, so
`System.Text.Json` reads and writes it with any options, and `ResourceJsonConverter` writes tensor
properties, and rectangular arrays as the tensors they are, where it left them out. In TypeScript it
is `tensor.toJSON()`, which `JSON.stringify` calls, and `Tensor.fromJSON(value, element)`.

A ragged value has a JSON form of its own, the object above with `null` for a ragged dimension in
`shape` and a member `offsets`, and nested arrays read against a ragged declaration; it is
specified in `tensor-ragged.md` ("JSON").

### Schema and command line

* **LLM schema.** `Schema/Llm` takes type names from `Tru.ToString()`, so `TruTensor.ToString()`
  returns the readable form, `Tensor<Float32>[*,768]`. `LlmTypeModel.ToJson(resource)` copies
  property values into the model; for a tensor it writes `{ "dtype": "float32", "shape": [2, 768] }`
  and not the elements, since a megabyte of base64 in a prompt helps nobody. A ragged value is
  written the same way with `null` for a ragged dimension, `{ "dtype": "int32", "shape": [2, null] }`,
  without its offsets.
* **`esiur` command line.** `describe` shows the readable form of the declared type,
  `Ragged<Int32>[*,~,768]` for a ragged one. A tensor value prints in the JSON form, in the `json`,
  `jsonl` and `raw` outputs.

## Network cache

The cache interceptor (`network-cache-interceptor.md`, a design that is not implemented) keeps the
last known value of each property of an attached resource. Three rules connect it to this design;
that document states them in full under "Tensor properties":

* A region update is applied to the cached value in the same way the proxy applies it, and the
  entry keeps the cursor of the last update applied.
* A cache store does not rewrite a tensor entry for every region. Writes of tensor entries are
  coalesced, and an entry on disk is always a whole tensor with the cursor it corresponds to.
* Tensor bytes count against the store's size budget, and a policy can exclude tensor properties
  from the cache. An excluded property is simply delivered by the attach.

## Member indexes

A property, a function and an event are named by an index that is numbered within its kind. The
index is 16 bits wide, 0 to 65535, in both libraries; before this release it was a byte in .NET,
where the 257th property of a type silently took the index of the first and a type with more than
256 properties never finished loading.

* **On the wire** an index is an unsigned integer in the fewest bytes: `UInt8` for 0 to 255, the
  bytes it always had, and `UInt16` above. That holds wherever one is sent: the requests that
  name a member (invoke, static call, set property, subscribe, unsubscribe), `PropertyModified`,
  `PropertyRegionModified`, `EventOccurred`, the member of a journal query and of its entries,
  the list of properties a reattach returns, and the `Index` of a member in a type definition.
* **A reader** accepts any integer from 0 to 65535 and treats every other value as it treats an
  index the type does not have.
* **The properties of a create request** are a typed map whose key type is `UInt16` (it was
  `UInt8` in .NET and an untyped map in esiur-ts).
* **A type** with more than 65536 members of one kind is refused when its definition is built
  (`Name has more than 65536 properties.`). A .NET type cannot declare that many, so there
  the limit applies to a definition a peer sends.
* **Constants keep one byte.** An enum value is sent as the index of its constant in a single
  byte, so a type has at most 256 constants, and one with more is refused when its definition is
  built. The indexes of the arguments of a function and of the fields of an indexed structure are
  bytes as well, and unchanged.

## Compatibility

This is a breaking protocol change, like the TypeDef synchronization in 3.2. Both ends of a
connection must run a library that implements it. Nothing is negotiated and no fallback encoding
exists, which keeps one encoding per value and one code path per notification.

**Version check.** `SessionHeaders.Version` (index 0) exists and neither library sets it. This
release sets it to the protocol version, the integer `2`, and treats its absence as `1`. A peer
rejects a handshake whose version differs from its own, with an error message that names both
(`Protocol version mismatch: this peer speaks version 2 and the remote peer speaks version 1.`). A
mixed deployment then fails at connection time with a clear reason, instead of at the first tensor
with a parse error. A 3.2 peer ignores the header, so the refusal comes from the upgraded side: it
fails its own connection attempt with that message, or answers the other side's with
`ErrorTerminate` carrying it.

What a 3.2 peer does with the new bytes, for the record:

* it reads `0x49` as a composite with one sub-type and then misreads the rank and sizes as the next
  field, so a TypeDef or value that contains a tensor fails to parse or parses wrongly;
* it parses the content of a float list as a sequence of TDUs and fails or produces wrong values;
* it does not know notification `0x2`, journal entry kind 2 or the `State` argument.

The version check keeps a connection from getting that far. A deployment upgrades the node and its
clients together.

The TypeDef signature is computed from the wire encoding of the definition, so it covers the tensor
descriptor with no further work: changing a declared shape or element type changes the signature,
and `SyncTypeDefs` reports the definition as updated. A float list keeps its descriptor, so the
signature of a definition that uses one does not change with this release.

## Implementation notes

* **.NET.** Add `TruTensor` beside `TruPrimitive` and `TruComposite`. The composer allocates the TDU
  once and copies `MemoryMarshal.AsBytes(data.Span)` into it, instead of building a `List<byte>`.
  The parser checks the allocation limit from the shape, allocates the array and block-copies.
  `DataDeserializer.TypedParser` and its async twin gain the `Tensor` case. `Tru.FromType` maps
  `Tensor<T>` and rectangular arrays.
* **TypeScript.** Compose with `new Uint8Array(data.buffer, data.byteOffset, data.byteLength)`.
  Parse by slicing the packet buffer (a copy, hence aligned) and wrapping it in the typed array.
* **Big-endian hosts** swap on both paths. None of the current targets is big-endian, so this is a
  correctness requirement and not a performance one.
* **Float lists** take the same block copy: a `Float32`/`Float64` branch in
  `DataSerializer.TypedArrayComposer` and `DataDeserializer.TypedArrayParser`, beside the
  group-varint branches.
* **Region updates.** .NET: `TensorRegion` and the `Runs` walker that turns a region into
  contiguous block copies (`Data/TensorRegion.cs`), `SharedPropertyPacket`, and the delivery rule
  in `EpConnectionStateDelivery.cs`. TypeScript: `TensorRegion.ts`, `SharedPropertyPacket.ts`, and
  the same rule inside `EpConnection.ts`. The check of `Base` is where the proxy applies a region:
  `EpResource._UpdatePropertyRegionByIndex` and `EpResource.updatePropertyRegion`; the node reads
  the age for it before it takes the new revision, under the journal lock (`Instance.ModifiedRegion`).
  Two things the TypeScript node does not do, both older
  than this step: it has no `GetProperty` check per notification, and it has no log, so a discarded
  region or an unfit property shows only in the metrics.
* **Journal.** The folding, the copies and the byte bound live in `ResourceJournalBuffer`
  (`Resource/ResourceJournal.cs`, `ResourceJournal.ts`), so the three stores get them without
  change. The handler of `QueryResourceJournal` picks the member and
  the permission by testing `Kind == PropertyModified` and treats everything else as an event; kind
  2 has to take the property branch, in both libraries. `Instance.ModifiedRegion` does its work
  under the same journal lock as `EmitModification`, so the revision, the store write, the journal
  entry and the notification stay in one order. A relaying proxy differs between the libraries,
  as it did before this step: esiur-ts journals what it applies and forwards a journal query to
  the origin, state queries included; esiur-dotnet does neither, so a journal query through a .NET
  relay is answered from an empty local journal.
* **Stores.** The stored form is `Tensor.Compose` and `Tensor.Parse` (`Data/Tensor.cs`,
  `Tensor.ts`). .NET: `IRegionStore` and `Instance.ReadProperty` in the library,
  `TensorConversion.cs` in `Esiur.Stores.EntityCore`, and `TensorBson.cs`, `TensorFlushQueue.cs`
  and the two methods of `MongoDBStore` in `Esiur.Stores.MongoDB`. The queue takes its own locks
  after the journal lock and never the other way round: `Modify` and `ModifyRegion` arrive inside
  the journal lock, and the deferred write leaves it before it writes. TypeScript has `MemoryStore`
  alone, which is not a region store; `IRegionStore` is there for the stores of an application.
* **Float scalars** are untouched. The narrowing of whole-number floats and the single `Infinity`
  token remain properties of scalar encoding, and of lists whose element type is `Dynamic` or
  nullable.
* **Python** has the codec in `esiur.data.tensor` and `esiur.data.tru` (`Tensor`, `TensorRegion`,
  `TruTensor`, `t.tensor`, `t.f16`), `Instance.modified_region` and `Store.modify_region` on the
  node, and the base check in `EpResource`. A received tensor is a `numpy.ndarray` when NumPy can be
  imported and a `Tensor` otherwise; `set_numpy_mapping` forces either. Python has no reattach, so
  a proxy whose base does not match detaches, attaches again and merges the snapshot into the same
  proxy object. It has no journal, no slow-subscriber rule and no shared packet, so those sections
  do not apply to it yet, and it answers `ReattachResource` with `NotImplemented`: a .NET or
  TypeScript proxy that has to resynchronize against a Python node gets that error. The casting
  rules of "Casting" are not ported; a declared tensor takes a `Tensor` or an `ndarray` and nothing
  else.
* **Go** has the same parts as Python, in `data` (`Tensor`, `TensorType`, `TensorRegion`,
  `T.Tensor`, `T.AnyTensor`, `T.F16`, the `Float16` element), `resource`
  (`Instance.ModifiedRegion`, the optional `RegionStore` interface of a store) and `ep`, and the
  same gaps. The tensor is `*Tensor[E]` with `Shape []int` and `Data []E`, and the interface
  `AnyTensor` is a tensor of any element type. A Go type carries the element type and no shape,
  so a member declares its shape in a struct tag, `tensor:"[*,768]"`, and a method in
  `FunctionTypes`; without a declaration a `*Tensor[float32]` is a `Tensor<Float32>` of any
  rank. A received tensor is the `*Tensor[E]` of its element type, with its own elements: never a
  view of the packet. On a little-endian host, and for one-byte elements on any host, the bytes
  are copied into the new slice as they are; a big-endian host and `Bool` convert element by
  element. The proxy
  writes a region into the tensor it holds, so `RemoteResource.View` reads a tensor while no
  update is applied to it. `Property.Set` and `Event.Emit` panic on a tensor their declaration
  does not accept, and `Property.TrySet` returns the error.

## Benchmark

The case for this design is decode cost. It was measured before the codec was written, and again
after. The benchmark is `Tests/Serialization/Tensor` in esiur-dotnet (the `comparison` solution
still references the layout from before the repository was reorganised and does not build):

```
dotnet run -c Release --project Tests/Serialization/Tensor
```

It reports bytes on the wire, and time and allocated bytes to compose and to parse, for the Esiur
float list, the tensor, MessagePack, protobuf-net with packed fields, and a raw block copy as the
floor. The numbers below are from one machine (.NET 10, Release); the ratios are what matters.

**Before (3.2 typed list):**

| Workload | Bytes | Compose | Compose alloc | Parse | Parse alloc | Parse vs raw copy |
|---|---:|---:|---:|---:|---:|---:|
| 768 `Float32` | 3,845 | 119 us | 109 KiB | 13.9 us | 43 KiB | 152x |
| 768,000 `Float32` | 3.8 MB | 38.1 ms | 105 MiB | 34.5 ms | 42 MiB | 131x |
| 1,048,576 `Float32` | 5.2 MB | 45.4 ms | 140 MiB | 51.2 ms | 52 MiB | 128x |

**After:**

| Workload | Form | Bytes | Compose | Compose alloc | Parse | Parse alloc | Parse vs raw copy |
|---|---|---:|---:|---:|---:|---:|---:|
| 768 `Float32` | tensor | 3,082 | 148 ns | 3.3 KiB | 168 ns | 3.2 KiB | 1.5x to 1.8x |
| 768 `Float32` | float list | 3,077 | 594 ns | 3.7 KiB | 169 ns | 3.2 KiB | 1.5x to 1.9x |
| 768,000 `Float32` | tensor | 3,072,011 | 272 us | 2.93 MiB | 263 us | 2.93 MiB | 1.0x |
| 768,000 `Float32` | float list | 3,072,006 | 262 us | 2.93 MiB | 224 us | 2.93 MiB | 0.9x |
| 1,048,576 `Float32` | tensor | 4,194,315 | 394 us | 4.00 MiB | 437 us | 4.00 MiB | 1.0x |
| 1,048,576 `Float32` | float list | 4,194,310 | 359 us | 4.00 MiB | 380 us | 4.00 MiB | 0.9x |

For comparison, MessagePack parses the same blocks at 7x to 22x the raw copy and protobuf-net at 8x
to 24x. The fixed cost of a tensor is about 220 bytes on parse and 290 on compose, whatever its
size.

**Regions** (768 changed elements of a 4 MiB tensor, `Tensor[1024,1024]`):

| Operation | Bytes | Time | Allocated |
|---|---:|---:|---:|
| whole value, composed for each connection as in 3.2 | 4,194,360 | 5.4 ms | 24 MiB |
| whole value, shared packet | 4,194,360 | 0.72 ms | 4 MiB |
| region, copied out of the tensor | 3,072 | 0.28 us | 3.2 KiB |
| region, shared packet | 3,140 | 1.2 us | 4.8 KiB |
| region, parsed and assigned by the receiver | 3,140 | 0.79 us | 4.1 KiB |

The same region published to 100 connections took 263 us and 1.96 MiB when it was composed for
each connection, and takes 4.4 us and 8.4 KiB with the shared packet: the same allocation as for
one connection.

* **Targets:** parsing within 2x of the raw copy, no allocation per element, and one composition
  per modification regardless of the number of subscribers. All three are met and the benchmark
  checks them on every run.

One result to design around: a batch of 1,000 embeddings as one `Tensor[1000,768]` composes in
0.25 ms with 2.9 MiB allocated, and as a list of 1,000 `Tensor[768]` in 0.33 ms with 3.1 MiB (4.4 ms
and 21 MiB before the composers wrote nested tensors straight into the final buffer). Parsing is the
same for both. A batch is still one tensor, not a list of them: see "Several tensors in one call".

**Several tensors in one value** (`input_ids` and `attention_mask`, `Int64[8,128]`, and
`pixel_values`, `Float32[8,3,224,224]`: 4.6 MiB). A raw copy of the same bytes takes about 0.45 ms.

| Form | Compose before | Alloc before | Compose | Alloc | vs raw copy |
|---|---:|---:|---:|---:|---:|
| a record | 1.95 ms | 18.5 MiB | 0.45 ms | 4.61 MiB | 1.0x |
| a tuple | 2.4 ms | | 0.55 ms | | 1.0x |
| `Map<String, Object>` | 2.9 ms | | 0.46 ms | | 1.0x |
| three arguments of a call | 5.1 ms | 41.5 MiB | 0.47 ms | 4.61 MiB | 1.0x |
| a record argument of a call | 6.4 ms | | 0.46 ms | | 1.0x |

The target was 1.5x the raw copy. Small values stay above it, since the fixed cost of their
descriptors outweighs the copy: a 9 KiB record takes 0.64 us, 2.4x the copy, and took 2.0 us.
`dotnet run -c Release --project Tests/Serialization/Tensor -- several` runs this case alone.

A batch of rows of different length is one ragged value, not a padded tensor. The token-batch case
(`tensor-ragged.md`, "Benchmark") sends 32 sequences of 8,549 tokens as `Ragged<Int32>[32,~]` in
34,342 bytes, against 81,949 for `Tensor<Int32>[32,512]` and its `Bool` mask, and parses them in a
quarter of the time; with 768 `Float32` per token the ragged value is 52 % of the padded tensor.

## Conformance

The Python and Go libraries are checked against esiur-ts with shared JSON vectors, and neither has
been run against .NET. Tensors are added to the same vector set, and the .NET test project starts
consuming it, so all four agree on the bytes. Python reads its copy of `tensor-v1.json` in
`tests/test_tensor_fixture.py`, once for each mapping, and `tests/test_interop_tensors.py` runs
tensors, region updates and the recovery against a live esiur-ts peer in both directions. Go does
the same in `data/tensor_fixture_test.go` and `ep/tensor_test.go`. The codec part exists: esiur-ts produces
`test/conformance/fixtures/tensor-v1.json` with `tools/gen-tensor-fixture.mjs`, and esiur-dotnet
checks every entry in both directions in `TensorConformanceFixtureTests`. The JSON form is in the
same file: the text each tensor is written as (`json`), nested arrays and the tensors they read as
(`jsonNested`), object-form texts no writer produces and every reader accepts (`jsonReads`), and
texts every reader refuses (`jsonRejects`). Region updates are there as well: tensors with a region
copied out and another assigned in (`regions`), regions no tensor has, with the message every
library gives (`regionRejects`), and whole `PropertyModified` and `PropertyRegionModified` packets
with their arguments, the `base` of a region among them (`notifications`), which each library must
compose to the same bytes and read back. The journal has three sections: reply pages with their
bytes (`journalReplies`), histories that each library appends to a `ResourceJournalBuffer` and then
reads back, with what is retained and the state of every property at every revision
(`journalScripts`), and queries a journal refuses, with the message (`journalRejects`). The
`notifications` also carry packets whose index is 256 and 65535 (`wide-index-*`). That is 600
entries in these sections, 7 of them ragged values added by `tensor-ragged.md` (in `tensorLists`,
`regions`, `regionRejects`, `notifications` and `journalScripts`), and 1200 in the file with the
sections of the later designs (`tensor-large.md`, `tensor-reattach.md`, `tensor-region-writes.md`,
`tensor-arguments.md`, `tensor-quantized.md`, `tensor-ragged.md` and `call-deadline.md`, the
record sections that `pre-freeze-changes.md` generated again, and the three entries
`review-follow-ups.md` added to `quantizedRejects`). The five token sections of `session-token.md`
made it 1245, and the four stream sections of `stream-items.md` 1270.
The stored form has no vectors of its own: it is the `hex` of each `tensors` entry, which both
libraries compose with `Tensor.Compose` and read with `Tensor.Parse`, and both refuse
the float lists, the lists of tensors and the `rejects` as stored tensors. The full set:

* every element type at ranks 0, 1 and 3, including an empty tensor (a size of 0);
* NaN with a payload, `+Infinity`, `-Infinity`, `-0.0` and the subnormals, for each float width;
* descriptors with free sizes and free rank, nullable and not;
* rejections: content length that disagrees with the shape, rank 9, a nullable element, a
  non-element type, a free size in a value, a shape whose byte size overflows 64 bits;
* a region update at the origin, in the interior and touching the far edge, and one that is out of
  bounds;
* float lists: empty, one element, the special values above, a nullable-element list (per-element
  form), and a content length that is not a multiple of the element size;
* tensors inside other values: a list of tensors with equal shapes (continuation form) and with
  different shapes (complete form), and a record field, tuple element and map value declared with a
  fixed shape (`TypeOfTarget`) and with a free size (complete form);
* the JSON form of each element type, including the special float values;
* the journal: a reply page with a region entry, and a scripted history (whole value, regions,
  discards that fold into the base, a region on a property never journaled whole) with the expected
  state at each revision and the expected `CursorExpired` before the reachable range.

The existing float-list vectors change with this release and are regenerated.

## Phasing

1. The benchmark, with the 3.2 numbers as the baseline.
2. Codec, in .NET and TypeScript, with the vectors: descriptor, value, `Float16`, packed float
   lists, the rule for tensors inside other values, and the version check.
3. Tooling: the proxy generators, the descriptor helpers, the casting rules, the JSON converter and
   the LLM schema.
4. Region updates: `PropertyRegionModified` with the revision it builds on, `ModifiedRegion`, the
   recovery by reattach, the shared packet and the slow-subscriber rule. The slow-subscriber rule ships with regions and not after
   them, because regions are what turn a dropped notification into a wrong value.
5. Region journaling: the entry kind, the base in `ResourceJournalBuffer`, the byte bound and the
   state query.
6. Stores: the stored form, the `EntityStore` converter, the `MongoDBStore` mapping and
   `IRegionStore`.
7. Python with the NumPy mapping, then Go. Each implements the tensor and the region update
   in one step, since nothing is negotiated; Python and Go recover by detach and attach until they
   have reattach, and take the journal part when they implement the journal at all.
   Dart is left out: esiur-dart speaks the protocol that preceded EP (its last release is 2.2.2), so
   it has no codec, handshake or notification to add a tensor to, and it needs a port of the
   current protocol first. A Dart peer and a peer of this release cannot connect.
8. Release: the changelog and migration notes of each library (`CHANGELOG.md` in esiur-dotnet,
   esiur-ts, esiur-python and esiur-go), the parity matrix in
   `esiur-ts/docs/dotnet-parity-matrix.md`, and the tensor rules in `network-cache-interceptor.md`.
   The notes are written under "Unreleased"; no version number or date is set.
9. Separate designs: tensors beyond one packet (`tensor-large.md`), regions on reattach
   (`tensor-reattach.md`), region writes from a client (`tensor-region-writes.md`) and chunked
   tensor storage (`tensor-chunked-storage.md`). The first three change the wire. They are
   implemented and are part of protocol version 2, so that the release that breaks compatibility
   breaks it once. The fourth changes only what a store writes and is a proposal.

## Open questions

1. **Several regions in one revision.** One notification carries one region, so updating 200
   scattered rows is 200 revisions and 200 journal entries. A list of regions under one revision
   would be cheaper and would make the update atomic for readers.
2. **A copy that is behind after a reconnect.** If a connection is lost while a property is stale
   on it, the proxy's cursor may already be past the skipped revisions (a later notification of
   another member advanced it), so the reattach delta, which is "properties modified after the
   cursor", omits that property. `Base` keeps a region from being applied to such a copy and
   brings the whole value at the next region. Until the property is next modified, though, the
   copy is behind and nothing says so, for a tensor and for a value of any other type. The same gap
   exists in 3.2 for any notification the socket dropped. Closed for tensors: the proxy sends the
   age of every tensor it holds with the reattach, and the node answers by that age
   (`tensor-reattach.md`). A connection can send the age of every property
   (`ReattachWithAges`), which closes it for all types at the price of a larger request; whether
   that should be the default is open.
3. **Quantisation and provenance.** Scale, zero point and the identity of the model that produced
   the numbers are not part of the descriptor. Member annotations are covered by the TypeDef
   signature, so an annotation is the cheapest place for them. Is that sufficient, or do they belong
   in the descriptor?
