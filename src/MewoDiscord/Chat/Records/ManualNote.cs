using System.Text.RegularExpressions;

namespace MewoDiscord.Chat.Records;

internal sealed partial record ManualNote(string Text, bool NeedsConfirmation)
{
    [GeneratedRegex(@"^\s*[,.:—–-]?\s*(?:(?:что|that)\s+)?<@!?(\d+)>[ \t,:—–-]+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Subject();

    internal static ManualNote? Parse(string body, string proposed, ulong user, string? name)
    {
        var match = Subject().Match(body);
        if (!match.Success)
        {
            return body.Contains(proposed, StringComparison.Ordinal) ? new(proposed, false) : null;
        }

        var original = match.Groups[2].Value.Trim();
        if (!ulong.TryParse(match.Groups[1].Value, out var id) || id != user ||
            original.Length is 0 or > 400 || original.Contains("<@"))
        {
            return null;
        }

        // Имя уже задано ID карточки. В запись попадает только текст пользователя.
        var candidate = proposed.Trim();
        var prefixes = new[] { $"<@{user}>", $"<@!{user}>", name, name == null ? null : "@" + name };
        var exact = Same(candidate, original) || prefixes.Any(prefix =>
            !string.IsNullOrWhiteSpace(prefix) && candidate.Length > prefix.Length &&
            candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            " \t:—–-".Contains(candidate[prefix.Length]) &&
            Same(candidate[prefix.Length..].TrimStart(' ', '\t', ':', '—', '–', '-'), original));
        return new(original, !exact);
    }

    private static bool Same(string left, string right) =>
        string.Equals(left.TrimEnd('.'), right.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
}

internal sealed partial record PendingNote(ulong Reply, NoteDraft Original)
{
    [GeneratedRegex(@"^(?:(?:да|подтверждаю)[\s,:!—-]+)?(?:фиксируй|зафиксируй|запиши|запомни|сохрани)[.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Confirmation();

    internal bool Accepts(ulong actor, ulong reply, string text, DateTimeOffset now) =>
        Reply == reply && now < Original.Expires && (actor == Original.Actor || actor == Original.User) &&
        Original.Sources.Length == 0 && Original.Dependencies.Length == 0 && Confirmation().IsMatch(text.Trim());
}
