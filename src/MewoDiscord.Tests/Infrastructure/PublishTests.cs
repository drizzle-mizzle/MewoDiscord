using System.Text.Json;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Tests.Infrastructure;

[Trait("Category", "Offline")]
public class PublishTests
{
    [Theory]
    [InlineData("MewoDiscord/MewoDiscord.csproj", false)]
    [InlineData("MewoDiscord/MewoDiscord.csproj", true)]
    [InlineData("MewoDiscord.DevBot/MewoDiscord.DevBot.csproj", false)]
    public async Task Store_PublishExcludesLocalFiles(string project, bool windowsProfile)
    {
        var src = SourceDirectory();
        var temp = Directory.CreateTempSubdirectory("mewo-publish-");
        try
        {
            var file = Path.GetFileName(project);
            var projectDir = temp.CreateSubdirectory(Path.GetDirectoryName(project)!);
            File.Copy(Path.Combine(src, "Directory.Build.props"), Path.Combine(temp.FullName, "Directory.Build.props"));
            File.Copy(Path.Combine(src, project), Path.Combine(projectDir.FullName, file));
            var files = temp.CreateSubdirectory("Files");
            File.WriteAllText(Path.Combine(projectDir.FullName, "devbot.ini"), "fake");
            foreach (var name in new[] { "config.ini", "youtube_cookies.txt", "config.example.ini", "messages.ini" })
            {
                File.WriteAllText(Path.Combine(files.FullName, name), "fake");
            }

            var args = new List<string>
            {
                "msbuild", file, "-nologo", "-p:Configuration=Release", "-p:DesignTimeBuild=true",
                "-target:GetCopyToPublishDirectoryItems", "-getItem:AllPublishItemsFullPathWithTargetPath"
            };
            if (windowsProfile)
            {
                var profiles = projectDir.CreateSubdirectory("Properties/PublishProfiles");
                File.Copy(Path.Combine(src, "MewoDiscord/Properties/PublishProfiles/FolderProfile.pubxml"),
                    Path.Combine(profiles.FullName, "FolderProfile.pubxml"));
                args.Add("-p:PublishProfile=FolderProfile");
            }

            var result = await ProcessRunner.RunAsync("dotnet", args, TimeSpan.FromSeconds(30), projectDir.FullName);
            Assert.True(result.Ok, result.StandardError);
            using var json = JsonDocument.Parse(result.StandardOutput);
            var names = json.RootElement.GetProperty("Items").GetProperty("AllPublishItemsFullPathWithTargetPath")
                .EnumerateArray().Select(item => Path.GetFileName(item.GetProperty("TargetPath").GetString())).ToList();
            Assert.DoesNotContain("config.ini", names);
            Assert.DoesNotContain("youtube_cookies.txt", names);
            Assert.DoesNotContain("devbot.ini", names);
            if (file == "MewoDiscord.csproj")
            {
                Assert.Contains("config.example.ini", names);
                Assert.Contains("messages.ini", names);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Store_DockerContextExcludesLocalFiles()
    {
        var rules = File.ReadAllLines(Path.Combine(SourceDirectory(), "..", ".dockerignore"));
        Assert.Contains("src/Files/config.ini", rules);
        Assert.Contains("src/Files/youtube_cookies.txt", rules);
        Assert.Contains("src/MewoDiscord.DevBot/", rules);
    }

    private static string SourceDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MewoDiscord.sln")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("MewoDiscord.csproj");
    }
}
