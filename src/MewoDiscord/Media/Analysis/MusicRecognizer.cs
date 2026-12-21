using System.Security.Cryptography;
using System.Text.Json;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media.Analysis;

internal record MusicSample(double Start, double End, byte[] Pcm)
{
    internal static async Task<MusicSample?> ExtractAsync(string path, AudioAnalysis analysis, double offset)
    {
        const int bytesPerSecond = 16000 * sizeof(float);
        var cue = analysis.Cues.Where(cue => cue.Sound && cue.End - cue.Start >= 2.4 &&
                (cue.Text.Contains("music", StringComparison.OrdinalIgnoreCase) || cue.Text is "Singing" or "Song"))
            .MaxBy(cue => cue.End - cue.Start);
        if (cue == null)
        {
            return null;
        }

        await using var file = File.OpenRead(path);
        var length = (int)Math.Min(file.Length, 10 * bytesPerSecond);
        if (length < 3 * bytesPerSecond)
        {
            return null;
        }

        var middle = (cue.Start + cue.End) * 0.5;
        var start = Math.Clamp((long)(middle * bytesPerSecond) - length / 2, 0, file.Length - length);
        file.Position = start - start % sizeof(float);
        var from = offset + file.Position / (double)bytesPerSecond;
        var pcm = new byte[length];
        await file.ReadExactlyAsync(pcm);
        return new MusicSample(from, from + length / (double)bytesPerSecond, pcm);
    }
}

internal sealed class MusicRecognizer(Func<byte[], Task<string>> recognize)
{
    internal static readonly MusicRecognizer Shared = new(RunAsync);
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly Dictionary<string, (DateTime Until, string? Track)> _cache = [];
    private DateTime _retryAfter;

    internal async Task<string?> IdentifyAsync(MusicSample sample)
    {
        if (!await _slot.WaitAsync(TimeSpan.FromSeconds(1)))
        {
            return null;
        }

        try
        {
            var key = Convert.ToHexString(SHA256.HashData(sample.Pcm));
            var now = DateTime.UtcNow;
            if (_cache.TryGetValue(key, out var cached) && now < cached.Until)
            {
                return cached.Track;
            }

            if (now < _retryAfter)
            {
                return null;
            }

            var track = Parse(await recognize(sample.Pcm));
            if (_cache.Count >= 64)
            {
                _cache.Remove(_cache.MinBy(pair => pair.Value.Until).Key);
            }

            _cache[key] = (now.AddHours(1), track);
            return track;
        }
        catch (Exception ex)
        {
            _retryAfter = DateTime.UtcNow.AddMinutes(1);
            BotLogger.ReportFailure(FailureKind.Music, "Распознавание музыки недоступно ({ErrorType})", ex.GetType().Name);
            return null;
        }
        finally
        {
            _slot.Release();
        }
    }

    internal static string? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("artist", out var artist) || !root.TryGetProperty("title", out var title))
        {
            return null;
        }

        static string Clean(JsonElement value) =>
            (value.GetString() ?? "").ReplaceLineEndings(" ").Replace('[', '(').Replace(']', ')').Trim();

        var performer = Clean(artist);
        var song = Clean(title);
        return performer.Length is > 0 and <= 160 && song.Length is > 0 and <= 240
            ? $"{performer} — {song}" : null;
    }

    private static async Task<string> RunAsync(byte[] pcm)
    {
        var script = Path.Combine(AppConfig.FilesDirectory, "recognize_music.py");
        var result = await ProcessRunner.RunAsync(AppConfig.MediaSettings.MusicPythonPath,
            ["-I", "-B", script], TimeSpan.FromSeconds(10), standardInput: pcm);
        if (result.TimedOut)
        {
            throw new TimeoutException();
        }

        return result.Ok ? result.StandardOutput : throw new InvalidOperationException();
    }
}
