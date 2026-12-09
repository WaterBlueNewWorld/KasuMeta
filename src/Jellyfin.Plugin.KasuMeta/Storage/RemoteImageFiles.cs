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
    /// <see cref="ImageFiles.MaxBytes"/>, not a JPEG, PNG, WebP or GIF, or the host failed.
    /// </summary>
    Task<string?> GetRemoteAsync(string url, CancellationToken cancellationToken);

    /// <summary>Gets a local copy of an uploaded file, writing it the first time (<paramref name="key"/> names the version).</summary>
    Task<string> GetUploadAsync(string key, byte[] data, CancellationToken cancellationToken);
}

/// <summary><see cref="IImageFiles"/> in <c>{data}/kasumeta/images</c>, beside the database.</summary>
internal sealed class ImageFiles : IImageFiles, IDisposable
{
    /// <summary>Largest image fetched: 20 MiB.</summary>
    public const int MaxBytes = 20 * 1024 * 1024;

    /// <summary>Above this, the oldest copies go: 512 MiB.</summary>
    internal const long MaxFolderBytes = 512L * 1024 * 1024;

    private readonly string _folder;
    private readonly HttpClient _http;
    private readonly ILogger<ImageFiles> _logger;
    private readonly SemaphoreSlim _write = new(1, 1);

    public ImageFiles(IServerApplicationPaths paths, ILogger<ImageFiles> logger)
        : this(Path.Combine(paths.DataPath, "kasumeta", "images"), CreateHandler(), logger)
    {
    }

    internal ImageFiles(string folder, HttpMessageHandler handler, ILogger<ImageFiles> logger)
    {
        _folder = folder;
        _logger = logger;
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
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

        byte[] data;
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes)
            {
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            data = await ReadAtMostAsync(body, MaxBytes, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            ImageLog.FetchFailed(_logger, uri.Host, ex.Message);
            return null;
        }

        if (data.Length == 0 || Extension(data) is not { } extension)
        {
            return null;
        }

        var path = Path.Combine(_folder, name + extension);
        await WriteAsync(path, data, cancellationToken).ConfigureAwait(false);
        return path;
    }

    /// <inheritdoc />
    public async Task<string> GetUploadAsync(string key, byte[] data, CancellationToken cancellationToken)
    {
        var name = "upload-" + Hash(key);
        if (Find(name) is { } kept)
        {
            return kept;
        }

        // An upload was checked when it was stored; .img only if it somehow isn't an image.
        var path = Path.Combine(_folder, name + (Extension(data) ?? ".img"));
        await WriteAsync(path, data, cancellationToken).ConfigureAwait(false);
        return path;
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
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))
                || b[0] >= 224);
        }

        return !(address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast
            || (address.GetAddressBytes()[0] & 0xFE) == 0xFC);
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

    private async Task WriteAsync(string path, byte[] data, CancellationToken cancellationToken)
    {
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_folder);
            var temporary = path + ".part";
            await File.WriteAllBytesAsync(temporary, data, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
            Prune();
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>Keeps the folder under <see cref="MaxFolderBytes"/>: the oldest copies go first.</summary>
    private void Prune()
    {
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
                try
                {
                    file.Delete();
                }
                catch (IOException)
                {
                    // In use; it goes next time.
                }
            }
        }
    }
}
