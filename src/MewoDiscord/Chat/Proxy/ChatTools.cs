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
    internal bool BareMention { get; init; }
    internal bool PrivateReview => history?.Reviewing == true;
    internal Action? ImageStarted { get; init; }
    internal bool ImageRequested { get; private set; }

    internal void BeginImage()
    {
        ImageRequested = true;
        ImageStarted?.Invoke();
    }

    internal int Active => (videos?.Current?.Active ?? 0) + 1;

    internal ChannelReports? Reports => _reports;

    internal bool EmptyReport => Job.NoMessages && _reports?.Skipped is null or 0;

    internal bool Used => _calls > 0;

    internal int Reserve => Available().Any() ? ExtraBytes : 0;

    internal string TimeHint => (history?.Clock ?? ChannelClock.At(_time)).Hint;

    internal string Hint => string.Join('\n', new[]
    {
        BareMention ? history == null ? "[bare mention; channel history unavailable]" :
            $"[bare mention by user {history.RequesterId}]" : null,
        history?.Hint,
        history?.Members?.Hint,
        history == null ? null : $"[message search scope: {ScopeName}; requester: self; audience: here]",
        (history?.RecentSearch ?? history?.PreviousSearch) is { } task
            ? "[recent message search] " + JsonSerializer.Serialize(task.Variants.Select((v, i) => new
            {
                variant = (i + 1).ToString(), query = v.Query, author = v.Author?.ToString(), order = v.Oldest ? "oldest" : "newest",
                v.Hits, v.More, v.Incomplete, earliest = v.Earliest?.ToString(), v.Period
            })) : null,
        PrivateReview ? "[private preview only; prepare a complete publishable answer; omit private details unrelated to the request]" : null,
        BareMention ? null : history?.ImageSearchHint,
        history?.FollowUp == null ? null : $"[pending local summary: {history.ReportStart} to {history.ReportEnd}, end exclusive. Use summarize_period only if the requester confirms or asks to redo the previous summary.]",
        history?.PeriodHint is { } period ? $"{period}\n[message links: {history.LinkPrefix}CHANNEL_ID/MESSAGE_ID]" : null,
        MemoryHint()
    }.Where(part => !string.IsNullOrEmpty(part)));

    internal void Start(IReadOnlyList<ChatTurn> turns)
    {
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
        if (BareMention)
        {
            if (history == null || !Available().Contains("read_history"))
            {
                return turns;
            }

            _requiresHistory = true;
            if (!CanSend)
            {
                return null;
            }

            await ExecuteAsync("read_history", "{}", automatic: true);
            return CanSend ? WithResults(turns) : null;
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
            await ExecuteAsync("search_images", "{}");
            return WithResults(turns);
        }

        if (history?.CanReadPeriod != true || !history.DirectSummary)
        {
            return turns;
        }

        if (!Job.Started)
        {
            var tool = history.Reports?.Explicit == true ? "summarize_channels" : "summarize_period";
            await ExecuteAsync(tool, "{}");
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

    internal IEnumerable<string> Available()
    {
        if (Job.Token.IsCancellationRequested || Job.Started || _calls >= MaxCalls || _remaining < 2048 || _elapsed.Elapsed >= TimeSpan.FromMinutes(2))
        {
            yield break;
        }

        if (_reports?.PreviewOnly != true && !PrivateReview)
        {
            foreach (var name in _systemTools)
            {
                yield return name;
            }
        }

        if (_reports is { Explicit: true, Ready: false })
        {
            yield break;
        }

        if (history?.FollowUp != null && _remaining >= 4096)
        {
            yield return "summarize_period";
        }
        else if (history?.CanReadPeriod == true && _remaining >= 4096)
        {
            if (history.Reports?.PreviewOnly != true)
            {
                yield return "channel_stats";
            }

            if (history.Reports?.Explicit != true)
            {
                yield return "summarize_period";
            }
        }

        if (_reports is { Ready: true } reports)
        {
            if (reports.Ran)
            {
                yield break;
            }

            yield return "list_channels";
            if (reports.PreviewOnly)
            {
                yield break;
            }

            if (reports.CanRead)
            {
                yield return "read_channel";
            }

            if (history?.CanReadPeriod == true && _remaining >= 4096)
            {
                yield return "summarize_channels";
            }
        }

        if (history != null)
        {
            if (!PrivateReview && history.Members is { } members)
            {
                yield return "get_member_info";
                yield return "read_first_message";
                if (members.CanWrite && members.Draft == null)
                {
                    yield return "read_member_source";
                    yield return "ensure_member_record";
                    yield return "add_member_note";
                }
            }

            yield return "check_channel_access";
            if (history.CanSearchMessages)
            {
                yield return "search_messages";
            }

            if (history.CanReadAround)
            {
                yield return "read_around";
            }
        }

        if (references?.CanAttach == true && !PrivateReview)
        {
            yield return "attach_images";
        }

        if (_budget.Available(true) > 0 && !PrivateReview)
        {
            if (references?.CanGetAvatar == true)
            {
                yield return "get_avatar";
            }

            if (references?.CanSearch == true)
            {
                yield return "search_web_images";
            }
        }

        if (_reports?.Explicit == true && history?.HasSearchHits != true)
        {
            yield break;
        }

        if (history != null)
        {
            if (history.CanReadPeriod && _reports?.Explicit != true)
            {
                yield return "read_period";
            }

            if (history.More && _reports?.Explicit != true)
            {
                yield return "read_history";
            }

            yield return "read_messages";
            if (history.HasSearchHits && _selected.Count < 10)
            {
                yield return "attach_search_image";
            }
        }

        if (videos?.CanIdentify == true)
        {
            yield return "identify_music";
        }

        if (_budget.Available(true) > 0)
        {
            if (history?.CanSearchImages == true && history.PreviousSearch == null && _reports?.Explicit != true && _remaining >= 4096)
            {
                yield return "search_images";
            }

            if (history?.CanInspect == true)
            {
                yield return "inspect_images";
            }

            if (history != null && videos?.CanOpen == true)
            {
                yield return "open_video";
            }

            if (videos?.ToolAvailable == true)
            {
                yield return "inspect_video";
            }
        }
    }

    internal async Task<ChatTurn> ExecuteAsync(string name, string arguments, bool automatic = false)
    {
        if (!Available().Contains(name))
        {
            return new("user", "[tool unavailable]", []);
        }

        history?.Outcome = AuditCode.Ok;

        if (!_systemTools.Contains(name))
        {
            Job.Audit?.Record(AuditStage.ToolStarted, tool: name);
        }

        _elapsed.Start();
        _calls++;
        ChatTurn result;
        try
        {
            using var json = JsonDocument.Parse(arguments);
            var args = json.RootElement;
            string[] Strings(string key) => [.. args.GetProperty(key).EnumerateArray().Select(value => value.GetString() ?? "")];

            string? Option(string key) => args.TryGetProperty(key, out var value) ? value.GetString() : null;

            _requiresHistory |= name is "get_member_info" or "read_first_message" or "read_member_source" or "add_member_note" or "ensure_member_record" or "read_history" or "read_messages" or "search_messages" or "read_around" or "search_images" or "inspect_images" || name == "get_avatar" && history != null &&
                ulong.TryParse(Option("user"), out var userId) && history.HasVisibleAuthor(userId);
            var summary = history?.CanReadPeriod == true && ChannelReports.WantsSummary(history.Query);
            var reportBytes = _remaining - 64;
            var ids = name is "channel_stats" or "summarize_channels" && args.TryGetProperty("ids", out _) ? Strings("ids") : [];
            async Task<ChatTurn> ReportAsync(ChannelReports reports, string[] ids, bool statistics = false) =>
                new("user", await reports.SummarizeAsync(ids, reportBytes, Job, statistics), [])
                { Outcome = Job.Started ? AuditCode.Ok : AuditCode.ChannelUnavailable };

            result = name switch
            {
                _ when _systemTools.Contains(name) => await SystemAsync(name, args),
                "get_member_info" or "read_first_message" or "read_member_source" or "add_member_note" or "ensure_member_record" => new("user", await history!.Members!.ExecuteAsync(
                    name, Option("member"), Option("topic"), Option("source"), Option("text"),
                    args.TryGetProperty("source_ids", out _) ? Strings("source_ids") : [], [.. _dependencies], Job.Token), []),
                "check_channel_access" => CheckAccess(args),
                "list_channels" => new("user", _reports!.ListChannels(), []),
                "read_channel" when summary => await ReportAsync(_reports!, [args.GetProperty("channel").GetString() ?? ""]),
                "read_period" when summary => await ReportAsync(ChannelReports.Local(history!), []),
                "read_channel" => await _reports!.ReadTurnAsync(args.GetProperty("channel").GetString() ?? "", _remaining - 64, Job.Audit),
                "summarize_channels" when ids.Length == 0 && _reports?.Explicit != true =>
                    new("user", "[select channel IDs or use summarize_period for this channel]", []) { Outcome = AuditCode.InvalidArguments },
                "summarize_channels" => await ReportAsync(_reports!, ids),
                "summarize_period" => await ReportAsync(ChannelReports.Local(history!), []),
                "channel_stats" => await ReportAsync(_reports is { } scope && (scope.Explicit || ids.Length != 0)
                    ? scope : ChannelReports.Local(history!), ids, true),
                "read_period" => new("user", await history!.ReadPeriodAsync(_remaining - 64), []),
                "read_history" => new("user", await history!.ReadPageAsync(), []),
                "search_messages" when Option("scope") is { } scope && scope != ScopeName ||
                    args.EnumerateObject().Any(p => p.Name is not ("query" or "scope" or "ids" or "from" or "through" or "author" or "offset" or "mode" or "order" or "variant")) =>
                    new("user", "[message search unavailable]", []) { Outcome = AuditCode.ScopeViolation },
                "search_messages" => new("user", await history!.SearchMessagesAsync(Option("query"), Option("from"), Option("through"),
                    Option("author"), args.TryGetProperty("offset", out var offset) ? offset.GetInt32() : 0,
                    args.TryGetProperty("ids", out _) ? Strings("ids") : null, Option("order"), Option("mode"), Option("variant")), []),
                "attach_search_image" => await AttachSearchImageAsync(Option("file")),
                "read_around" => new("user", await history!.ReadAroundAsync(Option("id")), []),
                "read_messages" => new("user", await history!.ReadMessagesAsync(Strings("ids")), []),
                "get_avatar" => await references!.AvatarAsync(Option("user") ?? "self",
                    args.TryGetProperty("attach", out var attach) && attach.GetBoolean(), _budget, Job.Token),
                "attach_images" => references!.Attach(Strings("ids")),
                "search_web_images" => await references!.SearchAsync(Option("query") ?? "", _budget, Job.Token),
                "search_images" => await history!.SearchImagesAsync(_budget, Option("mode"), Option("from"), Option("through"), Option("author")),
                "inspect_images" => await history!.InspectAsync(Strings("files"), _budget),
                "open_video" when await history!.FileAsync(args.GetProperty("file").GetString() ?? "") is { } source =>
                    await videos!.OpenAsync(source.Message.Media, source.File, _budget),
                "inspect_video" => await videos!.RefineAsync(arguments, _budget),
                "identify_music" => await videos!.IdentifyAsync(args.GetProperty("video").GetInt32(),
                    args.GetProperty("start").GetDouble(), _budget),
                _ => new("user", "[file unavailable]", []) { Outcome = AuditCode.SourceUnavailable }
            };
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: инструмент {Tool} недоступен ({ErrorType})", name, ex.GetType().Name);
            result = new("user", "[tool failed or invalid arguments]", []) { Outcome = AuditCode.ToolFailed };
        }

        var prefix = automatic ? $"[automatic tool: {name}]\n" : "";
        var overhead = Encoding.UTF8.GetByteCount(prefix) + 64;
        var text = ChatInputBudget.LimitText(result.Text, _remaining - overhead);
        _remaining -= Encoding.UTF8.GetByteCount(text) + overhead;
        var truncated = text.Length < result.Text.Length;
        result = result with { Text = truncated ? text + "\n[truncated: context limit]" : text };
        TrackOperation(name, result, truncated);
        _results.Add(automatic ? result with { Text = prefix + result.Text } : result);
        if (name is "search_images" or "inspect_images" or "open_video" or "inspect_video" or "identify_music")
        {
            _inspections.Add(result);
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
