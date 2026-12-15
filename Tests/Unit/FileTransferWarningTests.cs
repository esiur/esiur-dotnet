namespace Esiur.Tests.Unit;

using Esiur.Core;
using Esiur.Data;
using Esiur.Misc;
using Esiur.Protocol;
using Esiur.Resource;

[Resource]
public partial class UnboundedUploadModel
{
    [Export]
    public int Unbounded(string name, TensorLease<byte> content) => 0;

    [Export]
    public int Bounded(string name, [MaximumBytes(1024)] TensorLease<byte> content) => 0;
}

// docs/file-transfer.md, "Safety": a lease parameter with no declared maximum is reported when its
// type definition is made.
public class FileTransferWarningTests
{
    [Fact]
    public void ALeaseParameterWithoutMaximumBytes_IsLoggedAsAWarning_WhenItsTypeDefIsMade()
    {
        var entries = new List<(LogType Type, string Message)>();
        Global.LogEvent listener = (service, type, message) =>
        {
            if (message.Contains(nameof(UnboundedUploadModel)))
                lock (entries)
                    entries.Add((type, message));
        };

        Global.SystemLog += listener;
        try
        {
            new Warehouse().GetLocalTypeDefByType(typeof(UnboundedUploadModel));
        }
        finally
        {
            Global.SystemLog -= listener;
        }

        var entry = Assert.Single(entries);
        Assert.Equal(LogType.Warning, entry.Type);
        Assert.StartsWith("UnboundedUploadModel.Unbounded(content) is a TensorLease parameter with no [MaximumBytes]", entry.Message);
    }
}
