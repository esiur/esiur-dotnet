# The other findings of the review

Status: implemented in all four libraries. The owner accepted all seven
recommendations on 2026-12-10. Item 2 was brought forward from step 2 of I at the owner's request
(`call-deadline.md`, "Cancel"). The seven findings of the review of 2026-12-10 that
`pre-freeze-changes.md` left out. For each: what is wrong, whether it has to be settled before
4.0.0, and what is recommended. Looked at again, three of the seven need no change, and only two
need anything before the freeze.

## Decisions for the owner

| # | Finding | Before 4.0.0? | Recommended |
|---|---|---|---|
| 1 | Call options are a positional tail | only if it changes | Keep the tail. No change. |
| 2 | No cancel without a deadline | no | `TerminateExecution` ends any call in progress; exception code 51 `Cancelled`. With step 2 of I. |
| 3 | Slow argument loads | no | A process bound on argument loads, on by default. |
| 4 | Ragged heads carry all their offsets | reserve only | Reserve the item after `Size` of both region requests as `Component`. No code. |
| 5 | A nested `QuantizedTensor` is not checked | yes | Check on receipt at any depth. |
| 6 | The extension space is tight | no | No change. The rejections that keep it free are pinned. |
| 7 | Unpinned behaviour | yes, small | State two behaviours and test one; declare the third open on purpose. |

1. **Keep the positional tail of a call request.** This takes back what the review said.
2. **A caller can cancel a call that has no deadline**, with the request that already ends a
   stream.
3. **`WarehouseConfiguration.MaximumArgumentLoad`**, 1 GiB by default, and the same default for
   the process bound on result leases, which is unset today.
4. **`Component` is reserved** in `GetPropertyRegion` and `GetLeaseRegion`, and a ragged head
   without offsets is reserved as a form.
5. **A well-known record is validated wherever it is decoded**, on receipt.
6. **Nothing is defined for element bit 7 now.**
7. **An empty region and a `LeaseEnded` from a holder are stated; the order of two errors of one
   broken request stays free.**

Not here: the FP8 overflow default (open question 4 of `tensor-quantized.md`), which is wire
behaviour after 4.0.0 and was decided with B; and the smaller notes of the review (a floor on the
chunk size, the size `0xFFFFFFFE` in a dense descriptor, rows of no elements).

## 1. The tail of a call request

A call request ends `Arguments`, `Leases`, `Deadline`. `Leases` is always present, `Null` when
there is no head. `Deadline` is left out when there is none. Step 2 of I plans a priority, which
would be a fourth item, and a call with a priority and no deadline then carries a `Null` for the
deadline. The review proposed one trailing map of options in place of the tail.

On a second look the tail is right.

* It is the rule of the whole protocol: items are appended, `Null` means absent, a reader ignores
  what it does not know (`protocol-compatibility.md`, "What a sender may do"). A map in this one
  place is a second rule.
* The cost of the tail is one byte for each absent option before the last one sent. A map costs
  more than that for a single option.
* The one thing a map does better is let a relay pass on options it does not know. A relay must
  not do that blindly anyway: a deadline is recomputed at every hop, and the next option may be
  too.
* A map changes the deadline bytes that four libraries and 20 fixture entries now have.

**Recommended: no change.** One sentence is added to "Call requests" of `tensor-arguments.md`:
every item after `Leases` is optional, `Null` is read as absent, and a relay sends on only the
items it knows.

## 2. Cancel without a deadline

### What is wrong

A caller that gives up tells the node only by accident: if the call had leased arguments, their
`LeaseEnded` stops a node that is still loading. A node that is running the function is told
nothing, unless the call had a deadline. `TerminateExecution` on a call that is not a stream is
answered `NotAllowed` (`call-deadline.md`, "Non-goals").

Most of the parts exist. `TerminateExecution` (`0x1D`) names a call by its callback id. Since
`call-deadline.md` every library can signal a function and answer its call once. What is missing
is the table: .NET registers only a stream under its callback id (`RegisterInvocation`), so a
call that is not a stream is "not active" to the request. The change registers every call while
it waits, loads or runs. The other three libraries were not read for this.

### The change

