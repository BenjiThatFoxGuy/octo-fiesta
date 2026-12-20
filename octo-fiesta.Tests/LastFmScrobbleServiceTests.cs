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
    private readonly LastFmSessionStore _sessionStore;

    public LastFmScrobbleServiceTests()
    {
        _settings = Options.Create(new SubsonicSettings
        {
            Url = "http://localhost:4533",
            LastFmApiKey = "test_api_key",
            LastFmSharedSecret = "test_shared_secret",
            LastFmUserSessions = "benji:session_abc123,leon:session_def456",
            // Use a non-existent path so it falls back to env var config
            LastFmSessionStore = Path.Combine(Path.GetTempPath(), $"lastfm-test-{Guid.NewGuid()}.json")
        });
        _mockLogger = new Mock<ILogger<LastFmScrobbleService>>();
        _sessionStore = new LastFmSessionStore(
            _settings,
            new Mock<ILogger<LastFmSessionStore>>().Object);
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

        var service = new LastFmScrobbleService(_settings, _sessionStore, mockFactory.Object, _mockLogger.Object);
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
            LastFmUserSessions = "benji:session123",
            LastFmSessionStore = Path.Combine(Path.GetTempPath(), $"lastfm-test-{Guid.NewGuid()}.json")
        });
        var noKeyStore = new LastFmSessionStore(
            noKeySettings,
            new Mock<ILogger<LastFmSessionStore>>().Object);
        var mockFactory = new Mock<IHttpClientFactory>();
        var service = new LastFmScrobbleService(noKeySettings, noKeyStore, mockFactory.Object, _mockLogger.Object);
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

        var service = new LastFmScrobbleService(_settings, _sessionStore, mockFactory.Object, _mockLogger.Object);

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
        var parameters = new SortedDictionary<string, string>
        {
            ["api_key"] = "testkey",
            ["method"] = "track.scrobble",
            ["sk"] = "testsession",
            ["track[0]"] = "Test Track"
        };

        var sig = LastFmScrobbleService.GenerateSignature(parameters, "testsecret");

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

    [Fact]
    public async Task SessionStore_PersistsAndReloads()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"lastfm-test-persist-{Guid.NewGuid()}.json");
        try
        {
            var storeSettings = Options.Create(new SubsonicSettings
            {
                Url = "http://localhost:4533",
                LastFmSessionStore = tempPath
            });
            var storeLogger = new Mock<ILogger<LastFmSessionStore>>().Object;

            // Save a session
            var store1 = new LastFmSessionStore(storeSettings, storeLogger);
            await store1.SaveSessionAsync("testuser", "sk_12345", "lastfm_user");

            Assert.Equal("sk_12345", store1.GetSessionKey("testuser"));
            Assert.Equal("lastfm_user", store1.GetLastFmUsername("testuser"));

            // Reload from disk
            var store2 = new LastFmSessionStore(storeSettings, storeLogger);
            Assert.Equal("sk_12345", store2.GetSessionKey("testuser"));
            Assert.Equal("lastfm_user", store2.GetLastFmUsername("testuser"));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SessionStore_FallsBackToEnvVar()
    {
        // Session store with no file but env var config
        var envSettings = Options.Create(new SubsonicSettings
        {
            Url = "http://localhost:4533",
            LastFmUserSessions = "envuser:env_session_key",
            LastFmSessionStore = Path.Combine(Path.GetTempPath(), $"lastfm-test-{Guid.NewGuid()}.json")
        });
        var store = new LastFmSessionStore(
            envSettings,
            new Mock<ILogger<LastFmSessionStore>>().Object);

        Assert.Equal("env_session_key", store.GetSessionKey("envuser"));
        Assert.True(store.HasSession("envuser"));
        Assert.Null(store.GetLastFmUsername("envuser")); // env var doesn't store last.fm username
    }
}
