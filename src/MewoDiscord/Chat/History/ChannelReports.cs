using System.Globalization;
using System.Text.RegularExpressions;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Chat.Audit;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.History;

internal sealed partial class ChannelReports(
    Func<IReadOnlyList<ReportChannel>> list, Func<ulong, bool> allowed,
    Func<ulong, CancellationToken, ChannelHistory> open,
    Func<string, CancellationToken, Task<string>> summarize, string query, Func<bool>? ready = null,
    ReportChannels? permissions = null, ChannelSelection? selection = null)
{
    internal const int MaxChannels = 20;
    private const int MinimumBytes = 2048;

    private readonly HashSet<ulong> _exposed = [];
    private readonly HashSet<ulong> _requested = selection != null ? [.. selection.Ids] :
        [.. MentionRegex().Matches(query).Select(match => ulong.TryParse(match.Groups[1].Value, out var id) ? id : 0)];
    private IReadOnlyList<ReportChannel>? _snapshot;
    private int _directReads;

    internal static bool PublicOnly(string text) => PublicRegex().IsMatch(text);

    internal bool Ready => ready?.Invoke() ?? true;

    internal bool Explicit { get; } = selection?.Explicit ?? (PreviewRegex().IsMatch(query) || MentionRegex().IsMatch(query) || GroupRequested(query));
    internal ChannelSelection Selection { get; } = selection ?? ChannelSelection.Parse(query, []);
    internal AccessRoute Route => permissions?.Decide() ?? AccessRoute.Direct;
    internal bool Reviewing => permissions?.Reviewing == true;
    internal static bool GroupRequested(string text) => AllChannelsRegex().IsMatch(text);

    [GeneratedRegex(@"\bвсе[хм]?\s+(?:\w+\s+){0,2}канал\w*|\b(?:all|public)\s+channels\b|" +
        @"\b(?:по\s+всему|на\s+вс[её]м)\s+сервер\w*|\b(?:поищи|ищи|найди)\s+(?:везде\b|во всех[\s.!?]*$)", RegexOptions.IgnoreCase)]
    private static partial Regex AllChannelsRegex();

    internal bool PreviewOnly { get; } = IsPreview(query);

    internal static bool IsPreview(string text) => PreviewRegex().IsMatch(text);

    internal static bool SummaryCommand(string text) => SummaryCommandRegex().IsMatch(text);

    internal static bool LocalOnly(string text) =>
        !text.Contains('#') && !GroupRegex().IsMatch(text) && (!Requested(text) || LocalSummaryRegex().IsMatch(text));

    internal static bool IsDirectSummary(string text) =>
        SummaryCommandRegex().IsMatch(text) && !PreviewRegex().IsMatch(text) &&
        (MentionRegex().IsMatch(text) || (!GroupRegex().IsMatch(text) && !text.Contains('#') && LocalSummaryRegex().IsMatch(text)));

    internal static bool WantsSummary(string text) =>
        text.Contains("сводк", StringComparison.OrdinalIgnoreCase) || text.Contains("суммаризируй", StringComparison.OrdinalIgnoreCase);

    internal bool SummaryBlocked => _requested.Count == 1 && WantsSummary(query)
        && !allowed(_requested.Single());

    internal bool CanRead => !PreviewOnly && !Ran && _directReads < 3;

    internal bool Ran { get; private set; }

    internal int Incomplete { get; private set; }

    internal int Skipped { get; private set; }

    internal bool CanDeliver => (permissions == null || selection?.Scope != ChannelScope.Selected ||
        Route == AccessRoute.Direct || Reviewing && Route == AccessRoute.Preview) &&
        (_exposed.Count == 0 || _exposed.All(SnapshotAccess()));

    internal ulong[] SearchTargets()
    {
        if (!Ready || !Explicit || !CanDeliver)
        {
            return [];
        }

        var ids = FilterSnapshot().Select(item => item.Id).ToArray();
        return _requested.IsSubsetOf(ids) ? ids : [];
    }

    internal bool Track(IEnumerable<ulong> ids)
    {
        _exposed.UnionWith(ids);
        return CanDeliver;
    }

    private IReadOnlyList<ReportChannel> Snapshot => _snapshot ??=
        [.. list().Where(item => _requested.Count == 0 || _requested.Contains(item.Id)).DistinctBy(item => item.Id)];

    internal IReadOnlyCollection<ulong> Exposed => _exposed;

    internal static bool Requested(string text) => RequestedRegex().IsMatch(text);

    internal ReportChannels? Permissions => permissions;

    internal Func<ulong, bool> SnapshotAccess() => permissions?.SnapshotAccess() ?? (Ready ? allowed : _ => false);

    internal ReportChannel? Info(string value)
    {
        if (!TryParseChannelId(value, out var id) || !Ready || !allowed(id))
        {
            return null;
        }

        var channel = Snapshot.FirstOrDefault(item => item.Id == id);
        if (channel != null)
        {
            _exposed.Add(id);
        }

        return channel;
    }

    internal static ChannelReports Create(SocketGuild guild, IGuildUser viewer, ulong destination, string query,
        ChannelSelection selection, ulong? originalRequester,
        Func<ulong, Func<RestGuildChannel, bool>, CancellationToken, ChannelHistory> create)
    {
        var channels = new ReportChannels(guild, viewer, destination, selection.Scope == ChannelScope.Public || PublicOnly(query),
            selection, originalRequester);
        return new ChannelReports(channels.List, channels.Allowed, (id, token) =>
            create(id, channels.Allowed, token), ReportReducer.DigestAsync, query, () => channels.Ready, channels, selection);
    }

    private ReportChannel[] FilterSnapshot()
    {
        var available = Snapshot;
        var authorize = SnapshotAccess();
        return [.. available.Where(item => authorize(item.Id))];
    }

    internal IReadOnlyList<ReportChannel> Preview()
    {
        var items = Ready ? FilterSnapshot() : [];
        _exposed.UnionWith(items.Select(item => item.Id));
        return items;
    }

    internal string ListChannels()
    {
        var items = Preview();
        return $"[eligible channels: {items.Count}; up to {MaxChannels} per report; messages not loaded]\n" +
            string.Join('\n', items.Select(item => $"[channel {item.Id}] #{item.Name.ReplaceLineEndings(" ")}"));
    }

    internal static bool TryParseChannelId(string value, out ulong id)
    {
        var text = value.AsSpan().Trim();
        if (text is ['<', '#', .., '>'])
        {
            text = text[2..^1];
        }

        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;
    }

    internal async Task<string> ReadAsync(string channelId, int byteLimit) =>
        (await ReadTurnAsync(channelId, byteLimit, null)).Text;

    internal async Task<ChatGptClient.ChatTurn> ReadTurnAsync(string channelId, int byteLimit, OperationContext? audit)
    {
        if (!CanRead || !Ready || !CanDeliver || selection?.Scope == ChannelScope.Current || !TryParseChannelId(channelId, out var id) ||
            !Snapshot.Any(channel => channel.Id == id) || !allowed(id))
        {
            return new("user", "[channel unavailable]", []) { Outcome = AuditCode.ChannelUnavailable };
        }

        _directReads++;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var source = open(id, timeout.Token);
        source.Audit = audit;
        var text = source.CanReadPeriod ? await source.ReadPeriodAsync(byteLimit - 64) : await source.ReadPageAsync();
        if (!allowed(id))
        {
            return new("user", "[channel unavailable]", []) { Outcome = AuditCode.ChannelUnavailable };
        }

        _exposed.Add(id);
        if (source.PartialCoverage != null)
        {
            Incomplete++;
        }

        return new("user", $"[channel {id}]\n{text}", []) { Outcome = source.Outcome };
    }

    internal static ChannelReports Local(ChannelHistory history) =>
        new(() => [new ReportChannel(history.ChannelId, "")], id => id == history.ChannelId && (history.CheckLocalAccess?.Invoke() ?? true),
            (_, _) => history, ReportReducer.DigestAsync, "");

    internal async Task<string> SummarizeAsync(string[] ids, int byteLimit, ReportJob? job = null, bool statistics = false)
    {
        if (Ran || PreviewOnly || !Ready || !CanDeliver || selection?.Scope == ChannelScope.Current ||
            ids.Length > MaxChannels || byteLimit < MinimumBytes + 512 || job?.Started == true)
        {
            return "[report unavailable]";
        }

        HashSet<ulong> filter = [];
        foreach (var value in ids)
        {
            if (!TryParseChannelId(value, out var id))
            {
                return "[channel selection unavailable]";
            }

            filter.Add(id);
        }

        var selected = Snapshot.Where(item => filter.Count == 0 || filter.Contains(item.Id)).ToArray();
        if (selected.Length == 0 || (filter.Count > 0 && selected.Length != filter.Count) ||
            selection?.Scope == ChannelScope.Selected && !_requested.SetEquals(selected.Select(item => item.Id)))
        {
            return "[channel selection unavailable]";
        }

        using var owned = job == null ? new ReportJob() : null;
        var run = job ?? owned!;
        var totalsBytes = statistics && selected.Length > 1 ? Math.Min(4096, (byteLimit - 256) / 4) : 0;
        var available = byteLimit - 256 - totalsBytes;
        var count = Math.Min(selected.Length, Math.Min(MaxChannels, available / (MinimumBytes + 256)));
        if (count == 0 || Reviewing && count < selected.Length)
        {
            return "[report unavailable]";
        }

        Ran = true;
        run.CheckAccess = () => selected.Take(count).Select(channel => channel.Id).All(SnapshotAccess());
        run.Audit?.Record(AuditStage.SummaryStarted, count: count);
        run.Start();
        var bytes = available / count - 256;
        var output = new ReportResult?[count];
        await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = 2 },
            async (index, _) =>
            {
                if (run.Remaining > 0 && !run.Token.IsCancellationRequested)
                {
                    output[index] = await RunWorkerAsync(selected[index].Id, run, bytes, statistics, count == 1);
                }
            });

        var rows = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var id = selected[i].Id;
            if (output[i] is not { } digest || !allowed(id) || (digest.Count == 0 && digest.Partial))
            {
                continue;
            }

            _exposed.Add(id);
            run.Include(digest);
            if (digest.Partial)
            {
                Incomplete++;
            }

            var coverage = digest.Partial ? $"partial, oldest read: {digest.Oldest}" : "complete";
            var shortened = digest.Shortened && !statistics ? "; shortened texts" : "";
            rows.Add($"[channel <#{id}>, {coverage}; {digest.Count} messages; " +
                $"{digest.Authors.Count} authors; {digest.Files} files{shortened}]\n{digest.Text}");
        }

        Skipped = selected.Length - rows.Count + _requested.Count(key => !Snapshot.Any(channel => channel.Id == key));
        var exposed = _exposed.ToArray();
        run.CheckAccess = () => exposed.All(SnapshotAccess());
        var totals = totalsBytes > 0 ? run.Total.Statistics(totalsBytes) : "";
        var sections = !statistics && run.Total.Months.Count is >= 2 and <= 12
            ? $"[months with messages: {string.Join(", ", run.Total.Months)}]\n" : "";
        return $"[channel reports: {rows.Count}; incomplete: {Incomplete}; skipped or unavailable: {Skipped}; " +
            $"total messages: {run.Total.Count}; unique authors: {run.Total.Authors.Count}; files: {run.Total.Files}]\n" +
            sections + totals + string.Join('\n', rows);
    }

    private async Task<ReportResult?> RunWorkerAsync(ulong id, ReportJob job, int bytes, bool statistics, bool direct)
    {
        try
        {
            if (!allowed(id) || Reviewing && !CanDeliver)
            {
                job.AccessDenied = true;
                return null;
            }

            var history = open(id, job.Token);
            job.Audit?.Record(AuditStage.AccessRechecked, source: id);
            var result = await history.ReportAsync(job, bytes, statistics, summarize, () => allowed(id) && (!Reviewing || CanDeliver), direct);
            if (!allowed(id))
            {
                job.AccessDenied = true;
                return null;
            }

            job.Audit?.Record(AuditStage.HistoryRead, count: result.Count, source: id);
            return result;
        }
        catch (OperationCanceledException) when (job.Token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            job.Audit?.Record(AuditStage.HistoryRead, AuditCode.ReadFailed, source: id);
            if (ex is UnauthorizedAccessException or Discord.Net.HttpException { HttpCode: System.Net.HttpStatusCode.Forbidden })
            {
                job.AccessDenied = true;
            }
            else if (ex is NullReferenceException)
            {
                job.ProcessingFailed = true;
            }

            var frame = new System.Diagnostics.StackTrace(ex, true).GetFrame(0);
            var method = frame?.GetMethod();
            BotLogger.Warning("Чат: ошибка сводки ({ErrorType}, {Type}.{Method}, строка {Line})",
                ex.GetType().Name, method?.DeclaringType?.Name ?? "?", method?.Name ?? "?", frame?.GetFileLineNumber() ?? 0);
            return null;
        }
    }

    private const string SummaryPrefix = @"^\s*(?:<@!?\d+>[\s,]*)?(?:(?:ну[ -]ка|пожалуйста|давай)[\s,]+)*(?:суммаризируй|(?:(?:сделай|составь|подготовь|собери|дай|покажи)\s+(?:(?:мне|нам|краткую|подробную|пожалуйста)\s+){0,3})?сводк[ау])\b";

    [GeneratedRegex(SummaryPrefix, RegexOptions.IgnoreCase)]
    private static partial Regex SummaryCommandRegex();

    [GeneratedRegex(SummaryPrefix + @"(?:\s+(?:чата?|переписк[уи]))?\s+(?:в этом (?:канале|чате)|этого (?:канала|чата)|здесь|тут)\s+(?:за|с|в)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LocalSummaryRegex();

    [GeneratedRegex(@"<#([0-9]+)>")]
    private static partial Regex MentionRegex();

    [GeneratedRegex(@"<#\d+>|\b(?:канал\w*|сервер\w*|list_channels|read_channel|summarize_channels)\b|#[\w-]+", RegexOptions.IgnoreCase)]
    private static partial Regex RequestedRegex();

    [GeneratedRegex(@"\b(?:публичн|общедоступн|открыт)\w*\s+канал\w*|\bpublic\s+channels\b", RegexOptions.IgnoreCase)]
    private static partial Regex PublicRegex();

    [GeneratedRegex(@"\b(?:summarize_channels|read_channel)\b|\b(?:все[хм]?\s+(?:\w+\s+){0,2}канал|(?:по|на)\s+(?:всему\s+|всём\s+)?сервер)\w*", RegexOptions.IgnoreCase)]
    private static partial Regex GroupRegex();

    [GeneratedRegex(@"\blist_channels\b|\b(?:какие|перечисли|список|покажи|назови)\s+(?:все\s+)?(?:(?:публичн|общедоступн|открыт|доступн)\w*\s+)?канал(?:ы|ов)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PreviewRegex();
}
