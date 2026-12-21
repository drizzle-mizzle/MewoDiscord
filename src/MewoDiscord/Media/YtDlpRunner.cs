using System.Globalization;
using System.Text.Json;

using MewoDiscord.Infrastructure;
using MewoDiscord.Posts.YouTube;

namespace MewoDiscord.Media;

public static class YtDlpRunner
{
    // Запас на погрешность оценки и заголовки контейнера.
    internal const double FitSafetyFactor = 0.93;

    // Точная обрезка требует перекодирования.
    internal const double MaxAccurateCutSeconds = 300;

    private const int ProbeTimeoutSeconds = 90;

    private const int VersionTimeoutSeconds = 15;

    private const int WatchdogIntervalSeconds = 3;

    private const int StallSeconds = 120;

    private const string SourceStem = "source";

    public enum YtDlpFailure
    {
        None,
        Live,
        AgeRestricted,
        BotCheck,
        Private,
        GeoBlocked,
        Unavailable,
        Outdated,
        JsRuntime,
        TooBig,
        NoRoom,
        DiskUnknown,
        Failed
    }

    public record FormatInfo(
        string? Extension,
        string? VideoCodec,
        string? AudioCodec,
        int Height,
        long Bytes,
        bool SizeKnown,
        string? Protocol)
    {
        public bool HasVideo => VideoCodec is not (null or "none");

        public bool HasAudio => AudioCodec is not (null or "none");

        public bool RequiresFullDownload => Protocol is not ("http" or "https");
    }

    public record VideoMeta(
        string Id,
        string Title,
        double DurationSeconds,
        bool IsLive,
        string? LiveStatus,
        int AgeLimit,
        IReadOnlyList<FormatInfo> Formats)
    {
        public bool IsLiveOrUpcoming => IsLive || LiveStatus is "is_live" or "is_upcoming";
    }

    public record Rung(int Height, long EstimatedBytes, bool SizeKnown, bool Manifest);

    public record Choice(int Height, int BestHeight, long EstimatedBytes, bool Reduced, bool OverLimit, bool Manifest);

    public static async Task<(VideoMeta? Meta, YtDlpFailure Failure)> ProbeAsync(string videoId)
    {
        if (!YoutubeLinks.IsValidVideoId(videoId))
        {
            return (null, YtDlpFailure.Failed);
        }

        try
        {
            var arguments = BuildProbeArguments(YoutubeLinks.WatchUrl(videoId));

            var result = await ProcessRunner.RunAsync(
                AppConfig.MediaSettings.YtDlpPath,
                arguments,
                TimeSpan.FromSeconds(ProbeTimeoutSeconds));

            if (!result.Ok)
            {
                return (null, ReportFailure("анализ", videoId, result));
            }

            var meta = ParseMeta(result.StandardOutput);

            return meta == null ? (null, YtDlpFailure.Outdated) : (meta, YtDlpFailure.None);
        }
        catch (Exception ex)
        {
            BotLogger.Error("Не удалось запустить yt-dlp: {ErrorType}", ex.GetType().Name);
            return (null, YtDlpFailure.Failed);
        }
    }

    public static async Task<(string? Path, YtDlpFailure Failure)> DownloadAsync(
        string videoId,
        Choice choice,
        MediaWorkspace workspace,
        (double Start, double End)? section,
        long hardCapBytes)
    {
        if (!YoutubeLinks.IsValidVideoId(videoId))
        {
            return (null, YtDlpFailure.Failed);
        }

        try
        {
            var arguments = BuildDownloadArguments(
                YoutubeLinks.WatchUrl(videoId),
                choice,
                workspace.PathFor(SourceStem + ".%(ext)s"),
                FfmpegDirectory(),
                hardCapBytes,
                section);

            // Причину остановки сохраняем отдельно от кода выхода процесса.
            YtDlpFailure? watchdogVerdict = null;

            var result = await ProcessRunner.RunAsync(
                AppConfig.MediaSettings.YtDlpPath,
                arguments,
                TimeSpan.FromMinutes(AppConfig.MediaSettings.DownloadTimeoutMinutes),
                workspace.FullPath,
                token => WatchAsync(workspace, hardCapBytes, verdict => watchdogVerdict = verdict, token));

            if (!result.Ok)
            {
                return (null, ReportFailure("скачивание", videoId, result, watchdogVerdict));
            }

            var path = LocateResult(workspace, result.StandardOutput);

            return path == null ? (null, YtDlpFailure.Failed) : (path, YtDlpFailure.None);
        }
        catch (Exception ex)
        {
            BotLogger.Error("Ошибка скачивания видео: {ErrorType}", ex.GetType().Name);
            return (null, YtDlpFailure.Failed);
        }
    }

