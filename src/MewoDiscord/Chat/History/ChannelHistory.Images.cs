using System.Text.RegularExpressions;
using Discord;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.History;

internal sealed partial class ChannelHistory
{
    internal const int ImageSearchLimit = 1000;
    private readonly Dictionary<string, SheetImage> _searchFiles = [];
    private readonly bool _searchEnabled = limit > 0 && !query.Contains('#') && ImageRegex().IsMatch(query);
    private bool _searched;

    internal Func<ulong, int, Task<IReadOnlyList<ChatMedia>>>? ImagePage { get; init; }

    internal bool CanSearchImages => !_searched && _searchEnabled && ImagePage != null && CanInspect &&
        Reports?.Explicit != true && (_period != null || HereRegex().IsMatch(query));

    internal bool DirectImageSearch => CanSearchImages && FindRegex().IsMatch(query);

    internal bool ImageSearchPartial { get; private set; }

    private static ChatMedia ReadSearchMedia(IMessage item)
    {
        if (item.Attachments.Count == 0 && item.Embeds.Count == 0 && item.Components.Count == 0)
        {
            return new(item.Id, [], null, false);
        }

        return ChatMedia.Read(item);
    }

    internal async Task<ChatTurn> SearchImagesAsync(ChatInputBudget budget)
    {
        if (!CanSearchImages || budget.Available(true) == 0 || CheckLocalAccess?.Invoke() == false)
        {
            return new("user", "[image search unavailable]", []);
        }

        _searched = true;
        var lower = _period == null ? 0UL : SnowflakeUtils.ToSnowflake(_period.Value.Start);
        var before = _period == null ? _current : Math.Min(_current, SnowflakeUtils.ToSnowflake(_period.Value.End));
        var scanned = 0;
        var skipped = 0;
        var status = "complete";
        var files = new List<SheetImage>();
        var capacity = Math.Min(_images, _sheets * 10);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (before > lower)
        {
            if (scanned >= ImageSearchLimit)
            {
                status = "message limit";
                break;
            }

            var count = Math.Min(DiscordConfig.MaxMessagesPerBatch, ImageSearchLimit - scanned);
            IReadOnlyList<ChatMedia> batch;
            try
            {
                if (CheckLocalAccess?.Invoke() == false)
                {
                    return new("user", "[image search unavailable]", []);
                }

                batch = await ImagePage!(before, count).WaitAsync(timeout.Token);
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Чат: поиск изображений прерван после {Count} сообщений ({ErrorType})", scanned, ex.GetType().Name);
                status = "history unavailable";
                break;
            }

            var items = batch.Where(item => item.MessageId < before).DistinctBy(item => item.MessageId)
                .OrderByDescending(item => item.MessageId).Take(count).ToArray();
            foreach (var item in items.TakeWhile(item => item.MessageId >= lower))
            {
                scanned++;
                for (var i = 0; i < Math.Min(item.Files.Count, 10); i++)
                {
                    var file = item.Files[i];
                    if (string.IsNullOrEmpty(file?.Name))
                    {
                        skipped++;
                        continue;
                    }

                    if (!ChannelMessage.IsImage(file) ||
                        file.Preview && item.Files.Any(other => !string.IsNullOrEmpty(other?.Name) && other.Video))
                    {
                        continue;
                    }

                    if (!file.Available || file.Size > _downloads.Remaining)
                    {
                        skipped++;
                        continue;
                    }

                    if (files.Count == capacity)
                    {
                        status = "image limit";
                        break;
                    }

                    files.Add(new(item.MessageId, i + 1, file.Url));
                }

                if (status != "complete")
                {
                    break;
                }
            }

            if (status != "complete" || items.Length < count || items[^1].MessageId <= lower)
            {
                break;
            }

            before = items[^1].MessageId;
        }

        var views = new List<ChatTurn>();
        foreach (var group in files.Chunk(10))
        {
            if (CheckLocalAccess?.Invoke() == false)
            {
                return new("user", "[image search unavailable]", []);
            }

            if (!CanInspect || budget.Available(true) == 0 ||
                await RenderAsync(group, group.Length, budget) is not { } sheet)
            {
                continue;
            }

            foreach (var cell in sheet.Cells)
            {
                Sources.Add(cell.MessageId);
                _searchFiles.Add($"{cell.MessageId}:{cell.Number}", cell);
            }

            views.Add(DescribeSheet(sheet, views.Count + 1));
        }

        if (CheckLocalAccess?.Invoke() == false)
        {
            return new("user", "[image search unavailable]", []);
        }

        skipped += files.Count - _searchFiles.Count;
        ImageSearchPartial = skipped > 0 || status != "complete";
        var coverage = ImageSearchPartial ? "partial" : "complete";
        BotLogger.Information("Чат: поиск картинок, сообщений {Scanned}, загружено {Loaded}, пропущено {Skipped}, итог {Status}",
            scanned, _searchFiles.Count, skipped, status);
        var header = $"[image search: this channel including before session; {coverage}; scan: {status}; newest first; " +
            $"messages scanned: {scanned}; images loaded: {_searchFiles.Count}; skipped: {skipped}]";
        return new("user", string.Join('\n', views.Select(view => view.Text).Prepend(header)),
            [.. views.SelectMany(view => view.ImageDataUrls)]);
    }

    [GeneratedRegex(@"\b(?:картинк\w*|изображени\w*|фото\w*|скрин\w*|мем(?:а|ы|ов)?|арт(?:ы|а)?|images?|pictures?|photos?|screenshots?|memes?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ImageRegex();

    [GeneratedRegex(@"\b(?:здесь|тут|(?:в|из|по)\s+(?:(?:этом|этому|этого|нашем|нашему|нашего)\s+)?(?:канал[аеу]|чат[аеу])|(?:this|the)\s+(?:channel|chat)|here)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HereRegex();

    [GeneratedRegex(@"^\s*(?:<@!?\d+>[\s,]*)?(?:(?:ну[ -]ка|пожалуйста|давай|можешь|попробуй|please|can you)[\s,]+)*(?:найди|поищи|отыщи|покажи|разыщи|найти|поискать|find|search|look for|show)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FindRegex();
}
