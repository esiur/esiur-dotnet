# Files as arguments and return values

Status: proposed, not implemented. Drafted 2026-12-14 from the port of a browser application
(Coda.Mail) that uploads and downloads attachments of up to 50 MB. **No wire change.** A file is a
rank-1 `UInt8` tensor, and `tensor-arguments.md` already moves a tensor of any size as a head and
a lease. What is missing is in the libraries: a tensor can only be an array in memory, and nothing
copies a lease to or from a stream.

## Decisions for the owner

1. **A file is a rank-1 `UInt8` tensor, moved by a lease.** No new data type, request, reply or
   feature number. Recommended over a file type of its own, a push stream of chunks as an
   argument, and a resource on the client that the node polls ("Alternatives").
2. **Upload: a leased argument the function reads as a handle.** The function declares
   `TensorLease<byte>` and copies it to where it belongs, a chunk at a time. This works with what
   is implemented today, as far as the code reads; it has not been run at 50 MB from a browser
   ("Not checked").
3. **A lease may be served from a source that is not in memory.** New in each library: an owner
   can lease a `Blob` or `File` (esiur-ts) or a file on disk (esiur-dotnet) and answer each
   `GetLeaseRegion` by reading that range. Recommended. Without it an upload holds the whole file
   in the page's memory and a leased download holds it twice on the node.
4. **Such a source must not change while it is leased, and is never copied.** `LeaseCopies` does
   not apply to it. A `Blob` cannot change. For a file on disk the caller of the API says so, as
   with `LeaseCopies` `None`. Follows from 3.
5. **Download: both forms are supported, and the leased result is the recommended one once 3
   exists.** Until then a pull stream of `byte[]` chunks, which is implemented in both libraries
   and holds one chunk on the node. See "Download".
6. **Helpers on the handle**: copy to a stream with progress (.NET), collect into a `Blob`
   (esiur-ts). Small, and they keep every application from writing the chunk loop.
7. **Nothing for resuming after a lost connection.** A lease ends with its session
   (`tensor-arguments.md`, non-goals), and the call is made again. Recommended for 4.0.
8. **When.** 2 needs only a test and a page of documentation, before 4.0.0. 3 to 6 are API
   additions that break nothing and can come in 4.0 or after it.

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
* Compression. `tensor-compression.md` covers leases if it is wanted.
* File names, media types and hashes on the wire. They are ordinary arguments.

## What exists today

Read in the code on 2026-12-14, not run for files:

* `UInt8` is a tensor element type (`byte`, `Uint8Array`). A `byte[]` is accepted where a `UInt8`
  tensor is declared (`tensor-type.md`, "Casting").
* A tensor argument above the peer's `MaximumAllocationSize` is sent as a head and leased; the
  caller serves reads until the call ends. Chunks are at most 1 MiB, four reads at a time.
* A parameter declared `TensorLease<byte>` gets the handle and nothing is loaded. Such a
  parameter is not counted in `MaximumArgumentLoad`. `[MaximumBytes]` bounds it, checked from the
  head before any read.
* `TensorLease.GetRegion(offset, size)` and `Load(progress)` in .NET; the same in esiur-ts.
* A result above the limits is answered `Leased`; `InvokeLeased` gives the caller handles and
  loads nothing.
* `[Stream]` functions in pull mode, with `PullStream`, in both libraries.

And what stops short:

* `Tensor<T>` in .NET is a `Memory<T>`, and `Tensor` in esiur-ts is a typed array. An owned
  lease holds a `Tensor`. So a browser must call `file.arrayBuffer()` first, and a node that
  returns a file must read it whole.
* A result lease is copied when it is registered (`LeaseCopies` `Results`, the default): a leased
  50 MB download is 100 MB on the node until it is released.
* Nothing writes a lease to a stream. An application writes the loop over `GetRegion`.

## Upload

```csharp
[Export]
public async AsyncReply<long> Upload(
    string name,
    [MaximumBytes(50 * 1024 * 1024)] TensorLease<byte> content,
    EpConnection sender)
{
    var user = sender.RequireUser();
    await using var file = store.Create(user, name, out var id);
    await content.CopyToAsync(file);          // decision 6
    return id;
}
```

```ts
const id = await files.Upload(file.name, Tensor.fromBlob(file), {
  onLeaseProgress: (sent, total) => setProgress(sent / total),   // decisions 3 and 6
});
```

What happens, all of it as `tensor-arguments.md` says:

1. The caller sends the call with a head: `UInt8`, shape `[size]`. The lease is registered first.
2. The node applies the `Execute` managers, then checks the head against `[MaximumBytes]`. A file
   that is too large is answered `ParserLimitExceeded` and no byte has moved.
