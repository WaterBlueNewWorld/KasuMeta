namespace Jellyfin.Plugin.KasuMeta.Api.Models;

/// <summary>One image an administrator can pick for an item, a locale and an image type.</summary>
/// <param name="Url">
/// The original file's absolute URL. Picking it stores it the way a link is
/// (<c>PUT /KasuMeta/Items/{itemId}/{locale}</c> with <c>Images: {type: {Url, Locked}}</c>), so
/// the lock and "back to the provider's" work as for any link.
/// </param>
/// <param name="ThumbnailUrl">
/// A small copy for the picker: absolute (TMDB at a small size, or the provider's own thumbnail),
/// or, for an image whose provider has none, the path of KasuMeta's thumbnail route relative to
/// the server's base URL with no leading slash (<c>KasuMeta/Images/Candidates/{token}</c>), to
/// fetch with the client's token. Never the original.
/// </param>
/// <param name="Width">Pixel width of the original, if known.</param>
/// <param name="Height">Pixel height of the original, if known.</param>
/// <param name="Language">Two-letter language of the text in the image (ISO 639-1); null for none.</param>
/// <param name="VoteAverage">The provider's rating of the image, if it has one.</param>
/// <param name="VoteCount">How many votes the rating stands on, if known.</param>
/// <param name="Provider">Who offers it, as Jellyfin names its providers (<c>TheMovieDb</c>, <c>TheTVDB</c>, <c>Fanart</c>).</param>
/// <param name="Current">Whether it is the link stored for this locale and type now.</param>
public sealed record ImageCandidate(
    string Url,
    string ThumbnailUrl,
    int? Width,
    int? Height,
    string? Language,
    double? VoteAverage,
    int? VoteCount,
    string Provider,
    bool Current);

/// <summary>
/// Response of <c>GET /KasuMeta/Items/{itemId}/{locale}/Images/{imageType}/Candidates</c>
/// (administrators): every image the providers offer for one item and image type, largest first.
/// </summary>
/// <param name="ItemId">The dashless Jellyfin item id.</param>
/// <param name="Locale">The normalized locale asked for.</param>
/// <param name="ImageType">Primary, Logo, Backdrop or Thumb.</param>
/// <param name="Images">The candidates: the largest first, then by votes; one per image (a file two providers offer is listed once).</param>
/// <param name="Providers">The providers that offered any, the most first: what a client filters by.</param>
/// <param name="Languages">
/// The languages of the candidates, the locale's own first, then <c>""</c> (no text in the image)
/// when any has none, then the rest by code.
/// </param>
public sealed record ImageCandidateList(
    string ItemId,
    string Locale,
    string ImageType,
    IReadOnlyList<ImageCandidate> Images,
    IReadOnlyList<string> Providers,
    IReadOnlyList<string> Languages);
