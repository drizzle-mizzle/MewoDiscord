using Discord;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Records;

internal sealed class NoteConfirmation(NoteWork work)
{
    internal NoteWork Work => work;
    internal Func<Action<MessageProperties>, Task>? Offer { get; set; }
    internal Func<Action<MessageProperties>, Task>? Preview { get; set; }

    internal void Expire()
    {
        var receipt = new NoteReceipt("failed", "expired", BotMessages.NoteExpired());
        work.Record(receipt);
        BackgroundTasks.Run(async () =>
        {
            // Очередь вызывает обработчик под блокировкой.
            await Task.Yield();
            await UpdateAsync(receipt);
        });
    }

    internal async Task UpdateAsync(NoteReceipt receipt)
    {
        var status = receipt switch
        {
            { Status: "saved" } => BotMessages.NoteStored(),
            { Code: "cancelled" } => BotMessages.NoteCancelled(),
            { Code: "expired" } => BotMessages.NoteExpired(),
            _ => BotMessages.NoteFailed()
        };

        var results = await Task.WhenAll(EditAsync(Offer, status), EditAsync(Preview, receipt.Message ?? status));
        work.Delivery(results.All(ok => ok) ? "delivered" : "delivery_unknown");
    }

    private static async Task<bool> EditAsync(Func<Action<MessageProperties>, Task>? edit, string text)
    {
        if (edit == null)
        {
            return true;
        }

        try
        {
            await edit(m =>
            {
                m.Content = text;
                m.AllowedMentions = AllowedMentions.None;
                m.Components = new ComponentBuilder().Build();
            });
            return true;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось обновить подтверждение заметки ({Type})", ex.GetType().Name);
            return false;
        }
    }
}
