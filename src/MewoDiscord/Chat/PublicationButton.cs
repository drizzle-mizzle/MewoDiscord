using MewoDiscord.Chat.Audit;
using Discord;
using Discord.Interactions;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using static MewoDiscord.Chat.ChatGptSessionHandler;
using Ticket = MewoDiscord.Chat.PublicationQueue<MewoDiscord.Chat.PublicationRequest>.Ticket;

namespace MewoDiscord.Chat;

internal sealed record PublicationRequest(SocketUserMessage Message, DiscordSocketRestClient Rest,
    ChatGptSessionStore.SessionEntry Entry, ReportRetry? Retry, ChannelSelection Selection, MessageSearch? Previous, TurnContext? Turn)
{
    internal async Task<bool> UnchangedAsync(CancellationToken token)
    {
        if (Turn == null || Turn.Session != Entry.Id || Turn.Channel != Message.Channel.Id ||
            Turn.Actor != Message.Author.Id || Turn.Trigger != Message.Id)
        {
            return false;
        }

        var options = ChannelHistory.HistoryOptions(token);
        if (await Rest.GetChannelAsync(Turn.Channel, options) is not RestGuildChannel channel ||
            channel.GuildId != Turn.Guild || channel.Id != Turn.Channel || channel is not IRestMessageChannel source)
        {
            return false;
        }

        async Task<bool> MatchesAsync(ulong id, string text, bool original = false)
        {
            var item = await source.GetMessageAsync(id, options);
            return item?.Id == id && item.Channel.Id == Turn.Channel && item.Author.Id == Turn.Actor && item.Content == text &&
                (!original || CallerRequest.IsOriginal(item, Turn.Actor));
        }

        var caller = Turn.Caller;
        return await MatchesAsync(caller.Id, caller.Original, caller.MentionId != null) &&
            (caller.MentionId == null || await MatchesAsync(Turn.Trigger, Message.Content, true)) &&
            (Turn.Replay == null || await MatchesAsync(Turn.Replay.Id, Turn.Replay.Original)) &&
            (Retry is not { Repeat: true } || Turn.Quote is { } quote && await MatchesAsync(quote, Retry.Original.Question));
    }
}

