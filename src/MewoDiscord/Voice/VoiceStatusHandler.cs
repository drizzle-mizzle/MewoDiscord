using System.Collections.Concurrent;
using Discord;
using Discord.WebSocket;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Voice;

public static class VoiceStatusHandler
{
    private static readonly ConcurrentDictionary<ulong, VoiceChannelState> _channels = new();
    private static readonly TimeSpan _idleDurationDelay = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan _aloneCheckDelay = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan _aloneAnswerDelay = TimeSpan.FromSeconds(60);

    internal const string AloneButtonPrefix = "voice_alive";

    internal enum AloneWatchState
    {
        Keep,
        Drop,
        Restart
    }

    internal enum AloneAlarm
    {
        Drop,
        Ask,
        Disconnect
    }

    public static Task HandleVoiceStateUpdatedAsync(SocketUser user, SocketVoiceState before, SocketVoiceState after)
    {
        var left = before.VoiceChannel;
        var joined = after.VoiceChannel;

        if (left?.Id == joined?.Id)
        {
            if (joined == null)
            {
                return Task.CompletedTask;
            }

            var state = GetState(joined.Id);
            return state.EnqueueAsync(() => HandleStateChangeAsync(user, before, after, state));
        }

        // Кэш Discord может измениться, пока журнал предыдущего события ждёт отправки.
        var leftEmpty = left?.ConnectedUsers.Count == 0;
        var joinedFirst = joined?.ConnectedUsers.Count == 1;
        var source = left == null ? null : GetState(left.Id);
        var destination = joined == null ? null : GetState(joined.Id);

        return MoveAsync(
            source, leftEmpty, () => HandleLeaveAsync(user, left!, source!, leftEmpty),
            destination, () => HandleJoinAsync(user, joined!, destination!, joinedFirst));
    }

    private static VoiceChannelState GetState(ulong id) =>
        _channels.GetOrAdd(id, static key => new VoiceChannelState(key, TimeProvider.System));

    // Ставим оба события в очереди до ожидания, чтобы при A → B → C вход в B не отстал от выхода.
    internal static Task MoveAsync(
        VoiceChannelState? source, bool leftEmpty, Func<Task> leave,
        VoiceChannelState? destination, Func<Task> join) =>
        Task.WhenAll(source?.EnqueueAsync(leave, leftEmpty) ?? Task.CompletedTask,
            destination?.EnqueueAsync(join) ?? Task.CompletedTask);

    private static async Task HandleJoinAsync(
        SocketUser user, SocketVoiceChannel channel, VoiceChannelState state, bool joinedFirst)
    {
        ChannelRenameWatcher.NotifyChannelChanged(channel);

        if (state.StartedAt == null || joinedFirst)
        {
            await DropAloneWatchAsync(state);
            state.Close();
            state.StartedAt = state.Clock.GetUtcNow();
            state.Voice = channel;
            var started = BotMessages.VoiceConversationStarted();

            if (IsPrivateChannel(channel))
            {
                state.Target = channel;
                await TryJournalAsync(state.Id, () => channel.SendMessageAsync(started, allowedMentions: AllowedMentions.None));
            }
            else
            {
                var statusId = AppConfig.VoiceStatusChannelId;
                var statusChannel = statusId == 0 ? null : channel.Guild.GetTextChannel(statusId);
                IUserMessage? root = null;

                if (statusChannel != null)
                {
                    root = await TryJournalAsync(state.Id, () => statusChannel.SendMessageAsync(started, allowedMentions: AllowedMentions.None));

                    if (root != null)
                    {
                        state.Target = await TryJournalAsync(state.Id, () => statusChannel.CreateThreadAsync(channel.Name, message: root));
                    }
                }

                await PublishCommonAsync(channel, BotMessages.VoiceConversationStartedCommon(user.Mention, channel.Mention),
                    root, CommonEventKind.VoiceConversationStarted);
            }
        }

        await JournalAsync(state, BotMessages.VoiceUserJoined(user.Mention, channel.Mention));
        await SyncAloneWatchAsync(state, channel);
    }

