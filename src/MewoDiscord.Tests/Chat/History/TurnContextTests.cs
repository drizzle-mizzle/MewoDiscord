using Discord;
using System.Text.Json;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Chat.Records;
using MewoDiscord.Media.Analysis;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public sealed class TurnContextTests
{
    private static readonly DateTimeOffset _now = DateTimeOffset.Parse("2026-12-23T04:07:00Z");
    private static readonly ChannelClock _clock = new(_now, TimeZoneInfo.Utc);
    private static ulong At(int seconds) => SnowflakeUtils.ToSnowflake(_now.AddSeconds(seconds));

    private static TurnContext Input(string text, ulong? quote = null) =>
        new(1, 2, "session", 7, At(0), quote, text == "<@1>" ? TurnRoute.Mention : TurnRoute.Direct,
            new(At(0), text, 1, At(-30)));

    private static ChannelMessage Row(int seconds, string text) =>
        new(At(seconds), 7, "Lycoris", text, new(At(seconds), [], null, false), ChannelId: 2) { RequestText = text };

    private static ChannelHistory History(TurnContext turn) =>
        new(1, 2, At(-600), turn.Trigger, 40, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), clock: _clock, query: turn.Query, context: turn)
        { RequesterId = turn.Actor, QuotedId = turn.Quote };

    [Fact]
    public async Task ПериодИКаналыОпределяютсяДоВыдачиСхемОднаСтраницаНаДваДействия()
    {
        const string query = "Сделай сводку в этом канале с сентября по декабрь";
        var first = Input("<@1>");
        var reads = 0;
        var page = await first.CollectAsync(At(-600), 40, () => true, (before, size) =>
        {
            Assert.Equal(At(0), before);
            Assert.Equal(20, size);
            reads++;
            return Task.FromResult<IReadOnlyList<ChannelMessage>>([Row(-4, "older"), Row(-2, query)]);
        });
        Assert.Equal(query, first.Query);
        var source = new ChannelHistory(1, 2, At(-600), At(0), 2, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), clock: _clock, query: first.Query, context: first)
        { FirstPageSize = 20, FirstPage = page, RequesterId = 7 };
        using var job = new ReportJob();
        var tools = new ChatTools(null, source, _now, job) { BareMention = true };
        Assert.Contains("summarize_period", tools.Available());
        var turn = new ChatTurn("user", first.Query, []);
        var prepared = Assert.Single((await tools.PrepareAsync([turn]))!);
        Assert.Contains("automatic tool: read_history", prepared.Text);
        Assert.Equal(2, job.Read);
        Assert.Empty(tools.Available());
        Assert.Equal(1, reads);
        var session = new ChatGptSession();
        session.Commit(tools.Remember(turn, first.Trigger, query, new(), false), new("готово", []), At(1));
        var next = new TurnContext(1, 2, "session", 7, At(10), At(1), TurnRoute.Reply,
            new(At(10), "за тот же период в <#4>", 1, At(1))).WithPeriod(_clock, session.History, At(1));
        Assert.Equal(source.PendingSummary!.Period, next.SelectedPeriod);
        var scope = ChannelSelection.Parse(next.Query, [], 2);
        Assert.Equal([4UL], scope.Ids);
        var allowed = false;
        var reports = new ChannelReports(() => [new(4, "private")], _ => allowed,
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(), next.Query, selection: scope);
        Assert.Empty(reports.SearchTargets());
        allowed = true;
        Assert.Equal([4UL], reports.SearchTargets());
        Assert.True(reports.Track([4]));
        allowed = false;
        Assert.False(reports.CanDeliver);
    }

    [Fact]
    public async Task УпоминаниеНеДоверяетЧужойКомандеИНеОбходитОтзывДоступа()
    {
        var turn = Input("<@1>");
        await turn.CollectAsync(At(-600), 20, () => true, (_, _) =>
            Task.FromResult<IReadOnlyList<ChannelMessage>>([Row(-6, "во всех каналах"), Row(-2, "в <#4>") with { AuthorId = 8 }]));
        Assert.False(turn.HasRequest);
        Assert.False(ChannelSelection.Parse(turn.Query, [], 2).Explicit);
        var access = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => turn.CollectAsync(At(-600), 20, () => access, (_, _) =>
        {
            access = false;
            return Task.FromResult<IReadOnlyList<ChannelMessage>>([Row(-2, "в <#4>")]);
        }));
        Assert.False(turn.HasRequest);
    }

    [Fact]
    public async Task СвободнаяОтсылкаВосстанавливаетПериодБезВопросительногоЗнака()
    {
        var report = new PendingReport(7, new(_now.AddMonths(-2), _now.AddMinutes(-1)), "сводка");
        var trace = new TurnTrace(_now.AddMinutes(-1), "report", [], [], PendingReport: report, ReplyId: At(-30));
        ChatTurn[] turns = [new("assistant", "готово", [], Trace: trace)];
        var input = Input("загляни туда ещё раз").WithPeriod(_clock, turns, At(-30));
        var history = History(input);
        history.BindReportFollowUp(turns[0], At(-30));
        var tools = new ChatTools(null, history);
        Assert.Contains("summarize_period", tools.Available());
        Assert.DoesNotContain("read_period", tools.Available());
        var choice = await tools.ExecuteAsync("resolve_reference", """{"kind":"report"}""");
        Assert.Contains("requested period", choice.Text);
        Assert.Contains("read_period", tools.Available());
        Assert.Equal(report.Period, input.SelectedPeriod);
        Assert.Null((Input("туда") with { Actor = 8 }).WithPeriod(_clock, turns, At(-30)).PeriodSource);
        Assert.Null(Input("туда", At(-2)).WithPeriod(_clock, turns, At(-30)).PeriodSource);
        Assert.Null(Input("за ноябрь").WithPeriod(_clock, turns, At(-30)).PeriodSource);
    }

    [Fact]
    public void ПовторСвоегоПоискаФиксируетСтароеВремяИНеПереноситЗапись()
    {
        const string query = "<@1> найди сообщения за последний час";
        var old = At(-100000);
        var replay = TurnContext.ReplayOf(7, 2, 7, 2, old, 1, true, query);
        var turn = (Input("повтори", old) with { Replay = replay }).WithPeriod(_clock, [], 0);
        Assert.Contains(_clock.Format(_now.AddSeconds(-100000)), History(turn).PeriodHint);
        Assert.Equal(_now.AddSeconds(-100000), turn.SelectedPeriod!.Value.End);
        Assert.Equal("повтори", turn.Caller.Text);
        Assert.Null(TurnContext.ReplayOf(7, 2, 7, 2, old, 1, true, "<@1> запомни, что <@3> котик"));
        Assert.Null(TurnContext.ReplayOf(7, 2, 8, 2, old, 1, true, query));
        Assert.Null(TurnContext.ReplayOf(7, 2, 7, 3, old, 1, true, query));
        Assert.Null(TurnContext.ReplayOf(7, 2, 7, 2, old, 1, false, query));
    }

    [Fact]
    public async Task СсылкиЛокальныИНеУгадываютУчастника()
    {
        var focus = new MemberFocus(7, 3, "notes", At(-20), _now.AddMinutes(-1), [], []);
        var input = Input("покажи его аватарку") with { Member = focus };
        var first = new ChatTools(null, History(input));
        var answer = await first.ExecuteAsync("resolve_reference", """{"kind":"member"}""");
        using var json = JsonDocument.Parse(answer.Text);
        var key = json.RootElement.GetProperty("ref").GetString();
        Assert.Equal("3", json.RootElement.GetProperty("value").GetString());
        var next = new ChatTools(null, History(input));
        var args = JsonSerializer.Serialize(new { kind = "member", @ref = key });
        Assert.Contains("invalid_reference", (await next.ExecuteAsync("resolve_reference", args)).Text);
        var explicitMember = new ChatTools(null, History(Input("покажи <@9>") with { Member = focus }));
        Assert.Contains("member references: 9", explicitMember.Hint);
        Assert.DoesNotContain("=3 (previous)", explicitMember.Hint);
        var uncertain = new ChatTools(null, History(Input("<@3> и <@9>")));
        Assert.Contains("member_ambiguous", (await uncertain.ExecuteAsync("resolve_reference", """{"kind":"member"}""")).Text);
    }

    [Fact]
    public void УпомянутыйВСвоёмВопросеУчастникИмеетПриоритетНадАвторомЦитаты()
    {
        var input = Input("покажи его аватарку", At(-60));
        var history = History(input);
        Assert.True(history.RegisterQuote(Row(-60, "<@1> что знаешь про <@3>?")));
        Assert.Equal(3UL, Assert.Single(history.MemberCandidates()));
        Assert.True(history.RegisterQuote(Row(-60, "<@1> что знаешь про <@3> и <@4>?")));
        Assert.Equal([3UL, 4UL], history.MemberCandidates());
        Assert.True(history.RegisterQuote(Row(-60, "А он <@4>") with { AuthorId = 8 }));
        Assert.Equal(8UL, Assert.Single(history.MemberCandidates()));
    }

    [Fact]
    public void ПрошлаяГенерацияОграниченаАвторомСрокомОтветомИОбластью()
    {
        var session = new ChatGptSession();
        var input = Input("добавь шляпу", At(-30));
        var trace = new TurnTrace(_now.AddMinutes(-1), "generated_image", [], [], Requester: 7);
        session.Commit(new("user", "нарисуй кота", [], Trace: trace), new("", [new([1], "image/png", null)]), At(-30));
        bool Carries(TurnContext turn) => new ChatTools(null, History(turn)).CanCarryGenerated(session);
        Assert.True(Carries(input));
        Assert.False(Carries(input with { Actor = 8 }));
        Assert.False(Carries(input with { Trigger = At(650) }));
        Assert.False(Carries(input with { Quote = At(-15) }));
        Assert.False(Carries(Input("<@1>")));
        session.ImageChannels = [9];
        Assert.False(Carries(input));
    }

    [Fact]
    public async Task КонфликтПоисковНеСдвигаетКурсоры()
    {
        var input = Input("ищи дальше");
        var prior = new MessageSearch(7, _now.AddMinutes(-2), "тема", null, null, ChannelSelection.Local, 10);
        var history = new ChannelHistory(1, 2, At(-600), At(0), 40, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), clock: _clock, query: input.Query, context: input)
        {
            ImagePage = (_, _) => throw new InvalidOperationException(),
            SearchPage = _ => throw new InvalidOperationException(),
            PreviousSearch = prior,
            RequesterId = 7
        };
        history.BindImageFollowUp([new("assistant", "готово", [], Trace: new(_now.AddMinutes(-1), "images", [], [],
            ImageSearch: new(7, null, 123, 0)))], At(-30));
        Assert.True(history.AmbiguousSearch);
        var tools = new ChatTools(null, history);
        await tools.PrepareAsync([new("user", input.Query, [])]);
        var decision = await tools.ExecuteAsync("resolve_reference", """{"kind":"search"}""");
        Assert.Contains("search_ambiguous", decision.Text);
        Assert.Null(history.SearchProgress);
        Assert.Null(history.LastSearch);
        Assert.Equal(10, history.PreviousSearch.Offset);

        var session = new ChatGptSession();
        var trigger = new ChatTurn("user", input.Query, []);
        session.Commit(tools.Remember(trigger, At(0), input.Query, new(), false), new("какой поиск?", []), At(2));
        var answer = Input("по картинкам", At(2)) with { Trigger = At(4) };
        ulong? cursor = null;
        var next = new ChannelHistory(1, 2, At(-600), At(4), 40, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), clock: _clock, query: answer.Query, context: answer)
        {
            RecentSearch = prior,
            ImagePage = (before, _) =>
            {
                cursor = before;
                return Task.FromResult<IReadOnlyList<ChatMedia>>([]);
            },
            RequesterId = 7,
            QuotedId = At(2)
        };
        next.BindImageFollowUp(session.History, At(2));
        Assert.True(next.HasImageCursor);
        Assert.False(next.AmbiguousSearch);
        await new ChatTools(null, next).ExecuteAsync("search_images", """{"mode":"continue"}""");
        Assert.Equal(123UL, cursor);
        Assert.Null(next.LastSearch);
    }

    [Fact]
    public async Task МузыкаТребуетВидеоСсылкиПривязаныКАктеруИВремени()
    {
        var input = Input("а что там играло?");
        var history = History(input);
        var prior = new VideoContext([new(At(-30), 3, "clip.mp4", false)], Requester: 7, At: _now.AddMinutes(-1), Reply: At(-20));
        Assert.Null(history.PreviousVideo(prior with { Requester = 8 }));
        Assert.Null(history.PreviousVideo(prior with { At = _now.AddMinutes(-11) }));
        Assert.Null(history.PreviousVideo(prior with { Channels = [9] }));
        Assert.Null(History(Input("а что там?", At(-15))).PreviousVideo(prior));
        var videos = new VideoTurn(new(_ => throw new InvalidOperationException()), history.PreviousVideo(prior));
        var tools = new ChatTools(videos, history);
        Assert.Contains("active:1", tools.Hint);
        var help = await tools.ExecuteAsync("get_help", """{"tool":"identify_music"}""");
        Assert.Contains("needs_source", help.Text);
        Assert.Contains("open_video", help.Text);
        Assert.Contains("video:", help.Text);
        Assert.DoesNotContain("identify_music", tools.Available());
    }
}
