using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.KasuMeta.Storage;

namespace Jellyfin.Plugin.KasuMeta.Providers.Custom;

/// <summary>
/// A small JSON path over <see cref="JsonElement"/>, enough to point at values in a provider's
/// response: <c>data.title</c>, <c>$.results[0].name</c>, <c>genres[*].name</c>,
/// <c>['odd key'].value</c>, <c>images[-1]</c>. <c>[*]</c> fans out over an array's elements (or
/// an object's values); a negative index counts from the end; <c>$</c> alone is the root.
/// Alternatives separated by <c>|</c> are tried in order, the first that selects anything wins:
/// <c>data.title | data.name</c> reads TMDB's movies and series alike.
/// </summary>
/// <remarks>
/// Selecting never throws: a missing property, an index out of range or a kind mismatch just
/// selects nothing.
/// </remarks>
public sealed class JsonPath
{
    /// <summary>The longest path text accepted.</summary>
    public const int MaxLength = 512;

    /// <summary>The most segments a path may have.</summary>
    public const int MaxSegments = 32;

    private const int MaxCached = 1024;
    private static readonly ConcurrentDictionary<string, JsonPath> Cache = new(StringComparer.Ordinal);

    private readonly Segment[][] _alternatives;

    private JsonPath(string text, Segment[][] alternatives)
    {
        Text = text;
        _alternatives = alternatives;
    }

    /// <summary>Gets the path as written.</summary>
    public string Text { get; }

    /// <summary>Parses a path; on failure <paramref name="error"/> says why.</summary>
    public static bool TryParse(string? text, out JsonPath path, out string error)
    {
        path = null!;
        error = string.Empty;
        text = text?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            error = "the path is empty";
            return false;
        }

        if (Cache.TryGetValue(text, out var cached))
        {
            path = cached;
            return true;
        }

        if (text.Length > MaxLength)
        {
            error = $"the path is longer than {MaxLength} characters";
            return false;
        }

        var alternatives = new List<Segment[]>();
        foreach (var part in SplitAlternatives(text))
        {
            if (part.Length == 0)
            {
                error = "an alternative between '|' is empty";
                return false;
            }

            if (!TryParseSegments(part, out var segments, out error))
            {
                return false;
            }

            alternatives.Add(segments);
        }

        path = new JsonPath(text, [.. alternatives]);
        if (Cache.Count < MaxCached)
        {
            Cache.TryAdd(text, path);
        }

