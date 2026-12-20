using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Scrobbling;
using System.Net;

namespace octo_fiesta.Tests;

public class LastFmScrobbleServiceTests
{
    private readonly IOptions<SubsonicSettings> _settings;
    private readonly Mock<ILogger<LastFmScrobbleService>> _mockLogger;

    public LastFmScrobbleServiceTests()
    {
        _settings = Options.Create(new SubsonicSettings
        {
            Url = "http://localhost:4533",
            LastFmApiKey = "test_api_key",
            LastFmSharedSecret = "test_shared_secret",
            LastFmUserSessions = "benji:session_abc123,leon:session_def456"
        });
        _mockLogger = new Mock<ILogger<LastFmScrobbleService>>();
    }

    private (LastFmScrobbleService Service, Mock<HttpMessageHandler> Handler) CreateService(
        HttpResponseMessage? response = null)
    {
        var mockHandler = new Mock<HttpMessageHandler>();
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(response ?? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"scrobbles\":{\"@attr\":{\"accepted\":1}}}")
            });

        var httpClient = new HttpClient(mockHandler.Object);
        var mockFactory = new Mock<IHttpClientFactory>();
        mockFactory.Setup(x => x.CreateClient("LastFm")).Returns(httpClient);

        var service = new LastFmScrobbleService(_settings, mockFactory.Object, _mockLogger.Object);
        return (service, mockHandler);
    }

    [Fact]
    public void IsConfiguredForUser_WithValidConfig_ReturnsTrue()
    {
        var (service, _) = CreateService();
        Assert.True(service.IsConfiguredForUser("benji"));
        Assert.True(service.IsConfiguredForUser("leon"));
        Assert.True(service.IsConfiguredForUser("BENJI")); // case-insensitive
    }

    [Fact]
    public void IsConfiguredForUser_WithUnknownUser_ReturnsFalse()
    {
        var (service, _) = CreateService();
        Assert.False(service.IsConfiguredForUser("unknown"));
        Assert.False(service.IsConfiguredForUser(""));
    }

    [Fact]
    public void IsConfiguredForUser_WithNoApiKey_ReturnsFalse()
    {
        var noKeySettings = Options.Create(new SubsonicSettings
        {
            Url = "http://localhost:4533",
            LastFmApiKey = null,
            LastFmSharedSecret = "secret",
            LastFmUserSessions = "benji:session123"
        });
        var mockFactory = new Mock<IHttpClientFactory>();
        var service = new LastFmScrobbleService(noKeySettings, mockFactory.Object, _mockLogger.Object);
        Assert.False(service.IsConfiguredForUser("benji"));
    }

    [Fact]
    public async Task ScrobbleAsync_Success_ReturnsTrue()
    {
        var (service, handler) = CreateService();
        var track = new ScrobbleTrack("Daft Punk", "Around the World", "Homework", 428);

        var result = await service.ScrobbleAsync("benji", track, DateTimeOffset.UtcNow);

        Assert.True(result);
        handler.Protected().Verify(
            "SendAsync",
            Times.Once(),
            ItExpr.Is<HttpRequestMessage>(req =>
                req.Method == HttpMethod.Post &&
                req.RequestUri!.ToString() == "https://ws.audioscrobbler.com/2.0/"),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task ScrobbleAsync_ApiError_ReturnsFalse()
    {
        var errorResponse = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"error\":9,\"message\":\"Invalid session key\"}")
        };
        var (service, _) = CreateService(errorResponse);
        var track = new ScrobbleTrack("Daft Punk", "Around the World");

        var result = await service.ScrobbleAsync("benji", track, DateTimeOffset.UtcNow);

        Assert.False(result);
    }

    [Fact]
    public async Task ScrobbleAsync_NoSessionForUser_ReturnsFalse()
    {
        var (service, handler) = CreateService();
        var track = new ScrobbleTrack("Daft Punk", "Around the World");

        var result = await service.ScrobbleAsync("unknownuser", track, DateTimeOffset.UtcNow);

        Assert.False(result);
        // Should not make any HTTP call
        handler.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task ScrobbleAsync_IncludesRequiredParameters()
    {
        HttpRequestMessage? capturedRequest = null;
        var mockHandler = new Mock<HttpMessageHandler>();
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"scrobbles\":{\"@attr\":{\"accepted\":1}}}")
            });

        var httpClient = new HttpClient(mockHandler.Object);
        var mockFactory = new Mock<IHttpClientFactory>();
        mockFactory.Setup(x => x.CreateClient("LastFm")).Returns(httpClient);

        var service = new LastFmScrobbleService(_settings, mockFactory.Object, _mockLogger.Object);

        var track = new ScrobbleTrack("Daft Punk", "Around the World", "Homework", 428);
        var timestamp = DateTimeOffset.Parse("2026-12-20T12:00:00Z");

        await service.ScrobbleAsync("benji", track, timestamp);

        Assert.NotNull(capturedRequest);
        var body = await capturedRequest!.Content!.ReadAsStringAsync();

        Assert.Contains("method=track.scrobble", body);
        Assert.Contains("api_key=test_api_key", body);
        Assert.Contains("sk=session_abc123", body);
        Assert.Contains("artist%5B0%5D=Daft+Punk", body);
        Assert.Contains("track%5B0%5D=Around+the+World", body);
        Assert.Contains("album%5B0%5D=Homework", body);
        Assert.Contains("duration%5B0%5D=428", body);
        Assert.Contains("api_sig=", body);
        Assert.Contains("format=json", body);
    }

    [Fact]
    public void GenerateSignature_ProducesCorrectMd5()
    {
        // The Last.fm API signature is: sort params by key, concat key+value, append secret, MD5
        var parameters = new SortedDictionary<string, string>
        {
            ["api_key"] = "testkey",
            ["method"] = "track.scrobble",
            ["sk"] = "testsession",
            ["track[0]"] = "Test Track"
        };

        var sig = LastFmScrobbleService.GenerateSignature(parameters, "testsecret");

        // Verify it's a 32-char hex string (MD5)
        Assert.Equal(32, sig.Length);
        Assert.Matches("^[0-9a-f]{32}$", sig);
    }

    [Fact]
    public void GenerateSignature_ExcludesFormatParameter()
    {
        var params1 = new SortedDictionary<string, string>
        {
            ["api_key"] = "key",
            ["method"] = "track.scrobble"
        };

        var paramsWithFormat = new SortedDictionary<string, string>
        {
            ["api_key"] = "key",
            ["format"] = "json",
            ["method"] = "track.scrobble"
        };

        var sig1 = LastFmScrobbleService.GenerateSignature(params1, "secret");
        var sig2 = LastFmScrobbleService.GenerateSignature(paramsWithFormat, "secret");

        Assert.Equal(sig1, sig2);
    }

    [Fact]
    public void GenerateSignature_IsDeterministic()
    {
        var parameters = new SortedDictionary<string, string>
        {
            ["api_key"] = "key",
            ["method"] = "track.scrobble",
            ["sk"] = "session"
        };

        var sig1 = LastFmScrobbleService.GenerateSignature(parameters, "secret");
        var sig2 = LastFmScrobbleService.GenerateSignature(parameters, "secret");

        Assert.Equal(sig1, sig2);
    }
}
