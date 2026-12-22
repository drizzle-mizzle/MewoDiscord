using System.Globalization;
using Discord;

namespace MewoDiscord.Chat.History;

internal sealed record MessageMatches(IReadOnlyList<ChannelMessage> Items, int Total, bool Indexing = false);

internal sealed partial class ChannelHistory
{
    private const int SearchPageSize = 10;
    private const int AroundSize = 11;
    private readonly Dictionary<ulong, (ulong After, ulong Before)> _anchors = [];
    private HistoryPeriod? _searchDates;

    internal Func<SearchGuildMessages, Task<MessageMatches>>? SearchPage { get; init; }
    internal Func<ulong, int, Task<IReadOnlyList<ChannelMessage>>>? AroundPage { get; init; }
    internal int SearchesLeft { get; private set; } = 4;
    internal int WindowsLeft { get; private set; } = 4;
    internal bool CanSearchMessages => SearchPage != null && SearchesLeft > 0 && _remaining > 0;
    internal bool CanReadAround => AroundPage != null && WindowsLeft > 0 && _remaining > 0 && _anchors.Count > 0;

    private ulong SearchAuthor(string author) => author == "self" ? RequesterId :
        ulong.TryParse(author, out var number) ? number : ResolveAuthor?.Invoke(author.TrimStart('@')) ?? 0;

    internal static async Task<GuildMessageSearchData> SearchDiscordAsync(IGuild guild, SearchGuildMessages filters, CancellationToken token)
    {
        var result = await guild.SearchMessagesAsync(filters, CacheMode.CacheOnly, HistoryOptions(token));
        if (result.IndexNotYetAvailable && result.RetryAfter is null or <= 5)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, result.RetryAfter ?? 1)), token);
            result = await guild.SearchMessagesAsync(filters, CacheMode.CacheOnly, HistoryOptions(token));
        }

        return result;
    }

    internal async Task<string> SearchMessagesAsync(string? content, string? from, string? through, string? author, int offset)
    {
        if (!CanSearchMessages || CheckLocalAccess?.Invoke() == false)
        {
            return "[message search unavailable]";
        }

        content = content?.Trim();
        if (content is not { Length: >= 2 and <= 100 } || content.Any(char.IsControl) || offset is < 0 or > 9975)
        {
            return "[invalid message search arguments]";
        }

        var after = 0UL;
        var before = _current;
        if (_period is { } period)
        {
            after = LowerBound(period.Start);
            before = Math.Min(before, SnowflakeUtils.ToSnowflake(period.End));
        }

        var dates = _searchDates;
        if (from != null || through != null)
        {
            dates = clock?.SearchPeriod(from, through);
            if (dates == null)
            {
                return "[invalid message search dates]";
            }
        }

        if (dates is { } selected)
        {
            after = Math.Max(after, LowerBound(selected.Start));
            before = Math.Min(before, SnowflakeUtils.ToSnowflake(selected.End));
        }

        if (after + 1 >= before)
        {
            return "[invalid message search dates]";
        }

        var count = Math.Min(_remaining, SearchPageSize);
        var filters = new SearchGuildMessages
        {
            // Discord.Net 3.20.1 подставляет content в строку запроса без экранирования.
            Content = Uri.EscapeDataString(content),
            ChannelIds = new[] { channelId },
            MaxMessageId = before,
            Limit = count,
            Offset = offset,
            SortAlgorithm = SortAlgorithm.Timestamp,
            SortDirection = SortDirection.Descending
        };
        if (after > 0)
        {
            filters.MinMessageId = after;
        }

        ulong? authorId = null;
        if (author != null)
        {
            authorId = SearchAuthor(author);
            if (authorId == 0)
            {
                return "[message search author unavailable or ambiguous]";
            }

            filters.AuthorIds = new[] { authorId.Value };
        }

        _searchDates = dates;
        SearchesLeft--;
        var page = await SearchPage!(filters);
        if (CheckLocalAccess?.Invoke() == false)
        {
            return "[message search unavailable]";
        }

        var hits = page.Items.Where(item => item.Id > after && item.Id < before && (authorId == null || item.AuthorId == authorId))
            .DistinctBy(item => item.Id).OrderByDescending(item => item.Id).Take(count).ToArray();
        if (page.Indexing && hits.Length == 0)
        {
            SearchesLeft = 0;
            return "[message index not ready; search incomplete]";
        }

        var rows = new List<string>();
        foreach (var hit in hits)
        {
            CacheSearchMessage(hit, after, before);
            var startIndex = Math.Max(0, hit.Text.IndexOf(content, StringComparison.OrdinalIgnoreCase) - 60);
            if (startIndex > 0 && char.IsLowSurrogate(hit.Text[startIndex]))
            {
                startIndex--;
            }

            var excerpt = startIndex > 0 ? hit with { Text = "…" + hit.Text[startIndex..] } : hit;
            rows.Add($"{excerpt.Describe(false, clock, 560)} [link: {LinkPrefix}{channelId}/{hit.Id}]");
        }

        var next = offset + count;
        var more = page.Total > next && next <= 9975 ? $"; next offset: {next}" : "";
        var status = page.Indexing ? "; indexing, incomplete" : "";
        var range = clock == null || dates == null && _period == null ? "" :
            $"; {clock.Format(SnowflakeUtils.FromSnowflake(after + 1))} to {clock.Format(SnowflakeUtils.FromSnowflake(before))}, end exclusive";
        return $"[message search: {hits.Length} hits; newest first; approximate total: {page.Total}{more}{range}{status}]\n" +
            string.Join('\n', rows);

        static ulong LowerBound(DateTimeOffset date)
        {
            var id = SnowflakeUtils.ToSnowflake(date);
            return id > 0 ? id - 1 : 0;
        }
    }

    internal async Task<string> ReadAroundAsync(string? id)
    {
        if (!CanReadAround || CheckLocalAccess?.Invoke() == false ||
            !ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var anchor) ||
            !_anchors.TryGetValue(anchor, out var range))
        {
            return "[search anchor unavailable]";
        }

        WindowsLeft--;
        var count = Math.Min(AroundSize, _remaining + 1);
        var items = await AroundPage!(anchor, count);
        if (CheckLocalAccess?.Invoke() == false || items.FirstOrDefault(item => item.Id == anchor) is not { } center)
        {
            return "[search anchor unavailable]";
        }

        var rows = new List<string>();
        foreach (var item in items.Where(item => item.Id > range.After && item.Id < range.Before && item.Id != anchor)
            .DistinctBy(item => item.Id).Take(count - 1).Append(center).OrderBy(item => item.Id))
        {
            CacheSearchMessage(item, range.After, range.Before);
            rows.Add($"{item.Describe(false, clock, 560)} [link: {LinkPrefix}{channelId}/{item.Id}]");
        }

        Sources.Add(anchor);
        return $"[around message {anchor}; oldest first; all authors]\n" + string.Join('\n', rows);
    }

    private void CacheSearchMessage(ChannelMessage item, ulong after, ulong before)
    {
        if (!_anchors.ContainsKey(item.Id))
        {
            _remaining--;
        }

        _anchors[item.Id] = (after, before);
        _messages[item.Id] = item;
    }
}
