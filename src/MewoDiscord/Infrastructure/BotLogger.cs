using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;
using Serilog;
using Serilog.Events;

namespace MewoDiscord.Infrastructure;

internal enum FailureKind
{
    XPreview,
    TelegramPreview,
    YoutubePreview,
    Music,
    Chat,
    Action,
    Delivery,
    Interaction,
    Startup,
    Storage,
    Audit,
    AccessCheck,
    AccessDenied,
    ScopeViolation,
    ForeignButton,
    Publication,
    Voice
}

internal sealed class FailureGate
{
    private readonly Dictionary<FailureKind, DateTime> _sent = [];
    private readonly Lock _lock = new();

    internal bool TrySend(FailureKind kind, DateTime now)
    {
        lock (_lock)
        {
            if (_sent.TryGetValue(kind, out var last) && now - last < TimeSpan.FromMinutes(1))
            {
                return false;
            }

            _sent[kind] = now;
            return true;
        }
    }
}

public static partial class BotLogger
{
    private const string CommandsThreadKey = "commands";
    private const string AccessThreadKey = "access";

    internal const string ChatGptThreadKey = "CHATGPT";

    private static DiscordSocketClient? _client;
    private static ulong _channelId;
    private static bool _startupAnnounced;

    private static readonly FailureGate _failures = new();
    private static readonly ConcurrentDictionary<string, IThreadChannel> _threads = new();

    public static void SetClient(DiscordSocketClient client)
    {
        _client = client;
        _channelId = AppConfig.LogsChannelId;
    }

    public static async Task InitializeSessionAsync()
    {
        if (_client is null || _channelId == 0)
        {
            return;
        }

        if (_client.GetChannel(_channelId) is not ITextChannel channel)
        {
            throw new InvalidOperationException("Канал журнала недоступен");
        }

        // Ready может повториться после частичного создания журнала.
        if (!_startupAnnounced)
        {
            var chatGptStatus = AppConfig.UseChatGpt ? "включён ✅" : "выключен ❌";
            var startEmbed = new EmbedBuilder()
                .WithTitle("Бот запущен")
                .WithDescription($"Сессия: {GetLocalNow():yyyy-MM-dd HH:mm:ss}\nChatGPT: {chatGptStatus}")
                .WithColor(Color.Green)
                .WithCurrentTimestamp()
                .Build();

            await channel.SendMessageAsync(embed: startEmbed);
            _startupAnnounced = true;
        }

        if (!_threads.ContainsKey(CommandsThreadKey))
        {
            _threads[CommandsThreadKey] = await channel.CreateThreadAsync("Слеш-команды", ThreadType.PublicThread);
        }

        if (AppConfig.UseChatGpt)
        {
            if (!_threads.ContainsKey(AccessThreadKey))
            {
                try
                {
                    _threads[AccessThreadKey] = await channel.CreateThreadAsync("Доступ к каналам", ThreadType.PublicThread);
                }
                catch (Exception ex)
                {
                    Warning("Ветка аудита недоступна ({Type})", ex.GetType().Name);
                }
            }

            if (!_threads.TryGetValue(ChatGptThreadKey, out var thread))
            {
                thread = await channel.CreateThreadAsync("ChatGPT", ThreadType.PublicThread);
                _threads[ChatGptThreadKey] = thread;
            }

            var cfg = AppConfig.ChatGptSettings;
            await thread.SendMessageAsync($"Модель: {cfg.ChatModel}\nЛимит токенов: {cfg.MaxTokens}",
                allowedMentions: AllowedMentions.None);
        }

        Log.Information("Журнал готов. Веток: {ThreadCount}", _threads.Count);
    }

    public static void Information(string template, params object[] args)
    {
        Log.Information(template, args);
    }

    public static void Warning(string template, params object[] args)
    {
        Log.Warning(template, args);
    }

    public static void Error(string template, params object[] args)
    {
        Log.Error(template, args);
    }

    public static void Error(Exception? exception, string template, params object[] args)
    {
        Log.Error(exception, template, args);
    }

    public static void Write(LogEventLevel level, Exception? exception, string template, params object[] args)
    {
        Log.Write(level, exception, template, args);
    }

