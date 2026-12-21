using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MewoDiscord.Media.Analysis;

internal static class SoundClassifier
{
    // YAMNet использует окна 0,96 с с шагом 0,48 с при 16 кГц.
    internal static List<AudioCue> Detect(float[] samples, string models)
    {
        var labels = File.ReadLines(Path.Combine(models, "yamnet_class_map.csv")).Skip(1)
            .Select(line => line.Split(',', 3)[2].Trim('"')).ToArray();
        using var options = new SessionOptions { IntraOpNumThreads = 2, InterOpNumThreads = 1 };
        using var session = new InferenceSession(Path.Combine(models, "yamnet.onnx"), options);
        var name = session.InputMetadata.Keys.Single();
        var events = new List<AudioCue>();
        const int stride = 7680;
        const int chunk = 20 * stride;
        for (var start = 0; start < samples.Length; start += chunk)
        {
            var length = Math.Min(chunk + stride + 240, samples.Length - start);
            var input = new DenseTensor<float>(samples.AsMemory(start, length), [length]);
            using var output = session.Run([NamedOnnxValue.CreateFromTensor(name, input)]);
            var scores = output.Select(value => value.AsTensor<float>())
                .Single(tensor => tensor.Rank == 2 && tensor.Dimensions[1] == labels.Length);
            for (var i = 0; i < Math.Min(20, scores.Dimensions[0]); i++)
            {
                var best = 0;
                for (var j = 1; j < labels.Length; j++)
                {
                    if (scores[i, j] > scores[i, best])
                    {
                        best = j;
                    }
                }

                if (scores[i, best] < 0.55f || labels[best] is "Speech" or "Silence")
                {
                    continue;
                }

                var from = (start + i * stride) / 16000d;
                var end = Math.Min(from + 0.96, samples.Length / 16000d);
                if (events.Count > 0 && events[^1].Text == labels[best] && events[^1].End >= from - 0.01)
                {
                    events[^1] = events[^1] with { End = end };
                }
                else
                {
                    events.Add(new(from, end, labels[best], true));
                }
            }
        }

        return events;
    }
}
