using Discord;
using Discord.WebSocket;

using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media;

public static class MediaReply
{
    private const int UploadTimeoutMs = 300_000;

    public static async Task<IUserMessage?> SendFileAsync(
        SocketUserMessage message,
        string path,
        string fileName,
        string? text = null)
    {
        await using var stream = File.OpenRead(path);
        using var attachment = new FileAttachment(stream, fileName);

        try
        {
            return await message.Channel.SendFilesAsync(
                [attachment],
                text: text,
                allowedMentions: AllowedMentions.None,
                messageReference: new MessageReference(message.Id, failIfNotExists: false),
                options: new RequestOptions { Timeout = UploadTimeoutMs });
        }
        catch (Exception ex)
        {
            BotLogger.ReportFailure(FailureKind.Delivery, "Не удалось отправить файл для сообщения {Id} ({ErrorType})", message.Id, ex.GetType().Name);
            await SendEmbedAsync(message, BotEmbeds.Error(BotMessages.MediaDeliveryFailed()));
            return null;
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

    public static async Task EditEmbedAsync(IUserMessage? message, Embed embed)
    {
        if (message == null)
        {
            return;
        }

        try
        {
            await message.ModifyAsync(properties => properties.Embed = embed);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось обновить карточку прогресса: {Message}", ex.Message);
        }
    }

    public static async Task DeleteAsync(IUserMessage? message)
    {
        if (message == null)
        {
            return;
        }

        try
        {
            await message.DeleteAsync();
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось убрать карточку прогресса: {Message}", ex.Message);
        }
    }
}
