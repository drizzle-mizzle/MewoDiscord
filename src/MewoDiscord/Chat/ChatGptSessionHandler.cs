using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;
using MewoDiscord.Actions;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;
using MewoDiscord.Posts;

namespace MewoDiscord.Chat;

public static partial class ChatGptSessionHandler
{
    private const ulong FallbackUploadLimit = 10 * 1024 * 1024;

    private const int AttachmentDownloadTimeoutSeconds = 60;

    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(AttachmentDownloadTimeoutSeconds),
        MaxResponseContentBufferSize = ChatGptClient.MaxInputFileBytes
    };

    internal record TurnRequest(
        string Text,
        IReadOnlyList<ChatGptClient.InputFile> Files,
        ChatGptClient.ChatContext Context,
        IReadOnlyDictionary<string, ulong> Mentionable,
        VideoTurn? Videos = null);

    public static async Task<bool> TryHandleAsync(SocketUserMessage message)
    {
        var guild = (message.Channel as SocketGuildChannel)?.Guild;

        if (guild is null)
        {
            return false;
        }

        var botId = guild.CurrentUser.Id;
        var referencedId = message.Reference?.MessageId.IsSpecified == true ? message.Reference.MessageId.Value : (ulong?)null;

        if (referencedId != null)
        {
            // Медиасессия может передать правку в чат, обратный переход невозможен.
            var media = MediaSessionStore.FindByAnchor(referencedId.Value);

            if (media?.ChannelId == message.Channel.Id)
            {
                StartMediaTurn(message, media);
                return true;
            }

            var anchored = ChatGptSessionStore.FindInChannel(guild.Id, message.Channel.Id, referencedId.Value);

            if (anchored != null)
            {
                QueueTurn(message, anchored, quoted: null, replyToAssistant: true);
                return true;
            }
        }

        if (!message.MentionedUsers.Any(u => u.Id == botId))
        {
            return false;
        }

        IMessage? quoted = null;

        if (referencedId != null)
        {
            quoted = (IMessage?)message.ReferencedMessage ?? message.Channel.GetCachedMessage(referencedId.Value);

            // Превью ссылки может появиться в Discord уже после события сообщения.
            if (quoted == null || (quoted.Attachments.Count == 0 && quoted.Embeds.Count == 0 && quoted.Components.Count == 0))
            {
                quoted = await FetchMessageAsync(message.Channel, referencedId.Value, new RequestOptions { Timeout = 5000, RetryMode = RetryMode.AlwaysFail }) ?? quoted;
            }

            // Ответы на старые сообщения сессии не создают новую ветку.
            if (quoted?.Author.Id == botId
                && ChatGptSessionStore.IsKnownMessage(message.Channel.Id, referencedId.Value))
            {
                BotLogger.Information("ChatGPT: ответ на старое сообщение {MessageId} проигнорирован", referencedId.Value);
                return true;
            }
        }

        if (await CustomAiActionHandler.TryHandleAsync(message, botId, quoted))
        {
            return true;
        }

        var entry = ChatGptSessionStore.FindLastActive(message.Channel.Id);

        if (entry?.GuildId == guild.Id)
        {
            QueueTurn(message, entry, quoted);
            return true;
        }

        return false;
    }

    private static void StartMediaTurn(SocketUserMessage message, MediaSession session)
    {
        BackgroundTasks.Run(async () =>
        {
            try
            {
                await ConvertMedia.ContinueAsync(message, session);
            }
            catch (Exception ex)
            {
                BotLogger.Error("Ошибка продолжения медиа-сессии {Anchor}: {ErrorType}", session.AnchorMessageId, ex.GetType().Name);
            }
        });
    }

    private static void QueueTurn(SocketUserMessage message, ChatGptSessionStore.SessionEntry entry, IMessage? quoted, bool replyToAssistant = false)
    {
        BackgroundTasks.Run(async () =>
        {
            try
            {
                await ProcessTurnAsync(message, entry, quoted, replyToAssistant);
            }
            catch (Exception ex)
            {
                BotLogger.Error("Ошибка хода ChatGPT {Id}: {ErrorType}", entry.Id, ex.GetType().Name);
            }
        });
    }

    private static async Task ProcessTurnAsync(SocketUserMessage message, ChatGptSessionStore.SessionEntry entry, IMessage? quoted, bool replyToAssistant)
    {
        await entry.Lock.WaitAsync();

        try
        {
            var guild = (message.Channel as SocketGuildChannel)?.Guild;

            var current = ChatMessageContent.Read(message);
            var text = DiscordMentions.Humanize(current.Text, message, guild);
            List<ChatGptClient.InputFile> files = [];
            var budget = new ChatInputBudget();
            using var typing = message.Channel.EnterTypingState();
            var videos = new VideoTurn(message.Channel, quoted == null ? entry.Runtime.Videos : null);
            await DownloadMediaAsync(message, budget, files, videos, isQuoted: false);

            if (quoted != null)
            {
                await DownloadMediaAsync(quoted, budget, files, videos, isQuoted: true);
            }

            await videos.PrepareAsync(text, files, budget);

            if (text.Length == 0 && files.Count == 0 && current.Posts.Count == 0 && videos.Summary.Length == 0)
            {
                await ReplyAsync(message.Channel, message.Id, BotEmbeds.Warning(BotMessages.ChatGptEmptyPrompt()));
                return;
            }

            BotLogger.LogAi(BotLogger.ChatGptThreadKey, "Сообщение в сессии {Id} от {User}", entry.Id, message.Author.Username);

            var request = BuildRequest(message, guild, quoted, replyToAssistant, current.Posts, text, files);
            await RunTurnAsync(message.Channel, message.Id, entry, request with { Videos = videos });
        }
        finally
        {
            entry.Lock.Release();
        }
    }

    private static TurnRequest BuildRequest(
        SocketUserMessage message,
        SocketGuild? guild,
        IMessage? quoted,
        bool replyToAssistant,
        IReadOnlyList<ChatGptClient.ChatPost> posts,
        string text,
        IReadOnlyList<ChatGptClient.InputFile> files)
    {
        var botId = guild?.CurrentUser.Id ?? 0;
        var mentionable = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);

        void Allow(IUser? user)
        {
            if (user != null && user.Id != botId)
            {
                DiscordMentions.Allow(mentionable, DiscordMentions.DisplayNameOf(user), user.Id);
            }
        }

        Allow(message.Author);
        Allow(quoted?.Author);

        foreach (var user in message.MentionedUsers)
        {
            Allow(user);
        }

        var botName = guild?.CurrentUser.DisplayName;
        var quotedAuthor = replyToAssistant ? botName : null;
        ChatMessageContent? quote = null;
        if (quoted != null)
        {
            var fromBot = quoted.Author.Id == botId;
            quotedAuthor = fromBot ? botName : DiscordMentions.DisplayNameOf(quoted.Author);
            var source = fromBot ? (quoted as IUserMessage)?.ReferencedMessage : null;
            if (fromBot && source == null && quoted.Reference?.MessageId.IsSpecified == true)
            {
                source = message.Channel.GetCachedMessage(quoted.Reference.MessageId.Value) as IUserMessage;
            }

            quote = ChatMessageContent.Read(quoted, source == null ? null : DiscordMentions.DisplayNameOf(source.Author));
        }

        var context = new ChatGptClient.ChatContext(
            botName,
            DiscordMentions.DisplayNameOf(message.Author),
            quotedAuthor,
            quote == null ? null : DiscordMentions.Humanize(quote.Text, guild),
            posts,
            quote?.Posts);

        return new TurnRequest(text, files, context, mentionable);
    }

    // Блокировку сессии удерживает вызывающий до завершения отправки.
    internal static async Task<IUserMessage?> RunTurnAsync(
        ISocketMessageChannel channel,
        ulong referenceMessageId,
        ChatGptSessionStore.SessionEntry entry,
        TurnRequest request)
    {
        var text = string.IsNullOrEmpty(request.Videos?.Summary) ? request.Text : request.Videos.Summary + "\n" + request.Text;
        var turn = ChatGptClient.PrepareUserTurn(text, request.Files, request.Context);
        if (request.Videos?.Summary.Length > 0)
        {
            turn = turn with { AllowCarryImage = false };
        }

        var reply = await ChatGptClient.RequestAsync(entry.Runtime, turn, request.Context.BotName, request.Videos);
        if (request.Videos?.Inspection != null)
        {
            turn = ChatGptClient.WithInspection(turn, request.Videos.Inspection);
        }

        turn = turn with { VideoUpdate = request.Videos?.Current };

        if (reply.Text.Length == 0 && reply.Images.Count == 0)
        {
            var error = reply.Unauthorized
                ? BotMessages.ChatGptNotAuthorized()
                : BotMessages.ChatGptRequestFailed();

            await ReplyAsync(channel, referenceMessageId, BotEmbeds.Error(error));
            return null;
        }

        var (replyText, mentioned) = DiscordMentions.Restore(reply.Text, request.Mentionable);

        var allowedMentions = new AllowedMentions
        {
            UserIds = [.. mentioned],
            MentionRepliedUser = false
        };

        var uploadLimit = DiscordLimits.UploadLimit(channel, FallbackUploadLimit);
        var images = new List<ChatGptClient.GeneratedImage>();
        var oversized = new List<string>();

        foreach (var image in reply.Images)
        {
            if ((ulong)image.Content.Length <= uploadLimit)
            {
                images.Add(image);
            }
            else
            {
                oversized.Add(BotMessages.ChatGptImageTooBig(DiscordLimits.FormatSize(image.Content.Length)));
            }
        }

        var notice = oversized.Count > 0 ? BotEmbeds.Warning(string.Join('\n', oversized)) : null;
        var chunks = replyText.Length > 0 ? BotLogger.SplitMessage(replyText) : [];

        if (chunks.Count == 0 && images.Count == 0)
        {
            if (notice != null)
            {
                await ReplyAsync(channel, referenceMessageId, notice);
            }

            return null;
        }

        async Task<IUserMessage> SendAsync(int index)
        {
            var reference = index == 0 ? BuildReference(referenceMessageId) : null;
            if (index < chunks.Count)
            {
                return await channel.SendMessageAsync(
                    chunks[index],
                    embed: images.Count == 0 && index == chunks.Count - 1 ? notice : null,
                    allowedMentions: allowedMentions,
                    messageReference: reference);
            }

            var attachments = images.Select((image, i) =>
                new FileAttachment(new MemoryStream(image.Content), BuildImageFileName(image.MimeType, i))).ToList();

            try
            {
                return await channel.SendFilesAsync(attachments, embed: notice,
                    allowedMentions: allowedMentions, messageReference: reference);
            }
            finally
            {
                foreach (var attachment in attachments)
                {
                    attachment.Dispose();
                }
            }
        }

        return await DeliverAsync(entry, turn, reply with { Images = images }, chunks, SendAsync, sent => sent.Id);
    }

    internal static async Task<T?> DeliverAsync<T>(
        ChatGptSessionStore.SessionEntry entry, ChatGptClient.ChatTurn turn,
        ChatGptClient.ChatReply reply, IReadOnlyList<string> chunks,
        Func<int, Task<T>> send, Func<T, ulong> messageId) where T : class
    {
        var count = chunks.Count + (reply.Images.Count > 0 ? 1 : 0);
        T? last = null;
        var sent = 0;
        try
        {
            for (; sent < count; sent++)
            {
                last = await send(sent);
            }

            return last;
        }
        finally
        {
            // При частичной доставке продолжить можно с последнего видимого фрагмента.
            if (last != null)
            {
                var delivered = sent == count
                    ? reply
                    : new ChatGptClient.ChatReply(string.Concat(chunks.Take(sent)), []);
                lock (entry.WriteLock)
                {
                    entry.Runtime.Commit(turn, delivered);
                    ChatGptSessionStore.Rebind(entry, messageId(last));
                }
            }
        }
    }

    private static async Task DownloadMediaAsync(
        IMessage message, ChatInputBudget budget, List<ChatGptClient.InputFile> files, VideoTurn videos, bool isQuoted)
    {
        foreach (var item in message.Attachments)
        {
            if (!videos.Register(message.Id, item, isQuoted))
            {
                await DownloadAsync(item.Url, item.Filename, item.ContentType, item.Size, item);
            }
        }

        foreach (var video in message.Embeds.Select(embed => embed.Video?.Url).OfType<string>().Distinct())
        {
            if (!message.Attachments.Any(item => item.Url == video))
            {
                files.Add(new(DiscordLimits.FileNameFromUrl(video, "video"), [], "video/*", isQuoted));
            }
        }

        var images = CollectEmbedImageUrls(message.Embeds, message.Attachments.Select(item => item.Url));
        foreach (var url in images.Where(SocialMediaHttp.IsSafeUrl))
        {
            await DownloadAsync(url, DiscordLimits.FileNameFromUrl(url, "image.png"), null, null);
        }

        async Task DownloadAsync(string url, string name, string? mime, long? size, IAttachment? attachment = null)
        {
            var file = new ChatGptClient.InputFile(name, [], mime, isQuoted);
            if (ChatGptClient.IsVideo(file))
            {
                files.Add(file);
                return;
            }

            var image = size == null || ChatGptClient.ResolveImageMime(file) != null;
            var available = budget.Available(image);
            if (available <= 0 || size > available)
            {
                files.Add(file with { Omission = "size limit" });
                return;
            }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(AttachmentDownloadTimeoutSeconds));
                using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(available, timeout.Token);
                var content = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                if (attachment != null && VideoTurn.IsAnimation(content) && videos.Register(message.Id, attachment, isQuoted, content))
                {
                    return;
                }

                file = file with { Content = content, MimeType = mime ?? response.Content.Headers.ContentType?.MediaType };
                if (budget.TryAdd(content.Length, ChatGptClient.ResolveImageMime(file) != null))
                {
                    files.Add(file);
                }
                else
                {
                    files.Add(file with { Content = [], Omission = "size limit" });
                }
            }
            catch (Exception ex)
            {
                BotLogger.Warning("ChatGPT: не удалось скачать вложение: {ErrorType}", ex.GetType().Name);
                files.Add(file with { Omission = "download failed" });
            }
        }
    }

    internal static List<string> CollectEmbedImageUrls(IEnumerable<IEmbed> embeds, IEnumerable<string> attachmentUrls)
    {
        var urls = new List<string>();
        var seen = attachmentUrls.ToHashSet(StringComparer.Ordinal);

        foreach (var embed in embeds)
        {
            var url = embed.Image?.Url ?? embed.Thumbnail?.Url;
            if (url != null && seen.Add(url))
            {
                var proxy = embed.Image?.ProxyUrl ?? (embed.Image == null ? embed.Thumbnail?.ProxyUrl : null);
                urls.Add(PreferStaticImage(proxy ?? url));
            }
        }

        return urls;
    }

    private static string PreferStaticImage(string url)
    {
        if (!url.Contains("media.discordapp.net", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        return url.Contains('?') ? url + "&format=png" : url + "?format=png";
    }

    internal static string StripBotMention(string content, ulong botId)
    {
        return BotMentionRegex().Replace(content, match =>
            match.Groups[1].Value == botId.ToString() ? string.Empty : match.Value).Trim();
    }

    internal static async Task<IMessage?> FetchMessageAsync(ISocketMessageChannel channel, ulong messageId, RequestOptions? options = null)
    {
        try
        {
            return await channel.GetMessageAsync(messageId, options: options);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("ChatGPT: не удалось получить сообщение {MessageId}: {Message}", messageId, ex.Message);
            return null;
        }
    }

    private static async Task<IUserMessage?> ReplyAsync(ISocketMessageChannel channel, ulong referenceMessageId, Embed embed)
    {
        try
        {
            return await channel.SendMessageAsync(
                embed: embed,
                allowedMentions: AllowedMentions.None,
                messageReference: new MessageReference(referenceMessageId, failIfNotExists: false));
        }
        catch (Exception ex)
        {
            BotLogger.Error("ChatGPT: не удалось отправить ответ: {Message}", ex.Message);
            return null;
        }
    }

    private static MessageReference BuildReference(ulong referenceMessageId) =>
        new(referenceMessageId, failIfNotExists: false);

    private static string BuildImageFileName(string mime, int index)
    {
        var extension = mime switch
        {
            "image/jpeg" => "jpg",
            "image/webp" => "webp",
            "image/gif" => "gif",
            _ => "png"
        };

        return index == 0 ? $"gpt-image.{extension}" : $"gpt-image-{index + 1}.{extension}";
    }

    [GeneratedRegex(@"<@!?(\d+)>")]
    private static partial Regex BotMentionRegex();
}
