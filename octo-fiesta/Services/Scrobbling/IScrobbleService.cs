namespace octo_fiesta.Services.Scrobbling;

/// <summary>
/// Metadata needed to scrobble a track to an external service.
/// </summary>
public record ScrobbleTrack(
    string Artist,
    string Track,
    string? Album = null,
    int? DurationSeconds = null);

/// <summary>
/// A scrobbling backend (Last.fm, MusicBrainz, etc.)
/// </summary>
public interface IScrobbleService
{
    /// <summary>
    /// Whether this service has credentials configured for the given Subsonic user.
    /// </summary>
    bool IsConfiguredForUser(string subsonicUsername);

    /// <summary>
    /// Scrobble a track for the given Subsonic user.
    /// </summary>
    Task<bool> ScrobbleAsync(string subsonicUsername, ScrobbleTrack track, DateTimeOffset timestamp,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Update "now playing" status for the given Subsonic user.
    /// </summary>
    Task<bool> UpdateNowPlayingAsync(string subsonicUsername, ScrobbleTrack track,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Human-readable name for logging.
    /// </summary>
    string ServiceName { get; }
}
