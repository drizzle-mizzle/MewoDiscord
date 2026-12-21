using System.Collections.Concurrent;
using Discord.WebSocket;
using MewoDiscord.Infrastructure;
using MewoDiscord.Posts.Telegram;
using MewoDiscord.Posts.X;
using MewoDiscord.Posts.YouTube;

namespace MewoDiscord.Chat;

public static class MessageHandler
{
    private static readonly ConcurrentDictionary<ulong, SemaphoreSlim> _channels = new();

    public static Task HandleMessageAsync(SocketMessage message, DiscordSocketRestClient rest)
    {
        if (AppConfig.UseChatGpt && AppConfig.ChatGptSettings.ChannelHistoryLimit > 0 &&
            message is SocketUserMessage && ChatGptSessionStore.FindLastActive(message.Channel.Id) is { } session)
        {
            var files = message.Embeds.Count + message.Components.Count == 0 ? message.Attachments.Count : ChatMedia.Read(message).Files.Count;
            session.Activity.Record(new(message.Id, message.Author.Id, files));
        }

        if (message.Author.IsBot || message is not SocketUserMessage userMessage)
        {
            return Task.CompletedTask;
        }

        return RouteAsync(message.Channel.Id, () =>
        {
            TelegramMediaHandler.HandleInBackground(userMessage);
            XMediaHandler.HandleInBackground(userMessage);
            YoutubePreviewHandler.HandleInBackground(userMessage);
        }, AppConfig.UseChatGpt ? () => ChatGptSessionHandler.TryHandleAsync(userMessage, rest) : null);
    }

    internal static async Task RouteAsync(ulong channelId, Action preview, Func<Task>? route)
    {
        preview();
        if (route == null)
        {
            return;
        }

        // Канал упорядочивает выбор обработчика. Ответы упорядочены внутри сессии.
        var gate = _channels.GetOrAdd(channelId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            await route();
        }
        finally
        {
            gate.Release();
        }
    }
}
