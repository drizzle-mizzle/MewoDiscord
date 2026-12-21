using MewoDiscord.Infrastructure;

namespace MewoDiscord.Tests.Infrastructure;

[Trait("Category", "Offline")]
public class BotLoggerTests
{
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
