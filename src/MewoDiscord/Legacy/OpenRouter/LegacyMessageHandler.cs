using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using BogaNet.BWF;
using BogaNet.BWF.Filter;
using Discord;
using Discord.WebSocket;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Legacy.OpenRouter;

public static partial class LegacyMessageHandler
{
    private const int ShortContextMessages = 10;
    private const int ShortContextMaxChars = 500;
    private const int ChatContextMessages = 20;
    private const int ChatContextMaxChars = 2000;
    private const int MaxHeatLevel = 3;
    private const int ConversationTrackMessages = 3;
    private const int CachePropagationDelayMs = 500;
    private static readonly TimeSpan _heatCooldown = TimeSpan.FromMinutes(3);
    private static readonly double[] _heatTemperatureBonus = [0, 0, 0.25, 0.25];

    private static readonly ConcurrentDictionary<ulong, UserHeatState> _heatMap = new();
    private static readonly ConcurrentDictionary<ulong, int> _activeConversations = new();

    private static string DictionaryPath => Path.Combine(AppConfig.FilesDirectory, "swears.txt");

    private static readonly Regex _swearRegex = ProfanityRegex();

    private static readonly Regex _separatorRegex = CyrillicSeparatorRegex();

    private static readonly Regex _repeatedCharsRegex = RepeatedCharsRegex();

    private static HashSet<string> _swearWords = [];

    public static bool IsCensorEnabled { get; set; } = true;

    public static void Initialize()
    {
        BadWordFilter.Instance.LoadFiles(true, BWFConstants.BWF_RU);
        LoadDictionary();
        BotLogger.Information("Фильтр мата загружен ({Words} слов)", _swearWords.Count);
    }

