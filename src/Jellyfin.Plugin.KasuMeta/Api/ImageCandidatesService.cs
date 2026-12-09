using System.Globalization;
using Jellyfin.Plugin.KasuMeta.Api.Models;
using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Providers.Tmdb;
using Jellyfin.Plugin.KasuMeta.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.KasuMeta.Api;

/// <summary>
/// The images an administrator can pick for an item, a locale and an image type: TMDB's full list
/// for the title, before KasuMeta's own choice trims it to one per language, and whatever
/// Jellyfin's installed image providers offer (TheTVDB and Fanart when their plugins are there,
/// so KasuMeta needs no key for them). A file two providers offer is listed once. The largest
/// first, as the automatic choice ranks them.
/// </summary>
public sealed class ImageCandidatesService
{
    /// <summary>How Jellyfin names TMDB as a provider; KasuMeta's own TMDB images go under it too.</summary>
    internal const string TmdbProvider = "TheMovieDb";

    private const string TmdbHost = "image.tmdb.org";

    private readonly ILibraryItemSource _library;
    private readonly ITmdbClient _tmdb;
    private readonly IRemoteImageSource _remote;
    private readonly ILocalizedMetadataStore _store;
    private readonly IKasuMetaConfigProvider _config;
    private readonly CandidateThumbnails _thumbnails;
    private readonly ILogger<ImageCandidatesService> _logger;

    public ImageCandidatesService(
        ILibraryItemSource library,
        ITmdbClient tmdb,
        IRemoteImageSource remote,
        ILocalizedMetadataStore store,
        IKasuMetaConfigProvider config,
        CandidateThumbnails thumbnails,
        ILogger<ImageCandidatesService> logger)
    {
        _library = library;
        _tmdb = tmdb;
        _remote = remote;
        _store = store;
        _config = config;
        _thumbnails = thumbnails;
        _logger = logger;
    }

    /// <summary>Gets the candidates, or null for an item the library doesn't have.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="locale">A normalized locale: its language comes first among the languages, and its stored link is marked.</param>
    /// <param name="imageType">One of <see cref="LocalizedImageTypes"/>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<ImageCandidateList?> GetAsync(Guid itemId, string locale, string imageType, CancellationToken cancellationToken)
    {
        if (_library.GetItem(itemId) is not { } item)
        {
            return null;
        }

        var offers = new List<RemoteImageOffer>();
        offers.AddRange(await TmdbOffersAsync(item, imageType, cancellationToken).ConfigureAwait(false));
        offers.AddRange(await _remote.GetAsync(itemId, imageType, cancellationToken).ConfigureAwait(false));

        var stored = (await _store.GetImagesAsync([itemId], [locale], cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(i => i.ImageType == imageType && i.Locale == locale && !i.HasFile);
        var images = Merge(offers)
            .Select(o => new ImageCandidate(
                o.Url,
                Thumbnail(itemId, imageType, o),
                o.Width,
                o.Height,
                o.Language,
                o.VoteAverage,
                o.VoteCount,
                o.Provider,
                stored is not null && SameImage(stored.Url, o.Url)))
            .ToList();

        var language = locale.Split('-')[0].ToLower(CultureInfo.InvariantCulture);
        return new ImageCandidateList(
            itemId.ToString("N", CultureInfo.InvariantCulture),
            locale,
            imageType,
            images,
            images.GroupBy(i => i.Provider, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Key)
                .ToList(),
            images.Select(i => i.Language ?? string.Empty)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(l => l == language ? 0 : l.Length == 0 ? 1 : 2)
                .ThenBy(l => l, StringComparer.Ordinal)
                .ToList());
    }

    /// <summary>
    /// One offer per image (TMDB's by its file name, since KasuMeta and Jellyfin's TMDb plugin list
    /// the same files), each with whatever any provider said of it; the largest first, then by
    /// votes, as the automatic choice ranks them.
    /// </summary>
    internal static IReadOnlyList<RemoteImageOffer> Merge(IEnumerable<RemoteImageOffer> offers) =>
        offers
            .GroupBy(o => Key(o.Url), StringComparer.Ordinal)
            .Select(g => g.Aggregate((a, b) => a with
            {
                ThumbnailUrl = a.ThumbnailUrl ?? b.ThumbnailUrl,
                Width = a.Width ?? b.Width,
                Height = a.Height ?? b.Height,
                Language = a.Language ?? b.Language,
                VoteAverage = a.VoteAverage ?? b.VoteAverage,
                VoteCount = a.VoteCount ?? b.VoteCount,
            }))
            .OrderByDescending(o => (long)(o.Width ?? 0) * (o.Height ?? 0))
            .ThenByDescending(o => o.VoteAverage ?? 0)
            .ThenByDescending(o => o.VoteCount ?? 0)
            .ThenBy(o => o.Provider, StringComparer.Ordinal)
            .ThenBy(o => o.Url, StringComparer.Ordinal)
            .ToList();

    /// <summary>Whether two URLs are the same image (TMDB's at any size are).</summary>
    internal static bool SameImage(string a, string b) => Key(a) == Key(b);

    /// <summary>
    /// The picker's copy of a candidate: TMDB's at a small size, else the provider's thumbnail,
    /// else KasuMeta's thumbnail route for it. Never the original.
    /// </summary>
    internal string Thumbnail(Guid itemId, string imageType, RemoteImageOffer offer)
    {
        if (TmdbAtSize(offer.Url, imageType) is { } tmdb)
        {
            return tmdb;
        }

        return offer.ThumbnailUrl
            ?? "KasuMeta/Images/Candidates/" + _thumbnails.Register(itemId, imageType, offer.Url);
    }

    /// <summary>A TMDB image at the picker's size (<c>/t/p/w342/…</c> for a poster), or null for another host.</summary>
    internal static string? TmdbAtSize(string url, string imageType)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host != TmdbHost)
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4 || segments[0] != "t" || segments[1] != "p")
        {
            return null;
        }

