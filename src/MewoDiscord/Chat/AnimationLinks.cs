using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Chat;

internal static partial class AnimationLinks
{
    internal static IEnumerable<string> InText(string? text) =>
        UrlRegex().Matches(text ?? "").Select(match => match.Value.TrimEnd('.', ',', ')', '!', '?', ']'))
            .Where(url => Page(url) != null || IsFile(url)).Distinct().Take(2);

    internal static string? Page(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort)
        {
            return null;
        }

        var path = uri.AbsolutePath;
        var valid = uri.Host switch
        {
            "tenor.com" or "www.tenor.com" => path.StartsWith("/view/", StringComparison.Ordinal),
            "klipy.com" or "www.klipy.com" => path.StartsWith("/gifs/", StringComparison.Ordinal) ||
                path.StartsWith("/clips/", StringComparison.Ordinal) || path.StartsWith("/stickers/", StringComparison.Ordinal),
            "giphy.com" or "www.giphy.com" => path.StartsWith("/gifs/", StringComparison.Ordinal),
            _ => false
        };

        return valid ? uri.GetLeftPart(UriPartial.Path) : null;
    }

    internal static bool IsFile(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && MediaDownload.AnimationHost(uri.Host) &&
        MediaDownload.Allowed(url) && Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" or ".gif" or ".apng" or ".webp";

    internal static string? Parse(string html)
    {
        using var document = new HtmlParser().ParseDocument(html);
        var links = document.QuerySelectorAll("meta[property],meta[name],video[src],video source[src]")
            .Select(node => (node.GetAttribute("property") ?? node.GetAttribute("name")) switch
            {
                "og:video" or "og:video:url" or "og:video:secure_url" or "twitter:player:stream" or
                "og:image" or "og:image:url" or "twitter:image" => node.GetAttribute("content"),
                _ => node.GetAttribute("src")
            }).OfType<string>().Where(IsFile);

        return links.OrderBy(url => Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant() switch
        {
            ".mp4" => 0,
            ".webm" => 1,
            ".gif" => 2,
            _ => 3
        }).FirstOrDefault();
    }

    internal static async Task<string?> ResolveAsync(string page, HttpClient client)
    {
        if (Page(page) is not { } address)
        {
            return null;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            // У длинной страницы достаточно начала с метаданными Open Graph.
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[256 * 1024];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, timeout.Token);
            return Parse(Encoding.UTF8.GetString(buffer, 0, count));
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось прочитать страницу анимации ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    [GeneratedRegex(@"https://[^\s<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();
}
