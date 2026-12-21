namespace MewoDiscord.Infrastructure;

internal sealed class BackgroundTasks
{
    private static readonly BackgroundTasks _shared = new();
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _stopping = new();
    private int _active;
    private TaskCompletionSource? _drained;

    public static void Run(Func<Task> work) => _shared.Start(work);

    public static void Run(Func<CancellationToken, Task> work) => _shared.Start(work);

    public static Task StopAsync(TimeSpan timeout) => _shared.DrainAsync(timeout);

    internal void Start(Func<CancellationToken, Task> work) => Start(() => work(_stopping.Token));

    // Синхронная часть обработчика ставит события в очередь в порядке получения.
    internal void Start(Func<Task> work)
    {
        lock (_sync)
        {
            if (_drained != null)
            {
                return;
            }

            _active++;
        }

        _ = ObserveAsync(work);
    }

    private async Task ObserveAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            BotLogger.Error("Ошибка фоновой операции: {ErrorType}", ex.GetType().Name);
        }
        finally
        {
            lock (_sync)
            {
                if (--_active == 0)
                {
                    _drained?.TrySetResult();
                }
            }
        }
    }

    internal async Task DrainAsync(TimeSpan timeout)
    {
        Task pending;

        lock (_sync)
        {
            _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            if (_active == 0)
            {
                _drained.TrySetResult();
            }

            pending = _drained.Task;
        }

        try
        {
            await Task.WhenAll(_stopping.CancelAsync(), pending).WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            BotLogger.Warning("Истекло время ожидания фоновых операций при остановке");
        }
    }
}
