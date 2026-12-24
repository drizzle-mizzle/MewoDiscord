using MewoDiscord.Infrastructure;
using MewoDiscord.Posts;
using MewoDiscord.Posts.Telegram;
using MewoDiscord.Posts.X;

namespace MewoDiscord.Chat;

// Один экземпляр на ход, включая дополнительный просмотр модели.
internal sealed class ChatMediaResolver(
    Func<ulong, Task<ChatMedia?>> refresh,
    Func<PostLink, Task<IReadOnlyList<SocialMedia>>>? fetch = null, HttpClient? pages = null)
{
    private static readonly SemaphoreSlim _postSlot = new(1, 1);
    private readonly Dictionary<ulong, ChatMedia?> _fresh = [];
    private readonly Dictionary<ulong, ChatMedia> _messages = [];
    private readonly Dictionary<string, string?> _animations = [];
    private PostLink? _lookup;
    private readonly List<ChatMediaFile> _originals = [];

    internal async Task<List<ChatMediaFile>> CollectAsync(ChatMedia media, bool quoted, bool allowVideo, bool alreadyFresh = false,
        Func<ChatMediaFile, bool>? accept = null)
    {
        bool Usable(ChatMediaFile file) => !file.Preview && file.Available && (accept?.Invoke(file) != false);

        if (alreadyFresh)
        {
            _fresh[media.MessageId] = media;
        }
        else if (quoted && media.NeedsRefresh)
        {
            var updated = await RefreshAsync(media.MessageId);
            if (updated != null && (updated.Post == null || media.Post == null || updated.Post == media.Post) &&
                (updated.Files.Any(Usable) ||
                media.Files.All(file => !file.Available)))
            {
                media = updated with { Post = updated.Post ?? media.Post };
            }
        }

        if (allowVideo && media.Files.Any(file => file.AnimationPage != null && !file.Available))
        {
            var resolved = new List<ChatMediaFile>();
            foreach (var file in media.Files)
            {
                if (!file.Available && file.AnimationPage is { } page && await AnimationAsync(page) is { } url)
                {
                    resolved.Add(file with { Url = url });
                }
                else
                {
                    resolved.Add(file);
                }
            }

            media = media with { Files = resolved };
        }

        _messages[media.MessageId] = media;
        if (!quoted || media.Post == null || media.Files.Any(Usable))
        {
            return media.Files;
        }

        if (!allowVideo && media.Files.Any(file => file.Video))
        {
            return media.Files;
        }

        var originals = await OriginalsAsync(media.Post);
        var selected = originals.Where(file => allowVideo || !file.Video).ToList();
        if (selected.Count > 0)
        {
            return selected;
        }

        BotLogger.Warning("Чат: нет доступных файлов публикации в сообщении {MessageId}", media.MessageId);
        return media.Files;
    }

    internal async Task<ChatMediaFile?> FindAsync(ulong messageId, ulong id)
    {
        if (!_messages.TryGetValue(messageId, out var media))
        {
            media = await RefreshAsync(messageId);
            if (media == null)
            {
                return null;
            }

            _messages[messageId] = media;
        }

        var file = media.Files.Find(item => item.Id == id);
        if (file != null || media.Post == null || (id & (1UL << 63)) == 0)
        {
            return file;
        }

        return (await OriginalsAsync(media.Post)).Find(item => item.Id == id);
    }

    internal async IAsyncEnumerable<ChatMediaFile> CandidatesAsync(ulong messageId, ChatMediaFile file, bool quoted)
    {
        if (file.Available)
        {
            yield return file;
        }

        if (file.AnimationPage is { } page)
        {
            if (await AnimationAsync(page) is { } url && url != file.Url)
            {
                yield return file with { Url = url };
            }

            yield break;
        }

        if (!quoted || _originals.Contains(file) || file.Preview || !_messages.TryGetValue(messageId, out var media))
        {
            yield break;
        }

        var fresh = await RefreshAsync(messageId);
        var replacement = fresh?.Files.Find(item => item.Id == file.Id && item.Available);
        if (replacement != null && replacement.Url != file.Url)
        {
            yield return replacement;
        }

        if (media.Post == null || fresh?.Post != null && fresh.Post != media.Post)
        {
            yield break;
        }

        var matches = (await OriginalsAsync(media.Post)).Where(item => item.Video == file.Video).ToList();
        var named = matches.Where(item => item.Name == file.Name).ToList();
        var original = named.Count == 1 ? named[0] : null;
        if (original == null && matches.Count == 1 && media.Files.Count(item => item.Video == file.Video && !item.Preview) == 1)
        {
            original = matches[0];
        }

        if (original != null && original.Url != file.Url && original.Url != replacement?.Url)
        {
            yield return original;
        }
    }

    private async Task<string?> AnimationAsync(string page)
    {
        if (!_animations.TryGetValue(page, out var url) && _animations.Count < 2)
        {
            if (await _postSlot.WaitAsync(TimeSpan.FromSeconds(2)))
            {
                try
                {
                    url = await AnimationLinks.ResolveAsync(page, pages ?? Media.Analysis.MediaDownload.ChatHttp);
                }
                finally
                {
                    _postSlot.Release();
                }
            }

            _animations[page] = url;
        }

        return url;
    }

    private async Task<ChatMedia?> RefreshAsync(ulong id)
    {
        if (!_fresh.TryGetValue(id, out var media))
        {
            media = await refresh(id);
            _fresh[id] = media;
            BotLogger.Information("Чат: повторное чтение {MessageId} через REST, файлов {Count}", id, media?.Files.Count ?? -1);
        }

        return media;
    }

    private async Task<List<ChatMediaFile>> OriginalsAsync(PostLink post)
    {
        if (_lookup != null)
        {
            return post == _lookup ? _originals : [];
        }

        _lookup = post;
        var media = await (fetch ?? FetchAsync)(post);
        foreach (var item in media.Take(10))
        {
            var file = ChatMediaFile.FromUrl(item.Url, item.IsVideo ? "video/*" : null);
            if (post.Source == "Telegram")
            {
                // У Telegram подпись может быть частью пути.
                file = file with { Name = item.IsVideo ? "telegram.mp4" : "telegram.jpg" };
            }

            if (file.Available && !_originals.Any(existing => existing.Id == file.Id))
            {
                _originals.Add(file);
            }
        }

        BotLogger.Information("Чат: резервная загрузка из {Service}, найдено файлов {Count}", post.Source, _originals.Count);
        return _originals;
    }

    private static async Task<IReadOnlyList<SocialMedia>> FetchAsync(PostLink post)
    {
        if (!await _postSlot.WaitAsync(TimeSpan.FromSeconds(2)))
        {
            return [];
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            if (post.Source == "Telegram")
            {
                var result = await TelegramPostClient.TryGetPostAsync(post.Handle![1..], post.Id, timeout.Token);
                return result?.Media ?? [];
            }

            var ladder = await XPostClient.TryGetLadderAsync(post.Id, timeout.Token);
            // Для раскадровки берём средний битрейт без серии HEAD-запросов.
            return ladder == null ? [] : [.. ladder.Media.Take(10).Select(item =>
                new SocialMedia(item.Variants[item.Variants.Count / 2], item.IsVideo, item.ThumbnailUrl))];
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: ошибка чтения публикации {Service} ({ErrorType})", post.Source, ex.GetType().Name);
            return [];
        }
        finally
        {
            _postSlot.Release();
        }
    }
}
