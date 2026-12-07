using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Esiur.Data.Types;
using Esiur.Misc;
using Esiur.Resource;

namespace Esiur.Stores.MongoDB;

/// <summary>
/// Writes tensor properties that were changed by region updates, later and whole
/// (docs/tensor-type.md, "Stores"). A binary value cannot be updated in part, so a region update
/// only marks its property; each marked property is written at most once per interval, with the
/// age its content has when it is read.
/// </summary>
internal sealed class TensorFlushQueue : IDisposable
{
    sealed class ResourceState
    {
        // Serializes the writes of one resource, so that the check of the age written last and
        // the write are one step.
        public readonly object WriteSync = new();
        public readonly Dictionary<ushort, ulong> Written = new();
        public bool Hooked;
    }

    sealed class ReferenceComparer : IEqualityComparer<IResource>
    {
        public bool Equals(IResource x, IResource y) => ReferenceEquals(x, y);
        public int GetHashCode(IResource obj) => RuntimeHelpers.GetHashCode(obj);
    }

    readonly object sync = new();
    readonly ConditionalWeakTable<IResource, ResourceState> states = new();
    readonly Dictionary<IResource, HashSet<PropertyDef>> dirty = new(new ReferenceComparer());

    readonly Func<TimeSpan> interval;
    readonly Func<object, object> snapshot;
    readonly Action<IResource, PropertyDef, object, ulong?, DateTime?> write;
    readonly Timer timer;

    bool scheduled;
    bool disposed;

    /// <param name="interval">How long a marked property waits to be written.</param>
    /// <param name="snapshot">
    /// Turns the live value into what is written. It runs inside the instance's journal lock, so
    /// it copies and does nothing else.
    /// </param>
    /// <param name="write">Writes a snapshot with its age and time. It runs outside that lock.</param>
    public TensorFlushQueue(
        Func<TimeSpan> interval,
        Func<object, object> snapshot,
        Action<IResource, PropertyDef, object, ulong?, DateTime?> write)
    {
        this.interval = interval ?? throw new ArgumentNullException(nameof(interval));
        this.snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        this.write = write ?? throw new ArgumentNullException(nameof(write));

        timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The number of properties waiting to be written.</summary>
    public int Pending
    {
        get
        {
            lock (sync)
            {
                var count = 0;

                foreach (var properties in dirty.Values)
                    count += properties.Count;

                return count;
            }
        }
    }

    /// <summary>Marks a property as changed. It is written when the interval has passed.</summary>
    public void MarkDirty(IResource resource, PropertyDef property)
    {
        var state = states.GetOrCreateValue(resource);
        var hook = false;

        lock (sync)
        {
            if (disposed)
                return;

            if (!dirty.TryGetValue(resource, out var properties))
                dirty.Add(resource, properties = new HashSet<PropertyDef>());

            properties.Add(property);

            if (!state.Hooked)
                hook = state.Hooked = true;

            if (!scheduled)
            {
                scheduled = true;
                timer.Change(Positive(interval()), Timeout.InfiniteTimeSpan);
            }
        }

        // A resource that goes away is written before it does.
        if (hook)
            resource.OnDestroy += _ => Flush(resource);
    }

    static TimeSpan Positive(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value;

    /// <summary>
    /// A whole value that is written right away, as <c>IStore.Modify</c> does. It replaces a
    /// pending write of the property, and a write of older content that is already on its way
    /// does not overwrite it.
    /// </summary>
    public void WriteNow(IResource resource, PropertyDef property, ulong? age, Action writeWhole)
    {
        lock (sync)
        {
            if (dirty.TryGetValue(resource, out var properties) && properties.Remove(property) && properties.Count == 0)
                dirty.Remove(resource);
        }

        var state = states.GetOrCreateValue(resource);

        lock (state.WriteSync)
        {
            writeWhole();
            state.Written[property.Index] = age ?? 0;
        }
    }

    /// <summary>Writes every marked property now.</summary>
    public void Flush()
    {
        List<(IResource, PropertyDef)> batch;

        lock (sync)
        {
            scheduled = false;
            batch = Take(null);
        }

        foreach (var (resource, property) in batch)
            FlushOne(resource, property);
    }

    /// <summary>Writes the marked properties of one resource now.</summary>
    public void Flush(IResource resource)
    {
        List<(IResource, PropertyDef)> batch;

        lock (sync)
            batch = Take(resource);

        foreach (var (owner, property) in batch)
            FlushOne(owner, property);
    }

    List<(IResource, PropertyDef)> Take(IResource only)
    {
        var batch = new List<(IResource, PropertyDef)>();

        if (only != null)
        {
            if (dirty.Remove(only, out var properties))
                foreach (var property in properties)
                    batch.Add((only, property));

            return batch;
        }

        foreach (var entry in dirty)
            foreach (var property in entry.Value)
                batch.Add((entry.Key, property));

        dirty.Clear();

        return batch;
    }

    void FlushOne(IResource resource, PropertyDef property)
    {
        try
        {
            object content = null;
            ulong? age = null;
            DateTime? date = null;

            // The content and its age are read together, while nothing is published.
            var instance = resource.Instance;
            if (instance == null || !instance.ReadProperty(property, (value, valueAge, valueDate) =>
                {
                    content = snapshot(value);
                    age = valueAge;
                    date = valueDate;
                }))
                return;

            var state = states.GetOrCreateValue(resource);

            lock (state.WriteSync)
            {
                // A whole value of this age or a later one was written in the meantime.
                if (state.Written.TryGetValue(property.Index, out var written) && (age ?? 0) <= written)
                    return;

                write(resource, property, content, age, date);
                state.Written[property.Index] = age ?? 0;
            }
        }
        catch (Exception exception)
        {
            // The property stays marked and is tried again after the next interval.
            Global.Log(exception);
            MarkDirty(resource, property);
        }
    }

    /// <summary>Writes what is marked and stops.</summary>
    public void Dispose()
    {
        lock (sync)
        {
            if (disposed)
                return;
        }

        timer.Change(Timeout.Infinite, Timeout.Infinite);
        Flush();

        lock (sync)
            disposed = true;

        timer.Dispose();
    }
}