    public static async Task<string?> VersionAsync()
    {
        try
        {
            var result = await ProcessRunner.RunAsync(
                AppConfig.MediaSettings.YtDlpPath,
                ["--version"],
                TimeSpan.FromSeconds(VersionTimeoutSeconds));

            return result.Ok ? result.StandardOutput.Trim() : null;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("yt-dlp не отвечает: {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    internal static List<string> BuildProbeArguments(string url)
    {
        var arguments = new List<string>
        {
            "--dump-single-json",
            "--skip-download",
            "--no-playlist",

            // Классификатору ошибок нужны и предупреждения yt-dlp.
            "--no-progress",

            "--ignore-config",
            "--socket-timeout", "15",
            "--retries", "3"
        };

        AppendCommonOptions(arguments);
        arguments.AddRange(["--", url]);

        return arguments;
    }

    internal static List<string> BuildDownloadArguments(
        string url,
        Choice choice,
        string outputTemplate,
        string? ffmpegDirectory,
        long maxFileSizeBytes,
        (double Start, double End)? section)
    {
        var arguments = new List<string>
        {
            "--no-playlist",
            "--no-progress",
            "--ignore-config",
            "--no-mtime",
            "--retries", "5",
            "--fragment-retries", "5",
            "--socket-timeout", "20",
            "--concurrent-fragments", "4",
            "--max-filesize", maxFileSizeBytes.ToString(CultureInfo.InvariantCulture),
            "-f", BuildSelector(choice.Height, section != null && !choice.Manifest),
            "-S", "res,codec:h264:aac,ext:mp4:m4a,br",
            "--merge-output-format", "mp4",
            "-o", outputTemplate,

            // --print включает симуляцию по умолчанию.
            "--no-simulate",
            "--print", "after_move:filepath"
        };

        if (ffmpegDirectory != null)
        {
            arguments.AddRange(["--ffmpeg-location", ffmpegDirectory]);
        }

        if (section != null && !choice.Manifest)
        {
            arguments.AddRange(["--download-sections", FormatSection(section.Value)]);

            if (section.Value.End - section.Value.Start <= MaxAccurateCutSeconds)
            {
                arguments.Add("--force-keyframes-at-cuts");
            }
        }

        AppendCommonOptions(arguments);
        arguments.AddRange(["--", url]);

        return arguments;
    }

    internal static string BuildSelector(int height, bool directOnly = false)
    {
        // Запасной формат тоже должен поддерживать загрузку отрезка.
        var protocol = directOnly ? "[protocol~='^https?$']" : "";
        var limit = $"[height<={height}]{protocol}";
        var video = $"bv*{limit}";
        var audio = $"ba{protocol}";
        return $"{video}[vcodec^=avc1]+{audio}[acodec^=mp4a]/{video}+{audio}/"
            + $"b{limit}/wv*{limit}+{audio}/w{limit}";
    }

    internal static string FormatSection((double Start, double End) section) =>
        "*" + Number(section.Start) + "-" + Number(section.End);

    private static void AppendCommonOptions(List<string> arguments)
    {
        var cookies = AppConfig.MediaSettings.YoutubeCookiesFile;

        if (cookies.Length > 0)
        {
            arguments.AddRange(["--cookies", cookies]);
        }

        arguments.AddRange(SplitExtraArgs(AppConfig.MediaSettings.YtDlpExtraArgs));
    }

    internal static string[] SplitExtraArgs(string value) =>
        value.Split(
            [' ', '\t', '\n', '\r'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? FfmpegDirectory()
    {
        var path = AppConfig.FfmpegPath;

        return path.Contains(Path.DirectorySeparatorChar) || path.Contains(Path.AltDirectorySeparatorChar)
            ? Path.GetDirectoryName(path)
            : null;
    }

    internal static VideoMeta? ParseMeta(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out _))
            {
                return null;
            }

            var duration = JsonRead.Number(root, "duration");
            var formats = new List<FormatInfo>();

            if (root.TryGetProperty("formats", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var format in list.EnumerateArray())
                {
                    var bytes = EstimateBytes(format, duration);

                    formats.Add(new FormatInfo(
                        JsonRead.Text(format, "ext"),
                        JsonRead.Text(format, "vcodec"),
                        JsonRead.Text(format, "acodec"),
                        (int)JsonRead.Number(format, "height"),
                        bytes,
                        bytes > 0,
                        JsonRead.Text(format, "protocol")));
                }
            }

            return new VideoMeta(
                JsonRead.Text(root, "id") ?? string.Empty,
                JsonRead.Text(root, "title") ?? string.Empty,
                duration,
                root.TryGetProperty("is_live", out var live) && live.ValueKind == JsonValueKind.True,
                JsonRead.Text(root, "live_status"),
                (int)JsonRead.Number(root, "age_limit"),
                formats);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static long EstimateBytes(JsonElement format, double durationSeconds)
    {
        var exact = JsonRead.Number(format, "filesize");

        if (exact > 0)
        {
            return (long)exact;
        }

        var approximate = JsonRead.Number(format, "filesize_approx");

        if (approximate > 0)
        {
            return (long)approximate;
        }

        var bitrate = JsonRead.Number(format, "tbr");

        return bitrate > 0 && durationSeconds > 0 ? (long)(bitrate * 1000 / 8 * durationSeconds) : 0;
    }

    internal static IReadOnlyList<Rung> BuildLadder(VideoMeta meta, bool allowManifest = true)
    {
        var formats = meta.Formats.Where(f => allowManifest || !f.RequiresFullDownload).ToList();
        var audioOnly = formats.Where(f => !f.HasVideo && f.HasAudio).ToList();

        // Для оценки берём M4A в том же порядке, что и в селекторе.
        var audio = audioOnly.Where(f => f.Extension == "m4a").MaxBy(f => f.Bytes)
            ?? audioOnly.MaxBy(f => f.Bytes);

        var audioBytes = audio?.Bytes ?? 0;
        var audioKnown = audio?.SizeKnown ?? false;
        var rungs = new List<Rung>();

        foreach (var group in formats.Where(f => f.HasVideo && f.Height > 0).GroupBy(f => f.Height))
        {
            var candidates = new List<Rung>();

            foreach (var format in group)
            {
                var bytes = format.HasAudio ? format.Bytes : format.Bytes + audioBytes;
                var known = format.SizeKnown && (format.HasAudio || audioKnown);

                var fullDownload = format.RequiresFullDownload || (!format.HasAudio && audio?.RequiresFullDownload == true);
                candidates.Add(new Rung(group.Key, bytes, known, fullDownload));
            }

            var best = candidates.Where(r => r.SizeKnown).MinBy(r => r.EstimatedBytes) ?? candidates[0];

            rungs.Add(best);
        }

        return [.. rungs.OrderByDescending(r => r.Height)];
    }

    internal static Choice? Choose(IReadOnlyList<Rung> ladder, long uploadLimit, long hardCap, double portion = 1)
    {
        if (ladder.Count == 0 || hardCap <= 0 || uploadLimit <= 0)
        {
            return null;
        }

        var scale = Math.Clamp(portion, 0, 1);
        var target = (long)(uploadLimit * FitSafetyFactor);
        var best = ladder[0];
        Choice? fallback = null;

        foreach (var rung in ladder)
        {
            var bytes = Estimate(rung, scale);
            if (bytes > hardCap)
            {
                continue;
            }

            if (rung.SizeKnown && bytes <= target)
            {
                return new Choice(rung.Height, best.Height, bytes, rung.Height != best.Height, false, rung.Manifest);
            }

            // Качества идут по убыванию высоты. Последний допустимый вариант оставляем для сжатия.
            fallback = new Choice(rung.Height, best.Height, bytes, rung.Height != best.Height, true, rung.Manifest);
        }

        return fallback;
    }

    // Для манифеста резервируем место под весь файл.
    private static long Estimate(Rung rung, double scale) =>
        rung.Manifest ? rung.EstimatedBytes : (long)(rung.EstimatedBytes * scale);

    internal static YtDlpFailure Classify(string stderr)
    {
        var text = stderr.ToLowerInvariant();

        if (Has(text, "not a bot"))
        {
            return YtDlpFailure.BotCheck;
        }

        if (Has(text, "confirm your age", "age-restricted", "inappropriate for some users", "age verification"))
        {
            return YtDlpFailure.AgeRestricted;
        }

        if (Has(text, "private video", "is private"))
        {
            return YtDlpFailure.Private;
        }

        if (Has(text, "in your country", "geo restrict", "not available from your location"))
        {
            return YtDlpFailure.GeoBlocked;
        }

        if (Has(text, "live event will begin", "premieres in", "live stream recording is not available"))
        {
            return YtDlpFailure.Live;
        }

        if (Has(text, "video unavailable", "has been removed", "does not exist", "members-only", "no longer available"))
        {
            return YtDlpFailure.Unavailable;
        }

        // Проверяем наличие JS до общей ошибки разбора подписи.
        if (Has(text, "signature solving failed", "challenge solving failed",
            "the page needs to be reloaded", "javascript runtime"))
        {
            return YtDlpFailure.JsRuntime;
        }

        if (Has(text, "nsig extraction failed", "please report this issue", "unable to extract", "signature extraction"))
        {
            return YtDlpFailure.Outdated;
        }

        return YtDlpFailure.Failed;
    }

    private static bool Has(string text, params string[] markers) =>
        markers.Any(marker => text.Contains(marker, StringComparison.Ordinal));

    private static string? LocateResult(MediaWorkspace workspace, string stdout)
    {
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            if (IsInsideWorkspace(workspace, line) && File.Exists(line) && !IsLeftover(line))
            {
                return line;
            }
        }

        var found = Directory.GetFiles(workspace.FullPath, SourceStem + ".*")
            .Where(path => !IsLeftover(path))
            .OrderByDescending(path => new FileInfo(path).Length)
            .FirstOrDefault();

        if (found == null)
        {
            BotLogger.Warning("После завершения yt-dlp файл не найден");
        }

        return found;
    }

    private static bool IsInsideWorkspace(MediaWorkspace workspace, string path)
    {
        try
        {
            return Path.GetFullPath(path).StartsWith(
                Path.GetFullPath(workspace.FullPath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLeftover(string path)
    {
        var name = Path.GetFileName(path);

        return name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".temp", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WatchAsync(
        MediaWorkspace workspace,
        long hardCapBytes,
        Action<YtDlpFailure> report,
        CancellationToken token)
    {
        var lastSize = -1L;
        var stagnant = 0;

        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(WatchdogIntervalSeconds), token);

            if (workspace.Measure() is not { } disk)
            {
                report(YtDlpFailure.DiskUnknown);
                return;
            }

            var size = disk.UsedBytes;

            if (size > hardCapBytes)
            {
                BotLogger.Warning("Превышен лимит скачивания. Получено {Size} байт", size);
                report(YtDlpFailure.TooBig);
                return;
            }

            if (disk.RemainingBytes <= 0)
            {
                BotLogger.Warning("Скачивание остановлено из-за нехватки места на диске");
                report(YtDlpFailure.NoRoom);
                return;
            }

            if (size == lastSize)
            {
                stagnant += WatchdogIntervalSeconds;

                if (stagnant >= StallSeconds)
                {
                    BotLogger.Warning("При скачивании размер файла не менялся {Seconds} с", stagnant);
                    report(YtDlpFailure.Failed);
                    return;
                }
            }
            else
            {
                stagnant = 0;
                lastSize = size;
            }
        }
    }

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    internal static YtDlpFailure ReportFailure(
        string stage,
        string videoId,
        ProcessRunner.ProcessResult result,
        YtDlpFailure? watchdogVerdict = null)
    {
        var failure = result.TimedOut
            ? watchdogVerdict ?? YtDlpFailure.Failed
            : Classify(result.StandardError);
        BotLogger.Warning("yt-dlp: {Stage} {Id}, код {ExitCode}, ошибка {Failure}", stage, videoId, result.ExitCode, failure);
        return failure;
    }
}
