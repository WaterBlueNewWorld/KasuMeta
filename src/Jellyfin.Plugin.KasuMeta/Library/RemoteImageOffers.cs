using System.Globalization;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.KasuMeta.Library;

/// <summary>One image a provider offers for an item.</summary>
/// <param name="Url">The original file's absolute URL.</param>
/// <param name="ThumbnailUrl">A smaller copy the provider serves, if it has one.</param>
/// <param name="Width">Pixel width, if known.</param>
/// <param name="Height">Pixel height, if known.</param>
/// <param name="Language">Two-letter language of the text in the image (ISO 639-1); null for none.</param>
/// <param name="VoteAverage">The provider's rating of the image, if it has one.</param>
/// <param name="VoteCount">How many votes the rating stands on, if known.</param>
/// <param name="Provider">Who offers it, as Jellyfin names its providers (<c>TheMovieDb</c>, <c>TheTVDB</c>, …).</param>
public sealed record RemoteImageOffer(
    string Url,
    string? ThumbnailUrl,
    int? Width,
    int? Height,
    string? Language,
    double? VoteAverage,
    int? VoteCount,
    string Provider);

/// <summary>
/// The images Jellyfin's own image providers offer for an item: whatever is installed (its TMDb,
/// and TheTVDB or Fanart when their plugins are), all languages. KasuMeta needs no key of its own
/// for them. An interface so the candidates can be tested without Jellyfin's provider manager.
/// </summary>
public interface IRemoteImageSource
{
    /// <summary>Gets the images of <paramref name="imageType"/> (Primary, Logo, Backdrop or Thumb) offered for an item.</summary>
    /// <returns>The offers; empty for an unknown item or type.</returns>
    Task<IReadOnlyList<RemoteImageOffer>> GetAsync(Guid itemId, string imageType, CancellationToken cancellationToken);
}

/// <summary><see cref="IRemoteImageSource"/> over Jellyfin's <see cref="IProviderManager"/>, as its own "Find online" asks it.</summary>
internal sealed class JellyfinRemoteImageSource : IRemoteImageSource
{
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providers;
    private readonly ILogger<JellyfinRemoteImageSource> _logger;

    public JellyfinRemoteImageSource(
        ILibraryManager libraryManager,
        IProviderManager providers,
        ILogger<JellyfinRemoteImageSource> logger)
    {
        _libraryManager = libraryManager;
        _providers = providers;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RemoteImageOffer>> GetAsync(Guid itemId, string imageType, CancellationToken cancellationToken)
    {
        if (_libraryManager.GetItemById(itemId) is not { } item
            || !Enum.TryParse<ImageType>(imageType, ignoreCase: true, out var type))
        {
            return [];
        }

        // As Jellyfin's own RemoteImageController asks: every provider, disabled ones included,
        // every language.
        var query = new RemoteImageQuery(string.Empty)
        {
            ImageType = type,
            IncludeAllLanguages = true,
            IncludeDisabledProviders = true,
        };
        try
        {
            var images = await _providers.GetAvailableRemoteImages(item, query, cancellationToken).ConfigureAwait(false);
            return images
                .Where(i => !string.IsNullOrWhiteSpace(i.Url))
                .Select(i => new RemoteImageOffer(
                    i.Url.Trim(),
                    string.IsNullOrWhiteSpace(i.ThumbnailUrl) ? null : i.ThumbnailUrl.Trim(),
                    i.Width is > 0 ? i.Width : null,
                    i.Height is > 0 ? i.Height : null,
                    string.IsNullOrWhiteSpace(i.Language) ? null : i.Language.Trim().ToLower(CultureInfo.InvariantCulture),
                    i.CommunityRating,
                    i.VoteCount,
                    string.IsNullOrWhiteSpace(i.ProviderName) ? "?" : i.ProviderName))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Api.ImageLog.ProvidersFailed(_logger, ex, itemId);
            return [];
        }
    }
}
