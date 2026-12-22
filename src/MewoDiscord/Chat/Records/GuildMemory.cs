using System.Threading.Channels;
using System.Security.Cryptography;
using System.Text;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Chat.History;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Records;

internal sealed class GuildMemory
{
    internal static GuildMemory? Current { get; private set; }
    internal MemberRecords Members { get; }
    internal SearchMemory? Searches { get; }
    private readonly Channel<Action> _events = Channel.CreateBounded<Action>(512);
    private readonly HashSet<(ulong, ulong)> _observed = [];
    private readonly Lock _gate = new();

    private GuildMemory(string root)
    {
        Members = new(MemoryDatabase.Open(root));
        try
        {
            if (AppConfig.GetBool("CHATGPT_SETTINGS", "SearchMemory", true))
            {
                Searches = new(MemoryDatabase.Open(root, true), Members, TimeProvider.System);
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Кэш поиска отключён ({Type})", ex.GetType().Name);
        }
    }

    internal static void Start(DiscordSocketClient client)
    {
        try
        {
            Current = new(Path.Combine(AppConfig.StateDirectory, "memory"));
            Current.Subscribe(client);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Память сервера отключена ({Type})", ex.GetType().Name);
        }
    }

    private Task Enqueue(Action action)
    {
        if (!_events.Writer.TryWrite(action))
        {
            BotLogger.Warning("Очередь памяти заполнена");
        }

        return Task.CompletedTask;
    }

    private static Participant Describe(SocketGuildUser user) => new(user.Id, user.Username, user.JoinedAt);

    private void Subscribe(DiscordSocketClient client)
    {
        BackgroundTasks.Run(async token =>
        {
            await Task.Yield();
            await foreach (var action in _events.Reader.ReadAllAsync(token))
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    BotLogger.Warning("Не удалось сохранить событие ({Type})", ex.GetType().Name);
                }
            }
        });

        client.GuildAvailable += guild => SyncAsync(client, guild);
        client.Ready += () =>
        {
            foreach (var guild in client.Guilds)
            {
                _ = SyncAsync(client, guild);
            }

            return Task.CompletedTask;
        };
        client.UserJoined += user =>
        {
            var now = DateTimeOffset.UtcNow;
            return Enqueue(() => Members.Join(user.Guild.Id, Describe(user), now));
        };
        client.UserLeft += (guild, user) =>
        {
            var now = DateTimeOffset.UtcNow;
            return Enqueue(() => Members.Leave(guild.Id, user.Id, now));
        };
        client.UserBanned += (u, g) => Moderate(g, u.Id, RecordKind.Ban);
        client.UserUnbanned += (u, g) => Moderate(g, u.Id, RecordKind.Unban);
        client.AuditLogCreated += (entry, guild) => entry.Data switch
        {
            SocketKickAuditLogData kick => Moderate(guild, kick.Target.Id, RecordKind.Kick, entry),
            SocketBanAuditLogData ban => Moderate(guild, ban.Target.Id, RecordKind.Ban, entry),
            SocketUnbanAuditLogData unban => Moderate(guild, unban.Target.Id, RecordKind.Unban, entry),
            _ => Task.CompletedTask
        };
        client.MessageReceived += message =>
        {
            if (message.Channel is SocketGuildChannel channel && Authored(message))
            {
                var source = new SourceRef(channel.Id, message.Id, message.Author.Id);
                var key = (channel.Guild.Id, source.Author);
                lock (_gate)
                {
                    if (_observed.Add(key) && !_events.Writer.TryWrite(() => Members.Observe(key.Id, source)))
                    {
                        _observed.Remove(key);
                    }
                }
            }

            return Task.CompletedTask;
        };

