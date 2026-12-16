# Files as arguments and return values

Status: **implemented in esiur-dotnet and esiur-ts, not released.** The decisions below were
accepted by the library owner on 2026-12-14. What esiur-ts chose for itself is in its own
`docs/file-transfer.md`. Drafted 2026-12-14 from the port of a browser
application (Coda.Mail) that uploads and downloads attachments of up to 50 MB.

**No wire change.** A file is a rank-1 `UInt8` tensor, and `tensor-arguments.md` already moves a
tensor of any size as a head and a lease. What was missing was in the libraries: a tensor could
only be an array in memory, and nothing copied a lease to or from a stream. The implementation
confirmed it: a lease served from a file is byte for byte the lease of the same bytes in memory
("Facts for the other libraries").

What the draft got wrong is corrected in place and listed in "Corrections to the draft". What the
.NET implementation had to decide is in "Decisions made in the .NET implementation".

## Decisions

Accepted 2026-12-14.

1. **A file is a rank-1 `UInt8` tensor, moved by a lease.** No new data type, request, reply or
   feature number. Chosen over a file type of its own, a push stream of chunks as an argument, and
   a resource on the client that the node polls ("Alternatives").
2. **Upload: a leased argument the function reads as a handle.** The function declares
   `TensorLease<byte>` and copies it to where it belongs, a chunk at a time. This works with what
   was implemented before this work: a 50 MiB upload from a .NET caller passed unmodified
   (`FileTransferIntegrationTests`). From a browser it is the first interop item ("Conformance").
3. **A lease may be served from a source that is not in memory.** An owner can lease a `Blob` or
   `File` (esiur-ts) or a file or seekable stream (esiur-dotnet: `TensorSource`) and answers each
   `GetLeaseRegion` by reading that range. Without it an upload holds the whole file in the page's
   memory and a leased download holds it twice on the node.
4. **Such a source must not change while it is leased, and is never copied.** `LeaseCopies` does
   not apply to it. A `Blob` cannot change. A file is opened with sharing that refuses writers;
   for a stream the caller of the API says so, as with `LeaseCopies` `None`. A source found
   shorter than its length fails the read and ends the lease.
5. **Download: both forms are supported, and the leased result is the recommended one.** A pull
   stream of `byte[]` chunks, implemented in both libraries, holds one chunk on the node. See
   "Download".
6. **Helpers on the handle**: copy to a stream with progress, and a read-only stream (.NET);
   collect into a `Blob` (esiur-ts). They keep every application from writing the chunk loop.
7. **Nothing for resuming after a lost connection.** A lease ends with its session
   (`tensor-arguments.md`, non-goals), and the call is made again.
8. **When.** 2 needed only a test and documentation, before 4.0.0. 3 to 6 are API additions that
   break nothing.

## Why

An application that leaves HTTP for Esiur has to move its files too, or keep an HTTP endpoint and
a second way to authenticate for them. A value above `MaximumAllocationSize` (4 MiB) cannot be an
ordinary argument, and esiur-ts refuses any packet above 8 MiB.

In Esiur 2 the application solved it itself: the client made a `FileResource`, the node attached
it and polled it for ranges, and the resource read them from the `File`. A lease is that design
inside the library. The caller keeps the value, the node asks for regions at its own pace under a
window, and the limits, the timeouts and the end of the transfer are the library's. Nobody writes
or attaches a resource per file.

## Goals and non-goals

Goals:

* A browser sends a file of any size the node accepts without reading it whole into memory.
* A node receives it without holding more than a chunk, and refuses a file that is too large
  before any byte moves.
* A node sends a file from disk without loading it, and a browser saves it without one
  contiguous copy.
* The caller sees progress.
* Other calls on the same connection keep being answered during a transfer.

Non-goals:

* Resuming a transfer on a new connection, and content addressing or deduplication.
* A file as an event argument, a stream item or a property value. Heads are not valid there
  (`tensor-arguments.md`, decision 4), and a property that is a large `UInt8` tensor is
  `tensor-large.md`.
