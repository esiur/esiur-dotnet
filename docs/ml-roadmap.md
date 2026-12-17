# Machine-learning roadmap: work plan

Status: plan. Workstreams A, K, B, C, D and E and steps 1 to 3 of I are implemented. F (compression) was
decided out of 4.0.0 (`tensor-compression.md`). Nothing else here is started. Written for an agent that
takes one workstream at a time.
Each workstream that changes the wire starts with a design document of its own; this file says what
that document has to settle, what to build, and how to know it is done.

The plan covers the gaps found in an audit of the tensor work against ML use (training and inference
stacks), plus a QUIC transport. Three items of the original audit list were corrected by the audit
and are scoped accordingly: the Python hand-off is already zero-copy for NumPy (workstream D is the
remainder), several tensors in one value already stay packed (E is documentation and one composer
cost), and part of the inference-server list already exists (I starts with an inventory).

**The wire is open.** This work continues the wire break of Esiur 4. Protocol version 2 is
implemented and in preview, not released, and the owner has approved changing it. A workstream
changes the encoding where that gives the better design; it does not work around the current bytes.
The other side of that freedom is a deadline: Esiur 4 breaks compatibility once, so every wire
change in this plan lands before `4.0.0` is final.

## Read first

* `tensor-type.md`, `tensor-large.md`, `tensor-reattach.md`, `tensor-region-writes.md`,
  `tensor-chunked-storage.md`: what exists. Do not restate them in new documents; refer to them.
* `protocol-compatibility.md`: the contract for additions *after* version 2 is released. Its rules
  (append only, single values stay single, a new value type needs a feature) bind a released
  version 2 and do not bind this work. What this work owes that document is an update: every
  change made here is added to "Baseline" or to the feature table, and the reserved identifiers it
  uses leave the "Reserved identifiers" table.

## Rules for every workstream

1. **Design first.** A workstream marked "wire" gets `docs/<name>.md` in esiur-dotnet in the form of
   the existing tensor documents (status line, why, goals and non-goals, wire, semantics,
   compatibility, conformance, open questions). Changing the wire is approved, so the design does
   not wait for a sign-off; stop only where it reaches one of the "Decisions the owner has to make"
   at the end of this file. Workstreams marked "no wire" need no design document.
2. **Baseline by default.** A wire change joins the baseline of protocol version 2: the base
   version stays 2, nothing is negotiated, and there is one encoding per value and one code path
   per request, as `tensor-type.md` argues under "Compatibility". That makes it a commitment for
   **all four libraries**: a baseline change is done when .NET, TypeScript, Python and Go read and
   write it. A feature number (header 23) is used only for something a library may still lack
   when 4.0 is released, or that depends on the transport, as `Reattach` is today. Arguments and
   reply items go where they belong, not at the end, and an existing request or reply may change
   its shape. Previews of 4.0 do not interoperate with each other across such a change; that is
   accepted.
3. **Wire work first.** Because the break happens once, the workstreams that change the wire are
   scheduled before those that do not, whatever their size (see "Order and dependencies").
4. **Order of ports.** .NET and TypeScript first and together, then Python, then Go. esiur-ts
   produces the conformance vectors (`tools/gen-*.mjs`, output in `test/conformance/fixtures/`);
   esiur-dotnet keeps a copy in `Tests/Unit/ConformanceFixtures/`, esiur-python in
   `tests/fixtures/`, esiur-go in `data/testdata/`. Extend `tensor-v1.json` through its generator
   or add a file per workstream; either way regenerate and update all four copies in the same
   change, and correct the entry count that `tensor-type.md` states under "Conformance".
5. **Documents are mirrored.** `esiur-dotnet/docs/` and `esiur-ts/docs/` hold identical copies of
   every shared document. Copy after every edit. Update "Baseline", the feature table, "Reserved
   identifiers" and "Where each library stands" in `protocol-compatibility.md`,
   `esiur-ts/docs/dotnet-parity-matrix.md`, and the "Unreleased" section of each library's
   `CHANGELOG.md`. A change to something an existing document describes (the reply of
   `GetPropertyRegion`, the invoke request) is made in that document too, not only in the new one.
