using Discord;
using Discord.WebSocket;

using MewoDiscord.Chat;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;

namespace MewoDiscord.Actions;

public static class EditProfilePicture
{
    private const ushort AvatarSize = 512;

    private const string AvatarFileName = "avatar.png";

    private const int DownloadTimeoutSeconds = 60;

    private const string FormalizePrompt =
        """
        Ниже — просьба пользователя изменить изображение (аватарку).
        Перепиши её как одну короткую инструкцию для художника, работающего с этим
        изображением. Без обращений, без имён и упоминаний, без пояснений — только
        сама инструкция одной фразой. Ответь строго этой фразой и ничем больше.
        """;

    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(DownloadTimeoutSeconds)
    };

    public static async Task RunAsync(CustomAiActionContext context)
    {
        var message = context.Message;
        var guild = (message.Channel as SocketGuildChannel)?.Guild;

        if (guild is null)
        {
            return;
        }

        var targetId = DiscordMentions.ExplicitUserIds(message.Content).FirstOrDefault(id => id != guild.CurrentUser.Id);
        var target = targetId == 0 ? null : message.MentionedUsers.FirstOrDefault(u => u.Id == targetId) ?? guild.GetUser(targetId);

        if (target is null)
        {
            BotLogger.Warning("Правка аватарки: упомянутый пользователь {UserId} не найден на сервере", targetId);
            _ = await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(BotMessages.AiActionUserNotFound()));
            return;
        }

        var avatarUrl = target.GetDisplayAvatarUrl(ImageFormat.Png, AvatarSize) ?? target.GetDefaultAvatarUrl();
        var avatar = await DownloadAsync(avatarUrl);

        if (avatar == null)
        {
            _ = await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(BotMessages.AiActionAvatarFailed(DiscordMentions.DisplayNameOf(target))));
            return;
        }

        var card = await SendCardAsync(message, target, avatar);

        if (card == null)
        {
            return;
        }

        var formalized = await ChatGptClient.AskInstantAsync($"{FormalizePrompt}\n\n\"\"\"\n{context.Text}\n\"\"\"");

        if (formalized.Length == 0)
        {
            formalized = context.Text;
        }

        var entry = ChatGptSessionStore.Create(guild.Id, message.Channel.Id, card.Id);

        BotLogger.LogAi(BotLogger.ChatGptThreadKey, "🖼️ Правка аватарки {User} в новой сессии {Id}", target.Username, entry.Id);

        await entry.Lock.WaitAsync();

        try
        {
            using var typing = message.Channel.EnterTypingState();

            var names = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            DiscordMentions.Allow(names, DiscordMentions.DisplayNameOf(message.Author), message.Author.Id);
            DiscordMentions.Allow(names, DiscordMentions.DisplayNameOf(target), target.Id);
            var request = new ChatGptSessionHandler.TurnRequest(
                message.Author.Id,
                formalized,
                [new ChatGptClient.InputFile(AvatarFileName, avatar, "image/png")],
                new ChatGptClient.ChatContext(
                    guild.CurrentUser.DisplayName,
                    DiscordMentions.DisplayNameOf(message.Author)),
                names, References: ReferenceImages.ForMessage(message), EditingImage: true);

            await ChatGptSessionHandler.RunTurnAsync(message.Channel, card.Id, entry, request);
        }
        finally
        {
            entry.Lock.Release();
        }
    }

    private static async Task<IUserMessage?> SendCardAsync(SocketUserMessage message, SocketUser target, byte[] avatar)
    {
        var embed = new EmbedBuilder()
            .WithColor(BotEmbeds.InfoColor)
            .WithDescription(BotMessages.AiActionAvatarCard(target.Mention))
            .WithImageUrl($"attachment://{AvatarFileName}")
            .Build();

        var attachment = new FileAttachment(new MemoryStream(avatar), AvatarFileName);

        try
        {
            return await message.Channel.SendFilesAsync(
                [attachment],
                embed: embed,
                allowedMentions: AllowedMentions.None,
                messageReference: new MessageReference(message.Id, failIfNotExists: false));
        }
        catch (Exception ex)
        {
            BotLogger.ReportFailure(FailureKind.Delivery, "Не удалось отправить аватарку для сообщения {Id} ({ErrorType})", message.Id, ex.GetType().Name);
            await MediaReply.SendEmbedAsync(message, BotEmbeds.Error(BotMessages.MediaDeliveryFailed()));
            return null;
        }
        finally
        {
            attachment.Dispose();
        }
    }

    private static async Task<byte[]?> DownloadAsync(string url)
    {
        try
        {
            return await _http.GetByteArrayAsync(url);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось скачать аватарку: {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

}
