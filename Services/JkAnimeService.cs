using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class JkAnimeService
{
    private readonly HttpClient _http;
    private readonly AnimeFlvService _extractor;

    public JkAnimeService(HttpClient http, AnimeFlvService extractor)
    {
        _http = http;
        _extractor = extractor;
    }

    public static bool IsJkAnimeUri(Uri uri)
        => uri.Host.Contains("jkanime", StringComparison.OrdinalIgnoreCase);

    public async Task<CatalogResponse> FetchCatalogAsync(
        Uri baseUri,
        string? rawQuery,
        string? genre = null,
        int page = 1,
        CancellationToken ct = default)
    {
        var origin = $"{baseUri.Scheme}://{baseUri.Authority}";
        var query = rawQuery?.Trim() ?? string.Empty;
        var cleanGenre = genre?.Trim() ?? string.Empty;
        var safePage = Math.Max(1, page);

        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(cleanGenre))
        {
            if (safePage > 1)
            {
                return new CatalogResponse
                {
                    SourceUrl = origin,
                    SourceType = "jkanime",
                    FeedTitle = $"JKAnime · Página {safePage}",
                    AppliedQuery = string.Empty,
                    Items = []
                };
            }

            var html = await GetHtmlAsync(origin, origin, ct);
            var items = ParseLatestEpisodes(html, origin);

            return new CatalogResponse
            {
                SourceUrl = origin,
                SourceType = "jkanime",
                FeedTitle = "JKAnime · Últimos Episodios",
                AppliedQuery = string.Empty,
                Items = items
            };
        }

        var searchTerm = !string.IsNullOrWhiteSpace(query) ? query : cleanGenre.Replace('-', ' ');
        var searchUrl = $"{origin}/buscar/{Uri.EscapeDataString(searchTerm)}";
        var searchHtml = await GetHtmlAsync(searchUrl, origin, ct);
        var animeEntries = ParseSearchAnimes(searchHtml, origin);

        var episodeItems = new List<CatalogItem>();
        var topAnimes = animeEntries.Take(12).ToList();
        var episodeLists = await Task.WhenAll(topAnimes.Select(a => SafeFetchAnimeEpisodesAsync(a, origin, ct)));

        foreach (var list in episodeLists)
        {
            episodeItems.AddRange(list);
        }

        return new CatalogResponse
        {
            SourceUrl = searchUrl,
            SourceType = "jkanime",
            FeedTitle = !string.IsNullOrWhiteSpace(query)
                ? $"JKAnime · \"{query}\""
                : $"JKAnime · Género: {cleanGenre}",
            AppliedQuery = searchTerm,
            Items = episodeItems
        };
    }

    public async Task<AnimeFlvService.ResolvedWebStream> ResolveEpisodeStreamAsync(string pageUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
        {
            throw new ArgumentException("URL de episodio de JKAnime inválida.");
        }

        var origin = $"{pageUri.Scheme}://{pageUri.Authority}";
        var html = await GetHtmlAsync(pageUrl, origin, ct);

        // Si es una URL de ficha de serie (1 segmento: /slug/), resolver su primer/último episodio
        var segments = pageUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 1)
        {
            var episodes = await FetchEpisodesForAnimePageAsync(html, pageUrl, origin, string.Empty, null, ct);
            if (episodes.Count == 0 || string.IsNullOrWhiteSpace(episodes[0].WebStreamPageUrl))
            {
                throw new InvalidOperationException("No se encontraron episodios disponibles en JKAnime.");
            }
            pageUrl = episodes[0].WebStreamPageUrl!;
            html = await GetHtmlAsync(pageUrl, origin, ct);
        }

        var serversMatch = ServersJsonRegex().Match(html);
        if (!serversMatch.Success)
        {
            throw new InvalidOperationException("No se encontró la lista de servidores de video en JKAnime.");
        }

        using var doc = JsonDocument.Parse(serversMatch.Groups[1].Value);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("El episodio de JKAnime no tiene servidores disponibles.");
        }

        var candidates = new List<(string ServerName, string EmbedUrl)>();
        foreach (var srv in doc.RootElement.EnumerateArray())
        {
            var serverName = srv.TryGetProperty("server", out var sProp) ? sProp.GetString() ?? string.Empty : string.Empty;
            var remoteB64 = srv.TryGetProperty("remote", out var rProp) ? rProp.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(remoteB64)) continue;

            string decodedUrl;
            try
            {
                var bytes = Convert.FromBase64String(remoteB64.Trim());
                decodedUrl = Encoding.UTF8.GetString(bytes).Trim();
            }
            catch
            {
                continue;
            }

            if (!Uri.TryCreate(decodedUrl, UriKind.Absolute, out _)) continue;
            if (AdBlockService.IsAdUrl(decodedUrl)) continue;

            // Omitir servidores de descarga directa no reproducibles como Mediafire/Mega
            if (serverName.Contains("mediafire", StringComparison.OrdinalIgnoreCase) ||
                serverName.Contains("mega", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            candidates.Add((serverName, decodedUrl));
        }

        var errors = new List<string>();
        foreach (var (serverName, embedUrl) in candidates.OrderBy(c => ServerPriority(c.ServerName, c.EmbedUrl)).Take(6))
        {
            try
            {
                using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                serverCts.CancelAfter(TimeSpan.FromSeconds(8));
                var resolved = await _extractor.TryExtractFromEmbedAsync(serverName, embedUrl, pageUrl, serverCts.Token);
                if (resolved is not null)
                {
                    return resolved;
                }
                errors.Add($"{serverName}: sin stream");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                errors.Add($"{serverName}: timeout");
            }
            catch (Exception ex)
            {
                errors.Add($"{serverName}: {ex.Message}");
            }
        }

        throw new InvalidOperationException(
            errors.Count > 0
                ? $"No se pudo extraer un stream directo de JKAnime ({string.Join(" | ", errors.Take(3))})."
                : "No se pudo extraer ningún stream compatible de JKAnime.");
    }

    private static int ServerPriority(string serverName, string embedUrl)
    {
        var s = $"{serverName} {embedUrl}".ToLowerInvariant();
        if (s.Contains("hls")) return 1;
        if (s.Contains("voe")) return 2;
        if (s.Contains("streamtape")) return 3;
        if (s.Contains("filemoon")) return 4;
        if (s.Contains("streamwish")) return 5;
        if (s.Contains("vidhide")) return 6;
        if (s.Contains("mixdrop")) return 7;
        if (s.Contains("dood")) return 8;
        if (s.Contains("mp4upload")) return 12;
        if (s.Contains("byse")) return 18;
        return 15;
    }

    private async Task<List<CatalogItem>> SafeFetchAnimeEpisodesAsync(
        (string Title, string Url, string? CoverUrl) anime,
        string origin,
        CancellationToken ct)
    {
        try
        {
            var (html, cookies) = await GetHtmlWithCookiesAsync(anime.Url, origin, ct);
            return await FetchEpisodesForAnimePageAsync(html, anime.Url, origin, anime.Title, anime.CoverUrl, ct, cookies);
        }
        catch
        {
            return [];
        }
    }

    private async Task<List<CatalogItem>> FetchEpisodesForAnimePageAsync(
        string animeHtml,
        string animeUrl,
        string origin,
        string fallbackTitle,
        string? fallbackCover,
        CancellationToken ct,
        CookieContainer? cookies = null)
    {
        var title = fallbackTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            var h1Match = AnimeTitleRegex().Match(animeHtml);
            if (h1Match.Success)
            {
                title = WebUtility.HtmlDecode(StripTags(h1Match.Groups[1].Value)).Trim();
            }
        }

        var idMatch = AnimeDataIdRegex().Match(animeHtml);
        var csrfMatch = CsrfTokenRegex().Match(animeHtml);
        if (!idMatch.Success || !csrfMatch.Success)
        {
            return [];
        }

        var animeId = idMatch.Groups[1].Value;
        var csrf = csrfMatch.Groups[1].Value;
        var baseAnimeUrl = animeUrl.TrimEnd('/');

        var items = new List<CatalogItem>();
        var totalPagesToFetch = 1;

        for (var p = 1; p <= Math.Min(totalPagesToFetch, 5); p++)
        {
            var ajaxUrl = $"{origin}/ajax/episodes/{animeId}/{p}";
            using var handler = new HttpClientHandler
            {
                UseCookies = cookies is not null,
                CookieContainer = cookies ?? new CookieContainer(),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
            };
            using var client = cookies is not null ? new HttpClient(handler) : null;
            var httpClient = client ?? _http;

            using var req = new HttpRequestMessage(HttpMethod.Post, ajaxUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            req.Headers.TryAddWithoutValidation("Referer", animeUrl);
            req.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("_token", csrf)]);

            using var resp = await httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) break;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);

            if (p == 1 && doc.RootElement.TryGetProperty("last_page", out var lpProp) && lpProp.TryGetInt32(out var lp))
            {
                totalPagesToFetch = lp;
            }

            if (!doc.RootElement.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            foreach (var ep in dataArr.EnumerateArray())
            {
                var epNum = ep.TryGetProperty("number", out var numProp) ? numProp.ToString() : string.Empty;
                if (string.IsNullOrWhiteSpace(epNum)) continue;

                var epUrl = $"{baseAnimeUrl}/{epNum}/";
                var thumb = ep.TryGetProperty("image", out var imgProp) ? imgProp.GetString() : null;
                var coverUrl = !string.IsNullOrWhiteSpace(fallbackCover)
                    ? fallbackCover
                    : (!string.IsNullOrWhiteSpace(thumb) ? $"https://cdn.jkdesa.com/assets/images/animes/video/image/{thumb}" : null);

                var epTag = $"Ep. {epNum}";
                items.Add(new CatalogItem
                {
                    Title = string.IsNullOrWhiteSpace(title) ? epTag : $"{title} — {epTag}",
                    AnimeTitle = title,
                    EpisodeTag = epTag,
                    CoverImageUrl = coverUrl,
                    WebStreamPageUrl = epUrl,
                    ReleaseGroup = "JKAnime",
                    PublishedAt = DateTimeOffset.UtcNow,
                    PublishedDisplay = "JKAnime",
                    IsRecent = true,
                    Category = "JKAnime",
                    PageOrder = items.Count
                });
            }
        }

        // Mostrar episodios más recientes primero
        items.Reverse();
        for (var i = 0; i < items.Count; i++)
        {
            items[i].PageOrder = i;
        }
        return items;
    }

    private static List<CatalogItem> ParseLatestEpisodes(string html, string origin)
    {
        var items = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in HomeEpisodeCardRegex().Matches(html))
        {
            var href = m.Groups["href"].Value.Trim();
            var fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? href : $"{origin}{href}";
            if (!seen.Add(fullUrl)) continue;

            var animePic = m.Groups["animepic"].Value.Trim();
            var srcPic = m.Groups["src"].Value.Trim();
            var cover = !string.IsNullOrWhiteSpace(animePic) ? animePic : srcPic;
            var alt = WebUtility.HtmlDecode(m.Groups["alt"].Value).Trim();
            var badgeEp = WebUtility.HtmlDecode(m.Groups["ep"].Value).Trim();

            var epNumMatch = Regex.Match(badgeEp, @"(\d+(?:\.\d+)?)");
            var epNum = epNumMatch.Success ? epNumMatch.Groups[1].Value : "";
            var cleanTitle = Regex.Replace(alt, @"\s*-\s*\d+(?:\.\d+)?\s*$", "").Trim();
            if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = alt;

            var epTag = !string.IsNullOrWhiteSpace(epNum) ? $"Ep. {epNum}" : null;

            items.Add(new CatalogItem
            {
                Title = !string.IsNullOrWhiteSpace(epTag) ? $"{cleanTitle} — {epTag}" : cleanTitle,
                AnimeTitle = cleanTitle,
                EpisodeTag = epTag,
                CoverImageUrl = string.IsNullOrWhiteSpace(cover) ? null : cover,
                WebStreamPageUrl = fullUrl,
                ReleaseGroup = "JKAnime",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-items.Count),
                PublishedDisplay = "Reciente · JKAnime",
                IsRecent = true,
                Category = "JKAnime",
                PageOrder = items.Count
            });
        }

        return items;
    }

    private static List<(string Title, string Url, string? CoverUrl)> ParseSearchAnimes(string html, string origin)
    {
        var list = new List<(string, string, string?)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in SearchAnimeCardRegex().Matches(html))
        {
            var href = m.Groups["href"].Value.Trim();
            var fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? href : $"{origin}{href}";
            if (!seen.Add(fullUrl)) continue;

            var cover = m.Groups["cover"].Value.Trim();
            var title = WebUtility.HtmlDecode(StripTags(m.Groups["title"].Value)).Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;

            list.Add((title, fullUrl, string.IsNullOrWhiteSpace(cover) ? null : cover));
        }

        return list;
    }

    private async Task<string> GetHtmlAsync(string url, string referer, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        req.Headers.TryAddWithoutValidation("Accept-Language", "es-ES,es;q=0.9,en;q=0.8");
        req.Headers.TryAddWithoutValidation("Referer", referer);

        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static async Task<(string Html, CookieContainer Cookies)> GetHtmlWithCookiesAsync(string url, string referer, CancellationToken ct)
    {
        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = cookies,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        req.Headers.TryAddWithoutValidation("Accept-Language", "es-ES,es;q=0.9,en;q=0.8");
        req.Headers.TryAddWithoutValidation("Referer", referer);

        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var html = await resp.Content.ReadAsStringAsync(ct);
        return (html, cookies);
    }

    private static string StripTags(string html)
        => Regex.Replace(html, "<[^>]+>", " ");

    [GeneratedRegex(@"var\s+servers\s*=\s*(\[.*?\]);", RegexOptions.Singleline)]
    private static partial Regex ServersJsonRegex();

    [GeneratedRegex(@"data-id=[""'](\d+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex AnimeDataIdRegex();

    [GeneratedRegex(@"<meta\s+name=[""']csrf-token[""']\s+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex CsrfTokenRegex();

    [GeneratedRegex(@"<h[123][^>]*>(.*?)</h[123]>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnimeTitleRegex();

    [GeneratedRegex(@"<div[^>]+class=""card ml-2 mr-2""[^>]*>\s*<a[^>]+href=""(?<href>[^""]+)""[^>]*>\s*<div[^>]+class=""d-thumb""[^>]*>\s*<img[^>]+src=""(?<src>[^""]*)""[^>]*?(?:data-animepic=""(?<animepic>[^""]*)"")?[^>]*?alt=""(?<alt>[^""]*)""[^>]*>.*?<span[^>]+class=""badge badge-primary""[^>]*>(?<ep>[^<]*)</span>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HomeEpisodeCardRegex();

    [GeneratedRegex(@"<div[^>]+class=""anime__item""[^>]*>\s*<a[^>]+href=""(?<href>[^""]+)""[^>]*>.*?data-setbg=""(?<cover>[^""]*)"".*?<h5>\s*<a[^>]*>(?<title>.*?)</a>\s*</h5>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SearchAnimeCardRegex();
}
