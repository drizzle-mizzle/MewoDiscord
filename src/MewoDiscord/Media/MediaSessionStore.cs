using System.Collections.Concurrent;
using System.Globalization;

using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media;

public record MediaSession(
    ulong AnchorMessageId,
    ulong ChannelId,
    ulong SourceMessageId,
    string Plan,
    DateTimeOffset UpdatedAt);

public static class MediaSessionStore
{
    internal const int MaxSessions = 200;

    private static readonly ConcurrentDictionary<ulong, MediaSession> _sessions = new();
    private static readonly Lock _fileLock = new();

    private static string FilePath => Path.Combine(AppConfig.StateDirectory, "media_sessions.txt");

    public static void Load()
    {
        try
        {
            _sessions.Clear();

            if (!File.Exists(FilePath))
            {
                return;
            }

            foreach (var session in ReadSessions(File.ReadLines(FilePath)))
            {
                _sessions[session.AnchorMessageId] = session;
            }

            BotLogger.Information("Загружено медиа-сессий: {Count}", _sessions.Count);
        }
        catch (Exception ex)
        {
            BotLogger.Error("Ошибка загрузки БД медиа-сессий: {Message}", ex.Message);
        }
    }

    public static MediaSession? FindByAnchor(ulong messageId) => _sessions.GetValueOrDefault(messageId);

    public static void Remember(
        ulong anchorMessageId,
        ulong channelId,
        ulong sourceMessageId,
        string plan,
        ulong? previousAnchorId = null)
    {
        if (previousAnchorId != null)
        {
            _sessions.TryRemove(previousAnchorId.Value, out _);
        }

        _sessions[anchorMessageId] = new MediaSession(
            anchorMessageId,
            channelId,
            sourceMessageId,
            plan,
            DateTimeOffset.UtcNow);

        Evict();
        Save();
    }

    private static void Evict()
    {
        while (_sessions.Count > MaxSessions)
        {
            var oldest = _sessions.Values.MinBy(session => session.UpdatedAt);

            if (oldest == null || !_sessions.TryRemove(oldest.AnchorMessageId, out _))
            {
                return;
            }
        }
    }

    internal static IEnumerable<MediaSession> ReadSessions(IEnumerable<string> lines) =>
        lines.Select(Parse).OfType<MediaSession>();

    internal static MediaSession? Parse(string line)
    {
        var parts = line.Split('\t', 5);

        if (parts.Length < 5
            || !ulong.TryParse(parts[0], out var anchorId)
            || !ulong.TryParse(parts[1], out var channelId)
            || !ulong.TryParse(parts[2], out var sourceId)
            || !long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            || ticks < DateTimeOffset.MinValue.UtcTicks
            || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return null;
        }

        return new MediaSession(
            anchorId,
            channelId,
            sourceId,
            parts[4],
            new DateTimeOffset(ticks, TimeSpan.Zero));
    }

    internal static string Format(MediaSession session) => string.Join(
        '\t',
        session.AnchorMessageId,
        session.ChannelId,
        session.SourceMessageId,
        session.UpdatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
        session.Plan);

    private static void Save()
    {
        lock (_fileLock)
        {
            StateFiles.WriteAtomic(FilePath, _sessions.Values.Select(Format), "БД медиа-сессий");
        }
    }
}
