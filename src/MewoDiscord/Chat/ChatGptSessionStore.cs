using System.Globalization;
using System.Text.Json;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Chat;

public static class ChatGptSessionStore
{
    internal const int MaxSessions = 20;

    internal const int RecentMessagesKept = 8;

    private static readonly Dictionary<string, SessionEntry> _sessions = [];
    private static readonly Lock _lock = new();
    private static readonly Lock _indexLock = new();

    private static DateTime _lastStamp = DateTime.MinValue;

    private static string IndexPath => Path.Combine(AppConfig.StateDirectory, "chatgpt_sessions.txt");
    private static string StateDirectory => Path.Combine(AppConfig.StateDirectory, "chatgpt_sessions");

    public sealed class SessionEntry
    {
        public required string Id { get; init; }

        public required ulong GuildId { get; init; }

        public required ulong ChannelId { get; init; }

        internal ulong StartMessageId { get; set; }

        public ulong LastMessageId { get; internal set; }

        internal volatile ConversationWindow? Conversation;
        internal Records.MemberFocus? Focus { get; set; }
        internal Records.PendingNote? PendingNote { get; set; }
        internal MessageSearch? LastSearch { get; set; }

        internal ChannelActivityLog Activity { get; } = new();

        internal List<ulong> RecentMessageIds { get; } = [];

        public DateTime UpdatedAtUtc { get; internal set; }

        public ChatGptSession Runtime { get; init; } = new();

        public SemaphoreSlim Lock { get; } = new(1, 1);

        internal Lock WriteLock { get; } = new();
    }

    public static void Load()
    {
        lock (_lock)
        {
            _sessions.Clear();

            try
            {
                if (!File.Exists(IndexPath))
                {
                    return;
                }

                var skipped = 0;
                foreach (var line in File.ReadAllLines(IndexPath))
                {
                    var entry = ParseIndexLine(line);

                    if (entry == null)
                    {
                        skipped++;
                        continue;
                    }

                    LoadState(entry);
                    _sessions[entry.Id] = entry;

                    if (entry.UpdatedAtUtc > _lastStamp)
                    {
                        _lastStamp = entry.UpdatedAtUtc;
                    }
                }

                BotLogger.Information("Загружено сессий ChatGPT: {Count}", _sessions.Count);
                if (skipped > 0)
                {
                    BotLogger.Warning("Пропущено повреждённых записей индекса ChatGPT: {Count}. Файлы истории сохранены", skipped);
                }
            }
            catch (Exception ex)
            {
                BotLogger.Error("Ошибка загрузки БД сессий ChatGPT: {Message}", ex.Message);
            }
        }
    }

    public static SessionEntry Create(ulong guildId, ulong channelId, ulong messageId)
    {
        SessionEntry entry;
        var evicted = new List<SessionEntry>();

        lock (_lock)
        {
            entry = new SessionEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                GuildId = guildId,
                ChannelId = channelId,
                StartMessageId = messageId,
                LastMessageId = messageId,
                UpdatedAtUtc = NextStamp()
            };

            _sessions[entry.Id] = entry;

            while (_sessions.Count > MaxSessions)
            {
                var oldest = _sessions.Values.MinBy(e => e.UpdatedAtUtc)!;
                _sessions.Remove(oldest.Id);
                evicted.Add(oldest);
            }
        }

        // Старую историю можно удалить только после записи индекса без неё.
        if (SaveIndex())
        {
            foreach (var old in evicted)
            {
                lock (old.WriteLock)
                {
                    DeleteStateFile(old.Id);
                }
            }
        }

