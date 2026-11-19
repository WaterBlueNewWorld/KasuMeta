using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Providers.Custom;
using Jellyfin.Plugin.KasuMeta.Tests.Support;

namespace Jellyfin.Plugin.KasuMeta.Tests.Providers.Custom;

public class CustomRequestPlannerTests
{
    private static readonly Guid Id = Guid.Parse("55555555555555555555555555555555");
    private static readonly string[] Locales = ["en-US", "es-MX", "es-ES"];

    [Fact]
    public void Per_locale_sends_one_request_per_locale_with_the_key_in_a_header()
    {
        var item = FakeLibrary.WithIds(Id, ItemKind.Series, ("AniList", "154587"));

        var plan = CustomRequestPlanner.Plan(SampleProviders.PerLocale(), item, Locales);

        Assert.Null(plan.Note);
        Assert.Equal(Locales, plan.Requests.Select(r => r.Locale));
        Assert.Equal("https://api.example.com/anime/154587?lang=es-MX", plan.Requests[1].Uri.AbsoluteUri);
        Assert.Contains(new KeyValuePair<string, string>("Authorization", "Bearer " + SampleProviders.Key), plan.Requests[0].Headers);
    }

    [Fact]
    public void Provider_id_keys_match_ignoring_case_and_values_are_escaped()
    {
        var item = FakeLibrary.WithIds(Id, ItemKind.Series, ("anilist", "a/b c"));

        var request = Assert.Single(CustomRequestPlanner.Plan(SampleProviders.PerLocale(), item, ["en-US"]).Requests);

        Assert.Equal("https://api.example.com/anime/a%2Fb%20c?lang=en-US", request.Uri.AbsoluteUri);
    }

    [Fact]
    public void A_language_only_template_asks_once_per_language()
    {
        var episode = FakeLibrary.Child(Id, ItemKind.Episode, [], [("AniList", "154587")], season: 1, episode: 5);

        var plan = CustomRequestPlanner.Plan(SampleProviders.PerLocale(), episode, Locales);

        Assert.Equal(["en", "es"], plan.Requests.Select(r => r.Locale));
        Assert.Equal("https://api.example.com/anime/154587/episodes/1/5?lang=es", plan.Requests[1].Uri.AbsoluteUri);
    }

    [Fact]
    public void Single_mode_sends_one_request_with_the_key_in_the_query()
    {
        var movie = FakeLibrary.Movie(Id, "9989");

        var request = Assert.Single(CustomRequestPlanner.Plan(SampleProviders.Single(), movie, Locales).Requests);

        Assert.Null(request.Locale);
        Assert.Equal("https://api.themoviedb.org/3/movie/9989/translations?api_key=s3cret%2Fkey%2B1", request.Uri.AbsoluteUri);
        Assert.Empty(request.Headers);
    }

    [Fact]
    public void Locale_header_and_extra_headers_are_sent()
    {
        var provider = SampleProviders.PerLocale();
        provider.SeriesUrl = "https://api.example.com/anime/{id:AniList}";
        provider.LocaleHeader = "Accept-Language";
        provider.Headers = [new CustomHeader { Name = "X-Region", Value = "{region}" }];
        var item = FakeLibrary.WithIds(Id, ItemKind.Series, ("AniList", "1"));

        var request = CustomRequestPlanner.Plan(provider, item, ["es-MX"]).Requests[0];

        Assert.Contains(new KeyValuePair<string, string>("Accept-Language", "es-MX"), request.Headers);
        Assert.Contains(new KeyValuePair<string, string>("X-Region", "MX"), request.Headers);
    }

    [Theory]
    [InlineData(ItemKind.Season, "My API: no URL for seasons")]
    [InlineData(ItemKind.Series, "My API: no AniList id")]
    public void Says_why_nothing_is_sent(ItemKind kind, string note)
    {
        var item = new LibraryItemInfo(Id, kind, new Dictionary<string, string> { ["Tmdb"] = "1" }, new Dictionary<string, string>(), 1);

        var plan = CustomRequestPlanner.Plan(SampleProviders.PerLocale(), item, Locales);

        Assert.Equal(note, plan.Note);
        Assert.Empty(plan.Requests);
    }

    [Fact]
    public void An_episode_without_its_series_id_says_so()
    {
        var episode = FakeLibrary.Child(Id, ItemKind.Episode, [("AniList", "9")], [], season: 1, episode: 2);

        Assert.Equal("My API: no AniList id on the series", CustomRequestPlanner.Plan(SampleProviders.PerLocale(), episode, Locales).Note);
    }
}
