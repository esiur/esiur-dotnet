#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Misc;
using Esiur.Net.Packets;
using Esiur.Resource;
using Esiur.Security.Authority;

namespace Esiur.Protocol;

// Client side of EpPacketRequest.SyncTypeDefs. See docs/typedef-sync.md.
partial class EpConnection
{
    /// <summary>
    /// How long connection establishment waits for the node to answer <c>SyncTypeDefs</c>. A node
    /// that predates the request ignores it; the cache is then dropped and the connection carries
    /// on with lazy fetching instead of waiting forever.
    /// </summary>
    public static TimeSpan TypeDefSyncTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Validates the warehouse's cached definitions for the remote domain with the node and
    /// brings the cache and this connection's id map in line with what the node answers. Always
    /// completes (true when the cache was validated or empty, false when it had to be dropped),
    /// so connection establishment can continue.
    /// </summary>
    internal AsyncReply<bool> SyncTypeDefCache()
    {
        var reply = new AsyncReply<bool>();
        var warehouse = Instance?.Warehouse;

        var cached = warehouse?.GetCachedRemoteTypeDefs(_remoteDomain)
                         // Those of a peer that dialled this node are not this node's to validate.
                         .Where(definition => !definition.FromCaller && definition.Id != 0 && !string.IsNullOrEmpty(definition.Name)
                                              // A well-known id is never synced (docs/tensor-quantized.md).
                                              && !WellKnownTypeDefs.IsWellKnown(definition.Id))
                         .ToList()
                     ?? new List<RemoteTypeDef>();

        if (warehouse == null || cached.Count == 0)
        {
            reply.Trigger(true);
            return reply;
        }

        var entries = new object[cached.Count];
        for (var i = 0; i < cached.Count; i++)
        {
            var definition = cached[i];
            entries[i] = IndexedStructureCodec.ToMap(new TypeDefCacheEntry
            {
                Id = definition.Id,
                Name = definition.Name,
                Kind = definition.Kind,
                Version = definition.Version,
                Signature = definition.Signature,
            });
        }

        // Completes `reply` once, whichever of the answer, a failure or the timeout comes first.
        // (Not disposed here: this method returns before the node answers, and the token is still
        // needed then. It holds no timer or handle, so letting it be collected is enough.)
        var settled = 0;
        var answered = new CancellationTokenSource();

        void Succeeded()
        {
            if (Interlocked.Exchange(ref settled, 1) == 0)
                reply.Trigger(true);
        }

        void Dropped(Exception ex)
        {
            if (Interlocked.Exchange(ref settled, 1) != 0)
                return;

            Global.Log("EpConnection", LogType.Warning, "TypeDef cache sync failed, cache dropped: " + ex.Message);
            warehouse.ClearRemoteTypeDefs(_remoteDomain);
            _cachedTypeDefs.Clear();
            reply.Trigger(false);
        }

        try
        {
            SendRequest(EpPacketRequest.SyncTypeDefs, new object[] { entries })
                .Then(result =>
                {
                    // The node answered: from here the work is applying its answer, which may fetch
                    // referenced definitions and is not bounded by the timeout.
                    answered.Cancel();
                    try
                    {
                        var info = Codec.ParseIndexedType<TypeDefSyncInfo>(result);
                        ApplyTypeDefSync(cached, info)
                            .Then(_ => Succeeded())
                            .Error(ex => Dropped(ex));
                    }
                    catch (Exception ex)
                    {
                        Dropped(ex);
                    }
                })
                .Error(ex =>
                {
                    answered.Cancel();
                    Dropped(ex);
                });

            var timeout = TypeDefSyncTimeout;
            if (timeout > TimeSpan.Zero)
            {
                Task.Delay(timeout, answered.Token).ContinueWith(
                    task =>
                    {
                        if (!task.IsCanceled)
                            Dropped(new TimeoutException("The node did not answer SyncTypeDefs."));
                    },
                    TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            Dropped(ex);
        }

        return reply;
    }

    /// <summary>
    /// Whether the peer knows <paramref name="definition"/> as its own, by the id it carries. Any
    /// other is one of another node, which this node relays under an id of its own.
    /// </summary>
    internal bool IsTypeDefOfPeer(RemoteTypeDef definition)
    {
        var known = _cachedTypeDefs[definition.Id] ?? _neededTypeDefs[definition.Id];

        // The same type parsed again, such as one from before a reconnect, is the peer's too.
        if (known != null)
            return ReferenceEquals(known, definition)
                || (known.Kind == definition.Kind && known.Name == definition.Name
                    && known.Signature == definition.Signature);

        // Only the domain of a node that was dialled says whose types they are.
        return !PeerDialled && !definition.FromCaller && _remoteDomain == definition.Domain;
    }

    /// <summary>Whether the peer opened this connection.</summary>
    internal bool PeerDialled => _authDirection == AuthenticationDirection.Responder;

    internal AsyncReply<bool> ApplyTypeDefSync(List<RemoteTypeDef> requested, TypeDefSyncInfo info)
    {
        var warehouse = Instance.Warehouse;
        var result = new AsyncReply<bool>();

        var removed = new List<ulong>(info.Removed ?? new List<ulong>());
        var updates = new List<TypeDefUpdate>();
        var moves = new List<(ulong OldId, ulong NewId)>();

        // A well-known definition is built in and never taken from a peer: a move or an update to
        // or from an id in the reserved range is a removal, and its bytes are never parsed.
        foreach (var move in info.Moved ?? new List<TypeDefIdMove>())
        {
            if (WellKnownTypeDefs.IsWellKnown(move.OldId) || WellKnownTypeDefs.IsWellKnown(move.NewId))
                removed.Add(move.OldId);
            else
                moves.Add((move.OldId, move.NewId));
        }

        foreach (var update in info.Updated ?? new List<TypeDefUpdate>())
        {
            // The id inside the payload is read before anything is parsed: an update whose payload
            // names a well-known id, an id other than its new one, or no readable id is dropped as
            // a removal too (docs/typedef-sync.md: updated definitions come with their new ids).
            if (WellKnownTypeDefs.IsWellKnown(update.OldId) || WellKnownTypeDefs.IsWellKnown(update.NewId)
                || !TryReadTypeDefPayloadId(update.Definition, warehouse, out var payloadId)
                || WellKnownTypeDefs.IsWellKnown(payloadId) || payloadId != update.NewId)
                removed.Add(update.OldId);
            else
            {
                updates.Add(update);
                moves.Add((update.OldId, update.NewId));
            }
        }

        // The layouts of definitions that are about to change in place, captured before the change.
        var previousLayouts = new Dictionary<RemoteTypeDef, TypeDefLayout>();
        var targets = new List<(RemoteTypeDef Definition, TypeDefUpdate Update)>();
        foreach (var update in updates)
        {
            var definition = requested.FirstOrDefault(x => x.Id == update.OldId);
            if (definition == null)
                continue;

            previousLayouts[definition] = definition.CaptureLayout();
            targets.Add((definition, update));
        }

        warehouse.ApplyRemoteTypeDefIdChanges(_remoteDomain, removed, moves);

        // This connection's id map is exactly the validated definitions under the ids the node
        // uses now. Built before any definition is parsed, so references between definitions
        // resolve to the existing objects and never need an id patch.
        _cachedTypeDefs.Clear();
        foreach (var definition in warehouse.GetCachedRemoteTypeDefs(_remoteDomain).Where(x => !x.FromCaller))
            _cachedTypeDefs[definition.Id] = definition;

        void Finished()
        {
            try
            {
                RebindResources(previousLayouts);
                result.Trigger(true);
            }
            catch (Exception ex)
            {
                result.TriggerError(new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.GeneralFailure, ex.Message));
            }
        }

        if (targets.Count == 0)
        {
            Finished();
            return result;
        }

        var bag = new AsyncBag<object>();
        foreach (var (definition, update) in targets)
            bag.Add(RemoteTypeDef.Parse(definition, _remoteDomain, update.Definition, this, new[] { update.NewId }));

        bag.Seal();
        bag.Then(_ => Finished()).Error(ex => result.TriggerError(ex));
        return result;
    }

    /// <summary>
    /// The TypeDef id a <c>TypeDefInfo</c> or legacy TypeDef payload carries, read without parsing
    /// the rest of it: a whole parse can meet member types that name other remote definitions,
    /// which only the asynchronous resolver can fetch. The <c>TypeDefInfo</c> id is field 1 of its
    /// indexed map, so the map is walked only up to that field.
    /// </summary>
    internal static bool TryReadTypeDefPayloadId(byte[]? data, Warehouse? warehouse, out ulong id)
    {
        id = 0;

        try
        {
            if (data == null || data.Length < 1)
                return false;

            if ((data[0] & 0xC7) != (byte)TduIdentifier.TypeDef)
            {
                // Legacy form: the kind byte, then the id, little-endian.
                if (data.Length < 9)
                    return false;
                id = data.GetUInt64(1, Endian.Little);
                return true;
            }

            var ends = (uint)data.Length;
            var outer = PayloadTdu(data, 0, ends, warehouse);
            var map = PayloadTdu(data, outer.PayloadOffset, outer.PayloadOffset + (uint)outer.PayloadLength, warehouse);
            if (map.Metadata is not TruComposite composite || composite.Identifier != TruIdentifier.TypedMap
                || composite.SubTypes.Length != 2)
                return false;

            var mapEnds = map.PayloadOffset + (uint)map.PayloadLength;
            var keys = PayloadTdu(data, map.PayloadOffset, mapEnds, warehouse);
            var values = PayloadTdu(data, keys.PayloadOffset + (uint)keys.PayloadLength, mapEnds, warehouse);

            var indexes = new List<ulong>();
            foreach (var key in Elements(keys, composite.SubTypes[0], warehouse))
            {
                var value = Codec.ParseSync(key, warehouse);
                if (!IsWhole(value, out var index))
                    return false;
                indexes.Add(index);
            }

            var position = 0;
            foreach (var element in Elements(values, composite.SubTypes[1], warehouse))
            {
                if (position >= indexes.Count)
                    break;

                if (indexes[position++] == 1)
                    return IsWhole(Codec.ParseSync(element, warehouse), out id);
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }

        static ParsedTdu PayloadTdu(byte[] data, uint offset, uint ends, Warehouse? warehouse)
        {
            var parsed = ParsedTdu.ParseSync(data, offset, ends, warehouse);
            if (parsed.Class == TduClass.Invalid || parsed.TotalLength == 0)
                throw new InvalidOperationException("The TypeDef payload holds an incomplete value.");
            return parsed;
        }

        // The elements of an array TDU, with a continuation or a type of target resolved.
        static IEnumerable<ParsedTdu> Elements(ParsedTdu array, Tru declared, Warehouse? warehouse)
        {
            var ends = array.PayloadOffset + (uint)array.PayloadLength;
            var offset = array.PayloadOffset;
            ParsedTdu? previous = null;

            while (offset < ends)
            {
                var current = PayloadTdu(array.Data, offset, ends, warehouse);

                if (current.Identifier == TduIdentifier.TypeContinuation && previous != null)
                {
                    current.Class = previous.Value.Class;
                    current.Identifier = previous.Value.Identifier;
                    current.Metadata = previous.Value.Metadata;
                    current.Exponent = previous.Value.Exponent;
                    current.Index = previous.Value.Index;
                }
                else if (current.Identifier == TduIdentifier.TypeOfTarget)
                {
                    current.Class = TduClass.Typed;
                    current.Identifier = TduIdentifier.Typed;
                    current.Metadata = declared;
                    current.Index = (int)TduIdentifier.Typed & 0x7;
                }

                yield return current;
                offset += (uint)current.TotalLength;
                previous = current;
            }
        }

        static bool IsWhole(object? value, out ulong result)
        {
            switch (value)
            {
                case byte x: result = x; return true;
                case ushort x: result = x; return true;
                case uint x: result = x; return true;
                case ulong x: result = x; return true;
                case sbyte x when x >= 0: result = (ulong)x; return true;
                case short x when x >= 0: result = (ulong)x; return true;
                case int x when x >= 0: result = (ulong)x; return true;
                case long x when x >= 0: result = (ulong)x; return true;
                default: result = 0; return false;
            }
        }
    }

    // Resources already attached (a reconnect keeps them) map their index-keyed state onto the
    // updated definition by member name.
    void RebindResources(Dictionary<RemoteTypeDef, TypeDefLayout> previousLayouts)
    {
        if (previousLayouts.Count == 0)
            return;

        foreach (var references in new[] { _attachedResources, _suspendedResources })
        {
            foreach (var reference in references.Values.ToList())
            {
                if (!reference.TryGetTarget(out var resource))
                    continue;

                if (resource.ResourceDefinition is RemoteTypeDef definition
                    && previousLayouts.TryGetValue(definition, out var previous))
                    resource.RebindDefinition(previous);
            }
        }
    }
}