* Files above what a library can describe: 2^31 - 1 bytes in .NET (one tensor), 2^32 - 2 in
  esiur-ts (one dimension).
* Compression. Leases are not compressed today; `tensor-compression.md` places it after 4.0.
* File names, media types and hashes on the wire. They are ordinary arguments.

## What existed before

Read in the code on 2026-12-14 and confirmed by the tests of 2026-12-15:

* `UInt8` is a tensor element type (`byte`, `Uint8Array`). A `byte[]` is accepted where a `UInt8`
  tensor is declared (`tensor-type.md`, "Casting").
* A tensor argument above the peer's `MaximumAllocationSize` is sent as a head and leased; the
  caller serves reads until the call ends. Chunks are at most 1 MiB, four reads at a time.
* A parameter declared `TensorLease<byte>` gets the handle and nothing is loaded. Such a
  parameter is not counted in `MaximumArgumentLoad`. `[MaximumBytes]` bounds it, checked from the
  head before any read. (Not for an argument sent inline: corrected, see "Safety".)
* `TensorLease.GetRegion(offset, size)` and `Load(progress)` in .NET; the same in esiur-ts.
* A result above the limits is answered `Leased`; `_InvokeLeased` (.NET) and `invokeLeased`
  (esiur-ts) give the caller handles and load nothing.
* `[Stream]` functions in pull mode, with `PullStream`, in both libraries.

And what stopped short, until this work:

* `Tensor<T>` in .NET is a `Memory<T>`, and `Tensor` in esiur-ts is a typed array. An owned
  lease held a `Tensor`. So a browser must call `file.arrayBuffer()` first, and a node that
  returns a file must read it whole.
* A result lease is copied when it is registered (`LeaseCopies` `Results`, the default): a leased
  50 MB download is 100 MB on the node until it is released.
* Nothing wrote a lease to a stream. An application wrote the loop over `GetRegion`.

## Upload

```csharp
[Export]
public async AsyncReply<long> Upload(
    string name,
    [MaximumBytes(50 * 1024 * 1024)] TensorLease<byte> content,
    EpConnection sender)
{
    var user = sender.RequireUser();
    var path = store.PathFor(user, name, out var id);    // the application's path, never the peer's
    try
    {
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                         1, FileOptions.Asynchronous))
            await content.CopyToAsync(file);              // decision 6
        return id;
    }
    catch
    {
        File.Delete(path);                                // TransferFailed: a partial file
        throw;
    }
}
```

A .NET caller sends a file without loading it:

```csharp
using var source = TensorLease.FromFile(path);           // decision 3
var id = await files.Upload(name, source, new EpCallOptions
{
    LeaseProgress = (sent, total) => Report(sent, total),
});
```

esiur-ts:

```ts
const id = await files.callWith("Upload", [file.name, file], {   // a Blob becomes a TensorSource
  onLeaseProgress: (sent, total) => setProgress(sent / total),   // decisions 3 and 6
});
```

What happens, all of it as `tensor-arguments.md` says:

1. The caller sends the call with a head: `UInt8`, shape `[size]`. The lease is registered first.
   A source of length 0 has no head; it is sent inline as an empty tensor.
2. The node applies the `Execute` managers, then checks the head against `[MaximumBytes]`. A file
   that is too large is answered `ParserLimitExceeded` and no byte has moved.
3. The function reads regions. Each `GetLeaseRegion` is answered from the source: from the array,
   or from the file at that offset.
4. The reply ends the lease, and the caller closes the source. If the caller gives up,
   `LeaseEnded` stops the node's reads with `TransferFailed`, and the function removes what it
   wrote.

A function that wants the bytes whole and small declares `Tensor<byte>` or `byte[]` and is counted
in `MaximumArgumentLoad`.

## Download

Two forms. The table is the reason for decision 5.

