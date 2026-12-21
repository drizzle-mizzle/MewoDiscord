using System.Text;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.Memory;

[Trait("Category", "Offline")]
public class SessionMemoryTests
{
    private static readonly DateTimeOffset _time = DateTimeOffset.UnixEpoch;
    private static readonly ChannelClock _clock = new(_time, TimeZoneInfo.Utc);

    private static void Add(ChatGptSession session, int number, string? question = null, ulong[]? channels = null)
    {
        var trace = new TurnTrace(_time.AddMinutes(number), "conversation", [(ulong)number], channels ?? []);
        session.Commit(new("user", question ?? $"вопрос-{number}", [], Trace: trace),
            new($"ответ-{number}", []), (ulong)(number + 100));
    }

    [Fact]
    public void КонспектСохраняетАвторствоИИсточникиОставляетНедавниеХодыИПоправки()
    {
        var session = new ChatGptSession();
        Add(session, 1, "[Eva] Поправка, это было в мае");
        Add(session, 2, "[Eva] Как называется трек?");
        Add(session, 3, "секрет", [44]);
        for (var i = 4; i <= 11; i++)
        {
            Add(session, i);
        }

        Assert.Null(MemoryCompactor.Plan(session, _clock));
        Add(session, 12);
        var batch = Assert.IsType<CompactionBatch>(MemoryCompactor.Plan(session, _clock));
        Assert.Equal(6, batch.Events.Length);
        Assert.Contains("1970-01-01 00:02", batch.Input);
        Assert.Contains("[Eva]", batch.Input);
        Assert.DoesNotContain("секрет", batch.Input);
        Assert.DoesNotContain("Поправка", batch.Input);
        Assert.DoesNotContain("вопрос-10", batch.Input);
        var recent = session.History.TakeLast(6).ToArray();
        Assert.True(MemoryCompactor.Apply(session, batch, """{"Summary":"Eva просила узнать трек","Open":true}"""));
        Assert.Equal(recent, session.History.TakeLast(6));
        Assert.Equal(24, session.TotalTurns);
        Assert.Equal(12, session.History.Count);
        Assert.Contains(session.History, turn => turn.Text == "секрет");
        var episode = Assert.Single(session.Memory.Events, item => item.Kind == "episode");
        Assert.True(episode.Pinned);
        Assert.Empty(episode.Channels);
        Assert.Equal(batch.Events.SelectMany(e => e.Sources).Order(), episode.Sources.Order());
        Assert.DoesNotContain(3UL, episode.Sources);
        Assert.Equal(episode, Assert.Single(session.Memory.Search("ТРЕК", _ => true)));
        Assert.Equal(episode, Assert.Single(session.Memory.Search("102", _ => true)));
        Assert.False(MemoryCompactor.Apply(session, batch, """{"Summary":"повтор","Open":false}"""));
    }

    [Fact]
    public void СбросИОшибкиМоделиНеЗаменяютИсходнуюИсторию()
    {
        var session = new ChatGptSession();
        for (var i = 1; i <= 12; i++)
        {
            Add(session, i);
        }

        session.Memory.Record(_time, "test", "success", "ok");
        var batch = Assert.IsType<CompactionBatch>(MemoryCompactor.Plan(session, _clock));
        foreach (var raw in new[] { "текст", "null", "{}", """{"Summary":"abc"}""",
            """{"Summary":" ","Open":false}""", "{\"Summary\":\"" + new string('я', 1800) + "\",\"Open\":false}" })
        {
            Assert.False(MemoryCompactor.Apply(session, batch, raw));
            Assert.Equal(24, session.History.Count);
            Assert.Equal(12, session.Memory.Events.Count);
        }

        session.Reset();
        for (var i = 1; i <= 12; i++)
        {
            Add(session, i);
        }

        Assert.False(MemoryCompactor.Apply(session, batch, """{"Summary":"старая сессия","Open":false}"""));
        Assert.Empty(session.Memory.Operations);
        Assert.Equal(24, session.History.Count);
    }

