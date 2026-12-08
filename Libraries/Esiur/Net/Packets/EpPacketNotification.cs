using System;
using System.Collections.Generic;
using System.Text;

namespace Esiur.Net.Packets
{
    public enum EpPacketNotification : byte
    {
        // Notification Invoke
        PropertyModified = 0x0,
        EventOccurred = 0x1,
        // A part of a tensor property (docs/tensor-type.md, "Region updates").
        PropertyRegionModified = 0x2,

        // Notification Manage
        ResourceDestroyed = 0x8,
        ResourceReassigned = 0x9,
        ResourceMoved = 0xA,
        SystemFailure = 0xB,
        /// <summary>Leases that end, and why; see docs/tensor-arguments.md.</summary>
        LeaseEnded = 0xC,
    }
}
