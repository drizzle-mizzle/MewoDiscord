using Discord.Interactions;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Commands;

public class HelpCommand : InteractionModuleBase<SocketInteractionContext>
{
    [SlashCommand("help", "Что умеет бот и как его просить")]
    public async Task Help()
    {
        var text = AppConfig.UseChatGpt
            ? BotMessages.HelpText() + "\n" + BotMessages.HelpTextChatGpt()
            : BotMessages.HelpText();

        BotLogger.LogCommand("{User} использовал /help в #{Channel}", Context.User.Username, Context.Channel.Name);
        await RespondAsync(embed: BotEmbeds.Info(text), ephemeral: true);
    }
}
