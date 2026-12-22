using MewoDiscord.Chat.Records;
using MewoDiscord.Chat.Audit;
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
    private readonly HashSet<ulong> _matched = [];
    internal SearchMemory? Index { get; init; }
    internal IEnumerable<ChannelMessage> SearchHits => _matched.Select(id => _messages.GetValueOrDefault(id)).OfType<ChannelMessage>();
    internal IEnumerable<ChannelMessage> ReadSources => _messages.Values.OfType<ChannelMessage>();

    internal void RememberSearch(ulong[] dependencies)
    {
        if (LastSearch != null && Index != null && !Reviewing && CanUseSources)
        {
            Index.Remember(guildId, channelId, _current, LastSearch with { Dependencies = dependencies }, SearchHits);
        }
    }

    private async Task<ChannelMessage?> LookupAsync(ulong[] targets, string content, ulong after, ulong before, ulong? author)
    {
        if (Index == null || Reviewing)
        {
            return null;
        }

        foreach (var source in Index.Find(guildId, RequesterId, targets, content, after, before, author))
        {
            if (_lookups <= 0 || !CanUseSources)
            {
                break;
            }

            _lookups--;
            try
            {
                var fresh = source.Channel == channelId ? await message(source.Message) :
                    FetchSource == null ? null : await FetchSource(source.Channel, source.Message);
                if (fresh != null && SearchMemory.Reference(fresh) == source && CanUseSources)
                {
                    return fresh;
                }

                _messages.Remove(source.Message);
                _anchors.Remove(source.Message);
                _matched.Remove(source.Message);
                Index.Invalidate(guildId, source);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Audit?.Record(AuditStage.HistoryRead, AuditCode.ReadFailed);
            }
        }

        return null;
    }


    internal Func<SearchGuildMessages, Task<MessageMatches>>? SearchPage { get; init; }
    internal Func<ulong, ulong, int, Task<IReadOnlyList<ChannelMessage>>>? AroundPage { get; init; }
    internal MessageSearch? PreviousSearch { get; init; }
    internal MessageSearch? RecentSearch { get; init; }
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
        string[]? ids = null, string? order = null, string? mode = null, string? variant = null)
    {
        if (!CanSearchMessages || CheckLocalAccess?.Invoke() == false)
        {
            return Result(AuditCode.Unavailable, "[message search unavailable]");
        }

        content = content?.Trim() ?? "";
        var task = LastSearch ?? PreviousSearch ?? RecentSearch;
        MessageSearch? prior = null;
        if (mode is "continue" or "earlier")
        {
            var choices = task?.Variants.Where((v, i) => (variant == null || variant == (i + 1).ToString()) &&
                (content.Length == 0 || v.Query == content)).ToArray();
            if (choices is not [var choice] || mode == "continue" && !choice.More || mode == "earlier" && choice.Earliest == null)
            {
                return Result(AuditCode.HistoryExhausted, "[choose one available search variant or change filters]");
            }

            prior = mode == "earlier" ? choice.Restart(choice.Selection) with { Ceiling = choice.Earliest, Oldest = true } : choice;
            content = prior.Query;
            author = prior.Author?.ToString();
            order = prior.Oldest ? "oldest" : "newest";
            offset = prior.Offset;
            from = through = null;
            ids = prior.Selection.Scope == ChannelScope.Selected ? [.. prior.Selection.Ids.Select(i => i.ToString())] : null;
        }

        var oldest = order == "oldest";
        var authorOnly = content.Length == 0 && author != null;
        if (mode is not (null or "new" or "continue" or "earlier" or "lookup") || order is not (null or "oldest" or "newest") ||
            !authorOnly && content.Length is < 2 or > 100 || content.Any(char.IsControl) || offset is < 0 or > 9975)
        {
            return Result(AuditCode.InvalidArguments, "[invalid message search arguments]");
        }

        var after = 0UL;
        var before = Math.Min(prior?.Ceiling ?? _current, _current);
        if (_period is { } period)
        {
            after = LowerBound(period.Start);
            before = Math.Min(before, SnowflakeUtils.ToSnowflake(period.End));
        }

        var dates = prior != null ? prior.Period : _searchDates;
        if (from != null || through != null)
        {
            dates = clock?.SearchPeriod(from, through);
            if (dates == null)
            {
                return Result(AuditCode.InvalidArguments, "[invalid message search dates]");
            }
        }

        if (dates is { } selected)
        {
            after = Math.Max(after, LowerBound(selected.Start));
            before = Math.Min(before, SnowflakeUtils.ToSnowflake(selected.End));
        }

        if (after + 1 >= before || authorOnly && dates == null && _period == null)
        {
            return Result(AuditCode.InvalidArguments, "[invalid message search dates]");
        }

        ulong[] targets = Reports is { Explicit: true } reports ? reports.SearchTargets() : [channelId];
        if (ids != null)
        {
            if (ids.Length is 0 or > ChannelReports.MaxChannels)
            {
                return Result(AuditCode.ScopeViolation, "[message search unavailable]");
            }

            HashSet<ulong> subset = [];
            foreach (var id in ids)
            {
                if (!ChannelReports.TryParseChannelId(id, out var value) || !targets.Contains(value))
                {
                    return Result(AuditCode.ScopeViolation, "[message search unavailable]");
                }

                subset.Add(value);
            }

            targets = [.. subset];
        }

        if (targets.Length == 0)
        {
            return Result(AuditCode.Unavailable, "[message search unavailable]");
        }

        var batched = targets.Length > ChannelsPerRequest;
        if (batched && offset != 0)
        {
            return Result(AuditCode.Limit, "[offset unavailable for multiple batches; continue in a new turn]");
        }

        var ceiling = before;
        var applied = dates == null && _period == null ? (HistoryPeriod?)null :
            new HistoryPeriod(SnowflakeUtils.FromSnowflake(after + 1), SnowflakeUtils.FromSnowflake(before));
        before = Math.Min(before, prior?.Before ?? before);
        after = Math.Max(after, prior?.After ?? after);

        var count = Math.Min(_remaining, SearchPageSize);
        var filters = new SearchGuildMessages
        {
            MaxMessageId = before,
            Limit = count,
            Offset = offset,
            SortAlgorithm = SortAlgorithm.Timestamp,
            SortDirection = oldest ? SortDirection.Ascending : SortDirection.Descending
        };
        if (!authorOnly)
        {
            // Discord.Net 3.20.1 подставляет content в строку запроса без экранирования.
            filters.Content = Uri.EscapeDataString(content);
        }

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
                return Result(AuditCode.InvalidArguments, "[message search author unavailable or ambiguous]");
            }

            filters.AuthorIds = new[] { authorId.Value };
        }

        _searchDates = dates;
        if (Reports?.Explicit == true && (VerifyChannels != null && !await VerifyChannels(targets, false) || !Reports.Track(targets)))
        {
            return Result(AuditCode.VerifyFailed, "[message search unavailable]");
        }

        Audit?.Record(AuditStage.AccessRechecked, AuditCode.Ok, count: targets.Length, author: authorId != null, dates: after != 0 || before != _current);
        var candidates = new List<ChannelMessage>();
        var total = 0;
        var indexing = false;
        var incomplete = false;
        var known = mode == "lookup" && !oldest && offset == 0 && !authorOnly
            ? await LookupAsync(targets, content, after, before, authorId) : null;
        if (known != null)
        {
            candidates.Add(known);
            total = 1;
            Audit?.Record(AuditStage.HistoryRead, count: 1, source: known.ChannelId);
        }

        var batches = known == null ? targets.Chunk(ChannelsPerRequest) : [];
        foreach (var batch in batches)
        {
            if (SearchesLeft == 0)
            {
                incomplete = true;
                break;
            }

            if (!CanUseSources)
            {
                return Result(AuditCode.Unavailable, "[message search unavailable]");
            }

            SearchesLeft--;
            filters.ChannelIds = batch;
            MessageMatches page;
            try
            {
                page = await SearchPage!(filters);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Audit?.Record(AuditStage.SearchPage, AuditCode.ReadFailed, oldest: oldest, continued: prior != null);
                return Result(AuditCode.ReadFailed, "[Discord search failed; incomplete, cursor unchanged]");
            }

            if (!CanUseSources)
            {
                return Result(AuditCode.Unavailable, "[message search unavailable]");
            }

            indexing |= page.Indexing;
            total += page.Total;
            var previousCount = candidates.Count;
            candidates.AddRange(page.Items.Where(item => batch.Contains(item.ChannelId == 0 ? channelId : item.ChannelId) &&
                item.Id > after && item.Id < before && (authorId == null || item.AuthorId == authorId)).Take(count));
            Audit?.Record(AuditStage.SearchPage, page.Indexing ? AuditCode.Indexing : AuditCode.Ok,
                oldest: oldest, continued: prior != null, count: candidates.Count - previousCount, source: batch.Length == 1 ? batch[0] : null);
        }

        if (incomplete || indexing && batched)
        {
            // До завершения всех пакетов граница общей страницы неизвестна.
            candidates.Clear();
        }

        var unique = candidates.DistinctBy(item => item.Id);
        var hits = (oldest ? unique.OrderBy(item => item.Id) : unique.OrderByDescending(item => item.Id)).Take(count).ToArray();
        if (indexing && hits.Length == 0)
        {
            SearchesLeft = 0;
            Audit?.Record(AuditStage.SearchCompleted, AuditCode.Indexing, oldest: oldest, more: true, continued: prior != null);
            return Result(AuditCode.Indexing, "[message index not ready; search incomplete]");
        }

        var rows = new List<string>();
        foreach (var hit in hits)
        {
            _matched.Add(hit.Id);
            CacheSearchMessage(hit, after, before);
            var startIndex = Math.Max(0, hit.Text.IndexOf(content, StringComparison.OrdinalIgnoreCase) - 60);
            if (startIndex > 0 && char.IsLowSurrogate(hit.Text[startIndex]))
            {
                startIndex--;
            }

            var excerpt = startIndex > 0 ? hit with { Text = "…" + hit.Text[startIndex..] } : hit;
            rows.Add($"{excerpt.Describe(false, clock, 560)} [link: {LinkPrefix}{SourceChannel(hit.Id)}/{hit.Id}]");
        }

        var next = offset + hits.Length;
        var scope = Reports?.Selection ?? ChannelSelection.Local;
        var partial = indexing || incomplete;
        var hasMore = partial || total > next && hits.Length > 0;
        var advance = !partial && hits.Length > 0;
        var position = advance ? hits[^1].Id : (ulong?)null;
        var earliest = hits.Select(h => (ulong?)h.Id).Append(prior?.Earliest).Min();
        var saved = new MessageSearch(RequesterId, SnowflakeUtils.FromSnowflake(_current), content, applied, authorId,
            ids == null || !scope.Explicit ? scope : new(ChannelScope.Selected, targets), 0,
            Before: !oldest && advance ? position : prior?.Before, Oldest: oldest,
            After: oldest && advance ? position : prior?.After, Ceiling: ceiling, Hits: (prior?.Hits ?? 0) + hits.Length,
            More: hasMore, Incomplete: partial, Earliest: earliest);
        var others = (LastSearch ?? (prior != null ? task : null))?.Variants
            .Where(v => v.Query != content || v.Author != authorId || v.Period != applied || v.Oldest != oldest ||
                !v.Selection.Ids.SequenceEqual(saved.Selection.Ids))
            .Take(3).Select(v => v with { Alternatives = null }).ToArray();
        LastSearch = saved with { Alternatives = others };
        var more = partial ? "; retry incomplete page" : hasMore ? "; more available, use mode=continue" : "; exhausted";
        Audit?.Record(AuditStage.SearchCompleted, partial ? AuditCode.PartialCoverage : AuditCode.Ok, count: hits.Length,
            oldest: oldest, more: hasMore, continued: prior != null);
        if (hasMore && !batched && !partial && offset + count <= 9975)
        {
            more += $"; next offset: {offset + count}";
        }

        var status = indexing ? "; indexing, incomplete" : incomplete ? "; incomplete, query budget exhausted" :
            mode == "lookup" ? "; candidate lookup, not exhaustive" : "";
        var range = clock == null || dates == null && _period == null && prior == null ? "" :
            $"; {clock.Format(SnowflakeUtils.FromSnowflake(after + 1))} to {clock.Format(SnowflakeUtils.FromSnowflake(before))}, end exclusive";
        Outcome = indexing || incomplete ? AuditCode.PartialCoverage : hits.Length == 0 ? AuditCode.Empty : AuditCode.Ok;
        return $"[message search: {hits.Length} hits; {(oldest ? "oldest" : "newest")} first; approximate total: {total}{more}{range}{status}]\n" +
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
            return Result(AuditCode.Unavailable, "[search anchor unavailable]");
        }

        WindowsLeft--;
        var count = Math.Min(AroundSize, _remaining + 1);
        var origin = SourceChannel(anchor);
        if (!CanUseSources)
        {
            return Result(AuditCode.Unavailable, "[search anchor unavailable]");
        }

        var items = (await AroundPage!(origin, anchor, count))
            .Where(item => (item.ChannelId == 0 ? channelId : item.ChannelId) == origin).ToArray();
        if (!CanUseSources || items.FirstOrDefault(item => item.Id == anchor) is not { } center)
        {
            _anchors.Remove(anchor);
            _messages.Remove(anchor);
            return Result(AuditCode.SourceUnavailable, "[search anchor unavailable]");
        }

        var rows = new List<string>();
        foreach (var item in items.Where(item => item.Id > range.After && item.Id < range.Before && item.Id != anchor)
            .DistinctBy(item => item.Id).Take(count - 1).Append(center).OrderBy(item => item.Id))
        {
            CacheSearchMessage(item, range.After, range.Before);
            rows.Add($"{item.Describe(false, clock, 560)} [link: {LinkPrefix}{origin}/{item.Id}]");
        }

        Sources.Add(anchor);
        Audit?.Record(AuditStage.HistoryRead, count: rows.Count, source: origin);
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
