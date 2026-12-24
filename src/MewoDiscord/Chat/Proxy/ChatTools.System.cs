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

    private static readonly string[] _commands =
    [
        "File processing: convert_media can use an attachment, media link, quoted card, or local history message",
        "Discord commands: /help, /chatgpt new, /chatgpt sessions",
        "Admin interactions only: /purge, /say, /reinstall, /chatgpt-auth, /dossier (browse or delete only)",
        "Automatic previews: X, Telegram, YouTube. X translation via reaction"
    ];

    private readonly HashSet<ulong> _dependencies = [];
    private bool _requiresHistory;
    private readonly SessionMemory _memory = memory ?? new SessionMemory();
    private readonly DateTimeOffset _time = requestedAt ?? history?.Turn?.At ?? DateTimeOffset.UtcNow;
    private ChannelReports? _reports = history?.Reports;
    private ChannelReports? Directory => history?.Directory ?? _reports;

    internal bool CanDeliver => history?.CheckSession?.Invoke() != false &&
        (!_requiresHistory || history != null && history.CheckLocalAccess?.Invoke() != false) &&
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

    internal bool CanCarryGenerated(ChatGptSession session)
    {
        if (session.LastImage == null || Context == null || Remote || PrivateReview)
        {
            return false;
        }

        var source = session.History.LastOrDefault(t => t.Role == "assistant" && t.Trace?.Kind == "generated_image")?.Trace;
        return source?.Requester is { } actor && Context.Accepts(actor, source.At, source.ReplyId ?? 0) &&
            CanCarry(session.ImageChannels);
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

    private static ChatTurn Result(object value) => Text(JsonSerializer.Serialize(value, _json));
    private static ChatTurn Error(string code, string status = "error") =>
        Result(new { status, code }) with { Outcome = Audit.AuditCode.InvalidArguments };

    private string? CapabilityHint()
    {
        if (PrivateReview || _reports?.PreviewOnly == true)
        {
            return null;
        }

        return "[tool groups: " + string.Join(", ", Snapshot().GroupBy(row => row.Tool.Group)
            .Select(group => group.Key.ToString().ToLowerInvariant() + (group.Any(row => row.Access.Enabled) ? "" : " (see get_help)"))) +
            "; separate: Discord commands, file conversion, reactions]";
    }

    private ChatTurn Capabilities()
    {
        var tools = Snapshot().Select(row => (row.Tool.Name, row.Access)).ToArray();
        return Result(new
        {
            supported = tools.Select(t => t.Name),
            enabled = tools.Where(t => t.Access.Enabled).Select(t => t.Name),
            blocked = tools.Where(t => !t.Access.Enabled).Select(t => new { tool = t.Name, t.Access.State, t.Access.Reason, t.Access.Next }),
            channels = Directory?.Ready == true ? "available" : "unavailable",
            period = history?.PeriodHint,
            builtins = ProviderTools,
            separateActions = _commands
        });
    }

    private ChatTurn Help(string name)
    {
        if (!Registry.TryGetValue(name, out var tool))
        {
            return Error("unknown_tool");
        }

        var access = Status(tool);
        return Result(new
        {
            tool = name,
            tool.Description,
            parameters = tool.Schema,
            access.Enabled,
            access.State,
            access.Reason,
            access.Next
        });
    }

    // Совместимость с запросами старой версии. Группа открывает только список.
    private ChatTurn SelectGroup(string? group)
    {
        if (group == "channels")
        {
            _reports ??= Directory;
        }

        return Capabilities();
    }

    private ChatTurn EnvironmentInfo() => Result(new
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

    private ChatTurn Limits() => Result(new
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

    private ChatTurn ChannelInfo(string? channelId)
    {
        if (channelId == null || channelId == history!.ChannelId.ToString() || channelId == $"<#{history!.ChannelId}>")
        {
            return Result(new { channel = history!.ChannelId.ToString(), current = true, canRead = true });
        }

        return Directory?.Info(channelId) is { } info
            ? Result(new { channel = info.Id.ToString(), name = info.Name, canRead = true, canShare = true })
            : Error("channel_unavailable");
    }

    private ChatTurn OperationStatus(JsonElement args)
    {
        var id = args.TryGetProperty("id", out var number) ? number.GetInt64() : (long?)null;
        var operation = VisibleOperations().LastOrDefault(item => id == null || item.Id == id);
        return operation == null ? Error("operation_not_found") : Result(operation);
    }

    private ChatTurn SearchMemory(string? query)
    {
        var matches = _memory.Search(query ?? "", SnapshotAccess());
        var events = query == null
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

    private async Task<ChatTurn> ReadEventAsync(long id, string? message = null)
    {
        var entry = _memory.Events.FirstOrDefault(e => e.Id == id);
        if (entry == null || !Visible(entry.Channels))
        {
            return Error("event_unavailable");
        }

        _dependencies.UnionWith(entry.Channels);
        if (message == null)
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

        if (ulong.TryParse(message, out var source) &&
            entry.Sources.Contains(source))
        {
            var origin = entry.Origins?.GetValueOrDefault(source) ?? 0;
            if ((origin == 0 || entry.Channels.Contains(origin)) &&
                await history!.ReopenAsync(source, origin, verifiedSource: true) is { } refreshed)
            {
                return new("user", refreshed, []);
            }
        }

        return Error("source_unavailable");
    }
}
