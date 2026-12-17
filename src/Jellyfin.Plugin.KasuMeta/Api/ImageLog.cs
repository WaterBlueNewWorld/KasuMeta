using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.KasuMeta.Api;

/// <summary>Source-generated log messages for image candidates and the images KasuMeta serves.</summary>
internal static partial class ImageLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "KasuMeta: TMDB's images for {ItemId} failed")]
    public static partial void TmdbImagesFailed(ILogger logger, Exception exception, Guid itemId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "KasuMeta: Jellyfin's image providers failed for {ItemId}")]
    public static partial void ProvidersFailed(ILogger logger, Exception exception, Guid itemId);

    [LoggerMessage(Level = LogLevel.Information, Message = "KasuMeta: couldn't fetch an image from {Host}: {Reason}")]
    public static partial void FetchFailed(ILogger logger, string host, string reason);
}
