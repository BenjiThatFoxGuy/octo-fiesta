using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Scrobbling;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Controllers;

/// <summary>
/// Handles Last.fm account linking for Subsonic users.
/// Users authenticate with their Subsonic credentials to initiate the flow.
/// </summary>
[ApiController]
public class LastFmController : ControllerBase
{
    private readonly LastFmAuthService _authService;
    private readonly LastFmSessionStore _sessionStore;
    private readonly SubsonicProxyService _proxyService;
    private readonly SubsonicRequestParser _requestParser;
    private readonly SubsonicSettings _settings;
    private readonly ILogger<LastFmController> _logger;

    public LastFmController(
        LastFmAuthService authService,
        LastFmSessionStore sessionStore,
        SubsonicProxyService proxyService,
        SubsonicRequestParser requestParser,
        IOptions<SubsonicSettings> settings,
        ILogger<LastFmController> logger)
    {
        _authService = authService;
        _sessionStore = sessionStore;
        _proxyService = proxyService;
        _requestParser = requestParser;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>
    /// Start Last.fm account linking. Authenticates the user via Subsonic credentials,
    /// then redirects to Last.fm for authorization.
    /// 
    /// Usage: GET /rest/lastfm/link?u=USERNAME&p=PASSWORD (or t=TOKEN&s=SALT)&c=CLIENT&v=1.16.1
    /// </summary>
    [HttpGet]
    [Route("rest/lastfm/link")]
    public async Task<IActionResult> Link()
    {
        if (!_authService.IsConfigured)
        {
            return Content(HtmlPage("Last.fm Not Configured",
                "<p>Last.fm API key and shared secret are not configured on this server.</p>" +
                "<p>Set <code>Subsonic__LastFmApiKey</code> and <code>Subsonic__LastFmSharedSecret</code> environment variables.</p>"),
                "text/html");
        }

        var parameters = await _requestParser.ExtractAllParametersAsync(Request);
        var username = parameters.GetValueOrDefault("u", "");

        if (string.IsNullOrEmpty(username))
        {
            return Content(HtmlPage("Authentication Required",
                "<p>Include your Subsonic credentials in the request.</p>" +
                "<p>Example: <code>/rest/lastfm/link?u=USERNAME&p=PASSWORD&c=myapp&v=1.16.1</code></p>"),
                "text/html");
        }

        // Validate Subsonic auth by pinging Navidrome
        var authValid = await ValidateSubsonicAuthAsync(parameters);
        if (!authValid)
        {
            return Content(HtmlPage("Authentication Failed",
                "<p>Could not verify your Subsonic credentials. Check your username and password.</p>"),
                "text/html");
        }

        // Check if already linked
        var existingLastFm = _sessionStore.GetLastFmUsername(username);
        if (existingLastFm != null)
        {
            var alreadyLinkedHtml =
                $"<p>Your account is already linked to Last.fm user <strong>{System.Net.WebUtility.HtmlEncode(existingLastFm)}</strong>.</p>" +
                $"<p><a href=\"/rest/lastfm/link?{Request.QueryString.Value?.TrimStart('?')}&force=true\">Re-link to a different account</a></p>";
            
            if (!parameters.ContainsKey("force"))
            {
                return Content(HtmlPage("Already Linked", alreadyLinkedHtml), "text/html");
            }
        }

        // Build the callback URL from the current request
        var callbackBase = $"{Request.Scheme}://{Request.Host}/rest/lastfm/callback";
        var authUrl = _authService.StartAuth(username, callbackBase);

        if (authUrl == null)
            return Content(HtmlPage("Error", "<p>Failed to start auth flow.</p>"), "text/html");

        _logger.LogInformation("Redirecting {User} to Last.fm auth", username);
        return Redirect(authUrl);
    }

    /// <summary>
    /// Last.fm callback after user authorizes. The state is in the path, token in the query.
    /// </summary>
    [HttpGet]
    [Route("rest/lastfm/callback/{state}")]
    public async Task<IActionResult> Callback(string state, [FromQuery] string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return Content(HtmlPage("Authorization Denied",
                "<p>You denied the authorization request, or no token was provided.</p>" +
                "<p>You can try again from your music client.</p>"),
                "text/html");
        }

        var (success, lastFmUsername, error) = await _authService.CompleteAuthAsync(state, token);

        if (success)
        {
            return Content(HtmlPage("Last.fm Linked! ✓",
                $"<p>Successfully linked to Last.fm user <strong>{System.Net.WebUtility.HtmlEncode(lastFmUsername!)}</strong>.</p>" +
                "<p>Your scrobbles for external tracks will now appear on Last.fm.</p>" +
                "<p>You can close this page.</p>"),
                "text/html");
        }

        return Content(HtmlPage("Link Failed",
            $"<p>{System.Net.WebUtility.HtmlEncode(error ?? "Unknown error")}</p>" +
            "<p>Try the link process again from your music client.</p>"),
            "text/html");
    }

