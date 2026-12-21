namespace MewoDiscord.Posts.X.Translation;

internal sealed record XTranslationImage(string FilePath, string FileName, string MimeType, long SizeBytes);

internal sealed class XTranslationMessage(
    PostMediaHandler.PostSentMessage context,
    string directoryPath,
    DateTimeOffset now)
{
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly Lock _lifetime = new();
    private bool _busy;
    private bool _retired;

    public PostMediaHandler.PostSentMessage Context { get; } = context;

    public string DirectoryPath { get; } = directoryPath;

    public DateTimeOffset CreatedAt { get; } = now;

    public DateTimeOffset LastAccessAt { get; private set; } = now;

    public DateTimeOffset ExpiresAt { get; } = now + XTranslationMessageCache.Lifetime;

    public string? TranslatedCaption { get; private set; }

    public IReadOnlyList<XTranslationImage> OriginalImages { get; private set; } = [];

    public IReadOnlyList<XTranslationImage> TranslatedImages { get; private set; } = [];

    public bool IsTranslated { get; private set; }

    public bool NeedsOriginalImageDownload { get; private set; }

    public bool TextTranslationStarted { get; private set; }

    public bool ImageTranslationStarted { get; private set; }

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
            TextTranslationStarted = false;
            ImageTranslationStarted = false;
            NeedsOriginalImageDownload = false;
        }
    }

    public void AllowRetry(XTranslationKind kind)
    {
        if (kind == XTranslationKind.Text)
        {
            TextTranslationStarted = false;
        }
        else if (kind == XTranslationKind.Images)
        {
            ImageTranslationStarted = false;
        }
    }

    public async Task RunAsync(Func<Task> action)
    {
        await _operation.WaitAsync();

        try
        {
            lock (_lifetime)
            {
                if (_retired)
                {
                    return;
                }

                _busy = true;
            }

            await action();
        }
        finally
        {
            bool cleanup;

            lock (_lifetime)
            {
                cleanup = _retired && _busy;
                _busy = false;
            }

            _operation.Release();

            if (cleanup)
            {
                XTranslationFiles.DeleteDirectory(DirectoryPath);
            }
        }
    }

    // Вытеснение немедленно закрывает запись для новых операций, но сохраняет открытые файлы.
    public void Retire()
    {
        lock (_lifetime)
        {
            _retired = true;

            if (_busy)
            {
                return;
            }
        }

        XTranslationFiles.DeleteDirectory(DirectoryPath);
    }
}
