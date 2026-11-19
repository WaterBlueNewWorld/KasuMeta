using System.Net.Mime;
using Jellyfin.Plugin.KasuMeta.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.KasuMeta.Api;

/// <summary>Admin routes for custom providers. Contract: api/openapi.yaml.</summary>
[ApiController]
[Authorize(Policy = KasuMetaController.ElevationPolicy)]
[Route("KasuMeta/CustomProviders")]
[Produces(MediaTypeNames.Application.Json)]
public class CustomProvidersController : ControllerBase
{
    private readonly CustomProviderTester _tester;

    public CustomProvidersController(CustomProviderTester tester)
    {
        _tester = tester;
    }

    /// <summary>
    /// Tries a custom provider definition (saved or not) on one item: sends its requests for one
    /// locale and returns what its paths read, plus the raw response. Stores nothing. Keys never
    /// come back: an empty key borrows the saved provider's of the same id.
    /// </summary>
    /// <response code="200">Tried; problems, a note or an error say what went wrong, if anything.</response>
    /// <response code="400">No definition, or the item id isn't a GUID.</response>
    /// <response code="403">Not an administrator.</response>
    /// <response code="404">No such item in the library.</response>
    [HttpPost("Test")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CustomProviderTestResult>> Test(
        [FromBody] CustomProviderTestRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Provider is null)
        {
            return BadRequest("Send the provider definition.");
        }

        if (!Guid.TryParse(request.ItemId, out var itemId))
        {
            return BadRequest("ItemId must be a Jellyfin item id.");
        }

        var result = await _tester.TestAsync(request.Provider, itemId, request.Locale, cancellationToken).ConfigureAwait(false);
        return result is null ? NotFound() : result;
    }
}
