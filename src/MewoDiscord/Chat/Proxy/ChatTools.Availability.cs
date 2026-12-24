using MewoDiscord.Chat.History;
using MewoDiscord.Infrastructure;
using static MewoDiscord.Chat.Proxy.Availability;

namespace MewoDiscord.Chat.Proxy;

internal sealed partial class ChatTools
{
    private ChannelHistory? History => history;
    private VideoTurn? Video => videos;
    private ReferenceImages? Images => references;
    internal TurnContext? Context { get; init; } = history?.Turn;
    private bool HasRoom => _budget.Available(true) > 0;
    private bool Remote => history?.Reports?.Explicit == true;
    private bool FileScope => !Remote || history?.HasSearchHits == true;
    private Availability HistoryAccess => history == null ? NoHistory : Ready;
    private Availability LocalFilesAccess => FileScope ? Ready : Source("search_required", new("search_messages"));
    private Availability PageAccess => Remote ? Denied : history!.More ? Ready : Limit("history_limit");
    private Availability ChannelAccess => _reports != null ? Ready :
        Directory != null ? Input("select_group", new("get_capabilities", Group: "channels")) : Denied;
    private Availability ReadChannelAccess => !ChannelAccess.Enabled ? ChannelAccess :
        !Remote ? Input("channel_request_required") : _reports!.CanRead ? Ready : Limit("channel_limit");
    private Availability PeriodRequired => Input("period_missing", Context?.PeriodSource == null ? null : new("resolve_reference"));
    private Availability PeriodAccess => Remote ? Denied : history!.CanReadPeriod ? Ready : PeriodRequired;
    private Availability StatsAccess => _remaining < 4096 ? Limit("context_limit") :
        history!.CanSummarize && history.FollowUp == null ? Ready : PeriodRequired;
    private Availability LocalReportAccess => Remote ? Denied :
        history!.FollowUp != null && _remaining >= 4096 ? Ready : StatsAccess;
    private Availability CrossReportAccess => !Remote ? Input("channel_request_required") : StatsAccess;
    private Availability MessageSearchAccess => history!.SearchPage == null ? Disabled :
        history.CanSearchMessages ? Ready : Limit("search_limit");
    private Availability WindowAccess => history!.AroundPage == null ? Disabled :
        history.CanReadAround ? Ready : !history.HasSearchHits ? Source("hit_missing", new("search_messages")) : Limit("window_limit");
    private Availability SearchAttachmentAccess => !history!.HasSearchHits ? Source("hit_missing", new("search_messages")) :
        HasRoom && _selected.Count < 10 ? Ready : ImageLimit;
    private Availability ImageSearchAccess => Remote ? Denied : history!.ImagePage == null ? Disabled :
        history.PreviousSearch != null ? Input("text_search_active") : _remaining < 4096 ? Limit("context_limit") :
        HasRoom && history.CanSearchImages ? Ready : ImageLimit;
    private Availability InspectionAccess => !FileScope ? LocalFilesAccess : HasRoom && history!.CanInspect ? Ready : ImageLimit;
    private Availability MemberAccess => history!.Members == null ? Disabled : Ready;
    private Availability MemberSourceAccess => history!.Members is not { } members ? Disabled :
        !members.WriterAllowed ? Denied : members.Draft != null ? new("needs_confirmation", "note_staged") : Ready;
    private Availability EnsureAccess => !MemberSourceAccess.Enabled ? MemberSourceAccess :
        history!.Members!.Ensured ? Limit("already_executed") : history.Members.CanWrite ? Ready : Input("explicit_request_required");
    private Availability NoteAccess => history!.Notes is not { } work ? Disabled : !work.WriterAllowed ? Denied :
        history.Members?.CanPropose == true || Context != null && Records.ManualNote.Automatic(Context) != null
            ? Ready : Input("explicit_request_required");
    private Availability AvatarAccess => references == null ? Disabled : HasRoom && references.CanGetAvatar ? Ready : ImageLimit;
    private Availability WebPhotoAccess => references?.WebEnabled != true ? Disabled :
        HasRoom && references.CanSearch ? Ready : ImageLimit;
    private Availability AttachmentAccess => references == null ? Disabled :
        references.CanAttach ? Ready : Source("image_not_loaded", AvatarAccess.Enabled ? new("get_avatar") : null);
    private Availability ConversionAccess => PrepareConversion == null ? Disabled :
        Remote || history?.CheckLocalAccess?.Invoke() == false ? Denied :
        _conversionTried ? Limit("already_attempted") : Ready;
    private bool VideoEnabled => videos != null && AppConfig.MediaSettings.AnalyzeVideo && AppConfig.ChatGptSettings.UseVideoTool;
    private Availability OpenVideoAccess => !VideoEnabled ? Disabled : !FileScope ? LocalFilesAccess :
        HasRoom && videos!.CanOpen ? Ready : ImageLimit;
    private Availability MissingVideo => videos!.Current?.Sources.Any(v => v.Duration > 0) == true
        ? Limit("video_limit") : Source("video_not_loaded", history != null && OpenVideoAccess.Enabled
            ? new("open_video", SingleReference("video")) : null);
    private Availability MusicAccess => !VideoEnabled || !AppConfig.MediaSettings.AnalyzeSounds || !AppConfig.MediaSettings.RecognizeMusic
        ? Disabled : !FileScope ? LocalFilesAccess : videos!.CanIdentify ? Ready : MissingVideo;
    private Availability VideoAccess => !VideoEnabled ? Disabled : !FileScope ? LocalFilesAccess :
        !HasRoom ? ImageLimit : videos!.ToolAvailable ? Ready : MissingVideo;

    private Availability? Stop =>
        HasDraft ? new("needs_confirmation", "note_staged") :
        PendingConversion != null ? Limit("conversion_queued") :
        TransportUnsupported ? new("unavailable", "transport_unsupported") :
        Job.Token.IsCancellationRequested ? Limit("cancelled") :
        Job.Started || _reports?.Ran == true ? Limit("report_started") :
        _calls >= MaxCalls ? Limit("call_limit") : _remaining < 2048 ? Limit("context_limit") :
        _elapsed.Elapsed >= TimeSpan.FromMinutes(2) ? Limit("time_limit") : null;

    internal Availability Status(ToolDefinition tool) => Status(tool, _reports?.Ready != false, history?.CheckLocalAccess?.Invoke() != false, StopReason);

    private Availability? StopReason => Stop ?? (history?.CheckSession?.Invoke() == false ? Denied : null);

    private Availability Status(ToolDefinition tool, bool ready, bool local, Availability? stop)
    {
        if (stop != null)
        {
            return stop;
        }

        if (PrivateReview && !tool.InReview || !ready && (_reports?.Explicit == true || tool.Group == ToolGroup.Channels) ||
            _reports?.PreviewOnly == true && tool.Name != "list_channels")
        {
            return Denied;
        }

        if (tool.NeedsHistory && !local)
        {
            return new("denied", "history_unavailable");
        }

        if (tool.NeedsHistory && history == null)
        {
            return NoHistory;
        }

        return tool.Evaluate(this);
    }

    internal (ToolDefinition Tool, Availability Access)[] Snapshot()
    {
        var ready = _reports?.Ready != false;
        var local = history?.CheckLocalAccess?.Invoke() != false;
        var stop = StopReason;
        return [.. Registry.Values.Select(tool => (tool, Status(tool, ready, local, stop)))];
    }

    internal IEnumerable<string> Available() => Stop != null ? [] :
        Snapshot().Where(row => row.Access.Enabled).Select(row => row.Tool.Name);
}
