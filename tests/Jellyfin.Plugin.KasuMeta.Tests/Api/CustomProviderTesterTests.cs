using System.Net;
using System.Reflection;
using Jellyfin.Plugin.KasuMeta.Api;
using Jellyfin.Plugin.KasuMeta.Api.Models;
using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Providers;
using Jellyfin.Plugin.KasuMeta.Providers.Custom;
using Jellyfin.Plugin.KasuMeta.Tests.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.KasuMeta.Tests.Api;

public sealed class CustomProviderTesterTests : IDisposable
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Guid Movie = Guid.Parse("99999999999999999999999999999999");

    private readonly FakeLibrary _library = new();
    private readonly FakeHandler _handler = new();
    private readonly FakeConfig _config = new(SampleProviders.Config([SampleProviders.Single()]));
    private readonly CustomProviderClient _client;
    private readonly CustomProviderTester _tester;

    public CustomProviderTesterTests()
    {
        _client = new CustomProviderClient(new FakeHttpClientFactory(_handler), _config, new ProviderStats(TimeProvider.System), NullLogger<CustomProviderClient>.Instance)
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        _tester = new CustomProviderTester(_library, _client, _config);
        _library.Add(FakeLibrary.Movie(Movie, "9989"));
    }

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task Reads_the_values_and_hides_the_saved_key_it_borrowed()
    {
        _handler.Respond(HttpStatusCode.OK, """{"translations":[{"iso_639_1":"es","iso_3166_1":"MX","data":{"title":"Amenaza Virtual"}}]}""");
        var draft = SampleProviders.Single();
        draft.ApiKey = string.Empty; // the page never sends the saved key back

        var result = await _tester.TestAsync(draft, Movie, null, None);

        Assert.NotNull(result);
        Assert.Empty(result.Problems);
        Assert.Equal(new CustomText("es-MX", "name", "Amenaza Virtual"), Assert.Single(result.Values));
        var call = Assert.Single(result.Requests);
        Assert.Equal("https://api.themoviedb.org/3/movie/9989/translations?api_key=***", call.Url);
        Assert.True(call.Found);
        // The saved key was sent…
        Assert.Contains(Uri.EscapeDataString(SampleProviders.Key), Assert.Single(_handler.Requests).RequestUri!.AbsoluteUri, StringComparison.Ordinal);
        // …and comes back nowhere.
        Assert.DoesNotContain(SampleProviders.Key, System.Text.Json.JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.Contains("Amenaza Virtual", result.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_per_locale_provider_asks_one_locale_only()
    {
        _handler.Respond(HttpStatusCode.OK, """{"data":{"title":"Antitrust"}}""");
        var provider = SampleProviders.PerLocale();
        provider.MovieUrl = "https://api.example.com/movie/{id:Tmdb}?lang={locale}";

        var result = await _tester.TestAsync(provider, Movie, "es_mx", None);

        Assert.Equal("es-MX", Assert.Single(result!.Requests).Locale);
        Assert.Equal(new CustomText("es-MX", "name", "Antitrust"), Assert.Single(result.Values));
    }

    [Fact]
    public async Task Problems_and_notes_come_back_without_a_request()
    {
        var invalid = SampleProviders.Single();
        invalid.Id = "tmdb";
        var noTemplate = SampleProviders.Single();
        noTemplate.MovieUrl = string.Empty;

        var problems = await _tester.TestAsync(invalid, Movie, null, None);
        var note = await _tester.TestAsync(noTemplate, Movie, null, None);

        Assert.NotEmpty(problems!.Problems);
        Assert.Equal("TMDB translations: no URL for movies", note!.Note);
        Assert.Empty(_handler.Requests);
        Assert.Null(await _tester.TestAsync(SampleProviders.Single(), Guid.NewGuid(), null, None));
    }

    [Fact]
    public async Task A_failure_is_reported_not_thrown()
    {
        _handler.Respond(HttpStatusCode.Unauthorized, "{}");

        var result = await _tester.TestAsync(SampleProviders.Single(), Movie, null, None);

        Assert.Contains("401", result!.Error, StringComparison.Ordinal);
        Assert.False(Assert.Single(result.Requests).Found);
    }

    [Fact]
    public void The_route_is_for_administrators_only()
    {
        var policy = typeof(CustomProvidersController).GetCustomAttribute<AuthorizeAttribute>()!.Policy;

        Assert.Equal(KasuMetaController.ElevationPolicy, policy);
    }

    [Fact]
    public async Task The_route_rejects_a_missing_definition_or_a_bad_id()
    {
        var controller = new CustomProvidersController(_tester);

        Assert.IsType<BadRequestObjectResult>((await controller.Test(new CustomProviderTestRequest { ItemId = Movie.ToString("N") }, None)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Test(new CustomProviderTestRequest { Provider = new CustomProvider(), ItemId = "x" }, None)).Result);
        Assert.IsType<NotFoundResult>((await controller.Test(new CustomProviderTestRequest { Provider = SampleProviders.Single(), ItemId = Guid.NewGuid().ToString() }, None)).Result);
    }
}
