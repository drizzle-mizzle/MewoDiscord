using MewoDiscord.Actions;
using MewoDiscord.DiscordUi;
using MewoDiscord.Media;

namespace MewoDiscord.Tests.Media;

[Trait("Category", "Offline")]
public class FfmpegRunnerTests
{
    private static readonly FfmpegRunner.MediaInfo _source = new(1920, 1080, 30);

    private static string Args(
        FfmpegRunner.MediaPlan plan,
        string format = "mp4",
        FfmpegRunner.MediaInfo? info = null,
        FfmpegRunner.MediaLimits? limits = null) =>
        string.Join(' ', FfmpegRunner.BuildArguments(plan, info ?? _source, format, "in.mp4", "out." + format, limits));

    [Fact]
    public void Media_ОбрезкаПоВремениСчитаетсяДлительностью()
    {
        var args = Args(new FfmpegRunner.MediaPlan(Start: 3, End: 7.5));

        Assert.Contains("-ss 3", args);
        Assert.Contains("-t 4.5", args);
    }

    [Fact]
    public void Media_ДлительностьГифкиРежетсяПоПотолку()
    {
        var args = Args(new FfmpegRunner.MediaPlan(Start: 0, End: 300), "gif");

        Assert.Contains($"-t {FfmpegRunner.MaxGifSeconds}", args);
        Assert.DoesNotContain("-t 300", args);
    }

    [Fact]
    public void Media_НеизвестнаяДлительностьНеСнимаетЛимитGif()
    {
        var plan = new FfmpegRunner.MediaPlan("gif", Start: 5);
        var args = Args(plan, "gif", new FfmpegRunner.MediaInfo(640, 480, 0));

        Assert.Contains("-ss 5", args);
        Assert.Contains($"-t {FfmpegRunner.MaxGifSeconds}", args);
    }

