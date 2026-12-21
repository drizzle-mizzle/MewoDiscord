using MewoDiscord.Infrastructure;

namespace MewoDiscord.Tests.Infrastructure;

[Trait("Category", "Offline")]
public class BotLoggerTests
{
    [Fact]
    public void Журнал_ПовторыОграниченыПоКатегорииБезПродленияОкна()
    {
        var gate = new FailureGate();
        var now = DateTime.UnixEpoch;
        Assert.True(gate.TrySend(FailureKind.XPreview, now));
        Assert.False(gate.TrySend(FailureKind.XPreview, now.AddSeconds(59)));
        Assert.True(gate.TrySend(FailureKind.Storage, now.AddSeconds(59)));
        Assert.True(gate.TrySend(FailureKind.XPreview, now.AddMinutes(1)));
    }

    [Fact]
    public void Журнал_ОдновременныеСбоиДаютОдноУведомление()
    {
        var gate = new FailureGate();
        var sent = 0;
        Parallel.For(0, 20, _ =>
        {
            if (gate.TrySend(FailureKind.Chat, DateTime.UnixEpoch))
            {
                Interlocked.Increment(ref sent);
            }
        });
        Assert.Equal(1, sent);
    }

    [Theory]
    [InlineData("😀")]
    [InlineData("👩‍💻")]
    [InlineData("е\u0301")]
    public void Messages_Журнал_ПереноситГрафемуЦеликом(string ending)
    {
        var prefix = new string('я', 1999);
        Assert.Equal([prefix, ending], BotLogger.SplitMessage(prefix + ending));
    }

    [Fact]
    public void Messages_Журнал_ДелитДлиннуюСтрокуБезПотерь()
    {
        var text = new string('я', 100001);
        var chunks = BotLogger.SplitMessage(text);

        Assert.Equal(51, chunks.Count);
        Assert.All(chunks, chunk => Assert.InRange(chunk.Length, 1, 2000));
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void Messages_Журнал_НеОтправляетПустыеСообщения()
    {
        Assert.Empty(BotLogger.SplitMessage(new string(' ', 4001)));
        Assert.Equal(["конец"], BotLogger.SplitMessage(new string('\n', 5000) + "конец"));
        Assert.Throws<ArgumentOutOfRangeException>(() => BotLogger.SplitMessage("текст", 0));
    }
}