    private static async Task HandleLeaveAsync(
        SocketUser user, SocketVoiceChannel channel, VoiceChannelState state, bool leftEmpty)
    {
        ChannelRenameWatcher.NotifyChannelChanged(channel);
        await JournalAsync(state, BotMessages.VoiceUserLeft(user.Mention, channel.Mention));

        if (!leftEmpty)
        {
            await SyncAloneWatchAsync(state, channel);
            return;
        }

        await DropAloneWatchAsync(state);
        var end = await JournalAsync(state, BotMessages.VoiceConversationEnded(channel.Mention));
        await PublishCommonAsync(channel, BotMessages.VoiceConversationEndedCommon(channel.Mention),
            end, CommonEventKind.VoiceConversationEnded);
    }

    private static async Task HandleStateChangeAsync(
        SocketUser user, SocketVoiceState before, SocketVoiceState after,
        VoiceChannelState state)
    {
        var name = user.Mention;

        if (before.IsStreaming != after.IsStreaming)
        {
            if (after.IsStreaming)
            {
                await JournalAsync(state, BotMessages.VoiceUserStartedStream(name));
            }
            else
            {
                await JournalAsync(state, BotMessages.VoiceUserStoppedStream(name));
            }
        }

        // Отключение звука автоматически выключает микрофон. Достаточно одной записи.
        if (before.IsSelfDeafened != after.IsSelfDeafened)
        {
            await JournalAsync(state, after.IsSelfDeafened
                ? BotMessages.VoiceUserDeafened(name)
                : BotMessages.VoiceUserUndeafened(name));
        }
        else if (before.IsDeafened != after.IsDeafened)
        {
            await JournalAsync(state, after.IsDeafened
                ? BotMessages.VoiceUserServerDeafened(name)
                : BotMessages.VoiceUserServerUndeafened(name));
        }
        else if (before.IsSelfMuted != after.IsSelfMuted)
        {
            await JournalAsync(state, after.IsSelfMuted
                ? BotMessages.VoiceUserMuted(name)
                : BotMessages.VoiceUserUnmuted(name));
        }
        else if (before.IsMuted != after.IsMuted)
        {
            await JournalAsync(state, after.IsMuted
                ? BotMessages.VoiceUserServerMuted(name)
                : BotMessages.VoiceUserServerUnmuted(name));
        }
    }

    internal static Task NotifyChannelRenamedAsync(ulong channelId, string oldName, string newName)
    {
        var state = GetState(channelId);
        return state.EnqueueAsync(() => JournalAsync(state, BotMessages.VoiceChannelRenamed(oldName, newName)));
    }

    // Сбой доставки в журнал не отменяет переход, таймеры и общие события.
    internal static async Task<T?> TryJournalAsync<T>(ulong channelId, Func<Task<T>> send) where T : class
    {
        try
        {
            return await send();
        }
        catch (Exception ex)
        {
            BotLogger.ReportFailure(FailureKind.Voice, "Журнал канала {ChannelId} недоступен: {ErrorType}", channelId, ex.GetType().Name);
            return null;
        }
    }

    private static async Task<IUserMessage?> JournalAsync(VoiceChannelState state, string? text,
        MessageComponent? components = null, AllowedMentions? mentions = null)
    {
        var target = state.Target;

        if (target == null || state.StartedAt == null)
        {
            return null;
        }

        var duration = BotMessages.VoiceSessionDuration(FormatDuration(state.Clock.GetUtcNow() - state.StartedAt.Value));
        var message = await TryJournalAsync(state.Id, () => target.SendMessageAsync(
            text == null ? duration : $"{text}\n\n{duration}",
            allowedMentions: mentions ?? AllowedMentions.None,
            components: components));

        if (message != null)
        {
            state.IdleTimer?.Dispose();
            var version = ++state.IdleVersion;
            state.IdleTimer = state.Clock.CreateTimer(
                _ => BackgroundTasks.Run(() => state.EnqueueAsync(() => ReportIdleDurationAsync(state, version))),
                null, _idleDurationDelay, Timeout.InfiniteTimeSpan);
        }

        return message;
    }

    private static async Task ReportIdleDurationAsync(VoiceChannelState state, long version)
    {
        // Прежний таймер мог сработать до того, как в очереди обработали новое сообщение.
        if (state.Voice == null || version != state.IdleVersion)
        {
            return;
        }

        if (state.Voice.ConnectedUsers.Count == 0)
        {
            await DropAloneWatchAsync(state);
            state.Close();
            return;
        }

        await JournalAsync(state, null);
    }