    [Theory]
    [InlineData(0, 40, 15, 15)]
    [InlineData(60, 40, 15, 15)]
    [InlineData(10, 40, 10, 0)]
    [InlineData(60, 10, 10, 0)]
    public void Media_ПредупреждениеОбОбрезкеСоответствуетДлинеGif(double seconds, double end, double duration, double warning)
    {
        var plan = new FfmpegRunner.MediaPlan("gif", Start: 0, End: end);
        var clip = FfmpegRunner.ResolveClip(plan, seconds, FfmpegRunner.MaxGifSeconds);

        Assert.NotNull(clip);
        Assert.Equal(duration, clip.Duration);
        Assert.Equal(warning, clip.TruncatedSeconds);
        Assert.Contains($"-t {duration}", Args(plan, "gif", new FfmpegRunner.MediaInfo(640, 480, seconds)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(60)]
    [InlineData(61)]
    public void Media_НачалоОтрезкаДолжноПопадатьВФайл(double start)
    {
        Assert.Null(FfmpegRunner.ResolveClip(new FfmpegRunner.MediaPlan(Start: start), 60, 15));
    }

    [Theory]
    [InlineData(1080, 3840, "-2:1536")]
    [InlineData(3840, 1080, "1536:-2")]
    [InlineData(3072, 4096, "-2:1536")]
    public void Media_КадрДляМоделиОграничиваетсяПоДлиннойСтороне(int width, int height, string scale)
    {
        var info = new FfmpegRunner.MediaInfo(width, height, 0.04);
        var limits = new FfmpegRunner.MediaLimits(FfmpegRunner.MaxStillSeconds, 1536, 0, 1536);

        Assert.Contains("scale=" + scale, Args(new FfmpegRunner.MediaPlan(Width: 1536), "png", info, limits));
        Assert.False(ConvertMedia.FitsModel(info, 1024));
        Assert.True(ConvertMedia.FitsModel(info with { Width = 432, Height = 1536 }, 1024));
    }

    [Fact]
    public void Media_ДлинаСкачанногоВидеоНеРежется()
    {
        var args = Args(
            new FfmpegRunner.MediaPlan(Start: 64, End: 100),
            "mp4",
            new FfmpegRunner.MediaInfo(1920, 1080, 600),
            FfmpegRunner.MediaLimits.Download("mp4", 600));

        Assert.Contains("-ss 64", args);
        Assert.Contains("-t 36", args);
    }

    [Fact]
    public void Media_КонвертацияДлинногоВидеоУсекаетсяПотолком()
    {
        var args = Args(new FfmpegRunner.MediaPlan(), "mp4", new FfmpegRunner.MediaInfo(1920, 1080, 480));

        Assert.Contains("-t 300", args);
    }

    [Theory]
    [InlineData(0.04, "png")]
    [InlineData(0, "png")]
    [InlineData(30, "mp4")]
    public void Media_ФорматПоУмолчаниюЗависитОтНеподвижности(double duration, string expected)
    {
        var format = FfmpegRunner.ResolveFormat(null, "photo.heic", duration >= FfmpegRunner.MaxStillSeconds);

        Assert.Equal(expected, format);
    }

    [Fact]
    public void Media_КропЗажимаетсяВГраницыКадра()
    {
        var clamped = FfmpegRunner.ClampCrop(new FfmpegRunner.CropBox(1800, 1000, 500, 500), _source);

        Assert.NotNull(clamped);
        Assert.Equal(120, clamped.Width);
        Assert.Equal(80, clamped.Height);

        var negative = FfmpegRunner.ClampCrop(new FfmpegRunner.CropBox(-50, -50, 200, 200), _source);
        Assert.NotNull(negative);
        Assert.Equal(0, negative.X);
        Assert.Equal(0, negative.Y);
    }

    [Fact]
    public void Media_КропИдётДоМасштабирования()
    {
        var args = Args(new FfmpegRunner.MediaPlan(Crop: new FfmpegRunner.CropBox(0, 0, 1000, 800), Width: 320));

        var crop = args.IndexOf("crop=", StringComparison.Ordinal);
        var scale = args.IndexOf("scale=", StringComparison.Ordinal);

        Assert.True(crop >= 0 && scale > crop, $"кроп должен идти перед scale: {args}");
    }

    [Fact]
    public void Media_ШиринаГифкиНеПревышаетПотолок()
    {
        var args = Args(new FfmpegRunner.MediaPlan(Width: 4000), "gif");

        Assert.Contains($"scale={FfmpegRunner.MaxGifWidth}:-2", args);
    }

    [Fact]
    public void Media_ГифкаСобираетсяСПалитрой()
    {
        var args = Args(new FfmpegRunner.MediaPlan(Format: "gif"), "gif");

        Assert.Contains("palettegen", args);
        Assert.Contains("paletteuse", args);

        Assert.Contains($"fps={FfmpegRunner.MaxGifFps}", args);
        Assert.Contains("-an", args);
    }

    [Fact]
    public void Media_ЧастотаКадровИдётПередМасштабированием()
    {
        var args = Args(new FfmpegRunner.MediaPlan(Width: 320, Fps: 15));

        var fps = args.IndexOf("fps=", StringComparison.Ordinal);
        var scale = args.IndexOf("scale=", StringComparison.Ordinal);

        Assert.True(fps >= 0 && scale > fps, $"fps должен идти перед scale: {args}");
    }

    [Fact]
    public void Media_ЦветовоеПространствоПриводитсяКYuv420p()
    {
        Assert.Contains("-pix_fmt yuv420p", Args(new FfmpegRunner.MediaPlan(Width: 640)));
        Assert.Contains("+faststart", Args(new FfmpegRunner.MediaPlan(Width: 640)));
    }

    [Fact]
    public void Media_ЗвуковаяДорожкаВырезаетсяБезВидео()
    {
        var args = Args(new FfmpegRunner.MediaPlan(AudioOnly: true, Format: "mp3"), "mp3");

        Assert.Contains("-vn", args);
        Assert.Contains("-map 0:a:0", args);
        Assert.Contains("libmp3lame", args);
        Assert.DoesNotContain("-vf", args);
    }

    [Fact]
    public void Media_РодныйКонтейнерЗвукаКопируетсяБезПерекодирования()
    {
        var withAac = new FfmpegRunner.MediaInfo(
            0,
            0,
            30,
            Audio: new FfmpegRunner.AudioStreamInfo("aac", 2, 44100, 128_000));

        Assert.Equal("m4a", FfmpegRunner.ResolveAudioFormat(null, withAac.Audio));
        Assert.Contains("-c:a copy", Args(new FfmpegRunner.MediaPlan(AudioOnly: true), "m4a", withAac));

        Assert.Null(FfmpegRunner.ResolveAudioFormat("wav", withAac.Audio));
    }

    [Fact]
    public void Media_ПережатиеБезИзмененийКопируетПотоки()
    {
        var args = string.Join(
            ' ',
            FfmpegRunner.BuildEncodeArguments(
                new FfmpegRunner.EncodeSettings(CopyStreams: true),
                new FfmpegRunner.MediaPlan(),
                _source,
                "mp4",
                "in.mp4",
                "out.mp4"));

        Assert.Contains("-c copy", args);
        Assert.DoesNotContain("libx264", args);
    }

    [Fact]
    public void Media_ПережатиеВидеоЦелитсяВБитрейт()
    {
        var args = string.Join(
            ' ',
            FfmpegRunner.BuildEncodeArguments(
                new FfmpegRunner.EncodeSettings(1_500_000, 96_000, 1280, 720, 30),
                new FfmpegRunner.MediaPlan(),
                _source,
                "mp4",
                "in.mp4",
                "out.mp4"));

        Assert.Contains("-b:v 1500000", args);
        Assert.Contains("-b:a 96000", args);
        Assert.Contains("scale=1280:720", args);
        Assert.Contains("fps=30", args);

        Assert.Contains("-i in.mp4", args);
    }

    [Fact]
    public void Media_ФорматБерётсяИзБелогоСписка()
    {
        Assert.Equal("gif", FfmpegRunner.ResolveFormat("gif", "clip.mp4", animated: true));
        Assert.Equal("jpg", FfmpegRunner.ResolveFormat("jpeg", "clip.mp4", animated: true));

        Assert.Equal("mp4", FfmpegRunner.ResolveFormat(null, "clip.mp4", animated: true));
        Assert.Equal("webp", FfmpegRunner.ResolveFormat(null, "pic.webp", animated: false));

        Assert.Equal("mp4", FfmpegRunner.ResolveFormat(null, "clip.mov", animated: true));
        Assert.Equal("mp4", FfmpegRunner.ResolveFormat(null, "clip.mkv", animated: true));
        Assert.Equal("png", FfmpegRunner.ResolveFormat(null, "photo.heic", animated: false));

        Assert.Null(FfmpegRunner.ResolveFormat("exe", "clip.mp4", animated: true));
        Assert.Null(FfmpegRunner.ResolveFormat("../../etc/passwd", "clip.mp4", animated: true));
    }

    [Fact]
    public void Media_ОтсутствиеОтветаОтличаетсяОтПустогоПлана()
    {
        var (Plan, Error) = MediaPlanParser.ParseAnswer(" ");
        var empty = MediaPlanParser.ParseAnswer("{}");
        var operation = MediaPlanParser.ParseAnswer("""{"crop":{"x":1,"y":2,"w":10,"h":20}}""");

        Assert.Null(Plan);
        Assert.Equal(BotMessages.MediaPlanFailed(), Error);
        Assert.Null(empty.Error);
        Assert.True(empty.Plan?.IsEmpty);
        Assert.Null(operation.Error);
        Assert.Equal(new FfmpegRunner.CropBox(1, 2, 10, 20), operation.Plan?.Crop);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[{}]")]
    [InlineData("текст {}")]
    [InlineData("""{"crop":{"x":1}}""")]
    [InlineData("""{"start":"NaN"}""")]
    [InlineData("""{"width":"x"}""")]
    [InlineData("""{"format":null}""")]
    [InlineData("""{"audio":false}""")]
    [InlineData("""{"unexpected":true}""")]
    public void Media_ОшибкаПланаНеЗапускаетГенерациюИлиСкачивание(string answer)
    {
        var (plan, error) = MediaPlanParser.ParseAnswer(answer);

        Assert.Null(plan);
        Assert.Equal(BotMessages.MediaPlanInvalid(), error);
    }

    [Fact]
    public void Media_ПланРазбираетсяИзОтветаМодели()
    {
        var plan = MediaPlanParser.Parse("""
            ```json
            {"format":"gif","start":2,"end":6,"crop":{"x":10,"y":20,"w":300,"h":200},"width":480,"fps":15}
            ```
            """);

        Assert.NotNull(plan);
        Assert.Equal("gif", plan.Format);
        Assert.Equal(2, plan.Start);
        Assert.Equal(6, plan.End);
        Assert.Equal(480, plan.Width);
        Assert.Equal(15, plan.Fps);
        Assert.NotNull(plan.Crop);
        Assert.Equal(300, plan.Crop.Width);
    }

    [Fact]
    public void Media_ЧислаСтрокойТожеПонимаются()
    {
        var plan = MediaPlanParser.Parse("""{"start":"1.5","width":"320"}""");

        Assert.NotNull(plan);
        Assert.Equal(1.5, plan.Start);
        Assert.Equal(320, plan.Width);
    }

    [Fact]
    public void Media_ЗвуковойПланУзнаётся()
    {
        Assert.True(MediaPlanParser.Parse("""{"audio":true}""")!.AudioOnly);
        Assert.True(MediaPlanParser.Parse("""{"audio":"true"}""")!.AudioOnly);
        Assert.False(MediaPlanParser.Parse("""{"audio":false}""")!.AudioOnly);
        Assert.False(MediaPlanParser.Parse("{}")!.AudioOnly);
    }

    [Fact]
    public void Media_ТолькоОбрезкаОтличаетсяОтОстальныхПланов()
    {
        Assert.True(new FfmpegRunner.MediaPlan(Start: 5, End: 10).IsTrimOnly);
        Assert.False(new FfmpegRunner.MediaPlan(Start: 5, End: 10, Format: "gif").IsTrimOnly);
        Assert.False(new FfmpegRunner.MediaPlan(Start: 5, AudioOnly: true).IsTrimOnly);
        Assert.False(new FfmpegRunner.MediaPlan().IsTrimOnly);
    }

    [Fact]
    public void Media_ПустойИлиБитыйПланНеВыполняется()
    {
        Assert.True(MediaPlanParser.Parse("{}")!.IsEmpty);
        Assert.Null(MediaPlanParser.Parse("не понял, о чём речь"));
        Assert.Null(MediaPlanParser.Parse("{битый json"));
        Assert.False(new FfmpegRunner.MediaPlan(Format: "gif").IsEmpty);
        Assert.False(new FfmpegRunner.MediaPlan(AudioOnly: true).IsEmpty);
    }

    [Fact]
    public void Media_РазмерыЧитаютсяИзОтветаFfprobe()
    {
        var info = FfmpegRunner.ParseProbe("""
            {"programs":[],"streams":[{"width":640,"height":480}],"format":{"duration":"12.500000"}}
            """);

        Assert.NotNull(info);
        Assert.Equal(640, info.Width);
        Assert.Equal(480, info.Height);
        Assert.Equal(12.5, info.DurationSeconds);

        Assert.Null(FfmpegRunner.ParseProbe("""{"streams":[]}"""));
    }

    [Fact]
    public void Media_ПотокиЧитаютсяИзОтветаFfprobe()
    {
        var info = FfmpegRunner.ParseProbe("""
            {"streams":[
              {"codec_type":"video","codec_name":"h264","width":1920,"height":1080,
               "avg_frame_rate":"30000/1001","bit_rate":"4500000"},
              {"codec_type":"audio","codec_name":"aac","channels":2,"sample_rate":"44100","bit_rate":"128000"}],
             "format":{"duration":"61.5","bit_rate":"4628000","format_name":"mov,mp4,m4a","size":"35000000"}}
            """);

        Assert.NotNull(info);
        Assert.NotNull(info.Video);
        Assert.Equal("h264", info.Video.Codec);
        Assert.Equal(4_500_000, info.Video.BitrateBps);

        Assert.Equal(29.97, info.Video.Fps, 2);

        Assert.NotNull(info.Audio);
        Assert.Equal("aac", info.Audio.Codec);
        Assert.Equal(2, info.Audio.Channels);
        Assert.Equal(128_000, info.Audio.BitrateBps);
        Assert.Equal(35_000_000, info.SizeBytes);
    }

    [Fact]
    public void Media_ОбложкаЗвуковогоФайлаНеСчитаетсяВидео()
    {
        var info = FfmpegRunner.ParseProbe("""
            {"streams":[
              {"codec_type":"video","codec_name":"mjpeg","width":600,"height":600,"avg_frame_rate":"0/0"},
              {"codec_type":"audio","codec_name":"mp3","channels":2,"sample_rate":"44100","bit_rate":"192000"}],
             "format":{"duration":"180.0","format_name":"mp3","size":"4320000"}}
            """);

        Assert.NotNull(info);
        Assert.Null(info.Video);
        Assert.NotNull(info.Audio);
        Assert.Equal(0, info.Width);
    }

    [Fact]
    public void Media_БитрейтВидеоДостаётсяИзКонтейнераЕслиЕгоНетУПотока()
    {
        var info = FfmpegRunner.ParseProbe("""
            {"streams":[
              {"codec_type":"video","codec_name":"vp9","width":1280,"height":720,"avg_frame_rate":"30/1"},
              {"codec_type":"audio","codec_name":"opus","channels":2,"sample_rate":"48000","bit_rate":"128000"}],
             "format":{"duration":"100.0","format_name":"matroska,webm","size":"12500000"}}
            """);

        Assert.NotNull(info);
        Assert.NotNull(info.Video);

        Assert.Equal(872_000, info.Video.BitrateBps);
    }
}
