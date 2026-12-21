using System.Text.Json;
using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Posts;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat;

[Trait("Category", "Offline")]
public class ChatContextTests
{
    private static readonly PostMediaHandler.PostStyle _style = new(
        default, "x", () => "X", () => null, (size, url) => $"{size} {url}");

    [Theory]
    [InlineData("X", "https://x.com/artist/status/123")]
    [InlineData("Telegram", "https://t.me/artist/123")]
    public void КарточкаСГалереейСохраняетАвторствоДатуИТекст(string service, string url)
    {
        var date = new DateTimeOffset(2026, 12, 21, 8, 15, 0, TimeSpan.Zero);
        var post = new SocialPost("Example Artist", "@artist", "Моя\nработа", [], date);
        var card = PostMediaHandler.BuildContainer(post, url, ["art.png"], [], _style);
        var quote = ChatMessageContent.Read("", [], card.Components, "Alice");

        var turn = PrepareUserTurn("Что думаешь?", [new("art.png", [1], IsQuoted: true)],
            new ChatContext("Mewo", "flower", "Mewo", quote.Text, QuotedPosts: quote.Posts));

        Assert.Equal(
            $"[flower]\n[quotes Mewo]\n[quoted post: {service}]\n[quoted shared by: Alice]\n" +
            $"[quoted author: Example Artist (@artist)]\n[quoted url: {url}]\n" +
            "[quoted published: 2026-12-21 08:15:00Z]\n[quoted text: Моя работа]\n" +
            "[quoted images: art.png]\nЧто думаешь?", turn.Text);
        Assert.Single(turn.ImageDataUrls);
    }

    [Theory]
    [InlineData("https://x.com/artist/status/1", "@artist")]
    [InlineData("https://t.me/artist/1", "@artist")]
    [InlineData("https://x.com/i/web/status/1", null)]
    public void КарточкаБезИмениСохраняетИсточник(string url, string? expected)
    {
        var card = PostMediaHandler.BuildContainer(new(null, null, null, [], null), url, ["photo.jpg"], [], _style);
        var post = Assert.Single(ChatMessageContent.Read(null, [], card.Components).Posts);
        Assert.Equal(expected, post.Author);
        Assert.Equal(url, post.Url);
    }

    [Fact]
    public void ГалереяБезПодписиСохраняетСсылкуИАвтора()
    {
        var post = new SocialPost("Gallery", null, null, [], null);
        var card = PostMediaHandler.BuildContainer(post, "https://t.me/gallery/42", ["pic.jpg"], [], _style);
        var quote = ChatMessageContent.Read(null, [], card.Components);
        var parsed = Assert.Single(quote.Posts);
        Assert.Equal("Gallery", parsed.Author);
        Assert.Empty(parsed.Text);
        Assert.Null(parsed.PublishedAt);
        Assert.Null(parsed.SharedBy);
        Assert.Empty(quote.Text);
    }

    [Theory]
    [InlineData("X", "https://x.com/artist/status/123")]
    [InlineData("Telegram", "https://t.me/artist/123")]
    public void ПубликацияВEmbedСохраняетВидимуюПодпись(string service, string url)
    {
        var post = new SocialPost("Artist", "@artist", "Перевод", [], DateTimeOffset.UnixEpoch);
        var embed = PostMediaHandler.BuildEmbed(post, url, "https://example.org/a.png", [], _style);
        var content = ChatMessageContent.Read("Смотри", [embed], []);
        var turn = PrepareUserTurn(content.Text, [], new ChatContext("Mewo", "Alice", Posts: content.Posts));

        Assert.Contains($"[post: {service}]", turn.Text);
        Assert.Contains("[author: Artist]", turn.Text);
        Assert.Contains("[text: Перевод]", turn.Text);
        Assert.Contains($"[url: {url}]", turn.Text);
        Assert.EndsWith("\nСмотри", turn.Text);
        Assert.DoesNotContain("quoted", turn.Text);
    }

    [Fact]
    public void УведомленияБотаНеСтановятсяЧастьюПодписи()
    {
        const string url = "https://x.com/artist/status/1";
        var post = new SocialPost("Artist", "@artist", $"Моя\n\n[работа]({url})", [], null);
        var style = _style with { TooBig = BotMessages.XTooBig };
        var embed = PostMediaHandler.BuildEmbed(post, url, null, ["12 MB"], style, BotMessages.XTranslationTranslatedNote());
        var quote = ChatMessageContent.Read(null, [embed], []);
        Assert.Equal(post.Caption, Assert.Single(quote.Posts).Text);
        Assert.Contains(BotMessages.XTooBig("12 MB", url), quote.Text);
        Assert.Contains(BotMessages.XTranslationTranslatedNote(), quote.Text);
    }

    [Fact]
    public void ОбычныеСообщенияИEmbedПопадаютВТекстИЦитату()
    {
        var embed = new EmbedBuilder().WithAuthor("Автор").WithTitle("Название").WithDescription("Описание")
            .WithUrl("https://example.org").AddField("Цена", "100").WithFooter("Подпись").Build();
        var content = ChatMessageContent.Read("Текст сообщения", [embed], []);
        var turn = PrepareUserTurn("Вопрос", [], new ChatContext("Mewo", "flower", "Alice", content.Text));

        Assert.Empty(content.Posts);
        Assert.Equal("[flower]\n[quotes Alice: \"Текст сообщения Автор Название Описание Цена: 100 Подпись https://example.org\"]\nВопрос", turn.Text);
        Assert.Equal(ChatMessageContent.Read("Описание", [], []).Text,
            ChatMessageContent.Read(null, [new EmbedBuilder().WithDescription("Описание").Build()], []).Text);
    }

