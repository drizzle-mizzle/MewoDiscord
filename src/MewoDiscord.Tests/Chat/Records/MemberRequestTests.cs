using Discord;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Chat.Records;

namespace MewoDiscord.Tests.Chat.Records;

[Trait("Category", "Offline")]
public sealed class MemberRequestTests
{
    private static readonly DateTimeOffset _now = DateTimeOffset.Parse("2026-12-23T04:07:00Z");
    private static ulong At(int seconds) => SnowflakeUtils.ToSnowflake(_now.AddSeconds(seconds));

    private static ChannelMessage Row(int seconds, string text) =>
        new(At(seconds), 7, "Lycoris", text.Replace("<@3>", "@Yaniko"), new(At(seconds), [], null, false), ChannelId: 2)
        { RequestText = text };

    private static ChannelHistory History(CallerRequest request, params ChannelMessage[] page) =>
        new(1, 2, At(-600), request.Id, 40, (_, _) => Task.FromResult<IReadOnlyList<ChannelMessage>>(page),
            _ => throw new InvalidOperationException())
        { RequesterId = 7, Caller = request };

    private static async Task<string> PrepareAsync(ChannelHistory history)
    {
        var tools = new ChatTools(null, history) { BareMention = true };
        var turn = new ChatGptClient.ChatTurn("user", tools.Hint + "\n@Mewo", []);
        var prepared = Assert.Single((await tools.PrepareAsync([turn]))!);
        Assert.Equal(prepared.Text, Assert.Single(tools.WithResults([turn])).Text);
        return prepared.Text;
    }

    [Fact]
    public async Task ОтдельноеУпоминаниеПослеВопросаИПослеПросьбы()
    {
        var question = new CallerRequest(At(-60), "<@1>", 1, At(-90));
        var first = await PrepareAsync(History(question, Row(-62, "Что ты знаешь про <@3>?")));
        Assert.Contains("member references: 3", first);
        Assert.Contains("Что ты знаешь про @Yaniko?", first);
        Assert.False(MemberTools.ExplicitWrite(question.Text));
        var focus = new MemberFocus(7, Assert.Single(question.Mentions), "notes", At(-45), _now.AddMinutes(-1), [], []);

        var request = new CallerRequest(At(0), "<@!1>", 1, At(-45));
        Assert.False(MemberTools.ExplicitWrite(request.Text));
        var history = History(request, Row(-30, "запомни, что <@4> пёс"), Row(-3, "Запомни, что он котик"));
        var page = await PrepareAsync(history);
        Assert.Contains($"[caller message: {At(-3)}", page);
        Assert.True(MemberTools.ExplicitWrite(request.Text));
        Assert.Equal(At(-3), request.Id);
        Assert.Equal(At(0), request.MentionId);
        Assert.Empty(request.Mentions);
        Assert.Equal("Запомни, что он котик", request.Original);
        var previous = focus.ForRequest(7, _now, null, null);
        Assert.Equal(new ManualNote("котик", false), MemberTools.ManualText(request.Text, "Yaniko — котик", 3, "Yaniko", previous?.User));
    }

    [Fact]
    public async Task ДляЗаметкиВиднаВсяПросьбаНоОстальнаяИсторияОстаётсяКраткой()
    {
        var request = new CallerRequest(At(0), "<@1>", 1, At(-45));
        var text = new string('я', 280);
        var history = History(request, Row(-10, text + " в старой реплике"),
            Row(-2, $"Запомни, что <@3> {text} в новой реплике"));
        var page = await PrepareAsync(history);
        Assert.Contains("в новой реплике", page);
        Assert.DoesNotContain("в старой реплике", page);
        Assert.True(MemberTools.ExplicitWrite(request.Text));
        Assert.Equal(3UL, Assert.Single(request.Mentions));
    }

    [Fact]
    public void КонтекстУчастникаОграниченАвторомВременемОтветомИПравами()
    {
        var focus = new MemberFocus(7, 3, "notes", At(-45), _now.AddMinutes(-1), [], []);
        Assert.Same(focus, focus.ForRequest(7, _now, At(-45), null));
        Assert.Null(focus.ForRequest(8, _now, null, null));
        Assert.Null(focus.ForRequest(7, _now.AddMinutes(10), null, null));
        Assert.Null(focus.ForRequest(7, _now, At(-5), null));
        Assert.Null((focus with { Dependencies = [9] }).ForRequest(7, _now, null, null));
    }

