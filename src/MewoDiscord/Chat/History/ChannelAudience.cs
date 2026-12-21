using Discord;

namespace MewoDiscord.Chat.History;

internal sealed class ChannelAudience
{
    private readonly HashSet<ulong> _readers;

    private ChannelAudience(HashSet<ulong> readers) => _readers = readers;

    internal static ChannelAudience? Create(
        int expectedMembers, ulong caller, ulong bot, bool publicOnly,
        IEnumerable<(ulong Id, ChannelPermissions? Permissions)> members)
    {
        if (expectedMembers <= 0)
        {
            return null;
        }

        HashSet<ulong> seen = [];
        HashSet<ulong> readers = [];
        foreach (var (id, permissions) in members)
        {
            if (permissions == null || !seen.Add(id))
            {
                return null;
            }

            // Новое сообщение увидят и участники без права читать прошлую переписку.
            if (publicOnly || permissions.Value.ViewChannel)
            {
                readers.Add(id);
            }

            if ((id == caller || id == bot) && (!permissions.Value.ViewChannel || !permissions.Value.ReadMessageHistory))
            {
                return null;
            }
        }

        return seen.Count == expectedMembers && readers.Contains(caller) && readers.Contains(bot)
            ? new ChannelAudience(readers) : null;
    }

    internal bool CanRead(Func<ulong, ChannelPermissions?> source) =>
        _readers.All(id => source(id) is { ViewChannel: true, ReadMessageHistory: true });
}
