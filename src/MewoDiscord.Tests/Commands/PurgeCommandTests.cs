using MewoDiscord.Commands;

namespace MewoDiscord.Tests.Commands;

[Trait("Category", "Offline")]
public class PurgeCommandTests
{
    private static readonly DateTimeOffset _now = new(2026, 3, 11, 13, 15, 30, TimeSpan.Zero);

    [Fact]
    public void Messages_Purge_ВключаетВсюПоследнююМинуту()
    {
        const string minute = "2026-03-11 12:00";
        var result = PurgeCommand.ParsePeriod(minute, minute, "UTC", _now, out var period);
        var start = new DateTimeOffset(2026, 3, 11, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(PurgeCommand.PeriodError.None, result);
        Assert.False(period.Clamped);
        Assert.False(period.Contains(start.AddMilliseconds(-1)));
        Assert.True(period.Contains(start));
        Assert.True(period.Contains(start.AddMilliseconds(59999)));
        Assert.False(period.Contains(start.AddMinutes(1)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2026-03-11 13:15")]
    [InlineData("2026-03-12 14:00")]
    public void Messages_Purge_ОграничиваетПериодМоментомКомандыИВозрастом(string? to)
    {
        var result = PurgeCommand.ParsePeriod("2026-01-01 10:00", to, "UTC", _now, out var period);

        Assert.Equal(PurgeCommand.PeriodError.None, result);
        Assert.True(period.Clamped);
        Assert.Equal(_now.AddDays(-14), period.Start);
        Assert.Equal(_now, period.EndExclusive);
        Assert.False(period.Contains(_now));
    }

    [Theory]
    [InlineData("2026-03-11 13:00", null, "unknown-zone", nameof(PurgeCommand.PeriodError.TimeZone))]
    [InlineData("2026-02-29 12:00", null, "UTC", nameof(PurgeCommand.PeriodError.Format))]
    [InlineData("2026-03-11 13:00", "12:00", "UTC", nameof(PurgeCommand.PeriodError.Format))]
    [InlineData("2026-03-11 13:00", "2026-03-11 12:59", "UTC", nameof(PurgeCommand.PeriodError.Order))]
    [InlineData("2026-03-11 13:16", null, "UTC", nameof(PurgeCommand.PeriodError.Order))]
    public void Messages_Purge_ОтклоняетНекорректныйПериод(string from, string? to, string zone, string error)
    {
        var result = PurgeCommand.ParsePeriod(from, to, zone, _now, out var period);

        Assert.Equal(error, result.ToString());
        Assert.Equal(default, period);
    }

    [Fact]
    public async Task Messages_Purge_ПриОшибкеУчитываетТолькоПодтверждённыеПакеты()
    {
        var ids = Enumerable.Range(1, 201).Select(i => (ulong)i);
        var calls = new List<int>();
        var error = new HttpRequestException();
        var (Deleted, Error) = await PurgeCommand.DeleteBatchesAsync(ids, batch =>
        {
            calls.Add(batch.Length);
            return calls.Count == 2 ? Task.FromException(error) : Task.CompletedTask;
        });

        Assert.Equal([100, 100], calls);
        Assert.Equal(100, Deleted);
        Assert.Same(error, Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(201)]
    public async Task Messages_Purge_УдаляетКаждыйИдентификаторОдинРаз(int count)
    {
        var ids = Enumerable.Range(1, count).Select(i => (ulong)i).ToArray();
        var sent = new List<ulong>();
        var (Deleted, Error) = await PurgeCommand.DeleteBatchesAsync(ids, batch =>
        {
            Assert.InRange(batch.Length, 1, 100);
            sent.AddRange(batch);
            return Task.CompletedTask;
        });

        Assert.Null(Error);
        Assert.Equal(count, Deleted);
        Assert.Equal(ids, sent);
    }
}
