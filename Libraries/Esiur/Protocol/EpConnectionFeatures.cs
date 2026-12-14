#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using Esiur.Core;
using Esiur.Misc;
using Esiur.Net.Packets;

namespace Esiur.Protocol;

/// <summary>
/// What a peer says it answers or understands beyond the baseline of the protocol version
/// (docs/protocol-compatibility.md, "Features"). The numbers are the ones on the wire and are
/// never reused.
/// </summary>
public enum EpFeature : ushort
{
    /// <summary>The peer answers <c>ReattachResource</c>.</summary>
    Reattach = 1,
    /// <summary>The peer reads the ages of a reattach and answers with regions.</summary>
    ReattachRegions = 2,
    /// <summary>The peer answers <c>QueryResourceJournal</c>.</summary>
    Journal = 3,
    /// <summary>The peer answers <c>KeepAlive</c>.</summary>
    KeepAlive = 4,
    /// <summary>
    /// The peer answers <c>Token</c> and accepts the authentication protocol
    /// <c>token-sha3-v1</c> (docs/session-token.md). Listed only by a node with a token store.
    /// </summary>
    SessionToken = 5,
}

partial class EpConnection
{
    /// <summary>
    /// The features this library lists in its session headers. A node with a session-token
    /// provider also lists <see cref="EpFeature.SessionToken"/>.
    /// </summary>
    public static IReadOnlyList<ushort> LocalFeatures { get; } = new ushort[]
    {
        (ushort)EpFeature.Reattach,
        (ushort)EpFeature.ReattachRegions,
        (ushort)EpFeature.Journal,
        (ushort)EpFeature.KeepAlive,
    };

    /// <summary>What a test lists in place of <see cref="LocalFeatures"/>, to stand for another peer.</summary>
    internal static IReadOnlyList<ushort>? LocalFeaturesOverride;

    /// <summary>
    /// The features the peer listed, numbers this library does not know included. Empty when
    /// the peer listed none.
    /// </summary>
    public IReadOnlyCollection<ushort> RemoteFeatures => ReadFeatures(_session?.RemoteHeaders?.Features);

    /// <summary>Whether the peer listed <paramref name="feature"/>.</summary>
    public bool Supports(EpFeature feature) => ReadFeatures(_session?.RemoteHeaders?.Features).Contains((ushort)feature);

    /// <summary>
    /// Reads a features header. Anything that is not a list of integers is no list, and an
    /// item that is not a number a feature can have is skipped: the header never fails a
    /// handshake.
    /// </summary>
    internal static HashSet<ushort> ReadFeatures(object? value)
    {
        var features = new HashSet<ushort>();

        if (value == null || value is string || !(value is IEnumerable items))
            return features;

        foreach (var item in items)
        {
            switch (item)
            {
                case byte or sbyte or short or ushort or int or uint or long or ulong:
                    try
                    {
                        features.Add(Convert.ToUInt16(item));
                    }
                    catch (OverflowException)
                    {
                    }
                    break;
            }
        }

        return features;
    }

    /// <summary>
    /// A packet that could not be handled costs that packet and nothing after it
    /// (docs/protocol-compatibility.md): a request is answered, a reply ends its request, and
    /// a notification is dropped by its own handler. Limits and framing are not handled here.
    /// </summary>
    void PacketFailed(EpPacketMethod method, uint callbackId, byte code, Exception ex)
    {
        Global.Log("EpConnection:Packet", LogType.Warning,
            $"{method} 0x{code:X2} could not be handled: {ex.Message}");

        if (method == EpPacketMethod.Request)
        {
            SendError(ErrorType.Management, callbackId, (ushort)ExceptionCode.ParseError,
                $"The arguments of request 0x{code:X2} could not be read.");
        }
        else if (method == EpPacketMethod.Reply)
        {
            // The call's argument leases and pins end with it, as at every other end.
            var req = _requests.Take(callbackId);
            EndCall(callbackId);
            req?.TriggerError(new AsyncException(
                ErrorType.Management, (ushort)ExceptionCode.ParseError,
                $"Reply 0x{code:X2} could not be read: {ex.Message}"));
        }
    }

    /// <summary>A reply this library does not know ends the request it answers.</summary>
    void EpReplyUnknown(uint callbackId, byte code)
    {
        var req = _requests.Take(callbackId);
        EndCall(callbackId);
        req?.TriggerError(new AsyncException(
            ErrorType.Management, (ushort)ExceptionCode.NotSupported,
            $"Reply 0x{code:X2} is not supported."));
    }
}
