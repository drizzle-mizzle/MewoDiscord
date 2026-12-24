using Discord;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media;

internal sealed class MediaProgress(IMessageChannel channel, ulong request, TimeSpan? delay = null) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task<IUserMessage?>? _worker;

    internal void Start() => _worker ??= ShowAsync();

    private async Task<IUserMessage?> ShowAsync()
    {
        try
        {
            await Task.Delay(delay ?? TimeSpan.FromSeconds(2), _stop.Token);
            return await channel.SendMessageAsync(embed: BotEmbeds.Loading(BotMessages.MediaProcessing()),
                allowedMentions: AllowedMentions.None, messageReference: new MessageReference(request, failIfNotExists: false),
                options: new RequestOptions { Timeout = 5000, RetryMode = RetryMode.AlwaysFail });
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            BotLogger.Information("Не удалось показать статус обработки файла {MessageId} ({Type})", request, ex.GetType().Name);
            return null;
        }
    }

    internal async Task StopAsync()
    {
        var worker = Interlocked.Exchange(ref _worker, null);
        if (worker == null)
        {
            return;
        }

        _stop.Cancel();
        if (await worker is { } message)
        {
            try
            {
                await message.DeleteAsync(new RequestOptions { Timeout = 5000, RetryMode = RetryMode.AlwaysFail });
            }
            catch (Exception ex)
            {
                BotLogger.Information("Не удалось убрать статус обработки файла {MessageId} ({Type})", request, ex.GetType().Name);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop.Dispose();
    }
}
