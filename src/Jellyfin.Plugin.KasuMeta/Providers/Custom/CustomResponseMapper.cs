using System.Text.Json;
using Jellyfin.Plugin.KasuMeta.Api;
using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Localization;
using Jellyfin.Plugin.KasuMeta.Storage;

namespace Jellyfin.Plugin.KasuMeta.Providers.Custom;

/// <summary>One text value from a custom provider.</summary>
/// <param name="Locale">Normalized locale or bare language (<c>es-MX</c>, <c>es</c>).</param>
/// <param name="Field">One of <see cref="MetadataFields"/>.</param>
/// <param name="Value">The text; for genres and tags, a JSON list (<see cref="ListValues.Serialize"/>).</param>
public sealed record CustomText(string Locale, string Field, string Value);

/// <summary>Terms in English (genres or tags), the input of the admin's dictionary.</summary>
/// <param name="Field"><see cref="MetadataFields.Genres"/> or <see cref="MetadataFields.Tags"/>.</param>
/// <param name="Terms">The terms.</param>
public sealed record CustomTerms(string Field, IReadOnlyList<string> Terms);

/// <summary>One image from a custom provider.</summary>
/// <param name="Locale">Normalized locale or bare language.</param>
/// <param name="ImageType">One of <see cref="LocalizedImageTypes"/>.</param>
/// <param name="Url">Absolute http(s) URL.</param>
/// <param name="Width">Pixel width, if given.</param>
/// <param name="Height">Pixel height, if given.</param>
public sealed record CustomImage(string Locale, string ImageType, string Url, int? Width, int? Height);

/// <summary>What a custom provider's responses gave for one item.</summary>
public sealed record CustomResult(
    IReadOnlyList<CustomText> Texts,
    IReadOnlyList<CustomTerms> BaseTerms,
    IReadOnlyList<CustomImage> Images,
    string? OriginalLanguage)
{
    /// <summary>Gets a value indicating whether the responses gave nothing at all.</summary>
    public bool IsEmpty => Texts.Count == 0 && BaseTerms.Count == 0 && Images.Count == 0;
}

/// <summary>Reads a custom provider's responses at its JSON paths.</summary>
public static class CustomResponseMapper
{
    private static readonly (string Field, Func<CustomProvider, string> Path, bool List)[] FieldPaths =
    [
        (MetadataFields.Name, p => p.NamePath, false),
        (MetadataFields.Overview, p => p.OverviewPath, false),
        (MetadataFields.Tagline, p => p.TaglinePath, false),
        (MetadataFields.Genres, p => p.GenresPath, true),
        (MetadataFields.Tags, p => p.TagsPath, true),
    ];

    /// <summary>
    /// Maps the responses of one item. In <c>per-locale</c> mode each response's fields are read
    /// from its root, under the locale asked for (or the one at <see cref="CustomProvider.ResponseLocalePath"/>);
    /// in <c>single</c> mode the one response's translations are read, each under its own locale.
    /// For a (locale, field) given twice, the first value wins.
    /// </summary>
    /// <param name="provider">A valid provider.</param>
    /// <param name="responses">Each request's locale (null in <c>single</c> mode) and the response's root.</param>
    public static CustomResult Map(CustomProvider provider, IReadOnlyList<(string? Locale, JsonElement Root)> responses)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(responses);
        var texts = new List<CustomText>();
        var seen = new HashSet<(string, string)>();
        var images = new List<CustomImage>();
        var seenImages = new HashSet<(string, string)>();

        void AddTexts(string locale, JsonElement element)
        {
            foreach (var (field, path, list) in FieldPaths)
            {
                var value = list
                    ? ListValues.Serialize(JsonPath.Texts(element, path(provider)))
                    : JsonPath.FirstText(element, path(provider));
                if (value is not null && seen.Add((locale, field)))
                {
                    texts.Add(new CustomText(locale, field, value));
                }
            }
        }

