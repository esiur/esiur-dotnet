using System;
using System.Collections;
using System.Collections.Generic;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Misc;
using Esiur.Resource;

namespace Esiur.Protocol;

// The tensor state of a proxy: properties the node sent without their elements, loading them
// in chunks, reading and writing regions, and the region deltas of a reattach
// (docs/tensor-large.md, docs/tensor-region-writes.md, docs/tensor-reattach.md).
public partial class EpResource : IDynamicRegionResource
{
    // A tensor that is being filled, or a box of a loaded tensor that is being fetched again.
    sealed class TensorLoad
    {
        internal ushort Index;
        internal Tensor Buffer;
        // False when the buffer is the tensor the property already holds and only boxes of it
        // are fetched, after a region that was too large to send.
        internal bool Whole;
        internal readonly Queue<(int[] Offset, int[] Size)> Pending = new();
        internal int Outstanding;
        internal long TotalBytes;
        internal long DoneBytes;
        // For a whole load of a ragged head, its descriptor and offsets: the buffer is its values
        // tensor, and the completed load is the ragged value (docs/tensor-ragged.md, "Properties,
        // heads and loading").
        internal RaggedHead Ragged;
    }

    sealed class LoadWaiter
    {
        // A tensor, or the ragged value of a ragged property.
        internal AsyncReply<object> Reply;
        internal Action<long, long> Progress;
    }

    // The offsets counter of each property (docs/tensor-ragged.md, "Properties, heads and
    // loading"): one more on every whole value and every head received for it, whatever the
    // state. Local, never sent; GetRows keys on it.
    readonly Dictionary<ushort, long> _offsetsCounters = new();

    // Inside the lock.
    void OffsetsChanged_NoLock(ushort index)
    {
        _offsetsCounters.TryGetValue(index, out var counter);
        _offsetsCounters[index] = counter + 1;
    }

    // One more on every change of definition (RebindDefinition): a read of rows in flight was
    // computed for the old layout. Inside the lock.
    long _definitionChanges;

    // Inside the lock.
    long OffsetsCounter_NoLock(ushort index)
        => _offsetsCounters.TryGetValue(index, out var counter) ? counter : 0;

    /// <summary>Whether the offsets of a property may have changed since its counter and the definition generation were taken.</summary>
    bool OffsetsMoved(ushort index, long counter, long definition)
    {
        lock (_tensorSync)
            return _definitionChanges != definition || OffsetsCounter_NoLock(index) != counter;
    }

    /// <summary>The tensor a region of a held value addresses: a tensor, or the values tensor of a ragged value.</summary>
    static Tensor ValuesOf(object value) => value as Tensor ?? (value as RaggedTensor)?.Values;

    /// <summary>A held value as the region messages name it: a ragged value with its values tensor.</summary>
    static string DescribeHeld(object value) => value is RaggedTensor ragged ? ragged.DescribeWithValues() : value?.ToString();

    /// <summary>
    /// The value a proxy holds after its values changed in place: a new tensor over the same
    /// buffer, or a ragged value with the same offsets over it, so that code comparing references
    /// sees a change.
    /// </summary>
    static object OverValues(object held, Tensor values)
        => held is RaggedTensor ragged ? ragged.WithValues(values) : values;

    readonly object _tensorSync = new();

    // Properties whose tensor the node holds and this proxy does not, or not yet.
    readonly Dictionary<ushort, TensorHead> _heads = new();
    readonly Dictionary<ushort, TensorLoad> _loads = new();
    readonly Dictionary<ushort, List<LoadWaiter>> _loadWaiters = new();
    // Properties LoadTensor was called for: later heads for them load too.
    readonly HashSet<ushort> _keepLoaded = new();

    /// <summary>The revision at which a property was last modified, as this proxy holds it.</summary>
    public ulong GetAge(string name)
    {
        var pt = Instance.Definition.GetPropertyDefByName(name)
            ?? throw new ArgumentException($"`{Instance.Definition.Name}` has no property `{name}`.", nameof(name));

        return Instance.GetAge(pt.Index) ?? 0;
    }

