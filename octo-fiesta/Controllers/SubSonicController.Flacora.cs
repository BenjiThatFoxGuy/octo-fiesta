using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Controllers;

public partial class SubsonicController
{
    /// <summary>
    /// Try to serve an external track via Flacora's shared volume. Returns null if
    /// Flacora is unavailable, the download fails, or times out.
    /// Flacora returns absolute container paths; both containers must mount the
    /// shared music volume at the same path for this to work directly.
    /// </summary>
    private async Task<IActionResult?> TryStreamViaFlacoraAsync(string provider, string externalId, CancellationToken ct)
    {
        var services = HttpContext.RequestServices;
        if (services == null) return null;

        var flacora = services.GetService<FlacoraClient>();
        if (flacora == null) return null;

        // Build the track URL that Flacora understands from provider + id
        var trackUrl = BuildFlacoraTrackUrl(provider, externalId);
        if (trackUrl == null) return null;

        var job = await flacora.EnsureAndWaitAsync(trackUrl, TimeSpan.FromMinutes(5), ct);
        if (job == null || !job.IsReady || job.File == null) return null;

        var file = TryOpenFlacoraAudio(job.File);
        if (file != null)
        {
            services.GetService<IMemoryCache>()?.Set(new ConfirmedFlacoraTrack(provider, externalId), job.File,
                new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30) });
        }
        return file;
    }

    private readonly record struct ConfirmedFlacoraTrack(string Provider, string Id);

    private FileStreamResult? TryOpenPreviouslyConfirmedFlacoraAudio(string provider, string externalId)
    {
        var cache = HttpContext.RequestServices?.GetService<IMemoryCache>();
        var key = new ConfirmedFlacoraTrack(provider, externalId);
        if (cache == null || !cache.TryGetValue<string>(key, out var path) || path == null) return null;
        var result = TryOpenFlacoraAudio(path);
        if (result == null) cache.Remove(key);
        return result;
    }

    private FileStreamResult? TryOpenFlacoraAudio(string path)
    {
        var root = HttpContext.RequestServices.GetService<IOptions<FlacoraSettings>>()?.Value.MusicVolume;
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(path))
            return null;
        if (Path.GetExtension(path).ToLowerInvariant() is not (".flac" or ".m4a" or ".mp3" or ".ogg" or ".wav" or ".opus"))
            return null;

        try
        {
            // Only open files under the shared mount. Reject links below that mount,
            // including links in a parent directory, before opening the reported path.
            var relative = Path.GetRelativePath(root, path);
            if (Path.IsPathRooted(relative)) return null;
            var current = Path.GetFullPath(root);
            foreach (var part in relative.Split(Path.DirectorySeparatorChar))
            {
                if (part is "." or "..") return null;
                current = Path.Combine(current, part);
                if ((System.IO.File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
            }
            return TryOpenConfirmedAudio(current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.LogDebug(ex, "Flacora playback path was not accessible in the shared volume");
            return null;
        }
    }

    // Paths come from a completed job or the persisted download mapping, never from
    // a request parameter. Treat a file disappearing between confirmation and open
    // as unavailable, not as a fatal playback error.
    private FileStreamResult? TryOpenConfirmedAudio(string path)
    {
        try
        {
            if (!System.IO.File.Exists(path)) return null;
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return File(stream, GetContentType(path), enableRangeProcessing: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Confirmed playback file is no longer readable");
            return null;
        }
    }

    private static string? BuildFlacoraTrackUrl(string provider, string externalId)
    {
        return provider.ToLowerInvariant() switch
        {
            "deezer" => $"https://www.deezer.com/track/{externalId}",
            "spotify" => $"https://open.spotify.com/track/{externalId}",
            "qobuz" => $"https://play.qobuz.com/track/{externalId}",
            "tidal" => $"https://tidal.com/browse/track/{externalId}",
            "khinsider" => FlacoraCatalogMetadataService.DecodeTrackUrl(externalId),
            "soundcloud" => externalId.StartsWith("http") ? externalId : null,
            _ => null
        };
    }
}
