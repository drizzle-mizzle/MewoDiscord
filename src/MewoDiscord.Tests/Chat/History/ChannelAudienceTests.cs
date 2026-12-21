using Discord;
using MewoDiscord.Chat.History;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class ChannelAudienceTests
{
    private static readonly ChannelPermissions _read = new(viewChannel: true, readMessageHistory: true);
    private static readonly ChannelPermissions _live = new(viewChannel: true);
    private static readonly ChannelPermissions _hidden = new(0);

    [Fact]
    public void ИзСекреткиСБотомДоступныВсеОбщиеДляНихКаналы()
    {
        var audience = Audience([1, 2]);
        Assert.True(audience.CanRead(Source(1, 2)));
        Assert.True(audience.CanRead(Source(1, 2, 3)));
        Assert.True(audience.CanRead(Source(1, 2, 3, 4, 5)));
        Assert.False(audience.CanRead(Source(1, 3, 4)));
        Assert.False(audience.CanRead(Source(2, 3, 4)));
    }

    [Fact]
    public void ИзМалойГруппыДоступноТолькоНадмножество()
    {
        var audience = Audience([1, 2, 3]);
        Assert.True(audience.CanRead(Source(1, 2, 3, 4)));
        Assert.True(audience.CanRead(Source(1, 2, 3)));
        Assert.False(audience.CanRead(Source(1, 2)));
        Assert.False(audience.CanRead(Source(1, 2, 4, 5)));
    }

    [Fact]
    public void ИзОбщегоНеВидныГруппыДажеСОднимИсключением()
    {
        var audience = Audience([1, 2, 3, 4, 5]);
        Assert.False(audience.CanRead(Source(1, 2, 3, 5)));
        Assert.False(audience.CanRead(id => id == 5 ? _live : _read));
        Assert.False(audience.CanRead(id => id == 5 ? null : _read));
        Assert.True(audience.CanRead(Source(1, 2, 3, 4, 5)));
    }

    [Fact]
    public void ЯвноПубличнаяВыборкаПроверяетДажеТехКтоНеВидитСекретку()
    {
        var audience = Audience([1, 2], true);
        Assert.False(audience.CanRead(Source(1, 2, 3, 4)));
        Assert.True(audience.CanRead(Source(1, 2, 3, 4, 5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ДваСтороннихБотаВКонсолиНеБлокируютСводку(bool publicOnly)
    {
        var audience = ChannelAudience.Create(4, 1, 2, publicOnly, [(1, false), (2, true), (3, true), (4, true)],
            id => id is 1 or 2 ? _read : throw new InvalidOperationException());

        Assert.NotNull(audience);
        Assert.True(audience.CanRead(Source(1, 2, 3)));
        Assert.True(audience.CanRead(id => id is 1 or 2 ? _read : throw new InvalidOperationException()));
        Assert.False(audience.CanRead(Source(1, 3, 4)));
        Assert.False(audience.CanRead(Source(2, 3, 4)));
    }

    [Fact]
    public void СторонниеБотыУчитываютсяПриПроверкеПолнотыКэша()
    {
        Assert.Null(ChannelAudience.Create(4, 1, 2, false, [(1, false), (2, true), (3, true)], _ => _read));
        Assert.Null(ChannelAudience.Create(4, 1, 2, false, [(1, false), (2, true), (3, true), (3, true)], _ => _read));
    }

    [Fact]
    public void ПользовательБезДоступаКИсторииУвидитНовыйОтвет()
    {
        var audience = ChannelAudience.Create(3, 1, 2, false, [(1, false), (2, true), (3, false)], id => id == 3 ? _live : _read);
        Assert.NotNull(audience);
        Assert.False(audience.CanRead(Source(1, 2)));
    }

    [Fact]
    public void НеполныеДанныеОЧитателяхЗакрываютДоступ()
    {
        Assert.Null(ChannelAudience.Create(3, 1, 2, false, [(1, false), (2, true)], _ => _read));
        Assert.Null(ChannelAudience.Create(3, 1, 2, false, [(1, false), (2, true), (2, true)], _ => _read));
        Assert.Null(ChannelAudience.Create(3, 1, 2, false, [(1, false), (2, true), (3, false)], id => id == 3 ? null : _read));
        Assert.Null(ChannelAudience.Create(2, 1, 2, false, [(1, false), (2, true)], Source(1)));
        Assert.Null(ChannelAudience.Create(2, 1, 2, true, [(1, false), (2, true)], id => id == 1 ? _live : _read));
        Assert.Null(ChannelAudience.Create(2, 1, 2, false, [(1, false), (3, false)], _ => _read));
    }

    [Fact]
    public void GatewayЗапрашиваетТолькоРазрешённыйИнтент()
    {
        Assert.True(Program.CanRequestMembers(ApplicationFlags.GatewayGuildMembersLimited));
        Assert.True(Program.CanRequestMembers(ApplicationFlags.GatewayGuildMembers));
        Assert.False(Program.CanRequestMembers(ApplicationFlags.GatewayMessageContentLimited));
        Assert.False(Program.CanRequestMembers(0));
    }

    private static ChannelAudience Audience(ulong[] members, bool all = false) =>
        ChannelAudience.Create(5, 1, 2, all, Enumerable.Range(1, 5).Select(id => ((ulong)id, id == 2)), Source(members))!;

    private static Func<ulong, ChannelPermissions?> Source(params ulong[] ids) => id => ids.Contains(id) ? _read : _hidden;
}
