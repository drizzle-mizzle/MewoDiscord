using System.Diagnostics;
using MewoDiscord.Chat.History;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Audit;

internal sealed class AuditTrail : IAsyncDisposable
{
    internal static AuditTrail? Current { get; set; }
    private readonly FileAuditSink _file;
    private readonly DiscordAuditSink _discord = new();
    private readonly AuditPolicy _policy = new();
    private readonly FailureGate _storage = new();

    internal AuditTrail(string directory) => _file = new(directory, StorageFailure);

    private void StorageFailure()
    {
        if (_storage.TrySend(FailureKind.Audit, DateTime.UtcNow))
        {
            BotLogger.ReportFailure(FailureKind.Audit, "Аудит недоступен. Публикация из закрытого предпросмотра заблокирована до успешной записи.");
        }
    }

    internal OperationContext Begin(ulong request, ulong guild, ulong destination, ulong requester, ChannelScope scope,
        bool continued = false)
    {
        var context = new OperationContext(this, request, guild, destination, requester, scope);
        context.Record(AuditStage.Request);
        context.Record(AuditStage.ScopeResolved, continued: continued);
        return context;
    }

    internal void Record(AuditEvent item)
    {
        _file.Record(item);
        if (_policy.Warning(item) is { } warning)
        {
            BotLogger.ReportFailure(warning.Kind, "Аудит {Id} · {Reason} · событий {Count}",
                item.OperationId, warning.Reason, warning.Count);
        }
    }

    internal Task<bool> ConfirmAsync(AuditEvent item) => _file.ConfirmAsync(item);

    internal void Report(AuditReport report) => _discord.Enqueue(report);

    public async ValueTask DisposeAsync()
    {
        await _file.DisposeAsync();
        await _discord.DisposeAsync();
    }
}

internal sealed class OperationContext(AuditTrail trail, ulong request, ulong guild, ulong destination, ulong requester, ChannelScope scope)
{
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    private readonly Lock _gate = new();
    private int _searches;
    private int _hits;
    private int _windows;
    private int _parts;
    private int _images;
    private bool _summary;
    private bool _approval;
    private bool _approved;
    private bool _ended;
    private bool _denied;

    internal string Id { get; } = Guid.NewGuid().ToString("N")[..16];
    internal ulong? Reviewer { get; set; }
    internal bool IsCrossChannel => scope != ChannelScope.Current;
    internal bool Pending { get; set; }
    internal bool Read { get; private set; }
    internal bool Shown { get; private set; }
    internal int Sent => _parts;
    internal int Searches => _searches;
    internal int Windows => _windows;

    internal void TrackReview(Memory.SessionMemory memory, AuditStage stage, AuditCode code)
    {
        lock (_gate)
        {
            if (_ended && stage == AuditStage.ReviewReady)
            {
                return;
            }

            var success = stage == AuditStage.Completed;
            var state = success ? "success" : stage == AuditStage.ReviewReady ? "pending" :
                stage == AuditStage.PartialDelivery ? "partial" : "blocked";
            memory.Record(DateTimeOffset.UtcNow, "channel_review", state, code == AuditCode.Ok
                    ? System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(stage.ToString()) : AuditEvent.Name(code),
                stage is AuditStage.Blocked or AuditStage.Expired or AuditStage.Failed,
                readAnyMessages: Read, owner: Reviewer ?? requester, scope: scope.ToString().ToLowerInvariant(),
                previewShown: Shown, published: stage == AuditStage.DeliveryUnknown ? null : Sent > 0,
                operationId: Id, searches: Searches, windows: Windows);
        }
    }

    private AuditEvent Event(AuditStage stage, AuditCode code) =>
        new(DateTimeOffset.UtcNow, Id, request, guild, destination, requester, scope, stage, code, _timer.ElapsedMilliseconds, Reviewer);

    internal void Record(AuditStage stage, AuditCode code = AuditCode.Ok, string? tool = null, int? count = null,
        long? bytes = null, ulong? source = null, ulong? actor = null, ulong? delivered = null, bool? continued = null,
        bool? author = null, bool? dates = null, int? images = null, bool? oldest = null, bool? more = null)
    {
        lock (_gate)
        {
            if (_ended && stage != AuditStage.ButtonRejected)
            {
                return;
            }

            var item = Event(stage, code) with
            {
                Tool = tool != null && Proxy.ChatGptClient.ToolNames.Contains(tool) ? tool : null,
                Count = count,
                Bytes = bytes,
                Source = source,
                Actor = actor,
                Delivered = delivered,
                Continued = continued,
                AuthorFilter = author,
                DateFilter = dates,
                Oldest = oldest,
                More = more,
                Images = images
            };
            trail.Record(item);
            _denied |= stage == AuditStage.AccessChecked && code == AuditCode.AccessDenied;
            _summary |= stage == AuditStage.SummaryStarted;
            Shown |= stage == AuditStage.ReviewReady;
            Read |= (stage is AuditStage.HistoryRead or AuditStage.SearchPage or AuditStage.SummaryCompleted) && count > 0;
            if (stage == AuditStage.SearchPage)
            {
                _searches++;
                _hits += count ?? 0;
            }

            if (stage == AuditStage.ToolFinished && tool == "read_around" && code == AuditCode.Ok)
            {
                _windows++;
            }

            if (stage == AuditStage.PartDelivered)
            {
                _parts++;
                _images += images ?? 0;
            }
        }
    }

    internal async Task<bool> ApproveAsync(ulong reviewer, PublicationDraft draft)
    {
        lock (_gate)
        {
            if (_ended || _approval || !Shown || Reviewer != reviewer || reviewer == 0)
            {
                return false;
            }

            _approval = true;
        }

        var stored = await trail.ConfirmAsync(Event(AuditStage.ReviewApproved, AuditCode.Ok) with
        {
            Actor = reviewer,
            Parts = draft.Count,
            Images = draft.Images.Length,
            Bytes = draft.Images.Sum(file => (long)file.Content.Length)
        });
        lock (_gate)
        {
            _approved = stored;
            return stored && !_ended;
        }
    }

    internal bool Finish(AuditStage stage, AuditCode code = AuditCode.Ok)
    {
        lock (_gate)
        {
            if (_ended)
            {
                return false;
            }

            _ended = true;
            var item = Event(stage, code) with { Parts = _parts, Images = _images };
            trail.Record(item);
            if (IsCrossChannel && (stage != AuditStage.Expired || _denied))
            {
                trail.Report(new(item, _searches, _hits, _windows, _summary, _denied, Shown, _approved));
            }

            return true;
        }
    }
}