        SaveState(entry, entry.UpdatedAtUtc);
        return entry;
    }

    internal static SessionEntry? FindInChannel(ulong guildId, ulong channelId, ulong messageId)
    {
        var entry = FindByMessageId(messageId);
        return entry?.GuildId == guildId && entry.ChannelId == channelId ? entry : null;
    }

    public static SessionEntry? FindByMessageId(ulong messageId)
    {
        lock (_lock)
        {
            return _sessions.Values.FirstOrDefault(e => e.LastMessageId == messageId);
        }
    }

    public static SessionEntry? FindLastActive(ulong channelId)
    {
        lock (_lock)
        {
            return _sessions.Values.Where(e => e.ChannelId == channelId).MaxBy(e => e.UpdatedAtUtc);
        }
    }

    public static bool HasSessions(ulong channelId)
    {
        lock (_lock)
        {
            return _sessions.Values.Any(e => e.ChannelId == channelId);
        }
    }

    public static void Rebind(SessionEntry entry, ulong newLastMessageId) =>
        Rebind(entry, newLastMessageId, null);

    internal static void Rebind(SessionEntry entry, ulong newLastMessageId, Action<string, string>? write)
    {
        DateTime version;
        lock (_lock)
        {
            if (_sessions.GetValueOrDefault(entry.Id) != entry)
            {
                return;
            }

            if (entry.LastMessageId != 0)
            {
                entry.RecentMessageIds.Add(entry.LastMessageId);

                while (entry.RecentMessageIds.Count > RecentMessagesKept)
                {
                    entry.RecentMessageIds.RemoveAt(0);
                }
            }

            entry.LastMessageId = newLastMessageId;
            version = entry.UpdatedAtUtc = NextStamp();
        }

        SaveIndex();
        SaveState(entry, version, write);
    }

    public static bool IsKnownMessage(ulong channelId, ulong messageId)
    {
        lock (_lock)
        {
            return _sessions.Values.Any(e => e.ChannelId == channelId
                && (e.LastMessageId == messageId || e.RecentMessageIds.Contains(messageId)));
        }
    }

    public static IReadOnlyList<SessionEntry> All()
    {
        lock (_lock)
        {
            return [.. _sessions.Values.OrderByDescending(e => e.UpdatedAtUtc)];
        }
    }

    #region Internals

    // Версия строго возрастает даже при совпадении системных меток времени.
    private static DateTime NextStamp()
    {
        var now = DateTime.UtcNow;

        if (now <= _lastStamp)
        {
            now = _lastStamp.AddTicks(1);
        }

        _lastStamp = now;
        return now;
    }

    // У старых записей нет шестого поля с недавними сообщениями.
    internal static SessionEntry? ParseIndexLine(string line)
    {
        var parts = line.Trim().Split('|');

        if (parts.Length is not (5 or 6) || parts[0].Length == 0
            || !parts[0].All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
        {
            return null;
        }

        if (!ulong.TryParse(parts[1], out var guildId)
            || !ulong.TryParse(parts[2], out var channelId)
            || !ulong.TryParse(parts[3], out var messageId))
        {
            return null;
        }

        if (!DateTime.TryParse(parts[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var updatedAt))
        {
            return null;
        }

        var entry = new SessionEntry
        {
            Id = parts[0],
            GuildId = guildId,
            ChannelId = channelId,
            StartMessageId = messageId,
            LastMessageId = messageId,
            UpdatedAtUtc = updatedAt
        };

        if (parts.Length == 6)
        {
            foreach (var recent in parts[5].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (ulong.TryParse(recent, out var recentId))
                {
                    entry.RecentMessageIds.Add(recentId);
                }
            }
        }

        return entry;
    }

    private static bool SaveIndex()
    {
        lock (_indexLock)
        {
            string[] lines;
            lock (_lock)
            {
                lines = [.. _sessions.Values.Select(e =>
                    $"{e.Id}|{e.GuildId}|{e.ChannelId}|{e.LastMessageId}|{e.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture)}|{string.Join(',', e.RecentMessageIds)}")];
            }

            return StateFiles.WriteAtomic(IndexPath, lines, "индекса сессий ChatGPT");
        }
    }

    internal static bool IsCurrent(SessionEntry entry)
    {
        lock (_lock)
        {
            return _sessions.GetValueOrDefault(entry.Id) == entry;
        }
    }

    internal static void SaveMemory(SessionEntry entry) => SaveState(entry, entry.UpdatedAtUtc);

    private static void SaveState(SessionEntry entry, DateTime version, Action<string, string>? write = null)
    {
        lock (entry.WriteLock)
        {
            lock (_lock)
            {
                if (_sessions.GetValueOrDefault(entry.Id) != entry || entry.UpdatedAtUtc != version)
                {
                    return;
                }
            }

            WriteState(entry, write);
        }
    }

    private static void WriteState(SessionEntry entry, Action<string, string>? write)
    {
        try
        {
            var dto = new SessionFileDto
            {
                StartMessageId = entry.StartMessageId,
                Videos = entry.Runtime.Videos,
                Memory = entry.Runtime.Memory.Snapshot(),
                ImageChannels = entry.Runtime.ImageChannels,
                TotalTurns = entry.Runtime.TotalTurns,
                Turns = [.. entry.Runtime.History.Select(t => new TurnDto { Role = t.Role, Text = t.Text, Images = [.. t.ImageDataUrls], Trace = t.Trace })],
                LastImage = entry.Runtime.LastImage == null
                    ? null
                    : new ImageDto
                    {
                        Mime = entry.Runtime.LastImage.MimeType,
                        RevisedPrompt = entry.Runtime.LastImage.RevisedPrompt,
                        Content = entry.Runtime.LastImage.Content
                    }
            };

            var path = Path.Combine(StateDirectory, entry.Id + ".json");
            var json = JsonSerializer.Serialize(dto);
            if (write != null)
            {
                write(path, json);
            }
            else
            {
                StateFiles.WriteAtomic(path, json, $"состояния сессии ChatGPT {entry.Id}");
            }
        }
        catch (Exception ex)
        {
            BotLogger.Error("Ошибка сборки состояния сессии ChatGPT {Id}: {Message}", entry.Id, ex.Message);
        }
    }

    private static void LoadState(SessionEntry entry)
    {
        var path = Path.Combine(StateDirectory, entry.Id + ".json");

        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var dto = JsonSerializer.Deserialize<SessionFileDto>(File.ReadAllText(path));

            if (dto == null)
            {
                return;
            }

            // Для старых сессий нижняя граница — последний известный ответ на момент обновления.
            if (dto.StartMessageId > 0 && dto.StartMessageId <= entry.LastMessageId)
            {
                entry.StartMessageId = dto.StartMessageId;
            }

            if (dto.Videos is { Sources.Length: > 0 and <= 2 } videos &&
                videos.Active >= 0 && videos.Active < videos.Sources.Length &&
                videos.Sources.All(source => source is { AttachmentId: > 0, MessageId: > 0, FileName: not null }))
            {
                entry.Runtime.Videos = videos;
            }

            entry.Runtime.Memory.Restore(dto.Memory);
            entry.Runtime.ImageChannels = dto.ImageChannels ?? [];

            foreach (var turn in dto.Turns ?? [])
            {
                if (turn.Role is "user" or "assistant" && turn.Text != null &&
                    (turn.Trace == null || turn.Trace is { Channels: not null, Sources: not null }))
                {
                    entry.Runtime.Append(new ChatGptClient.ChatTurn(turn.Role, turn.Text, turn.Images ?? [], Trace: turn.Trace));
                }
            }

            // Append посчитал восстановленные ходы, но история обрезана — счётчик из файла
            // помнит и вытесненные. У сессий, сохранённых до появления поля, его нет
            entry.Runtime.TotalTurns = Math.Max(dto.TotalTurns, entry.Runtime.TotalTurns);

            if (dto.LastImage?.Content != null && dto.LastImage.Mime != null)
            {
                entry.Runtime.LastImage = new ChatGptClient.GeneratedImage(dto.LastImage.Content, dto.LastImage.Mime, dto.LastImage.RevisedPrompt);
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Состояние сессии ChatGPT {Id} не восстановлено ({Message}) — история будет пустой", entry.Id, ex.Message);
        }
    }

    private static void DeleteStateFile(string id)
    {
        try
        {
            var path = Path.Combine(StateDirectory, id + ".json");

            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось удалить состояние сессии ChatGPT {Id}: {Message}", id, ex.Message);
        }
    }

    private class SessionFileDto
    {
        public ulong StartMessageId { get; init; }

        public int TotalTurns { get; init; }

        public List<TurnDto>? Turns { get; init; }

        public MemoryState? Memory { get; init; }

        public ulong[]? ImageChannels { get; init; }

        public VideoContext? Videos { get; init; }

        public ImageDto? LastImage { get; init; }
    }

    private class TurnDto
    {
        public string? Role { get; init; }

        public string? Text { get; init; }

        public List<string>? Images { get; init; }

        public TurnTrace? Trace { get; init; }
    }

    private class ImageDto
    {
        public string? Mime { get; init; }

        public string? RevisedPrompt { get; init; }

        public byte[]? Content { get; init; }
    }

    #endregion
}
