using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using IOFile = System.IO.File;

namespace octo_fiesta.Services.Scrobbling;

/// <summary>
/// Persists Last.fm session keys per Subsonic user to a JSON file.
/// Falls back to the environment-configured LastFmUserSessions string.
/// </summary>
public class LastFmSessionStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SubsonicSettings _settings;
    private readonly ILogger<LastFmSessionStore> _logger;
    private readonly ConcurrentDictionary<string, StoredSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public string Path { get; }

    public LastFmSessionStore(IOptions<SubsonicSettings> settings, ILogger<LastFmSessionStore> logger)
    {
        _settings = settings.Value;
        _logger = logger;
        Path = string.IsNullOrWhiteSpace(_settings.LastFmSessionStore)
            ? "./lastfm-sessions.json"
            : _settings.LastFmSessionStore;

        Load();
    }

    /// <summary>
    /// Gets the Last.fm session key for a Subsonic user.
    /// Checks the persisted file first, then falls back to env var config.
    /// </summary>
    public string? GetSessionKey(string subsonicUsername)
    {
        if (_sessions.TryGetValue(subsonicUsername, out var stored))
            return stored.SessionKey;

        // Fallback to env var-based config
        return _settings.GetLastFmSessionKey(subsonicUsername);
    }

    /// <summary>
    /// Gets the Last.fm username associated with a Subsonic user, if known.
    /// </summary>
    public string? GetLastFmUsername(string subsonicUsername)
    {
        return _sessions.TryGetValue(subsonicUsername, out var stored)
            ? stored.LastFmUsername
            : null;
    }

    /// <summary>
    /// Stores a session key for a Subsonic user and persists to disk.
    /// </summary>
    public async Task SaveSessionAsync(string subsonicUsername, string sessionKey, string lastFmUsername,
        CancellationToken cancellationToken = default)
    {
        _sessions[subsonicUsername] = new StoredSession
        {
            SessionKey = sessionKey,
            LastFmUsername = lastFmUsername,
            LinkedAt = DateTime.UtcNow
        };

        await PersistAsync(cancellationToken);
        _logger.LogInformation(
            "Saved Last.fm session for Subsonic user {SubsonicUser} (Last.fm: {LastFmUser})",
            subsonicUsername, lastFmUsername);
    }

    /// <summary>
    /// Removes a session for a Subsonic user.
    /// </summary>
    public async Task RemoveSessionAsync(string subsonicUsername, CancellationToken cancellationToken = default)
    {
        if (_sessions.TryRemove(subsonicUsername, out _))
        {
            await PersistAsync(cancellationToken);
            _logger.LogInformation("Removed Last.fm session for Subsonic user {SubsonicUser}", subsonicUsername);
        }
    }

    /// <summary>
    /// Whether any session key exists for the user (file or env var).
    /// </summary>
    public bool HasSession(string subsonicUsername)
    {
        return !string.IsNullOrEmpty(GetSessionKey(subsonicUsername));
    }

    private void Load()
    {
        if (!IOFile.Exists(Path))
            return;

        try
        {
            var json = IOFile.ReadAllText(Path);
            var data = JsonSerializer.Deserialize<Dictionary<string, StoredSession>>(json);
            if (data != null)
            {
                foreach (var kv in data)
                    _sessions[kv.Key] = kv.Value;

                _logger.LogInformation("Loaded {Count} Last.fm session(s) from {Path}", data.Count, Path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read Last.fm session store at {Path}", Path);
        }
    }

    private async Task PersistAsync(CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            var json = JsonSerializer.Serialize(
                new Dictionary<string, StoredSession>(_sessions),
                SerializerOptions);
            await IOFile.WriteAllTextAsync(Path, json, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private class StoredSession
    {
        public string SessionKey { get; set; } = string.Empty;
        public string LastFmUsername { get; set; } = string.Empty;
        public DateTime LinkedAt { get; set; }
    }
}
