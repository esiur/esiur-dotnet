# Three changes before the freeze

Status: implemented in all four libraries, not committed. esiur-ts produced the fixture (1197
entries then, 1200 since `review-follow-ups.md`); `tensor-arguments.md` and `tensor-quantized.md` are the design of record.
Three things here turned out different in the implementation, and the two design documents have
them as built: the fixture change is wider than "What changes" of section 2 says
(`quantizedRejects`, the `wellKnown` definition and the two `QuantizedTensor` entries of
`leasedCalls` and `leasedReplies` are generated again too, and the lease sections gain the value
kind `uint32List`); of the three rows of "Deferred", two went and the E8M0 row was rewritten,
since E8M0 is still deferred as an element; and section 3 does not say what a relay writes for a
field it noted, which is now the bytes it arrived in. The owner accepted all eight decisions as
recommended on 2026-12-10. Changes to `tensor-arguments.md` (K) and
`tensor-quantized.md` (B), found by a review of the version 2 additions on 2026-12-10. Each is cheap
while the wire is open and a new definition, a new id or a behaviour change between peers after
4.0.0.

## Decisions for the owner

Leases:

1. **A lease is a snapshot.** The bytes read through a lease are those the tensor had when it was
   leased. This becomes a rule of the protocol, not advice to the owner. Recommended.
2. **Result leases copy by default.** `LeaseCopies` gets three values, `None`, `Results` and `All`,
   and `Results` is the default. Argument leases stay by reference. A node whose functions return
   tensors nobody else holds sets `None`. Recommended; reverses decision 7 of K for results.
3. **A lease that returns to its owner is not changed** (open question 2 of K). State that changes
   belongs in a resource property, which has ages, regions and permissions. Recommended.
4. **No lifetime cap now.** With 1 and 2 a long-lived lease exposes nothing new, and a cap is a
   local setting that can be added at any time. If 2 is refused, a cap is needed in 4.0.0 instead
   ("If copies are refused").

`QuantizedTensor`:

5. **`Blocks` replaces `Axis` and `BlockSize`**: one block size per dimension. It covers the three
   forms of today and two-dimensional blocks with one rule. Six fields instead of seven.
   Recommended.
6. **`Scale` may be `Float16`, `BFloat16`, `Float32` or `Float64`**, and is declared `Dynamic` as
   `Values` and `ZeroPoint` are. Recommended; reverses decision 8 of B.
7. **Integer fields are judged by their wire type, then by value** (rule 0). An integer of any
   width passes, a float does not, and the refusal of a value that is not an integer has one text
   in every library. Recommended; narrows the rule committed on 2026-12-09.
8. **The id stays `0xFFFFFFFFFFFFFF01`.** No tag of esiur-dotnet contains the record, so no
   released .NET peer has the old definition; the other three repositories were not checked.

Not in this document: the other findings of the review (the positional tail of a call request, a
cancel without a deadline, slow argument loads, ragged offsets in a head, nested validation, the
extension space). None of them needs a decision before these three.

## 1. Leases

### What is wrong

Three decisions of K lean on each other, and one of them does not hold.

* Decision 3: no manager sees a lease read. Holding the id is the permission.
* Decision 7: a lease serves the owner's tensor by reference, and "the owner must not change" it.
* Decision 8: a result lease outlives its call. Each read starts its idle deadline again
  (`EpConnectionLeases.cs`, `Touch`), so a holder that reads one element inside every
  `LeaseIdleTimeout` keeps it for the life of the connection.

Decision 3 is sound for a value the node chose to give: the holder could have loaded all of it at
once. It is not sound for a window onto something that changes. Open question 1 names the case: a
.NET function that returns a property's own tensor. Region writes change that tensor in place. The
lease is then a view of the property that follows its changes, needs only `Execute` on one
function, is seen by no manager, survives a permission that is taken away, and lasts as long as the
holder trickles reads. The same change also tears a load that is in progress, and nothing detects
it: a lease has one revision, and its `Age` is always 0.

