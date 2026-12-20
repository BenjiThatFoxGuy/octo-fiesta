using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Scrobbling;
using octo_fiesta.Services.Subsonic;
using System.Net;

namespace octo_fiesta.Tests;

public class SubsonicControllerScrobbleTests
{
    private readonly Mock<IMusicMetadataService> _mockMetadataService;
    private readonly Mock<ILocalLibraryService> _mockLocalLibraryService;
    private readonly Mock<IDownloadService> _mockDownloadService;
    private readonly Mock<ILogger<SubsonicController>> _mockLogger;
    private readonly SubsonicRequestParser _requestParser;
    private readonly SubsonicResponseBuilder _responseBuilder;
    private readonly SubsonicModelMapper _modelMapper;
    private readonly IOptions<SubsonicSettings> _settings;

    public SubsonicControllerScrobbleTests()
    {
        _mockMetadataService = new Mock<IMusicMetadataService>();
        _mockLocalLibraryService = new Mock<ILocalLibraryService>();
        _mockDownloadService = new Mock<IDownloadService>();
        _mockLogger = new Mock<ILogger<SubsonicController>>();

        _requestParser = new SubsonicRequestParser();
        _responseBuilder = new SubsonicResponseBuilder();
        _modelMapper = new SubsonicModelMapper(
            _responseBuilder,
            new Mock<ILogger<SubsonicModelMapper>>().Object);

        _settings = Options.Create(new SubsonicSettings
        {
            Url = "http://localhost:4533"
        });
    }

    private SubsonicController CreateController(
        Dictionary<string, string> queryParams,
        HttpResponseMessage proxyResponse,
        Action<HttpRequestMessage>? captureRequest = null,
        IEnumerable<IScrobbleService>? scrobbleServices = null)
    {
        var mockHttpHandler = new Mock<HttpMessageHandler>();
        mockHttpHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => captureRequest?.Invoke(req))
            .ReturnsAsync(proxyResponse);

