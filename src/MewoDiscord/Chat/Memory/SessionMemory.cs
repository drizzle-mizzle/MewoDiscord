using System.Text;
using System.Text.RegularExpressions;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Chat.Memory;

internal sealed record TurnTrace(DateTimeOffset At, string Kind, ulong[] Sources, ulong[] Channels,
    string? Brief = null, long EventId = 0, ImageSearchProgress? ImageSearch = null,
    ImageTile[]? Tiles = null, PendingReport? PendingReport = null, Dictionary<ulong, ulong>? Origins = null,
    ulong? ReplyId = null, ulong? Requester = null);

internal sealed record MemoryEvent(long Id, DateTimeOffset At, string Kind, string Text, ulong[] Sources,
    ulong[] Channels, bool Pinned = false, Dictionary<ulong, ulong>? Origins = null);

internal sealed record Operation(long Id, DateTimeOffset At, string Tool, string Status, string Code,
    bool Retryable, int? Messages = null, int? Channels = null, bool? ReadAnyMessages = null,
    ulong? Owner = null, string? Scope = null, bool? PreviewShown = null, bool? Published = null,
    string? OperationId = null, int? Searches = null, int? Windows = null, bool? Oldest = null, bool? More = null,
    string? Delivery = null);

internal sealed record MemoryState(long Sequence, MemoryEvent[] Events, Operation[] Operations);

internal sealed partial class SessionMemory
{
    internal const int EventLimit = 64;
    internal const int OperationLimit = 24;
    internal const int MaxSources = 24;
    internal const int EventBytes = 3072;
    private readonly List<MemoryEvent> _events = [];
    private readonly List<Operation> _operations = [];
    private long _sequence;

    internal IReadOnlyList<MemoryEvent> Events => _events;
    internal IReadOnlyList<Operation> Operations
    {
        get
        {
            lock (_operations)
            {
                return [.. _operations];
            }
        }
    }

    internal Operation[] ForRequester(ulong? requester) =>
        [.. Operations.Where(item => item.Owner == null || item.Owner == requester).Select(item => item with { Owner = null })];

    internal Operation Record(DateTimeOffset time, string tool, string status, string code, bool retryable = false,
        int? messages = null, int? channels = null, bool? readAnyMessages = null, ulong? owner = null, string? scope = null,
        bool? previewShown = null, bool? published = null, string? operationId = null, int? searches = null, int? windows = null, bool? oldest = null, bool? more = null)
    {
        lock (_operations)
        {
            var item = new Operation(Interlocked.Increment(ref _sequence), time, tool, status, code, retryable, messages, channels,
                readAnyMessages, owner, scope, previewShown, published, operationId, searches, windows, oldest, more);
            _operations.Add(item);
            if (_operations.Count > OperationLimit)
            {
                _operations.RemoveAt(0);
            }

            return item;
        }
    }

    internal void Update(long id, string? status = null, string? code = null, string? delivery = null)
    {
        lock (_operations)
        {
            var index = _operations.FindIndex(op => op.Id == id);
            if (index >= 0)
            {
                var item = _operations[index];
                _operations[index] = item with
                {
                    Status = status ?? item.Status,
                    Code = code ?? item.Code,
                    Delivery = delivery ?? item.Delivery
                };
            }
        }
    }

    internal TurnTrace Observe(TurnTrace trace, string user, string reply, ulong delivered)
    {
        var question = trace.Brief ?? user;
        var pinned = PinRegex().IsMatch(question);
        var prompt = Excerpt(question, pinned ? 1900 : 960);
        var answer = Excerpt(reply, EventBytes - Encoding.UTF8.GetByteCount(prompt) - 48);
        var sources = trace.Sources.Prepend(delivered).Where(id => id > 0).Distinct().Take(MaxSources).ToArray();
        var item = new MemoryEvent(Interlocked.Increment(ref _sequence), trace.At, trace.Kind,
            $"[request] {prompt}\n[answer] {answer}", sources, trace.Channels, pinned, trace.Origins);
        _events.Add(item);
        if (_events.Count > EventLimit)
        {
            var index = _events.FindIndex(0, EventLimit / 2, entry => !entry.Pinned);
            _events.RemoveAt(Math.Max(0, index));
        }

        return trace with { EventId = item.Id, ReplyId = delivered == 0 ? null : delivered };
    }

