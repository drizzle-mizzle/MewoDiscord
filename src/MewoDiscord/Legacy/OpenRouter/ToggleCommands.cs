using Discord;
using Discord.Interactions;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Legacy.OpenRouter;

[Group("toggle", "Управление режимами бота")]
[DefaultMemberPermissions(GuildPermission.Administrator)]
public class ToggleCommands : InteractionModuleBase<SocketInteractionContext>
{
    [SlashCommand("anti-bydlo", "Включить/выключить режим Анти-быдло")]
    public async Task AntiBydlo()
    {
        LegacyMessageHandler.IsCensorEnabled = !LegacyMessageHandler.IsCensorEnabled;

        var status = LegacyMessageHandler.IsCensorEnabled ? "включён ✅" : "выключен ❌";
        BotLogger.LogCommand("/toggle anti-bydlo → {Status} — выполнил {User}", status, Context.User.Username);

        await RespondAsync(
            $"Режим **Анти-быдло** {status}",
            ephemeral: true);
    }
}
