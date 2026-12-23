using MewoDiscord.Chat.Audit;
using MewoDiscord.Chat.Memory;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed partial class ChatTools
{
    private ulong? OperationOwner => history is { Reports.Explicit: true, RequesterId: > 0 } ? history.RequesterId : null;

    internal void RecordNotice(string code, bool retryable = false)
    {
        var tool = _reports?.PreviewOnly == true ? "list_channels" :
            _reports?.Explicit == true ? "summarize_channels" : "summarize_period";
        _memory.Record(_time, tool, "error", code, retryable, owner: OperationOwner, scope: ScopeName, operationId: Job.Audit?.Id);
    }

    internal void RecordPreview(int count) =>
        _memory.Record(_time, "list_channels", "success", count == 0 ? "empty" : "ok", owner: OperationOwner,
            scope: ScopeName, operationId: Job.Audit?.Id);

    internal void RecordMedia()
    {
        if (videos?.Summary.Length is not > 0)
        {
            return;
        }

        var skipped = videos.SkippedFrames;
        _memory.Record(_time, "inspect_video", skipped ? "partial" : "success", skipped ? "media_skipped" : "ok");
        if (videos.MusicFound is { } found)
        {
            _memory.Record(_time, "identify_music", "success", found ? "match" : "no_match");
        }
    }

    internal bool NoteAttempted { get; private set; }

    internal void MissingNote()
    {
        _memory.Record(_time, "add_member_note", "not_attempted", TransportUnsupported ? "transport_unsupported" : "needs_input",
            owner: history?.RequesterId, operationId: Job.Audit?.Id);
        Job.Audit?.Record(AuditStage.ToolFinished, AuditCode.NotAttempted, "add_member_note");
    }

    internal void RecordResponseFailure(ChatReply reply) =>
        _memory.Record(_time, "chat_response", "error", reply.Unauthorized ? "unauthorized" : reply.Failure?.Code ?? "model_unavailable",
            !reply.Unauthorized, owner: OperationOwner, scope: ScopeName, operationId: Job.Audit?.Id);

    private void TrackOperation(string name, ChatTurn result, bool truncated)
    {
        if (!Registry[name].Recorded)
        {
            return;
        }

        if (name == "add_member_note")
        {
            NoteAttempted = true;
            if (history?.Notes is { Draft: not null } work)
            {
                work.Track(_memory, _time, Job.Audit?.Id);
                Job.Audit?.Record(AuditStage.ToolFinished, AuditCode.Staged, name);
                return;
            }
        }

        if (Job.Started)
        {
            var code = Job switch
            {
                { Cancelled: true } => "cancelled",
                { Token.IsCancellationRequested: true } => "timeout",
                { Channels: 0, AccessDenied: true } => "access_denied",
                { Channels: 0, ProcessingFailed: true } => "processing_failed",
                { Channels: 0, Read: 0 } => "read_failed",
                { Channels: 0, DigestFailure.Unauthorized: true } => "unauthorized",
                { Channels: 0 } => Job.DigestFailure?.Failure?.Code ?? "digest_failed",
                _ when Job.Total.Partial || _reports?.Skipped > 0 => "partial_coverage",
                _ => Job.NoMessages ? "empty" : "ok"
            };
            var status = code switch
            {
                "ok" or "empty" => "success",
                "partial_coverage" => "partial",
                _ => "error"
            };
            var local = _reports?.Ran != true && Directory?.Exposed.Count is null or 0;
            var reportCode = Enum.TryParse<AuditCode>(code.Replace("_", ""), true, out var value) ? value : AuditCode.Failed;
            Job.Audit?.Record(AuditStage.SummaryCompleted, reportCode, name, Job.Read);
            Job.Audit?.Record(AuditStage.ToolFinished, reportCode, name);
            _memory.Record(_time, name, status, code, code is "timeout" or "read_failed" or "digest_failed" || code.StartsWith("proxy_", StringComparison.Ordinal),
                local ? Job.Read : null, local && Job.Channels > 0 ? Job.Channels : null,
                Job.AccessDenied ? null : Job.Read > 0, owner: OperationOwner, scope: ScopeName, operationId: Job.Audit?.Id);
            return;
        }

        var outcome = result.Outcome != AuditCode.Ok ? result.Outcome : history?.Outcome ?? AuditCode.Ok;
        if (outcome == AuditCode.Ok)
        {
            outcome = name switch
            {
                "get_avatar" or "search_web_images" or "inspect_images" when result.ImageDataUrls.Count == 0 => AuditCode.SourceUnavailable,
                "open_video" or "inspect_video" when result.ImageDataUrls.Count == 0 => AuditCode.NoFrames,
                "search_images" when history?.ImageSearchPartial == true => AuditCode.PartialCoverage,
                "read_period" when history?.PartialCoverage != null => AuditCode.PartialCoverage,
                _ when truncated => AuditCode.PartialCoverage,
                _ => AuditCode.Ok
            };
        }

        var state = outcome switch
        {
            AuditCode.Ok or AuditCode.Direct or AuditCode.PreviewRequired or AuditCode.Match or AuditCode.NoMatch or
                AuditCode.HistoryExhausted or AuditCode.Empty => "success",
            AuditCode.PartialCoverage or AuditCode.NoFrames => "partial",
            _ => "error"
        };
        if (name == "add_member_note")
        {
            state = "failed";
            outcome = outcome == AuditCode.Ok ? AuditCode.SourceUnavailable : outcome;
        }
        else if (name == "ensure_member_record" && history?.Members?.Ensured == true && outcome == AuditCode.Ok)
        {
            state = "saved";
        }

        Job.Audit?.Record(AuditStage.ToolFinished, outcome, name);
        _memory.Record(_time, name, state, AuditEvent.Name(outcome), outcome is AuditCode.ToolFailed or AuditCode.Indexing,
            owner: name is "search_messages" or "read_around" or "add_member_note" or "read_first_message" or "read_member_source" or "ensure_member_record" or "get_member_info"
                ? history?.RequesterId : OperationOwner, scope: ScopeName, operationId: Job.Audit?.Id,
            oldest: name == "search_messages" ? history?.LastSearch?.Oldest : null,
            more: name == "search_messages" ? history?.LastSearch?.More : null,
            searches: name == "search_messages" ? Job.Audit?.Searches : null,
            windows: name == "read_around" ? Job.Audit?.Windows : null);
    }

    internal ulong[] SourceChannels => [.. _dependencies.Concat(Directory?.Exposed ?? []).Distinct().Order()];

    internal ChatTurn Remember(ChatTurn turn, ulong requestId, string question, ChatContext context, bool generated)
    {
        var channels = SourceChannels;
        var sources = new List<ulong> { requestId };
        if (Context?.Caller is { MentionId: not null } caller)
        {
            sources.Add(caller.Id);
        }

        if (history?.QuotedId is { } quoted && history.ReadSources.Any(item => item.Id == quoted))
        {
            sources.Add(quoted);
        }

        if (history != null)
        {
            sources.AddRange(history.Sources);
        }

        if (videos?.Summary.Length > 0 && videos.Current != null)
        {
            sources.AddRange(videos.Current.Sources.Select(video => video.MessageId));
        }

        var kind = Job.Started ? "report" : generated ? "generated_image" : videos?.Summary.Length > 0 ? "video" :
            turn.ImageDataUrls.Count > 0 ? "images" : context.Posts?.Count > 0 || context.QuotedPosts?.Count > 0 ? "post" : "conversation";

        string? brief = null;
        if (turn.Text.Length > question.Length + 256 || _inspections.Count > 0 || kind is "images" or "video" or "post")
        {
            var labels = turn.Text.Split('\n').Where(IsMediaLabel).Take(20)
                .Select(line => SessionMemory.Excerpt(line, 240));
            var user = PrepareUserTurn(question, null, new(AuthorName: context.AuthorName, QuotedAuthor: context.QuotedAuthor));
            var compact = user.Text + "\n" + string.Join('\n', labels);
            if (compact.Length < turn.Text.Length)
            {
                brief = ChatInputBudget.LimitText(compact);
            }
        }

        var saved = sources.Distinct().Take(SessionMemory.MaxSources).ToArray();
        var trace = new TurnTrace(_time, kind, saved, channels, brief, Origins: history?.Origins(saved),
            ImageSearch: history?.CursorToRemember, Tiles: history?.Tiles.Count > 0 ? [.. history.Tiles] : null,
            PendingReport: history?.PendingSummary ?? history?.FollowUp, Requester: Context?.Actor ?? history?.RequesterId);
        return turn with { Trace = trace };
    }

    private static bool IsMediaLabel(string line) =>
        line.StartsWith("[files:", StringComparison.Ordinal) || line.StartsWith("[quoted files:", StringComparison.Ordinal) ||
        line.StartsWith("[images:", StringComparison.Ordinal) || line.StartsWith("[quoted images:", StringComparison.Ordinal) ||
        line.StartsWith("[duration:", StringComparison.Ordinal) || line.StartsWith("[music match ", StringComparison.Ordinal) ||
        line.StartsWith("[image search:", StringComparison.Ordinal) || line.StartsWith("[image sheet ", StringComparison.Ordinal) ||
        line.StartsWith("[tile ", StringComparison.Ordinal) || line.StartsWith("[source:", StringComparison.Ordinal) ||
        line.StartsWith("[video:", StringComparison.Ordinal) || line.StartsWith("[quoted video:", StringComparison.Ordinal) ||
        line.StartsWith("[post:", StringComparison.Ordinal) || line.StartsWith("[quoted post:", StringComparison.Ordinal) ||
        line.StartsWith("[url:", StringComparison.Ordinal) || line.StartsWith("[quoted url:", StringComparison.Ordinal);
}