6. **Verification** for a change that touches the wire, all of it green before the work is called
   done:
   * esiur-dotnet: `dotnet test Tests/Unit/Esiur.Tests.Unit.csproj -c Release`
   * esiur-ts: `npm run typecheck`, `npm run lint`, `npm test`, `npm run test:interop` (builds
     `interop/InteropServer.csproj` against the sibling .NET library)
   * esiur-python: `pytest` (with the `dev` extra installed)
   * esiur-go: `go test ./...` (Go is at `C:\Program Files\Go\bin`, not on the bash PATH)
   * tensor performance claims: `dotnet run -c Release --project Tests/Serialization/Tensor`
7. **Repository hygiene.** Each port is its own git repository under `S:\Projects\Esiur`; there is
   no repository at the root. Commit only when asked, never push, never bump a version, and add no
   co-author or "generated by" lines. .NET sources are UTF-8 with BOM and mixed line endings:
   preserve each file's own. Do not run Prettier over esiur-ts.
8. **Core library constraint.** `Libraries/Esiur` targets `netstandard2.0`. Anything that needs a
   newer runtime (QUIC, Unix domain sockets, Brotli, `System.Half`) goes into a separate package
   that targets `net8.0;net10.0` or `net10.0`, as `Integrations/Esiur.AspNetCore` and the stores do.

## Identifiers reserved by this plan

Provisional, so that workstreams running in parallel do not collide. A value becomes final when
it is written into `protocol-compatibility.md`; `0x19`, `0x1A`, `0x1B` and `0x4A` are final.

| Kind | Value | For | Workstream |
|---|---|---|---|
| TRU | `0x19` | `BFloat16`, final (`tensor-bfloat16.md`) | A |
| TRU | `0x1A` | `Float8E4M3`, final (`tensor-quantized.md`) | B |
| TRU | `0x1B` | `Float8E5M2`, final (`tensor-quantized.md`) | B |
| TRU | `0x4A` | `Ragged`, the ragged tensor, final (`tensor-ragged.md`) | C |
| TRU | `0x4B` | sparse tensor, if F decides on a TRU | F |
| Feature | next free | `QuicStreams` (depends on the transport). 5, once set aside for it, is `SessionToken` (`protocol-compatibility.md`); QUIC streams take the next free number when they are built. | Q2 |
| Feature | 6 | optional region codecs beyond the mandatory one, if F needs a number | F |

The two messages of a stream that were one bare value are lists since `stream-items.md`: the reply
`Chunk` is `[Value]` and the request `PullStream` is `[Execution]`. That is the baseline change which
leased stream items and pulling several items at once build on; both follow after 4.0.0, and neither
needs another break.

TRU `0x1C`–`0x1F` and `0x4C`–`0x4F` stay reserved and unassigned. Request and reply codes are
taken from the next free value in their group when a design needs one.

## Order and dependencies

The wire work comes first, so that it is in before `4.0.0` is final. Nothing in phase 3 touches the
bytes of EP, so it can ship in 4.0 or after it.

| Phase | Workstreams | Notes |
|---|---|---|
| 1, wire | A, then K, then B | A is small and the most urgent item of the audit. K changes the invoke path and the region requests and is the largest; start its design while A is implemented. |
| 2, wire | C, F, the deadline of I (step 3) | F builds on the region requests as K leaves them. Bring I's inventory (step 1) forward, since step 3 depends on it. |
| 3, no wire | D, E, H, Q1, G step 1, I steps 1 and 2, L | Independent of each other. D, E and Q1 are the most useful for ML. |
| later | Q2, Q3, G step 2 | Each gated by a measurement or a use case named in its section. Q2 is a feature, not baseline, so it does not have to make the release. |

Workstreams A, B, C, F and K edit the same codec files (`TruIdentifier`, `Tensor`, the tensor
parser and composer, the JSON converter, the fixtures) and run one at a time. D, H, Q1 and steps 1
and 2 of I can each run beside any of them.

If the release date arrives before a phase 2 workstream is in all four libraries, the owner chooses
between holding the release and shipping that workstream later as a feature under the rules of
`protocol-compatibility.md`. The agent does not make that choice; it reports the state.

---

## A. `BFloat16` element type (wire, small)

