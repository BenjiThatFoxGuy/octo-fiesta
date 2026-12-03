namespace octo_fiesta.Services.Subsonic;

public sealed class FlacoraCatalogResult
{
    public string Provider { get; set; } = "";
    public FlacoraCatalogPage Page { get; set; } = new();
}

public sealed class FlacoraCatalogPage
{
    public string Title { get; set; } = "";
    public string? Artwork { get; set; }
    public List<FlacoraCatalogItem> Items { get; set; } = new();
}

public sealed class FlacoraCatalogItem
{
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Artwork { get; set; }
}