| | Pull stream of `byte[]` | Leased result |
|---|---|---|
| Implemented | yes | yes, from memory or from a file or stream |
| Node memory | one chunk | none from a source; the file twice from memory (`LeaseCopies`) |
| Size known first | only if the function returns it another way | yes, in the head |
| Read out of order, or part of it | no | yes |
| Round trips | one per chunk, one at a time | one per chunk, four at a time |
| Lives after the call | no | until released or `LeaseIdleTimeout` (60 s) |

Leased, with decisions 3 and 6:

```csharp
[Export]
public TensorSource Download(long id, EpConnection sender)
    => TensorLease.FromFile(store.PathFor(sender.RequireUser(), id));
```

```csharp
// .NET caller: the handle, copied to a file under the window.
var lease = (TensorLease<byte>)await files._InvokeLeased(index, new object[] { id });
try
{
    using var file = File.Create(target);
    await lease.CopyToAsync(file, (copied, total) => Report(copied, total));
}
finally { lease.Release(); }
```

```ts
const lease = await files.invokeLeased("Download", id);   // esiur-ts
const blob = await lease.toBlob({ type, onProgress });   // chunks become Blob parts
```

A browser collects chunks as `Blob` parts, which need no contiguous 50 MB buffer. The handle is
released when `toBlob` ends.

**Without the handle API** (`_Invoke`, or a generated method), a leased result is loaded whole
into a `Tensor<byte>`, up to the caller's `MaximumResultLoad`, and its lease released; above that
nothing is read, the lease is released, and the call fails `ParserLimitExceeded`
(`FileDownloadIntegrationTests`). It works, holds the file in memory, and is the right call for a
file the caller wants as bytes.

**A pull stream** is a `[Stream]` function that yields `byte[]` items (256 KiB in the tests) from a
`FileStream` it opens itself and closes in its `using`; the caller cancelling the stream stops the
reads and closes the file. It needs no lease, holds one item on the node, and is one item per
round trip.

`MaximumLeasedBytes` (256 MiB for a connection, 1 GiB for the process) counts the bytes an owner
holds. A lease from a source holds none and is counted as 0 bytes. A result source is one lease
against `MaximumLeases`; an argument source, like any argument lease, is not counted there.

## API

esiur-dotnet, as implemented:

* `TensorLease.FromFile(string path)` and
  `TensorLease.FromStream(Stream stream, long length, bool leaveOpen = false)` return a
  `TensorSource`: a rank-1 `UInt8` value read on demand, valid as a result, as an argument of a
  .NET caller, and anywhere in a record or tuple where a tensor may be leased. Declare a function
  that returns one as `TensorSource`; its type is `UInt8` tensor.
  * `FromFile` opens the file at once with `FileShare.Read`, so writers are refused while it is
    open. `FromStream` takes a readable, seekable stream; offsets count from its position when
    the source is made, and `leaveOpen` says whether the source disposes it.
  * `Length`, `Head` (null for length 0), `IsClosed`, `ServedBytes` (the furthest end served), and
    `Progress` (`(served, length)`, called as that end grows).
  * The library closes the source when its last lease ends: release, `LeaseIdleTimeout`, the end
    of the call it is an argument of, the connection closing, a reply that cannot be composed, a
    call that is never sent. `Dispose` closes a source no message has taken over, and does
    nothing to one that has.
* `TensorLease<byte>.CopyToAsync(Stream destination, Action<long,long>? progress = null,
  CancellationToken cancellationToken = default)`: regions of `TensorChunkSize`, at most
  `LeaseReadWindow` in flight, written in order. Rank 1 only. Cancelled, it throws at once and
  drops the reads in flight; the handle stays the caller's to release.
* `TensorLease<byte>.AsStream(bool releaseOnDispose = false)`: a read-only, forward-only `Stream`
  over the lease with the same read-ahead, for code that takes one. `Seek` and setting `Position`
  throw.
