using MewoDiscord.Posts.YouTube;

namespace MewoDiscord.Tests.Posts.YouTube;

[Trait("Category", "Offline")]
public class YoutubeLinksTests
{
    private const string Id = "dQw4w9WgXcQ";

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("http://youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://m.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ")]
    [InlineData("youtu.be/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/live/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/embed/dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?si=AbCdEfGhIjKl")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=42s")]
    [InlineData("https://www.youtube.com/watch?list=PLabcdefgh&v=dQw4w9WgXcQ")]
    [InlineData("<https://youtu.be/dQw4w9WgXcQ>")]
    [InlineData("[клип](https://youtu.be/dQw4w9WgXcQ)")]
    [InlineData("вот тут https://youtu.be/dQw4w9WgXcQ смотри")]
    public void Media_СсылкаНаYoutubeНаходитсяВЛюбомФормате(string text)
    {
        Assert.Equal(Id, YoutubeLinks.FirstVideoId(text));
    }

    [Theory]
    [InlineData("https://www.youtube.com/@somechannel")]
    [InlineData("https://www.youtube.com/playlist?list=PLabcdefghijklmnop")]
    [InlineData("https://notyoutube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/short")]
    [InlineData("https://vimeo.com/123456789")]
    [InlineData("просто текст без ссылок")]
    public void Media_ЧужиеИНеполныеСсылкиНеЛовятся(string text)
    {
        Assert.Null(YoutubeLinks.FirstVideoId(text));
    }

    [Fact]
    public void Media_ИдентификаторНеПродолжаетсяЗаОдиннадцатьСимволов()
    {
        Assert.Null(YoutubeLinks.FirstVideoId("https://www.youtube.com/watch?v=dQw4w9WgXcQEXTRA"));
    }

    [Fact]
    public void Media_ВсеВидеоИзТекстаБезПовторов()
    {
        const string text =
            "https://youtu.be/dQw4w9WgXcQ и ещё https://www.youtube.com/shorts/_-abcDEF123, "
            + "снова первое youtube.com/watch?v=dQw4w9WgXcQ&t=42s и третье https://youtu.be/aaaaaaaaaaa "
            + "и четвёртое https://youtu.be/bbbbbbbbbbb";

        Assert.Equal(["dQw4w9WgXcQ", "_-abcDEF123", "aaaaaaaaaaa"], YoutubeLinks.VideoIds(text, 3));
        Assert.Empty(YoutubeLinks.VideoIds("https://www.youtube.com/@somechannel", 3));
    }

    [Theory]
    [InlineData("dQw4w9WgXcQ", true)]
    [InlineData("_-abcDEF123", true)]
    [InlineData("dQw4w9WgXc", false)]
    [InlineData("dQw4w9WgXcQQ", false)]
    [InlineData("../../etc/p", false)]
    [InlineData("-f arbitrary", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Media_ИдентификаторВидеоВалидируется(string? id, bool expected)
    {
        Assert.Equal(expected, YoutubeLinks.IsValidVideoId(id));
    }

    [Fact]
    public void Media_АдресДляСтатистикиНеВключаетПлейлистИВремя()
    {
        var id = YoutubeLinks.FirstVideoId("https://youtu.be/dQw4w9WgXcQ?si=abc&list=PLevil");

        Assert.NotNull(id);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", YoutubeLinks.WatchUrl(id));
    }
}
