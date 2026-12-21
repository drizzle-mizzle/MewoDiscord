using MewoDiscord.Voice;

namespace MewoDiscord.Tests.Voice;

[Trait("Category", "Offline")]
public class VoiceStatusHandlerTests
{
    private const ulong Loner = 100;
    private const ulong Other = 200;

    [Fact]
    public void Watcher_КаналОпустел_СторожОдиночестваСнимается()
    {
        var decision = VoiceStatusHandler.DecideWatch(usersCount: 0, lonerId: 0, watchedUserId: Loner);

        Assert.Equal(VoiceStatusHandler.AloneWatchState.Drop, decision);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public void Watcher_НародуБольшеОдного_ОтсчётНеТрогается(int usersCount)
    {
        var decision = VoiceStatusHandler.DecideWatch(usersCount, lonerId: 0, watchedUserId: Loner);

        Assert.Equal(VoiceStatusHandler.AloneWatchState.Keep, decision);
    }

    [Fact]
    public void Watcher_ТотЖеОдиночка_ОтсчётПродолжается()
    {
        var decision = VoiceStatusHandler.DecideWatch(usersCount: 1, lonerId: Loner, watchedUserId: Loner);

        Assert.Equal(VoiceStatusHandler.AloneWatchState.Keep, decision);
    }

    [Fact]
    public void Watcher_ОдиночкаСменился_ОтсчётЗаводитсяЗаново()
    {
        var decision = VoiceStatusHandler.DecideWatch(usersCount: 1, lonerId: Other, watchedUserId: Loner);

        Assert.Equal(VoiceStatusHandler.AloneWatchState.Restart, decision);
    }

    [Fact]
    public void Watcher_ПервоеОдиночество_ЗаводитСторож()
    {
        var decision = VoiceStatusHandler.DecideWatch(usersCount: 1, lonerId: Loner, watchedUserId: null);

        Assert.Equal(VoiceStatusHandler.AloneWatchState.Restart, decision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Watcher_КСрабатываниюЧеловекНеОдин_СторожСнимается(bool asked)
    {
        var decision = VoiceStatusHandler.DecideAlarm(usersCount: 2, lonerId: 0, watchedUserId: Loner, asked);

        Assert.Equal(VoiceStatusHandler.AloneAlarm.Drop, decision);
    }

    [Fact]
    public void Watcher_КСрабатываниюОсталсяДругой_СторожСнимается()
    {
        var decision = VoiceStatusHandler.DecideAlarm(usersCount: 1, lonerId: Other, watchedUserId: Loner, asked: true);

        Assert.Equal(VoiceStatusHandler.AloneAlarm.Drop, decision);
    }

    [Fact]
    public void Watcher_ПервоеСрабатывание_Спрашивает()
    {
        var decision = VoiceStatusHandler.DecideAlarm(usersCount: 1, lonerId: Loner, watchedUserId: Loner, asked: false);

        Assert.Equal(VoiceStatusHandler.AloneAlarm.Ask, decision);
    }

    [Fact]
    public void Watcher_ВопросБезОтвета_Отключает()
    {
        var decision = VoiceStatusHandler.DecideAlarm(usersCount: 1, lonerId: Loner, watchedUserId: Loner, asked: true);

        Assert.Equal(VoiceStatusHandler.AloneAlarm.Disconnect, decision);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    [InlineData(null, 0)]
    public async Task Watcher_ПослеСменыКаналаИлиСоставаТолькоСнимаетКнопку(int? current, int count)
    {
        Assert.Equal(VoiceStatusHandler.AloneAlarm.Disconnect,
            VoiceStatusHandler.DecideAlarm(1, Loner, Loner, asked: true));

        var cleaned = false;
        await VoiceStatusHandler.DisconnectAloneAsync(1, (ulong?)current, count,
            () => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(),
            () =>
            {
                cleaned = true;
                return Task.CompletedTask;
            });
        Assert.True(cleaned);
    }

    [Fact]
    public async Task Watcher_ЖурналИКнопкаЖдутПодтвержденияОтключения()
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var pending = VoiceStatusHandler.DisconnectAloneAsync(1, 1, 1,
            () =>
            {
                calls.Add("отключение");
                return sent.Task;
            },
            () =>
            {
                calls.Add("журнал");
                return Task.CompletedTask;
            },
            () =>
            {
                calls.Add("кнопка");
                return Task.CompletedTask;
            });

        Assert.Equal(["отключение"], calls);
        sent.SetResult();
        await pending;
        Assert.Equal(["отключение", "журнал", "кнопка"], calls);
    }

    [Fact]
    public async Task Watcher_ПриОтказеDiscordСнимаетКнопкуБезЗаписиОбОтключении()
    {
        var cleaned = false;
        await Assert.ThrowsAsync<HttpRequestException>(() => VoiceStatusHandler.DisconnectAloneAsync(1, 1, 1,
            () => Task.FromException(new HttpRequestException()),
            () => throw new InvalidOperationException(),
            () =>
            {
                cleaned = true;
                return Task.CompletedTask;
            }));

        Assert.True(cleaned);
    }

    [Theory]
    [InlineData(0, "0сек")]
    [InlineData(59, "59сек")]
    [InlineData(60, "1мин 0сек")]
    [InlineData(3600, "1ч 0сек")]
    [InlineData(3723, "1ч 2мин 3сек")]
    public void Watcher_ДлительностьРазговораФорматируется(int seconds, string expected)
    {
        var text = VoiceStatusHandler.FormatDuration(TimeSpan.FromSeconds(seconds));

        Assert.Equal(expected, text);
    }

    [Fact]
    public void Watcher_РазговорДольшеСуток_ЧасыНеТеряются()
    {
        var text = VoiceStatusHandler.FormatDuration(TimeSpan.FromHours(26) + TimeSpan.FromMinutes(5));

        Assert.Equal("26ч 5мин 0сек", text);
    }

    [Fact]
    public async Task Watcher_БыстрыеПереходы_СохраняютПорядокДажеПриОшибкеЖурнала()
    {
        var a = new VoiceStatusHandler.VoiceChannelState(1, TimeProvider.System) { StartedAt = DateTimeOffset.UtcNow };
        var b = new VoiceStatusHandler.VoiceChannelState(2, TimeProvider.System);
        var c = new VoiceStatusHandler.VoiceChannelState(3, TimeProvider.System);
        var journal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var firstMove = VoiceStatusHandler.MoveAsync(a, true, async () =>
        {
            var message = await VoiceStatusHandler.TryJournalAsync(a.Id, () => journal.Task);
            Assert.Null(message);
        }, b, () =>
        {
            events.Add("вход в B");
            b.StartedAt = DateTimeOffset.UtcNow;
            return entering.Task;
        });

        var secondMove = VoiceStatusHandler.MoveAsync(b, true, () =>
        {
            events.Add("выход из B");
            return Task.CompletedTask;
        }, c, () =>
        {
            events.Add("вход в C");
            return Task.CompletedTask;
        });

        Assert.Equal(["вход в B", "вход в C"], events);
        entering.SetResult();
        await secondMove.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["вход в B", "вход в C", "выход из B"], events);
        Assert.Null(b.StartedAt);
        Assert.NotNull(a.StartedAt);
        journal.SetException(new HttpRequestException());
        await firstMove;
        Assert.Null(a.StartedAt);
    }

    [Fact]
    public async Task Watcher_ОшибкаПриВыходе_ЗакрываетСессиюИОсвобождаетОчередь()
    {
        var state = new VoiceStatusHandler.VoiceChannelState(1, TimeProvider.System)
        {
            StartedAt = DateTimeOffset.UtcNow,
            Watch = new VoiceStatusHandler.AloneWatch(Loner)
        };
        var version = state.IdleVersion;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            state.EnqueueAsync(() => throw new InvalidOperationException(), closeSession: true));

        Assert.Null(state.StartedAt);
        Assert.Null(state.Watch);
        Assert.NotEqual(version, state.IdleVersion);
        await state.EnqueueAsync(() => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(2));
    }
}
