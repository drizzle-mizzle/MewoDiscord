using System.Runtime.CompilerServices;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.History;

internal enum MemberStatus { Ready, IntentDisabled, ProbeFailed, Disconnected, Incomplete, UnknownRole, AccessUnavailable }

internal sealed class MemberDirectory
{
    private static readonly ConditionalWeakTable<SocketGuild, MemberDirectory> _directories = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _retry;
    private sealed record Verification(int Expected, DateTimeOffset Until, HashSet<ulong> Ids);
    private volatile Verification? _verified;

    internal static MemberStatus Check(bool enabled, bool failed, bool connected, bool downloaded, int expected, int actual)
    {
        if (!enabled)
        {
            return failed ? MemberStatus.ProbeFailed : MemberStatus.IntentDisabled;
        }

        return !connected ? MemberStatus.Disconnected :
            downloaded && expected > 0 && expected == actual ? MemberStatus.Ready : MemberStatus.Incomplete;
    }

    private static MemberStatus Status(SocketGuild guild, int actual) => Check(Program.GuildMembersEnabled, Program.MemberProbeFailed,
        guild.IsConnected, guild.HasAllMembers, guild.MemberCount, actual);

    internal static MemberStatus StatusOf(SocketGuild guild, IReadOnlyCollection<SocketGuildUser>? users = null)
    {
        users ??= guild.Users;
        var status = Status(guild, users.Count);
        if (status != MemberStatus.Incomplete || !_directories.TryGetValue(guild, out var state))
        {
            return status;
        }

        return state._verified is { } snapshot && snapshot.Until > DateTimeOffset.UtcNow && snapshot.Expected == guild.MemberCount &&
            snapshot.Ids.SetEquals(users.Select(user => user.Id)) ? MemberStatus.Ready : MemberStatus.Incomplete;
    }

    internal static bool MissingRole(SocketGuild guild) => guild.Users.Any(member =>
        (!member.IsBot || member.Id == guild.CurrentUser.Id) && ((IGuildUser)member).RoleIds.Any(id => guild.GetRole(id) == null));

    private static bool NeedsSync(SocketGuild guild) => StatusOf(guild) switch
    {
        MemberStatus.Incomplete => true,
        MemberStatus.Ready => MissingRole(guild),
        _ => false
    };

    internal static Task EnsureAsync(SocketGuild guild, DiscordSocketRestClient rest, CancellationToken token)
    {
        if (!NeedsSync(guild))
        {
            return Task.CompletedTask;
        }

        var state = _directories.GetOrCreateValue(guild);
        return state.RefreshAsync(() => NeedsSync(guild), ct => state.SyncAsync(guild, rest, ct), token);
    }

    internal async Task RefreshAsync(Func<bool> needed, Func<CancellationToken, Task> sync, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (DateTimeOffset.UtcNow < _retry || !needed())
            {
                return;
            }

            _retry = DateTimeOffset.UtcNow.AddSeconds(35);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await sync(timeout.Token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            BotLogger.Warning("members_incomplete: ошибка сверки ({Type})", ex.GetType().Name);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SyncAsync(SocketGuild guild, DiscordSocketRestClient rest, CancellationToken token)
    {
        BotLogger.Information("members_incomplete: ожидалось {Expected}, в кэше {Actual}", guild.MemberCount, guild.Users.Count);
        try
        {
            await guild.DownloadUsersAsync().WaitAsync(TimeSpan.FromSeconds(6), token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            BotLogger.Warning("members_incomplete: загрузка через Gateway не завершена ({Type})", ex.GetType().Name);
        }

        if (Status(guild, guild.Users.Count) == MemberStatus.Incomplete)
        {
            var options = ChannelHistory.HistoryOptions(token);
            var remote = await rest.GetGuildAsync(guild.Id, options);
            var expected = guild.MemberCount;
            var ids = await VerifyAsync(guild, remote, options);
            if (ids != null && guild.MemberCount == expected)
            {
                _verified = new(expected, DateTimeOffset.UtcNow.AddMinutes(12), ids);
            }
        }

        if (StatusOf(guild) == MemberStatus.Ready && !MissingRole(guild))
        {
            BotLogger.Information("members_recovered: список участников подтверждён");
        }
    }

    internal static async Task<bool> ConfirmAsync(SocketGuild guild, RestGuild remote, RequestOptions options) =>
        Status(guild, guild.Users.Count) == MemberStatus.Ready || StatusOf(guild) == MemberStatus.Ready &&
            await VerifyAsync(guild, remote, options) != null;

    internal static bool Matches(IEnumerable<ulong> cached, IEnumerable<ulong> remote)
    {
        var actual = remote.ToArray();
        var ids = actual.ToHashSet();
        return ids.Count > 0 && ids.Count == actual.Length && ids.SetEquals(cached);
    }

    private static async Task<HashSet<ulong>?> VerifyAsync(SocketGuild guild, RestGuild remote, RequestOptions options)
    {
        var ids = new List<ulong>();
        await foreach (var page in remote.GetUsersAsync(options))
        {
            foreach (IGuildUser member in page)
            {
                if (guild.GetUser(member.Id) is not { } cached || member.IsBot != cached.IsBot ||
                    !member.RoleIds.Append(guild.Id).ToHashSet().SetEquals(((IGuildUser)cached).RoleIds.Append(guild.Id)))
                {
                    return null;
                }

                ids.Add(member.Id);
            }
        }

        return Matches(guild.Users.Select(user => user.Id), ids) ? [.. ids] : null;
    }
}
