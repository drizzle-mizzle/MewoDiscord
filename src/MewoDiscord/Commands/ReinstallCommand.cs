using Discord;
using Discord.Interactions;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Commands;

[DefaultMemberPermissions(GuildPermission.Administrator)]
public class ReinstallCommand : InteractionModuleBase<SocketInteractionContext>
{
    [SlashCommand("reinstall", "Переустановить команды: удалить лишние и зарегистрировать актуальные")]
    public async Task Reinstall()
    {
        // Удаление и регистрация — несколько запросов подряд, в три секунды можем не уложиться
        await DeferAsync(ephemeral: true);

        var (removedGlobal, previousGuild, registered) = await Program.ReinstallCommandsAsync(Context.Guild);

        BotLogger.LogCommand(
            "/reinstall — {User}: удалено глобальных {Global}, было на сервере {Guild}, зарегистрировано {Registered}",
            Context.User.Username, removedGlobal, previousGuild, registered);

        await FollowupAsync(
            embed: BotEmbeds.Success(
                BotMessages.ReinstallDone(
                    removedGlobal.ToString(),
                    previousGuild.ToString(),
                    registered.ToString())),
            ephemeral: true);
    }
}
