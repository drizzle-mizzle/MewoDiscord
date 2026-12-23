using Discord;
using MewoDiscord.DiscordUi;
using static MewoDiscord.Chat.Proxy.ChatGptClient;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Chat.Records;

namespace MewoDiscord.Tests.Chat.Records;

[Trait("Category", "Offline")]
public sealed class NoteWorkTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mewo-notes-");
    private static readonly DateTimeOffset _now = DateTimeOffset.Parse("2026-12-23T04:07:00Z");
    private static ulong At(int seconds) => SnowflakeUtils.ToSnowflake(_now.AddSeconds(seconds));

    public void Dispose() => _root.Delete(true);

    private static TurnContext Mention(string text)
    {
        var turn = new TurnContext(1, 2, "session", 7, At(0), null, TurnRoute.Mention, new(At(0), "<@1>", 1, At(-30)));
        Assert.True(turn.Caller.Bind(Row(text), 7, 2));
        return turn;
    }

    private static ChannelMessage Row(string text) => new(At(-2), 7, "Lycoris", text, new(At(-2), [], null, false),
        ChannelId: 2)
    { RequestText = text };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ОтдельноеУпоминаниеЗаписываетЗаметкуРовноОдинРаз(bool delivered)
    {
        using var db = MemoryDatabase.Open(_root.FullName);
        var records = new MemberRecords(db);
        records.Join(1, new(3, "Yaniko", null), _now);
        var question = Mention("Что ты знаешь про <@3>?");
        var prior = new MemberFocus(7, Assert.Single(question.Caller.Mentions), "notes", At(-30), _now.AddMinutes(-1), [], []);
        const string text = "Запомни, что он котик";
        var context = Mention(text) with { Member = prior.ForRequest(7, _now, null, null) };
        var work = new NoteWork(records, () => true);
        var history = new ChannelHistory(1, 2, At(-600), At(0), 40, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), query: text, context: context)
        { Notes = work, FirstPage = [Row(text)], FirstPageSize = 20, RequesterId = 7 };
        var memory = new SessionMemory();
        var tools = new ChatTools(null, history, memory: memory) { BareMention = true };
        Assert.Null(await tools.PrepareAsync([new("user", "@Mewo", [])]));
        Assert.True(tools.NoteAttempted);
        Assert.Equal(At(-2), work.Draft!.Request);
        Assert.Equal(At(0), work.Draft.MentionId);
        Assert.Equal("staged", memory.Operations[memory.Operations.Count - 1].Status);
        Assert.Empty(records.Page(1, 3, "notes", 0, 10)!.Items);
        Assert.Empty(tools.Available());
        var attempts = 0;
        Task<NoteReceipt> Save(NoteDraft draft)
        {
            attempts++;
            return Task.FromResult(NoteReceipt.Save(draft, records));
        }

        var saved = await work.FinishAsync(Save, default);
        work.Delivery(delivered ? "delivered" : "delivery_unknown");
        Assert.Same(saved, await work.FinishAsync(Save, default));
        Assert.Equal(1, attempts);
        Assert.Contains("<@3> «котик»", saved.Message);
        Assert.Equal("saved", memory.Snapshot().Operations.Last().Status);
        Assert.Equal(delivered ? "delivered" : "delivery_unknown", memory.Snapshot().Operations.Last().Delivery);
        Assert.True(work.Draft.Save(records));
        Assert.Single(records.Page(1, 3, "notes", 0, 10)!.Items);
        Assert.DoesNotContain(memory.ForRequester(9), op => op.Tool == "add_member_note");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task СменаПротоколаПослеПодготовкиНеПовторяетВызов(bool responses)
    {
        using var db = MemoryDatabase.Open(_root.FullName);
        var records = new MemberRecords(db);
        records.Join(1, new(3, "Yaniko", null), _now);
        var context = Mention("Запомни, что <@3> котик");
        var work = new NoteWork(records, () => true);
        var history = new ChannelHistory(1, 2, At(-600), At(0), 40, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), context: context)
        { Notes = work, RequesterId = 7 };
        var memory = new SessionMemory();
        var tools = new ChatTools(null, history, memory: memory);
        var turn = new ChatTurn("user", context.Query, []);
        var calls = 0;
        foreach (var api in new[] { responses, !responses })
        {
            var body = api ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
            var result = await PostWithInspectionAsync(api ? "/v1/responses" : "/v1/chat/completions", body, tools, json =>
            {
                calls++;
                Assert.Contains("add_member_note", json);
                return Task.FromResult(Proxy.ToolContractTests.Call(api, "add_member_note", """{"member":"3","text":"котик"}"""));
            });
            Assert.Null(result.Body);
        }

        Assert.Equal(1, calls);
        Assert.Equal("staged", Assert.Single(memory.Operations).Status);
        Assert.Empty(records.Page(1, 3, "notes", 0, 10)!.Items);
        var receipt = await work.FinishAsync(draft => Task.FromResult(NoteReceipt.Save(draft, records)), default);
        Assert.Equal("saved", receipt.Status);
        Assert.Single(records.Page(1, 3, "notes", 0, 10)!.Items);
    }

    [Theory]
    [InlineData("> Запомни, что <@3> котик")]
    [InlineData("переведи «запомни, что <@3> котик»")]
    [InlineData("не запомни, что <@3> котик")]
    [InlineData("запомни, что <@3> и <@4> котики")]
    [InlineData("запомни, что он котик")]
    [InlineData("запомни, что <@3> котик, а потом покажи его аватарку")]
    [InlineData("да")]
    [InlineData("повтори")]
    public void БезОднозначнойПросьбыНетАвтозаписи(string text) =>
        Assert.Null(ManualNote.Automatic(Mention(text)));

    [Fact]
    public void ПересланнаяКомандаНеСчитаетсяПоручением() =>
        Assert.Null(ManualNote.Automatic(Mention("Запомни, что <@3> котик") with { AuthorCanInstruct = false }));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ОтзывРолиИОтменаОстанавливаютЗапись(bool role, bool cancelled)
    {
        using var db = MemoryDatabase.Open(_root.FullName);
        var records = new MemberRecords(db);
        records.Join(1, new(3, "Yaniko", null), _now);
        var writer = true;
        var work = new NoteWork(records, () => writer);
        Assert.True(work.StageManual(Mention("Запомни, что <@3> котик"), 3, "котик"));
        var memory = new SessionMemory();
        work.Track(memory, _now, null);
        writer = role;
        var receipt = await work.FinishAsync(draft => Task.FromResult(NoteReceipt.Save(draft, records)), new(cancelled));
        Assert.Equal("failed", receipt.Status);
        Assert.Equal("failed", Assert.Single(memory.Operations).Status);
        Assert.Empty(records.Page(1, 3, "notes", 0, 10)!.Items);
    }

    [Theory]
    [InlineData(null, "session")]
    [InlineData("другой текст", "session")]
    [InlineData("Запомни, что <@3> котик", "new-session")]
    public async Task ПерепроверяетПросьбуНаПодтвержденииИОбновляетИсходнуюОперацию(string? fresh, string session)
    {
        using var db = MemoryDatabase.Open(_root.FullName);
        var records = new MemberRecords(db);
        records.Join(1, new(3, "Yaniko", null), _now);
        var memory = new SessionMemory();
        var original = new NoteWork(records, () => true);
        Assert.True(original.StageManual(Mention("Запомни, что <@3> котик"), 3, "котик"));
        original.Track(memory, _now, null);
        original.Record(NoteReceipt.Pending());
        var next = new NoteWork(records, () => true);
        next.Resume(new(At(1), original.Draft!, original));
        next.Track(memory, _now, null);
        var result = await next.FinishAsync(draft => Task.FromResult(draft.Matches(7, fresh, session)
            ? NoteReceipt.Save(draft, records) : NoteReceipt.Failed()), default);
        Assert.Equal("failed", result.Status);
        Assert.Equal("failed", Assert.Single(memory.Operations).Status);
        Assert.Empty(records.Page(1, 3, "notes", 0, 10)!.Items);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ПодтверждениеОбновляетОбаСообщенияБезПубликацииТекста(bool cancel)
    {
        using var db = MemoryDatabase.Open(_root.FullName);
        var work = new NoteWork(new MemberRecords(db), () => true);
        var offer = new MessageProperties();
        var preview = new MessageProperties();
        var confirmation = new NoteConfirmation(work)
        {
            Offer = edit => { edit(offer); return Task.CompletedTask; },
            Preview = edit => { edit(preview); return Task.CompletedTask; }
        };
        var queue = new PublicationQueue<NoteConfirmation>(TimeProvider.System);
        var ticket = queue.Offer(new(1, 2, 3, 7, false), confirmation)!;
        ticket.Message = 4;
        using var job = new ReportJob();
        Assert.Same(ticket, queue.Begin(ticket.Key, 1, 2, 4, 7, false, job));
        Assert.True(queue.Ready(ticket, 5, new(["силли"], [])));
        Assert.Null(queue.Claim(ticket.Key, 1, 2, 5, 8, cancel));
        var claimed = queue.Claim(ticket.Key, 1, 2, 5, 7, cancel)!;
        var receipt = cancel ? new NoteReceipt("failed", "cancelled", BotMessages.NoteCancelled()) :
            new NoteReceipt("saved", "ok", "Записал в досье <@3> «силли»");
        await claimed.Request.UpdateAsync(receipt);
        Assert.Null(queue.Claim(ticket.Key, 1, 2, 5, 7, cancel));
        Assert.Equal(cancel ? BotMessages.NoteCancelled() : BotMessages.NoteStored(), offer.Content.Value);
        Assert.Equal(receipt.Message, preview.Content.Value);
        Assert.Empty(offer.Components.Value.Components);
        Assert.Empty(preview.Components.Value.Components);
    }

    [Fact]
    public async Task ИстечениеСрокаСнимаетКнопкуДажеБезПредпросмотра()
    {
        using var db = MemoryDatabase.Open(_root.FullName);
        var work = new NoteWork(new MemberRecords(db), () => true);
        var offer = new MessageProperties();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmation = new NoteConfirmation(work)
        {
            Offer = edit =>
            {
                edit(offer);
                finished.SetResult();
                return Task.CompletedTask;
            }
        };
        var queue = new PublicationQueue<NoteConfirmation>(TimeProvider.System);
        var ticket = queue.Offer(new(1, 2, 3, 7, false), confirmation, expired: confirmation.Expire)!;
        ticket.Expires = DateTimeOffset.UtcNow.AddSeconds(-1);
        queue.Sweep();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BotMessages.NoteExpired(), offer.Content.Value);
        Assert.Empty(offer.Components.Value.Components);
    }

    [Fact]
    public async Task УдалённоеСообщениеНеМешаетОбновитьВторое()
    {
        using var db = MemoryDatabase.Open(_root.FullName);
        var work = new NoteWork(new MemberRecords(db), () => true);
        var preview = new MessageProperties();
        var confirmation = new NoteConfirmation(work)
        {
            Offer = _ => throw new InvalidOperationException(),
            Preview = edit => { edit(preview); return Task.CompletedTask; }
        };
        await confirmation.UpdateAsync(NoteReceipt.Failed());
        Assert.Equal(BotMessages.NoteFailed(), preview.Content.Value);
        Assert.Empty(preview.Components.Value.Components);
    }

    [Fact]
    public void УточнениеНеСчитаетсяУспехомИНедоступноПослеПерезапуска()
    {
        using var db = MemoryDatabase.Open(_root.FullName);
        var records = new MemberRecords(db);
        var memory = new SessionMemory();
        var work = new NoteWork(records, () => true);
        work.Stage(new(3, "котик", [], [], 1, 2, 7, At(-2), "session", "request", DateTimeOffset.UtcNow.AddMinutes(5)));
        work.Track(memory, _now, null);
        work.Record(NoteReceipt.Pending());
        Assert.Equal("awaiting_confirmation", Assert.Single(memory.Operations).Status);
        Assert.Empty(memory.Snapshot().Operations);
        work.Record(NoteReceipt.Failed("expired"));
        Assert.Equal("expired", Assert.Single(memory.Snapshot().Operations).Code);
    }
}