    private static async Task PublishCommonAsync(
        SocketVoiceChannel channel, string text, IUserMessage? journalMessage, CommonEventKind kind)
    {
        if (IsPrivateChannel(channel))
        {
            return;
        }

        if (journalMessage != null)
        {
            text = BotMessages.VoiceCommonWithLink(text, journalMessage.GetJumpUrl());
        }

        await CommonEvents.PublishAsync(new CommonEvent(channel.Guild, text, kind, channel.Id));
    }

    private static async Task SyncAloneWatchAsync(VoiceChannelState state, SocketVoiceChannel channel)
    {
        if (state.Voice == null)
        {
            return;
        }

        var users = channel.ConnectedUsers;
        var userId = users.Count == 1 ? users.First().Id : 0;
        var decision = DecideWatch(users.Count, userId, state.Watch?.UserId);

        if (decision == AloneWatchState.Keep)
        {
            return;
        }

        await DropAloneWatchAsync(state);

        if (decision == AloneWatchState.Restart)
        {
            StartAloneWatch(state, userId);
        }
    }

    private static void StartAloneWatch(VoiceChannelState state, ulong userId)
    {
        var watch = new AloneWatch(userId);
        state.Watch = watch;
        watch.Timer = state.Clock.CreateTimer(
            _ => BackgroundTasks.Run(() => state.EnqueueAsync(() => OnAloneTimerAsync(state, watch))),
            null, _aloneCheckDelay, Timeout.InfiniteTimeSpan);
    }

    // Короткий визит второго участника не сбрасывает отсчёт.
    internal static AloneWatchState DecideWatch(int usersCount, ulong lonerId, ulong? watchedUserId)
    {
        if (usersCount == 0)
        {
            return AloneWatchState.Drop;
        }

        if (usersCount != 1)
        {
            return AloneWatchState.Keep;
        }

        return watchedUserId == lonerId ? AloneWatchState.Keep : AloneWatchState.Restart;
    }

    internal static AloneAlarm DecideAlarm(int usersCount, ulong lonerId, ulong watchedUserId, bool asked)
    {
        if (usersCount != 1 || lonerId != watchedUserId)
        {
            return AloneAlarm.Drop;
        }

        return asked ? AloneAlarm.Disconnect : AloneAlarm.Ask;
    }

    private static async Task DropAloneWatchAsync(VoiceChannelState state)
    {
        var watch = state.Watch;
        state.Watch = null;
        watch?.Timer?.Dispose();

        if (watch?.Prompt is { } prompt)
        {
            try
            {
                await prompt.ModifyAsync(properties => properties.Components = new ComponentBuilder().Build());
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Не удалось снять кнопку сообщения {Id}: {ErrorType}", prompt.Id, ex.GetType().Name);
            }
        }
    }

    internal static async Task<bool> ConfirmAloneAsync(ulong channelId, ulong userId, ulong messageId)
    {
        var state = GetState(channelId);
        var confirmed = false;

        await state.EnqueueAsync(() =>
        {
            var watch = state.Watch;

            if (watch != null && watch.UserId == userId && watch.Prompt?.Id == messageId)
            {
                watch.Timer?.Dispose();
                StartAloneWatch(state, userId);
                confirmed = true;
            }

            return Task.CompletedTask;
        });

        return confirmed;
    }

    private static async Task OnAloneTimerAsync(VoiceChannelState state, AloneWatch watch)
    {
        if (!ReferenceEquals(state.Watch, watch) || state.Voice == null)
        {
            return;
        }

        var users = state.Voice.ConnectedUsers;
        var loner = users.Count == 1 ? users.First() : null;

        switch (DecideAlarm(users.Count, loner?.Id ?? 0, watch.UserId, watch.Prompt != null))
        {
            case AloneAlarm.Drop:
                await DropAloneWatchAsync(state);
                break;

            case AloneAlarm.Disconnect:
                await DisconnectAloneAsync(state, loner!);
                break;

            case AloneAlarm.Ask:
                await AskAloneAsync(state, watch, loner!);
                break;
        }
    }