* `EpCallOptions.LeaseProgress`: `(served, total)` over the argument leases of one call, the
  furthest byte served of each, never going back.

esiur-ts:

* `TensorSource.fromBlob(blob)`: a rank-1 `UInt8` tensor whose elements are read on demand. A
  `Blob` or `File` given where a `UInt8` tensor is declared becomes one. It can only be an argument
  or a result; given where a head is not valid, it is refused before anything is sent.
* `TensorLease.toBlob({ type?, onProgress?, signal?, release? })` and `toStream({ release? })` (a
  `ReadableStream`, for Node and for `showSaveFilePicker`).
* `EpCallOptions.onLeaseProgress(served, total)` for the argument leases of a call, given with
  `EpResource.callWith(name, args, options)`.

An owner that serves from a source answers reads asynchronously. The owner's guard
(`MaximumPendingLeaseReads`, half the socket bound) is unchanged, and a reply being read counts
in it before the read starts. A read that fails at the source is answered `TransferFailed` and
ends the lease ("Facts for the other libraries").

## Limits that matter for files

All existing, none new:

| | Default | Effect |
|---|---|---|
| `[MaximumBytes]` on the parameter | none | the application's size limit, before any read |
| `TensorChunkSize` | 1 MiB | bytes per read |
| `LeaseReadWindow` | 4 | reads at a time; with the chunk size, 4 MiB queued at most |
| `LeaseStallTimeout` | 30 s | a read with no progress fails the transfer |
| `LeaseIdleTimeout` | 60 s | a result nobody reads ends |
| `MaximumLeases` | 1024 | result leases of a connection |
| `MaximumResultLoad` | 256 MiB | what a caller without the handle API loads whole |

A transfer in either direction counts as a sign of life, so keep-alive (`KeepAliveTime`, 30 s,
`connection-state.md`) does not end a connection that is busy with one.

## Safety

What an application that moves files must do itself. The library enforces the limits above and
nothing about where a file comes from or goes to.

* **Declare `[MaximumBytes]` on every lease parameter.** A `TensorLease` parameter is not counted
  in `MaximumArgumentLoad`, so without it an authorized peer can send as much as a tensor holds,
  2^31 - 1 bytes, for the function to copy to disk, and a few calls fill it. esiur-dotnet logs a
  warning (`Global.Log`, source `TypeDef`) when it builds the type of a resource with such a
  parameter. The maximum holds for an argument sent inline too, not only for a head: a tensor
  under `MaximumAllocationSize` that is above the declared maximum is refused
  `ParserLimitExceeded` before the function runs.
* **The path given to `FromFile` comes from the application, never from a peer.** A function that
  takes a name from its arguments maps it to a path it chose (an identifier in a table, a
  directory it owns and a name it checked), or a peer reads any file the node's process can.
  The same for the stream given to `FromStream`.
* **Remove a partial file when the transfer fails.** The function runs while it reads. When the
  caller gives up or the connection closes, its next read throws `TransferFailed`, and what it
  wrote so far is the function's to delete, in a `catch` or a `finally`.
* **The function is the access check.** Lease reads are not seen by the permission managers
  (`tensor-arguments.md`, decision 3). The `Execute` check of `Upload` or `Download` admits the
  call; the function decides who may write or read which file before it leases or reads
  anything.
* **A transfer delays other calls by up to the window.** Replies on a connection are sent in
  order, so a small call waits behind at most `LeaseReadWindow` × `TensorChunkSize` bytes of
  regions already queued: 4 MiB by default, three seconds at 10 Mbit/s. On slow links lower
  `LeaseReadWindow`, or move transfers to a second connection.
* **The ceiling is 2^31 - 1 bytes** in esiur-dotnet, one tensor, and a source longer than that
  is refused when it is made. Larger files are split by the application into calls of their own.

## Alternatives

