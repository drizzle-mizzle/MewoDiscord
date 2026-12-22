using System.Globalization;
using Discord;

namespace MewoDiscord.Chat.History;

internal sealed record MessageMatches(IReadOnlyList<ChannelMessage> Items, int Total, bool Indexing = false);

internal sealed partial class ChannelHistory
{
    private const int SearchPageSize = 10;
    private const int ChannelsPerRequest = 125;
    private const int AroundSize = 11;
    private readonly Dictionary<ulong, (ulong After, ulong Before)> _anchors = [];
    private HistoryPeriod? _searchDates;

    internal Func<SearchGuildMessages, Task<MessageMatches>>? SearchPage { get; init; }
    internal Func<ulong, ulong, int, Task<IReadOnlyList<ChannelMessage>>>? AroundPage { get; init; }
    internal MessageSearch? PreviousSearch { get; init; }
    internal MessageSearch? LastSearch { get; private set; }

    private ulong SourceChannel(ulong id) => _messages.GetValueOrDefault(id)?.ChannelId is > 0 and var origin ? origin : channelId;
    internal int SearchesLeft { get; private set; } = 4;
    internal int WindowsLeft { get; private set; } = 4;
    internal bool HasSearchHits => _anchors.Count > 0;
    internal bool IsHit(ulong id) => _anchors.ContainsKey(id);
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

    internal async Task<string> SearchMessagesAsync(string? content, string? from, string? through, string? author, int offset,
        string[]? ids = null)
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

        var dates = _searchDates ?? (_period == null ? PreviousSearch?.Period : null);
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

        ulong[] targets = Reports is { Explicit: true } reports ? reports.SearchTargets() : [channelId];
        if (ids != null)
        {
            if (ids.Length is 0 or > ChannelReports.MaxChannels)
            {
                return "[message search unavailable]";
            }

            HashSet<ulong> subset = [];
            foreach (var id in ids)
            {
                if (!ChannelReports.TryParseChannelId(id, out var value) || !targets.Contains(value))
                {
                    return "[message search unavailable]";
                }

                subset.Add(value);
            }

            targets = [.. subset];
        }

        if (targets.Length == 0)
        {
            return "[message search unavailable]";
        }

        var batched = targets.Length > ChannelsPerRequest;
        if (batched && offset != 0)
        {
            return "[offset unavailable for multiple batches; continue in a new turn]";
        }

        if (PreviousSearch is { Before: { } cursor } prior && prior.Query == content)
        {
            before = Math.Min(before, cursor);
        }

        var count = Math.Min(_remaining, SearchPageSize);
        var filters = new SearchGuildMessages
        {
            // Discord.Net 3.20.1 подставляет content в строку запроса без экранирования.
            Content = Uri.EscapeDataString(content),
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
        if (Reports?.Explicit == true && (VerifyChannels != null && !await VerifyChannels(targets, false) || !Reports.Track(targets)))
        {
            return "[message search unavailable]";
        }

        var candidates = new List<ChannelMessage>();
        var total = 0;
        var indexing = false;
        var incomplete = false;
        foreach (var batch in targets.Chunk(ChannelsPerRequest))
        {
            if (SearchesLeft == 0)
            {
                incomplete = true;
                break;
            }

            if (!CanUseSources)
            {
                return "[message search unavailable]";
            }

            SearchesLeft--;
            filters.ChannelIds = batch;
            var page = await SearchPage!(filters);
            if (!CanUseSources)
            {
                return "[message search unavailable]";
            }

            indexing |= page.Indexing;
            total += page.Total;
            candidates.AddRange(page.Items.Where(item => batch.Contains(item.ChannelId == 0 ? channelId : item.ChannelId) &&
                item.Id > after && item.Id < before && (authorId == null || item.AuthorId == authorId)).Take(count));
        }

        var hits = candidates.DistinctBy(item => item.Id).OrderByDescending(item => item.Id).Take(count).ToArray();
        if (indexing && hits.Length == 0)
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
            rows.Add($"{excerpt.Describe(false, clock, 560)} [link: {LinkPrefix}{SourceChannel(hit.Id)}/{hit.Id}]");
        }

        var next = offset + count;
        var scope = Reports?.Selection ?? ChannelSelection.Local;
        var applied = dates == null && _period == null ? (HistoryPeriod?)null :
            new HistoryPeriod(SnowflakeUtils.FromSnowflake(after + 1), SnowflakeUtils.FromSnowflake(before));
        LastSearch = new(RequesterId, SnowflakeUtils.FromSnowflake(_current), content, applied, authorId,
            ids == null || !scope.Explicit ? scope : new(ChannelScope.Selected, targets), batched ? 0 : next,
            Before: batched && hits.Length > 0 ? hits[^1].Id : null);
        var more = total > next && next <= 9975 ? batched ? "; more available next turn" : $"; next offset: {next}" : "";
        var status = indexing ? "; indexing, incomplete" : incomplete ? "; incomplete, query budget exhausted" : "";
        var range = clock == null || dates == null && _period == null ? "" :
            $"; {clock.Format(SnowflakeUtils.FromSnowflake(after + 1))} to {clock.Format(SnowflakeUtils.FromSnowflake(before))}, end exclusive";
        return $"[message search: {hits.Length} hits; newest first; approximate total: {total}{more}{range}{status}]\n" +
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
        var origin = SourceChannel(anchor);
        if (!CanUseSources)
        {
            return "[search anchor unavailable]";
        }

        var items = (await AroundPage!(origin, anchor, count))
            .Where(item => (item.ChannelId == 0 ? channelId : item.ChannelId) == origin).ToArray();
        if (!CanUseSources || items.FirstOrDefault(item => item.Id == anchor) is not { } center)
        {
            return "[search anchor unavailable]";
        }

        var rows = new List<string>();
        foreach (var item in items.Where(item => item.Id > range.After && item.Id < range.Before && item.Id != anchor)
            .DistinctBy(item => item.Id).Take(count - 1).Append(center).OrderBy(item => item.Id))
        {
            CacheSearchMessage(item, range.After, range.Before);
            rows.Add($"{item.Describe(false, clock, 560)} [link: {LinkPrefix}{origin}/{item.Id}]");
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
        Sources.Add(item.Id);
    }
}
