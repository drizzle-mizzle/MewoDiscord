using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

using Discord;

using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;
using MewoDiscord.Posts.YouTube;

namespace MewoDiscord.Actions;

public static partial class DownloadVideo
{
    private const int MaxTotalMinutes = 45;

    private const int MaxFileNameLength = 64;

    private const string BusyDescription = "скачиваю видео с YouTube";

    private const string PlanFields =
        """
        Поля (все необязательные, лишние не добавляй):
        "format" — желаемый формат результата: mp4, webm, gif
        (для звуковой дорожки: mp3, m4a, opus, ogg);
        "audio" — true, если просят только звук без картинки;
        "start" — с какой секунды начать (число);
        "end" — на какой секунде закончить (число);
        "width" — желаемая ширина результата в пикселях (число);
        "fps" — частота кадров результата (число).

        Время в просьбе бывает записано как «1:04» или «с 1 минуты 4 секунд» —
        переводи его в секунды числом.
        Клади в объект только то, о чём просили. Если просят просто скачать,
        ответь пустым объектом: {}
        """;

    private static long MaxSourceBytes => (long)AppConfig.MediaSettings.MaxSourceMiB * 1024 * 1024;

    public static async Task RunAsync(CustomAiActionContext context)
    {
        var videoId = YoutubeLinks.FirstVideoId(context.Text);

        if (videoId == null)
        {
            return;
        }

        await ProcessAsync(context, videoId);
    }

