using MewoDiscord.Commands;
using MewoDiscord.DiscordUi;

namespace MewoDiscord.Tests.Commands;

[Trait("Category", "Offline")]
public class HelpCommandTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Help_УчитываетРольИРежимЧата(bool chat, bool admin)
    {
        var text = HelpCommand.BuildText(chat, admin, history: true, records: true, writer: true, video: true, images: true);

        Assert.InRange(text.Length, 1, 4096);
        Assert.Contains("YouTube", text);
        Assert.DoesNotContain("скача", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(chat, text.Contains("/chatgpt new"));
        Assert.Equal(chat, text.Contains(BotMessages.HelpHistory()));
        Assert.Equal(chat, text.Contains(BotMessages.HelpNote()));
        Assert.Equal(admin, text.Contains("/purge"));
        Assert.Equal(chat && admin, text.Contains("/dossier"));
        Assert.Equal(chat && admin, text.Contains("/chatgpt-auth"));
    }

    [Fact]
    public void Help_СкрываетОтключённыеВозможности()
    {
        var text = HelpCommand.BuildText(chat: true, admin: true, history: false, records: true, writer: true, video: false, images: false);

        Assert.DoesNotContain(BotMessages.HelpHistory(), text);
        Assert.DoesNotContain(BotMessages.HelpRecords(), text);
        Assert.DoesNotContain(BotMessages.HelpNote(), text);
        Assert.DoesNotContain(BotMessages.HelpVideo(), text);
        Assert.DoesNotContain(BotMessages.HelpImages(), text);
        Assert.Contains("/dossier", text);
    }

    [Fact]
    public void Help_БезРолиДляЗаписиОставляетПримерЧтения()
    {
        var text = HelpCommand.BuildText(chat: true, admin: false, history: true, records: true, writer: false, video: true, images: true);

        Assert.Contains(BotMessages.HelpRecords(), text);
        Assert.DoesNotContain(BotMessages.HelpNote(), text);
    }
}
