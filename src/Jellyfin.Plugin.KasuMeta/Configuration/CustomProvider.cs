namespace Jellyfin.Plugin.KasuMeta.Configuration;

/// <summary>
/// A metadata provider the admin defines: a JSON REST API that KasuMeta queries by ids the item
/// already has (<c>{id:AniList}</c>, <c>{id:Imdb}</c>, …), reading values from the response at
/// the JSON paths given here. Serialized to XML by Jellyfin, so keep it public, settable and
/// with defaults; options are strings (see <see cref="CustomProviderOptions"/>), not enums.
/// </summary>
/// <remarks>
/// URL templates, header values and <see cref="AuthValue"/> take placeholders:
/// <c>{id:Key}</c> (the item's provider id <c>Key</c>), <c>{seriesId:Key}</c> (its series',
/// seasons and episodes only), <c>{season}</c>, <c>{episode}</c>, <c>{locale}</c>
/// (<c>es-MX</c>), <c>{language}</c> (<c>es</c>), <c>{region}</c> (<c>MX</c>) and
/// <c>{apiKey}</c>. See <see cref="CustomProviderRules"/> for the rules.
/// </remarks>
public sealed class CustomProvider
{
    /// <summary>
    /// Gets or sets the provider's id: lowercase letters, digits and dashes, starting with a
    /// letter. It is what categories list and what values served from it carry as their source,
    /// so changing it later counts as removing the provider and adding another.
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the name shown on the configuration page.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the provider is queried (when some category lists it).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the URL template for movies; empty when the provider has none.</summary>
    public string MovieUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL template for series; empty when the provider has none.</summary>
    public string SeriesUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL template for seasons; empty when the provider has none.</summary>
    public string SeasonUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL template for episodes; empty when the provider has none.</summary>
    public string EpisodeUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the API key, put where <see cref="AuthPlacement"/> or <c>{apiKey}</c> says. Never sent to clients.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets where the key goes: <c>none</c>, <c>header</c> or <c>query</c>.</summary>
    public string AuthPlacement { get; set; } = CustomProviderOptions.AuthNone;

    /// <summary>Gets or sets the header or query parameter name the key goes in (<c>Authorization</c>, <c>api_key</c>).</summary>
    public string AuthName { get; set; } = string.Empty;

    /// <summary>Gets or sets the value sent, with <c>{apiKey}</c> in it (<c>Bearer {apiKey}</c>).</summary>
    public string AuthValue { get; set; } = "{apiKey}";

    /// <summary>Gets or sets extra request headers.</summary>
#pragma warning disable CA1819 // Jellyfin's XML serializer needs a settable array.
    public CustomHeader[] Headers { get; set; } = [];
#pragma warning restore CA1819

    /// <summary>
    /// Gets or sets how languages are asked for: <c>per-locale</c> (one request per enabled
    /// locale, which goes in the URL or a header) or <c>single</c> (one request whose response
    /// holds every translation under <see cref="TranslationsPath"/>).
    /// </summary>
    public string LocaleMode { get; set; } = CustomProviderOptions.PerLocale;

    /// <summary>Gets or sets a header that carries <c>{locale}</c> in <c>per-locale</c> mode (<c>Accept-Language</c>); optional.</summary>
    public string LocaleHeader { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets, in <c>per-locale</c> mode, the path of the locale the response is actually in,
    /// for APIs that answer in English when they lack the language asked for; optional.
    /// </summary>
    public string ResponseLocalePath { get; set; } = string.Empty;

    /// <summary>Gets or sets, in <c>single</c> mode, the path of the translations (<c>translations[*]</c>).</summary>
    public string TranslationsPath { get; set; } = string.Empty;

    /// <summary>Gets or sets, in <c>single</c> mode, the locale or language of a translation, relative to it.</summary>
    public string LocalePath { get; set; } = string.Empty;

    /// <summary>Gets or sets, in <c>single</c> mode, a translation's country, relative to it, when the locale path holds only the language; optional.</summary>
    public string RegionPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the title's path (from the root in <c>per-locale</c> mode, from a translation in <c>single</c> mode).</summary>
    public string NamePath { get; set; } = string.Empty;

    /// <summary>Gets or sets the overview's path (see <see cref="NamePath"/>).</summary>
    public string OverviewPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the tagline's path (see <see cref="NamePath"/>).</summary>
    public string TaglinePath { get; set; } = string.Empty;

    /// <summary>Gets or sets the localized genres' path (see <see cref="NamePath"/>), e.g. <c>genres[*].name</c>.</summary>
    public string GenresPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the localized tags' path (see <see cref="NamePath"/>).</summary>
    public string TagsPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the path, from the root, of the genres in English: the terms the admin's
    /// dictionary translates; optional.
    /// </summary>
    public string BaseGenresPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the path, from the root, of the tags in English (see <see cref="BaseGenresPath"/>).</summary>
    public string BaseTagsPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the path, from the root, of the title's original language; optional.</summary>
    public string OriginalLanguagePath { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL relative image paths are joined to (<c>https://img.example.com/original</c>); optional.</summary>
    public string ImageBaseUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets where each image type is in the response.</summary>
#pragma warning disable CA1819 // Jellyfin's XML serializer needs a settable array.
    public CustomImageMapping[] Images { get; set; } = [];
#pragma warning restore CA1819

    /// <summary>Gets or sets how many requests a minute the provider is sent at most.</summary>
    public int RequestsPerMinute { get; set; } = CustomProviderOptions.DefaultRequestsPerMinute;
}

/// <summary>An extra request header of a <see cref="CustomProvider"/>.</summary>
public sealed class CustomHeader
{
    /// <summary>Gets or sets the header name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the value; may hold <c>{locale}</c>, <c>{language}</c>, <c>{region}</c> and <c>{apiKey}</c>.</summary>
    public string Value { get; set; } = string.Empty;
}

/// <summary>Where one image type is in a <see cref="CustomProvider"/>'s response.</summary>
public sealed class CustomImageMapping
{
    /// <summary>Gets or sets the image type: <c>Primary</c>, <c>Logo</c>, <c>Backdrop</c> or <c>Thumb</c>.</summary>
    public string ImageType { get; set; } = string.Empty;

    /// <summary>Gets or sets the path, from the root, of the list of images (<c>images.posters[*]</c>); empty for one image at the root.</summary>
    public string ListPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL's path, relative to a list entry (or the root).</summary>
    public string UrlPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the pixel width's path, relative to a list entry; optional.</summary>
    public string WidthPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the pixel height's path, relative to a list entry; optional.</summary>
    public string HeightPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the image's locale or language, relative to a list entry. Empty: the locale
    /// the request asked for (<c>per-locale</c> mode); in <c>single</c> mode images need it.
    /// An image whose locale is missing (textless art) is left out.
    /// </summary>
    public string LocalePath { get; set; } = string.Empty;
}

/// <summary>The option values of <see cref="CustomProvider"/>.</summary>
public static class CustomProviderOptions
{
    public const string AuthNone = "none";
    public const string AuthHeader = "header";
    public const string AuthQuery = "query";
    public const string PerLocale = "per-locale";
    public const string SingleRequest = "single";
    public const int DefaultRequestsPerMinute = 60;
    public const int MaxRequestsPerMinute = 600;
}
