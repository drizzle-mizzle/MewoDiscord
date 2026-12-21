using System.Net;
using Discord;
using Discord.Net;

using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat;

internal static class ChatGptSessionVisibility
{
    internal readonly record struct ChannelAccess(ChannelPermissions Permissions, ThreadType? Thread = null, bool IsVoice = false);

    internal static async Task<IReadOnlyList<ChatGptSessionStore.SessionEntry>> FilterAsync(
        IEnumerable<ChatGptSessionStore.SessionEntry> sessions,
        ulong guildId,
        Func<ulong, ChannelAccess?> resolveAccess,
        Func<ulong, Task<bool>> isPrivateThreadMember)
    {
        var visible = new List<ChatGptSessionStore.SessionEntry>();
        var readable = new Dictionary<ulong, bool>();

        foreach (var session in sessions)
        {
            if (session.GuildId != guildId)
            {
                continue;
            }

            if (!readable.TryGetValue(session.ChannelId, out var allowed))
            {
                allowed = await CanReadAsync(session.ChannelId, resolveAccess, isPrivateThreadMember);
                readable.Add(session.ChannelId, allowed);
            }

            if (allowed)
            {
                visible.Add(session);
            }
        }

        return visible;
    }

    private static async Task<bool> CanReadAsync(
        ulong channelId,
        Func<ulong, ChannelAccess?> resolveAccess,
        Func<ulong, Task<bool>> isPrivateThreadMember)
    {
        try
        {
            if (resolveAccess(channelId) is not { } access ||
                !access.Permissions.ViewChannel || !access.Permissions.ReadMessageHistory ||
                (access.IsVoice && !access.Permissions.Connect))
            {
                return false;
            }

            return access.Thread switch
            {
                null or ThreadType.PublicThread or ThreadType.NewsThread => true,
                ThreadType.PrivateThread => access.Permissions.ManageThreads || await isPrivateThreadMember(channelId),
                _ => false
            };
        }
        catch (HttpException ex) when (ex.HttpCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return false;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось проверить доступ к каналу для списка сессий ChatGPT ({Error})", ex.GetType().Name);
            return false;
        }
    }
}
