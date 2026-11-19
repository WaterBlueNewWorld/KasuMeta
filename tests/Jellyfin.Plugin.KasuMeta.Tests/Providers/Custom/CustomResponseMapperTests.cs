using System.Text.Json;
using Jellyfin.Plugin.KasuMeta.Providers.Custom;
using Jellyfin.Plugin.KasuMeta.Storage;
using Jellyfin.Plugin.KasuMeta.Tests.Support;

namespace Jellyfin.Plugin.KasuMeta.Tests.Providers.Custom;

public class CustomResponseMapperTests
{
    private const string English = """
        {
          "data": {
            "title": "Frieren",
            "synopsis": "An elf mage outlives her party.",
            "genres": [ { "name": "Fantasy" }, { "name": "Adventure" } ],
            "tags": [ "Elves", "Magic" ],
            "original_language": "ja",
            "posters": [
              { "path": "/en-1.jpg", "w": 680, "h": 1000 },
              { "path": "https://cdn.example.com/en-2.jpg" }
            ]
          }
        }
        """;

    private const string Spanish = """
        {
          "lang": "es",
          "data": {
            "title": "Frieren: Más allá del final del viaje",
            "genres": [ { "name": "Fantasía" } ],
            "posters": [ { "path": "ftp://bad/es.jpg" }, { "path": "/es.jpg" } ]
          }
        }
        """;

    // TMDB's /translations shape.
    private const string Translations = """
        {
          "id": 9989,
          "translations": [
            { "iso_639_1": "es", "iso_3166_1": "MX", "data": { "title": "Amenaza Virtual", "overview": "Milo…", "tagline": "" } },
            { "iso_639_1": "es", "iso_3166_1": "ES", "data": { "title": "Antitrust", "overview": "" } },
            { "iso_639_1": "en", "iso_3166_1": "US", "data": { "title": "", "overview": "Milo Hoffman…" } },
            { "iso_639_1": "xx", "iso_3166_1": "!!", "data": { "title": "dropped" } }
          ]
        }
        """;

    private static (string?, JsonElement) Response(string? locale, string json) => (locale, JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Per_locale_reads_each_response_under_its_locale()
    {
        var result = CustomResponseMapper.Map(SampleProviders.PerLocale(), [Response("en-US", English), Response("es-MX", Spanish)]);

        Assert.Equal(
            [
                new CustomText("en-US", MetadataFields.Name, "Frieren"),
                new CustomText("en-US", MetadataFields.Overview, "An elf mage outlives her party."),
                new CustomText("en-US", MetadataFields.Genres, """["Fantasy","Adventure"]"""),
                new CustomText("es-MX", MetadataFields.Name, "Frieren: Más allá del final del viaje"),
                new CustomText("es-MX", MetadataFields.Genres, ListValues.Serialize(["Fantasía"])!),
            ],
            result.Texts);
        Assert.Equal("ja", result.OriginalLanguage);
    }

    [Fact]
    public void English_lists_become_base_terms()
    {
        var result = CustomResponseMapper.Map(SampleProviders.PerLocale(), [Response("en-US", English), Response("es-MX", Spanish)]);

        Assert.Equal(["Elves", "Magic"], Assert.Single(result.BaseTerms, t => t.Field == MetadataFields.Tags).Terms);
        // No English genres path: the en-US list stands in.
        Assert.Equal(["Fantasy", "Adventure"], Assert.Single(result.BaseTerms, t => t.Field == MetadataFields.Genres).Terms);
    }

    [Fact]
    public void A_response_locale_path_overrides_the_locale_asked_for()
    {
        var provider = SampleProviders.PerLocale();
        provider.ResponseLocalePath = "lang";

        var result = CustomResponseMapper.Map(provider, [Response("es-MX", Spanish)]);

        Assert.All(result.Texts, t => Assert.Equal("es", t.Locale));
        Assert.Equal("es", Assert.Single(result.Images).Locale);
    }

    [Fact]
    public void Images_join_the_base_url_and_keep_the_first_per_locale()
    {
        var result = CustomResponseMapper.Map(SampleProviders.PerLocale(), [Response("en-US", English), Response("es-MX", Spanish)]);

        Assert.Equal(
            [
                new CustomImage("en-US", "Primary", "https://img.example.com/original/en-1.jpg", 680, 1000),
                new CustomImage("es-MX", "Primary", "https://img.example.com/original/es.jpg", null, null),
            ],
            result.Images);
    }

    [Fact]
    public void Single_mode_reads_every_translation_under_its_own_locale()
    {
        var result = CustomResponseMapper.Map(SampleProviders.Single(), [Response(null, Translations)]);

        Assert.Equal(
            [
                new CustomText("es-MX", MetadataFields.Name, "Amenaza Virtual"),
                new CustomText("es-MX", MetadataFields.Overview, "Milo…"),
                new CustomText("es-ES", MetadataFields.Name, "Antitrust"),
                new CustomText("en-US", MetadataFields.Overview, "Milo Hoffman…"),
            ],
            result.Texts);
        Assert.Empty(result.Images);
    }

    [Fact]
    public void Nothing_at_the_paths_is_an_empty_result()
    {
        Assert.True(CustomResponseMapper.Map(SampleProviders.PerLocale(), [Response("en-US", """{"other": 1}""")]).IsEmpty);
        Assert.True(CustomResponseMapper.Map(SampleProviders.Single(), [Response(null, "[]")]).IsEmpty);
    }
}
