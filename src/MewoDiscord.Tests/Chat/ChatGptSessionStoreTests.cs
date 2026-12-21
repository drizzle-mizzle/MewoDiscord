using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Tests.Chat;

/// <summary>
/// Тесты БД сессий ChatGPT: каждый тест работает во временном каталоге состояния.
/// Коллекция "state-directory" сериализует классы, переставляющие общий AppConfig.StateDirectory.
/// </summary>
[Collection("state-directory")]
[Trait("Category", "Offline")]
public class ChatGptSessionStoreTests : IDisposable
{
    private static readonly byte[] _pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly string _stateDirectory;

    public ChatGptSessionStoreTests()
    {
        _stateDirectory = Path.Combine(Path.GetTempPath(), "mewo-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_stateDirectory);

        AppConfig.StateDirectory = _stateDirectory;
        ChatGptSessionStore.Load();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_stateDirectory, recursive: true);
        }
        catch
        {
            // Уборка временного каталога не должна ронять тест
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void ПозицияПоискаВосстанавливаетсяПослеПерезапуска()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var progress = new ImageSearchProgress(7, new ChannelClock(now, TimeZoneInfo.Utc).Parse("в сентябре"),
            123, 4, 200, 12);
        var trace = new TurnTrace(now, "images", [120], [], ImageSearch: progress, Tiles: [new("AA1", 42, 3, 556)]);
        entry.Runtime.Commit(new("user", "поищи", [], Trace: trace), new("Не нашёл", []), 130);
        ChatGptSessionStore.Rebind(entry, 130);
        ChatGptSessionStore.Load();

        var loaded = ChatGptSessionStore.FindInChannel(1, 2, 130)!;
        Assert.Equal(progress, loaded.Runtime.History[^1].Trace!.ImageSearch);
        Assert.Equal(new ImageTile("AA1", 42, 3, 556), Assert.Single(loaded.Runtime.History[^1].Trace!.Tiles!));
    }

    [Fact]
    public async Task ФоновоеСжатиеПроверяетДоступДоИПослеОтветаИНеБлокируетНовыйХод()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        var trace = new TurnTrace(DateTimeOffset.UnixEpoch, "conversation", [120], [44]);
        for (var i = 0; i < 12; i++)
        {
            entry.Runtime.Commit(new("user", $"вопрос-{i}", [], Trace: trace), new("тема дня", []), 130);
        }

