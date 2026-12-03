using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.Subsonic;

/// <summary>Streaming whole-host pass-through to Navidrome for requests Octo does not augment.</summary>
public sealed class NavidromeGatewayProxy
{
    public const string ClientName = "navidrome-gateway";
    private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade"
    };

    private readonly IHttpClientFactory _clients;
    private readonly Uri _upstream;

    public NavidromeGatewayProxy(IHttpClientFactory clients, IOptions<SubsonicSettings> settings)
    {
        _clients = clients;
        var url = settings.Value.Url?.TrimEnd('/') ?? throw new ArgumentException("Subsonic URL is required");
        _upstream = new Uri(url + "/", UriKind.Absolute);
        if (_upstream.Scheme is not ("http" or "https"))
            throw new ArgumentException("Subsonic URL must be HTTP(S)");
    }

    public async Task ForwardAsync(HttpContext context)
    {
        if (_upstream.Host.Equals(context.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsync("Navidrome upstream must be an internal address");
            return;
        }

        var pathAndQuery = context.Request.Path.ToUriComponent().TrimStart('/') + context.Request.QueryString;
        using var outbound = new HttpRequestMessage(new HttpMethod(context.Request.Method), new Uri(_upstream, pathAndQuery));
        if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding")
            || context.Request.Method is not ("GET" or "HEAD"))
        {
            outbound.Content = new StreamContent(context.Request.Body);
        }
        outbound.Headers.Host = context.Request.Host.Value;
        foreach (var header in context.Request.Headers)
        {
            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) || HopHeaders.Contains(header.Key)) continue;
            if (!outbound.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                outbound.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }

        try
        {
            using var client = _clients.CreateClient(ClientName);
            using var upstream = await client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            context.Response.StatusCode = (int)upstream.StatusCode;
            foreach (var header in upstream.Headers)
                if (!HopHeaders.Contains(header.Key)) context.Response.Headers[header.Key] = header.Value.ToArray();
            foreach (var header in upstream.Content.Headers)
                if (!HopHeaders.Contains(header.Key)) context.Response.Headers[header.Key] = header.Value.ToArray();

            // An absolute redirect to a Docker-only host must point at the caller's public origin.
            if (upstream.Headers.Location is { IsAbsoluteUri: true } location &&
                location.Host.Equals(_upstream.Host, StringComparison.OrdinalIgnoreCase) && location.Port == _upstream.Port)
            {
                context.Response.Headers.Location = $"{context.Request.Scheme}://{context.Request.Host}{location.PathAndQuery}{location.Fragment}";
            }
            if (context.Request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)) return;
            await using var body = await upstream.Content.ReadAsStreamAsync(context.RequestAborted);
            await body.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
        catch (HttpRequestException) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsync("Navidrome unavailable");
        }
    }
}
