using MewoDiscord.Voice;

namespace MewoDiscord.Tests.Voice;

[Trait("Category", "Offline")]
public class ChannelRenameWatcherTests
{
    private const string Alone = ChannelRenameWatcher.AloneChannelName;
    private const string Original = "Мурчальня #1";
    private const string Foreign = "Имя от админа";

    [Fact]
    public void Watcher_БезЗаписиИНеОдин_НичегоНеДелает()
    {
        var decision = ChannelRenameWatcher.Decide(Original, originalName: null, wantAlone: false);

        Assert.Equal(ChannelRenameWatcher.RenameDecision.None, decision);
    }

    [Fact]
    public void Watcher_ОдинВКанале_ПереименовываетВОдинокое()
    {
        var decision = ChannelRenameWatcher.Decide(Original, originalName: null, wantAlone: true);

        Assert.Equal(ChannelRenameWatcher.RenameDecision.ToAlone, decision);
    }

    [Fact]
    public void Watcher_АдминСамНазвалКаналОдинокимИменем_НеТрогает()
    {
        var decision = ChannelRenameWatcher.Decide(Alone, originalName: null, wantAlone: true);

        Assert.Equal(ChannelRenameWatcher.RenameDecision.None, decision);
    }

    [Fact]
    public void Watcher_УжеОдинокоеИОдин_НичегоНеДелает()
    {
        var decision = ChannelRenameWatcher.Decide(Alone, Original, wantAlone: true);

        Assert.Equal(ChannelRenameWatcher.RenameDecision.None, decision);
    }

    [Fact]
    public void Watcher_ВернулосьРодноеНоСноваОдин_ПереименовываетОбратно()
    {
        var decision = ChannelRenameWatcher.Decide(Original, Original, wantAlone: true);

        Assert.Equal(ChannelRenameWatcher.RenameDecision.ToAlone, decision);
    }

    [Fact]
    public void Watcher_ОдинокоеИмяАЛюдейНеОдин_ВозвращаетРодное()
    {
        var decision = ChannelRenameWatcher.Decide(Alone, Original, wantAlone: false);

        Assert.Equal(ChannelRenameWatcher.RenameDecision.ToOriginal, decision);
    }

    [Fact]
    public void Watcher_РодноеИмяУжеНаМесте_ЗабываетЗапись()
    {
        var decision = ChannelRenameWatcher.Decide(Original, Original, wantAlone: false);

        Assert.Equal(ChannelRenameWatcher.RenameDecision.Forget, decision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Watcher_АдминПереименовалПокаВисело_УступаетИЗабывает(bool wantAlone)
    {
        var decision = ChannelRenameWatcher.Decide(Foreign, Original, wantAlone);

        Assert.Equal(ChannelRenameWatcher.RenameDecision.Forget, decision);
    }

    [Fact]
    public void Watcher_МеняетСтароеИмяТолькоПриНаличииСохранённогоОригинала()
    {
        const string previous = ChannelRenameWatcher.PreviousAloneChannelName;
        Assert.Equal(ChannelRenameWatcher.RenameDecision.ToOriginal,
            ChannelRenameWatcher.Decide(previous, Original, wantAlone: false));
        Assert.Equal(ChannelRenameWatcher.RenameDecision.ToAlone,
            ChannelRenameWatcher.Decide(previous, Original, wantAlone: true));
        Assert.Equal(ChannelRenameWatcher.RenameDecision.None,
            ChannelRenameWatcher.Decide(previous, null, wantAlone: true));
    }
}
