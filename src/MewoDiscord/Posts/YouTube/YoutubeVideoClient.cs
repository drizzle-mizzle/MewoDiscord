using System.Globalization;
using System.Text.Json;

using AngleSharp.Dom;
using AngleSharp.Html.Parser;

using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts.YouTube;

public static class YoutubeVideoClient
{
    private const string VotesUrlFormat = "https://returnyoutubedislikeapi.com/votes?videoId={0}";

    private const string OEmbedUrlFormat = "https://www.youtube.com/oembed?format=json&url={0}";

    private const string ApiUrlFormat = "https://www.googleapis.com/youtube/v3/videos?part=snippet,statistics&id={0}";

    private const string ApiKeyHeader = "X-Goog-Api-Key";

    private const string ConsentCookie = "SOCS=CAI";

    private const string PageLanguage = "en-US,en;q=0.9";

    private static readonly HtmlParser _parser = new();

    public record VideoInfo(
        string Id, string Title, long? Likes, long? Dislikes, long? Views, DateTimeOffset? PublishedAt);

    public record Votes(long Likes, long Dislikes, long Views);

    internal record PageInfo(string? Title, DateTimeOffset? PublishedAt);

    internal record ApiVideo(string Title, DateTimeOffset? PublishedAt, long? Views, long? Likes);

    public static async Task<VideoInfo?> TryGetAsync(string videoId)
    {
        if (!YoutubeLinks.IsValidVideoId(videoId))
        {
            return null;
        }

        var votesTask = TryGetVotesAsync(videoId);
        var apiKey = AppConfig.YoutubeApiKey;

        if (apiKey.Length > 0)
        {
            var (answered, video) = await TryGetFromApiAsync(videoId, apiKey);

            // Data API ответил — ему и верим, в том числе в том, что видео нет
            if (answered)
            {
                var votes = await votesTask;

                return video == null
                    ? null
                    : new VideoInfo(
                        videoId,
                        video.Title,
                        video.Likes ?? votes?.Likes,
                        votes?.Dislikes,
                        video.Views ?? votes?.Views,
                        video.PublishedAt);
            }
        }

        var page = await TryGetPageAsync(videoId);
        var title = page?.Title ?? await TryGetOEmbedTitleAsync(videoId);
        var fallbackVotes = await votesTask;

        return title == null
            ? null
            : new VideoInfo(
                videoId,
                title,
                fallbackVotes?.Likes,
                fallbackVotes?.Dislikes,
                fallbackVotes?.Views,
                page?.PublishedAt);
    }