        return true;
    }

    /// <summary>Parses a path, or returns null when it is empty or invalid.</summary>
    public static JsonPath? ParseOrNull(string? text) =>
        !string.IsNullOrWhiteSpace(text) && TryParse(text, out var path, out _) ? path : null;

    /// <summary>The first scalar a path selects, as trimmed non-empty text; null if none (or the path is empty).</summary>
    public static string? FirstText(JsonElement root, string? path) =>
        ParseOrNull(path) is { } parsed ? parsed.Select(root).Select(AsText).FirstOrDefault(t => t is not null) : null;

    /// <summary>
    /// Every scalar a path selects, flattening arrays (<c>genres</c> or <c>genres[*].name</c> both
    /// work), cleaned with <see cref="ListValues.Clean"/>.
    /// </summary>
    public static IReadOnlyList<string> Texts(JsonElement root, string? path)
    {
        if (ParseOrNull(path) is not { } parsed)
        {
            return [];
        }

        var values = new List<string?>();
        foreach (var element in parsed.Select(root))
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                values.AddRange(element.EnumerateArray().Select(AsText));
            }
            else
            {
                values.Add(AsText(element));
            }
        }

        return ListValues.Clean(values);
    }

    /// <summary>The first whole number a path selects (a JSON number, or text holding one); null if none.</summary>
    public static int? FirstInt(JsonElement root, string? path)
    {
        if (ParseOrNull(path) is not { } parsed)
        {
            return null;
        }

        foreach (var element in parsed.Select(root))
        {
            if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number))
            {
                return number;
            }

            if (element.ValueKind == JsonValueKind.String
                && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        return null;
    }

    /// <summary>A scalar as text: a string trimmed, a number's raw text, <c>true</c>/<c>false</c>; null otherwise or when blank.</summary>
    public static string? AsText(JsonElement element)
    {
        var text = element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()?.Trim(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>Gets the elements the path selects, in document order.</summary>
    public IReadOnlyList<JsonElement> Select(JsonElement root)
    {
        foreach (var segments in _alternatives)
        {
            IEnumerable<JsonElement> current = [root];
            foreach (var segment in segments)
            {
                current = current.SelectMany(segment.Apply);
            }

            var selected = current.ToList();
            if (selected.Count > 0)
            {
                return selected;
            }
        }

        return [];
    }

    /// <summary>Splits a path at the <c>|</c> outside brackets and quotes; parts are trimmed.</summary>
    private static List<string> SplitAlternatives(string text)
    {
        var parts = new List<string>();
        var start = 0;
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote is not null)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = null;
                }
            }
            else if (c is '\'' or '"' && depth > 0)
            {
                quote = c;
            }
            else if (c == '[')
            {
                depth++;
            }
            else if (c == ']')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == '|' && depth == 0)
            {
                parts.Add(text[start..i].Trim());
                start = i + 1;
            }
        }

        parts.Add(text[start..].Trim());
        return parts;
    }

    /// <inheritdoc />
    public override string ToString() => Text;

    private static bool TryParseSegments(string text, out Segment[] segments, out string error)
    {
        segments = [];
        error = string.Empty;
        var list = new List<Segment>();
        var i = 0;
        if (text[0] == '$')
        {
            i = 1;
            if (i < text.Length && text[i] == '.')
            {
                i++;
                if (i == text.Length)
                {
                    error = "the path ends with '.'";
                    return false;
                }
            }
        }

        var expectName = i > 0 && text[i - 1] == '.';
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '[')
            {
                if (expectName)
                {
                    error = $"'.' followed by '[' at {i}";
                    return false;
                }

                if (!TryParseBracket(text, i, out var segment, out var close, out error))
                {
                    return false;
                }

                list.Add(segment);
                i = close + 1;
            }
            else if (c == '.')
            {
                if (expectName || list.Count == 0)
                {
                    error = $"unexpected '.' at {i}";
                    return false;
                }

                expectName = true;
                i++;
                if (i == text.Length)
                {
                    error = "the path ends with '.'";
                    return false;
                }

                continue;
            }
            else
            {
                if (!expectName && list.Count > 0)
                {
                    error = $"expected '.' or '[' at {i}";
                    return false;
                }

                var start = i;
                while (i < text.Length && text[i] is not ('.' or '['))
                {
                    if (text[i] is ']' or '\'' or '"' || char.IsWhiteSpace(text[i]))
                    {
                        error = $"unexpected '{text[i]}' at {i}; quote odd names as ['name']";
                        return false;
                    }

                    i++;
                }

                list.Add(Segment.Property(text[start..i]));
            }

            expectName = false;
            if (list.Count > MaxSegments)
            {
                error = $"the path has more than {MaxSegments} segments";
                return false;
            }
        }

        segments = [.. list];
        return true;
    }

    private static bool TryParseBracket(string text, int open, out Segment segment, out int close, out string error)
    {
        segment = default;
        error = string.Empty;
        close = -1;
        var i = open + 1;
        if (i < text.Length && text[i] is '\'' or '"')
        {
            var quote = text[i];
            var name = new StringBuilder();
            i++;
            while (i < text.Length && text[i] != quote)
            {
                if (text[i] == '\\' && i + 1 < text.Length)
                {
                    i++;
                }

                name.Append(text[i]);
                i++;
            }

            if (i + 1 >= text.Length || text[i + 1] != ']')
            {
                error = $"unclosed quoted name at {open}";
                return false;
            }

            close = i + 1;
            segment = Segment.Property(name.ToString());
            return true;
        }

        close = text.IndexOf(']', i);
        if (close < 0)
        {
            error = $"unclosed '[' at {open}";
            return false;
        }

        var inner = text[i..close].Trim();
        if (inner == "*")
        {
            segment = Segment.Wildcard;
            return true;
        }

        if (int.TryParse(inner, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
        {
            segment = Segment.Index(index);
            return true;
        }

        error = $"'[{inner}]' is neither an index, '*' nor a quoted name";
        return false;
    }

    private readonly record struct Segment(SegmentKind Kind, string? Name, int Position)
    {
        public static Segment Wildcard { get; } = new(SegmentKind.Wildcard, null, 0);

        public static Segment Property(string name) => new(SegmentKind.Property, name, 0);

        public static Segment Index(int position) => new(SegmentKind.Index, null, position);

        public List<JsonElement> Apply(JsonElement element)
        {
            switch (Kind)
            {
                case SegmentKind.Property:
                    if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(Name!, out var value))
                    {
                        return [value];
                    }

                    return [];
                case SegmentKind.Index:
                    if (element.ValueKind != JsonValueKind.Array)
                    {
                        return [];
                    }

                    var length = element.GetArrayLength();
                    var at = Position < 0 ? length + Position : Position;
                    return at >= 0 && at < length ? [element[at]] : [];
                default:
                    return element.ValueKind switch
                    {
                        JsonValueKind.Array => [.. element.EnumerateArray()],
                        JsonValueKind.Object => [.. element.EnumerateObject().Select(p => p.Value)],
                        _ => [],
                    };
            }
        }
    }

    private enum SegmentKind
    {
        Property,
        Index,
        Wildcard,
    }
}
