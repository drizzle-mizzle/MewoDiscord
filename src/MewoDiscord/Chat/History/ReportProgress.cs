using Discord;
using Discord.Interactions;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.History;

public class ReportCancelButton : InteractionModuleBase<SocketInteractionContext>
{
    internal const string ButtonId = "mewo-report-cancel";

    [ComponentInteraction(ButtonId)]
    public async Task CancelAsync()
    {
        if (Context.Interaction is SocketMessageComponent component &&
            ReportProgress.TryCancel(component.Message.Id, Context.User.Id))
        {
            await DeferAsync();
            return;
        }

        await RespondAsync(embed: BotEmbeds.Warning(BotMessages.ReportCancelUnavailable()), ephemeral: true);
    }
}

internal sealed class ReportProgress : IAsyncDisposable
{
    private static readonly Dictionary<ulong, (ulong Owner, ReportJob Job)> _active = [];
    private readonly CancellationTokenSource _stop = new();
    private Task _worker = Task.CompletedTask;
    private RestUserMessage? _message;

    internal ReportProgress(ISocketMessageChannel channel, ulong request, ChannelHistory? history, ReportJob job)
    {
        if (history?.Clock is { } clock && history.RequesterId != 0)
        {
            job.OnStart = () => _worker = UpdateAsync(channel, request, history.RequesterId, clock, job);
        }
    }

    internal static void Register(ulong id, ulong owner, ReportJob job)
    {
        lock (_active)
        {
            _active.Add(id, (owner, job));
        }
    }

    internal static bool TryCancel(ulong id, ulong user)
    {
        lock (_active)
        {
            if (!_active.TryGetValue(id, out var item) || item.Owner != user)
            {
                return false;
            }

            _active.Remove(id);
            item.Job.Cancel();
            return true;
        }
    }

    private async Task UpdateAsync(ISocketMessageChannel channel, ulong request, ulong user, ChannelClock clock, ReportJob job)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Token);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), linked.Token);
            var button = new ComponentBuilder()
                .WithButton(BotMessages.ReportCancel(), ReportCancelButton.ButtonId, ButtonStyle.Secondary).Build();
            var options = new RequestOptions { Timeout = 5000, RetryMode = RetryMode.AlwaysFail };
            while (!linked.IsCancellationRequested)
            {
                if (!job.CanDeliver)
                {
                    break;
                }

                var embed = BotEmbeds.Info(BotMessages.ReportProgress(job.Read, job.Done, job.ProgressDate(clock)));
                if (_message == null)
                {
                    _message = await channel.SendMessageAsync(embed: embed, components: button, options: options,
                        allowedMentions: AllowedMentions.None, messageReference: new MessageReference(request, failIfNotExists: false));
                    Register(_message.Id, user, job);
                }
                else
                {
                    await _message.ModifyAsync(change => change.Embed = embed, options);
                }

                await Task.Delay(TimeSpan.FromSeconds(12), linked.Token);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: не удалось обновить ход сводки ({ErrorType})", ex.GetType().Name);
        }
    }

    internal async Task StopAsync()
    {
        _stop.Cancel();
        await _worker;
        if (_message != null)
        {
            lock (_active)
            {
                _active.Remove(_message.Id);
            }
        }
    }

    internal async Task<IUserMessage?> ReplaceAsync(string text, AllowedMentions allowed)
    {
        if (_message == null)
        {
            return null;
        }

        try
        {
            await _message.ModifyAsync(change =>
            {
                change.Content = text;
                change.Embeds = Array.Empty<Embed>();
                change.Components = new ComponentBuilder().Build();
                change.AllowedMentions = allowed;
            });
            var sent = _message;
            _message = null;
            return sent;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: не удалось заменить индикатор сводки ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop.Dispose();
        if (_message != null)
        {
            try
            {
                await _message.DeleteAsync();
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Чат: не удалось убрать индикатор сводки ({ErrorType})", ex.GetType().Name);
            }
        }
    }
}