        if (CustomProviderRules.IsSingle(provider))
        {
            if (responses.Count > 0 && JsonPath.ParseOrNull(provider.TranslationsPath) is { } translations)
            {
                foreach (var element in translations.Select(responses[0].Root))
                {
                    var language = JsonPath.FirstText(element, provider.LocalePath);
                    var region = JsonPath.FirstText(element, provider.RegionPath);
                    var raw = language is not null && region is not null && !language.Contains('-', StringComparison.Ordinal) && !language.Contains('_', StringComparison.Ordinal)
                        ? language + "-" + region
                        : language;
                    if (LocaleChain.TryNormalize(raw, out var locale))
                    {
                        AddTexts(locale, element);
                    }
                }
            }
        }
        else
        {
            foreach (var (asked, root) in responses)
            {
                if (AnsweredLocale(provider, asked, root) is { } locale)
                {
                    AddTexts(locale, root);
                }
            }
        }

        foreach (var (asked, root) in responses)
        {
            var answered = AnsweredLocale(provider, asked, root);
            foreach (var mapping in (provider.Images ?? []).Where(i => i is not null && !string.IsNullOrWhiteSpace(i.UrlPath)))
            {
                var type = mapping.ImageType.Trim();
                IEnumerable<JsonElement> entries = JsonPath.ParseOrNull(mapping.ListPath) is { } list ? list.Select(root) : [root];
                foreach (var entry in entries)
                {
                    var locale = string.IsNullOrWhiteSpace(mapping.LocalePath)
                        ? answered
                        : LocaleChain.TryNormalize(JsonPath.FirstText(entry, mapping.LocalePath), out var own) ? own : null;
                    if (locale is null
                        || ImageUrl(provider, JsonPath.FirstText(entry, mapping.UrlPath)) is not { } url
                        || !seenImages.Add((locale, type)))
                    {
                        continue;
                    }

                    images.Add(new CustomImage(locale, type, url, JsonPath.FirstInt(entry, mapping.WidthPath), JsonPath.FirstInt(entry, mapping.HeightPath)));
                }
            }
        }

        var baseTerms = new List<CustomTerms>(2);
        AddBaseTerms(MetadataFields.Genres, provider.BaseGenresPath);
        AddBaseTerms(MetadataFields.Tags, provider.BaseTagsPath);

        string? original = null;
        foreach (var (_, root) in responses)
        {
            if (LocaleChain.TryNormalize(JsonPath.FirstText(root, provider.OriginalLanguagePath), out var language))
            {
                original = language;
                break;
            }
        }

        return new CustomResult(texts, baseTerms, images, original);

        void AddBaseTerms(string field, string path)
        {
            IReadOnlyList<string> terms = [];
            if (!string.IsNullOrWhiteSpace(path))
            {
                terms = responses.Select(r => JsonPath.Texts(r.Root, path)).FirstOrDefault(t => t.Count > 0) ?? [];
            }
            else
            {
                // No English path: an English localized list stands in, so the dictionary still
                // has terms to translate.
                var english = texts.FirstOrDefault(t => t.Field == field && LocaleChain.Language(t.Locale) == "en");
                terms = english is null ? [] : ListValues.Parse(english.Value);
            }

            if (terms.Count > 0)
            {
                baseTerms.Add(new CustomTerms(field, terms));
            }
        }
    }

    /// <summary>The locale a response is in: the one at <see cref="CustomProvider.ResponseLocalePath"/>, else the one asked for.</summary>
    private static string? AnsweredLocale(CustomProvider provider, string? asked, JsonElement root) =>
        LocaleChain.TryNormalize(JsonPath.FirstText(root, provider.ResponseLocalePath), out var answered) ? answered : asked;

    /// <summary>
    /// An image URL as stored: absolute http(s) as given, or relative and joined to the
    /// provider's <see cref="CustomProvider.ImageBaseUrl"/>; null if neither, or too long.
    /// </summary>
    internal static string? ImageUrl(CustomProvider provider, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var url = value.Trim();
        if (!CustomProviderRules.IsHttpUrl(url))
        {
            if (string.IsNullOrWhiteSpace(provider.ImageBaseUrl) || url.Contains("://", StringComparison.Ordinal))
            {
                return null;
            }

            url = provider.ImageBaseUrl.Trim().TrimEnd('/') + "/" + url.TrimStart('/');
        }

        return CustomProviderRules.IsHttpUrl(url) && url.Length <= KasuMetaController.MaxUrlLength ? url : null;
    }
}
