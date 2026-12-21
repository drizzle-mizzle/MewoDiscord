using MewoDiscord.Infrastructure;
using MewoDiscord.Voice;

namespace MewoDiscord.Tests.Voice;

/// <summary>
/// Тесты БД исходных имён голосовых каналов. Автономны: только файловая система,
/// без обращений к Discord и ИИ.
/// Коллекция "state-directory" сериализует классы, переставляющие общий AppConfig.StateDirectory.
/// </summary>
[Collection("state-directory")]
[Trait("Category", "Offline")]
public class ChannelNameStoreTests : IDisposable
{
    private const ulong ChannelId = 1234567890123456789;

    private readonly string _stateDirectory;

    public ChannelNameStoreTests()
    {
        _stateDirectory = Path.Combine(Path.GetTempPath(), "mewo-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_stateDirectory);

        AppConfig.StateDirectory = _stateDirectory;
        ChannelNameStore.Load();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_stateDirectory, recursive: true);
        }
        catch
        {
            // Уборка временного каталога не должна ронять тест
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Store_ЗапомненноеИмяПереживаетПерезагрузку()
    {
        Assert.True(ChannelNameStore.Remember(ChannelId, "Общение"));

        ChannelNameStore.Load();

        Assert.Equal("Общение", ChannelNameStore.GetOriginalName(ChannelId));
    }

    [Fact]
    public async Task Store_СбойЗаменыФайлаНеРазрешаетПереименованиеДоУспешнойЗаписи()
    {
        var path = Path.Combine(_stateDirectory, "voice_channels.txt");
        Directory.CreateDirectory(path);

        var calls = 0;
        Task<ChannelRenameWatcher.ReconcileResult> Rename()
        {
            calls++;
            return Task.FromResult(ChannelRenameWatcher.ReconcileResult.Settled);
        }

        var failed = await ChannelRenameWatcher.RenameToAloneAsync(ChannelId, "Общение", Rename);
        Assert.Equal(ChannelRenameWatcher.ReconcileResult.Retry, failed);
        Assert.Equal(0, calls);
        Assert.Null(ChannelNameStore.GetOriginalName(ChannelId));

        Directory.Delete(path);
        await ChannelRenameWatcher.RenameToAloneAsync(ChannelId, "Общение", Rename);
        Assert.Equal(1, calls);
        ChannelNameStore.Load();
        Assert.Equal("Общение", ChannelNameStore.GetOriginalName(ChannelId));
    }

    [Fact]
    public void Store_ПриОшибкеЗаписиСохраняетсяПредыдущееИмя()
    {
        Assert.True(ChannelNameStore.Remember(ChannelId, "Общение"));
        Directory.CreateDirectory(Path.Combine(_stateDirectory, "voice_channels.txt.tmp"));

        Assert.False(ChannelNameStore.Remember(ChannelId, "Новое имя"));
        Assert.Equal("Общение", ChannelNameStore.GetOriginalName(ChannelId));

        ChannelNameStore.Load();
        Assert.Equal("Общение", ChannelNameStore.GetOriginalName(ChannelId));
    }

    [Fact]
    public void Store_ИмяСДвоеточиемЧитаетсяЦеликом()
    {
        ChannelNameStore.Remember(ChannelId, "Общение: 18+");

        ChannelNameStore.Load();

        Assert.Equal("Общение: 18+", ChannelNameStore.GetOriginalName(ChannelId));
    }

    [Fact]
    public void Store_ForgetУдаляетЗапись()
    {
        ChannelNameStore.Remember(ChannelId, "Общение");

        ChannelNameStore.Forget(ChannelId);
        ChannelNameStore.Load();

        Assert.Null(ChannelNameStore.GetOriginalName(ChannelId));
    }

    [Fact]
    public void Store_БитыеСтрокиНеЛомаютЗагрузку()
    {
        var path = Path.Combine(_stateDirectory, "voice_channels.txt");
        File.WriteAllLines(path, ["мусор без двоеточия", "неЧисло: Имя", string.Empty, $"{ChannelId}: Общение"]);

        ChannelNameStore.Load();

        Assert.Equal("Общение", ChannelNameStore.GetOriginalName(ChannelId));
        Assert.Single(ChannelNameStore.All());
    }
}
