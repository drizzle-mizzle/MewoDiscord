using Discord.WebSocket;

using MewoDiscord.Infrastructure;

namespace MewoDiscord.Voice;

/// <summary>
/// Тип общего события. Подписчик может учитывать его семантику, не разбирая готовый текст.
/// </summary>
public enum CommonEventKind
{
    Generic,
    VoiceConversationStarted,
    VoiceConversationEnded
}

/// <summary>
/// Общее событие: то, что интересно всему серверу, а не только журналу канала,
/// в котором оно случилось. Текст приходит уже готовым для общего чата — у журнала
/// своя формулировка, и оба набора живут в messages.ini (ключи с суффиксом Common).
/// </summary>
/// <param name="Guild">Сервер, где случилось событие: общий чат ищется в нём.</param>
/// <param name="Text">Текст сообщения аудита.</param>
/// <param name="Kind">Тип события для семантической обработки подписчиком.</param>
/// <param name="VoiceChannelId">Голосовой канал, к которому относятся начало и конец разговора.</param>
public sealed record CommonEvent(
    SocketGuild Guild,
    string Text,
    CommonEventKind Kind = CommonEventKind.Generic,
    ulong? VoiceChannelId = null);

/// <summary>
/// Шина общих событий. Издатель (журнал голосовых каналов) объявляет событие общим
/// и не знает, кто и куда его доставит; подписчик (<c>GeneralChatRelay</c>) не знает,
/// откуда событие пришло. Новый способ рассылки — это ещё один подписчик, а не правка
/// каждого места, где событие рождается.
/// </summary>
public static class CommonEvents
{
    /// <summary>
    /// Подписчики доставки. Подписываются один раз при старте.
    /// </summary>
    public static event Func<CommonEvent, Task>? Published;

    /// <summary>
    /// Объявляет событие общим. Ошибка подписчика гасится и уходит в лог: доставка
    /// в общий чат — необязательное ответвление, ронять из-за неё журнал канала нельзя.
    /// </summary>
    public static async Task PublishAsync(CommonEvent commonEvent)
    {
        var subscribers = Published;

        if (subscribers == null)
        {
            return;
        }

        foreach (var subscriber in subscribers.GetInvocationList().Cast<Func<CommonEvent, Task>>())
        {
            try
            {
                await subscriber(commonEvent);
            }
            catch (Exception ex)
            {
                BotLogger.ReportFailure(FailureKind.Voice, "Ошибка доставки голосового события ({ErrorType})", ex.GetType().Name);
            }
        }
    }
}
