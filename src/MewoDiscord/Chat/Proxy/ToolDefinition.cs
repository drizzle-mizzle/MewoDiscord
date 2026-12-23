using System.Text.Json;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal enum ToolGroup { System, Memory, History, Search, Channels, Reports, Members, Media }
internal enum ToolEffect { Read, Inspect, Attach, Report, Stage, Ensure }

internal sealed record NextStep(string Tool, string? Ref = null, string? Group = null);

internal sealed record Availability(string State, string Reason, NextStep? Next = null)
{
    internal static readonly Availability Ready = new("ready", "ok");
    internal static readonly Availability Disabled = new("unavailable", "feature_disabled");
    internal static readonly Availability Denied = new("denied", "access_unavailable");
    internal static readonly Availability NoHistory = new("unavailable", "history_unavailable");
    internal static readonly Availability ImageLimit = Limit("image_limit");
    internal static Availability Limit(string reason) => new("limited", reason);
    internal static Availability Input(string reason, NextStep? next = null) => new("needs_input", reason, next);
    internal static Availability Source(string reason, NextStep? next = null) => new("needs_source", reason, next);
    internal bool Enabled => State == "ready";
}

internal sealed record ToolDefinition(string Name, ToolGroup Group, ToolEffect Effect, string Description,
    JsonElement Schema, Func<ChatTools, Availability> Evaluate, Func<ChatTools, ToolArguments, Task<ChatTurn>> Execute,
    bool NeedsHistory = true, bool InReview = false)
{
    internal bool Recorded => Group is not (ToolGroup.System or ToolGroup.Memory);

    internal bool Accepts(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var fields = Schema.GetProperty("properties");
        var seen = new HashSet<string>();
        foreach (var arg in args.EnumerateObject())
        {
            if (!seen.Add(arg.Name) || !fields.TryGetProperty(arg.Name, out var property) || !Valid(arg.Value, property))
            {
                return false;
            }
        }

        return !Schema.TryGetProperty("required", out var required) ||
            required.EnumerateArray().All(item => seen.Contains(item.GetString()!));
    }

    private static bool Valid(JsonElement value, JsonElement field)
    {
        bool InRange(double number, string min, string max) =>
            (!field.TryGetProperty(min, out var lower) || number >= lower.GetDouble()) &&
            (!field.TryGetProperty(max, out var upper) || number <= upper.GetDouble());

        return field.GetProperty("type").GetString() switch
        {
            "string" => value.ValueKind == JsonValueKind.String && InRange(value.GetString()!.Length, "minLength", "maxLength") &&
                (!field.TryGetProperty("enum", out var options) || options.EnumerateArray().Any(option => option.GetString() == value.GetString())),
            "array" => value.ValueKind == JsonValueKind.Array && InRange(value.GetArrayLength(), "minItems", "maxItems") &&
                value.EnumerateArray().All(item => Valid(item, field.GetProperty("items"))),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && InRange(number, "minimum", "maximum"),
            "number" => value.ValueKind == JsonValueKind.Number && double.IsFinite(value.GetDouble()) && InRange(value.GetDouble(), "minimum", "maximum"),
            _ => false
        };
    }
}

internal readonly record struct ToolArguments(string Name, JsonElement Json, bool Automatic)
{
    internal string? Get(string key) => Json.TryGetProperty(key, out var item) ? item.GetString() : null;
    internal string[] List(string key) => Json.TryGetProperty(key, out var items)
        ? [.. items.EnumerateArray().Select(value => value.GetString()!)] : [];
}
