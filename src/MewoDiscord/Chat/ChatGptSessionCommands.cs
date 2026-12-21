using Discord;
using Discord.Interactions;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat;

[Group("chatgpt", "Сессии ChatGPT")]
public class ChatGptSessionCommands : InteractionModuleBase<SocketInteractionContext>
{
    [SlashCommand("new", "Создать новую сессию ChatGPT")]
    public async Task New()
    {
        if (Context.Guild is null)
        {
            await RespondAsync(embed: BotEmbeds.Error(BotMessages.ChatGptGuildOnly()), ephemeral: true);
            return;
        }

        // На скрытое сообщение нельзя ответить.
        await DeferAsync();

        // Если состояние прокси неизвестно, разрешаем начать диалог.
        if (await ChatGptAuthClient.HasWorkingAccountAsync() == false)
        {
            BotLogger.LogCommand("/chatgpt new — {User}: отказано, ChatGPT не авторизован", Context.User.Username);
            await ModifyOriginalResponseAsync(m => m.Embed = BotEmbeds.Error(BotMessages.ChatGptNotAuthorized()));
            return;
        }

        var original = await ModifyOriginalResponseAsync(m => m.Embed = BotEmbeds.Info(BotMessages.ChatGptSessionNew()));
        var entry = ChatGptSessionStore.Create(Context.Guild.Id, Context.Channel.Id, original.Id);

        BotLogger.LogCommand("/chatgpt new — {User}: сессия {Id}", Context.User.Username, entry.Id);
    }

    [SlashCommand("sessions", "Список сессий ChatGPT")]
    public async Task Sessions()
    {
        if (Context.Guild is not { } guild || Context.User is not IGuildUser viewer || viewer.GuildId != guild.Id)
        {
            await RespondAsync(embed: BotEmbeds.Error(BotMessages.ChatGptGuildOnly()), ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var visible = await ChatGptSessionVisibility.FilterAsync(
            ChatGptSessionStore.All(),
            guild.Id,
            channelId => ChatGptSessionVisibility.ResolveAccess(guild, viewer, channelId),
            channelId => IsPrivateThreadMemberAsync(channelId, viewer));

        BotLogger.LogCommand("/chatgpt sessions — {User}: доступно сессий {Count}", Context.User.Username, visible.Count);

        if (visible.Count == 0)
        {
            await FollowupAsync(embed: BotEmbeds.Info(BotMessages.ChatGptSessionsEmpty()), ephemeral: true);
            return;
        }

        var lines = new List<string>();

        for (var i = 0; i < visible.Count; i++)
        {
            var entry = visible[i];
            var link = $"https://discord.com/channels/{entry.GuildId}/{entry.ChannelId}/{entry.LastMessageId}";

            var unix = new DateTimeOffset(DateTime.SpecifyKind(entry.UpdatedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();

            lines.Add(BotMessages.ChatGptSessionsLine(
                (i + 1).ToString(),
                MentionUtils.MentionChannel(entry.ChannelId),
                entry.Runtime.TotalTurns.ToString(),
                $"<t:{unix}:R>",
                link));
        }

        var embed = new EmbedBuilder()
            .WithTitle(BotMessages.ChatGptSessionsTitle())
            .WithColor(BotEmbeds.InfoColor)
            .WithDescription(string.Join('\n', lines))
            .Build();

        await FollowupAsync(embed: embed, ephemeral: true);
    }

    private async Task<bool> IsPrivateThreadMemberAsync(ulong channelId, IGuildUser viewer)
    {
        // Полный список участников сервера не гарантирует полноту кэша приватной ветки.
        if (await Context.Client.Rest.GetChannelAsync(channelId) is not RestThreadChannel thread ||
            thread.GuildId != viewer.GuildId || thread.Type != ThreadType.PrivateThread)
        {
            return false;
        }

        return (await thread.GetUserAsync(viewer.Id))?.Id == viewer.Id;
    }
}
