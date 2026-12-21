using System.Text.RegularExpressions;

using Discord;
using Discord.WebSocket;

using MewoDiscord.DiscordUi;
using MewoDiscord.Posts.X.Translation;

namespace MewoDiscord.Posts.X;

public static partial class XMediaHandler
{
    private static readonly Color _xBlack = new(0x000000);

    internal static readonly PostMediaHandler.PostStyle Style = new(
        _xBlack,
        "x",
        BotMessages.XFooter,
        () => BotEmotes.X,
        BotMessages.XTooBig,
        XTranslationHandler.RegisterAsync,
        BotMessages.XPreviewFailed);

    public static void HandleInBackground(SocketUserMessage message)
    {
        var requests = FindLinks(message.Content)
            .Select(link => new PostMediaHandler.PostRequest(
                XPostClient.BuildPostUrl(link.Author, link.StatusId),
                limit => XPostClient.FetchPreviewAsync(link.StatusId, limit)))
            .ToList();

        PostMediaHandler.HandleInBackground(message, requests, Style);
    }

    internal static IReadOnlyList<(string Author, string StatusId)> FindLinks(string text)
    {
        var result = new List<(string Author, string StatusId)>();

        foreach (Match match in PostLinkRegex().Matches(text))
        {
            var link = (Author: match.Groups[1].Value, StatusId: match.Groups[2].Value);

            // Ссылки с разными логинами и одним statusId ведут к одному и тому же посту.
            if (!result.Any(known => known.StatusId == link.StatusId))
            {
                result.Add(link);
            }

            if (result.Count == PostMediaHandler.MaxLinksPerMessage)
            {
                break;
            }
        }

        return result;
    }

    // Ссылки из меню «Поделиться» могут начинаться с i/web/status.
    [GeneratedRegex(
        @"https?://(?:www\.|mobile\.)?(?:x|twitter)\.com/([A-Za-z0-9_]{1,15}(?:/web)?)/status(?:es)?/(\d+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex PostLinkRegex();
}
