using MewoDiscord.Utils;

namespace MewoDiscord.Handlers;

/// <summary>
/// Файл одного варианта карточки. Байты лежат на диске, в памяти остаются только путь и метаданные.
/// </summary>
internal sealed record XTranslationImage(string FilePath, string FileName, string MimeType, long SizeBytes);

/// <summary>
/// Состояние одной X-карточки: оригинал, перевод и текущий показанный вариант.
/// Срок фиксирован при создании и не продлевается обращениями.
/// </summary>
internal sealed class XTranslationMessage(
    PostMediaHandler.PostSentMessage context,
    string directoryPath,
    DateTimeOffset now)
{
    public PostMediaHandler.PostSentMessage Context { get; } = context;

    public string DirectoryPath { get; } = directoryPath;

    public DateTimeOffset CreatedAt { get; } = now;

    public DateTimeOffset LastAccessAt { get; private set; } = now;

    public DateTimeOffset ExpiresAt { get; } = now + XTranslationMessageCache.Lifetime;

    public string? TranslatedCaption { get; private set; }

    public IReadOnlyList<XTranslationImage> OriginalImages { get; private set; } = [];

    public IReadOnlyList<XTranslationImage> TranslatedImages { get; private set; } = [];

    public bool IsTranslated { get; private set; }

    /// <summary>
    /// Восстановленная карточка сейчас показывает переведённые вложения, но их исходники
    /// после очистки кэша нужно скачать заново. Семантическая проверка и генерация для этого не нужны.
    /// </summary>
    public bool NeedsOriginalImageDownload { get; private set; }

    public bool TextTranslationStarted { get; private set; }

    public bool ImageTranslationStarted { get; private set; }

    public SemaphoreSlim OperationLock { get; } = new(1, 1);

    public bool CanTranslateText => XTranslationHandler.HasTranslatableText(Context.Post);

    public bool CanTranslateImages => XTranslationHandler.CanTranslateImages(Context.Post, Context.IsContainer);

    public bool HasTranslation => TranslatedCaption != null || TranslatedImages.Count > 0;

    public void Touch(DateTimeOffset now) => LastAccessAt = now;

    public bool TryStartText()
    {
        if (!CanTranslateText || TextTranslationStarted)
        {
            return false;
        }

        TextTranslationStarted = true;
        return true;
    }

    public bool TryStartImages()
    {
        if (!CanTranslateImages || ImageTranslationStarted)
        {
            return false;
        }

        ImageTranslationStarted = true;
        return true;
    }

    public string? CaptionFor(bool translated, string? newTranslation = null)
    {
        var knownTranslation = newTranslation ?? TranslatedCaption;
        return translated && knownTranslation != null ? knownTranslation : Context.Post.Caption;
    }

    public IReadOnlyList<XTranslationImage> ImagesFor(
        bool translated,
        IReadOnlyList<XTranslationImage>? newOriginals = null,
        IReadOnlyList<XTranslationImage>? newTranslations = null)
    {
        var originals = newOriginals ?? OriginalImages;
        var translations = newTranslations ?? TranslatedImages;
        return translated && translations.Count > 0 ? translations : originals;
    }

    public SocialPost PostFor(bool translated, string? newTranslation = null) =>
        Context.Post with { Caption = CaptionFor(translated, newTranslation) };

    public void StoreTranslatedCaption(string caption) => TranslatedCaption = caption;

    public void StoreImageVariants(
        IReadOnlyList<XTranslationImage> originals,
        IReadOnlyList<XTranslationImage> translations)
    {
        OriginalImages = originals;
        TranslatedImages = translations;
    }

    public void StoreOriginalImages(IReadOnlyList<XTranslationImage> originals) => OriginalImages = originals;

    public void StoreTranslatedImages(IReadOnlyList<XTranslationImage> translations) =>
        TranslatedImages = translations;

    public void SetRestoredView(bool translated, bool translatedImages)
    {
        SetView(translated);
        NeedsOriginalImageDownload = translated && translatedImages;
    }

    public void SetView(bool translated)
    {
        IsTranslated = translated;

        if (!translated)
        {
            // Исходная карточка снова работает как только что отправленная: обе кнопки доступны,
            // а уже сохранённые переводы остаются в кэше и не будут генерироваться повторно.
            TextTranslationStarted = false;
            ImageTranslationStarted = false;
            NeedsOriginalImageDownload = false;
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
        Directory.CreateDirectory(DirectoryPath);
        var safeExtension = string.IsNullOrWhiteSpace(extension) ? ".bin" : extension;
        var fileName = $"x-{variant}-{index}{safeExtension}";
        var filePath = Path.Combine(DirectoryPath, fileName);
        await File.WriteAllBytesAsync(filePath, content, cancellationToken);
        return new XTranslationImage(filePath, fileName, mimeType, content.LongLength);
    }

    public void DeleteFiles()
    {
        if (Directory.Exists(DirectoryPath))
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    private static string ImageExtension(string mimeType) => mimeType switch
    {
        "image/jpeg" => "jpg",
        "image/webp" => "webp",
        _ => "png"
    };
}
