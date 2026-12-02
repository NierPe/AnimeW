using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class MonosChinosService
{
    private readonly HttpClient _http;
    private readonly AnimeFlvService _extractor;

    public MonosChinosService(HttpClient http, AnimeFlvService extractor)
    {
        _http = http;
        _extractor = extractor;
    }

    public static bool IsMonosChinosUri(Uri uri)
        => uri.Host.Contains("monoschinos", StringComparison.OrdinalIgnoreCase);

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

        if (!string.IsNullOrWhiteSpace(cleanGenre))
        {
            var dirUrl = $"{origin}/directorio?genero={Uri.EscapeDataString(cleanGenre)}&pag={safePage}";
            var dirHtml = await GetHtmlAsync(dirUrl, origin, ct);
            var entries = ParseSearchAnimes(dirHtml, origin);
            var genreItems = entries.Select((e, idx) => new CatalogItem
            {
                Title = e.Title,
                AnimeTitle = e.Title,
                CoverImageUrl = e.CoverUrl,
                WebStreamPageUrl = e.Url,
                ReleaseGroup = "MonosChinos",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-idx),
                PublishedDisplay = "Género · MonosChinos",
                IsRecent = false,
                Category = "MonosChinos",
                Genres = [cleanGenre],
                PageOrder = idx
            }).ToList();

            return new CatalogResponse
            {
                SourceUrl = dirUrl,
                SourceType = "monoschinos",
                FeedTitle = $"MonosChinos · Género: {cleanGenre}",
                AppliedQuery = cleanGenre,
                Items = genreItems
            };
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            if (safePage > 1)
            {
                var dirUrl = $"{origin}/directorio?pag={safePage}";
                var dirHtml = await GetHtmlAsync(dirUrl, origin, ct);
                var entries = ParseSearchAnimes(dirHtml, origin);
                var pageItems = entries.Select((e, idx) => new CatalogItem
                {
                    Title = e.Title,
                    AnimeTitle = e.Title,
                    CoverImageUrl = e.CoverUrl,
                    WebStreamPageUrl = e.Url,
                    ReleaseGroup = "MonosChinos",
                    PublishedAt = DateTimeOffset.UtcNow.AddDays(-safePage * 2).AddMinutes(-idx),
                    PublishedDisplay = "Catálogo · MonosChinos",
                    IsRecent = false,
                    Category = "MonosChinos",
                    PageOrder = idx
                }).ToList();

                return new CatalogResponse
                {
                    SourceUrl = dirUrl,
                    SourceType = "monoschinos",
                    FeedTitle = $"MonosChinos · Página {safePage}",
                    AppliedQuery = string.Empty,
                    Items = pageItems
                };
            }

            var html = await GetHtmlAsync(origin, origin, ct);
            var items = ParseLatestEpisodes(html, origin);

            return new CatalogResponse
            {
                SourceUrl = origin,
                SourceType = "monoschinos",
                FeedTitle = "MonosChinos · Últimos Episodios",
                AppliedQuery = string.Empty,
                Items = items
            };
        }

        var searchUrl = $"{origin}/directorio?buscar={Uri.EscapeDataString(query)}";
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
            SourceType = "monoschinos",
            FeedTitle = $"MonosChinos · \"{query}\"",
            AppliedQuery = query,
            Items = episodeItems
        };
    }

    public async Task<AnimeFlvService.ResolvedWebStream> ResolveEpisodeStreamAsync(string pageUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
        {
            throw new ArgumentException("URL de episodio de MonosChinos inválida.");
        }

        var origin = $"{pageUri.Scheme}://{pageUri.Authority}";
        var html = await GetHtmlAsync(pageUrl, origin, ct);

        if (pageUri.AbsolutePath.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase))
        {
            var episodes = ParseEpisodesFromAnimePage(html, origin, string.Empty, null);
            if (episodes.Count == 0 || string.IsNullOrWhiteSpace(episodes[0].WebStreamPageUrl))
            {
                throw new InvalidOperationException("No se encontraron episodios disponibles en MonosChinos.");
            }
            pageUrl = episodes[0].WebStreamPageUrl!;
            html = await GetHtmlAsync(pageUrl, origin, ct);
        }

        var encryptMatch = DataEncryptRegex().Match(html);
        if (!encryptMatch.Success)
        {
            throw new InvalidOperationException("No se encontró el identificador de servidores en MonosChinos.");
        }

        var encryptId = encryptMatch.Groups[1].Value.Trim();
        var optHtml = await PostAjaxAsync($"{origin}/ajax_pagination", pageUrl, new Dictionary<string, string>
        {
            ["acc"] = "opt",
            ["i"] = encryptId
        }, ct);

        var candidates = new List<(string ServerName, string EmbedUrl)>();
        foreach (Match m in PlayerButtonRegex().Matches(optHtml))
        {
            var b64 = m.Groups["player"].Value.Trim();
            var serverName = WebUtility.HtmlDecode(StripTags(m.Groups["name"].Value)).Trim();
            if (string.IsNullOrWhiteSpace(b64)) continue;

            string decodedUrl;
            try
            {
                decodedUrl = Encoding.UTF8.GetString(Convert.FromBase64String(b64)).Trim();
            }
            catch
            {
                continue;
            }

            if (!Uri.TryCreate(decodedUrl, UriKind.Absolute, out _)) continue;
            candidates.Add((serverName, decodedUrl));
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("El episodio de MonosChinos no tiene servidores disponibles.");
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
                ? $"No se pudo extraer un stream directo de MonosChinos ({string.Join(" | ", errors.Take(3))})."
                : "No se pudo extraer ningún stream compatible de MonosChinos.");
    }

    private static int ServerPriority(string serverName, string embedUrl)
    {
        var s = $"{serverName} {embedUrl}".ToLowerInvariant();
        if (s.Contains("hls")) return 1;
        if (s.Contains("mp4upload")) return 2;
        if (s.Contains("voe")) return 3;
        if (s.Contains("streamtape")) return 4;
        if (s.Contains("filemoon")) return 5;
        if (s.Contains("streamwish")) return 6;
        if (s.Contains("vidhide")) return 7;
        if (s.Contains("dood")) return 8;
        if (s.Contains("uqload")) return 9;
        if (s.Contains("mixdrop")) return 10;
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
            var html = await GetHtmlAsync(anime.Url, origin, ct);
            return ParseEpisodesFromAnimePage(html, origin, anime.Title, anime.CoverUrl);
        }
        catch
        {
            return [];
        }
    }

    private static List<CatalogItem> ParseEpisodesFromAnimePage(
        string html,
        string origin,
        string fallbackTitle,
        string? fallbackCover)
    {
        var title = fallbackTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            var h1Match = AnimeTitleRegex().Match(html);
            if (h1Match.Success)
            {
                title = WebUtility.HtmlDecode(StripTags(h1Match.Groups[1].Value)).Trim();
            }
        }

        var dtMatch = CapListDtRegex().Match(html);
        if (!dtMatch.Success) return [];

        var tag = dtMatch.Value;
        var totalStr = ExtractAttr(tag, "data-e");
        var slug = ExtractAttr(tag, "data-u");
        if (string.IsNullOrWhiteSpace(slug) || !int.TryParse(totalStr, out var total) || total < 0)
        {
            return [];
        }

        if (total == 0)
        {
            return
            [
                new CatalogItem
                {
                    Title = string.IsNullOrWhiteSpace(title) ? "Especial / Película" : $"{title} — Ep. 1",
                    AnimeTitle = title,
                    EpisodeTag = "Ep. 1",
                    CoverImageUrl = fallbackCover,
                    WebStreamPageUrl = $"{origin}/ver/{slug}/0",
                    ReleaseGroup = "MonosChinos",
                    PublishedAt = DateTimeOffset.UtcNow,
                    PublishedDisplay = "MonosChinos",
                    IsRecent = true,
                    Category = "MonosChinos",
                    PageOrder = 0
                }
            ];
        }

        var items = new List<CatalogItem>(total);
        for (var ep = total; ep >= 1; ep--)
        {
            var epTag = $"Ep. {ep}";
            items.Add(new CatalogItem
            {
                Title = string.IsNullOrWhiteSpace(title) ? epTag : $"{title} — {epTag}",
                AnimeTitle = title,
                EpisodeTag = epTag,
                CoverImageUrl = fallbackCover,
                WebStreamPageUrl = $"{origin}/ver/{slug}/{ep}",
                ReleaseGroup = "MonosChinos",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-(total - ep)),
                PublishedDisplay = "MonosChinos",
                IsRecent = true,
                Category = "MonosChinos",
                PageOrder = total - ep
            });
        }

        return items;
    }

    private static List<CatalogItem> ParseLatestEpisodes(string html, string origin)
    {
        var items = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in HomeEpisodeCardRegex().Matches(html))
        {
            var href = NormalizeUrl(m.Groups["href"].Value.Trim(), origin);
            if (!seen.Add(href)) continue;

            var cover = m.Groups["cover"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(cover)) cover = NormalizeUrl(cover, origin);
            var alt = WebUtility.HtmlDecode(m.Groups["alt"].Value).Trim();
            var epNum = WebUtility.HtmlDecode(m.Groups["ep"].Value).Trim();

            var cleanTitle = Regex.Replace(alt, @"\s*(?:cap[ií]tulo|episodio)\s*\d+(?:\.\d+)?\s*$", "", RegexOptions.IgnoreCase).Trim();
            if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = alt;

            var epTag = !string.IsNullOrWhiteSpace(epNum) ? $"Ep. {epNum}" : null;

            items.Add(new CatalogItem
            {
                Title = !string.IsNullOrWhiteSpace(epTag) ? $"{cleanTitle} — {epTag}" : cleanTitle,
                AnimeTitle = cleanTitle,
                EpisodeTag = epTag,
                CoverImageUrl = string.IsNullOrWhiteSpace(cover) ? null : cover,
                WebStreamPageUrl = href,
                ReleaseGroup = "MonosChinos",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-items.Count),
                PublishedDisplay = "Reciente · MonosChinos",
                IsRecent = true,
                Category = "MonosChinos",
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
            var href = NormalizeUrl(m.Groups["href"].Value.Trim(), origin);
            if (!seen.Add(href)) continue;

            var cover = m.Groups["cover"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(cover)) cover = NormalizeUrl(cover, origin);
            var title = WebUtility.HtmlDecode(StripTags(m.Groups["title"].Value)).Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;

            list.Add((title, href, string.IsNullOrWhiteSpace(cover) ? null : cover));
        }

        return list;
    }

    private static string NormalizeUrl(string raw, string origin)
    {
        if (raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return raw;
        if (raw.StartsWith("./", StringComparison.Ordinal)) return $"{origin}/{raw[2..]}";
        if (raw.StartsWith('/')) return $"{origin}{raw}";
        return $"{origin}/{raw}";
    }

    private static string ExtractAttr(string tag, string attrName)
    {
        var m = Regex.Match(tag, $@"{Regex.Escape(attrName)}=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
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

    private async Task<string> PostAjaxAsync(string url, string referer, Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        req.Headers.TryAddWithoutValidation("Referer", referer);
        req.Content = new FormUrlEncodedContent(form);

        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static string StripTags(string html)
        => Regex.Replace(html, "<[^>]+>", " ");

    [GeneratedRegex(@"data-encrypt=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex DataEncryptRegex();

    [GeneratedRegex(@"data-player=[""'](?<player>[^""']+)[""'][^>]*>(?<name>.*?)</button>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PlayerButtonRegex();

    [GeneratedRegex(@"<section[^>]+id=[""']dt[""'][^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex CapListDtRegex();

    [GeneratedRegex(@"<h1[^>]*>(.*?)</h1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnimeTitleRegex();

    [GeneratedRegex(@"<article[^>]*>\s*<a[^>]+href=""(?<href>[^""]*?/ver/[^""]+)""[^>]*>.*?data-src=""(?<cover>[^""]*)""[^>]*alt=""(?<alt>[^""]*)""[^>]*>.*?<span[^>]+class=""[^""]*episode[^""]*""[^>]*>(?<ep>[^<]*)</span>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HomeEpisodeCardRegex();

    [GeneratedRegex(@"<li[^>]+class=""[^""]*ficha_efecto[^""]*""[^>]*>\s*<a[^>]+href=""(?<href>[^""]*?/anime/[^""]+)""[^>]*>.*?data-src=""(?<cover>[^""]*)""[^>]*>.*?<h3[^>]*>(?<title>.*?)</h3>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SearchAnimeCardRegex();
}
