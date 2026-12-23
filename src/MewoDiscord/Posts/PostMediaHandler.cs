using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Discord;
using Discord.Rest;
using Discord.WebSocket;

using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Posts.YouTube;

namespace MewoDiscord.Posts;

public static partial class PostMediaHandler
{
    internal const int MaxLinksPerMessage = 3;

    private const int MaxAttachments = 10;
    private const int MaxFileNameLength = 64;

    private const int MaxEmbedRechecks = 3;
    internal const ulong FallbackUploadLimit = 10 * 1024 * 1024;

    private static readonly SemaphoreSlim _slots = new(2, 2);
    private static readonly TimeSpan _embedRecheckInterval = TimeSpan.FromSeconds(3);

    public record PostStyle(
        Color Accent,
        string Slug,
        Func<string> Footer,
        Func<Emote?> Icon,
        Func<string, string, string> TooBig,
        Func<PostSentMessage, Task>? OnSentAsync = null,
        Func<string, string>? PreviewFailed = null);

    public record FetchResult(SocialPost? Post, string? Failure = null);

    public record PostRequest(string Url, Func<ulong, Task<FetchResult>> FetchAsync);

    internal record BatchResult(int Sent, string Notice, string Diagnostic);

    public record PostSentMessage(
        IUserMessage Message,
        SocialPost Post,
        string PostUrl,
        IReadOnlyList<string> FileNames,
        IReadOnlyList<string> Oversized,
        PostStyle Style,
        string? ThumbnailUrl,
        bool IsContainer,
        ulong UploadLimit = FallbackUploadLimit,
        IReadOnlyList<SocialMedia>? UploadedMedia = null);

    public static void HandleInBackground(SocketUserMessage message, IReadOnlyList<PostRequest> requests, PostStyle style)
    {
        if (requests.Count == 0)
        {
            return;
        }

        var sourceText = message.Content;

        BackgroundTasks.Run(async () =>
        {
            var limit = DiscordLimits.UploadLimit(message, FallbackUploadLimit);
            BatchResult result;
            await _slots.WaitAsync();
            try
            {
                result = await ProcessAsync(requests, style, limit,
                    (request, post) => SendPostAsync(message, request, style, post, limit));
            }
            finally
            {
                _slots.Release();
            }

            if (result.Notice.Length > 0)
            {
                var kind = style.Slug == "x" ? FailureKind.XPreview : FailureKind.TelegramPreview;
                BotLogger.ReportFailure(kind, "Не удалось показать превью {Service} в сообщении {MessageId}. {Reason}",
                    style.Footer(), message.Id, result.Diagnostic);
                await Media.MediaReply.SendEmbedAsync(message, BotEmbeds.Warning(result.Notice));
            }

            if (ShouldSuppressEmbeds(sourceText, requests.Count, result.Sent))
            {
                await SuppressSourceEmbedsAsync(message, sourceText);
            }
        });
    }

    // Discord скрывает сразу все превью, включая плеер YouTube и ссылки с неудачной загрузкой.
    internal static bool ShouldSuppressEmbeds(string content, int requested, int sent) =>
        requested > 0 && sent == requested &&
        HttpLinkStartRegex().Count(content) == requested && YoutubeLinks.FirstVideoId(content) == null;

    internal static async Task<BatchResult> ProcessAsync(
        IReadOnlyList<PostRequest> requests, PostStyle style, ulong limit, Func<PostRequest, SocialPost, Task<bool>> send)
    {
        var sent = 0;
        var notices = new List<string>();
        var diagnostics = new List<string>();
        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            string reason;
            try
            {
                var result = await request.FetchAsync(limit);
                if (result.Post == null)
                {
                    reason = result.Failure ?? "пост недоступен";
                }
                else if (result.Post.Media.Count == 0)
                {
                    continue;
                }
                else if (await send(request, result.Post))
                {
                    sent++;
                    continue;
                }
                else
                {
                    reason = "не удалось скачать вложения";
                }
            }
            catch (Exception ex)
            {
                reason = ex.GetType().Name;
            }

            if (style.PreviewFailed != null)
            {
                notices.Add(style.PreviewFailed(request.Url));
                diagnostics.Add($"№{i + 1} — {reason}");
            }
            else
            {
                BotLogger.Warning("Не удалось показать пост {Service} ({Reason})", style.Slug, reason);
            }
        }