    internal IEnumerable<MemoryEvent> Search(string query, Func<ulong[], bool> visible)
    {
        var words = WordsRegex().Matches(ChatInputBudget.LimitText(query, 512))
            .Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
        return _events.Where(e => visible(e.Channels))
            .Select(e => (Item: e, Score: words.Count(word => e.Text.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                e.Kind.Equals(word, StringComparison.OrdinalIgnoreCase) ||
                (ulong.TryParse(word, out var source) && e.Sources.Contains(source)))))
            .Where(hit => words.Length == 0 || hit.Score > 0)
            .OrderByDescending(hit => hit.Score).ThenByDescending(hit => hit.Item.At).ThenByDescending(hit => hit.Item.Id).Select(hit => hit.Item);
    }

    internal MemoryState Snapshot() => new(_sequence, [.. _events], [.. Operations.Where(item => item.Status is not ("pending" or "staged" or "awaiting_confirmation"))]);

    internal void Restore(MemoryState? state)
    {
        _events.Clear();
        _operations.Clear();
        _sequence = 0;
        if (state == null)
        {
            return;
        }

        _events.AddRange((state.Events ?? []).Where(e => e is
        { Id: > 0, Kind: not null, Text: not null, Channels: not null, Sources.Length: <= MaxSources }
            && Encoding.UTF8.GetByteCount(e.Text) <= EventBytes).TakeLast(EventLimit));
        _operations.AddRange((state.Operations ?? []).Where(o => o is { Id: > 0, Tool: not null, Status: not null, Code: not null })
            .TakeLast(OperationLimit));
        _sequence = Math.Max(state.Sequence, _events.Select(e => e.Id).Concat(_operations.Select(o => o.Id)).DefaultIfEmpty().Max());
    }

    internal void Replace(MemoryEvent[] batch, string summary, bool pending)
    {
        var index = _events.IndexOf(batch[0]);
        var sources = batch.SelectMany(e => e.Sources).Distinct().Take(MaxSources).ToArray();
        _events.RemoveAll(batch.Contains);
        var origins = batch.SelectMany(item => item.Origins ?? []).Where(pair => sources.Contains(pair.Key))
            .DistinctBy(pair => pair.Key).ToDictionary();
        _events.Insert(index, new(Interlocked.Increment(ref _sequence), batch[0].At, "episode", summary, sources, batch[0].Channels, pending,
            origins.Count > 0 ? origins : null));
    }

    internal static string Excerpt(string value, int bytes)
    {
        var text = SecretUrlRegex().Replace(value, "[temporary media]");
        if (Encoding.UTF8.GetByteCount(text) <= bytes)
        {
            return text;
        }

        var head = ChatInputBudget.LimitText(text, bytes * 2 / 3);
        var tail = text.AsSpan(text.Length - (bytes - Encoding.UTF8.GetByteCount(head) - 6) / 3);
        if (tail.Length > 0 && char.IsLowSurrogate(tail[0]))
        {
            tail = tail[1..];
        }

        return $"{head} … {tail}";
    }

    [GeneratedRegex(@"(?i)\b(?:запомни|исправляю|поправка|ошибся|имел[аи]? в виду|впредь|всегда|никогда|не забудь|на самом деле|remember|correction)\b")]
    private static partial Regex PinRegex();

    [GeneratedRegex(@"[\p{L}\d]+")]
    private static partial Regex WordsRegex();

    [GeneratedRegex(@"(?:data:[^\s,]+;base64,[^\s]+|https?://(?:cdn|media)\.discord(?:app)?\.(?:net|com)/\S+\?\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretUrlRegex();
}
