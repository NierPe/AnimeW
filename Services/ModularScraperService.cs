using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed class ModularScraperDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string BaseUrl { get; set; } = string.Empty;
    public List<string> HostPatterns { get; set; } = [];
    public string? BrowseUrlTemplate { get; set; }
    public string? SearchUrlTemplate { get; set; }
    public string? AlphabeticalUrlTemplate { get; set; }
    public string ItemRegex { get; set; } = string.Empty;
    public string VideoRegex { get; set; } = string.Empty;
    public string? UserAgent { get; set; }
    public string? Referer { get; set; }
    public string DefaultCategory { get; set; } = "Anime";
}

public sealed class ModularScraperService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly SourceStoreService _store;
    private readonly HttpClient _http;
    private readonly AnimeFlvService _animeFlv;
    private readonly string _scrapersDir;
    private readonly object _gate = new();
    private List<ModularScraperDefinition> _definitions = [];

    public string ScrapersDirectory => _scrapersDir;

    public ModularScraperService(SourceStoreService store, HttpClient http, AnimeFlvService animeFlv)
    {
        _store = store;
        _http = http;
        _animeFlv = animeFlv;
        _scrapersDir = Path.Combine(_store.DataDirectory, "scrapers");
        Directory.CreateDirectory(_scrapersDir);
        EnsureExampleTemplate();
        Reload();
    }

    private void EnsureExampleTemplate()
    {
        var examplePath = Path.Combine(_scrapersDir, "_example.template.json");
        if (File.Exists(examplePath))
        {
            return;
        }

        var sample = new ModularScraperDefinition
        {
            Id = "ejemplo-sitio",
            Name = "Ejemplo Anime (Plantilla)",
            Enabled = false,
            BaseUrl = "https://ejemplo-anime.com",
            HostPatterns = ["ejemplo-anime.com"],
            BrowseUrlTemplate = "https://ejemplo-anime.com/directorio?page={page}",
            SearchUrlTemplate = "https://ejemplo-anime.com/buscar?q={query}&page={page}",
            AlphabeticalUrlTemplate = "https://ejemplo-anime.com/directorio?letter={letter}&page={page}",
            ItemRegex = @"<article[^>]*>\s*<a[^>]+href=""(?<url>[^""]+)""[^>]*>.*?<img[^>]+src=""(?<cover>[^""]+)"".*?<h3[^>]*>(?<title>[^<]+)</h3>",
            VideoRegex = @"(?:src|file|url)\s*[:=]\s*[""'](?<url>https?://[^""']+(?:\.mp4|\.m3u8|/embed/)[^""']*)[""']"
        };
        File.WriteAllText(examplePath, JsonSerializer.Serialize(sample, JsonOptions));
    }

    public IReadOnlyList<ModularScraperDefinition> Reload()
    {
        var loaded = new List<ModularScraperDefinition>();
        foreach (var file in Directory.GetFiles(_scrapersDir, "*.json"))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.StartsWith("_", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var json = File.ReadAllText(file);
                var def = JsonSerializer.Deserialize<ModularScraperDefinition>(json, JsonOptions);
                if (def is not null && !string.IsNullOrWhiteSpace(def.Id) && !string.IsNullOrWhiteSpace(def.ItemRegex))
                {
                    loaded.Add(def);
                }
            }
            catch
            {
                // Ignorar archivos JSON malformados para no romper el arranque.
            }
        }

        lock (_gate)
        {
            _definitions = loaded;
        }
        return loaded;
    }

    public IReadOnlyList<ModularScraperDefinition> ListScrapers()
    {
        lock (_gate)
        {
            return _definitions.ToList();
        }
    }

    public async Task<ModularScraperDefinition> SaveScraperAsync(ModularScraperDefinition def)
    {
        if (string.IsNullOrWhiteSpace(def.Id))
        {
            def.Id = Regex.Replace((def.Name ?? "scraper").ToLowerInvariant(), @"[^a-z0-9\-]+", "-").Trim('-');
            if (string.IsNullOrWhiteSpace(def.Id))
            {
                def.Id = "scraper-" + Guid.NewGuid().ToString("N")[..6];
            }
        }

        var safeId = Regex.Replace(def.Id.Trim(), @"[^a-zA-Z0-9\-_]", "");
        def.Id = safeId;
        var path = Path.Combine(_scrapersDir, $"{safeId}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(def, JsonOptions));
        Reload();
        return def;
    }

    public bool DeleteScraper(string id)
    {
        var safeId = Regex.Replace((id ?? string.Empty).Trim(), @"[^a-zA-Z0-9\-_]", "");
        if (string.IsNullOrWhiteSpace(safeId))
        {
            return false;
        }

        var path = Path.Combine(_scrapersDir, $"{safeId}.json");
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        Reload();
        return true;
    }

    public ModularScraperDefinition? TryMatch(Uri uri)
    {
        var host = uri.Host;
        lock (_gate)
        {
            return _definitions.FirstOrDefault(d =>
                d.Enabled &&
                d.HostPatterns.Any(p => !string.IsNullOrWhiteSpace(p) &&
                                        host.Contains(p.Trim(), StringComparison.OrdinalIgnoreCase)));
        }
    }

    public async Task<CatalogResponse> FetchCatalogAsync(
        ModularScraperDefinition def,
        Uri baseUri,
        string? rawSearchQuery,
        string? genre,
        int page,
        CancellationToken ct)
    {
        var safePage = Math.Max(1, page);
        var targetUrl = BuildTargetUrl(def, baseUri, rawSearchQuery, genre, safePage);
        var html = await FetchHtmlAsync(targetUrl, def, ct);

        var regex = new Regex(def.ItemRegex, RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(4));
        var matches = regex.Matches(html);
        var items = new List<CatalogItem>(matches.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var order = 0;
        foreach (Match m in matches)
        {
            if (!m.Success)
            {
                continue;
            }

            var rawTitle = m.Groups["title"].Success ? WebUtility.HtmlDecode(m.Groups["title"].Value).Trim() : string.Empty;
            var rawUrl = m.Groups["url"].Success ? WebUtility.HtmlDecode(m.Groups["url"].Value).Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(rawTitle) || string.IsNullOrWhiteSpace(rawUrl))
            {
                continue;
            }

            var resolvedUrl = ResolveUrl(baseUri, rawUrl);
            if (!seen.Add(resolvedUrl))
            {
                continue;
            }

            var rawCover = m.Groups["cover"].Success ? WebUtility.HtmlDecode(m.Groups["cover"].Value).Trim() : null;
            var coverUrl = string.IsNullOrWhiteSpace(rawCover) ? null : ResolveUrl(baseUri, rawCover);
            var epTag = m.Groups["episode"].Success ? WebUtility.HtmlDecode(m.Groups["episode"].Value).Trim() : null;
            var synopsis = m.Groups["synopsis"].Success ? WebUtility.HtmlDecode(m.Groups["synopsis"].Value).Trim() : null;

            items.Add(new CatalogItem
            {
                Title = rawTitle,
                AnimeTitle = rawTitle,
                ReleaseGroup = def.Name,
                EpisodeTag = string.IsNullOrWhiteSpace(epTag) ? null : epTag,
                CoverImageUrl = coverUrl,
                WebStreamPageUrl = resolvedUrl,
                Synopsis = string.IsNullOrWhiteSpace(synopsis) ? null : synopsis,
                Category = string.IsNullOrWhiteSpace(def.DefaultCategory) ? "Anime" : def.DefaultCategory,
                PublishedDisplay = "Modular",
                IsRecent = safePage == 1 && string.IsNullOrWhiteSpace(rawSearchQuery),
                PageOrder = order++
            });
        }

        return new CatalogResponse
        {
            SourceUrl = baseUri.ToString(),
            SourceType = "modular",
            FeedTitle = def.Name,
            AppliedQuery = rawSearchQuery?.Trim() ?? string.Empty,
            LightweightMode = false,
            Items = items
        };
    }

    public async Task<AnimeFlvService.ResolvedWebStream> ResolveEpisodeStreamAsync(
        ModularScraperDefinition def,
        string pageUrl,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
        {
            throw new ArgumentException("URL de episodio inválida.");
        }

        var html = await FetchHtmlAsync(pageUrl, def, ct);
        var pattern = string.IsNullOrWhiteSpace(def.VideoRegex)
            ? @"(?:src|file|url)\s*[:=]\s*[""'](?<url>(?:https?:)?//[^""']+(?:\.mp4|\.m3u8|/embed/|/e/|/v/)[^""']*)[""']"
            : def.VideoRegex;

        var regex = new Regex(pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(4));
        foreach (Match m in regex.Matches(html))
        {
            var candidate = m.Groups["url"].Success
                ? m.Groups["url"].Value
                : (m.Groups.Count > 1 ? m.Groups[1].Value : m.Value);

            candidate = WebUtility.HtmlDecode(candidate).Trim();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            if (candidate.StartsWith("//", StringComparison.Ordinal))
            {
                candidate = "https:" + candidate;
            }
            else if (!candidate.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                candidate = ResolveUrl(pageUri, candidate);
            }

            if (candidate.Contains(".mp4", StringComparison.OrdinalIgnoreCase) ||
                candidate.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                return new AnimeFlvService.ResolvedWebStream(candidate, def.Name, def.Referer ?? pageUrl);
            }

            var extracted = await _animeFlv.TryExtractFromEmbedAsync(def.Name, candidate, def.Referer ?? pageUrl, ct);
            if (extracted is not null)
            {
                return extracted;
            }
        }

        throw new InvalidOperationException($"El scraper modular '{def.Name}' no encontró un stream de video reproducible en {pageUrl}.");
    }

    private static string BuildTargetUrl(
        ModularScraperDefinition def,
        Uri baseUri,
        string? rawQuery,
        string? genre,
        int page)
    {
        var q = Uri.EscapeDataString(rawQuery?.Trim() ?? string.Empty);
        var g = Uri.EscapeDataString(genre?.Trim() ?? string.Empty);
        string? tpl = null;

        if (!string.IsNullOrWhiteSpace(rawQuery) && !string.IsNullOrWhiteSpace(def.SearchUrlTemplate))
        {
            tpl = def.SearchUrlTemplate;
        }
        else if (!string.IsNullOrWhiteSpace(def.BrowseUrlTemplate))
        {
            tpl = def.BrowseUrlTemplate;
        }

        if (string.IsNullOrWhiteSpace(tpl))
        {
            return baseUri.ToString();
        }

        return tpl
            .Replace("{query}", q, StringComparison.OrdinalIgnoreCase)
            .Replace("{genre}", g, StringComparison.OrdinalIgnoreCase)
            .Replace("{page}", page.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> FetchHtmlAsync(string url, ModularScraperDefinition def, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(def.UserAgent))
        {
            req.Headers.UserAgent.ParseAdd(def.UserAgent);
        }
        if (!string.IsNullOrWhiteSpace(def.Referer))
        {
            req.Headers.TryAddWithoutValidation("Referer", def.Referer);
        }

        using var res = await _http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync(ct);
    }

    private static string ResolveUrl(Uri baseUri, string raw)
        => Uri.TryCreate(baseUri, raw, out var abs) ? abs.ToString() : raw;
}
