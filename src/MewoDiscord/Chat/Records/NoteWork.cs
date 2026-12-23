using MewoDiscord.Chat.Memory;
using MewoDiscord.DiscordUi;

namespace MewoDiscord.Chat.Records;

internal sealed record NoteReceipt(string Status, string Code, string? Message)
{
    internal static NoteReceipt Failed(string code = "verification_failed") => new("failed", code, BotMessages.NoteFailed());
    internal static NoteReceipt Pending(string? message = null) => new("awaiting_confirmation", "confirmation_required", message);
    internal static NoteReceipt Save(NoteDraft draft, MemberRecords store) =>
        draft.Save(store) ? new("saved", "ok", draft.Receipt) : Failed("write_failed");
}

internal sealed class NoteWork(MemberRecords store, Func<bool> writer)
{
    private Task<NoteReceipt>? _finish;
    private readonly Lock _sync = new();
    private SessionMemory? _memory;
    private long _operation;
    internal NoteDraft? Draft { get; private set; }

    internal bool WriterAllowed => writer();

    internal bool StageManual(History.TurnContext turn, ulong user, string text)
    {
        if (Draft != null || !WriterAllowed || ManualNote.Automatic(turn) != (user, text) ||
            store.Get(turn.Guild, user) == null || store.Blocked(turn.Guild, user))
        {
            return false;
        }

        Stage(new(user, text, [], [], turn.Guild, turn.Channel, turn.Actor, turn.Caller.Id, turn.Session,
            turn.Caller.Original, DateTimeOffset.UtcNow.AddMinutes(5))
        { MentionId = turn.Caller.MentionId });
        return true;
    }

    internal void Stage(NoteDraft draft)
    {
        if (Draft != null)
        {
            throw new InvalidOperationException();
        }

        Draft = draft;
    }

    internal void Resume(PendingNote pending)
    {
        Stage(pending.Original);
        _memory = pending.Work?._memory;
        _operation = pending.Work?._operation ?? 0;
    }

    internal void Track(SessionMemory memory, DateTimeOffset at, string? operation)
    {
        if (_memory == null && Draft != null)
        {
            _memory = memory;
            _operation = memory.Record(at, "add_member_note", "staged", "staged", owner: Draft.Actor, operationId: operation).Id;
        }
    }

    internal void Record(NoteReceipt receipt) => _memory?.Update(_operation, receipt.Status, receipt.Code);
    internal void Delivery(string status) => _memory?.Update(_operation, delivery: status);

    // Один ход владеет черновиком до передачи кнопке. Повтор API не начинает новую запись.
    internal Task<NoteReceipt> FinishAsync(Func<NoteDraft, Task<NoteReceipt>> commit, CancellationToken token)
    {
        lock (_sync)
        {
            return _finish ??= CommitAsync(commit, token);
        }
    }

    private async Task<NoteReceipt> CommitAsync(Func<NoteDraft, Task<NoteReceipt>> commit, CancellationToken token)
    {
        NoteReceipt receipt;
        try
        {
            receipt = Draft == null || !WriterAllowed || token.IsCancellationRequested || Draft.Expires <= DateTimeOffset.UtcNow
                ? NoteReceipt.Failed("cancelled") : await commit(Draft);
        }
        catch (Exception ex)
        {
            Infrastructure.BotLogger.Warning("Чат: запись заметки прервана ({Type})", ex.GetType().Name);
            receipt = NoteReceipt.Failed("write_failed");
        }

        Record(receipt);
        return receipt;
    }
}
