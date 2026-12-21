using MewoDiscord.Voice;

namespace MewoDiscord.Tests.Voice;

/// <summary>
/// Автономные проверки правила подавления уведомлений о коротких разговорах.
/// </summary>
[Trait("Category", "Offline")]
public class GeneralChatRelayTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(59.999, true)]
    [InlineData(60, false)]
    [InlineData(61, false)]
    public void Events_ДлительностьРазговораОпределяетПодавление(double seconds, bool expected)
    {
        var startedAt = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

        var suppress = GeneralChatRelay.ShouldSuppressEnd(startedAt, startedAt.AddSeconds(seconds));

        Assert.Equal(expected, suppress);
    }

    [Fact]
    public void Events_БезСтартовогоСообщенияЗавершениеСохраняется()
    {
        var endedAt = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

        var suppress = GeneralChatRelay.ShouldSuppressEnd(null, endedAt);

        Assert.False(suppress);
    }
}
