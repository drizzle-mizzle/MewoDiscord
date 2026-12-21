using MewoDiscord.Helpers;

namespace MewoDiscord.Utils;

/// <summary>
/// Эксклюзивный слот, временный каталог и бюджет диска одной медиаоперации.
/// </summary>
public sealed class MediaWorkspace : IDisposable
{
    /// <summary>
    /// Сколько ждать слот короткой операции над вложением из чата.
    /// </summary>
    public static readonly TimeSpan ConvertGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Скачиванию ждать бессмысленно: впереди могут быть минуты работы.
    /// </summary>
    public static readonly TimeSpan DownloadGrace = TimeSpan.Zero;

    /// <summary>
    /// Целевой резерв свободного места на томе.
    /// </summary>
    internal const long ReserveBytes = 512L * 1024 * 1024;

    private const string JobsDirectory = ".mewo-jobs";
    private const string OwnerFile = ".mewo-owner";

    /// <summary>
    /// Пауза перед повтором удаления: только что убитый процесс может ещё держать хэндл.
    /// </summary>
    private const int DeleteRetryMs = 200;

    private static readonly SemaphoreSlim _slot = new(1, 1);
    private static readonly EnumerationOptions _files = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };

    /// <summary>
    /// Чем занят слот прямо сейчас. Пишется и чистится только под захваченным слотом,
    /// поэтому читателю достаётся либо актуальное описание, либо «свободно».
    /// </summary>
    private static volatile string? _busy;

    private readonly FileStream _owner;
    private readonly long _budgetBytes;
    private readonly Func<long?> _freeSpace;
    private int _released;

    /// <summary>
    /// Описание текущей операции для отказа тому, кому слота не хватило.
    /// </summary>
    public static string BusyWith => _busy ?? "другим файлом";

    private MediaWorkspace(string fullPath, long budgetBytes, Func<long?> freeSpace)
    {
        FullPath = fullPath;
        _budgetBytes = budgetBytes;
        _freeSpace = freeSpace;
        _owner = File.Open(PathFor(OwnerFile), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    /// <summary>
    /// Каталог этой операции. Всё, что в нём появилось, будет удалено.
    /// </summary>
    public string FullPath { get; }

    internal (long UsedBytes, long RemainingBytes)? Measure()
    {
        if (DirectorySize(FullPath) is not { } used || _freeSpace() is not { } free)
        {
            return null;
        }

        return (used, Math.Min(_budgetBytes - used, free - ReserveBytes));
    }

    /// <summary>
    /// Занимает слот и выдаёт чистый каталог. null — слот занят другой операцией.
    /// <paramref name="what"/> — чем заняли слот, это увидит следующий за нами.
    /// </summary>
    public static Task<MediaWorkspace?> TryAcquireAsync(TimeSpan wait, string what) =>
        TryAcquireAsync(wait, what, AppConfig.MediaSettings.WorkDirectory, (long)AppConfig.MediaSettings.BudgetMb * 1024 * 1024);

    internal static async Task<MediaWorkspace?> TryAcquireAsync(
        TimeSpan wait, string what, string root, long budgetBytes, Func<long?>? freeSpace = null)
    {
        if (!await _slot.WaitAsync(wait))
        {
            return null;
        }

        _busy = what;

        try
        {
            var jobs = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(root), JobsDirectory));

            if (jobs.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException("Служебный каталог медиа не должен быть ссылкой");
            }

            Sweep(jobs);
            var path = Path.Combine(jobs.FullName, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);

            return new MediaWorkspace(path, Math.Max(0, budgetBytes), freeSpace ?? (() => FreeSpace(path)));
        }
        catch
        {
            // Каталог не создался — значит и слот не наш
            _busy = null;
            _slot.Release();
            throw;
        }
    }

    /// <summary>
    /// Путь внутри каталога операции. Имя строит код: пользовательское имя файла
    /// в файловую систему не попадает.
    /// </summary>
    public string PathFor(string name) => Path.Combine(FullPath, name);

    /// <summary>
    /// Сносит неудачный артефакт: следующий круг пережатия начинается с чистого места.
    /// </summary>
    public static void Delete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось убрать промежуточный файл {Path}: {Message}", path, ex.Message);
        }
    }

    public void Dispose()
    {
        // Ровно один раз: Dispose вызывают и using, и ручной откат по ошибке
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        try
        {
            _owner.Dispose();
            DeleteJob(new DirectoryInfo(FullPath));
        }
        finally
        {
            _busy = null;
            _slot.Release();
        }
    }

    #region Internals

    /// <summary>
    /// Старые каталоги без маркера нельзя отличить от чужих данных.
    /// </summary>
    private static void Sweep(DirectoryInfo jobs)
    {
        try
        {
            foreach (var directory in jobs.EnumerateDirectories())
            {
                DeleteJob(directory);
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось прибраться в рабочем каталоге: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Другой процесс удерживает маркер активной операции открытым.
    /// </summary>
    private static void DeleteJob(DirectoryInfo directory)
    {
        if (!Guid.TryParseExact(directory.Name, "N", out _))
        {
            return;
        }

        var marker = new FileInfo(Path.Combine(directory.FullName, OwnerFile));

        try
        {
            if (directory.Parent!.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || !directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || !marker.Exists || marker.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return;
            }

            using var lease = marker.Open(FileMode.Open, FileAccess.Read, FileShare.None);
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                ClearReadOnly(directory.FullName);
                directory.Delete(recursive: true);
                return;
            }
            catch (IOException) when (attempt == 0)
            {
                // Только что убитый процесс может ещё держать файл открытым
                Thread.Sleep(DeleteRetryMs);
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Не удалось удалить каталог операции {Directory}: {Message}", directory.Name, ex.Message);
                return;
            }
        }
    }

    private static void ClearReadOnly(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*", _files))
        {
            var attributes = File.GetAttributes(path);

            if (attributes.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
    }

    private static long? DirectorySize(string directory)
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateFiles("*", _files).Sum(file => file.Length);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось посчитать размер каталога {Directory}: {Message}", directory, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Свободное место на томе рабочего каталога. Точка монтирования ищется по самому
    /// длинному совпадающему префиксу: на Linux корень пути /media — это /,
    /// то есть совсем другая файловая система.
    /// </summary>
    private static long? FreeSpace(string fullPath)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var mount = DriveInfo.GetDrives()
                .Where(drive => fullPath.StartsWith(
                    Path.EndsInDirectorySeparator(drive.Name) ? drive.Name : drive.Name + Path.DirectorySeparatorChar, comparison))
                .OrderByDescending(drive => drive.Name.Length)
                .FirstOrDefault();

            return mount?.AvailableFreeSpace;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось узнать свободное место: {Message}", ex.Message);
            return null;
        }
    }

    #endregion
}
