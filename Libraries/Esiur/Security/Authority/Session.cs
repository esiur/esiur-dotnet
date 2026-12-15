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
using Esiur.Data;
using Esiur.Core;
using Esiur.Net;
using Esiur.Resource;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Esiur.Security.Cryptography;
using Esiur.Net.Packets;

namespace Esiur.Security.Authority;

/// <summary>
/// Authentication metadata exchanged while establishing a session.
/// Members retain the indexes defined by <see cref="EpAuthPacketHeader"/>, so this
/// structure has the same wire representation as the former header map.
/// </summary>
public sealed class SessionHeaders : IndexedStructure
{
    [Index((int)EpAuthPacketHeader.Version)]
    public object? Version { get; set; }

    [Index((int)EpAuthPacketHeader.Domain)]
    public string? Domain { get; set; }

    [Index((int)EpAuthPacketHeader.SupportedAuthentications)]
    public object? SupportedAuthentications { get; set; }

    [Index((int)EpAuthPacketHeader.SupportedHashAlgorithms)]
    public object? SupportedHashAlgorithms { get; set; }

    [Index((int)EpAuthPacketHeader.SupportedCiphers)]
    public string[]? SupportedCiphers { get; set; }

    [Index((int)EpAuthPacketHeader.SupportedCompression)]
    public object? SupportedCompression { get; set; }

    [Index((int)EpAuthPacketHeader.SupportedMultiFactorAuthentications)]
    public object? SupportedMultiFactorAuthentications { get; set; }

    [Index((int)EpAuthPacketHeader.CipherType)]
    public string? CipherType { get; set; }

    [Index((int)EpAuthPacketHeader.CipherKey)]
    public byte[]? CipherKey { get; set; }

    [Index((int)EpAuthPacketHeader.SoftwareIdentity)]
    public string? SoftwareIdentity { get; set; }

    [Index((int)EpAuthPacketHeader.Referrer)]
    public string? Referrer { get; set; }

    [Index((int)EpAuthPacketHeader.Time)]
    public DateTime? Time { get; set; }

    [Index((int)EpAuthPacketHeader.IPAddress)]
    public byte[]? IPAddress { get; set; }

    [Index((int)EpAuthPacketHeader.Identity)]
    public string? Identity { get; set; }

    [Index((int)EpAuthPacketHeader.AuthenticationProtocol)]
    public string? AuthenticationProtocol { get; set; }

    [Index((int)EpAuthPacketHeader.AuthenticationData)]
    public object? AuthenticationData { get; set; }

    [Index((int)EpAuthPacketHeader.ErrorMessage)]
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Fresh public nonce used with the authenticated session key to derive unique
    /// per-connection encryption keys. This value is not a secret key.
    /// </summary>
    [Index((int)EpAuthPacketHeader.CipherNonce)]
    public byte[]? CipherNonce { get; set; }

    [Index((int)EpAuthPacketHeader.MaximumPacketSize)]
    public uint? MaximumPacketSize { get; set; }

    [Index((int)EpAuthPacketHeader.MaximumAllocationSize)]
    public uint? MaximumAllocationSize { get; set; }

    [Index((int)EpAuthPacketHeader.MaximumCollectionItems)]
    public int? MaximumCollectionItems { get; set; }

    [Index((int)EpAuthPacketHeader.MaximumTypeMetadataDepth)]
    public int? MaximumTypeMetadataDepth { get; set; }

    [Index((int)EpAuthPacketHeader.MaximumEncryptedRecordSize)]
    public uint? MaximumEncryptedRecordSize { get; set; }

    /// <summary>
    /// The features the sender lists (docs/protocol-compatibility.md). Any value is accepted
    /// here: what is not a list of integers reads as no features.
    /// </summary>
    [Index((int)EpAuthPacketHeader.Features)]
    public object? Features { get; set; }

    internal SessionHeaders Copy() => (SessionHeaders)MemberwiseClone();
}

