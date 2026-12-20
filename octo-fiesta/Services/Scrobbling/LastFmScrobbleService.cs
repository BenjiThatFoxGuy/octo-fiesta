using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.Scrobbling;

/// <summary>
/// Scrobbles tracks to Last.fm via their API.
/// Session keys are resolved from the LastFmSessionStore (file-persisted from the
/// web auth flow) with a fallback to the env var LastFmUserSessions.
/// </summary>
public class LastFmScrobbleService : IScrobbleService
{
    private const string ApiUrl = "https://ws.audioscrobbler.com/2.0/";

    private readonly SubsonicSettings _settings;
    private readonly LastFmSessionStore _sessionStore;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<LastFmScrobbleService> _logger;

    public string ServiceName => "Last.fm";

    public LastFmScrobbleService(
        IOptions<SubsonicSettings> settings,
        LastFmSessionStore sessionStore,
        IHttpClientFactory httpClientFactory,
        ILogger<LastFmScrobbleService> logger)
    {
        _settings = settings.Value;
        _sessionStore = sessionStore;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public bool IsConfiguredForUser(string subsonicUsername)
    {
        return !string.IsNullOrEmpty(_settings.LastFmApiKey)
            && !string.IsNullOrEmpty(_settings.LastFmSharedSecret)
            && _sessionStore.HasSession(subsonicUsername);
    }

    public async Task<bool> ScrobbleAsync(
        string subsonicUsername,
        ScrobbleTrack track,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken = default)
    {
        var sessionKey = _sessionStore.GetSessionKey(subsonicUsername);
        if (string.IsNullOrEmpty(sessionKey) ||
            string.IsNullOrEmpty(_settings.LastFmApiKey) ||
            string.IsNullOrEmpty(_settings.LastFmSharedSecret))
        {
            _logger.LogDebug("Last.fm not configured for user {User}, skipping scrobble", subsonicUsername);
            return false;
        }

        var parameters = new SortedDictionary<string, string>
        {
            ["method"] = "track.scrobble",
            ["api_key"] = _settings.LastFmApiKey,
            ["sk"] = sessionKey,
            ["artist[0]"] = track.Artist,
            ["track[0]"] = track.Track,
            ["timestamp[0]"] = timestamp.ToUnixTimeSeconds().ToString()
        };

        if (!string.IsNullOrEmpty(track.Album))
            parameters["album[0]"] = track.Album;

        if (track.DurationSeconds.HasValue && track.DurationSeconds.Value > 0)
            parameters["duration[0]"] = track.DurationSeconds.Value.ToString();

        parameters["api_sig"] = GenerateSignature(parameters, _settings.LastFmSharedSecret);

        var formContent = new FormUrlEncodedContent(
            parameters.Append(new KeyValuePair<string, string>("format", "json")));

        try
        {
            var client = _httpClientFactory.CreateClient("LastFm");
            var response = await client.PostAsync(ApiUrl, formContent, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "Scrobbled to Last.fm for {User}: {Artist} - {Track}",
                    subsonicUsername, track.Artist, track.Track);
                return true;
            }

            // Try to extract Last.fm error details
            try
            {
                using var doc = JsonDocument.Parse(body);
                var errorCode = doc.RootElement.TryGetProperty("error", out var err) ? err.GetInt32() : 0;
                var message = doc.RootElement.TryGetProperty("message", out var msg) ? msg.GetString() : body;
                _logger.LogWarning(
                    "Last.fm scrobble failed for {User} ({Artist} - {Track}): error {Code} - {Message}",
                    subsonicUsername, track.Artist, track.Track, errorCode, message);
            }
            catch
            {
                _logger.LogWarning(
                    "Last.fm scrobble failed for {User} ({Artist} - {Track}): HTTP {Status} - {Body}",
                    subsonicUsername, track.Artist, track.Track, (int)response.StatusCode, body);
            }
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Last.fm scrobble request failed for {User} ({Artist} - {Track})",
                subsonicUsername, track.Artist, track.Track);
            return false;
        }
    }

    public async Task<bool> UpdateNowPlayingAsync(
        string subsonicUsername,
        ScrobbleTrack track,
        CancellationToken cancellationToken = default)
    {
        var sessionKey = _sessionStore.GetSessionKey(subsonicUsername);
        if (string.IsNullOrEmpty(sessionKey) ||
            string.IsNullOrEmpty(_settings.LastFmApiKey) ||
            string.IsNullOrEmpty(_settings.LastFmSharedSecret))
        {
            return false;
        }

        var parameters = new SortedDictionary<string, string>
        {
            ["method"] = "track.updateNowPlaying",
            ["api_key"] = _settings.LastFmApiKey,
            ["sk"] = sessionKey,
            ["artist"] = track.Artist,
            ["track"] = track.Track
        };

        if (!string.IsNullOrEmpty(track.Album))
            parameters["album"] = track.Album;

        if (track.DurationSeconds.HasValue && track.DurationSeconds.Value > 0)
            parameters["duration"] = track.DurationSeconds.Value.ToString();

        parameters["api_sig"] = GenerateSignature(parameters, _settings.LastFmSharedSecret);

        var formContent = new FormUrlEncodedContent(
            parameters.Append(new KeyValuePair<string, string>("format", "json")));

        try
        {
            var client = _httpClientFactory.CreateClient("LastFm");
            var response = await client.PostAsync(ApiUrl, formContent, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogDebug("Updated Last.fm now playing for {User}: {Artist} - {Track}",
                    subsonicUsername, track.Artist, track.Track);
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Last.fm updateNowPlaying failed for {User}", subsonicUsername);
            return false;
        }
    }

    /// <summary>
    /// Generates the Last.fm API signature.
    /// Sort params alphabetically, concatenate key+value, append shared secret, MD5 hash.
    /// The "format" parameter is excluded from the signature per the API spec.
    /// </summary>
    internal static string GenerateSignature(SortedDictionary<string, string> parameters, string sharedSecret)
    {
        var sb = new StringBuilder();
        foreach (var kv in parameters)
        {
            if (kv.Key == "format") continue;
            sb.Append(kv.Key);
            sb.Append(kv.Value);
        }
        sb.Append(sharedSecret);

        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