* **Wire.** No new request. `TerminateExecution` is accepted for any call in progress on the
  connection. A new exception code, 51 `Cancelled`, Management: "The call was cancelled."
* **Node.** The call is ended as its deadline ends it (`call-deadline.md`, "Node", steps 3 to 5),
  with `Cancelled` in place of `DeadlineExceeded`: answered once, argument reads stopped, the
  function signalled, a later result dropped. A call still waiting for admission or loading is
  not run. Then the `TerminateExecution` itself is answered `Completed`. The managers are asked
  for `ActionType.TerminateExecution` as they are for a stream.
* **Caller.** Cancelling a call (.NET a `CancellationToken` in `EpCallOptions`, TypeScript an
  `AbortSignal`, Python cancelling the task, Go a cancelled `ctx`) fails it locally at once, ends
  its argument leases as giving up does, and sends `TerminateExecution`. The caller does not wait
  for either answer.
* **A stream** keeps its ending: `Completed` for the stream, as today.

### Status

Implemented in all four libraries: `TerminateExecution` for any call at the node, exception code
51, and at the caller `EpCallOptions.signal` (TypeScript), `EpCallOptions.CancellationToken`
(.NET), cancelling the task (Python) and a cancelled `ctx` (Go). `call-deadline.md`, "Cancel",
describes both sides, lists the decisions the TypeScript port made that this section left open,
and says where the other ports differ.

### Before 4.0.0?

No. An older node answers `NotAllowed`, which the caller, having given up, ignores. An unknown
exception code is kept as its number. It needs no feature number and can land with step 2 of I,
whose queue is where a cancelled call saves the most.

## 3. Slow argument loads

### What is wrong

A node bounds leased arguments per connection: `MaximumArgumentLoad`, 256 MiB. The destination of
a load is allocated when the load starts. `LeaseStallTimeout` (30 s) is counted per read, not per
load. So an authorized peer sends a head of a few bytes and serves one chunk every 29 seconds, and
the node holds 256 MiB for hours. With many connections it holds that many times 256 MiB: no bound
covers the process. The process bound that exists, `WarehouseConfiguration.MaximumLeasedBytes`,
counts result leases only, and is unset by default.

A floor on the rate of a load does not cure it. A peer at any honest rate holds the same memory by
calling again, and a floor high enough to matter refuses slow links.

### The change

* `WarehouseConfiguration.MaximumArgumentLoad`: the leased arguments being loaded or held by calls
  in progress, all connections. A call that fits its connection's bound and not the process's
  waits for admission, first come first served, and is answered `Timeout` after
  `LeaseStallTimeout`, as it is for the connection's bound today.
* Its default is 1 GiB, four connections' worth. The same default for
  `WarehouseConfiguration.MaximumLeasedBytes`: a bound that is unset by default bounds nothing for
  whoever does not read this document.
* No rate floor.

Local settings, no wire, any time. The conformance text of `tensor-arguments.md` ("Limits") gains
the process bound as something every library has.

## 4. The offsets of a ragged head

### What is wrong

A ragged head carries every offset. Above about a million rows with the default limits the value
cannot be sent, and a resource that holds one as a property cannot be attached
(`tensor-ragged.md`, decision 6, open question 2). The cure the design names is a head without
offsets, with the offsets read as a second component by the region requests, "which changes both
region requests".

### What the freeze needs

Less than the review said. Both parts can be added to a released version 2 under a feature number:

* A region request is a list, so an item can follow `Size`. A peer that does not know it ignores
  it and answers with a region of the values tensor, which is wrong, so the item is sent only to a
  peer that lists the feature.
* A ragged head whose content is shorter than its first offset list fails "Validation of a value"
  in every library today, as a head in a region reply does. A form that is refused everywhere can
  be given a meaning later.

One thing collides. F places its codec items "once, in the same place in both" region requests
(`tensor-arguments.md`, "Room for F, Q2 and I"), and that place is also after `Size`.

### The change

Text only, in "Reserved identifiers" of `protocol-compatibility.md`:

* Item 4 of `GetPropertyRegion` and item 3 of `GetLeaseRegion`, the item after `Size`, is reserved
  as `Component`: absent or `Null` for the values tensor, an unsigned integer for the offsets of a
  ragged dimension. F's codec items follow it.
* A ragged head that carries no offset list is reserved for a head whose offsets are loaded.

## 5. A nested `QuantizedTensor`

### What is wrong

The record is checked only where it is the top-level value of an argument, a reply, a property or
an event. Inside a list, a map, a tuple, another record or a stream item it reaches the handler
unchecked (`tensor-quantized.md`, "Validation"). `Dequantize` and the conversions validate first,
so the exposure is a handler that reads the fields itself: a `Scale` of the wrong shape indexed
past its end.

After 4.0.0 a stricter check refuses records that an older peer accepted. Tightening is the
direction that breaks, so it is cheaper now.

### The change

* **On receipt**, the member boundary checks every `QuantizedTensor` in the value, at any depth,
  with the rules and messages of today. The outcomes are those of a top-level record: a request is
  answered `RuntimeException`, a reply fails its request, a notification is dropped. A stream item
  that fails ends the stream with the error.
* **Cost.** The parser notes that it decoded a well-known record in the message. The boundary
  walks a value only when the note is set, and only through lists, maps, tuples and records; a
  typed list of numbers and a tensor hold no record. A message without the record costs one test.
* **On send** nothing changes: the top-level check stays, and a nested record a sender got wrong
  is refused by the receiver.
* **A relay** still checks nothing.

Four libraries, and fixture entries in `quantizedRejects` for a record in a list, a map value, a
tuple and a record field.

## 6. The extension space

Four element identifiers are free (`0x1C` to `0x1F`) against six known candidates: E8M0, two FNUZ
variants, the IEEE-like E4M3 and two complex types. Element bit 7 is named as the escape for
everything else and has no structure.

Nothing has to be defined now. A new element is sent only to a peer that lists its feature, and
what keeps bit 7 and ranks 9 to 254 usable is that every library refuses them today. That is
pinned: the fixture has `nullable-element-value`, `nullable-element-descriptor`, `rank-9-value`
and `rank-9-descriptor` in `rejects`, and `nullable-element` and `rank-9` in `raggedRejects`.
Giving bit 7 a structure before anything uses it would freeze a guess.

**Recommended: no change.** When the fifth element arrives, it takes bit 7 with a following byte,
under its feature.

## 7. Unpinned behaviour

**An empty region.** A region of size 0 in a dimension fits (`TensorRegion.Fits` in .NET,
`regionFits` in TypeScript), and the fixture pins it: `float32-empty-region`,
`float32-empty-region-in-the-last-dimension` and `float32-empty-region-at-the-end` in `regions`,
`empty-region-past-the-end` in `regionRejects`. The review was wrong that it is unspecified; it is
only unwritten. The change is a sentence in `tensor-large.md` and `tensor-arguments.md`: a region
may be empty, and a read of it answers `[Age, Value]` with a tensor of no elements. What a write
of an empty region does to the age was not checked in any library, and is checked with the change.

**`LeaseEnded` from a holder.** The design says a node never ends an argument lease, and not what
happens when one does, or when a holder releases a lease it is still reading. .NET ends the lease
whatever its kind (`ReceiveLeaseEnded`). Stated: the owner ends the lease; reads of it that are
waiting are answered `LeaseNotFound`; the call it belongs to goes on. What .NET answers a waiting
read today was not traced, and the test fixes it. One test in each library.

**Two errors in one request.** A call whose target fails and whose arguments cannot be read is
answered `ParseError` by the three libraries that decode first and with the target's error by
.NET, which asks the managers before it parses what a caller sent. Making them agree means either
.NET parses before it authorizes, or three libraries learn to decode in two steps. Only a broken
caller sends such a request, and it gets an error either way.

**Recommended:** the two statements and the test, before 4.0.0. The third stays as it is, and
"Node", step 1 of `tensor-arguments.md` says that either answer conforms.

## Order

Before 4.0.0: 5, the two statements of 7 and the reservation of 4. With step 2 of I: 2, which
esiur-ts has implemented ahead of it. At any time: 3. Nothing: 1 and 6.