* **A resource on the client that the node polls** (the Esiur 2 design). Works on version 2 as
  it did, and needs the client to host a warehouse, the node to attach a resource per file, and
  the application to do the limits and the cleanup. A lease is this without the resource.
* **A `File` or `Blob` data type.** A second "large value" beside the tensor, with its own head,
  codec and limits in four libraries, for a value that is already `UInt8[n]`.
* **A push stream as an argument.** New on the wire, needs credit so a fast sender does not fill
  the node, and cannot be read in part.
* **Many calls of `byte[]` chunks.** Works today with no library change; the application does
  the session, the order, the cleanup and the limit, and a lost call leaves a partial file.
* **Keeping HTTP for files.** A second listener path and a second way to authenticate, which is
  what the application is leaving.

## Compatibility

Nothing on the wire changes. A peer of any version 2 build serves and reads such a lease as it
does a tensor. Python and Go need nothing to interoperate; `from_file` there can come when
someone needs it.

## Conformance

* Interop, esiur-ts to esiur-dotnet and back, against the node in "Facts for the other
  libraries": a 50 MiB `UInt8` argument to a `TensorLease<byte>` parameter, written to disk and
  compared by hash; the same above `[MaximumBytes]`, refused before any read; the caller giving up
  half way; the connection closing half way. Done in esiur-ts (`interop/file-transfer.test.ts`).
* The same from a `Blob` source, with the page's memory not growing by the file (measured in Node
  with a file-backed `Blob`), and a `FromFile` result read whole and in part. The .NET half is
  done.
* A call on the same connection during a transfer is answered within the window's bound. Done in
  .NET (`TwoTransfersOnOneConnection_BothComplete_AndASmallCallIsAnsweredMeanwhile`).

In esiur-dotnet the tests are `Tests/Unit/Integration/File*IntegrationTests.cs` and
`Tests/Unit/FileTransferWarningTests.cs`.

## Decisions made in the .NET implementation

What the accepted decisions left open, and what esiur-dotnet chose. esiur-ts can choose
differently where the wire is not involved; where it is, "Facts for the other libraries" says so.

1. **The owner's value is `TensorSource`, not a `TensorLease<byte>`.** `TensorLease<T>` is the
   holder's handle of a lease it was given; a file the owner offers is another thing, with a
   length, a progress callback and a lifetime the library manages. A function that returns a
   file declares `TensorSource`; its type is a `UInt8` tensor, so the type definition a peer sees
   is what it would be for `Tensor<byte>`.
2. **One file handle, reads one at a time.** The library targets netstandard2.0, which has no
   positional file reads (`RandomAccess`) and no `Memory` overloads on `Stream`, so a source keeps
   one `FileStream` and serialises seek-and-read under a lock. Reads of different sources run in
   parallel. The window keeps at most four reads waiting on one source; measured below, it is not
   the bottleneck. The draft's question of a memory-mapped file as a tensor's data was not needed.
3. **A source is counted by references.** The first lease takes over the maker's reference,
   later ones (the same source in two results, or forwarded by a relay) add one, and the last to
   end closes it. Every way a lease ends closes it, and so does every path where a call or reply
   that took a source is not sent. `Dispose` closes a source no message took over and is a no-op
   after: a `using` around a source passed to a call is safe.
4. **A source of length 0 is sent inline** as an empty `UInt8` tensor, because a head of no
   elements is not valid. Its file is closed at once. It arrives as any file does: a
   `TensorLease<byte>` parameter gets a handle that holds no lease, with the shape `[0]`, which
   loads, copies and streams 0 bytes, and a field of a returned record or an element of a returned
   tuple is the empty tensor.
5. **A source above 2^31 - 1 bytes is refused when it is made**, before it is offered, with
   `ArgumentOutOfRangeException`.
6. **Accounting.** A source counts 0 bytes against `MaximumLeasedBytes` and
   `MaximumArgumentLoad` planning, one lease against `MaximumLeases` as a result, and none as an
   argument (an argument lease never counts there). A reply being read from a source is counted
   in the sender guard from before the read starts, so reads in progress cannot overfill the
   socket.
