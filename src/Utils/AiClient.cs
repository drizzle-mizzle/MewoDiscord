using MewoDiscord.Helpers;

namespace MewoDiscord.Utils;

/// <summary>
/// Точка входа для ИИ-запросов через OpenRouter API.
/// **Код недостижим**: точки входа ИИ-части убраны из бота, а её настройки удалены
/// из config.ini (архив промптов — Files/ai_prompts.legacy.ini). Оставлен до переезда
/// ИИ-части на прокси-API; секции читаются напрямую, поэтому оживает возвратом
/// секций и ключей в config.ini.
/// </summary>
public static class AiClient
{
    /// <summary>
    /// Ключ OpenRouter из [COMMON]. Читается напрямую: в AppConfig свойства нет,
    /// чтобы мёртвая настройка не мозолила глаза.
    /// </summary>
    private static string ApiKey => AppConfig.Get("COMMON", "OpenRouterApiKey");

    public static AiSectionConfig CensorSettings { get; } = new("AI_CENSOR_SETTINGS");
    public static AiSectionConfig SwearsCheckerSettings { get; } = new("AI_SWEARS_CHECKER_SETTINGS");
    public static AiSectionConfig ChatSettings { get; } = new("AI_CHAT_SETTINGS");
    public static AiSectionConfig ContinuationCheckerSettings { get; } = new("AI_CONTINUATION_CHECKER_SETTINGS");

    /// <summary>
    /// Типизированная секция настроек ИИ-задачи (модель, токены, промпты).
    /// </summary>
    public record AiSectionConfig(string SectionName)
    {
        public string Model => AppConfig.Get(SectionName, "Model", "x-ai/grok-3-mini");

        public int MaxTokens => AppConfig.GetInt(SectionName, "MaxTokens", 50);

        public double Temperature => AppConfig.GetDouble(SectionName, "Temperature", 1.0);

        public string SystemPrompt => AppConfig.Get(SectionName, "SystemPrompt");

        public string MessagePrompt => AppConfig.Get(SectionName, "MessagePrompt");
    }

    /// <summary>
    /// Отправляет одно сообщение и возвращает текстовый ответ.
    /// </summary>
    public static Task<string> CompleteAsync(AiSectionConfig cfg, string userMessage, string? systemPrompt = null, int? maxTokens = null, double? temperature = null) =>
        OpenRouterClient.CompleteAsync(ApiKey, cfg.Model, userMessage, systemPrompt, maxTokens, temperature);

    /// <summary>
    /// Отправляет историю сообщений и возвращает текстовый ответ.
    /// </summary>
    public static Task<string> CompleteAsync(AiSectionConfig cfg, List<OpenRouterClient.ChatMessage> messages, string? systemPrompt = null, int? maxTokens = null, double? temperature = null) =>
        OpenRouterClient.CompleteAsync(ApiKey, cfg.Model, messages, systemPrompt, maxTokens, temperature);
}
