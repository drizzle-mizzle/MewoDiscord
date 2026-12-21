using MewoDiscord.Chat.History;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class ReportLayoutTests
{
    [Fact]
    public void ЗаголовкиПоМестнымМесяцамУпорядоченыИНеДублируются()
    {
        const string answer = """
            ### 2026-01
            - **Итог.** Готово.
            ### 2025-12
            - [Начало](https://discord.com/channels/1/2/3)
            ### 2026-01
            - Договорились встретиться.
            """;
        const string expected = """
            ### Декабрь 2025
            - [Начало](https://discord.com/channels/1/2/3)

            ### Январь 2026
            - **Итог.** Готово.
            - Договорились встретиться.
            """;

        Assert.Equal(expected.ReplaceLineEndings("\n"),
            ReportLayout.Sections(answer.ReplaceLineEndings("\r\n"), ["2025-12", "2026-01"]));
    }

    [Theory]
    [InlineData("### Утро\n- Читали.\n### Вечер\n- Обсудили.")]
    [InlineData("### 2025-11\n- Вне периода.")]
    [InlineData("Больше всего сообщений у Alex.")]
    public void ДругойФорматНеПереписывается(string answer) =>
        Assert.Equal(answer, ReportLayout.Sections(answer, ["2025-12", "2026-01"]));

    [Fact]
    public void ЗаголовокПереходитВСледующееСообщениеВместеСТекстом()
    {
        var first = new string('а', 1970);
        const string second = "### Октябрь 2026\n- **Встреча.** Согласовали дату.";
        Assert.Equal([first, second], ReportLayout.Split(first + "\n\n" + second));
    }

    [Fact]
    public void ВремяВПодписиОстаётсяМестным() =>
        Assert.Equal("21.12.2026 20:40", ReportLayout.Timestamp("2026-12-21 20:40:57 +03:00"));
}
