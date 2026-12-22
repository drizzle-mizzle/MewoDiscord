using Discord;
using Discord.Rest;
using Discord.WebSocket;

namespace MewoDiscord.Chat.History;

internal sealed record ReportChannel(ulong Id, string Name);

internal sealed class ReportChannels(SocketGuild guild, IGuildUser viewer, ulong destinationId, bool publicOnly,
    ChannelSelection selection, ulong? originalRequester = null)
{
    private readonly ChannelAudience? _initial = originalRequester == null ? null : Capture(guild, viewer, destinationId, false);
    private Dictionary<ulong, RestGuildChannel>? _verifiedChannels;

    internal bool Reviewing => originalRequester != null;
    internal bool ReviewerIsAdmin => guild.GetUser(viewer.Id) is { IsBot: false } member &&
        (member.Id == guild.OwnerId || member.GuildPermissions.Administrator);

    internal bool CanPost(bool files)
    {
        var target = ChatGptSessionVisibility.ResolveAccess(guild, guild.CurrentUser, destinationId);
        return target is { Permissions: var permissions } && permissions.ViewChannel &&
            (target.Value.Thread == null ? permissions.SendMessages : permissions.SendMessagesInThreads) &&
            (!files || permissions.AttachFiles);
    }

    internal AccessRoute Decide()
    {
        if (selection.Scope == ChannelScope.Current)
        {
            return AccessRoute.Direct;
        }

        var audience = Capture();
        if (audience == null)
        {
            return AccessRoute.VerifyFailed;
        }

        if (selection.Scope != ChannelScope.Selected)
        {
            return Reviewing ? AccessRoute.Unavailable : AccessRoute.Direct;
        }

        if (selection.Ids.Length is 0 or > ChannelReports.MaxChannels ||
            selection.Ids.Any(id => guild.GetChannel(id) is not SocketTextChannel channel || !Supported(channel)))
        {
            return AccessRoute.Unavailable;
        }

        var decision = audience.Decide(viewer.Id, guild.CurrentUser.Id, selection.Ids, Permissions);
        return decision == AccessRoute.Preview && publicOnly ? AccessRoute.Unavailable : decision;
    }

    internal IReadOnlyList<ReportChannel> List()
    {
        var audience = Capture() ?? throw new InvalidOperationException();
        return [.. guild.TextChannels.Where(channel => selection.Includes(channel.Id) && Allowed(channel, audience))
            .OrderBy(channel => channel.Position).ThenBy(channel => channel.Id)
            .Select(channel => new ReportChannel(channel.Id, channel.Name))];
    }

    internal bool Ready => Capture() != null;
    internal bool AudienceChanged => Reviewing && _initial != null &&
        Capture(guild, viewer, destinationId, publicOnly) is { } audience && !_initial.SameReaders(audience);

    internal MemberStatus Failure => MemberDirectory.StatusOf(guild) is var status && status != MemberStatus.Ready
        ? status : MemberDirectory.MissingRole(guild)
            ? MemberStatus.UnknownRole : MemberStatus.AccessUnavailable;

    // Один снимок аудитории на проверку набора каналов. Между запросами его не переиспользуем.
    internal Func<ulong, bool> SnapshotAccess()
    {
        var audience = Capture();
        return id => audience != null && guild.GetChannel(id) is SocketTextChannel channel && Allowed(channel, audience);
    }

    internal bool Allowed(ulong id) =>
        guild.GetChannel(id) is SocketTextChannel channel && Capture() is { } audience && Allowed(channel, audience);

    internal bool Allowed(RestGuildChannel fresh)
        => Matches(fresh) && Allowed(fresh.Id);

    internal async Task<bool> VerifyAsync(DiscordSocketRestClient rest, ulong[] ids, CancellationToken token, bool refresh = true)
    {
        if (ids.Length == 0)
        {
            return false;
        }

        var options = ChannelHistory.HistoryOptions(token);
        if (Reviewing && (!CanPost(false) || !await ChatGptSessionVisibility.CanReadAsync(destinationId,
            key => guild.GetUser(viewer.Id) is { } user ? ChatGptSessionVisibility.ResolveAccess(guild, user, key) : null,
            async key => await rest.GetChannelAsync(key, options) is RestThreadChannel target &&
                target.GuildId == guild.Id && (await target.GetUserAsync(viewer.Id, options))?.Id == viewer.Id)))
        {
            return false;
        }

        if (refresh || _verifiedChannels == null)
        {
            var remote = await rest.GetGuildAsync(guild.Id, options);
            if (!await MemberDirectory.ConfirmAsync(guild, remote, options) || remote.OwnerId != guild.OwnerId || !remote.Roles.Select(role => (role.Id, role.Permissions.RawValue))
                .ToHashSet().SetEquals(guild.Roles.Select(role => (role.Id, role.Permissions.RawValue))))
            {
                return false;
            }

            _verifiedChannels = (await remote.GetChannelsAsync(options)).ToDictionary(channel => channel.Id);
        }

        var channels = _verifiedChannels;
        var destination = guild.GetChannel(destinationId) is SocketThreadChannel thread ? thread.ParentChannel.Id : destinationId;
        var allowed = SnapshotAccess();
        return channels.TryGetValue(destination, out var current) && Matches(current) &&
            ids.All(id => channels.TryGetValue(id, out var channel) && Matches(channel) && allowed(id));
    }

    private bool Matches(RestGuildChannel fresh)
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
        return fresh.PermissionOverwrites.Select(Key).ToHashSet().SetEquals(cached.PermissionOverwrites.Select(Key));
    }

    private ChannelAudience? Capture()
    {
        var audience = Capture(guild, viewer, destinationId, publicOnly);
        if (Reviewing && (audience == null || _initial?.SameReaders(audience) != true ||
            guild.GetUser(viewer.Id) is not { IsBot: false } ||
            originalRequester != viewer.Id && !ReviewerIsAdmin))
        {
            return null;
        }

        return audience;
    }

    private static ChannelAudience? Capture(SocketGuild guild, IGuildUser viewer, ulong destinationId, bool publicOnly)
    {
        var users = guild.Users;
        if (MemberDirectory.StatusOf(guild, users) != MemberStatus.Ready || viewer.GuildId != guild.Id)
        {
            return null;
        }

        return ChannelAudience.Create(users.Count, viewer.Id, guild.CurrentUser.Id, publicOnly,
            users.Select(member => (member.Id, member.IsBot)), id => guild.GetUser(id) is { } member
                ? ChatGptSessionVisibility.ResolveAccess(guild, member, destinationId)?.Permissions : null);
    }

    private bool Allowed(SocketTextChannel source, ChannelAudience audience)
    {
        if (!Supported(source))
        {
            return false;
        }

        if (Reviewing)
        {
            return selection.Scope == ChannelScope.Selected && selection.Includes(source.Id) &&
                audience.Decide(viewer.Id, guild.CurrentUser.Id, [source.Id], Permissions) is AccessRoute.Direct or AccessRoute.Preview;
        }

        return audience.CanRead(id => Permissions(id, source.Id));
    }

    private bool Supported(SocketTextChannel source) =>
        source.Guild.Id == guild.Id && source is not (SocketThreadChannel or SocketVoiceChannel) &&
        source.GetChannelType() is ChannelType.Text or ChannelType.News &&
        (!source.IsNsfw || guild.GetChannel(destinationId) is SocketTextChannel { IsNsfw: true });

    private ChannelPermissions? Permissions(ulong memberId, ulong channelId) =>
        guild.GetUser(memberId) is { } user
            ? ChatGptSessionVisibility.ResolveAccess(guild, user, channelId)?.Permissions
            : null;
}
