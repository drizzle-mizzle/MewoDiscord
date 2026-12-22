using Discord;
using Discord.Interactions;
using Discord.Rest;
using Discord.WebSocket;

using Serilog;
using Serilog.Events;

using System.Runtime.InteropServices;

using MewoDiscord.Actions;
using MewoDiscord.Chat;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Legacy.OpenRouter;
using MewoDiscord.Media;
using MewoDiscord.Media.Analysis;
using MewoDiscord.Posts.X.Translation;
using MewoDiscord.Voice;

namespace MewoDiscord;

internal class Program
{
    private static DiscordSocketClient? _client;
    private static InteractionService? _interactions;
    private static readonly ReadySteps _ready = new();

    private static readonly Type[] _aiCommandModules = [typeof(SetCommands), typeof(ToggleCommands)];

    private static readonly Type[] _chatGptCommandModules = [typeof(Chat.Records.DossierCommands), typeof(ChatGptAuthCommands), typeof(ChatGptSessionCommands)];

    internal static bool GuildMembersEnabled { get; private set; }

    internal static bool CanRequestMembers(ApplicationFlags flags) =>
        (flags & (ApplicationFlags.GatewayGuildMembers | ApplicationFlags.GatewayGuildMembersLimited)) != 0;

    internal static bool MemberProbeFailed { get; private set; }

