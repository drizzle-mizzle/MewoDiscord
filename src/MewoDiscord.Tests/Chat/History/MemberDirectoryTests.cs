using MewoDiscord.Chat.History;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class MemberDirectoryTests
{
    [Fact]
    public async Task ПараллельныеПроверкиЖдутОднуЗагрузкуИНеПовторяютОшибкуСразу()
    {
        var directory = new MemberDirectory();
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        async Task Sync(CancellationToken token)
        {
            Interlocked.Increment(ref attempts);
            await loaded.Task.WaitAsync(token);
            throw new HttpRequestException();
        }

        await directory.RefreshAsync(() => false, Sync, default);
        var first = directory.RefreshAsync(() => true, Sync, default);
        var other = directory.RefreshAsync(() => true, Sync, default);
        Assert.False(other.IsCompleted);
        using var cancel = new CancellationTokenSource();
        var waiting = directory.RefreshAsync(() => true, Sync, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        loaded.SetResult();
        await Task.WhenAll(first, other);
        await directory.RefreshAsync(() => true, Sync, default);
        Assert.Equal(1, attempts);
        await new MemberDirectory().RefreshAsync(() => true, Sync, default);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ПроверкаИнтентаПовторяетсяТолькоПриОшибкахСвязи()
    {
        var attempts = 0;
        var delays = 0;
        Task Delay()
        {
            delays++;
            return Task.CompletedTask;
        }

        Assert.True(await Program.ProbeMembersAsync(() => ++attempts < 3
            ? throw new HttpRequestException() : Task.FromResult(true), Delay));
        Assert.Equal(2, delays);
        Assert.False(await Program.ProbeMembersAsync(() => Task.FromResult(false), Delay));
        Assert.Equal(2, delays);
        Assert.Null(await Program.ProbeMembersAsync(() => throw new TimeoutException(), Delay));
        Assert.Equal(4, delays);
    }

    [Theory]
    [InlineData(false, false, true, true, 10, 10, "IntentDisabled")]
    [InlineData(false, true, true, true, 10, 10, "ProbeFailed")]
    [InlineData(true, false, false, true, 10, 10, "Disconnected")]
    [InlineData(true, false, true, false, 10, 10, "Incomplete")]
    [InlineData(true, false, true, true, 10, 11, "Incomplete")]
    [InlineData(true, false, true, true, 10, 9, "Incomplete")]
    [InlineData(true, false, true, true, 0, 0, "Incomplete")]
    [InlineData(true, false, true, true, 10, 10, "Ready")]
    public void ДиагностикаРазличаетПричиныСбоя(bool enabled, bool failed, bool connected, bool downloaded,
        int expected, int actual, string status) =>
        Assert.Equal(status, MemberDirectory.Check(enabled, failed, connected, downloaded, expected, actual).ToString());

    [Fact]
    public void ПриРасхожденииСчётчикаНужныТеЖеУчастникиБезДубликатов()
    {
        Assert.True(MemberDirectory.Matches([1, 2, 3], [3, 1, 2]));
        Assert.False(MemberDirectory.Matches([1, 2, 3], [3, 1, 4]));
        Assert.False(MemberDirectory.Matches([1, 2, 3], [1, 2]));
        Assert.False(MemberDirectory.Matches([1, 2], [1, 2, 3]));
        Assert.False(MemberDirectory.Matches([1, 2], [1, 2, 2]));
        Assert.False(MemberDirectory.Matches([], []));
    }
}
