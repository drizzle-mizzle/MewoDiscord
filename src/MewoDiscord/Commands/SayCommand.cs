using Discord;
using Discord.Interactions;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Commands;

[DefaultMemberPermissions(GuildPermission.Administrator)]
public class SayCommand : InteractionModuleBase<SocketInteractionContext>
{
    [SlashCommand("say", "Написать сообщение от имени бота")]
    public async Task Say(
        [Summary("text", "Текст сообщения")]
        string text)
    {
        var sent = await Context.Channel.SendMessageAsync(text);
        BotLogger.LogCommand(
            "{User} использовал /say в #{Channel}, сообщение {MessageId}",
            Context.User.Username, Context.Channel.Name, sent.Id);
        await RespondAsync(embed: BotEmbeds.Success(BotMessages.SayDone()), ephemeral: true);
    }
}
