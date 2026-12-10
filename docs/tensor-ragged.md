# Ragged tensors

Status: implemented in all four libraries. Workstream C of `ml-roadmap.md`.

A wire change, and part of the baseline of protocol version 2 (see "Compatibility"). Applies to all
four libraries.

**Decided.** The container is decision 1 of `ml-roadmap.md` ("Decisions the owner has to make").
The owner chose the roadmap's recommendation for ragged values on 2026-12-09: a tensor form of its
own, TRU `0x4A`. The record `Esiur.RaggedTensor`, described under "The record, if the owner chooses
it", is not built; it stays as the record of the alternative.

Names below are written in .NET style (`PascalCase`); TypeScript uses the same names in `camelCase`
where they are members, Python in `snake_case`, Go in `PascalCase`.

## Decisions for the owner

Accepted as recommended by the owner on 2026-12-09, all ten. Item 1 is the owner's decision 1 of `ml-roadmap.md`. Items 2 to 9
are about the TRU form and fall away if item 1 is answered with the record; item 10 holds for
either form.

1. **Container: a TRU** (roadmap decision 1). A ragged tensor is a value of its own, `Ragged = 0x4A`,
   whose descriptor carries the element type and the declared shape with the ragged dimensions
   marked, so a contract states `Ragged<Int32>[*, ~, 768]`, a peer validates it at the boundary as
   it validates a tensor, and the TypeDef signature covers it. The alternative is the well-known
   record `Esiur.RaggedTensor` (id `0xFFFFFFFFFFFFFF02`), which costs no codec work and lets a
   contract say only "a `RaggedTensor`" ("Choice of form"). The roadmap makes the TRU conditional:
   the design must give region updates, large-tensor heads and the journal a clear meaning, or fall
   back to the record. It does, for all three, by addressing the **values tensor** (decision 7).
   Recommended: the TRU.
2. **Which dimensions may be ragged: any but the first, any number of them.** Dimension 0 is the
   row count and is always a size. Any later dimension may be ragged, and uniform dimensions may
   stand before, between and after ragged ones: `[*, ~]` (token ids), `[*, ~, 768]` (token
   embeddings), `[*, ~, ~]` (documents of sentences of tokens), `[*, 32, ~, 128]` (a KV cache per
   head with a different length per sequence). One counting rule ("Value") covers every case, so
   the generality costs no code beyond the loop. The narrower choice, only dimension 1, matches
   `torch.nested` and Arrow `List<FixedSizeList>` exactly and makes nested raggedness a later TRU;
   the conversions refuse what their target cannot hold whichever is chosen. Recommended: any
   dimension but the first.
3. **A ragged dimension is marked in the size list** by the size `0xFFFFFFFE`, written `~`, in a
   declaration and in a value alike. The descriptor keeps the layout of a tensor's (element, rank,
   one `UInt32` per dimension), and a fixed size of a ragged descriptor goes up to `0xFFFFFFFD`.
   The alternative, a mask byte after the rank with one bit per dimension, leaves a size slot that
   means nothing for each ragged dimension, or a descriptor whose length depends on the mask.
   Recommended: the size marker.
4. **Offsets are `UInt32`.** An offset counts items of the next level, never bytes, and a count of
   items at a level is the first size of the values tensor, which is a `UInt32` like every tensor
   size. 4 bytes per row is 132 bytes for a batch of 32. The alternatives are `UInt64` always
   (Arrow `LargeList`; 8 bytes per row, and `BigUint64Array` in TypeScript) and a width chosen per
   value, which gives one value two encodings. A level of more than `0xFFFFFFFE` items cannot be a
   tensor dimension either, so an offset is at most `0xFFFFFFFE`: `0xFFFFFFFF` would be the free
   size as the values tensor's first size. Recommended: `UInt32`; a 64-bit form is deferred to the
   extended descriptor (element bit 7) if it is ever needed.
5. **Layout: every offset list, outermost first, then the elements.** Each list starts at 0, so a
   value has one encoding; Arrow's non-zero first offset (a sliced array) is rebased by the sender.
   No count is written: the descriptor and the previous list give the length of each list, and the
   last list gives the element count. Recommended as written.
6. **A ragged head carries its offsets.** A head of a ragged value is its descriptor and its
   offsets with no elements, valid in seven of the eight head positions of `tensor-arguments.md`:
   every one but the `Value` of `PropertyRegionModified`, which for a ragged property is a region
   of the values tensor and so a tensor ("Heads"). The receiver then knows the shape of the values
   tensor and loads it with the chunk plan, the `GetPropertyRegion` and `GetLeaseRegion` requests
   and the bounds that exist. The cost is that a ragged head is not always small: a value whose
   offsets alone are above the smaller of the peer's `MaximumAllocationSize` and half its
   `MaximumPacketSize` cannot be sent (about a million rows with the default packet limit;
   "Limits"). As a property that has two consequences. A `PropertyModified` of it makes the
   property unfit on that connection until it is next modified. An attach or reattach reply whose
   ragged heads alone pass half the peer's packet limit fails to compose with `ParserLimitExceeded`,
   which brings back, for such a resource only, the failure `tensor-large.md` removed for tensors.
   Leaving the property out of the reply instead is not possible without a wire change: an attach
   reply carries every property, and there is no value that means "omitted", so a placeholder
   would be a new marker every library reads. The alternatives are no ragged heads at all (a ragged
   value above the limits is refused everywhere, as an event argument is) and a head without
   offsets whose offsets are read by a region request with a component selector, which changes the
   shape of both region requests and removes both costs. Recommended: the head with offsets, with
   the failed attach stated as its cost; a contract with more than about a million rows per value
   declares the split layout ("Limits").
7. **Regions address the values tensor, and offsets change only by a whole value.** The values
   tensor of a ragged value is the tensor of its elements with the ragged dimensions folded into
   its first: `[N, 768]` for a `Ragged<Float32>[32, ~, 768]` holding `N` tokens. A region read, a
   region update, a region write, a reattach box, a journal region and a chunk are boxes of that
   tensor, and a region never changes the descriptor or the offsets, as a region of a tensor never
   changes its shape. Appending a token to a row is a whole-value modification. The alternative is
   addressing by row (row `i`, items `a` to `b`), which reads better for one row and needs request
   shapes of its own; a row range is one contiguous range of the values tensor, so a helper gives it
   without a wire change ("Client"). Recommended: the values tensor.
8. **Casting: lists convert to a declared ragged tensor; nothing else does.** Where a ragged
   tensor is declared, .NET and TypeScript accept a list of lists of numbers, or a list of tensors,
   and build the ragged value, on the sender and on the receiver (rule 2r, "Casting"). A dense
   tensor given for a ragged declaration, a ragged value given for a tensor declaration, and a
   ragged value given for a declared list of lists, are refused. A .NET jagged array (`int[][]`)
   stays a list of lists as a type and is accepted as a value. Rules 2 and 3 of `tensor-type.md`
   do not decide this: rule 2 builds a rank-1 tensor and rule 3 takes one apart, and neither
   changes the structure of a value. The reason for the one direction is who can do the
   conversion. A caller holding nested lists (a dynamic client, JSON, a tokenizer's
   `input_ids`) has no other way to meet a ragged contract, and the list becomes one ragged value
   with one copy of the elements, which is what the contract asked for. A ragged value meets a
   list-of-lists declaration only when its holder ignores the declaration, which it can read; it
   can call `Rows()` itself, and the receiver converting would allocate one object per row, the
   cost the ragged form exists to avoid, and in a form the declaration does not state the shape of.
   Recommended as written (open question 3).
9. **JSON: `shape` with `null` for a ragged dimension, `offsets` as arrays of numbers.**
   `{"dtype":"int32","shape":[2,null],"offsets":[[0,3,4]],"data":"..."}`. An offset is exact as a
   JSON number, and a list of numbers can be read without decoding. The alternative is base64 of
   the offset bytes, like `data`. Recommended: numbers.
10. **Python: a `RaggedTensor` class always, `torch` never a dependency.** NumPy has no ragged
    array, so a received ragged value is an `esiur.data.RaggedTensor` whose values and offsets are
    zero-copy `ndarray` views when NumPy is installed. Conversions to and from a list of arrays, a
    padded array with a mask (both need NumPy), and `torch.nested`. The `torch.nested` conversions
    are built on `esiur.data.torch_tensors` (workstream D: `to_torch`, `from_torch`) and need the
    existing `esiur[torch]` extra; `torch` is imported inside the function that needs it, never at
    package import. Recommended as written; this is roadmap decision 3 for this workstream (no new
    dependency and no new extra).

## Why

A batch of token sequences has rows of different length. Today a caller pads every row to the
longest and sends a mask beside it, or sends the rows one by one. Padding a batch of 32 sequences
whose lengths run from 1 to 512 sends about twice the tokens it holds, plus the mask, and every
padded token is computed by the model unless the mask is honoured. Sending rows one by one is a
list of tensors, which the .NET list composer builds at seven times the cost of one tensor
(`tensor-type.md`, "Benchmark"), and whose rows cannot be addressed as one value by a region, a
head or a lease.

Every ML stack has a form for this: Arrow's list arrays (offsets and values), TensorFlow's
`RaggedTensor` (row splits and flat values), PyTorch's `torch.nested` in the jagged layout (offsets
and values). All three are the same layout. This design gives Esiur that layout as a value.

## Goals and non-goals

Goals:

* One value for a batch of rows of different length: the elements of all rows concatenated, and
  offsets in the layout of Arrow, TensorFlow and `torch.nested`, so each converts without copying
  the elements.
* A contract can state the element type and the shape, ragged dimensions included, and a peer
  validates it as it validates a tensor.
* Nested raggedness (offsets of offsets) and uniform dimensions anywhere after the first.
* Every tensor mechanism works on a ragged value: heads and loading, leases, region reads, updates
  and writes, reattach deltas, the journal, the shared packet, the stores and the JSON form.
* Conversions in Python to a list of arrays, a padded array with a mask, and `torch.nested`.

Non-goals (see "Deferred, and why that is safe" for each):

* Changing the row lengths of a ragged value by a region. Offsets change by a whole value.
* 64-bit offsets.
* A ragged value as `Values` of a `QuantizedTensor`.
* Sparse tensors (workstream F) and padded tensors with a mask as one value; a padded batch stays two
  tensors.
* Conversion between a dense tensor and a ragged value by the codec or the casting rules.

## Concepts

* **Ragged tensor**: an element type, a shape whose ragged dimensions have no size, offsets for
  each ragged dimension, and the elements in row-major order.
* **Ragged dimension**: a dimension whose length differs from item to item of the dimension before
  it. Written `~`. Dimension 0 is never ragged.
* **Level count**: the number of items at a dimension, counting through every dimension before
  it. For `[2, ~, 768]` with rows of 3 and 1 tokens: 2 at dimension 0, 4 at dimension 1, 3072
  at dimension 2.
* **Offsets** of a ragged dimension `d`: the level count before `d` plus one `UInt32` entries; item
  `i` of the previous level holds the entries `offsets[i]` to `offsets[i + 1]` of dimension `d`.
* **Values tensor**: the elements as a tensor whose first size is the level count at the last
  ragged dimension and whose other sizes are the dimensions after it: `[4, 768]` above. Regions,
  chunks and leases address it.

## Choice of form

| | TRU `0x4A` | Record `Esiur.RaggedTensor` | A ragged marker inside `0x49` |
|---|---|---|---|
| A contract states the element and the shape | yes, `Ragged<Int32>[*,~,768]` | no; it states `RaggedTensor` | yes |
| Checked against the declaration at the boundary | yes, as a tensor | by record rules at the member boundary, as `QuantizedTensor` | yes |
| The TypeDef signature covers the shape | yes | only the reference | yes |
| Codec change | a parser and composer case, `Accepts`, `ToString` and its Go parser, the head reader, the JSON form, in four libraries | one well-known definition (the range exists since B) | every consumer of `0x49` (regions, heads, chunk plans, stores, casting) must tell a dense tensor from a ragged one |
| A property with heads, region reads and writes, reattach deltas, journal regions, chunked storage | yes, on the values tensor | no: inline only, as `QuantizedTensor`; the split layout (offsets and values as two tensor properties) instead | yes |
| Effect on existing tensors | none | none | every `0x49` reader |

**A marker inside `0x49`** would need no new identifier, and makes "a `0x49` value is dense" false
for every library and every existing code path; the cost lands on code that never sees a ragged
value. Rejected.

**The record** is what B chose for quantized values, for reasons that do not carry over. B's
parameters change with the value (a KV cache gets new scales every batch), so the descriptor could
only have said "there are parameters". The shape of a ragged batch is the contract itself: a model
input is declared `Ragged<Int32>[*, ~]` the way an embedding is declared `Tensor<Float32>[*, 768]`.
And the record gives up what the TRU keeps: a `QuantizedTensor` property has no head, no region and
no stored form, while a ragged batch held as state (a KV cache, a document store of embeddings) is
exactly what heads and regions exist for. The split layout recovers that at the price of two
properties, two revisions per change and a contract that says nothing about how they relate.

**The TRU** costs a case in each codec. The descriptor has the layout of a tensor descriptor, so
the parser is the tensor parser with one more size value, and the value parser is the tensor parser
with a loop over offsets before the length check.

## Wire

### Type descriptor

`Ragged = 0x4A`, from the range `protocol-compatibility.md` reserves for other tensor forms. Like
`Tensor = 0x49` it is a composite with one sub-type (bit 6 set, bits 3 to 5 equal to 1) and bytes
after the sub-type, so a parser handles it before the general composite rule, as it handles
`0x49`. It counts two levels against `MaximumTypeMetadataDepth`.

```
Ragged TRU = header | element TRU | rank | size[rank]

header   1 byte   0x4A, or 0xCA when the value may be null
element  1 byte   one of the fifteen tensor element types, never nullable
rank     UInt8    2 to 8, or 0xFF for "any rank" (no sizes follow)
size     UInt32   little-endian, one per dimension:
                  0 to 0xFFFFFFFD   a size
                  0xFFFFFFFE        ragged (~)
                  0xFFFFFFFF        free (*), in a declaration only
```

A parser checks in this order, and the first check that fails is a parse error with its message:

1. Fewer than 3 bytes (header, element, rank): ``Truncated ragged tensor type descriptor.``
2. A nullable element: ``A tensor element type cannot be nullable.``
3. An element outside the table: ``TRU 0x12 is not a tensor element type.``, the code in lower-case
   hex without leading zeros.
4. A rank of `0xFF`: the descriptor is complete and accepted; no size follows and no later check
   applies.
5. A rank of 0, 1 or 9 to 254: ``Ragged tensor rank 1 is outside 2 to 8.``
6. Fewer bytes than the sizes need (4 per dimension): ``Truncated ragged tensor type descriptor.``
7. Dimension 0 ragged: ``Dimension 0 of a ragged tensor cannot be ragged.``
8. No ragged dimension: ``A ragged tensor has at least one ragged dimension.`` (such a value is a
   tensor, and one value has one encoding).

