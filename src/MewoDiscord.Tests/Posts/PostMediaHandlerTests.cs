using Discord;

using MewoDiscord.Posts;

namespace MewoDiscord.Tests.Posts;

[Trait("Category", "Offline")]
public class PostMediaHandlerTests
{
    [Fact]
    public void Post_КороткаяПодписьПередаётсяКакЕсть()
    {
        Assert.Equal("первая\nвторая", PostMediaHandler.PrepareCaption("первая\nвторая"));
    }

    [Fact]
    public void Post_ДлиннаяПодписьОбрезается()
    {
        var caption = PostMediaHandler.PrepareCaption(new string('а', 5000));

        Assert.EndsWith("…", caption);
        Assert.Equal(TextDisplayBuilder.MaxContentLength, caption.Length);
    }

    [Theory]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    public void X_ОграничениеОписанияУчитываетСсылкиИОтметкуПеревода(int length)
    {
        const string url = "https://x.com/author/status/1234567890123456789";
        const string note = "-# Переведено на русский";
        var style = new PostMediaHandler.PostStyle(
            default, "x", () => "X", () => null,
            (size, link) => $"Файл размером {size} превышает лимит Discord. [Открыть в X]({link})");
        string[] sizes = ["11 МБ", "12 МБ", "13 МБ"];
        var suffix = string.Concat(sizes.Select(size => "\n\n" + style.TooBig(size, url))) + "\n\n" + note;
        var post = new SocialPost("Автор", "@author", new string('я', length - suffix.Length), [], null);

        var embed = PostMediaHandler.BuildEmbed(post, url, null, sizes, style, note);

        Assert.Equal(Math.Min(length, EmbedBuilder.MaxDescriptionLength), embed.Description.Length);
        Assert.EndsWith(suffix, embed.Description);
        Assert.Equal(length > EmbedBuilder.MaxDescriptionLength, embed.Description.Contains('…'));
    }

    [Fact]
    public void X_ЗаголовокУчитываетДлинуАвтораИСсылки()
    {
        var post = new SocialPost("Автор", "@author", new string('я', 5000), [], null);
        var header = PostMediaHandler.BuildHeaderText(post, "https://x.com/author/status/123");

        Assert.NotNull(header);
        Assert.Equal(TextDisplayBuilder.MaxContentLength, header.Length);
        Assert.EndsWith("…", header);
        Assert.Equal("а…", PostMediaHandler.PrepareCaption("а🐱б", 3));
    }

    [Theory]
    [InlineData("https://x.com/a/status/1", 1, 1, true)]
    [InlineData("https://x.com/a/status/1 https://x.com/b/status/2", 2, 2, true)]
    [InlineData("https://x.com/a/status/1 https://x.com/b/status/2", 2, 1, false)]
    [InlineData("https://x.com/a/status/1 https://youtu.be/dQw4w9WgXcQ", 1, 1, false)]
    [InlineData("https://x.com/a/status/1 youtu.be/dQw4w9WgXcQ", 1, 1, false)]
    [InlineData("https://x.com/a/status/1 https://t.me/channel/2", 1, 1, false)]
    [InlineData("https://x.com/a/status/1 https://example.org", 1, 1, false)]
    [InlineData("https://x.com/a/status/1", 1, 0, false)]
    public void X_ПревьюСкрываютсяТолькоПослеУспехаВсехСсылок(
        string content, int requested, int sent, bool expected)
    {
        Assert.Equal(expected, PostMediaHandler.ShouldSuppressEmbeds(content, requested, sent));
    }

    [Fact]
    public void Post_ЗаголовокСсылаетсяЛогиномАИмяНиже()
    {
        var post = new SocialPost("🐝🇬🇷", "@bee_fumo", "Yuri things..", [], PublishedAt: null);

        var header = PostMediaHandler.BuildHeaderText(post, "https://x.com/bee_fumo/status/1");

        Assert.Equal("### [@bee_fumo](https://x.com/bee_fumo/status/1)\n**🐝🇬🇷**\nYuri things..", header);
    }

    [Fact]
    public void Post_ИмяРавноеЛогинуВторойРазНеПишется()
    {
        var post = new SocialPost("bee_fumo", "@bee_fumo", null, [], PublishedAt: null);

        var header = PostMediaHandler.BuildHeaderText(post, "https://x.com/bee_fumo/status/1");

        Assert.Equal("### [@bee_fumo](https://x.com/bee_fumo/status/1)", header);
    }

    [Fact]
    public void Post_БезЛогинаПодписьюИдётИмя()
    {
        var post = new SocialPost("Тестовый канал", null, null, [], PublishedAt: null);

        var header = PostMediaHandler.BuildHeaderText(post, "https://t.me/test_channel/5");

        Assert.Equal("### [Тестовый канал](https://t.me/test_channel/5)", header);
    }

    [Fact]
    public void Post_ДатаВПодписиУходитМеткойВремени()
    {
        var footer = PostMediaHandler.BuildFooterText(
            "Telegram", icon: null, new DateTimeOffset(2026, 8, 24, 19, 14, 14, TimeSpan.Zero));

        Assert.Equal("-# Telegram • <t:1787598854:f>", footer);
    }

    [Fact]
    public void Post_БезДатыПодписьПрежняя()
    {
        Assert.Equal("-# Telegram", PostMediaHandler.BuildFooterText("Telegram", icon: null, publishedAt: null));
    }

    [Theory]
    [InlineData("Khyle. (@khyleri)", "Khyle. (@khyleri)")]
    [InlineData("🐝🇬🇷 (@bee_fumo)", "@bee_fumo")]
    [InlineData("Anna 🌸 Smith (@anna)", "Anna Smith (@anna)")]
    [InlineData("Тест 👨‍👩‍👧 (@test)", "Тест (@test)")]
    [InlineData("[NASA] (@NASA)", "NASA (@NASA)")]
    [InlineData("(Аня) (@anya)", "(Аня) (@anya)")]
    public void Post_ПодписьСсылкиБезЭмодзи(string author, string expected)
    {
        Assert.Equal(expected, PostMediaHandler.BuildLinkLabel(author));
    }

    [Theory]
    [InlineData("🐝🇬🇷")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Post_ПодписьБезБуквНеСсылка(string? author)
    {
        Assert.Null(PostMediaHandler.BuildLinkLabel(author));
    }

    [Theory]
    [InlineData("https://cdn4.telesco.pe/file/clip.mp4", true, "clip.mp4")]
    [InlineData("https://cdn4.telesco.pe/file/picture.jpg", false, "picture.jpg")]
    [InlineData("https://cdn4.telesco.pe/file/no-extension-token", true, "telegram.mp4")]
    [InlineData("https://cdn4.telesco.pe/file/no-extension-token", false, "telegram.jpg")]
    public void Post_ИмяФайлаБезопасно(string url, bool isVideo, string expected)
    {
        var media = new SocialMedia(url, isVideo, ThumbnailUrl: null);

        Assert.Equal(expected, PostMediaHandler.BuildFileName(media, "telegram"));
    }
}