    private static async Task<(bool Answered, ApiVideo? Video)> TryGetFromApiAsync(string videoId, string apiKey)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, string.Format(ApiUrlFormat, videoId));
            request.Headers.TryAddWithoutValidation(ApiKeyHeader, apiKey);

            using var response = await SocialMediaHttp.Http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                BotLogger.Warning(
                    "YouTube Data API не ответил для {Id}: {Status}",
                    videoId,
                    (int)response.StatusCode);

                return (false, null);
            }

            var video = ParseApiVideo(body);

            if (video == null)
            {
                BotLogger.Warning("YouTube Data API не знает видео {Id}", videoId);
            }

            return (true, video);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось спросить YouTube Data API о {Id}: {ErrorType}", videoId, ex.GetType().Name);
            return (false, null);
        }
    }

    private static async Task<PageInfo?> TryGetPageAsync(string videoId)
    {
        try
        {
            var (html, finalUrl) = await GetFromYoutubeAsync(YoutubeLinks.WatchUrl(videoId));
            var page = ParsePage(html, videoId);

            if (page?.PublishedAt == null)
            {
                BotLogger.Warning(
                    "Страница видео YouTube {Id} пришла без даты: {Host}, {Length} символов",
                    videoId,
                    finalUrl?.Host ?? "?",
                    html.Length);
            }

            return page;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось получить страницу видео YouTube {Id}: {ErrorType}", videoId, ex.GetType().Name);
            return null;
        }
    }

    private static async Task<Votes?> TryGetVotesAsync(string videoId)
    {
        try
        {
            var votes = ParseVotes(await SocialMediaHttp.Http.GetStringAsync(string.Format(VotesUrlFormat, videoId)));

            if (votes == null)
            {
                BotLogger.Warning("Ответ Return YouTube Dislike для {Id} не разобрался", videoId);
            }

            return votes;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Return YouTube Dislike не ответил для {Id}: {ErrorType}", videoId, ex.GetType().Name);
            return null;
        }
    }

    private static async Task<string?> TryGetOEmbedTitleAsync(string videoId)
    {
        var url = string.Format(OEmbedUrlFormat, Uri.EscapeDataString(YoutubeLinks.WatchUrl(videoId)));

        try
        {
            return ParseOEmbedTitle((await GetFromYoutubeAsync(url)).Body);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("oEmbed не отдал видео YouTube {Id}: {ErrorType}", videoId, ex.GetType().Name);
            return null;
        }
    }

    private static async Task<(string Body, Uri? FinalUrl)> GetFromYoutubeAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Cookie", ConsentCookie);
        request.Headers.TryAddWithoutValidation("Accept-Language", PageLanguage);

        using var response = await SocialMediaHttp.Http.SendAsync(request);
        response.EnsureSuccessStatusCode();

        return (await response.Content.ReadAsStringAsync(), response.RequestMessage?.RequestUri);
    }

    internal static ApiVideo? ParseApiVideo(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() == 0)
            {
                return null;
            }

            var item = items[0];

            if (!item.TryGetProperty("snippet", out var snippet))
            {
                return null;
            }

            var title = JsonRead.Text(snippet, "title")?.Trim();

            if (string.IsNullOrEmpty(title))
            {
                return null;
            }

            long? views = null;
            long? likes = null;

            if (item.TryGetProperty("statistics", out var statistics))
            {
                views = Count(statistics, "viewCount");
                likes = Count(statistics, "likeCount");
            }

            return new ApiVideo(title, ParseDate(JsonRead.Text(snippet, "publishedAt")), views, likes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static PageInfo? ParsePage(string html, string videoId)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var document = _parser.ParseDocument(html);

        if (!IsPageOf(document, videoId))
        {
            return null;
        }

        var title = Content(document, "meta[name='title']") ?? Content(document, "meta[property='og:title']");
        var published = ParseDate(
            Content(document, "meta[itemprop='datePublished']") ?? Content(document, "meta[itemprop='uploadDate']"));

        return title == null && published == null ? null : new PageInfo(title, published);
    }

    internal static Votes? ParseVotes(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var likes = JsonRead.Number(root, "likes", -1);
            var dislikes = JsonRead.Number(root, "dislikes", -1);
            var views = JsonRead.Number(root, "viewCount", -1);

            return likes < 0 || dislikes < 0 || views < 0
                ? null
                : new Votes((long)likes, (long)dislikes, (long)views);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? ParseOEmbedTitle(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var title = root.ValueKind == JsonValueKind.Object ? JsonRead.Text(root, "title")?.Trim() : null;

            return string.IsNullOrEmpty(title) ? null : title;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static long? Count(JsonElement element, string name)
    {
        var value = JsonRead.Number(element, name, -1);

        return value < 0 ? null : (long)value;
    }

    private static bool IsPageOf(IDocument document, string videoId)
    {
        var canonical = document.QuerySelector("link[rel='canonical']")?.GetAttribute("href");

        return Content(document, "meta[itemprop='identifier']") == videoId
            || canonical?.Contains(videoId, StringComparison.Ordinal) == true;
    }

    private static string? Content(IDocument document, string selector)
    {
        var value = document.QuerySelector(selector)?.GetAttribute("content")?.Trim();

        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static DateTimeOffset? ParseDate(string? text) =>
        text != null && DateTimeOffset.TryParse(
            text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;
}