    [Fact]
    public void СсылкаВТекстеОбычногоEmbedНеМеняетАвтора()
    {
        var embed = new EmbedBuilder().WithDescription("https://x.com/artist/status/1")
            .WithUrl("https://example.org/?url=https://t.me/artist/1").Build();
        var content = ChatMessageContent.Read(null, [embed], []);
        Assert.Empty(content.Posts);
        Assert.Contains("https://x.com/artist/status/1", content.Text);
    }

    [Fact]
    public void ТекстВКомпонентахБезКарточкиНеТеряется()
    {
        var card = new ComponentBuilderV2().AddComponent(new TextDisplayBuilder().WithContent("Один"))
            .AddComponent(new ContainerBuilder().AddComponent(new TextDisplayBuilder().WithContent("Два"))).Build();
        var content = ChatMessageContent.Read("Начало", [], card.Components);
        Assert.Equal("Начало\nОдин\nДва", content.Text);
        Assert.Empty(content.Posts);
    }

    [Fact]
    public void ВложенияАвтораИЦитатыСОдинаковымИменемСоответствуютПорядкуКартинок()
    {
        var turn = PrepareUserTurn("Сравни", [
            new("pic.png", [1]),
            new("pic.png", [2], IsQuoted: true),
            new("notes.txt", "данные"u8.ToArray(), IsQuoted: true),
            new("clip.mp4", []),
            new("other.mov", [], IsQuoted: true),
            new("large.jpg", [], IsQuoted: true, Omission: "size limit")],
            new ChatContext("Mewo", "flower", "Alice", "Посмотри"));
        Assert.Equal("[flower]\n[quotes Alice: \"Посмотри\"]\n[images: pic.png]\n[videos: clip.mp4]\n" +
            "[quoted images: pic.png]\n[quoted videos: other.mov]\n[quoted files: notes.txt]\n" +
            "[quoted skipped: large.jpg (size limit)]\nСравни\n\n--- quoted file notes.txt ---\nданные\n--- end file ---", turn.Text);
        Assert.Equal(["data:image/png;base64,AQ==", "data:image/png;base64,Ag=="], turn.ImageDataUrls);
    }

    [Fact]
    public void ПоследнееИзображениеБотаНеПодменяетЦитатуИлиПропущенныйФайл()
    {
        var session = new ChatGptSession { LastImage = new([1], "image/png", null) };
        var post = new ChatPost("X", "@artist", "https://x.com/artist/status/1", "Текст", null, null);
        var quote = PrepareUserTurn("Что думаешь?", [], new("Mewo", "Alice", "Mewo", QuotedPosts: [post]));
        var failed = PrepareUserTurn("Что это?", [new("pic.jpg", [], IsQuoted: true, Omission: "download failed")]);
        Assert.Null(ResolveCarryImage(session, quote));
        Assert.Null(ResolveCarryImage(session, failed));
        Assert.Empty(failed.ImageDataUrls);
        Assert.Contains("[quoted skipped: pic.jpg (download failed)]", failed.Text);

        var edit = PrepareUserTurn("Добавь шляпу", [], new("Mewo", "Alice", "Mewo"));
        var request = ChatInputBudget.SelectTurns([], edit, ResolveCarryImage(session, edit));
        Assert.Single(request[0].ImageDataUrls);
        Assert.Equal("[Alice]\n[quotes Mewo]\nДобавь шляпу\n[previous generated image]", request[0].Text);
        Assert.DoesNotContain("previous generated image", edit.Text);
    }

    [Fact]
    public void ИзображениеВложенияНеДублируетсяИзEmbed()
    {
        const string url = "https://example.org/a.jpg";
        const string thumb = "https://example.org/b.jpg";
        var first = new EmbedBuilder().WithImageUrl(url).Build();
        var second = new EmbedBuilder().WithThumbnailUrl(thumb).Build();
        var media = ChatMedia.Read(1, [new(2, url, "a.jpg")], [first, second, second], []);
        Assert.Equal([url, thumb], media.Files.Select(file => file.Url));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ОбаAPIСохраняютРолиДиалогаИПередаютПовторноеИзображениеОдинРаз(bool responses)
    {
        var earlier = PrepareUserTurn("Мой рисунок", [new("art.png", [1])], new("Mewo", "Alice"));
        var latest = PrepareUserTurn("Сравни", [new("art.png", [1], IsQuoted: true)], new("Mewo", "flower", "Alice", "Мой рисунок"));
        var system = BuildSystemPrompt("Mewo");
        ChatTurn[] history = [earlier, new("assistant", "Вижу", [])];
        var json = responses
            ? BuildResponsesRequestJson("m", 100, history, latest, system)
            : BuildChatRequestJson("m", 100, history, latest, system);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var messages = root.GetProperty(responses ? "input" : "messages");
        var first = responses ? 0 : 1;

        Assert.Equal(system, (responses ? root.GetProperty("instructions") : messages[0].GetProperty("content")).GetString());
        Assert.Equal("[Alice]\n[images: art.png]\nМой рисунок", messages[first].GetProperty("content").GetString());
        Assert.Equal("assistant", messages[first + 1].GetProperty("role").GetString());
        Assert.Equal("Вижу", messages[first + 1].GetProperty("content").GetString());
        Assert.Equal("user", messages[first + 2].GetProperty("role").GetString());
        var parts = messages[first + 2].GetProperty("content");
        Assert.Equal(2, parts.GetArrayLength());
        Assert.Equal("[flower]\n[quotes Alice: \"Мой рисунок\"]\n[quoted images: art.png]\nСравни", parts[0].GetProperty("text").GetString());
        Assert.Single(earlier.ImageDataUrls);
    }
}
