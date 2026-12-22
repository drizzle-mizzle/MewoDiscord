using MewoDiscord.Chat.Audit;
using System.Text;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Chat;

internal sealed record PublicationDraft(string[] Parts, ChatGptClient.GeneratedImage[] Images)
{
    internal const int MaxBytes = 10 * 1024 * 1024;

    internal bool Fits(ulong limit) => Parts.Length + Images.Length > 0 && Images.Length <= 10 &&
        Images.All(image => (ulong)image.Content.Length <= limit) &&
        Images.Sum(image => (long)image.Content.Length) + Parts.Sum(part => Encoding.UTF8.GetByteCount(part)) <= MaxBytes;

    internal int Count => Parts.Length + (Images.Length == 0 ? 0 : 1);
}

internal sealed record PublicationId(ulong Guild, ulong Channel, ulong Request, ulong Owner, bool AdminOnly);

internal sealed class PublicationQueue<T>(TimeProvider time) where T : class
{
    internal sealed class Ticket(PublicationId id, T request, DateTimeOffset expires)
    {
        internal string Key { get; } = Guid.NewGuid().ToString("N");
        internal PublicationId Id => id;
        internal T Request => request;
        internal DateTimeOffset Expires { get; set; } = expires;
        internal ulong Message { get; set; }
        internal ulong Reviewer { get; set; }
        internal ReportJob? Active { get; set; }
        internal PublicationDraft? Draft { get; set; }
        internal ReportChannels? Access { get; set; }
        internal bool Sending { get; set; }
        internal OperationContext? Audit { get; init; }
        internal Action? OnExpired { get; init; }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Ticket> _requests = [];

    private readonly Dictionary<string, OperationContext> _closed = [];

    internal Ticket? Offer(PublicationId id, T request, OperationContext? audit = null, Action? expired = null)
    {
        lock (_gate)
        {
            Sweep();
            if (_requests.Count >= 32 || _requests.Values.Any(item => item.Id.Request == id.Request))
            {
                return null;
            }

            var ticket = new Ticket(id, request, time.GetUtcNow().AddMinutes(5)) { Audit = audit, OnExpired = expired };
            _requests.Add(ticket.Key, ticket);
            return ticket;
        }
    }

    internal Ticket? Begin(string key, ulong guild, ulong channel, ulong message, ulong user, bool admin, ReportJob job)
    {
        lock (_gate)
        {
            Sweep();
            if (!_requests.TryGetValue(key, out var item) || item.Id.Guild != guild || item.Id.Channel != channel ||
                item.Message != message || item.Reviewer != 0 || !admin && (item.Id.AdminOnly || user != item.Id.Owner) ||
                _requests.Values.Any(other => other.Reviewer == user) ||
                _requests.Values.Count(other => other.Reviewer != 0) >= 2)
            {
                Reject(key, item, user, !admin && item != null && user != item.Id.Owner ? AuditCode.ForeignButton :
                    item?.Reviewer > 0 ? AuditCode.Replay : AuditCode.Busy);
                return null;
            }

            item.Audit?.Reviewer = user;

            item.Reviewer = user;
            item.Active = job;
            item.Expires = time.GetUtcNow().AddMinutes(ReportJob.TimeoutMinutes + 1);
            return item;
        }
    }

    internal bool Ready(Ticket item, ulong buttonMessage, PublicationDraft draft)
    {
        lock (_gate)
        {
            if (!_requests.ContainsKey(item.Key) || item.Active == null || item.Active.Token.IsCancellationRequested ||
                !draft.Fits(PublicationDraft.MaxBytes) || item.Expires <= time.GetUtcNow())
            {
                return false;
            }

            item.Audit?.Record(AuditStage.ReviewReady, count: draft.Count, images: draft.Images.Length);
            item.Draft = draft;
            item.Active = null;
            item.Message = buttonMessage;
            item.Expires = time.GetUtcNow().AddMinutes(5);
            return true;
        }
    }

    internal Ticket? Claim(string key, ulong guild, ulong channel, ulong message, ulong user, bool cancel)
    {
        lock (_gate)
        {
            Sweep();
            if (!_requests.TryGetValue(key, out var item) || item.Id.Guild != guild || item.Id.Channel != channel ||
                item.Message != message || item.Reviewer != user || item.Sending || user == 0 ||
                !cancel && item.Draft == null)
            {
                Reject(key, item, user, item != null && item.Reviewer != user ? AuditCode.ForeignButton : AuditCode.Replay);
                return null;
            }

            if (cancel)
            {
                Close(item);
                item.Active?.Cancel();
            }
            else
            {
                item.Sending = true;
            }

            return item;
        }
    }

    private void Reject(string key, Ticket? item, ulong actor, AuditCode code)
    {
        var audit = item?.Audit ?? _closed.GetValueOrDefault(key);
        audit?.Record(AuditStage.ButtonRejected, item == null ? AuditCode.Replay : code, actor: actor);
    }

    internal void Close(Ticket item)
    {
        lock (_gate)
        {
            if (_requests.Remove(item.Key) && item.Audit != null)
            {
                if (_closed.Count >= 64)
                {
                    _closed.Remove(_closed.Keys.First());
                }

                _closed[item.Key] = item.Audit;
            }
        }
    }

    internal void Sweep()
    {
        lock (_gate)
        {
            foreach (var item in _requests.Values.Where(i => !i.Sending && i.Expires <= time.GetUtcNow()).ToArray())
            {
                Close(item);
                item.OnExpired?.Invoke();
                item.Active?.Cancel();
            }
        }
    }
}