    private static async Task<bool> TryHandleProfanityFastAsync(SocketUserMessage userMessage)
    {
        var text = NormalizeForSwearCheck(userMessage.Content);

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var badWords = new List<string>(BadWordFilter.Instance.GetAll(text));

        var tokens = text.Split([' ', ',', '!', '?', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);

        foreach (var token in tokens)
        {
            if (_swearWords.Contains(token) && !badWords.Contains(token))
            {
                badWords.Add(token);
            }
        }

        if (badWords.Count == 0)
        {
            return false;
        }

        var originalBadWords = FindOriginalWords(userMessage.Content, badWords);
        BotLogger.LogAi("AI_CENSOR_SETTINGS", "Обнаружен мат от {User}, слов: {Count}", userMessage.Author.Username, originalBadWords.Count);
        await HandleProfanityAsync(userMessage, originalBadWords);
        return true;
    }

    private static async Task<bool> TryHandleProfanityWithAiAsync(SocketUserMessage userMessage)
    {
        var text = NormalizeForSwearCheck(userMessage.Content);

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return await CheckWithRegexAsync(text, userMessage);
    }

    private static async Task<bool> CheckWithRegexAsync(string text, SocketUserMessage message)
    {
        var foundWords = FindSwearsByRegex(text);

        if (foundWords.Count == 0)
        {
            return false;
        }

        var originalWords = FindOriginalWords(message.Content, foundWords);
        BotLogger.LogAi("AI_SWEARS_CHECKER_SETTINGS", "Регулярка нашла подозрительные слова от {User}, слов: {Count}", message.Author.Username, originalWords.Count);

        var confirmed = await VerifySwearsWithAiAsync(originalWords);

        if (!confirmed)
        {
            BotLogger.LogAi("AI_SWEARS_CHECKER_SETTINGS", "ИИ не подтвердил мат от {User}", message.Author.Username);
            return false;
        }

        BotLogger.LogAi("AI_SWEARS_CHECKER_SETTINGS", "ИИ подтвердил мат от {User}, слов: {Count}", message.Author.Username, originalWords.Count);
        AddToDictionary(foundWords);
        await HandleProfanityAsync(message, originalWords);
        return true;
    }

    internal static List<string> FindSwearsByRegex(string text)
    {
        var matches = _swearRegex.Matches(text);

        return [.. matches
            .Select(m => m.Value)
            .Distinct()];
    }

    private static List<string> FindOriginalWords(string originalText, IList<string> normalizedBadWords)
    {
        var originalTokens = originalText.ToLowerInvariant()
            .Split([' ', ',', '!', '?', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);

        var result = new List<string>();

        foreach (var token in originalTokens)
        {
            var normalized = NormalizeForSwearCheck(token);

            if (normalizedBadWords.Any(bw => normalized.Contains(bw)) && !result.Contains(token))
            {
                result.Add(token);
            }
        }

        return result.Count > 0 ? result : [.. normalizedBadWords];
    }

    internal static string NormalizeForSwearCheck(string text)
    {
        var sb = new StringBuilder(text.Length);

        foreach (var ch in text.ToLowerInvariant())
        {
            sb.Append(ch switch
            {
                'a' => 'а', // Latin a → Cyrillic а
                'b' => 'б', // Latin b → Cyrillic б
                'c' => 'с', // Latin c → Cyrillic с
                'e' => 'е', // Latin e → Cyrillic е
                'h' => 'н', // Latin h → Cyrillic н
                'k' => 'к', // Latin k → Cyrillic к
                'o' => 'о', // Latin o → Cyrillic о
                'p' => 'р', // Latin p → Cyrillic р
                'u' => 'у', // Latin u → Cyrillic у
                'x' => 'х', // Latin x → Cyrillic х
                'y' => 'у', // Latin y → Cyrillic у
                '0' => 'о', // Цифра 0 → Cyrillic о
                '3' => 'з', // Цифра 3 → Cyrillic з
                '6' => 'б', // Цифра 6 → Cyrillic б
                _ => ch,
            });
        }

        var result = sb.ToString();

        result = _repeatedCharsRegex.Replace(result, "$1");

        return _separatorRegex.Replace(result, string.Empty);
    }

    internal static async Task<bool> VerifySwearsWithAiAsync(List<string> foundWords)
    {
        var cfg = AiClient.SwearsCheckerSettings;
        var swearsStr = string.Join(", ", foundWords);
        var prompt = cfg.MessagePrompt.Replace("{swears}", swearsStr);

        var reply = await AiClient.CompleteAsync(cfg, userMessage: prompt, systemPrompt: cfg.SystemPrompt, maxTokens: cfg.MaxTokens, temperature: cfg.Temperature);

        if (string.IsNullOrWhiteSpace(reply))
        {
            return false;
        }

        return reply.Trim().StartsWith("да", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddToDictionary(IList<string> normalizedWords)
    {
        var newWords = normalizedWords
            .Select(w => w.Trim().ToLowerInvariant())
            .Where(w => w.Length >= 2 && !w.Contains(' ') && _swearWords.Add(w))
            .ToList();

        if (newWords.Count == 0)
        {
            return;
        }

        try
        {
            var existing = File.Exists(DictionaryPath) ? File.ReadAllText(DictionaryPath).Trim() : string.Empty;
            var separator = existing.Length > 0 ? ", " : string.Empty;
            File.WriteAllText(DictionaryPath, existing + separator + string.Join(", ", newWords));
            BotLogger.Information("В словарь добавлено слов: {Count}", newWords.Count);
        }
        catch (Exception ex)
        {
            BotLogger.Error("Ошибка записи в словарь: {Message}", ex.Message);
        }
    }

    private static void LoadDictionary()
    {
        try
        {
            if (!File.Exists(DictionaryPath))
            {
                BotLogger.Warning("Словарь мата не найден: {Path}", DictionaryPath);
                return;
            }

            var content = File.ReadAllText(DictionaryPath).Trim();
            var entries = content.Split(", ", StringSplitOptions.RemoveEmptyEntries)
                .Select(e => e.Trim().ToLowerInvariant())
                .Where(e => e.Length >= 2)
                .Distinct()
                .ToList();

            _swearWords = [.. entries.Where(e => !e.Contains(' '))];
        }
        catch (Exception ex)
        {
            BotLogger.Error("Ошибка загрузки словаря мата: {Message}", ex.Message);
        }
    }

    private static async Task HandleProfanityAsync(SocketUserMessage message, IList<string> badWords)
    {
        var cfg = AiClient.CensorSettings;
        var userId = message.Author.Id;
        var guild = (message.Channel as SocketGuildChannel)?.Guild;

        var heatLevel = GetAndUpdateHeatLevel(userId);

        var context = await BuildContextAsync(message, ShortContextMessages, ShortContextMaxChars);
        var user = GetDisplayName(message.Author, guild);
        var badWordsStr = string.Join(", ", badWords);
        var botName = guild?.CurrentUser.DisplayName ?? "Bot";

        var userMessagePrompt = cfg.MessagePrompt
            .Replace("{context}", context)
            .Replace("{user}", user)
            .Replace("{badWords}", badWordsStr)
            .Replace("{botName}", botName);

        var systemPrompt = cfg.SystemPrompt.Replace("{botName}", botName);
        var temperature = cfg.Temperature + _heatTemperatureBonus[heatLevel];

        BotLogger.LogAi("AI_CENSOR_SETTINGS", "Накал для {User}: уровень {Level}, температура {Temperature:F2}", user, heatLevel, temperature);

        var reply = await AiClient.CompleteAsync(cfg, userMessage: userMessagePrompt, systemPrompt: systemPrompt, maxTokens: cfg.MaxTokens, temperature: temperature);

        if (!string.IsNullOrEmpty(reply))
        {
            await message.Channel.SendMessageAsync(reply);
            StartTrackingConversation(message.Channel.Id);
            await Task.Delay(CachePropagationDelayMs);
        }
    }

    private static int GetAndUpdateHeatLevel(ulong userId)
    {
        var now = DateTime.UtcNow;

        var state = _heatMap.AddOrUpdate(
            userId,
            _ => new UserHeatState { Level = 1, LastViolationTime = now },
            (_, existing) =>
            {
                if (now - existing.LastViolationTime > _heatCooldown)
                {
                    existing.Level = 1;
                }
                else if (existing.Level < MaxHeatLevel)
                {
                    existing.Level++;
                }

                existing.LastViolationTime = now;
                return existing;
            });

        return state.Level;
    }

    private static string GetDisplayName(IUser user, IGuild? guild = null)
    {
        if (user is IGuildUser guildUser)
        {
            return guildUser.DisplayName;
        }

        if (guild is not null)
        {
            var resolved = guild.GetUserAsync(user.Id).GetAwaiter().GetResult();

            if (resolved is not null)
            {
                return resolved.DisplayName;
            }
        }

        return user.Username;
    }

    private static string FormatAuthor(IUser user, IGuild? guild, bool includeIds)
    {
        var name = GetDisplayName(user, guild);
        return includeIds ? $"{name} (id: {user.Id})" : name;
    }

    private static async Task<string> BuildContextAsync(SocketUserMessage message, int messageCount, int maxChars, bool includeIds = false)
    {
        var guild = (message.Channel as SocketGuildChannel)?.Guild;

        var previousMessages = await message.Channel
            .GetMessagesAsync(message, Direction.Before, messageCount)
            .FlattenAsync();

        var cutoff = message.Timestamp.AddHours(-1);
        var contextLines = previousMessages
            .Reverse()
            .Where(m => !string.IsNullOrWhiteSpace(m.Content) && m.Timestamp >= cutoff)
            .Select(m => $"{FormatAuthor(m.Author, guild, includeIds)}: {ResolveMentions(m.Content, guild)}")
            .ToList();

        contextLines.Add($"{FormatAuthor(message.Author, guild, includeIds)}: {ResolveMentions(message.Content, guild)}");

        // Самые старые уходят, пока не влезем в лимит; два последних остаются всегда
        while (contextLines.Count > 2)
        {
            var totalChars = contextLines.Sum(l => l.Length);

            if (totalChars <= maxChars)
            {
                break;
            }

            contextLines.RemoveAt(0);
        }

        return string.Join('\n', contextLines);
    }

    private static readonly Regex _mentionRegex = MentionRegex();

    private static string ResolveMentions(string text, IGuild? guild)
    {
        if (guild is null)
        {
            return text;
        }

        return _mentionRegex.Replace(text, match =>
        {
            if (!ulong.TryParse(match.Groups[1].Value, out var id))
            {
                return match.Value;
            }

            var prefix = match.Value[1]; // '@' или '#'

            if (prefix == '#')
            {
                var channel = guild.GetChannelAsync(id).GetAwaiter().GetResult();
                return channel is not null ? $"#{channel.Name}" : match.Value;
            }

            var user = guild.GetUserAsync(id).GetAwaiter().GetResult();
            return user is not null ? $"@{user.DisplayName}" : match.Value;
        });
    }

    private static bool IsBotAddressed(SocketUserMessage message)
    {
        var guild = (message.Channel as SocketGuildChannel)?.Guild;

        if (guild is null)
        {
            return false;
        }

        var botId = guild.CurrentUser.Id;

        if (message.MentionedUsers.Any(u => u.Id == botId))
        {
            return true;
        }

        if (message.Reference?.MessageId.IsSpecified == true)
        {
            var referenced = message.Channel.GetCachedMessage(message.Reference.MessageId.Value);

            if (referenced?.Author.Id == botId)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task HandleChatAsync(SocketUserMessage message)
    {
        var cfg = AiClient.ChatSettings;

        if (string.IsNullOrEmpty(cfg.SystemPrompt))
        {
            return;
        }

        var guild = (message.Channel as SocketGuildChannel)?.Guild;
        var botName = guild?.CurrentUser.DisplayName ?? "Bot";

        var context = await BuildContextAsync(message, ChatContextMessages, ChatContextMaxChars, includeIds: true);
        var user = GetDisplayName(message.Author, guild);

        var userMessagePrompt = cfg.MessagePrompt
            .Replace("{context}", context)
            .Replace("{user}", user)
            .Replace("{botName}", botName);

        var systemPrompt = cfg.SystemPrompt.Replace("{botName}", botName);

        BotLogger.LogAi("AI_CHAT_SETTINGS", "Чат-запрос от {User}", user);

        using var typing = message.Channel.EnterTypingState();
        var reply = await AiClient.CompleteAsync(cfg, userMessage: userMessagePrompt, systemPrompt: systemPrompt, maxTokens: cfg.MaxTokens, temperature: cfg.Temperature);

        if (!string.IsNullOrEmpty(reply))
        {
            await message.Channel.SendMessageAsync(reply);
            StartTrackingConversation(message.Channel.Id);
            await Task.Delay(CachePropagationDelayMs);
        }
    }

    private static void StartTrackingConversation(ulong channelId)
    {
        _activeConversations[channelId] = ConversationTrackMessages;
    }

    private static async Task<bool> TryContinueConversationAsync(SocketUserMessage message)
    {
        var channelId = message.Channel.Id;

        if (!_activeConversations.TryGetValue(channelId, out var remaining))
        {
            return false;
        }

        if (remaining <= 1)
        {
            _activeConversations.TryRemove(channelId, out _);
            BotLogger.LogAi("AI_CONTINUATION_CHECKER_SETTINGS", "Диалог в канале {Channel} остыл (лимит сообщений)", message.Channel.Name);
            return false;
        }

        _activeConversations[channelId] = remaining - 1;

        // Спрашиваем ИИ, является ли это продолжением диалога
        var isContinuation = await CheckContinuationWithAiAsync(message);

        if (!isContinuation)
        {
            return false;
        }

        var guild = (message.Channel as SocketGuildChannel)?.Guild;
        BotLogger.LogAi("AI_CONTINUATION_CHECKER_SETTINGS", "Продолжение диалога в канале {Channel} от {User} (осталось {Remaining})", message.Channel.Name, GetDisplayName(message.Author, guild), remaining - 1);
        await HandleChatAsync(message);
        return true;
    }

    private static async Task<bool> CheckContinuationWithAiAsync(SocketUserMessage message)
    {
        var cfg = AiClient.ContinuationCheckerSettings;

        if (string.IsNullOrEmpty(cfg.SystemPrompt))
        {
            return false;
        }

        var guild = (message.Channel as SocketGuildChannel)?.Guild;
        var botName = guild?.CurrentUser.DisplayName ?? "Bot";

        var context = await BuildContextAsync(message, ShortContextMessages, ShortContextMaxChars);
        var user = GetDisplayName(message.Author, guild);

        var prompt = cfg.MessagePrompt
            .Replace("{context}", context)
            .Replace("{user}", user)
            .Replace("{botName}", botName);

        var systemPrompt = cfg.SystemPrompt
            .Replace("{user}", user)
            .Replace("{botName}", botName);

        var reply = await AiClient.CompleteAsync(cfg, userMessage: prompt, systemPrompt: systemPrompt, maxTokens: cfg.MaxTokens, temperature: cfg.Temperature);

        if (string.IsNullOrWhiteSpace(reply))
        {
            return false;
        }

        return reply.Trim().StartsWith("да", StringComparison.OrdinalIgnoreCase);
    }

    private class UserHeatState
    {
        public int Level { get; set; }

        public DateTime LastViolationTime { get; set; }
    }

    [GeneratedRegex(@"\b(?:(?:(?:у|[нз]а|(?:хитро|не)?вз?[ыьъ]|с[ьъ]|(?:и|ра)[зс]ъ?|(?:о[тб]|п[оа]д)[ьъ]?|(?:.\B)+?[оаеи\-])\-?)?(?:[её](?:б(?!о[рй]|рач)|п[уа](?:ц|тс))|и[пб][ае][тцд][ьъ]).*?|(?:(?:н[иеа]|(?:ра|и)[зс]|[зд]?[ао](?:т|дн[оа])?|с(?:м[еи])?|а[пб]ч|в[ъы]?|пр[еи])\-?)?ху(?:[яйиеёю]|л+и(?!ган)).*?|бл(?:[эя]|еа?)(?:[дт][ьъ]?)?|\S*?(?:п(?:[иеё]зд|ид[аое]?р|ед(?:р(?!о)|[аое]р|ик)|охую)|бля(?:[дбц]|тс)|[ое]ху[яйиеё]|хуйн).*?|(?:о[тб]?|про|на|вы)?м(?:анд(?:[ауеыи](?:л(?:и[сзщ])?[ауеиы])?|ой|[ао]в.*?|юк(?:ов|[ауи])?|е[нт]ь|ища)|уд(?:[яаиое].+?|е?н(?:[ьюия]|ей))|[ао]л[ао]ф[ьъ](?:[яиюе]|[еёо]й))|елд[ауые].*?|ля[тд]ь|(?:[нз]а|по)х)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, "ru-RU")]
    private static partial Regex ProfanityRegex();
    [GeneratedRegex(@"(?<=\p{IsCyrillic})[.\-*_]+(?=\p{IsCyrillic})", RegexOptions.Compiled)]
    private static partial Regex CyrillicSeparatorRegex();

    [GeneratedRegex(@"(.)\1+", RegexOptions.Compiled)]
    private static partial Regex RepeatedCharsRegex();

    [GeneratedRegex(@"<(?:@!?|#|@&)(\d+)>", RegexOptions.Compiled)]
    private static partial Regex MentionRegex();
}
