using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Controllers;

public partial class SubsonicController
{
    // search2 is directory-based. Only catalog albums need synthetic directories;
    // keep every ordinary Navidrome directory request on the existing relay.
    [HttpGet, HttpPost]
    [Route("rest/getMusicDirectory")]
    [Route("rest/getMusicDirectory.view")]
    public async Task<IActionResult> GetMusicDirectory()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        const string prefix = "ext-khinsider-album-";
        if (!id.StartsWith(prefix, StringComparison.Ordinal))
        {
            var original = await _proxyService.RelayAsync("rest/getMusicDirectory", parameters);
            return File(original.Body, original.ContentType ?? "application/xml");
        }
        var format = parameters.GetValueOrDefault("f", "xml");
        var album = await _metadataService.GetAlbumAsync(FlacoraCatalogMetadataService.Provider, id[prefix.Length..]);
        if (album == null) return _responseBuilder.CreateError(format, 70, "Album not found");
        if (format == "json")
        {
            return _responseBuilder.CreateJsonResponse(new
            {
                status = "ok", version = "1.16.1",
                directory = new { id = album.Id, name = album.Title,
                    child = album.Songs.Select(s => _responseBuilder.ConvertSongToJson(s)).ToList() }
            });
        }
        var ns = XNamespace.Get("http://subsonic.org/restapi");
        var songs = album.Songs.Select(s =>
        {
            var child = _responseBuilder.ConvertSongToXml(s, ns, album.Id);
            child.Name = ns + "child";
            return child;
        });
        var doc = new XDocument(new XElement(ns + "subsonic-response",
            new XAttribute("status", "ok"), new XAttribute("version", "1.16.1"),
            new XElement(ns + "directory", new XAttribute("id", album.Id), new XAttribute("name", album.Title), songs)));
        return Content(doc.ToString(), "application/xml; charset=utf-8");
    }
}
