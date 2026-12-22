using Serilog;

namespace MewoDiscord.Infrastructure;

public static class AppConfig
{
    public static string BotToken => Get("COMMON", nameof(BotToken));
    public static ulong VoiceStatusChannelId => GetUlong("COMMON", nameof(VoiceStatusChannelId), GetUlong("COMMON", "VoiceStatusChannel"));
    public static ulong LogsChannelId => GetUlong("COMMON", nameof(LogsChannelId), GetUlong("COMMON", "LogsChannel"));

    public static ulong GeneralChatChannelId => GetUlong("COMMON", nameof(GeneralChatChannelId), GetUlong("COMMON", "GeneralChatChannel"));

    public static string LocalTimeZone => Get("COMMON", nameof(LocalTimeZone), "Europe/Kiev");

    public static string YoutubeApiKey => Get("COMMON", nameof(YoutubeApiKey));

    public static string FfmpegPath => Get("COMMON", nameof(FfmpegPath), "ffmpeg");

    public static string FfprobePath => Get("COMMON", nameof(FfprobePath), "ffprobe");

    // Набор команд и подписчиков определяется при запуске.
    public static bool UseChatGpt { get; private set; }

    public static string ChatGptProxyUrl => Get("COMMON", nameof(ChatGptProxyUrl));

    public static string ChatGptProxyApiKey => Get("COMMON", nameof(ChatGptProxyApiKey));

    public static string ChatGptManagementKey => Get("COMMON", nameof(ChatGptManagementKey));

    public static ChatGptSectionConfig ChatGptSettings { get; } = new("CHATGPT_SETTINGS");

    public static MediaSectionConfig MediaSettings { get; } = new("MEDIA");

    public record MediaSectionConfig(string SectionName)
    {
        public string YtDlpPath => Get(SectionName, nameof(YtDlpPath), "yt-dlp");

        public string WorkDirectory
        {
            get
            {
                var value = Get(SectionName, nameof(WorkDirectory));

                return value.Length > 0 ? value : Path.Combine(Path.GetTempPath(), "mewo-media");
            }
        }

        public int WorkspaceBudgetMiB => GetInt(SectionName, nameof(WorkspaceBudgetMiB), GetInt(SectionName, "BudgetMb", 3800));

        public int MaxSourceMiB => GetInt(SectionName, nameof(MaxSourceMiB), GetInt(SectionName, "MaxSourceMb", 2048));

        public bool AnalyzeVideo => GetBool(SectionName, nameof(AnalyzeVideo), true);

        public int VideoCacheMiB => Math.Clamp(GetInt(SectionName, nameof(VideoCacheMiB), 128), 0, 512);

        public bool RecognizeMusic => GetBool(SectionName, nameof(RecognizeMusic), true);

        public string MusicPythonPath => Get(SectionName, nameof(MusicPythonPath), OperatingSystem.IsWindows() ? "python" : "python3");

        public bool AnalyzeSounds => GetBool(SectionName, nameof(AnalyzeSounds), true);

        public string AudioModelsDirectory => Get(SectionName, nameof(AudioModelsDirectory), Path.Combine(AppContext.BaseDirectory, "models"));

        public int MaxDurationMinutes => GetInt(SectionName, nameof(MaxDurationMinutes), 60);

        public int DownloadTimeoutMinutes => GetInt(SectionName, nameof(DownloadTimeoutMinutes), 30);

        public int EncodeTimeoutMinutes => GetInt(SectionName, nameof(EncodeTimeoutMinutes), 20);

        public string YoutubeCookiesFile => Get(SectionName, nameof(YoutubeCookiesFile));

        public string YtDlpExtraArgs => Get(SectionName, nameof(YtDlpExtraArgs));
    }

    public record ChatGptSectionConfig(string SectionName)
    {
        public string ChatModel => Get(SectionName, "ChatModel", "gpt-5.5");

        public string InstantModel
        {
            get
            {
                var model = Get(SectionName, nameof(InstantModel));

                return model.Length > 0 ? model : ChatModel;
            }
        }

        public int MaxTokens => GetInt(SectionName, "MaxTokens", 2048);

