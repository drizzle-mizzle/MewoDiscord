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

    internal static async Task<ProxyResponse> PostWithInspectionAsync(
        string path, string json, ChatTools? tools, Func<string, Task<ProxyResponse>>? send = null)
    {
        var responses = path == ResponsesPath;
        var transport = send;
        tools?.TransportUnsupported = false;

        var imageStarted = responses && tools?.Job.Started == false ? tools.ImageStarted : null;
        var buffered = false;
        send = async body =>
        {
            if (tools?.CanSend == false)
            {
                return new ProxyResponse(null);
            }

            Task<ProxyResponse> PostAsync(string content)
            {
                tools?.Job.Audit?.Record(Audit.AuditStage.ModelRequest);
                return transport?.Invoke(content) ??
                PostJsonAsync(path, content, imageStarted: imageStarted == null ? null : tools!.BeginImage,
                    cancellationToken: tools?.Job.Token ?? default);
            }

            if (imageStarted == null)
            {
                return await PostAsync(body);
            }

            if (!buffered)
            {
                var result = await PostAsync(body);
                if (!result.Unsupported || tools?.CanSend == false || tools?.ImageRequested == true)
                {
                    return result;
                }

                buffered = true;
            }

            var fallback = JsonNode.Parse(body)!.AsObject();
            fallback["stream"] = false;
            return await PostAsync(fallback.ToJsonString());
        };

        if (tools == null)
        {
            return await send(json);
        }

        // Не разбираем заново base64 всех вложений при перелистывании страниц.
        var request = JsonNode.Parse(json)!.AsObject();
        var builtins = request["tools"]?.DeepClone();
        tools.ProviderTools = responses && !tools.Job.Started && builtins is JsonArray items
            ? [.. items.OfType<JsonObject>().Select(item => item["type"]?.GetValue<string>()).OfType<string>().Where(type => type != "function")]
            : [];
        var rejected = false;
        while (tools.Available().ToArray() is { Length: > 0 } names)
        {
            AddTools(request, responses, tools.Active, names);
            var response = await send(request.ToJsonString());
            request.Remove("parallel_tool_calls");
            request.Remove("tools");
            if (builtins != null)
            {
                request["tools"] = builtins.DeepClone();
            }

            if (response.Unsupported)
            {
                if (tools.ImageRequested)
                {
                    return response;
                }

                tools.TransportUnsupported = true;
                tools.ProviderTools = [];
                request.Remove("tools");
                request.Remove("tool_choice");
                AddNotice(request, responses, "[transport_unsupported: no tools available on this retry. Use completed results only. Do not claim a new action or missing permission.]");
                return await send(request.ToJsonString());
            }

            if (response.Body == null || tools.Job.Token.IsCancellationRequested)
            {
                return response;
            }

            try
            {
                var call = ReadCall(response.Body, responses);
                if (call == null)
                {
                    return response;
                }

                if (!names.Contains(call.Value.Name))
                {
                    AddNotice(request, responses, "[tool unavailable in this step. No action was taken. Use get_help for the next step.]");
                    tools.RejectCall();
                    if (rejected)
                    {
                        request.Remove("tools");
                        request.Remove("tool_choice");
                        break;
                    }

                    rejected = true;
                    continue;
                }

                var extra = await tools.ExecuteAsync(call.Value.Name, call.Value.Arguments);
                ContinueInspection(request, responses, call.Value.Item, extra);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                BotLogger.Warning("Некорректный вызов инструмента чата ({ErrorType})", ex.GetType().Name);
                return response;
            }
        }

        if (tools.HasStagedAction)
        {
            return new(null);
        }

        if (tools.Job.Started)
        {
            request.Remove("tools");
            request.Remove("tool_choice");
            if (responses)
            {
                request["stream"] = false;
            }
        }

        return await send(request.ToJsonString());
    }

    private static void AddNotice(JsonObject request, bool responses, string text)
    {
        if (request[responses ? "input" : "messages"] is JsonArray items)
        {
            items.Add(new JsonObject { ["role"] = "developer", ["content"] = text });
        }
    }

    internal static IEnumerable<string> ToolNames => ChatTools.Registry.Keys;

    internal static void AddTools(JsonObject request, bool responses, int active, IEnumerable<string> names)
    {
        var tools = (request["tools"] ??= new JsonArray()).AsArray();
        foreach (var name in names)
        {
            var definition = ChatTools.Registry[name];
            var function = new JsonObject
            {
                ["name"] = name,
                ["description"] = definition.Description + (name is "inspect_video" or "identify_music" ? $" Active video: {active}." : ""),
                ["strict"] = false,
                ["parameters"] = JsonNode.Parse(definition.Schema.GetRawText())
            };

            if (responses)
            {
                function["type"] = "function";
                tools.Add(function);
            }
            else
            {
                tools.Add(new JsonObject { ["type"] = "function", ["function"] = function });
            }
        }

        request["parallel_tool_calls"] = false;
    }

    internal static (JsonNode Item, string Name, string Arguments)? ReadCall(string json, bool responses)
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
                fn?["name"]?.GetValue<string>() is { } name && ChatTools.Registry.ContainsKey(name) &&
                item[responses ? "call_id" : "id"]?.GetValue<string>() is { Length: > 0 } &&
                fn["arguments"]?.GetValue<string>() is { Length: <= 1024 } args)
            {
                return (item, name, args);
            }
        }

        return null;
    }

    internal static void ContinueInspection(JsonObject request, bool responses, JsonNode call, ChatTurn extra)
    {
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
    }
}