7. **A read that fails at the source** (an I/O error, or the file now shorter than its length) is
   logged on the owner as a warning with the exception, answered Management `TransferFailed` with
   "Lease {id} could not be read at its source." and no exception text (which can hold paths),
   and the lease is ended with `LeaseEnded` `TransferFailed`. The reads waiting behind it are
   answered `LeaseNotFound`, as for any ended lease.
8. **Progress is the furthest end served**, not a sum of bytes sent: a region read twice is not
   counted twice, and the value never goes back. `TensorSource.Progress` reports one source;
   `EpCallOptions.LeaseProgress` the argument leases of one call against their total.
   `CopyToAsync`'s own callback counts bytes written.
9. **`CopyToAsync` does not release the handle**, cancelled or not; the caller does, as with
   `GetRegion`. `AsStream(releaseOnDispose: true)` releases it when the stream is disposed.
10. **A source returned to its owner** in a later call reads from the file: a `TensorLease`
    parameter gets a handle over the source with no lease, and a `Tensor<byte>` parameter loads it
    whole, counted in `MaximumArgumentLoad`.
11. **`[MaximumBytes]` is enforced for inline arguments too.** A tensor under
    `MaximumAllocationSize` travels without a head, and the check was only on heads, so a
    `[MaximumBytes(1024)]` parameter received up to 4 MiB. The node now checks bound arguments
    and answers `ParserLimitExceeded` in the same words. A handle over a returned own lease is
    checked as well, because the binder cannot tell it from an inline tensor. Node-side only; the
    wire is unchanged.
12. **A lease parameter without `[MaximumBytes]` is warned about, not refused**, when the
    resource's type is built (`Global.Log`, source `TypeDef`, `Warning`). Refusing would break
    applications that bound the size another way.
13. **Where heads are not valid** (an event argument, a stream item, a property), a source is not
    a value, and the library does not close a source it was given there.

## Measured

On one machine over loopback, Release build, both peers in one process, one run each
(2026-12-15). A first run after a build is slower: the first encrypted transfer took 4.2 s.

| Transfer | Time | Rate | Node memory |
|---|---|---|---|
| Upload 50 MiB, region loop over `GetRegion` (decision 2, no library change) | 357 ms; 990 ms on a later run | 140 MiB/s; 50 MiB/s | |
| Upload 50 MiB from `FromFile`, node using `CopyToAsync` | 370 ms | 135 MiB/s | |
| Download 50 MiB from `FromFile`, region loop | 662 ms | 75 MiB/s | +2.0 MiB managed at half way |
| Download 50 MiB from `FromFile`, `CopyToAsync` | 445 ms | 112 MiB/s | +6.0 MiB; never more than 4 reads outstanding |
| Download 50 MiB, pull stream of 256 KiB items | 352 ms | 142 MiB/s | one item |
| Download 20 MiB loaded whole, no handle API | 143 ms | | the file |
| Download 20 MiB, encrypted, `CopyToAsync`, from a file | 663 ms | 30 MiB/s | |
| The same from memory | 336 ms | 60 MiB/s | |
| 12 small calls during two 40 MiB transfers on one connection | median 25 ms, max 91 ms | | |

The node memory of a download from a file does not grow with the file: before this work the same
50 MiB result held 100 MiB until released. On an encrypted connection the cipher, not the file,
bounds throughput.

## Corrections to the draft

* The download example returned `TensorLease<byte>` from `FromFile`. It returns a
  `TensorSource`, and the function declares that (decision 1 above).
* `FromStream(stream, length)` is `FromStream(stream, length, leaveOpen = false)`, and reads from
  the stream's position when the source is made, not from 0.
* `[MaximumBytes]` was said to bound a lease parameter; it bounded only a leased argument, not
  one sent inline. Fixed (decision 11 above).
