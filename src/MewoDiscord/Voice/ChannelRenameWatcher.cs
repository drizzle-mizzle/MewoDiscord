using System.Collections.Concurrent;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Voice;

public static class ChannelRenameWatcher
{
    internal const string AloneChannelName = "В ожидании компании";

    // Для восстановления переименованных каналов после обновления бота.
    internal const string PreviousAloneChannelName = "Одинокий пидоуебан";

    private const int QuietWindowMs = 5_000;
    private const int RetryDelayMs = 60_000;
    private const int MaxAttempts = 15;
    private const int RenameRequestTimeoutMs = 10_000;

    private static readonly ConcurrentDictionary<ulong, Watcher> _watchers = new();

    internal enum ReconcileResult
    {
        Settled,
        Retry,
        ChannelGone
    }

    internal enum RenameDecision
    {
        None,
        ToAlone,
        ToOriginal,
        Forget
    }

    public static void NotifyChannelChanged(SocketVoiceChannel channel)
    {
        while (true)
        {
            if (_watchers.TryGetValue(channel.Id, out var existing))
            {
                existing.Pulse();
                return;
            }

            var created = new Watcher();

            if (_watchers.TryAdd(channel.Id, created))
            {
                BackgroundTasks.Run(stopping => RunAsync(channel.Guild, channel.Id, created, stopping));
                return;
            }
        }
    }

    public static void RestoreOnStartup(DiscordSocketClient client)
    {
        foreach (var (channelId, _) in ChannelNameStore.All())
        {
            if (client.GetChannel(channelId) is SocketVoiceChannel channel)
            {
                NotifyChannelChanged(channel);
            }
            else
            {
                ChannelNameStore.Forget(channelId);
                BotLogger.Warning("Канал {ChannelId} из БД имён не найден — запись удалена", channelId);
            }
        }
    }

    internal static RenameDecision Decide(string currentName, string? originalName, bool wantAlone)
    {
        if (originalName == null)
        {
            if (!wantAlone || currentName is AloneChannelName or PreviousAloneChannelName)
            {
                return RenameDecision.None;
            }

            return RenameDecision.ToAlone;
        }

        if (wantAlone)
        {
            if (currentName == AloneChannelName)
            {
                return RenameDecision.None;
            }

            if (currentName == originalName || currentName == PreviousAloneChannelName)
            {
                return RenameDecision.ToAlone;
            }

            return RenameDecision.Forget;
        }

        if (currentName is AloneChannelName or PreviousAloneChannelName)
        {
            return RenameDecision.ToOriginal;
        }

        return RenameDecision.Forget;
    }

    private static async Task RunAsync(SocketGuild guild, ulong channelId, Watcher watcher, CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                await watcher.Signal.WaitAsync(stopping);

                // Каждое событие перезапускает ожидание.
                while (await watcher.Signal.WaitAsync(QuietWindowMs, stopping))
                {
                }

                var settled = false;

                for (var attempt = 1; attempt <= MaxAttempts; attempt++)
                {
                    var result = await ReconcileAsync(guild, channelId);

                    if (result == ReconcileResult.ChannelGone)
                    {
                        return;
                    }

                    if (result == ReconcileResult.Settled)
                    {
                        settled = true;
                        break;
                    }

                    if (attempt == MaxAttempts)
                    {
                        break;
                    }

                    BotLogger.Warning(
                        "Канал {ChannelId}: попытка переименования {Attempt}/{Max} не прошла, повтор через {Delay} сек",
                        channelId, attempt, MaxAttempts, RetryDelayMs / 1000);
                    await Task.Delay(RetryDelayMs, stopping);
                }

                if (!settled)
                {
                    BotLogger.ReportFailure(FailureKind.Voice, "Канал {ChannelId}: имя не восстановлено за {Max} попыток", channelId, MaxAttempts);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            BotLogger.ReportFailure(FailureKind.Voice, "Переименование канала {ChannelId} остановлено: {ErrorType}", channelId, ex.GetType().Name);
        }
        finally
        {
            _watchers.TryRemove(channelId, out _);
        }
    }

    private static async Task<ReconcileResult> ReconcileAsync(SocketGuild guild, ulong channelId)
    {
        var channel = guild.GetVoiceChannel(channelId);

        if (channel == null)
        {
            ChannelNameStore.Forget(channelId);
            return ReconcileResult.ChannelGone;
        }

        var originalName = ChannelNameStore.GetOriginalName(channelId);
        var wantAlone = channel.ConnectedUsers.Count == 1 && !VoiceStatusHandler.IsPrivateChannel(channel);

        switch (Decide(channel.Name, originalName, wantAlone))
        {
            case RenameDecision.ToAlone:
                if (!channel.Guild.CurrentUser.GetPermissions(channel).ManageChannel)
                {
                    BotLogger.Warning("Нет права управлять каналом {Channel} — переименование пропущено", channel.Name);
                    return ReconcileResult.Settled;
                }

                return await RenameToAloneAsync(channelId, channel.Name,
                    () => RenameAsync(channel, AloneChannelName, forgetOnSuccess: false));

            case RenameDecision.ToOriginal:
                return await RenameAsync(channel, originalName!, forgetOnSuccess: true);

            case RenameDecision.Forget:
                ChannelNameStore.Forget(channelId);
                return ReconcileResult.Settled;

            default:
                return ReconcileResult.Settled;
        }
    }

    internal static Task<ReconcileResult> RenameToAloneAsync(
        ulong channelId, string name, Func<Task<ReconcileResult>> rename)
    {
        if (ChannelNameStore.GetOriginalName(channelId) == null && !ChannelNameStore.Remember(channelId, name))
        {
            return Task.FromResult(ReconcileResult.Retry);
        }

        return rename();
    }

    private static async Task<ReconcileResult> RenameAsync(SocketVoiceChannel channel, string newName, bool forgetOnSuccess)
    {
        var oldName = channel.Name;

        try
        {
            var options = new RequestOptions
            {
                RetryMode = RetryMode.AlwaysFail,
                Timeout = RenameRequestTimeoutMs,
            };

            await channel.ModifyAsync(properties => properties.Name = newName, options);
        }
        catch (RateLimitedException)
        {
            BotLogger.Warning("Канал {Channel}: лимит переименований Discord (2 за 10 минут)", oldName);
            return ReconcileResult.Retry;
        }
        catch (TimeoutException)
        {
            BotLogger.Warning("Канал {Channel}: таймаут запроса переименования", oldName);
            return ReconcileResult.Retry;
        }
        catch (Exception ex)
        {
            BotLogger.Error("Не удалось переименовать канал {Channel}: {ErrorType}", oldName, ex.GetType().Name);

            // Discord мог применить изменение до обрыва связи. Сверим имя при следующем событии.
            return ReconcileResult.Settled;
        }

        if (forgetOnSuccess)
        {
            ChannelNameStore.Forget(channel.Id);
        }

        BotLogger.Information("Канал «{OldName}» переименован в «{NewName}»", oldName, newName);
        await VoiceStatusHandler.NotifyChannelRenamedAsync(channel.Id, oldName, newName);
        return ReconcileResult.Settled;
    }

    private sealed class Watcher
    {
        public SemaphoreSlim Signal { get; } = new(1, 1);

        public void Pulse()
        {
            try
            {
                Signal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Проверка уже запланирована.
            }
        }
    }
}
