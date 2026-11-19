using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Text.Json;
using System.Threading.RateLimiting;
using Jellyfin.Plugin.KasuMeta.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.KasuMeta.Providers.Custom;

/// <summary>Sends requests to admin-defined providers.</summary>
public interface ICustomProviderClient
{
    /// <summary>
    /// Sends one request and parses the JSON answer; null when the provider answers 404 (it
    /// doesn't know the id). Errors never carry the provider's key.
    /// </summary>
    /// <exception cref="ProviderNotConfiguredException">The provider sends a key and has none.</exception>
    /// <exception cref="ProviderAuthenticationException">The provider answered 401 or 403.</exception>
    /// <exception cref="HttpRequestException">Any other failure, after retries.</exception>
    /// <exception cref="JsonException">The answer isn't JSON.</exception>
    Task<JsonDocument?> GetAsync(CustomProvider provider, CustomRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// HTTP client of the custom providers: GET, JSON, one request at a time per provider and at
/// most its <see cref="CustomProvider.RequestsPerMinute"/>. 429, 5xx and network errors are
/// retried, honouring <c>Retry-After</c>. Answers over <see cref="MaxResponseBytes"/> are refused.
/// </summary>
/// <remarks>
/// The key may be in the URL, so URLs are never logged nor put in errors: logs name the host
/// only, and every message is passed through <see cref="Redact"/>.
/// </remarks>
public sealed class CustomProviderClient : ICustomProviderClient, IDisposable
{
    internal const int MaxRetries = 3;
    internal const int MaxResponseBytes = 4 * 1024 * 1024;
    internal const int MaxJsonDepth = 64;
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IKasuMetaConfigProvider _config;
    private readonly ProviderStats _stats;
    private readonly ILogger<CustomProviderClient> _logger;
    private readonly ConcurrentDictionary<string, Limiter> _limiters = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<Limiter> _retired = [];

    public CustomProviderClient(
        IHttpClientFactory httpClientFactory,
        IKasuMetaConfigProvider config,
        ProviderStats stats,
        ILogger<CustomProviderClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _stats = stats;
        _logger = logger;
    }

    /// <summary>Gets or sets how the client waits between retries (tests replace it).</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    /// <summary>
    /// Replaces every secret a provider sends (its key, the key URI- or form-escaped, and the
    /// rendered auth value) with <c>***</c>.
    /// </summary>
    public static string Redact(string? text, CustomProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var key = provider.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            return text;
        }

        var rendered = (provider.AuthValue ?? string.Empty).Replace("{apiKey}", key, StringComparison.OrdinalIgnoreCase);
        var secrets = new[] { rendered, Uri.EscapeDataString(rendered), key, Uri.EscapeDataString(key), WebUtility.UrlEncode(key) }
            .Where(s => s.Length > 0 && (s.Contains(key, StringComparison.Ordinal) || s.Contains(Uri.EscapeDataString(key), StringComparison.Ordinal) || s == WebUtility.UrlEncode(key)))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(s => s.Length);
        foreach (var secret in secrets)
        {
            text = text.Replace(secret, "***", StringComparison.Ordinal);
        }

        return text;
    }

    /// <inheritdoc />
    public async Task<JsonDocument?> GetAsync(CustomProvider provider, CustomRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(request);
        var id = provider.Id.Trim();
        var name = CustomProviderRules.DisplayName(provider);
        try
        {
            if (CustomProviderRules.UsesApiKey(provider) && string.IsNullOrWhiteSpace(provider.ApiKey))
            {
                throw new ProviderNotConfiguredException($"{name} needs an API key.");
            }

            if (!CustomProviderRules.IsHttpUrl(request.Uri.AbsoluteUri))
            {
                throw new HttpRequestException($"{name}: only http and https URLs are allowed.");
            }

            return await GetCoreAsync(provider, id, name, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var message = Redact(ex.Message, provider);
            _stats.Failure(id, message);
            throw ex switch
            {
                ProviderNotConfiguredException => new ProviderNotConfiguredException(message),
                ProviderAuthenticationException => new ProviderAuthenticationException(message),
                JsonException => new JsonException($"{name} didn't answer JSON: {message}"),
                HttpRequestException http => new HttpRequestException(message, null, http.StatusCode),
                TaskCanceledException => new HttpRequestException($"{name} timed out."),
                _ => new HttpRequestException($"{name}: {message}"),
            };
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var limiter in _limiters.Values.Concat(_retired))
        {
            limiter.Dispose();
        }
    }

    private async Task<JsonDocument?> GetCoreAsync(
        CustomProvider provider,
        string id,
        string name,
        CustomRequest request,
        CancellationToken cancellationToken)
    {
        var limiter = LimiterFor(id, provider.RequestsPerMinute);
        var host = request.Uri.Host;
        for (var attempt = 0; ; attempt++)
        {
            using var lease = await limiter.Rate.AcquireAsync(1, cancellationToken).ConfigureAwait(false);
            await limiter.OneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
            TimeSpan wait;
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Get, request.Uri);
                message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));
                message.Headers.UserAgent.Add(new ProductInfoHeaderValue("KasuMeta", _config.PluginVersion.ToString()));
                message.Headers.UserAgent.Add(new ProductInfoHeaderValue("(Jellyfin plugin)"));
                foreach (var (header, value) in request.Headers)
                {
                    message.Headers.Remove(header);
                    if (!message.Headers.TryAddWithoutValidation(header, value))
                    {
                        throw new FinalException($"{name}: the header '{header}' can't be sent.");
                    }
                }

                var http = _httpClientFactory.CreateClient(NamedClient.Default);
                _stats.Request(id);
                using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    _stats.NotFound(id);
                    return null;
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new ProviderAuthenticationException($"{name} refused the request ({(int)response.StatusCode}); check its API key.");
                }

