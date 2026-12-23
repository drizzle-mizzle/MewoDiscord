using MewoDiscord.Chat.Audit;
using System.Text.RegularExpressions;
using Discord;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.History;

internal sealed record ImageSearchProgress(ulong Requester, HistoryPeriod? Period, ulong Before, int Skip,
    int Scanned = 0, int Loaded = 0, ulong? Author = null);

internal sealed partial class ChannelHistory
{
    internal const int ImageSearchLimit = 1000;
    private readonly Dictionary<string, SheetImage> _searchFiles = [];
    private ImageSearchProgress? _previousSearch;
    private bool _directContinue;
    private bool _directRefinement;
    private bool _searched;

    internal Func<ulong, int, Task<IReadOnlyList<ChatMedia>>>? ImagePage { get; init; }

    internal Func<string, ulong>? ResolveAuthor { get; init; }

    internal bool CanSearchImages => !_searched && _historyEnabled && ImagePage != null && CanInspect &&
        Reports?.Explicit != true;

    internal bool AmbiguousSearch => PreviousSearch != null && _previousSearch?.Before > 0 && ContinueRegex().IsMatch(query);
    internal bool HasImageCursor => _previousSearch?.Before > 0;
    internal ImageSearchProgress? CursorToRemember => AmbiguousSearch ? _previousSearch : SearchProgress;

    internal bool DirectImageSearch => CanSearchImages && (_directContinue || _directRefinement);

    internal string? ImageSearchHint => CanSearchImages && _previousSearch is { } last
        ? $"[last image search by this requester: messages scanned: {last.Scanned}; images loaded: {last.Loaded}; " +
            $"can continue: {(last.Before > 0 ? "yes" : "no")}; {DescribePeriod(last.Period)}; author: {last.Author?.ToString() ?? "any"}]"
        : null;

    private string DescribePeriod(HistoryPeriod? period) => period is { } range && clock != null
        ? $"period: {clock.Format(range.Start)} to {clock.Format(range.End)}, end exclusive" : "no date filter";

    internal ImageSearchProgress? SearchProgress { get; private set; }

    internal void BindImageFollowUp(IReadOnlyList<ChatTurn> turns, ulong anchor, bool allowDirect = true)
    {
        RestoreTiles(turns);
        if (!CanSearchImages || RequesterId == 0)
        {
            return;
        }

        var previous = turns.LastOrDefault(turn => turn.Role == "assistant" && turn.Trace?.ImageSearch?.Requester == RequesterId);
        if (previous?.Trace is not { ImageSearch: { } progress } trace ||
            clock != null && !TurnContext.Recent(SnowflakeUtils.FromSnowflake(_current), trace.At) ||
            QuotedId != null && QuotedId != (trace.ReplyId ?? anchor) ||
            trace.Channels.Length > 0 && (Directory == null || !trace.Channels.All(Directory.SnapshotAccess())))
        {
            return;
        }

        _previousSearch = progress;
        if (allowDirect && RecentSearch == null && previous == turns[^1] && (QuotedId == null || QuotedId == anchor) && query.Length <= 128)
        {
            _directRefinement = _period != null && DateReplyRegex().IsMatch(query);
            _directContinue = progress.Before > 0 && ContinueRegex().IsMatch(query);
        }
    }

    internal VideoContext? PreviousVideo(VideoContext? previous) =>
        previous is { Channels: null or { Length: 0 } } && context?.Accepts(previous.Requester, previous.At, previous.Reply) == true &&
        CanUseSources && Reports?.Explicit != true ? previous : null;