So `4A 09` is truncated (rule 1), `4A 09 01 FE FF FF FF` is a rank error (rule 5) and not a
ragged dimension 0, and `4A 09 02 FE FF FF FF` is truncated (rule 6) although its one size is
ragged. Steps 2 and 3 are those of the tensor parser and give its messages. Every library gives
these texts. Today the .NET tensor parser (`TruTensor.ParseBody`) differs from the other three in
two: it writes ``0x4A is not a tensor element type.`` and ``Tensor descriptor is truncated.``
where TypeScript, Python and Go write ``TRU 0x4a is not a tensor element type.`` and
``Truncated tensor type descriptor.`` .NET changes both to the texts of the other three in the
same change, since `raggedRejects` (`ragged-as-tensor-element`) pins the first.

A free size and a free rank are valid only in a declaration, as for a tensor. A ragged dimension is
ragged in a declaration and in a value; it never has a size.

A ragged descriptor is not a tensor element type: a tensor descriptor whose element byte is `0x4A`
(`49 4A …`) fails check 3 of the tensor parser with ``TRU 0x4a is not a tensor element type.``,
in every library.

| Declared | Bytes |
|---|---|
| `Ragged<Int32>[*,~,768]` | `4A 09 03 FF FF FF FF FE FF FF FF 00 03 00 00` |
| the same, nullable | `CA 09 03 FF FF FF FF FE FF FF FF 00 03 00 00` |
| `Ragged<Int32>`, any rank | `4A 09 FF` |

`ToString()` writes `Ragged<Int32>[*,~,768]`, `Ragged<Int32>` for any rank, and `?` when nullable,
as `TruTensor.ToString()` does.

A declaration **accepts** a value when the element types are equal, the declared rank is free or
equal to the value's, every dimension is ragged in both or in neither, and every declared size is
free or equal to the value's. A ragged declaration accepts no tensor and a tensor declaration
accepts no ragged value. `Match` stays the exact structural comparison, as for `TruTensor`.

### Value

A ragged value is the `Typed` TDU (`0x80`). Its metadata is the value's own ragged TRU, with every
size that is not ragged fixed; its content is the offsets of each ragged dimension, outermost
first, and then the elements:

```
Typed TDU = identifier and length | Ragged TRU (all sizes fixed or ~) | offsets... | elements
```

The lengths are not written. The reader counts:

```
count = 1
for each dimension d, in order:
    size s:   count = count × s
    ragged:   read count + 1 UInt32 offsets O_d
              O_d[0] = 0, O_d non-decreasing, every entry at most 0xFFFFFFFE
              count = O_d[count]
elements = count
```

* The content length must equal `4 × Σ (entries of each O_d) + elements × element bytes` exactly.
* Every product and every sum here (each count, each `count + 1`, the offset bytes, the element
  bytes and the total) is computed in unsigned 64 bits and saturates at 2^64 - 1
  (18446744073709551615), so a hostile shape cannot overflow it, and a message that prints one of
  them prints the saturated value. TypeScript computes them as `bigint`, since a `number` cannot
  print 18446744073709551615.
* No offset is above `0xFFFFFFFE`. The last offset of the last ragged dimension is the first size
  of the values tensor, and `0xFFFFFFFF` there would be the free size.
* Offsets and elements are little-endian, with no padding before, between or after them. Elements
  follow the rules of a tensor: row-major, never nullable, a `Bool` is one byte.
* A null ragged value is the `Null` TDU.
* The values tensor has the shape `[count at the last ragged dimension, sizes after it]` and the
  elements as its content.

`Ragged<Int32>[2,~]` holding the rows `[1, 2, 3]` and `[4]`:

```
88 27                                   Typed, one length byte, 39 bytes follow
4A 09 02 02 00 00 00 FE FF FF FF        Ragged<Int32>, rank 2, sizes 2 and ~
00 00 00 00  03 00 00 00  04 00 00 00   offsets of dimension 1: 0 3 4
01 00 00 00  02 00 00 00  03 00 00 00   1 2 3
04 00 00 00                             4
```

Token embeddings, `Ragged<Float32>[2,~,2]`, rows of 2 and 1 tokens, values tensor `[3, 2]`:

```
88 33
4A 0A 03 02 00 00 00 FE FF FF FF 02 00 00 00
00 00 00 00  02 00 00 00  03 00 00 00                 offsets: 0 2 3
00 00 00 3F  00 00 80 3E  00 00 80 3F  00 00 00 40    0.5 0.25 | 1 2
00 00 40 40  00 00 80 40                              3 4
```

An empty batch, `Ragged<Int32>[0,~]`, has one offset and no element:

```
88 0F 4A 09 02 00 00 00 00 FE FF FF FF  00 00 00 00
```

An empty row is two equal offsets. `[[1, 2], [], [3]]`:

```
88 27 4A 09 02 03 00 00 00 FE FF FF FF
00 00 00 00  02 00 00 00  02 00 00 00  03 00 00 00    offsets: 0 2 2 3
01 00 00 00  02 00 00 00  03 00 00 00
```

Nested, `Ragged<Int32>[2,~,~]`: two documents, of the sentences `[1, 2]`, `[3]` and of the one
sentence `[4, 5, 6]`. Dimension 1 has 2 + 1 offsets and counts 3 sentences; dimension 2 has 3 + 1
offsets and counts 6 tokens:

```
88 43 4A 09 03 02 00 00 00 FE FF FF FF FE FF FF FF
00 00 00 00  02 00 00 00  03 00 00 00                 dimension 1: 0 2 3
00 00 00 00  02 00 00 00  03 00 00 00  06 00 00 00    dimension 2: 0 2 3 6
01 00 00 00  02 00 00 00  03 00 00 00  04 00 00 00  05 00 00 00  06 00 00 00
```

A uniform dimension before the ragged one, `Ragged<Int32>[2,2,~]` (two sequences of two heads):
the offsets of dimension 2 have 2 × 2 + 1 entries.

```
88 33 4A 09 03 02 00 00 00 02 00 00 00 FE FF FF FF
00 00 00 00  01 00 00 00  01 00 00 00  03 00 00 00  04 00 00 00
01 00 00 00  02 00 00 00  03 00 00 00  04 00 00 00
```

### Validation of a value

The checks run in this order; the first that fails is a parse error with its message. The
messages are the same in every library, and `raggedRejects` pins them.

1. The descriptor has a fixed rank and every size fixed or ragged:
   ``A ragged tensor value needs a descriptor with a fixed rank and fixed sizes; received Ragged<Int32>[*,~].``
2. The content length is within the receiver's `MaximumAllocationSize`, before anything is read or
   allocated ("Limits"). The error is the library's parser-limit error, as for a tensor.
3. For each ragged dimension in order: its offsets fit in the rest of the content,
   ``Ragged<Int32>[2,~] needs 3 offsets for dimension 1; 2 fit in the rest of the content.``, with
   the count in decimal, saturated at 18446744073709551615; the first is 0,
   ``Offsets of dimension 1 start at 1, not 0.``; then, entry by entry, each is at least the one
   before it, ``Offsets of dimension 1 decrease at entry 2: 3 after 5.``, and at most
   `0xFFFFFFFE`, ``Offsets of dimension 1 reach 4294967295 at entry 1; an offset is at most 4294967294.``
4. If the content is exactly the offsets and the element count is above 0, the value is a head
   outside a head position:
   ``Ragged<Int32>[2,~] has 4 elements; only its offsets follow the descriptor.``
5. The rest of the content is the elements exactly:
   ``Ragged<Int32>[2,~] with these offsets requires 28 content bytes; 24 follow the descriptor.``
   The required length is the saturated total, so a value whose element bytes overflow is refused
   here with 18446744073709551615 in the message.

A library that indexes with a signed 32-bit integer (.NET) refuses, as for a tensor, a value whose
values tensor or one of whose offset lists has more than 2^31 - 1 entries. It does so after rule 5,
so a value that fails rule 5 gets rule 5's message in .NET as everywhere else.

### Heads

A **ragged head** is a ragged TDU whose content is its offsets and nothing else, and whose element
count is above 0. A ragged value with no elements is never a head: in a head position it is read
as the value it is, and a sender never makes one a head or leases it, whatever its offsets come to
("Properties, heads and loading", "Leases"); TypeScript's `TensorHead` constructor throws
``A tensor without elements has no head.`` for it, as for a tensor. A ragged head is valid in seven of the eight positions of
`tensor-arguments.md` ("Where a head is valid"), always in the complete typed form:

* a property value in an attach reply, a property value in a reattach reply, and the value of
  `PropertyModified` (positions 1 to 3);
* positions 5 to 8, the arguments and results of calls.

Position 4, the `Value` of `PropertyRegionModified`, is a region of the values tensor, so it is a
tensor: a tensor of the region's size, or a tensor head of it when it does not fit
(`tensor-large.md`, "A head in a region notification"). The reader checks a ragged head's offsets
by rules 1 to 3 above; by rule 2 every library compares the content length, the bytes of the
offsets, with its `MaximumAllocationSize` before it reads or allocates them. Anywhere else a ragged head is a value that cannot be decoded, by rule 4,
with the outcomes `tensor-arguments.md` gives a misplaced head.

**A ragged value or head as the `Value` of a region** (`PropertyRegionModified`,
`SetPropertyRegion`, the reply to `GetPropertyRegion` or `GetLeaseRegion`) is refused. A head
there fails to decode by rule 4. A complete ragged value decodes and is then refused, before the
region is looked at, with ``The value of a region is a tensor, not Ragged<Int32>[2,~].`` The
outcomes are those of a misplaced head: a `PropertyRegionModified` is dropped and, since the copy
has missed a revision, the proxy reattaches as for a region it cannot apply; a `SetPropertyRegion`
is answered `ParseError`; a region reply fails its request with `ParseError`. The connection
stays open. In detail, the three outcomes are:

* `PropertyRegionModified`: a ragged head as its `Value` makes the notification fail to decode, and
  a complete ragged value decodes and is refused by the proxy. Either way the notification is
  dropped, the property is no longer trusted, and the proxy asks the node for the whole state, the
  recovery of a region it cannot apply (`tensor-type.md`, "Semantics").
* `SetPropertyRegion`: the node answers Management `ParseError` with the message above and changes
  nothing.
* The reply to `GetPropertyRegion` or `GetLeaseRegion`: the reply parses, and the request fails
  locally with `ParseError` and the message above.

The elements of a head are read as regions of its values tensor: with `GetPropertyRegion` for the
three property positions, with `GetLeaseRegion` for the four lease positions.

**The head type.** Every library has one head type, `TensorHead`, and keeps it: a ragged head is
a `TensorHead` of its **values tensor** (element type, `Shape` the values tensor's shape,
`ByteLength` its element bytes) whose new member `Ragged` holds the ragged descriptor and the
offsets, and is null for a tensor head. Everything that plans, loads, bounds or reads a head
(chunk plans, `GetRegion`, `MaximumTensorSize`, the acceptance bounds, `GetTensorHead`) works on
the values tensor unchanged; what composes a head, prints it or checks it against a declaration
looks at `Ragged`. A member that describes the head as a tensor keeps describing the values tensor:
TypeScript's `head.descriptor` stays the values tensor's `TruTensor`, and so do `Shape`, `Element`
and `ByteLength` everywhere; `ToString` and `compose()` (and their equivalents) write the ragged
descriptor and the offsets when `Ragged` is set. Code that takes a head's `Shape` or `descriptor`
for the shape of the value (a declaration check, a mismatch message, a local region check, the
`Values` check of a `QuantizedTensor`) tests `Ragged` first; the sites are listed under
"Implementation notes".

| | .NET | TypeScript | Python | Go |
|---|---|---|---|---|
| Head | `TensorHead` (sealed, stays so) gains `Ragged` (`RaggedHead?`) | `TensorHead` gains `ragged` (`RaggedHead \| null`) | `TensorHead` gains the slot `ragged` (`RaggedHead \| None`) | `TensorHead` gains `Ragged *RaggedHead` |
| `RaggedHead` | `Descriptor` (`TruRagged`, fixed), `Offsets` (`uint[][]`), `ContentLength` (offset bytes) | `descriptor`, `offsets` (`Uint32Array[]`), `contentLength` | `descriptor`, `offsets` (the type of `RaggedTensor.offsets`, "Python"), `content_length` | `Descriptor RaggedType`, `Offsets [][]uint32`, `ContentLength() int` |
| Built by | `TensorHead.Of(RaggedTensor)` | `TensorHead.of(raggedTensor)` | `TensorHead.of(ragged)` | `data.RaggedHeadOf(ragged)` (`HeadOf` takes an `AnyTensor`, which a ragged value is not; "Go") |
| `ToString` | the ragged descriptor, `Ragged<Float32>[2,~,1024]` | the same | the same | the same |

The ragged head is composed as the ragged descriptor followed by the offsets: `Ragged`'s
`ContentLength` is the content length of the TDU, where a tensor head has 0. In .NET the compose
sites are `DataSerializer.TensorHeadComposer` (which writes the offsets when `Ragged` is set), the
sites that build a head from a value (`TensorHead.Of` in `Protocol/EpConnectionTensors.cs`,
`Protocol/EpResourceTensors.cs`, `Protocol/SharedPropertyPacket.cs`,
`Protocol/EpConnectionLeases.cs` and `Protocol/TensorLease.cs`), and the readers are
`TensorHead.TryRead` and its callers (`Data/DataDeserializer.cs`, `Data/Leases.cs`,
`Protocol/EpConnectionProtocol.cs`). The other libraries have the same sites under the names in
"Implementation notes".

An `InvokeFunction` from the side that opened the connection, callback id 5, on resource 7,
function 0, with one argument `Ragged<Float32>[2,~,1024]` of rows of 1500 and 2500 tokens (values
tensor `[4000, 1024]`, 15.6 MiB) leased as 2:

```
60 05000000                             request 0x0, has value, callback id 5
4a 28                                   List, 40 bytes
   08 07                                ResourceId 7
   08 00                                Index 0
   4a 1d                                Arguments: List, 29 bytes
      88 1b 4a 0a 03 02000000 feffffff 00040000    head Ragged<Float32>[2,~,1024]
            00000000 dc050000 a00f0000             offsets 0 1500 4000
   88 03 48 08 02                       Leases: TypedList<UInt32> [2]
```

The node reads the lease with `GetLeaseRegion` on the values tensor, `[4000, 1024]`, in the chunks
`TensorChunks` plans for that shape: rows 0 to 255, 256 to 511, and so on. The bytes of those
requests and replies are those of a tensor lease.

### Region requests and notifications

On a property or lease that holds a ragged value, `Offset` and `Size` of `GetPropertyRegion`,
`GetLeaseRegion`, `SetPropertyRegion` and `PropertyRegionModified` have the rank of the values
tensor, and the region `Value` is a tensor (`0x49`) of the element type, or a tensor head of it in
`PropertyRegionModified`; a ragged `Value` is refused as "Heads" says. No request or reply changes
shape. The errors keep their codes; the messages name the ragged value and its values tensor:

