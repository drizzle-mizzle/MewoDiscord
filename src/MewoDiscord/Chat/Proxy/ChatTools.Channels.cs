using MewoDiscord.Chat.Audit;
using System.Text.Json;
using MewoDiscord.Chat.History;
using MewoDiscord.Media.Analysis;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed partial class ChatTools
{
    private readonly Dictionary<string, GeneratedImage> _selected = [];
    private string ScopeName => (history?.Reports?.Selection.Scope ?? ChannelScope.Current).ToString().ToLowerInvariant();

    private ChatTurn CheckAccess(JsonElement args)
    {
        static ChatTurn Result(AuditCode code)
        {
            var decision = code switch
            {
                AuditCode.Direct => "direct",
                AuditCode.PreviewRequired => "preview",
                AuditCode.VerifyFailed => "verify_failed",
                _ => "unavailable"
            };
            return new("user", JsonSerializer.Serialize(new { decision }), []) { Outcome = code };
        }

        string? Value(string key) => args.TryGetProperty(key, out var value) ? value.GetString() : null;
        if (history == null || history.CheckLocalAccess?.Invoke() == false ||
            Value("operation") is not ("search" or "read" or "summary" or "list") ||
            Value("actor") != "self" || Value("audience") != "here" ||
            Value("scope") is { } scope && scope != ScopeName ||
            args.EnumerateObject().Any(p => p.Name is not ("operation" or "actor" or "audience" or "scope" or "sources")))
        {
            return Result(AuditCode.ScopeViolation);
        }

        if (history.Reports is { Ready: false })
        {
            return Result(AuditCode.VerifyFailed);
        }

        var route = history.Reports?.Route ?? AccessRoute.Direct;
        if (route != AccessRoute.Direct)
        {
            return Result(route switch
            {
                AccessRoute.VerifyFailed => AuditCode.VerifyFailed,
                AccessRoute.Preview => AuditCode.PreviewRequired,
                _ => AuditCode.Unavailable
            });
        }

        if (args.TryGetProperty("sources", out var sources))
        {
            ulong[] allowed = history.Reports?.SearchTargets() ?? [history.ChannelId];
            if (sources.GetArrayLength() is 0 or > ChannelReports.MaxChannels ||
                sources.EnumerateArray().Any(id => !ChannelReports.TryParseChannelId(id.GetString() ?? "", out var key) ||
                    !allowed.Contains(key)))
            {
                return Result(AuditCode.ScopeViolation);
            }
        }

        return Result(PrivateReview ? AuditCode.PreviewRequired : AuditCode.Direct);
    }

    private async Task<ChatTurn> AttachSearchImageAsync(string? key)
    {
        var unavailable = new ChatTurn("user", "[search image unavailable]", []) { Outcome = AuditCode.SourceUnavailable };
        if (history == null || key == null || !ulong.TryParse(key.Split(':')[0], out var id) ||
            !history.IsHit(id) || await history.FileAsync(key) is not { } item || !item.File.Available ||
            !ChannelMessage.IsImage(item.File) || !CanSend || _selected.ContainsKey(key))
        {
            return unavailable;
        }

        var limit = Math.Min(_budget.Available(true), PublicationDraft.MaxBytes - _selected.Values.Sum(i => i.Content.Length));
        var url = new Uri(item.File.Url);
        var origin = item.Message.ChannelId == 0 ? history.ChannelId : item.Message.ChannelId;
        if (limit <= 0 || item.File.Size > limit || url.Scheme != Uri.UriSchemeHttps ||
            url.Host is not ("cdn.discordapp.com" or "media.discordapp.net") ||
            !url.AbsolutePath.StartsWith($"/attachments/{origin}/{item.File.Id}/", StringComparison.Ordinal))
        {
            return unavailable;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Job.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await (history.DownloadClient ?? MediaDownload.ChatHttp)
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is not { } length ||
            length <= 0 || length > limit)
        {
            return unavailable;
        }

        var bytes = new byte[(int)length];
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        await stream.ReadExactlyAsync(bytes, timeout.Token);
        if (DetectImageMime(bytes) is not { } mime || !CanSend || !_budget.TryAdd(bytes.Length, true))
        {
            return unavailable;
        }

        Job.Audit?.Record(AuditStage.Attachment, bytes: bytes.Length, source: origin);
        _selected.Add(key, new(bytes, mime, null) { ReferenceId = $"image-{id}-{item.Index}" });
        return new("user", $"[image {key} selected for delivery]", []);
    }
}
