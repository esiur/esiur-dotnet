// Calls sys/model on a node, by default the one Examples/Infer/Server runs:
//
//     dotnet run --project Examples/Infer/Client [-- ws://127.0.0.1:51018]

using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;

var url = new Uri(args.Length > 0 ? args[0] : "ws://127.0.0.1:51018");
var warehouse = new Warehouse();

dynamic model = await warehouse.Get<IResource>(
    $"ep://{url.Authority}/sys/model",
    new EpConnectionContext { WebSocketUri = url });

// Two sentences of up to four tokens, and one 8x8 image for each.
var inputIds = new Tensor<long>([101, 7592, 2088, 102, 101, 7592, 102, 0], 2, 4);
var attentionMask = new Tensor<long>([1, 1, 1, 1, 1, 1, 1, 0], 2, 4);
var pixelValues = new Tensor<float>(2, 3, 8, 8);
pixelValues.Data.Span.Fill(0.5f);

// Each tensor is an argument of its own, so one too large for a packet is leased by itself.
Tensor<float> logits = await model.infer(inputIds, attentionMask, pixelValues);

Console.WriteLine($"shape [{string.Join(", ", logits.Shape)}]");
Console.WriteLine($"logits [{string.Join(", ", logits.Data.ToArray())}]");

await warehouse.Close();
