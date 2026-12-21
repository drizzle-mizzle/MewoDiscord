using System.Text.Json;
using MewoDiscord.Infrastructure;
using Whisper.net;

namespace MewoDiscord.Media.Analysis;

internal record AudioCue(double Start, double End, string Text, bool Sound = false);

internal record AudioAnalysis(string Status, AudioCue[] Cues)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal MusicSample? Sample { get; init; }

    internal static readonly AudioAnalysis Unavailable = new("unavailable", []);

    internal static async Task<AudioAnalysis> AnalyzeAsync(string pcm, string models, bool sounds)
    {
        if (!Directory.Exists(models) || !File.Exists(pcm))
        {
            return Unavailable;
        }

        // Отдельный процесс ограничивает время нативного декодера и освобождает память моделей.
        var result = await ProcessRunner.RunAsync("dotnet",
            [typeof(AudioAnalysis).Assembly.Location, "--analyze-audio", pcm, Path.GetFullPath(models), sounds ? "on" : "off"],
            TimeSpan.FromSeconds(45));
        return result.Ok ? JsonSerializer.Deserialize<AudioAnalysis>(result.StandardOutput) ?? Unavailable : Unavailable;
    }

    internal static async Task RunWorkerAsync(string pcm, string models, bool sounds)
    {
        var bytes = await File.ReadAllBytesAsync(pcm);
        var samples = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * sizeof(float));
        List<AudioCue> cues = [];
        var status = "speech recognition unavailable";
        if (samples.Length > 0 && samples.All(sample => Math.Abs(sample) < 0.0001f))
        {
            status = "silent";
        }
        else if (samples.Length > 0)
        {
            try
            {
                status = await TranscribeAsync(samples, models, cues);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.GetType().Name);
            }

            if (sounds && File.Exists(Path.Combine(models, "yamnet.onnx")))
            {
                try
                {
                    cues.AddRange(SoundClassifier.Detect(samples, models));
                    status += ", sound events estimated";
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.GetType().Name);
                }
            }
        }

        Console.Write(JsonSerializer.Serialize(new AudioAnalysis(status, [.. cues.OrderBy(cue => cue.Start).Take(160)])));
    }

    private static async Task<string> TranscribeAsync(float[] samples, string models, List<AudioCue> cues)
    {
        using var detector = WhisperVadFactory.FromPath(Path.Combine(models, "ggml-silero-v6.2.0.bin"));
        using var vad = detector.CreateBuilder().WithUseGpu(false).WithThreads(1)
            .WithSpeechPadding(TimeSpan.FromMilliseconds(200)).WithMinSilenceDuration(TimeSpan.FromSeconds(1)).Build();
        var segments = vad.DetectSpeech(samples).ToArray();
        if (segments.Length == 0)
        {
            return "no speech detected";
        }

        using var factory = WhisperFactory.FromPath(Path.Combine(models, "ggml-base.bin"));
        using var processor = factory.CreateBuilder().WithLanguage("auto").WithThreads(3).WithNoContext().Build();
        foreach (var segment in segments)
        {
            var start = Math.Clamp((int)(segment.Start.TotalSeconds * 16000), 0, samples.Length);
            var end = Math.Clamp((int)(segment.End.TotalSeconds * 16000), start, samples.Length);
            if (end - start < 1600)
            {
                continue;
            }

            await foreach (var phrase in processor.ProcessAsync(samples.AsMemory(start, end - start)))
            {
                var text = phrase.Text.ReplaceLineEndings(" ").Trim();
                if (text.Length != 0)
                {
                    cues.Add(new((segment.Start + phrase.Start).TotalSeconds,
                        Math.Min(segment.End.TotalSeconds, (segment.Start + phrase.End).TotalSeconds), text));
                }
            }
        }

        return cues.Count > 0 ? "transcribed" : "no transcript";
    }
}
