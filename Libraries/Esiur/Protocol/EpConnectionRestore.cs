#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Esiur.Core;
using Esiur.Data;
using Esiur.Misc;
using Esiur.Resource;

namespace Esiur.Protocol;

// Restoring the attached resources after a reconnect (docs/connection-state.md, "Restoring").
partial class EpConnection
{
    /// <summary>Reattach requests that wait for their answer at once while resources are restored.</summary>
    internal const int RestoreWindow = 64;

    ResourceRestore? _restore;

    /// <summary>
    /// Reattaches <paramref name="resources"/>, many at a time. One that fails costs itself and
    /// not the others. Returns when every one of them is restored or has failed.
    /// </summary>
    async Task RestoreResources(List<EpResource> resources, Func<bool> sessionEnded)
    {
        resources = resources.Distinct().ToList();
        if (resources.Count == 0)
            return;

        // A node counts the attaches in progress of a connection against this limit.
        var limit = ParsingWarehouse.Configuration.ResourceAttachments.MaximumPendingAttachmentsPerConnection;
        var window = limit > 0 ? Math.Min(limit, RestoreWindow) : RestoreWindow;

        var restore = new ResourceRestore(this, resources, window, sessionEnded);
        Volatile.Write(ref _restore, restore);

        try
        {
            var restoring = new List<Task>(resources.Count);

            foreach (var resource in resources)
            {
                await restore.Slots.WaitAsync().ConfigureAwait(false);

                // Those not asked for yet are still suspended: the next reconnect restores them.
                if (sessionEnded())
                {
                    restore.Slots.Release();
                    break;
                }

                restoring.Add(RestoreResource(resource, restore, sessionEnded, mayAskAgain: true));
            }

            // With every slot taken, every request is answered.
            for (var i = 0; i < window; i++)
                await restore.Slots.WaitAsync().ConfigureAwait(false);

            // A node with a lower limit refused some. One at a time is within any limit.
            foreach (var resource in restore.TakeRefused())
            {
                if (sessionEnded())
                    break;

                restoring.Add(RestoreResource(resource, restore, sessionEnded, mayAskAgain: false));
                await restore.Slots.WaitAsync().ConfigureAwait(false);
            }

            restore.StopExpecting();
            await Task.WhenAll(restoring).ConfigureAwait(false);
        }
        finally
        {
            restore.StopExpecting();
            Interlocked.CompareExchange(ref _restore, null, restore);
        }

        // A graph is published when all of it is attached, and a resource may have been restored
        // before one it refers to.
        foreach (var resource in resources)
            if (resource.Status == ResourceStatus.Attached)
                PublishGraph(resource);
    }

    async Task RestoreResource(EpResource resource, ResourceRestore restore, Func<bool> sessionEnded, bool mayAskAgain)
    {
        var askAgain = false;

        Global.Log("EpConnection", LogType.Debug, "Restoring " + resource.ResourceLink);

        try
        {
            // Reattach resolves the link and registers the resource under whatever id the node has
            // for it now: the instance id is not permanent, only the link is.
            _suspendedResources.Remove(resource.ResourceInstanceId);

            // With the last-known cursor, only what changed while disconnected is transferred.
            await Reattach(resource.ResourceLink, resource.ReattachCursor, resource);

            Global.Log("EpConnection", LogType.Debug, "Restored " + resource.ResourceInstanceId);
        }
        catch (Exception ex)
        {
            // The node no longer has it.
            if (ex is AsyncException { Code: ExceptionCode.ResourceNotFound })
                return;

            if (mayAskAgain && ex is AsyncException { Code: ExceptionCode.AttachmentLimitExceeded })
            {
                askAgain = true;
                _suspendedResources[resource.ResourceInstanceId] = new WeakReference<EpResource>(resource);
                return;
            }

            Global.Log("EpConnection", LogType.Warning,
                $"Could not restore {resource.ResourceLink}: {ex.Message}");

            // A record its reply held broke its own rules: it is not reattached on its own
            // (docs/tensor-quantized.md).
            if (ex is AsyncException error && QuantizedTensor.IsRefusal(error))
                return;

            // It is as suspended as before, and the next reconnect tries again.
            if (!_closedByApplication && (AutoReconnect || !sessionEnded()))
                _suspendedResources[resource.ResourceInstanceId] = new WeakReference<EpResource>(resource);
        }
        finally
        {
            if (askAgain)
                restore.Refused(resource);
            else
                restore.Settled(resource);
        }
    }

    /// <summary>
    /// The resources of one restore between the request and the merge. The node answers for them
    /// with the ids it has now, and a value in one answer can refer to a resource whose answer is
    /// still to come. Attaching that one by its id would make a second proxy of it, or be refused
    /// as a duplicate, so <see cref="FetchResource"/> asks here first: an id waits until the id of
    /// every resource is known, and one that is being restored is the proxy the application holds.
    /// </summary>
    sealed class ResourceRestore
    {
        readonly EpConnection _connection;
        readonly Func<bool> _sessionEnded;
        readonly object _sync = new object();

