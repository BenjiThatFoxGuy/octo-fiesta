using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public sealed class ConfirmedPlaybackTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("octo-playback-").FullName;
    private static readonly byte[] ConfirmedAudio = [1, 2, 3, 4];

    [Fact]
    public async Task ConfirmedUnindexedTrackStreamsWithoutLookingUpNavidromeId()
    {
        var (controller, library, downloader, upstream) = CreateController(null,
            () => throw new InvalidOperationException("No relay expected"));

        await AssertConfirmedAudio(controller);
        library.Verify(x => x.GetLocalIdForExternalSongAsync("tidal", "123"), Times.Never);
        Assert.Equal(0, upstream.Calls);
        downloader.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(404, null)]
    [InlineData(503, null)]
    [InlineData(200, "<subsonic-response status=\"failed\"><error code=\"70\" message=\"Data not found\"/></subsonic-response>")]
    public async Task ConfirmedIndexedTrackFallsBackIfNavidromeCannotServeIt(int status, string? xml)
    {
        var (controller, _, downloader, upstream) = CreateController("stale-nav-id", () =>
            new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = xml == null ? null : new StringContent(xml, Encoding.UTF8, "application/xml")
            });

        await AssertConfirmedAudio(controller);
        Assert.Equal(1, upstream.Calls);
        downloader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConfirmedTrackFallsBackWhenNavidromeDoesNotSendHeaders()
    {
        var (controller, _, downloader, upstream) = CreateController("nav-id",
            () => throw new InvalidOperationException("Use the delayed response"));
        upstream.DelayedResponse = async token =>
        {
            await Task.Delay(TimeSpan.FromSeconds(8), token);
            throw new InvalidOperationException("The upstream should have been cancelled");
        };

        await AssertConfirmedAudio(controller);
        Assert.Equal(1, upstream.Calls);
        downloader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NavidromePermissionDenialIsNotOverriddenByConfirmedFile()
    {
        var (controller, _, downloader, _) = CreateController("nav-id",
            () => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var error = Assert.IsType<StatusCodeResult>(await controller.Stream());
        Assert.Equal(403, error.StatusCode);
        downloader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CompletedFlacoraFileIsReusedWithoutConsultingNavidromeAgain()
    {
        var (controller, library, downloader, upstream) = CreateController(null,
            () => throw new InvalidOperationException("No upstream stream expected"));
        library.Setup(x => x.GetMappingForExternalSongAsync("tidal", "123")).ReturnsAsync((LocalSongMapping?)null);
        var jobPath = Path.Combine(_directory, "confirmed.flac");
        var flacoraHttp = new StubUpstream(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(
                new { id = 1, status = "done", file = jobPath }), Encoding.UTF8, "application/json")
        });
        using var httpClient = new HttpClient(flacoraHttp);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(FlacoraClient.ClientName)).Returns(httpClient);
        using var services = new ServiceCollection().AddMemoryCache(options => options.SizeLimit = 16)
            .AddSingleton(Options.Create(new FlacoraSettings { Url = "http://flacora:8080", MusicVolume = _directory }))
            .AddSingleton(serviceProvider => new FlacoraClient(factory.Object,
                serviceProvider.GetRequiredService<IOptions<FlacoraSettings>>(), NullLogger<FlacoraClient>.Instance))
            .BuildServiceProvider();
        controller.HttpContext.RequestServices = services;

        await AssertConfirmedAudio(controller);
        await AssertConfirmedAudio(controller);

        library.Verify(x => x.GetLocalIdForExternalSongAsync("tidal", "123"), Times.Once);
        Assert.Equal(1, flacoraHttp.Calls);
        Assert.Equal(0, upstream.Calls);
        downloader.VerifyNoOtherCalls();
    }

    private static async Task AssertConfirmedAudio(SubsonicController controller)
    {
        var result = Assert.IsType<FileStreamResult>(await controller.Stream());
        await using var audio = result.FileStream;
        using var buffer = new MemoryStream();
        await audio.CopyToAsync(buffer);
        Assert.Equal(ConfirmedAudio, buffer.ToArray());
        Assert.Equal("audio/flac", result.ContentType);
        Assert.True(result.EnableRangeProcessing);
    }

    private (SubsonicController Controller, Mock<ILocalLibraryService> Library, Mock<IDownloadService> Downloader, StubUpstream Upstream)
        CreateController(string? indexedId, Func<HttpResponseMessage> reply)
    {
        var path = Path.Combine(_directory, "confirmed.flac");
        File.WriteAllBytes(path, ConfirmedAudio);
        var library = new Mock<ILocalLibraryService>();
        library.Setup(x => x.ParseSongId("ext-tidal-song-123")).Returns((true, "tidal", "123"));
        library.Setup(x => x.GetMappingForExternalSongAsync("tidal", "123"))
            .ReturnsAsync(new LocalSongMapping { LocalPath = path, LocalSubsonicId = indexedId });
        library.Setup(x => x.GetLocalIdForExternalSongAsync("tidal", "123")).ReturnsAsync(indexedId);
        var downloader = new Mock<IDownloadService>(MockBehavior.Strict);
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?id=ext-tidal-song-123");
        var client = new StubUpstream(reply);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient(client));
        var settings = Options.Create(new SubsonicSettings { Url = "http://navidrome:4533" });
        var responses = new SubsonicResponseBuilder();
        var controller = new SubsonicController(settings, Mock.Of<IMusicMetadataService>(), library.Object,
            downloader.Object, new SubsonicRequestParser(), responses,
            new SubsonicModelMapper(responses, NullLogger<SubsonicModelMapper>.Instance),
            new SubsonicProxyService(factory.Object, settings, new HttpContextAccessor { HttpContext = context }),
            Mock.Of<IHostApplicationLifetime>(), NullLogger<SubsonicController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        return (controller, library, downloader, client);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class StubUpstream(Func<HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public Func<CancellationToken, Task<HttpResponseMessage>>? DelayedResponse { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return DelayedResponse?.Invoke(cancellationToken) ?? Task.FromResult(reply());
        }
    }
}
