namespace MewoDiscord.Infrastructure;

internal sealed class HotReload : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;
    private readonly Lock _gate = new();
    private const int SettleDelayMs = 150;
    private bool _disposed;

    private HotReload(string directory, string filter, Action reload)
    {
        _watcher = new FileSystemWatcher(directory, filter)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };
        _timer = new Timer(_ =>
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    try
                    {
                        reload();
                    }
                    catch (Exception ex)
                    {
                        BotLogger.Warning("Не удалось обновить {Filter}: {Type}", filter, ex.GetType().Name);
                    }
                }
            }
        });

        _watcher.Changed += Schedule;
        _watcher.Created += Schedule;
        _watcher.Deleted += Schedule;
        _watcher.Renamed += Schedule;
        _watcher.Error += (_, e) => BotLogger.Warning("Ошибка наблюдения за {Filter}: {Type}", filter, e.GetException().GetType().Name);
    }

    internal static HotReload? Watch(string directory, string filter, Action reload)
    {
        HotReload? subscription = null;
        try
        {
            subscription = new HotReload(directory, filter, reload);
            subscription._watcher.EnableRaisingEvents = true;
            return subscription;
        }
        catch (Exception ex)
        {
            subscription?.Dispose();
            BotLogger.Warning("Не удалось включить наблюдение за {Filter}: {Type}", filter, ex.GetType().Name);
            return null;
        }
    }

    private void Schedule(object sender, FileSystemEventArgs args)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _timer.Change(SettleDelayMs, Timeout.Infinite);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer.Dispose();
        }

        _watcher.Dispose();
    }
}
