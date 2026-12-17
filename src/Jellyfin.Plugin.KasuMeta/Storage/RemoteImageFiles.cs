using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.KasuMeta.Api;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.KasuMeta.Storage;

/// <summary>
/// Image files KasuMeta serves itself, kept on disk: a linked image from a host that can't size
/// its images (anything but TMDB) is fetched once and kept, and an uploaded file is written out
/// once, so both can be resized (<see cref="IImageResizer"/>) and no grid loads an original.
/// </summary>
public interface IImageFiles
{
    /// <summary>
    /// Gets the local copy of the image at <paramref name="url"/>, fetching it the first time.
    /// Null when it can't be had: not http(s), a private or local address, larger than
    /// <see cref="ImageFiles.MaxBytes"/> or <see cref="ImageFiles.MaxPixels"/>, not a JPEG, PNG,
    /// WebP or GIF, or the host failed. A failure is remembered for a few minutes.
    /// </summary>
    Task<string?> GetRemoteAsync(string url, CancellationToken cancellationToken);

    /// <summary>
    /// Gets a local copy of an uploaded file (<paramref name="key"/> names the version), taking it
    /// from <paramref name="read"/> and writing it the first time. Null when that has none.
    /// </summary>
    Task<string?> GetUploadAsync(string key, Func<CancellationToken, Task<byte[]?>> read, CancellationToken cancellationToken);
}

/// <summary><see cref="IImageFiles"/> in <c>{data}/kasumeta/images</c>, beside the database.</summary>
internal sealed class ImageFiles : IImageFiles, IDisposable
{
    /// <summary>Largest image fetched: 20 MiB.</summary>
    public const int MaxBytes = 20 * 1024 * 1024;

    /// <summary>Above this, the oldest copies go: 512 MiB.</summary>
    internal const long MaxFolderBytes = 512L * 1024 * 1024;

    /// <summary>Largest image decoded: 64 megapixels, 256 MB unpacked (an 8K backdrop is 33).</summary>
    internal const long MaxPixels = 64_000_000;

    /// <summary>How long a link that failed isn't tried again.</summary>
    internal static readonly TimeSpan FailureLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Fetches at once, for the whole server.</summary>
    private const int MaxFetches = 4;

    /// <summary>Failures remembered at once.</summary>
    private const int MaxFailures = 2000;

    /// <summary>Ends the name of a file that is never resized (<see cref="CanResize"/>).</summary>
    private const string Whole = ".whole";

    private readonly string _folder;
    private readonly HttpClient _http;
    private readonly ILogger<ImageFiles> _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly SemaphoreSlim _slots = new(MaxFetches, MaxFetches);
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _fetches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failures = new(StringComparer.Ordinal);

    public ImageFiles(IServerApplicationPaths paths, ILogger<ImageFiles> logger, TimeProvider time)
        : this(Path.Combine(paths.DataPath, "kasumeta", "images"), CreateHandler(), logger, time)
    {
    }

    internal ImageFiles(string folder, HttpMessageHandler handler, ILogger<ImageFiles> logger, TimeProvider? time = null, TimeSpan? timeout = null)
    {
        _folder = folder;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _timeout = timeout ?? TimeSpan.FromSeconds(30);

        // The client's own limit would end with the headers; DownloadAsync's covers the body too.
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("KasuMeta");
    }

    /// <inheritdoc />
    public async Task<string?> GetRemoteAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        var name = "remote-" + Hash(uri.AbsoluteUri);
        if (Find(name) is { } kept)
        {
            return kept;
        }

        if (FailedLately(name))
        {
            return null;
        }

        // Everyone asking for the same image meanwhile shares one fetch, which goes on when one of
        // them leaves: it has its own time limit.
        var fetch = _fetches.GetOrAdd(name, key => new Lazy<Task<string?>>(() => FetchAsync(key, uri)));
        return await fetch.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> GetUploadAsync(string key, Func<CancellationToken, Task<byte[]?>> read, CancellationToken cancellationToken)
    {
        var name = "upload-" + Hash(key);
        if (Find(name) is { } kept)
        {
            return kept;
        }

        if (await read(cancellationToken).ConfigureAwait(false) is not { } data)
        {
            return null;
        }

        // An upload was checked when it was stored; .img only if it somehow isn't an image.
        var path = Path.Combine(_folder, name + (IsSafeToDecode(data) ? string.Empty : Whole) + (Extension(data) ?? ".img"));
        await WriteAsync(path, data).ConfigureAwait(false);
        return path;
    }

    /// <summary>
    /// Whether a kept file may be resized. An upload of more than <see cref="MaxPixels"/> is only
    /// ever served as it is: a few KB can unpack to gigabytes.
    /// </summary>
    internal static bool CanResize(string path) =>
        !Path.GetFileNameWithoutExtension(path).EndsWith(Whole, StringComparison.Ordinal);

    /// <summary>The MIME type of a kept file, whose extension was given by its content.</summary>
    internal static string ContentType(string path) => Path.GetExtension(path) switch
    {
        ".jpg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "application/octet-stream",
    };

    /// <summary>Whether the image says its size, and it is at most <see cref="MaxPixels"/>.</summary>
    internal static bool IsSafeToDecode(ReadOnlySpan<byte> data) =>
        ImageHeader.Read(data) is { Width: { } width, Height: { } height } && (long)width * height <= MaxPixels;

