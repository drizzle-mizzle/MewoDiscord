using System.Globalization;
using System.Net;
using System.Text.Json;

using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts.X;

public static class XPostClient
{
    private const string SyndicationUrlFormat =
        "https://cdn.syndication.twimg.com/tweet-result?id={0}&token={1}&lang=en";

    private const string FxApiUrlFormat = "https://api.fxtwitter.com/status/{0}";

    private const string PostUrlFormat = "https://x.com/{0}/status/{1}";

    internal record MediaLadder(bool IsVideo, string? ThumbnailUrl, IReadOnlyList<string> Variants);

    internal record LadderPost(
        string? AuthorName,
        string? AuthorHandle,
        string? Caption,
        IReadOnlyList<MediaLadder> Media,
        DateTimeOffset? PublishedAt);

    public static string BuildPostUrl(string author, string statusId) =>
        string.Format(PostUrlFormat, author, statusId);

    public static async Task<SocialPost?> TryGetPostAsync(string statusId, ulong maxBytes) =>
        (await FetchPreviewAsync(statusId, maxBytes)).Post;

    internal static async Task<PostMediaHandler.FetchResult> FetchPreviewAsync(
        string statusId, ulong maxBytes, HttpClient? client = null)
    {
        var (ladder, failure) = await LookupAsync(statusId, client ?? SocialMediaHttp.Http, CancellationToken.None);
        return new(ladder == null ? null : await PickQualityAsync(ladder, maxBytes), failure);
    }

    internal static async Task<LadderPost?> TryGetLadderAsync(string statusId, CancellationToken token = default) =>
        (await LookupAsync(statusId, SocialMediaHttp.Http, token)).Post;

    private static async Task<(LadderPost? Post, string? Failure)> LookupAsync(
        string statusId, HttpClient client, CancellationToken token)
    {
        var url = string.Format(SyndicationUrlFormat, statusId, BuildToken(statusId));
        var primary = await ReadAsync(url, ParsePost);
        if (primary.Post != null || token.IsCancellationRequested)
        {
            return primary;
        }

        BotLogger.Information("Пост X {Id}, Syndication — {Reason}. Запрашиваю FxTwitter", statusId, primary.Failure!);
        var fallback = await ReadAsync(string.Format(FxApiUrlFormat, statusId), ParseFxPost);
        if (fallback.Post != null)
        {
            return fallback;
        }

        var failure = $"Syndication — {primary.Failure}, FxTwitter — {fallback.Failure}";
        BotLogger.Warning("Не удалось получить пост X {Id}. {Reason}", statusId, failure);
        return (null, failure);

        async Task<(LadderPost? Post, string? Failure)> ReadAsync(string address, Func<string, LadderPost?> parse)
        {
            try
            {
                var json = await client.GetStringAsync(address, token);
                var post = parse(json);
                return (post, post == null ? "нет данных о посте" : null);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is { } status)
            {
                return (null, $"HTTP {(int)status}");
            }
            catch (OperationCanceledException)
            {
                return (null, "истекло время ожидания");
            }
            catch (Exception ex)
            {
                return (null, ex.GetType().Name);
            }
        }
    }

    // Для виджета X нужен непустой параметр token, постоянный для одного поста.
    internal static string BuildToken(string statusId)
    {
        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";

        if (!ulong.TryParse(statusId, out var id) || id == 0)
        {
            return "1";
        }

        var digits = new Stack<char>();

        while (id > 0)
        {
            digits.Push(alphabet[(int)(id % 36)]);
            id /= 36;
        }

        var token = new string([.. digits]).Replace("0", string.Empty);
        return token.Length > 0 ? token : "1";
    }

