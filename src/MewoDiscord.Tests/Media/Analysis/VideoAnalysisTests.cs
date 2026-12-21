using System.Text;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Tests.Media.Analysis;

[Collection("media-workspace")]
[Trait("Category", "Offline")]
public class VideoAnalysisTests
{
    [Theory]
    [InlineData("посмотри с 22 по 33 секунду", 22, 33)]
    [InlineData("22-33 сек", 22, 33)]
    [InlineData("00:22–00:33", 22, 33)]
    [InlineData("на 27-й секунде", 27, 27)]
    [InlineData("Посмотри на 22-33 секунде", 22, 33)]
    [InlineData("на 1:24", 84, 84)]
    [InlineData("в самом начале", 0, 5)]
    [InlineData("последние пять секунд", 95, 100)]
    [InlineData("последние 15 секунд", 85, 100)]
    [InlineData("на пару секунд позже", 24, 35)]
    [InlineData("чуть раньше", 20, 31)]
    [InlineData("на 2,5 сек", 2.5, 2.5)]
    public void УточнениеВыбираетВремяОтНачалаРолика(string input, double start, double end)
    {
        Assert.Equal(new VideoWindow(start, end), VideoTimeParser.Parse(input, 100, new VideoWindow(22, 33)));
    }

    [Theory]
    [InlineData("когда вышла последняя серия?")]
    [InlineData("дважды два")]
    [InlineData("видео с 1920x1080")]
    [InlineData("https://x.com/artist/status/123456")]
    [InlineData("в 2026 году")]
    public void ОбычноеЧислоНеЗапускаетПросмотр(string input) =>
        Assert.Null(VideoTimeParser.Parse(input, 100, null));

    [Theory]
    [InlineData("а на втором видео?", 1)]
    [InlineData("ролик 1", 0)]
    [InlineData("видео 12", 11)]
    [InlineData("видео 1:05", null)]
    [InlineData("видео 22-33 сек", null)]
    public void НомерВидеоОтделёнОтВремени(string input, int? expected) =>
        Assert.Equal(expected, VideoTimeParser.Index(input));

    [Fact]
    public void УвеличениеУглаИспользуетПредыдущийМомент()
    {
        var window = VideoTimeParser.Parse("Что написано справа сверху?", 40, new VideoWindow(22, 22));
        Assert.Equal(new VideoWindow(22, 22, "tr"), window);
        Assert.Contains("crop=iw/2:ih/2:iw/2:0", VideoStoryboard.Filters(window!, false, false).Filters);
    }

    [Theory]
    [InlineData("00:70")]
    [InlineData("с 33 до 22 секунды")]
    [InlineData("0-181 сек")]
    [InlineData("на 999 секунде")]
    public void ОшибочныйДиапазонОтклоняется(string input)
    {
        var range = VideoTimeParser.Parse(input, 200, null);
        Assert.NotNull(range);
        Assert.False(range.ValidFor(200));
    }

    [Fact]
    public void РасшифровкаУчитываетПересеченияПоВремени()
    {
        var audio = new AudioAnalysis("transcribed", [
            new(1, 21, "before"), new(21, 23, "inside"), new(25, 26, "Music", true), new(33, 37, "after")]);
        var text = new StringBuilder();
        VideoAnalyzer.AppendAudio(text, audio, new(22, 33));
        Assert.Contains("inside", text.ToString());
        Assert.Contains("[possible sound 00:00:25.000", text.ToString());
        Assert.DoesNotContain("before", text.ToString());
        Assert.DoesNotContain("after", text.ToString());
    }

