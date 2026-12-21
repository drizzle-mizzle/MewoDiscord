using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Proxy;

public static class ChatGptAuthClient
{
    private const string AuthUrlPath = "/v0/management/codex-auth-url";
    private const string CallbackPath = "/v0/management/oauth-callback";
    private const string AuthStatusPath = "/v0/management/get-auth-status";
    private const string AuthFilesPath = "/v0/management/auth-files";

    private const int LoginPollAttempts = 30;

    private const int LoginPollDelayMs = 1000;

    private const int RequestTimeoutSeconds = 15;

    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds)
    };

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public record LoginStart(string Url, string State);

    public record LoginResult(bool Ok, string? Error);

    public record ChatGptAccount(string Name, string? Email, bool Disabled, bool Unavailable, string? StatusMessage);

    internal record AuthStatus(string Status, string? Error);

    public static async Task<LoginStart?> BeginLoginAsync()
    {
        if (!IsReady())
        {
            return null;
        }

        var response = await SendAsync(HttpMethod.Get, AuthUrlPath);

        if (response == null || response.Value.Status < 200 || response.Value.Status >= 300)
        {
            return null;
        }

        return HandleLoginStart(response.Value.Body);
    }

    internal static LoginStart? HandleLoginStart(string body)
    {
        var start = ParseLoginStartResponse(body);

        if (start != null)
        {
            BotLogger.LogAi(BotLogger.ChatGptThreadKey, "🔐 Начат OAuth-логин Codex");
        }

        return start;
    }

    public static async Task<LoginResult> CompleteLoginAsync(string redirectUrl)
    {
        if (!IsReady())
        {
            return new LoginResult(false, "прокси недоступен или не задан ChatGptManagementKey");
        }

        var state = ExtractStateFromRedirectUrl(redirectUrl);

        if (state == null)
        {
            return new LoginResult(false, "в ссылке нет параметров code и state — нужен полный URL из адресной строки");
        }

        var response = await SendAsync(HttpMethod.Post, CallbackPath, BuildOAuthCallbackJson(redirectUrl));

        if (response == null)
        {
            return new LoginResult(false, "прокси недоступен");
        }

        if (response.Value.Status < 200 || response.Value.Status >= 300)
        {
            return new LoginResult(false, $"прокси отклонил ссылку ({response.Value.Status}) — возможно, сессия логина истекла, начни заново");
        }

        // Прокси меняет код на токены в фоне — опрашиваем статус
        for (var attempt = 0; attempt < LoginPollAttempts; attempt++)
        {
            await Task.Delay(LoginPollDelayMs);

            var statusResponse = await SendAsync(HttpMethod.Get, $"{AuthStatusPath}?state={Uri.EscapeDataString(state)}");

            if (statusResponse == null)
            {
                continue;
            }

            var status = ParseAuthStatusResponse(statusResponse.Value.Body);

            if (status.Status == "ok")
            {
                BotLogger.LogAi(BotLogger.ChatGptThreadKey, "✅ OAuth-логин Codex завершён");
                return new LoginResult(true, null);
            }

            if (status.Status == "error")
            {
                return new LoginResult(false, status.Error ?? "неизвестная ошибка");
            }
        }

        return new LoginResult(false, "прокси не подтвердил логин за отведённое время");
    }

    public static async Task<IReadOnlyList<ChatGptAccount>?> GetAccountsAsync()
    {
        if (!IsReady())
        {
            return null;
        }

        var response = await SendAsync(HttpMethod.Get, AuthFilesPath);

        if (response == null || response.Value.Status < 200 || response.Value.Status >= 300)
        {
            return null;
        }

        return ParseAuthFilesResponse(response.Value.Body);
    }

    // null означает, что состояние прокси неизвестно.
    public static async Task<bool?> HasWorkingAccountAsync()
    {
        var accounts = await GetAccountsAsync();

        return accounts?.Any(account => !account.Disabled && !account.Unavailable);
    }

    #region Внутренности

    // Management API использует отдельный пароль.
    private static bool IsReady()
    {
        if (!AppConfig.UseChatGpt)
        {
            BotLogger.Warning("ChatGPT-часть выключена (UseChatGpt: false)");
            return false;
        }

        if (string.IsNullOrEmpty(AppConfig.ChatGptProxyUrl) || string.IsNullOrEmpty(AppConfig.ChatGptManagementKey))
        {
            BotLogger.Warning("ChatGptProxyUrl или ChatGptManagementKey не заданы");
            return false;
        }

        return true;
    }

    private static async Task<(int Status, string Body)?> SendAsync(HttpMethod method, string path, string? json = null)
    {
        var url = AppConfig.ChatGptProxyUrl.TrimEnd('/') + path;

        try
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Add("X-Management-Key", AppConfig.ChatGptManagementKey);

            if (json != null)
            {
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _http.SendAsync(request);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                BotLogger.Error("Ошибка Management API прокси, HTTP {StatusCode}", (int)response.StatusCode);
            }

            return ((int)response.StatusCode, responseBody);
        }
        catch (Exception ex)
        {
            BotLogger.Error("Management API прокси недоступен: {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    internal static LoginStart? ParseLoginStartResponse(string json)
    {
        try
        {
            var response = JsonSerializer.Deserialize<LoginStartResponse>(json, _jsonOptions);

            if (string.IsNullOrEmpty(response?.Url) || string.IsNullOrEmpty(response.State))
            {
                return null;
            }

            return new LoginStart(response.Url, response.State);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? ExtractStateFromRedirectUrl(string url)
    {
        var queryIndex = url.IndexOf('?');

        if (queryIndex < 0 || queryIndex == url.Length - 1)
        {
            return null;
        }

        string? code = null;
        string? state = null;

        foreach (var pair in url[(queryIndex + 1)..].Split('&'))
        {
            var eqIndex = pair.IndexOf('=');

            if (eqIndex <= 0)
            {
                continue;
            }

            var key = pair[..eqIndex];
            var value = Uri.UnescapeDataString(pair[(eqIndex + 1)..]);

            if (key == "code")
            {
                code = value;
            }
            else if (key == "state")
            {
                state = value;
            }
        }

        return string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state) ? null : state;
    }

    internal static string BuildOAuthCallbackJson(string redirectUrl)
    {
        var request = new OAuthCallbackRequest
        {
            Provider = "codex",
            RedirectUrl = redirectUrl
        };

        return JsonSerializer.Serialize(request, _jsonOptions);
    }

    internal static AuthStatus ParseAuthStatusResponse(string json)
    {
        try
        {
            var response = JsonSerializer.Deserialize<AuthStatusResponse>(json, _jsonOptions);

            if (string.IsNullOrEmpty(response?.Status))
            {
                return new AuthStatus("error", "пустой ответ прокси");
            }

            return new AuthStatus(response.Status, response.Error);
        }
        catch (JsonException)
        {
            return new AuthStatus("error", "нечитаемый ответ прокси");
        }
    }

    internal static IReadOnlyList<ChatGptAccount>? ParseAuthFilesResponse(string json)
    {
        try
        {
            var response = JsonSerializer.Deserialize<AuthFilesResponse>(json, _jsonOptions);
            var result = new List<ChatGptAccount>();

            if (response?.Files == null || response.Files.Any(file => file?.Provider == null))
            {
                return null;
            }

            foreach (var file in response.Files)
            {
                if (!string.Equals(file.Provider, "codex", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(new ChatGptAccount(
                    file.Name ?? "(без имени)",
                    file.Email,
                    file.Disabled,
                    file.Unavailable,
                    file.StatusMessage));
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    #endregion

    #region Модели данных

    private class LoginStartResponse
    {
        [JsonPropertyName("status")]
        public string? Status { get; init; }

        [JsonPropertyName("url")]
        public string? Url { get; init; }

        [JsonPropertyName("state")]
        public string? State { get; init; }
    }

    private class OAuthCallbackRequest
    {
        [JsonPropertyName("provider")]
        public required string Provider { get; init; }

        [JsonPropertyName("redirect_url")]
        public required string RedirectUrl { get; init; }
    }

    private class AuthStatusResponse
    {
        [JsonPropertyName("status")]
        public string? Status { get; init; }

        [JsonPropertyName("error")]
        public string? Error { get; init; }
    }

    private class AuthFilesResponse
    {
        [JsonPropertyName("files")]
        public List<AuthFileEntry>? Files { get; init; }
    }

    private class AuthFileEntry
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("provider")]
        public string? Provider { get; init; }

        [JsonPropertyName("email")]
        public string? Email { get; init; }

        [JsonPropertyName("disabled")]
        public bool Disabled { get; init; }

        [JsonPropertyName("unavailable")]
        public bool Unavailable { get; init; }

        [JsonPropertyName("status_message")]
        public string? StatusMessage { get; init; }
    }

    #endregion
}
