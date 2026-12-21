using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Chat;

internal sealed class ChatMediaReader(ChatMediaResolver resolver, VideoTurn videos,
    List<ChatGptClient.InputFile> files, ChatInputBudget budget, HttpClient? client = null)
{
    private static readonly SemaphoreSlim _imageSlot = new(1, 1);
    private int _attempts = 12;
    private readonly System.Diagnostics.Stopwatch _elapsed = new();

    internal async Task ReadAsync(ChatMedia media, bool quoted, bool alreadyFresh = false)
    {
        var items = await resolver.CollectAsync(media, quoted, videos.CanRegister, alreadyFresh);
        if (items.Count == 0 && media.HasGallery)
        {
            BotLogger.Warning("Чат: нет доступных файлов галереи {MessageId}", media.MessageId);
            files.Add(new("gallery", [], IsQuoted: quoted, Omission: "media unavailable"));
        }

        var hasVideo = false;
        foreach (var item in items.Where(item => !item.Preview))
        {
            if ((item.Available || quoted && media.Post != null) && videos.Register(media.MessageId, item, quoted))
            {
                hasVideo = true;
            }
            else
            {
                await ReadFileAsync(media.MessageId, item, quoted);
            }
        }

        foreach (var item in items.Where(item => item.Preview && !hasVideo))
        {
            if (item.Available && item.Video && videos.Register(media.MessageId, item, quoted))
            {
                continue;
            }

            await ReadFileAsync(media.MessageId, item, quoted);
        }
    }

    private async Task ReadFileAsync(ulong messageId, ChatMediaFile item, bool quoted)
    {
        var file = new ChatGptClient.InputFile(item.Name, [], item.Mime, quoted);
        if (ChatGptClient.IsVideo(file))
        {
            Skip(item.Available ? "video limit or analysis disabled" : "video unavailable");
            return;
        }

        var image = item.Size == null || ChatGptClient.ResolveImageMime(file) != null;
        var available = budget.Available(image);
        if (available <= 0 || item.Size > available)
        {
            Skip("size limit");
            return;
        }

        await foreach (var candidate in resolver.CandidatesAsync(messageId, item, quoted))
        {
            if (_attempts-- <= 0 || _elapsed.Elapsed >= TimeSpan.FromSeconds(30) ||
                !await _imageSlot.WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Skip("download limit");
                return;
            }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(15, 30 - _elapsed.Elapsed.TotalSeconds)));
                _elapsed.Start();
                using var response = await (client ?? MediaDownload.ChatHttp).GetAsync(candidate.Url,
                    HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                var mime = response.Content.Headers.ContentType?.MediaType;
                if (mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true)
                {
                    if (videos.Register(messageId, candidate with { Mime = mime }, quoted))
                    {
                        return;
                    }

                    Skip("video limit or analysis disabled");
                    return;
                }

                if (mime == "text/html" && image)
                {
                    continue;
                }

                if (response.Content.Headers.ContentLength > available)
                {
                    Skip("size limit");
                    return;
                }

                byte[] content;
                if (response.Content.Headers.ContentLength is { } length)
                {
                    content = new byte[(int)length];
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    await stream.ReadExactlyAsync(content, timeout.Token);
                }
                else
                {
                    await response.Content.LoadIntoBufferAsync(available, timeout.Token);
                    content = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                }

                if (content.Length == 0)
                {
                    continue;
                }

                if (VideoTurn.IsAnimation(content) && videos.CanRegister && budget.TryAdd(content.Length, true) &&
                    videos.Register(messageId, candidate, quoted, content))
                {
                    return;
                }

                file = file with { Content = content, MimeType = candidate.Mime ?? mime };
                if (budget.TryAdd(content.Length, ChatGptClient.ResolveImageMime(file) != null))
                {
                    files.Add(file);
                }
                else
                {
                    Skip("size limit");
                }

                return;
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Чат: не удалось скачать вложение {MessageId} ({ErrorType})", messageId, ex.GetType().Name);
            }
            finally
            {
                _elapsed.Stop();
                _imageSlot.Release();
            }
        }

        Skip("download failed");

        void Skip(string reason)
        {
            BotLogger.Warning("Чат: вложение {MessageId} пропущено ({Reason})", messageId, reason);
            files.Add(file with { Content = [], Omission = reason });
        }
    }
}
