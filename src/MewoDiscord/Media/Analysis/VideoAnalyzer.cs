using System.Globalization;
using System.Text;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media.Analysis;

internal record VideoView(VideoSource Source, string Summary, byte[]? Image = null);

internal static class VideoAnalyzer
{
    internal const int MaxBytes = 100 * 1024 * 1024;

    internal static async Task<VideoView> AnalyzeAsync(
        VideoSource source, string url, long size, string query, VideoWindow? requested = null, byte[]? content = null)
    {
        try
        {
            var limit = Math.Min(MaxBytes, AppConfig.MediaSettings.MaxSourceMiB * 1024L * 1024);
            if (size <= 0 || size > limit)
            {
                return new(source, "source size limit");
            }

            using var workspace = await MediaWorkspace.TryAcquireAsync(MediaWorkspace.ConvertGrace, "анализирую видео");
            if (workspace == null || workspace.Measure()?.RemainingBytes is not { } available || available < size + 16 * 1024 * 1024)
            {
                return new(source, "media workspace unavailable");
            }

            var cache = new VideoCache(AppConfig.MediaSettings.WorkDirectory);
            var path = cache.Find(source, DateTime.UtcNow);
            if (path == null)
            {
                path = workspace.PathFor("input.media");
                if (content != null && content.Length == size)
                {
                    await File.WriteAllBytesAsync(path, content);
                }
                else if (!await MediaDownload.DownloadAsync(url, path, size) || new FileInfo(path).Length != size)
                {
                    return new(source, "download failed");
                }

                path = cache.Store(source, path, DateTime.UtcNow);
            }

            return await InspectAsync(workspace, path, source, query, requested);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Ошибка анализа видео ({ErrorType})", ex.GetType().Name);
            return new(source, "video analysis unavailable");
        }
    }

    internal static async Task<VideoView> InspectAsync(
        MediaWorkspace workspace, string path, VideoSource source, string query, VideoWindow? requested)
    {
        var info = await FfmpegRunner.ProbeAsync(path, restrictFormats: true);
        if (info?.Video?.Codec is "apng" or "webp" or "gif" && info.DurationSeconds <= 0)
        {
            info = info with { DurationSeconds = await AnimationDurationAsync(path) };
        }

        if (info?.Video == null || !double.IsFinite(info.DurationSeconds) || info.DurationSeconds is <= 0 or > 86400 ||
            info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 33554432)
        {
            return new(source, "unsupported video");
        }

        var duration = info.DurationSeconds;
        source = source with { Duration = duration, Width = info.Width, Height = info.Height };
        var selection = requested ?? VideoTimeParser.Parse(query, duration, source.Last);
        var window = selection ?? new VideoWindow(0, duration);
        if (!window.ValidFor(duration))
        {
            return new(source, $"choose a valid interval up to {VideoWindow.MaxSeconds}s");
        }

        var image = await VideoStoryboard.RenderAsync(workspace, path, info, window, selection == null);
        var range = window.IsFrame
            ? new VideoWindow(Math.Max(0, window.Start - 3), Math.Min(duration, window.End + 3))
            : window;
        if (info.Audio == null)
        {
            source = source with { Audio = new AudioAnalysis("no audio track", []) };
        }
        else if (source.AudioRange == null || source.AudioRange.Start > range.Start || source.AudioRange.End < range.End)
        {
            var analysis = await VideoStoryboard.AudioAsync(workspace, path, range,
                AppConfig.MediaSettings.AudioModelsDirectory, AppConfig.MediaSettings.AnalyzeSounds);
            source = source with { Audio = analysis, AudioRange = analysis == AudioAnalysis.Unavailable ? null : range };
        }

        source = source with { Last = window };
        var summary = new StringBuilder(image?.Description ?? "frames unavailable");
        AppendAudio(summary, source.Audio, range);
        return new VideoView(source, summary.ToString(), image?.Image);
    }

    private static async Task<double> AnimationDurationAsync(string path)
    {
        var packets = await ProcessRunner.RunAsync(AppConfig.FfprobePath,
            [
                "-v", "error", .. FfmpegRunner.LocalInputOptions,
                "-select_streams", "v:0", "-show_entries", "packet=pts_time,duration_time",
                "-of", "csv=p=0", path
            ], TimeSpan.FromSeconds(10));
        var last = packets.StandardOutput.TrimEnd().Split('\n')[^1].Split(',');
        return packets.Ok && last.Length == 2 &&
            double.TryParse(last[0], CultureInfo.InvariantCulture, out var time) &&
            double.TryParse(last[1], CultureInfo.InvariantCulture, out var length) ? time + length : 0;
    }

    internal static void AppendAudio(StringBuilder text, AudioAnalysis? audio, VideoWindow range)
    {
        text.Append($"\n[audio: {audio?.Status ?? "unavailable"}]");
        foreach (var cue in audio?.Cues ?? [])
        {
            if (cue.Start < range.End && cue.End > range.Start && text.Length < 10000)
            {
                var label = cue.Sound ? "possible sound" : "transcript";
                text.Append($"\n[{label} {VideoStoryboard.Time(cue.Start)}–{VideoStoryboard.Time(cue.End)}] {cue.Text}");
            }
        }
    }
}
