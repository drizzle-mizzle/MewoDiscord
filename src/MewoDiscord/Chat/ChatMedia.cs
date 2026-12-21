using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Discord;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Posts;

namespace MewoDiscord.Chat;

internal sealed record ChatMediaFile(
    ulong Id, string Url, string Name, string? Mime = null, long? Size = null, bool Preview = false, string? AnimationPage = null)
{
    internal bool Video => ChatGptClient.IsVideo(new(Name, [], Mime)) ||
        Mime == "image/gif" || Path.GetExtension(Name).ToLowerInvariant() is ".gif" or ".apng";

    internal bool Available => Media.Analysis.MediaDownload.Allowed(Url);

    internal static ChatMediaFile Animation(string page, string? direct = null)
    {
        var item = FromUrl(page, "video/*");
        return item with { Url = direct ?? page, Name = "animation", AnimationPage = page };
    }

    internal static ChatMediaFile FromUrl(string url, string? mime, bool preview = false)
    {
        var name = DiscordLimits.FileNameFromUrl(url, preview ? "image.png" : "media");
        if (url.StartsWith("attachment://", StringComparison.OrdinalIgnoreCase))
        {
            name = url["attachment://".Length..];
        }

        // Подпись CDN истекает. В сессию попадает только идентификатор ресурса.
        var key = url.Split('?', '#')[0];
        var id = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(key))) | (1UL << 63);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host is "cdn.discordapp.com" or "media.discordapp.net" &&
            uri.AbsolutePath.Split('/') is ["", "attachments", _, var attachment, _] && ulong.TryParse(attachment, out var discordId))
        {
            id = discordId;
        }

        return new(id, url, name, mime, Preview: preview);
    }
}

internal sealed record ChatMedia(ulong MessageId, List<ChatMediaFile> Files, PostLink? Post, bool HasGallery)
{
    internal ulong AuthorId { get; init; }

    internal bool NeedsRefresh => Files.Any(item => !item.Available && !item.Preview) ||
        (HasGallery || Post != null) && Files.All(item => item.Preview);

    internal static ChatMedia Read(IMessage message) =>
        Read(message.Id, message.Attachments.Select(item =>
            new ChatMediaFile(item.Id, item.Url, item.Filename ?? "file", item.ContentType, item.Size)),
            message.Embeds, message.Components, message.Content);

    internal static ChatMedia Read(ulong id, IEnumerable<ChatMediaFile> attachments,
        IReadOnlyCollection<IEmbed> embeds, IReadOnlyCollection<IMessageComponent> components, string? content = null)
    {
        var files = attachments.ToList();
        var posts = ChatMessageContent.Read(null, embeds, components).Posts;
        var galleries = DiscordComponents.Flatten(components).OfType<MediaGalleryComponent>().ToArray();
        foreach (var item in galleries.SelectMany(gallery => gallery.Items))
        {
            var resolved = item.Media as ResolvedUnfurledMediaItem;
            var url = item.Media?.Url;
            if (string.IsNullOrEmpty(url))
            {
                url = resolved?.ProxyUrl;
            }

            if (string.IsNullOrEmpty(url))
            {
                continue;
            }

            var file = ChatMediaFile.FromUrl(url, resolved?.ContentType);
            if (url.StartsWith("attachment://", StringComparison.OrdinalIgnoreCase) && files.Any(f => f.Name == file.Name))
            {
                continue;
            }

            if (!file.Available && resolved?.ProxyUrl is { Length: > 0 } proxy)
            {
                file = ChatMediaFile.FromUrl(proxy, resolved.ContentType) with { Name = file.Name };
            }

            Add(file);
        }

        foreach (var embed in embeds)
        {
            var page = AnimationLinks.Page(embed.Url) ?? AnimationLinks.Page(embed.Video?.Url);
            var image = embed.Image?.Url ?? embed.Thumbnail?.Url;
            var video = embed.Video?.Url;
            if (video == null || !Media.Analysis.MediaDownload.Allowed(video))
            {
                if (AnimationLinks.IsFile(embed.Url))
                {
                    video = embed.Url;
                }
                else if (page == null && AnimationLinks.IsFile(image))
                {
                    video = image;
                }
            }

            if (page != null)
            {
                Add(ChatMediaFile.Animation(page, video));
            }
            else if (!string.IsNullOrEmpty(video))
            {
                Add(ChatMediaFile.FromUrl(video, "video/*"));
            }

            if (image == null || files.Any(file => file.Url == image))
            {
                continue;
            }

            var proxy = embed.Image?.ProxyUrl ?? (embed.Image == null ? embed.Thumbnail?.ProxyUrl : null);
            var original = ChatMediaFile.FromUrl(image, null);
            var url = original.Video && original.Available ? image : proxy ?? image;
            if (!original.Video && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host == "media.discordapp.net")
            {
                url += uri.Query.Length == 0 ? "?format=png" : "&format=png";
            }

            Add(ChatMediaFile.FromUrl(url, null, preview: page != null || video != null || posts.Count != 0));
        }

        foreach (var link in AnimationLinks.InText(content))
        {
            Add(AnimationLinks.Page(link) is { } page
                ? ChatMediaFile.Animation(page)
                : ChatMediaFile.FromUrl(link, "video/*"));
        }

        return new(id, files, posts.Count == 1 ? PostLink.Parse(posts[0].Url) : null, galleries.Length > 0);

        void Add(ChatMediaFile file)
        {
            if (!files.Any(item => item.Id == file.Id || item.Url == file.Url ||
                item.AnimationPage != null && item.AnimationPage == file.AnimationPage))
            {
                files.Add(file);
            }
        }
    }
}
