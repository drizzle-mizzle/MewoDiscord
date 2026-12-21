using MewoDiscord.Actions;
using MewoDiscord.Media;

namespace MewoDiscord.Tests.Actions;

[Trait("Category", "Offline")]
public class DownloadVideoTests
{
    [Theory]
    [InlineData(100, 100)]
    [InlineData(109, 100)]
    [InlineData(91, 100)]
    [InlineData(11, 10)]
    [InlineData(9, 10)]
    [InlineData(5, 0)]
    public void Media_ДлительностьСчитаетсяСовпавшей(double actual, double expected)
    {
        Assert.True(DownloadVideo.DurationMatches(actual, expected));
    }

    [Theory]
    [InlineData(50, 100)]
    [InlineData(200, 100)]
    [InlineData(7, 10)]
    public void Media_ДлительностьСчитаетсяРазошедшейся(double actual, double expected)
    {
        Assert.False(DownloadVideo.DurationMatches(actual, expected));
    }

    [Fact]
    public void Media_ОтрезокИзМанифестаЖдётПолнуюДлительность()
    {
        var expected = DownloadVideo.ExpectedSeconds(hasSection: true, manifest: true, fullSeconds: 600, outputSeconds: 30);

        Assert.Equal(600, expected);
        Assert.True(DownloadVideo.DurationMatches(600, expected));
    }

    [Fact]
    public void Media_ОбычныйОтрезокЖдётДлинуОтрезка()
    {
        var expected = DownloadVideo.ExpectedSeconds(hasSection: true, manifest: false, fullSeconds: 600, outputSeconds: 30);

        Assert.Equal(30, expected);
    }

    [Fact]
    public void Media_БезОтрезкаЖдётсяВесьРолик()
    {
        Assert.Equal(600, DownloadVideo.ExpectedSeconds(hasSection: false, manifest: true, fullSeconds: 600, outputSeconds: 600));
    }

    [Fact]
    public void Media_ОтрезокБезГраницНеОтрезок()
    {
        Assert.Null(DownloadVideo.ResolveSection(new FfmpegRunner.MediaPlan(), 100));
    }

    [Fact]
    public void Media_ОтрезокЗажимаетсяВДлительность()
    {
        var section = DownloadVideo.ResolveSection(new FfmpegRunner.MediaPlan(Start: 10, End: 500), 100);

        Assert.NotNull(section);
        Assert.Equal(10, section.Value.Start);
        Assert.Equal(100, section.Value.End);
    }

    [Fact]
    public void Media_ТолькоНачалоОтрезкаДоводитсяДоКонцаРолика()
    {
        var section = DownloadVideo.ResolveSection(new FfmpegRunner.MediaPlan(Start: 30), 100);

        Assert.NotNull(section);
        Assert.Equal(30, section.Value.Start);
        Assert.Equal(100, section.Value.End);
    }

    [Fact]
    public void Media_ТолькоКонецОтрезкаСчитаетсяОтНачала()
    {
        var section = DownloadVideo.ResolveSection(new FfmpegRunner.MediaPlan(End: 30), 100);

        Assert.NotNull(section);
        Assert.Equal(0, section.Value.Start);
        Assert.Equal(30, section.Value.End);
    }

    [Fact]
    public void Media_ПеревёрнутыйОтрезокОтбрасывается()
    {
        Assert.Null(DownloadVideo.ResolveSection(new FfmpegRunner.MediaPlan(Start: 80, End: 20), 100));
    }

    [Fact]
    public void Media_НачалоЗаКонцомРоликаОтклоняется()
    {
        Assert.Null(DownloadVideo.ResolveSection(new FfmpegRunner.MediaPlan(Start: 500), 100));
    }

    [Theory]
    [InlineData("https", 20, true)]
    [InlineData("https", 7200, false)]
    [InlineData("m3u8_native", 20, false)]
    [InlineData("http_dash_segments", 20, false)]
    public void Media_ЛимитПоВремениУчитываетСпособСкачивания(string protocol, double seconds, bool allowed)
    {
        var format = new YtDlpRunner.FormatInfo("mp4", "avc1", "aac", 720, 90_000_000, true, protocol);
        var meta = new YtDlpRunner.VideoMeta("id", "name", 7200, false, null, 0, [format]);

        var (choice, error) = DownloadVideo.ChooseDownload(meta, seconds, 3600, 50_000_000, 100_000_000);

        Assert.Equal(allowed, choice != null);
        Assert.Equal(allowed, error == null);
    }

    [Fact]
    public void Media_ДляКороткогоОтрезкаДлинногоВидеоВыбираетсяПрямойПоток()
    {
        var manifest = new YtDlpRunner.FormatInfo("mp4", "avc1", "aac", 720, 1_000_000, true, "m3u8_native");
        var direct = manifest with { Protocol = "https", Bytes = 90_000_000 };
        var meta = new YtDlpRunner.VideoMeta("id", "name", 7200, false, null, 0, [manifest, direct]);

        var (choice, error) = DownloadVideo.ChooseDownload(meta, 20, 3600, 50_000_000, 100_000_000);

        Assert.Null(error);
        Assert.NotNull(choice);
        Assert.False(choice.Manifest);
        Assert.Equal(250_000, choice.EstimatedBytes);
    }

    [Theory]
    [InlineData("Обычное видео", "Обычное видео.mp4")]
    [InlineData("а/б\\в:г*д?е\"ж<з>и|к", "абвгдежзик.mp4")]
    [InlineData("////", "video.mp4")]
    [InlineData("", "video.mp4")]
    public void Media_ИмяФайлаВидеоБезопасно(string title, string expected)
    {
        Assert.Equal(expected, DownloadVideo.SafeName(title));
    }

    [Fact]
    public void Media_ДлинноеНазваниеРоликаОбрезается()
    {
        var name = DownloadVideo.SafeName(new string('я', 300));

        Assert.EndsWith(".mp4", name);
        Assert.True(name.Length < 100);
    }

    [Theory]
    [InlineData("gif", MediaShrink.ShrinkKind.Gif)]
    [InlineData("mp3", MediaShrink.ShrinkKind.Audio)]
    [InlineData("opus", MediaShrink.ShrinkKind.Audio)]
    [InlineData("mp4", MediaShrink.ShrinkKind.Video)]
    [InlineData("webm", MediaShrink.ShrinkKind.Video)]
    public void Media_ВидРезультатаОпределяетсяПоФормату(string format, MediaShrink.ShrinkKind expected)
    {
        Assert.Equal(expected, DownloadVideo.ResolveKind(format));
    }
}
