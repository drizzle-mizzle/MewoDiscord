using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Infrastructure;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed partial class ChatTools
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly string[] _systemTools =
    [
        "get_capabilities", "get_environment", "get_help", "get_limits", "get_channel_info",
        "get_recent_operations", "get_operation_status", "get_session_summary", "search_memory", "recall_event", "reopen_source"
    ];

    private static readonly string[] _commands =
    [
        "Direct request with attached or quoted file: convert, trim, crop, resize, extract frame or audio",
        "Discord commands: /help, /chatgpt new, /chatgpt sessions",
        "Admin interactions only: /purge, /say, /reinstall, /chatgpt-auth, /dossier",
        "Automatic previews: X, Telegram, YouTube. X translation via reaction"
    ];

    private readonly HashSet<ulong> _dependencies = [];
    private bool _requiresHistory;
    private readonly SessionMemory _memory = memory ?? new SessionMemory();
    private readonly DateTimeOffset _time = requestedAt ?? DateTimeOffset.UtcNow;
    private ChannelReports? _reports = history?.Reports;
    private ChannelReports? Directory => history?.Directory ?? _reports;

    internal bool CanDeliver => (!_requiresHistory || history != null && history.CheckLocalAccess?.Invoke() != false) &&
        Directory?.CanDeliver != false &&
        (_dependencies.Count == 0 || Directory != null && _dependencies.All(Directory.SnapshotAccess()));

    internal bool CanSend => !Job.Token.IsCancellationRequested && CanDeliver &&
        (!Job.Started || Job.Channels > 0 && Job.CanDeliver);

    internal bool Visible(ulong[] channels) =>
        channels.Length == 0 || Directory != null && channels.All(Directory.SnapshotAccess());

    private Func<ulong[], bool> SnapshotAccess()
    {
        var access = new Dictionary<ulong, bool>();
        Func<ulong, bool>? check = null;
        bool Allowed(ulong id) => access.TryGetValue(id, out var ok)
            ? ok : access[id] = (check ??= Directory?.SnapshotAccess())?.Invoke(id) == true;
        return channels => channels.All(Allowed);
    }

    internal IReadOnlyList<ChatTurn> VisibleHistory(IReadOnlyList<ChatTurn> turns)
    {
        var visible = SnapshotAccess();
        var searching = history?.DirectImageSearch == true;
        return [.. turns.Where(turn => turn.Trace == null || visible(turn.Trace.Channels))
            .Select(turn => searching && turn.Trace?.ImageSearch != null ? turn with { ImageDataUrls = [] } : turn)];
    }

    internal bool CanCarry(ulong[] channels)
    {
        if (!Visible(channels))
        {
            return false;
        }

        _dependencies.UnionWith(channels);
        return true;
    }

    private Operation[] VisibleOperations() =>
        _memory.ForRequester(history?.CheckLocalAccess?.Invoke() == false ? null : history?.RequesterId);

    private string MemoryHint()
    {
        var operations = VisibleOperations();
        var last = operations.LastOrDefault();
        var operation = last == null ? "" : $"; last #{last.Id} {last.Tool}: {last.Status}/{last.Code} at {last.At:O}";
        if (_memory.Events.Count > 0 && (last == null || last.At < _memory.Events[^1].At))
        {
            operation += "; no tracked actions in the latest exchange";
        }

        var hint = $"[session memory: {_memory.Events.Count} indexed events, {operations.Length} recent operations{operation}]";
        if (history == null || _memory.Events.Count == 0 || history.CheckLocalAccess?.Invoke() == false)
        {
            return hint;
        }

        foreach (var item in _memory.Events.Where(item => item.Kind == "episode" && item.Channels.Length == 0).TakeLast(2))
        {
            _requiresHistory = true;
            hint += $"\n[session memory: episode #{item.Id}, {item.At:O}] {SessionMemory.Excerpt(item.Text, 640)}";
        }

        return hint;
    }

    private async Task<ChatTurn> SystemAsync(string name, JsonElement args)
    {
        static ChatTurn Result(object value) => new("user", JsonSerializer.Serialize(value, _json), []);
        static ChatTurn Error(string code) => Result(new { status = "error", code });
        string? Value(string key) => args.TryGetProperty(key, out var item) ? item.GetString() : null;
        var id = args.TryGetProperty("id", out var number) ? number.GetInt64() : (long?)null;
        switch (name)
        {
            case "get_capabilities":
                if (Value("group") == "channels")
                {
                    _reports ??= Directory;
                }

                return Result(new
                {
                    supported = ToolNames,
                    enabled = Available(),
                    channels = Directory?.Ready == true ? "available" : "unavailable",
                    period = history?.PeriodHint,
                    separateActions = _commands
                });
            case "get_environment":
                return Result(new
                {
                    time = TimeHint,
                    guild = history?.GuildId.ToString(),
                    channel = history?.ChannelId.ToString(),
                    requester = history?.RequesterId.ToString(),
                    sessionEvents = _memory.Events.Count,
                    recentOperations = VisibleOperations().Length,
                    activeVideo = videos?.Current == null ? (int?)null : Active,
                    period = history?.PeriodHint
                });
            case "get_help":
                var tool = Value("tool") ?? "";
                if (ToolHelp(tool) is not { } help)
                {
                    return Error("unknown_tool");
                }

                if (tool is "list_channels" or "read_channel" or "summarize_channels" or "channel_stats")
                {
                    _reports ??= Directory;
                }

                return Result(new
                {
                    tool,
                    help.Description,
                    parameters = JsonSerializer.Deserialize<JsonElement>(help.Schema),
                    enabled = Available().Contains(tool)
                });
            case "get_limits":
                return Result(new
                {
                    callsLeft = MaxCalls - _calls,
                    toolBytesLeft = _remaining,
                    contextBytes = ChatInputBudget.TextLimit,
                    historyMessagesLeft = history?.Remaining ?? 0,
                    messageLookupsLeft = history?.Lookups ?? 0,
                    messageSearchesLeft = history?.SearchesLeft ?? 0,
                    searchWindowsLeft = history?.WindowsLeft ?? 0,
                    imageSearchMessages = ChannelHistory.ImageSearchLimit,
                    imageFilesLeft = history?.ImageSlots ?? 0,
                    sheetsLeft = history?.Sheets ?? 0,
                    reportMessages = Job.Remaining,
                    reportBatches = ReportJob.MaxParts,
                    reportChannels = ChannelReports.MaxChannels,
                    reportMinutes = ReportJob.TimeoutMinutes
                });
            case "get_channel_info":
                if (history == null || history.CheckLocalAccess?.Invoke() == false)
                {
                    return Error("history_unavailable");
                }

                var channelId = Value("channel");
                if (channelId == null || channelId == history.ChannelId.ToString() || channelId == $"<#{history.ChannelId}>")
                {
                    return Result(new { channel = history.ChannelId.ToString(), current = true, canRead = true });
                }

                _reports ??= Directory;
                return _reports?.Info(channelId) is { } info
                    ? Result(new { channel = info.Id.ToString(), name = info.Name, canRead = true, canShare = true })
                    : Error("channel_unavailable");
            case "get_recent_operations":
                return Result(new { operations = VisibleOperations().Reverse() });
            case "get_operation_status":
                var operation = VisibleOperations().LastOrDefault(item => id == null || item.Id == id);
                return operation == null ? Error("operation_not_found") : Result(operation);
        }

        if (history == null || history.CheckLocalAccess?.Invoke() == false)
        {
            return Error("history_unavailable");
        }

        _requiresHistory = true;
        if (name is "search_memory" or "get_session_summary")
        {
            var query = name == "search_memory" ? args.GetProperty("query").GetString() ?? "" : "";
            var matches = _memory.Search(query, SnapshotAccess());
            var events = name == "get_session_summary"
                ? matches.Where(e => e.Pinned || e.Kind == "episode").Take(4).Concat(matches).DistinctBy(e => e.Id).Take(6).ToArray()
                : [.. matches.Take(6)];
            foreach (var item in events)
            {
                _dependencies.UnionWith(item.Channels);
            }

            return Result(new
            {
                events = events.Select(item => new
                {
                    item.Id,
                    item.At,
                    item.Kind,
                    item.Pinned,
                    excerpt = SessionMemory.Excerpt(item.Text, 640)
                })
            });
        }

        var entry = _memory.Events.FirstOrDefault(e => e.Id == id);
        if (entry == null || !Visible(entry.Channels))
        {
            return Error("event_unavailable");
        }

        _dependencies.UnionWith(entry.Channels);
        if (name == "recall_event")
        {
            return Result(new
            {
                entry.Id,
                entry.At,
                entry.Kind,
                entry.Text,
                entry.Pinned,
                messages = entry.Sources.Select(key => key.ToString())
            });
        }

        if (name == "reopen_source" && ulong.TryParse(Value("message"), out var source) &&
            entry.Sources.Contains(source))
        {
            var origin = entry.Origins?.GetValueOrDefault(source) ?? 0;
            if ((origin == 0 || entry.Channels.Contains(origin)) &&
                await history.ReopenAsync(source, origin, verifiedSource: true) is { } refreshed)
            {
                return new("user", refreshed, []);
            }
        }

        return Error("source_unavailable");
    }
}
