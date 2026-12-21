using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts.X.Translation;

// Каждая попытка пишет в свой каталог. Только успешная правка карточки сохраняет файлы до вытеснения.
internal sealed class XTranslationFiles(XTranslationMessage entry) : IDisposable
{
    private readonly string _directory = Path.Combine(entry.DirectoryPath, Guid.NewGuid().ToString("N"));
    private bool _committed;

    public void Commit() => _committed = true;

    public void Dispose()
    {
        if (!_committed)
        {
            DeleteDirectory(_directory);
        }
    }

    internal static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось очистить файлы перевода X ({ErrorType})", ex.GetType().Name);
        }
    }

    public Task<XTranslationImage> SaveImageAsync(
        string variant,
        int index,
        byte[] content,
        string mimeType,
        CancellationToken cancellationToken = default) =>
        SaveMediaAsync(variant, index, content, mimeType, $".{ImageExtension(mimeType)}", cancellationToken);

    public async Task<XTranslationImage> SaveMediaAsync(
        string variant,
        int index,
        byte[] content,
        string mimeType,
        string extension,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_directory);
        var safeExtension = string.IsNullOrWhiteSpace(extension) ? ".bin" : extension;
        var fileName = $"x-{variant}-{index}{safeExtension}";
        var filePath = Path.Combine(_directory, fileName);
        await File.WriteAllBytesAsync(filePath, content, cancellationToken);
        return new XTranslationImage(filePath, fileName, mimeType, content.LongLength);
    }

    internal static string ImageExtension(string mimeType) => mimeType switch
    {
        "image/jpeg" => "jpg",
        "image/webp" => "webp",
        _ => "png"
    };
}
