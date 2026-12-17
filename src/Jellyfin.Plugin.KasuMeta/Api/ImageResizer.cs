using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Net;

namespace Jellyfin.Plugin.KasuMeta.Api;

/// <summary>Resizes an image file KasuMeta serves, the way Jellyfin resizes its own item images.</summary>
public interface IImageResizer
{
    /// <summary>
    /// Gets a copy of <paramref name="originalPath"/> at most <paramref name="maxWidth"/> pixels
    /// wide, made once and kept in Jellyfin's image cache.
    /// </summary>
    /// <returns>The file and its MIME type.</returns>
    Task<(string Path, string MimeType)> ResizeAsync(
        Guid itemId,
        string imageType,
        string originalPath,
        int maxWidth,
        CancellationToken cancellationToken);
}

/// <summary><see cref="IImageResizer"/> over Jellyfin's <see cref="IImageProcessor"/> (its SkiaSharp encoder and cache).</summary>
internal sealed class JellyfinImageResizer : IImageResizer
{
    private readonly ILibraryManager _libraryManager;
    private readonly IImageProcessor _processor;

    public JellyfinImageResizer(ILibraryManager libraryManager, IImageProcessor processor)
    {
        _libraryManager = libraryManager;
        _processor = processor;
    }

    /// <inheritdoc />
    public async Task<(string Path, string MimeType)> ResizeAsync(
        Guid itemId,
        string imageType,
        string originalPath,
        int maxWidth,
        CancellationToken cancellationToken)
    {
        var item = _libraryManager.GetItemById(itemId)
            ?? throw new InvalidOperationException("The item is gone.");
        var info = new ItemImageInfo
        {
            Path = originalPath,
            Type = Enum.TryParse<ImageType>(imageType, ignoreCase: true, out var type) ? type : ImageType.Primary,
            // The cache key: the copy is never rewritten, so its write time names this version.
            DateModified = File.GetLastWriteTimeUtc(originalPath),
        };
        var options = new ImageProcessingOptions
        {
            ItemId = itemId,
            Item = item,
            Image = info,
            MaxWidth = maxWidth,
            Quality = 90,
            SupportedOutputFormats = _processor.GetSupportedImageOutputFormats(),
        };
        var (path, mimeType, _) = await _processor.ProcessImage(options).ConfigureAwait(false);
        return (path, mimeType ?? MimeTypes.GetMimeType(path));
    }
}

/// <summary>
/// The candidates whose provider has no thumbnail, by an opaque token, for an hour: KasuMeta's
/// thumbnail route serves only these, never an address a client names.
/// </summary>
public sealed class CandidateThumbnails
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, (Guid ItemId, string ImageType, string Url, DateTimeOffset At)> _byToken = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public CandidateThumbnails(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>Registers a candidate and gets its token (the same token for the same image).</summary>
    public string Register(Guid itemId, string imageType, string url)
    {
        var now = _time.GetUtcNow();
        foreach (var (token, entry) in _byToken)
        {
            if (now - entry.At > Lifetime)
            {
                _byToken.TryRemove(token, out _);
            }
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{itemId:N}|{imageType}|{url}"))))[..32].ToLower(CultureInfo.InvariantCulture);
        _byToken[key] = (itemId, imageType, url, now);
        return key;
    }

    /// <summary>Gets what a token stands for, while it lasts.</summary>
    public (Guid ItemId, string ImageType, string Url)? Find(string token)
    {
        if (!_byToken.TryGetValue(token, out var entry))
        {
            return null;
        }

        if (_time.GetUtcNow() - entry.At > Lifetime)
        {
            _byToken.TryRemove(token, out _);
            return null;
        }

        return (entry.ItemId, entry.ImageType, entry.Url);
    }
}
