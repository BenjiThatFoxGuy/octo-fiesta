using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public class FlacoraClientTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private static FlacoraClient CreateClient(HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handler));
        var settings = Options.Create(new FlacoraSettings
        {
            Url = "http://flacora:8080",
            MusicVolume = "/music"
        });
        return new FlacoraClient(factory.Object, settings, new Mock<ILogger<FlacoraClient>>().Object);
    }

    [Fact]
    public async Task EnsureDownloadAsync_SendsCorrectJsonToEnsureEndpoint()
    {
        string? capturedUri = null;
        string? capturedBody = null;

        var handler = new FakeHandler(async request =>
        {
            capturedUri = request.RequestUri?.AbsoluteUri;
            capturedBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { id = 42UL, url = "https://deezer.com/track/1", status = "queued", file = (string?)null }, JsonOptions),
                    Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var job = await client.EnsureDownloadAsync("https://deezer.com/track/1");

        Assert.NotNull(job);
        Assert.Equal(42UL, job.Id);
        Assert.Equal("queued", job.Status);
        Assert.Equal("http://flacora:8080/api/integration/downloads/ensure", capturedUri);
        Assert.Contains("\"url\":\"https://deezer.com/track/1\"", capturedBody);
    }

    [Fact]
    public async Task SearchCatalogAsync_UsesExplicitProviderAndReadsAlbumPage()
    {
        string? capturedUri = null;
        string? capturedBody = null;
        var handler = new FakeHandler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            capturedUri = request.RequestUri?.AbsoluteUri;
            capturedBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "provider": "khinsider-catalog",
                      "page": {
                        "title": "Search results",
                        "items": [{
                          "kind": "album",
                          "title": "Sonic Adventure",
                          "detail": "",
                          "url": "https://downloads.khinsider.com/game-soundtracks/album/sonic-adventure",
                          "artwork": null
                        }],
                        "next": null,
                        "artwork": null,
                        "sections": []
                      }
                    }
                    """, Encoding.UTF8, "application/json")
            };
        });

        var result = await CreateClient(handler).SearchCatalogAsync("Sonic Adventure", "khinsider-catalog");

        Assert.Equal("http://flacora:8080/api/integration/catalog/search", capturedUri);
        using var payload = JsonDocument.Parse(capturedBody!);
        Assert.Equal("Sonic Adventure", payload.RootElement.GetProperty("query").GetString());
        Assert.Equal("khinsider-catalog", payload.RootElement.GetProperty("provider").GetString());
        Assert.NotNull(result);
        Assert.Equal("khinsider-catalog", result.Provider);
        var album = Assert.Single(result.Page.Items);
        Assert.Equal("album", album.Kind);
        Assert.Equal("Sonic Adventure", album.Title);
        Assert.Equal("https://downloads.khinsider.com/game-soundtracks/album/sonic-adventure", album.Url);
    }

    [Fact]
    public async Task GetJobAsync_ReturnsNullOn404()
    {
        var handler = new FakeHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));

        var client = CreateClient(handler);
        var job = await client.GetJobAsync(99);

        Assert.Null(job);
    }

    [Fact]
    public async Task EnsureAndWaitAsync_PollsUntilDone()
    {
        var callCount = 0;
        var handler = new FakeHandler(_ =>
        {
            callCount++;
            // First call: EnsureDownloadAsync -> queued
            if (callCount == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { id = 7UL, url = "https://deezer.com/track/5", status = "queued", file = (string?)null }, JsonOptions),
                        Encoding.UTF8, "application/json")
                });
            }
            // Second call: GetJobAsync poll -> running
            if (callCount == 2)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { id = 7UL, url = "https://deezer.com/track/5", status = "running", file = (string?)null }, JsonOptions),
                        Encoding.UTF8, "application/json")
                });
            }
            // Third call: GetJobAsync poll -> done
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { id = 7UL, url = "https://deezer.com/track/5", status = "done", file = "Artist/Album/01 - Track.flac" }, JsonOptions),
                    Encoding.UTF8, "application/json")
            });
        });

        var client = CreateClient(handler);
        var job = await client.EnsureAndWaitAsync("https://deezer.com/track/5", TimeSpan.FromSeconds(30));

        Assert.NotNull(job);
        Assert.Equal("done", job.Status);
        Assert.True(job.IsReady);
        Assert.Equal("Artist/Album/01 - Track.flac", job.File);
        Assert.True(callCount >= 3, $"Expected at least 3 HTTP calls (ensure + 2 polls), got {callCount}");
    }

    [Fact]
    public async Task EnsureDownloadAsync_ReturnsNullOnHttpFailure()
    {
        var handler = new FakeHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        var client = CreateClient(handler);
        var job = await client.EnsureDownloadAsync("https://deezer.com/track/1");

        Assert.Null(job);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => reply(request);
    }
}
