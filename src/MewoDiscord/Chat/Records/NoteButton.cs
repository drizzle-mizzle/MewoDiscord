using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using MewoDiscord.Chat.History;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Records;

public class NoteButton : InteractionModuleBase<SocketInteractionContext>
{
    private static readonly PublicationQueue<NoteConfirmation> _queue = new(TimeProvider.System);
    private static readonly Timer _cleanup = new(_ => _queue.Sweep(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

    internal static async Task<NoteReceipt> FinishAsync(SocketGuild guild, DiscordSocketRestClient rest, ISocketMessageChannel channel,
        NoteWork work, NoteDraft draft, CancellationToken token, NoteDraft? approval = null)
    {
        if (GuildMemory.Current?.Members is not { } records)
        {
            return NoteReceipt.Failed();
        }

        try
        {
            if (approval != null && !await approval.VerifyAsync(guild, rest, records, token) ||
                !await draft.VerifyAsync(guild, rest, records, token))
            {
                return NoteReceipt.Failed();
            }

            if (!draft.RequirePreview && (draft.Dependencies.Length == 0 || await draft.VerifyAsync(guild, rest, records, token, true)))
            {
                return token.IsCancellationRequested ? NoteReceipt.Failed("cancelled") : NoteReceipt.Save(draft, records);
            }

            var confirmation = new NoteConfirmation(work);
            var ticket = _queue.Offer(new(guild.Id, channel.Id, draft.Request, draft.Actor, false), confirmation,
                expired: confirmation.Expire);
            if (ticket == null)
            {
                return NoteReceipt.Failed();
            }

            try
            {
                var offer = await channel.SendMessageAsync(BotMessages.NotePending(), messageReference: new MessageReference(draft.Request),
                    allowedMentions: AllowedMentions.None, components: new ComponentBuilder()
                        .WithButton(BotMessages.NoteCheck(), "note:open:" + ticket.Key).Build());
                confirmation.Offer = edit => offer.ModifyAsync(edit);
                ticket.Expires = draft.Expires;
                ticket.Message = offer.Id;
            }
            catch
            {
                _queue.Close(ticket);
                throw;
            }

            work.Delivery("delivered");
            return NoteReceipt.Pending();
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось проверить заметку ({Type})", ex.GetType().Name);
            return NoteReceipt.Failed();
        }
    }

    [ComponentInteraction("note:*:*")]
    public async Task HandleAsync(string action, string key)
    {
        if (Context.Interaction is not SocketMessageComponent component || Context.Guild is not { } guild ||
            GuildMemory.Current?.Members is not { } records)
        {
            await RespondAsync(BotMessages.DossierUnavailable(), ephemeral: true);
            return;
        }

        if (action == "open")
        {
            await component.DeferLoadingAsync(ephemeral: true);
        }
        else
        {
            await component.DeferAsync();
        }

        using var job = new ReportJob();
        var user = Context.User.Id;
        var id = component.Message.Id;
        var channel = component.Channel.Id;
        var ticket = action == "open" ? _queue.Begin(key, guild.Id, channel, id, user, false, job) :
            action is "cancel" or "save" ? _queue.Claim(key, guild.Id, channel, id, user, action == "cancel") : null;
        if (ticket == null)
        {
            if (action == "open")
            {
                await component.ModifyOriginalResponseAsync(m => m.Content = BotMessages.DossierUnavailable());
            }
            else
            {
                await component.FollowupAsync(BotMessages.DossierUnavailable(), ephemeral: true);
            }

            return;
        }

        var confirmation = ticket.Request;
        var draft = confirmation.Work.Draft!;
        var receipt = NoteReceipt.Failed();
        try
        {
            if (action == "open")
            {
                confirmation.Preview = edit => component.ModifyOriginalResponseAsync(edit);
            }

            if (action == "cancel")
            {
                receipt = new("failed", "cancelled", BotMessages.NoteCancelled());
            }
            else if (draft.Actor == user && await draft.VerifyAsync(guild, Context.Client.Rest, records, job.Token))
            {
                if (action == "open")
                {
                    var body = $"**{BotMessages.DossierTitle()} · <@{draft.User}>**\n{draft.Text}\n\n{BotMessages.NoteWarning()}";
                    var preview = await component.ModifyOriginalResponseAsync(m =>
                    {
                        m.Content = body;
                        m.AllowedMentions = AllowedMentions.None;
                        m.Components = new ComponentBuilder()
                            .WithButton(BotMessages.NoteSave(), "note:save:" + key, ButtonStyle.Success)
                            .WithButton(BotMessages.NoteCancel(), "note:cancel:" + key, ButtonStyle.Secondary).Build();
                    });
                    if (_queue.Ready(ticket, preview.Id, new([body], [])))
                    {
                        ticket.Expires = draft.Expires;
                        return;
                    }
                }
                else if (!job.Token.IsCancellationRequested)
                {
                    receipt = NoteReceipt.Save(draft, records);
                }
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Ошибка проверки заметки ({Type})", ex.GetType().Name);
        }

        _queue.Close(ticket);
        confirmation.Work.Record(receipt);
        await confirmation.UpdateAsync(receipt);
        if (ChatGptSessionStore.FindLastActive(channel) is { } active && active.Id == draft.Session)
        {
            ChatGptSessionStore.SaveMemory(active);
        }
    }
}