        // Not answered yet.
        readonly HashSet<EpResource> _unidentified;
        // Answered and not merged yet, by the id of the answer.
        readonly Dictionary<uint, (EpResource Resource, AsyncReply<EpResource> Reply)> _merging
            = new Dictionary<uint, (EpResource, AsyncReply<EpResource>)>();

        List<(uint Id, uint[]? Sequence, AsyncReply<EpResource> Reply)> _waiting
            = new List<(uint, uint[]?, AsyncReply<EpResource>)>();
        List<EpResource> _refused = new List<EpResource>();
        bool _allIdentified;
        bool _resuming;

        /// <summary>One per request that may wait for its answer; free again once it is answered.</summary>
        public SemaphoreSlim Slots { get; }

        public ResourceRestore(EpConnection connection, List<EpResource> resources, int window, Func<bool> sessionEnded)
        {
            _connection = connection;
            _sessionEnded = sessionEnded;
            _unidentified = new HashSet<EpResource>(resources);
            Slots = new SemaphoreSlim(window);
        }

        /// <summary>Whether <paramref name="resource"/> is restored here and not answered yet.</summary>
        public bool Expects(EpResource resource)
        {
            lock (_sync)
                return _unidentified.Contains(resource);
        }

        /// <summary>The node answered for <paramref name="resource"/>, which has this id now.</summary>
        public void Identified(EpResource resource, uint id, AsyncReply<EpResource> reply)
        {
            lock (_sync)
            {
                if (!_unidentified.Remove(resource))
                    return;

                _merging[id] = (resource, reply);
            }

            Slots.Release();
            ResumeWaiting();
        }

        /// <summary><paramref name="resource"/> is restored, or will not be.</summary>
        public void Settled(EpResource resource)
        {
            bool unanswered;
            lock (_sync)
            {
                unanswered = _unidentified.Remove(resource);
                foreach (var id in _merging.Where(x => ReferenceEquals(x.Value.Resource, resource)).Select(x => x.Key).ToArray())
                    _merging.Remove(id);
            }

            if (unanswered)
                Slots.Release();

            ResumeWaiting();
        }

        /// <summary>The node has too many attaches in progress: asked again later, and expected until then.</summary>
        public void Refused(EpResource resource)
        {
            lock (_sync)
                _refused.Add(resource);

            Slots.Release();
        }

        public List<EpResource> TakeRefused()
        {
            lock (_sync)
            {
                var refused = _refused;
                _refused = new List<EpResource>();
                return refused;
            }
        }

        /// <summary>No further answer comes.</summary>
        public void StopExpecting()
        {
            lock (_sync)
                _unidentified.Clear();

            ResumeWaiting();
        }

        /// <summary>
        /// What a fetch of <paramref name="id"/> gets while resources are restored, or false when
        /// it is a fetch like any other.
        /// </summary>
        public bool TryFetch(uint id, uint[]? sequence, out AsyncReply<EpResource>? reply)
        {
            lock (_sync)
            {
                if (_merging.TryGetValue(id, out var entry))
                {
                    // Within a graph the proxy is enough, and waiting for it could be a cycle.
                    // Anyone else (the application, a notification) gets it once it is merged.
                    reply = sequence != null && sequence.Length > 0
                        ? new AsyncReply<EpResource>(entry.Resource)
                        : entry.Reply;
                    return true;
                }

                if (_allIdentified)
                {
                    reply = null;
                    return false;
                }

                reply = new AsyncReply<EpResource>();
                _waiting.Add((id, sequence, reply));
                return true;
            }
        }

        // Once every id is known, the fetches that waited go on in the order they came. Those that
        // come meanwhile queue behind them, so notifications keep their order.
        void ResumeWaiting()
        {
            lock (_sync)
            {
                if (_resuming || _allIdentified || _unidentified.Count > 0)
                    return;
                _resuming = true;
            }

            while (true)
            {
                List<(uint Id, uint[]? Sequence, AsyncReply<EpResource> Reply)> batch;
                lock (_sync)
                {
                    if (_waiting.Count == 0)
                    {
                        _allIdentified = true;
                        return;
                    }

                    batch = _waiting;
                    _waiting = new List<(uint, uint[]?, AsyncReply<EpResource>)>();
                }

                foreach (var (id, sequence, reply) in batch)
                    Resume(id, sequence, reply);
            }
        }

        void Resume(uint id, uint[]? sequence, AsyncReply<EpResource> reply)
        {
            try
            {
                if (_sessionEnded())
                {
                    reply.TriggerError(new AsyncException(ErrorType.Management, 0, "Connection closed"));
                    return;
                }

                AsyncReply<EpResource>? found;
                lock (_sync)
                    found = !_merging.TryGetValue(id, out var entry) ? null
                        : sequence != null && sequence.Length > 0 ? new AsyncReply<EpResource>(entry.Resource)
                        : entry.Reply;

                (found ?? _connection.FetchResourceNow(id, sequence!))
                    .Then(resource => reply.Trigger(resource))
                    .Error(ex => reply.TriggerError(ex));
            }
            catch (Exception ex)
            {
                // A reply nobody handles the error of throws it.
                Global.Log(ex);
            }
        }
    }
}
