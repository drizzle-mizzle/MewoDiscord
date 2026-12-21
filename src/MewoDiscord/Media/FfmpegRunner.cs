using System.Globalization;
using System.Text.Json;

using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media;

public static class FfmpegRunner
{
    internal const double MaxGifSeconds = 15;

    internal const int MaxGifWidth = 640;

    internal const int MaxGifFps = 20;

    internal const double MaxClipSeconds = 300;

    internal const int MaxClipWidth = 1280;

    internal const int MaxClipFps = 30;

    internal const int MaxDownloadWidth = 1920;

    internal const int MaxDownloadFps = 60;

    internal const int MaxInputBytes = 25 * 1024 * 1024;

    private const int ProbeTimeoutSeconds = 60;

    internal static readonly string[] LocalInputOptions =
        ["-protocol_whitelist", "file", "-format_whitelist", "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,gif,apng,avi,webp_pipe,webp,mpeg,mpegts,ogg,flv"];

    internal static readonly string[] AllowedFormats = ["gif", "mp4", "webm", "png", "jpg", "webp"];

    internal static readonly string[] AllowedAudioFormats = ["mp3", "m4a", "opus", "ogg"];

    private static readonly string[] _stillFormats = ["png", "jpg", "webp"];

    // Координаты кадрирования задаются в пикселях исходного файла.
    public record MediaPlan(
        string? Format = null,
        double? Start = null,
        double? End = null,
        CropBox? Crop = null,
        int? Width = null,
        int? Fps = null,
        bool AudioOnly = false)
    {
        public bool IsEmpty => Format == null && Start == null && End == null
            && Crop == null && Width == null && Fps == null && !AudioOnly;

        public bool IsTrimOnly => (Start != null || End != null)
            && Format == null && Crop == null && Width == null && Fps == null && !AudioOnly;
    }

    public record CropBox(int X, int Y, int Width, int Height);

    public record VideoStreamInfo(string Codec, int Width, int Height, double Fps, long BitrateBps);

    public record AudioStreamInfo(string Codec, int Channels, int SampleRate, long BitrateBps);

    public record MediaInfo(
        int Width,
        int Height,
        double DurationSeconds,
        VideoStreamInfo? Video = null,
        AudioStreamInfo? Audio = null,
        long SizeBytes = 0,
        string? ContainerName = null);

    public record MediaLimits(double MaxSeconds, int MaxWidth, int MaxFps, int? MaxHeight = null)
    {
        public static MediaLimits Chat(string format) => format == "gif"
            ? new MediaLimits(MaxGifSeconds, MaxGifWidth, MaxGifFps)
            : new MediaLimits(MaxClipSeconds, MaxClipWidth, MaxClipFps);

        public static MediaLimits Download(string format, double sourceSeconds) => format == "gif"
            ? new MediaLimits(MaxGifSeconds, MaxGifWidth, MaxGifFps)
            : new MediaLimits(Math.Max(sourceSeconds, 1), MaxDownloadWidth, MaxDownloadFps);
    }

    public record EncodeSettings(
        long VideoBitrateBps = 0,
        long AudioBitrateBps = 0,
        int Width = 0,
        int Height = 0,
        int Fps = 0,
        int Colors = 0,
        int Channels = 2,
        bool CopyStreams = false);

    public record MediaResult(string? FilePath, string? FileName, string? Error, double TruncatedSeconds = 0);

    internal const double MaxStillSeconds = 1;

    public static async Task<MediaResult> RunAsync(
        MediaWorkspace workspace,
        string inputPath,
        string displayName,
        MediaPlan plan,
        MediaInfo info,
        MediaLimits? limits = null)
    {
        var format = plan.AudioOnly
            ? ResolveAudioFormat(plan.Format, info.Audio)
            : ResolveFormat(plan.Format, displayName, info.DurationSeconds >= MaxStillSeconds);

        if (format == null)
        {
            var formats = plan.AudioOnly ? AllowedAudioFormats : AllowedFormats;
            return new MediaResult(null, null, BotMessages.MediaFormatNotSupported(
                plan.Format ?? "?", string.Join(", ", formats).ToUpperInvariant()));
        }

        var caps = limits ?? MediaLimits.Chat(format);
        var clip = ResolveClip(plan, info.DurationSeconds, caps.MaxSeconds);
        if (clip == null)
        {
            return new MediaResult(null, null, BotMessages.MediaInvalidRange());
        }

        var outputPath = workspace.PathFor("result." + format);
        var arguments = BuildArguments(plan, info, format, inputPath, outputPath, caps, clip);
        var result = await ExecuteAsync(workspace, arguments, outputPath, displayName, format);

        return result with { TruncatedSeconds = _stillFormats.Contains(format) ? 0 : clip.TruncatedSeconds };
    }