* A source was said to count one lease against `MaximumLeases`. Only as a result.
* "Compression: `tensor-compression.md` covers leases if it is wanted": leases are not compressed
  today, and that document places it after 4.0. Not tested.
* The .NET handle API is `_InvokeLeased`, not `InvokeLeased`.
* "The file is opened with sharing that refuses writers, which is how decision 4 is kept on
  Windows; on other systems it is the caller's word": true, with the detail that .NET's sharing
  on Linux and macOS is an advisory lock that other programs need not honour. A file that shrinks
  anyway fails its reads (decision 7 above); one that changes in place is not detected.

## Not checked

* A browser. esiur-ts checked a `UInt8` argument of 50 MiB to a `TensorLease<byte>` parameter from
  Node, also given as a plain `Uint8Array`.
* Files above 2 GiB (refused by design), slow links (the window's delay is computed, not
  measured), and Linux or macOS (all runs were on Windows).
* Compression of leases (not implemented).
* Python and Go.

## Facts for the other libraries

esiur-ts follows these; they are here for Python and Go when they want `from_file`. Everything here is pinned by
a test in esiur-dotnet.

### Wire identity

A lease served from a source is byte for byte the lease of the same bytes in memory: the `Leased`
reply with the head `UInt8[n]`, then region replies of at most `TensorChunkSize`, identical
packets. Pinned by
`FileSourceIntegrationTests.ASourceLease_IsIndistinguishableOnTheWire_FromATensorLease`, which
serves 3 MiB from a stream and from a `Tensor<byte>` and compares every packet. No reader needs to
know a lease came from a file, and a peer of any version 2 build reads one.

### Behaviours to mirror

These are what a peer observes; a second implementation should give the same answers.

* **Empty**: a source of 0 bytes is sent inline as an empty `UInt8` tensor, shape `[0]`, never
  leased.
* **Read failure**: a region the source cannot give (an I/O error, or the file now shorter) is
  answered Management `TransferFailed` with the message "Lease {id} could not be read at its
  source." and nothing of the exception; then the owner sends `LeaseEnded` with `TransferFailed`
  for that lease, and later reads of it are answered `LeaseNotFound`.
* **`[MaximumBytes]`** refuses an argument above it with Management `ParserLimitExceeded` before
  the function runs, whether it came as a head or inline. The message is
  "Argument `{name}` of `{function}` is declared at most {n} bytes and cannot hold {head} ({bytes}
  bytes)."
* **Never copied**: a source lease is served by reference whatever `LeaseCopies` says.
* **Accounting**: a source counts 0 bytes against the owner's leased-bytes bounds; a result source
  is one lease against `MaximumLeases`, an argument source none.
* **Lifetime**: the owner closes the source when its lease ends by any means (release, idle
  timeout, the end of the call it was an argument of, the connection closing), and when a call or
  reply carrying it is never sent.
* **Progress**: the furthest byte served, never decreasing, against the total of the call's
  argument leases.
* **Copy helper**: regions of the chunk size, at most the read window in flight, written in
  order; cancellation fails at once and leaves the handle unreleased.
* **Return to owner**: a source lease handed back to its owner is read from the source, not from
  a copy.

### The interop node

`Tests/Unit/Integration/FileProbe.cs` is the node for the other libraries. esiur-ts has a copy
at `esiur-ts/interop/FileProbe.cs` and puts it at `sys/files` (`await wh.Put("sys/files", new
FileProbe());` in `Program.cs`). `FileProbeIntegrationTests.TheFileProbe_AnswersAsTheDocumentSays` calls it from
.NET with what the tests of the other libraries should expect:

* `Upload("a.bin", 50 MiB)` answers `"{sha256 hex, lower case}:{length}"` of what it wrote, and
  `Exists("a.bin")` is then true.
* `SmallUpload("b.bin", 1025 bytes)` fails `ParserLimitExceeded` (inline or leased), `Exists`
  stays false, and `LastError()` stays `""`, because the function never ran.