**Status: implemented** in all four libraries; the design is `tensor-bfloat16.md`.

**Why.** Most training and much inference runs in bf16. Today such a tensor has to be converted to
`Float32` or `Float16` before it is sent.

**Design** (`tensor-bfloat16.md`, short): element type `BFloat16 = 0x19`, 2 bytes, the upper 16
bits of the IEEE-754 `Float32` bit pattern, little-endian. Valid only as a tensor element, like
`Float16`. JSON `dtype` is `bfloat16`. Baseline: a thirteenth row in the element table of
`tensor-type.md`, with no feature and no negotiation. Bit patterns travel unchanged; the element
type is never converted (rule 1 of "Casting" in `tensor-type.md`).

**Build.**

* .NET: `TruIdentifier.BFloat16`, a `BFloat16` struct beside `Float16` with conversions to and from
  `float` (round to nearest even on narrowing, NaN payload kept where it fits), and every switch on
  the element type: `Data/Tensor.cs`, `TensorCaster.cs`, `TensorJsonConverter.cs`,
  `Proxy/TypeDefGenerator.cs`, `Tru.FromType`, the EntityCore converter.
* TypeScript: `TruIdentifier.BFloat16`, data as `Uint16Array` of bit patterns, helpers to convert
  to and from `Float32Array`, `t.bf16`.
* Python: `TruIdentifier.BFLOAT16`, `t.bf16`; NumPy has no bf16, so map to `ml_dtypes.bfloat16`
  when `ml_dtypes` can be imported (new optional extra) and to a `Tensor` otherwise, never to
  `<u2`, which would read back as integers.
* Go: `BFloat16` element beside `Float16`, `T.BF16`.
* The element table, the JSON `dtype` list and the list of rejected element types in
  `tensor-type.md`.

**Done when.** Vectors with bf16 at ranks 0, 1 and 3, NaN with payload, both infinities, `-0.0`,
subnormals, the JSON form and a region update; all four libraries pass them; a live exchange
between esiur-ts and .NET in both directions, and between esiur-ts and Python and Go through their
interop tests.

## B. Quantized tensors: `Float8` elements and quantisation parameters (wire, medium)

**Status: implemented** in all four libraries; the design is `tensor-quantized.md`. The
owner accepted its ten decisions on 2026-12-09, which settles decision 1 for quantized values (a
well-known record) and decision 3 for `ml_dtypes` (optional).

**Why.** FP8 and int8 weights and KV-caches are standard for inference. Int8 elements travel today;
what is missing is FP8 and a place for scale and zero point.

**Design** (`tensor-quantized.md`) has to settle:

1. FP8: `Float8E4M3 = 0x1A` and `Float8E5M2 = 0x1B`, 1 byte each, tensor-only, baseline. State
   which E4M3 variant is meant (the "fn" form without infinities that PyTorch and ONNX use) and
   treat the byte as opaque: libraries do not need arithmetic on it, only conversion helpers.
2. Parameters. Open question 3 of `tensor-type.md` proposes member annotations. That fits
   parameters fixed by the contract and fails for parameters that change with the value (a
   KV-cache, per-batch calibration). Two forms are open now that the wire is: a well-known record,
   `QuantizedTensor`, with `Values` (the integer tensor), `Scale` (`Tensor<Float32>`, rank 0 or
   1), `ZeroPoint` (integer tensor, rank 0 or 1) and `Axis` (the channel dimension, absent for
   per-tensor); or the same parameters in the tensor descriptor, which lets a contract declare
   "quantized per channel on axis 0" and lets region updates work on the tensor directly.
   Recommended: the record, because the descriptor form adds a variable-length part to a TRU that
   every parser, the TypeDef signature and the stored form then carry, for a case most tensors do
   not have. Decide on those merits, not on the cost of changing the wire. Annotations remain
   available for static parameters.
3. Sub-byte elements (int4, 1-bit). Recommended: out of scope. A width below one byte breaks
   "content length = product of sizes times element bytes" and region addressing. Packed int4
   travels as `UInt8` with the packing named in the `QuantizedTensor` record.
4. Whether a region update of `Values` alone is meaningful when `Scale` changes with it (probably:
   a region on a property of record type is not supported, so `Values` is a property of its own
   when regions are needed).

