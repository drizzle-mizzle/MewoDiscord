using System.Text.RegularExpressions;

namespace MewoDiscord.Posts.YouTube;

public static partial class YoutubeLinks
{
    private const int MinRequestLetters = 2;

    public static string? FirstVideoId(string text)
    {
        var match = LinkRegex().Match(text);

        return match.Success ? match.Groups["id"].Value : null;
    }

    public static IReadOnlyList<string> VideoIds(string text, int max)
    {
        var result = new List<string>();

        foreach (Match match in LinkRegex().Matches(text))
        {
            var id = match.Groups["id"].Value;

            if (!result.Contains(id))
            {
                result.Add(id);
            }

            if (result.Count >= max)
            {
                break;
            }
        }

        return result;
    }

    public static string WatchUrl(string videoId) => $"https://www.youtube.com/watch?v={videoId}";

    public static bool IsValidVideoId(string? id) => id != null && VideoIdRegex().IsMatch(id);

    public static bool HasRequestBesidesLink(string textWithoutBotMention)
    {
        if (!LinkRegex().IsMatch(textWithoutBotMention))
        {
            return false;
        }

        var rest = NoiseRegex().Replace(textWithoutBotMention, " ");
        rest = RemoveLinks(rest);

        return rest.Count(char.IsLetterOrDigit) >= MinRequestLetters;
    }

    #region Internals

    private static string RemoveLinks(string text)
    {
        var result = text;

        while (true)
        {
            var match = LinkRegex().Match(result);

            if (!match.Success)
            {
                return result;
            }

            var end = match.Index + match.Length;

            while (end < result.Length && !char.IsWhiteSpace(result[end]))
            {
                end++;
            }

            result = result.Remove(match.Index, end - match.Index);
        }
    }

    [GeneratedRegex(
        """(?<![\w.\-])(?:https?://)?(?:(?:www\.|m\.|music\.)?(?:youtube\.com|youtube-nocookie\.com)/(?:watch\?(?:[^\s]*?&)?v=|shorts/|live/|embed/|v/)|youtu\.be/)(?<id>[A-Za-z0-9_\-]{11})(?![A-Za-z0-9_\-])""",
        RegexOptions.IgnoreCase)]
    private static partial Regex LinkRegex();

    [GeneratedRegex("""^[A-Za-z0-9_\-]{11}$""")]
    private static partial Regex VideoIdRegex();

    [GeneratedRegex("""<a?:[A-Za-z0-9_]+:\d+>|<@[!&]?\d+>|<#\d+>""")]
    private static partial Regex NoiseRegex();

    #endregion
}
