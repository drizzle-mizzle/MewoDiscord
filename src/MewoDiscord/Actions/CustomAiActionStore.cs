using MewoDiscord.Infrastructure;

namespace MewoDiscord.Actions;

public enum CustomAiActionGate
{
    HasUserMention,

    HasMediaAttached,

    HasYoutubeLink
}

public record CustomAiAction(
    string Id,
    string Name,
    CustomAiActionGate Gate,
    string HitPrompt);

public static class CustomAiActionStore
{
    internal const string MessagePlaceholder = "{{message}}";

    private const string ActionsFolderName = "custom_ai_actions";

    private static volatile IReadOnlyList<CustomAiAction> _actions = [];

    private static HotReload? _watcher;

    private static string ActionsDirectory => Path.Combine(AppConfig.FilesDirectory, ActionsFolderName);

    // Порядок определяется именами файлов.
    public static IReadOnlyList<CustomAiAction> ByGate(CustomAiActionGate gate) =>
        [.. _actions.Where(a => a.Gate == gate)];

    public static void Load()
    {
        Reload();

        try
        {
            Directory.CreateDirectory(ActionsDirectory);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Каталог действий не создан: {Message}", ex.Message);
            return;
        }

        // Новый файл здесь — это новое действие, поэтому следим и за именами, а не только
        // за содержимым
        _watcher = HotReload.Watch(ActionsDirectory, "*.ini", Reload);

        if (_watcher == null)
        {
            BotLogger.Warning("Слежение за каталогом действий не включено");
        }
    }

    #region Internals

    private static void Reload()
    {
        try
        {
            if (!Directory.Exists(ActionsDirectory))
            {
                _actions = [];
                return;
            }

            var actions = new List<CustomAiAction>();

            // Порядок перебора действий должен быть предсказуем — сортируем по имени файла
            foreach (var path in Directory.GetFiles(ActionsDirectory, "*.ini").OrderBy(p => p, StringComparer.Ordinal))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                var action = Parse(id, File.ReadAllLines(path));

                if (action == null)
                {
                    BotLogger.Warning("Файл действия {Id} неполный или условие неизвестно", id);
                    action = _actions.FirstOrDefault(previous => previous.Id == id);
                    if (action == null)
                    {
                        continue;
                    }
                }

                actions.Add(action);
            }

            _actions = actions;
            BotLogger.Information("Загружено кастомных действий: {Count}", actions.Count);
        }
        catch (Exception ex)
        {
            BotLogger.Error("Ошибка загрузки кастомных действий: {Message}", ex.Message);
        }
    }

    internal static CustomAiAction? Parse(string id, IEnumerable<string> source)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? current = null;

        foreach (var line in source)
        {
            var trimmed = line.Trim();

            if (trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                current = [];
                sections[trimmed[1..^1].Trim()] = current;
                continue;
            }

            // Текст до первой секции — мусор, игнорируем
            current?.Add(line.TrimEnd());
        }

        var name = ReadSection(sections, "ACTION");
        var gateName = ReadSection(sections, "GATE");
        var hitPrompt = ReadSection(sections, "HIT_PROMPT");

        if (name.Length == 0 || hitPrompt.Length == 0)
        {
            return null;
        }

        if (!TryParseGate(gateName, out var gate))
        {
            return null;
        }

        return new CustomAiAction(id, name, gate, hitPrompt);
    }

    internal static bool TryParseGate(string value, out CustomAiActionGate gate)
    {
        gate = default;

        if (value.Length == 0)
        {
            return false;
        }

        var normalized = value.Trim().Replace("_", string.Empty);

        return Enum.TryParse(normalized, ignoreCase: true, out gate) && Enum.IsDefined(gate);
    }

    private static string ReadSection(Dictionary<string, List<string>> sections, string name)
    {
        if (!sections.TryGetValue(name, out var lines))
        {
            return string.Empty;
        }

        return string.Join('\n', lines).Trim();
    }

    #endregion
}