**Done when.** Fixtures for both FP8 types and for the record in all four libraries; a documented
conversion to and from PyTorch quantized tensors and ONNX `QuantizeLinear` parameters in
esiur-python.

## C. Ragged tensors (wire if the design chooses a TRU, medium)

**Status: implemented** in all four libraries; the design is `tensor-ragged.md` (TRU `0x4A`, the
ragged tensor form decision 1 chose; the fixture has 1200 entries with the sections added and changed since).

**Why.** A batch of token sequences has rows of different length. Today a caller pads or sends rows
one by one.

**Design** (`tensor-ragged.md`). The content is the same in either form, as in Arrow: the elements
of all rows concatenated along dimension 0, and offsets, rows + 1 unsigned integers. The document
chooses the container:

* a tensor form of its own, TRU `0x4A`: the descriptor carries the element type and the declared
  shape with the ragged dimension marked, so a contract can state `Ragged<Int32>[*, ~, 768]`, a
  peer validates it as it validates a tensor, and the TypeDef signature covers it. Costs a parser
  and composer case in four libraries, the JSON form, the stored form and the tooling;
* a well-known record, `RaggedTensor`, of `Values` and `Offsets`. Costs nothing in the codec, and a
  contract can say only "a `RaggedTensor`".

Recommended: the TRU, since token batches are the main ML input and the wire is open now and will
not be later; fall back to the record if the design cannot give region updates, large-tensor heads
and the journal a clear meaning for a ragged value, or decides to exclude them. Either way cover
nested raggedness (offsets of offsets), validation (offsets non-decreasing, first 0, last equal to
the row count), and the limit that applies (`MaximumAllocationSize`).

**Build.** The chosen form and its validation in all four libraries; in Python, conversion to and
from a list of arrays, a padded array with a mask, and `torch.nested` where available.

**Done when.** Fixtures including an empty batch, an empty row and invalid offsets; the token-batch
case measured against the padded form in the tensor benchmark.

Workstream B, and C and the sparse part of F if they choose records, each define a well-known
record of tensors. Whichever runs first decides where such records live and how a library ships a
type definition it did not get from a peer; the others follow it.

## D. Python and Go hand-off (no wire, small)

**Status: implemented** in esiur-python and esiur-go; the numbers are in their `CHANGELOG.md`. Received
tensors stay read-only by default; `set_writable_tensors(True)` is the opt-in copy (item 2).

**What exists.** A received tensor is a view over the packet (`data/codec.py`, `_parse_tensor`) and
becomes an `ndarray` through `numpy.frombuffer` with no copy. `Tensor.from_numpy` does not copy a
C-contiguous little-endian array.

**What is missing.**

1. `Tensor` has no `__array__`, `__dlpack__` or `__dlpack_device__`, and does not support the
   buffer protocol itself (only `tensor.data` does). Add them, so `numpy.asarray(t)`,
   `torch.from_dlpack(t)` and `memoryview(t)` work without the NumPy mapping.
2. A received array is read-only, because it views an immutable snapshot. PyTorch warns on
   `torch.from_numpy` and DLPack export of a read-only array fails on older NumPy. Decide and
   document one answer: an option that makes received tensors writable by giving each its own
   buffer (one copy), or DLPack 1.0 read-only export where the consumer supports it.
3. The receive path copies more than once: `EpConnection._drain` (`net/connection.py`) takes
   `bytes(self._buffer)` of everything buffered on every call, and it is called for every chunk the
   socket delivers. A packet of 8 MiB that arrives in 64 KiB pieces is copied about 128 times,
   500 MiB in total. Parse the packet length first and snapshot only when a whole packet is there.
   Measure before and after with an 8 MiB and a 64 MiB tensor over loopback.
4. A `torch` helper module (optional extra): tensor to and from `torch.Tensor`, covering bf16 once
   A is in, without importing torch at package import.
5. Go converts received bytes element by element "so that the code is the same on every byte
   order" (`tensor-type.md`, implementation notes). On a little-endian host a view is possible.
   Measure; change it only if the decode cost is visible in a benchmark.

**Done when.** Tests for each protocol method with and without NumPy installed; the receive-path
measurement recorded in the changelog; no regression in `tests/test_interop_tensors.py`.

