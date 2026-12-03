using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public sealed class SubsonicCatalogFlowTests
{
    [Fact]
    public void CatalogRegistrationWrapsOnlyTheConfiguredPrimaryService()
    {
        var primary = Mock.Of<IMusicMetadataService>();
        var services = new ServiceCollection();
        services.AddSingleton(primary);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Flacora:Url"] = "http://flacora:8080" }).Build();
        services.AddMemoryCache();
        services.AddLogging();
        services.AddHttpClient(FlacoraClient.ClientName);
        services.Configure<FlacoraSettings>(config.GetSection("Flacora"));
        services.AddSingleton<FlacoraClient>();
        FlacoraCatalogRegistration.AddCatalog(services, config);
        using var provider = services.BuildServiceProvider();

        // Single injection gets the catalog wrapper
        Assert.IsType<FlacoraCatalogMetadataService>(provider.GetRequiredService<IMusicMetadataService>());

        // But primary is still in the enumerable for playlist sync discovery
        var allServices = provider.GetServices<IMusicMetadataService>().ToList();
        Assert.Contains(allServices, s => s == primary);
        Assert.Contains(allServices, s => s is FlacoraCatalogMetadataService);
        Assert.Equal(2, allServices.Count);

        var disabled = new ServiceCollection();
        disabled.AddSingleton(primary);
        FlacoraCatalogRegistration.AddCatalog(disabled, new ConfigurationBuilder().Build());
        using var disabledProvider = disabled.BuildServiceProvider();
        Assert.Same(primary, disabledProvider.GetRequiredService<IMusicMetadataService>());
    }

    [Theory]
    [InlineData("json")]
    [InlineData("xml")]
    public async Task Search2KeepsLocalAlbumsAndReturnsPlayableExternalDirectory(string format)
    {
        var album = new Album { Id = "ext-khinsider-album-abc", Title = "Sonic Adventure", ExternalProvider = "khinsider", ExternalId = "abc" };
        album.Songs.Add(new Song { Title = "Intro", ExternalProvider = "khinsider", ExternalId = "track", AlbumId = album.Id });
        var metadata = new Mock<IMusicMetadataService>();
        metadata.Setup(x => x.SearchAllAsync("sonic", 0, 5, 0)).ReturnsAsync(new SearchResult { Albums = [album] });
        metadata.Setup(x => x.GetAlbumAsync("khinsider", "abc")).ReturnsAsync(album);
        var library = new Mock<ILocalLibraryService>();
        library.Setup(x => x.GetMappingsSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, LocalSongMapping>());
        var requestedPaths = new List<string>();
        var controller = CreateController(metadata.Object, library.Object, req =>
        {
            requestedPaths.Add(req.RequestUri!.AbsolutePath);
            Assert.Equal("/rest/search2", req.RequestUri.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(format == "json"
                ? "{\"subsonic-response\":{\"status\":\"ok\",\"searchResult2\":{\"album\":[{\"id\":\"local\",\"title\":\"Local album\",\"isDir\":true}]}}}"
                : "<subsonic-response xmlns=\"http://subsonic.org/restapi\" status=\"ok\"><searchResult2><album id=\"local\" title=\"Local album\" isDir=\"true\" /></searchResult2></subsonic-response>",
                Encoding.UTF8, format == "json" ? "application/json" : "application/xml") };
        });
        controller.HttpContext.Request.QueryString = new QueryString($"?query=sonic&songCount=0&albumCount=5&artistCount=0&f={format}");
        var result = await controller.Search2();
        if (format == "json")
        {
            var json = JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value);
            using var doc = JsonDocument.Parse(json);
            var albums = doc.RootElement.GetProperty("subsonic-response").GetProperty("searchResult2").GetProperty("album");
            Assert.Equal(2, albums.GetArrayLength());
            Assert.Equal("local", albums[0].GetProperty("id").GetString());
            Assert.True(albums[1].GetProperty("isDir").GetBoolean());
            Assert.Equal(album.Title, albums[1].GetProperty("title").GetString());
        }
        else
        {
            var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
            var albums = doc.Descendants().Where(x => x.Name.LocalName == "album").ToList();
            Assert.Equal(2, albums.Count);
            Assert.Equal("true", albums[1].Attribute("isDir")?.Value);
            Assert.Equal(album.Title, albums[1].Attribute("title")?.Value);
        }
        controller.HttpContext.Request.QueryString = new QueryString($"?id={album.Id}&f={format}");
        var opened = await controller.GetMusicDirectory();
        var body = format == "json" ? JsonSerializer.Serialize(Assert.IsType<JsonResult>(opened).Value)
            : Assert.IsType<ContentResult>(opened).Content!;
        Assert.Contains("directory", body);
        Assert.Contains("child", body);
        Assert.Contains("ext-khinsider-song-track", body);
        Assert.Single(requestedPaths); // Never send synthetic IDs to Navidrome.
    }

    [Fact]
    public async Task CatalogTrackStreamsTheExactFlacoraResultWithoutProviderFallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "octo-catalog-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "intro.mp3");
            byte[] bytes = [0x49, 0x44, 0x33, 0x01, 0x02];
            await File.WriteAllBytesAsync(path, bytes);
            const string url = "https://downloads.khinsider.com/game-soundtracks/album/sonic/01%20intro.mp3";
            var id = Convert.ToBase64String(Encoding.UTF8.GetBytes(url)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var library = new Mock<ILocalLibraryService>();
            library.Setup(x => x.ParseSongId("ext-khinsider-song-" + id)).Returns((true, "khinsider", id));
            var services = new ServiceCollection();
            services.AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions { SizeLimit = 32 }));
            services.AddSingleton<IOptions<FlacoraSettings>>(Options.Create(new FlacoraSettings { Url = "http://flacora:8080", MusicVolume = root }));
            services.AddSingleton<Microsoft.Extensions.Logging.ILogger<FlacoraClient>>(NullLogger<FlacoraClient>.Instance);
            var factory = new Mock<IHttpClientFactory>();
            var ensures = 0;
            factory.Setup(x => x.CreateClient(FlacoraClient.ClientName)).Returns(new HttpClient(new Handler(req =>
            {
                Assert.Equal("/api/integration/downloads/ensure", req.RequestUri!.AbsolutePath);
                var payload = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Equal(url, JsonDocument.Parse(payload).RootElement.GetProperty("url").GetString());
                ensures++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { id = 1, status = "done", file = path }), Encoding.UTF8, "application/json") };
            })));
            services.AddSingleton(factory.Object);
            services.AddSingleton<FlacoraClient>();
            using var provider = services.BuildServiceProvider();
            var controller = CreateController(Mock.Of<IMusicMetadataService>(), library.Object, _ => throw new Exception("Unexpected upstream request"));
            controller.HttpContext.RequestServices = provider;
            controller.HttpContext.Request.QueryString = new QueryString("?id=ext-khinsider-song-" + id);
            var stream = Assert.IsType<FileStreamResult>(await controller.Stream());
            Assert.True(stream.EnableRangeProcessing);
            using var output = new MemoryStream();
            await stream.FileStream.CopyToAsync(output);
            await stream.FileStream.DisposeAsync();
            Assert.Equal(bytes, output.ToArray());
            var replay = Assert.IsType<FileStreamResult>(await controller.Stream());
            await replay.FileStream.DisposeAsync();
            Assert.Equal(1, ensures);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static SubsonicController CreateController(IMusicMetadataService metadata, ILocalLibraryService library,
        Func<HttpRequestMessage, HttpResponseMessage> reply)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient(new Handler(reply)));
        var settings = Options.Create(new SubsonicSettings { Url = "http://navidrome:4533" });
        var context = new DefaultHttpContext();
        var responses = new SubsonicResponseBuilder();
        return new SubsonicController(settings, metadata, library, new Mock<IDownloadService>(MockBehavior.Strict).Object,
            new SubsonicRequestParser(), responses, new SubsonicModelMapper(responses, NullLogger<SubsonicModelMapper>.Instance),
            new SubsonicProxyService(factory.Object, settings, new HttpContextAccessor { HttpContext = context }),
            Mock.Of<IHostApplicationLifetime>(), NullLogger<SubsonicController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = context } };
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(reply(request));
    }
}
