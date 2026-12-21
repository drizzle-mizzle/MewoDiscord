namespace MewoDiscord.Infrastructure;

internal static class IniFormat
{
    internal static Dictionary<string, Dictionary<string, string>> Parse(IEnumerable<string> source, bool sections)
    {
        var result = new Dictionary<string, Dictionary<string, string>>();
        Dictionary<string, string>? current = null;
        if (!sections)
        {
            result[""] = current = [];
        }

        string? key = null;
        var lines = new List<string>();

        void Flush()
        {
            if (current != null && key != null && lines.Count > 0)
            {
                current[key] = string.Join('\n', lines);
            }

            lines.Clear();
        }

        foreach (var raw in source)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (sections && line.StartsWith('[') && line.EndsWith(']'))
            {
                Flush();
                var section = line[1..^1].Trim();
                result.TryAdd(section, []);
                current = result[section];
                key = null;
                continue;
            }

            if (current == null)
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (IsKey(line, colon))
            {
                Flush();
                key = line[..colon].Trim();
                line = line[(colon + 1)..].Trim();
            }

            if (key != null && line.Length > 0)
            {
                lines.Add(line);
            }
        }

        Flush();
        return result;
    }

    // Двоеточие в ссылке или в русском тексте не начинает новый ключ.
    internal static bool IsKey(string line, int colonIndex)
    {
        if (colonIndex <= 0 || line.AsSpan(colonIndex + 1).StartsWith("//"))
        {
            return false;
        }

        var candidate = line[..colonIndex].Trim();

        if (candidate.Length == 0 || !char.IsAsciiLetter(candidate[0]))
        {
            return false;
        }

        foreach (var c in candidate)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }
}
