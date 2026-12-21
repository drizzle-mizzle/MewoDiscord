using System.Reflection;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Tests.Infrastructure;

[Trait("Category", "Offline")]
public class ConfigurationTests
{
    [Fact]
    public void Messages_ПробелПередРазделителемНеВходитВИмяКлюча()
    {
        Assert.Equal("hello", BotMessages.Parse(["Title : hello"])["Title"]);
        Assert.Equal("hello", AppConfig.Parse(["[COMMON]", "Title : hello"])["COMMON"]["Title"]);
    }

    [Fact]
    public async Task Messages_ЗаменаФайлаЧерезПереименованиеОбновляетЗначение()
    {
        var root = Directory.CreateTempSubdirectory("mewo-reload-");
        try
        {
            var path = Path.Combine(root.FullName, "test.ini");
            File.WriteAllText(path, "Title: old");
            var loaded = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = HotReload.Watch(root.FullName, "test.ini", () =>
                loaded.TrySetResult(BotMessages.Parse(File.ReadAllLines(path))["Title"]));
            Assert.NotNull(watcher);
            File.WriteAllText(path + ".tmp", "Title: new");
            File.Move(path + ".tmp", path, true);
            Assert.Equal("new", await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void Messages_ШаблоныПоставкиСодержатВсеПодстановки()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Files", "messages.ini");
        var templates = BotMessages.Parse(File.ReadAllLines(path));
        foreach (var method in typeof(BotMessages).GetMethods(BindingFlags.Static | BindingFlags.Public))
        {
            foreach (var count in new[] { 1, 2, 5 })
            {
                var key = method.Name == nameof(BotMessages.YoutubePreviewViews)
                    ? BotMessages.PluralKey(method.Name, count)
                    : method.Name;
                Assert.True(templates.ContainsKey(key), key);
                var args = method.GetParameters().Select(p => p.ParameterType == typeof(string)
                    ? (object)("test_" + p.Name)
                    : Convert.ChangeType(count, p.ParameterType)).ToArray();
                var text = Assert.IsType<string>(method.Invoke(null, args));
                Assert.NotEqual(key, text);
                Assert.DoesNotMatch(@"\{[a-zA-Z]+\}", text);
                foreach (var value in args.OfType<string>())
                {
                    Assert.Contains(value, text);
                }
            }
        }

        Assert.InRange(BotMessages.HelpText().Length, 1, 4096);
        Assert.InRange((BotMessages.HelpText() + "\n" + BotMessages.HelpTextChatGpt()).Length, 1, 4096);
    }
}