    private static async Task ProcessAsync(CustomAiActionContext context, string videoId)
    {
        var message = context.Message;
        var clock = Stopwatch.StartNew();

        using var typing = message.Channel.EnterTypingState();
        await using var loading = LoadingReaction.ForRequest(message);

        var (meta, failure) = await YtDlpRunner.ProbeAsync(videoId);

        if (meta == null)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(Explain(failure)));
            return;
        }

        if (meta.IsLiveOrUpcoming)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Warning(BotMessages.YoutubeLive()));
            return;
        }

        if (!double.IsFinite(meta.DurationSeconds) || meta.DurationSeconds <= 0)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(BotMessages.YoutubeFailed()));
            return;
        }

        var (plan, planError) = await AskPlanAsync(context.Text, meta);
        if (plan == null)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(planError!));
            return;
        }

        var section = ResolveSection(plan, meta.DurationSeconds);
        if (section == null && (plan.Start.HasValue || plan.End.HasValue))
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Warning(BotMessages.MediaInvalidRange()));
            return;
        }

        var outputSeconds = section == null ? meta.DurationSeconds : section.Value.End - section.Value.Start;
        var uploadLimit = (long)DiscordLimits.UploadLimit(message, FfmpegRunner.MaxInputBytes);
        var (choice, error) = ChooseDownload(meta, outputSeconds, AppConfig.MediaSettings.MaxDurationMinutes * 60d, uploadLimit, MaxSourceBytes);

        if (choice == null)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Warning(error!));
            return;
        }

        if (choice.OverLimit && !plan.AudioOnly && plan.Format != "gif" && !MediaShrink.CanFitVideo(outputSeconds, Target(uploadLimit)))
        {
            await MediaReply.SendEmbedAsync(
                message,
                BotEmbeds.Warning(BotMessages.MediaShrinkFailed(DiscordLimits.FormatSize(uploadLimit))));

            return;
        }

        // До скачивания работа с диском не требуется.
        using var workspace = await MediaWorkspace.TryAcquireAsync(MediaWorkspace.DownloadGrace, BusyDescription);

        if (workspace == null)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Warning(BotMessages.MediaBusy(MediaWorkspace.BusyWith)));
            return;
        }

        if (workspace.Measure()?.RemainingBytes is not { } available)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Warning(BotMessages.MediaDiskUnknown()));
            return;
        }

        if (available <= 0 || choice.EstimatedBytes > available)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Warning(BotMessages.YoutubeNoRoom()));
            return;
        }

        if (loading != null)
        {
            await loading.DisposeAsync();
        }

        var progress = await MediaReply.SendEmbedAsync(
            message,
            BotEmbeds.Loading(BotMessages.YoutubeDownloading(Quality(choice.Height))));

        try
        {
            await DeliverAsync(context, videoId, workspace, meta, plan, section, choice, uploadLimit, outputSeconds, clock, progress);
        }
        finally
        {
            await MediaReply.DeleteAsync(progress);
        }
    }

    private static async Task DeliverAsync(
        CustomAiActionContext context,
        string videoId,
        MediaWorkspace workspace,
        YtDlpRunner.VideoMeta meta,
        FfmpegRunner.MediaPlan plan,
        (double Start, double End)? section,
        YtDlpRunner.Choice choice,
        long uploadLimit,
        double outputSeconds,
        Stopwatch clock,
        IUserMessage? progress)
    {
        var message = context.Message;

        var (source, failure) = await YtDlpRunner.DownloadAsync(videoId, choice, workspace, section, MaxSourceBytes);

        if (source == null)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(Explain(failure)));
            return;
        }

        var info = await FfmpegRunner.ProbeAsync(source);

        if (info == null)
        {
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(BotMessages.YoutubeFailed()));
            return;
        }

        // ffprobe может прочитать и недокачанный файл. Перед сжатием сверяем длительность.
        var expectedSeconds = ExpectedSeconds(section != null, choice.Manifest, meta.DurationSeconds, outputSeconds);

        if (!DurationMatches(info.DurationSeconds, expectedSeconds))
        {
            BotLogger.Warning(
                "Длительность скачанного файла {Actual} с. Ожидалось {Expected} с",
                info.DurationSeconds,
                expectedSeconds);

            await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(BotMessages.YoutubeFailed()));
            return;
        }

        // Манифест скачивается целиком. В остальных случаях отрезок уже вырезал yt-dlp.
        var remainingPlan = section != null && !choice.Manifest ? plan with { Start = null, End = null } : plan;
        var workingPath = source;
        var displayName = SafeName(meta.Title);
        var truncatedSeconds = 0d;

        if (!remainingPlan.IsEmpty)
        {
            var processed = await FfmpegRunner.RunAsync(
                workspace,
                source,
                displayName,
                remainingPlan,
                info,
                FfmpegRunner.MediaLimits.Download(remainingPlan.Format ?? "mp4", info.DurationSeconds));

            if (processed.FilePath == null)
            {
                await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(processed.Error ?? BotMessages.MediaFailed()));
                return;
            }

            workingPath = processed.FilePath;
            truncatedSeconds = processed.TruncatedSeconds;
            displayName = processed.FileName!;
            info = await FfmpegRunner.ProbeAsync(workingPath) ?? info;
        }
        else
        {
            displayName = Path.GetFileNameWithoutExtension(displayName) + Path.GetExtension(source);
        }

        if (new FileInfo(workingPath).Length > Target(uploadLimit))
        {
            await MediaReply.EditEmbedAsync(progress, BotEmbeds.Loading(BotMessages.YoutubeCompressing()));
        }

        var (result, shrunk, error) = await ShrinkAsync(workspace, workingPath, info, uploadLimit, outputSeconds, clock, displayName);

        if (result == null)
        {
            error ??= Path.GetExtension(workingPath) == ".gif"
                ? BotMessages.MediaGifTooHeavy()
                : BotMessages.MediaShrinkFailed(DiscordLimits.FormatSize(uploadLimit));
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Warning(error));

            return;
        }

        var finalInfo = await FfmpegRunner.ProbeAsync(result) ?? info;
        var notes = new List<string> { Describe(result, finalInfo) };

        if (truncatedSeconds > 0)
        {
            notes.Add(BotMessages.MediaTruncated(DiscordLimits.FormatDuration(truncatedSeconds)));
        }

        if (choice.Reduced && !choice.OverLimit)
        {
            notes.Add(BotMessages.YoutubeQualityReduced(Quality(choice.Height), Quality(choice.BestHeight)));
        }

        if (shrunk)
        {
            notes.Add(BotMessages.YoutubeRecompressed(DiscordLimits.FormatSize(uploadLimit)));
        }

        var sent = await MediaReply.SendFileAsync(
            message,
            result,
            Path.GetFileNameWithoutExtension(displayName) + Path.GetExtension(result),
            string.Join('\n', notes));

        if (sent != null)
        {
            // При следующих правках исходником служит файл, отправленный в Discord.
            MediaSessionStore.Remember(
                sent.Id,
                message.Channel.Id,
                sent.Id,
                MediaPlanParser.Serialize(new FfmpegRunner.MediaPlan()));
        }
    }

    private static async Task<(string? Path, bool Shrunk, string? Error)> ShrinkAsync(
        MediaWorkspace workspace,
        string workingPath,
        FfmpegRunner.MediaInfo info,
        long uploadLimit,
        double outputSeconds,
        Stopwatch clock,
        string displayName)
    {
        var target = Target(uploadLimit);
        var size = new FileInfo(workingPath).Length;

        if (size <= target)
        {
            return (workingPath, false, null);
        }

        var sourceFormat = Path.GetExtension(workingPath).TrimStart('.').ToLowerInvariant();
        var kind = ResolveKind(sourceFormat);

        // При сжатии используем H.264, который не поддерживается в WebM.
        var format = kind == MediaShrink.ShrinkKind.Video ? "mp4" : sourceFormat;
        var settings = MediaShrink.Plan(kind, info, outputSeconds, target, size);
        string? previous = null;

        for (var attempt = 1; attempt <= MediaShrink.MaxAttempts; attempt++)
        {
            if (settings == null)
            {
                break;
            }

            if (clock.Elapsed.TotalMinutes > MaxTotalMinutes)
            {
                BotLogger.Warning("Сжатие остановлено по истечении {Minutes} минут", MaxTotalMinutes);
                break;
            }

            if (previous != null)
            {
                MediaWorkspace.Delete(previous);
            }

            var outputPath = workspace.PathFor($"out-{attempt}.{format}");

            var encoded = await FfmpegRunner.EncodeAsync(
                workspace,
                workingPath,
                outputPath,
                format,
                settings,
                new FfmpegRunner.MediaPlan(),
                info,
                displayName);

            if (encoded.FilePath == null)
            {
                return (null, true, encoded.Error);
            }

            previous = encoded.FilePath;
            var encodedSize = new FileInfo(encoded.FilePath).Length;

            BotLogger.Information(
                "Попытка сжатия {Attempt}. Размер {Size}, цель {Target}",
                attempt,
                DiscordLimits.FormatSize(encodedSize),
                DiscordLimits.FormatSize(target));

            if (encodedSize <= target)
            {
                return (encoded.FilePath, true, null);
            }

            settings = MediaShrink.Correct(kind, settings, encodedSize, target, info);
        }

        if (previous != null)
        {
            MediaWorkspace.Delete(previous);
        }

        return (null, true, null);
    }

    internal static MediaShrink.ShrinkKind ResolveKind(string format)
    {
        if (format == "gif")
        {
            return MediaShrink.ShrinkKind.Gif;
        }

        return FfmpegRunner.AllowedAudioFormats.Contains(format)
            ? MediaShrink.ShrinkKind.Audio
            : MediaShrink.ShrinkKind.Video;
    }

    private static async Task<(FfmpegRunner.MediaPlan? Plan, string? Error)> AskPlanAsync(string text, YtDlpRunner.VideoMeta meta)
    {
        var answer = await ChatGptClient.AskInstantAsync(
            $"{MediaPlanParser.PromptHeader}\n\n{PlanFields}\n\n"
            + $"Видео идёт {meta.DurationSeconds.ToString("0.#", CultureInfo.InvariantCulture)} с.\n\n"
            + $"Просьба пользователя:\n\"\"\"\n{text}\n\"\"\"");

        return MediaPlanParser.ParseAnswer(answer);
    }

    internal static (double Start, double End)? ResolveSection(FfmpegRunner.MediaPlan plan, double duration)
    {
        if (plan.Start == null && plan.End == null)
        {
            return null;
        }

        var clip = FfmpegRunner.ResolveClip(plan, duration, duration);
        return clip == null ? null : (clip.Start, clip.Start + clip.Duration);
    }

    internal static (YtDlpRunner.Choice? Choice, string? Error) ChooseDownload(
        YtDlpRunner.VideoMeta meta, double outputSeconds, double maxSeconds, long uploadLimit, long hardCap)
    {
        var allowManifest = meta.DurationSeconds <= maxSeconds;
        var ladder = YtDlpRunner.BuildLadder(meta, allowManifest);
        if (outputSeconds > maxSeconds || (!allowManifest && ladder.Count == 0))
        {
            var required = outputSeconds > maxSeconds ? outputSeconds : meta.DurationSeconds;
            return (null, BotMessages.YoutubeTooLong(DiscordLimits.FormatDuration(required), DiscordLimits.FormatDuration(maxSeconds)));
        }

        var choice = YtDlpRunner.Choose(ladder, uploadLimit, hardCap, outputSeconds / meta.DurationSeconds);
        return choice == null ? (null, BotMessages.YoutubeTooBig(DiscordLimits.FormatSize(hardCap))) : (choice, null);
    }

    internal static double ExpectedSeconds(bool hasSection, bool manifest, double fullSeconds, double outputSeconds) =>
        hasSection && manifest ? fullSeconds : outputSeconds;

    // Допуск учитывает округление времени в контейнере и привязку к кадрам.
    internal static bool DurationMatches(double actual, double expected) =>
        expected <= 0 || Math.Abs(actual - expected) <= Math.Max(2, expected * 0.1);

    private static string Describe(string path, FfmpegRunner.MediaInfo info)
    {
        var container = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();

        var resolution = info.Video == null
            ? DiscordLimits.FormatDuration(info.DurationSeconds)
            : $"{info.Video.Width}×{info.Video.Height}, {info.Video.Fps:0.#} к/с, {DiscordLimits.FormatDuration(info.DurationSeconds)}";

        var video = info.Video == null ? "—" : $"{info.Video.Codec} {Bitrate(info.Video.BitrateBps)}";

        var audio = info.Audio == null
            ? BotMessages.YoutubeNoAudio()
            : $"{info.Audio.Codec}, {Channels(info.Audio.Channels)}, {Bitrate(info.Audio.BitrateBps)}";

        return BotMessages.YoutubeMeta(container, resolution, video, audio);
    }

    private static string Explain(YtDlpRunner.YtDlpFailure failure) => failure switch
    {
        YtDlpRunner.YtDlpFailure.Live => BotMessages.YoutubeLive(),
        YtDlpRunner.YtDlpFailure.AgeRestricted => BotMessages.YoutubeAgeRestricted(),
        YtDlpRunner.YtDlpFailure.BotCheck => BotMessages.YoutubeBotCheck(),
        YtDlpRunner.YtDlpFailure.Private => BotMessages.YoutubePrivate(),
        YtDlpRunner.YtDlpFailure.GeoBlocked => BotMessages.YoutubeGeoBlocked(),
        YtDlpRunner.YtDlpFailure.Unavailable => BotMessages.YoutubeUnavailable(),
        YtDlpRunner.YtDlpFailure.Outdated => BotMessages.YoutubeToolOutdated(),
        YtDlpRunner.YtDlpFailure.JsRuntime => BotMessages.YoutubeJsRuntime(),
        YtDlpRunner.YtDlpFailure.TooBig => BotMessages.YoutubeTooBig(
            DiscordLimits.FormatSize(MaxSourceBytes)),
        YtDlpRunner.YtDlpFailure.NoRoom => BotMessages.YoutubeNoRoom(),
        YtDlpRunner.YtDlpFailure.DiskUnknown => BotMessages.MediaDiskUnknown(),
        _ => BotMessages.YoutubeFailed()
    };

    private static long Target(long uploadLimit) => (long)(uploadLimit * YtDlpRunner.FitSafetyFactor);

    internal static string SafeName(string title)
    {
        var name = UnsafeFileCharsRegex().Replace(title, string.Empty).Trim();

        if (name.Length > MaxFileNameLength)
        {
            name = name[..MaxFileNameLength].Trim();
        }

        return (name.Length == 0 ? "video" : name) + ".mp4";
    }

    private static string Quality(int height) => height > 0 ? $"{height}p" : "минимальном";

    private static string Bitrate(long bitsPerSecond) =>
        bitsPerSecond <= 0 ? "?" : $"{bitsPerSecond / 1000d / 1000d:0.##} Мбит/с";

    private static string Channels(int channels) => channels switch
    {
        <= 0 => "?",
        1 => "моно",
        2 => "стерео",
        _ => $"{channels} канала"
    };

    [GeneratedRegex("""[\\/:*?"<>|\r\n]""")]
    private static partial Regex UnsafeFileCharsRegex();
}
