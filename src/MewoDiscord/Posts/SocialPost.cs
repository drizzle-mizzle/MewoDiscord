using MewoDiscord.Posts.Telegram;
using MewoDiscord.Posts.X;

namespace MewoDiscord.Posts;

public record SocialMedia(string Url, bool IsVideo, string? ThumbnailUrl);

public record SocialPost(
    string? AuthorName,
    string? AuthorHandle,
    string? Caption,
    IReadOnlyList<SocialMedia> Media,
    DateTimeOffset? PublishedAt);

internal record PostLink(string Source, string? Handle, string Id)
{
    internal static PostLink? Parse(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            return null;
        }

        var link = uri.GetLeftPart(UriPartial.Path);
        if (uri.AbsolutePath.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        if (XMediaHandler.FindLinks(link) is [{ Author: var login, StatusId: var statusId }, ..])
        {
            return new("X", login == "i/web" ? null : "@" + login, statusId);
        }

        if (TelegramMediaHandler.FindLinks(link) is [{ Channel: var channel, PostId: var postId }, ..])
        {
            return new("Telegram", "@" + channel, postId);
        }

        return null;
    }
}
