using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Providers;
using Jellyfin.Plugin.KasuMeta.Providers.Custom;
using Jellyfin.Plugin.KasuMeta.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.KasuMeta.Tests.Providers.Custom;

public class CustomProviderClientTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Guid Movie = Guid.Parse("66666666666666666666666666666666");

    private static (CustomProviderClient Client, FakeHandler Handler, ProviderStats Stats, List<TimeSpan> Delays) Create()
    {
        var handler = new FakeHandler();
        var stats = new ProviderStats(TimeProvider.System);
        var delays = new List<TimeSpan>();
        var client = new CustomProviderClient(
            new FakeHttpClientFactory(handler),
            new FakeConfig(),
            stats,
            NullLogger<CustomProviderClient>.Instance)
        {
            Delay = (wait, _) =>
            {
                delays.Add(wait);
                return Task.CompletedTask;
            },
        };
        return (client, handler, stats, delays);
    }

    private static CustomRequest SingleRequest(CustomProvider provider) =>
        CustomRequestPlanner.Plan(provider, FakeLibrary.Movie(Movie, "9989"), ["en-US"]).Requests[0];

    [Fact]
    public async Task Sends_a_json_get_with_the_planned_headers()
    {
        var (client, handler, stats, _) = Create();
        handler.Respond(HttpStatusCode.OK, """{"data":{"title":"x"}}""");
        var provider = SampleProviders.PerLocale();
        provider.MovieUrl = "https://api.example.com/movie/{id:Tmdb}?lang={locale}";

        using var document = await client.GetAsync(provider, SingleRequest(provider), None);

        Assert.Equal("x", document!.RootElement.GetProperty("data").GetProperty("title").GetString());
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("Bearer " + SampleProviders.Key, string.Join(',', request.Headers.GetValues("Authorization")));
        Assert.StartsWith("KasuMeta/1.2.3.0", request.Headers.UserAgent.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, stats.Snapshot()["myapi"].Requests);
    }

    [Fact]
    public async Task Unknown_ids_are_null()
    {
        var (client, handler, stats, _) = Create();
        handler.Respond(HttpStatusCode.NotFound, """{"status_message":"not found"}""");
        var provider = SampleProviders.Single();

        Assert.Null(await client.GetAsync(provider, SingleRequest(provider), None));
        Assert.Equal(1, stats.Snapshot()["tmdbx"].NotFound);
    }

    [Fact]
    public async Task A_refused_key_is_an_authentication_failure_without_the_key()
    {
        var (client, handler, stats, _) = Create();
        handler.Respond(HttpStatusCode.Unauthorized, "{}");
        var provider = SampleProviders.Single();

        var ex = await Assert.ThrowsAsync<ProviderAuthenticationException>(() => client.GetAsync(provider, SingleRequest(provider), None));

        Assert.Contains("401", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, stats.Snapshot()["tmdbx"].Failures);
    }

    [Fact]
    public async Task Retries_429_honouring_retry_after()
    {
        var (client, handler, stats, delays) = Create();
        handler.Respond(HttpStatusCode.TooManyRequests, "{}", retryAfterSeconds: 7);
        handler.Respond(HttpStatusCode.OK, "{}");
        var provider = SampleProviders.Single();

        using var document = await client.GetAsync(provider, SingleRequest(provider), None);

        Assert.NotNull(document);
        Assert.Equal([TimeSpan.FromSeconds(7)], delays);
        Assert.Equal(1, stats.Snapshot()["tmdbx"].Retries);
    }

    [Fact]
    public async Task Network_errors_never_reveal_the_key()
    {
        var (client, handler, stats, _) = Create();
        var provider = SampleProviders.Single();
        var request = SingleRequest(provider);
        for (var i = 0; i <= CustomProviderClient.MaxRetries; i++)
        {
            // A message quoting the URL, as some handlers do.
            handler.Fail(new HttpRequestException($"Connection refused ({request.Uri.AbsoluteUri})"));
        }

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(provider, request, None));

        Assert.DoesNotContain(SampleProviders.Key, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Uri.EscapeDataString(SampleProviders.Key), ex.Message, StringComparison.Ordinal);
        Assert.Contains("***", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Uri.EscapeDataString(SampleProviders.Key), stats.Snapshot()["tmdbx"].LastFailure!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_that_isnt_json_is_a_json_failure()
    {
        var (client, handler, _, _) = Create();
        handler.Respond(HttpStatusCode.OK, "<html>maintenance</html>");
        var provider = SampleProviders.Single();

        await Assert.ThrowsAsync<JsonException>(() => client.GetAsync(provider, SingleRequest(provider), None));
    }

    [Fact]
    public async Task Refuses_answers_over_the_size_cap_without_retrying()
    {
        var (client, handler, _, delays) = Create();
        handler.Respond(HttpStatusCode.OK, "[\"" + new string('a', CustomProviderClient.MaxResponseBytes) + "\"]");
        var provider = SampleProviders.Single();

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(provider, SingleRequest(provider), None));

        Assert.Contains("larger than", ex.Message, StringComparison.Ordinal);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task A_provider_without_its_key_sends_nothing()
    {
        var (client, handler, _, _) = Create();
        var provider = SampleProviders.Single();
        var request = SingleRequest(provider);
        provider.ApiKey = string.Empty;

        await Assert.ThrowsAsync<ProviderNotConfiguredException>(() => client.GetAsync(provider, request, None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Redact_hides_the_key_in_every_form()
    {
        var provider = SampleProviders.PerLocale();

        var text = CustomProviderClient.Redact(
            $"a {SampleProviders.Key} b {Uri.EscapeDataString(SampleProviders.Key)} c Bearer {SampleProviders.Key}",
            provider);

        Assert.Equal("a *** b *** c ***", text);
    }
}