* A caller that gives up or a connection that closes during `Upload` leaves no file, and
  `LastError()` is `"TransferFailed"` (or the exception's type name).
* `Download(n)` is a file of n bytes where byte i is `i % 251`, served from disk: 50 MiB read whole
  matches by hash, the region `[250, 3)` is `250, 0, 1`, and `Download(0)` is an empty tensor,
  inline.
* `DownloadStream(n)` pulls the same bytes as items of 256 KiB: `1 MiB + 5` gives four items of
  262144 and one of 5.

The probe keeps its files in a folder `esiur-file-probe-{guid}` under the temporary directory and
does not delete it; the test runner should.

```csharp
using System.Security.Cryptography;
using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Interop;

// Files as arguments and return values across runtimes (docs/file-transfer.md).
[Resource]
public partial class FileProbe
{
    const int MiB = 1024 * 1024;

    readonly string folder = Path.Combine(Path.GetTempPath(), "esiur-file-probe-" + Guid.NewGuid().ToString("N"));
    string lastError = "";

    public FileProbe() => Directory.CreateDirectory(folder);

    /// <summary>Byte i of a download of n bytes is i % 251.</summary>
    public static byte[] Content(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
            bytes[i] = (byte)(i % 251);
        return bytes;
    }

    /// <summary>"sha256 in lower-case hex:length".</summary>
    public static string Describe(Stream stream)
        => $"{Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()}:{stream.Length}";

    string Store(string name)
    {
        // The name is the peer's: only a plain file name is taken.
        if (name != Path.GetFileName(name) || name.Length == 0)
            throw new ArgumentException("A plain file name is expected.");
        return Path.Combine(folder, name);
    }

    /// <summary>Writes the lease to a file and gives back "sha256:length"; a partial file is deleted.</summary>
    [Export]
    public async AsyncReply<string> Upload(string name, [MaximumBytes(64 * MiB)] TensorLease<byte> content)
    {
        var path = Store(name);

        try
        {
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
                await content.CopyToAsync(file);

            using var written = File.OpenRead(path);
            return Describe(written);
        }
        catch (Exception ex)
        {
            File.Delete(path);
            lastError = ex is AsyncException remote ? remote.Code.ToString() : ex.GetType().Name;
            throw;
        }
    }

    /// <summary>The same with a limit of 1024 bytes.</summary>
    [Export]
    public AsyncReply<string> SmallUpload(string name, [MaximumBytes(1024)] TensorLease<byte> content)
        => Upload(name, content);

    /// <summary>Whether an upload left a file of that name.</summary>
    [Export]
    public bool Exists(string name) => File.Exists(Store(name));

    /// <summary>What the last failed upload failed with ("TransferFailed", ...); "" when none failed.</summary>
    [Export]
    public string LastError() => lastError;

    string Made(int length)
    {
        var path = Path.Combine(folder, $"download-{length}.bin");
        if (!File.Exists(path))
            File.WriteAllBytes(path, Content(length));
        return path;
    }

    /// <summary>A file of <paramref name="length"/> bytes of <see cref="Content"/>, served from disk.</summary>
    [Export]
    public TensorSource Download(int length) => TensorLease.FromFile(Made(length));

    /// <summary>The same file as items of 256 KiB, pulled.</summary>
    [Export]
    public async IAsyncEnumerable<byte[]> DownloadStream(int length, InvocationContext context)
    {
        using var file = new FileStream(Made(length), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);

        while (file.Position < file.Length)
        {
            var chunk = new byte[(int)Math.Min(256 * 1024, file.Length - file.Position)];
            var done = 0;
            while (done < chunk.Length)
            {
                var read = await file.ReadAsync(chunk.AsMemory(done), context.CancellationToken);
                if (read == 0)
                    throw new EndOfStreamException();
                done += read;
            }
            yield return chunk;
        }
    }
}
```
