using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media.Analysis;

// Все обращения к кэшу выполняются под слотом MediaWorkspace.
internal sealed class VideoCache(string root, long capacity)
{
    internal string Root { get; } = Path.GetFullPath(root);

    internal static VideoCache Create() =>
        new(AppConfig.MediaSettings.WorkDirectory, AppConfig.MediaSettings.VideoCacheMiB * 1024L * 1024);

    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly DirectoryInfo _directory = new(Path.Combine(Path.GetFullPath(root), ".mewo-video-cache"));

    internal static async Task CleanAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            await ExpireAsync();
        }
        while (await timer.WaitForNextTickAsync(stopping));
    }

    private static async Task ExpireAsync()
    {
        try
        {
            var cache = Create();
            if (!cache._directory.Exists)
            {
                return;
            }

            using var work = await MediaWorkspace.TryAcquireAsync(TimeSpan.Zero, "очищаю временные видео");
            if (work != null)
            {
                cache.Sweep(DateTime.UtcNow);
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось очистить кэш видео ({ErrorType})", ex.GetType().Name);
        }
    }

    internal string? Find(VideoSource source, DateTime now)
    {
        Sweep(now);
        var file = new FileInfo(PathFor(source));
        return file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) ? file.FullName : null;
    }

    internal string Store(VideoSource source, string input, DateTime now)
    {
        var length = new FileInfo(input).Length;
        if (length > capacity)
        {
            return input;
        }

        Sweep(now, length);
        var target = PathFor(source);
        if (File.Exists(target))
        {
            return input;
        }

        File.SetLastWriteTimeUtc(input, now);
        File.Move(input, target);
        return target;
    }

    private string PathFor(VideoSource source) =>
        Path.Combine(_directory.FullName, $"{source.MessageId}-{source.AttachmentId}.media");

    internal void Sweep(DateTime now, long reserve = 0)
    {
        _directory.Create();
        _directory.Refresh();
        if (_directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("Кэш видео не должен быть ссылкой");
        }

        var available = capacity - reserve;
        foreach (var file in _directory.EnumerateFiles("*.media").OrderByDescending(item => item.LastWriteTimeUtc))
        {
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                Path.GetFileNameWithoutExtension(file.Name).Split('-') is not [var message, var attachment] ||
                !ulong.TryParse(message, out _) || !ulong.TryParse(attachment, out _))
            {
                continue;
            }

            if (file.Length > available || now - file.LastWriteTimeUtc >= Lifetime)
            {
                file.Delete();
            }
            else
            {
                available -= file.Length;
            }
        }
    }
}
