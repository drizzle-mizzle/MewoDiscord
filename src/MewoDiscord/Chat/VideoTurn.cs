using MewoDiscord.Chat.Audit;
using System.Text;
using System.Text.Json;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Chat;

internal sealed class VideoTurn(ChatMediaResolver resolver, VideoContext? previous, HttpClient? client = null, VideoCache? cache = null, MusicRecognizer? music = null)
{
    private readonly List<(VideoSource Source, ChatMediaFile Attachment, byte[]? Content)> _new = [];
    private readonly VideoDownloadBudget _downloads = new();
    private readonly System.Diagnostics.Stopwatch _elapsed = new();
    private readonly List<string> _notes = [];
    private bool _musicChecked;

    internal VideoContext? Current { get; private set; } = previous;

    internal VideoContext? CurrentWithOwner(ulong actor, ulong[] channels, DateTimeOffset at) =>
        Current == null ? null : Current with { Requester = actor, At = at, Channels = channels };

    internal async Task<ChatGptClient.ChatTurn> ReopenAsync(int number, ChatInputBudget budget)
    {
        if (!CanOpen || Current == null || number < 1 || number > Current.Sources.Length || _reopened)
        {
            return new("user", "[video unavailable]", []) { Outcome = AuditCode.SourceUnavailable };
        }

        _reopened = true;
        List<ChatGptClient.InputFile> views = [];
        await InspectAsync(number - 1, "", null, views, budget);
        return ChatGptClient.PrepareUserTurn(_notes[^1], views);
    }

    private bool _reopened;
    internal bool SkippedFrames { get; private set; }

    internal bool? MusicFound { get; private set; }

    internal string Summary => string.Join('\n', _notes);

    private bool _frameRequested;
    private bool _musicRequested;

    private bool HasVideo => AppConfig.ChatGptSettings.UseVideoTool &&
        Current?.Sources.Any(source => source.Duration > 0) == true;

    internal bool CanOpen => AppConfig.ChatGptSettings.UseVideoTool && CanRegister && !_frameRequested && !_musicRequested;

    internal bool CanIdentify => HasVideo && !_musicChecked && !_musicRequested && AppConfig.MediaSettings.AnalyzeSounds &&
        AppConfig.MediaSettings.RecognizeMusic;

    internal bool ToolAvailable => HasVideo && !_frameRequested;

    internal async Task<ChatGptClient.ChatTurn> RefineAsync(string arguments, ChatInputBudget budget)
    {
        if (!ToolAvailable || Current == null || !TryParse(arguments, Current, out var index, out var window))
        {
            return new("user", "[inspection unavailable: invalid video or time]", []);
        }

        _frameRequested = true;
        List<ChatGptClient.InputFile> files = [];
        await InspectAsync(index, "", window, files, budget);
        return ChatGptClient.PrepareUserTurn(_notes[^1], files);
    }

    internal async Task<ChatGptClient.ChatTurn> OpenAsync(ChatMedia media, ChatMediaFile file, ChatInputBudget budget)
    {
        if (!CanOpen || !file.Video || budget.Available(true) == 0)
        {
            return new("user", "[video unavailable]", []) { Outcome = AuditCode.SourceUnavailable };
        }

        var files = await resolver.CollectAsync(media, quoted: true, allowVideo: true, alreadyFresh: true);
        var selected = files.Find(item => item.Id == file.Id);
        if (selected == null || !Register(media.MessageId, selected, true))
        {
            return new("user", "[video unavailable]", []) { Outcome = AuditCode.SourceUnavailable };
        }

        var index = _new.Count - 1;
        var sources = index == 0 ? [] : Current!.Sources;
        Current = new VideoContext([.. sources, _new[index].Source], index);
        List<ChatGptClient.InputFile> views = [];
        await InspectAsync(index, "", null, views, budget);
        var number = media.Files.IndexOf(file) + 1;
        return ChatGptClient.PrepareUserTurn($"[source: {media.MessageId}:{number}]\n{_notes[^1]}", views);
    }

