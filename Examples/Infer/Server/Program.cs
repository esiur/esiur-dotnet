// Hosts sys/model on ws://127.0.0.1:51018 (the port also takes EP over plain TCP):
//
//     dotnet run --project Examples/Infer/Server
//
// The other Esiur libraries have the same example, and any of their clients can call this node.

using Esiur.Examples.Infer;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Stores;

var warehouse = new Warehouse();

await warehouse.Put("sys", new MemoryStore());
await warehouse.Put("sys/model", new Model());
await warehouse.Put("sys/server", new EpServer
{
    IP = "127.0.0.1",
    AllowUnauthorizedAccess = true, // Development only.
});

await warehouse.Open();

Console.WriteLine("serving sys/model on ws://127.0.0.1:51018; press Ctrl+C to stop");
await Task.Delay(Timeout.InfiniteTimeSpan);
