using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public class NavidromeGatewayProxyTests
{
    [Fact]
    public async Task ForwardsWebPostWithBodyCookiesAndStreamingResponse()
    {
        HttpRequestMessage? forwarded = null;
        string? forwardedBody = null;
        var handler = new FakeHandler(async request =>
        {
            forwarded = request;
            forwardedBody = await request.Content!.ReadAsStringAsync();
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("audio")))
            };
            response.Content.Headers.ContentType = new("audio/flac");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "session=xyz; Path=/");
            response.Headers.AcceptRanges.Add("bytes");
            return response;
        });
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("music.example.test");
        context.Request.Method = "POST";
        context.Request.Path = "/api/play";
        context.Request.QueryString = new QueryString("?id=1&seek=%2F");
        context.Request.Headers.Cookie = "session=abc";
        context.Request.Headers.Range = "bytes=0-4";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"play\":1}"));
        context.Response.Body = new MemoryStream();

        await CreateProxy(handler).ForwardAsync(context);

        Assert.NotNull(forwarded);
        Assert.Equal(HttpMethod.Post, forwarded.Method);
        Assert.Equal("http://navidrome:4533/api/play?id=1&seek=%2F", forwarded.RequestUri!.AbsoluteUri);
        Assert.Equal("music.example.test", forwarded.Headers.Host);
        Assert.Equal("session=abc", forwarded.Headers.GetValues("Cookie").Single());
        Assert.Equal("bytes=0-4", forwarded.Headers.Range!.ToString());
        Assert.Equal("{\"play\":1}", forwardedBody);
        Assert.Equal(206, context.Response.StatusCode);
        Assert.Equal("audio/flac", context.Response.ContentType);
        Assert.Equal("session=xyz; Path=/", context.Response.Headers.SetCookie.ToString());
        context.Response.Body.Position = 0;
        Assert.Equal("audio", await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task RefusesToProxyBackToThePublicHost()
    {
        var handler = new FakeHandler(_ => throw new Exception("must not send"));
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("music.example.test");
        context.Request.Path = "/";
        context.Response.Body = new MemoryStream();
        var proxy = CreateProxy(handler, "https://music.example.test");

        await proxy.ForwardAsync(context);

        Assert.Equal(502, context.Response.StatusCode);
        Assert.Equal(0, handler.Calls);
    }

    private static NavidromeGatewayProxy CreateProxy(HttpMessageHandler handler, string upstream = "http://navidrome:4533")
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handler));
        return new NavidromeGatewayProxy(factory.Object, Options.Create(new SubsonicSettings { Url = upstream }));
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return reply(request);
        }
    }
}
