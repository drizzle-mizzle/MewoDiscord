using System.Text.RegularExpressions;

namespace MewoDiscord.Chat.Records;

internal sealed partial record ManualNote(string Text, bool NeedsConfirmation)
{
    [GeneratedRegex(@"^\s*[,.:—–-]?\s*(?:(?:что|that)\s+)?(?:<@!?(?<id>\d+)>|(?<pronoun>он|она|они|he|she|they))[\s,:—–-]+(?<text>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Subject();

    [GeneratedRegex(@"^(?:запомни|remember)[\s,]+(?:(?:что|that)\s+)?(?:<@!?\d+>|он|она|они|he|she|they)[\s,:—–-]+(?<text>[^\r\n<>?]{1,400})$", RegexOptions.IgnoreCase)]
    private static partial Regex Direct();

    [GeneratedRegex(@"\b(?:а\s+(?:ещ[её]|потом|затем)|и\s+(?:найди|покажи|пришли|расскажи|проверь|запиши|запомни|сделай)|then)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MoreActions();

    internal static (ulong User, string Text)? Automatic(History.TurnContext turn)
    {
        var request = turn.Caller.Text;
        if (!turn.HasRequest || !turn.AuthorCanInstruct || turn.Route == History.TurnRoute.Review ||
            MoreActions().IsMatch(request) || !MemberTools.ExplicitWrite(request) || Direct().Match(request) is not { Success: true } match)
        {
            return null;
        }

        var user = turn.Caller.Mentions is [var one] ? one : turn.Member?.User ?? 0;
        var text = match.Groups["text"].Value.Trim();
        return user != 0 && text.Length != 0 &&
            MemberTools.ManualText(request, text, user, null, turn.Member?.User) is { NeedsConfirmation: false } note
            ? (user, note.Text) : null;
    }

    internal static ManualNote? Parse(string body, string proposed, ulong user, string? name, ulong? previous)
    {
        var match = Subject().Match(body);
        if (!match.Success)
        {
            return body.Contains(proposed, StringComparison.Ordinal) ? new(proposed, false) : null;
        }

        var original = match.Groups["text"].Value.Trim();
        var pronoun = match.Groups["pronoun"];
        var target = pronoun.Success ? previous : ulong.TryParse(match.Groups["id"].Value, out var id) ? id : null;
        if (target != user ||
            original.Length is 0 or > 400 || original.Contains("<@"))
        {
            return null;
        }

        // Имя уже задано ID карточки. В запись попадает только текст пользователя.
        var candidate = proposed.Trim();
        var prefixes = new[] { $"<@{user}>", $"<@!{user}>", name, name == null ? null : "@" + name, pronoun.Value };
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

internal sealed partial record PendingNote(ulong Reply, NoteDraft Original, NoteWork? Work = null)
{
    [GeneratedRegex(@"^(?:(?:да|подтверждаю)[\s,:!—-]+)?(?:фиксируй|зафиксируй|запиши|запомни|сохрани)[.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Confirmation();

    internal bool Accepts(ulong actor, ulong reply, string text, DateTimeOffset now) =>
        Reply == reply && now < Original.Expires && (actor == Original.Actor || actor == Original.User) &&
        Original.Sources.Length == 0 && Original.Dependencies.Length == 0 && Confirmation().IsMatch(text.Trim());
}
