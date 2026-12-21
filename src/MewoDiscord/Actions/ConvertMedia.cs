using System.Globalization;

using Discord;
using Discord.WebSocket;

using MewoDiscord.Chat;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;

namespace MewoDiscord.Actions;

public static class ConvertMedia
{
    private const int DownloadTimeoutSeconds = 120;

    private const long MaxModelImageBytes = 8 * 1024 * 1024;

    private const int MaxModelImageSide = 1536;

    private const string BusyDescription = "обрабатываю файл из чата";

    private const string PlanFields =
        """
        Это план для ffmpeg. Он умеет ровно семь вещей и ничего сверх них:
        1. сменить формат — gif, mp4, webm, png, jpg, webp;
        2. вытащить звуковую дорожку — mp3, m4a, opus, ogg;
        3. обрезать по времени — только видео, гифку и звук;
        4. вырезать прямоугольную область кадра по координатам;
        5. изменить размер;
        6. изменить частоту кадров — только видео и гифку;
        7. взять один кадр из видео или гифки.

        Он НЕ умеет ничего, что меняет содержимое кадра: дорисовать, убрать или
        заменить предмет, отделить объект от фона, перекрасить, улучшить качество,
        дорисовать края, сгенерировать новое изображение. Это работа не для него.

        Поля (все необязательные, лишние не добавляй):
        "format" — желаемый формат результата: gif, mp4, webm, png, jpg, webp
        (для звуковой дорожки: mp3, m4a, opus, ogg);
        "audio" — true, если просят оставить только звуковую дорожку;
        "start" — с какой секунды начать (число);
        "end" — на какой секунде закончить (число);
        "crop" — объект {"x":число,"y":число,"w":число,"h":число} в пикселях исходника;
        "width" — желаемая ширина результата в пикселях (число);
        "fps" — частота кадров результата (число).

        Клади в объект только то, о чём просили.
        Если просьба не сводится к семи операциям выше — ответь пустым объектом: {}
        Пустой объект здесь нормальный ответ, а не признание ошибки: такую просьбу
        выполнит другой механизм. Не пытайся подобрать похожую операцию из списка.
        """;

