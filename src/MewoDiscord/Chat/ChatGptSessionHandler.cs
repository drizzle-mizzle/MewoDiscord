using MewoDiscord.Chat.Audit;
using System.Text.RegularExpressions;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Actions;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;

namespace MewoDiscord.Chat;

public static partial class ChatGptSessionHandler
{
    private const ulong FallbackUploadLimit = 10 * 1024 * 1024;
    private const int MaxAttachments = 10;

    internal record TurnRequest(
        ulong RequesterId,
        string Text,
        IReadOnlyList<ChatGptClient.InputFile> Files,
        ChatGptClient.ChatContext Context,
        IReadOnlyDictionary<string, ulong> Mentionable,
        VideoTurn? Videos = null, ChannelHistory? History = null, ReferenceImages? References = null, bool EditingImage = false,
        bool BareMention = false, Func<string?, Task<Func<Task<bool>>?>>? PrepareConversion = null);

    public static async Task<bool> TryHandleAsync(SocketUserMessage message, DiscordSocketRestClient rest)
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
                StartMediaTurn(message, media, rest);
                return true;
            }

            var anchored = ChatGptSessionStore.FindInChannel(guild.Id, message.Channel.Id, referencedId.Value);

            if (anchored != null)
            {
                QueueTurn(message, rest, anchored, quoted: null, replyToAssistant: true);
                return true;
            }
        }

        var mentioned = message.MentionedUsers.Any(u => u.Id == botId);
        var repliesToBot = message.ReferencedMessage?.Author.Id == botId;
        var repeat = referencedId != null && message.Attachments.Count == 0 && ReportRetry.IsRepeat(message.Content, botId);
        var entry = ChatGptSessionStore.FindLastActive(message.Channel.Id);
        if (!mentioned && !repliesToBot && (!repeat || entry?.GuildId != guild.Id))
        {
            if (AppConfig.ChatGptSettings.AutoContinue && entry?.GuildId == guild.Id && entry.Conversation is { } window &&
                window.TryCandidate(message.Id, message.Author.Id, message.Timestamp, message.Content,
                    referencedId != null || message.MentionedUsers.Count > 0 || message.MentionedRoleIds.Count > 0 ||
                    message.MentionedEveryone || message.Attachments.Count > 0))
            {
                QueueTurn(message, rest, entry, null, candidate: window);
            }

            return false;
        }

        IMessage? quoted = null;
        ReportRetry? retry = null;
        CallerRequest? replay = null;

        if (referencedId != null)
        {
            quoted = (IMessage?)message.ReferencedMessage ?? message.Channel.GetCachedMessage(referencedId.Value);

            // Превью ссылки может появиться в Discord уже после события сообщения.
            if (repeat || entry != null && referencedId.Value <= entry.StartMessageId)
            {
                quoted = await FetchFreshAsync(rest, message.Channel.Id, referencedId.Value);
            }
            else if (quoted == null || (!repeat && quoted.Attachments.Count == 0 && quoted.Embeds.Count == 0 && quoted.Components.Count == 0))
            {
                quoted = await FetchFreshAsync(rest, message.Channel.Id, referencedId.Value) ?? quoted;
            }

            if (quoted?.Id == referencedId.Value && quoted.Id < message.Id && message.Attachments.Count == 0 &&
                quoted is not IUserMessage { ForwardedMessages.Count: > 0 } && message.ForwardedMessages.Count == 0)
            {
                replay = TurnContext.ReplayOf(message.Author.Id, message.Channel.Id, quoted.Author.Id, quoted.Channel.Id,
                    quoted.Id, botId, repeat, quoted.Content);
                retry = ReportRetry.FromQuote(message.Author.Id, message.Channel.Id, botId, mentioned, repeat,
                    quoted.Author.Id, quoted.Channel.Id, quoted.Content, quoted.Timestamp);
            }

            if (!mentioned && quoted?.Author.Id != botId && retry == null && replay == null)
            {
                return false;
            }

            // Ответы на старые сообщения сессии не создают новую ветку.
            if (quoted?.Author.Id == botId
                && ChatGptSessionStore.IsKnownMessage(message.Channel.Id, referencedId.Value))
            {
                BotLogger.Information("ChatGPT: ответ на старое сообщение {MessageId} проигнорирован", referencedId.Value);
                return true;
            }
        }

        if (replay == null && retry?.Repeat != true && await CustomAiActionHandler.TryHandleAsync(message, botId, quoted, rest))
        {
            return true;
        }

        if ((mentioned || repeat) && entry?.GuildId == guild.Id)
        {
            QueueTurn(message, rest, entry, quoted, retry: retry, replay: replay);
            return true;
        }

        return false;
    }

    private static void StartMediaTurn(SocketUserMessage message, MediaSession session, DiscordSocketRestClient rest)
    {
        BackgroundTasks.Run(async () =>
        {
            try
            {
                await ConvertMedia.ContinueAsync(message, session, rest);
            }
            catch (Exception ex)
            {
                BotLogger.ReportFailure(FailureKind.Action, "Ошибка обработки медиа в сообщении {Id} ({ErrorType})", message.Id, ex.GetType().Name);
                await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(BotMessages.MediaFailed()));
            }
        });
    }

    private static void QueueTurn(SocketUserMessage message, DiscordSocketRestClient rest, ChatGptSessionStore.SessionEntry entry,
        IMessage? quoted, bool replyToAssistant = false, ConversationWindow? candidate = null, ReportRetry? retry = null, CallerRequest? replay = null)
    {
        if (candidate == null)
        {
            entry.Conversation = null;
        }

        BackgroundTasks.Run(async token =>
        {
            try
            {
                await ProcessTurnAsync(message, rest, entry, quoted, replyToAssistant, candidate, retry, replay, token);
            }
            catch (Exception ex)
            {
                BotLogger.ReportFailure(FailureKind.Chat, "Ошибка ответа ChatGPT на сообщение {Id} ({ErrorType})", message.Id, ex.GetType().Name);
                if (candidate == null)
                {
                    await ReplyAsync(message.Channel, message.Id, BotEmbeds.Error(BotMessages.ChatGptInterrupted()));
                }
            }
        });
    }

    private static async Task ProcessTurnAsync(SocketUserMessage message, DiscordSocketRestClient rest, ChatGptSessionStore.SessionEntry entry,
        IMessage? quoted, bool replyToAssistant, ConversationWindow? candidate, ReportRetry? retry, CallerRequest? replay, CancellationToken token)
    {
        var guild = (message.Channel as SocketGuildChannel)?.Guild;
        ChannelHistory? history = null;
        using var job = new ReportJob();
        if (candidate != null)
        {
            if (guild == null || entry.Conversation != candidate)
            {
                return;
            }

            history = await ChannelHistory.CreateAsync(message, guild, rest, entry, null, job.Token, route: TurnRoute.Continuation);
            if (history == null || history.PreviousSearch == null &&
                !await candidate.ConfirmAsync(message.Author.Id, message.Content, ConversationWindow.ClassifyAsync, token))
            {
                return;
            }
        }

        await entry.Lock.WaitAsync(token);

        try
        {
            if (candidate != null && (entry.Conversation != candidate || entry.LastMessageId != candidate.Anchor ||
                ChatGptSessionStore.FindLastActive(message.Channel.Id) != entry || history?.CheckLocalAccess?.Invoke() != true))
            {
                return;
            }

            entry.Conversation = null;
            var current = ChatMessageContent.Read(message);
            var bareMention = guild != null && IsBareMention(message.Content, guild.CurrentUser.Id, message.Reference?.MessageId.IsSpecified == true,
                message.Attachments.Count > 0 || message.Embeds.Count > 0 || message.Components.Count > 0 ||
                message.Stickers.Count > 0 || message.Poll != null);
            var text = DiscordMentions.Humanize(current.Text, message, guild);
            List<ChatGptClient.InputFile> files = [];
            var budget = new ChatInputBudget();
            using var typing = message.Channel.EnterTypingState();
            history ??= guild == null ? null : await ChannelHistory.CreateAsync(message, guild, rest, entry, retry, job.Token,
                route: bareMention ? TurnRoute.Mention : replyToAssistant || quoted != null ? TurnRoute.Reply : TurnRoute.Direct, replay: replay);
            if (bareMention && history?.Caller is { MentionId: not null } caller)
            {
                text = DiscordMentions.Humanize(caller.Original, guild);
            }

            if (replay != null && history == null)
            {
                return;
            }

            var selection = history?.Directory?.Selection ?? (guild == null ? ChannelSelection.Local :
                ChannelSelection.Parse(retry?.Original.Question ?? message.Content, guild.TextChannels.Select(c => new ReportChannel(c.Id, c.Name)), message.Channel.Id));
            job.Audit = AuditTrail.Current?.Begin(message.Id, entry.GuildId, entry.ChannelId, message.Author.Id,
                selection.Scope, history?.PreviousSearch != null);
            history?.Audit = job.Audit;

            var route = history?.Reports?.Route;
            if (selection.Explicit)
            {
                job.Audit?.Record(AuditStage.AccessChecked, route switch
                {
                    AccessRoute.Direct => AuditCode.Direct,
                    AccessRoute.Preview => AuditCode.PreviewRequired,
                    AccessRoute.Unavailable => AuditCode.AccessDenied,
                    _ => AuditCode.VerifyFailed
                });
            }

            if (guild != null && history?.Reports is { PreviewOnly: false, Explicit: true } sources &&
                route is AccessRoute.Preview or AccessRoute.Unavailable)
            {
                await PublicationButton.OfferAsync(message, rest, entry, retry, history, sources);
                return;
            }

            if (quoted != null && guild != null && (quoted.Channel.Id != message.Channel.Id ||
                history == null && quoted.Id <= entry.StartMessageId ||
                history != null && !selection.Explicit && !history.RegisterQuote(ChannelMessage.Read(quoted, guild, CallerRequest.IsOriginal(quoted, message.Author.Id)))))
            {
                quoted = null;
            }

            var followUp = (!bareMention || history?.Turn?.HasRequest == true) && quoted == null && message.Attachments.Count == 0;
            history?.BindImageFollowUp(entry.Runtime.History, entry.LastMessageId, followUp);
            if (followUp)
            {
                history?.BindReportFollowUp(entry.Runtime.History.LastOrDefault(), entry.LastMessageId);
            }

            if (history == null && (retry?.Repeat == true || ChannelReports.IsDirectSummary(message.Content) ||
                selection.Explicit))
            {
                var reason = AppConfig.ChatGptSettings.ChannelHistoryLimit == 0
                    ? BotMessages.ReportDisabled() : BotMessages.ReportHistoryUnavailable();
                job.Audit?.Finish(AuditStage.Blocked, AuditCode.Unavailable);
                entry.Runtime.Memory.Record(message.Timestamp, selection.Explicit ? "summarize_channels" : "summarize_period", "error",
                    AppConfig.ChatGptSettings.ChannelHistoryLimit == 0 ? "history_disabled" : "history_unavailable",
                    owner: selection.Explicit ? message.Author.Id : null, operationId: job.Audit?.Id);
                await ReportNoticeAsync(message.Channel, message.Id, entry, $"[{DiscordMentions.DisplayNameOf(message.Author)}] {text}", reason);
                return;
            }

            if (history?.Reports is { PreviewOnly: true } or { Explicit: true, Ready: false })
            {
                var preview = BuildRequest(message, guild, null, replyToAssistant, current.Posts, text, files);
                await RunTurnAsync(message.Channel, message.Id, entry, preview with { History = history }, job);
                return;
            }

            var resolver = new ChatMediaResolver(async id =>
            {
                var fresh = await FetchFreshAsync(rest, message.Channel.Id, id);
                return fresh == null ? null : ChatMedia.Read(fresh);
            });
            var videos = new VideoTurn(resolver, followUp && !selection.Explicit ? history?.PreviousVideo(entry.Runtime.Videos) : null);
            var reader = new ChatMediaReader(resolver, videos, files, budget);
            await using (LoadingReaction.ForRequest(message))
            {
                await reader.ReadAsync(ChatMedia.Read(message), quoted: false);

                if (quoted != null)
                {
                    await reader.ReadAsync(ChatMedia.Read(quoted), quoted: true, alreadyFresh: quoted is RestUserMessage);
                }

                // Часы в сводке канала не относятся к предыдущему видео.
                var videoQuery = history?.CanReadPeriod == true && ChannelReports.WantsSummary(text) ? "" : text;
                await videos.PrepareAsync(videoQuery, files, budget);
            }

            if (text.Length == 0 && files.Count == 0 && current.Posts.Count == 0 && videos.Summary.Length == 0)
            {
                await ReplyAsync(message.Channel, message.Id, BotEmbeds.Warning(BotMessages.ChatGptEmptyPrompt()));
                return;
            }

            if (!selection.Explicit)
            {
                BotLogger.LogAi(BotLogger.ChatGptThreadKey, "Сообщение в сессии {Id} от {User}", entry.Id, message.Author.Username);
            }

            var request = BuildRequest(message, guild, quoted, replyToAssistant, current.Posts, text, files);
            if (history != null)
            {
                var ids = $"[message {message.Id}] [{history.Clock!.Timestamp}]" + (quoted == null ? "" : $" [quotes message {quoted.Id} at {history.Clock.Format(quoted.Timestamp)} in channel {quoted.Channel.Id}, user {quoted.Author.Id}, link: {history.LinkPrefix}{quoted.Channel.Id}/{quoted.Id}]");
                request = request with { Text = ids + "\n" + request.Text };
            }

            var sent = await RunTurnAsync(message.Channel, message.Id, entry, request with
            {
                Videos = videos,
                History = history,
                BareMention = bareMention,
                PrepareConversion = replay == null && retry?.Repeat != true ? PrepareConversionAsync : null,
                References = ReferenceImages.ForMessage(message, quoted?.Author, history)
            }, job);

            async Task<Func<Task<bool>>?> PrepareConversionAsync(string? source)
            {
                bool Allowed() => !job.Token.IsCancellationRequested && history?.CanUseSources != false &&
                    history?.Reports?.Explicit != true;

                if (!Allowed())
                {
                    return null;
                }

                var instruction = history?.Caller is { MentionId: not null } caller ? caller.Original : message.Content;
                if (string.IsNullOrWhiteSpace(StripBotMention(instruction, guild?.CurrentUser.Id ?? 0)))
                {
                    return null;
                }

                ChatMedia? media;
                if (source is null or "current")
                {
                    media = ConversionSource.Read(message);
                    if (source == null && !ConversionSource.HasSource(media))
                    {
                        media = quoted == null ? null : ConversionSource.Read(quoted);
                    }
                }
                else
                {
                    var reply = message.Reference?.MessageId.IsSpecified == true ? message.Reference.MessageId.Value : 0;
                    var target = source == "reply" ? reply : ulong.TryParse(source, out var id) ? id : 0;
                    if (target == 0 || target != reply && history?.CanConvertMessage(target) != true)
                    {
                        return null;
                    }

                    var holder = await FetchFreshAsync(rest, message.Channel.Id, target);
                    media = holder?.Id == target && holder.Channel.Id == message.Channel.Id ? ConversionSource.Read(holder) : null;
                }

                return media == null || !ConversionSource.HasSource(media) || !Allowed() ? null :
                    () => ConvertMedia.ExecuteAsync(message, instruction, media, rest, allowed: Allowed, allowCreative: false);
            }

            if (AppConfig.ChatGptSettings.AutoContinue && history != null && sent?.Content is { Length: > 0 } answer)
            {
                if (history.Members?.Used == true)
                {
                    entry.Conversation = new(sent.Id, message.Author.Id, sent.Timestamp, "[member operation]");
                }
                else if (entry.Runtime.History is [.., { Trace.Channels.Length: 0 }])
                {
                    entry.Conversation = new(sent.Id, message.Author.Id, sent.Timestamp, answer);
                }
                else if (history.LastSearch != null)
                {
                    entry.Conversation = new(sent.Id, message.Author.Id, sent.Timestamp, "[message search completed]");
                }
            }

            if (sent != null && history != null)
            {
                if (history.LastSearch is { } search)
                {
                    entry.LastSearch = search with
                    {
                        Dependencies = [.. (history.Directory?.Exposed ?? [])
                        .Concat(entry.Runtime.History.LastOrDefault()?.Trace?.Channels ?? []).Distinct()]
                    };
                }
            }
        }
        finally
        {
            if (job.Audit is { Pending: false } operation)
            {
                operation.Finish(operation.Sent > 0 ? AuditStage.PartialDelivery : AuditStage.Failed,
                    operation.Sent > 0 ? AuditCode.PartialDelivery : AuditCode.Failed);
            }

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

        return new TurnRequest(message.Author.Id, text, files, context, mentionable);
    }

    // Блокировку сессии удерживает вызывающий до завершения отправки.
    internal static async Task<IUserMessage?> RunTurnAsync(
        ISocketMessageChannel channel,
        ulong referenceMessageId,
        ChatGptSessionStore.SessionEntry entry,
        TurnRequest request, ReportJob? report = null)
    {
        var text = string.IsNullOrEmpty(request.Videos?.Summary) ? request.Text : request.Videos.Summary + "\n" + request.Text;
        var turn = ChatGptClient.PrepareUserTurn(text, request.Files, request.Context);
        if (request.BareMention && request.History?.Turn?.HasRequest != true || request.Videos?.Summary.Length > 0)
        {
            turn = turn with { AllowCarryImage = false };
        }

        using var owned = report == null ? new ReportJob() : null;
        var job = report ?? owned!;
        await using var progress = new ChatProgress(channel, referenceMessageId, request.RequesterId,
            request.History?.Clock, job, request.EditingImage);
        var tools = new ChatTools(request.Videos, request.History, SnowflakeUtils.FromSnowflake(referenceMessageId), job,
            entry.Runtime.Memory, request.References)
        {
            ImageStarted = progress.ImageStarted,
            BareMention = request.BareMention,
            PrepareConversion = request.PrepareConversion,
            Context = request.History?.Turn ?? new TurnContext(entry.GuildId, channel.Id, entry.Id, request.RequesterId,
                referenceMessageId, null, request.BareMention ? TurnRoute.Mention : TurnRoute.Direct,
                new(referenceMessageId, "", 0, entry.LastMessageId))
            { AuthorCanInstruct = false }
        };
        tools.RecordMedia();
        var reports = request.History?.Reports;
        Task<IUserMessage?> NoticeAsync(string reason) =>
            ReportNoticeAsync(channel, referenceMessageId, entry, ChatGptClient.PrepareUserTurn(request.Text, null,
                new(AuthorName: request.Context.AuthorName)).Text, reason);

        string FailureText(ChatGptClient.ChatReply failed, string stage)
        {
            var reason = failed.Unauthorized ? "нет авторизации" : failed.Failure?.Reason ?? "пустой ответ";
            BotLogger.ReportFailure(FailureKind.Chat, "ChatGPT не ответил на сообщение {Id} ({Stage}, {Reason})",
                referenceMessageId, stage, reason);
            return failed.Unauthorized ? BotMessages.ChatGptNotAuthorized() : failed.Failure?.Code switch
            {
                "proxy_connection" => BotMessages.ChatGptConnectionFailed(),
                "proxy_timeout" => BotMessages.ChatGptTimeout(),
                _ => job.Started ? BotMessages.ReportDigestFailed() : BotMessages.ChatGptRequestFailed()
            };
        }

        if (reports is { Explicit: true, Ready: false })
        {
            var issue = reports.Permissions?.Failure ?? MemberStatus.Incomplete;
            var code = Enum.Parse<AuditCode>(issue.ToString());
            tools.RecordNotice(AuditEvent.Name(code), issue != MemberStatus.IntentDisabled);
            BotLogger.Warning("Чат: проверка аудитории {OperationId} остановлена ({Reason})", job.Audit?.Id ?? "-", issue);
            job.Audit?.Finish(AuditStage.Blocked, code);
            return await NoticeAsync(issue switch
            {
                MemberStatus.IntentDisabled => BotMessages.ChatGptMembersDisabled(),
                MemberStatus.ProbeFailed => BotMessages.ChatGptMembersProbeFailed(),
                MemberStatus.Incomplete or MemberStatus.Disconnected => BotMessages.ChatGptMembersUnavailable(),
                _ => BotMessages.ChatGptAccessUnavailable()
            });
        }

        if (reports?.SummaryBlocked == true)
        {
            job.Audit?.Finish(AuditStage.Blocked, AuditCode.AccessDenied);
            tools.RecordNotice("access_denied");
            return await NoticeAsync(BotMessages.ChatGptChannelRestricted());
        }

        if (reports is { Explicit: true, PreviewOnly: false, Permissions: { } access } &&
            (reports.Route != AccessRoute.Direct || !access.CanPost(false) || !await VerifySelectionAsync(request.History!, reports)))
        {
            job.Audit?.Finish(AuditStage.Blocked, AuditCode.AccessChanged);
            return await NoticeAsync(BotMessages.ChatGptChangedAccess());
        }

        if (request.History is { CanReadPeriod: false, FollowUp: null, Turn.PeriodSource: null } history && ChannelReports.IsDirectSummary(history.Query))
        {
            job.Audit?.Finish(AuditStage.Blocked, AuditCode.InvalidArguments);
            tools.RecordNotice("period_required");
            return await NoticeAsync(BotMessages.ReportPeriodNeeded());
        }

        ChatGptClient.ChatReply reply;
        if (reports?.PreviewOnly == true)
        {
            reply = new(PreviewChannels(reports), []);
            tools.RecordPreview(reports.Exposed.Count);
        }
        else if (request.History?.AmbiguousSearch == true)
        {
            reply = new(BotMessages.SearchWhich(), []);
        }
        else if (request.History?.Members is { } member && member.TryConfirm())
        {
            member.Work.Track(entry.Runtime.Memory, SnowflakeUtils.FromSnowflake(referenceMessageId), job.Audit?.Id);
            reply = new("", []);
        }
        else
        {
            reply = await ChatGptClient.RequestAsync(entry.Runtime, turn, request.Context.BotName, tools);
        }

        reports = tools.Reports;
        await progress.StopAsync();
        if (job.Token.IsCancellationRequested)
        {
            request.History?.Members?.Work.Record(Records.NoteReceipt.Failed("cancelled"));
            job.Audit?.Finish(job.Cancelled ? AuditStage.Cancelled : AuditStage.Failed, job.Cancelled ? AuditCode.Cancelled : AuditCode.Timeout);
            if (!job.Started && job.Cancelled)
            {
                if (await progress.ReplaceAsync(BotMessages.ReportCancelled(), AllowedMentions.None) == null)
                {
                    await ReplyAsync(channel, referenceMessageId, BotEmbeds.Info(BotMessages.ReportCancelled()));
                }

                return null;
            }

            var noticeText = job.Cancelled ? BotMessages.ReportCancelled() : BotMessages.ReportTimeout();
            return await NoticeAsync(noticeText);
        }

        if (!job.CanDeliver || !tools.CanDeliver ||
            request.History is { VerifyChannels: { } verify, Directory.Exposed.Count: > 0 } source &&
            !await verify([.. source.Directory.Exposed], true))
        {
            request.History?.Members?.Work.Record(Records.NoteReceipt.Failed("access_changed"));
            tools.RecordNotice("access_changed");
            job.Audit?.Finish(AuditStage.Blocked, AuditCode.AccessChanged);
            return await NoticeAsync(BotMessages.ChatGptChangedAccess());
        }

        if (tools.PendingConversion is { } convert)
        {
            await progress.DisposeAsync();
            var fileDelivered = await convert();
            job.Audit?.Finish(fileDelivered ? AuditStage.Completed : AuditStage.Failed,
                fileDelivered ? AuditCode.Ok : AuditCode.Failed);
            return null;
        }

        if (job.Channels == 0 && (job.Started || job.AccessDenied))
        {
            job.Audit?.Finish(AuditStage.Failed, job.AccessDenied ? AuditCode.AccessDenied :
                job.Read == 0 ? AuditCode.ReadFailed : AuditCode.DigestFailed);
            return await NoticeAsync(job.AccessDenied ? BotMessages.ChatGptChannelRestricted()
                : job.ProcessingFailed ? BotMessages.ReportProcessingFailed()
                : job.Read == 0 ? BotMessages.ReportReadFailed()
                : job.DigestFailure is { } failure ? FailureText(failure, "промежуточная сводка") : BotMessages.ReportDigestFailed());
        }

        if (request.History?.Members is { Draft: not null } writer)
        {
            var receipt = await writer.FinishAsync(job.Token);
            job.Audit?.Record(AuditStage.NoteCompleted, receipt.Status switch
            {
                "saved" => AuditCode.Saved,
                "awaiting_confirmation" => AuditCode.AwaitingConfirmation,
                _ => AuditCode.Failed
            }, "add_member_note");
            if (receipt.Message == null)
            {
                job.Audit?.Finish(AuditStage.Completed);
                return null;
            }

            reply = new ChatGptClient.ChatReply(receipt.Message, []);
        }
        else if (request.History?.Members is { WantsNote: true } notes &&
            !job.Started && !reply.Unauthorized && reply.Failure == null)
        {
            if (!tools.NoteAttempted)
            {
                tools.MissingNote();
            }

            reply = new(!notes.WriterAllowed ? BotMessages.NoteWriterDenied() :
                !request.History.MemberCandidates().Any() ? BotMessages.NoteMissingMember() :
                notes.MissingText ? BotMessages.NoteMissingText() :
                tools.NoteAttempted ? BotMessages.NoteFailed() : BotMessages.NoteNotAttempted(), []);
        }
        else if (tools.EmptyReport)
        {
            reply = new ChatGptClient.ChatReply(BotMessages.ReportEmpty(), []);
        }

        if (request.History?.Members?.Draft == null)
        {
            reply = tools.ResolveImageLinks(reply);
        }

        turn = tools.Remember(tools.IncludeResults(turn), referenceMessageId, request.Text, request.Context,
            reply.Images.Any(image => image.ReferenceId == null)) with
        { VideoUpdate = reports?.Explicit == true || request.Videos?.Summary.Length is not > 0 ? null : request.Videos.CurrentWithOwner(request.RequesterId, tools.SourceChannels, SnowflakeUtils.FromSnowflake(referenceMessageId)) };

        if (request.History?.Members is { Used: true } or { WantsNote: true })
        {
            turn = turn with { Transient = true };
        }

        if (job.Started)
        {
            reply = reply with { Text = ReportLayout.Sections(reply.Text, job.Total.Months) };
        }

        var visible = request.History?.Members?.Draft == null ? VisibleText(reply.Text) : reply.Text;
        if (visible.Length == 0 && reply.Images.Count == 0)
        {
            job.Audit?.Finish(AuditStage.Failed, AuditCode.ModelUnavailable);
            tools.RecordResponseFailure(reply);
            var error = FailureText(reply, job.Started ? "итоговая сводка" : "ответ");

            if (job.Started)
            {
                return await NoticeAsync(error);
            }

            ChatGptSessionStore.SaveMemory(entry);
            await ReplyAsync(channel, referenceMessageId, BotEmbeds.Error(error));
            return null;
        }

        var footer = Coverage(request.History, job, reports);
        visible += footer;
        reply = reply with { Text = reply.Text + footer };

        var (replyText, mentioned) = request.History?.Members?.Draft != null ?
            (visible, Array.Empty<ulong>()) : DiscordMentions.Restore(visible, request.Mentionable);

        var allowedMentions = new AllowedMentions
        {
            UserIds = [.. mentioned],
            MentionRepliedUser = false
        };

        var uploadLimit = DiscordLimits.UploadLimit(channel, FallbackUploadLimit);
        var images = new List<ChatGptClient.GeneratedImage>();
        var warnings = new List<string>();

        foreach (var image in reply.Images)
        {
            if (images.Count == MaxAttachments)
            {
                warnings.Add(BotMessages.ChatGptAttachmentLimit(MaxAttachments));
                break;
            }

            if ((ulong)image.Content.Length <= uploadLimit)
            {
                images.Add(image);
            }
            else
            {
                warnings.Add(BotMessages.ChatGptImageTooBig(DiscordLimits.FormatSize(image.Content.Length)));
            }
        }

        var notice = warnings.Count > 0 ? BotEmbeds.Warning(string.Join('\n', warnings)) : null;
        var chunks = job.Started ? ReportLayout.Split(replyText) : BotLogger.SplitMessage(replyText);
        string? caption = null;
        if (chunks.Count == 1 && images.Any(image => image.ReferenceId != null))
        {
            caption = chunks[0];
            chunks.Clear();
        }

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
            if (!job.CanDeliver || !tools.CanDeliver)
            {
                throw new InvalidOperationException();
            }

            var reference = index == 0 ? BuildReference(referenceMessageId) : null;
            if (index < chunks.Count)
            {
                if (index == 0 && notice == null && await progress.ReplaceAsync(chunks[index], allowedMentions) is { } replaced)
                {
                    return replaced;
                }

                return await channel.SendMessageAsync(
                    chunks[index],
                    embed: images.Count == 0 && index == chunks.Count - 1 ? notice : null,
                    allowedMentions: allowedMentions,
                    messageReference: reference);
            }

            var attachments = images.Select((image, i) =>
                new FileAttachment(new MemoryStream(image.Content), BuildImageFileName(image, i))).ToList();

            try
            {
                return await channel.SendFilesAsync(attachments, text: caption, embed: notice,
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

        job.Audit?.Record(AuditStage.PublicationStarted, count: chunks.Count + (images.Count == 0 ? 0 : 1), images: images.Count);
        var delivered = await DeliverAsync(entry, turn, reply with { Images = images }, chunks, async index =>
        {
            IUserMessage part;
            try
            {
                part = await SendAsync(index);
            }
            catch
            {
                if (request.History?.Members is { Draft: not null } writerOnFailure)
                {
                    writerOnFailure.Work.Delivery(index > 0 ? "partial_delivery" : "delivery_unknown");
                    ChatGptSessionStore.SaveMemory(entry);
                }

                if (index > 0)
                {
                    job.Audit?.Finish(AuditStage.PartialDelivery, AuditCode.PartialDelivery);
                }
                else if (!job.CanDeliver || !tools.CanDeliver)
                {
                    job.Audit?.Finish(AuditStage.Blocked, AuditCode.AccessChanged);
                }
                else
                {
                    job.Audit?.Finish(AuditStage.DeliveryUnknown, AuditCode.DeliveryUnknown);
                }

                throw;
            }

            request.History?.Members?.Work.Delivery("delivered");
            job.Audit?.Record(AuditStage.PartDelivered, delivered: part.Id, images: index == chunks.Count ? images.Count : 0);
            return part;
        }, sent => sent.Id);
        job.Audit?.Finish(AuditStage.Completed);
        if (delivered != null && request.History is { Clock: { } clock, CheckLocalAccess: { } local })
        {
            var dependencies = tools.SourceChannels;
            request.History.Members?.Remember(delivered.Id, dependencies);
            request.History.RememberSearch(dependencies);
            MemoryCompactor.Schedule(entry, clock, local, request.History.Directory?.Permissions);
        }

        return delivered;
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
                    var deliveredId = messageId(last);
                    entry.Runtime.Commit(turn, delivered, deliveredId);
                    ChatGptSessionStore.Rebind(entry, deliveredId);
                }
            }
        }
    }

    internal static async Task<IMessage?> FetchFreshAsync(DiscordSocketRestClient rest, ulong channelId, ulong messageId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var options = new RequestOptions { CancelToken = timeout.Token, RetryMode = RetryMode.AlwaysFail };
            if (await rest.GetChannelAsync(channelId, options) is IRestMessageChannel channel)
            {
                return await channel.GetMessageAsync(messageId, options);
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: сообщение {MessageId} недоступно через REST ({ErrorType})", messageId, ex.GetType().Name);
        }

        return null;
    }

    internal static bool IsBareMention(string content, ulong botId, bool reply, bool hasContent) =>
        !reply && !hasContent && !string.IsNullOrWhiteSpace(content) && StripBotMention(content, botId).Length == 0;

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

    private static async Task<IUserMessage?> ReportNoticeAsync(ISocketMessageChannel channel, ulong referenceId,
        ChatGptSessionStore.SessionEntry entry, string question, string reason)
    {
        var turn = new ChatGptClient.ChatTurn("user", question, [],
            Trace: new TurnTrace(SnowflakeUtils.FromSnowflake(referenceId), "notice", [referenceId], []));
        var reply = new ChatGptClient.ChatReply(reason, []);
        return await DeliverAsync(entry, turn, reply, [reason], _ => channel.SendMessageAsync(
            embed: BotEmbeds.Warning(reason), allowedMentions: AllowedMentions.None,
            messageReference: BuildReference(referenceId)), sent => sent.Id);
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
            BotLogger.ReportFailure(FailureKind.Delivery, "Не удалось отправить ответ ChatGPT на сообщение {Id} ({ErrorType})", referenceMessageId, ex.GetType().Name);
            return null;
        }
    }

    private static async Task<bool> VerifySelectionAsync(ChannelHistory history, ChannelReports reports)
    {
        var ids = reports.SearchTargets();
        return ids.Length > 0 && history.VerifyChannels != null && await history.VerifyChannels(ids, true);
    }

    internal static string Coverage(ChannelHistory? history, ReportJob job, ChannelReports? reports)
    {
        var notes = new List<string>();
        if (job.Started && history is { ReportStart: { } from, ReportEnd: { } to })
        {
            notes.Add(BotMessages.ReportCounts(ReportLayout.Timestamp(from), ReportLayout.Timestamp(to),
                job.Total.Count, job.Total.Authors.Count, job.Total.Files));
            if (job.Total.Partial)
            {
                notes.Add(BotMessages.ReportPartial(job.Total.Oldest is { } first ? ReportLayout.Timestamp(first) : "—"));
                if (job.Total.ReadInterrupted)
                {
                    notes.Add(BotMessages.ReportReadInterrupted());
                }
            }
            else if (reports?.Skipped is null or 0)
            {
                notes.Add(BotMessages.ReportComplete());
            }
        }
        else if (history?.PartialCoverage is { } oldest)
        {
            notes.Add(BotMessages.ChatGptPartialHistory(oldest));
        }

        if (reports is { Incomplete: > 0 } or { Skipped: > 0 } && (reports.Skipped > 0 || job.Channels != 1))
        {
            notes.Add(BotMessages.ChatGptIncompleteReport(reports.Incomplete.ToString(), reports.Skipped.ToString()));
        }

        return notes.Count == 0 ? "" : (job.Started ? "\n\n-# " : "\n\n") + string.Join(" ", notes);
    }

    internal static string PreviewChannels(ChannelReports reports)
    {
        var channels = reports.Preview();
        if (channels.Count == 0)
        {
            return BotMessages.ChatGptNoChannels();
        }

        var names = string.Join(", ", channels.Select(channel => $"<#{channel.Id}>"));
        var result = BotMessages.ChatGptChannelList(names);
        return channels.Count <= ChannelReports.MaxChannels ? result :
            result + "\n" + BotMessages.ChatGptReportLimits(ChannelReports.MaxChannels.ToString());
    }

    internal static string VisibleText(string text) => FileMarkerRegex().Replace(text, "").Trim();

    [GeneratedRegex(@"\[\[(?:file:\d{1,20}:\d{1,2}|tile:[A-Z]{2}\d{1,2})\]\]")]
    private static partial Regex FileMarkerRegex();

    private static MessageReference BuildReference(ulong referenceMessageId) =>
        new(referenceMessageId, failIfNotExists: false);

    internal static string BuildImageFileName(ChatGptClient.GeneratedImage image, int index)
    {
        var extension = image.MimeType switch
        {
            "image/jpeg" => "jpg",
            "image/webp" => "webp",
            "image/gif" => "gif",
            _ => "png"
        };

        var name = image.ReferenceId ?? (index == 0 ? "gpt-image" : $"gpt-image-{index + 1}");
        return $"{name}.{extension}";
    }

    [GeneratedRegex(@"<@!?(\d+)>")]
    private static partial Regex BotMentionRegex();
}