* ``Property `Tokens` is Ragged<Int32>[2,~] with values Tensor<Int32>[4] and has no region of size [5] at offset [0].``
* ``Property `Tokens` is Ragged<Int32>[2,~] with values Tensor<Int32>[4] and cannot take a region of Tensor<Float32>.``
* ``Lease 1 is Ragged<Float32>[2,~,1024] with values Tensor<Float32>[4000,1024] and has no region of size [1,2048] at offset [0,0].``
* `RaggedTensor.CopyRegion` and `AssignRegion`:
  ``Ragged<Int32>[2,~] with values Tensor<Int32>[4] has no region of size [5] at offset [0].``
* A client's local check before `SetPropertyRegion` (TypeScript `setRegion`, and the equivalents)
  uses the copy or head it holds and gives the property messages above. When it holds neither and
  knows only the declaration, it checks the element type alone, as for a tensor, and names the
  declaration:
  ``Property `Tokens` is Ragged<Int32>[*,~] and cannot take a region of Tensor<Float32>.``

The errors of building a `RaggedTensor` in code (offsets that break "Validation of a value", values
whose shape the offsets do not give) and of its local region helpers other than the messages above
are each library's own and are not pinned; they never reach the wire.

## Semantics

### Inside other values

A ragged value is an ordinary typed value and can be a record field, a tuple element, a map value
or a list element. The rule of `tensor-type.md` ("Inside other values") applies with one reading:

* `TypeOfTarget` is used only when the declared descriptor has a known rank and every size that is
  not ragged fixed, and matches the value's. The offsets are in the content, so nothing is lost.
* `TypeContinuation` is used when the value's descriptor equals the previous element's. Two ragged
  values with different row lengths have equal descriptors, so a list of `Ragged<Int32>[2,~]`
  values uses the continuation form throughout.
* A head in positions 5 to 8 is always in the complete form.
* **`Values` of a `QuantizedTensor`** is declared `Dynamic`, so a decoded record can hold a ragged
  value there. Rule 1 of `tensor-quantized.md` ("Validation") refuses it, and names it by its
  descriptor as `TruRagged.ToString()` writes it, the same in every library, so the text is pinned:
  ``QuantizedTensor `Values` must be a tensor of a quantized element type, not Ragged<Int8>[2,~].``
  Rule 1 today says a value that is not a tensor "only code that builds the record can produce",
  and names it by its library's own text; a ragged value arrives from the wire, so rule 1 gains
  this case with its pinned name. A ragged head there (a field in position 6 or 8, a `TensorHead`
  whose `Ragged` is set, or a lease handle of one) is named the same way, by its ragged descriptor,
  and never taken for its values tensor. In Go the case is reachable only because the conversion
  and `shapeOf` in `data/quantized.go` gain it ("Go"). `ZeroPoint`, also `Dynamic`, needs nothing: the message of its
  rule 5 does not name the value. `Scale` is declared `Tensor<Float32>` and refuses a ragged value
  by `Accepts`.

### Casting

The rules of `tensor-type.md` ("Casting") gain one, applied where rule 2 is (sender and receiver,
.NET and TypeScript; Python and Go port no casting and refuse a list for a declared ragged tensor,
as they do for a declared tensor):