public class PublicationButton : InteractionModuleBase<SocketInteractionContext>
{
    private const string Prefix = "mewo-review";
    private static readonly PublicationQueue<PublicationRequest> _queue = new(TimeProvider.System);
    private static readonly Timer _cleanup = new(_ => _queue.Sweep(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

    internal static async Task OfferAsync(SocketUserMessage message, DiscordSocketRestClient rest,
        ChatGptSessionStore.SessionEntry entry, ReportRetry? retry, ChannelHistory history, ChannelReports reports)
    {
        var denied = reports.Route != AccessRoute.Preview;
        var id = new PublicationId(entry.GuildId, entry.ChannelId, message.Id, message.Author.Id, denied);
        var audit = history.Audit;
        var item = _queue.Offer(id, new(message, rest, entry, retry, reports.Selection, history.PreviousSearch, history.Turn),
            audit, () => EndReview(audit, entry, AuditStage.Expired, AuditCode.Expired));
        if (item == null)
        {
            audit?.Finish(AuditStage.Blocked, AuditCode.Busy);
            await message.Channel.SendMessageAsync(BotMessages.ReviewBusy(), allowedMentions: AllowedMentions.None);
            return;
        }

        try
        {
            var buttons = new ComponentBuilder().WithButton(denied ? BotMessages.ReviewAdmin() : BotMessages.ReviewOpen(),
                $"{Prefix}:open:{item.Key}", ButtonStyle.Secondary).Build();
            var sent = await message.Channel.SendMessageAsync(denied ? BotMessages.ReviewDenied() : BotMessages.ReviewOffer(),
                components: buttons, allowedMentions: AllowedMentions.None, messageReference: new MessageReference(message.Id));
            item.Message = sent.Id;
            if (audit != null)
            {
                audit.Pending = true;
                audit.Record(AuditStage.ReviewOffered, denied ? AuditCode.AccessDenied : AuditCode.PreviewRequired);
            }
        }
        catch
        {
            _queue.Close(item);
            throw;
        }
    }

    [ComponentInteraction(Prefix + ":*:*")]
    public async Task HandleAsync(string action, string key)
    {
        if (Context.Interaction is not SocketMessageComponent component || Context.Guild is not { } guild ||
            Context.User is not SocketGuildUser { IsBot: false } user)
        {
            await RespondAsync(BotMessages.ReviewUnavailable(), ephemeral: true);
            return;
        }

        // Отдельный приватный ответ. UpdateAsync изменил бы общедоступное сообщение с кнопкой.
        await component.DeferLoadingAsync(ephemeral: true);
        BackgroundTasks.Run(async token =>
        {
            var channel = component.Channel.Id;
            if (action == "open")
            {
                using var job = new ReportJob();
                var item = _queue.Begin(key, guild.Id, channel, component.Message.Id, user.Id,
                    user.Id == guild.OwnerId || user.GuildPermissions.Administrator, job);
                if (item != null)
                {
                    await PrepareAsync(component, guild, user, item, job, token);
                    return;
                }
            }
            else if (action is "cancel" or "publish" &&
                _queue.Claim(key, guild.Id, channel, component.Message.Id, user.Id, action == "cancel") is { } item)
            {
                if (action == "cancel")
                {
                    EndReview(item.Audit, item.Request.Entry, AuditStage.Cancelled, AuditCode.Cancelled);
                    await StatusAsync(component, BotMessages.ReviewCancelled());
                    return;
                }

                await PublishAsync(component, item, token);
                return;
            }

            await StatusAsync(component, BotMessages.ReviewUnavailable());
        });
    }

    private static Task<RestInteractionMessage> StatusAsync(SocketMessageComponent component, string text,
        MessageComponent? buttons = null) => component.ModifyOriginalResponseAsync(change =>
    {
        change.Content = text;
        change.AllowedMentions = AllowedMentions.None;
        change.Components = buttons ?? new ComponentBuilder().Build();
    });

    private static void EndReview(OperationContext? audit, ChatGptSessionStore.SessionEntry entry, AuditStage stage, AuditCode code)
    {
        if (audit?.Finish(stage, code) == true)
        {
            audit.TrackReview(entry.Runtime.Memory, stage, code);
        }
    }

    private static AuditCode Changed(Ticket item) =>
        ChatGptSessionStore.FindLastActive(item.Id.Channel) != item.Request.Entry ? AuditCode.SessionChanged :
        item.Access?.AudienceChanged == true ? AuditCode.AudienceChanged : AuditCode.AccessChanged;

    private static bool Current(Ticket item) =>
        ChatGptSessionStore.FindLastActive(item.Id.Channel) == item.Request.Entry &&
        (!item.Id.AdminOnly || item.Access?.ReviewerIsAdmin == true) &&
        item.Access?.Decide() is AccessRoute.Preview or AccessRoute.Direct;

    private static async Task PrepareAsync(SocketMessageComponent component, SocketGuild guild, SocketGuildUser user,
        Ticket item, ReportJob job, CancellationToken token)
    {
        var request = item.Request;
        var audit = job.Audit = item.Audit;
        audit?.Record(AuditStage.ReviewOpened, actor: user.Id);
        var failure = AuditCode.VerifyFailed;
        var ready = false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(ReportJob.TimeoutMinutes));
        using var registration = limit.Token.Register(job.Cancel);
        var reason = BotMessages.ReviewUnavailable();
        try
        {
            var history = await ChannelHistory.CreateAsync(request.Message, guild, request.Rest, request.Entry,
                request.Retry, job.Token, user, request.Selection, request.Previous, review: request.Turn);
            if (history?.Reports is not { Reviewing: true, Permissions: { } access } reports)
            {
                return;
            }

            history.Audit = audit;
            item.Access = access;
            if (!Current(item) || !await request.UnchangedAsync(job.Token) ||
                !await access.VerifyAsync(request.Rest, request.Selection.Ids, job.Token) || !Current(item))
            {
                return;
            }

            audit?.Record(AuditStage.AccessRechecked);
            failure = AuditCode.ModelUnavailable;
            var cancel = new ComponentBuilder().WithButton(BotMessages.ReportCancel(), $"{Prefix}:cancel:{item.Key}", ButtonStyle.Secondary);
            var status = await StatusAsync(component, BotMessages.ReviewWorking(), cancel.Build());
            item.Message = status.Id;
            reason = BotMessages.ReviewFailed();
            var tools = new ChatTools(null, history, request.Message.Timestamp, job);
            var turn = ChatGptClient.PrepareUserTurn(history.Query, null, new(guild.CurrentUser.DisplayName,
                DiscordMentions.DisplayNameOf(request.Message.Author)));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(job.Token);
            var progress = ProgressAsync(component, item, job, history.Clock!, cancel.Build(), stop.Token);
            ChatGptClient.ChatReply reply;
            try
            {
                reply = await ChatGptClient.RequestAsync(new ChatGptSession(), turn, guild.CurrentUser.DisplayName, tools);
            }
            finally
            {
                await stop.CancelAsync();
                await progress;
            }

            if (job.Token.IsCancellationRequested || !tools.CanDeliver || !Current(item) ||
                job.AccessDenied || !tools.Used || reports.Exposed.Count == 0 ||
                job.Started && (job.Channels == 0 || reports.Skipped > 0))
            {
                failure = !Current(item) ? Changed(item) : job.Token.IsCancellationRequested ? AuditCode.Timeout :
                    !tools.CanDeliver || job.AccessDenied ? AuditCode.AccessChanged :
                    job.Started ? AuditCode.DigestFailed : AuditCode.ReadFailed;
                return;
            }

            reply = tools.ResolveImageLinks(reply);
            var text = tools.EmptyReport ? BotMessages.ReportEmpty() : VisibleText(reply.Text);
            if (text.Length == 0 && reply.Images.Count == 0)
            {
                return;
            }

            if (job.Started)
            {
                text = ReportLayout.Sections(text, job.Total.Months);
            }

            text += Coverage(history, job, reports);
            var parts = job.Started ? ReportLayout.Split(text) : BotLogger.SplitMessage(text);
            var draft = new PublicationDraft([.. parts.Where(part => !string.IsNullOrWhiteSpace(part))], [.. reply.Images]);
            var max = Math.Min((ulong)component.AttachmentSizeLimit, DiscordLimits.UploadLimit(request.Message.Channel, PublicationDraft.MaxBytes));
            if (!draft.Fits(max))
            {
                failure = AuditCode.SizeLimit;
                reason = BotMessages.ReviewSize();
                return;
            }

            failure = AuditCode.AccessChanged;
            if (!access.CanPost(draft.Images.Length > 0) || !await access.VerifyAsync(request.Rest, request.Selection.Ids, job.Token))
            {
                return;
            }

            audit?.Record(AuditStage.AccessRechecked);
            for (var i = 0; i < draft.Count; i++)
            {
                if (!Current(item) || job.Token.IsCancellationRequested)
                {
                    return;
                }

                if (i < draft.Parts.Length)
                {
                    await component.FollowupAsync(draft.Parts[i], ephemeral: true, allowedMentions: AllowedMentions.None,
                        flags: MessageFlags.SuppressEmbeds);
                }
                else
                {
                    await SendImagesAsync(draft, files => component.FollowupWithFilesAsync(files, ephemeral: true,
                        allowedMentions: AllowedMentions.None));
                }
            }

            if (!Current(item) || job.Token.IsCancellationRequested)
            {
                return;
            }

            var buttons = cancel.WithButton(BotMessages.ReviewPublish(), $"{Prefix}:publish:{item.Key}", ButtonStyle.Primary).Build();
            await StatusAsync(component, BotMessages.ReviewReady());
            var confirm = await component.FollowupAsync(BotMessages.ReviewConfirm($"<#{item.Id.Channel}>"),
                components: buttons, ephemeral: true, allowedMentions: AllowedMentions.None);
            ready = _queue.Ready(item, confirm.Id, draft);
            if (ready)
            {
                audit?.TrackReview(request.Entry.Runtime.Memory, AuditStage.ReviewReady, AuditCode.Ok);
            }
        }
        catch (Exception ex)
        {
            failure = job.Token.IsCancellationRequested ? AuditCode.Timeout : AuditCode.Failed;
            BotLogger.Warning("Чат: закрытый предпросмотр не готов ({ErrorType})", ex.GetType().Name);
        }
        finally
        {
            if (!ready)
            {
                _queue.Close(item);
                if (failure == AuditCode.AccessChanged)
                {
                    failure = Changed(item);
                }

                EndReview(audit, request.Entry, AuditStage.Failed, failure);
                await StatusAsync(component, job.Cancelled ? BotMessages.ReviewCancelled() : reason);
            }
        }
    }

    private static async Task ProgressAsync(SocketMessageComponent component, Ticket item, ReportJob job,
        ChannelClock clock, MessageComponent cancel, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(12));
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!Current(item))
                {
                    item.Audit?.Record(AuditStage.AccessRechecked, Changed(item));
                    job.Cancel();
                    return;
                }

