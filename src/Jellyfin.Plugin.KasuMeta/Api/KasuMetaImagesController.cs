using System.Globalization;
using System.Net.Mime;
using System.Security.Claims;
using Jellyfin.Plugin.KasuMeta.Api.Models;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Localization;
using Jellyfin.Plugin.KasuMeta.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.KasuMeta.Api;

/// <summary>
/// KasuMeta's image routes beside <see cref="KasuMetaController"/>: the candidates an
/// administrator picks from (feature <c>candidates</c>), and the images KasuMeta serves itself at
/// the size asked (uploaded files, and links to hosts other than TMDB, fetched once).
/// </summary>
[ApiController]
[Authorize]
[Route("KasuMeta")]
public class KasuMetaImagesController : ControllerBase
{
    /// <summary>The narrowest copy served.</summary>
    public const int MinWidth = 16;

    /// <summary>The widest copy served; wider asks get this.</summary>
    public const int MaxWidth = 4096;

    /// <summary>The thumbnail route's width when none is asked.</summary>
    public const int DefaultThumbnailWidth = 360;

    private readonly ImageCandidatesService _candidates;
    private readonly CandidateThumbnails _thumbnails;
    private readonly ILibraryItemSource _library;
    private readonly ILocalizedMetadataStore _store;
    private readonly IImageFiles _files;
    private readonly IImageResizer _resizer;

    public KasuMetaImagesController(
        ImageCandidatesService candidates,
        CandidateThumbnails thumbnails,
        ILibraryItemSource library,
        ILocalizedMetadataStore store,
        IImageFiles files,
        IImageResizer resizer)
    {
        _candidates = candidates;
        _thumbnails = thumbnails;
        _library = library;
        _store = store;
        _files = files;
        _resizer = resizer;
    }

    /// <summary>
    /// Admin: every image the providers offer for one item and image type, largest first, to pick
    /// from: TMDB's full list and Jellyfin's installed image providers' (TheTVDB, Fanart). Store a
    /// pick as a link with <c>PUT /KasuMeta/Items/{itemId}/{locale}</c>.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="locale">The locale being edited: its stored link is marked, its language listed first.</param>
    /// <param name="imageType">Primary, Logo, Backdrop or Thumb (any casing).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <response code="200">The candidates; empty when no provider offers any.</response>
    /// <response code="400">Bad locale or image type.</response>
    /// <response code="403">Not an administrator.</response>
    /// <response code="404">No such item in the library.</response>
    [HttpGet("Items/{itemId}/{locale}/Images/{imageType}/Candidates")]
    [Authorize(Policy = KasuMetaController.ElevationPolicy)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ImageCandidateList>> GetCandidates(
        [FromRoute] Guid itemId,
        [FromRoute] string locale,
        [FromRoute] string imageType,
        CancellationToken cancellationToken)
    {
        if (!LocaleChain.TryNormalize(locale, out var normalized))
        {
            return BadRequest("Locale must be a BCP-47 code such as es-MX.");
        }

        if (!KasuMetaController.TryParseImageTypes([imageType], out var types, out _))
        {
            return BadRequest($"Unknown image type '{imageType}'.");
        }

        var list = await _candidates.GetAsync(itemId, normalized, types.Single(), cancellationToken).ConfigureAwait(false);
        return list is null ? NotFound() : list;
    }

    /// <summary>
    /// Admin: the picker's copy of a candidate whose provider has no thumbnail of its own, by the
    /// token in its <c>ThumbnailUrl</c>; fetched once, then resized.
    /// </summary>
    /// <param name="token">The token from a candidates answer (valid for an hour).</param>
    /// <param name="maxWidth">The widest the copy may be (360 when not given).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <response code="200">The image.</response>
    /// <response code="403">Not an administrator.</response>
    /// <response code="404">Unknown or expired token, or the image couldn't be fetched.</response>
    [HttpGet("Images/Candidates/{token}")]
    [Authorize(Policy = KasuMetaController.ElevationPolicy)]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK, "image/webp", "image/jpeg", "image/png")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> GetCandidateThumbnail(
        [FromRoute] string token,
        [FromQuery] int? maxWidth,
        CancellationToken cancellationToken)
    {
        if (_thumbnails.Find(token) is not { } candidate
            || await _files.GetRemoteAsync(candidate.Url, cancellationToken).ConfigureAwait(false) is not { } original)
        {
            return NotFound();
        }

        var (path, mimeType) = await _resizer.ResizeAsync(
            candidate.ItemId,
            candidate.ImageType,
            original,
            Clamp(maxWidth ?? DefaultThumbnailWidth),
            cancellationToken).ConfigureAwait(false);
        Response.Headers.CacheControl = "private, max-age=3600";
        Response.Headers.XContentTypeOptions = "nosniff";
        return PhysicalFile(path, mimeType);
    }