Open question 2 is the same hole from the other side. A node that gets its own lease back may
change the tensor in place, and the design leaves open whether that is allowed.

### The change

**Rule.** A lease is a snapshot: every read of it, at any time until it ends, gives the bytes the
tensor had when the lease was registered. `Age` 0 already says so on the wire. No byte changes.

**How a library keeps the rule.**

| `LeaseCopies` | Argument leases | Result leases |
|---|---|---|
| `None` | by reference | by reference |
| `Results` (default) | by reference | copied when the lease is registered |
| `All` | copied | copied |

* An argument lease stays by reference. The tensor is the caller's own, the caller chose to send
  it, and the lease ends with the call. A caller that changes an argument while its call runs gives
  the node torn bytes of its own data, as it does today.
* A result lease is copied once, where `LeaseCopies` copies today, before any table changes. A
  tensor the library already had to convert to send (a .NET rectangular array, a strided NumPy
  array) is not copied twice: the conversion is the copy, as now.
* A forwarding lease holds no elements and is not affected.
* `None` is a statement by the operator: no function on this server returns a tensor that anything
  else can change. It is the setting for a serving node that returns fresh outputs.
* The copy counts against `MaximumLeasedBytes` and the process bound as the reference does today.
  What grows is the peak: the function's tensor and the copy both exist until the function's
  tensor is collected.

**Return to owner.** A node that receives its own lease back gets the leased tensor and must not
change it. A function that wants a changed tensor returns a new one, which is a new lease. This
closes open question 2 on the side of "forbid". A KV cache that is passed back unchanged (a shared
prefix) is what return to owner serves. A KV cache that is appended to is mutable shared state,
and Esiur has a form for that: a tensor property, with region writes, ages, `RevisionConflict` and
the managers.

**Lifetime.** Unchanged. With a snapshot, a holder that keeps a lease for an hour has what it was
given an hour ago, and the memory it pins is bounded by `MaximumLeasedBytes` as before.

### Cost

One copy per leased result, at memory speed, of bytes that then cross a link. Only tensors above
the inline limits are leased, so the copy is never made for a small result. It has not been
measured. The number belongs in `tensor-arguments.md` with the change, and it is what `None` is
judged against.

### Alternatives

* **Keep by reference, copy only what is reachable from a resource.** It cannot be found cheaply
  (open question 1). Comparing the result with the property values of the resource the function
  was called on is cheap and catches the named case, and misses static calls, other resources and
  tensors held in fields. A rule that decision 3 depends on should not be best effort.
* **Keep by reference, add `ActionType.ReadLease`.** A manager evaluation per chunk in four
  libraries, refused in decision 3, and it does nothing for torn reads.
* **Keep by reference, mark functions that give their tensor away.** The right refinement of
  `None`, per function instead of per server. It is an API in four libraries and no wire, so it
  can follow.

### If copies are refused

Then leases stay views, and the bound on what a view exposes has to be time. `LeaseMaximumLifetime`,
a local setting of the owner, default 10 minutes: a result lease ends that long after it was
registered or after the last call that named it as a return to owner, whatever its reads. Reads
alone no longer keep it alive; a call does, and a call is seen by the managers. It ends with
`LeaseEnded` and `Timeout`, so this too changes no byte, but a holder of a long-lived handle then
sees it end, which is a behaviour all four libraries should have from 4.0.0.

### What changes

* `tensor-arguments.md`: decision 7, "Concepts" (the snapshot rule), "Owner: serving a lease"
  (`LeaseCopies`), "Limits" (the setting), the last row of "Failure" (a changed result tensor no
  longer tears), open questions 1 and 2 closed, 7 unchanged.
* Four libraries: the setting and its default. .NET copies in `RegisterOwnedLeases` today, for
  both kinds of lease; the other three were not read for this document.
* Tests, in each library: a function returns a property's own tensor, the property is written
  while the caller loads, and the caller reads the old bytes.
* Fixture: nothing.

## 2. The fields of `QuantizedTensor`

### What is wrong