    /// <summary>
    /// Check link status for a user (Subsonic-authenticated).
    /// Returns JSON with the linked Last.fm username, or null.
    /// </summary>
    [HttpGet]
    [Route("rest/lastfm/status")]
    public async Task<IActionResult> Status()
    {
        var parameters = await _requestParser.ExtractAllParametersAsync(Request);
        var username = parameters.GetValueOrDefault("u", "");

        if (string.IsNullOrEmpty(username))
            return BadRequest(new { error = "Missing username parameter" });

        var authValid = await ValidateSubsonicAuthAsync(parameters);
        if (!authValid)
            return Unauthorized(new { error = "Invalid Subsonic credentials" });

        var lastFmUser = _sessionStore.GetLastFmUsername(username);
        var hasSession = _sessionStore.HasSession(username);

        return Ok(new
        {
            subsonic_user = username,
            lastfm_user = lastFmUser,
            linked = hasSession
        });
    }

    /// <summary>
    /// Unlink a Last.fm account (Subsonic-authenticated).
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/lastfm/unlink")]
    public async Task<IActionResult> Unlink()
    {
        var parameters = await _requestParser.ExtractAllParametersAsync(Request);
        var username = parameters.GetValueOrDefault("u", "");

        if (string.IsNullOrEmpty(username))
            return BadRequest(new { error = "Missing username parameter" });

        var authValid = await ValidateSubsonicAuthAsync(parameters);
        if (!authValid)
            return Unauthorized(new { error = "Invalid Subsonic credentials" });

        await _sessionStore.RemoveSessionAsync(username);
        return Ok(new { unlinked = true, subsonic_user = username });
    }

    /// <summary>
    /// Validates Subsonic credentials by relaying a ping to Navidrome.
    /// </summary>
    private async Task<bool> ValidateSubsonicAuthAsync(Dictionary<string, string> parameters)
    {
        try
        {
            var result = await _proxyService.RelaySafeAsync("rest/ping", parameters);
            return result.Success;
        }
        catch
        {
            return false;
        }
    }

    private static string HtmlPage(string title, string body) =>
        $"""
        <!DOCTYPE html>
        <html>
        <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{title} - Octo</title>
            <style>
                body {{
                    font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
                    max-width: 480px;
                    margin: 80px auto;
                    padding: 0 20px;
                    background: #1a1a2e;
                    color: #e0e0e0;
                }}
                h1 {{
                    color: #d35400;
                    font-size: 1.5em;
                }}
                a {{
                    color: #3498db;
                }}
                code {{
                    background: #2d2d44;
                    padding: 2px 6px;
                    border-radius: 3px;
                    font-size: 0.9em;
                }}
                p {{
                    line-height: 1.6;
                }}
            </style>
        </head>
        <body>
            <h1>{title}</h1>
            {body}
        </body>
        </html>
        """;
}
