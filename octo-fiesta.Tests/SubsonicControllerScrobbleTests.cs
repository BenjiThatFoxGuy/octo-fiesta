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
        // Clear static dedup cache between test runs
        SubsonicController.ClearScrobbleDedup();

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
    public async Task Scrobble_LocalSong_RelaysToNavidrome()
    {
        // Local song ID - relay to Navidrome, it handles its own scrobbling
        _mockLocalLibraryService
            .Setup(x => x.ParseSongId("local-song-55"))
            .Returns((false, (string?)null, (string?)null));

        var mockScrobbler = new Mock<IScrobbleService>();
        mockScrobbler.Setup(x => x.ServiceName).Returns("Last.fm");
        mockScrobbler.Setup(x => x.IsConfiguredForUser("benji")).Returns(true);

        HttpRequestMessage? capturedRequest = null;
        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "local-song-55" },
                { "u", "benji" },
                { "c", "nori" },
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
        await Task.Delay(100);

        // Assert - relayed to Navidrome, no external scrobble
        Assert.NotNull(capturedRequest);
        Assert.Contains("/rest/scrobble", capturedRequest!.RequestUri!.ToString());
        mockScrobbler.Verify(x => x.ScrobbleAsync(
            It.IsAny<string>(),
            It.IsAny<ScrobbleTrack>(),
            It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Scrobble_ExternalSong_NavidromeNotTracking_FiresLastFm()
    {
        // External song - Navidrome not tracking, we should scrobble to Last.fm
        _mockLocalLibraryService
            .Setup(x => x.ParseSongId("ext-deezer-song-42"))
            .Returns((true, "deezer", "42"));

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

        // getNowPlaying returns empty
        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "ext-deezer-song-42" },
                { "u", "benji" },
                { "c", "nori" },
                { "f", "json" }
            },
            proxyResponse: new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"subsonic-response\":{\"status\":\"ok\",\"nowPlaying\":{\"entry\":[]}}}")
            },
            scrobbleServices: new[] { mockScrobbler.Object });

        // Act
        await controller.Scrobble();
        await Task.Delay(300);

        // Assert - external scrobble fired
        mockScrobbler.Verify(x => x.ScrobbleAsync(
            "benji",
            It.Is<ScrobbleTrack>(t =>
                t.Artist == "Daft Punk" &&
                t.Track == "Around the World"),
            It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Scrobble_ExternalSong_NavidromeTracking_SkipsLastFm()
    {
        // External song but Navidrome IS tracking it for the same user/client/track
        _mockLocalLibraryService
            .Setup(x => x.ParseSongId("ext-deezer-song-42"))
            .Returns((true, "deezer", "42"));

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

        // getNowPlaying shows Navidrome tracking this exact track for this user+client
        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "ext-deezer-song-42" },
                { "u", "benji" },
                { "c", "nori" },
                { "f", "json" }
            },
            proxyResponse: new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"subsonic-response\":{\"status\":\"ok\",\"nowPlaying\":{\"entry\":[" +
                    "{\"username\":\"benji\",\"playerName\":\"nori\",\"title\":\"Around the World\"," +
                    "\"artist\":\"Daft Punk\",\"album\":\"Homework\",\"id\":\"local-999\"}" +
                    "]}}}")
            },
            scrobbleServices: new[] { mockScrobbler.Object });

        // Act
        await controller.Scrobble();
        await Task.Delay(100);

        // Assert - Navidrome is tracking it, no external scrobble
        mockScrobbler.Verify(x => x.ScrobbleAsync(
            It.IsAny<string>(),
            It.IsAny<ScrobbleTrack>(),
            It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Scrobble_ExternalSong_DifferentUserInNowPlaying_StillScrobbles()
    {
        // getNowPlaying shows a DIFFERENT user playing the same track
        _mockLocalLibraryService
            .Setup(x => x.ParseSongId("ext-deezer-song-42"))
            .Returns((true, "deezer", "42"));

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
                It.IsAny<string>(), It.IsAny<ScrobbleTrack>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Different user "leon" playing the same track
        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "ext-deezer-song-42" },
                { "u", "benji" },
                { "c", "nori" },
                { "f", "json" }
            },
            proxyResponse: new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"subsonic-response\":{\"status\":\"ok\",\"nowPlaying\":{\"entry\":[" +
                    "{\"username\":\"leon\",\"playerName\":\"nori\",\"title\":\"Around the World\"," +
                    "\"artist\":\"Daft Punk\"}" +
                    "]}}}")
            },
            scrobbleServices: new[] { mockScrobbler.Object });

        // Act
        await controller.Scrobble();
        await Task.Delay(300);

        // Assert - different user, so we still scrobble for benji
        mockScrobbler.Verify(x => x.ScrobbleAsync(
            "benji",
            It.IsAny<ScrobbleTrack>(),
            It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Scrobble_ExternalSong_NoLastFmConfig_SkipsScrobble()
    {
        // External song but no Last.fm configured for the user
        _mockLocalLibraryService
            .Setup(x => x.ParseSongId("ext-deezer-song-42"))
            .Returns((true, "deezer", "42"));

        _mockMetadataService
            .Setup(x => x.GetSongAsync("deezer", "42"))
            .ReturnsAsync(new Song
            {
                Artist = "Daft Punk",
                Title = "Around the World"
            });

        var mockScrobbler = new Mock<IScrobbleService>();
        mockScrobbler.Setup(x => x.ServiceName).Returns("Last.fm");
        mockScrobbler.Setup(x => x.IsConfiguredForUser("someuser")).Returns(false);

        var controller = CreateController(
            queryParams: new Dictionary<string, string>
            {
                { "id", "ext-deezer-song-42" },
                { "u", "someuser" },
                { "c", "nori" },
                { "f", "json" }
            },
            proxyResponse: new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"subsonic-response\":{\"status\":\"ok\",\"nowPlaying\":{\"entry\":[]}}}")
            },
            scrobbleServices: new[] { mockScrobbler.Object });

        // Act
        await controller.Scrobble();
        await Task.Delay(100);

        // Assert - no scrobble call
        mockScrobbler.Verify(x => x.ScrobbleAsync(
            It.IsAny<string>(),
            It.IsAny<ScrobbleTrack>(),
            It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }
}
