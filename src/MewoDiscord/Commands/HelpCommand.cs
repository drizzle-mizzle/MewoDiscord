using Discord.Interactions;
using Discord.WebSocket;
using MewoDiscord.Chat.Records;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Commands;

public class HelpCommand : InteractionModuleBase<SocketInteractionContext>
{
    [SlashCommand("help", "Команды и примеры запросов")]
    public async Task Help()
    {
        var member = Context.User as SocketGuildUser;
        var text = BuildText(
            chat: AppConfig.UseChatGpt,
            admin: member?.GuildPermissions.Administrator == true,
            history: AppConfig.ChatGptSettings.ChannelHistoryLimit > 0,
            records: GuildMemory.Current != null,
            writer: member != null && MemberTools.Writer(member),
            video: AppConfig.MediaSettings.AnalyzeVideo,
            images: AppConfig.ChatGptSettings.UseWebSearch);

        BotLogger.LogCommand("{User} использовал /help в #{Channel}", Context.User.Username, Context.Channel.Name);
        await RespondAsync(embed: BotEmbeds.Info(text), ephemeral: true);
    }

    internal static string BuildText(bool chat, bool admin, bool history, bool records, bool writer, bool video, bool images)
    {
        var sections = new List<string>();
        void Section(params string?[] lines) => sections.Add(string.Join("\n", lines.OfType<string>()));

        Section(BotMessages.HelpText(), chat ? BotMessages.HelpTranslation() : null);
        if (chat)
        {
            Section(BotMessages.HelpTextChatGpt());
            if (history)
            {
                Section(BotMessages.HelpHistory());
            }

            Section(BotMessages.HelpMedia(), video ? BotMessages.HelpVideo() : null, images ? BotMessages.HelpImages() : null);
            if (history && records)
            {
                Section(BotMessages.HelpRecords(), writer ? BotMessages.HelpNote() : null);
            }
        }

        if (admin)
        {
            Section(BotMessages.HelpAdmin(), chat ? BotMessages.HelpAdminChat() : null,
                chat && records ? BotMessages.HelpAdminRecords() : null);
        }

        return string.Join("\n\n", sections);
    }
}
