using System.Text.Json;
using MewoDiscord.Chat;
using MewoDiscord.Chat.Audit;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Tests.Chat.Audit;

[Trait("Category", "Offline")]
public sealed class AuditTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mewo-audit-");
    private static readonly AuditEvent _denial = new(DateTimeOffset.UtcNow, "0123456789abcdef",
        123, 1, 2, 777, ChannelScope.Selected, AuditStage.AccessChecked, AuditCode.AccessDenied, 123);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => _root.Delete(true);

    private AuditEvent[] Read() => [.. _root.GetFiles("audit-*.jsonl").OrderBy(file => file.Name)
        .SelectMany(file => File.ReadAllLines(file.FullName))
        .Select(line => JsonSerializer.Deserialize<AuditEvent>(line, AuditEvent.Json)!)];

    [Fact]
    public async Task ПодтверждениеНаДискеДоПубликацииИОдинИтог()
    {
        var queue = new PublicationQueue<string>(TimeProvider.System);
        var draft = new PublicationDraft(["secret"], []);
        using var job = new ReportJob();
        var trail = new AuditTrail(_root.FullName);
        var audit = trail.Begin(123, 1, 2, 777, ChannelScope.Selected);
        var ticket = queue.Offer(new(1, 2, 123, 777, true), "secret", audit)!;
        await using (trail)
        {
            ticket.Message = 5;
            audit.Record(AuditStage.AccessChecked, AuditCode.AccessDenied);
            Assert.Null(queue.Begin(ticket.Key, 1, 2, 5, 777, false, job));
            Assert.Same(ticket, queue.Begin(ticket.Key, 1, 2, 5, 888, true, job));
            Assert.False(await audit.ApproveAsync(888, draft));
            Assert.True(queue.Ready(ticket, 6, draft));
            Assert.Null(queue.Claim(ticket.Key, 1, 2, 6, 777, false));
            Assert.False(await audit.ApproveAsync(777, draft));
            Assert.Same(ticket, queue.Claim(ticket.Key, 1, 2, 6, 888, false));
            Assert.True(await audit.ApproveAsync(888, draft));
            var approval = Assert.Single(Read(), item => item.Stage == AuditStage.ReviewApproved);
            Assert.Equal(888UL, approval.Actor);
            Assert.Equal(888UL, approval.Reviewer);
            Assert.Equal(1, approval.Parts);
            Assert.False(await audit.ApproveAsync(888, draft));
            audit.Record(AuditStage.PartDelivered, delivered: 99);
            Assert.True(audit.Finish(AuditStage.Completed));
            Assert.False(audit.Finish(AuditStage.Failed));
            queue.Close(ticket);
            Assert.Null(queue.Claim(ticket.Key, 1, 2, 6, 888, false));
        }

        var events = Read();
        Assert.All(events, item => Assert.Equal(audit.Id, item.OperationId));
        Assert.Contains(events, item => item is { Code: AuditCode.ForeignButton, Actor: 777 });
        Assert.Contains(events, item => item is { Code: AuditCode.Replay, Actor: 888 });
        Assert.Equal(1, Assert.Single(events, item => item.Stage == AuditStage.Completed).Parts);
        Assert.DoesNotContain(events, item => item.Stage == AuditStage.Failed);
        var raw = File.ReadAllText(Assert.Single(_root.GetFiles()).FullName);
        Assert.DoesNotContain("secret", raw);
        Assert.DoesNotContain(ticket.Key, raw);
    }

    [Fact]
    public async Task СбойЗаписиЗапрещаетПубликациюИНеОстанавливаетЧат()
    {
        var path = Path.Combine(_root.FullName, "file");
        File.WriteAllText(path, "");
        await using var trail = new AuditTrail(path);
        var audit = trail.Begin(123, 1, 2, 777, ChannelScope.Selected);
        audit.Reviewer = 777;
        audit.Record(AuditStage.ReviewReady);
        Assert.False(await audit.ApproveAsync(777, new(["private"], [])));
        Assert.True(audit.Finish(AuditStage.Blocked, AuditCode.AuditUnavailable));
        Assert.True(trail.Begin(124, 1, 2, 777, ChannelScope.Current).Finish(AuditStage.Completed));
    }

    [Fact]
    public async Task РотацияУчитываетОбъёмИДатыИНеТрогаетДругиеФайлы()
    {
        var clock = new Clock();
        var errors = 0;
        var other = Path.Combine(_root.FullName, "other.jsonl");
        File.WriteAllText(other, "keep");
        await using var sink = new FileAuditSink(_root.FullName, () => errors++, segmentBytes: 512, segments: 2, clock: clock);
        for (var i = 0; i < 10; i++)
        {
            Assert.True(await sink.ConfirmAsync(_denial with { Count = i }));
        }

        Assert.Equal(2, _root.GetFiles("audit-*").Length);
        Assert.All(_root.GetFiles("audit-*"), file => Assert.InRange(file.Length, 1, 512));
        Assert.Equal(9, Read()[^1].Count);
        clock.Now = clock.Now.AddDays(14);
        Assert.True(await sink.ConfirmAsync(_denial));
        Assert.Single(Read());
        Assert.Equal(0, errors);
        Assert.Equal("keep", File.ReadAllText(other));
    }

    [Fact]
    public async Task ИстечениеПредпросмотраЗакрываетОперациюОднократно()
    {
        var clock = new Clock();
        var queue = new PublicationQueue<string>(clock);
        await using (var trail = new AuditTrail(_root.FullName))
        {
            var audit = trail.Begin(123, 1, 2, 777, ChannelScope.Selected);
            queue.Offer(new(1, 2, 123, 777, false), "secret", audit,
                () => audit.Finish(AuditStage.Expired, AuditCode.Expired));
            clock.Now = clock.Now.AddMinutes(6);
            queue.Sweep();
            queue.Sweep();
        }

        Assert.Single(Read(), item => item.Stage == AuditStage.Expired);
    }

    [Fact]
    public void ЕдиничныйОтказИИстечениеТихиеПовторныеОтказыСчитаютсяПоАвтору()
    {
        var policy = new AuditPolicy();
        Assert.Null(policy.Warning(_denial));
        Assert.Null(policy.Warning(_denial with { Stage = AuditStage.Expired, Code = AuditCode.Expired }));
        Assert.Null(policy.Warning(_denial with { Stage = AuditStage.ReviewOffered }));
        Assert.Null(policy.Warning(_denial with { Requester = 888 }));
        Assert.Null(policy.Warning(_denial));
        var later = _denial with { At = _denial.At.AddMinutes(5) };
        Assert.Null(policy.Warning(later));
        Assert.Null(policy.Warning(later));
        Assert.Equal(FailureKind.AccessDenied, policy.Warning(later)?.Kind);
        Assert.Null(policy.Warning(later));
        Assert.Equal(FailureKind.ForeignButton, policy.Warning(later with { Code = AuditCode.ForeignButton })?.Kind);
        Assert.Equal(FailureKind.AccessCheck, policy.Warning(later with { Code = AuditCode.AudienceChanged })?.Kind);
        Assert.Equal(FailureKind.Publication, policy.Warning(later with { Stage = AuditStage.PartialDelivery })?.Kind);
        var violation = later with { Stage = AuditStage.ToolFinished, Code = AuditCode.ScopeViolation };
        Assert.Null(policy.Warning(violation));
        Assert.Null(policy.Warning(violation));
        Assert.Equal(FailureKind.ScopeViolation, policy.Warning(violation)?.Kind);
    }

    [Fact]
    public void ВОбщейВеткеНетУчастниковИсточниковИСчётчиков()
    {
        var report = new AuditReport(_denial with { Reviewer = 888, Source = 999, Stage = AuditStage.Completed, Code = AuditCode.Ok },
            2, 4567, 1, false, true, true, true);
        var shared = report.Format(false);
        Assert.DoesNotContain("<@", shared);
        Assert.DoesNotContain("4567,", shared);
        Assert.DoesNotContain("999", shared);
        var restricted = report.Format(true);
        Assert.Contains("<@777>", restricted);
        Assert.Contains("<@888>", restricted);
        Assert.Contains("подтверждена", restricted);
        Assert.DoesNotContain("999", restricted);
    }

    private static ChannelHistory History(ulong user, OperationContext? audit = null, bool allowed = true) =>
        new(1, 2, 1, 1000, 160, (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException())
        {
            RequesterId = user,
            Audit = audit,
            CheckLocalAccess = () => allowed,
            SearchPage = _ => Task.FromResult(new MessageMatches([], 0, true))
        };

    [Fact]
    public async Task ЖурналМоделиСкрываетЧужойПредпросмотрИНеВосстанавливаетКнопкиПослеРестарта()
    {
        var memory = new SessionMemory();
        await using var trail = new AuditTrail(_root.FullName);
        var audit = trail.Begin(123, 1, 2, 777, ChannelScope.Selected);
        audit.Reviewer = 888;
        audit.Record(AuditStage.SearchPage, count: 3);
        audit.Record(AuditStage.ReviewReady);
        audit.TrackReview(memory, AuditStage.ReviewReady, AuditCode.Ok);
        Assert.Empty(memory.Snapshot().Operations);
        Assert.Null(Assert.Single(memory.ForRequester(888)).Owner);
        audit.Finish(AuditStage.Cancelled, AuditCode.Cancelled);
        audit.TrackReview(memory, AuditStage.Cancelled, AuditCode.Cancelled);
        Assert.Equal("cancelled", Assert.Single(memory.Snapshot().Operations).Code);
        var tools = new ChatTools(null, History(888), memory: memory);
        var result = (await tools.ExecuteAsync("get_operation_status", "{}")).Text;
        Assert.Contains(audit.Id, result);
        Assert.Contains("cancelled", result);
        Assert.DoesNotContain("owner", result, StringComparison.OrdinalIgnoreCase);
        foreach (var history in new[] { History(777), History(888, allowed: false), null })
        {
            tools = new ChatTools(null, history, memory: memory);
            Assert.Contains("operation_not_found", (await tools.ExecuteAsync("get_operation_status", "{}")).Text);
            Assert.DoesNotContain(audit.Id, (await tools.ExecuteAsync("get_recent_operations", "{}")).Text);
        }
    }

    [Fact]
    public async Task ПоискОставляетТипизированныйРезультатБезТекстаИАргументов()
    {
        var memory = new SessionMemory();
        await using (var trail = new AuditTrail(_root.FullName))
        {
            var audit = trail.Begin(123, 1, 2, 777, ChannelScope.Current);
            using var job = new ReportJob { Audit = audit };
            var tools = new ChatTools(null, History(777, audit), job: job, memory: memory);
            await tools.ExecuteAsync("search_messages", """{"query":"secret","author":"self"}""");
            audit.Record(AuditStage.ToolStarted, tool: "secret");
            audit.Finish(AuditStage.Completed);
        }

        var events = Read();
        Assert.Contains(events, item => item.AuthorFilter == true);
        Assert.Contains(events, item => item is { Stage: AuditStage.ToolFinished, Tool: "search_messages", Code: AuditCode.Indexing });
        Assert.Equal("indexing", Assert.Single(memory.Operations).Code);
        Assert.DoesNotContain("secret", File.ReadAllText(Assert.Single(_root.GetFiles()).FullName));
    }
}
