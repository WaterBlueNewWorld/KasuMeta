using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.KasuMeta.Providers.Custom;

/// <summary>One <c>{name}</c> or <c>{name:Key}</c> placeholder of a template.</summary>
/// <param name="Name">The placeholder's name, as one of <see cref="CustomTemplate"/>'s constants when known.</param>
/// <param name="Key">The provider-id key of <c>{id:Key}</c> and <c>{seriesId:Key}</c>; else null.</param>
/// <param name="Raw">The placeholder as written, braces included.</param>
public sealed record TemplatePlaceholder(string Name, string? Key, string Raw);

/// <summary>Reads and fills the placeholders of a custom provider's URL templates and header values.</summary>
public static partial class CustomTemplate
{
    public const string Id = "id";
    public const string SeriesId = "seriesId";
    public const string Season = "season";
    public const string Episode = "episode";
    public const string Locale = "locale";
    public const string Language = "language";
    public const string Region = "region";
    public const string ApiKey = "apiKey";

    /// <summary>Gets the placeholders that carry the locale.</summary>
    public static IReadOnlySet<string> LocaleNames { get; } = new HashSet<string>(StringComparer.Ordinal) { Locale, Language, Region };

    private static readonly string[] Known = [Id, SeriesId, Season, Episode, Locale, Language, Region, ApiKey];

    /// <summary>
    /// Gets a template's placeholders. A name that isn't known keeps its spelling, so a caller
    /// can report it; known names come back in their canonical case.
    /// </summary>
    public static IReadOnlyList<TemplatePlaceholder> Placeholders(string? template)
    {
        if (string.IsNullOrEmpty(template))
        {
            return [];
        }

        var list = new List<TemplatePlaceholder>();
        foreach (Match match in PlaceholderPattern().Matches(template))
        {
            var inner = match.Groups[1].Value.Trim();
            var colon = inner.IndexOf(':', StringComparison.Ordinal);
            var name = colon < 0 ? inner : inner[..colon].Trim();
            var key = colon < 0 ? null : inner[(colon + 1)..].Trim();
            var known = Known.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            list.Add(new TemplatePlaceholder(known ?? name, key, match.Value));
        }

        return list;
    }

    /// <summary>Whether a template uses a placeholder (by canonical name).</summary>
    public static bool Uses(string? template, string name) =>
        Placeholders(template).Any(p => p.Name == name);

    /// <summary>
    /// Fills a template. <paramref name="resolve"/> gives a placeholder's value, or null when
    /// there is none; the first such placeholder is returned as <paramref name="missing"/> and the
    /// result is null. Values go through <paramref name="escape"/> (URI-escaping for URLs).
    /// </summary>
    public static string? Fill(
        string template,
        Func<TemplatePlaceholder, string?> resolve,
        Func<string, string> escape,
        out TemplatePlaceholder? missing)
    {
        ArgumentNullException.ThrowIfNull(template);
        missing = null;
        var result = new StringBuilder(template.Length + 32);
        var last = 0;
        foreach (Match match in PlaceholderPattern().Matches(template))
        {
            var placeholder = Placeholders(match.Value)[0];
            var value = resolve(placeholder);
            if (value is null)
            {
                missing = placeholder;
                return null;
            }

            result.Append(template, last, match.Index - last).Append(escape(value));
            last = match.Index + match.Length;
        }

        result.Append(template, last, template.Length - last);
        return result.ToString();
    }

    /// <summary>The region subtag of a normalized locale (<c>es-MX</c> → <c>MX</c>), or empty.</summary>
    public static string RegionOf(string locale)
    {
        var parts = locale.Split('-');
        var last = parts[^1];
        return parts.Length > 1 && last.Length is 2 or 3 ? last : string.Empty;
    }

    [GeneratedRegex(@"\{([^{}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderPattern();
}