## E. Several tensors in one call (no wire, small)

**Status: implemented.** The forms are in `tensor-type.md`, "Several tensors in one call", and the
numbers under "Benchmark" there; the examples are `Examples/Infer` in esiur-dotnet and
`examples/infer` in the others.

**What exists.** Tensors stay packed as record fields, tuple elements, map values and list elements
("Inside other values" in `tensor-type.md`), and the fixtures cover each.

**Build.**

* A section in `tensor-type.md`, "Several tensors in one call", with the recommended forms: separate
  arguments when the names are fixed by the contract, a record when the set travels together, a
  `Map<String, Tensor>` only when the names are dynamic. State the limit: tensors in the head
  positions of one call (separate arguments, or the fields of a record or elements of a tuple that
  is an argument or the result) are no longer bounded together by `MaximumPacketSize`, since the
  sender leases the largest until the rest fit (K, `tensor-arguments.md`); a `Map<String, Tensor>`
  value or a list item is not a head position, so those tensors still share one packet.
* The .NET list composer builds each tensor and then copies it into the list: 1.8 ms and 21 MiB for
  1,000 `Tensor[768]` against 0.25 ms and 2.9 MiB for one `Tensor[1000,768]` ("Benchmark"). Write
  nested tensors straight into the final buffer, whose size is known from the shapes, in
  `TypedArrayComposer`, `TypedMapComposer`, `RecordComposer` and `TupleComposer`. Add the
  record-of-three-tensors case to the benchmark with a target of 1.5x the raw copy.
* An example in each library: an `Infer` function that takes `input_ids`, `attention_mask` and
  `pixel_values`.

## F. Compression and sparse tensors (wire, medium)

**Status: decided (2026-12-09), not part of 4.0.0**; the measurements of the gate, the decisions and
the design for when it is built are in `tensor-compression.md`. Nothing has to be reserved.

**Why.** Masks, activations and gradients compress well or are sparse; weights barely compress.
`tensor-large.md`, open question 5, already names the place: a codec per chunk.

**Design** (`tensor-compression.md`) has to settle:

1. Scope. Recommended: the value of a `GetPropertyRegion` reply, and of the `GetLeaseRegion` reply
   K added for arguments and return values, which has the same shape. Not inline tensors, not notifications (they share one packet
   across connections), not stores.
2. Where the codec is named. The request states the codecs the client reads and the reply states
   the codec used; both are part of the baseline shape of `GetPropertyRegion`, placed where they
   read best, and `tensor-large.md` is edited to match. A node never compresses unless asked.
3. Codecs. One mandatory codec that every library has without a dependency (raw deflate:
   `System.IO.Compression` in netstandard2.0, `zlib` in Python and Node, `compress/flate` in Go,
   `DecompressionStream` in browsers, which is asynchronous), so "compressed" is baseline and every
   peer reads it. Optionally zstd where a library has it, chosen per request from the list the
   client sent, which needs no feature number; take feature 6 only if a peer has to know before
   asking. Consider a byte-shuffle filter before the codec, which is what makes float data
   compress.
4. Limits. The decompressed size is known from the shape; a reader allocates from the shape and
   refuses a stream that yields more or less. `MaximumAllocationSize` applies to the decompressed
   size.
5. When a node skips compression (the chunk did not shrink by some margin).
6. Sparse. COO (`Indices`, `Values`, `Shape`) as a well-known record, or as a tensor form, TRU
   `0x4B`. Recommended: the record. Unlike a ragged batch, a sparse tensor is rarely what a
   contract declares, and CSR, CSC and block forms would each want a TRU of their own.

**Gate.** Before implementing, extend the tensor benchmark with real data: a weight matrix, a
ReLU activation, an attention mask, a gradient. Build it only for the cases that gain at least 2x
on a 100 Mbit link; record the numbers in the design. If nothing passes the gate, still reserve the
codec fields in `GetPropertyRegion` now, with "none" as the only value, so compression can arrive
later without changing the request.

## G. Same-machine transport (design decides, medium)

**Why.** A model server and its caller are often on one host. The transports today are TCP, TLS,
WebSocket and HTTP polling.

