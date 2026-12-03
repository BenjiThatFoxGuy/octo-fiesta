using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public sealed class FlacoraCatalogTests
{
    private const string AlbumUrl = "https://downloads.khinsider.com/game-soundtracks/album/sonic-adventure";
    private const string TrackUrl = AlbumUrl + "/01-intro.mp3";
    private const string Cover = "https://vgmsite.com/soundtracks/sonic-adventure/cover.jpg";

    [Fact]
    public async Task CatalogAlbumsAppearOnlyInCombinedSearchAndOpenOnDemand()
    {
        var requests = new List<string>();
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 32 });
        var primary = new Mock<IMusicMetadataService>(MockBehavior.Strict);
        primary.Setup(x => x.SearchAllAsync("sonic", 2, 5, 2)).ReturnsAsync(new SearchResult());
        primary.Setup(x => x.SearchAlbumsAsync("sonic", 5)).ReturnsAsync(new List<Album>());
        var service = CreateService(primary.Object, cache, request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath.EndsWith("/search"))
                return Json(new { provider = "khinsider-catalog", page = new { title = "Results", items = new[] {
                    new { kind = "album", title = "Sonic Adventure", url = AlbumUrl },
                    new { kind = "track", title = "Not an album", url = TrackUrl }
                } } });
            Assert.Equal("/api/integration/catalog/lookup", request.RequestUri.AbsolutePath);
            Assert.Contains("provider=khinsider-catalog", request.RequestUri.Query);
            Assert.Contains(Uri.EscapeDataString(AlbumUrl), request.RequestUri.Query);
            return Json(new { provider = "khinsider-catalog", page = new { title = "Sonic Adventure", artwork = Cover,
                items = new[] { new { kind = "track", title = "Intro", detail = "1:23", url = TrackUrl } } } });
        });

        var result = await service.SearchAllAsync("sonic", 2, 5, 2);
        var hit = Assert.Single(result.Albums);
        Assert.Empty(result.Songs);
        Assert.Empty(result.Artists);
        Assert.Equal("khinsider", hit.ExternalProvider);
        Assert.Single(requests); // No tracklist scraping during search.
        Assert.Empty(await service.SearchAlbumsAsync("sonic", 5)); // Browse stays primary-only.
        Assert.Single(requests);

        var album = await service.GetAlbumAsync("khinsider", hit.ExternalId!);
        Assert.NotNull(album);
        var song = Assert.Single(album.Songs);
        Assert.Equal("Intro", song.Title);
        Assert.Equal("Sonic Adventure", song.Album);
        Assert.Equal(83, song.Duration);
        Assert.Equal(Cover, song.CoverArtUrl);
        Assert.Equal(hit.Id, song.AlbumId);
        Assert.Equal(TrackUrl, FlacoraCatalogMetadataService.DecodeTrackUrl(song.ExternalId!));
        Assert.Equal(2, requests.Count);
        Assert.Same(album, await service.GetAlbumAsync("khinsider", hit.ExternalId!));
        Assert.Same(song, await service.GetSongAsync("khinsider", song.ExternalId!));
        Assert.Equal(2, requests.Count); // Album and song lookups reuse the cached tracklist.
        primary.VerifyAll();
    }

    [Fact]
    public async Task MissingPluginLeavesPrimarySearchUsable()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 32 });
        var primary = new Mock<IMusicMetadataService>();
        var existing = new Album { Title = "Primary album" };
        primary.Setup(x => x.SearchAllAsync("sonic", 0, 5, 0)).ReturnsAsync(new SearchResult { Albums = [existing] });
        var service = CreateService(primary.Object, cache, _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"error\":\"catalog_provider_unavailable\"}")
        });
        Assert.Same(existing, Assert.Single((await service.SearchAllAsync("sonic", 0, 5, 0)).Albums));
    }

    [Fact]
    public async Task TrackIdentitySurvivesCacheEvictionButRejectsOtherHosts()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 32 });
        var lookups = 0;
        var service = CreateService(Mock.Of<IMusicMetadataService>(), cache, _ =>
        {
            lookups++;
            return Json(new { provider = "khinsider-catalog", page = new { title = "Sonic Adventure",
                items = new[] { new { kind = "track", title = "Intro", detail = "1:23", url = TrackUrl } } } });
        });
        var albumId = Encode(AlbumUrl);
        var trackId = Encode(TrackUrl);
        var song = await service.GetSongAsync("khinsider", trackId);
        Assert.NotNull(song);
        Assert.Equal(albumId, (await service.GetAlbumAsync("khinsider", albumId))!.ExternalId);
        Assert.Equal(1, lookups);
        Assert.Null(FlacoraCatalogMetadataService.DecodeTrackUrl(Encode("https://evil.example/game-soundtracks/album/test/a.mp3")));
        Assert.Null(FlacoraCatalogMetadataService.DecodeTrackUrl(Encode(AlbumUrl)));
        Assert.Null(await service.GetAlbumAsync("khinsider", "not-an-encoded-url"));
        Assert.Equal(1, lookups);
    }

    private static string Encode(string url) => Convert.ToBase64String(Encoding.UTF8.GetBytes(url))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static FlacoraCatalogMetadataService CreateService(IMusicMetadataService primary, IMemoryCache cache,
        Func<HttpRequestMessage, HttpResponseMessage> reply)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(FlacoraClient.ClientName)).Returns(new HttpClient(new Handler(reply)));
        var client = new FlacoraClient(factory.Object, Options.Create(new FlacoraSettings { Url = "http://flacora:8080" }),
            NullLogger<FlacoraClient>.Instance);
        return new FlacoraCatalogMetadataService(primary, client, cache);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(reply(request));
    }
}
