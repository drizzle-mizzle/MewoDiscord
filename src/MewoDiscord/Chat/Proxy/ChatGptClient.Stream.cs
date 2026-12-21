using System.Net.ServerSentEvents;
using System.Text.Json;

namespace MewoDiscord.Chat.Proxy;

public static partial class ChatGptClient
{
    internal static async Task<string?> ReadStreamAsync(Stream stream, Action imageStarted, CancellationToken token)
    {
        var announced = false;
        var items = new List<string>();
        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (frame.Data == "[DONE]")
            {
                break;
            }

            using var json = JsonDocument.Parse(frame.Data);
            var root = json.RootElement;
            var type = root.TryGetProperty("type", out var name) ? name.GetString() : frame.EventType;
            if (!announced && (type is "response.image_generation_call.in_progress" or "response.image_generation_call.generating" ||
                type == "response.output_item.added" && root.TryGetProperty("item", out var added) &&
                added.TryGetProperty("type", out var kind) && kind.GetString() == "image_generation_call"))
            {
                announced = true;
                imageStarted();
            }

            if (type == "response.output_item.done" && root.TryGetProperty("item", out var item))
            {
                if (!announced && item.TryGetProperty("type", out var completed) && completed.GetString() == "image_generation_call")
                {
                    announced = true;
                    imageStarted();
                }

                items.Add(item.GetRawText());
            }

            if (type == "response.completed")
            {
                var response = root.GetProperty("response");
                // Некоторые прокси передают результаты только в отдельных событиях.
                if (items.Count > 0 && (!response.TryGetProperty("output", out var output) ||
                    output.ValueKind == JsonValueKind.Null || output.GetArrayLength() == 0))
                {
                    return "{\"output\":[" + string.Join(',', items) + "]}";
                }

                return response.GetRawText();
            }

            if (type is "error" or "response.failed" or "response.incomplete")
            {
                break;
            }
        }

        return null;
    }
}
