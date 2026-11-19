using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Providers.Custom;
using Jellyfin.Plugin.KasuMeta.Storage;

namespace Jellyfin.Plugin.KasuMeta.Configuration;

/// <summary>
/// The rules of <see cref="CustomProvider"/>: what makes one valid, which categories it maps and
/// whether it can be queried. Never throws on a bad definition: a provider with problems is just
/// not offered, and its problems are shown on the status page.
/// </summary>
public static partial class CustomProviderRules
{
    /// <summary>Gets the ids a custom provider can't take: the built-in providers and the other sources.</summary>
    public static IReadOnlySet<string> ReservedIds { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        MetadataSources.Tmdb, MetadataSources.Tvdb, MetadataSources.AniList, MetadataSources.Manual, MetadataSources.Dictionary,
    };

    /// <summary>The name shown for a provider: its name, or its id when it has none.</summary>
    public static string DisplayName(CustomProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return string.IsNullOrWhiteSpace(provider.Name) ? provider.Id.Trim() : provider.Name.Trim();
    }

    /// <summary>The URL template for an item kind; empty when the provider has none.</summary>
    public static string UrlFor(CustomProvider provider, ItemKind kind)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return (kind switch
        {
            ItemKind.Movie => provider.MovieUrl,
            ItemKind.Series => provider.SeriesUrl,
            ItemKind.Season => provider.SeasonUrl,
            _ => provider.EpisodeUrl,
        } ?? string.Empty).Trim();
    }

    /// <summary>Whether a provider is in <c>single</c> locale mode.</summary>
    public static bool IsSingle(CustomProvider provider) =>
        string.Equals(provider?.LocaleMode?.Trim(), CustomProviderOptions.SingleRequest, StringComparison.OrdinalIgnoreCase);

    /// <summary>The auth placement, lowercased; anything unknown reads as itself (and is a problem).</summary>
    public static string AuthPlacement(CustomProvider provider) =>
        string.IsNullOrWhiteSpace(provider?.AuthPlacement) ? CustomProviderOptions.AuthNone : provider.AuthPlacement.Trim().ToLowerInvariant();

    /// <summary>Whether the provider sends its key anywhere (and so needs one).</summary>
    public static bool UsesApiKey(CustomProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return AuthPlacement(provider) != CustomProviderOptions.AuthNone
               || Templates(provider).Any(t => CustomTemplate.Uses(t.Template, CustomTemplate.ApiKey))
               || (provider.Headers ?? []).Any(h => CustomTemplate.Uses(h?.Value, CustomTemplate.ApiKey));
    }

    /// <summary>Whether the provider has a value for a category (<see cref="MetadataCategories"/>).</summary>
    public static bool Maps(CustomProvider provider, string category)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return category switch
        {
            MetadataCategories.Name => Set(provider.NamePath),
            MetadataCategories.Overview => Set(provider.OverviewPath),
            MetadataCategories.Tagline => Set(provider.TaglinePath),
            MetadataCategories.Genres => Set(provider.GenresPath) || Set(provider.BaseGenresPath),
            MetadataCategories.Tags => Set(provider.TagsPath) || Set(provider.BaseTagsPath),
            _ when category.StartsWith(MetadataCategories.ImagePrefix, StringComparison.Ordinal) =>
                (provider.Images ?? []).Any(i => i is not null
                    && string.Equals(i.ImageType?.Trim(), category[MetadataCategories.ImagePrefix.Length..], StringComparison.Ordinal)
                    && Set(i.UrlPath)),
            _ => false,
        };
    }

    /// <summary>Everything wrong with a provider; empty when it is valid.</summary>
    public static IReadOnlyList<string> Problems(PluginConfiguration config, CustomProvider provider)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(provider);
        var problems = new List<string>();
        var id = provider.Id?.Trim() ?? string.Empty;
        if (!IdPattern().IsMatch(id))
        {
            problems.Add("The id needs 2–32 lowercase letters, digits or dashes, starting with a letter.");
        }
        else if (ReservedIds.Contains(id))
        {
            problems.Add($"The id '{id}' is taken by a built-in source.");
        }
        else if ((config.CustomProviders ?? []).Count(p => p is not null && string.Equals(p.Id?.Trim(), id, StringComparison.Ordinal)) > 1)
        {
            problems.Add($"Another custom provider has the id '{id}'.");
        }

        var templates = Templates(provider).ToList();
        if (templates.Count == 0)
        {
            problems.Add("Set the URL of at least one kind of item.");
        }

        var single = IsSingle(provider);
        if (!single && !string.Equals(provider.LocaleMode?.Trim(), CustomProviderOptions.PerLocale, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"Unknown locale mode '{provider.LocaleMode}' (use '{CustomProviderOptions.PerLocale}' or '{CustomProviderOptions.SingleRequest}').");
        }

        var headers = (provider.Headers ?? []).Where(h => h is not null).ToList();
        var localeInHeaders = !string.IsNullOrWhiteSpace(provider.LocaleHeader)
                              || headers.Any(h => CustomTemplate.Placeholders(h.Value).Any(p => CustomTemplate.LocaleNames.Contains(p.Name)));
        foreach (var (kind, template) in templates)
        {
            var label = kind.ToString().ToLowerInvariant() + " URL";
            CheckPlaceholders(problems, label, template, Allowed(kind));
            if (!IsHttpUrl(Dummy(template)))
            {
                problems.Add($"The {label} isn't an absolute http(s) URL.");
            }

            var localeInTemplate = CustomTemplate.Placeholders(template).Any(p => CustomTemplate.LocaleNames.Contains(p.Name));
            if (single && localeInTemplate)
            {
                problems.Add($"The {label} asks for one locale, but single mode sends one request for all of them.");
            }
            else if (!single && !localeInHeaders && !localeInTemplate)
            {
                problems.Add($"The {label} has no {{locale}} or {{language}}, and no header carries the locale: every language would get the same answer.");
            }
        }

        if (single && localeInHeaders)
        {
            problems.Add("A header carries the locale, but single mode sends one request for all of them.");
        }

        var auth = AuthPlacement(provider);
        if (auth is not (CustomProviderOptions.AuthNone or CustomProviderOptions.AuthHeader or CustomProviderOptions.AuthQuery))
        {
            problems.Add($"Unknown key placement '{provider.AuthPlacement}' (use none, header or query).");
        }
        else if (auth != CustomProviderOptions.AuthNone)
        {
            if (!IsToken(provider.AuthName))
            {
                problems.Add($"The key's {auth} name is missing or has characters a {auth} name can't.");
            }

            CheckPlaceholders(problems, "key value", provider.AuthValue, [CustomTemplate.ApiKey]);
            CheckHeaderValue(problems, "key value", provider.AuthValue);
        }

        foreach (var header in headers)
        {
            if (!IsToken(header.Name))
            {
                problems.Add($"The header name '{header.Name}' is missing or has characters a header name can't.");
            }

            CheckPlaceholders(problems, $"header '{header.Name}'", header.Value, [.. CustomTemplate.LocaleNames, CustomTemplate.ApiKey]);
            CheckHeaderValue(problems, $"header '{header.Name}'", header.Value);
        }

        if (!string.IsNullOrWhiteSpace(provider.LocaleHeader) && !IsToken(provider.LocaleHeader))
        {
            problems.Add("The locale header's name has characters a header name can't.");
        }

        foreach (var (label, path) in Paths(provider))
        {
            if (!string.IsNullOrWhiteSpace(path) && !JsonPath.TryParse(path, out _, out var error))
            {
                problems.Add($"The {label} path '{path}' is invalid: {error}.");
            }
        }

        var localized = new[] { provider.NamePath, provider.OverviewPath, provider.TaglinePath, provider.GenresPath, provider.TagsPath };
        if (single && localized.Any(Set) && (!Set(provider.TranslationsPath) || !Set(provider.LocalePath)))
        {
            problems.Add("In single mode, translated fields need the translations path and the locale path.");
        }

        foreach (var image in (provider.Images ?? []).Where(i => i is not null))
        {
            var type = image.ImageType?.Trim() ?? string.Empty;
            if (!LocalizedImageTypes.All.Contains(type))
            {
                problems.Add($"Unknown image type '{image.ImageType}' (use Primary, Logo, Backdrop or Thumb).");
            }
            else if (!Set(image.UrlPath))
            {
                problems.Add($"The {type} images have no URL path.");
            }
            else if (single && !Set(image.LocalePath))
            {
                problems.Add($"In single mode, {type} images need a locale path.");
            }
        }

        if (Set(provider.ImageBaseUrl) && !IsHttpUrl(provider.ImageBaseUrl.Trim()))
        {
            problems.Add("The image base URL isn't an absolute http(s) URL.");
        }

        if (!MetadataCategories.All.Any(c => Maps(provider, c)))
        {
            problems.Add("Map at least one field or image type.");
        }

        return problems;
    }

    /// <summary>The providers with no problems, in configuration order.</summary>
    public static IReadOnlyList<CustomProvider> Valid(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return (config.CustomProviders ?? [])
            .Where(p => p is not null && Problems(config, p).Count == 0)
            .ToList();
    }

    /// <summary>The valid provider with this id, or null.</summary>
    public static CustomProvider? Find(PluginConfiguration config, string id) =>
        Valid(config).FirstOrDefault(p => string.Equals(p.Id.Trim(), id, StringComparison.Ordinal));

    /// <summary>Whether a provider can be queried: valid, turned on, and with its key when it sends one.</summary>
    public static bool IsUsable(PluginConfiguration config, string id) =>
        Find(config, id) is { Enabled: true } provider
        && (!UsesApiKey(provider) || !string.IsNullOrWhiteSpace(provider.ApiKey));

    /// <summary>
    /// A short hash of what decides the values a provider gives: URLs, paths, modes and headers;
    /// not its key, name, switch or rate. It goes into the fetch snapshot, so editing a mapping
    /// fetches again every item it was used for.
    /// </summary>
    public static string Hash(CustomProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var canonical = JsonSerializer.Serialize(new
        {
            Id = provider.Id?.Trim(),
            provider.MovieUrl,
            provider.SeriesUrl,
            provider.SeasonUrl,
            provider.EpisodeUrl,
            AuthPlacement = AuthPlacement(provider),
            provider.AuthName,
            provider.AuthValue,
            Headers = (provider.Headers ?? []).Where(h => h is not null).Select(h => new[] { h.Name, h.Value }),
            provider.LocaleMode,
            provider.LocaleHeader,
            provider.ResponseLocalePath,
            provider.TranslationsPath,
            provider.LocalePath,
            provider.RegionPath,
            provider.NamePath,
            provider.OverviewPath,
            provider.TaglinePath,
            provider.GenresPath,
            provider.TagsPath,
            provider.BaseGenresPath,
            provider.BaseTagsPath,
            provider.OriginalLanguagePath,
            provider.ImageBaseUrl,
            Images = (provider.Images ?? []).Where(i => i is not null)
                .Select(i => new[] { i.ImageType, i.ListPath, i.UrlPath, i.WidthPath, i.HeightPath, i.LocalePath }),
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..12];
    }

    /// <summary>The provider-id keys its season and episode URLs read from the series (<c>{seriesId:Key}</c>).</summary>
    public static IEnumerable<string> SeriesIdKeys(CustomProvider provider) =>
        new[] { provider.SeasonUrl, provider.EpisodeUrl }
            .SelectMany(CustomTemplate.Placeholders)
            .Where(p => p.Name == CustomTemplate.SeriesId && !string.IsNullOrWhiteSpace(p.Key))
            .Select(p => p.Key!);

    private static IEnumerable<(ItemKind Kind, string Template)> Templates(CustomProvider provider) =>
        new[] { ItemKind.Movie, ItemKind.Series, ItemKind.Season, ItemKind.Episode }
            .Select(k => (k, UrlFor(provider, k)))
            .Where(t => t.Item2.Length > 0);

    private static IEnumerable<(string Label, string? Path)> Paths(CustomProvider provider)
    {
        yield return ("response locale", provider.ResponseLocalePath);
        yield return ("translations", provider.TranslationsPath);
        yield return ("locale", provider.LocalePath);
        yield return ("region", provider.RegionPath);
        yield return ("title", provider.NamePath);
        yield return ("overview", provider.OverviewPath);
        yield return ("tagline", provider.TaglinePath);
        yield return ("genres", provider.GenresPath);
        yield return ("tags", provider.TagsPath);
        yield return ("English genres", provider.BaseGenresPath);
        yield return ("English tags", provider.BaseTagsPath);
        yield return ("original language", provider.OriginalLanguagePath);
        foreach (var image in (provider.Images ?? []).Where(i => i is not null))
        {
            yield return ($"{image.ImageType} list", image.ListPath);
            yield return ($"{image.ImageType} URL", image.UrlPath);
            yield return ($"{image.ImageType} width", image.WidthPath);
            yield return ($"{image.ImageType} height", image.HeightPath);
            yield return ($"{image.ImageType} locale", image.LocalePath);
        }
    }

    private static string[] Allowed(ItemKind kind) => kind switch
    {
        ItemKind.Movie or ItemKind.Series => [CustomTemplate.Id, .. CustomTemplate.LocaleNames, CustomTemplate.ApiKey],
        ItemKind.Season => [CustomTemplate.Id, CustomTemplate.SeriesId, CustomTemplate.Season, .. CustomTemplate.LocaleNames, CustomTemplate.ApiKey],
        _ => [CustomTemplate.Id, CustomTemplate.SeriesId, CustomTemplate.Season, CustomTemplate.Episode, .. CustomTemplate.LocaleNames, CustomTemplate.ApiKey],
    };

    private static void CheckPlaceholders(List<string> problems, string label, string? template, IReadOnlyCollection<string> allowed)
    {
        foreach (var p in CustomTemplate.Placeholders(template))
        {
            if (!allowed.Contains(p.Name))
            {
                problems.Add($"The {label} can't use {p.Raw}.");
            }
            else if (p.Name is CustomTemplate.Id or CustomTemplate.SeriesId)
            {
                if (string.IsNullOrWhiteSpace(p.Key))
                {
                    problems.Add($"The {label} has {p.Raw} without a provider name (write {{{p.Name}:Tmdb}}).");
                }
            }
            else if (p.Key is not null)
            {
                problems.Add($"The {label} has {p.Raw}, which takes no ':' part.");
            }
        }
    }

    private static void CheckHeaderValue(List<string> problems, string label, string? value)
    {
        if (value is not null && value.Any(c => c is '\r' or '\n'))
        {
            problems.Add($"The {label} has a line break.");
        }
    }

    /// <summary>A template with sample values, to check that it makes a valid URL.</summary>
    private static string Dummy(string template) =>
        CustomTemplate.Fill(
            template,
            p => p.Name switch
            {
                CustomTemplate.Locale => "en-US",
                CustomTemplate.Language => "en",
                CustomTemplate.Region => "US",
                CustomTemplate.ApiKey => "key",
                _ => "1",
            },
            Uri.EscapeDataString,
            out _) ?? template;

    internal static bool IsHttpUrl(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && !string.IsNullOrEmpty(uri.Host);

    private static bool Set(string? value) => !string.IsNullOrWhiteSpace(value);

    private static bool IsToken(string? name) =>
        !string.IsNullOrWhiteSpace(name) && TokenPattern().IsMatch(name.Trim());

    [GeneratedRegex("^[a-z][a-z0-9-]{1,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}