**Step 1, no wire: local stream sockets.** Unix domain sockets on Linux and macOS and on Windows
10 and later, named pipes as the Windows alternative. They carry the EP byte stream unchanged, so
they are one more `ISocket` in each library: URL schemes `unix:///path` and `pipe://./name`. In
.NET, `UnixDomainSocketEndPoint` is not part of netstandard2.0, so the socket lives in a package
for modern targets (see Q1 for the hooks it needs); `System.IO.Pipes` is in netstandard2.0. Rely on
file permissions for access and document that.

**Step 2, gated by measurement: shared memory.** Measure the 256 MiB load of `tensor-large.md`
over loopback TCP, a Unix socket and a raw `memcpy`. Only if the local socket stays well above the
copy, write `tensor-shared-memory.md`: a tensor head whose elements are in a shared segment named
in the head, how two peers establish that they share a host, who owns and unlinks the segment,
what a crash leaves behind, and what a reader may assume while the writer changes the tensor.
Do not implement step 2 without that document and an approval.

## H. Chunked tensor storage (no wire, medium)

Implement `tensor-chunked-storage.md` as written, in `Stores/Esiur.Stores.MongoDB`. The design is
complete; do not redesign it. Add what the current store never had: a test run against a real
MongoDB server (the present tests replace `MongoDBStore.WriteValue` and need none, and
`tensor-type.md` records that `UpdateOne` and `Fetch` were never run against a server). Gate that
test on an environment variable with the connection string, so the unit run stays server-free.

**Done when.** A region update writes only the chunks it touches; a tensor above 16 MiB is stored
and read back; a process stopped between two chunk writes leaves a tensor of one revision; tensors
in the old one-value form are still read; the status line of the design says implemented.

## I. Inference serving library (mostly no wire, medium)

**Status: done.** Step 2 is `serving.md`. The inventory of step 1 is in
`esiur-ts/docs/dotnet-parity-matrix.md`. Step 3 is implemented in all four libraries; its design is
`call-deadline.md`.

**Step 1: inventory.** Record, per library, what exists: `TerminateExecution` and `PullStream`
(request codes exist in all four enums; find which libraries cancel a running function and
which only know the code), request timeouts, the rate-limiting policies in
`Security/RateLimiting`, and `EpConnectionMetrics`. Put the result in the parity matrix. The rest of
this workstream depends on it.

**Step 2: a library on top**, `Esiur.Serving` and the same in Python (the two places models run),
with no protocol change:

* Dynamic batching: calls to one function collected for at most a set time or batch size, run as
  one call on a tensor with a leading batch dimension, and the result split per caller. Depends on
  C for inputs of different length.
* Priorities and a bounded queue, with a defined answer when the queue is full (an execution error
  the caller can tell from a failure of the model).
* Cancellation that reaches the model code: `CancellationToken` in .NET, task cancellation in
  Python, wired to `TerminateExecution` and to a closed connection.
* Load as a resource: queue depth, in-flight count, latency percentiles and batch sizes as
  properties of a `ServingStatus` resource, so a client or a balancer attaches to it and receives
  changes like any other property.

**Step 3, wire, phase 2:** a deadline sent with an invocation, as a baseline argument of the invoke
request, so a node drops work nobody waits for. Decide whether it is a duration or an absolute time
(a duration needs no synchronized clocks), what a relay does with it, and the error a caller gets
when it passes. A library that cannot cancel a running function yet still reads the argument and
answers after the deadline with that error. Step 1 has to come first, since it shows what the
invoke request and `TerminateExecution` do today.

## K. Tensors above the limits as arguments and return values (wire, medium)

Not in the original list; found by the audit. Before K a tensor above `MaximumAllocationSize`
(4 MiB by default) was refused as an argument, a return value and an event argument
(`tensor-type.md`, "Limits"; `tensor-large.md`, open question 4). An image batch or a KV-cache
passes that easily, and the only way out was to raise the limits on both sides or to hold the
tensor on a resource. Arguments and return values are now leased; events stay refused, on the
sender.

**Status: implemented** in all four libraries; the design is `tensor-arguments.md` (leases). The
owner accepted its nine decisions on 2026-12-08.

