using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using MewoDiscord.Chat.History;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Records;

public class NoteButton : InteractionModuleBase<SocketInteractionContext>
{
    private static readonly PublicationQueue<NoteWork> _queue = new(TimeProvider.System);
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

            var ticket = _queue.Offer(new(guild.Id, channel.Id, draft.Request, draft.Actor, false), work,
                expired: () => work.Record(NoteReceipt.Failed("expired")));
            if (ticket == null)
            {
                return NoteReceipt.Failed();
            }

            var offer = await channel.SendMessageAsync(BotMessages.NotePending(), messageReference: new MessageReference(draft.Request),
                allowedMentions: AllowedMentions.None, components: new ComponentBuilder()
                    .WithButton(BotMessages.NoteCheck(), "note:open:" + ticket.Key).Build());
            ticket.Message = offer.Id;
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

        await component.DeferLoadingAsync(ephemeral: true);
        using var job = new ReportJob();
        var user = Context.User.Id;
        var id = component.Message.Id;
        var channel = component.Channel.Id;
        var ticket = action == "open" ? _queue.Begin(key, guild.Id, channel, id, user, false, job) :
            action is "cancel" or "save" ? _queue.Claim(key, guild.Id, channel, id, user, action == "cancel") : null;
        var result = BotMessages.DossierUnavailable();
        if (ticket != null)
        {
            var draft = ticket.Request.Draft!;
            var receipt = NoteReceipt.Failed();
            var opened = false;
            try
            {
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
                        opened = _queue.Ready(ticket, preview.Id, new([body], []));
                        if (opened)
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
                result = BotMessages.NoteFailed();
            }
            finally
            {
                if (!opened)
                {
                    ticket.Request.Record(receipt);
                    result = receipt.Message!;
                    _queue.Close(ticket);
                }
            }
        }

        try
        {
            await component.ModifyOriginalResponseAsync(m =>
            {
                m.Content = result;
                m.AllowedMentions = AllowedMentions.None;
                m.Components = new ComponentBuilder().Build();
            });
            ticket?.Request.Delivery("delivered");
        }
        catch
        {
            ticket?.Request.Delivery("delivery_unknown");
            throw;
        }
        finally
        {
            if (ticket?.Request.Draft is { } saved && ChatGptSessionStore.FindLastActive(channel) is { } active &&
                active.Id == saved.Session)
            {
                ChatGptSessionStore.SaveMemory(active);
            }
        }
    }
}
