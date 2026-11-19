using System.Globalization;
using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Localization;

namespace Jellyfin.Plugin.KasuMeta.Providers.Custom;

/// <summary>One request to a custom provider.</summary>
/// <param name="Locale">The locale (or bare language) asked for; null in <c>single</c> mode.</param>
/// <param name="Uri">The URL, key included when it goes in the query: never log it as is.</param>
/// <param name="Headers">Headers to send, key included when it goes in one.</param>
public sealed record CustomRequest(string? Locale, Uri Uri, IReadOnlyList<KeyValuePair<string, string>> Headers);

/// <summary>What to send for one item: the requests, or why there are none.</summary>
/// <param name="Note">Why nothing is sent (no URL for the kind, a missing id); null when there are requests.</param>
/// <param name="Requests">The requests, one per locale (or language) in <c>per-locale</c> mode, one in <c>single</c> mode.</param>
public sealed record CustomPlan(string? Note, IReadOnlyList<CustomRequest> Requests);

/// <summary>Builds a custom provider's requests for an item from its templates.</summary>
public static class CustomRequestPlanner
{
    /// <summary>Plans the requests for an item.</summary>
    /// <param name="provider">A valid provider (<see cref="CustomProviderRules.Valid"/>).</param>
    /// <param name="item">The item.</param>
    /// <param name="locales">
    /// The normalized locales wanted, in order: the enabled ones, plus the original language when
    /// no enabled locale shares its fallback group.
    /// </param>
    public static CustomPlan Plan(CustomProvider provider, LibraryItemInfo item, IReadOnlyList<string> locales)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(locales);
        var name = CustomProviderRules.DisplayName(provider);
        var template = CustomProviderRules.UrlFor(provider, item.Kind);
        if (template.Length == 0)
        {
            return new CustomPlan($"{name}: no URL for {Plural(item.Kind)}", []);
        }

        List<string?> targets;
        if (CustomProviderRules.IsSingle(provider))
        {
            targets = [null];
        }
        else
        {
            var headers = (provider.Headers ?? []).Where(h => h is not null).Select(h => h.Value);
            var all = CustomTemplate.Placeholders(template)
                .Concat(headers.SelectMany(CustomTemplate.Placeholders))
                .Select(p => p.Name)
                .ToHashSet(StringComparer.Ordinal);
            var byLocale = !string.IsNullOrWhiteSpace(provider.LocaleHeader)
                           || all.Contains(CustomTemplate.Locale)
                           || all.Contains(CustomTemplate.Region);
            targets = byLocale
                ? locales.Distinct(StringComparer.Ordinal).ToList<string?>()
                : locales.Select(LocaleChain.Language).Distinct(StringComparer.Ordinal).ToList<string?>();
        }

        var requests = new List<CustomRequest>(targets.Count);
        foreach (var locale in targets)
        {
            var request = Build(provider, item, template, locale, out var note);
            if (request is null)
            {
                return new CustomPlan($"{name}: {note}", []);
            }

            requests.Add(request);
        }

        return new CustomPlan(null, requests);
    }

    /// <summary>Builds one request; null with a note when a placeholder has no value.</summary>
    internal static CustomRequest? Build(CustomProvider provider, LibraryItemInfo item, string template, string? locale, out string note)
    {
        note = string.Empty;
        var url = CustomTemplate.Fill(template, p => Resolve(provider, item, locale, p), Uri.EscapeDataString, out var missing);
        if (url is null)
        {
            note = Missing(missing!);
            return null;
        }

        var placement = CustomProviderRules.AuthPlacement(provider);
        var headers = new List<KeyValuePair<string, string>>();
        string? FillHeader(string? value, out TemplatePlaceholder? gap) =>
            CustomTemplate.Fill(value ?? string.Empty, p => Resolve(provider, item, locale, p), v => v, out gap);

        if (placement != CustomProviderOptions.AuthNone)
        {
            var value = FillHeader(provider.AuthValue, out var gap);
            if (value is null)
            {
                note = Missing(gap!);
                return null;
            }

            if (placement == CustomProviderOptions.AuthQuery)
            {
                url += (url.Contains('?', StringComparison.Ordinal) ? "&" : "?")
                       + Uri.EscapeDataString(provider.AuthName.Trim()) + "=" + Uri.EscapeDataString(value);
            }
            else
            {
                headers.Add(new(provider.AuthName.Trim(), value));
            }
        }

        if (!string.IsNullOrWhiteSpace(provider.LocaleHeader) && locale is not null)
        {
            headers.Add(new(provider.LocaleHeader.Trim(), locale));
        }

        foreach (var header in (provider.Headers ?? []).Where(h => h is not null))
        {
            var value = FillHeader(header.Value, out var gap);
            if (value is null)
            {
                note = Missing(gap!);
                return null;
            }

            headers.Add(new(header.Name.Trim(), value));
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !CustomProviderRules.IsHttpUrl(url))
        {
            note = "the URL isn't valid";
            return null;
        }

        return new CustomRequest(locale, uri, headers);
    }

    /// <summary>A provider id of the item (or, with <paramref name="series"/>, of its series): exact key first, then ignoring case.</summary>
    internal static string? IdOf(LibraryItemInfo item, string key, bool series)
    {
        var ids = series ? item.SeriesProviderIds : item.ProviderIds;
        var value = ids.TryGetValue(key, out var exact)
            ? exact
            : ids.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string? Resolve(CustomProvider provider, LibraryItemInfo item, string? locale, TemplatePlaceholder p) => p.Name switch
    {
        CustomTemplate.Id => p.Key is null ? null : IdOf(item, p.Key, series: false),
        CustomTemplate.SeriesId => p.Key is null ? null : IdOf(item, p.Key, series: true),
        CustomTemplate.Season => item.SeasonNumber?.ToString(CultureInfo.InvariantCulture),
        CustomTemplate.Episode => item.EpisodeNumber?.ToString(CultureInfo.InvariantCulture),
        CustomTemplate.Locale => locale,
        CustomTemplate.Language => locale is null ? null : LocaleChain.Language(locale),
        CustomTemplate.Region => locale is null ? null : CustomTemplate.RegionOf(locale),
        CustomTemplate.ApiKey => string.IsNullOrWhiteSpace(provider.ApiKey) ? null : provider.ApiKey.Trim(),
        _ => null,
    };

    private static string Missing(TemplatePlaceholder p) => p.Name switch
    {
        CustomTemplate.Id => $"no {p.Key} id",
        CustomTemplate.SeriesId => $"no {p.Key} id on the series",
        CustomTemplate.Season or CustomTemplate.Episode => "no season or episode number",
        CustomTemplate.ApiKey => "no API key",
        _ => $"nothing for {p.Raw}",
    };

    private static string Plural(ItemKind kind) => kind switch
    {
        ItemKind.Movie => "movies",
        ItemKind.Series => "series",
        ItemKind.Season => "seasons",
        _ => "episodes",
    };
}
