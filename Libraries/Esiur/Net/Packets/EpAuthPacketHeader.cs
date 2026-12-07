using System;
using System.Collections.Generic;
using System.Text;

namespace Esiur.Net.Packets
{
    public enum EpAuthPacketHeader
    {
        Version,
        Domain,
        SupportedAuthentications ,
        SupportedHashAlgorithms,
        SupportedCiphers,
        SupportedCompression,
        SupportedMultiFactorAuthentications,
        CipherType,
        CipherKey,
        SoftwareIdentity,
        Referrer,
        Time,
        IPAddress,
        Identity,
        AuthenticationProtocol,
        AuthenticationData,
        ErrorMessage,
        CipherNonce,
        MaximumPacketSize,
        MaximumAllocationSize,
        MaximumCollectionItems,
        MaximumTypeMetadataDepth,
        MaximumEncryptedRecordSize,
        /// <summary>What the sender answers or understands (docs/protocol-compatibility.md).</summary>
        Features
    }
}
