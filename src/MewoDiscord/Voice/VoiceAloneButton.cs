using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Voice;

public class VoiceAloneButton : InteractionModuleBase<SocketInteractionContext>
{
    [ComponentInteraction(VoiceStatusHandler.AloneButtonPrefix + ":*:*")]
    public async Task StillThere(string channelId, string userId)
    {
        if (Context.User.Id.ToString() != userId)
        {
            await RespondAsync(embed: BotEmbeds.Warning(BotMessages.VoiceAloneNotYours()), ephemeral: true);
            return;
        }

        await DeferAsync();

        var confirmed = ulong.TryParse(channelId, out var channel)
            && Context.Interaction is SocketMessageComponent component
            && await VoiceStatusHandler.ConfirmAloneAsync(channel, Context.User.Id, component.Message.Id);

        if (!confirmed)
        {
            await FollowupAsync(embed: BotEmbeds.Warning(BotMessages.VoiceAloneStale()), ephemeral: true);
            return;
        }

        BotLogger.Information("{User} подтвердил присутствие в голосовом канале {Channel}",
            Context.User.Username, channelId);

        await ModifyOriginalResponseAsync(properties =>
        {
            properties.Content = BotMessages.VoiceAloneConfirmed(Context.User.Mention);
            properties.Components = new ComponentBuilder().Build();
            properties.AllowedMentions = AllowedMentions.None;
        });
    }
}