**Design** (`tensor-arguments.md`), baseline. `tensor-large.md` sketches one form: a head in the
argument or the return value together with a temporary resource that serves its regions through
`GetPropertyRegion`. With the wire open, compare it with a form built into the invoke path: a head
in the argument list followed by region transfers that belong to the request, addressed by its
callback id, and the same for a reply. The second needs no temporary resource, no extra permission
check and no cleanup, and it is what Q2 can later move onto a stream of its own. Settle: which
positions a head is now valid in (`tensor-large.md` lists four and says "anywhere else it stays a
parse error"; that list changes), whether the sender pushes regions or the receiver pulls them (pull
gives the receiver control of its memory and matches a property load), the lifetime of a pending
transfer and what a timeout or a closed connection leaves, what a relay does, how `MaximumTensorSize`
applies to a value the receiver did not ask for, and events (recommended: still refused). The
slow-subscriber marks do not cover replies today; say what bounds a large transfer in each
direction.

## L. Python and Go parity (no new wire, large)

Not in the original list. Python and Go have no `Reattach`, no journal, no slow-subscriber rule and
no shared packet (`protocol-compatibility.md`, "Where each library stands"). For ML the two that
matter are reattach (a Python trainer that reconnects re-downloads every tensor) and the
slow-subscriber rule (a slow Python subscriber grows the node's memory). Port those two first, from
esiur-ts, and list features 1 and 2. The journal can wait. The Dart library speaks the protocol
before EP and is out of scope.

---

## Q. QUIC transport

**Why.** Encryption and the transport handshake in one round trip, no head-of-line blocking between
independent transfers, connection migration when a client changes network, and better behaviour on
lossy links than TCP. For ML the second is the one that pays: a 256 MiB tensor load and a small
reply should not wait for each other.

### Q1. EP over one QUIC stream (no change to EP itself, medium)

**Design** (`quic-transport.md`) has to settle:

1. Mapping. One QUIC connection carries one EP connection. The client opens one bidirectional
   stream and both sides use it as the byte stream TCP gives them today. Packets, handshake,
   ordering and limits are unchanged, so nothing above the socket knows.
2. ALPN. Proposed: `esiur-ep`. One value, fixed in the document.
3. URL scheme. Proposed: `quic://host:port`, beside `tcp://`, `ws://` and `wss://`, which is how
   esiur-ts and esiur-python already pick a transport. Decide the default port and whether it is
   the EP port on UDP.
4. TLS. QUIC requires TLS 1.3, so a node needs a certificate. Say how a development node gets one
   and how a client is told to trust it, and what EP's own encryption does on QUIC (recommended:
   allowed and off by default, since it would encrypt twice; EP authentication is unchanged).
5. Send accounting. The slow-subscriber rule needs the bytes a socket has not yet written
   (`IBoundedSendSocket` and `IOwnedSendSocket` in .NET, `bufferedAmount` in TypeScript). State how
   the QUIC socket reports it.
6. Closing: which QUIC error codes map to an EP close, and what an abrupt stream reset means.
7. 0-RTT: off. EP requests are not idempotent.

**Build.**

* .NET: a new package, `Esiur.Net.Quic` (see rule 8), with `QuicSocket : ISocket` over
  `System.Net.Quic` and a listener. Two hooks are needed in the core library and are small: the
  client side already has `EpConnection.ClientSocketFactory`; the server side creates
  `new TcpSocket(...)` directly in `EpServer.Handle` (`Protocol/EpServer.cs`), so add a listener
  factory there. `ISocket` exposes `Connect(hostname, port)`, `AcceptAsync` and `IPEndPoint`
  properties, all of which QUIC can satisfy. Verify against current documentation which .NET
  versions ship `System.Net.Quic` without the preview attribute and which platforms have MsQuic
  (Windows 11 and Server 2022, Linux with `libmsquic`; macOS was not supported); a platform
  without it must fail with a clear message, and the tests must skip there, not fail.
* Go: `quic-go`, as a third `transport` behind `streamSocket` in `ep/socket.go`, with `DialQUIC`
  and a listener.
* Python: `aioquic`, as an optional extra (`esiur[quic]`), a `QuicSocket` beside
  `net/sockets/tcp.py`, and the `quic` scheme in `EpConnection.connect` and `net/server.py`.