    /// <summary>
    /// The element type and shape of a tensor property whose elements this proxy does not
    /// hold; null when the property is loaded or holds no tensor.
    /// </summary>
    public TensorHead GetTensorHead(string name)
    {
        var pt = Instance.Definition.GetPropertyDefByName(name);

        if (pt == null)
            return null;

        lock (_tensorSync)
            return _heads.TryGetValue(pt.Index, out var head) ? head : null;
    }

    PropertyDef RequireProperty(string name)
    {
        if (_status == ResourceStatus.Destroyed)
            throw new Exception("Trying to access a destroyed object.");

        return Instance.Definition.GetPropertyDefByName(name)
            ?? throw new ArgumentException($"`{Instance.Definition.Name}` has no property `{name}`.", nameof(name));
    }

    // Inside the lock.
    bool Wanted_NoLock(ushort index, TensorHead head)
    {
        if (head.Length > int.MaxValue)
            return false;

        if (_keepLoaded.Contains(index) || _loadWaiters.ContainsKey(index))
            return true;

        var bound = _connection?.MaximumTensorSize ?? 0;
        return bound > 0 && head.ByteLength <= bound;
    }

    // Inside the lock. Replaces whatever load the property had.
    TensorLoad BeginLoad_NoLock(ushort index, TensorHead head)
    {
        if (head.Length > int.MaxValue)
            throw new InvalidOperationException(
                $"{head} has more elements than a tensor can hold here; read it with GetRegion.");

        var buffer = (Tensor)Activator.CreateInstance(
            Tensor.GetTensorClrType(head.ElementType), new object[] { (int[])head.ShapeArray.Clone() });

        // A ragged head loads its values tensor; its offsets came with it.
        var load = new TensorLoad
        {
            Index = index, Buffer = buffer, Whole = true, TotalBytes = head.ByteLength, Ragged = head.Ragged,
        };

        foreach (var chunk in TensorChunks.Plan(head.ShapeArray, buffer.ElementSize, _connection.ChunkBytes))
            load.Pending.Enqueue(chunk);

        _loads[index] = load;
        return load;
    }

    bool IsCurrent_NoLock(TensorLoad load)
        => _loads.TryGetValue(load.Index, out var current) && ReferenceEquals(current, load);

    void Pump(TensorLoad load)
    {
        while (true)
        {
            (int[] Offset, int[] Size) chunk;

            lock (_tensorSync)
            {
                if (!IsCurrent_NoLock(load)
                    || load.Pending.Count == 0
                    || load.Outstanding >= Math.Max(_connection.TensorFetchWindow, 1))
                    return;

                chunk = load.Pending.Dequeue();
                load.Outstanding++;
            }

            var offset = chunk.Offset;

            _connection.SendGetPropertyRegion(_instanceId, load.Index, offset, chunk.Size,
                (age, region) => OnChunk(load, offset, age, region),
                ex => OnChunkFailed(load, ex));
        }
    }

    // Runs in the order of the notifications of the connection. By that order the chunk holds
    // every modification up to its age, and every later one arrives after it and is written
    // over it, so the proxy only has to write what arrives.
    void OnChunk(TensorLoad load, int[] offset, ulong age, Tensor region)
    {
        lock (_tensorSync)
            if (!IsCurrent_NoLock(load))
                return;

        var index = load.Index;
        var held = Instance.GetAge(index) ?? 0;
        string reason = null;

        if (age != held)
            reason = $"is at revision {held} and a chunk of it was read at revision {age}";
        else if (region.ElementType != load.Buffer.ElementType)
            reason = $"is {load.Buffer} and cannot take a chunk of {region.ElementType}";
        else if (!TensorRegion.Fits(load.Buffer.ShapeArray, offset, region.ShapeArray))
            reason = $"is {load.Buffer} and {TensorRegion.DescribeMissing(offset, region.Shape)}";

        if (reason != null)
        {
            // A notification was lost, or the node answered something else. The load is
            // abandoned; the whole state brings a head, which starts it again if it is wanted.
            lock (_tensorSync)
                if (IsCurrent_NoLock(load))
                    _loads.Remove(index);

            Global.Log("EpResource:LoadTensor", LogType.Warning,
                $"Abandoned a load of `{Instance.Definition.Name}`: property " +
                $"`{Instance.Definition.GetPropertyDefByIndex(index)?.Name}` {reason}.");

            RequestResynchronization(index, Math.Max(age, held));
            return;
        }

        load.Buffer.AssignRegion(new TensorRegion(offset, region));

        bool done;
        long doneBytes, totalBytes;
        LoadWaiter[] waiters = null;

        lock (_tensorSync)
        {
            load.Outstanding--;
            load.DoneBytes += region.ByteLength;
            doneBytes = load.DoneBytes;
            totalBytes = load.TotalBytes;
            done = load.Pending.Count == 0 && load.Outstanding == 0;

            if (_loadWaiters.TryGetValue(index, out var list))
                waiters = list.ToArray();
        }

        if (waiters != null)
            foreach (var waiter in waiters)
                waiter.Progress?.Invoke(doneBytes, totalBytes);

        if (done)
            CompleteLoad(load);
        else
            Pump(load);
    }

