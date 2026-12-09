using Esiur.Data;
using Esiur.Resource;

namespace Esiur.Examples.Infer;

[Resource]
public partial class Model
{
    const int Classes = 2;

    // Exported as "infer", the name the other libraries give it. -1 is a free dimension: a call
    // with another element type or shape is refused before the function runs.
    [Export("infer")]
    [return: TensorShape(-1, Classes)]
    public Tensor<float> Infer(
        [TensorShape(-1, -1)] Tensor<long> inputIds,
        [TensorShape(-1, -1)] Tensor<long> attentionMask,
        [TensorShape(-1, 3, -1, -1)] Tensor<float> pixelValues)
    {
        var (batch, sequence) = (inputIds.Shape[0], inputIds.Shape[1]);

        // The declarations say nothing about how the arguments relate to each other.
        if (!attentionMask.Shape.SequenceEqual(inputIds.Shape) || pixelValues.Shape[0] != batch)
            throw new ArgumentException("The arguments differ in batch or sequence size.");

        // A real model runs here. This one scores a row by the mean of its unmasked ids and
        // the mean of its pixels.
        var logits = new Tensor<float>(batch, Classes);
        var pixels = batch == 0 ? 0 : pixelValues.Length / batch;

        for (var row = 0; row < batch; row++)
        {
            float sum = 0, count = 0;

            for (var i = row * sequence; i < (row + 1) * sequence; i++)
            {
                if (attentionMask.Data.Span[i] == 0) continue;
                sum += inputIds.Data.Span[i];
                count++;
            }

            logits.Data.Span[row * Classes] = count > 0 ? sum / count : 0;

            float total = 0;
            foreach (var value in pixelValues.Data.Span.Slice(row * pixels, pixels))
                total += value;

            logits.Data.Span[row * Classes + 1] = pixels > 0 ? total / pixels : 0;
        }

        return logits;
    }
}
