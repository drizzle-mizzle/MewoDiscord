using System.Text.RegularExpressions;

using Discord;
using Discord.WebSocket;

using MewoDiscord.DiscordUi;

namespace MewoDiscord.Posts.Telegram;

public static partial class TelegramMediaHandler
{
    private static readonly Color _telegramBlue = new(0x2AABEE);

    private static readonly PostMediaHandler.PostStyle _style = new(
        _telegramBlue,
        "telegram",
        BotMessages.TelegramFooter,
        () => BotEmotes.Telegram,
        BotMessages.TelegramTooBig,
        PreviewFailed: BotMessages.TelegramPreviewFailed);

    public static void HandleInBackground(SocketUserMessage message)
    {
        var requests = FindLinks(message.Content)
            .Select(link => new PostMediaHandler.PostRequest(
                TelegramPostClient.BuildPostUrl(link.Channel, link.PostId),
                async _ => new(await TelegramPostClient.TryGetPostAsync(link.Channel, link.PostId))))
            .ToList();

        PostMediaHandler.HandleInBackground(message, requests, _style);
    }

    internal static IReadOnlyList<(string Channel, string PostId)> FindLinks(string text)
    {
        var result = new List<(string Channel, string PostId)>();

        foreach (Match match in PostLinkRegex().Matches(text))
        {
            var link = (match.Groups[1].Value, match.Groups[2].Value);

            if (!result.Contains(link))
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

    // Приватные ссылки t.me/c/... требуют авторизации.
    [GeneratedRegex(@"https?://(?:t\.me|telegram\.me)/(?:s/)?([A-Za-z][A-Za-z0-9_]{3,31})/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex PostLinkRegex();
}