    [Fact]
    public void ПереполненныйАрхивНеСжимаетПовторноКонспектыИПропускаетНедоступныеИсточники()
    {
        var session = new ChatGptSession();
        ulong[] sources = [.. Enumerable.Range(1, SessionMemory.MaxSources).Select(id => (ulong)id)];
        session.Memory.Restore(new(2,
            [new(1, _time, "episode", "старый конспект", sources, []),
             new(2, _time, "images", "коллаж", sources, [])], []));
        for (var i = 3; i <= 54; i++)
        {
            Add(session, i, channels: i <= 10 ? [44] : []);
        }

        Assert.True(session.History.Count < 54 * 2);
        var batch = Assert.IsType<CompactionBatch>(MemoryCompactor.Plan(session, _clock, channels => channels.Length == 0));
        Assert.Equal(6, batch.Events.Length);
        Assert.All(batch.Events, item => Assert.Empty(item.Channels));
        Assert.DoesNotContain("старый конспект", batch.Input);
        Assert.DoesNotContain("коллаж", batch.Input);
        Assert.True(MemoryCompactor.Apply(session, batch, """{"summary":"новый конспект","open":false}"""));
        Assert.Equal(2, session.Memory.Events.Count(item => item.Kind == "episode"));
        Assert.Contains(session.Memory.Events, item => item.Text == "коллаж");
    }

    [Fact]
    public void ПриБольшихОтветахБюджетБайтСрабатываетРаньшеЛимитаХодов()
    {
        var session = new ChatGptSession();
        for (var i = 1; i <= 6; i++)
        {
            Add(session, i, new string('я', 15000));
        }

        var batch = Assert.IsType<CompactionBatch>(MemoryCompactor.Plan(session, _clock));
        Assert.InRange(Encoding.UTF8.GetByteCount(batch.Input), 1, 24 * 1024);
        Add(session, 7, new string('я', 30000));
        Assert.True(session.TextBytes < ChatInputBudget.TextLimit * 9 / 10);
        Assert.Equal(7, session.Memory.Events.Count);
        Assert.True(session.History.Count < 14);
        Assert.Contains(1UL, session.Memory.Events[0].Sources);
        Assert.All(session.Memory.Events, item =>
            Assert.InRange(Encoding.UTF8.GetByteCount(item.Text), 1, SessionMemory.EventBytes));
    }

    [Fact]
    public void СтароеВидеоСохраняетРезультатБезКадровИПолнойРасшифровки()
    {
        var session = new ChatGptSession();
        var tools = new ChatTools(null, null, _time);
        var full = "[video: 1, cat.mp4]\n[music match 1–8: A – B]\n[transcript] " + new string('я', 10000);
        var turn = tools.Remember(new("user", full, ["data:image/jpeg;base64,abc"]), 10, "что за песня?",
            new(AuthorName: "Eva"), false);
        session.Commit(turn, new("похоже на A – B", []), 11);
        Assert.Contains("transcript", session.History[0].Text);
        var item = Assert.Single(session.Memory.Events);
        Assert.Contains("Eva", item.Text);
        Assert.Contains("что за песня?", item.Text);
        Assert.Contains("music match", item.Text);
        Assert.DoesNotContain("transcript", item.Text);
        Assert.Equal([11UL, 10UL], item.Sources);
        for (var i = 1; i <= 3; i++)
        {
            Add(session, i);
        }

        Assert.Empty(session.History[0].ImageDataUrls);
        Assert.DoesNotContain("transcript", session.History[0].Text);
        Assert.Contains("music match", session.History[0].Text);
        Assert.Null(session.History[0].Trace!.Brief);
    }

    [Fact]
    public void ПамятьИЖурналОграниченыВременныеСсылкиИBase64НеАрхивируются()
    {
        var session = new ChatGptSession();
        Add(session, 1, "Запомни название диска");
        for (var i = 2; i <= 100; i++)
        {
            session.Memory.Record(_time, "read_messages", "success", "ok");
            Add(session, i, "data:image/jpeg;base64,secret https://cdn.discordapp.com/image.png?token=secret");
        }

        var saved = session.Memory.Snapshot();
        Assert.Equal(SessionMemory.EventLimit, saved.Events.Length);
        Assert.Equal(SessionMemory.OperationLimit, saved.Operations.Length);
        Assert.DoesNotContain(saved.Events, item => item.Text.Contains("secret", StringComparison.Ordinal));
        Assert.True(saved.Events[0].Pinned);
        Assert.InRange(session.History.Count, 6, MaxHistoryTurns);
        var memory = new SessionMemory();
        memory.Restore(saved);
        Assert.True(memory.Record(_time, "test", "success", "ok").Id > saved.Sequence);
        Assert.Equal(SessionMemory.OperationLimit, memory.Operations.Count);
    }
}
