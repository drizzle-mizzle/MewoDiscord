using System.Text.Json;
using System.Text.Json.Nodes;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Proxy;

public static partial class ChatGptClient
{
    internal static ChatTurn WithInspection(ChatTurn turn, ChatTurn extra) => turn with
    {
        Text = ChatInputBudget.LimitText(turn.Text + "\n[inspection result]\n" + extra.Text),
        ImageDataUrls = [.. turn.ImageDataUrls, .. extra.ImageDataUrls]
    };

    private static async Task<ProxyResponse> PostWithInspectionAsync(
        string path, string json, IReadOnlyList<ChatTurn> turns, VideoTurn? video)
    {
        if (video?.ToolAvailable != true)
        {
            return await PostJsonAsync(path, json);
        }

        var budget = new ChatInputBudget();
        foreach (var url in turns.SelectMany(turn => turn.ImageDataUrls))
        {
            var bytes = (int)(url.AsSpan(url.IndexOf(',') + 1).TrimEnd('=').Length * 3L / 4);
            budget.TryAdd(bytes, true);
        }

        if (budget.Available(true) == 0)
        {
            return await PostJsonAsync(path, json);
        }

        var responses = path == ResponsesPath;
        var request = AddVideoTool(json, responses, video.Current!.Active + 1);
        var first = await PostJsonAsync(path, request.ToJsonString());
        if (first.Unsupported)
        {
            return await PostJsonAsync(path, json);
        }

        if (first.Body == null)
        {
            return first;
        }

        try
        {
            var call = ReadCall(first.Body, responses);
            if (call == null)
            {
                return first;
            }

            var inspection = await video.RefineAsync(call.Value.Arguments, budget);
            var next = ContinueInspection(json, responses, call.Value.Item, inspection);
            return await PostJsonAsync(path, next);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            BotLogger.Warning("Некорректный вызов просмотра видео ({ErrorType})", ex.GetType().Name);
            return first;
        }
    }

    internal static JsonObject AddVideoTool(string json, bool responses, int active)
    {
        var request = JsonNode.Parse(json)!.AsObject();
        var function = new JsonObject
        {
            ["name"] = "inspect_video",
            ["description"] = $"Inspect one interval (start, end) or frame (time) in seconds. Active video: {active}. One read per turn. Optional region: tl, tr, bl, br.",
            ["strict"] = false,
            ["parameters"] = JsonNode.Parse("""
                {"type":"object","properties":{
                  "video":{"type":"integer","minimum":1,"maximum":2},
                  "mode":{"type":"string","enum":["interval","frame"]},
                  "start":{"type":"number"},"end":{"type":"number"},"time":{"type":"number"},
                  "region":{"type":"string","enum":["tl","tr","bl","br"]}
                },"required":["video","mode"],"additionalProperties":false}
                """)
        };
        if (responses)
        {
            function["type"] = "function";
            request["tools"]!.AsArray().Add(function);
        }
        else
        {
            request["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = function });
        }

        request["parallel_tool_calls"] = false;
        return request;
    }

    internal static (JsonNode Item, string Arguments)? ReadCall(string json, bool responses)
    {
        var body = JsonNode.Parse(json);
        var calls = responses ? body?["output"] : body?["choices"]?.AsArray().FirstOrDefault()?["message"]?["tool_calls"];
        if (calls is not JsonArray list)
        {
            return null;
        }

        foreach (var item in list.OfType<JsonObject>())
        {
            var fn = responses ? item : item["function"];
            if (item["type"]?.GetValue<string>() == (responses ? "function_call" : "function") &&
                fn?["name"]?.GetValue<string>() == "inspect_video" &&
                item[responses ? "call_id" : "id"]?.GetValue<string>() is { Length: > 0 } &&
                fn["arguments"]?.GetValue<string>() is { Length: <= 1024 } args)
            {
                return (item, args);
            }
        }

        return null;
    }

    internal static string ContinueInspection(string json, bool responses, JsonNode call, ChatTurn extra)
    {
        var request = JsonNode.Parse(json)!.AsObject();
        var messages = request[responses ? "input" : "messages"]!.AsArray();
        // В ответе инструмента передаём текст, изображение идёт отдельным блоком для совместимости с обоими API.
        if (responses)
        {
            // При store=false продолжение использует служебные элементы только внутри текущего запроса.
            if (call.Parent is JsonArray output)
            {
                foreach (var item in output.TakeWhile(item => item != call).OfType<JsonObject>())
                {
                    if (item["type"]?.GetValue<string>() == "reasoning" && item["encrypted_content"] != null)
                    {
                        messages.Add(item.DeepClone());
                    }
                }
            }

            messages.Add(call.DeepClone());
            messages.Add(new JsonObject
            {
                ["type"] = "function_call_output",
                ["call_id"] = call["call_id"]!.DeepClone(),
                ["output"] = extra.Text
            });
        }
        else
        {
            messages.Add(new JsonObject { ["role"] = "assistant", ["tool_calls"] = new JsonArray(call.DeepClone()) });
            messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call["id"]!.DeepClone(), ["content"] = extra.Text });
        }

        if (extra.ImageDataUrls.Count > 0)
        {
            var view = extra with { Text = "[inspection image]" };
            messages.Add(responses ? JsonSerializer.SerializeToNode(ToResponsesInputMessage(view), _jsonOptions)
                : JsonSerializer.SerializeToNode(ToApiMessage(view), _jsonOptions));
        }

        return request.ToJsonString();
    }
}
