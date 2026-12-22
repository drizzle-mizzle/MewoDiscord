using System.Globalization;
using System.Text;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media.Analysis;

internal record VideoView(VideoSource Source, string Summary, byte[]? Image = null, MusicSample? Sample = null);

internal static class VideoAnalyzer
{
    internal const int MaxBytes = 100 * 1024 * 1024;

    internal static async Task<VideoView> AnalyzeAsync(
        VideoSource source, VideoCache cache, VideoDownloadBudget budget, string query, VideoWindow? requested,
        Func<string, long, Task<string?>> download, bool musicOnly = false)
    {
        try
        {
            var limit = Math.Min(MaxBytes, AppConfig.MediaSettings.MaxSourceMiB * 1024L * 1024);
            if (limit <= 0)
            {
                return new(source, "source size limit");
            }

            using var workspace = await MediaWorkspace.TryAcquireAsync(MediaWorkspace.ConvertGrace, "анализирую видео",
                cache.Root, AppConfig.MediaSettings.WorkspaceBudgetMiB * 1024L * 1024);
            if (workspace == null || workspace.Measure()?.RemainingBytes is not { } available || available <= 16 * 1024 * 1024)
            {
                return new(source, "media workspace unavailable");
            }

            var path = cache.Find(source, DateTime.UtcNow);
            if (path != null && new FileInfo(path).Length <= limit)
            {
                return await InspectAsync(workspace, path, source, query, requested, musicOnly);
            }

            var maxBytes = Math.Min(Math.Min(limit, available - 16 * 1024 * 1024), budget.Remaining);
            if (maxBytes <= 0)
            {
                return new(source, "source size limit");
            }

            path = workspace.PathFor("input.media");
            if (await download(path, maxBytes) is { } error)
            {
                return new(source, error);
            }

            var view = await InspectAsync(workspace, path, source, query, requested, musicOnly);
            if (view.Source.Duration > 0 && view.Summary != "unsupported video")
            {
                cache.Store(source, path, DateTime.UtcNow);
            }

            return view;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Ошибка анализа видео ({ErrorType})", ex.GetType().Name);
            return new(source, "video analysis unavailable");
        }
    }

    internal static async Task<VideoView> InspectAsync(
        MediaWorkspace workspace, string path, VideoSource source, string query, VideoWindow? requested, bool musicOnly = false)
    {
        var info = await FfmpegRunner.ProbeAsync(path, restrictFormats: true);
        if (info?.VideoCodec is "apng" or "webp" or "gif" && info.DurationSeconds <= 0)
        {
            info = info with { DurationSeconds = await AnimationDurationAsync(path) };
        }

        if (info?.VideoCodec == null || !double.IsFinite(info.DurationSeconds) || info.DurationSeconds is <= 0 or > 86400 ||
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

        if (musicOnly)
        {
            var audio = await VideoStoryboard.AudioAsync(workspace, path, window,
                AppConfig.MediaSettings.AudioModelsDirectory, AppConfig.MediaSettings.AnalyzeSounds);
            return new VideoView(source, audio.Status, Sample: audio.Sample);
        }

        var image = await VideoStoryboard.RenderAsync(workspace, path, info, window, selection == null);
        var range = window.IsFrame
            ? new VideoWindow(Math.Max(0, window.Start - 3), Math.Min(duration, window.End + 3))
            : window;
        MusicSample? sample = null;
        if (info.AudioCodec == null)
        {
            source = source with { Audio = new AudioAnalysis("no audio track", []) };
        }
        else if (source.AudioRange == null || source.AudioRange.Start > range.Start || source.AudioRange.End < range.End)
        {
            var analysis = await VideoStoryboard.AudioAsync(workspace, path, range,
                AppConfig.MediaSettings.AudioModelsDirectory, AppConfig.MediaSettings.AnalyzeSounds);
            sample = analysis.Sample;
            source = source with { Audio = analysis with { Sample = null }, AudioRange = analysis == AudioAnalysis.Unavailable ? null : range };
        }

        source = source with { Last = window };
        var summary = new StringBuilder(image?.Description ?? "frames unavailable");
        AppendAudio(summary, source.Audio, range);
        return new VideoView(source, summary.ToString(), image?.Image, sample);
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
