using System.Collections.Concurrent;
using Discord;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Voice;

/// <summary>
/// Ретранслятор общих событий в общий чат сервера (<c>GeneralChatChannel</c>).
/// Единственный подписчик шины: журнал голосовых каналов не знает про общий чат,
/// а общий чат — про журнал.
/// </summary>
public static class GeneralChatRelay
{
    private static readonly ConcurrentDictionary<ulong, IUserMessage> _conversationStarts = new();
    private static readonly TimeSpan _shortConversationThreshold = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Подписывает ретранслятор на шину общих событий. Вызывается один раз при старте.
    /// </summary>
    public static void Subscribe()
    {
        CommonEvents.Published += RelayAsync;
    }

    private static async Task RelayAsync(CommonEvent commonEvent)
    {
        IUserMessage? finishedStart = null;

        if (commonEvent.Kind == CommonEventKind.VoiceConversationEnded
            && commonEvent.VoiceChannelId is ulong endedChannelId)
        {
            _conversationStarts.TryRemove(endedChannelId, out finishedStart);
        }

        // Короткий заход не должен оставлять в общем чате пару сообщений: удаляем
        // приглашение и не публикуем завершение. Записи в журнале это не затрагивает.
        if (ShouldSuppressEnd(finishedStart?.Timestamp, DateTimeOffset.UtcNow))
        {
            await finishedStart!.DeleteAsync();
            return;
        }

        var generalChatId = AppConfig.GeneralChatChannelId;

        // Общий чат совпадает со статусным каналом журнала — событие там уже есть,
        // вторая копия подряд только мешает
        if (generalChatId == 0 || generalChatId == AppConfig.VoiceStatusChannelId)
        {
            return;
        }

        var generalChat = commonEvent.Guild.GetTextChannel(generalChatId);

        if (generalChat == null)
        {
            return;
        }

        var sent = await generalChat.SendMessageAsync(commonEvent.Text, allowedMentions: AllowedMentions.None);

        if (commonEvent.Kind == CommonEventKind.VoiceConversationStarted
            && commonEvent.VoiceChannelId is ulong startedChannelId)
        {
            _conversationStarts[startedChannelId] = sent;
        }
    }

    /// <summary>
    /// Скрывать завершение нужно, только если сохранилось стартовое сообщение
    /// и разговор продлился строго меньше минуты. Ровно минута — обычное завершение.
    /// </summary>
    internal static bool ShouldSuppressEnd(DateTimeOffset? startedAt, DateTimeOffset endedAt) =>
        startedAt.HasValue && endedAt - startedAt.Value < _shortConversationThreshold;
}
