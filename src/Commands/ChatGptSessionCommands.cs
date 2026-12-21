using Discord;
using Discord.Interactions;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Helpers;
using MewoDiscord.Utils;

namespace MewoDiscord.Commands;

/// <summary>
/// Сессия привязана к последнему ответу бота в канале.
/// </summary>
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

        // Ответ публичный: на него нужно реплаить, ephemeral-сообщения для этого не годятся.
        // Defer — потому что проверка авторизации ниже ходит в management API прокси
        await DeferAsync();

        // Без авторизации сессия бесполезна: любой хит в неё упрётся в ошибку.
        // null — проверить не удалось (management API не настроен): тогда не мешаем
        if (await ChatGptAuthClient.HasWorkingAccountAsync() == false)
        {
            BotLogger.LogCommand("/chatgpt new — {User}: отказано, ChatGPT не авторизован", Context.User.Username);
            await ModifyOriginalResponseAsync(m => m.Embed = BotEmbeds.Error(BotMessages.ChatGptNotAuthorized()));
            return;
        }

        // Сообщение берём из результата правки, а не отдельным запросом: лишний поход
        // в REST мог бы упасть между «карточка отправлена» и «сессия создана»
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
            channelId => ResolveAccess(guild, viewer, channelId),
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

            // <t:unix:R> — «минуту назад» силами самого клиента, в его часовом поясе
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

    private static ChatGptSessionVisibility.ChannelAccess? ResolveAccess(SocketGuild guild, IGuildUser viewer, ulong channelId)
    {
        var channel = guild.GetChannel(channelId);

        if (channel is not IMessageChannel || !guild.IsConnected || viewer.RoleIds.Any(id => guild.GetRole(id) == null))
        {
            return null;
        }

        if (channel is SocketThreadChannel thread)
        {
            // Права на чтение тред наследует от родительского канала.
            if (thread.ParentChannel is not { } parent || guild.GetChannel(parent.Id) is not { } currentParent)
            {
                return null;
            }

            return new ChatGptSessionVisibility.ChannelAccess(viewer.GetPermissions(currentParent), thread.Type);
        }

        return new ChatGptSessionVisibility.ChannelAccess(viewer.GetPermissions(channel), IsVoice: channel is IVoiceChannel);
    }

    private async Task<bool> IsPrivateThreadMemberAsync(ulong channelId, IGuildUser viewer)
    {
        // Без GuildMembers локальный кэш не гарантирует актуальность состава треда.
        if (await Context.Client.Rest.GetChannelAsync(channelId) is not RestThreadChannel thread ||
            thread.GuildId != viewer.GuildId || thread.Type != ThreadType.PrivateThread)
        {
            return false;
        }

        return (await thread.GetUserAsync(viewer.Id))?.Id == viewer.Id;
    }
}
