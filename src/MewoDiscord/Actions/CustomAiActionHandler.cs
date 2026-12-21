using Discord;
using Discord.WebSocket;

using MewoDiscord.Chat;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;
using MewoDiscord.Posts.YouTube;

namespace MewoDiscord.Actions;

public static class CustomAiActionHandler
{
    // Первое подтверждённое действие запускается в фоне и завершает поиск.
    public static async Task<bool> TryHandleAsync(SocketUserMessage message, ulong botId, IMessage? quoted = null)
    {
        var candidates = new List<CustomAiAction>();

        foreach (var gate in Enum.GetValues<CustomAiActionGate>())
        {
            if (PassesGate(gate, message, botId, quoted))
            {
                candidates.AddRange(CustomAiActionStore.ByGate(gate));
            }
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        var text = DiscordMentions.Humanize(ChatGptSessionHandler.StripBotMention(message.Content, botId), message);

        if (text.Length == 0)
        {
            return false;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var action in candidates)
        {
            if (timeout.IsCancellationRequested)
            {
                return false;
            }

            var answer = await ChatGptClient.AskInstantAsync(
                action.HitPrompt.Replace(CustomAiActionStore.MessagePlaceholder, text),
                cancellationToken: timeout.Token);

            if (!IsPositive(answer))
            {
                continue;
            }

            var processor = ActionRegistry.Find(action.Id);

            if (processor == null)
            {
                BotLogger.Warning("Для действия {Id} нет процессора — пропускаем", action.Id);
                continue;
            }

            BotLogger.LogAi(BotLogger.ChatGptThreadKey, "🎯 Сработало действие «{Name}» от {User}", action.Name, message.Author.Username);
            Start(processor, new CustomAiActionContext(message, text, action, quoted));

            return true;
        }

        return false;
    }

    internal static bool PassesGate(CustomAiActionGate gate, SocketUserMessage message, ulong botId, IMessage? quoted = null) => gate switch
    {
        // В MentionedUsers попадает также автор цитаты.
        CustomAiActionGate.HasUserMention => DiscordMentions.ExplicitUserIds(message.Content).Any(id => id != botId),

        CustomAiActionGate.HasMediaAttached => HasMedia(message) || (quoted != null && HasMedia(quoted)),

        CustomAiActionGate.HasYoutubeLink =>
            YoutubeLinks.HasRequestBesidesLink(ChatGptSessionHandler.StripBotMention(message.Content, botId)),
        _ => false
    };

    internal static bool HasMedia(IMessage message)
    {
        foreach (var attachment in message.Attachments)
        {
            if (attachment.ContentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true
                || attachment.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }
        }

        return message.Embeds.Any(embed =>
            embed.Type is EmbedType.Gifv or EmbedType.Video or EmbedType.Image || embed.Image != null);
    }

    internal static bool IsPositive(string answer)
    {
        var firstWord = new string([.. answer.SkipWhile(c => !char.IsLetter(c)).TakeWhile(char.IsLetter)]);

        return string.Equals(firstWord, "да", StringComparison.OrdinalIgnoreCase);
    }

    private static void Start(Func<CustomAiActionContext, Task> processor, CustomAiActionContext context)
    {
        BackgroundTasks.Run(async () =>
        {
            try
            {
                await processor(context);
            }
            catch (Exception ex)
            {
                BotLogger.ReportFailure(FailureKind.Action, "Ошибка действия для сообщения {MessageId} ({ErrorType})",
                    context.Message.Id, ex.GetType().Name);
                await MediaReply.SendEmbedAsync(context.Message, BotEmbeds.Error(BotMessages.MediaFailed()));
            }
        });
    }
}
