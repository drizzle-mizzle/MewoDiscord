using System.Text;
using System.Text.Json;
using Discord;
using Discord.WebSocket;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Chat;

internal sealed class VideoTurn(ISocketMessageChannel channel, VideoContext? previous)
{
    private readonly List<(VideoSource Source, IAttachment Attachment, byte[]? Content)> _new = [];
    private readonly List<string> _notes = [];

    internal VideoContext? Current { get; private set; } = previous;

    internal string Summary => string.Join('\n', _notes);

    internal ChatGptClient.ChatTurn? Inspection { get; private set; }

    internal bool ToolAvailable => AppConfig.ChatGptSettings.UseVideoTool && Inspection == null &&
        Current?.Sources.Any(source => source.Duration > 0) == true;

    internal async Task<ChatGptClient.ChatTurn> RefineAsync(string arguments, ChatInputBudget budget)
    {
        if (!ToolAvailable || Current == null || !TryParse(arguments, Current, out var index, out var window))
        {
            return Inspection = new("user", "[inspection unavailable: invalid video or time]", []);
        }

        List<ChatGptClient.InputFile> files = [];
        await InspectAsync(index, "", window, files, budget);
        Inspection = ChatGptClient.PrepareUserTurn(_notes[^1], files);
        return Inspection;
    }

    internal static bool TryParse(string arguments, VideoContext state, out int index, out VideoWindow? window)
    {
        index = -1;
        window = null;
        try
        {
            using var json = JsonDocument.Parse(arguments);
            var obj = json.RootElement;
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("video", out var video) ||
                !video.TryGetInt32(out var number) || number < 1 || number > state.Sources.Length ||
                !obj.TryGetProperty("mode", out var mode))
            {
                return false;
            }

            index = number - 1;
            var region = obj.TryGetProperty("region", out var area) ? area.GetString() : null;
            if (mode.GetString() == "frame" && obj.TryGetProperty("time", out var time) && time.TryGetDouble(out var t))
            {
                window = new VideoWindow(t, t, region);
            }
            else if (mode.GetString() == "interval" && obj.TryGetProperty("start", out var start) &&
                obj.TryGetProperty("end", out var end) && start.TryGetDouble(out var a) && end.TryGetDouble(out var b) && b > a)
            {
                window = new VideoWindow(a, b);
            }

            return window?.ValidFor(state.Sources[index].Duration) == true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool IsAnimation(ReadOnlySpan<byte> data)
    {
        if (data.Length > 20 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBPVP8X"u8))
        {
            return (data[20] & 2) != 0;
        }

        if (data.Length < 8 || !data[1..].StartsWith("PNG"u8))
        {
            return false;
        }

        var chunks = data[8..];
        while (chunks.Length >= 12)
        {
            var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(chunks);
            if (length > chunks.Length - 12 || chunks[4..].StartsWith("IDAT"u8))
            {
                return false;
            }

            if (chunks[4..].StartsWith("acTL"u8))
            {
                return true;
            }

            chunks = chunks[((int)length + 12)..];
        }

        return false;
    }

    internal bool Register(ulong messageId, IAttachment item, bool quoted, byte[]? content = null)
    {
        if (!AppConfig.MediaSettings.AnalyzeVideo || _new.Count >= 2 ||
            (content == null && !ChatGptClient.IsVideo(new(item.Filename, [], item.ContentType)) &&
            !item.Filename.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) && item.ContentType != "image/gif" &&
            !item.Filename.EndsWith(".apng", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        _new.Add((new(messageId, item.Id, item.Filename, quoted), item, content));
        return true;
    }

    internal async Task PrepareAsync(string query, List<ChatGptClient.InputFile> files, ChatInputBudget budget)
    {
        if (!AppConfig.MediaSettings.AnalyzeVideo)
        {
            Current = null;
            return;
        }

        if (_new.Count > 0)
        {
            Current = new VideoContext([.. _new.Select(item => item.Source)]);
        }

        if (Current == null)
        {
            return;
        }

        var index = VideoTimeParser.Index(query);
        if (index < 0 || index >= Current.Sources.Length)
        {
            _notes.Add("[video: requested number unavailable]");
            return;
        }

        if (_new.Count > 0 && index == null)
        {
            for (var i = 0; i < _new.Count; i++)
            {
                await InspectAsync(i, query, null, files, budget);
            }

            Current = Current with { Active = 0 };
            return;
        }

        var selected = index ?? Current.Active;
        var source = Current.Sources[selected];
        if (index != null || VideoTimeParser.Parse(query, source.Duration, source.Last) != null)
        {
            await InspectAsync(selected, query, null, files, budget);
        }
    }

    internal async Task InspectAsync(int index, string query, VideoWindow? window,
        List<ChatGptClient.InputFile> files, ChatInputBudget budget)
    {
        var state = Current!;
        var source = state.Sources[index];
        IAttachment? item;
        if (_new.Count > 0)
        {
            item = _new[index].Attachment;
        }
        else
        {
            var message = await ChatGptSessionHandler.FetchMessageAsync(channel, source.MessageId,
                new RequestOptions { Timeout = 5000, RetryMode = RetryMode.AlwaysFail });
            item = message?.Attachments.FirstOrDefault(attachment => attachment.Id == source.AttachmentId);
        }

        var label = source.Quoted ? "quoted video" : "video";
        var header = new StringBuilder($"[{label}: {index + 1}, {source.FileName.ReplaceLineEndings(" ")}]");
        if (item == null || budget.Available(true) == 0)
        {
            _notes.Add(header + (item == null ? "\n[skipped: original attachment unavailable]" : "\n[skipped: image limit]"));
            return;
        }

        var view = await VideoAnalyzer.AnalyzeAsync(source, item.Url, item.Size, query, window,
            _new.Count > 0 ? _new[index].Content : null);
        var sources = state.Sources.ToArray();
        sources[index] = view.Source;
        Current = new VideoContext(sources, index);
        if (view.Source.Duration > 0)
        {
            header.Append($"\n[duration: {VideoStoryboard.Time(view.Source.Duration)}] [resolution: {view.Source.Width}x{view.Source.Height}]");
        }

        if (view.Image != null && budget.TryAdd(view.Image.Length, true))
        {
            var name = $"video-{index + 1}-{_notes.Count + 1}.jpg";
            files.Add(new(name, view.Image, "image/jpeg", source.Quoted));
            header.Append($"\n[view: {name}]");
        }
        else if (view.Image != null)
        {
            header.Append("\n[skipped: image limit]");
        }

        header.Append($"\n[video analysis: {view.Summary}]");
        _notes.Add(header.ToString());
    }
}
