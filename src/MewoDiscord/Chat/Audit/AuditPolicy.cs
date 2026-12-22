using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Audit;

internal sealed class AuditPolicy
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(ulong, ulong, AuditCode), (DateTimeOffset Start, int Count)> _attempts = [];

    internal (FailureKind Kind, string Reason, int Count)? Warning(AuditEvent item)
    {
        if (item.Stage is AuditStage.PartialDelivery or AuditStage.DeliveryUnknown)
        {
            return (FailureKind.Publication, "Проверь доставку. Последняя часть могла быть отправлена", 1);
        }

        if (item.Code == AuditCode.ForeignButton)
        {
            return (FailureKind.ForeignButton, "Попытка воспользоваться чужой кнопкой", 1);
        }

        if (item.Code is AuditCode.AccessChanged or AuditCode.AudienceChanged or AuditCode.VerifyFailed)
        {
            return (FailureKind.AccessCheck, "Доступ изменился или его не удалось проверить", 1);
        }

        if (item.Code != AuditCode.ScopeViolation && !(item.Stage == AuditStage.AccessChecked && item.Code == AuditCode.AccessDenied))
        {
            return null;
        }

        lock (_gate)
        {
            var key = (item.Guild, item.Actor ?? item.Requester, item.Code);
            if (!_attempts.TryGetValue(key, out var window) || item.At - window.Start >= TimeSpan.FromMinutes(5))
            {
                if (_attempts.Count >= 512)
                {
                    _attempts.Remove(_attempts.MinBy(p => p.Value.Start).Key);
                }

                window = (item.At, 0);
            }

            _attempts[key] = (window.Start, ++window.Count);
            if (window.Count < 3)
            {
                return null;
            }

            _attempts.Remove(key);
            return item.Code == AuditCode.ScopeViolation
                ? (FailureKind.ScopeViolation, "Повторные попытки инструмента выйти за границы запроса", window.Count)
                : (FailureKind.AccessDenied, "Повторные отказы одному пользователю за пять минут", window.Count);
        }
    }
}