        BackgroundTasks.Run(async token =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
            while (await timer.WaitForNextTickAsync(token))
            {
                foreach (var guild in client.Guilds.Where(g => g.IsConnected))
                {
                    try
                    {
                        if (Members.Pending(guild.Id) is { } member)
                        {
                            await BackfillAsync(guild, member, token);
                        }
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        BotLogger.Warning("Не удалось проверить первое сообщение ({Type})", ex.GetType().Name);
                        await Task.Delay(TimeSpan.FromMinutes(1), token);
                    }
                }
            }
        });
    }

    internal static bool Authored(IMessage item) => item.Type is MessageType.Default or MessageType.Reply &&
        item.Source is MessageSource.User or MessageSource.Bot && !item.Author.IsWebhook;

    private Task Moderate(SocketGuild guild, ulong id, RecordKind kind, SocketAuditLogEntry? entry = null)
    {
        var at = entry?.CreatedAt ?? DateTimeOffset.UtcNow;
        return Enqueue(() => Members.Moderate(guild.Id, id, kind, at, entry?.Id ?? 0, entry?.Reason));
    }

    private readonly HashSet<ulong> _syncing = [];
    private Task SyncAsync(DiscordSocketClient client, SocketGuild guild)
    {
        lock (_gate)
        {
            if (!_syncing.Add(guild.Id))
            {
                return Task.CompletedTask;
            }
        }

        BackgroundTasks.Run(async token =>
        {
            try
            {
                await Task.Delay(1500, token);
                await MemberDirectory.EnsureAsync(guild, client.Rest, token);
                for (var attempt = 0; attempt < 2 && guild.IsConnected && MemberDirectory.StatusOf(guild) == MemberStatus.Incomplete; attempt++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(36), token);
                    await MemberDirectory.EnsureAsync(guild, client.Rest, token);
                }

                var at = DateTimeOffset.UtcNow;
                var users = guild.Users;
                if (MemberDirectory.StatusOf(guild, users) != MemberStatus.Ready)
                {
                    return;
                }

                var snapshot = users.Select(Describe).ToArray();
                var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_events.Writer.TryWrite(() =>
                {
                    Members.Snapshot(guild.Id, snapshot, at, true);
                    saved.TrySetResult();
                }))
                {
                    return;
                }

                await saved.Task.WaitAsync(token);
                await ReconcileModerationAsync(guild, Members, null, token);
            }
            finally
            {
                lock (_gate)
                {
                    _syncing.Remove(guild.Id);
                }
            }
        });
        return Task.CompletedTask;
    }

    internal static async Task ReconcileModerationAsync(SocketGuild guild, MemberRecords members, ulong? target, CancellationToken token)
    {
        if (!guild.CurrentUser.GuildPermissions.ViewAuditLog)
        {
            return;
        }

        await foreach (var page in guild.GetAuditLogsAsync(100, ChannelHistory.HistoryOptions(token)))
        {
            foreach (var entry in page)
            {
                var (user, kind) = entry.Data switch
                {
                    KickAuditLogData kick => (kick.Target.Id, RecordKind.Kick),
                    BanAuditLogData ban => (ban.Target.Id, RecordKind.Ban),
                    UnbanAuditLogData unban => (unban.Target.Id, RecordKind.Unban),
                    _ => (0UL, RecordKind.Left)
                };
                if (user != 0 && (target == null || target == user))
                {
                    members.Moderate(guild.Id, user, kind, entry.CreatedAt, entry.Id, entry.Reason);
                }
            }
        }
    }

    internal static ulong[] Readable(SocketGuild guild) =>
        [.. guild.TextChannels.Where(c => guild.CurrentUser.GetPermissions(c) is { ViewChannel: true, ReadMessageHistory: true })
            .Select(c => c.Id).Order()];

    internal static SearchGuildMessages ByAuthor(ulong user, ulong[] ids, bool oldest = true) => new()
    {
        ChannelIds = ids,
        AuthorIds = new[] { user },
        SortAlgorithm = SortAlgorithm.Timestamp,
        SortDirection = oldest ? SortDirection.Ascending : SortDirection.Descending,
        Limit = 10
    };

    private async Task BackfillAsync(SocketGuild guild, MemberCard card, CancellationToken token)
    {
        var channels = Readable(guild);
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(',', channels))));
        var index = card.Scope == scope ? card.Batch : 0;
        var batch = channels.Skip(index * 125).Take(125).ToArray();
        if (batch.Length == 0)
        {
            return;
        }

        var page = await ChannelHistory.SearchDiscordAsync(guild, ByAuthor(card.User, batch), token);
        if (page.IndexNotYetAvailable)
        {
            Members.Progress(guild.Id, card.User, scope, index, null, false, DateTimeOffset.UtcNow.AddMinutes(5));
            return;
        }

        var messages = page.Messages.Where(m => m.Author.Id == card.User && batch.Contains(m.Channel.Id)).OrderBy(m => m.Id).ToArray();
        foreach (var welcome in messages.Where(m => m.Type == MessageType.GuildMemberJoin))
        {
            Members.Ensure(guild.Id, card.User, card.Name, new(welcome.Channel.Id, welcome.Id, card.User), true);
        }

        var first = messages.FirstOrDefault(Authored);
        var pending = page.DoingDeepHistoricalIndex || first == null && page.TotalResults > messages.Length;
        Members.Progress(guild.Id, card.User, scope, pending ? index : index + 1, first == null ? null :
            new(first.Channel.Id, first.Id, first.Author.Id), !pending && channels.Length <= (index + 1) * 125, pending ? DateTimeOffset.UtcNow.AddMinutes(5) : default);
    }
}