        return new(sent, string.Join('\n', notices), string.Join(" / ", diagnostics));
    }

    private static async Task<bool> SendPostAsync(
        SocketUserMessage message, PostRequest request, PostStyle style, SocialPost post, ulong uploadLimit)
    {
        var attachments = new List<FileAttachment>();
        var fileNames = new List<string>();
        var uploadedMedia = new List<SocialMedia>();
        var oversized = new List<string>();
        string? thumbnailUrl = null;

        // Лимит загрузки общий для вложений одного сообщения.
        var budget = uploadLimit;

        try
        {
            foreach (var media in post.Media.Take(MaxAttachments))
            {
                var download = await SocialMediaHttp.TryDownloadAsync(media.Url, budget);

                if (download == null)
                {
                    continue;
                }

                if (download.Content == null)
                {
                    oversized.Add(DiscordLimits.FormatSize(download.SizeBytes));
                    thumbnailUrl ??= media.ThumbnailUrl;
                    continue;
                }

                var fileName = BuildFileName(media, style.Slug);
                attachments.Add(new FileAttachment(download.Content, fileName));
                fileNames.Add(fileName);
                uploadedMedia.Add(media);
                budget -= (ulong)download.SizeBytes;
            }

            if (attachments.Count == 0 && oversized.Count == 0)
            {
                return false;
            }

            var reference = new MessageReference(message.Id, failIfNotExists: false);
            RestUserMessage sent;

            if (attachments.Count > 0)
            {
                sent = await message.Channel.SendFilesAsync(
                    attachments,
                    components: BuildContainer(post, request.Url, fileNames, oversized, style),
                    flags: MessageFlags.ComponentsV2,
                    allowedMentions: AllowedMentions.None,
                    messageReference: reference);
            }
            else
            {
                sent = await message.Channel.SendMessageAsync(
                    embed: BuildEmbed(post, request.Url, thumbnailUrl, oversized, style),
                    allowedMentions: AllowedMentions.None,
                    messageReference: reference);
            }

            if (style.OnSentAsync != null)
            {
                try
                {
                    await style.OnSentAsync(new PostSentMessage(
                        sent, post, request.Url, fileNames, oversized, style, thumbnailUrl, attachments.Count > 0, uploadLimit, uploadedMedia));
                }
                catch (Exception ex)
                {
                    BotLogger.Warning("Не удалось настроить действия для поста {Id}: {ErrorType}", sent.Id, ex.GetType().Name);
                }
            }

            BotLogger.Information("Пост {Id} — отправлено файлов {Count}", sent.Id, attachments.Count);
            return true;
        }
        finally
        {
            foreach (var attachment in attachments)
            {
                attachment.Dispose();
            }
        }
    }

    // Видео можно проигрывать в галерее Components V2, но нельзя добавить в исходящий embed.
    internal static MessageComponent BuildContainer(
        SocialPost post, string postUrl, IList<string> fileNames, IList<string> oversized, PostStyle style,
        string? translationNote = null)
    {
        var container = new ContainerBuilder().WithAccentColor(style.Accent);
        var header = BuildHeaderText(post, postUrl);

        if (header != null)
        {
            container.AddComponent(new TextDisplayBuilder().WithContent(header));
        }

        var gallery = new MediaGalleryBuilder();

        foreach (var fileName in fileNames)
        {
            gallery.AddItem(new MediaGalleryItemProperties(new UnfurledMediaItemProperties($"attachment://{fileName}")));
        }

        container.AddComponent(gallery);

        foreach (var size in oversized)
        {
            container.AddComponent(new TextDisplayBuilder().WithContent(style.TooBig(size, postUrl)));
        }

        container.AddComponent(new TextDisplayBuilder()
            .WithContent(BuildFooterText(style.Footer(), style.Icon(), post.PublishedAt)));

        if (translationNote != null)
        {
            container.AddComponent(new TextDisplayBuilder().WithContent(translationNote));
        }

        return new ComponentBuilderV2().AddComponent(container).Build();
    }

    internal static string? BuildHeaderText(SocialPost post, string postUrl)
    {
        var lines = new List<string>();
        var label = BuildLinkLabel(post.AuthorHandle ?? post.AuthorName);

        if (label == null && PostLink.Parse(postUrl) is { } link)
        {
            label = link.Handle ?? link.Source;
        }

        if (label != null)
        {
            lines.Add($"### [{label}]({postUrl})");
        }

        var name = BuildDisplayName(post.AuthorName, label);

        if (name != null)
        {
            lines.Add($"**{name}**");
        }

        var header = string.Join("\n", lines);
        var available = TextDisplayBuilder.MaxContentLength - header.Length - (header.Length > 0 ? 1 : 0);

        if (!string.IsNullOrEmpty(post.Caption) && available > 0)
        {
            lines.Add(PrepareCaption(post.Caption, available));
            return string.Join("\n", lines);
        }

        return header.Length > 0 ? PrepareCaption(header) : null;
    }

    private static string? BuildDisplayName(string? authorName, string? label)
    {
        var name = authorName?.Trim();

        if (string.IsNullOrEmpty(name) || name == label || $"@{name}" == label)
        {
            return null;
        }

        return name;
    }

    internal static string BuildFooterText(string footer, Emote? icon, DateTimeOffset? publishedAt)
    {
        var text = icon == null ? footer : $"{icon} {footer}";

        if (publishedAt != null)
        {
            text += $" • <t:{publishedAt.Value.ToUnixTimeSeconds()}:f>";
        }

        return $"-# {text}";
    }

    internal static Embed BuildEmbed(
        SocialPost post, string postUrl, string? imageUrl, IList<string> oversized, PostStyle style,
        string? translationNote = null)
    {
        var embed = new EmbedBuilder()
            .WithColor(style.Accent)
            .WithUrl(postUrl)
            .WithFooter(style.Footer(), BotEmotes.IconUrl(style.Icon()));

        if (post.PublishedAt != null)
        {
            embed.WithTimestamp(post.PublishedAt.Value);
        }

        var author = post.AuthorName ?? post.AuthorHandle;

        if (!string.IsNullOrWhiteSpace(author))
        {
            embed.WithAuthor(author, url: postUrl);
        }

        if (imageUrl != null)
        {
            embed.WithImageUrl(imageUrl);
        }

        const string separator = "\n\n";
        var lines = new List<string>();
        var available = EmbedBuilder.MaxDescriptionLength;

        if (!string.IsNullOrEmpty(translationNote))
        {
            translationNote = PrepareCaption(translationNote, available);
            available -= translationNote.Length + separator.Length;
        }

        foreach (var size in oversized)
        {
            var notice = style.TooBig(size, postUrl);

            if (notice.Length > available)
            {
                break;
            }

            lines.Add(notice);
            available -= notice.Length + separator.Length;
        }

        if (!string.IsNullOrEmpty(post.Caption) && available > 0)
        {
            lines.Insert(0, PrepareCaption(post.Caption, available));
        }

        if (!string.IsNullOrEmpty(translationNote))
        {
            lines.Add(translationNote);
        }

        if (lines.Count > 0)
        {
            embed.WithDescription(string.Join(separator, lines));
        }

        return embed.Build();
    }

    private static async Task SuppressSourceEmbedsAsync(SocketUserMessage message, string sourceText)
    {
        var guild = (message.Channel as SocketGuildChannel)?.Guild;

        if (guild != null && message.Channel is IGuildChannel guildChannel &&
            !guild.CurrentUser.GetPermissions(guildChannel).ManageMessages)
        {
            BotLogger.Warning("Нет права управлять сообщениями в #{Channel} — превью осталось", message.Channel.Name);
            return;
        }

        // Discord может добавить превью уже после отправки ответа.
        for (var recheck = 0; message.Embeds.Count == 0; recheck++)
        {
            if (recheck == MaxEmbedRechecks)
            {
                return;
            }

            await Task.Delay(_embedRecheckInterval);
        }

        if (message.Content != sourceText)
        {
            return;
        }

        try
        {
            var flags = (message.Flags ?? MessageFlags.None) | MessageFlags.SuppressEmbeds;
            await message.ModifyAsync(properties => properties.Flags = flags);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось убрать превью в сообщении {MessageId}: {Message}", message.Id, ex.Message);
        }
    }

    // Эмодзи и квадратные скобки в подписи мешают Discord отрисовать ссылку.
    internal static string? BuildLinkLabel(string? authorName)
    {
        if (string.IsNullOrWhiteSpace(authorName))
        {
            return null;
        }

        var label = RemoveEmoji(authorName);
        label = MarkdownLinkCharsRegex().Replace(label, string.Empty);
        label = ExtraSpacesRegex().Replace(label, " ").Trim();

        if (label.StartsWith('(') && label.EndsWith(')') && label.IndexOf(')') == label.Length - 1)
        {
            label = label[1..^1].Trim();
        }

        return label.Length > 0 ? label : null;
    }

    private static string RemoveEmoji(string text)
    {
        var result = new StringBuilder(text.Length);

        foreach (var rune in text.EnumerateRunes())
        {
            if (!IsEmoji(rune))
            {
                result.Append(rune);
            }
        }

        return result.ToString();
    }

    private static bool IsEmoji(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);

        return category is UnicodeCategory.OtherSymbol or UnicodeCategory.EnclosingMark ||
               rune.Value is 0x200D or 0xFE0F ||
               rune.Value is >= 0x1F3FB and <= 0x1F3FF;
    }

    internal static string PrepareCaption(string text, int limit = TextDisplayBuilder.MaxContentLength)
    {
        if (text.Length <= limit)
        {
            return text;
        }

        var end = limit - 1;

        if (end > 0 && char.IsHighSurrogate(text[end - 1]))
        {
            end--;
        }

        return string.Concat(text.AsSpan(0, end), "…");
    }

    internal static string BuildFileName(SocialMedia media, string slug)
    {
        var name = string.Empty;

        if (Uri.TryCreate(media.Url, UriKind.Absolute, out var uri))
        {
            name = UnsafeFileCharsRegex().Replace(Path.GetFileName(uri.AbsolutePath), string.Empty);
        }

        if (name.Length > MaxFileNameLength)
        {
            name = name[^MaxFileNameLength..];
        }

        if (name.Length == 0 || !name.Contains('.'))
        {
            name = media.IsVideo ? $"{slug}.mp4" : $"{slug}.jpg";
        }

        return name;
    }

    [GeneratedRegex(@"https?://", RegexOptions.IgnoreCase)]
    private static partial Regex HttpLinkStartRegex();

    [GeneratedRegex(@"[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeFileCharsRegex();

    [GeneratedRegex(@"[\[\]]")]
    private static partial Regex MarkdownLinkCharsRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex ExtraSpacesRegex();
}