* TypeScript: Node has no stable QUIC API at the time of writing (check the state of `node:quic`
  for the Node versions esiur-ts supports, `>=18`) and browsers expose QUIC only as WebTransport.
  Q1 therefore ships without a TypeScript socket unless that check finds a stable API. Record the
  outcome in the parity matrix. Browser support is Q3.

**Tests.** esiur-ts is the usual reference peer and cannot be one here, so the reference is .NET:
an interop matrix of .NET, Go and Python, each as client and as node, running the existing attach,
invoke, event, tensor and region scenarios over `quic://`. Plus: a 64 MiB tensor load, a node
restart with reattach, a certificate the client does not trust, and a peer that offers a different
ALPN.

**Done when.** The matrix is green on Windows and Linux; the benchmark of `tensor-large.md` has a
QUIC column beside loopback TCP and the 100 Mbit link, including one run with 1 % packet loss,
where QUIC is expected to show its advantage; the numbers are in `quic-transport.md`.

### Q2. Bulk streams (wire, medium, after Q1 and K)

On one stream QUIC removes none of EP's own head-of-line blocking: a large `GetPropertyRegion`
reply still delays everything queued behind it. The feature `QuicStreams`, and the one wire item here that is a
feature and not baseline, because it exists only on a transport with streams and so does not have
to make the 4.0 release: the value of a region reply travels on a stream of its own, and the reply
on the control stream names that stream. K and F should leave room for it: a region reply that can
say "the elements are elsewhere" without changing shape. K leaves it: a head as the `Value` of a
region reply is reserved for this (`tensor-arguments.md`, "Room for F, Q2 and I"). The design has to keep
EP's ordering guarantees (notifications stay on the control stream, in order; a chunk is tied to
the age in its reply), bound the number of concurrent streams, and say what a relay does. Gate it
on a measurement from Q1: reply latency while a large load is running, on one stream.

### Q3. WebTransport for browsers (design decides, later)

A browser reaches QUIC only through WebTransport over HTTP/3. That is a different handshake from
Q1 (HTTP/3 CONNECT, not a bare ALPN) and needs server support in whichever library hosts it
(`Esiur.AspNetCore` on Kestrel, `webtransport-go`, `aioquic`). A `WebTransportSocket` in esiur-ts
would use one bidirectional stream exactly as Q1 does. Do this only after Q1 is released and when
there is a browser use case WebSocket does not serve.

---

## Decisions the owner has to make

Decided: the wire may change. This is a continuation of the Esiur 4 wire break, so wire changes join
the baseline of protocol version 2 (rule 2).

Decided: K is in scope (the K half of question 4 below). Whether L is in scope is still open.

Decided for B (2026-12-09): quantized values travel in a well-known record (question 1 for B), and
`ml_dtypes` stays an optional extra of esiur-python (question 3 for `ml_dtypes`).

Decided for C (2026-12-09): ragged values are a tensor form of their own, TRU `0x4A` (question 1
for ragged); the ten decisions of `tensor-ragged.md` are accepted as recommended.

Decided for F (2026-12-09): no compression in 4.0.0, no sparse form (question 1 for sparse), and no
zstd (question 3 for zstd); see `tensor-compression.md`.

Still open, and not the agent's to settle. Each has a recommendation; the agent writes the design
on the recommendation, names the decision at the top of the document, and asks before it implements
that part.

1. **Container for ragged, quantized and sparse values**: a tensor form with its own TRU, or a
   well-known record. Recommended: a TRU for ragged, records for the other two (C, B, F). Decided
   for ragged (a TRU, C), quantized (a record, B) and sparse (neither, F), above.
2. **QUIC names**: the ALPN value, the URL scheme and the default port.
3. **New dependencies**: `quic-go` and `aioquic`. `ml_dtypes` and zstd are decided, above.
   esiur-python has no required dependency today and esiur-go has one; all of these stay optional.
4. **Whether K and L are in scope**, since neither was in the original list. K is scheduled in
   phase 1 because it changes the wire most; say so early if it is out.
5. **The release**: whether `4.0.0` waits for every phase 2 workstream in all four libraries (see
   "Order and dependencies").
