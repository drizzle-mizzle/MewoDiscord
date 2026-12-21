using MewoDiscord.Media;

namespace MewoDiscord.Tests.Media;

[Trait("Category", "Offline")]
public class MediaShrinkTests
{
    private const long TenMb = 10L * 1024 * 1024;

    private static readonly FfmpegRunner.MediaInfo _fullHd = new(
        1920,
        1080,
        3600,
        Video: new FfmpegRunner.VideoStreamInfo("h264", 1920, 1080, 30, 4_000_000),
        Audio: new FfmpegRunner.AudioStreamInfo("aac", 2, 44100, 128_000));

    [Fact]
    public void Media_ЦелевойБитрейтСчитаетсяИзРазмераИДлины()
    {
        var plan = MediaShrink.PlanVideo(_fullHd, 36, TenMb);

        Assert.NotNull(plan);
        Assert.InRange(plan.VideoBitrateBps + plan.AudioBitrateBps, 2_200_000, 2_400_000);

        Assert.Equal(720, plan.Height);
        Assert.Equal(1280, plan.Width);
        Assert.Equal(30, plan.Fps);
    }

    [Fact]
    public void Media_РазрешениеПадаетВместеСБитрейтом()
    {
        var plan = MediaShrink.PlanVideo(_fullHd, 600, 25L * 1024 * 1024);

        Assert.NotNull(plan);

        Assert.True(plan.Height <= 480, $"ожидалось не выше 480p, получено {plan.Height}p");
        Assert.True(plan.Height > 0);

        Assert.Equal(0, plan.Width % 2);
        Assert.Equal(0, plan.Height % 2);
    }

    [Fact]
    public void Media_ЧастотаКадровНеВышеТридцати()
    {
        var sixty = _fullHd with
        {
            Video = new FfmpegRunner.VideoStreamInfo("h264", 1920, 1080, 60, 8_000_000)
        };

        var plan = MediaShrink.PlanVideo(sixty, 36, TenMb);

        Assert.NotNull(plan);

        Assert.Equal(30, plan.Fps);
    }

    [Fact]
    public void Media_СлишкомДлинноеВидеоНеЖмётся()
    {
        Assert.Null(MediaShrink.PlanVideo(_fullHd, 10800, TenMb));
        Assert.False(MediaShrink.CanFitVideo(10800, TenMb));

        Assert.True(MediaShrink.CanFitVideo(36, TenMb));
    }

    [Fact]
    public void Media_СледующаяПопыткаКорректируетсяПоФакту()
    {
        var previous = new FfmpegRunner.EncodeSettings(3_000_000, 128_000, 1280, 720, 30);
        var next = MediaShrink.CorrectVideo(previous, 14L * 1024 * 1024, TenMb, _fullHd);

        Assert.NotNull(next);

        Assert.InRange(next.VideoBitrateBps, 2_000_000, 2_200_000);
    }

    [Fact]
    public void Media_ДикийЗамерНеУтаскиваетСледующийКруг()
    {
        var previous = new FfmpegRunner.EncodeSettings(3_000_000, 128_000, 1280, 720, 30);
        var next = MediaShrink.CorrectVideo(previous, 100L * 1024 * 1024, TenMb, _fullHd);

        Assert.NotNull(next);

        Assert.InRange(next.VideoBitrateBps, 1_400_000, 1_500_000);
    }

    [Fact]
    public void Media_ГифкаУменьшаетсяСначалаПоЧастотеКадров()
    {
        var gif = new FfmpegRunner.MediaInfo(
            640,
            360,
            10,
            Video: new FfmpegRunner.VideoStreamInfo("gif", 640, 360, 20, 0));

        var half = MediaShrink.Plan(MediaShrink.ShrinkKind.Gif, gif, 10, 8L * 1024 * 1024, 20L * 1024 * 1024);

        Assert.NotNull(half);
        Assert.Equal(640, half.Width);
        Assert.True(half.Fps < 20);
    }

    [Fact]
    public void Media_ГифкаОтдаётШиринуПоследней()
    {
        var gif = new FfmpegRunner.MediaInfo(
            640,
            360,
            10,
            Video: new FfmpegRunner.VideoStreamInfo("gif", 640, 360, 20, 0));

        var deep = MediaShrink.Plan(MediaShrink.ShrinkKind.Gif, gif, 10, 8L * 1024 * 1024, 40L * 1024 * 1024);

        Assert.NotNull(deep);
        Assert.Equal(MediaShrink.MinGifFps, deep.Fps);
        Assert.True(deep.Colors is > 0 and <= 64);
        Assert.True(deep.Width < 640);
        Assert.True(deep.Width >= MediaShrink.MinGifWidth);
    }

    [Fact]
    public void Media_ГифкаНижеПоловДальшеНеЖмётся()
    {
        var previous = new FfmpegRunner.EncodeSettings(Width: MediaShrink.MinGifWidth, Fps: MediaShrink.MinGifFps, Colors: 32);

        Assert.Null(MediaShrink.Correct(
            MediaShrink.ShrinkKind.Gif,
            previous,
            20L * 1024 * 1024,
            1L * 1024 * 1024,
            new FfmpegRunner.MediaInfo(640, 360, 10)));
    }

    [Fact]
    public void Media_ЗвукСчитаетсяТочно()
    {
        var plan = MediaShrink.PlanAudio(300, 8L * 1024 * 1024);

        Assert.NotNull(plan);
        Assert.Equal(128_000, plan.AudioBitrateBps);
        Assert.Equal(2, plan.Channels);
    }

    [Fact]
    public void Media_ЗвукНеОпускаетсяНижеПорога()
    {
        Assert.Null(MediaShrink.PlanAudio(10800, 8L * 1024 * 1024));
    }

    [Fact]
    public void Media_КругЗвукаОбязанБытьШагомВниз()
    {
        var previous = new FfmpegRunner.EncodeSettings(AudioBitrateBps: 128_000, Channels: 2);

        var next = MediaShrink.Correct(
            MediaShrink.ShrinkKind.Audio,
            previous,
            10L * 1024 * 1024,
            8L * 1024 * 1024,
            new FfmpegRunner.MediaInfo(0, 0, 300));

        Assert.NotNull(next);
        Assert.True(next.AudioBitrateBps < previous.AudioBitrateBps);
    }
}