    internal static LadderPost? ParsePost(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id_str", out _))
            {
                return null;
            }

            var media = new List<MediaLadder>();

            if (root.TryGetProperty("mediaDetails", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in details.EnumerateArray())
                {
                    var ladder = ReadMedia(item);

                    if (ladder != null)
                    {
                        media.Add(ladder);
                    }
                }
            }

            var caption = ExtractCaption(root);

            if (media.Count == 0 && caption == null)
            {
                return null;
            }

            var (name, handle) = ReadAuthor(root, "user");

            return new LadderPost(name, handle, caption, media, ReadDate(root));
        }
        catch (JsonException ex)
        {
            BotLogger.Warning("Не удалось разобрать ответ X: {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    internal static async Task<SocialPost> PickQualityAsync(
        LadderPost post,
        ulong maxBytes,
        Func<string, Task<long?>>? probeSize = null)
    {
        var media = new List<SocialMedia>();

        foreach (var ladder in post.Media)
        {
            var url = await PickVariantAsync(ladder, maxBytes, probeSize ?? SocialMediaHttp.TryGetSizeAsync);
            media.Add(new SocialMedia(url, ladder.IsVideo, ladder.ThumbnailUrl));
        }

        return new SocialPost(post.AuthorName, post.AuthorHandle, post.Caption, media, post.PublishedAt);
    }

    private static async Task<string> PickVariantAsync(MediaLadder ladder, ulong maxBytes, Func<string, Task<long?>> probeSize)
    {
        if (ladder.Variants.Count == 1)
        {
            return ladder.Variants[0];
        }

        foreach (var variant in ladder.Variants)
        {
            var size = await probeSize(variant);

            // Если CDN не указал размер, лимит проверяется при чтении потока.
            if (size == null || size <= (long)maxBytes)
            {
                return variant;
            }
        }

        return ladder.Variants[^1];
    }

    private static MediaLadder? ReadMedia(JsonElement item)
    {
        var type = JsonRead.Text(item, "type");
        var poster = JsonRead.Text(item, "media_url_https");

        if (type == "photo")
        {
            return poster == null ? null : new MediaLadder(IsVideo: false, ThumbnailUrl: null, [poster]);
        }

        // X распространяет анимированные GIF в виде MP4.
        if (type != "video" && type != "animated_gif")
        {
            return null;
        }

        if (!item.TryGetProperty("video_info", out var info) ||
            !info.TryGetProperty("variants", out var variants) ||
            variants.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var ladder = ReadMp4Ladder(variants);

        return ladder.Count == 0 ? null : new MediaLadder(IsVideo: true, poster, ladder);
    }

    internal static LadderPost? ParseFxPost(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("tweet", out var tweet) ||
                tweet.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var media = new List<MediaLadder>();

            if (tweet.TryGetProperty("media", out var mediaRoot) &&
                mediaRoot.TryGetProperty("all", out var all) && all.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in all.EnumerateArray())
                {
                    var ladder = ReadFxMedia(item);

                    if (ladder != null)
                    {
                        media.Add(ladder);
                    }
                }
            }

            var text = JsonRead.Text(tweet, "text")?.Trim();
            var caption = string.IsNullOrEmpty(text) ? null : text;

            if (media.Count == 0 && caption == null)
            {
                return null;
            }

            var (name, handle) = ReadAuthor(tweet, "author");

            return new LadderPost(name, handle, caption, media, ReadFxDate(tweet));
        }
        catch (JsonException ex)
        {
            BotLogger.Warning("Не удалось разобрать ответ FxTwitter: {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    private static MediaLadder? ReadFxMedia(JsonElement item)
    {
        var type = JsonRead.Text(item, "type");
        var url = JsonRead.Text(item, "url");

        if (type == "photo")
        {
            return url == null ? null : new MediaLadder(IsVideo: false, ThumbnailUrl: null, [url]);
        }

        if (type != "video" && type != "gif")
        {
            return null;
        }

        var ladder = item.TryGetProperty("variants", out var variants)
            ? ReadMp4Ladder(variants)
            : [];

        if (ladder.Count == 0 && url != null)
        {
            ladder.Add(url);
        }

        return ladder.Count == 0 ? null : new MediaLadder(IsVideo: true, JsonRead.Text(item, "thumbnail_url"), ladder);
    }

    private static List<string> ReadMp4Ladder(JsonElement variants)
    {
        if (variants.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. variants.EnumerateArray()
            .Where(variant => JsonRead.Text(variant, "content_type") == "video/mp4")
            .OrderByDescending(variant => JsonRead.Number(variant, "bitrate"))
            .Select(variant => JsonRead.Text(variant, "url"))
            .OfType<string>()];
    }

    private static string? ExtractCaption(JsonElement root)
    {
        var text = JsonRead.Text(root, "text");

        if (text == null)
        {
            return null;
        }

        if (root.TryGetProperty("entities", out var entities) &&
            entities.TryGetProperty("urls", out var urls) &&
            urls.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in urls.EnumerateArray())
            {
                var shortUrl = JsonRead.Text(link, "url");
                var expanded = JsonRead.Text(link, "expanded_url");

                if (shortUrl != null && expanded != null)
                {
                    text = text.Replace(shortUrl, expanded, StringComparison.Ordinal);
                }
            }
        }

        if (root.TryGetProperty("mediaDetails", out var details) && details.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in details.EnumerateArray())
            {
                var shortUrl = JsonRead.Text(item, "url");

                if (shortUrl != null)
                {
                    text = text.Replace(shortUrl, string.Empty, StringComparison.Ordinal);
                }
            }
        }

        text = WebUtility.HtmlDecode(text).Trim();
        return text.Length > 0 ? text : null;
    }

    private static (string? Name, string? Handle) ReadAuthor(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var user))
        {
            return (null, null);
        }

        var login = JsonRead.Text(user, "screen_name");

        return (JsonRead.Text(user, "name"), login == null ? null : $"@{login}");
    }

    private static DateTimeOffset? ReadDate(JsonElement root)
    {
        var text = JsonRead.Text(root, "created_at");

        return text != null && DateTimeOffset.TryParse(
            text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var date)
            ? date
            : null;
    }

    private static DateTimeOffset? ReadFxDate(JsonElement tweet)
    {
        if (tweet.TryGetProperty("created_timestamp", out var seconds) &&
            seconds.ValueKind == JsonValueKind.Number)
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds.GetInt64());
        }

        return ReadDate(tweet);
    }
}
