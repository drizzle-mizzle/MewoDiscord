using System.Globalization;

using Discord;
using Discord.WebSocket;

using MewoDiscord.Chat;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Actions;

public static class ConvertMedia
{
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
        По умолчанию обрабатываем один файл. Если пользователь просит обработать все
        файлы, ролики или гифки из галереи или сообщения, добавь "files":"all" и укажи
        операцию, которую нужно выполнить для каждого файла.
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
        Если просят так же обработать оставшиеся файлы из исходной галереи
        (например «ты только первую сделал, остальные давай»), верни {"files":"remaining"}.
        Код возьмёт предыдущий план и пропустит уже отправленные файлы. Если для
        оставшихся файлов просят другую операцию, также укажи полный план для неё.
        Для «сделай так же со всеми» верни {"files":"all"}.
        """;

    public static async Task RunAsync(CustomAiActionContext context)
    {
        var message = context.Message;
        var source = ConversionSource.Read(message);
        if (!ConversionSource.HasSource(source) && context.Quoted is { } quoted && quoted.Channel.Id == message.Channel.Id)
        {
            source = ConversionSource.Read(quoted);
        }

        await ExecuteAsync(message, context.Text, source, context.Rest);
    }

    public static async Task ContinueAsync(SocketUserMessage message, MediaSession session, DiscordSocketRestClient? rest = null)
    {
        var text = DiscordMentions.Humanize(message.Content, message).Trim();

        if (text.Length == 0)
        {
            return;
        }

        // Ссылки на вложения Discord истекают, поэтому обновляем их по ID сообщения.
        var source = await RefreshAsync(message, rest, session.SourceMessageId);

        if (source == null || !ConversionSource.HasSource(source))
        {
            await ReplyAsync(message, BotEmbeds.Error(BotMessages.MediaSourceGone()));
            return;
        }

        await ExecuteAsync(message, text, source, rest, session);
    }

    private static async Task<ChatMedia?> RefreshAsync(SocketUserMessage request, DiscordSocketRestClient? rest, ulong id)
    {
        var holder = rest != null ? await ChatGptSessionHandler.FetchFreshAsync(rest, request.Channel.Id, id) :
            await ChatGptSessionHandler.FetchMessageAsync(request.Channel, id);
        return holder?.Id == id && holder.Channel.Id == request.Channel.Id ? ConversionSource.Read(holder) : null;
    }

    internal sealed record LocalMedia(string Path, string FileName, FfmpegRunner.MediaInfo Info);

    private static async Task<(LocalMedia? Input, string? Error)> LoadInputAsync(
        MediaWorkspace workspace, ulong sourceId, ChatMediaFile selected, ChatMediaResolver resolver, long limit,
        string stem, Func<bool> canProcess)
    {
        if (workspace.Measure()?.RemainingBytes is not { } available)
        {
            return (null, BotMessages.MediaDiskUnknown());
        }

        if (available <= 0)
        {
            return (null, BotMessages.MediaNoRoom());
        }

        var path = workspace.PathFor(stem);
        var budget = new VideoDownloadBudget(Math.Min(limit, available));
        var attempted = false;
        await foreach (var file in resolver.CandidatesAsync(sourceId, selected, quoted: true))
        {
            if (!canProcess() || budget.Remaining <= 0)
            {
                break;
            }

            if (!file.Available || !ConversionSource.IsFile(file))
            {
                continue;
            }

            if (file.Size is { } size && size > limit)
            {
                return (null, BotMessages.MediaTooBig(DiscordLimits.FormatSize(size), DiscordLimits.FormatSize(limit)));
            }

            if (file.Size > available)
            {
                return (null, BotMessages.MediaNoRoom());
            }

            attempted = true;
            var error = await MediaDownload.SaveAsync(MediaDownload.ChatHttp, file.Url, path,
                Math.Min(budget.Remaining, file.Size ?? long.MaxValue), TimeSpan.FromSeconds(30), budget);
            if (error == null && (file.Size == null || new FileInfo(path).Length == file.Size))
            {
                var name = file.AnimationPage == null ? file.Name : DiscordLimits.FileNameFromUrl(file.Url, "animation.mp4");
                var info = await FfmpegRunner.ProbeAsync(path, restrictFormats: true);
                if (info != null)
                {
                    return (new LocalMedia(path, name, info), null);
                }

                MediaWorkspace.Delete(path);
                return (null, BotMessages.MediaNotReadable());
            }

            MediaWorkspace.Delete(path);
            BotLogger.Information("Не удалось скачать файл {FileId} для обработки сообщения {MessageId} ({Reason})",
                selected.Id, sourceId, error ?? "incomplete");
        }

        return (null, attempted ? BotMessages.MediaFailed() : BotMessages.MediaSourceGone());
    }

    internal static async Task<bool> ExecuteAsync(
        SocketUserMessage message,
        string text,
        ChatMedia source,
        DiscordSocketRestClient? rest,
        MediaSession? session = null,
        Func<bool>? allowed = null,
        bool allowCreative = true)
    {
        bool CanProcess() => allowed?.Invoke() != false;
        if (!CanProcess())
        {
            return false;
        }

        var previous = session == null ? null : MediaPlanParser.Parse(session.Plan);
        if (session != null && previous == null)
        {
            await ReplyAsync(message, BotEmbeds.Error(BotMessages.MediaPlanInvalid()));
            return false;
        }

        using var typing = message.Channel.EnterTypingState();
        await using var progress = new MediaProgress(message.Channel, message.Id);
        progress.Start();

        var limit = (long)DiscordLimits.UploadLimit(message, FfmpegRunner.MaxInputBytes);

        using var workspace = await MediaWorkspace.TryAcquireAsync(MediaWorkspace.ConvertGrace, BusyDescription);

        if (workspace == null)
        {
            await ReplyAsync(message, BotEmbeds.Warning(BotMessages.MediaBusy(MediaWorkspace.BusyWith)));
            return false;
        }

        var resolver = new ChatMediaResolver(id => CanProcess() ? RefreshAsync(message, rest, id) : Task.FromResult<ChatMedia?>(null));
        var files = await ConversionSource.FilesAsync(source, resolver);
        if (!CanProcess())
        {
            return false;
        }

        if (files.Length == 0)
        {
            await ReplyAsync(message, BotEmbeds.Warning(BotMessages.MediaSourceGone()));
            return false;
        }

        var first = ConversionSource.FirstFile(files)!;
        var selectedFile = session is { SourceFileId: not 0 }
            ? files.FirstOrDefault(file => file.Id == session.SourceFileId)
            : first;
        var inputLimit = Math.Min(limit, FfmpegRunner.MaxInputBytes);
        var (input, inputError) = selectedFile == null
            ? (null, BotMessages.MediaSourceGone())
            : await LoadInputAsync(workspace, source.MessageId, selectedFile, resolver, inputLimit, "source", CanProcess);
        if (!CanProcess())
        {
            return false;
        }

        var (plan, planError, selection) = await AskPlanAsync(text, selectedFile, input?.Info, files.Length, previous);
        if (!CanProcess())
        {
            return false;
        }

        if (plan == null)
        {
            await ReplyAsync(message, BotEmbeds.Error(planError!));
            return false;
        }

        if (selection == MediaPlanParser.Selection.Single && input == null)
        {
            await ReplyAsync(message, BotEmbeds.Warning(inputError!));
            return false;
        }

        if (plan.IsEmpty)
        {
            if (!allowCreative)
            {
                await ReplyAsync(message, BotEmbeds.Warning(BotMessages.MediaPlanInvalid()));
                return false;
            }

            async Task<(LocalMedia? Input, string? Error)> LoadResultAsync(ulong id)
            {
                var current = await RefreshAsync(message, rest, id);
                if (current == null)
                {
                    return (null, BotMessages.MediaSourceGone());
                }

                MediaWorkspace.Delete(input!.Path);
                var file = ConversionSource.FirstFile(await ConversionSource.FilesAsync(current, resolver));
                return file == null ? (null, BotMessages.MediaSourceGone()) :
                    await LoadInputAsync(workspace, id, file, resolver, inputLimit, "current", CanProcess);
            }

            var anchor = session?.AnchorMessageId;
            var (fileName, image, error) = await PrepareForModelAsync(workspace, input!, source.MessageId, anchor, LoadResultAsync);

            // Освобождаем слот до запроса к модели.
            workspace.Dispose();

            if (image == null)
            {
                await ReplyAsync(message, BotEmbeds.Warning(error!));
                return false;
            }

            await progress.StopAsync();
            return await HandOffToModelAsync(message, text, fileName!, image, anchor, preserveAnchor: files.Length > 1);
        }

        var completed = selection == MediaPlanParser.Selection.Remaining
            ? MediaSessionStore.CompletedFiles(session!, first.Id)
            : [];
        var targets = SelectFiles(files, selection, selectedFile, completed);
        if (targets.Length == 0)
        {
            await ReplyAsync(message, BotEmbeds.Info(BotMessages.MediaNoRemaining()));
            return false;
        }

        var reuseInput = targets[0] == selectedFile;
        if (input != null && !reuseInput)
        {
            MediaWorkspace.Delete(input.Path);
        }

        var errors = new List<string>();
        var pending = new List<ConvertedFile>();
        var sentCount = 0;
        var outputLimit = Math.Min(limit, DiscordLimits.MessageFileBudget);
        var previousAnchorId = selection == MediaPlanParser.Selection.Single ? session?.AnchorMessageId : null;
        var batchId = session?.GroupId ?? message.Id;
        var serializedPlan = MediaPlanParser.Serialize(plan);
        foreach (var file in targets)
        {
            if (!CanProcess())
            {
                return false;
            }

            // При тесном рабочем каталоге отправляем накопленное до загрузки следующего исходника.
            if (pending.Count > 0 && workspace.Measure()?.RemainingBytes < inputLimit + outputLimit)
            {
                await FlushAsync();
            }

            var (local, error) = reuseInput && file == selectedFile
                ? (input, inputError)
                : await LoadInputAsync(workspace, source.MessageId, file, resolver, inputLimit, $"source-{file.Id}", CanProcess);
            var number = Array.IndexOf(files, file) + 1;
            if (!CanProcess())
            {
                return false;
            }

            if (local == null)
            {
                RecordError(number, error!);
                continue;
            }

            var (result, encodeError) = await EncodeAsync(workspace, local, plan, outputLimit, file.Id, number);
            MediaWorkspace.Delete(local.Path);
            if (result == null)
            {
                RecordError(number, encodeError!);
                continue;
            }

            if (!FitsUpload(pending, result))
            {
                await FlushAsync();
            }

            pending.Add(result);
        }

        await FlushAsync();
        if (errors.Count > 0 && CanProcess())
        {
            var notice = targets.Length == 1 ? errors[0] :
                BotMessages.MediaBatchFailed(sentCount, targets.Length) + "\n" + string.Join('\n', errors);
            await ReplyAsync(message, BotEmbeds.Warning(notice));
        }

        return sentCount > 0;

        void RecordError(int number, string error) =>
            errors.Add(targets.Length == 1 ? error : $"№{number} — {error}");

        async Task FlushAsync()
        {
            if (pending.Count == 0 || !CanProcess())
            {
                return;
            }

            var notes = new List<string>();
            foreach (var file in pending)
            {
                var label = files.Length > 1 ? BotMessages.MediaBatchFile(file.Number, files.Length) : null;
                if (file.TruncatedSeconds > 0)
                {
                    var warning = BotMessages.MediaTruncated(DiscordLimits.FormatDuration(file.TruncatedSeconds));
                    notes.Add(label == null ? warning : $"{label} · {warning}");
                }
                else if (pending.Count == 1 && label != null)
                {
                    notes.Add(label);
                }
            }

            var sent = await MediaReply.SendFilesAsync(message, [.. pending.Select(file => (file.Path, file.Name))],
                notes.Count == 0 ? null : string.Join('\n', notes));
            if (sent == null)
            {
                foreach (var file in pending)
                {
                    RecordError(file.Number, BotMessages.MediaDeliveryFailed());
                }
            }
            else
            {
                sentCount += pending.Count;
                MediaSessionStore.Remember(sent.Id, message.Channel.Id, source.MessageId, serializedPlan,
                    files.Length == 1 ? previousAnchorId : null, [.. pending.Select(file => file.SourceFileId)], batchId);

                // Следующий ответ должен продолжить и связанную с файлом сессию ChatGPT.
                if (previousAnchorId != null
                    && message.Channel is SocketGuildChannel channel
                    && ChatGptSessionStore.FindInChannel(channel.Guild.Id, channel.Id, previousAnchorId.Value) is { } chat)
                {
                    ChatGptSessionStore.Rebind(chat, sent.Id);
                }
            }

            foreach (var file in pending)
            {
                MediaWorkspace.Delete(file.Path);
            }

            pending.Clear();
        }
    }

    internal static ChatMediaFile[] SelectFiles(ChatMediaFile[] files, MediaPlanParser.Selection selection,
        ChatMediaFile? single, IReadOnlySet<ulong> completed) => selection switch
        {
            MediaPlanParser.Selection.All => files,
            MediaPlanParser.Selection.Remaining => [.. files.Where(file => !completed.Contains(file.Id))],
            _ => single == null ? [] : [single]
        };

    internal sealed record ConvertedFile(string Path, string Name, long Bytes, ulong SourceFileId, int Number, double TruncatedSeconds);

    internal static bool FitsUpload(IReadOnlyCollection<ConvertedFile> pending, ConvertedFile next) =>
        pending.Count < DiscordLimits.MessageAttachmentLimit &&
        next.Bytes <= DiscordLimits.MessageFileBudget - pending.Sum(file => file.Bytes);

    private static async Task<(ConvertedFile? File, string? Error)> EncodeAsync(MediaWorkspace workspace,
        LocalMedia input, FfmpegRunner.MediaPlan plan, long limit, ulong sourceFileId, int number)
    {
        var result = await FfmpegRunner.RunAsync(workspace, input.Path, input.FileName, plan, input.Info,
            outputStem: $"result-{number}");
        if (result.FilePath == null)
        {
            return (null, result.Error ?? BotMessages.MediaFailed());
        }

        var size = new FileInfo(result.FilePath).Length;
        if (size > limit)
        {
            MediaWorkspace.Delete(result.FilePath);
            return (null, BotMessages.MediaResultTooBig(DiscordLimits.FormatSize(size)));
        }

        return (new ConvertedFile(result.FilePath, result.FileName!, size, sourceFileId, number, result.TruncatedSeconds), null);
    }

    // ffprobe может сообщать ненулевую длительность одиночного кадра.
    internal static bool IsStillImage(FfmpegRunner.MediaInfo info) =>
        info.VideoCodec != null && info.DurationSeconds < FfmpegRunner.MaxStillSeconds;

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
    private static async Task<bool> HandOffToModelAsync(
        SocketUserMessage message,
        string text,
        string fileName,
        byte[] image,
        ulong? previousAnchorId,
        bool preserveAnchor)
    {
        var guild = (message.Channel as SocketGuildChannel)?.Guild;

        if (guild == null)
        {
            return false;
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
                    message.Author.Id,
                    text,
                    [new ChatGptClient.InputFile(fileName, image, MimeOf(fileName))],
                    new ChatGptClient.ChatContext(guild.CurrentUser.DisplayName, author),
                    new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [author] = message.Author.Id },
                    References: ReferenceImages.ForMessage(message), EditingImage: true));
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
                preserveAnchor ? null : previousAnchorId);
        }

        return sent != null;
    }

    private static string MimeOf(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "image/jpeg"
    };

    private static async Task<(FfmpegRunner.MediaPlan? Plan, string? Error, MediaPlanParser.Selection Files)> AskPlanAsync(
        string text,
        ChatMediaFile? file,
        FfmpegRunner.MediaInfo? info,
        int fileCount,
        FfmpegRunner.MediaPlan? previous)
    {
        var refine = previous == null || previous.IsEmpty
            ? string.Empty
            : "\n\n" + RefinePrompt.Replace("{{plan}}", MediaPlanParser.Serialize(previous));

        var details = info == null ? "" : $"Выбранный файл: {file!.Name}, {info.Width}x{info.Height}, "
            + $"длительность {info.DurationSeconds.ToString("0.#", CultureInfo.InvariantCulture)} с.\n";
        var answer = await ChatGptClient.AskInstantAsync(
            $"{MediaPlanParser.PromptHeader}\n\n{PlanFields}{refine}\n\n"
            + $"Число файлов в исходном сообщении: {fileCount}.\n{details}\n"
            + $"Просьба пользователя:\n\"\"\"\n{text}\n\"\"\"");

        return MediaPlanParser.ParseAnswer(answer, previous);
    }

    private static async Task ReplyAsync(SocketUserMessage message, Embed embed) =>
        await MediaReply.SendEmbedAsync(message, embed);
}
