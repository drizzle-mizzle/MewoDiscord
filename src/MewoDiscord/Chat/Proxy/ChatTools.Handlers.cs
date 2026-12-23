using MewoDiscord.Chat.Audit;
using MewoDiscord.Chat.History;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed partial class ChatTools
{
    private bool Summary => history?.CanReadPeriod == true && ChannelReports.WantsSummary(history.Query);

    private async Task<ChatTurn> ReportAsync(ChannelReports reports, string[] ids, bool statistics = false) =>
        Text(await reports.SummarizeAsync(ids, _remaining - 64, Job, statistics)) with
        { Outcome = Job.Started ? AuditCode.Ok : AuditCode.ChannelUnavailable };

    private Task<ChatTurn> ReadChannelAsync(string id) => Summary ? ReportAsync(_reports!, [id]) :
        _reports!.ReadTurnAsync(id, _remaining - 64, Job.Audit);

    private Task<ChatTurn> PeriodAsync() => Summary ? ReportAsync(ChannelReports.Local(history!), []) :
        Wrap(history!.ReadPeriodAsync(_remaining - 64));

    private Task<ChatTurn> CrossReportAsync(string[] ids) => ids.Length == 0 && !Remote
        ? Task.FromResult(Error("select_channels_or_use_summarize_period")) : ReportAsync(_reports!, ids);

    private Task<ChatTurn> StatsAsync(string[] ids) => !Remote && ids.Length > 0
        ? Task.FromResult(Error("channel_unavailable")) : ReportAsync(Remote ? _reports! : ChannelReports.Local(history!), ids, true);

    private Task<ChatTurn> SearchAsync(ToolArguments args)
    {
        if (args.Get("scope") is { } scope && scope != ScopeName)
        {
            return Task.FromResult(Text("[message search unavailable]") with { Outcome = AuditCode.ScopeViolation });
        }

        return Wrap(history!.SearchMessagesAsync(args.Get("query"), args.Get("from"), args.Get("through"),
            ResolveKey("member", args.Get("author")), args.Json.TryGetProperty("offset", out var offset) ? offset.GetInt32() : 0,
            args.Json.TryGetProperty("ids", out _) ? args.List("ids") : null, args.Get("order"), args.Get("mode"),
            ResolveKey("search", args.Get("variant"))));
    }

    private Task<ChatTurn> MemberAsync(ToolArguments args)
    {
        var member = ResolveKey("member", args.Get("member"));
        if (args.Name == "add_member_note" && Context != null && args.Get("text") is { } text &&
            args.Get("source") == null && args.List("source_ids").Length == 0 &&
            ulong.TryParse(member, out var user) && history!.Notes!.StageManual(Context, user, text))
        {
            return Task.FromResult(Text("[note staged for server checks]"));
        }

        if (args.Automatic || history!.Members == null || member is "invalid_reference" or "ambiguous")
        {
            return Task.FromResult(Error("clarify_member_or_text"));
        }

        return Wrap(history.Members.ExecuteAsync(args.Name, member, args.Get("topic"),
            args.Get("source"), args.Get("text"), args.List("source_ids"), [.. _dependencies], Job.Token));
    }

    private Task<ChatTurn> AvatarAsync(ToolArguments args)
    {
        var user = ResolveKey("member", args.Get("user") ?? "self");
        if (user is "ambiguous" or "invalid_reference")
        {
            return Task.FromResult(Error("clarify_member"));
        }

        _requiresHistory |= history != null && ulong.TryParse(user, out var id) && history.CanUseMember(id);
        return references!.AvatarAsync(user!, args.Json.TryGetProperty("attach", out var attach) && attach.GetBoolean(), _budget, Job.Token);
    }

    private Task<ChatTurn> InspectImagesAsync(ToolArguments args) =>
        history!.InspectAsync([.. args.List("files").Select(key => ResolveKey("image", key)!)], _budget);

    private async Task<ChatTurn> OpenVideoAsync(string key)
    {
        var file = ResolveKey("video", key)!;
        if (key.StartsWith("video:", StringComparison.Ordinal) && file.StartsWith("active:", StringComparison.Ordinal) && int.TryParse(file.AsSpan(7), out var number))
        {
            return await videos!.ReopenAsync(number, _budget);
        }

        return await history!.FileAsync(file) is { } source
            ? await videos!.OpenAsync(source.Message.Media, source.File, _budget)
            : Text("[file unavailable]") with { Outcome = AuditCode.SourceUnavailable };
    }
}
