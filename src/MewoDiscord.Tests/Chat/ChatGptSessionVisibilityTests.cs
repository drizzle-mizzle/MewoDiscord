using Discord;
using ChannelAccess = MewoDiscord.Chat.ChatGptSessionVisibility.ChannelAccess;

using MewoDiscord.Chat;

namespace MewoDiscord.Tests.Chat;

[Trait("Category", "Offline")]
public class ChatGptSessionVisibilityTests
{
    private static readonly ChannelPermissions _read = new(viewChannel: true, readMessageHistory: true);

    [Fact]
    public async Task Gpt_СписокСодержитТолькоДоступныеСессииТекущегоСервераВИсходномПорядке()
    {
        var first = Session(20);
        var second = Session(10);
        var checkedChannels = new List<ulong>();

        var visible = await ChatGptSessionVisibility.FilterAsync(
            [Session(50, guildId: 2), first, Session(30), Session(40), second],
            1,
            id =>
            {
                checkedChannels.Add(id);
                return id switch
                {
                    30 => null,
                    40 => new ChannelAccess(new ChannelPermissions(readMessageHistory: true)),
                    _ => new ChannelAccess(_read)
                };
            },
            _ => Task.FromResult(false));

        Assert.Equal([first, second], visible);
        Assert.Equal([20ul, 30ul, 40ul, 10ul], checkedChannels);
    }

    [Theory]
    [InlineData(ThreadType.PublicThread, false, false, true)]
    [InlineData(ThreadType.NewsThread, false, false, true)]
    [InlineData(ThreadType.PrivateThread, false, false, false)]
    [InlineData(ThreadType.PrivateThread, false, true, true)]
    [InlineData(ThreadType.PrivateThread, true, false, true)]
    public async Task Gpt_ПриватныйТредДоступенУчастникамИМодераторам(
        ThreadType type, bool manageThreads, bool member, bool expected)
    {
        var permissions = new ChannelPermissions(viewChannel: true, readMessageHistory: true, manageThreads: manageThreads);
        var membershipChecks = 0;
        var first = Session(10);
        var second = Session(10);

        var visible = await ChatGptSessionVisibility.FilterAsync(
            [first, second],
            1,
            _ => new ChannelAccess(permissions, type),
            _ =>
            {
                membershipChecks++;
                return Task.FromResult(member);
            });

        Assert.Equal(expected ? 2 : 0, visible.Count);
        Assert.Equal(type == ThreadType.PrivateThread && !manageThreads ? 1 : 0, membershipChecks);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Gpt_ДляТредовНужноВидетьРодительскийКаналИЕгоИсторию(bool view, bool history)
    {
        var permissions = new ChannelPermissions(viewChannel: view, readMessageHistory: history, manageThreads: true);
        var visible = await ChatGptSessionVisibility.FilterAsync(
            [Session(10), Session(20), Session(30)],
            1,
            id => id switch
            {
                10 => new ChannelAccess(permissions),
                20 => new ChannelAccess(permissions, ThreadType.PrivateThread),
                _ => new ChannelAccess(permissions, ThreadType.PublicThread)
            },
            _ => Task.FromResult(true));

        Assert.Empty(visible);
    }

    [Fact]
    public async Task Gpt_ПриОшибкеПроверкиСкрываетсяТолькоНеизвестныйКанал()
    {
        var readable = Session(20);
        var visible = await ChatGptSessionVisibility.FilterAsync(
            [Session(10), readable, Session(30)],
            1,
            id => id switch
            {
                10 => new ChannelAccess(_read, ThreadType.PrivateThread),
                20 => new ChannelAccess(_read),
                _ => throw new InvalidOperationException()
            },
            _ => Task.FromException<bool>(new TimeoutException()));

        Assert.Same(readable, Assert.Single(visible));
    }

    [Fact]
    public async Task Gpt_ВГолосовомКаналеДляЧтенияНужноПравоПодключиться()
    {
        var readable = Session(20);
        var visible = await ChatGptSessionVisibility.FilterAsync(
            [Session(10), readable],
            1,
            id => new ChannelAccess(
                new ChannelPermissions(viewChannel: true, readMessageHistory: true, connect: id == 20),
                IsVoice: true),
            _ => Task.FromResult(false));

        Assert.Same(readable, Assert.Single(visible));
    }

    private static ChatGptSessionStore.SessionEntry Session(ulong channelId, ulong guildId = 1) =>
        new() { Id = Guid.NewGuid().ToString("N"), GuildId = guildId, ChannelId = channelId };
}