* **Rule 2r.** A list is accepted where a ragged tensor is declared, and becomes the ragged value of
  the declared element type. The list nests to the declared rank. At each depth, an item may be a
  list, or a tensor that holds the remaining dimensions when none of them after its first is
  ragged. A dimension marked ragged in the declaration may vary; any other must be the same for
  every item and equal to a fixed declared size. A uniform dimension whose declared size is free
  (`Ragged<Float32>[*,~,*]`) takes its size from the first item, in row-major order, that has an
  entry at that depth (a list's length, or a tensor's size), and every other item must equal it.
  Numbers convert by the scalar rules of rule 2 (an FP8 element narrows by the default rule of
  `tensor-quantized.md`). A .NET jagged array counts as a list.

  A refusal names the item by its position: its index at each enclosing dimension, outermost
  first, in decimal, written `[1,0]` with no spaces. An item that is an entry of dimension `d` has
  `d + 1` indices, so a list whose entries are dimension `d` has `d`: a row is `[1]`, the second
  sentence of the first document is `[0,1]`, and its third token `[0,1,2]`. The message is the library's start, as for rule 2 today (TypeScript
  ``Argument `ids` of `Embed` is declared Ragged<Int32>[*,~,2] and cannot hold this array: …``,
  .NET ``Cannot convert a list to Ragged<Int32>[*,~,2]: …``), and one of these reasons, the same
  in every library, which `raggedCasting` pins:
  * an item that is null, at any depth: ``item [1] is null``;
  * a number, a string or any other value where a list or a tensor is needed:
    ``item [1] is not a list``;
  * a list where a number is needed, or a number that does not convert by the scalar rules:
    ``item [0,2] does not convert to Int32``;
  * a tensor of another element type, or one whose shape is not the remaining dimensions:
    ``item [1] is Tensor<Float32>[3,4] where Tensor<Int32>[*,2] is needed``, the remaining
    dimensions written with `*` for the first and for a free one;
  * a length that breaks a uniform dimension: ``item [1,0] has 3 entries where dimension 2 is 2``,
    for `[[[1,2],[3,4]],[[5,6,7]]]` given for `Ragged<Int32>[*,~,2]`;
  * a free uniform size that no item gives, because every list before that depth is empty:
    ``dimension 2 has no item to take its size from``, for `[[],[]]` given for
    `Ragged<Float32>[*,~,*]`. An empty list given for `Ragged<Int32>[*,~]` or
    `Ragged<Float32>[*,~,768]` is the empty batch: no dimension there is free and uniform.

  How the rule reads where the text above leaves it open:

  * **Dimension 0** is the length of the list, whatever the declaration says of it; rule 2r does
    not compare it. A declared fixed dimension 0 that the list's length differs from is refused by
    the shape check afterwards, with its message (``is declared Ragged<Int32>[3,~] and cannot hold
    Ragged<Int32>[2,~].``).
  * **A tensor item** stands for the remaining dimensions only when none after its first is
    ragged; where another ragged dimension follows, a tensor is ``item [p] is not a list``. Its
    first size is the entry count of its own dimension (a ragged one varies, a uniform one is
    compared as a list's length is); its sizes after the first are compared with the declared
    sizes, and a mismatch is ``item [p] is Tensor<…>[…] where Tensor<…>[…] is needed``. A free
    uniform size after the first is taken from the first tensor, in row-major order, that has
    entries before that dimension, and a later tensor whose size differs is refused as
    ``item [p,0] has N entries where dimension j is M``, the position being the tensor's with a 0
    for each dimension inside it down to `j`.
  * **Typed arrays** (a TypeScript `Int32Array`, a .NET `int[]`) count as lists only when they
    hold the declared element type, as rule 2 of `tensor-type.md` takes one; any other typed array
    is ``item [p] does not convert to Int32``. Raw data (`Uint8Array`, `byte[]`) is a list only
    where the element is `UInt8`.
  * **Inside a list, map, tuple or record** a ragged value or a list given for a ragged
    declaration is judged by its element type alone, as a nested tensor is (rule 2r still builds
    the value from a list); its shape is not checked ("Shape validation").
* A dense tensor where a ragged tensor is declared, and a ragged value where a tensor is declared,
  are refused (rule 4). The message is that of the shape check:
  ``Argument `ids` of `Embed` is declared Ragged<Int32>[*,~] and cannot hold Tensor<Int32>[2,3].``
* A ragged value where a list is declared (a list of lists, `int[][]`, or a list of numbers) is
  refused where rule 3 refuses a tensor it does not cover, with that refusal's message and the
  reason ``a ragged value converts to no list``. The start of the message is each library's
  (TypeScript ``… is declared … and cannot hold Ragged<Int32>[2,~]: …``, .NET ``Cannot convert
  Ragged<Int32>[2,~] to …: …``), as for rule 3 today; `raggedCasting` pins the reason. The reason
  for refusing is decision 8's.
* The shape check treats a list given for a ragged tensor as the value it becomes, on both sides.

So `[[101, 7592, 102], [101, 102]]` for an argument declared `Ragged<Int32>[*, ~]` is sent as the
ragged value, and a list of per-sequence `Tensor<Float32>[len, 768]` for `Ragged<Float32>[*,~,768]`
too.

### Shape validation

As for tensors (`tensor-type.md`, "Shape validation"): on send, an exception that names the member,
the declaration and the value,
``Property `Batch` is declared Ragged<Int32>[*,~,768] and cannot hold Ragged<Int32>[2,~,512].``;
on receipt, a failed argument or property value, and a dropped notification with a reattach. A
ragged value inside a list, map, tuple or record is not checked against its declared shape, as a
nested tensor is not.

### Properties, heads and loading

A ragged property follows `tensor-large.md` with the values tensor in place of the tensor:

* **Head or inline.** The node decides by the rules of "Node: head or inline", with a ragged
  value's size taken as its content length (offsets and elements). A ragged value whose values
  tensor has no elements is never a head: it stays inline, and its content is its offsets. A
  ragged value that becomes a head keeps its offsets inline, so in rule 2 (an attach or reattach
  reply) it still counts its offset bytes, and rule 2 ends, with every tensor and every ragged
  value that has elements a head, with a reply that still passes half the packet limit when the
  bytes left inline (the ragged heads' offsets and the ragged values with no elements) alone do.
  An attach or reattach reply fails to compose with `ParserLimitExceeded` (decision 6, "Limits")
  in that case, and also when the offsets of any one ragged head or ragged value with no elements
  are above the smaller of the peer's `MaximumAllocationSize` and half its `MaximumPacketSize`,
  which matters when `MaximumAllocationSize` is below half the packet limit. The node then answers
  the `AttachResource` or `ReattachResource` request with Execution `ParserLimitExceeded`, the
  answer to a reply it cannot compose, and the proxy's attach or reattach fails with it. As the
  value of a `PropertyModified`, such a value is not sent and the property is unfit on that
  connection, in every library: region notifications of the property are not sent to that
  connection while it is unfit, and the next whole value of the property, or a new attach, which
  sends every value whole, ends it.
* **A lost attachment.** A proxy whose node has no reattach asks for the whole state by detaching
  and attaching again (`tensor-type.md`, "Region updates"). When the node answers that attach with
  an error, of rule 6 or any other, it no longer watches the resource, and no property of the
  proxy updates again. The proxy must not stay attached in silence: it leaves the connection's
  attached resources and keeps the values it holds, the loads it waits for fail with the error,
  and the application is told. A later attach makes a new proxy. An attach that failed because the
  connection closed loses nothing, since a reconnect restores the resource. TypeScript:
  `connection.onResourceLost({ resource, error })` and `resource.attached`, which becomes false.
  Python: `EpConnection.on_resource_lost(resource, error)` and `attached`. .NET takes the same path
  and does not report it yet.
* **Three states.** `Unloaded` holds the head with its offsets and the age; `Loading` a buffer of
  the values tensor's shape; `Loaded` the ragged value. A region notification and a chunk are
  written into the values buffer exactly as for a tensor, with the same two checks (the age of a
  chunk, the load number). A whole value or a head ends a load, which is the only way the offsets
  change. `GetTensorHead(name)` returns the head of an `Unloaded` property, whose `Ragged` gives
  the offsets; on a `Loading` or `Loaded` property the offsets are those of the head the load
  started from, or of the loaded value, and `GetRows` reads them there.
* **The offsets counter.** The proxy keeps, for each ragged property, a counter of the offsets it
  holds, starting at 0 and incremented on every whole value and every head it receives for the
  property (in an attach reply, a reattach reply or a `PropertyModified`), whatever the state.
  The load number of `tensor-large.md` does not serve: it counts loads, and an `Unloaded` property
  that receives a new head starts no load, though its offsets change. A region notification, a
  chunk and a completed load leave the counter as it is, since none of them changes the offsets.
  The counter is local to the proxy and never sent; `GetRows` keys on it and compares it only for
  equality, so its range does not matter.
* **Chunks.** `TensorChunks` plans chunks for the values tensor's shape. A chunk may end in the
  middle of a row; the rows are only offsets.
* **Checks of a received head**, in this order, as K checks a head against its declaration before
  its bounds: the head against the property's declared type (`Accepts` of the ragged declaration,
  with the shape-check outcome of a dropped notification and a reattach, or a failed attach), then
  `MaximumTensorSize`, which compares with the element bytes of the values tensor; the offsets
  have already arrived with the head.

### Leases

A ragged value in positions 5 to 8 is leased by the sender rules of `tensor-arguments.md`
("Sender: head or inline"), with its content length as its size. Rule 1 leases it when it is above
the peer's `MaximumAllocationSize`, rule 2 leases the largest first and counts the offsets of a
leased ragged value as inline bytes, rule 3 applies `InlineTensorLimit` to the content length.

A ragged value whose values tensor has no elements is never leased, whatever its offsets come to,
since it has no head: rules 1 to 3 pass over it, as `chooseLeases` passes over an item of 0 bytes,
its content (its offsets) counts as inline bytes in rule 2, and when it does not fit, rule 6
refuses the message.

In the terms of `chooseLeases` and the `leaseChoices` vectors, the `byteLengths` of a ragged item
is its element bytes (the values tensor's, what a lease would move) and its `offsetBytes` the bytes
of its offsets. Rules 1 to 3, and the largest-first order of rule 2, use the sum of the two, the
content length; an item whose `byteLengths` is 0 is passed over by them and its `offsetBytes` count
as inline.

Rule 5 of K covers a tensor at a position that cannot be a head, not a head that does not fit, and
rule 2 has no end when every tensor and ragged value of the message is leased and the inline bytes
still pass half the packet. Both happen only with ragged values, so K gains a sixth sender rule:

6. A message in which a ragged value's offsets alone are above the smaller of the peer's
   `MaximumAllocationSize` and half its `MaximumPacketSize`, or in which rule 2 has leased every
   tensor and every ragged value with elements in positions 5 to 8 and the bytes it counts as
   inline, now only the offsets of the ragged values, leased or with no elements, still pass half
   the peer's `MaximumPacketSize`, is not sent. The outcomes are those of K's rule 5: the caller fails
   locally with Management `ParserLimitExceeded`, the node answers Execution
   `ParserLimitExceeded`. A reply that fails this way is the reply to a function that has run, as
   for a too-large return value.

* A lease of a ragged value serves `GetLeaseRegion` on its values tensor, with age 0.
* The acceptance bounds (`MaximumArgumentLoad`, `MaximumResultLoad`) count the element bytes of
  the values tensor, known from the head before any read; the holder has the offsets already.
* A ragged result lease counts its content length (element bytes and offset bytes) against
  `MaximumLeasedBytes` and the process bound, since the owner holds both until the lease ends.
* The handle (`TensorLease`) of a ragged lease carries the ragged head with its offsets;
  `GetRegion` reads the values tensor and `Load` returns the ragged value. In .NET, a parameter
  that wants the handle for a ragged argument is `RaggedLease<T>`, which declares
  `Ragged<element>` as `TensorLease<T>` declares `Tensor<element>`; in Go `*ep.RaggedLease[E]`.
  TypeScript and Python use the one `TensorLease`, as for every element.
* Where `LeaseCopies` copies a lease (a result lease by default, `tensor-arguments.md`, "Owner:
  serving a lease"), the copy is of the whole ragged value, offsets and
  elements, so a later whole-value change of the owner's value changes neither the offsets nor the
  elements a reader of the lease sees.
* A return to owner names the lease and moves nothing, as for a tensor; the owner's library gives
  back the `RaggedTensor` it leased (the copy, where `LeaseCopies` made one), not its values tensor.

How the rules read where the text above leaves it open:

* The inline bytes a message holds besides its tensors and ragged values (`alreadyInline` of
  `chooseLeases`) take part in rule 2 and not in rule 6: the second half of rule 6 counts the
  offsets alone.
* A message refused by the first half of rule 6 (one ragged value's offsets that no packet
  carries) is refused before rules 1 to 3 run, so in `leaseChoices` every item of such an entry
  has `leased` false and `refused` is true.
* A lease handle that a message returns or forwards (a `TensorLease` given back as an argument or
  a result) travels as its head, and the offsets of a ragged one count in rules 2 and 6 as those of
  a leased ragged value do.

### Region updates and region writes

A region of a ragged property is a region of its values tensor.

* `Instance.ModifiedRegion(name, offset, size)` takes values-tensor coordinates. It reads the
  current ragged value, copies the region of its values tensor and raises the modification, as for
  a tensor. `PropertyModificationInfo.Region` is the `TensorRegion` over the values tensor.
* A receiver applies a `PropertyRegionModified` to a ragged copy when the copy is at the age
  `Base` names, the element type is the same, the region's rank is the values tensor's, and the
  region lies inside it. Otherwise it discards the update and reattaches, as for a tensor.
* `SetPropertyRegion` writes a region of the values tensor, under the rules of
  `tensor-region-writes.md`: `[RegionWritable]`, the managers, `Base`, the hook. The hook sees the
  ragged value before the write.
* Row lengths, and the row count, change only by a whole value (`PropertyModified`,
  `SetProperty`). The node publishes a whole value when it replaces the ragged value, and a region
  when it changes elements in place.

Client helpers turn rows into a values-tensor region, because the rows `[a, b)` of dimension 0
are one contiguous run of the values tensor's first dimension, whatever the nesting. They send
nothing new. A region carries no offsets, so a run computed from offsets is right only while those
offsets are current: a whole value that keeps the values tensor's shape and changes the offsets
(the same tokens split into rows differently) makes the same run other rows. Both helpers therefore
tie the run to the offsets it came from.

* `GetRows(name, first, count)` takes the offsets the proxy holds (the head's, the loading head's
  or the loaded copy's, "Properties, heads and loading") and notes the value of the property's
  offsets counter, computes the run, reads it with `GetRegion` and returns a ragged value of those
  rows with the offsets rebased to 0. When the reply arrives, every notification of the property
  up to the reply's `Age` has arrived before it (`tensor-large.md`, "Node: reading a region"). If
  the counter has not moved and the proxy holds the property at revision `Age`, the rows are those
  of revision `Age`. If the counter has moved, a whole value or a head has arrived since and the
  offsets may have changed, so `GetRows` computes the run again from the offsets now held and
  reads again; an error reply is treated the same way when the counter has moved, since a run of
  old offsets may lie outside the values tensor the node now has, and is the failure of `GetRows`
  otherwise. If the counter has not moved but the reply's `Age` is not the age the proxy holds for
  the property, or the proxy no longer trusts its copy of it, the proxy has missed a whole value
  or a head (one its limits refuse, which leaves the property unfit, or one it dropped), and the
  offsets may have changed without the counter: `GetRows` asks for the whole state, as for a
  property it cannot trust, and when that has been merged it computes the run again and reads
  again. `GetRows` makes at most three reads. When the offsets have changed under the third it
  fails with ``The rows of `Tokens` changed 3 times while they were read.``; when the proxy still
  holds another revision after the third, or the node does not send the whole state, it fails with
  ``The rows of `Tokens` cannot be read: the node has revision 7 of the property and this proxy holds revision 5.``
  On a `Loaded` property it is answered from the copy, as `GetRegion` is, and needs no retry. A
  `count` of 0 with `first` at most the row count returns a value with no rows and sends nothing,
  and so do rows that hold no element (an empty run of the values tensor): the value is built from
  the held offsets. A change of the resource's type definition while a run is read (a rebinding,
  `typedef-sync.md`, which may give the property another index) counts as a moved counter: the run
  is computed and read again. Each read checks, in this order, whether the counter or the
  definition has moved (then it reads again, after a success or an error reply alike), and then
  whether the reply's `Age` is not the age the proxy holds or the property is marked
  unsynchronized (then it asks for the whole state, and reads again once that has been merged).
* `SetRows(name, first, rows)` writes rows whose lengths equal the current ones: it computes the
  run from the offsets the proxy holds and sends `SetPropertyRegion` with `Base` set to the age the
  proxy holds for the property, so a whole value (or any other change) the proxy has not seen yet
  makes the write fail with `RevisionConflict` instead of landing in other rows. `rows` is
  converted by rule 2r ("Casting") against the property's declaration with its first size the
  number of rows given, and refused with that rule's reasons. Every ragged dimension of the given
  rows is then compared with the held offsets, outermost first and in row-major order, and the
  first list whose length differs is refused locally, named by its position within `rows` as rule
  2r writes it (index 0 is row `first`):
  ``Item [1] has 3 entries where the offsets of `Tokens` give 2; SetRows keeps the row lengths.``
  for a row of a `[*,~]` property, ``Item [1,0] has …`` for a sentence of a `[*,~,~]` one.
  A list that rule 2r refuses is refused with
  ``The rows of `Tokens` cannot be written: item [1] is not a list.``, the reason being rule 2r's.
  `rows` may also be a ragged value; one whose element type or shape is not that of the rows it
  replaces (the declaration with the first size the number of rows) is refused locally with a
  message of the library's own, not pinned. Go has no rule 2r, so its `SetRows` takes a ragged
  value only (`data.RaggedFromRows` builds one from slices).
  A caller that computes a run from offsets itself and writes it with `SetRegion` must pass the
  age of those offsets as `baseAge`, for the same reason; without it a write may land in rows that
  are not the ones it meant.
* Both refuse locally, before anything is sent, rows that do not exist: a negative `first` or
  `count`, or `first + count` above the row count, with
  ``Property `Tokens` has 2 rows; GetRows cannot read 3 rows from row 1.`` (`SetRows cannot write
  …` for `SetRows`, its count being the number of rows given), as the library's out-of-range
  error. Both refuse a property that is not ragged with
  ``Property `Tokens` is Tensor<Int32>[4] and has no rows.``, named as the region messages name
  it, and a property declared ragged that holds neither a ragged value nor a ragged head (its
  value is null) with ``Property `Tokens` holds no ragged value to take rows of.``

TypeScript: `resource.getRows(name, first, count)` and `resource.setRows(name, first, rows)`;
Python and Go `get_rows` and `GetRows`, `set_rows` and `SetRows`.

### Reattach

`tensor-reattach.md` applies unchanged: the proxy lists ragged properties in `Ages` as it lists
tensors, the change log records boxes of the values tensor, and a `RegionDelta` box is a region of
the values tensor. A whole-value modification clears the log, as it does for a tensor, so every box
in a log belongs to the current offsets. A delta whose boxes come to more than half of the values
tensor is replaced by the whole value.

### The journal

* A whole ragged value is a `PropertyModified` entry. `ResourceJournalBuffer` copies it (offsets
  and elements), as it copies a tensor.
* A region of a ragged property is a `PropertyRegionModified` entry whose `TensorRegion` is over
  the values tensor. It is retained as a region when the buffer holds a whole value for the
  property that is a ragged value whose values tensor has the region's element type and contains
  the region; otherwise the buffer records the whole live value instead, by the existing rule.
  Discarding a region writes it into the base's values tensor.
* The byte bound counts the content bytes of a ragged value, and the element bytes of a region:
  .NET `ResourceJournalBuffer.TensorBytesOf` and TypeScript `tensorBytesOf` each gain a case.
* A state query returns the whole ragged value at the revision, built from the base and the
  regions, as for a tensor.

### Notifications and delivery

A ragged value contains nothing relative to a connection, so a `PropertyModified` whose value is
a ragged value or a ragged head uses the shared packet (`tensor-type.md`, "Composing once"), as
does a `PropertyRegionModified` of a ragged property, whose value is a tensor or a tensor head of
the region. The slow-subscriber rule is unchanged; a `PropertyModified` whose ragged head is above
the peer's limits makes the property unfit (decision 6). An event argument or a stream item that
holds a ragged value above the peer's limits is refused as a tensor is.

### The TypeDef signature

The signature is computed from the encoding of the definition, so a member declared
`Ragged<Int32>[*,~,768]` is hashed with the bytes `4A 09 03 FF FF FF FF FE FF FF FF 00 03 00 00`,
and changing the element, a size or which dimension is ragged changes the signature. Nothing is
added to the signature rules.

### Stored form

* **One value.** A stored ragged value is its composed TDU, the bytes a connection sends, as a
  stored tensor is (`tensor-type.md`, "Stored form"). `RaggedTensor.Compose()` and
  `RaggedTensor.Parse(bytes)`; reading accepts exactly one ragged value with a fixed descriptor that
  fills the array, and refuses anything else with ``The bytes are not a stored ragged tensor.``
  `Tensor.Parse` keeps refusing a ragged value. `MongoDBStore` keeps the BSON subtype of a stored
  tensor (`0x80`) and tells the two apart by the descriptor byte after the TDU header.
  `EntityStore` gains `RaggedTensorConverter<T>` and `RaggedTensorComparer<T>`, and
  `UseEsiurTensors()` covers `RaggedTensor<T>` properties.
* **Regions** go to `IRegionStore.ModifyRegion` with the region of the values tensor and the live
  ragged value as `whole`.
* **Chunked storage** (`tensor-chunked-storage.md`, a proposal): the manifest of a ragged value
  has `v: 2`, so a reader that knows only version 1 refuses it ("the manifest names a known
  version") instead of reading a values tensor as the whole value. It gains `offsets`, a binary
  value holding the offset lists exactly as they travel, and its `shape` writes a ragged dimension
  as `null`. `TensorChunkThreshold` compares with the content length (offsets and elements), the
  size the value would have as one binary value. The chunks are linear runs of the values tensor's
  elements, so a region of the values tensor touches the chunks it touches today. `Fetch` checks
  the offsets by rules 1 to 3 of "Validation of a value", derives the values tensor's shape from
  them (the last offset of the last ragged dimension, then the sizes after it), and checks the
  chunks against that shape as it checks a tensor's. A whole-value modification is a new tensor id
  with new offsets. The offsets have to fit the document with the rest of the resource (16 MiB in
  MongoDB, about four million rows).

### The network cache

A ragged property is cached by the rules for tensor properties (`network-cache-interceptor.md`,
"Tensor properties"), with regions applied to the cached values tensor.

## Limits

* A ragged value's byte size is its content length: the offsets and the elements. It is bounded by
  `MaximumAllocationSize`, checked from the content length before anything is allocated (rule 2 of
  "Validation of a value"), and the packet that carries it by `MaximumPacketSize`.
* It is not counted against `MaximumCollectionItems`; it is one object, as a tensor is. The offsets
  are not items.
* A ragged head is not bounded like a tensor head, which is a few bytes: it carries `4 × (rows + 1)`
  bytes of offsets for one ragged dimension. A head whose offsets are above the smaller of the
  peer's `MaximumAllocationSize` and half its `MaximumPacketSize` is not sent. As the value of a
  `PropertyModified` the property is unfit (`tensor-type.md`, "Slow subscribers") until it is next
  modified. An attach or reattach reply fails to compose with `ParserLimitExceeded`, as an attach
  did before heads, when its ragged heads (and ragged values with no elements, which stay inline)
  alone pass half the packet limit, or when the offsets of any one of them are above the smaller
  of the peer's `MaximumAllocationSize` and half its `MaximumPacketSize`, which is the
  allocation limit when that is below half the packet limit; that brings back, for a
  resource holding such a value, the failure `tensor-large.md` removed, and is the stated cost of
  decision 6. As an argument or a result, sender rule 6 ("Leases"). With the default limits that is
  a batch of about a million rows (4 MiB of offsets); a batch of that many rows is a tensor of row
  lengths beside a flat values tensor, two properties.
* The element bytes of a ragged head are computed from its offsets with saturation, and compared
  with the bounds of the receiver (`MaximumTensorSize`, the acceptance bounds) before any read.

## JSON

A ragged value is written as

```json
{"dtype":"int32","shape":[2,null],"offsets":[[0,3,4]],"data":"AQAAAAIAAAADAAAABAAAAA=="}
```

* `dtype` and `data` are those of a tensor: one of the fifteen names, and the base64 of the elements
  as they travel.
* `shape` is the list of sizes with `null` for a ragged dimension.
* `offsets` is a list with one list of integers per ragged dimension, outermost first.
* A writer emits the four members in that order, nothing else and no whitespace. The token example
  and the nested example under "Value" are written:

```json
{"dtype":"float32","shape":[2,null,2],"offsets":[[0,2,3]],"data":"AAAAPwAAgD4AAIA/AAAAQAAAQEAAAIBA"}
{"dtype":"int32","shape":[2,null,null],"offsets":[[0,2,3],[0,2,3,6]],"data":"AQAAAAIAAAADAAAABAAAAAUAAAAGAAAA"}
```

A reader takes the members in any order, ignores others, and refuses what the binary form refuses
(a rank outside 2 to 8, dimension 0 ragged, no ragged dimension, offsets that do not start at 0,
decrease, or have the wrong count, data of the wrong length) and, as for a tensor, a missing
member, a `dtype` that differs from the declared element, and an offset that is not an integer from
0 to 4294967294. An object without `offsets` is a tensor; a declared ragged member refuses it.
Against a declaration the reader checks the `dtype` first, while it reads the object, and then
that the declaration accepts the value read ("Type descriptor"), so a value of another rank, size
or ragged dimension is refused after it has been read. The refusals' texts are each library's;
the `reason` of a `raggedJson` reject entry says in prose why the JSON is refused and is not
library text.

`null` for a ragged dimension belongs to this JSON form only. In every library's own types a
ragged dimension has one marker in values and declarations alike, and a free size has another,
used only in declarations ("Implementation notes"); the conformance fixture writes `"~"` and
`null` for them.

**Nested arrays** are read where the target declares a ragged type with a known rank:
`[[1,2,3],[4]]` for `Ragged<Int32>[*,~]`. A dimension that the declaration marks ragged may vary in
length; every other dimension must be rectangular. The element rules are those of the tensor
nested-array form. A declaration with a free rank refuses nested arrays, since the numbers do not
say which dimensions are ragged. The structure is that of rule 2r ("Casting"), and so are its
refusals, as `raggedJson` reasons (not pinned).

The rank comes from the declaration, never from the nesting: the tensor reader of TypeScript
(`tensorFromNested`) takes the rank from the depth of the first elements and stops at the first
empty array, which the ragged reader must not do, since an empty array at depth `d` is an item
with no entries there, not the end of the nesting. So `[[],[]]` is two empty rows: for
`Ragged<Float32>[*,~,768]` it is `[2,~,768]` with offsets `0 0 0` and no element, and for
`Ragged<Float32>[*,~,*]` it is refused, since no item gives the size of dimension 2 (rule 2r's
``dimension 2 has no item to take its size from``).

In .NET the form belongs to the type (`RaggedTensorJsonConverter` on `RaggedTensor` and
`RaggedTensor<T>`), and `ResourceJsonConverter` writes ragged properties. A `System.Text.Json`
converter knows the CLR type and nothing of a declaration, as `TensorJsonConverter.ReadTensor`
gets only the element type, so the converter reads the object form only, which names its own
shape, and refuses nested arrays with ``A ragged tensor in nested arrays is read only against its
declared type.`` Nested arrays are read by `RaggedTensor.FromJson(JsonElement, TruRagged declared)`,
which a caller that has the declaration (a member's `Tru`) uses. In TypeScript it is
`raggedTensor.toJSON()` and `RaggedTensor.fromJSON(value, declared)`, where `declared` is needed
for nested arrays only. Python and Go have no JSON form, as for tensors.

The LLM schema (.NET `LlmTypeModel`) writes `{"dtype":"int32","shape":[2,null]}` for a ragged
value, without offsets or elements and with no member that marks it ragged: the `null` in `shape`
is the mark. `describe` in the `esiur` command line shows `Ragged<Int32>[*,~,768]`.

## Python

A received ragged value is an `esiur.data.RaggedTensor`, whatever the NumPy mapping:

| Member | With NumPy | Without NumPy |
|---|---|---|
| `element` | the `TruIdentifier` | the same |
| `shape` | a tuple with `RAGGED` for a ragged dimension | the same |
| `offsets` | a tuple of read-only `ndarray` of `<u4`, viewing the packet | a tuple of `Tensor` of `UInt32` |
| `values` | the values tensor as the `ndarray` a tensor would be (`ml_dtypes` for `BFloat16` and FP8 when installed) | a `Tensor` |

Nothing is copied on receipt; the arrays are views as for a received tensor. `RaggedHead.offsets`
has the same type as `RaggedTensor.offsets`, one tuple per value or head. `RAGGED` is the
string `"~"`, exported beside `t` from `esiur.data.typed`. It marks a ragged dimension in a value's
`shape` and in a declaration alike; `None` is a free size and appears only in a declaration, as in
`t.tensor`. A declaration is `t.ragged(t.i32, (None, RAGGED, 768))`. The conversions, all on
`RaggedTensor`:

* **List of arrays.** `RaggedTensor.from_rows(rows, element=None)` takes a sequence of arrays of
  rank `r - 1` whose trailing shapes are equal and builds `Ragged<E>[len(rows), ~, ...]`, one copy
  of the elements. `rows()` returns the rows as views of `values`, no copy. For more than one ragged
  dimension, `rows()` returns nested lists of views and `from_rows(rows, element, shape)` takes
  nested sequences, with `shape` a declaration shape such as `(None, RAGGED, RAGGED)` naming the
  ragged dimensions. With `element=None` the element is that of the first row's array by the NumPy
  mapping. `from_rows([])` therefore needs `element`, and raises `ValueError`
  ``from_rows needs an element when there are no rows.`` without it; with it, it builds the empty
  batch `Ragged<E>[0,~]`, or, with `shape`, the empty batch of that shape, whose free uniform
  sizes are refused as rule 2r refuses them (``dimension 2 has no item to take its size from``).
  `slice_rows(first, count)` is the counterpart of .NET `Rows(first, count)`: the rows `first` to
  `first + count` as a ragged value of their own, offsets rebased to 0 and elements copied, where
  `rows()` copies nothing.
* **Padded array and mask.** Both directions need NumPy, and raise
  ``RaggedTensor.to_padded needs NumPy (pip install esiur[numpy]).`` (or `from_padded`) without
  it; a `BFloat16`, `Float8E4M3` or `Float8E5M2` value also needs `ml_dtypes`, as its `values` is
  an `ndarray` only then: ``RaggedTensor.to_padded of BFloat16 needs ml_dtypes (pip install esiur[ml]).``
  `to_padded(pad=0, side="right")` returns `(array, mask)`: an array of the values' dtype and of
  shape `[rows, longest, ...]`, and a `bool` mask of shape `[rows, longest]`.
  `from_padded(array, mask=None, lengths=None, side="right")` takes an array of rank 2 or more,
  whose dtype is an element type by the NumPy mapping, and builds `Ragged<E>[rows,~,...]` with one
  copy of the elements. It takes exactly one of a mask (any integer or bool array, nonzero being
  true, as the `attention_mask` of a tokenizer) and the lengths (any sequence or array of
  integers, read as `int64`). `side="left"` is the padding of batched generation. It refuses, as
  `ValueError` with these messages:
  * both or neither: ``from_padded takes a mask or lengths, not both.``,
    ``from_padded needs a mask or lengths.``;
  * a mask whose shape is not the array's first two sizes:
    ``The mask has shape (4, 7); the array needs (4, 8).``;
  * a mask row that is not one run of true values at the named side:
    ``Row 2 of the mask is not padded on the right.``;
  * lengths of the wrong count, or a length outside 0 to the padded width:
    ``from_padded has 3 lengths for 4 rows.``, ``Length 9 of row 2 is outside 0 to 8.``;
  * a `side` other than the two: ``side is "right" or "left", not "top".``

  Both handle only one ragged dimension, at 1, and refuse any other value with the message of
  `torch.nested` below, naming `to_padded`.
* **`torch.nested`.** `to_torch_nested()` and `RaggedTensor.from_torch_nested(nt)` need the
  `esiur[torch]` extra and are built on `esiur.data.torch_tensors` (workstream D), not on
  `torch.from_numpy`, which fails for an `ml_dtypes` array and without NumPy. Both import `torch`
  inside the function, check that it has `torch.nested.nested_tensor_from_jagged`, and otherwise
  raise ``torch.nested with the jagged layout is not available in this torch.`` A value with more
  than one ragged dimension, or one not at dimension 1, is refused:
  ``Ragged<Int32>[*,~,~] has 2 ragged dimensions; torch.nested holds one, at dimension 1.``
  * `to_torch_nested()` returns `torch.nested.nested_tensor_from_jagged(values, offsets)`, with
    `values` from `to_torch(self.values)` (every element type, `BFloat16` and FP8 included, by
    D's dtype table) and the offsets widened to `int64` (one copy, 8 bytes per row). PyTorch has
    no read-only tensors, so `to_torch` shares writable values and copies read-only ones, a
    received value's among them (D's rule; `set_writable_tensors(True)` makes received values
    shared). An empty batch (one offset, no rows) has no `torch.nested` form that every torch
    version builds from offsets of one entry, so `to_torch_nested()` refuses it before calling
    torch, whatever the version, as `ValueError`:
    ``Ragged<Int32>[0,~] has no rows; torch.nested needs at least one.``
  * `from_torch_nested(nt)` takes a jagged-layout nested tensor on the CPU. It refuses one with
    holes (`nt.lengths()` is not `None`):
    ``This nested tensor has lengths beside its offsets; RaggedTensor holds rows without holes.``
    Its offsets need not start at 0 (a narrowed nested tensor): they are rebased, and the values
    taken from `offsets[0]` to `offsets[-1]`. An offset that is not at most `0xFFFFFFFE` after the
    rebase is refused: ``The offsets of this nested tensor reach 4294967295; an offset is at most 4294967294.``
    The values come from `from_torch(nt.values()[first:last])`, shared when D's `from_torch` can
    share them, and the offsets are narrowed to `UInt32` (one copy). A strided-layout nested tensor
    is taken by `unbind()` and one copy of the elements.

`torch` is not a dependency; the conversions use the `torch` extra that D added, and no new extra.

## The record, if the owner chooses it

If decision 1 is answered with the record, this replaces "Wire" and most of "Semantics". It
follows `tensor-quantized.md` in every rule that is not stated here.

* **Definition.** `Esiur.RaggedTensor`, kind `Record`, well-known id `0xFFFFFFFFFFFFFF02`,
  referenced as `46 02 FF FF FF FF FF FF FF`. Three fields in this order:

  | # | Field | Declared TRU | Meaning |
  |---|---|---|---|
  | 0 | `Offsets` | `Dynamic` | a `List` of `Tensor<UInt32>` of rank 1, one per ragged dimension, outermost first |
  | 1 | `Shape` | `TypedList<UInt32>` | the sizes, `0xFFFFFFFE` for a ragged dimension |
  | 2 | `Values` | `Dynamic` | the values tensor |

  The fixed `TypeDefInfo` and its signature are pinned in `wellKnown`, as for `QuantizedTensor`.
* **Validation** at the member boundary only, by the rules of "Validation of a value" applied to
  the fields, with the messages prefixed ``RaggedTensor `Offsets` ...`` and the outcomes of
  `quantizedRejects` (refused on send, Execution `RuntimeException` on receipt, a dropped
  notification). A record nested in another value is not checked.
* **Heads.** `Values` may be a head in positions 6 and 8 of `tensor-arguments.md` (a field of an
  argument or a result); `Offsets` is inline. A `FromLeased` helper as in B.
* **Properties.** A `RaggedTensor` property is inline only: no head, no region, no reattach delta,
  no journal region, no stored form (the stores refuse the resource), as decision 9 of
  `tensor-quantized.md`. A contract that needs those declares the split layout: a
  `Tensor<UInt32>[*]` property of offsets and a tensor property of values, two revisions per
  change of row lengths.
* **Contracts** declare `RaggedTensor`; the element, the rank and which dimensions are ragged are
  not in the contract or the signature.
* **JSON** as any record; Python conversions as above, on the record class.
* **Cost**: the definition in each library's built-in table, a class, its validation and the
  journal byte count. No parser, composer, `Accepts` or head reader changes.

## Compatibility

Baseline of protocol version 2, under rule 2 of `ml-roadmap.md`: nothing is negotiated, no feature
number is used, and every library reads and writes ragged values, heads and regions of them. A peer
from an earlier preview of 4.0 reads `0x4A` as a composite with one sub-type and takes the rank
and sizes for what follows the descriptor, so a type definition or a value that holds a ragged
tensor fails to parse there or is misread, depending on the bytes after the element. Previews of
4.0 do not interoperate across a wire change (rule 2 of `ml-roadmap.md`), so that is accepted.

`protocol-compatibility.md`:

* "Baseline": ragged tensors (TRU `0x4A`), ragged heads in seven of the eight head positions
  (not the `Value` of `PropertyRegionModified`), and regions of a ragged value addressed on its
  values tensor.
* "Reserved identifiers": the row for TRU `0x4A`–`0x4F` becomes `0x4B`–`0x4F` (`0x4B` provisionally
  for F). Ragged element bit 7 and rank 9 to 254 are reserved for an extended descriptor, as for
  tensors.
* "Where each library stands": a row for ragged tensors.

After 4.0 the layout is frozen. A 64-bit offset form, or another layout, is an extended descriptor
or a new TRU, and needs a feature number.

## Deferred, and why that is safe

| Deferred | How it would be added | Why this design does not block it |
|---|---|---|
| Changing row lengths by a region (appending tokens to a row of a KV cache) | a notification and a write that carry new offsets for a range of rows and the elements that move | Offsets change only by a whole value today, which is correct, and the region requests keep their shape. |
| 64-bit offsets | an extended ragged descriptor (element bit 7) | Element bit 7 is rejected by every parser now. |
| A ragged head whose offsets are loaded in parts | a component selector in the region requests (reserved as `Component`, `protocol-compatibility.md`, "Reserved identifiers"), or offsets as a lease of their own | Heads with offsets cover a million rows with the default limits. |
| A ragged `QuantizedTensor` | a new well-known record | `QuantizedTensor` rule 1 refuses a ragged `Values`, naming it by its descriptor ("Inside other values"); nothing changes meaning. |
| Arrow and TensorFlow conversions in Python | library functions (`pyarrow.ListArray.from_arrays`, `tf.RaggedTensor.from_nested_row_splits`) | The layout is theirs; only the offset type is converted. |
| A dense tensor converted to a ragged value by casting | a casting rule | Refused today, so adding it changes no accepted value. |
| Compression of ragged regions (F) | F's codec on region replies | A region of a ragged value is a tensor region reply. |
| Several regions in one revision | `tensor-type.md` open question 1 | Ragged regions are tensor regions. |

## Implementation notes

The ragged value follows the tensor file for file. Common to all four:

* **The descriptor parser** is the tensor descriptor parser with the rank range 2 to 8, the
  `0xFFFFFFFE` marker and the two structural checks. It sits beside the `0x49` case before the
  general composite rule, in the synchronous and asynchronous parsers where a library has both.
* **The value parser** is the tensor parser with the offset loop of "Value" before the length
  check, and the allocation check from the content length. The values tensor is built with the
  library's tensor constructor over the elements, so every region, copy and chunk function applies
  to it.
* **The head reader** (`TensorHead.TryRead` and its equivalents) recognizes a ragged head by rule 4,
  validates its offsets and returns a `TensorHead` of the values tensor with `Ragged` set
  ("Heads"). It takes a second argument, `allowRagged`: a ragged head is recognized only where
  it is true. The readers today read the value of `PropertyModified` and the `Value` of
  `PropertyRegionModified` with one call: TypeScript with one `stateIndex` (`DataDeserializer.ts`,
  about line 582; its other `TensorHead.tryRead` calls, about lines 702, 873 and 926, are lease
  positions), .NET in `EnqueueParsedProperty` (`EpConnectionProtocol.cs`), Python with one
  `state_index` (`data/codec.py`, `try_read_head`), Go through `ReadTensorHead`. Each call site
  passes `false` for the `Value` of a region notification and for the reply to
  `GetPropertyRegion` or `GetLeaseRegion`, and `true` in the seven positions of "Heads". With `false` a ragged head is not a head, and is refused by rule 4 as "Heads" says.
  As built, the notification readers take the flag from their caller and it is false only for
  the `Value` of `PropertyRegionModified`: TypeScript `parseNotificationAsync(…, allowRagged)`
  (true by default), .NET `TensorHead.TryRead(parsed, out head, allowRagged: !region, …)` in
  `EnqueueParsedProperty`, Python `parse_with_state(…, allow_ragged=True)`, and Go
  `Parser.DecodeRegionNotificationList` beside `DecodeNotificationList`. A region reply's `Value`
  is never read as a head at all, as for a tensor.
  The load code takes the values tensor's shape from it unchanged. Every place that
  checks a head against a declaration (`DescribeHeadMismatch`, the return-type check of a
  `Leased` reply, the property head check) takes a ragged declaration and a ragged head.
* **The region value check**: every reader of a region `Value` refuses a ragged value with the
  message of "Heads".
* **One ragged marker per library**, in values and declarations alike, and one free marker, in
  declarations only:

  | | Ragged | Free (declarations) |
  |---|---|---|
  | .NET | `RaggedTensor.RaggedSize` = `TensorShapeAttribute.Ragged` = `int.MinValue` | `-1`, or any other negative size but `int.MinValue`, which is free today (".NET") |
  | TypeScript | `"~"` (`RAGGED`) | `null` |
  | Python | `RAGGED` (`"~"`) | `None` |
  | Go | `data.RaggedDim` (`math.MinInt32`) | `data.Free` (`-1`) |

  A value's shape never holds the free marker. `null` for a ragged dimension exists only in the
  JSON form.
* **`canUseTypeOfTarget`** and its equivalents take the ragged case ("Inside other values").
* **The journal byte count**, the shared packet test ("a tensor contains nothing relative to a
  connection") and the head-or-inline rule each gain the ragged case.

| | .NET | TypeScript | Python | Go |
|---|---|---|---|---|
| Identifier | `TruIdentifier.Ragged = 0x4A` | `TruIdentifier.Ragged` | `TruIdentifier.RAGGED` | `TruRagged` |
| Descriptor class | `TruRagged` (`Data/TruRagged.cs`) | `TruRagged` in `Tru.ts` | `TruRagged` in `data/tru.py` | `RaggedType` in `data/ragged.go` |
| Declaration | `Tru.FromType(typeof(RaggedTensor<int>))` and `[TensorShape(-1, TensorShapeAttribute.Ragged, 768)]` | `t.ragged(t.i32, [null, "~", 768])` | `t.ragged(t.i32, (None, RAGGED, 768))` | `T.Ragged(T.I32, data.Free, data.RaggedDim, 768)`, `T.AnyRagged(T.I32)`, tag `tensor:"[*,~,768]"` |
| Value | `RaggedTensor<T>`: `Shape` (`int[]`, `RaggedSize` ragged), `Offsets` (`uint[][]`), `Values` (`Tensor<T>`) | `RaggedTensor`: `shape` (`"~"` ragged), `offsets` (`Uint32Array[]`), `values` (`Tensor`) | `RaggedTensor` (above) | `RaggedTensor[E]`: `Shape []int` (`RaggedDim` ragged), `Offsets [][]uint32`, `Values *Tensor[E]` |
| Head | `TensorHead` with `Ragged` | the same | the same | the same |
| Lease handle | `RaggedLease<T>` | `TensorLease` | `TensorLease` | `*ep.RaggedLease[E]` |

### .NET

* `Data/TruIdentifier.cs`, `Data/TruRagged.cs` (`ForValue`, `Declare`, `Accepts`, `Match`,
  `Compose`, `ParseBody`, `ToString`, `DescribeMismatch`), and in `Tru.cs`: the dispatch next to
  the two `TruIdentifier.Tensor` cases of the synchronous and asynchronous parsers, `Ragged` in
  `RefTypes`, and `FromType` for `RaggedTensor<>` and `RaggedLease<>` beside the case for
  `Tensor<>` and `TensorLease<>`.
* `Data/TruTensor.cs`: `ParseBody` changes its two messages to the texts of the other libraries
  ("Type descriptor").
* `Data/ParserGuard.cs`: `GetTypeMetadataDepth` counts a `TruRagged` as two levels, as it counts a
  `TruTensor`.
* `Resource/Attributes/TensorShapeAttribute.cs`: `Apply` accepts a `TruRagged` as well as a
  `TruTensor` (it throws for anything else today), and `TensorShapeAttribute.Ragged`. This is a
  behaviour change: today every negative size is free, `int.MinValue` included, so a
  `[TensorShape(int.MinValue, 768)]` on a `Tensor<T>` member declares `[*,768]`; after C it is
  the ragged marker, and on a `Tensor<T>` member it is an error when the type definition is built.
  The attribute's doc comment ("a negative value is a free dimension") and `tensor-type.md`
  ("Mapping") say so ("Documents changed with C").
* `Protocol/EpConnectionCalls.cs`: the return check (`TruTensor.DescribeMismatch` on the result,
  about line 1510) and `DescribeHeadMismatch` (about line 1800, which accepts a head only for a
  `TruTensor` declaration) take the ragged case.
* `Data/TensorHead.cs` (`Ragged`, `RaggedHead`), `DataSerializer.TensorHeadComposer`, and the
  compose and read sites listed under "Heads".
* `Data/RaggedTensor.cs`: `RaggedTensor` (abstract) and `RaggedTensor<T>`, with `CopyRegion`,
  `AssignRegion`, `Rows(first, count)`, `Compose`, `Parse`, and a constructor that validates the
  offsets by the rules of "Validation of a value".
* `DataDeserializer.RaggedParser` beside `TensorParser`; `DataSerializer.RaggedComposer` beside
  `TensorComposer`, writing straight into a buffer of the final size; `Codec.cs` selects it.
* `TensorHead.TryRead` and `Leases.cs` for the head positions; `EpResourceTensors.cs` for the proxy
  states, with `LoadRagged(name)` and `LoadRagged<T>(name)` beside `LoadTensor` (which fails for
  a ragged property and names `LoadRagged`); `Protocol/EpResourceRows.cs` for `GetRows` and
  `SetRows`; `Instance.ModifiedRegion` and `Instance.ReadRegion` for values-tensor
  regions; `SharedPropertyPacket.cs`.
* `TensorCaster.cs` and `RuntimeCaster.cs` for rule 2r; `Data/RaggedTensorJsonConverter.cs`;
  `ResourceJsonConverter`; `Proxy/TypeDefGenerator.cs` (names `RaggedTensor<T>` and restates the
  shape with `TensorShapeAttribute.Ragged`, which is `int.MinValue`; on a `Tensor<T>` member it is
  an error when the type definition is built, since `-1` and every other negative size mean free);
  `Schema/Llm`.
* `Tools/Esiur.CLI/Generation/TypeScriptTypeMapper.cs` and `TypeScriptStubGenerator.cs`: a ragged
  member maps to `RaggedTensor`, with the declaration in its comment, as the TypeScript generator
  writes it.
* `Resource/ResourceJournal.cs` (`TensorBytesOf`, the base fold, the copy).
* `Stores/Esiur.Stores.MongoDB/TensorBson.cs`, `Stores/Esiur.Stores.EntityCore/TensorConversion.cs`.

### TypeScript

* `TruIdentifier.ts`; `Tru.ts`: `TruRagged`, `parseRagged` beside `parseTensor` in `parseSync` and
  `parseAsync`, and `canUseTypeOfTarget`; `descriptors.ts`: `t.ragged`.
* `RaggedTensor.ts`: the class, `copyRegion`, `assignRegion`, `rows`, `compose`, `parse`, `toJSON`,
  `fromJSON`. The parser copies the content once, into a buffer laid out for alignment: the
  offsets at byte 0, then the elements at the first multiple of 8 at or after `4 × entries`. On
  the wire the elements start at `4 × entries`, which is not a multiple of 8 when the number of
  offset entries is odd, and a `Float64Array` or `BigInt64Array` cannot view such a start
  (`new Float64Array(buffer, 12, n)` throws). The padding exists only in memory; the composer
  writes the wire layout. A buffer handed in by the caller is copied the same way.
* `DataDeserializer.ts` (`raggedParser`), `Codec.ts`, `TensorHead.ts` (`ragged`; `descriptor`
  stays the values tensor's `TruTensor`, `compose()` and `toString()` write the ragged descriptor
  and offsets, `tryRead(tdu, allowRagged)`), `Leases.ts` (`chooseLeases` with the offset bytes),
  `TensorCast.ts` (rule 2r and the refusal for a list), `protocol/EpResource.ts` (`getRows`,
  `setRows`, the states, the offsets counter; `describeStateMismatch`, about line 1778, which
  checks a head with `declared.accepts(value.descriptor)` against a `TruTensor` only and takes the
  ragged declaration and `ragged`; `setRegion`, about line 1265, which takes `held` and `shape`
  from `current instanceof Tensor` and so skips its local checks for a ragged copy unless it takes
  the copy's values tensor; `reattachAges`, which lists a property whose copy is a `Tensor` or a
  head), `protocol/EpConnection.ts` (the head checks that test
  `instanceof TruTensor`, about line 7603), `protocol/EpConnectionLeases.ts` (`TensorLease` with a
  ragged head; `load` returns the ragged value), `resource/Instance.ts` (`modifiedRegion`),
  `resource/ResourceJournal.ts` (`tensorBytesOf`).
* The type generator writes a ragged member as `RaggedTensor` with the declaration in its comment:
  `/** Ragged<Int32>[*,~,768] */`.

### Python

* `data/tru.py` (`TruRagged`), `data/typed.py` (`t.ragged` on `_Types`, and `RAGGED` exported
  beside `t`), `data/codec.py` (`_parse_ragged` beside `_parse_tensor`, the composer), a new
  `data/ragged.py` (the class, the list and padded conversions, and `to_torch_nested` and
  `from_torch_nested`, which import `esiur.data.torch_tensors` inside the function),
  `data/tensor_head.py` (the slot `ragged`), `data/leases.py`, `net/call_leases.py`.
  `data/torch_tensors.py` is D's and is used, not changed.
* The offsets are read with `numpy.frombuffer(..., dtype="<u4")` and checked with
  `numpy.all(o[1:] >= o[:-1])` when NumPy is present (not `numpy.diff`, which wraps on `<u4`), and by a loop over a `memoryview`
  otherwise.
* Python has no reattach and no journal; those sections apply when it ports them (workstream L).

### Go

* `data/tru.go` (the identifier `TruRagged` and its name), a new `data/ragged.go` beside
  `data/tensor.go` (`RaggedType`, `RaggedTensor[E]`, `AnyRagged`, `RaggedDim`, `NewRaggedTensor`,
  `RaggedFromRows`, `ParseRaggedType` reading `Ragged<Int32>[*,~,768]`, and
  `ParseTensorDeclaration`, which reads a tensor or a ragged declaration and gives a `RaggedType`
  when the text names `Ragged` or has a `~`), `data/parse.go` (`Parser.tensor`'s ragged twin), `data/compose.go`,
  `data/tensorhead.go` (`Ragged`, `RaggedHeadOf`, `ReadTensorHead`'s `allowRagged`, and
  `Parser.DecodeRegionNotificationList` beside `DecodeNotificationList`, which reads the `Value`
  of a `PropertyRegionModified` with `allowRagged` false),
  `data/quantized.go` (below), `data/leases.go`, and `ep` (`remote_tensors.go`,
  `hosting_tensors.go`, `leases.go`, and `remote_rows.go` for `GetRows` and `SetRows`).
* The `tensor` field tag is parsed in `resource/hosted.go` (`members.go` documents it); it reads
  `~`.
* `decodeTensor` returns an `AnyTensor`, so the parser builds the values tensor with it and wraps it
  into the typed `RaggedTensor[E]` with a switch over the fifteen element types, as
  `newTensorLease` in `ep/leases.go` does for handles; `RaggedLease[E]` needs the same switch.
  A `*RaggedLease[E]` names its element with the method `RaggedElement()`, which does not use its
  receiver (the interface `data.RaggedLeaseType`), so a parameter of that type declares
  `Ragged<element>`.
  `elementOf` needs no case: the element types are the tensor's.
* `RaggedTensor[E]` does not implement `AnyTensor`: its `Type()` would have to be a `TensorType`,
  and every `case AnyTensor:` would take it for a dense tensor. The erased form is a new interface,
  `AnyRaggedTensor` (`Type() RaggedType`, `OffsetLists() [][]uint32`, `ValuesTensor() AnyTensor`,
  `String()`), which every `RaggedTensor[E]` implements; the methods are not named `Offsets` and
  `Values` because those are the struct's fields, and Go allows no method of a field's name, and the head is built by
  `RaggedHeadOf(AnyRaggedTensor) *TensorHead`; `HeadOf(AnyTensor)` stays for tensors. Every type
  switch that has a `case AnyTensor:` and can meet a decoded value gains a `case AnyRaggedTensor:`.
* `data/quantized.go`: the conversion from the wire (`case AnyTensor:` for `Values` and
  `ZeroPoint`) leaves a ragged field in the wire form, as it leaves anything that is not a tensor,
  and `shapeOf` gains a case for `AnyRaggedTensor`, and for a `*TensorHead`, `*LeaseRef` or
  `TensorLoader` whose head has `Ragged` set, that returns the ragged descriptor as the name of
  the field. Without it `shapeOf` names the value with `%T`, and rule 1's pinned text
  (``… not Ragged<Int8>[2,~].``) is not what Go writes; a ragged head would be taken for its values
  tensor.

### Cost

| | .NET | TypeScript | Python | Go |
|---|---|---|---|---|
| Codec | descriptor class, value class, parser, composer, head reader | the same | the same | the same |
| Semantics | proxy states, regions, journal, shared packet, casting | the same | regions, proxy states, conversions | regions, proxy states |
| Tooling | JSON, generators, LLM schema, CLI, two stores | JSON, generator | `torch.nested` and padded conversions | tag parsing |
| Tests | fixture sections, integration | generator (the largest part), fixture | fixture, conversions | fixture |

The order is the roadmap's: .NET and TypeScript together, then Python, then Go, after the owner
answers decision 1.

## Benchmark

`Tests/Serialization/Tensor` gains the token-batch case, from a fixed seed:

* 32 sequences of `Int32` token ids with lengths drawn uniformly from 1 to 512, as
  `Ragged<Int32>[32,~]` against the padded form a tokenizer gives, `Tensor<Int32>[32,512]` and a
  `Tensor<Bool>[32,512]` mask;
* the same lengths as `Ragged<Float32>[32,~,768]` against `Tensor<Float32>[32,512,768]`.

It reports bytes, compose and parse time and allocation, and the raw copy of the same bytes. With a
mean length of 256.5 the ragged ids were expected at about 40 % of the padded ids and mask (32.9 KB
against 80 KiB), and the ragged embeddings at about half of the padded tensor. Targets: parse within
2x of the raw copy, no allocation per row.

The case is `RaggedBench` in that project. Each padded value goes as its own argument or property, as
a caller sends two tensors today, so its bytes and times are the sum of the two. The seed draws 8,549
tokens, a mean length of 267.2. The numbers below are from one machine (Intel Core i7-14700K, .NET
10, Release), the median of five timed rounds; a range is the spread of two runs:

| Workload | Form | Bytes | Compose | Compose alloc | Parse | Parse alloc | Parse vs raw copy |
|---|---|---:|---:|---:|---:|---:|---:|
| `Int32` ids | `Ragged<Int32>[32,~]` | 34,342 | 1.9 us | 33.7 KiB | 2.4 us | 34.0 KiB | 1.3x |
| `Int32` ids | `Tensor<Int32>[32,512]` and `Tensor<Bool>[32,512]` mask | 81,949 | 4.4 us | 80.3 KiB | 10.1 us | 80.4 KiB | 2.3x to 2.7x |
| `Int32` ids | `Tensor<Int32>[32,512]` and `Tensor<Int32>[32]` lengths | 65,688 | 3.0 us | 64.4 KiB | 3.2 us | 64.5 KiB | 1.1x |
| `Float32` embeddings | `Ragged<Float32>[32,~,768]` | 26,262,680 | 2.94 ms | 25.05 MiB | 2.78 ms | 25.05 MiB | 0.9x to 1.0x |
| `Float32` embeddings | `Tensor<Float32>[32,512,768]` and `Tensor<Int32>[32]` lengths | 50,331,805 | 6.02 ms | 48.00 MiB | 6.90 ms | 48.00 MiB | 1.0x |

The ragged ids are 42 % of the padded ids and mask and the ragged embeddings 52 % of the padded
tensor: the estimates, scaled by the longer mean length the seed drew. The ragged ids compose in
less than half the time and parse in a quarter of it; the padded mask is the slow part, because each
`Bool` element is normalised to 0 or 1 on parse. The ragged embeddings compose and parse in less than half the
time of the padded tensor. Both targets are met: parse is within 1.4x of the raw copy, and the
allocation beyond the elements and offsets is a few hundred bytes whatever the row count.

## Conformance

`tensor-v1.json`, from `tools/gen-tensor-fixture.mjs` in esiur-ts, regenerated and copied to all
four libraries in one change, with the entry count corrected in `tensor-type.md` ("Conformance"),
`tensor-arguments.md`, `tensor-quantized.md` and `dotnet-parity-matrix.md`. The regenerated file
has 1146 entries: the 1019 of today, 26 added to existing sections and 101 in six new sections.
`call-deadline.md` later added 20, which made 1166, `pre-freeze-changes.md` generated the
`QuantizedTensor` sections again, which made 1197, and `review-follow-ups.md` added three entries
to `quantizedRejects`, which made 1200.
Shapes in the new entries write a ragged dimension as `"~"` and a free one as `null`; offsets are
lists of integers, one per ragged dimension; data is the little-endian element bytes in hex.

**New sections**, after `quantizedFields`:

* `raggedDescriptors`, 10 entries `{name, hex, text, element, nullable, shape}` (`shape` `null`
  for any rank), each composed, parsed and printed by every library: `int32-any-rank`,
  `int32-free-ragged` (`[*,~]`), `doc-example-int32-tokens-768`, `doc-example-int32-tokens-768-nullable`,
  `float32-value-2-ragged-2`, `int32-two-ragged` (`[*,~,~]`), `int32-uniform-before-ragged`
  (`[*,4,~]`), `int32-ragged-uniform-ragged` (`[*,~,4,~]`), `float16-rank-8`
  (`[*,~,2,1,2,1,2,~]`), `bool-fixed-rows` (`[3,~]`).
* `ragged`, 26 values `{name, element, shape, offsets, dataHex, hex, json}`, each composed to
  `hex` and parsed back by every library, and written as `json` and read from it by .NET and
  TypeScript: one per element type, rows of 1 and 2
  elements (`bool-two-rows`, `uint8-two-rows`, `int8-two-rows`, `uint16-two-rows`,
  `int16-two-rows`, `uint32-two-rows`, `int32-two-rows`, `float32-two-rows`, `uint64-two-rows`,
  `int64-two-rows`, `float64-two-rows`, `float16-two-rows`, `bfloat16-two-rows`,
  `float8e4m3-two-rows`, `float8e5m2-two-rows`; the float ones hold NaN with a payload and `-0.0`),
  and `doc-example-int32`, `doc-example-float32-tokens`, `empty-batch`, `empty-row`,
  `all-rows-empty` (`[3,~]`, offsets `0 0 0 0`), `single-row`, `nested-two-ragged`,
  `nested-empty-inner` (a document with no sentences and a sentence with no tokens),
  `uniform-before-ragged`, `ragged-uniform-ragged`, `rank-8` (`Ragged<Int32>[1,~,1,1,1,1,1,~]`,
  offsets `0 2` and `0 1 3`, elements `1 2 3`). The examples under "Value" are
  `doc-example-int32`, `doc-example-float32-tokens`, `empty-batch`, `empty-row`,
  `nested-two-ragged` and `uniform-before-ragged`, byte for byte. The `float64-two-rows` value has
  three offset entries, so its elements start at byte 12 of the content, the case of TypeScript's
  aligned copy.
* `raggedRejects`, 24 entries `{name, kind, hex, message}` with the messages of "Type descriptor"
  and "Validation of a value", word for word, checked by every library. `kind` says what `hex`
  is: `"descriptor"`, the bytes of a type descriptor alone, handed to the library's TRU parser
  (rules 1 to 8 of "Type descriptor"), or `"value"`, one complete TDU handed to its value parser
  ("Validation of a value"). The 12 of kind `descriptor`: `rank-0`, `rank-1`, `rank-9`,
  `dimension-0-ragged`, `no-ragged-dimension`, `nullable-element`, `string-element`,
  `ragged-as-tensor-element` (`49 4A …`: ``TRU 0x4a is not a tensor element type.``, the text .NET
  adopts), `truncated-descriptor` (`4A 09 03 FF FF FF FF FE FF FF FF 00 03`, a third size two
  bytes short: rule 6), `truncated-before-the-rank` (`4A 09`: rule 1),
  `truncated-sizes-dimension-0-ragged` (`4A 09 02 FE FF FF FF`, truncated and not dimension 0),
  `rank-1-with-a-ragged-size` (`4A 09 01 FE FF FF FF`, the rank message). The 12 of kind `value`:
  `free-size-in-value`, `free-rank-in-value`, `offsets-truncated`, `nested-offsets-truncated`,
  `first-offset-not-zero`, `offsets-decrease`, `offset-above-the-largest`
  (`88 13 4A 04 02 01 00 00 00 FE FF FF FF 00 00 00 00 FF FF FF FF`:
  ``Offsets of dimension 1 reach 4294967295 at entry 1; an offset is at most 4294967294.``),
  `content-one-element-short`, `content-one-byte-long`, `head-outside-head-position`,
  `rows-product-overflow`, a `Ragged<Int32>[4294967293,4294967293,4294967293,~]` whose content is
  the one offset `0` (4 bytes), whose count at dimension 3 saturates:
  `88 17 4A 09 04 FD FF FF FF FD FF FF FF FD FF FF FF FE FF FF FF 00 00 00 00`,
  ``Ragged<Int32>[4294967293,4294967293,4294967293,~] needs 18446744073709551615 offsets for dimension 3; 1 fit in the rest of the content.``,
  and `content-bytes-overflow`, a `Ragged<Float64>[1,~,4294967293,4294967293]`
  with offsets `0 1` and 8 bytes after them, whose element bytes saturate:
  `88 23 4A 0D 04 01 00 00 00 FE FF FF FF FD FF FF FF FD FF FF FF 00 00 00 00 01 00 00 00` and eight
  zero bytes, ``Ragged<Float64>[1,~,4294967293,4294967293] with these offsets requires 18446744073709551615 content bytes; 16 follow the descriptor.``
  The allocation refusal (rule 2) has each library's own text and is tested in each library, not
  in the fixture.
* `raggedAccepts`, 11 entries `{name, declared, value, accepted, message}`, where `declared` is
  the hex of the declared TRU, `value` the hex of a complete TDU (a ragged value, or a tensor for
  `tensor-for-ragged`), and `message` the tail of the shape-check message from `is declared`
  (``is declared … and cannot hold ….``) or `null`, checked by every library; the message a
  library gives is its own start (``Property `Batch` ``) followed by that tail: `free-rank`, `free-rows`, `fixed-768`, `wrong-uniform-size`,
  `ragged-position-differs`, `rank-differs`, `element-differs`, `tensor-for-ragged`,
  `ragged-for-tensor`, `dynamic`, `null-for-nullable`.
* `raggedJson`, 20 entries told apart by `kind`, checked by .NET and TypeScript (Python and Go have
  no JSON form): `nested` (`declared`, `json`, `hex`): `nested-int32-two-rows`,
  `nested-empty-batch`, `nested-empty-row`, `nested-two-ragged`, `nested-tokens-by-2`; `read`
  (`json`, `hex`): `object-members-any-order`; `reject` (`declared`, `json`, `reason`, a sentence
  in prose that says why the text is refused, not any library's message, as in `jsonRejects`).
  `declared` is the hex of the declared TRU and `json` the text to read. The rejects: `object-offsets-missing`, `object-offsets-wrong-count`,
  `object-offsets-not-from-zero`, `object-offsets-decrease`, `object-offset-not-an-integer`
  (`1.5`), `object-offset-out-of-range` (`4294967295`), `object-rank-9`,
  `object-no-ragged-dimension`, `object-shape-ragged-dimension-0`, `nested-free-rank`,
  `nested-uniform-dimension-differs`, `object-dtype-differs`, `object-data-length`, and
  `nested-free-uniform-without-items` (`[[],[]]` for `Ragged<Float32>[*,~,*]`).
* `raggedCasting`, 10 entries `{name, declared, value, hex, message}`, checked by .NET and
  TypeScript only, on the sender and on the receiver. `declared` is the hex of the declared TRU.
  `value` is the value given, in plain JSON (nested lists of numbers, `null`), where an item may be
  a tagged value of the fixture's vocabulary: `{"tensor": {dtype, shape, data}}` for a tensor and
  `{"ragged": {dtype, shape, offsets, data}}` for a ragged value. `hex` is the ragged value an
  accepted entry becomes, `null` for a refused one. `message` is `null` for an accepted entry and otherwise the
  part every library writes alike: the reason of a rule 2r refusal or of the refusal of a ragged
  value for a list (the start of the message being each library's), and the tail of the
  shape-check message (``is declared … and cannot hold ….``) for a value the shape check refuses,
  as in `raggedAccepts`. A reason is checked as the end of the library's message, `: reason.`,
  and a shape-check tail, the message starting `is declared`, as the end of the whole message
  after its start. The entries: `list-of-lists`, `list-of-tensors` (`[*,~,2]` from tensors
  `[2,2]` and `[1,2]`), `nested-lists-two-ragged`, `free-uniform-from-the-first-item`
  (`[[],[[1,2,3]]]` for `Ragged<Int32>[*,~,*]`, becoming `[2,~,3]`), `list-of-lists-wrong-uniform`
  (`[[[1,2],[3,4]],[[5,6,7]]]` for `Ragged<Int32>[*,~,2]`:
  ``item [1,0] has 3 entries where dimension 2 is 2``), `row-not-a-list` (`[[1,2],3]` for
  `Ragged<Int32>[*,~]`: ``item [1] is not a list``), `null-item` (`[[1,2],null]` for
  `Ragged<Int32>[*,~]`: ``item [1] is null``), `free-uniform-without-items` (`[[],[]]` for
  `Ragged<Float32>[*,~,*]`: ``dimension 2 has no item to take its size from``),
  `tensor-not-converted` (a `Tensor<Int32>[2,3]` for `Ragged<Int32>[*,~]`:
  ``is declared Ragged<Int32>[*,~] and cannot hold Tensor<Int32>[2,3].``), and
  `ragged-for-list-of-lists` (a `Ragged<Int32>[2,~]` for a declared list of lists of `Int32`:
  ``a ragged value converts to no list``).

**Existing sections**, 26 entries. An entry whose value is ragged has the section's form with two
changes: `shape` writes a ragged dimension as `"~"`, and an optional member `offsets` (a list of
lists of integers, outermost first) holds the offsets. Where the section's `shape` is the shape of
the values tensor's region rather than of the value (`offset`, `size`, `whole` of `regions`,
`regionRejects`, `regionReads`, `regionWrites`, `leaseReads`, `leaseScripts`), `shape` stays the
value's shape, with `"~"`, and the region members address the values tensor, which a reader derives
from `shape` and `offsets`. In detail:

* `tensorLists` (items `{element, shape, dataHex}` gain `offsets`): `ragged-continuation` (two
  `[2,~]` values with different rows, continuation form) and `ragged-different-shapes` (`[2,~]`
  then `[3,~]`, complete form);
* `heads` (`{name, position, dtype, shape, byteLength, hex}` gains `offsets`; `byteLength` is the
  values tensor's element bytes): `ragged-float32-head` (the head of the call example, position
  `value`) and `ragged-head-property-modified` (position `propertyModified`);
* `headRejects` (`{name, hex, stateIndex, reason}`, `reason` the message): `ragged-head-in-list`
  (rule 4's message), `ragged-head-as-the-value-of-a-region-notification` (`stateIndex` 7, rule
  4's message: the head reader is called there with `allowRagged` false). Both are bytes a parser
  must refuse, which is what an entry of this section means; a complete ragged value as the
  `Value` of a region parses and is refused afterwards by the region reader, so those entries are
  in `regionReads` and `regionWrites` below;
* `regions`: `ragged-values-region` (`offsets`; `RaggedTensor.CopyRegion` and `AssignRegion` on the
  values tensor); `regionRejects`: `ragged-one-past-the-edge` (`offsets` `0 3 4`, `shape` `[2,~]`,
  `offset` `[3]`, `size` `[2]`, and `message` the `CopyRegion` form of "Region requests and
  notifications":
  ``Ragged<Int32>[2,~] with values Tensor<Int32>[4] has no region of size [2] at offset [3].``);
* `regionReads`, with an optional member `message`: `ragged-rows-read` (`offsets`, and `rows`
  `{first, count}`: the library's `GetRows` computes the run from `offsets` and must arrive at the
  entry's `offset` and `size`, then composes `request` and reads `reply`), and
  `ragged-value-as-a-region-that-was-read` (moved from `headRejects`: a reply to
  `GetPropertyRegion` on a `Ragged<Int32>[2,~]` property whose region `Value` is a complete
  ragged value; the reply parses, the region reader refuses it and fails the request with
  `ParseError` and ``The value of a region is a tensor, not Ragged<Int32>[2,~].``, and the entry
  has no `region`);
* `regionWrites`: `ragged-rows-write` (`offsets` and `rows`, as above, through `SetRows`, whose
  request carries `base`), and two entries with an optional member `message` and no `reply`,
  `after` or `notification`: `ragged-wrong-element-write`, a `Tensor<Float32>` region written to
  a `Ragged<Int32>[2,~]` property, with the optional member `patchDtype`, the element type of the
  region written where it is not the property's (the bytes of `patch` are of that type), refused
  with
  ``Property `Tokens` is Ragged<Int32>[2,~] with values Tensor<Int32>[4] and cannot take a region of Tensor<Float32>.``,
  and `ragged-value-as-a-written-region` (moved from `headRejects`: a `SetPropertyRegion` whose
  `Value` is a complete `Ragged<Int32>[2,~]`; the request parses, the node refuses it before the
  region is looked at, answers `ParseError` and changes nothing, with
  ``The value of a region is a tensor, not Ragged<Int32>[2,~].``);
* `notifications` (`{…, dtype, shape, data}` gains `offsets`): `whole-ragged-int32`, and
  `whole-ragged-all-rows-empty` (a `PropertyModified` of `[3,~]` with offsets `0 0 0 0` and no
  element: in a head position, read as the value it is). A region notification of a ragged property
  is byte for byte a tensor's, so the section has none;
* `reattach`: `ragged-delta` (a `RegionDelta` box of the values tensor);
* `leasedCalls` and `leasedReplies`: `ragged-leased` (the call above, and a result leased as 1),
  so they grow from 25 to 26 and from 8 to 9, through the value vocabulary below; their `heads`
  entries (`{leaseId, argument, member, returned, dtype, shape}`) gain `offsets`, and `shape` and
  `dtype` there are the ragged value's, with `"~"`;
* `leaseReads` (`offsets`): `ragged-values-read`;
* `leaseScripts` (each lease `{leaseId, dtype, shape}` gains `offsets`):
  `ragged-region-outside-the-values`, whose expected error is
  ``Lease 1 is Ragged<Float32>[2,~,1024] with values Tensor<Float32>[4000,1024] and has no region of size [1,2048] at offset [0,0].``;
* `leaseChoices` (`{limits, byteLengths, leased}` gains `offsetBytes`, the offset bytes of each
  item, 0 for a tensor, and an optional `refused`, `true` when sender rule 6 refuses the message;
  `byteLengths` of a ragged item is its element bytes, and rules 1 to 3 use `byteLengths` plus
  `offsetBytes`, "Leases"): `ragged-offsets-count` (a ragged argument whose offsets are counted
  inline after it is leased), `ragged-offsets-alone-too-large` (one ragged argument whose offsets
  are above half the packet limit: refused), `ragged-all-leased-offsets-pass-half` (two ragged
  arguments, each of whose offsets fit, leased both, whose offsets together pass half the packet
  limit: refused), and `ragged-no-elements-stays-inline` (a ragged argument with no elements,
  `byteLengths` 0, whose `offsetBytes` are above `InlineTensorLimit` and within half the packet
  limit: not leased, not refused);
* `journalScripts`: `ragged-history` (a whole ragged value, two regions of its values tensor, a
  discard that folds a region into the base, and a whole value with new offsets);
* `quantizedRejects`: `values-ragged` (kind `record`, a `Values` of `Ragged<Int8>[2,~]`,
  ``QuantizedTensor `Values` must be a tensor of a quantized element type, not Ragged<Int8>[2,~].``),
  so the section grows from 24 to 25.

The tagged value vocabulary of the fixture, which K's sections, `heads`, `reattach` and the journal
sections share (`{"tensor": {dtype, shape, data}}`, `{"head": {dtype, shape}}`,
`{"lease": n, "head": {…}}`), gains `{"ragged": {dtype, shape, offsets, data}}` for a whole ragged
value and `offsets` in a `head` for a ragged head, `{"head": {dtype, shape, offsets}}` and
`{"lease": n, "head": {dtype, shape, offsets}}`. It is used, explicitly:

* in `leasedCalls`, `leasedReplies` and `heads`, for arguments, results and property values;
* in `reattach`, for the property values of a reply (`ragged-delta`'s property is a
  `{"ragged": …}` or a `{"head": {…, offsets}}`); the boxes of `Regions` stay `{offset, dtype,
  shape, data}`, regions of the values tensor;
* in `journalScripts`, where a `whole` step's value is `{"ragged": …}`, a `region` step's `whole`
  (the live value after the change, `{dtype, shape, data}` for a tensor) gains `offsets` for a
  ragged value, and `retained` and `states` hold `{"ragged": …}` where they hold `{"tensor": …}`
  for a tensor; a `region` value stays `{"region": {offset, dtype, shape, data}}` over the values
  tensor.

Each library's lease-test, reattach and journal readers and describers take them.

**Who checks what.** Every library checks every new section except `raggedJson`, the `json` member
of `ragged` and `raggedCasting` (.NET and TypeScript only: Python and Go have no JSON form and no
casting), so Python and Go check `raggedDescriptors`, `ragged` (without `json`), `raggedRejects`
and `raggedAccepts`. Of the existing sections, each library checks the new entries of the sections it checks
today: Python has no reattach and no journal, so `reattach` and `journalScripts` stay with .NET and
TypeScript; Go has no reattach and no journal either.

**Readers.** The new members are optional, so an entry without them reads as before; a reader
that meets `offsets` builds the ragged value or head, and the region members then address its
values tensor. In TypeScript, .NET and Python the readers are untyped (`JSON.parse`, `JsonElement`,
`dict`) and only the code that builds a value changes, though .NET's `GetInt32` on a shape entry
now meets `"~"`. Go decodes the fixture into typed structs (`data/tensor_fixture_test.go`,
`data/lease_fixture_test.go`, `ep/tensor_test.go` and the quantized tests): a `Shape []int` field
cannot decode `"~"`, which would fail the whole file, so the shape fields take a fixture shape type
whose `UnmarshalJSON` reads a number, `null` and `"~"`, and the structs of the touched sections
gain `Offsets [][]uint32` (`json:"offsets"`), `Rows`, `OffsetBytes`, `Refused` and `Message` where
the section has them. In all, the members the existing sections gain are `offsets`, `rows`
(`regionReads`, `regionWrites`), `message` (`regionReads`, `regionWrites`), `patchDtype`
(`regionWrites`), and `offsetBytes` and `refused` (`leaseChoices`).

**Test constants that change.** The element count stays 15. These counts are written in tests and
change with the file:

* esiur-python `tests/test_tensor_fixture.py`: the total, `== 1019`, becomes 1146;
* esiur-go `data/tensor_fixture_test.go`: `len(f.Regions) != 69` becomes 70 (descriptors 44,
  tensors 70 and rejects 33 do not change);
* esiur-go `ep/tensor_test.go`: `len(fixture.Notifications) != 37` becomes 39;
* esiur-dotnet `Tests/Unit/TensorConformanceFixtureTests.cs`: `Fixture_IsTheOneThisTestWasWrittenFor`
  lists the section names it requires; the six new sections join the list.

Any other count found in a test when the change is made is corrected with these.

**Live exchange.** A function on each side that takes a `Ragged<Int32>[*,~]` batch of token ids
and returns `Ragged<Float32>[*,~,4]` with each token's id in all four places, called with an empty
batch, a batch with an empty row, and a batch above `InlineTensorLimit`, so both lease positions
are exercised; a ragged property read whole, loaded from a head and updated by a region of its
values tensor while loading. Between esiur-ts and .NET in both directions (`interop/tensor.test.ts`,
`interop/server.test.ts`), and between esiur-ts and Python and Go in both directions through their
interop tests. In Python, the conversions are checked against the `ragged` vectors: `from_rows`
and `rows`, `to_padded` and `from_padded` on both sides, and `torch.nested` where torch is
installed (the test is skipped otherwise).

## Documents changed with C

In `esiur-dotnet/docs/` and `esiur-ts/docs/` alike, after the owner answers decision 1. Each item
names the text this design makes false or incomplete:

* `tensor-type.md`:
  * "Non-goals that each need their own design" refers to this document for ragged shapes; "Type
    descriptor" names `Ragged = 0x4A`; "Inside other values" states the ragged reading; "Casting"
    gains rule 2r, the refusal of a tensor for a ragged declaration and of a ragged value for a
    list; "JSON" refers to this document's form; "Limits" names the ragged byte size and the head
    with offsets; "Conformance": the entry count.
  * "Region updates", "Semantics": "`Value` has the property's element type and rank" holds for a
    tensor property; for a ragged property `Value` has the rank of the values tensor, and a ragged
    `Value` is refused ("Heads").
  * "Node side": `ModifiedRegion` "works on a `Tensor<T>` and on a rectangular array", and on a
    `RaggedTensor<T>`, in values-tensor coordinates, with the ragged messages.
  * "Readable regions": a region is retained when the buffer's whole value "is a tensor of the
    region's element type" and contains it, or a ragged value whose values tensor is and does; a
    discarded region is written into the base's values tensor.
  * "Copies": `ResourceJournalBuffer` copies a ragged value (offsets and elements) as it copies a
    tensor.
  * "Retention": the byte bound counts a ragged value's content bytes.
  * "Reading", "Following changes": a region is written into the values tensor of a ragged copy.
  * "Composing once": a property notification whose value is a ragged value or a ragged head uses
    the shared packet; "a tensor contains nothing relative to a connection" holds for a ragged
    value.
  * "Stores": `IRegionStore.ModifyRegion`'s `whole` is "a tensor or a rectangular array", or a
    ragged value; "Stored form" names `RaggedTensor.Compose` and `Parse` and the refusal text;
    "EntityStore": `RaggedTensorConverter<T>`, `RaggedTensorComparer<T>` and `UseEsiurTensors()`
    covering `RaggedTensor<T>`; "MongoDBStore": the subtype `0x80` is shared and the descriptor
    byte tells a ragged value from a tensor.
  * "Schema and command line": the LLM schema writes `{"dtype","shape"}` with `null` for a ragged
    dimension, and `describe` prints `Ragged<…>[…]`.
  * "Mapping": "`TensorShape` takes `-1` for a free dimension" gains `TensorShapeAttribute.Ragged`
    (`int.MinValue`), which is no longer a free size, and is an error on a `Tensor<T>` member.
* The doc comment of `TensorShapeAttribute` (.NET, `Resource/Attributes/TensorShapeAttribute.cs`):
  "a negative value is a free dimension" excepts `int.MinValue`, the ragged marker, a behaviour
  change (".NET").
* `tensor-large.md`:
  * "Head": a ragged head (descriptor and offsets) is valid in the first three property positions
    and not as the `Value` of `PropertyRegionModified`, which stays a tensor or a tensor head.
  * "Request: `GetPropertyRegion`": on a ragged property `Offset` and `Size` address the values
    tensor, with the ragged messages; a ragged `Value` is refused.
  * "Node: head or inline": a ragged head counts its offsets, a ragged value with no elements is
    never a head; rule 2 can end with a reply that still does not fit, which fails ("Limits").
  * "With heads a property is never unfit" gains the exception of a ragged head whose offsets do
    not fit.
  * "Proxy: three states": `Unloaded` holds the head with its offsets; the buffer of `Loading` has
    the values tensor's shape; a received head is checked against the declaration before
    `MaximumTensorSize`; the offsets counter of a ragged property, beside the load number.
  * "Client": `GetTensorHead` returns a head whose `Ragged` gives the offsets, which is how
    `GetRows` reads them on an `Unloaded` property; `GetRows` and `SetRows` are listed beside
    `GetRegion` and `LoadTensor`.
* `tensor-arguments.md`:
  * "Where a head is valid" admits ragged heads in positions 1 to 3 and 5 to 8, and says a ragged
    head is not valid in position 4.
  * `GetLeaseRegion` addresses the values tensor of a ragged lease, with the ragged message.
  * "Sender: head or inline": rule 2 counts the offsets of a leased ragged value as inline and ends
    at rule 6 when nothing is left to lease; rule 6 is added ("Leases").
  * "Node", step 3, and "Caller", step 4: the head check (`DescribeHeadMismatch` in every library)
    takes a ragged declaration and a ragged head, and "what the library can hold" covers the .NET
    bound on the values tensor and each offset list.
  * "Limits and memory bounds": the acceptance bounds count element bytes; `MaximumLeasedBytes`
    and the process bound count a ragged result lease's content length.
  * the `leasedCalls` and `leasedReplies` counts; the handle types (`RaggedLease<T>`,
    `*ep.RaggedLease[E]`).
  * "Conformance": `leaseChoices` is no longer only "rules 1-3 of 'Sender: head or inline'": it
    gains `offsetBytes` and `refused`, and rule 6.
* `tensor-region-writes.md`: `SetPropertyRegion` on a ragged property writes a region of its
  values tensor; a ragged `Value` is answered `ParseError`; the two ragged messages; `SetRows`, and
  that a run computed from offsets is written with `baseAge`.
* `tensor-reattach.md`:
  * "Node", rule 4 ("the value is a tensor") and rule 5 ("a value that is no tensor") include a
    ragged value, whose boxes are boxes of its values tensor; "more than half of the tensor" is the
    values tensor for a ragged value.
  * "Proxy", rule 1 ("its copy is not a tensor every box fits into") reads the values tensor of a
    ragged copy.
  * "Request" ("A proxy lists every property whose copy is a tensor, or the head of one") includes
    a property whose copy is a ragged value or a ragged head.
* `tensor-chunked-storage.md`: manifest version 2 for a ragged value, its `offsets` and `null` in
  `shape`; `TensorChunkThreshold` compares the content length; `Fetch` derives the values tensor's
  shape from the offsets.
* `tensor-quantized.md`: rule 1 of "Validation" names a ragged `Values` by its descriptor and no
  longer says that only code can produce a value that is not a tensor; the `quantizedRejects`
  count (25) and the entry count under "Conformance"; under the TRU, the table of well-known
  definitions keeps `0xFFFFFFFFFFFFFF02`–`…FF` reserved for F only (its row says "C and F" today),
  and the "Reserved identifiers" row it asks `protocol-compatibility.md` for says "(F)".
* `network-cache-interceptor.md`, "Tensor properties": ragged properties are cached by the same
  rules.
* `protocol-compatibility.md`: "Baseline", "Reserved identifiers" and "Where each library stands",
  as "Compatibility" lists; in "Reserved identifiers" the row "TypeDef ids
  `0xFFFFFFFFFFFFFF02`–`…FF` | Well-known definitions (C, F)" says "(F)".
* `ml-roadmap.md`: C's status, decision 1 for ragged values, the reserved-identifier table.
* `esiur-ts/docs/dotnet-parity-matrix.md`: rows for ragged values, ragged heads and leases,
  ragged regions, the JSON form, and the Python conversions; the entry count.
* The "Unreleased" section of each library's `CHANGELOG.md`.

If the owner chooses the record, the list is that of B for a second well-known definition instead:
`protocol-compatibility.md` ("Baseline", the id `0x…FF02` leaves "Reserved identifiers"),
`tensor-quantized.md` (the table of well-known definitions), and the counts.

## Open questions

1. **Appending to a row.** A KV cache that grows one token per step, or a stream of tokens per
   sequence, changes the offsets with every step, and every step is a whole value. A region form
   that appends to rows would carry new offsets for a range of rows and the elements that move, and
   needs a `Base` rule over offsets as well as elements. It is left out until a contract needs it;
   such a cache is a resource with one tensor property per sequence today.
2. **Offsets that do not fit.** A ragged head carries its offsets, so a value of more than about a
   million rows cannot be sent with the default limits, and a resource that holds one as a property
   cannot be attached (decision 6). If that matters, the offsets can become a second component that
   region requests address, which changes both region requests and removes both costs. The place
   is reserved since 2026-12-10 (`protocol-compatibility.md`, "Reserved identifiers"): the item
   after `Size` of both region requests is `Component`, and a ragged head that carries no offset
   list is the head whose offsets are loaded. Both can be added to a released version 2 under a
   feature number, so the question stays open without holding the freeze.
3. **A dense tensor for a ragged declaration.** Converting `Tensor<Int32>[B, L]` to `[B, ~]` with
   equal rows is cheap and convenient for a caller with a full batch, and it hides a cost (a copy of
   the offsets, a value whose declaration says something else). Refused for now; adding the rule
   later accepts more and refuses nothing.
4. **.NET jagged arrays.** `T[][]` is a list of lists today and stays one as a type. Declaring it as
   `Ragged<E>[*,~]`, as `T[,]` is declared a tensor, would change the signature of every existing
   contract that uses one.
5. **The padding side.** `from_padded` defaults to right padding, the form of training batches.
   Batched generation pads on the left; whether the default should follow the tokenizer's
   `padding_side` when a tokenizer output is passed is left to experience with the helper.
