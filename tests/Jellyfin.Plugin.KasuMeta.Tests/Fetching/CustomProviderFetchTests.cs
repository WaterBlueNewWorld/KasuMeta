using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Fetching;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Providers.Tmdb;
using Jellyfin.Plugin.KasuMeta.Storage;
using Jellyfin.Plugin.KasuMeta.Tests.Storage;
using Jellyfin.Plugin.KasuMeta.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using static Jellyfin.Plugin.KasuMeta.Tests.Support.SampleProviders;

namespace Jellyfin.Plugin.KasuMeta.Tests.Fetching;

/// <summary>Admin-defined providers in the fetch: queried, merged by category, stored and cleaned up.</summary>
public sealed class CustomProviderFetchTests : IDisposable
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Guid Show = Guid.Parse("77777777777777777777777777777777");
    private static readonly Guid Ep = Guid.Parse("88888888888888888888888888888888");

    private static readonly TmdbTitle ShowTmdb = new(
        [
            new("en-US", "Frieren (TMDB)", "TMDB's synopsis.", null),
            new("es-MX", "Frieren (TMDB es-MX)", "La sinopsis de TMDB.", null),
        ],
        []);

    private readonly TestDatabase _db = new();
    private readonly FakeLibrary _library = new();
    private readonly FakeTmdb _tmdb = new();
    private readonly FakeCustomClient _custom = new();
    private readonly FakeConfig _config = new(Config(
        [PerLocale()],
        Rule(MetadataCategories.Name, "myapi", "tmdb"),
        Rule(MetadataCategories.Overview, "tmdb", "myapi"),
        Rule(MetadataCategories.Genres, "myapi"),
        Rule(MetadataCategories.Tags, "myapi"),
        Rule(MetadataCategories.OfImage(LocalizedImageTypes.Primary), "myapi")));

    private readonly MetadataFetcher _fetcher;

    public CustomProviderFetchTests()
    {
        _fetcher = new MetadataFetcher(_library, _db.Store, _tmdb, new FakeTvdb(), new FakeAniList(), _custom, _config, _db.Time, NullLogger<MetadataFetcher>.Instance);
        _tmdb.Answer = _ => ShowTmdb;
        _custom.Answer = (_, request) => request.Locale switch
        {
            "en-US" => """{"data":{"title":"Frieren","synopsis":"An elf mage.","genres":[{"name":"Fantasy"}],"tags":["Elves"],"original_language":"ja","posters":[{"path":"/en.jpg","w":680,"h":1000}]}}""",
            "es-MX" => """{"data":{"title":"Frieren: Más allá del final del viaje","genres":[{"name":"Fantasía"}]}}""",
            "es" => """{"data":{"title":"Episodio en español"}}""",
            _ => null, // 404 for ja-JP
        };
        _library.Add(FakeLibrary.WithIds(Show, ItemKind.Series, (ProviderNames.Tmdb, "209867"), (ProviderNames.AniList, "154587")));
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_custom_provider_merges_by_category_with_the_built_in_ones()
    {
        Assert.Equal(FetchResult.Fetched, await _fetcher.FetchAsync(Show, force: false, None));

        var rows = await _db.Store.GetFieldsAsync([Show], null, None);
        Assert.Equal(("Frieren", "myapi"), Value(rows, "en-US", MetadataFields.Name));
        Assert.Equal(("Frieren: Más allá del final del viaje", "myapi"), Value(rows, "es-MX", MetadataFields.Name));
        // Overviews: TMDB first; the custom provider only fills what it lacks.
        Assert.Equal(("TMDB's synopsis.", "tmdb"), Value(rows, "en-US", MetadataFields.Overview));
        Assert.Equal(ListValues.Serialize(["Fantasía"]), Value(rows, "es-MX", MetadataFields.Genres).Value);
        Assert.Equal(ListValues.Serialize(["Elves"]), Value(rows, "en", MetadataFields.Tags).Value);

        var poster = Assert.Single(await _db.Store.GetImagesAsync([Show], null, None));
        Assert.Equal(("en-US", "https://img.example.com/original/en.jpg", "myapi", 680), (poster.Locale, poster.Url, poster.Source, poster.Width));

        // One request per enabled locale; ja-JP answered 404 and was just left out.
        Assert.Equal(["en-US", "es-MX", "ja-JP"], _custom.Calls.Select(c => c.Locale));
        var state = await _db.Store.GetFetchStateAsync(Show, None);
        Assert.Equal("ja", state!.OriginalLanguage);
    }

    [Fact]
    public async Task A_bare_language_answer_reaches_the_enabled_locales_of_that_language()
    {
        _library.Add(FakeLibrary.Child(Ep, ItemKind.Episode, [], [(ProviderNames.AniList, "154587")], season: 1, episode: 5));

        await _fetcher.FetchAsync(Ep, force: false, None);

        Assert.Equal(["en", "es", "ja"], _custom.Calls.Select(c => c.Locale));
        var rows = await _db.Store.GetFieldsAsync([Ep], null, None);
        Assert.Equal(("Episodio en español", "myapi"), Value(rows, "es-MX", MetadataFields.Name));
        // The snapshot carries the series' AniList id the template reads.
        var state = await _db.Store.GetFetchStateAsync(Ep, None);
        Assert.Equal("154587", state!.ProviderIds["Series.AniList"]);
    }

    [Fact]
    public async Task A_failing_custom_provider_keeps_its_rows_until_the_retry()
    {
        await _fetcher.FetchAsync(Show, force: false, None);
        _custom.Answer = (_, _) => throw new HttpRequestException("My API answered 503 after 4 attempt(s).");

        Assert.Equal(FetchResult.Failed, await _fetcher.FetchAsync(Show, force: true, None));

        var rows = await _db.Store.GetFieldsAsync([Show], null, None);
        Assert.Equal(("Frieren", "myapi"), Value(rows, "en-US", MetadataFields.Name));
        var state = await _db.Store.GetFetchStateAsync(Show, None);
        Assert.Equal("My API answered 503 after 4 attempt(s).", state!.LastError);
    }

    [Fact]
    public async Task Removing_the_provider_removes_its_rows_and_keeps_manual_ones()
    {
        await _fetcher.FetchAsync(Show, force: false, None);
        await _db.Store.ApplyManualEditAsync(
            new ManualEdit(Show, "es-MX", [new(Show, "es-MX", MetadataFields.Tagline, "Mine", MetadataSources.Manual, Locked: true)], [], [], []),
            None);

        _config.Current.CustomProviders = [];
        Assert.Equal(FetchResult.Fetched, await _fetcher.FetchAsync(Show, force: false, None)); // the snapshot changed

        var rows = await _db.Store.GetFieldsAsync([Show], null, None);
        Assert.DoesNotContain(rows, r => r.Source == "myapi");
        Assert.Equal(("Frieren (TMDB)", "tmdb"), Value(rows, "en-US", MetadataFields.Name));
        Assert.Equal(("Mine", "manual"), Value(rows, "es-MX", MetadataFields.Tagline));
        Assert.Empty(await _db.Store.GetImagesAsync([Show], null, None));
    }

    [Fact]
    public async Task A_provider_no_category_lists_or_turned_off_is_not_queried()
    {
        _config.Current.CustomProviders[0].Enabled = false;
        await _fetcher.FetchAsync(Show, force: true, None);

        _config.Current.CustomProviders[0].Enabled = true;
        _config.Current.ProviderRules = [Rule(MetadataCategories.Name, "tmdb")];
        await _fetcher.FetchAsync(Show, force: true, None);

        Assert.Empty(_custom.Calls);
    }

    [Fact]
    public async Task An_item_without_the_id_its_template_needs_is_skipped_with_a_note()
    {
        var other = Guid.NewGuid();
        _library.Add(FakeLibrary.WithIds(other, ItemKind.Series, (ProviderNames.Tvdb, "1")));

        Assert.Equal(FetchResult.Skipped, await _fetcher.FetchAsync(other, force: false, None));

        var state = await _db.Store.GetFetchStateAsync(other, None);
        Assert.Contains("My API: no AniList id", state!.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Editing_the_mapping_fetches_again_editing_the_key_does_not()
    {
        await _fetcher.FetchAsync(Show, force: false, None);

        _config.Current.CustomProviders[0].ApiKey = "rotated";
        Assert.Equal(FetchResult.Unchanged, await _fetcher.FetchAsync(Show, force: false, None));

        _config.Current.CustomProviders[0].OverviewPath = "data.overview";
        Assert.Equal(FetchResult.Fetched, await _fetcher.FetchAsync(Show, force: false, None));
    }

    private static (string Value, string Source) Value(IReadOnlyList<LocalizedField> rows, string locale, string field)
    {
        var row = Assert.Single(rows, r => r.Locale == locale && r.Field == field);
        return (row.Value, row.Source);
    }
}