    [Fact]
    public void КэшОграниченПоВремениИРазмеруИНеУдаляетЧужиеФайлы()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var cache = new VideoCache(temp.FullName, 6);
            var one = new VideoSource(1, 2, "one", false);
            var two = new VideoSource(1, 3, "two", false);
            var now = DateTime.UtcNow;
            var input = Path.Combine(temp.FullName, "input");
            File.WriteAllBytes(input, [1, 2, 3, 4]);
            var cached = cache.Store(one, input, now);
            var other = Path.Combine(Path.GetDirectoryName(cached)!, "other.media");
            File.WriteAllText(other, "keep");
            Assert.Equal(cached, cache.Find(one, now));
            File.WriteAllBytes(input, [1, 2, 3, 4]);
            cache.Store(two, input, now);
            Assert.Null(cache.Find(one, now));
            Assert.NotNull(cache.Find(two, now));
            Assert.Null(cache.Find(two, now + VideoCache.Lifetime + TimeSpan.FromSeconds(1)));
            Assert.True(File.Exists(other));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task АнализЗвукаУчитываетТишинуСмещениеИУборкуPCM()
    {
        var models = Environment.GetEnvironmentVariable("MEWO_TEST_MODELS");
        if (models == null)
        {
            return;
        }

        var temp = Directory.CreateTempSubdirectory();
        try
        {
            using var work = await MediaWorkspace.TryAcquireAsync(TimeSpan.FromSeconds(10), "тест", temp.FullName, 64 << 20);
            Assert.NotNull(work);
            var path = work.PathFor("clip.mp4");
            var generate = await ProcessRunner.RunAsync("ffmpeg", ["-v", "error", "-f", "lavfi", "-i",
                "sine=f=500:duration=2", "-af", "adelay=3000:all=1", "-c:a", "aac", path], TimeSpan.FromSeconds(15));
            Assert.True(generate.Ok, generate.StandardError);
            var silence = await VideoStoryboard.AudioAsync(work, path, new(0, 2), models, true);
            Assert.Equal("silent", silence.Status);
            var signal = await VideoStoryboard.AudioAsync(work, path, new(3, 5), models, true);
            Assert.Contains("no speech detected", signal.Status);
            Assert.Contains(signal.Cues, cue => cue.Sound && cue.Start >= 3 && cue.End <= 5);
            Assert.False(File.Exists(work.PathFor("audio.raw")));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private static readonly string[] _apngOptions = ["-f", "apng"];

    [Theory]
    [InlineData("mp4", false)]
    [InlineData("webm", true)]
    [InlineData("gif", false)]
    [InlineData("apng", false)]
    public async Task ЛокальныйFFmpegСоздаётСеткуИУвеличенныйКадр(string extension, bool portrait)
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var temp = Directory.CreateTempSubdirectory();
        try
        {
            using var work = await MediaWorkspace.TryAcquireAsync(TimeSpan.FromSeconds(5), "тест", temp.FullName, 64 << 20);
            Assert.NotNull(work);
            var path = work.PathFor("clip." + extension);
            var size = portrait ? "180x320" : "320x180";
            var generate = await ProcessRunner.RunAsync("ffmpeg", ["-v", "error", "-f", "lavfi", "-i",
                $"testsrc2=s={size}:r=10:d=4", .. extension == "apng" ? _apngOptions : [], path], TimeSpan.FromSeconds(15));
            Assert.True(generate.Ok, generate.StandardError);
            var view = await VideoAnalyzer.InspectAsync(work, path, new(1, 2, "clip", true), "что видно?", null);
            Assert.NotNull(view.Image);
            Assert.Contains("no audio track", view.Summary);
            var page = await FfmpegRunner.ProbeAsync(work.PathFor("view.jpg"));
            Assert.Equal(portrait ? 540 : 1280, page?.Width);
            Assert.Equal(portrait ? 1368 : 606, page?.Height);

            var interval = await VideoAnalyzer.InspectAsync(work, path, view.Source, "1-3 секунды", null);
            Assert.NotNull(interval.Image);
            Assert.Contains("00:00:01.000", interval.Summary);
            var close = await VideoAnalyzer.InspectAsync(work, path, view.Source, "", new(1.5, 1.5, "tl"));
            Assert.NotNull(close.Image);
            Assert.True(close.Source.Last?.IsFrame);
            Assert.Contains("region tl", close.Summary);
        }
        finally
        {
            temp.Delete(true);
        }
    }
}