A well-known definition is frozen at 4.0.0: "a later form is a new definition with a new id, never
a changed one". `tensor-quantized.md` already lists what this one cannot hold.

| Form | Today | Source |
|---|---|---|
| Two-dimensional blocks (block-wise FP8 weights, `[128, 128]`) | each scale repeated 128 times along one axis: scales at 1/32 of the value bytes instead of 1/4096 | decision 3, open question 7 |
| `Float64` scales (PyTorch) | narrowed to `Float32`; `from_torch` reports the loss and `strict=True` refuses | decision 8, open question 3 |
| `Float16` and `BFloat16` scales (ONNX) | widened exactly, the type lost; `onnx_parameters()` takes `scale_dtype` to give it back | decision 8 |

The first is a certain second record, by the design's own words for the narrower choice it
refused. Each later record is a new id, a feature number, a class in four libraries and a
conversion between records.

### The change

Kind `Record`, name `Esiur.QuantizedTensor`, id `0xFFFFFFFFFFFFFF01`. Fields in this order:

| # | Field | Declared | Meaning |
|---|---|---|---|
| 0 | `Blocks` | `TypedList<UInt32>?` | One item per dimension of the logical shape: the elements one scale covers along that dimension, or 0 when one scale covers all of it. `Null` when the scale is per tensor. |
| 1 | `Packing` | `UInt8` | as today |
| 2 | `Scale` | `Dynamic` | A tensor of `Float16`, `BFloat16`, `Float32` or `Float64`. |
| 3 | `Values` | `Dynamic` | as today |
| 4 | `Width` | `UInt32` | as today |
| 5 | `ZeroPoint` | `Dynamic` | as today |

`Blocks` has the form of the `Offset` and `Size` of a region request.

**The shape of `Scale`** is one rule. Take the logical shape `D` and drop every dimension whose
block is 0. Each dimension `d` that is left has the size `ceil(D[d] / Blocks[d])`.

| Form | `Blocks` for values `[4, 6]` | `Scale` | Before |
|---|---|---|---|
| Per tensor | `Null` | rank 0 | `Axis` `Null`, `BlockSize` 0 |
| Per axis 0 | `[1, 0]` | `[4]` | `Axis` 0, `BlockSize` 0 |
| Blocked by 4 along axis 1 | `[1, 4]` | `[4, 2]` | `Axis` 1, `BlockSize` 4 |
| Blocks of 2 by 3 | `[2, 3]` | `[2, 2]` | not possible |

The three scale shapes of today are unchanged, so the tensors a sender builds for them are the same
bytes. A list of zeros means what `Null` means; a writer sends `Null`.

**Dequantization.** `j` is `i` without the dimensions whose block is 0, and with
`floor(i[d] / Blocks[d])` in each of the others. The formula and its order of evaluation stay: the
scale is widened to binary64, which is exact for all four elements, and the product is rounded once
to `Float32`.

**Validation.** Rules 1, 2 and 5 stay. Rules 3 and 4 become:

3. `Scale` is not `Null` and is a tensor of `Float16`, `BFloat16`, `Float32` or `Float64`. `Blocks`
   is `Null` or has one item per dimension of the logical shape:
   ``QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64, not Tensor<Int8>[2].``
   ``QuantizedTensor `Blocks` has 3 items and the values have rank 2.``
4. `Scale` has the shape of the rule above:
   ``QuantizedTensor `Scale` is Tensor<Float32>[4,1]; blocks [1,4] of [4,6] need [4,2].``

Three cases with special messages become one. For an unknown packing code the reduced check keeps
rule 3 and skips rule 4, as it skips the scale shape today.

**What it does not add.** E8M0 scales need the element `0x1C` first; a new element is sent only to
a peer that lists its feature, and such a peer accepts it in `Scale`, so it is no longer a new
record. NVFP4 keeps its second scale out: folded into a `Float64` scale it is exact (4 significant
bits times 24), at eight bytes a block. A record with a second scale stays deferred.

### Alternatives

