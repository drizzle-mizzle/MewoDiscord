using Discord;
using Discord.WebSocket;

using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts.X.Translation;

internal sealed class XTranslationRestorer(XTranslationMessageCache cache)
{
    private static readonly SemaphoreSlim _restoreSlot = new(1, 1);

    internal async Task<XTranslationMessage?> GetOrRestoreAsync(
        SocketReaction reaction,
        XTranslationKind kind,
        ulong botId)
    {
        if (cache.TryGet(reaction.MessageId, DateTimeOffset.UtcNow, out var known))
        {
            return known;
        }

        await _restoreSlot.WaitAsync();

        try
        {
            if (cache.TryGet(reaction.MessageId, DateTimeOffset.UtcNow, out known))
            {
                return known;
            }

            return await RestoreAsync(
                reaction.Message.IsSpecified ? reaction.Message.Value : null,
                () => reaction.Channel.GetMessageAsync(reaction.MessageId),
                botId,
                kind,
                DiscordLimits.UploadLimit(reaction.Channel, PostMediaHandler.FallbackUploadLimit),
                XPostClient.TryGetPostAsync);
        }
        finally
        {
            _restoreSlot.Release();
        }
    }

    internal async Task<XTranslationMessage?> RestoreAsync(
        IUserMessage? cached,
        Func<Task<IMessage>> fetchMessage,
        ulong botId,
        XTranslationKind kind,
        ulong uploadLimit,
        Func<string, ulong, Task<SocialPost?>> fetchPost)
    {
        try
        {
            // После перезапуска REST возвращает RestUserMessage вместо SocketUserMessage.
            var message = cached ?? (await fetchMessage() as IUserMessage);

            if (message == null || message.Author.Id != botId)
            {
                return null;
            }

            var texts = DiscordComponents.TextDisplays(message.Components);
            var link = FindPostLink(message, texts);

            if (link == null)
            {
                return null;
            }

            var original = await fetchPost(link.Value.StatusId, uploadLimit);

            if (original == null)
            {
                return null;
            }

            var postUrl = XPostClient.BuildPostUrl(link.Value.Author, link.Value.StatusId);
            var fileNames = message.Attachments.Select(attachment => attachment.Filename).ToList();
            var translatedImages = fileNames.Any(IsTranslatedFileName);
            var context = new PostMediaHandler.PostSentMessage(
                message,
                original,
                postUrl,
                fileNames,
                [],
                XMediaHandler.Style,
                null,
                message.Attachments.Count > 0,
                uploadLimit);
            var entry = cache.Create(context, DateTimeOffset.UtcNow);

            if (kind == XTranslationKind.Toggle)
            {
                // Для отката требуется только оригинал.
                entry.SetRestoredView(true, translatedImages);
                return cache.AddOrGet(entry);
            }

            var translated = HasTranslatedNote(message, texts) || translatedImages;
            entry.SetRestoredView(translated, translatedImages);

            if (translated)
            {
                var caption = ExtractTranslatedCaption(message, original, postUrl, texts);

                if (!string.IsNullOrWhiteSpace(caption) && caption != PrepareOriginalCaption(original))
                {
                    entry.StoreTranslatedCaption(caption);
                }

                if (translatedImages)
                {
                    using var files = new XTranslationFiles(entry);
                    var images = await XTranslationImages.DownloadCurrentTranslationsAsync(files, message.Attachments);

                    if (images == null)
                    {
                        return null;
                    }

                    entry.StoreTranslatedImages(images);
                    files.Commit();
                }
            }

            // Другие реакции могут читать запись только после полной загрузки вложений.
            return cache.AddOrGet(entry);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось восстановить карточку X ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    private static (string Author, string StatusId)? FindPostLink(
        IUserMessage message,
        IEnumerable<string> texts)
    {
        foreach (var embed in message.Embeds)
        {
            if (embed.Url == null)
            {
                continue;
            }

            var links = XMediaHandler.FindLinks(embed.Url);

            if (links.Count > 0)
            {
                return links[0];
            }
        }

        foreach (var text in texts)
        {
            var links = XMediaHandler.FindLinks(text);

            if (links.Count > 0)
            {
                return links[0];
            }
        }

        return null;
    }

    private static bool HasTranslatedNote(IUserMessage message, IEnumerable<string> texts)
    {
        var marker = BotMessages.XTranslationTranslatedNote();
        return texts.Any(text => text.Contains(marker, StringComparison.Ordinal)) ||
            message.Embeds.Any(embed => embed.Description?.Contains(marker, StringComparison.Ordinal) == true);
    }

    private static string? ExtractTranslatedCaption(
        IUserMessage message,
        SocialPost original,
        string postUrl,
        IReadOnlyList<string> texts)
    {
        if (message.Attachments.Count > 0)
        {
            var header = texts.FirstOrDefault(text => XMediaHandler.FindLinks(text).Count > 0);

            if (header == null)
            {
                return null;
            }

            var prefix = PostMediaHandler.BuildHeaderText(original with { Caption = null }, postUrl);

            if (prefix == null)
            {
                return header;
            }

            if (header == prefix)
            {
                return null;
            }

            return header.StartsWith(prefix + "\n", StringComparison.Ordinal)
                ? header[(prefix.Length + 1)..]
                : null;
        }

        var description = message.Embeds.FirstOrDefault()?.Description;

        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var note = "\n\n" + BotMessages.XTranslationTranslatedNote();
        var noteIndex = description.IndexOf(note, StringComparison.Ordinal);
        return noteIndex >= 0 ? description[..noteIndex] : description;
    }

    private static string? PrepareOriginalCaption(SocialPost post) =>
        post.Caption == null ? null : PostMediaHandler.PrepareCaption(post.Caption);

    private static bool IsTranslatedFileName(string fileName) =>
        fileName.StartsWith("x-translated-", StringComparison.OrdinalIgnoreCase);
}
