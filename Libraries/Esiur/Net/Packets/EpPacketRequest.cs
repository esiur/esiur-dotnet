using System;
using System.Collections.Generic;
using System.Text;

namespace Esiur.Net.Packets
{
    public enum EpPacketRequest : byte
    {
        // Request Invoke
        InvokeFunction = 0x0,
        SetProperty = 0x1,
        Subscribe = 0x2,
        Unsubscribe = 0x3,
        QueryResourceJournal = 0x4,
        /// <summary>Write a part of a tensor property; see docs/tensor-region-writes.md.</summary>
        SetPropertyRegion = 0x5,
        /// <summary>Read a part of a tensor property; see docs/tensor-large.md.</summary>
        GetPropertyRegion = 0x6,
        /// <summary>Read a part of a leased tensor; see docs/tensor-arguments.md.</summary>
        GetLeaseRegion = 0x7,

        // Request Inquire
        TypeDefIdsByNames = 0x8,
        TypeDefById = 0x9,
        TypeDefByResourceId = 0xA,
        Query = 0xB,
        LinkTypeDefs = 0xC,
        Token = 0xD,
        GetResourceIdByLink = 0xE,
        /// <summary>Validate a client's cached TypeDefs by name and signature; see docs/typedef-sync.md.</summary>
        SyncTypeDefs = 0xF,

        // Request Manage
        AttachResource = 0x10,
        ReattachResource = 0x11,
        DetachResource = 0x12,
        CreateResource = 0x13,
        DeleteResource = 0x14,
        MoveResource = 0x15,

        // Request Static
        KeepAlive = 0x18,
        ProcedureCall = 0x19,
        StaticCall = 0x1A,
        IndirectCall = 0x1B,
        PullStream = 0x1C,
        TerminateExecution = 0x1D,
        HaltExecution = 0x1E,
        ResumeExecution = 0x1F,

    }
}
