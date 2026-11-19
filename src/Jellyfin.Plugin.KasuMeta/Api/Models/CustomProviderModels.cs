using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Providers.Custom;

namespace Jellyfin.Plugin.KasuMeta.Api.Models;

/// <summary>Body of <c>POST /KasuMeta/CustomProviders/Test</c>: a provider definition to try on one item.</summary>
public sealed class CustomProviderTestRequest
{
    /// <summary>
    /// Gets or sets the definition, as the configuration page holds it (saved or not). With an
    /// empty <see cref="CustomProvider.ApiKey"/>, the saved provider of the same id lends its key,
    /// so the page never has to send it back.
    /// </summary>
    public CustomProvider? Provider { get; set; }

    /// <summary>Gets or sets the Jellyfin item id (dashless or not).</summary>
    public string? ItemId { get; set; }

    /// <summary>Gets or sets the locale to ask for in <c>per-locale</c> mode; empty: the first enabled locale.</summary>
    public string? Locale { get; set; }
}

/// <summary>What trying a provider definition on one item gave. Nothing is stored.</summary>
public sealed class CustomProviderTestResult
{
    /// <summary>Gets or sets what is wrong with the definition; when not empty, nothing was sent.</summary>
    public IReadOnlyList<string> Problems { get; set; } = [];

    /// <summary>Gets or sets why no request was sent for this item (no URL for its kind, a missing id).</summary>
    public string? Note { get; set; }

    /// <summary>Gets or sets the failure, if a request failed. Never holds the key.</summary>
    public string? Error { get; set; }

    /// <summary>Gets or sets the requests sent, keys hidden.</summary>
    public IReadOnlyList<CustomProviderTestCall> Requests { get; set; } = [];

    /// <summary>Gets or sets the text values read (genres and tags as JSON lists), before locales are filtered.</summary>
    public IReadOnlyList<CustomText> Values { get; set; } = [];

    /// <summary>Gets or sets the English genres and tags read.</summary>
    public IReadOnlyList<CustomTerms> BaseTerms { get; set; } = [];

    /// <summary>Gets or sets the images read.</summary>
    public IReadOnlyList<CustomImage> Images { get; set; } = [];

    /// <summary>Gets or sets the original language read, normalized.</summary>
    public string? OriginalLanguage { get; set; }

    /// <summary>
    /// Gets or sets the first response as received, cut to <see cref="CustomProviderTester.MaxRawLength"/>
    /// characters, keys hidden; for writing paths against.
    /// </summary>
    public string? Raw { get; set; }
}

/// <summary>One request a test sent.</summary>
/// <param name="Url">The URL, with the key replaced by <c>***</c>.</param>
/// <param name="Locale">The locale (or language) asked for; null in <c>single</c> mode.</param>
/// <param name="Found">Whether the provider knew the title (false: it answered 404, or the request failed).</param>
public sealed record CustomProviderTestCall(string Url, string? Locale, bool Found);
