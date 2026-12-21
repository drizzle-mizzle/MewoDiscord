using MewoDiscord.Infrastructure;

namespace MewoDiscord.Legacy.OpenRouter;

public static class AiClient
{
    private static string ApiKey => AppConfig.Get("COMMON", "OpenRouterApiKey");

    public static AiSectionConfig CensorSettings { get; } = new("AI_CENSOR_SETTINGS");
    public static AiSectionConfig SwearsCheckerSettings { get; } = new("AI_SWEARS_CHECKER_SETTINGS");
    public static AiSectionConfig ChatSettings { get; } = new("AI_CHAT_SETTINGS");
    public static AiSectionConfig ContinuationCheckerSettings { get; } = new("AI_CONTINUATION_CHECKER_SETTINGS");

    public record AiSectionConfig(string SectionName)
    {
        public string Model => AppConfig.Get(SectionName, "Model", "x-ai/grok-3-mini");

        public int MaxTokens => AppConfig.GetInt(SectionName, "MaxTokens", 50);

        public double Temperature => AppConfig.GetDouble(SectionName, "Temperature", 1.0);

        public string SystemPrompt => AppConfig.Get(SectionName, "SystemPrompt");

        public string MessagePrompt => AppConfig.Get(SectionName, "MessagePrompt");
    }

    public static Task<string> CompleteAsync(AiSectionConfig cfg, string userMessage, string? systemPrompt = null, int? maxTokens = null, double? temperature = null) =>
        OpenRouterClient.CompleteAsync(ApiKey, cfg.Model, userMessage, systemPrompt, maxTokens, temperature);

    public static Task<string> CompleteAsync(AiSectionConfig cfg, List<OpenRouterClient.ChatMessage> messages, string? systemPrompt = null, int? maxTokens = null, double? temperature = null) =>
        OpenRouterClient.CompleteAsync(ApiKey, cfg.Model, messages, systemPrompt, maxTokens, temperature);
}