    private async Task<string?> FetchAsync(string name, Uri uri)
    {
        await _slots.WaitAsync().ConfigureAwait(false);
        try
        {
            // Another fetch of it may have ended between the caller's look and this one's turn.
            if (Find(name) is { } kept)
            {
                return kept;
            }

            if (FailedLately(name))
            {
                return null;
            }

            var data = await DownloadAsync(uri).ConfigureAwait(false);
            if (data is null || Extension(data) is not { } extension || !IsSafeToDecode(data))
            {
                RememberFailure(name);
                return null;
            }

            var path = Path.Combine(_folder, name + extension);
            await WriteAsync(path, data).ConfigureAwait(false);
            return path;
        }
        finally
        {
            _slots.Release();
            _fetches.TryRemove(name, out _);
        }
    }

    /// <summary>Downloads at most <see cref="MaxBytes"/>, headers and body within the time limit; null when it can't.</summary>
    private async Task<byte[]?> DownloadAsync(Uri uri)
    {
        using var limit = new CancellationTokenSource(_timeout);
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes)
            {
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            return await ReadAtMostAsync(body, MaxBytes, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            ImageLog.FetchFailed(_logger, uri.Host, ex.Message);
            return null;
        }
    }

    private bool FailedLately(string name) =>
        _failures.TryGetValue(name, out var at) && _time.GetUtcNow() - at < FailureLifetime;

    private void RememberFailure(string name)
    {
        var now = _time.GetUtcNow();
        foreach (var (key, at) in _failures)
        {
            if (now - at >= FailureLifetime)
            {
                _failures.TryRemove(key, out _);
            }
        }

        if (_failures.Count < MaxFailures)
        {
            _failures[name] = now;
        }
    }

    /// <summary>
    /// The file extension for an image's format. Jellyfin's image processor goes by it: a copy
    /// without the right one is served as it is, never resized.
    /// </summary>
    internal static string? Extension(ReadOnlySpan<byte> data) => ImageHeader.Read(data)?.ContentType switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => null,
    };

    private string? Find(string name) =>
        Directory.Exists(_folder)
            ? Directory.EnumerateFiles(_folder, name + ".*").FirstOrDefault(f => !f.EndsWith(".part", StringComparison.Ordinal))
            : null;

    public void Dispose()
    {
        _http.Dispose();
        _write.Dispose();
        _slots.Dispose();
    }

    /// <summary>
    /// Connects only to public addresses, also after a redirect: an image link can't make the
    /// server fetch from itself or its network.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),

        // Through a proxy the address checked below would be the proxy's, never the image's.
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
            var address = addresses.FirstOrDefault(IsPublic)
                ?? throw new HttpRequestException($"{context.DnsEndPoint.Host} is not a public address.");
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    /// <summary>Whether <paramref name="address"/> is on the public internet (not loopback, private, link-local, …).</summary>
    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 10
                || b[0] == 0
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2))
                || (b[0] == 192 && b[1] == 88 && b[2] == 99)
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))
                || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                || (b[0] == 203 && b[1] == 0 && b[2] == 113)
                || b[0] >= 224);
        }

        // Only the public block, 2000::/3, without the parts of it that stand for an IPv4 address
        // (Teredo 2001::/32, 6to4 2002::/16) or for documentation (2001:db8::/32). NAT64
        // (64:ff9b::/96) and the IPv4-compatible forms are outside it.
        var v6 = address.GetAddressBytes();
        return (v6[0] & 0xE0) == 0x20
            && !(v6[0] == 0x20 && v6[1] == 0x02)
            && !(v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0 && v6[3] == 0)
            && !(v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0D && v6[3] == 0xB8);
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..40].ToLower(CultureInfo.InvariantCulture);

    private static async Task<byte[]?> ReadAtMostAsync(Stream stream, int max, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Writes a copy, whole or not at all: once it has begun, a caller who leaves doesn't cut it short.</summary>
    private async Task WriteAsync(string path, byte[] data)
    {
        await _write.WaitAsync().ConfigureAwait(false);
        var temporary = path + ".part";
        try
        {
            Directory.CreateDirectory(_folder);
            await File.WriteAllBytesAsync(temporary, data, CancellationToken.None).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
            Prune();
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
        finally
        {
            _write.Release();
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use; Prune takes it later.
        }
    }

    /// <summary>Keeps the folder under <see cref="MaxFolderBytes"/>: the oldest copies go first.</summary>
    private void Prune()
    {
        // What a crash left half written.
        foreach (var part in new DirectoryInfo(_folder).GetFiles("*.part"))
        {
            if (DateTime.UtcNow - part.LastWriteTimeUtc > TimeSpan.FromHours(1))
            {
                TryDelete(part.FullName);
            }
        }

        var files = new DirectoryInfo(_folder).GetFiles("*")
            .Where(f => f.Extension != ".part")
            .OrderByDescending(f => f.CreationTimeUtc)
            .ToList();
        long total = 0;
        foreach (var file in files)
        {
            total += file.Length;
            if (total > MaxFolderBytes)
            {
                TryDelete(file.FullName);
            }
        }
    }
}
