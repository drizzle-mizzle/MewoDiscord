using MewoDiscord.Chat.Memory;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed partial class ChatTools
{
    internal void RecordNotice(string code, bool retryable = false)
    {
        var tool = _reports?.PreviewOnly == true ? "list_channels" :
            _reports?.Explicit == true ? "summarize_channels" : "summarize_period";
        _memory.Record(_time, tool, "error", code, retryable);
    }

    internal void RecordPreview(int count) =>
        _memory.Record(_time, "list_channels", "success", count == 0 ? "empty" : "ok");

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

    internal void RecordResponseFailure(ChatReply reply) =>
        _memory.Record(_time, "chat_response", "error", reply.Unauthorized ? "unauthorized" : reply.Failure?.Code ?? "model_unavailable", !reply.Unauthorized);

    private void TrackOperation(string name, ChatTurn result, bool truncated)
    {
        if (_systemTools.Contains(name))
        {
            return;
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
            _memory.Record(_time, name, status, code, code is "timeout" or "read_failed" or "digest_failed" || code.StartsWith("proxy_", StringComparison.Ordinal),
                local ? Job.Read : null, local && Job.Channels > 0 ? Job.Channels : null,
                Job.AccessDenied ? null : Job.Read > 0);
            return;
        }

        var first = result.Text.Split('\n', 2)[0];
        var outcome = first switch
        {
            "[channel unavailable]" or "[channel selection unavailable]" => "channel_unavailable",
            "[tool failed or invalid arguments]" => "tool_failed",
            "[history exhausted]" => "history_exhausted",
            "[invalid message search arguments]" or "[invalid message search dates]" or
                "[message search author unavailable or ambiguous]" => "invalid_arguments",
            "[message search unavailable]" or "[search anchor unavailable]" => "unavailable",
            "[message index not ready; search incomplete]" => "indexing",
            _ when name == "search_messages" && first.Contains("incomplete", StringComparison.Ordinal) => "partial_coverage",
            _ when name == "check_channel_access" && first.Contains("\"unavailable\"", StringComparison.Ordinal) => "unavailable",
            "[search image unavailable]" => "source_unavailable",
            _ when name == "search_messages" && first.StartsWith("[message search: 0 hits;", StringComparison.Ordinal) => "empty",
            _ when name == "read_history" && first.StartsWith("[channel history: 0 messages,", StringComparison.Ordinal) => "empty",
            "[invalid image search arguments]" => "invalid_arguments",
            _ when name == "attach_images" && first.StartsWith("[invalid image selection", StringComparison.Ordinal) => "invalid_arguments",
            _ when name is "get_avatar" or "search_web_images" && result.ImageDataUrls.Count == 0 => "source_unavailable",
            "[image search author unavailable or ambiguous]" => "invalid_arguments",
            "[no matching image search to continue]" => "unavailable",
            "[image selection exceeds limit]" => "limit",
            "[message unavailable]" or "[file unavailable]" or "[video unavailable]" or "[images unavailable]" => "source_unavailable",
            "[image search unavailable]" or "[period unavailable]" or "[report unavailable]" or "[music lookup unavailable]" => "unavailable",
            _ when name == "identify_music" => result.Text.Contains("[music match unavailable]", StringComparison.Ordinal)
                ? "no_match" : result.Text.Contains("[music match ", StringComparison.Ordinal) ? "match" : "invalid_arguments",
            _ when name is "open_video" or "inspect_video" && result.ImageDataUrls.Count == 0 => "no_frames",
            _ when first.StartsWith("[select ", StringComparison.Ordinal) => "invalid_arguments",
            _ when name == "search_images" && history?.ImageSearchPartial == true => "partial_coverage",
            _ when truncated || name == "read_period" && history?.PartialCoverage != null => "partial_coverage",
            _ => "ok"
        };
        var state = outcome switch
        {
            "ok" or "match" or "no_match" or "history_exhausted" or "empty" => "success",
            "partial_coverage" or "no_frames" => "partial",
            _ => "error"
        };
        _memory.Record(_time, name, state, outcome, outcome is "tool_failed" or "indexing");
    }

    internal ChatTurn Remember(ChatTurn turn, ulong requestId, string question, ChatContext context, bool generated)
    {
        var channels = _dependencies.Concat(Directory?.Exposed ?? []).Distinct().Order().ToArray();
        var sources = new List<ulong> { requestId };
        if (history?.QuotedId is { } quoted)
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
            ImageSearch: history?.SearchProgress, Tiles: history?.Tiles.Count > 0 ? [.. history.Tiles] : null,
            PendingReport: !Job.Started && kind == "conversation" ? history?.PendingSummary : null);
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