    internal IEnumerable<ulong> MemberCandidates()
    {
        if (Caller?.Mentions is { Length: > 0 } ids)
        {
            return ids;
        }

        if (context?.Replay?.Mentions is { Length: > 0 } previous)
        {
            return previous;
        }

        if (QuotedId is { } quote && _messages.GetValueOrDefault(quote) is { Self: false, AuthorId: > 0 } item)
        {
            if (item.AuthorId == RequesterId && item.RequestText != null && Caller?.MentionsIn(item.RequestText) is { Length: > 0 } subjects)
            {
                return subjects;
            }

            return [item.AuthorId];
        }

        return context?.Member is { User: > 0 } focus ? [focus.User] : [];
    }

    internal bool CanUseMember(ulong id) => id != 0 && CanUseSources && (MemberCandidates().Contains(id) || HasVisibleAuthor(id));

    internal bool HasVisibleAuthor(ulong id) => id != 0 && CheckLocalAccess?.Invoke() != false &&
        (_messages.Values.Any(message => message?.AuthorId == id) || _searchFiles.Values.Any(file => file.AuthorId == id));

    internal bool ImageSearchPartial { get; private set; }

    private static ChatMedia ReadSearchMedia(IMessage item)
    {
        if (item.Attachments.Count == 0 && item.Embeds.Count == 0 && item.Components.Count == 0)
        {
            return new(item.Id, [], null, false);
        }

        return ChatMedia.Read(item) with { AuthorId = item.Author.Id };
    }

