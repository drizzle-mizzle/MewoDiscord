using System.Text.Json;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Proxy;

public static partial class ChatGptClient
{
    private static readonly string[] _searchContentTypes = ["image", "text"];
    private static readonly string[] _searchIncludes = ["web_search_call.results"];

    internal sealed record WebPhoto(string Url, string? Source, bool Page = false);

    internal static async Task<IReadOnlyList<WebPhoto>> FindWebPhotosAsync(string query, CancellationToken token,
        Func<string, CancellationToken, Task<ProxyResponse>>? send = null)
    {
        send ??= (json, cancellation) => PostJsonAsync(ResponsesPath, json, cancellationToken: cancellation);
        var model = AppConfig.ChatGptSettings.ChatModel;
        var input = "Найди фотографии по описанию. Дай до трёх ссылок на разные страницы с подходящими фото. " +
            "Описание для поиска: " + query;
        var search = new
        {
            type = "web_search",
            search_content_types = _searchContentTypes,
            image_settings = new { max_results = 3 }
        };
        var body = JsonSerializer.Serialize(new
        {
            model,
            input,
            tools = new[] { search },
            tool_choice = "required",
            store = false,
            include = _searchIncludes
        });
        var reply = await send(body, token);
        if (reply.Unsupported)
        {
            // Старые прокси возвращают только источники текстового поиска.
            reply = await send(JsonSerializer.Serialize(new
            {
                model,
                input,
                tools = new[] { new { type = "web_search" } },
                tool_choice = "required",
                store = false
            }), token);
        }

        if (reply.Body == null)
        {
            return [];
        }

        using var doc = JsonDocument.Parse(reply.Body);
        var output = ArrayItems(doc.RootElement, "output").ToArray();
        var images = output.Where(item => Field(item, "type") == "web_search_call")
            .SelectMany(item => ArrayItems(item, "results"))
            .Where(item => Field(item, "type") == "image_result" && Field(item, "image_url") != null)
            .Select(item => new WebPhoto(Field(item, "image_url")!, Field(item, "source_website_url")));
        var sources = output.Where(item => Field(item, "type") == "message")
            .SelectMany(item => ArrayItems(item, "content"))
            .SelectMany(item => ArrayItems(item, "annotations"))
            .Where(item => Field(item, "type") == "url_citation" && Field(item, "url") != null)
            .Select(item => new WebPhoto(Field(item, "url")!, Field(item, "url"), true));
        return [.. images.Concat(sources).DistinctBy(item => item.Url).Take(3)];

        static string? Field(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        static IEnumerable<JsonElement> ArrayItems(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    }
}