    internal sealed record Clip(double Start, double Duration, double TruncatedSeconds);

    internal static Clip? ResolveClip(MediaPlan plan, double sourceSeconds, double maxSeconds)
    {
        var start = plan.Start ?? 0;
        var end = Math.Min(plan.End ?? double.PositiveInfinity, sourceSeconds > 0 ? sourceSeconds : double.PositiveInfinity);
        var requested = end - start;
        if (!double.IsFinite(start) || start < 0 || !(requested > 0))
        {
            return null;
        }

        // При неизвестной длительности ограничиваем время кодирования через -t.
        var truncated = double.IsFinite(requested) && requested > maxSeconds;
        return new Clip(start, Math.Min(requested, maxSeconds), truncated ? maxSeconds : 0);
    }

    public static async Task<MediaResult> EncodeAsync(
        MediaWorkspace workspace,
        string inputPath,
        string outputPath,
        string format,
        EncodeSettings settings,
        MediaPlan plan,
        MediaInfo info,
        string displayName)
    {
        var arguments = BuildEncodeArguments(settings, plan, info, format, inputPath, outputPath);

        return await ExecuteAsync(workspace, arguments, outputPath, displayName, format);
    }

    public static async Task<MediaInfo?> ProbeAsync(string path, bool restrictFormats = false)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(
                AppConfig.FfprobePath,
                [
                    "-v", "error",
                    .. restrictFormats ? LocalInputOptions : [],
                    "-show_entries",
                    "stream=index,codec_type,codec_name,width,height,avg_frame_rate,r_frame_rate,bit_rate,channels,sample_rate"
                        + ":format=duration,bit_rate,format_name,size",
                    "-of", "json",
                    path
                ],
                TimeSpan.FromSeconds(ProbeTimeoutSeconds));

