using Discord;
using Discord.WebSocket;

using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media;

public static class MediaReply
{
    private const int UploadTimeoutMs = 300_000;

    internal static async Task<IUserMessage?> SendFilesAsync(
        SocketUserMessage message,
        IReadOnlyList<(string Path, string Name)> files,
        string? text = null)
    {
        var attachments = new List<FileAttachment>(files.Count);
        try
        {
            foreach (var file in files)
            {
                attachments.Add(new FileAttachment(file.Path, file.Name));
            }

            return await message.Channel.SendFilesAsync(
                attachments,
                text: text,
                allowedMentions: AllowedMentions.None,
                messageReference: new MessageReference(message.Id, failIfNotExists: false),
                options: new RequestOptions { Timeout = UploadTimeoutMs });
        }
        catch (Exception ex)
        {
            BotLogger.ReportFailure(FailureKind.Delivery, "Не удалось отправить файлы для сообщения {Id} ({ErrorType})", message.Id, ex.GetType().Name);
            return null;
        }
        finally
        {
            foreach (var attachment in attachments)
            {
                attachment.Dispose();
            }
        }
    }

    public static async Task<IUserMessage?> SendEmbedAsync(SocketUserMessage message, Embed embed)
    {
        try
        {
            return await message.Channel.SendMessageAsync(
                embed: embed,
                allowedMentions: AllowedMentions.None,
                messageReference: new MessageReference(message.Id, failIfNotExists: false));
        }
        catch (Exception ex)
        {
            BotLogger.ReportFailure(FailureKind.Delivery, "Не удалось ответить на сообщение {Id} ({ErrorType})", message.Id, ex.GetType().Name);
            return null;
        }
    }
}