    [Fact]
    public async Task РепликаМеждуПросьбойИВызовомПрерываетСвязку()
    {
        var earlier = Row(-10, "Запомни, что <@3> котик");
        var last = Row(-5, "Запомни, что <@4> пёс");
        foreach (var other in new[]
        {
            last with { AuthorId = 8 }, last with { ChannelId = 9 }, last with { ReplyTo = 1 },
            last with { RequestText = null }, last with { Self = true }, Row(-5, "ладно, забудь")
        })
        {
            var request = new CallerRequest(At(0), "<@1>", 1, At(-45));
            await History(request, earlier, other).ReadPageAsync(bareMention: true);
            Assert.False(MemberTools.ExplicitWrite(request.Text));
        }
    }

    [Fact]
    public async Task РучноеЧтениеИСледующаяСтраницаНеОткрываютЗапись()
    {
        var request = new CallerRequest(At(0), "<@1>", 1, At(-45));
        var history = History(request, [.. Enumerable.Range(1, 21).Select(i => Row(-i, "Запомни, что <@3> котик"))]);
        await history.ReadPageAsync();
        Assert.False(MemberTools.ExplicitWrite(request.Text));
        Assert.Contains("1 messages", await history.ReadPageAsync(bareMention: true));
        Assert.False(MemberTools.ExplicitWrite(request.Text));
    }

    [Theory]
    [InlineData(-121, -200, "запомни, что <@3> котик")]
    [InlineData(-40, -40, "запомни, что <@3> котик")]
    [InlineData(-42, -40, "запомни, что <@3> котик")]
    [InlineData(-5, -40, "<@1> запомни, что <@3> котик")]
    [InlineData(-5, -40, "> запомни, что <@3> котик")]
    [InlineData(-5, -40, "переведи «запомни, что <@3> котик»")]
    [InlineData(-5, -40, "не запоминай, что <@3> котик")]
    public async Task ИсторияНеДаётПовторногоИлиНеявногоРазрешения(int seconds, int lastReply, string text)
    {
        var request = new CallerRequest(At(0), "<@1>", 1, At(lastReply));
        await History(request, Row(seconds, text)).ReadPageAsync(bareMention: true);
        Assert.False(MemberTools.ExplicitWrite(request.Text));
    }

    [Fact]
    public async Task ОтзывДоступаОставляетЗаписьЗакрытой()
    {
        var request = new CallerRequest(At(0), "<@1>", 1, At(-45));
        var history = new ChannelHistory(1, 2, At(-600), At(0), 40,
            (_, _) => Task.FromResult<IReadOnlyList<ChannelMessage>>([Row(-5, "Запомни, что <@3> котик")]),
            _ => throw new InvalidOperationException())
        { RequesterId = 7, Caller = request, CheckLocalAccess = () => false };
        await history.ReadPageAsync(bareMention: true);
        Assert.False(MemberTools.ExplicitWrite(request.Text));
    }

    [Theory]
    [InlineData("Запомни, что он котик\n<@1>", "он котик")]
    [InlineData("<@1> запомни, что она котик", "котик")]
    [InlineData("Запомни, что они котики <@1>", "@Yaniko — котики")]
    public void МестоимениеПривязаноКПредыдущемуУчастнику(string text, string proposed)
    {
        var request = new CallerRequest(At(0), text, 1, At(-45));
        Assert.True(MemberTools.ExplicitWrite(request.Text));
        Assert.Null(request.MentionId);
        Assert.Equal(text, request.Original);
        Assert.False(request.Bind(Row(-3, "Запомни, что <@4> пёс"), 7, 2));
        Assert.Null(MemberTools.ManualText(request.Text, proposed, 3, "Yaniko"));
        Assert.Null(MemberTools.ManualText(request.Text, proposed, 4, "Yaniko", 3));
        var note = MemberTools.ManualText(request.Text, proposed, 3, "Yaniko", 3);
        Assert.Equal(new ManualNote(text.Contains("котики") ? "котики" : "котик", false), note);
    }

    [Fact]
    public void СохраняетсяОтрицаниеПриЗаменеМестоименияИменем()
    {
        const string request = "Запомни, что он не котик";
        Assert.Equal(new ManualNote("не котик", true), MemberTools.ManualText(request, "котик", 3, "Yaniko", 3));
        Assert.Equal(new ManualNote("не котик", false), MemberTools.ManualText(request, "Yaniko — не котик", 3, "Yaniko", 3));
    }
}