public class Session
{
    public byte[] Id { get; set; }
    public DateTime Creation { get; }
    public DateTime Modification { get; }
    public KeyList<string, object> Variables { get; } = new KeyList<string, object>();



    //public IKeyExchanger KeyExchanger { get; set; } = null;
    public ISymetricCipher SymetricCipher { get; set; } = null;
    public IEncryptionProvider EncryptionProvider { get; set; } = null;
    public bool EncryptionActive { get; internal set; }


    public SessionHeaders LocalHeaders { get; set; } = new SessionHeaders();
    public SessionHeaders RemoteHeaders { get; set; } = new SessionHeaders();

    public uint RemoteMaximumPacketSize => RemoteHeaders?.MaximumPacketSize ?? 0;
    public uint RemoteMaximumAllocationSize => RemoteHeaders?.MaximumAllocationSize ?? 0;
    public int RemoteMaximumCollectionItems => RemoteHeaders?.MaximumCollectionItems ?? 0;
    public int RemoteMaximumTypeMetadataDepth => RemoteHeaders?.MaximumTypeMetadataDepth ?? 0;
    public uint RemoteMaximumEncryptedRecordSize => RemoteHeaders?.MaximumEncryptedRecordSize ?? 0;

    //public AuthenticationMethod AuthenticationMethod { get; set; }
    //public AuthenticationMethod RemoteMethod { get; set; }

    public AuthenticationMode AuthenticationMode { get; set; }
    public EncryptionMode EncryptionMode { get; set; }

    public IAuthenticationHandler AuthenticationHandler { get; set; }
    //public IAuthenticationHandler AuthenticationResponder { get; set; }

    public string LocalIdentity { get; set; }
    public string RemoteIdentity { get; set; }

    public bool Authenticated { get; set; } = false;

    public byte[] Key { get; set; }

    /// <summary>
    /// The session token this session was opened with (docs/session-token.md); <c>null</c> for a
    /// session opened another way. A <c>Renew</c> from any session of the token moves it to the
    /// new id.
    /// </summary>
    public string TokenId { get; internal set; }

    /// <summary>
    /// On the node, the session token this session was last given by its own <c>Token</c> request
    /// (docs/session-token.md); <c>null</c> for a session that has asked for none. Set before the
    /// reply is sent. A later <c>Issue</c> replaces it and a <c>Renew</c> of the token, from any
    /// session, moves it to the new id. It records what was issued: the token may since have been
    /// revoked, have expired or been removed to make room. The renewal of the token the session
    /// was opened with changes <see cref="TokenId"/> instead.
    /// </summary>
    /// <remarks><c>TokenId ?? IssuedTokenId</c> is the token of the sign-in a session belongs to,
    /// whether it was opened with the password or with the token.</remarks>
    public string IssuedTokenId { get; internal set; }

    /// <summary>The id the token provider tracks this session as opened with; guarded by its lock.</summary>
    internal string OpenedTokenId { get; set; }

    /// <summary>Every id the token provider tracks this session as given; guarded by its lock.</summary>
    internal HashSet<string> TrackedTokenIds { get; } = new HashSet<string>(StringComparer.Ordinal);

    readonly object _endLock = new object();
    bool _ended;
    Action _onEnd;

    /// <summary>
    /// Asks to be told when the connection of an accepted session is gone; <c>false</c> when it
    /// already is.
    /// </summary>
    internal bool OnEnd(Action action)
    {
        lock (_endLock)
        {
            if (_ended)
                return false;
            _onEnd = action;
            return true;
        }
    }

    internal void End()
    {
        Action action;
        lock (_endLock)
        {
            _ended = true;
            action = _onEnd;
            _onEnd = null;
        }
        action?.Invoke();
    }

    /// <summary>Closes the connection of this session; set by the connection that owns it.</summary>
    internal Action CloseConnection { get; set; }

    internal void Close()
    {
        try
        {
            CloseConnection?.Invoke();
        }
        catch (Exception ex)
        {
            Esiur.Misc.Global.Log("Session", Esiur.Core.LogType.Warning, ex.Message);
        }
    }
}