    private static async Task AskAloneAsync(VoiceChannelState state, AloneWatch watch, SocketGuildUser user)
    {
        var button = new ComponentBuilder()
            .WithButton(BotMessages.VoiceAloneButton(), $"{AloneButtonPrefix}:{state.Id}:{watch.UserId}")
            .Build();

        watch.Prompt = await JournalAsync(state,
            BotMessages.VoiceAloneCheck(user.Mention, (int)_aloneAnswerDelay.TotalSeconds),
            button,
            new AllowedMentions { UserIds = [watch.UserId] });

        // Отключение допустимо только после успешной отправки вопроса.
        if (watch.Prompt == null)
        {
            await DropAloneWatchAsync(state);
            return;
        }

        watch.Timer?.Change(_aloneAnswerDelay, Timeout.InfiniteTimeSpan);
    }

    private static Task DisconnectAloneAsync(VoiceChannelState state, SocketGuildUser user)
    {
        var channel = user.VoiceChannel;
        return DisconnectAloneAsync(state.Id, channel?.Id, channel?.ConnectedUsers.Count ?? 0,
            () => user.ModifyAsync(properties => properties.Channel = null,
                new RequestOptions { RetryMode = RetryMode.AlwaysFail }),
            async () =>
            {
                await JournalAsync(state, BotMessages.VoiceAloneNoAnswer(user.Mention));
                await JournalAsync(state, BotMessages.VoiceUserKicked(user.Guild.CurrentUser.Mention, user.Mention));
            },
            () => DropAloneWatchAsync(state));
    }

    internal static async Task DisconnectAloneAsync(
        ulong watchedChannelId, ulong? userChannelId, int usersCount,
        Func<Task> disconnect, Func<Task> journal, Func<Task> cleanup)
    {
        try
        {
            // Discord отключает от текущего канала. До отправки запроса не ждём других операций.
            if (userChannelId != watchedChannelId || usersCount != 1)
            {
                return;
            }

            await disconnect();
            await journal();
        }
        finally
        {
            await cleanup();
        }
    }

    internal static bool IsPrivateChannel(SocketVoiceChannel channel)
    {
        var overwrite = channel.GetPermissionOverwrite(channel.Guild.EveryoneRole);
        return overwrite?.ViewChannel == PermValue.Deny;
    }

    internal static string FormatDuration(TimeSpan elapsed)
    {
        var hours = (int)elapsed.TotalHours;
        var parts = new List<string>();

        if (hours > 0)
        {
            parts.Add($"{hours}ч");
        }

        if (elapsed.Minutes > 0)
        {
            parts.Add($"{elapsed.Minutes}мин");
        }

        parts.Add($"{elapsed.Seconds}сек");

        return string.Join(" ", parts);
    }

    internal sealed class AloneWatch(ulong userId)
    {
        internal ulong UserId { get; } = userId;
        internal ITimer? Timer { get; set; }
        internal IUserMessage? Prompt { get; set; }
    }

    internal sealed class VoiceChannelState(ulong id, TimeProvider clock)
    {
        private readonly Lock _sync = new();
        private Task _tail = Task.CompletedTask;

        internal ulong Id { get; } = id;
        internal TimeProvider Clock { get; } = clock;
        internal DateTimeOffset? StartedAt { get; set; }
        internal SocketVoiceChannel? Voice { get; set; }
        internal IMessageChannel? Target { get; set; }
        internal ITimer? IdleTimer { get; set; }
        internal long IdleVersion { get; set; }
        internal AloneWatch? Watch { get; set; }

        internal async Task EnqueueAsync(Func<Task> action, bool closeSession = false)
        {
            Task previous;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_sync)
            {
                previous = _tail;
                _tail = completed.Task;
            }

            await previous;

            try
            {
                await action();
            }
            finally
            {
                if (closeSession)
                {
                    Close();
                }

                completed.SetResult();
            }
        }

        internal void Close()
        {
            IdleVersion++;
            IdleTimer?.Dispose();
            Watch?.Timer?.Dispose();
            IdleTimer = null;
            Watch = null;
            Voice = null;
            StartedAt = null;
            Target = null;
        }
    }
}