    void OnChunkFailed(TensorLoad load, Exception exception)
    {
        List<LoadWaiter> waiters;
        var index = load.Index;

        lock (_tensorSync)
        {
            if (!IsCurrent_NoLock(load))
                return;

            _loads.Remove(index);
            _loadWaiters.TryGetValue(index, out waiters);
            _loadWaiters.Remove(index);

            // The tensor of an earlier revision must not read as the current one.
            if (load.Whole && _heads.ContainsKey(index) && _properties != null)
                _properties[index] = null;
        }

        if (waiters != null)
            foreach (var waiter in waiters)
                waiter.Reply.TriggerError(exception);

        // A box that could not be fetched leaves the copy behind in that box.
        if (!load.Whole && _status != ResourceStatus.Destroyed && _status != ResourceStatus.Suspended)
            RequestResynchronization(index, Instance.GetAge(index) ?? 0);
    }

    void CompleteLoad(TensorLoad load)
    {
        List<LoadWaiter> waiters;
        object value;
        var index = load.Index;

        lock (_tensorSync)
        {
            if (!IsCurrent_NoLock(load))
                return;

            _loads.Remove(index);

            if (load.Whole)
                _heads.Remove(index);

            // A new object over the same buffer, so that code comparing references sees a change.
            // A ragged head's load is the ragged value of its offsets over the buffer.
            value = load.Whole
                ? load.Ragged != null ? RaggedTensor.OfHead(load.Ragged, load.Buffer) : load.Buffer
                : OverValues(_properties[index], load.Buffer.WithSameBuffer());
            _properties[index] = value;

            _loadWaiters.TryGetValue(index, out waiters);
            _loadWaiters.Remove(index);
        }

        var pt = Instance.Definition.GetPropertyDefByIndex(index);

        if (pt != null)
        {
            var cursor = new ResourceCursor(Instance.Generation, Instance.GetAge(index) ?? 0);
            Instance.ApplyRemotePropertyModification(pt, value, cursor,
                Instance.GetModificationDate(index) ?? DateTime.UtcNow);
            DispatchListeners(_propertyListeners, index, value);
        }

        if (waiters != null)
            foreach (var waiter in waiters)
                waiter.Reply.Trigger(value);
    }

    /// <summary>
    /// Takes a whole value, or a head, as the state of a property. It ends a load that is in
    /// flight: an inline value makes the property loaded, a head makes it unloaded and starts a
    /// new load when the tensor is wanted. Returns what the property reads as; a load that was
    /// started is in <paramref name="started"/> and has to be pumped by the caller.
    /// </summary>
    object TakeState(ushort index, object value, out TensorHead head, out TensorLoad started)
    {
        head = value as TensorHead;
        started = null;
        List<LoadWaiter> waiters = null;
        object visible;

        lock (_tensorSync)
        {
            _loads.Remove(index);

            // A whole value or a head: the only way the offsets of a ragged property change.
            OffsetsChanged_NoLock(index);

            if (head == null)
            {
                _heads.Remove(index);
                _properties[index] = value;
                visible = value;

                if (_loadWaiters.TryGetValue(index, out waiters))
                    _loadWaiters.Remove(index);
            }
            else
            {
                _heads[index] = head;

                if (Wanted_NoLock(index, head))
                {
                    // The previous tensor stays readable until the new one is complete.
                    started = BeginLoad_NoLock(index, head);
                }
                else
                {
                    _properties[index] = null;
                }

                visible = _properties[index];
            }
        }