    private const string RefinePrompt =
        """
        К этому файлу уже применён план, и пользователь его уточняет.
        Применённый план: {{plan}}
        Верни ПОЛНЫЙ новый план относительно ИСХОДНОГО файла, а не разницу.
        Слова вроде «ещё», «сильнее», «чуть больше» считай от того, что получилось
        по применённому плану: проценты бери от его размеров, а не от исходных.
        """;

    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(DownloadTimeoutSeconds)
    };

    public static async Task RunAsync(CustomAiActionContext context)
    {
        var message = context.Message;
        if (FindSource(message) is { } source)
        {
            await ExecuteAsync(message, context.Text, source, message.Id, previous: null, previousAnchorId: null);
            return;
        }

        if (context.Quoted is { } quoted && FindSource(quoted) is { } quotedSource)
        {
            await ExecuteAsync(message, context.Text, quotedSource, quoted.Id, previous: null, previousAnchorId: null);
        }
    }

    public static async Task ContinueAsync(SocketUserMessage message, MediaSession session)
    {
        var text = DiscordMentions.Humanize(message.Content, message).Trim();

        if (text.Length == 0)
        {
            return;
        }

        // Ссылки на вложения Discord истекают, поэтому обновляем их по ID сообщения.
        var holder = await ChatGptSessionHandler.FetchMessageAsync(message.Channel, session.SourceMessageId);

        if (holder == null || FindSource(holder) is not { } source)
        {
            await ReplyAsync(message, BotEmbeds.Error(BotMessages.MediaSourceGone()));
            return;
        }

        var previous = MediaPlanParser.Parse(session.Plan);
        if (previous == null)
        {
            await ReplyAsync(message, BotEmbeds.Error(BotMessages.MediaPlanInvalid()));
            return;
        }

        await ExecuteAsync(
            message,
            text,
            source,
            session.SourceMessageId,
            previous,
            session.AnchorMessageId);
    }

    private record MediaSource(string Url, string FileName, long Size);

    internal sealed record LocalMedia(string Path, string FileName, FfmpegRunner.MediaInfo Info);

    private static async Task<(LocalMedia? Input, string? Error)> LoadInputAsync(
        MediaWorkspace workspace, MediaSource source, long limit, string stem)
    {
        if (source.Size > limit)
        {
            return (null, BotMessages.MediaTooBig(DiscordLimits.FormatSize(source.Size), DiscordLimits.FormatSize(limit)));
        }

        if (workspace.Measure()?.RemainingBytes is not { } available)
        {
            return (null, BotMessages.MediaDiskUnknown());
        }

        if (available <= 0 || source.Size > available)
        {
            return (null, BotMessages.YoutubeNoRoom());
        }

        var path = workspace.PathFor(stem + Path.GetExtension(source.FileName));
        if (!await DownloadAsync(source.Url, path, Math.Min(limit, available)))
        {
            return (null, BotMessages.MediaFailed());
        }

        var info = await FfmpegRunner.ProbeAsync(path);
        return info == null ? (null, BotMessages.MediaNotReadable()) : (new LocalMedia(path, source.FileName, info), null);
    }

    private static async Task ExecuteAsync(
        SocketUserMessage message,
        string text,
        MediaSource source,
        ulong sourceMessageId,
        FfmpegRunner.MediaPlan? previous,
        ulong? previousAnchorId)
    {
        using var typing = message.Channel.EnterTypingState();

        var limit = UploadLimit(message);

        using var workspace = await MediaWorkspace.TryAcquireAsync(MediaWorkspace.ConvertGrace, BusyDescription);

        if (workspace == null)
        {
            await ReplyAsync(message, BotEmbeds.Warning(BotMessages.MediaBusy(MediaWorkspace.BusyWith)));
            return;
        }

        var (input, inputError) = await LoadInputAsync(workspace, source, limit, "source");
        if (input == null)
        {
            await ReplyAsync(message, BotEmbeds.Warning(inputError!));
            return;
        }

        var (plan, planError) = await AskPlanAsync(text, input.FileName, input.Info, previous);
        if (plan == null)
        {
            await ReplyAsync(message, BotEmbeds.Error(planError!));
            return;
        }

        if (plan.IsEmpty)
        {
            async Task<(LocalMedia? Input, string? Error)> LoadResultAsync(ulong id)
            {
                var resultMessage = await ChatGptSessionHandler.FetchMessageAsync(message.Channel, id);
                if (resultMessage == null || FindSource(resultMessage) is not { } current)
                {
                    return (null, BotMessages.MediaSourceGone());
                }

                MediaWorkspace.Delete(input.Path);
                return await LoadInputAsync(workspace, current, limit, "current");
            }

            var (fileName, image, error) = await PrepareForModelAsync(workspace, input, sourceMessageId, previousAnchorId, LoadResultAsync);

            // Освобождаем слот до запроса к модели.
            workspace.Dispose();

            if (image == null)
            {
                await ReplyAsync(message, BotEmbeds.Warning(error!));
                return;
            }

            await HandOffToModelAsync(message, text, fileName!, image, previousAnchorId);
            return;
        }

        var result = await FfmpegRunner.RunAsync(workspace, input.Path, input.FileName, plan, input.Info);

        if (result.FilePath == null)
        {
            await ReplyAsync(message, BotEmbeds.Error(result.Error ?? BotMessages.MediaFailed()));
            return;
        }

        var size = new FileInfo(result.FilePath).Length;

        if (size > limit)
        {
            await ReplyAsync(message, BotEmbeds.Warning(BotMessages.MediaResultTooBig(DiscordLimits.FormatSize(size))));
            return;
        }

        var note = result.TruncatedSeconds > 0
            ? BotMessages.MediaTruncated(DiscordLimits.FormatDuration(result.TruncatedSeconds))
            : null;

        var sent = await MediaReply.SendFileAsync(message, result.FilePath, result.FileName!, note);

        if (sent != null)
        {
            MediaSessionStore.Remember(
                sent.Id,
                message.Channel.Id,
                sourceMessageId,
                MediaPlanParser.Serialize(plan),
                previousAnchorId);

            // Следующий ответ должен продолжить и связанную с файлом сессию ChatGPT.
            if (previousAnchorId != null
                && message.Channel is SocketGuildChannel channel
                && ChatGptSessionStore.FindInChannel(channel.Guild.Id, channel.Id, previousAnchorId.Value) is { } chat)
            {
                ChatGptSessionStore.Rebind(chat, sent.Id);
            }
        }
    }

    // ffprobe может сообщать ненулевую длительность одиночного кадра.
    internal static bool IsStillImage(FfmpegRunner.MediaInfo info) =>
        info.Video != null && info.DurationSeconds < FfmpegRunner.MaxStillSeconds;

    internal static async Task<(string? FileName, byte[]? Image, string? Error)> PrepareForModelAsync(
        MediaWorkspace workspace,
        LocalMedia input,
        ulong sourceMessageId,
        ulong? anchorMessageId,
        Func<ulong, Task<(LocalMedia? Input, string? Error)>> loadResult)
    {
        // Механический план относится к оригиналу. Модели нужен последний видимый результат.
        if (anchorMessageId is { } anchor && anchor != sourceMessageId)
        {
            var (current, error) = await loadResult(anchor);
            if (current == null)
            {
                return (null, null, error);
            }

            input = current;
        }

        if (!IsStillImage(input.Info))
        {
            return (null, null, BotMessages.MediaModelNeedsStill());
        }

        if (FitsModel(input.Info, new FileInfo(input.Path).Length))
        {
            return (input.FileName, await File.ReadAllBytesAsync(input.Path), null);
        }

        var prepared = await FfmpegRunner.RunAsync(
            workspace,
            input.Path,
            input.FileName,
            new FfmpegRunner.MediaPlan(Width: MaxModelImageSide),
            input.Info,
            new FfmpegRunner.MediaLimits(FfmpegRunner.MaxStillSeconds, MaxModelImageSide, 0, MaxModelImageSide));

        if (prepared.FilePath == null)
        {
            return (null, null, prepared.Error ?? BotMessages.MediaFailed());
        }

        var reduced = await FfmpegRunner.ProbeAsync(prepared.FilePath);
        if (reduced == null || !FitsModel(reduced, new FileInfo(prepared.FilePath).Length))
        {
            return (null, null, BotMessages.MediaFailed());
        }

        return (prepared.FileName, await File.ReadAllBytesAsync(prepared.FilePath), null);
    }

    internal static bool FitsModel(FfmpegRunner.MediaInfo info, long size) =>
        size is > 0 and <= MaxModelImageBytes
        && info.Width is > 0 and <= MaxModelImageSide && info.Height is > 0 and <= MaxModelImageSide;

    /// <summary>
    /// Отдаёт просьбу штатной сессии ChatGPT с текущей картинкой во вложении.
    /// Картинка прикладывается всегда, а не полагается на память сессии: после
    /// механической правки модель помнит прошлый кадр, и «добавь усики» ушли бы
    /// на необрезанную версию.
    /// </summary>
    private static async Task HandOffToModelAsync(
        SocketUserMessage message,
        string text,
        string fileName,
        byte[] image,
        ulong? previousAnchorId)
    {
        var guild = (message.Channel as SocketGuildChannel)?.Guild;

        if (guild == null)
        {
            return;
        }

        var anchorId = previousAnchorId ?? message.Id;

        var entry = ChatGptSessionStore.FindInChannel(guild.Id, message.Channel.Id, anchorId)
            ?? ChatGptSessionStore.Create(guild.Id, message.Channel.Id, anchorId);

        var author = DiscordMentions.DisplayNameOf(message.Author);

        BotLogger.LogAi(BotLogger.ChatGptThreadKey, "🎨 Правка изображения в сессии {Id}", entry.Id);

        await entry.Lock.WaitAsync();

        IUserMessage? sent;

        try
        {
            using var typing = message.Channel.EnterTypingState();

            sent = await ChatGptSessionHandler.RunTurnAsync(
                message.Channel,
                message.Id,
                entry,
                new ChatGptSessionHandler.TurnRequest(
                    text,
                    [new ChatGptClient.InputFile(fileName, image, MimeOf(fileName))],
                    new ChatGptClient.ChatContext(guild.CurrentUser.DisplayName, author),
                    new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [author] = message.Author.Id }));
        }
        finally
        {
            entry.Lock.Release();
        }

        // Текстовый ответ продолжает только диалог. Для медиасессии нужен файл.
        if (sent is { Attachments.Count: > 0 })
        {
            MediaSessionStore.Remember(
                sent.Id,
                message.Channel.Id,
                sent.Id,
                MediaPlanParser.Serialize(new FfmpegRunner.MediaPlan()),
                previousAnchorId);
        }
    }

    private static string MimeOf(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "image/jpeg"
    };

    private static async Task<(FfmpegRunner.MediaPlan? Plan, string? Error)> AskPlanAsync(
        string text,
        string fileName,
        FfmpegRunner.MediaInfo info,
        FfmpegRunner.MediaPlan? previous)
    {
        var refine = previous == null || previous.IsEmpty
            ? string.Empty
            : "\n\n" + RefinePrompt.Replace("{{plan}}", MediaPlanParser.Serialize(previous));

        var answer = await ChatGptClient.AskInstantAsync(
            $"{MediaPlanParser.PromptHeader}\n\n{PlanFields}{refine}\n\n"
            + $"Исходный файл: {fileName}, {info.Width}x{info.Height}, "
            + $"длительность {info.DurationSeconds.ToString("0.#", CultureInfo.InvariantCulture)} с.\n\n"
            + $"Просьба пользователя:\n\"\"\"\n{text}\n\"\"\"");

        return MediaPlanParser.ParseAnswer(answer);
    }

    private static MediaSource? FindSource(IMessage message)
    {
        foreach (var attachment in message.Attachments)
        {
            var isVideo = attachment.ContentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
            var isImage = attachment.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;

            var isAudio = attachment.ContentType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true;

            if (isVideo || isImage || isAudio)
            {
                return new MediaSource(attachment.Url, attachment.Filename, attachment.Size);
            }
        }

        foreach (var embed in message.Embeds)
        {
            // У gifv ссылка на MP4 находится в поле video.
            var url = embed.Video?.Url ?? embed.Image?.Url ?? embed.Thumbnail?.Url;

            if (url != null)
            {
                return new MediaSource(url, DiscordLimits.FileNameFromUrl(url, "media.mp4", requireExtension: true), 0);
            }
        }

        return null;
    }

    private static long UploadLimit(SocketUserMessage message) =>
        (long)DiscordLimits.UploadLimit(message, FfmpegRunner.MaxInputBytes);

    private static async Task<bool> DownloadAsync(string url, string path, long maxBytes)
    {
        try
        {
            // С ResponseHeadersRead тайм-аут HttpClient не охватывает чтение тела ответа.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(DownloadTimeoutSeconds));

            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength > maxBytes)
            {
                return false;
            }

            await using var source = await response.Content.ReadAsStreamAsync(cts.Token);
            await using var target = File.Create(path);

            var buffer = new byte[81920];
            var total = 0L;
            int read;

            while ((read = await source.ReadAsync(buffer, cts.Token)) > 0)
            {
                total += read;

                if (total > maxBytes)
                {
                    return false;
                }

                await target.WriteAsync(buffer.AsMemory(0, read));
            }

            return total > 0;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось скачать файл: {ErrorType}", ex.GetType().Name);
            return false;
        }
    }

    private static async Task ReplyAsync(SocketUserMessage message, Embed embed) =>
        await MediaReply.SendEmbedAsync(message, embed);
}
