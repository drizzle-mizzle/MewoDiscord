using MewoDiscord.Chat.Audit;
using System.Text;
using System.Text.Json;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Infrastructure;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed partial class ChatTools(VideoTurn? videos, ChannelHistory? history,
    DateTimeOffset? requestedAt = null, ReportJob? job = null, SessionMemory? memory = null,
    ReferenceImages? references = null)
{
    internal const int MaxCalls = 12;
    internal const int ExtraBytes = 64 * 1024;
    private readonly ChatInputBudget _budget = new();
    private readonly List<ChatTurn> _results = [];
    private readonly List<ChatTurn> _inspections = [];
    private readonly System.Diagnostics.Stopwatch _elapsed = new();
    private int _calls;
    private int _remaining = ExtraBytes;

    internal ReportJob Job { get; } = job ?? new ReportJob();
    internal string[] ProviderTools { get; set; } = [];
    internal bool TransportUnsupported { get; set; }
    internal bool HasDraft => history?.Notes?.Draft != null;
    internal bool HasStagedAction => HasDraft || PendingConversion != null;
    internal Func<string?, Task<Func<Task<bool>>?>>? PrepareConversion { get; init; }
    internal Func<Task<bool>>? PendingConversion { get; private set; }
    private bool _conversionTried;
    internal bool BareMention { get; init; }
    internal bool PrivateReview => history?.Reviewing == true;
    internal Action? ImageStarted { get; init; }
    internal bool ImageRequested { get; private set; }

    internal void BeginImage()
    {
        ImageRequested = true;
        ImageStarted?.Invoke();
    }

    private async Task<ChatTurn> ConvertAsync(string? source)
    {
        _conversionTried = true;
        PendingConversion = await PrepareConversion!(source);
        _requiresHistory |= PendingConversion != null && history != null;
        return PendingConversion != null ? new("user", "[file conversion queued]", []) :
            new("user", "[media source unavailable; ask for an attachment or a link to the media]", [])
            { Outcome = Audit.AuditCode.SourceUnavailable };
    }

    internal int Active => (videos?.Current?.Active ?? 0) + 1;

    internal ChannelReports? Reports => _reports;

    internal bool EmptyReport => Job.NoMessages && _reports?.Skipped is null or 0;

    internal bool Used => _results.Count != 0;

    internal void RejectCall()
    {
        _elapsed.Start();
        _calls++;
    }

    internal int Reserve => Available().Any() ? ExtraBytes : 0;

    internal string TimeHint => (history?.Clock ?? ChannelClock.At(_time)).Hint;

    internal string Hint => string.Join('\n', new[]
    {
        BareMention ? history == null ? "[bare mention; channel history unavailable]" :
            $"[bare mention by user {history.RequesterId}]" : null,
        history?.Hint,
        history?.Caller is { } caller && (caller.Mentions.Length > 0 || history.Members?.CanWrite == true) ? caller.Hint : null,
        history?.Members?.Hint,
        history == null ? null : $"[message search scope: {ScopeName}; requester: self; audience: here]",
        (history?.RecentSearch ?? history?.PreviousSearch) is { } task
            ? "[recent message search] " + JsonSerializer.Serialize(task.Variants.Select((v, i) => new
            {
                variant = (i + 1).ToString(), query = v.Query, author = v.Author?.ToString(), order = v.Oldest ? "oldest" : "newest",
                v.Hits, v.More, v.Incomplete, earliest = v.Earliest?.ToString(), v.Period
            })) : null,
        PrivateReview ? "[private preview only; prepare a complete publishable answer; omit private details unrelated to the request]" : null,
        !BareMention || Context?.HasRequest == true ? history?.ImageSearchHint : null,
        ReferenceHint(),
        CapabilityHint(),
        history?.FollowUp == null ? null : $"[pending local summary: {history.ReportStart} to {history.ReportEnd}, end exclusive. Use summarize_period only if the requester confirms or asks to redo the previous summary.]",
        history?.PeriodHint is { } period ? $"{period}\n[message links: {history.LinkPrefix}CHANNEL_ID/MESSAGE_ID]" : null,
        MemoryHint()
    }.Where(part => !string.IsNullOrEmpty(part)));

    internal void Start(IReadOnlyList<ChatTurn> turns)
    {
        if (history?.PreviousSearch?.Dependencies is { } sources && !PrivateReview)
        {
            _dependencies.UnionWith(sources);
        }

        foreach (var turn in turns)
        {
            if (turn.Trace != null)
            {
                _dependencies.UnionWith(turn.Trace.Channels);
            }
        }

        _remaining = Math.Min(ExtraBytes, ChatInputBudget.TextLimit - turns.Sum(turn => Encoding.UTF8.GetByteCount(turn.Text)));
        foreach (var url in turns.SelectMany(turn => turn.ImageDataUrls))
        {
            var bytes = (int)(url.AsSpan(url.IndexOf(',') + 1).TrimEnd('=').Length * 3L / 4);
            _budget.TryAdd(bytes, true);
        }
    }

    internal async Task<IReadOnlyList<ChatTurn>?> PrepareAsync(IReadOnlyList<ChatTurn> turns)
    {
        Start(turns);
        if (BareMention && !Remote)
        {
            _requiresHistory = history != null;
            if (!CanSend)
            {
                return null;
            }

            if (history == null || !Available().Contains("read_history"))
            {
                return turns;
            }

            await ExecuteAsync("read_history", "{}", automatic: true);
            if (!CanSend || Context?.HasRequest != true)
            {
                return CanSend ? WithResults(turns) : null;
            }
        }

        if (Context is { } input && Records.ManualNote.Automatic(input) is { } note &&
            Status(Registry["add_member_note"]).Enabled)
        {
            await ExecuteAsync("add_member_note", JsonSerializer.Serialize(new { member = note.User.ToString(), text = note.Text }, _json), automatic: true);
            return HasDraft || !CanSend ? null : WithResults(turns);
        }

        if (history?.AmbiguousSearch == true)
        {
            return WithResults(turns);
        }

        if (history?.PreviousSearch is { } previous && Available().Contains("search_messages"))
        {
            await ExecuteAsync("search_messages", JsonSerializer.Serialize(new
            {
                mode = "continue",
                variant = "1",
                query = previous.Query,
                author = previous.Author?.ToString(),
                offset = previous.Offset
            }), automatic: true);
            return CanSend ? WithResults(turns) : null;
        }

        if (history?.DirectImageSearch == true && Available().Contains("search_images"))
        {
            await ExecuteAsync("search_images", "{}", automatic: true);
            return WithResults(turns);
        }

        if (history?.CanSummarize != true || !history.DirectSummary)
        {
            return Used ? WithResults(turns) : turns;
        }

        if (!Job.Started)
        {
            var tool = history.Reports?.Explicit == true ? "summarize_channels" : "summarize_period";
            await ExecuteAsync(tool, "{}", automatic: true);
            if (!Job.Started)
            {
                Job.AccessDenied = true;
            }

            if (!PrivateReview)
            {
                BotLogger.Information("Чат: {Tool}, период {From} — {To}, каналов {Channels}, прочитано {Read}, пропущено {Skipped}",
                tool, history.ReportStart!, history.ReportEnd!, Job.Channels, Job.Read, history.Reports?.Skipped ?? 0);
            }
        }

        return Job.Token.IsCancellationRequested || !Job.CanDeliver || Job.Channels == 0 || EmptyReport
            ? null : WithResults(turns);
    }

    private static ChatTurn Text(string value) => new("user", value, []);
    private static async Task<ChatTurn> Wrap(Task<string> value) => Text(await value);

    internal async Task<ChatTurn> ExecuteAsync(string name, string arguments, bool automatic = false)
    {
        if (!Registry.TryGetValue(name, out var tool))
        {
            return Error("unknown_tool");
        }

        _requiresHistory |= tool.NeedsHistory && history != null;
        var available = Status(tool);
        if (!available.Enabled)
        {
            BotLogger.Information("Чат: вход {Route}, вызов {Tool}, этап проверки, код {Code}",
                Context?.Route ?? TurnRoute.Direct, name, available.Reason);
            var blocked = Result(new { status = "unavailable", available.State, available.Reason, available.Next }) with
            { Outcome = available.Reason == "channel_request_required" ? AuditCode.ChannelUnavailable : AuditCode.Unavailable };
            if (tool.Recorded && Stop == null && !PrivateReview && _reports?.PreviewOnly != true)
            {
                TrackOperation(name, blocked, false);
            }

            return blocked;
        }

        if (tool.NeedsHistory && history?.CheckLocalAccess?.Invoke() == false)
        {
            return Error("history_unavailable");
        }

        history?.Outcome = AuditCode.Ok;
        if (tool.Recorded)
        {
            Job.Audit?.Record(AuditStage.ToolStarted, tool: name);
        }

        _elapsed.Start();
        _calls++;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        ChatTurn result;
        try
        {
            using var json = JsonDocument.Parse(arguments);
            var args = json.RootElement;
            if (arguments.Length > 1024 || !tool.Accepts(args))
            {
                result = name == "attach_images" ? references!.Attach([]) : Error("invalid_arguments", "unavailable");
            }
            else
            {
                var call = new ToolArguments(name, args, automatic);
                result = await tool.Execute(this, call);
                if (history?.Outcome is { } outcome && result.Outcome == AuditCode.Ok)
                {
                    result = result with { Outcome = outcome };
                }
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: инструмент {Tool} недоступен ({ErrorType})", name, ex.GetType().Name);
            result = new("user", "[tool failed or invalid arguments]", []) { Outcome = AuditCode.ToolFailed };
        }

        BotLogger.Information("Чат: вход {Route}, вызов {Tool}, этап {Phase}, код {Code}, {Duration} мс",
            Context?.Route ?? TurnRoute.Direct, name, automatic ? "automatic" : "model", result.Outcome,
            (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        var inspection = result;
        if (Context != null && !HasDraft && !Job.Started && _remaining > 2048 &&
            (tool.Group is ToolGroup.History or ToolGroup.Search or ToolGroup.Media || name == "reopen_source") &&
            ReferenceHint(newOnly: true) is { } refs)
        {
            result = result with { Text = result.Text + "\n" + refs };
        }

        var prefix = automatic && !Job.Started ? $"[automatic tool: {name}]\n" : "";
        var overhead = Encoding.UTF8.GetByteCount(prefix) + 64;
        var text = ChatInputBudget.LimitText(result.Text, _remaining - overhead);
        _remaining -= Encoding.UTF8.GetByteCount(text) + overhead;
        var truncated = text.Length < result.Text.Length;
        result = result with { Text = truncated ? text + "\n[truncated: context limit]" : text };
        TrackOperation(name, result, truncated);
        _results.Add(automatic ? result with { Text = prefix + result.Text } : result);
        if (tool.Effect == ToolEffect.Inspect)
        {
            _inspections.Add(inspection with { Text = ChatInputBudget.LimitText(inspection.Text, Encoding.UTF8.GetByteCount(text)) });
        }

        return result;
    }

    // Страницы канала нужны только до ответа, включая переход на другой API.
    internal IReadOnlyList<ChatTurn> WithResults(IReadOnlyList<ChatTurn> selected) =>
        [.. selected.SkipLast(1), _results.Aggregate(selected[^1], WithInspection)];

    internal ChatReply ResolveImageLinks(ChatReply reply)
    {
        if (history == null || !reply.Text.Contains("[[", StringComparison.Ordinal))
        {
            return reply;
        }

        _requiresHistory = true;
        return reply with { Text = history.ResolveImageLinks(reply.Text) };
    }

    internal ChatTurn IncludeResults(ChatTurn turn) => _inspections.Aggregate(turn, WithInspection);

    internal ChatReply WithAttachments(ChatReply reply)
    {
        if (!CanSend)
        {
            return reply;
        }

        var result = !PrivateReview && references != null ? references.WithAttachments(reply) : reply;
        return _selected.Count == 0 ? result : result with { Images = [.. result.Images, .. _selected.Values] };
    }
}