        if (waiters != null)
        {
            foreach (var waiter in waiters)
            {
                if (value is Tensor || value is RaggedTensor)
                    waiter.Reply.Trigger(value);
                else
                    waiter.Reply.TriggerError(new InvalidOperationException("The property no longer holds a tensor."));
            }
        }

        return visible;
    }

    /// <summary>
    /// What a head has to match for the declaration of its property. A ragged head is checked as
    /// the ragged value it stands for (docs/tensor-ragged.md, "Heads").
    /// </summary>
    static string DescribeHeadMismatch(PropertyDef pt, TensorHead head)
    {
        if (pt?.ValueType is TruTensor declared && head.Ragged == null && !declared.Accepts(head.ElementType, head.ShapeArray))
            return $"is declared {declared} and cannot hold {head}";

        if (pt?.ValueType is TruTensor || pt?.ValueType is TruRagged)
        {
            var mismatch = TruTensor.DescribeMismatch(pt.ValueType, head);
            return mismatch?.TrimEnd('.');
        }

        return null;
    }

    /// <summary>
    /// Loads the tensors the connection's <see cref="EpConnection.MaximumTensorSize"/> covers.
    /// An attach completes when they are loaded, so typed code finds the tensor.
    /// </summary>
    internal AsyncReply<bool> _LoadWanted()
    {
        var reply = new AsyncReply<bool>();
        var started = new List<TensorLoad>();
        var waiting = new List<AsyncReply<object>>();

        lock (_tensorSync)
        {
            foreach (var kv in _heads)
            {
                if (_loads.ContainsKey(kv.Key) || !Wanted_NoLock(kv.Key, kv.Value))
                    continue;

                var waiter = new LoadWaiter { Reply = new AsyncReply<object>() };

                if (!_loadWaiters.TryGetValue(kv.Key, out var list))
                    _loadWaiters.Add(kv.Key, list = new List<LoadWaiter>());

                list.Add(waiter);
                waiting.Add(waiter.Reply);
                started.Add(BeginLoad_NoLock(kv.Key, kv.Value));
            }
        }

        if (waiting.Count == 0)
        {
            reply.Trigger(true);
            return reply;
        }

        var remaining = waiting.Count;
        var failed = false;
        var sync = new object();

        foreach (var waiter in waiting)
        {
            waiter.Then(_ =>
            {
                bool last;
                lock (sync)
                    last = --remaining == 0 && !failed;

                if (last)
                    reply.Trigger(true);
            }).Error(ex =>
            {
                bool first;
                lock (sync)
                {
                    first = !failed;
                    failed = true;
                }

                if (first)
                    reply.TriggerError(ex);
            });
        }

        foreach (var load in started)
            Pump(load);

        return reply;
    }