                if (job.Started)
                {
                    await StatusAsync(component, BotMessages.ReportProgress(job.Read, job.Done, job.ProgressDate(clock)), cancel);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: прогресс предпросмотра недоступен ({ErrorType})", ex.GetType().Name);
            job.Cancel();
        }
    }

    private static async Task<T> SendImagesAsync<T>(PublicationDraft draft, Func<IEnumerable<FileAttachment>, Task<T>> send)
    {
        var files = draft.Images.Select((image, i) =>
            new FileAttachment(new MemoryStream(image.Content, false), BuildImageFileName(image, i))).ToArray();
        try
        {
            return await send(files);
        }
        finally
        {
            foreach (var file in files)
            {
                file.Dispose();
            }
        }
    }

    private static async Task PublishAsync(SocketMessageComponent component, Ticket item, CancellationToken token)
    {
        var audit = item.Audit;
        var stage = AuditStage.Blocked;
        var code = AuditCode.AccessChanged;
        var sent = 0;
        var inFlight = false;
        var draft = item.Draft!;
        var request = item.Request;
        var channel = request.Message.Channel;
        var reason = BotMessages.ReviewUnavailable();
        var entry = request.Entry;
        var locked = false;
        try
        {
            await entry.Lock.WaitAsync(token);
            locked = true;
            if (!Current(item) || !await request.UnchangedAsync(token) ||
                !await item.Access!.VerifyAsync(request.Rest, request.Selection.Ids, token) || !Current(item))
            {
                return;
            }

            audit?.Record(AuditStage.AccessRechecked);
            if (audit == null || !await audit.ApproveAsync(item.Reviewer, draft))
            {
                reason = BotMessages.ReviewAuditFailed();
                code = AuditCode.AuditUnavailable;
                return;
            }

            audit.Record(AuditStage.PublicationStarted, count: draft.Count, images: draft.Images.Length);
            var options = new RequestOptions { CancelToken = token, RetryMode = RetryMode.AlwaysFail, Timeout = 15000 };
            async Task<IUserMessage> SendAsync(int index)
            {
                if (!Current(item) || item.Expires <= DateTimeOffset.UtcNow || !item.Access.CanPost(draft.Images.Length > 0) ||
                    !draft.Fits(DiscordLimits.UploadLimit(channel, PublicationDraft.MaxBytes)))
                {
                    throw new UnauthorizedAccessException();
                }

                inFlight = true;
                var message = index < draft.Parts.Length
                    ? await channel.SendMessageAsync(draft.Parts[index], allowedMentions: AllowedMentions.None,
                        flags: MessageFlags.SuppressEmbeds, options: options)
                    : await SendImagesAsync(draft, files => channel.SendFilesAsync(files, allowedMentions: AllowedMentions.None, options: options));
                inFlight = false;
                sent++;
                audit.Record(AuditStage.PartDelivered, delivered: message.Id, images: index == draft.Parts.Length ? draft.Images.Length : 0);
                return message;
            }

            // Сохраняем только опубликованные части. Содержимое инструментов остаётся в отдельной сессии.
            var turn = new ChatGptClient.ChatTurn("user", "[publication request]", [],
                Trace: new(request.Message.Timestamp, "publication", [item.Id.Request], []));
            var reply = new ChatGptClient.ChatReply(string.Join('\n', draft.Parts), draft.Images);
            await DeliverAsync(entry, turn, reply, draft.Parts, SendAsync, message => message.Id);
            stage = AuditStage.Completed;
            code = AuditCode.Ok;
            reason = BotMessages.ReviewSent();
        }
        catch (Exception ex)
        {
            (stage, code) = sent == draft.Count ? (AuditStage.Completed, AuditCode.Ok) :
                sent > 0 ? (AuditStage.PartialDelivery, AuditCode.PartialDelivery) :
                inFlight ? (AuditStage.DeliveryUnknown, AuditCode.DeliveryUnknown) :
                ex is UnauthorizedAccessException ? (AuditStage.Blocked, AuditCode.AccessChanged) :
                (AuditStage.Failed, AuditCode.VerifyFailed);
            reason = sent == draft.Count ? BotMessages.ReviewSent() :
                inFlight ? BotMessages.ReviewPartial(sent.ToString()) : BotMessages.ReviewUnavailable();
            BotLogger.Warning("Чат: публикация прервана ({ErrorType})", ex.GetType().Name);
        }
        finally
        {
            EndReview(audit, entry, stage, code == AuditCode.AccessChanged ? Changed(item) : code);
            if (locked)
            {
                if (sent > 0)
                {
                    entry.Conversation = null;
                    entry.LastSearch = null;
                }

                entry.Lock.Release();
            }

            _queue.Close(item);
            await StatusAsync(component, sent > 0 && sent < draft.Count ? BotMessages.ReviewPartial(sent.ToString()) : reason);
        }
    }
}
