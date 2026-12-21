using MewoDiscord.Infrastructure;

namespace MewoDiscord.Voice;

public static class ChannelNameStore
{
    // Читатели видят только последнюю успешно сохранённую версию.
    private static volatile Dictionary<ulong, string> _names = [];
    private static readonly Lock _fileLock = new();

    private static string FilePath => Path.Combine(AppConfig.StateDirectory, "voice_channels.txt");

    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                _names = [];
                return;
            }

            var names = new Dictionary<ulong, string>();

            foreach (var line in File.ReadAllLines(FilePath))
            {
                var trimmed = line.Trim();
                var colonIndex = trimmed.IndexOf(':');

                if (colonIndex <= 0)
                {
                    continue;
                }

                // Двоеточие в имени безопасно: разбираем только по первому
                if (!ulong.TryParse(trimmed[..colonIndex].Trim(), out var channelId))
                {
                    continue;
                }

                var name = trimmed[(colonIndex + 1)..].Trim();

                if (name.Length > 0)
                {
                    names[channelId] = name;
                }
            }

            _names = names;
            BotLogger.Information("БД имён каналов загружена ({Count} записей)", names.Count);
        }
        catch (Exception ex)
        {
            BotLogger.Error("Ошибка загрузки БД имён каналов: {Message}", ex.Message);
        }
    }

    public static string? GetOriginalName(ulong channelId) =>
        _names.TryGetValue(channelId, out var name) ? name : null;

    public static bool Remember(ulong channelId, string originalName)
    {
        lock (_fileLock)
        {
            var names = new Dictionary<ulong, string>(_names) { [channelId] = originalName };
            return Save(names);
        }
    }

    public static void Forget(ulong channelId)
    {
        lock (_fileLock)
        {
            var names = new Dictionary<ulong, string>(_names);

            if (names.Remove(channelId))
            {
                Save(names);
            }
        }
    }

    public static IReadOnlyCollection<(ulong ChannelId, string OriginalName)> All() =>
        _names.Select(pair => (pair.Key, pair.Value)).ToList();

    private static bool Save(Dictionary<ulong, string> names)
    {
        var lines = names.Select(pair => $"{pair.Key}: {pair.Value}");

        if (!StateFiles.WriteAtomic(FilePath, lines, "БД имён каналов"))
        {
            return false;
        }

        _names = names;
        return true;
    }
}