                if (response.IsSuccessStatusCode)
                {
                    return await ReadJsonAsync(response, name, cancellationToken).ConfigureAwait(false);
                }

                if (!IsTransient(response.StatusCode) || attempt >= MaxRetries)
                {
                    throw new HttpRequestException(
                        $"{name} answered {(int)response.StatusCode} after {attempt + 1} attempt(s).",
                        null,
                        response.StatusCode);
                }

                wait = RetryAfter(response, attempt);
                CustomProviderLog.Retrying(_logger, id, host, (int)response.StatusCode, wait.TotalSeconds, attempt + 1);
            }
            catch (HttpRequestException ex) when (ex is not FinalException && ex.StatusCode is null && attempt < MaxRetries)
            {
                wait = Backoff(attempt);
                CustomProviderLog.RetryingAfterError(_logger, id, host, Redact(ex.Message, provider), wait.TotalSeconds, attempt + 1);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested && attempt < MaxRetries)
            {
                wait = Backoff(attempt);
                CustomProviderLog.RetryingAfterError(_logger, id, host, Redact(ex.Message, provider), wait.TotalSeconds, attempt + 1);
            }
            finally
            {
                limiter.OneAtATime.Release();
            }

            _stats.Retry(id);
            await Delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, string name, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new FinalException($"{name}'s answer is larger than {MaxResponseBytes / (1024 * 1024)} MiB.");
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                {
                    throw new FinalException($"{name}'s answer is larger than {MaxResponseBytes / (1024 * 1024)} MiB.");
                }

                buffer.Write(chunk, 0, read);
            }

            return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Pow(2, attempt)); // 1 s, 2 s, 4 s

    private static TimeSpan RetryAfter(HttpResponseMessage response, int attempt)
    {
        var header = response.Headers.RetryAfter;
        TimeSpan? fromDate = header?.Date is { } date ? date - DateTimeOffset.UtcNow : null;
        var wait = header?.Delta ?? fromDate ?? Backoff(attempt);
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait > MaxRetryAfter ? MaxRetryAfter : wait;
    }

    /// <summary>The provider's limiter, made again when its rate changed (the old one is kept until disposal: a request may still wait on it).</summary>
    private Limiter LimiterFor(string id, int requestsPerMinute)
    {
        var rate = Math.Clamp(requestsPerMinute, 1, CustomProviderOptions.MaxRequestsPerMinute);
        while (true)
        {
            if (_limiters.TryGetValue(id, out var current))
            {
                if (current.RequestsPerMinute == rate)
                {
                    return current;
                }

                var replacement = new Limiter(rate);
                if (_limiters.TryUpdate(id, replacement, current))
                {
                    _retired.Add(current);
                    return replacement;
                }

                replacement.Dispose();
                continue;
            }

            var created = new Limiter(rate);
            if (_limiters.TryAdd(id, created))
            {
                return created;
            }

            created.Dispose();
        }
    }

    /// <summary>A failure retrying won't fix (an oversized answer, a header that can't be sent).</summary>
    private sealed class FinalException(string message) : HttpRequestException(message);

    private sealed class Limiter : IDisposable
    {
        public Limiter(int requestsPerMinute)
        {
            RequestsPerMinute = requestsPerMinute;
            Rate = new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
            {
                PermitLimit = requestsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 100_000,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                AutoReplenishment = true,
            });
        }

        public int RequestsPerMinute { get; }

        public SlidingWindowRateLimiter Rate { get; }

        public SemaphoreSlim OneAtATime { get; } = new(1, 1);

        public void Dispose()
        {
            Rate.Dispose();
            OneAtATime.Dispose();
        }
    }
}

/// <summary>Source-generated log messages for the custom provider client. Hosts only: URLs may hold keys.</summary>
internal static partial class CustomProviderLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Custom provider {Provider} ({Host}) returned {Status}; retry {Attempt} in {Seconds}s")]
    public static partial void Retrying(ILogger logger, string provider, string host, int status, double seconds, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Custom provider {Provider} ({Host}) failed ({Error}); retry {Attempt} in {Seconds}s")]
    public static partial void RetryingAfterError(ILogger logger, string provider, string host, string error, double seconds, int attempt);
}