    internal async Task<ChatTurn> SearchImagesAsync(ChatInputBudget budget, string? mode = null,
        string? from = null, string? through = null, string? author = null)
    {
        if (!CanSearchImages || budget.Available(true) == 0 || CheckLocalAccess?.Invoke() == false)
        {
            return new("user", "[image search unavailable]", []) { Outcome = AuditCode.Unavailable };
        }

        mode ??= _directContinue ? "continue" : "new";
        var resume = mode == "continue";
        var period = _period;
        var authorId = resume || _directRefinement ? _previousSearch?.Author : null;
        if (author != null)
        {
            var id = SearchAuthor(author);
            if (id == 0 || resume && id != authorId)
            {
                return new("user", "[image search author unavailable or ambiguous]", []) { Outcome = AuditCode.InvalidArguments };
            }

            authorId = id;
        }

        if (mode is not ("new" or "continue") || resume && (from != null || through != null))
        {
            return new("user", "[invalid image search arguments]", []) { Outcome = AuditCode.InvalidArguments };
        }

        if (resume)
        {
            if (_previousSearch is not { Before: > 0 } previous || period != null && period != previous.Period)
            {
                return new("user", "[no matching image search to continue]", []) { Outcome = AuditCode.Unavailable };
            }

            period = previous.Period;
        }
        else if (from != null || through != null)
        {
            if (clock?.SearchPeriod(from, through) is not { } selected)
            {
                return new("user", "[invalid image search arguments]", []) { Outcome = AuditCode.InvalidArguments };
            }

            period ??= selected;
        }

        _searched = true;
        var lower = period == null ? 0UL : SnowflakeUtils.ToSnowflake(period.Value.Start);
        var upper = period == null ? _current : SnowflakeUtils.ToSnowflake(period.Value.End);
        var before = Math.Min(_current, resume ? Math.Min(_previousSearch!.Before, upper) : upper);
        var skip = resume ? _previousSearch!.Skip : 0;
        var scanned = 0;
        var skipped = 0;
        var status = "complete";
        var files = new List<SheetImage>();
        var capacity = Math.Min(_images, _sheets * 10);
        var remainingBytes = _downloads.Remaining;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (before > lower)
        {
            if (scanned >= ImageSearchLimit)
            {
                status = "message limit";
                break;
            }

            var count = BatchSize(before, Math.Min(DiscordConfig.MaxMessagesPerBatch, ImageSearchLimit - scanned));
            IReadOnlyList<ChatMedia> batch;
            try
            {
                if (CheckLocalAccess?.Invoke() == false)
                {
                    return new("user", "[image search unavailable]", []) { Outcome = AuditCode.Unavailable };
                }

                batch = before == _current && FirstPage != null
                    ? [.. (await BatchAsync(before, count)).Select(m => m.Media with { AuthorId = m.AuthorId })]
                    : await ImagePage!(before, count).WaitAsync(timeout.Token);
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
                if (authorId != null && item.AuthorId != authorId)
                {
                    continue;
                }

                var first = item.MessageId + 1 == before ? skip : 0;
                for (var i = first; i < Math.Min(item.Files.Count, 10); i++)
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

                    if (files.Count == capacity || file.Size > remainingBytes)
                    {
                        // Discord исключает верхнюю границу. Вернёмся к первому невыбранному файлу.
                        before = item.MessageId + 1;
                        skip = i;
                        status = files.Count == capacity ? "image limit" : "download limit";
                        break;
                    }

                    remainingBytes -= Math.Max(0, file.Size ?? 0);
                    files.Add(new(item.MessageId, i + 1, file.Url, item.AuthorId, file.Id));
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
            skip = 0;
        }

        var views = new List<ChatTurn>();
        foreach (var group in files.Chunk(10))
        {
            if (CheckLocalAccess?.Invoke() == false)
            {
                return new("user", "[image search unavailable]", []) { Outcome = AuditCode.Unavailable };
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

            views.Add(DescribeSheet(sheet));
        }

        if (CheckLocalAccess?.Invoke() == false)
        {
            return new("user", "[image search unavailable]", []) { Outcome = AuditCode.Unavailable };
        }

        skipped += files.Count - _searchFiles.Count;
        SearchProgress = new(RequesterId, period, status == "complete" ? 0 : before,
            status == "complete" ? 0 : skip, scanned, _searchFiles.Count, authorId);
        ImageSearchPartial = skipped > 0 || status != "complete";
        Audit?.Record(AuditStage.HistoryRead, ImageSearchPartial ? AuditCode.PartialCoverage : AuditCode.Ok,
            count: scanned, source: channelId, continued: resume, author: authorId != null, dates: period != null);
        var coverage = ImageSearchPartial ? "partial" : "complete";
        BotLogger.Information("Чат: поиск картинок, сообщений {Scanned}, загружено {Loaded}, пропущено {Skipped}, итог {Status}",
            scanned, _searchFiles.Count, skipped, status);
        var header = $"[image search: this channel including before session; {coverage}; scan: {status}; newest first; " +
            $"messages scanned: {scanned}; images loaded: {_searchFiles.Count}; skipped: {skipped}; " +
            $"can continue: {(SearchProgress.Before > 0 ? "yes" : "no")}; {DescribePeriod(period)}; " +
            $"author: {authorId?.ToString() ?? "any"}; {(resume ? "continued from previous page" : "new search")}]";

        return new("user", string.Join('\n', views.Select(view => view.Text).Prepend(header)),
            [.. views.SelectMany(view => view.ImageDataUrls)]);
    }

    private const string ReplyStart = @"^\s*(?:<@!?\d+>[\s,]*)?(?:(?:да|ну|давай|пожалуйста|попробуй)[\s,]+)*";

    [GeneratedRegex(ReplyStart + @"(?:(?:(?:ищи|поищи|посмотри|листай)\s+)?(?:дальше|глубже|ещ[её]|выше)|продолж(?:ай|и)(?:\s+(?:искать|поиск))?)(?:[,\s]+пожалуйста)?[.!?,\s]*$", RegexOptions.IgnoreCase)]
    private static partial Regex ContinueRegex();

    [GeneratedRegex(ReplyStart + @"(?:(?:ищи|поищи|посмотри|это было|было|вроде|кажется|тогда)[\s,]+)*(?:(?:в|за)\s+[а-яё]+(?:\s+\d{4}(?:\s+года)?)?|вчера|сегодня|позавчера)[.!?,\s]*$", RegexOptions.IgnoreCase)]
    private static partial Regex DateReplyRegex();
}
