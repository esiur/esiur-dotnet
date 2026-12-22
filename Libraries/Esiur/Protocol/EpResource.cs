/*
 
Copyright (c) 2017 Ahmed Kh. Zamil

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using System;
using System.Collections.Generic;
using System.Text;
using System.Reflection;
using System.IO;
using System.Collections;
using System.ComponentModel;
using Esiur.Misc;
using Esiur.Data;
using System.Dynamic;
using System.Security.Cryptography;
using Esiur.Core;
using System.Runtime.CompilerServices;
using System.Reflection.Emit;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Esiur.Resource;
using Esiur.Net.Packets;
using Esiur.Data.Types;

namespace Esiur.Protocol;

//[System.Runtime.InteropServices.ComVisible(true)]
public partial class EpResource : DynamicObject, IResource, INotifyPropertyChanged, IDynamicResource
{

    /// <summary>
    /// Raised when the distributed resource is destroyed.
    /// </summary>
    public event DestroyedEvent OnDestroy;
    //public event PropertyModifiedEvent PropertyModified;
    public event PropertyChangedEventHandler PropertyChanged;

    uint _instanceId;
    TypeDef _typeDef;
    EpConnection _connection;


    // Single explicit lifecycle state, replacing the former attached/destroyed/suspended booleans.
    Resource.ResourceStatus _status = Resource.ResourceStatus.Pending;

    // Internal read-only views kept so the existing guard checks read naturally.
    //bool attached => status == Resource.ResourceStatus.Attached || status == Resource.ResourceStatus.Published;
    //bool destroyed => status == Resource.ResourceStatus.Destroyed;
    //bool suspended => status == Resource.ResourceStatus.Suspended;

    //Structure properties = new Structure();

    string _link;
    ulong _age;

    protected object[] _properties;
    //internal List<EpResource> parents = new List<EpResource>();
    //internal List<EpResource> children = new List<EpResource>();

    EpResourceEvent[] _events;

    // `On`/`Off` listener bags, keyed by property/event index — separate from
    // the single-slot `_events[]` dynamic-member mechanism (`resource.Foo +=
    // handler`) above, which only ever holds one delegate per event.
    readonly Dictionary<ushort, List<Action<object>>> _propertyListeners = new();
    readonly Dictionary<ushort, List<Action<object>>> _eventListeners = new();
    // Events we believe the server currently has us subscribed to — checked
    // before sending a Subscribe/Unsubscribe request, since the server errors
    // (AlreadyListened/AlreadyUnsubscribed) on a redundant one.
    readonly HashSet<ushort> _subscribedEvents = new();
    // How many peers this node relays each event to. The one subscription it has where the
    // resource is serves them all and the listeners of this process, so it is made with the
    // first of them and ended with the last, not with whichever leaves first.
    readonly Dictionary<ushort, int> _relayHolds = new();
    // Last committed occurrence for each event. The sequence belongs to the
    // resource-wide journal; separate checkpoints let subscriptions filter
    // unrelated members without losing replay position.
    readonly Dictionary<ushort, ResourceCursor> _eventCursors = new();
    // Set when the definition changed in place: the next reattach must transfer every property,
    // because the cursor this resource holds describes the old member layout.
    bool _needsFullReattach;
    // Properties whose value here cannot be trusted until the node sends it whole: a region
    // could not be applied to it, or a value arrived that its declaration does not accept. The
    // number is the newest revision discarded for the property.
    readonly Dictionary<ushort, ulong> _unsynchronized = new();
    // A request for the whole state is in flight.
    bool _resynchronizing;
    // Event indices with a subscription-reconciliation loop currently running.
    readonly HashSet<ushort> _reconciling = new();
    // Callers of OnAsync wait here until the shared reconciliation loop has
    // confirmed the server-side subscription. This prevents an invocation
    // from racing the first Subscribe request on a newly attached proxy.
    readonly Dictionary<ushort, List<AsyncReply>> _subscriptionWaiters = new();



    /// <summary>
    /// Connection responsible for the distributed resource.
    /// </summary>
    public EpConnection ResourceConnection
    {
        get { return _connection; }
    }

    /// <summary>
    /// Resource link
    /// </summary>
    public string ResourceLink
    {
        get { return _link; }
    }

    /// <summary>
    /// Instance Id given by the other end.
    /// </summary>
    public uint ResourceInstanceId
    {
        get { return _instanceId; }
        internal set { _instanceId = value; }
    }

    /// <summary>
    /// IDestructible interface.
    /// </summary>
    public void Destroy()
    {
        _status = Resource.ResourceStatus.Destroyed;
        _connection.SendDetachRequest(_instanceId);
        OnDestroy?.Invoke(this);
    }

    /// <summary>
    /// Suspend resource
    /// </summary>

    internal void Suspend()
    {
        _status = Resource.ResourceStatus.Suspended;
    }

    /// <summary>
    /// Marks the resource as published: attached and delivered to the application as part of a
    /// fully-attached object graph. A resource only transitions Attached -&gt; Published.
    /// </summary>
    internal void Publish()
    {
        if (_status == Resource.ResourceStatus.Attached)
            _status = Resource.ResourceStatus.Published;
    }

    /// <summary>
    /// The resource's current lifecycle state. Only <see cref="Resource.ResourceStatus.Published"/>
    /// guarantees the resource and its whole dependency graph are ready for application use.
    /// </summary>
    public Resource.ResourceStatus Status => _status;

    /// <summary>
    /// Resource is attached when all its own properties are received (it may be Published too).
    /// </summary>
    //public bool ResourceAttached => attached;

    //public bool ResourceSuspended => suspended;

    /// <summary>True once the resource has been published to the application.</summary>
    //public bool ResourcePublished => status == Resource.ResourceStatus.Published;

    /// <summary>
    /// Enumerates the distributed resources directly referenced by this resource's property values
    /// (including those nested inside arrays/lists/maps). Used to walk the dependency graph when
    /// publishing a fully-attached graph to the application.
    /// </summary>
    internal IEnumerable<EpResource> GetReferencedResources()
    {
        if (_properties == null)
            yield break;

        foreach (var value in _properties)
            foreach (var resource in FlattenResources(value))
                yield return resource;
    }

    static IEnumerable<EpResource> FlattenResources(object value)
    {
        if (value is EpResource resource)
        {
            yield return resource;
        }
        else if (value is System.Collections.IDictionary dictionary)
        {
            foreach (var item in dictionary.Values)
                foreach (var r in FlattenResources(item))
                    yield return r;
        }
        else if (value is System.Collections.IEnumerable sequence && !(value is string))
        {
            foreach (var item in sequence)
                foreach (var r in FlattenResources(item))
                    yield return r;
        }
    }


    // public DistributedResourceStack Stack
    //{
    //     get { return stack; }
    //}

    /// <summary>
    /// Create a new distributed resource.
    /// </summary>
    /// <param name="connection">Connection responsible for the distributed resource.</param>
    /// <param name="instanceId">Instance Id given by the other end.</param>
    /// <param name="age">Resource age.</param>
    public EpResource(EpConnection connection, uint instanceId, ulong age, string link)
    {
        this._link = link;
        this._connection = connection;
        this._instanceId = instanceId;
        this._age = age;
    }

    internal bool _Attach(PropertyValue[] properties, ResourceCursor cursor)
    {
        if (_status == ResourceStatus.Attached)
            return false;

        _properties = new object[properties.Length];

        _events = new EpResourceEvent[Instance.Definition.Events.Length];

        for (var i = 0; i < properties.Length; i++)
        {
            Instance.SetAge((ushort)i, properties[i].Age);
            Instance.SetModificationDate((ushort)i, properties[i].Date);

            // A tensor the node sent without its elements reads as null until it is loaded
            // (docs/tensor-large.md).
            if (properties[i].Value is TensorHead head)
            {
                lock (_tensorSync)
                    _heads[(ushort)i] = head;
            }
            else
            {
                this._properties[i] = properties[i].Value;
            }

            // The offsets the property holds start here (docs/tensor-ragged.md).
            lock (_tensorSync)
                OffsetsChanged_NoLock((ushort)i);
        }

        Instance.ObserveRemoteCursor(cursor, DateTime.MinValue);
        lock (_eventCursors)
            foreach (var eventDef in Instance.Definition.Events)
                _eventCursors[eventDef.Index] = cursor;

        // trigger holded events/property updates.
        //foreach (var r in afterAttachmentTriggers)
        //    r.Key.Trigger(r.Value);

        //afterAttachmentTriggers.Clear();

        _status = Resource.ResourceStatus.Attached;


        return true;
    }

    /// <summary>
    /// Re-attaches a previously attached (then suspended) resource after reconnection by merging
    /// only the properties that changed while disconnected. The peer returns just the delta — the
    /// properties whose age is newer than the age this side last knew — so unchanged properties
    /// keep their existing value/age/date. Returns false if the resource was never attached (no
    /// prior state to merge into), in which case the caller should perform a full attach.
    /// </summary>
    /// <param name="delta">Modified properties keyed by their property index.</param>
    internal bool _Reattach(Map<ushort, PropertyValue> delta, ResourceCursor cursor, object regions = null)
    {
        if (_properties == null || _events == null)
            return false; // no prior state — caller should perform a full attach instead.

        var generationChanged = Instance.Generation != cursor.Generation;

        foreach (var kv in delta)
        {
            var index = kv.Key;
            if (index >= _properties.Length)
                continue;

            // The offsets change before the age (EpResourceRows.RowsOf relies on it).
            TakeState(index, kv.Value.Value, out _, out _);
            Instance.SetAge(index, kv.Value.Age);
            Instance.SetModificationDate(index, kv.Value.Date);
            Instance.ForgetRegionLog(index);

            // A whole value is something later regions can build on again.
            lock (_unsynchronized)
                _unsynchronized.Remove(index);
        }

        // The boxes of the tensors that changed in part (docs/tensor-reattach.md).
        if (regions != null && !generationChanged)
            ApplyRegionDeltas(regions, cursor);

        Instance.ObserveRemoteCursor(cursor, DateTime.MinValue);
        if (generationChanged)
        {
            lock (_eventCursors)
                foreach (var eventDef in Instance.Definition.Events)
                    _eventCursors[eventDef.Index] = cursor;
        }

        _status = Resource.ResourceStatus.Attached;
        // A reattach can follow an unexpected disconnect + automatic
        // reconnect: the server-side subscription state keyed to the old,
        // now-dead connection is gone, but our local listeners (On()/+=)
        // are untouched, so without this we'd wrongly believe we're still
        // subscribed and never resend the wire Subscribe request.
        _needsFullReattach = false;
        ReconcileAllSubscriptions();
        RestartLoads();
        return true;
    }

    /// <summary>
    /// A reattach reply held a <c>QuantizedTensor</c> that breaks its own rules
    /// (docs/tensor-quantized.md, "Validation"): the proxy keeps the identity, values and cursor
    /// it had, and a reattach the application asks for later transfers every property.
    /// </summary>
    internal void _RefuseReattach()
    {
        _needsFullReattach = true;
    }

    /// <summary>
    /// The cursor to reattach with. A cursor that no node generation matches makes the node
    /// answer with a full property snapshot, which a resource whose definition changed needs.
    /// </summary>
    internal ResourceCursor ReattachCursor
        => _needsFullReattach ? new ResourceCursor(Guid.Empty, 0) : Instance.Cursor;

    /// <summary>
    /// Re-keys everything this resource stores by member index after its definition changed in
    /// place (docs/typedef-sync.md). Member names are the identity: values, listeners and event
    /// cursors follow their member to its new index; members that no longer exist are dropped.
    /// </summary>
    internal void RebindDefinition(TypeDefLayout previous)
    {
        var definition = Instance.Definition;
        List<LoadWaiter> waiters;

        // One step for a chunk of a load that arrives meanwhile: the values and the tensor state
        // are both of the old layout or both of the new.
        lock (_tensorSync)
        {
            var oldProperties = _properties;
            if (oldProperties != null)
            {
                var rebound = new object[definition.Properties.Length];
                foreach (var property in definition.Properties)
                    if (previous.Properties.TryGetValue(property.Name, out var oldIndex) && oldIndex < oldProperties.Length)
                        rebound[property.Index] = oldProperties[oldIndex];
                _properties = rebound;
            }

            waiters = RebindTensors_NoLock(definition, previous);
        }

        var oldEvents = _events;
        if (oldEvents != null)
        {
            var rebound = new EpResourceEvent[definition.Events.Length];
            foreach (var eventDef in definition.Events)
                if (previous.Events.TryGetValue(eventDef.Name, out var oldIndex) && oldIndex < oldEvents.Length)
                    rebound[eventDef.Index] = oldEvents[oldIndex];
            _events = rebound;
        }

        RemapKeys(_propertyListeners, previous.Properties, name => definition.GetPropertyDefByName(name)?.Index);
        RemapKeys(_eventListeners, previous.Events, name => definition.GetEventDefByName(name)?.Index);
        RemapKeys(_eventCursors, previous.Events, name => definition.GetEventDefByName(name)?.Index);
        Instance.RemapProperties(definition, previous);

        _needsFullReattach = true;

        foreach (var waiter in waiters)
            waiter.Reply.TriggerError(new InvalidOperationException("The definition of the resource changed."));
    }

    static void RemapKeys<T>(Dictionary<ushort, T> map, Dictionary<string, ushort> previous, Func<string, ushort?> newIndexOf)
    {
        lock (map)
        {
            if (map.Count == 0)
                return;

            var oldNames = previous.ToDictionary(x => x.Value, x => x.Key);
            var entries = map.ToList();
            map.Clear();

            foreach (var entry in entries)
                if (oldNames.TryGetValue(entry.Key, out var name) && newIndexOf(name) is ushort newIndex)
                    map[newIndex] = entry.Value;
        }
    }


    // Members are identified by name, never by the index a proxy was generated with: the node may
    // have renumbered or extended its type since (docs/typedef-sync.md). Generated proxies call
    // these with the generated index as a fast path; a member that no longer exists throws
    // EpMemberUnavailableException.
    protected ushort _FunctionIndex(string name, ushort generatedIndex)
        => EpMemberBinding.Function(Instance.Definition, name, generatedIndex);

    protected ushort _PropertyIndex(string name, ushort generatedIndex)
        => EpMemberBinding.Property(Instance.Definition, name, generatedIndex);

    protected ushort _EventIndex(string name, ushort generatedIndex)
        => EpMemberBinding.Event(Instance.Definition, name, generatedIndex);

    /// <summary>
    /// Converts a value received over the wire to the type a generated member declares. The wire
    /// carries numbers in the narrowest width that fits, so a plain unboxing cast would fail.
    /// </summary>
    protected static T _Cast<T>(object value) => (T)RuntimeCaster.Cast(value, typeof(T))!;

    /// <summary>The current value of the property <paramref name="name"/>.</summary>
    protected object _PropertyValue(string name, ushort generatedIndex)
        => _properties[_PropertyIndex(name, generatedIndex)];

    /// <summary>
    /// Raises the proxy's own event for an occurrence. Generated proxies override this to switch
    /// on the event name, so event dispatch also survives a renumbered definition.
    /// </summary>
    protected virtual void _EmitEventByName(string name, object args)
    {
    }

    /// <summary>
    /// Whether an occurrence received for event <paramref name="index"/> passes the rules of a
    /// <c>QuantizedTensor</c>: its argument when it is one, and with <paramref name="wellKnown"/>,
    /// the parser's note, every one inside it. One that fails is dropped
    /// (docs/tensor-quantized.md, "Validation").
    /// </summary>
    internal bool _AcceptsEvent(ushort index, object args, bool wellKnown)
    {
        var refused = QuantizedTensor.RefusalOfReceived(args, wellKnown, Instance?.Warehouse);
        if (refused == null)
            return true;

        Global.Log("EpResource:EventOccurred", LogType.Warning,
            $"Dropped an occurrence of `{Instance?.Definition.Name}`.`{Instance?.Definition.GetEventDefByIndex(index)?.Name}`: {refused.Message}");
        return false;
    }

    protected internal virtual void _EmitEventByIndex(
        ushort index,
        object args,
        ResourceCursor cursor,
        DateTime recordedAt)
    {
        var et = Instance.Definition.GetEventDefByIndex(index);
        lock (_eventCursors)
        {
            if (_eventCursors.TryGetValue(index, out var previous) &&
                previous.Generation == cursor.Generation &&
                previous.Revision >= cursor.Revision)
                return;
            _eventCursors[index] = cursor;
        }

        // An occurrence whose QuantizedTensor breaks a rule of its own is dropped
        // (docs/tensor-quantized.md, "Validation").
        var refused = QuantizedTensor.RefusalOf(args);
        if (refused != null)
        {
            Global.Log("EpResource:EventOccurred", LogType.Warning,
                $"Dropped an occurrence of `{Instance.Definition.Name}`.`{et?.Name}`: {refused.Message}");
            return;
        }

        if (et != null)
            _EmitEventByName(et.Name, args);
        _events[index]?.Invoke(this, args);
        Instance.ApplyRemoteEvent(et, args, cursor, recordedAt);
        DispatchListeners(_eventListeners, index, args);
    }

    public AsyncReply _Invoke(ushort index, object args)
        => _Invoke(index, args, new EpCallOptions());

    /// <summary>
    /// As <see cref="_Invoke(ushort, object)"/>, with the handle API (docs/tensor-arguments.md,
    /// "Caller", step 5): a leased result completes at once with a <see cref="TensorLease"/> in
    /// place of each leased tensor, and nothing is read. The caller releases the handles.
    /// </summary>
    public AsyncReply _InvokeLeased(ushort index, object args)
        => _Invoke(index, args, new EpCallOptions { Leased = true });

    /// <summary>
    /// Invokes function <paramref name="index"/> with the options of the call. The declared
    /// return type and the function's name are taken from the definition when the options do not
    /// give them: the heads of a leased result are checked against them before any read.
    /// </summary>
    public AsyncReply _Invoke(ushort index, object args, EpCallOptions options)
    {
        if (options == null)
            throw new ArgumentNullException(nameof(options));

        if (_status == ResourceStatus.Destroyed)
            throw new Exception("Trying to access a destroyed object.");

        if (_status == ResourceStatus.Suspended)
            throw new Exception("Trying to access a suspended object.");

        if (index >= Instance.Definition.Functions.Length)
            throw new Exception("Function index is incorrect.");

        var ft = Instance.Definition.GetFunctionDefByIndex(index);

        if (ft == null)
            throw new Exception("Function definition not found.");

        var mismatch = EpConnection.DescribeArgumentMismatch(ft, args);
        if (mismatch != null)
            throw new ArgumentException(mismatch);

        // A QuantizedTensor argument that breaks a rule of its own is refused before anything
        // is sent (docs/tensor-quantized.md, "Validation"). A relay forwards a record it passes
        // through unchecked: the node that binds it checks it, and its message comes back.
        if (!options.Forward)
            EpConnection.RefuseQuantizedArguments(args);

        // A list given for a tensor, or a rank-1 tensor given for a list, is sent in the
        // declared form.
        args = EpConnection.ConformArguments(ft, args);

        options = options.Clone();
        options.ReturnType ??= ft.ReturnType;
        options.FunctionName ??= ft.Name;

        if (ft.IsStatic)
            return ft.StreamMode == StreamMode.None
                ? _connection.StaticCall(Instance.Definition.Id, index, args, options)
                : _connection.StaticStreamCall(Instance.Definition.Id, index, args, ft.StreamMode, options);

        return ft.StreamMode == StreamMode.None
            ? _connection.SendInvoke(_instanceId, index, args, options)
            : _connection.SendStreamInvoke(_instanceId, index, args, ft.StreamMode, options);
    }

    public AsyncStreamReply<T> _InvokeStream<T>(ushort index, object args)
        => _InvokeStream<T>(index, args, new EpCallOptions());

    /// <summary>As <see cref="_InvokeStream{T}(ushort, object)"/>, with the options of the call.</summary>
    public AsyncStreamReply<T> _InvokeStream<T>(ushort index, object args, EpCallOptions options)
    {
        if (options == null)
            throw new ArgumentNullException(nameof(options));
        if (_status == ResourceStatus.Destroyed)
            throw new Exception("Trying to access a destroyed object.");

        if (_status == ResourceStatus.Suspended)
            throw new Exception("Trying to access a suspended object.");

        var function = Instance.Definition.GetFunctionDefByIndex(index)
            ?? throw new Exception("Function definition not found.");

        if (function.StreamMode == StreamMode.None)
            throw new Exception("Function is not a stream.");

        if (function.IsStatic)
            return _connection.StaticStreamCall<T>(Instance.Definition.Id, index, args, function.StreamMode, options);

        return _connection.SendStreamInvoke<T>(_instanceId, index, args, function.StreamMode, options);
    }

    public AsyncReply Subscribe(EventDef et)
    {
        if (et == null)
        {
            var rt = new AsyncReply();
            rt.TriggerError(new AsyncException(ErrorType.Management, (ushort)ExceptionCode.MethodNotFound, ""));
            return rt;
        }

        if (!et.Subscribable && !et.Historical)
        {
            var rt = new AsyncReply();
            rt.TriggerError(new AsyncException(ErrorType.Management, (ushort)ExceptionCode.NotSubscribable, ""));
            return rt;
        }

        ResourceCursor cursor;
        lock (_eventCursors)
            cursor = _eventCursors.TryGetValue(et.Index, out var known)
                ? known
                : Instance.Cursor;
        return _connection.SendSubscribeRequest(_instanceId, et.Index, cursor);
    }

    internal AsyncReply Subscribe(EventDef et, ResourceCursor after)
    {
        if (et == null)
        {
            var reply = new AsyncReply();
            reply.TriggerError(new AsyncException(
                ErrorType.Management, (ushort)ExceptionCode.MethodNotFound, ""));
            return reply;
        }
        if (!et.Subscribable && !et.Historical)
        {
            var reply = new AsyncReply();
            reply.TriggerError(new AsyncException(
                ErrorType.Management, (ushort)ExceptionCode.NotSubscribable, ""));
            return reply;
        }
        return _connection.SendSubscribeRequest(_instanceId, et.Index, after);
    }

    public AsyncReply Subscribe(string eventName)
    {
        var et = Instance.Definition.GetEventDefByName(eventName);

        return Subscribe(et);
    }


    public AsyncReply Unsubscribe(EventDef et)
    {
        if (et == null)
        {
            var rt = new AsyncReply();
            rt.TriggerError(new AsyncException(ErrorType.Management, (ushort)ExceptionCode.MethodNotFound, ""));
            return rt;
        }

        if (!et.Subscribable && !et.Historical)
        {
            var rt = new AsyncReply();
            rt.TriggerError(new AsyncException(ErrorType.Management, (ushort)ExceptionCode.NotSubscribable, ""));
            return rt;
        }

        return _connection.SendUnsubscribeRequest(_instanceId, et.Index);
    }

    public AsyncReply Unsubscribe(string eventName)
    {
        var et = Instance.Definition.GetEventDefByName(eventName);

        return Unsubscribe(et);
    }

    /// <summary>Queries retained property changes and event occurrences.</summary>
    public AsyncReply<ResourceJournalPage> QueryJournal(ResourceJournalQuery query = null) =>
        _connection.QueryResourceJournal(_instanceId, query ?? new ResourceJournalQuery());

    /// <summary>
    /// Listen for a property change (<c>On(":propName", cb)</c>) or an
    /// exported event (<c>On("eventName", cb)</c>). For events where the
    /// TypeDef marks <see cref="EventDef.Subscribable"/> (i.e. not
    /// <c>[AutoDelivery]</c>), the first listener triggers a Subscribe
    /// request and the last <see cref="Off"/> triggers Unsubscribe —
    /// ref-counted by listener count, so redundant wire requests aren't sent
    /// for a second/third listener on the same already-subscribed event.
    /// </summary>
    public EpResource On(string name, Action<object> callback)
    {
        OnAsync(name, callback);
        return this;
    }

    /// <summary>
    /// Register a listener and complete only after a subscribable event is
    /// active on the remote endpoint. Multiple concurrent callers share the
    /// same wire-level subscription reconciliation.
    /// </summary>
    public AsyncReply OnAsync(string name, Action<object> callback)
    {
        var reply = new AsyncReply();
        if (name.StartsWith(":"))
        {
            var propertyName = name.Substring(1);
            var pt = Instance.Definition.GetPropertyDefByName(propertyName)
                ?? throw new Exception($"Unknown property \"{propertyName}\".");
            AddListener(_propertyListeners, pt.Index, callback);
            reply.Trigger(this);
            return reply;
        }

        var et = Instance.Definition.GetEventDefByName(name)
            ?? throw new Exception($"Unknown event \"{name}\".");
        AddListener(_eventListeners, et.Index, callback);
        if (et.Subscribable || et.Historical)
            ReconcileSubscription(et, reply);
        else
            reply.Trigger(this);
        return reply;
    }

    /// <summary>
    /// Registers an event listener and replays retained occurrences newer than
    /// <paramref name="after"/> before continuing with live delivery.
    /// </summary>
    public AsyncReply OnFromAsync(string name, ResourceCursor after, Action<object> callback)
    {
        var et = Instance.Definition.GetEventDefByName(name)
            ?? throw new Exception($"Unknown event \"{name}\".");
        if (!et.Historical)
            throw new InvalidOperationException($"Event `{name}` is not historical.");

        lock (_eventCursors) _eventCursors[et.Index] = after;
        var reply = new AsyncReply();
        AddListener(_eventListeners, et.Index, callback);
        ReconcileSubscription(et, reply);
        return reply;
    }

    /// <summary>Remove a listener registered with <see cref="On"/>.</summary>
    public EpResource Off(string name, Action<object> callback)
    {
        if (name.StartsWith(":"))
        {
            var pt = Instance.Definition.GetPropertyDefByName(name.Substring(1));
            if (pt != null) RemoveListener(_propertyListeners, pt.Index, callback);
            return this;
        }

        var et = Instance.Definition.GetEventDefByName(name);
        if (et == null) return this;
        RemoveListener(_eventListeners, et.Index, callback);
        if (et.Subscribable || et.Historical) ReconcileSubscription(et);
        return this;
    }

    static void AddListener(Dictionary<ushort, List<Action<object>>> map, ushort index, Action<object> callback)
    {
        lock (map)
        {
            if (!map.TryGetValue(index, out var list))
            {
                list = new List<Action<object>>();
                map[index] = list;
            }
            list.Add(callback);
        }
    }

    static void RemoveListener(Dictionary<ushort, List<Action<object>>> map, ushort index, Action<object> callback)
    {
        lock (map)
            if (map.TryGetValue(index, out var list))
                list.Remove(callback);
    }

    bool WantsEvent(ushort index)
    {
        if (ListenerCount(_eventListeners, index) > 0 || _events[index] != null)
            return true;
        lock (_relayHolds)
            return _relayHolds.TryGetValue(index, out var holds) && holds > 0;
    }

    /// <summary>
    /// Counts a peer this node relays <paramref name="et"/> to, and completes once the event is
    /// subscribed where the resource is. <paramref name="after"/> is asked for only when that
    /// subscription is made now. A hold that fails is not kept.
    /// </summary>
    internal AsyncReply HoldSubscription(EventDef et, ResourceCursor after)
    {
        var reply = new AsyncReply();
        if (et == null || (!et.Subscribable && !et.Historical))
        {
            reply.TriggerError(new AsyncException(
                ErrorType.Management,
                (ushort)(et == null ? ExceptionCode.MethodNotFound : ExceptionCode.NotSubscribable), ""));
            return reply;
        }

        bool first;
        lock (_relayHolds)
        {
            _relayHolds.TryGetValue(et.Index, out var holds);
            _relayHolds[et.Index] = holds + 1;
            first = holds == 0;
        }

        if (first && et.Historical && after.Generation != Guid.Empty)
        {
            bool subscribed;
            lock (_subscribedEvents) subscribed = _subscribedEvents.Contains(et.Index);
            if (!subscribed)
                lock (_eventCursors) _eventCursors[et.Index] = after;
        }

        var made = new AsyncReply();
        made.Then(_ => reply.Trigger(this)).Error(error =>
        {
            DropHold(et.Index);
            reply.TriggerError(error);
        });
        ReconcileSubscription(et, made);
        return reply;
    }

    /// <summary>Ends a hold of <see cref="HoldSubscription"/>; the last one ends the subscription.</summary>
    internal AsyncReply ReleaseSubscription(EventDef et)
    {
        var reply = new AsyncReply();
        if (et == null || !DropHold(et.Index))
        {
            reply.Trigger(this);
            return reply;
        }

        ReconcileSubscription(et, reply);
        return reply;
    }

    bool DropHold(ushort index)
    {
        lock (_relayHolds)
        {
            if (!_relayHolds.TryGetValue(index, out var holds) || holds <= 0)
                return false;
            if (holds == 1) _relayHolds.Remove(index);
            else _relayHolds[index] = holds - 1;
            return true;
        }
    }

    static int ListenerCount(Dictionary<ushort, List<Action<object>>> map, ushort index)
    {
        lock (map)
            return map.TryGetValue(index, out var list) ? list.Count : 0;
    }

    static void DispatchListeners(Dictionary<ushort, List<Action<object>>> map, ushort index, object value)
    {
        Action<object>[] callbacks;
        lock (map)
        {
            if (!map.TryGetValue(index, out var list) || list.Count == 0) return;
            callbacks = list.ToArray();
        }
        foreach (var callback in callbacks)
            callback(value);
    }

    /// <summary>
    /// Called from <see cref="_Reattach"/>: reset our belief about server-side
    /// subscription state (a fresh connection starts with none) and re-run
    /// reconciliation for every subscribable event that still has active
    /// listeners, so subscriptions survive an unexpected disconnect +
    /// automatic reconnect transparently.
    /// </summary>
    /// <summary>Makes the event subscriptions again after the node forgot them.</summary>
    internal void _Resubscribe() => ReconcileAllSubscriptions();

    void ReconcileAllSubscriptions()
    {
        lock (_subscribedEvents) _subscribedEvents.Clear();
        lock (_reconciling) _reconciling.Clear();

        foreach (var et in Instance.Definition.Events)
        {
            if (!et.Subscribable && !et.Historical) continue;
            if (WantsEvent(et.Index)) ReconcileSubscription(et);
        }
    }

    /// <summary>
    /// Settle the wire subscription state for <paramref name="et"/> toward
    /// whatever the current listener count implies, rechecking the *current*
    /// desired state on each step — so a burst of On()/Off() calls while a
    /// request is in flight is coalesced into whatever the state actually is
    /// once the in-flight request settles, rather than replaying every
    /// transition.
    /// </summary>
    void ReconcileSubscription(EventDef et, AsyncReply waiter = null)
    {
        if (waiter != null)
        {
            lock (_subscriptionWaiters)
            {
                if (!_subscriptionWaiters.TryGetValue(et.Index, out var waiters))
                {
                    waiters = new List<AsyncReply>();
                    _subscriptionWaiters[et.Index] = waiters;
                }
                waiters.Add(waiter);
            }
        }

        lock (_reconciling)
        {
            if (!_reconciling.Add(et.Index)) return;
        }
        StepSubscription(et);
    }

    void StepSubscription(EventDef et)
    {
        bool desired;
        bool actual;
        lock (_subscribedEvents)
        {
            actual = _subscribedEvents.Contains(et.Index);
        }
        // The listeners of `On()`/`Off()`, a native `+=` delegate assigned via TrySetMember, or
        // a peer this node relays the event to: any of them wanting delivery is enough.
        desired = WantsEvent(et.Index);

        if (desired == actual)
        {
            CompleteSubscriptionReconciliation(et.Index, null);
            return;
        }

        var request = desired ? Subscribe(et) : Unsubscribe(et);
        request.Then((_) =>
        {
            lock (_subscribedEvents)
            {
                if (desired) _subscribedEvents.Add(et.Index);
                else _subscribedEvents.Remove(et.Index);
            }
            // Re-check: the desired state may have changed while this request
            // was in flight (another On()/Off() call came in meanwhile).
            StepSubscription(et);
        }).Error((error) =>
        {
            // Leave `_subscribedEvents` as-is; the next On()/Off() call that
            // changes the listener count re-triggers reconciliation, so a
            // transient failure here just needs another transition to retry.
            CompleteSubscriptionReconciliation(et.Index, error);
        });
    }

    void CompleteSubscriptionReconciliation(ushort eventIndex, AsyncException error)
    {
        lock (_reconciling) _reconciling.Remove(eventIndex);

        AsyncReply[] waiters = null;
        lock (_subscriptionWaiters)
        {
            if (_subscriptionWaiters.TryGetValue(eventIndex, out var pending))
            {
                waiters = pending.ToArray();
                _subscriptionWaiters.Remove(eventIndex);
            }
        }

        if (waiters == null) return;
        foreach (var waiter in waiters)
        {
            if (error == null) waiter.Trigger(this);
            else waiter.TriggerError(error);
        }
    }


    public override bool TryInvokeMember(InvokeMemberBinder binder, object[] args, out object result)
    {
        if (_status == ResourceStatus.Destroyed)
            throw new Exception("Trying to access a destroyed object.");

        if (_status == ResourceStatus.Suspended)
            throw new Exception("Trying to access a suspended object.");


        if (_status != ResourceStatus.Published)
        {
            result = null;
            return false;
        }

        var ft = Instance.Definition.GetFunctionDefByName(binder.Name) 
            ?? throw new Exception($"{binder.Name} does not exist");

        var reply = new AsyncReply<object>();


        if (args.Length == 1)
        {
            // Detect anonymous types
            var type = args[0].GetType();


            if (Codec.IsAnonymous(type))
            {
                var indexedArgs = new Map<byte, object>();

                var pis = type.GetProperties();

                for (byte i = 0; i < ft.Arguments.Length; i++)
                {
                    var pi = pis.FirstOrDefault(x => x.Name == ft.Arguments[i].Name);
                    if (pi != null)
                        indexedArgs.Add(i, pi.GetValue(args[0]));
                }

                result = _Invoke(ft.Index, indexedArgs);
            }
            else if (args[0] is object[] || args[0] is Map<byte, object>)
            {
                result = _Invoke(ft.Index, new object[] { args });
            }
            else
            {
                result = _Invoke(ft.Index, args);
            }
        }
        else
        {

            result = _Invoke(ft.Index, args);
        }

        return true;

    }

    ///// <summary>
    ///// Get a property value.
    ///// </summary>
    ///// <param name="index">Zero-based property index.</param>
    ///// <returns>Value</returns>
    //protected internal object _Get(ushort index)
    //{
    //}

    public bool TryGetPropertyValue(ushort index, out object value)
    {
        if (index >= _properties.Length)
        {
            value = null;
            return false;
        }
        else
        {
            value = _properties[index];
            return true;
        }
    }

    public override bool TryGetMember(GetMemberBinder binder, out object result)
    {
        if (_status == ResourceStatus.Destroyed)
            throw new Exception("Trying to access a destroyed object.");


        result = null;

        if (_status != ResourceStatus.Published)
            return false;

        var pt = Instance.Definition.GetPropertyDefByName(binder.Name);

        if (pt != null)
        {
            result = _properties[pt.Index];
            return true;
        }
        else
        {
            var et = Instance.Definition.GetEventDefByName(binder.Name);
            if (et == null)
                return false;

            result = _events[et.Index];

            return true;
        }
    }


    internal void _UpdatePropertyByIndex(
        ushort index,
        object value,
        ResourceCursor cursor,
        DateTime recordedAt,
        bool wellKnown = false)
    {
        var pt = Instance.Definition.GetPropertyDefByIndex(index);
        if (!Instance.IsNewerPropertyRevision(index, cursor))
            return;

        // A QuantizedTensor that breaks a rule of its own, the value or, with the parser's note,
        // one anywhere inside it, is dropped and the property keeps its value. Nothing is asked
        // again: the node would send the same record (docs/tensor-quantized.md, "Validation").
        var refused = QuantizedTensor.RefusalOfReceived(value, wellKnown, Instance?.Warehouse);
        if (refused != null)
        {
            Global.Log("EpResource:PropertyModified", LogType.Warning,
                $"Dropped an update of `{Instance.Definition.Name}`: property `{pt?.Name}`: {refused.Message}");
            return;
        }

        // The node validates before it sends, so this is a peer that broke its own declaration.
        // The update is dropped, the copy keeps its last valid value and revision, and the
        // node is asked for the whole state.
        var mismatch = value is TensorHead received
            ? DescribeHeadMismatch(pt, received)
            : TruTensor.DescribeMismatch(pt?.ValueType, value);
        if (mismatch != null)
        {
            Global.Log("EpResource:PropertyModified", LogType.Warning,
                $"Dropped an update of `{Instance.Definition.Name}`: property `{pt.Name}` {mismatch}");
            RequestResynchronization(index, cursor.Revision);
            return;
        }

        // A whole value is something later regions can build on again.
        lock (_unsynchronized)
            _unsynchronized.Remove(index);

        // A head ends a load in flight and starts a new one when the tensor is wanted.
        var visible = TakeState(index, value, out var head, out var started);
        Instance.ApplyRemotePropertyModification(pt, visible, cursor, recordedAt, head: head);
        DispatchListeners(_propertyListeners, index, visible);

        if (started != null)
            Pump(started);
    }

    /// <summary>
    /// Applies a region update: the elements are copied into the buffer this proxy holds, and
    /// the tensor object is replaced with a new one over that buffer, so that code comparing
    /// references sees a change. An update that does not fit the value held, or that builds on
    /// another revision than the one held, is never guessed at: it is discarded and the node is
    /// asked for the whole state.
    /// </summary>
    internal void _UpdatePropertyRegionByIndex(
        ushort index,
        ulong baseAge,
        int[] offset,
        object value,
        ResourceCursor cursor,
        DateTime recordedAt)
    {
        var pt = Instance.Definition.GetPropertyDefByIndex(index);
        if (pt == null || !Instance.IsNewerPropertyRevision(index, cursor))
            return;

        bool waiting;
        lock (_unsynchronized)
            waiting = _unsynchronized.ContainsKey(index);

        if (waiting)
        {
            // The whole value is on its way; this region may or may not be in it.
            RequestResynchronization(index, cursor.Revision);
            return;
        }

        // Three states (docs/tensor-large.md): loaded, where the tensor is the property's value;
        // loading, where a buffer is being filled; and unloaded, where only the head is held.
        TensorHead head;
        TensorLoad load;

        lock (_tensorSync)
        {
            _heads.TryGetValue(index, out head);
            _loads.TryGetValue(index, out load);
        }

        // A region of a ragged property is one of its values tensor (docs/tensor-ragged.md).
        var holder = _properties[index];
        var current = load?.Buffer ?? (head == null ? ValuesOf(holder) : null);
        var elements = value as Tensor;
        // A region that was too large to send: its shape, and no elements.
        var regionHead = value as TensorHead;
        var heldAge = Instance.GetAge(index) ?? 0;
        string reason = null;

        var shape = current != null ? current.ShapeArray : head?.ShapeArray;
        var elementType = current?.ElementType ?? head?.ElementType;
        var description = head != null
            ? head.DescribeWithValues()
            : holder is RaggedTensor && load == null ? DescribeHeld(holder) : current?.ToString();

        // A ragged value as the Value of a region is refused before the region is looked at, and
        // the copy, which has missed a revision, is taken whole (docs/tensor-ragged.md, "Heads").
        if (value is RaggedTensor raggedRegion)
        {
            Global.Log("EpResource:PropertyRegionModified", LogType.Warning,
                $"Discarded a region update of `{Instance.Definition.Name}`: property `{pt.Name}`: " +
                RaggedTensor.RegionValueMessage(raggedRegion));
            RequestResynchronization(index, cursor.Revision);
            return;
        }

        // The region is a change to one revision of the tensor. A copy at another revision
        // has missed an update, whatever lost it, and the elements would land on old content.
        // The check compares ages and not elements, so it is the same in all three states.
        if (cursor.Generation != Instance.Generation)
            reason = "belongs to another generation than the update";
        else if (heldAge != baseAge)
            reason = $"is at revision {heldAge} and the update builds on revision {baseAge}";
        else if (shape == null)
            reason = "holds no tensor";
        else if (elements == null && regionHead == null)
            reason = $"is {description} and the update carries no tensor";
        else if ((elements?.ElementType ?? regionHead.ElementType) != elementType)
            reason = $"is {description} and cannot take a region of {elements?.ElementType ?? regionHead.ElementType}";
        else if (!TensorRegion.Fits(shape, offset, elements?.ShapeArray ?? regionHead.ShapeArray))
            reason = $"is {description} and {TensorRegion.DescribeMissing(offset, elements?.ShapeArray ?? regionHead.ShapeArray)}";

        if (reason != null)
        {
            Global.Log("EpResource:PropertyRegionModified", LogType.Warning,
                $"Discarded a region update of `{Instance.Definition.Name}`: property `{pt.Name}` {reason}.");
            RequestResynchronization(index, cursor.Revision);
            return;
        }

        var region = elements != null ? new TensorRegion(offset, elements) : null;
        TensorLoad fetch = null;

        if (current != null && region != null)
        {
            current.AssignRegion(region);
        }
        else if (current != null)
        {
            // The elements are fetched in chunks into the tensor held. Until they arrive the
            // copy is behind in that box.
            lock (_tensorSync)
            {
                if (load == null || !IsCurrent_NoLock(load))
                    _loads[index] = load = new TensorLoad { Index = index, Buffer = current, Whole = false };

                foreach (var chunk in TensorChunks.Plan(offset, regionHead.ShapeArray, current.ElementSize, _connection.ChunkBytes))
                    load.Pending.Enqueue(chunk);

                load.TotalBytes += regionHead.ByteLength;
                fetch = load;
            }
        }

        object visible;

        if (current != null && load == null)
        {
            // A new object over the same buffer, so that code comparing references sees a change.
            visible = OverValues(holder, current.WithSameBuffer());
            _properties[index] = visible;
        }
        else
        {
            visible = _properties[index];
        }

        Instance.ApplyRemotePropertyModification(pt, visible, cursor, recordedAt, region, offset, null, regionHead);
        DispatchListeners(_propertyListeners, index, visible);

        if (fetch != null)
            Pump(fetch);
    }

    /// <summary>
    /// Marks a property as not trustworthy and asks the node for the whole state, once for any
    /// number of properties that fail while the request is in flight.
    /// </summary>
    /// <summary>
    /// A notification of this property carried a value this library cannot decode: the copy
    /// is behind and is taken whole again (docs/protocol-compatibility.md).
    /// </summary>
    internal void _ValueNotDecoded(ushort index, ulong revision) => RequestResynchronization(index, revision);

    void RequestResynchronization(ushort index, ulong discardedRevision)
    {
        lock (_unsynchronized)
        {
            if (!_unsynchronized.TryGetValue(index, out var newest) || discardedRevision > newest)
                _unsynchronized[index] = discardedRevision;

            // A proxy without a connection keeps the mark; the reattach of the next
            // connection brings the state.
            if (_resynchronizing || _connection == null)
                return;

            _resynchronizing = true;
        }

        _connection.Resynchronize(this).Error(ex =>
        {
            // The properties stay marked, so the next update that cannot be applied asks again.
            lock (_unsynchronized)
                _resynchronizing = false;

            Global.Log("EpResource:Resynchronize", LogType.Warning,
                $"`{Instance.Definition.Name}` could not be resynchronized: {ex.Message}");
        });
    }

    /// <summary>
    /// Merges the whole state the node sent in answer to <see cref="RequestResynchronization"/>.
    /// A property this proxy already holds at a newer revision is kept, and so is the last valid
    /// value of a property whose new value breaks its declaration. A snapshot that holds a
    /// <see cref="QuantizedTensor"/> breaking a rule never reaches here: the connection fails the
    /// whole resynchronization instead.
    /// </summary>
    internal void _Resynchronize(Map<ushort, PropertyValue> state, ResourceCursor cursor)
    {
        if (_properties == null)
            return;

        var sameGeneration = Instance.Generation == cursor.Generation;
        var again = false;

        foreach (var kv in state)
        {
            var index = kv.Key;
            if (index >= _properties.Length)
                continue;

            var pt = Instance.Definition.GetPropertyDefByIndex(index);
            if (pt == null)
                continue;

            var age = kv.Value.Age ?? 0;
            var propertyCursor = new ResourceCursor(cursor.Generation, age);

            ulong discarded;
            bool marked;
            lock (_unsynchronized)
                marked = _unsynchronized.TryGetValue(index, out discarded);

            // An update newer than this snapshot was discarded while it was on its way.
            if (marked && sameGeneration && discarded > age)
            {
                again = true;
                continue;
            }

            var mismatch = kv.Value.Value is TensorHead received
                ? DescribeHeadMismatch(pt, received)
                : TruTensor.DescribeMismatch(pt.ValueType, kv.Value.Value);
            if (mismatch != null)
            {
                Global.Log("EpResource:Resynchronize", LogType.Warning,
                    $"Kept the last value of `{Instance.Definition.Name}`: property `{pt.Name}` {mismatch}");
                lock (_unsynchronized)
                    _unsynchronized.Remove(index);
                continue;
            }

            lock (_unsynchronized)
                _unsynchronized.Remove(index);

            // Marked properties take the snapshot even at the revision already recorded: the
            // revision is right and the content is what could not be trusted.
            if (!marked && sameGeneration && !Instance.IsNewerPropertyRevision(index, propertyCursor))
                continue;

            var visible = TakeState(index, kv.Value.Value, out var head, out var started);
            Instance.SetAge(index, kv.Value.Age);
            Instance.SetModificationDate(index, kv.Value.Date);
            Instance.ApplyRemotePropertyModification(pt, visible, propertyCursor, kv.Value.Date ?? DateTime.UtcNow, head: head);
            DispatchListeners(_propertyListeners, index, visible);

            if (started != null)
                Pump(started);
        }

        Instance.ObserveRemoteCursor(cursor, DateTime.MinValue);

        if (!sameGeneration)
        {
            lock (_eventCursors)
                foreach (var eventDef in Instance.Definition.Events)
                    _eventCursors[eventDef.Index] = cursor;
        }

        lock (_unsynchronized)
            _resynchronizing = false;

        // The node replaced the attachment, which dropped its event subscriptions.
        ReconcileAllSubscriptions();

        if (again)
        {
            ushort index = 0;
            ulong revision = 0;

            lock (_unsynchronized)
            {
                foreach (var kv in _unsynchronized)
                {
                    index = kv.Key;
                    revision = kv.Value;
                    break;
                }
            }

            RequestResynchronization(index, revision);
        }
    }

    /// <summary>
    /// Set property value.
    /// </summary>
    /// <param name="index">Zero-based property index.</param>
    /// <param name="value">Value</param>
    /// <returns>Indicator when the property is set.</returns>
    //protected object _SetSync(ushort index, object value)
    //{
    //}

    ///// <summary>
    ///// Set property value.
    ///// </summary>
    ///// <param name="index">Zero-based property index.</param>
    ///// <param name="value">Value</param>
    ///// <returns>Indicator when the property is set.</returns>
    //protected internal AsyncReply<object> _Set(ushort index, object value)
    //{
    //}

    public override bool TrySetMember(SetMemberBinder binder, object value)
    {
        if (_status == ResourceStatus.Destroyed)
            throw new Exception("Trying to access a destroyed object.");

        if (_status == ResourceStatus.Suspended)
            throw new Exception("Trying to access a suspended object.");

        if (_status != ResourceStatus.Published)
            return false;

        var pt = Instance.Definition.GetPropertyDefByName(binder.Name);

        if (pt != null)
        {
            SetResourceProperty(pt.Index, value);
            return true;
        }
        else
        {
            var et = Instance.Definition.GetEventDefByName(binder.Name);
            if (et == null)
                return false;

            // `r.Milestone += handler` desugars to a get (TryGetMember) + a
            // DLR-computed `Delegate.Combine` + this set — so this slot is
            // already a proper multicast delegate across multiple `+=`
            // subscribers. What's new is noticing the null <-> non-null
            // transition to (un)subscribe on the wire, matching `On`/`Off`.
            var wasEmpty = _events[et.Index] == null;
            _events[et.Index] = (EpResourceEvent)value;
            var isEmpty = _events[et.Index] == null;

            if (wasEmpty != isEmpty && et.Subscribable)
                ReconcileSubscription(et);

            return true;
        }

    }


    /// <summary>
    /// Resource interface.
    /// </summary>
    public Instance Instance
    {
        get;
        set;
    }

    public TypeDef ResourceDefinition
    {
        get
        {
            return _typeDef;
        }
        internal set
        {
            _typeDef = value;
        }
    }

    /// <summary>
    /// Create a new instance of distributed resource.
    /// </summary>
    public EpResource()
    {
        //stack = new DistributedResourceStack(this);
        //this.Instance.ResourceModified += this.OnModified;

    }

    /// <summary>
    /// Resource interface.
    /// </summary>
    /// <param name="trigger"></param>
    /// <returns></returns>
    public AsyncReply<bool> Handle(ResourceOperation operation, IResourceContext context = null)
    {

        if (operation == ResourceOperation.Initialize)
        {
            this.Instance.PropertyModified += (x) =>
                    this.PropertyChanged?.Invoke(this, new ResourcePropertyChangedEventArgs(x.Name));
        }
        // do nothing.
        return new AsyncReply<bool>(true);
    }

    protected virtual void EmitPropertyChanged(string name)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public PropertyValue[] SerializeResource()
    {
        var props = new PropertyValue[_properties.Length];

        for (var i = 0; i < _properties.Length; i++)
            props[i] = new PropertyValue(GetResourceProperty((ushort)i),
                                        Instance.GetAge((ushort)i),
                                        Instance.GetModificationDate((ushort)i));

        return props;
    }

    public Map<ushort, PropertyValue> SerializeResourceAfter(ulong age = 0)
    {
        var rt = new Map<ushort, PropertyValue>();

        for (var i = 0; i < _properties.Length; i++)
            if (Instance.GetAge((ushort)i) > age)
                rt.Add((ushort)i, new PropertyValue(GetResourceProperty((ushort)i),
                                            Instance.GetAge((ushort)i),
                                            Instance.GetModificationDate((ushort)i)));


        return rt;
    }




    /// <summary>
    /// The state of a property as a relay passes it on: its value, or the head of a tensor
    /// whose elements this proxy does not hold at the age it holds.
    /// </summary>
    public object GetResourceProperty(ushort index)
    {
        if (index >= _properties.Length)
            return null;

        lock (_tensorSync)
            if (_heads.TryGetValue(index, out var head))
                return head;

        return _properties[index];
    }

    public AsyncReply SetResourcePropertyAsync(ushort index, object value)
    {
        if (_status == ResourceStatus.Destroyed)
            throw new Exception("Trying to access a destroyed object.");

        if (_status == ResourceStatus.Suspended)
            throw new Exception("Trying to access a suspended object.");

        if (_status != ResourceStatus.Published)
            throw new Exception("Resource is not published.");

        if (index >= _properties.Length)
            throw new Exception("Property index not found."); ;

        var definition = Instance.Definition.GetPropertyDefByIndex(index);
        var mismatch = TruTensor.DescribeMismatch(definition?.ValueType, value);
        if (mismatch != null)
            throw new ArgumentException($"Property `{definition.Name}` {mismatch}");

        // A QuantizedTensor written to a remote property is checked before SetProperty is sent
        // (docs/tensor-quantized.md, "Validation").
        QuantizedTensor.Refuse(value);

        value = TensorCaster.ConformToDeclared(definition?.ValueType, value);

        var reply = new AsyncReply<object>();

        _connection.SendSetProperty(_instanceId, index, value)
                    .Then((res) =>
                    {
                        // not really needed, server will always send property modified, 
                        // this only happens if the programmer forgot to emit in property setter
                        lock (_tensorSync)
                            if (!_heads.ContainsKey(index) && !_loads.ContainsKey(index))
                                _properties[index] = value;
                        reply.Trigger(null);
                    })
                    .Error(reply.TriggerError);

        return reply;

    }

    public void SetResourceProperty(ushort index, object value)
    {
        // Don't set the same current value
        if (_properties[index] == value)
            return;

        SetResourcePropertyAsync(index, value).Wait();

        return;
    }

    ~EpResource()
    {
        Destroy();
    }
}
