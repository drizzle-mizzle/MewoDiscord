using System.Text.RegularExpressions;
using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Posts;

namespace MewoDiscord.Actions;

internal static partial class ConversionSource
{
    internal const int MaxFiles = 10;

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

    internal static async Task<ChatMediaFile[]> FilesAsync(ChatMedia media, ChatMediaResolver resolver) =>
        [.. (await resolver.CollectAsync(media, quoted: true, allowVideo: true, accept: IsFile))
            .Where(IsFile).DistinctBy(file => file.Id).Take(MaxFiles)];

    internal static ChatMediaFile? FirstFile(IReadOnlyList<ChatMediaFile> files) =>
        files.FirstOrDefault(file => file.Available) ?? (files.Count == 0 ? null : files[0]);

    [GeneratedRegex(@"https://[^\s<>]+", RegexOptions.IgnoreCase, 100)]
    private static partial Regex Urls();
}
