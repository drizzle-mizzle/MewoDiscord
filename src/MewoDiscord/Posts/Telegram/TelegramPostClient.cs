using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

using AngleSharp.Dom;
using AngleSharp.Html.Parser;

using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts.Telegram;

public static partial class TelegramPostClient
{
    private const string EmbedUrlFormat = "https://t.me/{0}/{1}?embed=1";
    private const string PostUrlFormat = "https://t.me/{0}/{1}";

    private static readonly HtmlParser _parser = new();

    public static string BuildPostUrl(string channel, string postId) =>
        string.Format(PostUrlFormat, channel, postId);

    public static async Task<SocialPost?> TryGetPostAsync(string channel, string postId, CancellationToken token = default)
    {
        var url = string.Format(EmbedUrlFormat, channel, postId);

        try
        {
            var html = await SocialMediaHttp.Http.GetStringAsync(url, token);
            var post = ParsePost(html);

            if (post == null && !string.IsNullOrWhiteSpace(html))
            {
                BotLogger.Warning("Не удалось разобрать пост Telegram {Id}", postId);
            }

            return post;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось получить пост Telegram {Id}: {ErrorType}", postId, ex.GetType().Name);
            return null;
        }
    }

    internal static SocialPost? ParsePost(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        using var document = _parser.ParseDocument(html);

        var media = new List<SocialMedia>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var thumbnail = BackgroundUrl(document.QuerySelector(".tgme_widget_message_video_thumb"));

        // Размытый фон вертикального видео использует тот же файл, что и плеер.
        foreach (var video in document.QuerySelectorAll("video[src]:not(.js-message_video_blured)"))
        {
            var source = video.GetAttribute("src");

            if (!string.IsNullOrWhiteSpace(source))
            {
                AddMedia(media, seen, new SocialMedia(source, IsVideo: true, thumbnail));
            }
        }

        foreach (var photo in document.QuerySelectorAll(".tgme_widget_message_photo_wrap"))
        {
            var source = BackgroundUrl(photo);

            if (source != null)
            {
                AddMedia(media, seen, new SocialMedia(source, IsVideo: false, ThumbnailUrl: null));
            }
        }

        if (media.Count == 0 && thumbnail != null)
        {
            media.Add(new SocialMedia(thumbnail, IsVideo: false, thumbnail));
        }

        var owner = document.QuerySelector("a.tgme_widget_message_owner_name");
        var channelName = Trimmed(owner?.TextContent);
        var caption = ExtractCaption(document);

        if (media.Count == 0 && caption == null)
        {
            return null;
        }

        var channel = ExtractLogin(owner?.GetAttribute("href"));

        return new SocialPost(
            channelName,
            channel == null ? null : $"@{channel}",
            caption,
            media,
            ReadDate(document));
    }

    private static DateTimeOffset? ReadDate(IDocument document)
    {
        var raw = document.QuerySelector(".tgme_widget_message_date time")?.GetAttribute("datetime");

        return raw != null && DateTimeOffset.TryParse(
            raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var date)
            ? date
            : null;
    }

    // Адреса фотографий и обложек Telegram указывает в CSS background-image.
    private static string? BackgroundUrl(IElement? element)
    {
        var style = element?.GetAttribute("style");
        var start = style?.IndexOf("url('", StringComparison.OrdinalIgnoreCase) ?? -1;

        if (start < 0)
        {
            return null;
        }

        start += 5;
        var end = style!.IndexOf('\'', start);

        return end > start ? style[start..end] : null;
    }

    private static string? ExtractLogin(string? href)
    {
        const string prefix = "https://t.me/";

        if (href == null || !href.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = href[prefix.Length..];
        var end = rest.IndexOfAny(['/', '?', '#']);
        var login = end < 0 ? rest : rest[..end];

        return login.Length > 0 && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? login : null;
    }

    private static void AddMedia(List<SocialMedia> media, HashSet<string> seen, SocialMedia item)
    {
        if (seen.Add(item.Url))
        {
            media.Add(item);
        }
    }

    private static string? ExtractCaption(IDocument document)
    {
        var raw = document.QuerySelector(".tgme_widget_message_text.js-message_text")?.InnerHtml;

        if (raw == null)
        {
            return null;
        }

        var text = LineBreakRegex().Replace(raw, "\n");
        text = TagRegex().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text).Trim();

        return text.Length > 0 ? text : null;
    }

    private static string? Trimmed(string? value)
    {
        var text = value?.Trim();

        return string.IsNullOrEmpty(text) ? null : text;
    }

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();
}
