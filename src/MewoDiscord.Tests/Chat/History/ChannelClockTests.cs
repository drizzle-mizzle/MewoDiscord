using System.Globalization;
using MewoDiscord.Chat.History;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class ChannelClockTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 0, 15, 20, TimeSpan.FromHours(5));
    private static readonly TimeZoneInfo _zone = TimeZoneInfo.CreateCustomTimeZone("UTC+5", TimeSpan.FromHours(5), "UTC+5", "UTC+5");
    private static readonly ChannelClock _clock = new(_now, _zone);

    [Fact]
    public void СегодняПоЧасамКаналаУжеПонедельник()
    {
        Assert.Contains("2026-12-21 00:15:20 +05:00, Monday", _clock.Hint);
        Assert.Equal("2026-12-20 23:15:20 +05:00", _clock.Format(_now.ToUniversalTime().AddHours(-1)));
    }

    [Theory]
    [InlineData("@Mewo сделай сводку того, о чём говорили тут за последний час", 60)]
    [InlineData("за полчаса", 30)]
    [InlineData("за час", 60)]
    [InlineData("за последние 2 часа", 120)]
    [InlineData("За прошедшие 15 минут", 15)]
    [InlineData("за сутки", 1440)]
    [InlineData("за трое суток", 4320)]
    [InlineData("за 21 день", 30240)]
    [InlineData("за две недели", 20160)]
    public void СкользящийПериодОтсчитываетсяОтМоментаЗапроса(string query, int minutes)
    {
        Assert.Equal(new HistoryPeriod(_now.AddMinutes(-minutes), _now), _clock.Parse(query));
    }

    [Theory]
    [InlineData("Сделай сводк, о чём тут говорили с начала декабря", "2026-12-01 00:00", null)]
    [InlineData("с начала декабря 2025 года", "2025-12-01 00:00", null)]
    [InlineData("с 5 по 9 декабря", "2026-12-05 00:00", "2026-12-10 00:00")]
    [InlineData("с начала декабря по 9 декабря", "2026-12-01 00:00", "2026-12-10 00:00")]
    [InlineData("с начала этого месяца", "2026-12-01 00:00", null)]
    [InlineData("с начала недели", "2026-12-21 00:00", null)]
    [InlineData("где я постил фото в этом году?", "2026-01-01 00:00", null)]
    [InlineData("в прошлом году", "2025-01-01 00:00", "2026-01-01 00:00")]
    [InlineData("с начала года", "2026-01-01 00:00", null)]
    [InlineData("сделай сводку чата за июль во всех каналах", "2026-07-01 00:00", "2026-08-01 00:00")]
    [InlineData("поищи в этом канале в сентябре", "2026-09-01 00:00", "2026-10-01 00:00")]
    [InlineData("В мае 2025 года", "2025-05-01 00:00", "2025-06-01 00:00")]
    [InlineData("в декабре", "2026-12-01 00:00", null)]
    [InlineData("за декабрь", "2026-12-01 00:00", null)]
    [InlineData("за февраль 2024 года", "2024-02-01 00:00", "2024-03-01 00:00")]
    [InlineData("суммаризируй чат в этом канале за сентябрь-декабрь", "2026-09-01 00:00", null)]
    [InlineData("за сентябрь–ноябрь", "2026-09-01 00:00", "2026-12-01 00:00")]
    [InlineData("за сентябрь — декабрь 2025 года", "2025-09-01 00:00", "2026-01-01 00:00")]
    [InlineData("с сентября по декабрь 2025", "2025-09-01 00:00", "2026-01-01 00:00")]
    [InlineData("с начала сентября до декабря", "2026-09-01 00:00", "2026-12-01 00:00")]
    [InlineData("за ноябрь-февраль 2026", "2025-11-01 00:00", "2026-03-01 00:00")]
    [InlineData("с декабря 2024 по февраль 2025", "2024-12-01 00:00", "2025-03-01 00:00")]
    [InlineData("с 1 сентября 2026 по 21 декабря 2026", "2026-09-01 00:00", null)]
    [InlineData("за прошлый месяц", "2026-11-01 00:00", "2026-12-01 00:00")]
    [InlineData("за прошлую неделю", "2026-12-14 00:00", "2026-12-21 00:00")]
    [InlineData("сегодня", "2026-12-21 00:00", null)]
    [InlineData("вчера", "2026-12-20 00:00", "2026-12-21 00:00")]
    [InlineData("позавчера с 9:15 до 14:30", "2026-12-19 09:15", "2026-12-19 14:30")]
    [InlineData("с 1 декабря", "2026-12-01 00:00", null)]
    [InlineData("за 5 декабря", "2026-12-05 00:00", "2026-12-06 00:00")]
    [InlineData("с 10 декабря по 13 декабря", "2026-12-10 00:00", "2026-12-14 00:00")]
    [InlineData("с 2026-11-30 до 2026-12-02", "2026-11-30 00:00", "2026-12-02 00:00")]
    [InlineData("с 01.12.2026 по 02.12.2026", "2026-12-01 00:00", "2026-12-03 00:00")]
    public void КалендарныеГраницыЛокальные(string query, string start, string? end)
    {
        static DateTimeOffset Local(string value) =>
            new(DateTime.ParseExact(value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), _zone.BaseUtcOffset);

        Assert.Equal(new HistoryPeriod(Local(start), end == null ? _now : Local(end)), _clock.Parse(query));
    }

    [Fact]
    public void ВЯнвареДекабрьОтноситсяКПрошломуГоду()
    {
        var clock = new ChannelClock(_now.AddMonths(1), _zone);
        Assert.Equal(_clock.Parse("с начала декабря")!.Value.Start, clock.Parse("с начала декабря")!.Value.Start);
    }

    [Theory]
    [InlineData("в сентябре 2027 года")]
    [InlineData("в этом чате")]
    [InlineData("кто прав?")]
    [InlineData("он смотрел видео 2 часа")]
    [InlineData("за 0 минут")]
    [InlineData("с 2026-02-29")]
    [InlineData("с 2027-01-01")]
    [InlineData("с 15.12 до 13.12")]
    [InlineData("с 23:70")]
    [InlineData("за сентябрь-декабрь 2027")]
    [InlineData("за сентябрь-несуществующий")]
    [InlineData("с сентября 2025 по март 2024")]
    public void БезЯвногоКорректногоПериодаИнструментНедоступен(string text) => Assert.Null(_clock.Parse(text));

    [Fact]
    public void ПереводЧасовНеПревращаетКалендарныйДеньВСутки()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var now = new DateTimeOffset(2026, 3, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ChannelClock(now, zone);
        var yesterday = clock.Parse("за вчера")!.Value;
        Assert.Equal(TimeSpan.FromHours(23), yesterday.End - yesterday.Start);
        Assert.Equal(now.AddDays(-1), clock.Parse("за сутки")!.Value.Start);
        Assert.Null(clock.Parse("вчера с 02:15 до 03:15"));
        var fall = new ChannelClock(new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero), zone);
        Assert.Null(fall.Parse("вчера с 01:15 до 03:00"));
    }
}
