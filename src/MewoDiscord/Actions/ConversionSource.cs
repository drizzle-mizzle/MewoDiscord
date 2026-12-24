using System.Text.RegularExpressions;
using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Posts;

namespace MewoDiscord.Actions;

internal static partial class ConversionSource
{
    internal static ChatMedia Read(IMessage message) =>
        WithLinks(ChatMedia.Read(message), message.Content);

    internal static ChatMedia WithLinks(ChatMedia media, string? content)
    {
        var files = new List<ChatMediaFile>(media.Files);
        var posts = new HashSet<PostLink>();
        foreach (Match match in Urls().Matches(content ?? ""))
        {
            var url = match.Value.TrimEnd('.', ',', ')', '!', '?', ']');
            var file = ChatMediaFile.FromUrl(url, null);
            if (IsFile(file) && files.All(item => item.Id != file.Id))
            {
                files.Add(file);
            }

            if (PostLink.Parse(url) is { } post)
            {
                posts.Add(post);
            }
        }

        return media with { Files = files, Post = posts.Count == 1 ? posts.Single() : posts.Count == 0 ? media.Post : null };
    }

    internal static bool HasSource(ChatMedia media) =>
        media.HasGallery || media.Post != null || media.Files.Any(IsFile);

    internal static bool IsFile(ChatMediaFile file) => !file.Preview &&
        (file.AnimationPage != null || (file.Available || file.Url.StartsWith("attachment://", StringComparison.OrdinalIgnoreCase)) &&
            (file.Video || file.Mime?.Split('/')[0] is "image" or "audio" ||
            Path.GetExtension(file.Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".mp3" or ".m4a"
                or ".opus" or ".ogg" or ".avif" or ".wav" or ".flac" or ".mov" or ".mkv" or ".avi"));

    internal static async IAsyncEnumerable<ChatMediaFile> CandidatesAsync(ChatMedia media, ChatMediaResolver resolver)
    {
        var selected = (await resolver.CollectAsync(media, quoted: true, allowVideo: true, accept: IsFile))
            .FirstOrDefault(file => IsFile(file) && file.Available);
        if (selected == null)
        {
            yield break;
        }

        await foreach (var candidate in resolver.CandidatesAsync(media.MessageId, selected, quoted: true))
        {
            if (IsFile(candidate) && candidate.Available)
            {
                yield return candidate;
            }
        }
    }

    [GeneratedRegex(@"https://[^\s<>]+", RegexOptions.IgnoreCase, 100)]
    private static partial Regex Urls();
}
