using System.Text.Json;
using Jellyfin.Plugin.KasuMeta.Api.Models;
using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Fetching;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Localization;
using Jellyfin.Plugin.KasuMeta.Providers;
using Jellyfin.Plugin.KasuMeta.Providers.Custom;

namespace Jellyfin.Plugin.KasuMeta.Api;

/// <summary>
/// Tries a custom provider definition on one item, so an admin can check URLs and paths before
/// saving: sends the requests (one locale at most), reads the values, stores nothing.
/// </summary>
public sealed class CustomProviderTester
{
    /// <summary>The most characters of the raw response returned.</summary>
    public const int MaxRawLength = 16 * 1024;

    private readonly ILibraryItemSource _library;
    private readonly ICustomProviderClient _client;
    private readonly IKasuMetaConfigProvider _config;

    public CustomProviderTester(ILibraryItemSource library, ICustomProviderClient client, IKasuMetaConfigProvider config)
    {
        _library = library;
        _client = client;
        _config = config;
    }

    /// <summary>Tries the definition; null when the item doesn't exist.</summary>
    public async Task<CustomProviderTestResult?> TestAsync(
        CustomProvider provider,
        Guid itemId,
        string? locale,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var config = _config.Current;
        if (string.IsNullOrWhiteSpace(provider.ApiKey)
            && (config.CustomProviders ?? []).FirstOrDefault(p => p is not null && string.Equals(p.Id?.Trim(), provider.Id?.Trim(), StringComparison.Ordinal)) is { } saved)
        {
            provider.ApiKey = saved.ApiKey;
        }

        var problems = CustomProviderRules.Problems(new PluginConfiguration { CustomProviders = [provider] }, provider);
        if (problems.Count > 0)
        {
            return new CustomProviderTestResult { Problems = problems };
        }

        if (_library.GetItem(itemId) is not { } item)
        {
            return null;
        }

        IReadOnlyList<string> locales = LocaleChain.TryNormalize(locale, out var asked)
            ? [asked]
            : MetadataFetcher.GenreLocales(config.EnabledLocales, item.OriginalLanguage).Take(1).ToList();
        var plan = CustomRequestPlanner.Plan(provider, item, locales);
        if (plan.Note is { } note)
        {
            return new CustomProviderTestResult { Note = note };
        }

        var result = new CustomProviderTestResult();
        var calls = new List<CustomProviderTestCall>();
        var documents = new List<JsonDocument>();
        try
        {
            var responses = new List<(string? Locale, JsonElement Root)>();
            foreach (var request in plan.Requests)
            {
                var url = CustomProviderClient.Redact(request.Uri.AbsoluteUri, provider);
                try
                {
                    var document = await _client.GetAsync(provider, request, cancellationToken).ConfigureAwait(false);
                    calls.Add(new CustomProviderTestCall(url, request.Locale, document is not null));
                    if (document is not null)
                    {
                        documents.Add(document);
                        responses.Add((request.Locale, document.RootElement));
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or ProviderNotConfiguredException or ProviderAuthenticationException)
                {
                    calls.Add(new CustomProviderTestCall(url, request.Locale, false));
                    result.Error = CustomProviderClient.Redact(ex.Message, provider);
                    break;
                }
            }

            result.Requests = calls;
            if (responses.Count > 0)
            {
                var mapped = CustomResponseMapper.Map(provider, responses);
                result.Values = mapped.Texts;
                result.BaseTerms = mapped.BaseTerms;
                result.Images = mapped.Images;
                result.OriginalLanguage = mapped.OriginalLanguage;
                var raw = responses[0].Root.GetRawText();
                result.Raw = CustomProviderClient.Redact(raw.Length > MaxRawLength ? raw[..MaxRawLength] : raw, provider);
            }
        }
        finally
        {
            foreach (var document in documents)
            {
                document.Dispose();
            }
        }

        return result;
    }
}
