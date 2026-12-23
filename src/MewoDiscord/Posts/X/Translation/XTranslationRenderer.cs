using Discord;

using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts.X.Translation;

internal sealed class XTranslationRenderer(XTranslationMessageCache cache)
{
    internal async Task<XTranslationResult> RenderCaptionAsync(XTranslationMessage entry, XTranslationFiles files, string caption)
    {
        var context = entry.Context;
        try
        {
            var result = await RenderAsync(entry, files, true, caption);
            if (result is XTranslationResult.Success or XTranslationResult.Expired)
            {
                return result;
            }

            BotLogger.Warning("Перевод X {MessageId}: вложения недоступны ({Result})", context.Message.Id, result);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Перевод X {MessageId}: ошибка правки ({Type})", context.Message.Id, ex.GetType().Name);
        }

        if (!cache.IsCurrent(entry))
        {
            return XTranslationResult.Expired;
        }

        var embed = PostMediaHandler.BuildEmbed(entry.PostFor(true, caption), context.PostUrl, null, [],
            context.Style, BotMessages.XTranslationTranslatedNote());
        await context.Message.Channel.SendMessageAsync(embed: embed, allowedMentions: AllowedMentions.None,
            messageReference: new MessageReference(context.Message.Id));
        return XTranslationResult.CaptionReply;
    }

    internal async Task<XTranslationResult> RenderAsync(
        XTranslationMessage entry,
        XTranslationFiles files,
        bool translated,
        string? newCaption = null,
        IReadOnlyList<XTranslationImage>? newOriginals = null,
        IReadOnlyList<XTranslationImage>? newTranslations = null)
    {
        if (!cache.IsCurrent(entry))
        {
            return XTranslationResult.Expired;
        }

        if (newOriginals == null && !translated &&
            (entry.NeedsOriginalImageDownload || entry.TranslatedImages.Count > 0) && entry.OriginalImages.Count == 0)
        {
            newOriginals = await XTranslationImages.DownloadOriginalImagesAsync(entry, files);

            if (newOriginals == null)
            {
                return XTranslationResult.Failed;
            }
        }
        else if (newOriginals == null && NeedsOriginalAttachmentDownload(entry))
        {
            newOriginals = await XTranslationImages.DownloadOriginalAttachmentsAsync(entry, files);

            if (newOriginals == null)
            {
                return XTranslationResult.Failed;
            }
        }

        var context = entry.Context;
        var images = entry.ImagesFor(translated, newOriginals, newTranslations);

        if ((ulong)images.Sum(image => image.SizeBytes) > context.UploadLimit)
        {
            return XTranslationResult.TooBig;
        }

        var fileNames = images.Count > 0
            ? images.Select(image => image.FileName).ToList()
            : [.. context.FileNames];
        var post = entry.PostFor(translated, newCaption);
        var note = translated ? BotMessages.XTranslationTranslatedNote() : null;

        if (context.IsContainer)
        {
            var components = PostMediaHandler.BuildContainer(
                post,
                context.PostUrl,
                fileNames,
                [.. context.Oversized],
                context.Style,
                note);
            var attachments = new List<FileAttachment>();

            try
            {
                foreach (var image in images)
                {
                    var stream = new FileStream(image.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
                    attachments.Add(new FileAttachment(stream, image.FileName));
                }

                if (!cache.IsCurrent(entry))
                {
                    return XTranslationResult.Expired;
                }

                await context.Message.ModifyAsync(properties =>
                {
                    properties.Components = components;
                    properties.Flags = MessageFlags.ComponentsV2;

                    if (images.Count > 0)
                    {
                        properties.Attachments = attachments;
                    }
                });
            }
            finally
            {
                foreach (var attachment in attachments)
                {
                    attachment.Dispose();
                }
            }
        }
        else
        {
            var embed = PostMediaHandler.BuildEmbed(
                post,
                context.PostUrl,
                context.ThumbnailUrl,
                [.. context.Oversized],
                context.Style,
                note);
            if (!cache.IsCurrent(entry))
            {
                return XTranslationResult.Expired;
            }

            await context.Message.ModifyAsync(properties => properties.Embed = embed);
        }

        files.Commit();
        if (newCaption != null)
        {
            entry.StoreTranslatedCaption(newCaption);
        }

        if (newTranslations != null)
        {
            entry.StoreImageVariants(newOriginals ?? entry.OriginalImages, newTranslations);
        }
        else if (newOriginals != null && !ReferenceEquals(newOriginals, entry.OriginalImages))
        {
            entry.StoreOriginalImages(newOriginals);
        }

        entry.SetView(translated);
        return XTranslationResult.Success;
    }

    internal static bool NeedsOriginalAttachmentDownload(XTranslationMessage entry) =>
        entry.Context.FileNames.Count > 0 &&
        entry.OriginalImages.Count == 0 &&
        entry.TranslatedImages.Count == 0;
}