    // В Discord передаём только итоговые ошибки с ID и кодами, без текстов исключений.
    internal static void ReportFailure(FailureKind kind, string template, params object[] args)
    {
        Error(template, args);
        if (_channelId == 0 || _client?.GetChannel(_channelId) is not ITextChannel channel ||
            !_failures.TrySend(kind, DateTime.UtcNow))
        {
            return;
        }

        var text = $"⚠️ {RenderTemplate(template, args)}";
        BackgroundTasks.Run(() => channel.SendMessageAsync(text, allowedMentions: AllowedMentions.None));
    }

    internal static async Task SendAuditAsync(ulong guildId, Func<bool, string> format)
    {
        if (!_threads.TryGetValue(AccessThreadKey, out var thread) ||
            _client?.GetChannel(_channelId) is not SocketTextChannel channel || channel.Guild.Id != guildId)
        {
            return;
        }

        var guild = channel.Guild;
        var users = guild.Users;
        var adminOnly = Program.GuildMembersEnabled && guild.IsConnected && guild.HasAllMembers &&
            users.Count > 0 && users.Count == guild.MemberCount && users.All(user => user.Id == guild.CurrentUser.Id ||
                ((IGuildUser)user).RoleIds.All(id => guild.GetRole(id) != null) &&
                (user.GuildPermissions.Administrator || !user.GetPermissions(channel).ViewChannel));
        await thread.SendMessageAsync(format(adminOnly), allowedMentions: AllowedMentions.None);
    }

    public static void LogCommand(string template, params object[] args)
    {
        Log.Information(template, args);
        SendToThread(CommandsThreadKey, template, args);
    }

    public static void LogAi(string configName, string template, params object[] args)
    {
        Log.Information(template, args);
        SendToThread(configName, template, args);
    }

    private static void SendToThread(string threadKey, string template, object[] args)
    {
        if (!_threads.TryGetValue(threadKey, out var thread))
        {
            return;
        }

        BackgroundTasks.Run(async () =>
        {
            var text = $"`[{GetLocalNow():HH:mm:ss}]` {RenderTemplate(template, args)}";

            foreach (var chunk in SplitMessage(text))
            {
                await thread.SendMessageAsync(chunk, allowedMentions: AllowedMentions.None);
            }
        });
    }

    internal static List<string> SplitMessage(string text, int maxLength = 2000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);
        var parts = new List<string>();
        var remaining = text.AsSpan();

        while (!remaining.IsEmpty)
        {
            var length = remaining.Length;

            if (length > maxLength)
            {
                var lineBreak = remaining[..maxLength].LastIndexOf('\n');
                length = lineBreak > 0 ? lineBreak : TextBoundary(remaining, maxLength);
            }

            if (!remaining[..length].IsWhiteSpace())
            {
                parts.Add(remaining[..length].ToString());
            }

            remaining = remaining[length..].TrimStart('\n');
        }

        return parts;
    }

    private static int TextBoundary(ReadOnlySpan<char> text, int limit)
    {
        // Для проверки границы достаточно следующей кодовой точки.
        if (text.Length - limit > 2)
        {
            text = text[..(limit + 2)];
        }

        var offset = 0;

        while (offset < limit)
        {
            var next = offset + StringInfo.GetNextTextElementLength(text[offset..]);

            if (next > limit)
            {
                break;
            }

            offset = next;
        }

        if (offset > 0)
        {
            return offset;
        }

        // Одна графема длиннее лимита. Сохраняем хотя бы целые кодовые точки.
        var end = char.IsSurrogatePair(text[limit - 1], text[limit]) ? limit - 1 : limit;
        return end > 0 ? end : throw new ArgumentOutOfRangeException(nameof(limit));
    }

    private static string RenderTemplate(string template, object[] args)
    {
        if (args.Length == 0)
        {
            return template;
        }

        var index = 0;

        return TemplatePlaceholder().Replace(template, match =>
        {
            if (index < args.Length)
            {
                return args[index++]?.ToString() ?? string.Empty;
            }

            return match.Value;
        });
    }

    private static DateTime GetLocalNow()
    {
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(AppConfig.LocalTimeZone);
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
        }
        catch
        {
            return DateTime.UtcNow;
        }
    }

    [GeneratedRegex(@"\{[A-Za-z_]\w*\}")]
    private static partial Regex TemplatePlaceholder();
}
