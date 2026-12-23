using System.Text.Json;
using System.Text.Json.Serialization;
using MewoDiscord.Chat.History;

namespace MewoDiscord.Chat.Audit;

internal enum AuditStage
{
    SearchCompleted, Request, ScopeResolved, AccessChecked, AccessRechecked, ToolStarted, ToolFinished, SearchPage,
    HistoryRead, SummaryStarted, SummaryCompleted, Attachment, ModelRequest, ReviewOffered,
    ReviewOpened, ReviewReady, ReviewApproved, ButtonRejected, PublicationStarted, PartDelivered,
    Completed, Blocked, Failed, Cancelled, Expired, PartialDelivery, DeliveryUnknown, NoteClarification, NoteConfirmed, NoteCompleted
}

internal enum AuditCode
{
    Ok, Direct, PreviewRequired, AccessDenied, VerifyFailed, ScopeViolation, AccessChanged, AudienceChanged,
    SessionChanged, ForeignButton, Replay, InvalidButton, Busy, Timeout, AuditUnavailable, Cancelled,
    Failed, ReadFailed, DigestFailed, ModelUnavailable, DeliveryFailed, SizeLimit, Unavailable, InvalidArguments,
    Empty, Indexing, PartialCoverage, SourceUnavailable, HistoryExhausted, Limit, NoMatch, Match, NoFrames,
    ProxyConnection, ProxyTimeout, Unauthorized, ProcessingFailed, ChannelUnavailable, ToolFailed,
    IntentDisabled, ProbeFailed, Disconnected, Incomplete, UnknownRole, AccessUnavailable, DeliveryUnknown, PartialDelivery, Expired, Staged, AwaitingConfirmation, Saved, NotAttempted
}

internal sealed record AuditEvent(DateTimeOffset At, string OperationId, ulong Request, ulong Guild, ulong Destination,
    ulong Requester, ChannelScope Scope, AuditStage Stage, AuditCode Code, long ElapsedMs,
    ulong? Reviewer = null, ulong? Actor = null, string? Tool = null, int? Count = null, long? Bytes = null,
    ulong? Source = null, ulong? Delivered = null, bool? Continued = null, bool? AuthorFilter = null,
    bool? DateFilter = null, int? Parts = null, int? Images = null, bool? Oldest = null, bool? More = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    internal static string Name(AuditCode code) => JsonNamingPolicy.SnakeCaseLower.ConvertName(code.ToString());
}