        ChatGptSessionStore.Rebind(entry, 130);
        var batch = Assert.IsType<CompactionBatch>(MemoryCompactor.Plan(entry.Runtime, ChannelClock.At(trace.At)));
        await MemoryCompactor.RunAsync(entry, batch, () => false,
            (_, _) => throw new InvalidOperationException(), CancellationToken.None);
        var allowed = true;
        const string Summary = """{"Summary":"новая тема","Open":false}""";
        await MemoryCompactor.RunAsync(entry, batch, () => allowed, (_, _) =>
        {
            allowed = false;
            return Task.FromResult(Summary);
        }, CancellationToken.None);
        Assert.Equal(24, entry.Runtime.History.Count);
        await MemoryCompactor.RunAsync(entry, batch, () => true, async (_, token) =>
        {
            Assert.True(await entry.Lock.WaitAsync(0, token));
            try
            {
                entry.Runtime.Commit(new("user", "новый вопрос", [], Trace: trace), new("новый ответ", []), 140);
                ChatGptSessionStore.Rebind(entry, 140);
            }
            finally
            {
                entry.Lock.Release();
            }

            return Summary;
        }, CancellationToken.None);
        ChatGptSessionStore.Load();
        var loaded = ChatGptSessionStore.FindInChannel(1, 2, 140)!;
        Assert.Equal(26, loaded.Runtime.TotalTurns);
        Assert.Equal("новый ответ", loaded.Runtime.History[^1].Text);
        var episode = Assert.Single(loaded.Runtime.Memory.Events, item => item.Kind == "episode");
        Assert.Equal([44UL], episode.Channels);
        Assert.Equal("новая тема", episode.Text);
        await MemoryCompactor.RunAsync(entry, batch, () => true, (_, _) => throw new InvalidOperationException(), CancellationToken.None);
    }

    [Fact]
    public void ПерезапускСохраняетПамятьЖурналИОграниченияДоступаБезСменыПривязки()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        var trace = new TurnTrace(DateTimeOffset.UnixEpoch, "generated_image", [120], [44]);
        entry.Runtime.Commit(new("user", "сделай картинку", [], Trace: trace),
            new("результат", [new(_pngBytes, "image/png", null)]), 130);
        ChatGptSessionStore.Rebind(entry, 130);
        entry.Runtime.Memory.Record(DateTimeOffset.UnixEpoch, "read_channel", "error", "channel_unavailable");
        ChatGptSessionStore.SaveMemory(entry);
        ChatGptSessionStore.Load();
        Assert.False(ChatGptSessionStore.IsCurrent(entry));
        var loaded = ChatGptSessionStore.FindInChannel(1, 2, 130)!;
        Assert.True(ChatGptSessionStore.IsCurrent(loaded));
        Assert.Equal(entry.UpdatedAtUtc, loaded.UpdatedAtUtc);
        var item = Assert.Single(loaded.Runtime.Memory.Events);
        Assert.Equal([130UL, 120UL], item.Sources);
        Assert.Equal([44UL], item.Channels);
        Assert.Equal([44UL], loaded.Runtime.ImageChannels);
        Assert.All(loaded.Runtime.History, turn => Assert.Equal(item.Id, turn.Trace!.EventId));
        Assert.Equal("channel_unavailable", Assert.Single(loaded.Runtime.Memory.Operations).Code);
    }

    [Fact]
    public void Видео_ПослеПерезапускаСохраненыIDДиапазонИРечь()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        var window = new VideoWindow(22, 33);
        var audio = new AudioAnalysis("transcribed", [new(24, 26, "Привет")]);
        entry.Runtime.Videos = new VideoContext([new(88, 55, "cat.mp4", true, 60, 640, 360, window, window, audio)]);
        ChatGptSessionStore.Rebind(entry, 200);
        ChatGptSessionStore.Load();
        Assert.Null(ChatGptSessionStore.FindInChannel(1, 3, 200));
        var loaded = ChatGptSessionStore.FindInChannel(1, 2, 200);
        var source = Assert.Single(loaded!.Runtime.Videos!.Sources);
        Assert.Equal(88UL, source.MessageId);
        Assert.Equal(55UL, source.AttachmentId);
        Assert.Equal(window, source.Last);
        Assert.Equal("Привет", Assert.Single(source.Audio!.Cues).Text);
    }

    [Fact]
    public void МеткиИсточниковПереживаютПерезапускНеПопадаяВНовыйДиалог()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        entry.Runtime.Commit(new("user", "[tile 1: 120:2]", []), new("Hellsing[[file:120:2]]", []));
        ChatGptSessionStore.Rebind(entry, 200);
        ChatGptSessionStore.Load();
        var restored = ChatGptSessionStore.FindByMessageId(200)!;
        Assert.Equal("Hellsing[[file:120:2]]", restored.Runtime.History[1].Text);
        var fresh = ChatGptSessionStore.Create(1, 2, 300);
        Assert.Empty(fresh.Runtime.History);
        Assert.Equal(300UL, fresh.StartMessageId);
        Assert.Equal(200UL, ChatGptSessionStore.ParseIndexLine("old|1|2|200|2026-01-01T00:00:00Z")!.StartMessageId);
    }

    [Fact]
    public void Gpt_СессияСохраняетсяИЗагружается()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        entry.Runtime.Append(new ChatGptClient.ChatTurn("user", "нарисуй кота", []));
        entry.Runtime.LastImage = new ChatGptClient.GeneratedImage(_pngBytes, "image/png", "рыжий кот");
        ChatGptSessionStore.Rebind(entry, 200);

        // Перезагрузка с диска — как после рестарта бота
        ChatGptSessionStore.Load();

        var restored = ChatGptSessionStore.FindByMessageId(200);
        Assert.NotNull(restored);
        Assert.Equal(entry.Id, restored.Id);
        Assert.Equal(1ul, restored.GuildId);
        Assert.Equal(2ul, restored.ChannelId);
        Assert.Equal(100ul, restored.StartMessageId);
        Assert.Single(restored.Runtime.History);
        Assert.Equal("нарисуй кота", restored.Runtime.History[0].Text);
        Assert.NotNull(restored.Runtime.LastImage);
        Assert.Equal(_pngBytes, restored.Runtime.LastImage.Content);
        Assert.Equal("рыжий кот", restored.Runtime.LastImage.RevisedPrompt);
    }

    [Fact]
    public void Gpt_СчётчикСообщенийПереживаетОбрезкуИсторииИРестарт()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        var total = ChatGptClient.MaxHistoryTurns + 5;

        for (var i = 0; i < total; i++)
        {
            entry.Runtime.Append(new ChatGptClient.ChatTurn("user", $"сообщение {i}", []));
        }

        ChatGptSessionStore.Rebind(entry, 200);
        ChatGptSessionStore.Load();

        var restored = ChatGptSessionStore.FindByMessageId(200);
        Assert.NotNull(restored);

        // История обрезана лимитом, а счётчик помнит и вытесненные сообщения
        Assert.Equal(ChatGptClient.MaxHistoryTurns, restored.Runtime.History.Count);
        Assert.Equal(total, restored.Runtime.TotalTurns);
    }

    [Fact]
    public void Gpt_ПривязкаПереезжаетПриRebind()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);

        ChatGptSessionStore.Rebind(entry, 200);

        Assert.Null(ChatGptSessionStore.FindByMessageId(100));
        Assert.Same(entry, ChatGptSessionStore.FindByMessageId(200));
    }

    [Fact]
    public void Gpt_ЛимитСессийВытесняетСтарейшую()
    {
        var first = ChatGptSessionStore.Create(1, 2, 1);

        for (var i = 2; i <= ChatGptSessionStore.MaxSessions + 1; i++)
        {
            ChatGptSessionStore.Create(1, 2, (ulong)i);
        }

        Assert.Equal(ChatGptSessionStore.MaxSessions, ChatGptSessionStore.All().Count);
        Assert.Null(ChatGptSessionStore.FindByMessageId(1));

        // Файл состояния вытесненной сессии удалён
        var stateFile = Path.Combine(_stateDirectory, "chatgpt_sessions", first.Id + ".json");
        Assert.False(File.Exists(stateFile));
    }

    [Fact]
    public void Gpt_ПоследняяАктивнаяВыбираетсяПоКаналу()
    {
        var first = ChatGptSessionStore.Create(1, 10, 100);
        var second = ChatGptSessionStore.Create(1, 10, 200);
        ChatGptSessionStore.Create(1, 99, 300);

        Assert.Same(second, ChatGptSessionStore.FindLastActive(10));

        // Хит в первую делает её последней активной
        ChatGptSessionStore.Rebind(first, 101);
        Assert.Same(first, ChatGptSessionStore.FindLastActive(10));

        Assert.True(ChatGptSessionStore.HasSessions(10));
        Assert.True(ChatGptSessionStore.HasSessions(99));
        Assert.False(ChatGptSessionStore.HasSessions(42));

        // Список — свежие сверху
        var all = ChatGptSessionStore.All();
        Assert.Equal(3, all.Count);
        Assert.Same(first, all[0]);
    }

    [Fact]
    public void Gpt_БитыеСтрокиИндексаПропускаются()
    {
        var valid = ChatGptSessionStore.Create(1, 2, 100);

        var indexPath = Path.Combine(_stateDirectory, "chatgpt_sessions.txt");
        File.AppendAllLines(indexPath,
        [
            "мусор",
            "a|b|c|d|e",
            "id2|1|2|3|не-дата",
            "id3|1|2|3|2026-01-01T00:00:00.0000000Z|10|20",
            string.Empty
        ]);

        ChatGptSessionStore.Load();

        var all = ChatGptSessionStore.All();
        Assert.Single(all);
        Assert.Equal(valid.Id, all[0].Id);
    }

    [Fact]
    public void Gpt_СтрокаИндексаБезКольцаЧитаетсяКакПрежде()
    {
        // Индексы прошлых версий писались пятью полями — терять из-за этого сессии нельзя
        var indexPath = Path.Combine(_stateDirectory, "chatgpt_sessions.txt");
        File.WriteAllLines(indexPath, ["старая|1|2|300|2026-01-01T00:00:00.0000000Z"]);

        ChatGptSessionStore.Load();

        var all = ChatGptSessionStore.All();
        Assert.Single(all);
        Assert.Equal(300ul, all[0].LastMessageId);
    }

    [Fact]
    public void Gpt_НедавниеСообщенияСессииПереживаютРестарт()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        ChatGptSessionStore.Rebind(entry, 200);
        ChatGptSessionStore.Rebind(entry, 300);

        ChatGptSessionStore.Load();

        // Последнее сообщение и оба предыдущих узнаются, чужое — нет
        Assert.True(ChatGptSessionStore.IsKnownMessage(2, 300));
        Assert.True(ChatGptSessionStore.IsKnownMessage(2, 200));
        Assert.True(ChatGptSessionStore.IsKnownMessage(2, 100));
        Assert.False(ChatGptSessionStore.IsKnownMessage(2, 999));

        // Другой канал про эти сообщения ничего не знает
        Assert.False(ChatGptSessionStore.IsKnownMessage(77, 300));
    }

    [Fact]
    public void Gpt_КольцоНедавнихСообщенийНеРастётБезКонца()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 1);

        for (var messageId = 2ul; messageId <= 20; messageId++)
        {
            ChatGptSessionStore.Rebind(entry, messageId);
        }

        Assert.Equal(ChatGptSessionStore.RecentMessagesKept, entry.RecentMessageIds.Count);
        Assert.True(ChatGptSessionStore.IsKnownMessage(2, 20));
        Assert.False(ChatGptSessionStore.IsKnownMessage(2, 1));
    }

    [Fact]
    public void Gpt_ВытесненнаяСессияНеВоскресаетПриRebind()
    {
        var evicted = ChatGptSessionStore.Create(1, 2, 100);

        // Заполняем стор доверху: старейшая (наша) вытесняется
        for (var i = 0; i < ChatGptSessionStore.MaxSessions; i++)
        {
            ChatGptSessionStore.Create(1, 2, (ulong)(200 + i));
        }

        // Хит вытесненной сессии успел доработать и сохраняется — сохранять нечего
        ChatGptSessionStore.Rebind(evicted, 999);

        var statePath = Path.Combine(_stateDirectory, "chatgpt_sessions", evicted.Id + ".json");
        Assert.False(File.Exists(statePath));
        Assert.DoesNotContain(ChatGptSessionStore.All(), e => e.Id == evicted.Id);
    }

    [Fact]
    public void Gpt_БитыйИндексНеСноситСостоянияСессий()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        var statePath = Path.Combine(_stateDirectory, "chatgpt_sessions", entry.Id + ".json");

        // Индекс есть, но не читается: истории при этом целы, и терять их нельзя —
        // индекс восстановится с ближайшим Rebind, а история уже никогда
        File.WriteAllLines(Path.Combine(_stateDirectory, "chatgpt_sessions.txt"), ["мусор"]);

        ChatGptSessionStore.Load();

        Assert.Empty(ChatGptSessionStore.All());
        Assert.True(File.Exists(statePath));
    }

    [Fact]
    public void Gpt_ЗагрузкаНеУдаляетФайлыБезЗаписиВИндексе()
    {
        ChatGptSessionStore.Create(1, 2, 100);

        var orphanPath = Path.Combine(_stateDirectory, "chatgpt_sessions", "ничейный.json");
        File.WriteAllText(orphanPath, "{}");

        ChatGptSessionStore.Load();

        Assert.True(File.Exists(orphanPath));
    }

    [Fact]
    public void Gpt_ПовреждённаяСтрокаНеУдаляетИсториюДажеПослеПерезаписиИндекса()
    {
        var valid = ChatGptSessionStore.Create(1, 2, 100);
        var lost = ChatGptSessionStore.Create(1, 2, 200);
        var path = Path.Combine(_stateDirectory, "chatgpt_sessions", lost.Id + ".json");
        var history = File.ReadAllBytes(path);
        var index = Path.Combine(_stateDirectory, "chatgpt_sessions.txt");
        var lines = File.ReadAllLines(index);
        File.WriteAllLines(index, lines.Select(line => line.StartsWith(lost.Id, StringComparison.Ordinal)
            ? lost.Id + "|broken|2|200|2026-01-01T00:00:00Z"
            : line));

        ChatGptSessionStore.Load();
        ChatGptSessionStore.Rebind(Assert.Single(ChatGptSessionStore.All()), 101);
        ChatGptSessionStore.Load();

        Assert.Equal(valid.Id, Assert.Single(ChatGptSessionStore.All()).Id);
        Assert.Equal(history, File.ReadAllBytes(path));
    }

    [Fact]
    public void Gpt_ПриОшибкеЗаписиИндексаСтараяИсторияСохраняется()
    {
        var first = ChatGptSessionStore.Create(1, 2, 1);
        for (var i = 2; i <= ChatGptSessionStore.MaxSessions; i++)
        {
            ChatGptSessionStore.Create(1, 2, (ulong)i);
        }

        Directory.CreateDirectory(Path.Combine(_stateDirectory, "chatgpt_sessions.txt.tmp"));
        ChatGptSessionStore.Create(1, 2, 101);
        ChatGptSessionStore.Load();

        Assert.NotNull(ChatGptSessionStore.FindByMessageId(1));
        Assert.True(File.Exists(Path.Combine(_stateDirectory, "chatgpt_sessions", first.Id + ".json")));
    }

    [Fact]
    public async Task Gpt_ЗаписьИсторииНеБлокируетПоискВДругомКанале()
    {
        var first = ChatGptSessionStore.Create(1, 2, 1);
        var second = ChatGptSessionStore.Create(1, 3, 2);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var pending = Task.Run(() => ChatGptSessionStore.Rebind(first, 3, (_, _) =>
        {
            writing.SetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        }));

        try
        {
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var lookup = Task.Run(() => ChatGptSessionStore.FindInChannel(1, 3, 2));
            Assert.Same(second, await lookup.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            release.Set();
            await pending;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Gpt_ИсторияОтражаетТолькоДоставленныеЧастиОтвета(int accepted)
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        var turn = new ChatGptClient.ChatTurn("user", "вопрос", []);
        var reply = new ChatGptClient.ChatReply("ответ", [new(_pngBytes, "image/png", null)]);
        var delivery = ChatGptSessionHandler.DeliverAsync(entry, turn, reply, ["от", "вет"],
            index => index < accepted ? Task.FromResult((101 + index).ToString()) : throw new IOException(),
            value => ulong.Parse(value));

        await Assert.ThrowsAsync<IOException>(() => delivery);
        void Check(ChatGptSessionStore.SessionEntry saved)
        {
            Assert.Null(saved.Runtime.LastImage);
            Assert.Equal((ulong)(100 + accepted), saved.LastMessageId);
            Assert.Equal(accepted == 0 ? 0 : 2, saved.Runtime.TotalTurns);
            Assert.Equal(new string?[] { null, "от", "ответ" }[accepted], saved.Runtime.History.LastOrDefault()?.Text);
        }

        Check(entry);
        ChatGptSessionStore.Load();
        Check(Assert.Single(ChatGptSessionStore.All()));
    }

    [Fact]
    public async Task Gpt_ДоставленнаяКартинкаСтановитсяДоступнойПослеПерезапуска()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        var turn = new ChatGptClient.ChatTurn("user", "рисунок", []);
        var image = new ChatGptClient.GeneratedImage(_pngBytes, "image/png", null);
        var reply = new ChatGptClient.ChatReply("", [image]);

        await ChatGptSessionHandler.DeliverAsync(entry, turn, reply, [],
            _ => Task.FromResult("101"), ulong.Parse);

        ChatGptSessionStore.Load();
        var restored = Assert.Single(ChatGptSessionStore.All());
        Assert.Equal(101UL, restored.LastMessageId);
        Assert.Equal(_pngBytes, restored.Runtime.LastImage?.Content);
        Assert.Equal(2, restored.Runtime.TotalTurns);
    }

    [Fact]
    public void Gpt_ОтветПривязанКСерверуИКаналу()
    {
        var entry = ChatGptSessionStore.Create(1, 2, 100);
        Assert.Same(entry, ChatGptSessionStore.FindInChannel(1, 2, 100));
        Assert.Null(ChatGptSessionStore.FindInChannel(1, 3, 100));
        Assert.Null(ChatGptSessionStore.FindInChannel(4, 2, 100));
    }

    [Fact]
    public void Gpt_УпоминаниеБотаВырезаетсяИзТекста()
    {
        Assert.Equal("сколько будет 2 + 2?", ChatGptSessionHandler.StripBotMention("<@111> сколько будет 2 + 2?", 111));
        Assert.Equal("привет", ChatGptSessionHandler.StripBotMention("<@!111> привет", 111));

        // Чужие упоминания не трогаем
        Assert.Equal("спроси у <@222>", ChatGptSessionHandler.StripBotMention("<@111> спроси у <@222>", 111));
    }
}
