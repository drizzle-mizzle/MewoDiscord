using MewoDiscord.Infrastructure;

namespace MewoDiscord.Tests;

[Trait("Category", "Offline")]
public class ProgramTests
{
    [Fact]
    public async Task Events_ПовторныйReady_ПовторяетТолькоНеудавшиесяЭтапы()
    {
        var steps = new Program.ReadySteps();
        var calls = new List<string>();

        async Task ReadyAsync()
        {
            foreach (var key in new[] { "глобальные", "сервер 1", "сервер 2", "журнал" })
            {
                await steps.RunOnceAsync(key, () =>
                {
                    calls.Add(key);
                    return (key is "глобальные" or "сервер 2") && calls.Count(x => x == key) == 1
                        ? Task.FromException(new HttpRequestException())
                        : Task.CompletedTask;
                });
            }
        }

        await ReadyAsync();
        await ReadyAsync();
        await ReadyAsync();

        Assert.Equal(["глобальные", "сервер 1", "сервер 2", "журнал", "глобальные", "сервер 2"], calls);
    }

    [Fact]
    public async Task Events_ОдновременныеReady_НеДублируютРегистрацию()
    {
        var steps = new Program.ReadySteps();
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        Task RegisterAsync()
        {
            calls++;
            return registered.Task;
        }

        var first = steps.RunOnceAsync("сервер", RegisterAsync);
        var second = steps.RunOnceAsync("сервер", RegisterAsync);
        registered.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Events_ОстановкаДожидаетсяПринятыхЗадачИОтклоняетНовые()
    {
        var tasks = new BackgroundTasks();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<int>();
        tasks.Start(() =>
        {
            calls.Add(1);
            return pending.Task;
        });
        tasks.Start(() =>
        {
            calls.Add(2);
            throw new InvalidOperationException();
        });

        var stopping = tasks.DrainAsync(TimeSpan.FromSeconds(5));
        tasks.Start(() =>
        {
            calls.Add(3);
            return Task.CompletedTask;
        });

        Assert.False(stopping.IsCompleted);
        Assert.Equal([1, 2], calls);
        pending.SetException(new HttpRequestException());
        await stopping.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Events_ОстановкаПрерываетОжиданиеСигнала()
    {
        var tasks = new BackgroundTasks();
        using var signal = new SemaphoreSlim(0);
        var released = false;
        tasks.Start(async stopping =>
        {
            try
            {
                await signal.WaitAsync(stopping);
            }
            finally
            {
                released = true;
            }
        });

        await tasks.DrainAsync(TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(released);
    }
}
