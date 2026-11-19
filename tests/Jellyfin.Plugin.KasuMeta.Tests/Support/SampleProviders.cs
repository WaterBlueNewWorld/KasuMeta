using Jellyfin.Plugin.KasuMeta.Configuration;

namespace Jellyfin.Plugin.KasuMeta.Tests.Support;

/// <summary>Custom provider definitions the tests share.</summary>
internal static class SampleProviders
{
    public const string Key = "s3cret/key+1";

    /// <summary>
    /// One request per locale, by AniList id (series) or IMDb id (movies), key as a bearer
    /// header; title, synopsis, localized genres, English tags, posters with a base URL.
    /// </summary>
    public static CustomProvider PerLocale() => new()
    {
        Id = "myapi",
        Name = "My API",
        MovieUrl = "https://api.example.com/movie/{id:Imdb}?lang={locale}",
        SeriesUrl = "https://api.example.com/anime/{id:AniList}?lang={locale}",
        EpisodeUrl = "https://api.example.com/anime/{seriesId:AniList}/episodes/{season}/{episode}?lang={language}",
        ApiKey = Key,
        AuthPlacement = CustomProviderOptions.AuthHeader,
        AuthName = "Authorization",
        AuthValue = "Bearer {apiKey}",
        NamePath = "data.title",
        OverviewPath = "data.synopsis",
        GenresPath = "data.genres[*].name",
        BaseTagsPath = "data.tags",
        OriginalLanguagePath = "data.original_language",
        ImageBaseUrl = "https://img.example.com/original",
        Images =
        [
            new CustomImageMapping { ImageType = "Primary", ListPath = "data.posters[*]", UrlPath = "path", WidthPath = "w", HeightPath = "h" },
        ],
    };

    /// <summary>TMDB's translations endpoint, read as a custom provider: one request, key in the query.</summary>
    public static CustomProvider Single() => new()
    {
        Id = "tmdbx",
        Name = "TMDB translations",
        MovieUrl = "https://api.themoviedb.org/3/movie/{id:Tmdb}/translations",
        SeriesUrl = "https://api.themoviedb.org/3/tv/{id:Tmdb}/translations",
        ApiKey = Key,
        AuthPlacement = CustomProviderOptions.AuthQuery,
        AuthName = "api_key",
        LocaleMode = CustomProviderOptions.SingleRequest,
        TranslationsPath = "translations[*]",
        LocalePath = "iso_639_1",
        RegionPath = "iso_3166_1",
        NamePath = "data.title",
        OverviewPath = "data.overview",
        TaglinePath = "data.tagline",
    };

    /// <summary>A configuration with these providers, the given rules, and TMDB keyed.</summary>
    public static PluginConfiguration Config(CustomProvider[] providers, params ProviderRule[] rules) => new()
    {
        EnabledLocales = ["en-US", "es-MX", "ja-JP"],
        TmdbApiKey = "tmdb-key",
        CustomProviders = providers,
        ProviderRules = rules,
    };

    public static ProviderRule Rule(string category, params string[] providers) => new() { Category = category, Providers = providers };
}
