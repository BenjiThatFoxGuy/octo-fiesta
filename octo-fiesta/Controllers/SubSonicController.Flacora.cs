using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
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

        // Flacora returns absolute container paths. Both containers mount the
        // shared volume at the same path, so the path works directly.
        var fullPath = job.File;
        if (!System.IO.File.Exists(fullPath)) return null;

        var contentType = GetContentType(fullPath);
        var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return File(stream, contentType, enableRangeProcessing: true);
    }

    private static string? BuildFlacoraTrackUrl(string provider, string externalId)
    {
        return provider.ToLowerInvariant() switch
        {
            "deezer" => $"https://www.deezer.com/track/{externalId}",
            "spotify" => $"https://open.spotify.com/track/{externalId}",
            "qobuz" => $"https://play.qobuz.com/track/{externalId}",
            "tidal" => $"https://tidal.com/browse/track/{externalId}",
            "soundcloud" => externalId.StartsWith("http") ? externalId : null,
            _ => null
        };
    }
}
