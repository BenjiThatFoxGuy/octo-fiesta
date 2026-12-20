using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.Scrobbling;

/// <summary>
/// Handles the Last.fm web authentication flow.
/// 1. User hits /api/lastfm/link with Subsonic auth
/// 2. Gets redirected to Last.fm to authorize
/// 3. Last.fm redirects back to /api/lastfm/callback/{state}?token=TOKEN
/// 4. We exchange the token for a session key and store it
/// </summary>
public class LastFmAuthService
{
    private const string LastFmAuthUrl = "https://www.last.fm/api/auth/";
    private const string LastFmApiUrl = "https://ws.audioscrobbler.com/2.0/";

    // Pending auth states: state nonce -> subsonic username. Expire after 10 minutes.
    private readonly ConcurrentDictionary<string, PendingAuth> _pendingAuths = new();

    private readonly SubsonicSettings _settings;
    private readonly LastFmSessionStore _sessionStore;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<LastFmAuthService> _logger;

    public LastFmAuthService(
        IOptions<SubsonicSettings> settings,
        LastFmSessionStore sessionStore,
        IHttpClientFactory httpClientFactory,
        ILogger<LastFmAuthService> logger)
    {
        _settings = settings.Value;
        _sessionStore = sessionStore;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrEmpty(_settings.LastFmApiKey)
        && !string.IsNullOrEmpty(_settings.LastFmSharedSecret);

    /// <summary>
    /// Starts the auth flow: creates a state nonce and returns the Last.fm auth URL.
    /// </summary>
    public string? StartAuth(string subsonicUsername, string callbackBaseUrl)
    {
        if (!IsConfigured) return null;

        CleanExpiredStates();

        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _pendingAuths[state] = new PendingAuth
        {
            SubsonicUsername = subsonicUsername,
            CreatedAt = DateTime.UtcNow
        };

        // Last.fm will redirect to: callbackBaseUrl/{state}?token=TOKEN
        var callbackUrl = $"{callbackBaseUrl.TrimEnd('/')}/{state}";
        var authUrl = $"{LastFmAuthUrl}?api_key={_settings.LastFmApiKey}&cb={Uri.EscapeDataString(callbackUrl)}";

        _logger.LogInformation(
            "Started Last.fm auth flow for Subsonic user {User}, state={State}",
            subsonicUsername, state);

        return authUrl;
    }

    /// <summary>
    /// Completes the auth flow: exchanges the token for a session key.
    /// Returns (success, lastFmUsername, error).
    /// </summary>
    public async Task<(bool Success, string? LastFmUsername, string? Error)> CompleteAuthAsync(
        string state, string token, CancellationToken cancellationToken = default)
    {
        if (!_pendingAuths.TryRemove(state, out var pending))
            return (false, null, "Invalid or expired auth state. Please start the link process again.");

        if (DateTime.UtcNow - pending.CreatedAt > TimeSpan.FromMinutes(10))
            return (false, null, "Auth link expired. Please start the link process again.");

        // Exchange the token for a session key via auth.getSession
        var parameters = new SortedDictionary<string, string>
        {
            ["method"] = "auth.getSession",
            ["api_key"] = _settings.LastFmApiKey!,
            ["token"] = token
        };
        parameters["api_sig"] = LastFmScrobbleService.GenerateSignature(parameters, _settings.LastFmSharedSecret!);

        try
        {
            var client = _httpClientFactory.CreateClient("LastFm");
            var query = string.Join("&", parameters
                .Append(new KeyValuePair<string, string>("format", "json"))
                .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
            var url = $"{LastFmApiUrl}?{query}";

            var response = await client.GetAsync(url, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            using var doc = JsonDocument.Parse(body);

            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                var errorMsg = doc.RootElement.TryGetProperty("message", out var msg)
                    ? msg.GetString() : "Unknown error";
                _logger.LogWarning(
                    "Last.fm auth.getSession failed for {User}: {Error}",
                    pending.SubsonicUsername, errorMsg);
                return (false, null, $"Last.fm error: {errorMsg}");
            }

            if (doc.RootElement.TryGetProperty("session", out var session))
            {
                var sessionKey = session.GetProperty("key").GetString()!;
                var lastFmUsername = session.GetProperty("name").GetString()!;

                await _sessionStore.SaveSessionAsync(
                    pending.SubsonicUsername, sessionKey, lastFmUsername, cancellationToken);

                _logger.LogInformation(
                    "Last.fm auth completed: {SubsonicUser} -> {LastFmUser}",
                    pending.SubsonicUsername, lastFmUsername);

                return (true, lastFmUsername, null);
            }

            return (false, null, "Unexpected response from Last.fm");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Last.fm auth.getSession request failed for {User}", pending.SubsonicUsername);
            return (false, null, $"Request failed: {ex.Message}");
        }
    }

    private void CleanExpiredStates()
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-10);
        foreach (var kv in _pendingAuths)
        {
            if (kv.Value.CreatedAt < cutoff)
                _pendingAuths.TryRemove(kv.Key, out _);
        }
    }

    private class PendingAuth
    {
        public string SubsonicUsername { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
    }
}
