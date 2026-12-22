using System.Threading.Channels;
using MewoDiscord.Chat.History;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Audit;

internal sealed record AuditReport(AuditEvent Last, int Searches, int Hits, int Windows, bool Summary, bool Denied, bool Shown, bool Approved)
{
    internal string Format(bool adminOnly)
    {
        var title = Last.Reviewer != null ? Last.Reviewer == Last.Requester ? "Закрытый предпросмотр" : "Проверка администратором" :
            Summary ? "Межканальная сводка" : Searches > 0 ? "Межканальный поиск" : "Проверка доступа";
        var scope = Last.Scope switch
        {
            ChannelScope.All => "доступные каналы",
            ChannelScope.Public => "общедоступные каналы",
            _ => "выбранные каналы"
        };
        var result = Last.Stage switch
        {
            AuditStage.Completed => "Опубликовано",
            AuditStage.Expired when Denied => "Доступ отклонён",
            AuditStage.Cancelled => "Отменено",
            AuditStage.Blocked => "Заблокировано",
            AuditStage.PartialDelivery => "Доставлено частично",
            AuditStage.DeliveryUnknown => "Доставка не подтверждена",
            _ => "Ошибка"
        };
        var lines = new List<string> { $"**{title}** · `{Last.OperationId}`", $"Область — {scope}" };
        if (adminOnly)
        {
            lines.Add($"Инициатор — <@{Last.Requester}>");
            if (Last.Reviewer != null)
            {
                lines.Add($"Проверяющий — <@{Last.Reviewer}> · " + (Denied ? "отказ инициатору" : "разные аудитории"));
                lines.Add(Approved ? "Публикация подтверждена" : Shown ? "Предпросмотр показан" : "Предпросмотр не завершён");
            }

            if (Searches > 0)
            {
                lines.Add($"Запросов — {Searches}, совпадений — {Hits}, окон переписки — {Windows}");
            }

            lines.Add($"Доставлено частей — {Last.Parts}, изображений — {Last.Images}");
        }

        lines.Add($"{result} · {Last.ElapsedMs / 1000.0:0.0} с" + (Last.Code == AuditCode.Ok ? "" : $" · `{AuditEvent.Name(Last.Code)}`"));
        return string.Join('\n', lines);
    }
}

internal sealed class DiscordAuditSink : IAsyncDisposable
{
    private readonly Channel<AuditReport> _reports = Channel.CreateBounded<AuditReport>(64);
    private readonly Task _worker;

    internal DiscordAuditSink() => _worker = RunAsync();

    internal void Enqueue(AuditReport report)
    {
        if (!_reports.Writer.TryWrite(report))
        {
            BotLogger.Warning("Чат: переполнена очередь отчётов аудита {OperationId}", report.Last.OperationId);
        }
    }

    private async Task RunAsync()
    {
        await foreach (var report in _reports.Reader.ReadAllAsync())
        {
            try
            {
                await BotLogger.SendAuditAsync(report.Last.Guild, report.Format);
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Чат: отчёт аудита {OperationId} не доставлен ({Type})", report.Last.OperationId, ex.GetType().Name);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _reports.Writer.TryComplete();
        await _worker;
    }
}
