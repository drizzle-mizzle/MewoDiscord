using MewoDiscord.Chat;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;

namespace MewoDiscord.Tests.Chat;

[Trait("Category", "Offline")]
public class ChatReliabilityTests
{
    [Fact]
    public async Task Gpt_ПревьюНеЖдётКлассификацииНоХодыИдутПоПорядку()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var first = MessageHandler.RouteAsync(42, () => calls.Add("preview1"), () => release.Task);
        var second = MessageHandler.RouteAsync(42, () => calls.Add("preview2"), () =>
        {
            calls.Add("route2");
            return Task.CompletedTask;
        });
        Assert.Equal(["preview1", "preview2"], calls);
        release.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal("route2", calls[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Gpt_ОбщийЛимитКартинокДляОбоихAPI(bool responses)
    {
        var old = new ChatGptClient.ChatTurn("user", "prior", [.. Enumerable.Repeat("data:image/png;base64,OLD1", 8)]);
        var current = new ChatGptClient.ChatTurn("user", "current", [.. Enumerable.Repeat("data:image/png;base64,NEW1", 8)]);
        var json = responses
            ? ChatGptClient.BuildResponsesRequestJson("m", 100, [old], current)
            : ChatGptClient.BuildChatRequestJson("m", 100, [old], current);

        Assert.DoesNotContain("OLD1", json);
        Assert.Equal(8, json.Split("NEW1").Length - 1);
        Assert.Contains("prior", json);
    }

    [Fact]
    public void Gpt_ТекстовыеФайлыИИсторияУчитываютсяВОбщемБюджете()
    {
        var size = ChatInputBudget.TextLimit / 2 + 1;
        var turn = ChatGptClient.PrepareUserTurn("test", [
            new("a.txt", [.. Enumerable.Repeat((byte)'a', size)]),
            new("b.txt", [.. Enumerable.Repeat((byte)'b', size)])]);
        Assert.Contains("aaaaaaaa", turn.Text);
        Assert.DoesNotContain("bbbbbbbb", turn.Text);
        var turns = ChatInputBudget.SelectTurns([new("user", new string('я', size), [])], turn, null);
        Assert.True(turns.Sum(item => System.Text.Encoding.UTF8.GetByteCount(item.Text)) <= ChatInputBudget.TextLimit);
        Assert.Equal(turn.Text, turns[^1].Text);
    }

    [Fact]
    public void Gpt_БюджетИстощаетсяДоЗагрузкиСледующегоВложения()
    {
        var budget = new ChatInputBudget();
        Assert.True(budget.TryAdd(ChatGptClient.MaxInputFileBytes, true));
        Assert.Equal(0, budget.Available(true));
        Assert.Equal(0, budget.Available(false));
    }

    [Fact]
    public void Mentions_ПропускаетАдресаКодИНеоднозначныеИмена()
    {
        var names = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        DiscordMentions.Allow(names, "alex", 1);
        DiscordMentions.Allow(names, "bob", 2);
        DiscordMentions.Allow(names, "Bob", 3);
        DiscordMentions.Allow(names, "bob", 2);
        const string text = "mail@alex.org https://example.org/@alex `@alex` ```@alex``` @bob";
        Assert.Equal(text, DiscordMentions.Restore(text, names).Text);
        Assert.Empty(DiscordMentions.Restore(text, names).Mentioned);
        Assert.Equal("<@1>!", DiscordMentions.Restore("@alex!", names).Text);
    }

    [Fact]
    public void Gpt_ИсточникиНеДублируютсяИНевернаяПозицияНеТеряетСсылку()
    {
        var rendered = ChatGptClient.RenderResponseCitations("test https://a.org/", [
            new() { Type = "url_citation", Url = "https://a.org/", StartIndex = 0, EndIndex = 1 },
            new() { Type = "url_citation", Url = "https://b.org/", StartIndex = 1, EndIndex = 4 },
            new() { Type = "url_citation", Url = "https://c.org/", StartIndex = 400, EndIndex = 401 }]);
        foreach (var host in new[] { "a.org", "b.org", "c.org" })
        {
            Assert.Equal(2, rendered.Split(host).Length);
        }
    }
}
