using System.Collections.Concurrent;
using System.Globalization;

using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media;

public record MediaSession(
    ulong AnchorMessageId,
    ulong ChannelId,
    ulong SourceMessageId,
    string Plan,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<ulong>? SourceFileIds = null,
    ulong BatchId = 0)
{
    internal ulong GroupId => BatchId == 0 ? AnchorMessageId : BatchId;

    internal ulong SourceFileId => SourceFileIds is { Count: > 0 } ? SourceFileIds[0] : 0;
}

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

    internal static HashSet<ulong> CompletedFiles(MediaSession session, ulong legacyFileId) =>
        [.. _sessions.Values.Where(item => item.GroupId == session.GroupId && item.ChannelId == session.ChannelId &&
            item.SourceMessageId == session.SourceMessageId)
            .SelectMany(item => item.SourceFileIds ?? [legacyFileId])];

    public static void Remember(
        ulong anchorMessageId,
        ulong channelId,
        ulong sourceMessageId,
        string plan,
        ulong? previousAnchorId = null,
        IReadOnlyList<ulong>? sourceFileIds = null,
        ulong batchId = 0)
    {
        lock (_fileLock)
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
                DateTimeOffset.UtcNow,
                sourceFileIds,
                batchId);

            Evict();
            StateFiles.WriteAtomic(FilePath, _sessions.Values.Select(Format), "БД медиа-сессий");
        }
    }

    private static void Evict()
    {
        while (_sessions.Count > MaxSessions)
        {
            // Результаты одной обработки вытесняем вместе, чтобы не потерять часть уже отправленных файлов.
            var oldest = _sessions.Values.GroupBy(session => session.GroupId)
                .MinBy(group => group.Max(session => session.UpdatedAt))!;
            foreach (var session in oldest)
            {
                _sessions.TryRemove(session.AnchorMessageId, out _);
            }
        }
    }

    internal static IEnumerable<MediaSession> ReadSessions(IEnumerable<string> lines) =>
        lines.Select(Parse).OfType<MediaSession>();

    internal static MediaSession? Parse(string line)
    {
        var parts = line.Split('\t', 7);

        if (parts.Length < 5
            || parts.Length == 6
            || !ulong.TryParse(parts[0], out var anchorId)
            || !ulong.TryParse(parts[1], out var channelId)
            || !ulong.TryParse(parts[2], out var sourceId)
            || !long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            || ticks < DateTimeOffset.MinValue.UtcTicks
            || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return null;
        }

        List<ulong>? fileIds = null;
        ulong batchId = 0;
        if (parts.Length == 7)
        {
            if (!ulong.TryParse(parts[6], out batchId))
            {
                return null;
            }

            if (parts[5] != "0")
            {
                fileIds = [];
                foreach (var part in parts[5].Split(','))
                {
                    if (!ulong.TryParse(part, out var fileId) || fileId == 0)
                    {
                        return null;
                    }

                    fileIds.Add(fileId);
                }
            }
        }

        return new MediaSession(
            anchorId,
            channelId,
            sourceId,
            parts[4],
            new DateTimeOffset(ticks, TimeSpan.Zero),
            fileIds,
            batchId);
    }

    internal static string Format(MediaSession session) => string.Join(
        '\t',
        session.AnchorMessageId,
        session.ChannelId,
        session.SourceMessageId,
        session.UpdatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
        session.Plan,
        session.SourceFileIds == null ? "0" : string.Join(',', session.SourceFileIds),
        session.BatchId);
}
