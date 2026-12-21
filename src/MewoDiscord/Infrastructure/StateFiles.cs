namespace MewoDiscord.Infrastructure;

// Одновременную запись в один файл синхронизирует вызывающий.
internal static class StateFiles
{
    internal static bool WriteAtomic(string path, IEnumerable<string> lines, string what) =>
        Write(path, what, temp => File.WriteAllLines(temp, lines));

    internal static bool WriteAtomic(string path, string content, string what) =>
        Write(path, what, temp => File.WriteAllText(temp, content));

    private static bool Write(string path, string what, Action<string> writeTo)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);

            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = path + ".tmp";
            writeTo(tempPath);
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            BotLogger.ReportFailure(FailureKind.Storage, "Ошибка записи {What} ({ErrorType})", what, ex.GetType().Name);
            return false;
        }
    }
}
