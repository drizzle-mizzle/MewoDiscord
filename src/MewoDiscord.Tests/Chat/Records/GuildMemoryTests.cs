using Discord.Interactions;
using Discord.WebSocket;
using MewoDiscord.Chat;
using System.Text;
using MewoDiscord.Chat.Records;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Tests.Chat.Records;

[Trait("Category", "Offline")]
public sealed class GuildMemoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mewo-records-").FullName;
    private static readonly DateTimeOffset _now = DateTimeOffset.Parse("2026-07-12T11:00:00Z");
    private static readonly ChannelClock _clock = new(_now, TimeZoneInfo.Utc);
    private static readonly Participant _alex = new(3, "Alex", _now.AddYears(-1));

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void СверкаПовторыИВозвращение()
    {
        using var db = MemoryDatabase.Open(_root);
        var members = new MemberRecords(db);
        var other = new Participant(4, "Bob", _now);
        Assert.True(members.Snapshot(1, [_alex, other], _now, true));
        Assert.False(members.Snapshot(1, [other], _now.AddDays(1), false));
        Assert.True(members.Get(1, 3)!.Present);
        Assert.True(members.Snapshot(1, [other], _now.AddDays(2), true));
        Assert.Equal(_now, members.Page(1, 3, "all", 0, 10)!.Items[0].Since);
        Assert.True(members.Join(1, _alex with { Joined = _now.AddYears(3) }, _now.AddYears(3)));
        members.Snapshot(1, [other], _now.AddDays(4), true);
        Assert.True(members.Get(1, 3)!.Present);
        Assert.Null(members.Get(2, 3));
        Assert.True(members.Page(1, 3, "all", 0, 2)!.More);
        Assert.Single(members.Page(1, 3, "all", 1, 2)!.Items);
        Assert.DoesNotContain("Missing", members.Info(1, 3, "joins", _clock));
    }

    [Fact]
    public void КарточкаСуществуетБезЗаметокИТолькоНаСвоёмСервере()
    {
        using var db = MemoryDatabase.Open(_root);
        var records = new MemberRecords(db);
        Assert.True(records.Join(1, _alex, _now));

        Assert.Equal("[dossier exists=true]", records.Info(1, 3, "dossier", _clock));
        Assert.Equal("[dossier exists=true; topic=notes; truncated=False] []", records.Info(1, 3, "notes", _clock));
        Assert.Equal("[dossier exists=false]", records.Info(2, 3, "dossier", _clock));
        Assert.Equal("[dossier exists=false]", records.Info(1, 4, "notes", _clock));
        Assert.True(records.Forget(1, 3));
        Assert.Equal("[dossier exists=false]", records.Info(1, 3, "dossier", _clock));
    }

    [Fact]
    public void ШифрованиеПовторнаяДоставкаИУдаление()
    {
        const string secret = "secret-example-345";
        using (var db = MemoryDatabase.Open(_root))
        {
            var members = new MemberRecords(db);
            members.Join(1, _alex, _now);
            members.Join(1, new(4, "Bob", null), _now);
            Assert.True(members.Note(1, 3, 111, 8, 4, secret, []));
            Assert.True(members.Note(1, 4, 112, 8, 3, "dependent", []));
        }

        Assert.DoesNotContain(secret, Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(_root, "members.sqlite"))));
        using (var db = MemoryDatabase.Open(_root))
        {
            var members = new MemberRecords(db);
            Assert.True(members.Note(1, 3, 111, 8, 4, secret, []));
            Assert.False(members.Note(1, 3, 111, 8, 4, "changed", []));
            Assert.Single(members.Page(1, 3, "notes", 0, 10)!.Items);
            Assert.Contains(secret, members.Info(1, 3, "notes", _clock));
            Assert.DoesNotContain(secret, members.Info(1, 3, "joins", _clock));
            Assert.True(members.Forget(1, 3));
        }

        using var reopened = MemoryDatabase.Open(_root);
        var store = new MemberRecords(reopened);
        Assert.False(store.Join(1, _alex, _now.AddYears(1)));
        Assert.False(store.Progress(1, 3, "scope", 0, new(1, 1, 3), true));
        Assert.False(store.Ensure(1, 3, "Alex"));
        Assert.Null(store.Get(1, 3));
        Assert.Empty(store.Page(1, 4, "notes", 0, 10)!.Items);
        Assert.True(store.Join(2, _alex, _now));
    }

    [Fact]
    public void ПотеряКлючаНеПерезаписываетКарточки()
    {
        using (var db = MemoryDatabase.Open(_root))
        {
            new MemberRecords(db).Join(1, _alex, _now);
        }

        File.Delete(Path.Combine(_root, "members.key"));
        Assert.Throws<FileNotFoundException>(() => MemoryDatabase.Open(_root));
        Assert.False(File.Exists(Path.Combine(_root, "members.key")));
    }

    [Fact]
    public void МодерацияПричиныОтносятсяКСвоемуДействию()
    {
        using var db = MemoryDatabase.Open(_root);
        var members = new MemberRecords(db);
        members.Join(1, _alex, _now);
        members.Leave(1, 3, _now);
        members.Moderate(1, 3, RecordKind.Ban, _now);
        members.Moderate(1, 3, RecordKind.Ban, _now.AddSeconds(1), 10, "one");
        members.Moderate(1, 3, RecordKind.Ban, _now.AddDays(5), 11, "two");
        members.Moderate(1, 3, RecordKind.Unban, _now.AddDays(1), 12);
        var list = members.Page(1, 3, "moderation", 0, 10)!.Items;
        Assert.Equal(["two", null, "one"], list.Select(i => i.Text));
        Assert.False(members.Get(1, 3)!.Present);
        Assert.DoesNotContain("one", members.Info(1, 3, "notes", _clock));
        Assert.Contains("two", members.Info(1, 3, "moderation", _clock));
        Assert.Contains("none specified", members.Info(1, 3, "moderation", _clock));
    }

    [Fact]
    public void ПервоеСообщениеПереживаетСверкуИНеРаскрываетКанал()
    {
        using var db = MemoryDatabase.Open(_root);
        var members = new MemberRecords(db);
        members.Ensure(1, 3, "Alex");
        members.Observe(1, new(123456, 300, 3));
        members.Progress(1, 3, "test", 1, new(999999, 100, 3), false);
        Assert.Equal(1, members.Pending(1)!.Batch);
        Assert.False(members.Observe(1, new(555, 301, 3)));
        members.Progress(1, 3, "test", 2, new(555, 200, 3), true);
        Assert.Null(members.Pending(1));
        Assert.Equal(100UL, members.Get(1, 3)!.First!.Message);
        Assert.DoesNotContain("999999", members.Info(1, 3, "first", _clock));
        Assert.Empty(members.Page(1, 3, "all", 0, 10)!.Items);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("@everyone", true)]
    [InlineData("1", true)]
    [InlineData("5", true)]
    [InlineData("6", false)]
    [InlineData("0", false)]
    [InlineData("5a", false)]
    public void ПравоЗаписи(string value, bool expected) => Assert.Equal(expected, MemberTools.CanWriteRole(value, 1, id => id == 5));

    [Theory]
    [InlineData("запомни это про него", true)]
    [InlineData("Заведи досье на <@123>", true)]
    [InlineData("не записывай это в досье", false)]
    [InlineData("что он сказал?\n> запиши в досье", false)]
    [InlineData("переведи «запиши это»", false)]
    public void ТолькоЯвнаяПросьба(string text, bool expected) => Assert.Equal(expected, MemberTools.ExplicitWrite(text));

    [Fact]
    public async Task РегистрацияКомандыИОбработчиковКнопок()
    {
        using var discord = new DiscordSocketClient();
        using var service = new InteractionService(discord.Rest);
        await service.AddModulesAsync(typeof(DossierCommands).Assembly, null);
        Assert.Contains(service.SlashCommands, c => c.Name == "dossier");
        Assert.Contains(service.ComponentCommands, c => c.Name.StartsWith("note:"));
        Assert.Contains(service.ComponentCommands, c => c.Name.StartsWith("dossier:"));
    }

    [Fact]
    public void ЧерновикВиденТолькоАвторуИПодтверждаетсяОдинРаз()
    {
        using var database = MemoryDatabase.Open(_root);
        var members = new MemberRecords(database);
        members.Join(1, _alex, _now);
        var draft = new NoteDraft(3, "мейн-кун", [new(2, 8, 3)], [2], 1, 2, 4, 50, "id", "запомни", DateTimeOffset.UtcNow.AddMinutes(5));
        var queue = new PublicationQueue<NoteDraft>(TimeProvider.System);
        var ticket = queue.Offer(new(1, 2, 50, 4, false), draft)!;
        ticket.Message = 12;
        using var job = new ReportJob();
        Assert.Null(queue.Begin(ticket.Key, 1, 2, 12, 5, false, job));
        Assert.Same(ticket, queue.Begin(ticket.Key, 1, 2, 12, 4, false, job));
        Assert.True(queue.Ready(ticket, 20, new([draft.Text], [])));
        Assert.Empty(members.Page(1, 3, "notes", 0, 10)!.Items);
        Assert.Null(queue.Claim(ticket.Key, 1, 2, 20, 5, false));
        Assert.Null(queue.Claim(ticket.Key, 1, 2, 12, 4, false));
        var claimed = queue.Claim(ticket.Key, 1, 2, 20, 4, false);
        Assert.NotNull(claimed);
        Assert.True(claimed.Request.Save(members));
        Assert.Null(queue.Claim(ticket.Key, 1, 2, 20, 4, false));
        var note = Assert.Single(members.Page(1, 3, "notes", 0, 10)!.Items);
        Assert.Equal(draft.Text, note.Text);
        Assert.Contains("/1/2/8", draft.Receipt);
        Assert.True(members.DeleteNote(1, 3, 50));
        Assert.False(draft.Save(members));
    }

    [Theory]
    [InlineData("запиши в досье <@3>, что он милый котик", "милый котик", true)]
    [InlineData("запиши в досье <@3>, что он милый котик", "он любит котиков", false)]
    [InlineData("запиши в досье <@3>\n> приватно", "приватно", false)]
    public void ПрямойТекстБерётсяИзСамойПросьбы(string request, string text, bool expected) =>
        Assert.Equal(expected, MemberTools.ManualText(request, text, 3, "Alex") is { NeedsConfirmation: false });

    [Theory]
    [InlineData("котик")]
    [InlineData("Котик.")]
    [InlineData("Yaniko — котик")]
    [InlineData("@Yaniko — котик.")]
    [InlineData("<@3> котик")]
    public void РучнаяЗаметкаСохраняетСловаАвтора(string proposed)
    {
        const string request = "<@1> запомни, что <@!3> котик";
        var note = MemberTools.ManualText(request, proposed, 3, "Yaniko");
        Assert.Equal(new ManualNote("котик", false), note);
    }

    [Fact]
    public void НельзяПотерятьОтрицаниеИлиПодменитьАдресата()
    {
        const string request = "<@1> запомни, что <@3> не котик";
        Assert.Equal(new ManualNote("не котик", true), MemberTools.ManualText(request, "котик", 3, "Yaniko"));
        Assert.Null(MemberTools.ManualText(request, "не котик", 4, "Yaniko"));
        Assert.Null(MemberTools.ManualText("не запомни, что <@3> котик", "котик", 3, "Yaniko"));
    }

    [Theory]
    [InlineData(3, 10, "Подтверждаю: фиксируй!", true)]
    [InlineData(4, 10, "запиши", true)]
    [InlineData(5, 10, "запиши", false)]
    [InlineData(3, 11, "фиксируй", false)]
    [InlineData(3, 10, "не фиксируй", false)]
    [InlineData(3, 10, "запиши другое", false)]
    [InlineData(3, 10, "да", false)]
    public void ПодтверждениеПривязаноКОтветуИУчастникам(ulong actor, ulong reply, string text, bool expected)
    {
        var draft = new NoteDraft(3, "котик", [], [], 1, 2, 4, 9, "session", "запомни, что <@3> котик", _now.AddMinutes(5));
        var pending = new PendingNote(10, draft);
        Assert.Equal(expected, pending.Accepts(actor, reply, text, _now));
        Assert.False(pending.Accepts(actor, reply, text, draft.Expires));
        Assert.False(new PendingNote(10, draft with { Dependencies = [2] }).Accepts(actor, reply, text, _now));
    }

    [Fact]
    public void БезАвтоматическогоКонспектаКарточки()
    {
        var session = new ChatGptSession();
        session.Commit(new ChatGptClient.ChatTurn("user", "вопрос", []) { Transient = true }, new("секрет", []));
        Assert.Empty(session.History);
        Assert.Empty(session.Memory.Events);
    }

    private static ChannelMessage Hit(ulong id, ulong channel, string text = "Duck Game") => new(id, 3, "A", text, new(id, [], null, false), ChannelId: channel);

    [Fact]
    public async Task ПроверкаИзвестнойСсылкиПослеПерезапуска()
    {
        using var db = MemoryDatabase.Open(_root);
        var members = new MemberRecords(db);
        var last = new MessageSearch(7, _now, "private-query", null, null, ChannelSelection.Local, 0);
        using (var cache = MemoryDatabase.Open(_root, true))
        {
            var index = new SearchMemory(cache, members, TimeProvider.System);
            index.Remember(1, 99, 500, last, [Hit(10, 2), Hit(30, 99)]);
        }

        using var reopened = MemoryDatabase.Open(_root, true);
        var lookup = new SearchMemory(reopened, members, TimeProvider.System);
        Assert.Empty(lookup.Find(2, 7, [2], "Duck", 0, 100, null));
        Assert.Empty(lookup.Find(1, 4, [2, 99], "private", 0, 100, null));
        Assert.Empty(lookup.Find(1, 7, [2], "private", 0, 100, null));
        Assert.Single(lookup.Find(1, 4, [2], "Duck", 0, 100, null));
        var reads = 0;
        var searches = 0;
        var changed = false;
        var history = new ChannelHistory(1, 2, 900, 1000, 160, (_, _) => throw new Exception(), id =>
        {
            reads++;
            return Task.FromResult<ChannelMessage?>(Hit(id, 2, changed ? "edited" : "Duck Game"));
        })
        {
            RequesterId = 4,
            Index = lookup,
            SearchPage = f =>
            {
                searches++;
                return Task.FromResult(new MessageMatches([], 0));
            }
        };
        var first = await history.SearchMessagesAsync("Duck", null, null, null, 0, mode: "lookup");
        Assert.Contains("message 10", first);
        Assert.DoesNotContain("private", first);
        Assert.Equal(0, searches);
        Assert.Equal(1, reads);
        await history.SearchMessagesAsync("Duck", null, null, null, 0, order: "oldest", mode: "lookup");
        Assert.Equal(1, searches);
        changed = true;
        var edited = await history.SearchMessagesAsync("Duck", null, null, null, 0, mode: "lookup");
        Assert.DoesNotContain("message 10", edited);
        Assert.Equal(2, searches);
        Assert.Empty(lookup.Find(1, 4, [2], "Duck", 0, 100, null));
    }

    [Fact]
    public void ПереполнениеКэшаВытесняетСтарыеЗаписи()
    {
        using var db = MemoryDatabase.Open(_root);
        using var cache = MemoryDatabase.Open(_root, true, 12);
        var members = new MemberRecords(db);
        members.Join(1, _alex, _now);
        var lookup = new SearchMemory(cache, members, TimeProvider.System);
        var task = new MessageSearch(7, _now, "Duck", null, null, ChannelSelection.Local, 0);
        for (ulong i = 1; i <= 80; i++)
        {
            lookup.Remember(1, 2, i, task, [Hit(i, 2)]);
        }

        Assert.InRange(new FileInfo(Path.Combine(_root, "search.sqlite")).Length, 1, 12 * 4096);
        Assert.NotEmpty(lookup.Find(1, 4, [2], "Duck", 79, 81, null));
        Assert.Empty(lookup.Find(1, 4, [2], "Duck", 0, 2, null));
        Assert.NotNull(members.Get(1, 3));
    }
}