        var size = imageType == LocalizedImageTypes.Primary ? "w342" : "w300";
        return $"https://{TmdbHost}/t/p/{size}/{string.Join('/', segments.Skip(3))}";
    }

    /// <summary>Whether <paramref name="url"/> is on TMDB, which sizes its own images.</summary>
    internal static bool IsTmdb(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host == TmdbHost;

    private static string Key(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            if (uri.Host == TmdbHost)
            {
                return "tmdb:" + uri.AbsolutePath.Split('/')[^1];
            }

            return uri.Host.ToLower(CultureInfo.InvariantCulture) + uri.PathAndQuery;
        }

        return url;
    }

    private async Task<IReadOnlyList<RemoteImageOffer>> TmdbOffersAsync(
        LibraryItemInfo item,
        string imageType,
        CancellationToken cancellationToken)
    {
        var config = _config.Current;
        if (!config.TmdbEnabled || string.IsNullOrWhiteSpace(config.TmdbApiKey))
        {
            return [];
        }

        (bool Tv, int Id, int? Season)? target = item.Kind switch
        {
            ItemKind.Movie when TmdbId(item.ProviderIds) is { } id => (false, id, null),
            ItemKind.Series when TmdbId(item.ProviderIds) is { } id => (true, id, null),
            ItemKind.Season when TmdbId(item.SeriesProviderIds) is { } id && item.SeasonNumber is { } season => (true, id, season),
            _ => null,
        };
        if (target is not { } t)
        {
            return [];
        }

        try
        {
            var images = await _tmdb.GetAllImagesAsync(t.Tv, t.Id, t.Season, cancellationToken).ConfigureAwait(false);
            return images
                .Where(i => i.ImageType == imageType)
                .Select(i => new RemoteImageOffer(i.Url, null, i.Width, i.Height, i.Language, i.VoteAverage, i.VoteCount, TmdbProvider))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            ImageLog.TmdbImagesFailed(_logger, ex, item.Id);
            return [];
        }
    }

    private static int? TmdbId(IReadOnlyDictionary<string, string> ids) =>
        ids.TryGetValue(ProviderNames.Tmdb, out var raw)
        && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
        && id > 0
            ? id
            : null;
}
