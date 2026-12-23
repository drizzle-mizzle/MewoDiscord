using System.Text.RegularExpressions;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.History;

internal sealed record ImageTile(string Label, ulong MessageId, int Number, ulong FileId, ulong ChannelId = 0)
{
    internal string Key => $"{MessageId}:{Number}";
}

internal sealed partial class ChannelHistory
{
    private readonly Dictionary<string, ImageTile> _labels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SheetImage> _shown = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong, ChatMedia?> _refreshed = [];

    internal List<ImageTile> Tiles { get; } = [];

    internal ImageTile[] LastTiles { get; private set; } = [];

    private void RestoreTiles(IReadOnlyList<ChatTurn> turns)
    {
        if (!_historyEnabled || CheckLocalAccess?.Invoke() == false)
        {
            return;
        }

        var visible = Directory?.SnapshotAccess();
        foreach (var turn in turns.TakeLast(MaxHistoryTurns))
        {
            if (turn is not { Role: "assistant", Trace: { Tiles: { Length: <= 12 } tiles } trace } ||
                context != null && (trace.Requester == null || !context.Accepts(trace.Requester.Value, trace.At, trace.ReplyId ?? 0)) ||
                trace.Channels.Length > 0 && (visible == null || !trace.Channels.All(visible)))
            {
                continue;
            }

            foreach (var tile in tiles)
            {
                if (tile is { Label.Length: 3 or 4, FileId: > 0, MessageId: > 0, Number: >= 1 and <= 10 } &&
                    tile.MessageId < _current && (tile.ChannelId == 0 || tile.ChannelId == channelId ||
                        trace.Channels.Contains(tile.ChannelId) && Reports?.Explicit == true && Reports.Selection.Includes(tile.ChannelId)))
                {
                    _labels[tile.Label] = tile;
                }
            }

            LastTiles = [.. tiles.Where(tile => tile != null && _labels.GetValueOrDefault(tile.Label) == tile)];
        }
    }

    private string NextPrefix()
    {
        const string Letters = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        var used = _labels.Keys.Select(key => key[..2]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; ; i++)
        {
            var prefix = $"{Letters[i / Letters.Length]}{Letters[i % Letters.Length]}";
            if (!used.Contains(prefix))
            {
                return prefix;
            }
        }
    }

    private ChatTurn DescribeSheet(ImageSheet sheet)
    {
        var lines = new List<string>
        {
            $"[image sheet {sheet.Prefix}, row-major, {sheet.Columns} columns; cite the printed label as [[photo:LABEL]]]"
        };
        foreach (var (index, cell) in sheet.Cells.Index())
        {
            var label = $"{sheet.Prefix}{index + 1}";
            var origin = _labels.Values.FirstOrDefault(item => item.MessageId == cell.MessageId)?.ChannelId ?? SourceChannel(cell.MessageId);
            var tile = new ImageTile(label, cell.MessageId, cell.Number, cell.FileId, origin == channelId ? 0 : origin);
            Tiles.Add(tile);
            _labels.Add(label, tile);
            _shown.Add(label, cell);
            Sources.Add(cell.MessageId);
            lines.Add($"[tile {label}]" + (cell.AuthorId == 0 ? "" : $" [user {cell.AuthorId}]"));
        }

        return new("user", string.Join('\n', lines), [BuildDataUrl("image/jpeg", sheet.Jpeg)]);
    }

    private async Task<SheetImage?> SelectImageAsync(string key)
    {
        if (CheckLocalAccess?.Invoke() == false)
        {
            return null;
        }

        if (_shown.TryGetValue(key, out var shown) || _searchFiles.TryGetValue(key, out shown))
        {
            return shown;
        }

        var tile = _labels.GetValueOrDefault(key) ?? _labels.Values.LastOrDefault(item => item.Key == key);
        if (tile == null)
        {
            return await FileAsync(key) is { } source && ChannelMessage.IsImage(source.File) && source.File.Available
                ? new(source.Message.Id, source.Index, source.File.Url, source.Message.AuthorId, source.File.Id) : null;
        }

        // Для старых сообщений доступен только показанный файл. Текст в кэш read_messages не попадает.
        if (!_refreshed.TryGetValue(tile.MessageId, out var media))
        {
            if (_lookups == 0)
            {
                return null;
            }

            _lookups--;
            try
            {
                var fresh = tile.ChannelId == 0 ? await message(tile.MessageId) :
                    FetchSource != null && Directory?.Track([tile.ChannelId]) == true
                        ? await FetchSource(tile.ChannelId, tile.MessageId) : null;
                media = fresh?.Id == tile.MessageId && fresh.Media.MessageId == tile.MessageId &&
                    (tile.ChannelId == 0 || tile.ChannelId == fresh.ChannelId && Directory?.CanDeliver == true)
                    ? fresh.Media with { AuthorId = fresh.AuthorId } : null;
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Чат: повторное чтение изображения не удалось ({ErrorType})", ex.GetType().Name);
            }

            _refreshed[tile.MessageId] = media;
        }

        if (media == null || CheckLocalAccess?.Invoke() == false)
        {
            return null;
        }

        var index = media.Files.FindIndex(file => file?.Id == tile.FileId);
        if (index is < 0 or >= 10 || media.Files[index] is not { Available: true } file || !ChannelMessage.IsImage(file))
        {
            return null;
        }

        return new(tile.MessageId, index + 1, file.Url, media.AuthorId, file.Id);
    }

    internal string ResolveImageLinks(string text)
    {
        return PhotoMarkerRegex().Replace(text, match =>
        {
            if (!_labels.TryGetValue(match.Groups[2].Value, out var tile) || CheckLocalAccess?.Invoke() == false)
            {
                return BotMessages.ChatGptImageSourceUnknown();
            }

            if (_refreshed.TryGetValue(tile.MessageId, out var media))
            {
                var index = media?.Files.FindIndex(file => file?.Id == tile.FileId) ?? -1;
                if (index is < 0 or >= 10)
                {
                    return BotMessages.ChatGptImageSourceUnknown();
                }

                tile = tile with { Number = index + 1 };
            }

            if (tile.ChannelId != 0 && Directory?.Track([tile.ChannelId]) != true)
            {
                return BotMessages.ChatGptImageSourceUnknown();
            }

            var reference = $"[[file:{tile.Key}]][[tile:{tile.Label}]]";
            if (match.Groups[1].Value.Equals("seen", StringComparison.OrdinalIgnoreCase))
            {
                return reference;
            }

            var link = $"{LinkPrefix}{(tile.ChannelId == 0 ? channelId : tile.ChannelId)}/{tile.MessageId}";
            return BotMessages.ChatGptImageSource(tile.Number, link) + reference;
        });
    }

    [GeneratedRegex(@"\[\[(photo|seen):([^\]\r\n]{1,32})\]\]", RegexOptions.IgnoreCase)]
    private static partial Regex PhotoMarkerRegex();
}
