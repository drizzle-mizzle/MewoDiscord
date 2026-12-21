using System.Text.Json;
using MewoDiscord.Chat;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Tests.Media.Analysis;

[Trait("Category", "Offline")]
public class MusicRecognizerTests
{
    private const string Match = """{"artist":"Artist","title":"Song"}""";
    private const int Second = 64000;

    [Theory]
    [InlineData(0, 4, 0)]
    [InlineData(9, 15, 7)]
    [InlineData(17, 20, 10)]
    public async Task ОтрывокОграниченДесятьюСекундамиИГраницамиЗвука(int start, int end, int offset)
    {
        var path = Path.GetTempFileName();
        try
        {
            var data = new byte[20 * Second];
            data[offset * Second] = 77;
            await File.WriteAllBytesAsync(path, data);
            var analysis = new AudioAnalysis("ok", [new(0, 20, "Music"), new(1, 2, "Music", true),
                new(start, end, "Background music", true)]);
            var sample = await MusicSample.ExtractAsync(path, analysis, 30);
            Assert.NotNull(sample);
            Assert.Equal(30 + offset, sample.Start);
            Assert.Equal(40 + offset, sample.End);
            Assert.Equal(10 * Second, sample.Pcm.Length);
            Assert.Equal(77, sample.Pcm[0]);
            var serialized = JsonSerializer.Serialize(analysis with { Sample = sample });
            Assert.DoesNotContain("Sample", serialized);
            Assert.True(serialized.Length < 1000);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task СловоMusicВРасшифровкеИМимолётныйЗвукНеЗапускаютРаспознавание()
    {
        var analysis = new AudioAnalysis("ok", [new(0, 10, "Music"), new(0, 1, "Music", true), new(1, 10, "Speech", true)]);
        Assert.Null(await MusicSample.ExtractAsync("unused", analysis, 0));
    }

    [Theory]
    [InlineData(Match, "Artist — Song")]
    [InlineData("{}", null)]
    public async Task ПовторныйПросмотрИспользуетИСовпадениеИОтрицательныйОтвет(string json, string? expected)
    {
        var calls = 0;
        var recognizer = new MusicRecognizer(_ =>
        {
            calls++;
            return Task.FromResult(json);
        });
        Assert.Equal(expected, await recognizer.IdentifyAsync(new(0, 10, [1, 2, 3])));
        Assert.Equal(expected, await recognizer.IdentifyAsync(new(10, 20, [1, 2, 3])));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ТаймаутНеЛомаетАнализИНеВызываетСериюПовторов()
    {
        var calls = 0;
        var recognizer = new MusicRecognizer(_ =>
        {
            calls++;
            throw new TimeoutException();
        });
        Assert.Null(await recognizer.IdentifyAsync(new(0, 10, [1])));
        Assert.Null(await recognizer.IdentifyAsync(new(10, 20, [2])));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ЗаХодОтправляетсяНеБолееОдногоОтпечатка()
    {
        var calls = 0;
        var recognizer = new MusicRecognizer(_ =>
        {
            calls++;
            return Task.FromResult(Match);
        });
        var turn = new VideoTurn(new(_ => throw new InvalidOperationException()), null, music: recognizer);
        Assert.Contains("[music match 00:00:02.000–00:00:12.000: Artist — Song]",
            await turn.MusicNoteAsync(new(2, 12, [1, 2])));
        Assert.Empty(await turn.MusicNoteAsync(new(20, 30, [3, 4])));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void МетаданныеПесниНеСоздаютСлужебныхСтрок()
    {
        Assert.Equal("A — Song (video)", MusicRecognizer.Parse("""{"artist":"A","title":"Song\n[video]"}"""));
        Assert.Null(MusicRecognizer.Parse("""{"artist":"","title":"Song"}"""));
    }

    [Fact]
    public async Task ДвоичныйВводПередаётсяБезПотерьИЗакрывается()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var result = await ProcessRunner.RunAsync("ffmpeg", ["-v", "error", "-f", "f32le", "-ar", "16000", "-ac", "1",
            "-i", "pipe:0", "-c:a", "copy", "-f", "md5", "-"], TimeSpan.FromSeconds(5), standardInput: new byte[10 * Second]);
        Assert.True(result.Ok, result.StandardError);
        Assert.Equal("MD5=495776d9b24b9851566c5e5c057ba984", result.StandardOutput.Trim());
    }
}