* **Leave the record out of 4.0.0** and ship the FP8 elements alone. Nothing wrong is frozen, and
  every application declares its own record meanwhile, which is the cost decision 1 of B was made
  to avoid.
* **Keep seven fields and add a second block size.** Open question 7 as written. It closes one gap
  with a field and a fourth case in rule 4; three or more blocked dimensions are the next record.
* **Ship as it is.** Exact for everything but `Float64` scales, at up to 128 times the scale bytes
  for 2-D blocks, and a second record later.

### What changes

* `tensor-quantized.md`: decisions 3 and 8, "`QuantizedTensor`", "Validation", "Bytes",
  "Deferred" (three rows go), open questions 3 and 7 closed, 6 shortened.
* Four libraries: the definition, the record class, `Validate`, `Dequantize`. The fixed
  `TypeDefInfo` bytes and the signature are generated again.
* Python: `from_onnx`, `onnx_parameters`, `from_torch`. `scale_dtype` and the `Float64` report of
  `strict` go, since a scale keeps its type. `onnx_parameters` refuses a record ONNX cannot
  state, such as two-dimensional blocks.
* Fixture: the sections `quantized` and `quantizedFields` are generated again; the entry count
  changes.
* `protocol-compatibility.md`: no text names the fields; nothing changes.

## 3. Rule 0: integer fields

### What is wrong

Rule 0 goes by value: `Float32` 4.0, a decimal 4 and `Int8` 4 are all a `BlockSize` of 4
(`QuantizedTensor.cs`, `IntegerOf`). The rule was written that way for one reason: esiur-ts decodes
`Float32` 4 and `Int8` 4 to the same `number`, and the other three follow it.

Two costs. A sender that writes these fields as floats works against every library today, so after
4.0.0 no library can refuse it: the leniency is wire. And the refusal of a value that is not an
integer names it "by its library's text, which is not the same everywhere", so one malformed record
gives four messages.

Reading an integer at any width is the rule of the protocol and stays.

### The change

0. `Packing` and `Width` hold integers, and `Blocks` is `Null` or a list of integers, checked in
   that order. A field passes when it was sent as an integer type (`Int8` to `UInt64`, `Int128`,
   `UInt128`, or for `Blocks` a typed list of one of them) and its value is in range. A float, a
   decimal, a `Bool`, a string, any other value, and `Null` outside `Blocks`, do not.
   ``QuantizedTensor `Packing` must be an integer from 0 to 255, not 300.``
   ``QuantizedTensor `Packing` must be an integer from 0 to 255.``
   ``QuantizedTensor `Blocks` must be null or a list of integers from 0 to 4294967295.``

The first message is for an integer out of range, written in decimal as today. The second, with no
tail, is for everything else, so every library says the same and the fixture can pin it.

**esiur-ts.** The record parser has to tell an integer TDU from a float. For a well-known record
it notes, per record, the integer fields that arrived as something else; `Validate` reads the
note. .NET and Go already keep the wire fields (`tensor-quantized.md`, rule 0). Python should tell
`int` from `float` by type, which was not checked in its parser; `bool` is an `int` there and is
refused by name. A record built in code is judged by value, since a
TypeScript `number` has no type to judge.

Rule 1 has the same loose text for a `Values` that is not a tensor. The same cure applies: the
message without its tail.

### Alternatives

* **Keep the rule and pin the text.** Only the second message changes. It fixes the four messages
  and keeps floats as a wire form.
* **Refuse in the parser.** A well-known record with a float in an integer field becomes a parse
  error. It breaks "the parser never validates", and a parse error in a notification is dropped
  where a validation error is reported.

### What changes

* `tensor-quantized.md`: rule 0 and the sentence on other values in rule 1.
* Four libraries: the rule; in esiur-ts the note in the record parser.
* Fixture: `quantizedFields` gains the float and decimal refusals and the pinned second message.

## Order

2 and 3 touch the same code and the same fixture sections and are one change. 1 is independent and
small. All three land before 4.0.0 is tagged; the wire is open until then.
