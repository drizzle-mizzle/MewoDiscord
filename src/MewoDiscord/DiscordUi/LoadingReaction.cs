using Discord;
using Discord.WebSocket;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.DiscordUi;

internal sealed class LoadingReaction : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private int _stopped;

    internal LoadingReaction(IUserMessage message, ulong botId, TimeSpan delay)
    {
        _worker = RunAsync(message, botId, delay);
    }

    internal static LoadingReaction? ForRequest(SocketUserMessage message) =>
        message.Channel is SocketGuildChannel channel
            ? new(message, channel.Guild.CurrentUser.Id, TimeSpan.FromSeconds(2)) : null;

    private async Task RunAsync(IUserMessage message, ulong botId, TimeSpan delay)
    {
        var reaction = BotEmotes.LoadingIndicator;
        try
        {
            await Task.Delay(delay, _stop.Token);
            await message.AddReactionAsync(reaction, new RequestOptions { Timeout = 3000, RetryMode = RetryMode.AlwaysFail });
            try
            {
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
            finally
            {
                await message.RemoveReactionAsync(reaction, botId, new RequestOptions { Timeout = 5000, RetryMode = RetryMode.RetryRatelimit });
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            BotLogger.Information("Не удалось обновить индикатор загрузки {MessageId} ({ErrorType})",
                message.Id, ex.GetType().Name);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            _stop.Cancel();
            await _worker;
            _stop.Dispose();
        }
    }
}