        public bool UseWebSearch => GetBool(SectionName, nameof(UseWebSearch), false);

        public int ReportMessageLimit => Math.Clamp(GetInt(SectionName, nameof(ReportMessageLimit), 20000), 1, 20000);

        public int ChannelHistoryLimit => Math.Clamp(GetInt(SectionName, nameof(ChannelHistoryLimit), 160), 0, 200);

        public bool AutoContinue => GetBool(SectionName, nameof(AutoContinue), true);

        public bool UseVideoTool => GetBool(SectionName, nameof(UseVideoTool), true);

        public string ReasoningEffort => Get(SectionName, nameof(ReasoningEffort), "high");

        public string SystemPrompt => Get(SectionName, "SystemPrompt");
    }

    #region Internals

    internal static string FilesDirectory { get; set; } = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Files");

    internal static string StateDirectory { get; set; } = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "state");

    private static string ConfigPath => Path.Combine(FilesDirectory, "config.ini");
    private static volatile Dictionary<string, Dictionary<string, string>> _sections = [];

    private static readonly HotReload? _watcher;

    static AppConfig()
    {
        Reload();
        UseChatGpt = GetBool("COMMON", nameof(UseChatGpt), false);

        _watcher = HotReload.Watch(Path.GetDirectoryName(ConfigPath) ?? ".", Path.GetFileName(ConfigPath), Reload);
    }

    internal static string MemberNoteWriterRole(ulong guild) =>
        Get("CHATGPT_SETTINGS", $"MemberNoteWriterRoleId_{guild}", Get("CHATGPT_SETTINGS", "MemberNoteWriterRoleId"));

    public static string Get(string section, string key, string defaultValue = "") =>
        _sections.TryGetValue(section, out var dict) && dict.TryGetValue(key, out var value) ? value : defaultValue;

    public static int GetInt(string section, string key, int defaultValue = 0) =>
        int.TryParse(Get(section, key), out var result) ? result : defaultValue;

    public static ulong GetUlong(string section, string key, ulong defaultValue = 0) =>
        ulong.TryParse(Get(section, key), out var result) ? result : defaultValue;

    public static bool GetBool(string section, string key, bool defaultValue = false) =>
        bool.TryParse(Get(section, key), out var result) ? result : defaultValue;

    public static double GetDouble(string section, string key, double defaultValue = 0) =>
        double.TryParse(Get(section, key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : defaultValue;

    public static void Set(string section, string key, string value)
    {
        if (!File.Exists(ConfigPath))
        {
            return;
        }

        var lines = File.ReadAllLines(ConfigPath).ToList();
        var sectionHeader = $"[{section}]";
        var sectionIndex = lines.FindIndex(l => l.Trim().Equals(sectionHeader, StringComparison.OrdinalIgnoreCase));

        if (sectionIndex < 0)
        {
            return;
        }

        for (var i = sectionIndex + 1; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();

            // Следующая секция — ключ не найден
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                lines.Insert(i, $"{key}: {value}");
                File.WriteAllLines(ConfigPath, lines);
                return;
            }

            var colonIndex = trimmed.IndexOf(':');

            if (IniFormat.IsKey(trimmed, colonIndex) && trimmed[..colonIndex].Trim() == key)
            {
                lines[i] = $"{key}: {value}";
                File.WriteAllLines(ConfigPath, lines);
                return;
            }
        }

        // Ключ не найден, секция последняя — добавляем в конец
        lines.Add($"{key}: {value}");
        File.WriteAllLines(ConfigPath, lines);
    }

    private static void Reload()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                return;
            }

            var parsed = Parse(File.ReadAllLines(ConfigPath));
            if (!parsed.TryGetValue("COMMON", out var common) || !common.ContainsKey(nameof(BotToken)))
            {
                Log.Warning("Неполный config.ini. Продолжаю с прежними настройками");
                return;
            }

            _sections = parsed;
        }
        catch (Exception ex)
        {
            Log.Error("Ошибка при загрузке config.ini: {Message}", ex.Message);
        }
    }

    internal static Dictionary<string, Dictionary<string, string>> Parse(IEnumerable<string> source) =>
        IniFormat.Parse(source, sections: true);

    #endregion
}