            return result.Ok ? ParseProbe(result.StandardOutput) : null;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Ошибка ffprobe: {Type}", ex.GetType().Name);
            return null;
        }
    }

    internal static async Task<MediaResult> ExecuteAsync(
        MediaWorkspace workspace,
        List<string> arguments,
        string outputPath,
        string displayName,
        string format,
        Func<IReadOnlyList<string>, Func<CancellationToken, Task>, Task<ProcessRunner.ProcessResult>>? run = null)
    {
        try
        {
            if (workspace.Measure()?.RemainingBytes is not { } available)
            {
                return new MediaResult(null, null, BotMessages.MediaDiskUnknown());
            }

            if (available <= 0)
            {
                return new MediaResult(null, null, BotMessages.YoutubeNoRoom());
            }

            arguments.InsertRange(arguments.Count - 1, ["-fs", available.ToString(CultureInfo.InvariantCulture)]);
            string? diskError = null;

            async Task WatchDiskAsync(CancellationToken token)
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), token);
                    var remaining = workspace.Measure()?.RemainingBytes;
                    if (remaining is null or <= 0)
                    {
                        diskError = remaining == null ? BotMessages.MediaDiskUnknown() : BotMessages.YoutubeNoRoom();
                        return;
                    }
                }
            }

            run ??= (args, watch) => ProcessRunner.RunAsync(
                AppConfig.FfmpegPath, args, TimeSpan.FromMinutes(AppConfig.MediaSettings.EncodeTimeoutMinutes), workspace.FullPath, watch);
            var result = await run(arguments, WatchDiskAsync);
            var output = new FileInfo(outputPath);

            // При достижении -fs ffmpeg может оставить неполный файл с кодом выхода 0.
            var remaining = workspace.Measure()?.RemainingBytes;
            if (diskError != null || remaining is null or < 0 || (output.Exists && output.Length >= available))
            {
                MediaWorkspace.Delete(outputPath);
                diskError ??= remaining == null ? BotMessages.MediaDiskUnknown() : BotMessages.YoutubeNoRoom();
                return new MediaResult(null, null, diskError);
            }

            if (!result.Ok)
            {
                BotLogger.Warning("Ошибка ffmpeg. Код выхода {ExitCode}, тайм-аут {TimedOut}", result.ExitCode, result.TimedOut);
                MediaWorkspace.Delete(outputPath);
                return new MediaResult(null, null, result.TimedOut ? BotMessages.MediaEncodeTimeout() : BotMessages.MediaFailed());
            }

            if (!output.Exists || output.Length == 0)
            {
                return new MediaResult(null, null, BotMessages.MediaFailed());
            }

            return new MediaResult(outputPath, Path.GetFileNameWithoutExtension(displayName) + "." + format, null);
        }
        catch (Exception ex)
        {
            BotLogger.Error("Ошибка ffmpeg: {Type}", ex.GetType().Name);
            return new MediaResult(null, null, BotMessages.MediaFailed());
        }
    }

    internal static MediaInfo? ParseProbe(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var duration = 0d;
            var containerBitrate = 0L;
            var size = 0L;
            string? container = null;

            if (root.TryGetProperty("format", out var format))
            {
                duration = JsonRead.Number(format, "duration");
                containerBitrate = (long)JsonRead.Number(format, "bit_rate");
                size = (long)JsonRead.Number(format, "size");
                container = JsonRead.Text(format, "format_name");
            }

            VideoStreamInfo? video = null;
            AudioStreamInfo? audio = null;

            foreach (var stream in streams.EnumerateArray())
            {
                var type = JsonRead.Text(stream, "codec_type");

                if (video == null && IsVideoStream(stream, type))
                {
                    video = ReadVideo(stream);
                }
                else if (audio == null && type == "audio")
                {
                    audio = ReadAudio(stream);
                }
            }

            if (video == null && audio == null)
            {
                return null;
            }

            // Для WebM и Matroska битрейт дорожки иногда приходится оценивать по контейнеру.
            if (containerBitrate == 0 && size > 0 && duration > 0)
            {
                containerBitrate = (long)(size * 8 / duration);
            }

            if (video is { BitrateBps: 0 } && containerBitrate > 0)
            {
                video = video with { BitrateBps = Math.Max(containerBitrate - (audio?.BitrateBps ?? 0), 0) };
            }

            return new MediaInfo(
                video?.Width ?? 0,
                video?.Height ?? 0,
                duration,
                video,
                audio,
                size,
                container);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsVideoStream(JsonElement stream, string? type)
    {
        var hasSize = stream.TryGetProperty("width", out _) && stream.TryGetProperty("height", out _);

        if (type == null)
        {
            return hasSize;
        }

        return type == "video" && hasSize && ReadFrameRate(stream) > 0;
    }

    private static VideoStreamInfo ReadVideo(JsonElement stream) => new(
        JsonRead.Text(stream, "codec_name") ?? "?",
        (int)JsonRead.Number(stream, "width"),
        (int)JsonRead.Number(stream, "height"),
        ReadFrameRate(stream),
        (long)JsonRead.Number(stream, "bit_rate"));

    private static AudioStreamInfo ReadAudio(JsonElement stream) => new(
        JsonRead.Text(stream, "codec_name") ?? "?",
        (int)JsonRead.Number(stream, "channels"),
        (int)JsonRead.Number(stream, "sample_rate"),
        (long)JsonRead.Number(stream, "bit_rate"));

    private static double ReadFrameRate(JsonElement stream)
    {
        var value = JsonRead.Text(stream, "avg_frame_rate") ?? JsonRead.Text(stream, "r_frame_rate");

        if (value == null)
        {
            return stream.TryGetProperty("width", out _) ? 1 : 0;
        }

        var parts = value.Split('/');

        if (parts.Length != 2
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator)
            || denominator == 0)
        {
            return 0;
        }

        return numerator / denominator;
    }

    internal static string? ResolveFormat(string? requested, string inputFileName, bool animated)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var wanted = Normalize(requested);

            return AllowedFormats.Contains(wanted) ? wanted : null;
        }

        var original = Normalize(Path.GetExtension(inputFileName).TrimStart('.'));

        return AllowedFormats.Contains(original) ? original : animated ? "mp4" : "png";
    }

    internal static string? ResolveAudioFormat(string? requested, AudioStreamInfo? audio)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var wanted = Normalize(requested);

            return AllowedAudioFormats.Contains(wanted) ? wanted : null;
        }

        return NativeContainer(audio?.Codec) ?? "mp3";
    }

    private static string? NativeContainer(string? codec) => codec?.ToLowerInvariant() switch
    {
        "aac" => "m4a",
        "opus" => "opus",
        "vorbis" => "ogg",
        "mp3" => "mp3",
        _ => null
    };

    private static string Normalize(string format)
    {
        var normalized = format.Trim().ToLowerInvariant();

        return normalized == "jpeg" ? "jpg" : normalized;
    }

    internal static List<string> BuildArguments(
        MediaPlan plan,
        MediaInfo info,
        string format,
        string inputPath,
        string outputPath,
        MediaLimits? limits = null,
        Clip? clip = null)
    {
        var caps = limits ?? MediaLimits.Chat(format);
        clip ??= ResolveClip(plan, info.DurationSeconds, caps.MaxSeconds) ?? throw new ArgumentOutOfRangeException(nameof(plan));
        var arguments = OpenInput(clip, inputPath);

        if (AllowedAudioFormats.Contains(format))
        {
            AppendAudioOnly(arguments, format, info, bitrateBps: 0, channels: 0);
        }
        else if (format == "gif")
        {
            AppendGif(arguments, BuildFilters(plan, info, format, caps), colors: 0);
        }
        else
        {
            var filters = BuildFilters(plan, info, format, caps);

            if (filters.Count > 0)
            {
                arguments.AddRange(["-vf", string.Join(',', filters)]);
            }

            if (format is "png" or "jpg" or "webp")
            {
                arguments.AddRange(["-an", "-frames:v", "1"]);
            }
            else
            {
                AppendVideoTail(arguments);
            }
        }

        arguments.Add(outputPath);

        return arguments;
    }

    internal static List<string> BuildEncodeArguments(
        EncodeSettings settings,
        MediaPlan plan,
        MediaInfo info,
        string format,
        string inputPath,
        string outputPath)
    {
        var clip = ResolveClip(plan, info.DurationSeconds, format == "gif" ? MaxGifSeconds : double.PositiveInfinity)
            ?? throw new ArgumentOutOfRangeException(nameof(plan));
        var arguments = OpenInput(clip, inputPath);

        if (settings.CopyStreams)
        {
            arguments.AddRange(["-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-movflags", "+faststart"]);
        }
        else if (AllowedAudioFormats.Contains(format))
        {
            AppendAudioOnly(arguments, format, info, settings.AudioBitrateBps, settings.Channels);
        }
        else if (format == "gif")
        {
            var filters = new List<string>();

            if (settings.Fps > 0)
            {
                filters.Add($"fps={settings.Fps}");
            }

            if (settings.Width > 0)
            {
                filters.Add($"scale={settings.Width}:-2:flags=lanczos");
            }

            AppendGif(arguments, filters, settings.Colors);
        }
        else
        {
            var filters = new List<string>();

            if (settings.Fps > 0)
            {
                filters.Add($"fps={settings.Fps}");
            }

            if (settings.Width > 0 && settings.Height > 0)
            {
                filters.Add($"scale={settings.Width}:{settings.Height}:flags=lanczos");
            }

            arguments.AddRange(["-map", "0:v:0", "-map", "0:a:0?"]);

            // Целевой битрейт нужен для расчёта размера файла.
            arguments.AddRange(
            [
                "-c:v", "libx264",
                "-preset", "veryfast",
                "-b:v", settings.VideoBitrateBps.ToString(CultureInfo.InvariantCulture),
                "-maxrate", ((long)(settings.VideoBitrateBps * 1.45)).ToString(CultureInfo.InvariantCulture),
                "-bufsize", (settings.VideoBitrateBps * 2).ToString(CultureInfo.InvariantCulture)
            ]);

            if (filters.Count > 0)
            {
                arguments.AddRange(["-vf", string.Join(',', filters)]);
            }

            arguments.AddRange(
            [
                "-c:a", "aac",
                "-b:a", settings.AudioBitrateBps.ToString(CultureInfo.InvariantCulture),
                "-ac", Math.Max(settings.Channels, 1).ToString(CultureInfo.InvariantCulture)
            ]);

            AppendVideoTail(arguments);
        }

        arguments.Add(outputPath);

        return arguments;
    }

    private static List<string> OpenInput(Clip clip, string inputPath)
    {
        var arguments = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };

        if (clip.Start > 0)
        {
            arguments.AddRange(["-ss", Format(clip.Start)]);
        }

        arguments.AddRange(["-i", inputPath]);

        if (double.IsFinite(clip.Duration))
        {
            arguments.AddRange(["-t", Format(clip.Duration)]);
        }

        return arguments;
    }

    private static void AppendVideoTail(List<string> arguments) =>
        arguments.AddRange(["-pix_fmt", "yuv420p", "-movflags", "+faststart"]);

    private static void AppendGif(List<string> arguments, List<string> filters, int colors)
    {
        var chain = filters.Count > 0 ? string.Join(',', filters) + "," : string.Empty;
        var palette = colors > 0 ? $"palettegen=max_colors={colors}:stats_mode=diff" : "palettegen=stats_mode=diff";

        arguments.AddRange(
        [
            "-filter_complex",
            $"[0:v]{chain}split[a][b];[a]{palette}[p];"
                + "[b][p]paletteuse=dither=bayer:bayer_scale=3:diff_mode=rectangle",
            "-loop", "0",
            "-an"
        ]);
    }

    private static void AppendAudioOnly(
        List<string> arguments,
        string format,
        MediaInfo info,
        long bitrateBps,
        int channels)
    {
        arguments.AddRange(["-vn", "-map", "0:a:0"]);

        if (bitrateBps <= 0 && NativeContainer(info.Audio?.Codec) == format)
        {
            arguments.AddRange(["-c:a", "copy"]);
            return;
        }

        var codec = format switch
        {
            "mp3" => "libmp3lame",
            "m4a" => "aac",
            _ => "libopus"
        };

        arguments.AddRange(["-c:a", codec]);

        if (bitrateBps > 0)
        {
            arguments.AddRange(["-b:a", bitrateBps.ToString(CultureInfo.InvariantCulture)]);
        }

        if (channels > 0)
        {
            arguments.AddRange(["-ac", channels.ToString(CultureInfo.InvariantCulture)]);
        }
    }

    private static List<string> BuildFilters(MediaPlan plan, MediaInfo info, string format, MediaLimits limits)
    {
        var filters = new List<string>();

        var fps = Math.Min(plan.Fps ?? (format == "gif" ? limits.MaxFps : 0), limits.MaxFps);

        if (fps > 0)
        {
            filters.Add($"fps={fps}");
        }

        var sourceWidth = info.Width;
        var sourceHeight = info.Height;

        if (plan.Crop != null)
        {
            var crop = ClampCrop(plan.Crop, info);

            if (crop != null)
            {
                filters.Add($"crop={crop.Width}:{crop.Height}:{crop.X}:{crop.Y}");
                sourceWidth = crop.Width;
                sourceHeight = crop.Height;
            }
        }

        var width = Math.Min(plan.Width ?? sourceWidth, limits.MaxWidth);

        // -2 сохраняет пропорции и округляет вторую сторону до чётного числа.
        if (limits.MaxHeight is int height && height < sourceHeight && (long)height * sourceWidth < (long)width * sourceHeight)
        {
            filters.Add($"scale=-2:{height}:flags=lanczos");
        }
        else if (width > 0 && width < sourceWidth)
        {
            filters.Add($"scale={width}:-2:flags=lanczos");
        }

        return filters;
    }

    internal static CropBox? ClampCrop(CropBox crop, MediaInfo info)
    {
        if (info.Width <= 0 || info.Height <= 0)
        {
            return null;
        }

        var x = Math.Clamp(crop.X, 0, Math.Max(info.Width - 1, 0));
        var y = Math.Clamp(crop.Y, 0, Math.Max(info.Height - 1, 0));
        var width = Math.Clamp(crop.Width, 1, info.Width - x);
        var height = Math.Clamp(crop.Height, 1, info.Height - y);

        return width <= 0 || height <= 0 ? null : new CropBox(x, y, width, height);
    }

    private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
