using Discord;
using Discord.Rest;
using Discord.WebSocket;

namespace MewoDiscord.Chat.History;

internal sealed record ReportChannel(ulong Id, string Name);

internal sealed class ReportChannels(SocketGuild guild, IGuildUser viewer, ulong destinationId, bool publicOnly)
{
    internal IReadOnlyList<ReportChannel> List()
    {
        var audience = Capture() ?? throw new InvalidOperationException();
        return [.. guild.TextChannels.Where(channel => Allowed(channel, audience))
            .OrderBy(channel => channel.Position).ThenBy(channel => channel.Id)
            .Select(channel => new ReportChannel(channel.Id, channel.Name))];
    }

    internal bool Ready => Capture() != null;

    // Один снимок аудитории на проверку набора каналов. Между запросами его не переиспользуем.
    internal Func<ulong, bool> SnapshotAccess()
    {
        var audience = Capture();
        return id => audience != null && guild.GetChannel(id) is SocketTextChannel channel && Allowed(channel, audience);
    }

    internal bool Allowed(ulong id) =>
        guild.GetChannel(id) is SocketTextChannel channel && Capture() is { } audience && Allowed(channel, audience);

    internal bool Allowed(RestGuildChannel fresh)
    {
        if (fresh is not RestTextChannel text || fresh.GuildId != guild.Id ||
            guild.GetChannel(fresh.Id) is not SocketTextChannel cached || text.IsNsfw != cached.IsNsfw ||
            fresh.GetChannelType() != cached.GetChannelType())
        {
            return false;
        }

        // При расхождении REST и Gateway ждём синхронизации, не читаем сообщения.
        static (ulong, PermissionTarget, ulong, ulong) Key(Overwrite item) =>
            (item.TargetId, item.TargetType, item.Permissions.AllowValue, item.Permissions.DenyValue);
        return fresh.PermissionOverwrites.Select(Key).ToHashSet().SetEquals(cached.PermissionOverwrites.Select(Key)) &&
            Allowed(fresh.Id);
    }

    private ChannelAudience? Capture()
    {
        if (!Program.GuildMembersEnabled || !guild.IsConnected || !guild.HasAllMembers || viewer.GuildId != guild.Id)
        {
            return null;
        }

        return ChannelAudience.Create(guild.MemberCount, viewer.Id, guild.CurrentUser.Id, publicOnly,
            guild.Users.Select(member => (member.Id, member.IsBot)), id => Permissions(id, destinationId));
    }

    private bool Allowed(SocketTextChannel source, ChannelAudience audience)
    {
        if (source.Guild.Id != guild.Id || source is SocketThreadChannel or SocketVoiceChannel ||
            source.GetChannelType() is not (ChannelType.Text or ChannelType.News) ||
            source.IsNsfw && guild.GetChannel(destinationId) is not SocketTextChannel { IsNsfw: true })
        {
            return false;
        }

        return audience.CanRead(id => Permissions(id, source.Id));
    }

    private ChannelPermissions? Permissions(ulong memberId, ulong channelId) =>
        guild.GetUser(memberId) is { } user
            ? ChatGptSessionVisibility.ResolveAccess(guild, user, channelId)?.Permissions
            : null;
}