    internal static async Task<bool?> ProbeMembersAsync(Func<Task<bool>> probe, Func<Task> delay)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await probe();
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Проверка участников Discord, попытка {Attempt} ({ErrorType})", attempt + 1, ex.GetType().Name);
                if (attempt < 2)
                {
                    await delay();
                }
            }
        }

        return null;
    }

    private static async Task<bool> MembersAvailableAsync()
    {
        var result = await ProbeMembersAsync(async () =>
        {
            // Gateway закрывает соединение при запросе неразрешённого интента.
            using var rest = new DiscordRestClient();
            await rest.LoginAsync(TokenType.Bot, AppConfig.BotToken);
            var app = await rest.GetApplicationInfoAsync(new RequestOptions { Timeout = 8000, RetryMode = RetryMode.AlwaysFail });
            return CanRequestMembers(app.Flags);
        }, () => Task.Delay(1500));
        MemberProbeFailed = result == null;
        BotLogger.Information("Discord: {MembersStatus}", result switch
        {
            true => "members_enabled",
            false => "members_disabled",
            null => "members_probe_failed"
        });
        return result == true;
    }

    private static async Task Main(string[] args)
    {
        if (args is ["--analyze-audio", var pcm, var models, var sounds])
        {
            await AudioAnalysis.RunWorkerAsync(pcm, models, sounds == "on");
            return;
        }

        Log.Logger = new LoggerConfiguration()
            .WriteTo.Console()
            .WriteTo.File("logs/bot-.log", rollingInterval: RollingInterval.Day)
            .CreateLogger();

        Log.Information("Запуск бота...");

        if (string.IsNullOrEmpty(AppConfig.BotToken))
        {
            Log.Error("Токен бота не найден в config.ini! Установите BotToken в файле конфигурации.");
            return;
        }

        await using var audit = new Chat.Audit.AuditTrail(Path.Combine("logs", "audit"));
        Chat.Audit.AuditTrail.Current = audit;
        GuildMembersEnabled = AppConfig.UseChatGpt && await MembersAvailableAsync();
        if (AppConfig.UseChatGpt && !GuildMembersEnabled && !MemberProbeFailed)
        {
            BotLogger.Warning("Сводки по нескольким каналам отключены. Проверьте Server Members Intent");
        }

        var config = new DiscordSocketConfig
        {
            GatewayIntents = GatewayIntents.AllUnprivileged | GatewayIntents.MessageContent |
                (GuildMembersEnabled ? GatewayIntents.GuildMembers : GatewayIntents.None),
            AlwaysDownloadUsers = GuildMembersEnabled,
            MessageCacheSize = 100
        };

        _client = new DiscordSocketClient(config);
        _interactions = new InteractionService(_client.Rest);
        BotLogger.SetClient(_client);
        XTranslationHandler.Initialize(_client);

        ChannelNameStore.Load();

        if (AppConfig.UseChatGpt)
        {
            Chat.Records.GuildMemory.Start(_client);
            ChatGptSessionStore.Load();
            CustomAiActionStore.Load();
            MediaSessionStore.Load();
            BackgroundTasks.Run(VideoCache.CleanAsync);

            var ytDlpVersion = await YtDlpRunner.VersionAsync();

            if (ytDlpVersion != null)
            {
                Log.Information("yt-dlp версии {Version}", ytDlpVersion);
            }
            else
            {
                Log.Warning("yt-dlp не найден — скачивание видео с YouTube работать не будет");
            }
        }

        await _interactions.AddModulesAsync(typeof(Program).Assembly, services: null);

        foreach (var module in _aiCommandModules)
        {
            await _interactions.RemoveModuleAsync(module);
        }

        if (!AppConfig.UseChatGpt)
        {
            BotLogger.Information("ChatGPT отключён (UseChatGpt: false): команды /chatgpt не активны");

            foreach (var module in _chatGptCommandModules)
            {
                await _interactions.RemoveModuleAsync(module);
            }
        }

        GeneralChatRelay.Subscribe();

        _client.Log += OnLog;
        _interactions.Log += OnLog;
        _client.Ready += () => Dispatch(OnReadyAsync);
        _client.InteractionCreated += interaction => Dispatch(() => OnInteractionCreatedAsync(interaction));
        _client.MessageReceived += message => Dispatch(() => MessageHandler.HandleMessageAsync(message, _client.Rest));
        _client.ReactionAdded += (_, _, reaction) => Dispatch(() => XTranslationHandler.HandleReactionAdded(reaction));
        _client.UserVoiceStateUpdated += (user, before, after) =>
            Dispatch(() => VoiceStatusHandler.HandleVoiceStateUpdatedAsync(user, before, after));

        await _client.LoginAsync(TokenType.Bot, AppConfig.BotToken);
        await _client.StartAsync();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cts.Cancel();
        });

        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token);
        }
        catch (TaskCanceledException)
        {
        }

        BotLogger.Information("Завершение работы бота...");

        try
        {
            await BackgroundTasks.StopAsync(TimeSpan.FromSeconds(5));
            await _client.StopAsync();
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    internal static async Task<(int RemovedGlobal, int PreviousGuild, int Registered)> ReinstallCommandsAsync(SocketGuild? guild)
    {
        var removedGlobal = await DeleteStaleGlobalCommandsAsync();

        if (guild == null)
        {
            return (removedGlobal, 0, 0);
        }

        var previousGuild = (await guild.GetApplicationCommandsAsync()).Count;

        var registered = await _interactions!.RegisterCommandsToGuildAsync(guild.Id);

        return (removedGlobal, previousGuild, registered.Count);
    }

    private static async Task<int> DeleteStaleGlobalCommandsAsync()
    {
        var existing = await _client!.Rest.GetGlobalApplicationCommands();

        if (existing.Count > 0)
        {
            await _client.Rest.DeleteAllGlobalCommandsAsync();
        }

        return existing.Count;
    }

    private static async Task OnReadyAsync()
    {
        await _ready.RunOnceAsync("Глобальные команды", async () =>
        {
            var removed = await DeleteStaleGlobalCommandsAsync();

            if (removed > 0)
            {
                BotLogger.Information("Удалено глобальных команд: {Count}", removed);
            }
        });

        foreach (var guild in _client!.Guilds)
        {
            await _ready.RunOnceAsync($"Команды сервера {guild.Id}", async () =>
            {
                await _interactions!.RegisterCommandsToGuildAsync(guild.Id);
                BotLogger.Information("Команды зарегистрированы на сервере {Guild}", guild.Name);
            });
        }

        await _ready.RunOnceAsync("Журнал", BotLogger.InitializeSessionAsync);

        await _ready.RunOnceAsync("Эмодзи", async () =>
        {
            await BotEmotes.EnsureAsync(_client);

            if (BotEmotes.Telegram == null || BotEmotes.X == null || BotEmotes.Youtube == null || BotEmotes.Loading == null)
            {
                throw new InvalidOperationException("Не все эмодзи доступны");
            }
        });

        await _ready.RunOnceAsync("Имена голосовых каналов", () =>
        {
            ChannelRenameWatcher.RestoreOnStartup(_client);
            return Task.CompletedTask;
        });
    }

    // Повторные Ready могут пересекаться. После ошибки повторяется только незавершённый этап.
    internal sealed class ReadySteps
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly HashSet<string> _completed = [];

        internal async Task RunOnceAsync(string step, Func<Task> initialize)
        {
            await _gate.WaitAsync();

            try
            {
                if (_completed.Contains(step))
                {
                    return;
                }

                await initialize();
                _completed.Add(step);
            }
            catch (Exception ex)
            {
                BotLogger.ReportFailure(FailureKind.Startup, "Не удалось выполнить этап запуска «{Step}»: {ErrorType}", step, ex.GetType().Name);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private static async Task OnInteractionCreatedAsync(SocketInteraction interaction)
    {
        var context = new SocketInteractionContext(_client!, interaction);

        string reason;
        try
        {
            var result = await _interactions!.ExecuteCommandAsync(context, services: null);
            if (result.IsSuccess)
            {
                return;
            }

            reason = result.Error?.ToString() ?? "неизвестно";
        }
        catch (Exception ex)
        {
            reason = ex.GetType().Name;
        }

        BotLogger.ReportFailure(FailureKind.Interaction, "Команда не выполнена ({Error}), взаимодействие {Id}", reason, interaction.Id);
        if (!interaction.HasResponded && interaction is not SocketAutocompleteInteraction)
        {
            await interaction.RespondAsync(embed: BotEmbeds.Error(BotMessages.InteractionFailed()), ephemeral: true);
        }
    }

    private static Task Dispatch(Func<Task> handle)
    {
        BackgroundTasks.Run(handle);
        return Task.CompletedTask;
    }

    private static Task OnLog(LogMessage message)
    {
        var level = message.Severity switch
        {
            LogSeverity.Critical => LogEventLevel.Fatal,
            LogSeverity.Error => LogEventLevel.Error,
            LogSeverity.Warning => LogEventLevel.Warning,
            LogSeverity.Info => LogEventLevel.Information,
            LogSeverity.Verbose => LogEventLevel.Verbose,
            LogSeverity.Debug => LogEventLevel.Debug,
            _ => LogEventLevel.Information
        };

        if (message.Exception != null)
        {
            BotLogger.Write(level, null, "[{Source}] {ErrorType}", message.Source, message.Exception.GetType().Name);
        }
        else
        {
            BotLogger.Write(level, null, "[{Source}] {Message}", message.Source, message.Message);
        }

        return Task.CompletedTask;
    }
}
