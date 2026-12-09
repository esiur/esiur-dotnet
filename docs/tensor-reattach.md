# Regions on reattach

Status: implemented, not released. One of the four designs of step 9 of the "Phasing" in
`tensor-type.md`. A wire change, and part of protocol version 2 (see "Compatibility"). Applies to
the .NET and TypeScript libraries; Python and Go have no reattach yet.

Names below are written in .NET style (`PascalCase`); the TypeScript library uses the same names in
`camelCase`.

## Why

A proxy that reconnects sends `ReattachResource` with its cursor, and the node answers with the
properties modified after that cursor, each as a whole value. For a tensor that is changed by
regions this is the worst case of the whole design: a connection that was down for a second, during
which one row of a 4 MiB tensor changed, downloads 4 MiB.

The same reply is what a proxy takes when a region does not fit its copy (`Base` differs), and what
the network cache uses to revalidate a mirror (`network-cache-interceptor.md`, "Tensor
properties"). Both pay the whole tensor for any change.

There is a second gap, recorded as open question 2 of `tensor-type.md`: the cursor of a proxy is
one number for the resource, and it can be ahead of one of its properties. A property that was
stale on a lost connection is then left out of the delta, and the copy stays behind until the
property is next modified.

This design answers both with one addition: the proxy says how old each of its tensors is, and the
node answers with the elements that changed since.

## Goals and non-goals

Goals:

* A reattach after a short interruption costs the bytes that changed, not the tensor.
* A copy that is behind is always repaired by the reattach, whatever the resource cursor says.
* No history is kept for it: the node sends current elements, so it needs to remember where a
  tensor changed and not what it held.
* Works for a property that is not `[Historical]`.

Non-goals:

* Replaying the intermediate states. A reader that wants each revision reads the journal.
* Regions in an attach reply. An attach has no copy to build on.
* Reattach for Python and Go, which is its own port.

## Concepts

**Change log.** For each tensor property the node keeps the boxes that region updates touched since
the last whole-value modification: a short list of `(revision, offset, size)`. It holds no
elements. It is not the journal and does not depend on it.

**Floor.** The revision from which the log is complete. A proxy whose copy is at the floor or later
can be brought up to date from the log; an older copy cannot.

**Property age.** The revision at which a property was last modified, which both sides already
keep (`Instance.GetAge`, the age the proxy records with each update).

## The change log

`Instance` keeps one log per property that has received a region update. Nothing is allocated for a
property that never has.

* `ModifiedRegion` appends `(revision, offset, size)` inside the journal lock, with the revision it
  has just taken.
* A whole-value modification of the property (`EmitModification`) clears the log and sets the floor
  to its revision. A new shape is always a whole-value modification, so every box in a log belongs
  to the current shape.
* When the log is created, its floor is the age the property had before the first region.
* The log holds at most `MaximumRegionLogEntries` boxes (64 by default). When one more arrives, the
  two oldest entries become one: their bounding box, with the later of the two revisions.
* A box that contains another replaces it, keeping the later revision.

Merging only ever makes a box larger or newer. That is safe because of the one property this design
rests on:

> The node sends the **current** elements of a box. Sending elements that did not change, or a box
> for a proxy that already has that change, gives the proxy the values it already holds.

So the log may be coarse, and it never has to be exact. An entry costs two integers per dimension
and one revision.

The log is per resource instance and ends with it. A node that restarts starts a new generation,
and a reattach across generations returns everything, as today.

## Wire

### Request

`ReattachResource` gains a fourth argument:

| # | Argument | Type | Notes |
|---|----------|------|-------|
| 0 | Link or id | `String` or `UInt32` | unchanged |
| 1 | Generation | 16 bytes | unchanged |
| 2 | Revision | `UInt64` | unchanged |
| 3 | `Ages` | `TypedMap<UInt16, UInt64>` | optional: property index to the age of the proxy's copy |

A proxy lists every property whose copy is a tensor, or the head of one (`tensor-large.md`), and
every property whose copy is a ragged value or a ragged head (`tensor-ragged.md`). It
may list others (see "A copy that is behind"). An index the type does not have is ignored. For a
property whose copy it does not trust, because an update could not be applied to it, the proxy
sends the largest `UInt64`: an age no node has, which rule 3 below answers with the whole value.

### Reply

The reply keeps its eight items and gains a ninth:

| # | Item | Notes |
|---|------|-------|
| 0-6 | id, type id, generation, revision, link, hops, reset | unchanged |
| 7 | `Properties` | `Map<UInt16, PropertyValue>`, whole values, as today |
| 8 | `Regions` | `Map<UInt16, RegionDelta>`, absent when empty |

A `RegionDelta` is the list `[Age, Date, Base, Boxes]`:

* `Age` (`UInt64`) and `Date` are the property's current age and modification time, the two a
  `PropertyValue` carries.
* `Base` (`UInt64`) is the age the delta builds on: the age the proxy sent for the property.
* `Boxes` is a list of `[Offset, Value]`, the two values of a `PropertyRegionModified`
  (`TypedList<UInt32>` and a tensor with a fixed shape).

A property appears in `Properties` or in `Regions`, never in both. When `reset` is true there is no
`Regions`.

## Semantics

### Node

Inside `SynchronizeJournal`, which is where the reply is built today, for each property:

1. Not listed in `Ages`: as today, a whole value when its age is after the cursor or it is stale
   on this connection.
2. Listed, and its age equals the proxy's: nothing. This holds even when the property is stale on
   the connection, since the proxy has shown that its copy is current.
3. Listed, the proxy's age is later than the property's age: the proxy holds something the node
   never sent in this generation. The whole value.
4. Listed, the value is a tensor or a ragged value, a log exists and the proxy's age is at or
   after its floor: take the entries whose revision is after the proxy's age, reduce them (below),
   and copy the current elements of each box out of the tensor. A `RegionDelta`. For a ragged
   value the boxes are boxes of its values tensor, and since a whole-value modification clears the
   log, every box belongs to the current offsets.
5. Listed, anything else (no log, an age before the floor, a value that is neither a tensor nor a
   ragged value): the whole value.

Reducing the boxes of step 4:

* a box inside another is dropped;
* boxes are merged, nearest first, until at most `MaximumRegionDeltaBoxes` (16) remain;
* if the elements of the remaining boxes come to more than half of the tensor (of the values
  tensor, for a ragged value), the whole value is sent instead. A delta is never larger than the value it replaces.

The elements are copied inside the journal lock, as `ModifiedRegion` copies them, so the delta, the
age and the subscription that follows are of one moment: every later modification reaches the
proxy as a notification with a `Base` it holds.

The reply has to fit the peer's limits. Each box has to be within the peer's allocation limit,
and the boxes of one reply together within a quarter of its packet limit; a delta that does not
fit is replaced by the whole value, which is sent as a head when it does not fit either
(`tensor-large.md`).

### Proxy

The proxy sends `Ages` for the properties whose copy is a tensor or a ragged value, or the head
of one, with the age it recorded for each. On the reply, for each entry of `Regions`:

1. If `Base` is not the age it holds for the property, or its copy is not a tensor every box fits
   into (for a ragged copy, its values tensor), the delta is discarded and the property is taken whole, by the request for the whole
   state that a region notification that does not fit uses. A correct node never causes this; it
   is the check that keeps a wrong delta out.
2. Otherwise every box is written into the copy, and the age and date of the property become those
   of the delta.
3. One modification is raised for the property, with the whole value. `PropertyModificationInfo`
   gains `Regions`, the boxes that were written, for a consumer that redraws only what changed;
   `Region` is the single box when there is exactly one, and null otherwise.

The boxes of one delta are applied together, before any consumer is told. Their order does not
matter: they hold the elements of one moment.

A relaying proxy passes the delta on to nobody: its own subscribers are attached to it and get a
`PropertyModified` with the whole value, since one notification carries one region (open question
1 of `tensor-type.md`). When that question is settled the relay can forward the boxes.

### A copy that is behind

Rule 1 of the node, the cursor, is the only rule today, and it is what leaves a stale property out.
With `Ages` the node compares per property, and rules 2 to 5 do not look at the cursor at all.

So a proxy that lists a property is always repaired for it. The libraries list every tensor
property, which closes open question 2 of `tensor-type.md` for tensors. A proxy may list every
property (`EpConnection.ReattachWithAges`, off by default): the request grows by about ten bytes
per property, and the question is then closed for values of every type. The default stays off
because for a small value the cost of the gap is one stale value until the next change, as in 3.2.

### Slow subscribers

The flush of a stale property ("Slow subscribers" in `tensor-type.md`) sends the whole value. The
log would let it send the boxes since the age at which the property went stale on that connection.
That needs several regions under one revision in a notification, which is the same open question,
so the flush is unchanged by this design.

## Limits

| Setting | Default | Meaning |
|---------|---------|---------|
| `Instance.MaximumRegionLogEntries` | 64 | Boxes kept per tensor property; 0 turns the log off |
| `EpConnection.MaximumRegionDeltaBoxes` | 16 | Boxes in one `RegionDelta` |

With the log off every listed property follows rule 2, 3 or 5: the proxy still gets nothing for a
tensor it already holds, and a whole value otherwise.

## Network cache

A mirror keeps the age of each property, so a reattach that revalidates it sends `Ages` like any
other and receives deltas. The sentence of `network-cache-interceptor.md` that a reattach
downloads every modified tensor whole is then true only for a copy older than the floor. A mirror
restored after the node restarted is in another generation and is reset, as before.

## Compatibility

* The fourth argument and the ninth reply item are part of protocol version 2, like
  `tensor-region-writes.md` and `tensor-large.md`, so both ends of a connection know them.
* A node that receives no `Ages` answers exactly as today.
* Nothing changes in a type definition, so no signature changes.

## Implementation notes

* **.NET.** The log is `RegionLog`, kept by `Instance` beside `ages` and `modificationDates` and
  written under the journal lock by `ModifiedRegion` and `EmitModification`.
  `Instance.SerializeDelta` takes the ages and returns the two maps. The handler is
  `EpRequestReattachResource`; the proxy side is `EpResource`, which reuses `Tensor.AssignRegion`.
* **The rules of the log are exact,** so that every library keeps the same log for the same
  modifications. Adding a box: every box inside the new one is dropped; if a box contains the new
  one, that box is taken in its place; the result is appended with the new revision. Above the
  maximum, the two oldest boxes are replaced by their bounding box with the later revision, which
  absorbs every box it contains (taking the latest of their revisions) and is put back in
  revision order. Reducing for a reply: while there are more than the maximum, the pair whose
  bounding box has the fewest elements is merged, the first such pair in list order; then the
  whole value is sent when the boxes hold more than half of the elements of the tensor.
* **TypeScript.** The same in `Instance.ts` and `EpConnection.ts`. A node there has no lock; the
  log is written and read in one turn.
* A dynamic resource (`IDynamicResource`) serializes its own delta and has no log; it follows
  rules 2, 3 and 5.

## Conformance

`tensor-v1.json` gains two sections:

* `regionLogs`: a script of modifications (whole values and regions) against one property, with
  the expected log after each step, and for each proxy age the expected answer: nothing, the whole
  value, or the boxes. Both libraries run the script.
* `reattach`: request and reply packets with `Ages` and `Regions`, which each library composes to
  the same bytes and reads back.

An interoperability test cuts a connection, changes a row on the node, reconnects and asserts that
the reply carried one box and that the copy equals the node's tensor; and the same with a property
that was stale on the lost connection.

## Open questions

1. **Tiles and boxes.** A training loop that touches scattered elements turns the log into one
   bounding box that is most of the tensor. A bitmap over fixed tiles would describe such a
   pattern better than 64 boxes. Is that pattern common enough to pay for a second structure?
2. **Ages by default.** Sending the age of every property closes the stale-copy gap for all types
   at about ten bytes per property per reattach. Should that be the default?
3. **The floor across a restart.** A node that keeps its generation over a restart (not possible
   today) would have to store the log or start with a floor at the current revision.
