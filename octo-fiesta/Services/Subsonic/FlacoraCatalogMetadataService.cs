using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services.Subsonic;

/// <summary>
/// Adds optional KHInsider albums to combined search, never to browse helpers.
/// URL-backed IDs allow saved queues to survive process and cache restarts.
/// </summary>
public sealed class FlacoraCatalogMetadataService(
    IMusicMetadataService primary, FlacoraClient client, IMemoryCache cache) : IMusicMetadataService
{
    public const string Provider = "khinsider";
    private const string CatalogProvider = "khinsider-catalog";
    private const string AlbumPrefix = "/game-soundtracks/album/";
    private readonly record struct AlbumKey(string Id);
    private readonly record struct SearchKey(string Query);

    public async Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20)
    {
        var main = primary.SearchAllAsync(query, songLimit, albumLimit, artistLimit);
        var catalog = albumLimit > 0 && !string.IsNullOrWhiteSpace(query)
            ? SearchCatalogAsync(query) : Task.FromResult(new List<Album>());
        await Task.WhenAll(main, catalog);
        var result = await main;
        
        // Reserve some album slots for catalog results so they don't get pushed out
        // by primary providers (Deezer, etc.) that fill the entire albumLimit.
        var catalogAlbums = (await catalog).Take(Math.Clamp(albumLimit, 0, 250)).ToList();
        var maxPrimaryAlbums = Math.Max(0, albumLimit - Math.Min(catalogAlbums.Count, Math.Max(1, albumLimit / 4)));
        var primaryAlbums = result.Albums.Take(maxPrimaryAlbums).ToList();
        
        // Do not mutate a primary provider's cached search response.
        return new SearchResult
        {
            Songs = result.Songs,
            Artists = result.Artists,
            Albums = primaryAlbums.Concat(catalogAlbums).ToList()
        };
    }

    private async Task<List<Album>> SearchCatalogAsync(string query)
    {
        var key = new SearchKey(query);
        if (cache.TryGetValue<List<Album>>(key, out var cached) && cached != null) return cached;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var response = await client.SearchCatalogAsync(query, CatalogProvider, timeout.Token);
        var albums = response?.Provider == CatalogProvider && response.Page?.Items != null
            ? response.Page.Items.Where(i => i.Kind == "album" && ValidUrl(i.Url, track: false))
                .DistinctBy(i => i.Url).Select(i => new Album
                {
                    Id = AlbumId(Encode(i.Url)), ExternalId = Encode(i.Url), ExternalProvider = Provider,
                    Title = i.Title, CoverArtUrl = i.Artwork, CoverArtUrlLarge = i.Artwork
                }).ToList()
            : new List<Album>();
        cache.Set(key, albums, Entry(response == null ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(5)));
        return albums;
    }

    public async Task<Album?> GetAlbumAsync(string externalProvider, string externalId)
    {
        if (externalProvider != Provider) return await primary.GetAlbumAsync(externalProvider, externalId);
        var url = Decode(externalId, track: false);
        if (url == null) return null;
        var key = new AlbumKey(externalId);
        if (cache.TryGetValue<Album>(key, out var cached)) return cached;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var response = await client.LookupCatalogAsync(url, CatalogProvider, timeout.Token);
        if (response?.Provider != CatalogProvider || response.Page?.Items == null) return null;
        var page = response.Page;
        var album = new Album
        {
            Id = AlbumId(externalId), ExternalId = externalId, ExternalProvider = Provider,
            Title = page.Title, CoverArtUrl = page.Artwork, CoverArtUrlLarge = page.Artwork
        };
        album.Songs = page.Items.Where(i => i.Kind == "track" && ValidUrl(i.Url, track: true)
                && i.Url[..i.Url.LastIndexOf('/')] == url).DistinctBy(i => i.Url)
            .Select((i, index) => new Song
            {
                ExternalProvider = Provider, ExternalId = Encode(i.Url), Title = i.Title,
                Album = album.Title, AlbumId = album.Id, Track = index + 1,
                CoverArtUrl = i.Artwork ?? page.Artwork, CoverArtUrlLarge = i.Artwork ?? page.Artwork,
                Duration = ParseDuration(i.Detail)
            }).ToList();
        album.SongCount = album.Songs.Count;
        cache.Set(key, album, Entry(TimeSpan.FromMinutes(30)));
        return album;
    }

    public async Task<Song?> GetSongAsync(string externalProvider, string externalId)
    {
        if (externalProvider != Provider) return await primary.GetSongAsync(externalProvider, externalId);
        var url = DecodeTrackUrl(externalId);
        if (url == null) return null;
        var albumUrl = url[..url.LastIndexOf('/')];
        var album = await GetAlbumAsync(Provider, Encode(albumUrl));
        return album?.Songs.FirstOrDefault(s => s.ExternalId == externalId);
    }

    public async Task<string?> GetAlbumCoverUrlAsync(string externalProvider, string externalId)
    {
        if (externalProvider != Provider) return await primary.GetAlbumCoverUrlAsync(externalProvider, externalId);
        return (await GetAlbumAsync(externalProvider, externalId))?.CoverArtUrl;
    }

    public static string? DecodeTrackUrl(string externalId) => Decode(externalId, track: true);
    private static string AlbumId(string externalId) => $"ext-{Provider}-album-{externalId}";
    private static string Encode(string url) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(url));
    private static string? Decode(string id, bool track)
    {
        try
        {
            if (id.Length > 8192) return null;
            var url = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(id));
            return ValidUrl(url, track) ? url : null;
        }
        catch (FormatException) { return null; }
    }

    private static bool ValidUrl(string url, bool track)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.Host != "downloads.khinsider.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || !uri.AbsolutePath.StartsWith(AlbumPrefix, StringComparison.Ordinal)
            || !string.Equals(uri.AbsoluteUri, url, StringComparison.Ordinal)) return false;
        var parts = uri.AbsolutePath[AlbumPrefix.Length..].Split('/');
        return parts.Length == (track ? 2 : 1) && parts.All(p => p.Length > 0 && p is not ("." or ".."));
    }

    private static int? ParseDuration(string detail) => TimeSpan.TryParseExact(detail,
        [@"m\:ss", @"mm\:ss", @"h\:mm\:ss"], CultureInfo.InvariantCulture, out var duration)
        ? (int)duration.TotalSeconds : null;
    private static MemoryCacheEntryOptions Entry(TimeSpan expiration) => new() { Size = 1, AbsoluteExpirationRelativeToNow = expiration };

    // Listing endpoints use these individual search methods. Keep them primary-only.
    public Task<List<Song>> SearchSongsAsync(string query, int limit = 20) => primary.SearchSongsAsync(query, limit);
    public Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20) => primary.SearchAlbumsAsync(query, limit);
    public Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20) => primary.SearchArtistsAsync(query, limit);
    public Task<Artist?> GetArtistAsync(string provider, string id) => primary.GetArtistAsync(provider, id);
    public Task<List<Album>> GetArtistAlbumsAsync(string provider, string id) => primary.GetArtistAlbumsAsync(provider, id);
    public Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20) => primary.SearchPlaylistsAsync(query, limit);
    public Task<ExternalPlaylist?> GetPlaylistAsync(string provider, string id) => primary.GetPlaylistAsync(provider, id);
    public Task<List<Song>> GetPlaylistTracksAsync(string provider, string id) => primary.GetPlaylistTracksAsync(provider, id);
    public Task<Album?> GetAlbumByBarcodeAsync(string barcode) => primary.GetAlbumByBarcodeAsync(barcode);
}
