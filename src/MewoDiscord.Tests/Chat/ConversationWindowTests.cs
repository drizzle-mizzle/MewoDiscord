using MewoDiscord.Chat;

namespace MewoDiscord.Tests.Chat;

[Trait("Category", "Offline")]
public class ConversationWindowTests
{
    private static readonly DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    [Fact]
    public void ДвеПопыткиНаОтветСУчетомАвтораИВремени()
    {
        var window = new ConversationWindow(10, 1, _now, "Ответ");
        Assert.False(window.TryCandidate(10, 1, _now, "старое", false));
        Assert.False(window.TryCandidate(11, 2, _now, "понятно", false));
        Assert.True(window.TryCandidate(12, 1, _now, "объясни подробнее", false));
        Assert.False(window.TryCandidate(13, 1, _now, "а почему?", false));
    }

    [Theory]
    [InlineData(1, 181, "почему?", false, false)]
    [InlineData(1, 90, "уточни", false, true)]
    [InlineData(2, 90, "почему?", false, false)]
    [InlineData(2, 20, "почему?", false, true)]
    [InlineData(1, 5, "почему?", true, false)]
    [InlineData(1, 5, "https://example.org", false, false)]
    [InlineData(1, 5, "/chatgpt new", false, false)]
    public void ОтборКандидатов(ulong sender, int seconds, string text, bool other, bool expected)
    {
        var window = new ConversationWindow(10, 1, _now, "ответ");
        Assert.Equal(expected, window.TryCandidate(11, sender, _now.AddSeconds(seconds), text, other));
    }

    [Theory]
    [InlineData(" Да\n", true)]
    [InlineData("нет", false)]
    [InlineData("давай", false)]
    [InlineData("", false)]
    public async Task НужноОднозначноеПодтверждение(string decision, bool expected)
    {
        var window = new ConversationWindow(10, 1, _now, new string('x', 5000));
        string? input = null;
        var result = await window.ConfirmAsync(1, "why?", (prompt, _) =>
        {
            input = prompt;
            return Task.FromResult(decision);
        }, CancellationToken.None);
        Assert.Equal(expected, result);
        Assert.Contains("why?", input);
        Assert.True(input!.Length < 2000);
        Assert.False(await window.ConfirmAsync(1, "why?", (_, _) => throw new TimeoutException(), CancellationToken.None));
    }
}