    internal async Task<ChatGptClient.ChatTurn> IdentifyAsync(int video, double start, ChatInputBudget budget)
    {
        if (!CanIdentify || Current == null || video < 1 || video > Current.Sources.Length || !double.IsFinite(start))
        {
            return new("user", "[music lookup unavailable]", []) { Outcome = AuditCode.Unavailable };
        }

        var duration = Current.Sources[video - 1].Duration;
        var window = new VideoWindow(start, Math.Min(duration, start + 10));
        if (!window.ValidFor(duration) || window.End - start < 3)
        {
            return new("user", "[choose at least three seconds of audio]", []) { Outcome = AuditCode.InvalidArguments };
        }

        _musicRequested = true;
        await InspectAsync(video - 1, "", window, [], budget, musicOnly: true);
        return new("user", _notes[^1], []) { Outcome = MusicFound == true ? AuditCode.Match : AuditCode.NoMatch };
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

    internal bool CanRegister => AppConfig.MediaSettings.AnalyzeVideo && _new.Count < 2;

    internal bool Register(ulong messageId, ChatMediaFile item, bool quoted, byte[]? content = null)
    {
        if (!CanRegister || (content == null && !item.Video))
        {
            return false;
        }

        _new.Add((new(messageId, item.Id, item.Name, quoted), item, content));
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
            SkippedFrames = true;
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
        List<ChatGptClient.InputFile> files, ChatInputBudget budget, bool musicOnly = false)
    {
        var state = Current!;
        var source = state.Sources[index];
        var item = _new.Count > 0 ? _new[index].Attachment :
            await resolver.FindAsync(source.MessageId, source.AttachmentId);

        var label = source.Quoted ? "quoted video" : "video";
        var header = new StringBuilder($"[{label}: {index + 1}, {source.FileName.ReplaceLineEndings(" ")}]");
        if (item == null || !musicOnly && budget.Available(true) == 0)
        {
            BotLogger.Warning("Чат: видео {MessageId} пропущено ({Reason})", source.MessageId, item == null ? "источник недоступен" : "лимит изображений");
            SkippedFrames = true;
            _notes.Add(header + (item == null ? "\n[skipped: original attachment unavailable]" : "\n[skipped: image limit]"));
            return;
        }

        var view = await VideoAnalyzer.AnalyzeAsync(source, cache ?? VideoCache.Create(), _downloads, query, window,
            (path, limit) => DownloadAsync(source, item, path, limit, _new.Count > 0 ? _new[index].Content : null), musicOnly);
        if (musicOnly)
        {
            var match = view.Sample == null ? "" : await MusicNoteAsync(view.Sample);
            _notes.Add(header + (match.Length == 0 ? "\n[music match unavailable]" : match));
            return;
        }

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
        else
        {
            SkippedFrames = true;
            if (view.Image != null)
            {
                header.Append("\n[skipped: image limit]");
            }
        }

        if (view.Image == null)
        {
            BotLogger.Warning("Чат: нет кадров видео {MessageId} ({Reason})", source.MessageId, view.Summary.Split('\n')[0]);
        }

        header.Append($"\n[video analysis: {view.Summary}]");
        if (view.Sample is { } sample)
        {
            header.Append(await MusicNoteAsync(sample));
        }

        _notes.Add(header.ToString());
    }

    internal async Task<string> MusicNoteAsync(MusicSample sample)
    {
        if (_musicChecked)
        {
            return string.Empty;
        }

        _musicChecked = true;
        var track = await (music ?? MusicRecognizer.Shared).IdentifyAsync(sample);
        MusicFound = track != null;
        return track == null ? string.Empty :
            $"\n[music match {VideoStoryboard.Time(sample.Start)}–{VideoStoryboard.Time(sample.End)}: {track}]";
    }

    internal async Task<string?> DownloadAsync(VideoSource source, ChatMediaFile item, string path, long limit, byte[]? content)
    {
        if (content != null)
        {
            if (content.Length > limit)
            {
                return "source size limit";
            }

            _downloads.Consume(content.Length);
            await File.WriteAllBytesAsync(path, content);
            return null;
        }

        await foreach (var candidate in resolver.CandidatesAsync(source.MessageId, item, source.Quoted))
        {
            limit = Math.Min(limit, _downloads.Remaining);
            if (limit <= 0 || candidate.Size > limit)
            {
                return "source size limit";
            }

            var seconds = Math.Min(30, 60 - _elapsed.Elapsed.TotalSeconds);
            if (seconds <= 0)
            {
                return "download timeout";
            }

            _elapsed.Start();
            var error = await MediaDownload.SaveAsync(client ?? MediaDownload.ChatHttp, candidate.Url, path,
                candidate.Size ?? limit, TimeSpan.FromSeconds(seconds), _downloads);
            _elapsed.Stop();
            if (error == "source size limit")
            {
                return error;
            }

            if (error == null && (candidate.Size == null || new FileInfo(path).Length == candidate.Size))
            {
                return null;
            }

            BotLogger.Warning("Чат: не удалось скачать видео {MessageId}, проверяю другие источники", source.MessageId);
        }

        return "download failed";
    }
}