    /// <summary>
    /// Loads a tensor property the node sent without its elements, in chunks, and keeps it
    /// loaded: a later head for it loads too. The copy equals the node's tensor at the revision
    /// the proxy holds, also while the node keeps changing it. <paramref name="progress"/> is
    /// called with the bytes received and the bytes in total.
    /// </summary>
    public AsyncReply<Tensor> LoadTensor(string name, Action<long, long> progress = null)
    {
        var reply = new AsyncReply<Tensor>();

        LoadValue(name, progress).Then(value =>
        {
            if (value is Tensor tensor)
                reply.Trigger(tensor);
            else
                reply.TriggerError(new InvalidCastException(
                    $"Property `{name}` is {value}; LoadRagged loads a ragged value."));
        }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>
    /// Loads a ragged property the node sent without its elements: its values tensor in chunks,
    /// with the offsets its head brought (docs/tensor-ragged.md, "Properties, heads and loading").
    /// Like <see cref="LoadTensor(string, Action{long, long})"/>, it keeps the property loaded.
    /// </summary>
    public AsyncReply<RaggedTensor> LoadRagged(string name, Action<long, long> progress = null)
    {
        var reply = new AsyncReply<RaggedTensor>();

        LoadValue(name, progress).Then(value =>
        {
            if (value is RaggedTensor ragged)
                reply.Trigger(ragged);
            else
                reply.TriggerError(new InvalidCastException(
                    $"Property `{name}` is {value} and not a ragged value; LoadTensor loads it."));
        }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>Typed form of <see cref="LoadRagged(string, Action{long, long})"/>.</summary>
    public AsyncReply<RaggedTensor<T>> LoadRagged<T>(string name, Action<long, long> progress = null) where T : unmanaged
    {
        var reply = new AsyncReply<RaggedTensor<T>>();

        LoadRagged(name, progress).Then(value =>
        {
            if (value is RaggedTensor<T> typed)
                reply.Trigger(typed);
            else
                reply.TriggerError(new InvalidCastException(
                    $"The property is {value} and not a ragged tensor of {typeof(T).Name}."));
        }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    AsyncReply<object> LoadValue(string name, Action<long, long> progress)
    {
        var pt = RequireProperty(name);
        var index = pt.Index;
        var reply = new AsyncReply<object>();
        TensorLoad started = null;

        lock (_tensorSync)
        {
            _keepLoaded.Add(index);

            if (!_heads.TryGetValue(index, out var head))
            {
                if (_properties[index] is Tensor || _properties[index] is RaggedTensor)
                    reply.Trigger(_properties[index]);
                else
                    reply.TriggerError(new InvalidOperationException(
                        $"Property `{pt.Name}` holds no tensor to load."));

                return reply;
            }

            if (head.Length > int.MaxValue)
            {
                _keepLoaded.Remove(index);
                reply.TriggerError(new InvalidOperationException(
                    $"Property `{pt.Name}` is {head}, which has more elements than a tensor can hold here; read it with GetRegion."));
                return reply;
            }

            if (!_loadWaiters.TryGetValue(index, out var list))
                _loadWaiters.Add(index, list = new List<LoadWaiter>());

            list.Add(new LoadWaiter { Reply = reply, Progress = progress });

            if (!_loads.TryGetValue(index, out var load) || !load.Whole)
                started = BeginLoad_NoLock(index, head);
        }

        if (started != null)
            Pump(started);

        return reply;
    }

    /// <summary>Typed form of <see cref="LoadTensor(string, Action{long, long})"/>.</summary>
    public AsyncReply<Tensor<T>> LoadTensor<T>(string name, Action<long, long> progress = null) where T : unmanaged
        => Typed<T>(LoadTensor(name, progress));

    /// <summary>
    /// Drops the elements of a tensor property and stops keeping it loaded. The property reads
    /// as null and <see cref="GetTensorHead"/> gives its shape.
    /// </summary>
    public void UnloadTensor(string name)
    {
        var pt = RequireProperty(name);
        var index = pt.Index;
        List<LoadWaiter> waiters;
        bool changed;

        lock (_tensorSync)
        {
            _keepLoaded.Remove(index);
            _loads.Remove(index);

            if (!_heads.ContainsKey(index) && _properties[index] is Tensor tensor && tensor.Length > 0)
                _heads[index] = TensorHead.Of(tensor);

            // A ragged value keeps its offsets in its head; one without elements has no head.
            if (!_heads.ContainsKey(index) && _properties[index] is RaggedTensor ragged && ragged.Values.Length > 0)
                _heads[index] = TensorHead.Of(ragged);

            changed = _heads.ContainsKey(index) && _properties[index] != null;

            if (changed)
                _properties[index] = null;

            _loadWaiters.TryGetValue(index, out waiters);
            _loadWaiters.Remove(index);
        }

        if (waiters != null)
            foreach (var waiter in waiters)
                waiter.Reply.TriggerError(new OperationCanceledException($"Property `{pt.Name}` was unloaded."));

        if (changed)
            DispatchListeners(_propertyListeners, index, null);
    }

    /// <summary>
    /// Reads a part of a tensor property without holding the rest. A loaded property is
    /// answered from the copy; otherwise the node is asked. The result is the caller's own.
    /// </summary>
    public AsyncReply<Tensor> GetRegion(string name, int[] offset, int[] size)
    {
        var pt = RequireProperty(name);
        var index = pt.Index;
        var reply = new AsyncReply<Tensor>();

        if (offset == null)
            throw new ArgumentNullException(nameof(offset));
        if (size == null)
            throw new ArgumentNullException(nameof(size));

        Tensor held = null;
        Tensor refreshing = null;
        TensorHead head;
        object holder;

        lock (_tensorSync)
        {
            _heads.TryGetValue(index, out head);
            holder = _properties[index];

            // A loaded tensor of which a box is being fetched again is behind in that box, so
            // the node is asked; its shape is the shape of the copy. A region of a ragged value
            // is one of its values tensor (docs/tensor-ragged.md).
            if (head == null)
            {
                if (_loads.TryGetValue(index, out var load))
                    refreshing = load.Buffer;
                else
                    held = ValuesOf(holder);
            }
        }

        var described = held ?? refreshing;
        var description = head != null
            ? head.DescribeWithValues()
            : holder is RaggedTensor ? DescribeHeld(holder) : described?.ToString();
        var shape = described != null ? described.ShapeArray : head?.ShapeArray;

        if (shape == null)
        {
            reply.TriggerError(new ArgumentException($"Property `{pt.Name}` holds no tensor to take a region of."));
            return reply;
        }

        if (!TensorRegion.Fits(shape, offset, size))
        {
            reply.TriggerError(new ArgumentException(
                $"Property `{pt.Name}` is {description} and {TensorRegion.DescribeMissing(offset, size)}."));
            return reply;
        }

        if (held != null)
        {
            reply.Trigger(held.CopyRegion(offset, size));
            return reply;
        }

        _connection.SendGetPropertyRegion(_instanceId, index, offset, size,
            (age, region) => reply.Trigger(region),
            ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>Typed form of <see cref="GetRegion(string, int[], int[])"/>.</summary>
    public AsyncReply<Tensor<T>> GetRegion<T>(string name, int[] offset, int[] size) where T : unmanaged
        => Typed<T>(GetRegion(name, offset, size));

    static AsyncReply<Tensor<T>> Typed<T>(AsyncReply<Tensor> source) where T : unmanaged
    {
        var reply = new AsyncReply<Tensor<T>>();

        source.Then(tensor =>
        {
            if (tensor is Tensor<T> typed)
                reply.Trigger(typed);
            else
                reply.TriggerError(new InvalidCastException(
                    $"The property is {tensor} and not a tensor of {typeof(T).Name}."));
        }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>
    /// Changes a part of a tensor property by sending that part (docs/tensor-region-writes.md).
    /// With <paramref name="baseAge"/> the write is applied only if the property is still at
    /// that revision, and refused with <see cref="ExceptionCode.RevisionConflict"/> otherwise.
    /// Returns the revision the write was given. This proxy's copy changes when the
    /// notification of the write arrives, as it does for every other subscriber.
    /// </summary>
    public AsyncReply<ulong> SetRegion(string name, int[] offset, Tensor value, ulong? baseAge = null)
        => SetRegion(RequireProperty(name).Index, offset, value, baseAge);

    public AsyncReply<ulong> SetRegion(ushort index, int[] offset, Tensor value, ulong? baseAge = null)
    {
        if (_status == ResourceStatus.Destroyed)
            throw new Exception("Trying to access a destroyed object.");

        if (_status == ResourceStatus.Suspended)
            throw new Exception("Trying to access a suspended object.");

        if (offset == null)
            throw new ArgumentNullException(nameof(offset));
        if (value == null)
            throw new ArgumentNullException(nameof(value));

        var pt = Instance.Definition.GetPropertyDefByIndex(index)
            ?? throw new Exception("Property index not found.");

        Tensor held;
        TensorHead head;
        object holder;

        lock (_tensorSync)
        {
            _heads.TryGetValue(index, out head);
            holder = _properties[index];
            held = head == null ? ValuesOf(holder) : null;
        }

        // What can be checked here is checked before anything is sent, with the node's messages.
        // A ragged copy is checked on its values tensor, and named with it (docs/tensor-ragged.md,
        // "Region requests and notifications").
        var description = held != null
            ? DescribeHeld(holder)
            : head != null ? head.DescribeWithValues() : pt.ValueType?.ToString();
        var element = held?.ElementType ?? head?.ElementType
            ?? (pt.ValueType as TruTensor)?.ElementType ?? (pt.ValueType as TruRagged)?.ElementType;
        var shape = held != null ? held.ShapeArray : head?.ShapeArray;

        if (element.HasValue && element.Value != value.ElementType)
            throw new ArgumentException(
                $"Property `{pt.Name}` is {description} and cannot take a region of Tensor<{value.ElementType}>.");

        if (shape != null && !TensorRegion.Fits(shape, offset, value.ShapeArray))
            throw new ArgumentException(
                $"Property `{pt.Name}` is {description} and {TensorRegion.DescribeMissing(offset, value.ShapeArray)}.");

        return _connection.SendSetPropertyRegion(_instanceId, index, baseAge, offset, value);
    }

    // A relay forwards a region write to the node it is attached to and applies nothing itself.
    AsyncReply<ulong> IDynamicRegionResource.SetResourcePropertyRegionAsync(ushort index, TensorRegion region, ulong? baseAge)
    {
        try
        {
            return SetRegion(index, region.OffsetArray, region.Value, baseAge);
        }
        catch (Exception ex)
        {
            var failed = new AsyncReply<ulong>();
            failed.TriggerError(ex);
            return failed;
        }
    }

    // And a region read of a tensor it holds only the head of. The reply is triggered in the
    // order of the notifications, which is the order in which the relay passes both on.
    AsyncReply<TensorRegionRead> IDynamicRegionResource.GetResourcePropertyRegionAsync(ushort index, int[] offset, int[] size)
    {
        var reply = new AsyncReply<TensorRegionRead>();

        _connection.SendGetPropertyRegion(_instanceId, index, offset, size,
            (age, region) => reply.Trigger(new TensorRegionRead(age, region)),
            ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>
    /// The ages a reattach names (docs/tensor-reattach.md): every property whose copy is a
    /// tensor or a head, and every property when the connection asks for it. A property whose
    /// content cannot be trusted is given an age no node has, so that it is sent whole.
    /// </summary>
    internal Map<ushort, ulong> _ReattachAges(bool every)
    {
        if (_properties == null || _needsFullReattach)
            return null;

        var ages = new Map<ushort, ulong>();

        lock (_tensorSync)
        {
            for (var i = 0; i < _properties.Length; i++)
            {
                var index = (ushort)i;

                if (!every && !(_properties[i] is Tensor) && !(_properties[i] is RaggedTensor) && !_heads.ContainsKey(index))
                    continue;

                bool untrusted;
                lock (_unsynchronized)
                    untrusted = _unsynchronized.ContainsKey(index);

                ages[index] = untrusted ? ulong.MaxValue : Instance.GetAge(index) ?? 0;
            }
        }

        return ages.Count == 0 ? null : ages;
    }

    /// <summary>
    /// Applies the region deltas of a reattach reply: for each property the boxes that changed
    /// since the age this proxy named. A delta that does not build on the age held, or does not
    /// fit the copy, is never guessed at: the property is taken whole.
    /// </summary>
    void ApplyRegionDeltas(object regions, ResourceCursor cursor)
    {
        if (!(regions is IDictionary map))
            return;

        foreach (DictionaryEntry entry in map)
        {
            ushort index;

            try
            {
                index = Convert.ToUInt16(entry.Key);
            }
            catch (Exception)
            {
                continue;
            }

            var pt = Instance.Definition.GetPropertyDefByIndex(index);

            if (pt == null || index >= _properties.Length)
                continue;

            var held = Instance.GetAge(index) ?? 0;
            ulong age = 0, baseAge = ulong.MaxValue;
            DateTime date = DateTime.UtcNow;
            var boxes = new List<TensorRegion>();
            string reason = null;

            TensorHead head;
            TensorLoad load;

            lock (_tensorSync)
            {
                _heads.TryGetValue(index, out head);
                _loads.TryGetValue(index, out load);
            }

            // The boxes of a ragged value are regions of its values tensor (docs/tensor-ragged.md, "Reattach").
            var target = load?.Buffer ?? (head == null ? ValuesOf(_properties[index]) : null);
            var shape = target != null ? target.ShapeArray : head?.ShapeArray;
            var element = target?.ElementType ?? head?.ElementType;

            try
            {
                var delta = (IList)entry.Value;
                age = Convert.ToUInt64(delta[0]);
                if (delta[1] is DateTime recorded)
                    date = recorded.ToUniversalTime();
                baseAge = Convert.ToUInt64(delta[2]);

                foreach (var item in (IEnumerable)delta[3])
                {
                    var box = (IList)item;
                    var offset = new List<int>();

                    foreach (var start in (IEnumerable)box[0])
                        offset.Add(checked((int)Convert.ToUInt64(start)));

                    if (!(box[1] is Tensor elements))
                    {
                        reason = "carries a box without elements";
                        break;
                    }

                    if (shape == null)
                        reason = "holds no tensor";
                    else if (elements.ElementType != element)
                        reason = $"cannot take a region of {elements.ElementType}";
                    else if (!TensorRegion.Fits(shape, offset.ToArray(), elements.ShapeArray))
                        reason = TensorRegion.DescribeMissing(offset.ToArray(), elements.Shape);

                    if (reason != null)
                        break;

                    boxes.Add(new TensorRegion(offset.ToArray(), elements));
                }
            }
            catch (Exception ex)
            {
                reason = $"could not be read: {ex.Message}";
            }

            if (reason == null && baseAge != held)
                reason = $"is at revision {held} and the delta builds on revision {baseAge}";

            if (reason != null)
            {
                Global.Log("EpResource:Reattach", LogType.Warning,
                    $"Discarded a region delta of `{Instance.Definition.Name}`: property `{pt.Name}` {reason}.");
                RequestResynchronization(index, Math.Max(age, held));
                continue;
            }

            // Together, before any consumer is told: the boxes hold the elements of one moment.
            if (target != null)
                foreach (var box in boxes)
                    target.AssignRegion(box);

            object visible;

            if (target != null && load == null)
            {
                visible = OverValues(_properties[index], target.WithSameBuffer());
                _properties[index] = visible;
            }
            else
            {
                visible = _properties[index];
            }

            Instance.SetModificationDate(index, date);
            // One box is a region like any other; a copy without elements passes its head on.
            Instance.ApplyRemotePropertyModification(pt, visible, new ResourceCursor(cursor.Generation, age), date,
                boxes.Count == 1 ? boxes[0] : null, null, boxes, visible == null ? head : null);
            DispatchListeners(_propertyListeners, index, visible);
        }
    }

    /// <summary>
    /// The tensor state after the definition changed in place: what is held for a property
    /// follows it by name, and what is held for one that is gone is dropped. A load is of the
    /// layout it was started for, so it ends; a property kept loaded loads again with the head
    /// the full reattach brings. Inside the lock; returns the callers the ended loads leave
    /// waiting.
    /// </summary>
    List<LoadWaiter> RebindTensors_NoLock(TypeDef definition, TypeDefLayout previous)
    {
        var oldHeads = new Dictionary<ushort, TensorHead>(_heads);
        var oldKept = new HashSet<ushort>(_keepLoaded);
        var oldCounters = new Dictionary<ushort, long>(_offsetsCounters);
        var waiters = new List<LoadWaiter>();

        foreach (var list in _loadWaiters.Values)
            waiters.AddRange(list);

        _heads.Clear();
        _keepLoaded.Clear();
        _offsetsCounters.Clear();
        _loads.Clear();
        _loadWaiters.Clear();

        // A read of rows in flight was computed for the old layout and is read again
        // (docs/tensor-ragged.md, "Region updates and region writes").
        _definitionChanges++;

        foreach (var property in definition.Properties)
        {
            if (!previous.Properties.TryGetValue(property.Name, out var oldIndex))
                continue;

            if (oldHeads.TryGetValue(oldIndex, out var head))
                _heads[property.Index] = head;
            if (oldKept.Contains(oldIndex))
                _keepLoaded.Add(property.Index);
            if (oldCounters.TryGetValue(oldIndex, out var counter))
                _offsetsCounters[property.Index] = counter;
        }

        return waiters;
    }

    /// <summary>
    /// Loads that were in flight on a connection that is gone are started again from the state
    /// the reattach left: their requests were lost with the connection.
    /// </summary>
    void RestartLoads()
    {
        var restarted = new List<TensorLoad>();
        var behind = new List<ushort>();

        lock (_tensorSync)
        {
            foreach (var load in new List<TensorLoad>(_loads.Values))
            {
                if (load.Whole && _heads.TryGetValue(load.Index, out var head))
                {
                    if (load.Outstanding > 0 || load.Pending.Count > 0)
                        restarted.Add(BeginLoad_NoLock(load.Index, head));
                }
                else
                {
                    _loads.Remove(load.Index);
                    behind.Add(load.Index);
                }
            }
        }

        foreach (var load in restarted)
            Pump(load);

        foreach (var index in behind)
            RequestResynchronization(index, Instance.GetAge(index) ?? 0);
    }
}
