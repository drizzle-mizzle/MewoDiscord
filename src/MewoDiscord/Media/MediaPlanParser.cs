using System.Globalization;
using System.Text.Json;

using MewoDiscord.DiscordUi;

namespace MewoDiscord.Media;

public static class MediaPlanParser
{
    internal const string PromptHeader =
        """
        Ты переводишь просьбу пользователя в план операции над медиафайлом.
        Ответь строго одним объектом JSON, без пояснений и без markdown.
        """;

    public static FfmpegRunner.MediaPlan? Parse(string answer) => Parse(answer, requireOperation: false);

    private static FfmpegRunner.MediaPlan? Parse(string answer, bool requireOperation)
    {
        var json = answer.Trim();

        if (json.StartsWith("```", StringComparison.Ordinal) && json.EndsWith("```", StringComparison.Ordinal) && json.Length >= 6)
        {
            json = json[3..^3].Trim();

            if (json.StartsWith("json", StringComparison.OrdinalIgnoreCase))
            {
                json = json[4..].Trim();
            }
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(
                field => field.Name is not ("format" or "start" or "end" or "crop" or "width" or "fps" or "audio")))
            {
                return null;
            }

            FfmpegRunner.CropBox? crop = null;

            if (root.TryGetProperty("crop", out var cropValue))
            {
                if (cropValue.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                var x = ReadInt(cropValue, "x");
                var y = ReadInt(cropValue, "y");
                var width = ReadInt(cropValue, "w");
                var height = ReadInt(cropValue, "h");

                if (width is not > 0 || height is not > 0)
                {
                    return null;
                }

                crop = new FfmpegRunner.CropBox(x ?? 0, y ?? 0, width.Value, height.Value);
            }

            string? format = null;
            if (root.TryGetProperty("format", out var formatValue))
            {
                if (formatValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(formatValue.GetString()))
                {
                    return null;
                }

                format = formatValue.GetString()!.Trim().ToLowerInvariant();
            }

            var plan = new FfmpegRunner.MediaPlan(
                format,
                ReadDouble(root, "start"),
                ReadDouble(root, "end"),
                crop,
                ReadInt(root, "width"),
                ReadInt(root, "fps"),
                ReadBool(root, "audio"));

            // Только явный {} разрешает генерацию изображения или скачивание без обработки.
            if (requireOperation && plan.IsEmpty && root.EnumerateObject().Any())
            {
                return null;
            }

            return plan.Width is <= 0 || plan.Fps is <= 0 ? null : plan;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static (FfmpegRunner.MediaPlan? Plan, string? Error) ParseAnswer(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return (null, BotMessages.MediaPlanFailed());
        }

        var plan = Parse(answer, requireOperation: true);
        return plan == null ? (null, BotMessages.MediaPlanInvalid()) : (plan, null);
    }

    // JSON экранирует табуляции и переводы строк, разделяющие записи медиа-сессий.
    public static string Serialize(FfmpegRunner.MediaPlan plan)
    {
        var map = new Dictionary<string, object>();

        if (plan.Format != null)
        {
            map["format"] = plan.Format;
        }

        if (plan.Start != null)
        {
            map["start"] = plan.Start.Value;
        }

        if (plan.End != null)
        {
            map["end"] = plan.End.Value;
        }

        if (plan.Crop != null)
        {
            map["crop"] = new Dictionary<string, int>
            {
                ["x"] = plan.Crop.X,
                ["y"] = plan.Crop.Y,
                ["w"] = plan.Crop.Width,
                ["h"] = plan.Crop.Height
            };
        }

        if (plan.Width != null)
        {
            map["width"] = plan.Width.Value;
        }

        if (plan.Fps != null)
        {
            map["fps"] = plan.Fps.Value;
        }

        if (plan.AudioOnly)
        {
            map["audio"] = true;
        }

        return JsonSerializer.Serialize(map);
    }

    private static bool ReadBool(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => throw new JsonException()
        };
    }

    private static double? ReadDouble(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        var number = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => throw new JsonException()
        };

        return double.IsFinite(number) ? number : throw new JsonException();
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        var value = ReadDouble(element, name);

        return value switch
        {
            null => null,
            < int.MinValue or > int.MaxValue => throw new JsonException(),
            _ => (int)Math.Round(value.Value)
        };
    }
}