3. The function reads regions. Each `GetLeaseRegion` is answered from the source: today from the
   array, with decision 3 from `file.slice(a, b).arrayBuffer()`.
4. The reply ends the lease. If the caller gives up, `LeaseEnded` stops the node's reads with
   `TransferFailed`, and the function removes what it wrote.

The function runs while it reads, so it must clean up a partial file on `TransferFailed`. A
function that wants the bytes whole and small declares `Tensor<byte>` or `byte[]` and is counted
in `MaximumArgumentLoad`.

## Download

Two forms. The table is the reason for decision 5.

| | Pull stream of `byte[]` | Leased result |
|---|---|---|
| Implemented | yes | yes, from memory; from a file with decision 3 |
| Node memory | one chunk | the file twice today; none with decisions 3 and 4 |
| Size known first | only if the function returns it another way | yes, in the head |
| Read out of order, or part of it | no | yes |
| Round trips | one per chunk, one at a time | one per chunk, four at a time |
| Lives after the call | no | until released or `LeaseIdleTimeout` (60 s) |

Leased, with decisions 3 and 6:

```csharp
[Export]
public TensorLease<byte> Download(long id, EpConnection sender)
    => TensorLease.FromFile(store.PathFor(sender.RequireUser(), id));
```

```ts
const lease = await files.invokeLeased("Download", id);
const blob = await lease.toBlob({ type, onProgress });   // chunks become Blob parts
```

A browser collects chunks as `Blob` parts, which need no contiguous 50 MB buffer. The handle is
released when `toBlob` ends.

`MaximumLeasedBytes` (256 MiB for a connection, 1 GiB for the process) counts the bytes an owner
holds. A lease from a file holds none; decision 4 counts it as 0 bytes against those bounds and
still as one lease against `MaximumLeases`.

## API

esiur-ts:

* `Tensor.fromBlob(blob)`: a rank-1 `UInt8` tensor whose elements are read on demand. Reading
  `data` on it throws; it can only be an argument or a result. Anything it is given outside a
  position where a head is valid fails locally, as an oversized tensor does.
* `TensorLease.toBlob({ type?, onProgress?, signal? })` and `toStream()` (a `ReadableStream`,
  for Node and for `showSaveFilePicker`).
* A progress callback for the argument leases of a call: bytes served so far and the total.

esiur-dotnet:

* `TensorLease.FromFile(path)` and `FromStream(stream, length)` for a seekable stream: a
  result, or an argument of a .NET caller, served by reading ranges. The file is opened for
  reading with sharing that refuses writers, which is how decision 4 is kept on Windows; on
  other systems it is the caller's word.
* `TensorLease<byte>.CopyToAsync(Stream, progress?, cancellationToken?)`: sequential regions
  under the connection's window.
* `TensorLease<byte>.AsStream()`: a read-only, forward-only `Stream` over the lease, for code
  that takes one.

An owner that serves from a source answers reads asynchronously. The owner's guard
(`MaximumPendingLeaseReads`, half the socket bound) is unchanged; a read that fails at the
source is answered `TransferFailed` and ends the lease.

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

The window is what other calls on the connection wait behind: on a 10 Mbit/s link 4 MiB is three
seconds. An application on slow links lowers `LeaseReadWindow`, or opens a second connection for
transfers. A `KeepAlive` must be answered in 10 s.

Lease reads are not seen by the permission managers (`tensor-arguments.md`, decision 3). The
`Execute` check of `Upload` or `Download` is the permission, and the function checks who may
read which file.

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

* Interop, esiur-ts to esiur-dotnet and back: a 50 MiB `UInt8` argument to a `TensorLease<byte>`
  parameter, written to disk and compared by hash; the same above `[MaximumBytes]`, refused
  before any read; the caller giving up half way; the connection closing half way.
* With decision 3: the same from a `Blob` source, with the page's memory not growing by the file
  (measured in Node with a file-backed `Blob`), and a `FromFile` result read whole and in part.
* A call on the same connection during a transfer is answered within the window's bound.

## Not checked for this draft

* None of this was run. That a `UInt8` argument of 50 MiB from esiur-ts reaches a
  `TensorLease<byte>` parameter in .NET is read from the design and the code, and the first
  conformance item is the test of it.
* How esiur-ts behaves when a `Uint8Array` is given where the declared type is a lease handle
  (it encodes by declared type since the browser-client work; the lease-handle case was not
  read).
* Whether a `Memory<byte>` over a memory-mapped file already works as a .NET tensor's data, which
  would give `FromFile` for arguments with little new code.
* Python and Go.