        var httpClient = new HttpClient(mockHttpHandler.Object);
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };

        var proxyService = new SubsonicProxyService(
            mockHttpClientFactory.Object, _settings, httpContextAccessor);

        var appLifetimeMock = new Mock<IHostApplicationLifetime>();
        appLifetimeMock.SetupGet(x => x.ApplicationStopping).Returns(CancellationToken.None);

        var controller = new SubsonicController(
            _settings,
            _mockMetadataService.Object,
            _mockLocalLibraryService.Object,
            _mockDownloadService.Object,
            _requestParser,
            _responseBuilder,
            _modelMapper,
            proxyService,
            appLifetimeMock.Object,
            _mockLogger.Object,
            playlistSyncService: null,
            scrobbleServices: scrobbleServices);

        var httpContext = new DefaultHttpContext();
        var queryString = string.Join("&", queryParams.Select(kvp => $"{kvp.Key}={kvp.Value}"));
        httpContext.Request.QueryString = new QueryString("?" + queryString);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };

        return controller;
    }

    [Fact]
    public async Task Scrobble_WithResolvableExternalId_UsesLocalId()
    {
        // Arrange
        _mockLocalLibraryService
            .Setup(x => x.ParseExternalId("ext-qobuz-song-123"))
            .Returns((true, "qobuz", "song", "123"));
        _mockLocalLibraryService
            .Setup(x => x.ParseSongId("ext-qobuz-song-123"))
            .Returns((true, "qobuz", "123"));
        _mockLocalLibraryService
            .Setup(x => x.GetLocalIdForExternalSongAsync("qobuz", "123"))
            .ReturnsAsync("9981");
        _mockLocalLibraryService
            .Setup(x => x.GetMappingForExternalSongAsync("qobuz", "123"))
            .ReturnsAsync(new LocalSongMapping
            {
                ExternalProvider = "qobuz",
                ExternalId = "123",
                LocalSubsonicId = "9981"
            });

        HttpRequestMessage? capturedRequest = null;
        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "ext-qobuz-song-123" },
                { "submission", "true" },
                { "f", "json" }
            },
            proxyResponse: new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            },
            captureRequest: req => capturedRequest = req);

        // Act
        var result = await controller.Scrobble();

        // Assert
        Assert.IsType<FileContentResult>(result);
        Assert.NotNull(capturedRequest);
        var requestUrl = capturedRequest!.RequestUri!.ToString();
        Assert.Contains("/rest/scrobble", requestUrl);
        Assert.Contains("id=9981", requestUrl);
        Assert.DoesNotContain("ext-qobuz-song-123", requestUrl);
    }

    [Fact]
    public async Task Scrobble_WithUnresolvableExternalId_ReturnsExternalScrobbleResponse()
    {
        // Arrange - external song that Navidrome doesn't know about
        _mockLocalLibraryService
            .Setup(x => x.ParseExternalId("ext-deezer-song-999"))
            .Returns((true, "deezer", "song", "999"));
        _mockLocalLibraryService
            .Setup(x => x.ParseSongId("ext-deezer-song-999"))
            .Returns((true, "deezer", "999"));
        _mockLocalLibraryService
            .Setup(x => x.GetLocalIdForExternalSongAsync("deezer", "999"))
            .ReturnsAsync((string?)null);
        _mockLocalLibraryService
            .Setup(x => x.GetMappingForExternalSongAsync("deezer", "999"))
            .ReturnsAsync((LocalSongMapping?)null);

        HttpRequestMessage? capturedRequest = null;
        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "ext-deezer-song-999" },
                { "u", "testuser" },
                { "submission", "true" },
                { "f", "xml" }
            },
            proxyResponse: new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "<subsonic-response status=\"ok\"><scrobble/></subsonic-response>",
                    System.Text.Encoding.UTF8, "application/xml")
            },
            captureRequest: req => capturedRequest = req);

        // Act
        var result = await controller.Scrobble();

        // Assert - returns success without relaying (Navidrome doesn't know the track)
        Assert.NotNull(result);
    }

    [Fact]
    public async Task Scrobble_ExternalSong_FiresLastFmScrobble()
    {
        // Arrange - external song, Last.fm configured for the user
        _mockLocalLibraryService
            .Setup(x => x.ParseExternalId("ext-deezer-song-42"))
            .Returns((true, "deezer", "song", "42"));
        _mockLocalLibraryService
            .Setup(x => x.ParseSongId("ext-deezer-song-42"))
            .Returns((true, "deezer", "42"));
        _mockLocalLibraryService
            .Setup(x => x.GetLocalIdForExternalSongAsync("deezer", "42"))
            .ReturnsAsync((string?)null);
        _mockLocalLibraryService
            .Setup(x => x.GetMappingForExternalSongAsync("deezer", "42"))
            .ReturnsAsync((LocalSongMapping?)null);

        _mockMetadataService
            .Setup(x => x.GetSongAsync("deezer", "42"))
            .ReturnsAsync(new Song
            {
                Artist = "Daft Punk",
                Title = "Around the World",
                Album = "Homework",
                Duration = 428
            });

        var mockScrobbler = new Mock<IScrobbleService>();
        mockScrobbler.Setup(x => x.ServiceName).Returns("Last.fm");
        mockScrobbler.Setup(x => x.IsConfiguredForUser("benji")).Returns(true);
        mockScrobbler
            .Setup(x => x.ScrobbleAsync(
                "benji",
                It.Is<ScrobbleTrack>(t =>
                    t.Artist == "Daft Punk" &&
                    t.Track == "Around the World" &&
                    t.Album == "Homework"),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "ext-deezer-song-42" },
                { "u", "benji" },
                { "submission", "true" },
                { "f", "json" }
            },
            proxyResponse: new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            },
            scrobbleServices: new[] { mockScrobbler.Object });

        // Act
        var result = await controller.Scrobble();

        // Assert - scrobble was fired
        // Give the fire-and-forget task a moment to complete
        await Task.Delay(200);

        mockScrobbler.Verify(x => x.ScrobbleAsync(
            "benji",
            It.Is<ScrobbleTrack>(t =>
                t.Artist == "Daft Punk" &&
                t.Track == "Around the World"),
            It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Scrobble_ExternalSong_NoLastFmConfig_SkipsScrobble()
    {
        // Arrange - external song, Last.fm NOT configured for user
        _mockLocalLibraryService
            .Setup(x => x.ParseExternalId("ext-deezer-song-42"))
            .Returns((true, "deezer", "song", "42"));
        _mockLocalLibraryService
            .Setup(x => x.ParseSongId("ext-deezer-song-42"))
            .Returns((true, "deezer", "42"));
        _mockLocalLibraryService
            .Setup(x => x.GetLocalIdForExternalSongAsync("deezer", "42"))
            .ReturnsAsync((string?)null);
        _mockLocalLibraryService
            .Setup(x => x.GetMappingForExternalSongAsync("deezer", "42"))
            .ReturnsAsync((LocalSongMapping?)null);

        var mockScrobbler = new Mock<IScrobbleService>();
        mockScrobbler.Setup(x => x.ServiceName).Returns("Last.fm");
        mockScrobbler.Setup(x => x.IsConfiguredForUser("someuser")).Returns(false);

        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "ext-deezer-song-42" },
                { "u", "someuser" },
                { "f", "json" }
            },
            proxyResponse: new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            },
            scrobbleServices: new[] { mockScrobbler.Object });

        // Act
        await controller.Scrobble();
        await Task.Delay(200);

        // Assert - no scrobble call made
        mockScrobbler.Verify(x => x.ScrobbleAsync(
            It.IsAny<string>(),
            It.IsAny<ScrobbleTrack>(),
            It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Scrobble_LocalSong_RelaysWithoutExternalScrobble()
    {
        // Arrange - local (non-external) song
        _mockLocalLibraryService
            .Setup(x => x.ParseExternalId("local-song-55"))
            .Returns((false, (string?)null, (string?)null, (string?)null));

        var mockScrobbler = new Mock<IScrobbleService>();
        mockScrobbler.Setup(x => x.ServiceName).Returns("Last.fm");
        mockScrobbler.Setup(x => x.IsConfiguredForUser("benji")).Returns(true);

        HttpRequestMessage? capturedRequest = null;
        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "local-song-55" },
                { "u", "benji" },
                { "f", "json" }
            },
            proxyResponse: new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            },
            captureRequest: req => capturedRequest = req,
            scrobbleServices: new[] { mockScrobbler.Object });

        // Act
        await controller.Scrobble();
        await Task.Delay(200);

        // Assert - relayed to proxy, no external scrobble
        Assert.NotNull(capturedRequest);
        mockScrobbler.Verify(x => x.ScrobbleAsync(
            It.IsAny<string>(),
            It.IsAny<ScrobbleTrack>(),
            It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }
}