    /// <summary>
    /// One item's stored image in one locale, served by KasuMeta at the size asked: an uploaded
    /// file, or a link to a host other than TMDB (TMDB sizes its own), fetched once and kept. What
    /// an overlay's <c>Served</c> path points at. Without <paramref name="maxWidth"/>, the original.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="locale">The stored locale (an overlay's <c>ResolvedLocale</c>).</param>
    /// <param name="imageType">Primary, Logo, Backdrop or Thumb (any casing).</param>
    /// <param name="maxWidth">The widest the copy may be (16 to 4096 pixels).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <response code="200">The image.</response>
    /// <response code="304">Unchanged since the ETag sent in If-None-Match.</response>
    /// <response code="400">Bad locale or image type.</response>
    /// <response code="404">Nothing KasuMeta serves stored there (no image, a TMDB link, or an image that couldn't be fetched), or the item isn't visible.</response>
    [HttpGet("Items/{itemId}/{locale}/Images/{imageType}/Served")]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK, "image/webp", "image/jpeg", "image/png", "image/gif")]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> GetServedImage(
        [FromRoute] Guid itemId,
        [FromRoute] string locale,
        [FromRoute] string imageType,
        [FromQuery] int? maxWidth,
        CancellationToken cancellationToken)
    {
        if (!LocaleChain.TryNormalize(locale, out var normalized))
        {
            return BadRequest("Locale must be a BCP-47 code such as es-MX.");
        }

        if (!KasuMetaController.TryParseImageTypes([imageType], out var types, out _))
        {
            return BadRequest($"Unknown image type '{imageType}'.");
        }

        var type = types.Single();
        if (!TryGetCaller(out var userId))
        {
            return Forbid();
        }

        if (userId is { } id && !_library.FilterVisible(id, [itemId]).Contains(itemId))
        {
            return NotFound();
        }

        var stored = (await _store.GetImagesAsync([itemId], [normalized], cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(i => i.ImageType == type && i.Locale == normalized);
        if (stored is null || (!stored.HasFile && ImageCandidatesService.IsTmdb(stored.Url)))
        {
            return NotFound();
        }

        var width = maxWidth is > 0 ? Clamp(maxWidth.Value) : (int?)null;
        var etag = string.Create(
            CultureInfo.InvariantCulture,
            $"\"{stored.UpdatedAt.ToUnixTimeSeconds()}-{width?.ToString(CultureInfo.InvariantCulture) ?? "o"}\"");
        if (Request.Headers.IfNoneMatch.Any(v => v is not null && v.Split(',').Any(t => t.Trim() == etag)))
        {
            KeepInBrowser(etag);
            return StatusCode(StatusCodes.Status304NotModified);
        }

        string? original;
        if (stored.HasFile)
        {
            original = await _files.GetUploadAsync(
                string.Create(CultureInfo.InvariantCulture, $"{itemId:N}|{normalized}|{type}|{stored.UpdatedAt.ToUnixTimeSeconds()}"),
                async token => (await _store.GetImageFileAsync(itemId, normalized, type, token).ConfigureAwait(false))?.Data,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            original = await _files.GetRemoteAsync(stored.Url, cancellationToken).ConfigureAwait(false);
        }

        if (original is null)
        {
            // Not for a day like the image: the host may be back in a moment.
            Response.Headers.CacheControl = "no-store";
            return NotFound();
        }

        if (width is null || !ImageFiles.CanResize(original))
        {
            KeepInBrowser(etag);
            return PhysicalFile(original, ImageFiles.ContentType(original));
        }

        var (path, mimeType) = await _resizer.ResizeAsync(itemId, type, original, width.Value, cancellationToken).ConfigureAwait(false);
        KeepInBrowser(etag);
        return PhysicalFile(path, mimeType);
    }

    private void KeepInBrowser(string etag)
    {
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "private, max-age=86400";
        Response.Headers.XContentTypeOptions = "nosniff";
    }

    private static int Clamp(int width) => Math.Clamp(width, MinWidth, MaxWidth);

    /// <summary>The caller: a user id, or null for an API key (which sees everything); false for neither.</summary>
    private bool TryGetCaller(out Guid? userId)
    {
        var principal = User ?? new ClaimsPrincipal();
        if (Guid.TryParse(principal.FindFirst(KasuMetaController.UserIdClaim)?.Value, out var id) && id != Guid.Empty)
        {
            userId = id;
            return true;
        }

        userId = null;
        return bool.TryParse(principal.FindFirst(KasuMetaController.IsApiKeyClaim)?.Value, out var isApiKey) && isApiKey;
    }
}
