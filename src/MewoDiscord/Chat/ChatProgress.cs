using Discord;
using Discord.Interactions;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Chat.History;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat;

public class ChatCancelButton : InteractionModuleBase<SocketInteractionContext>
{
    internal const string ButtonId = "mewo-report-cancel";

    [ComponentInteraction(ButtonId)]
    public async Task CancelAsync()
    {
        if (Context.Interaction is SocketMessageComponent component &&
            ChatProgress.TryCancel(component.Message.Id, Context.User.Id))
        {
            await DeferAsync();
            return;
        }

        await RespondAsync(embed: BotEmbeds.Warning(BotMessages.ReportCancelUnavailable()), ephemeral: true);
    }
}

internal sealed class ChatProgress : IAsyncDisposable
{
    private static readonly Dictionary<ulong, (ulong Owner, ReportJob Job)> _active = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly SemaphoreSlim _changed = new(0);
    private int _image;
    private int _disposed;
    private RestUserMessage? _message;

    internal ChatProgress(ISocketMessageChannel channel, ulong request, ulong user, ChannelClock? clock, ReportJob job, bool editing)
    {
        job.OnStart = () => _changed.Release();
        _worker = UpdateAsync(channel, request, user, clock, job, editing);
    }

    internal void ImageStarted()
    {
        if (Interlocked.Exchange(ref _image, 1) == 0)
        {
            _changed.Release();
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

    private async Task UpdateAsync(ISocketMessageChannel channel, ulong request, ulong user,
        ChannelClock? clock, ReportJob job, bool editing)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Token);
        try
        {
            if (!editing)
            {
                await _changed.WaitAsync(TimeSpan.FromSeconds(14), linked.Token);
            }

            await Task.Delay(TimeSpan.FromSeconds(job.Started ? 4 : 1), linked.Token);
            var button = new ComponentBuilder()
                .WithButton(BotMessages.ReportCancel(), ChatCancelButton.ButtonId, ButtonStyle.Secondary).Build();
            var options = new RequestOptions { Timeout = 5000, RetryMode = RetryMode.AlwaysFail };
            string? last = null;
            while (!linked.IsCancellationRequested)
            {
                if (!job.CanDeliver)
                {
                    break;
                }

                var text = job.Started && clock != null ? BotMessages.ReportProgress(job.Read, job.Done, job.ProgressDate(clock))
                    : editing ? BotMessages.ChatEditingImage()
                    : Volatile.Read(ref _image) != 0 ? BotMessages.ChatGeneratingImage()
                    : BotMessages.ChatPreparingReply();
                var embed = BotEmbeds.Loading(text);
                if (_message == null)
                {
                    _message = await channel.SendMessageAsync(embed: embed, components: button, options: options,
                        allowedMentions: AllowedMentions.None, messageReference: new MessageReference(request, failIfNotExists: false));
                    Register(_message.Id, user, job);
                }
                else if (text != last)
                {
                    await _message.ModifyAsync(change => change.Embed = embed, options);
                }

                last = text;
                await _changed.WaitAsync(job.Started ? TimeSpan.FromSeconds(12) : Timeout.InfiniteTimeSpan, linked.Token);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: не удалось обновить статус запроса ({ErrorType})", ex.GetType().Name);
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
            BotLogger.Warning("Чат: не удалось заменить статус запроса ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync();
        _stop.Dispose();
        _changed.Dispose();
        if (_message != null)
        {
            try
            {
                await _message.DeleteAsync();
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Чат: не удалось убрать статус запроса ({ErrorType})", ex.GetType().Name);
            }
        }
    }
}
