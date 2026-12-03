using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.Subsonic;

/// <summary>
/// Talks to Flacora's integration API over the Docker network to discover
/// catalog tracks and ensure downloads land in the shared music volume.
/// </summary>
public sealed class FlacoraClient
{
    public const string ClientName = "flacora-integration";

    private readonly HttpClient _client;
    private readonly ILogger<FlacoraClient> _logger;
    private readonly string _baseUrl;

    public FlacoraClient(IHttpClientFactory clients, IOptions<FlacoraSettings> settings, ILogger<FlacoraClient> logger)
    {
        _client = clients.CreateClient(ClientName);
        _logger = logger;
        _baseUrl = (settings.Value.Url ?? "http://flacora:8080").TrimEnd('/');
    }

    /// <summary>
    /// Ask Flacora to ensure a track URL is downloaded (idempotent - reuses an
    /// existing job when the same URL was already requested). Returns the job
    /// snapshot; poll <see cref="GetJobAsync"/> for completion.
    /// </summary>
    public async Task<FlacoraJob?> EnsureDownloadAsync(string trackUrl, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { url = trackUrl });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        try
        {
            using var response = await _client.PostAsync($"{_baseUrl}/api/integration/downloads/ensure", content, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Flacora ensure-download {Url} returned {Status}", trackUrl, response.StatusCode);
                return null;
            }
            return await JsonSerializer.DeserializeAsync<FlacoraJob>(
                await response.Content.ReadAsStreamAsync(ct), _jsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Flacora ensure-download failed for {Url}", trackUrl);
            return null;
        }
    }

    public async Task<FlacoraCatalogResult?> SearchCatalogAsync(
        string query, string provider, CancellationToken ct = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query, provider }),
            System.Text.Encoding.UTF8, "application/json");
        try
        {
            using var response = await _client.PostAsync($"{_baseUrl}/api/integration/catalog/search", content, ct);
            if (!response.IsSuccessStatusCode) return null;
            return await JsonSerializer.DeserializeAsync<FlacoraCatalogResult>(
                await response.Content.ReadAsStreamAsync(ct), _jsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogDebug(ex, "Flacora catalog search unavailable for {Provider}", provider);
            return null;
        }
    }

    public async Task<FlacoraCatalogResult?> LookupCatalogAsync(
        string url, string provider, CancellationToken ct = default)
    {
        try
        {
            using var response = await _client.GetAsync(
                $"{_baseUrl}/api/integration/catalog/lookup?url={Uri.EscapeDataString(url)}&provider={Uri.EscapeDataString(provider)}", ct);
            if (!response.IsSuccessStatusCode) return null;
            return await JsonSerializer.DeserializeAsync<FlacoraCatalogResult>(
                await response.Content.ReadAsStreamAsync(ct), _jsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogDebug(ex, "Flacora catalog lookup unavailable for {Provider}", provider);
            return null;
        }
    }

    /// <summary>Poll a running Flacora job by its numeric id.</summary>
    public async Task<FlacoraJob?> GetJobAsync(ulong jobId, CancellationToken ct = default)
    {
        try
        {
            using var response = await _client.GetAsync($"{_baseUrl}/api/integration/jobs/{jobId}", ct);
            if (!response.IsSuccessStatusCode) return null;
            return await JsonSerializer.DeserializeAsync<FlacoraJob>(
                await response.Content.ReadAsStreamAsync(ct), _jsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Flacora job poll failed for {JobId}", jobId);
            return null;
        }
    }

    /// <summary>
    /// Ensure a download, then poll until the file is ready or the timeout elapses.
    /// Returns the completed job with its absolute container path, or null if the
    /// download could not be started. A non-ready job may be returned on timeout.
    /// </summary>
    public async Task<FlacoraJob?> EnsureAndWaitAsync(string trackUrl, TimeSpan timeout, CancellationToken ct = default)
    {
        var job = await EnsureDownloadAsync(trackUrl, ct);
        if (job == null) return null;

        var deadline = DateTimeOffset.UtcNow + timeout;
        while (job.Status is "queued" or "running" or "choosing")
        {
            if (DateTimeOffset.UtcNow >= deadline) return job;
            await Task.Delay(TimeSpan.FromMilliseconds(800), ct);
            var refreshed = await GetJobAsync(job.Id, ct);
            if (refreshed != null) job = refreshed;
        }
        return job;
    }

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed class FlacoraJob
{
    [JsonPropertyName("id")]
    public ulong Id { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    /// <summary>Absolute container path to the completed file, or null until it is available.</summary>
    [JsonPropertyName("file")]
    public string? File { get; set; }

    public bool IsReady => Status == "done" && File != null;
}

/// <summary>Settings for the Flacora integration endpoint (injected from config section "Flacora").</summary>
public sealed class FlacoraSettings
{
    /// <summary>Base URL of the Flacora HTTP server, e.g. "http://flacora:8080".</summary>
    public string? Url { get; set; }

    /// <summary>Absolute path to the shared music volume where Flacora writes completed files.</summary>
    public string? MusicVolume { get; set; }
}
