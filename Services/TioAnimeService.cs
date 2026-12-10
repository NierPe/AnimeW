using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class TioAnimeService
{
    private readonly HttpClient _http;
    private readonly AnimeFlvService _extractor;

    public TioAnimeService(HttpClient http, AnimeFlvService extractor)
    {
        _http = http;
        _extractor = extractor;
    }

    public static bool IsTioAnimeUri(Uri uri)
        => uri.Host.Contains("tioanime", StringComparison.OrdinalIgnoreCase) ||
           uri.Host.Contains("tiohentai", StringComparison.OrdinalIgnoreCase);

    private static string GetSiteLabel(string origin)
        => origin.Contains("tiohentai", StringComparison.OrdinalIgnoreCase) ? "TioHentai" : "TioAnime";

    public async Task<CatalogResponse> FetchCatalogAsync(
        Uri baseUri,
        string? rawQuery,
        string? genre = null,
        int page = 1,
        CancellationToken ct = default)
    {
        var origin = $"{baseUri.Scheme}://{baseUri.Authority}";
        var siteLabel = GetSiteLabel(origin);
        var sourceType = siteLabel.ToLowerInvariant();
        var query = rawQuery?.Trim() ?? string.Empty;
        var cleanGenre = genre?.Trim() ?? string.Empty;
        var safePage = Math.Max(1, page);

        if (!string.IsNullOrWhiteSpace(cleanGenre))
        {
            var dirUrl = BuildGenreUrl(origin, cleanGenre, safePage);
            var dirHtml = await GetHtmlAsync(dirUrl, origin, ct);
            var entries = ParseSearchAnimes(dirHtml, origin);
            var genreItems = entries.Select((e, idx) => new CatalogItem
            {
                Title = e.Title,
                AnimeTitle = e.Title,
                CoverImageUrl = e.CoverUrl,
                WebStreamPageUrl = e.Url,
                ReleaseGroup = siteLabel,
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-idx),
                PublishedDisplay = $"Género · {siteLabel}",
                IsRecent = false,
                Category = siteLabel,
                Genres = [cleanGenre],
                PageOrder = idx
            }).ToList();

            return new CatalogResponse
            {
                SourceUrl = dirUrl,
                SourceType = sourceType,
                FeedTitle = $"{siteLabel} · Género: {cleanGenre}",
                AppliedQuery = cleanGenre,
                Items = genreItems
            };
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            if (safePage > 1)
            {
                var dirUrl = $"{origin}/directorio?p={safePage}";
                var dirHtml = await GetHtmlAsync(dirUrl, origin, ct);
                var entries = ParseSearchAnimes(dirHtml, origin);
                var pageItems = entries.Select((e, idx) => new CatalogItem
                {
                    Title = e.Title,
                    AnimeTitle = e.Title,
                    CoverImageUrl = e.CoverUrl,
                    WebStreamPageUrl = e.Url,
                    ReleaseGroup = siteLabel,
                    PublishedAt = DateTimeOffset.UtcNow.AddDays(-safePage * 2).AddMinutes(-idx),
                    PublishedDisplay = $"Catálogo · {siteLabel}",
                    IsRecent = false,
                    Category = siteLabel,
                    PageOrder = idx
                }).ToList();

                return new CatalogResponse
                {
                    SourceUrl = dirUrl,
                    SourceType = sourceType,
                    FeedTitle = $"{siteLabel} · Página {safePage}",
                    AppliedQuery = string.Empty,
                    Items = pageItems
                };
            }

            var html = await GetHtmlAsync(origin, origin, ct);
            var items = ParseLatestEpisodes(html, origin, siteLabel);

            return new CatalogResponse
            {
                SourceUrl = origin,
                SourceType = sourceType,
                FeedTitle = $"{siteLabel} · Últimos Episodios",
                AppliedQuery = string.Empty,
                Items = items
            };
        }

        var searchUrl = $"{origin}/directorio?q={Uri.EscapeDataString(query)}";
        var searchHtml = await GetHtmlAsync(searchUrl, origin, ct);
        var animeEntries = ParseSearchAnimes(searchHtml, origin);

        var episodeItems = new List<CatalogItem>();
        var topAnimes = animeEntries.Take(12).ToList();
        var animeTasks = topAnimes.Select(a => SafeFetchAnimeEpisodesAsync(a, origin, siteLabel, ct)).ToArray();
        var episodeLists = await Task.WhenAll(animeTasks);

        foreach (var list in episodeLists)
        {
            episodeItems.AddRange(list);
        }

        return new CatalogResponse
        {
            SourceUrl = searchUrl,
            SourceType = sourceType,
            FeedTitle = $"{siteLabel} · \"{query}\"",
            AppliedQuery = query,
            Items = episodeItems
        };
    }

    public async Task<AnimeFlvService.ResolvedWebStream> ResolveEpisodeStreamAsync(string pageUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
        {
            throw new ArgumentException("URL de episodio de TioAnime inválida.");
        }

        var origin = $"{pageUri.Scheme}://{pageUri.Authority}";
        var siteLabel = GetSiteLabel(origin);
        var html = await GetHtmlAsync(pageUrl, origin, ct);

        if (pageUri.AbsolutePath.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase) ||
            pageUri.AbsolutePath.StartsWith("/hentai/", StringComparison.OrdinalIgnoreCase))
        {
            var episodes = ParseEpisodesFromAnimePage(html, origin, siteLabel, string.Empty, null);
            if (episodes.Count == 0 || string.IsNullOrWhiteSpace(episodes[0].WebStreamPageUrl))
            {
                throw new InvalidOperationException($"No se encontraron episodios disponibles en {siteLabel}.");
            }
            pageUrl = episodes[0].WebStreamPageUrl!;
            html = await GetHtmlAsync(pageUrl, origin, ct);
        }

        var videosMatch = VideosArrayRegex().Match(html);
        if (!videosMatch.Success)
        {
            throw new InvalidOperationException("No se encontró la lista de servidores de video en TioAnime.");
        }

        var candidates = ParseVideoArray(videosMatch.Groups[1].Value);
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("El episodio de TioAnime no tiene servidores disponibles.");
        }

        var preferredOrder = new[] { "voe", "streamwish", "filemoon", "mp4upload", "okru", "yourupload", "stape", "streamtape" };
        var ordered = candidates
            .OrderBy(c =>
            {
                var idx = Array.FindIndex(preferredOrder, p =>
                    c.Server.Contains(p, StringComparison.OrdinalIgnoreCase) ||
                    c.Url.Contains(p, StringComparison.OrdinalIgnoreCase));
                return idx >= 0 ? idx : 99;
            })
            .ToList();

        var errors = new List<string>();
        foreach (var candidate in ordered)
        {
            if (string.IsNullOrWhiteSpace(candidate.Url)) continue;
            try
            {
                var resolved = await _extractor.TryExtractFromEmbedAsync(candidate.Server, candidate.Url, pageUrl, ct);
                if (resolved is not null)
                {
                    return resolved;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"{candidate.Server}: {ex.Message}");
            }
        }

        throw new InvalidOperationException(
            errors.Count > 0
                ? $"No se pudo extraer un stream directo de TioAnime ({string.Join(" | ", errors.Take(3))})."
                : "No se pudo extraer ningún stream compatible de TioAnime.");
    }

    public async Task<List<AnimeFlvService.ResolvedWebStream>> ResolveAllEpisodeStreamsAsync(string pageUrl, CancellationToken ct, bool prefer720p = false)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
            throw new ArgumentException("URL de episodio de TioAnime inválida.");

        var origin = $"{pageUri.Scheme}://{pageUri.Authority}";
        var siteLabel = GetSiteLabel(origin);
        var html = await GetHtmlAsync(pageUrl, origin, ct);

        if (pageUri.AbsolutePath.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase) ||
            pageUri.AbsolutePath.StartsWith("/hentai/", StringComparison.OrdinalIgnoreCase))
        {
            var episodes = ParseEpisodesFromAnimePage(html, origin, siteLabel, string.Empty, null);
            if (episodes.Count == 0 || string.IsNullOrWhiteSpace(episodes[0].WebStreamPageUrl))
                throw new InvalidOperationException($"No se encontraron episodios disponibles en {siteLabel}.");
            pageUrl = episodes[0].WebStreamPageUrl!;
            html = await GetHtmlAsync(pageUrl, origin, ct);
        }

        var videosMatch = VideosArrayRegex().Match(html);
        if (!videosMatch.Success)
            throw new InvalidOperationException("No se encontró la lista de servidores de video en TioAnime.");

        var candidates = ParseVideoArray(videosMatch.Groups[1].Value);
        if (candidates.Count == 0)
            throw new InvalidOperationException("El episodio de TioAnime no tiene servidores disponibles.");

        var preferredOrder = new[] { "voe", "streamwish", "filemoon", "mp4upload", "okru", "yourupload", "stape", "streamtape" };
        var ordered = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.Url) &&
                        !c.Server.Contains("mega", StringComparison.OrdinalIgnoreCase))
            .OrderBy(c =>
            {
                var idx = Array.FindIndex(preferredOrder, p =>
                    c.Server.Contains(p, StringComparison.OrdinalIgnoreCase) ||
                    c.Url.Contains(p, StringComparison.OrdinalIgnoreCase));
                return idx >= 0 ? idx : 99;
            })
            .Select(c => (c.Server, c.Url, pageUrl))
            .ToList();

        return await _extractor.ResolveAllCandidatesAsync(ordered, "TioAnime", ct, prefer720p);
    }

    private async Task<List<CatalogItem>> SafeFetchAnimeEpisodesAsync(AnimeEntry entry, string origin, string siteLabel, CancellationToken ct)
    {
        try
        {
            var html = await GetHtmlAsync(entry.Url, origin, ct);
            return ParseEpisodesFromAnimePage(html, origin, siteLabel, entry.Title, entry.CoverUrl);
        }
        catch
        {
            return [];
        }
    }

    private static List<CatalogItem> ParseLatestEpisodes(string html, string origin, string siteLabel)
    {
        var items = new List<CatalogItem>();
        var idx = 0;

        foreach (Match m in LatestEpisodeRegex().Matches(html))
        {
            var href = m.Groups["href"].Value.Trim();
            var rawImg = m.Groups["img"].Value.Trim();
            var title = WebUtility.HtmlDecode(m.Groups["title"].Value.Trim());
            if (string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(title)) continue;

            var epMatch = TrailingEpisodeNumRegex().Match(title);
            var epTag = epMatch.Success ? $"Ep. {epMatch.Groups[1].Value}" : null;
            var cleanAnime = epMatch.Success ? title[..epMatch.Index].Trim() : title;

            items.Add(new CatalogItem
            {
                Title = title,
                AnimeTitle = cleanAnime,
                EpisodeTag = epTag,
                CoverImageUrl = string.IsNullOrWhiteSpace(rawImg)
                    ? null
                    : CombineUrl(origin, rawImg).Replace("/uploads/thumbs/", "/uploads/portadas/", StringComparison.OrdinalIgnoreCase),
                WebStreamPageUrl = CombineUrl(origin, href),
                ReleaseGroup = siteLabel,
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-idx),
                PublishedDisplay = $"Reciente · {siteLabel}",
                IsRecent = true,
                Category = siteLabel,
                PageOrder = idx++
            });
        }

        return items;
    }

    private static List<AnimeEntry> ParseSearchAnimes(string html, string origin)
    {
        var list = new List<AnimeEntry>();
        foreach (Match m in SearchAnimeRegex().Matches(html))
        {
            var href = m.Groups["href"].Value.Trim();
            var rawImg = m.Groups["img"].Value.Trim();
            var title = WebUtility.HtmlDecode(m.Groups["title"].Value.Trim());
            if (string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(title)) continue;

            list.Add(new AnimeEntry(
                title,
                CombineUrl(origin, href),
                string.IsNullOrWhiteSpace(rawImg) ? null : CombineUrl(origin, rawImg)));
        }
        return list;
    }

    private static List<CatalogItem> ParseEpisodesFromAnimePage(string html, string origin, string siteLabel, string fallbackTitle, string? fallbackCover)
    {
        var items = new List<CatalogItem>();
        var infoMatch = AnimeInfoRegex().Match(html);
        var slug = string.Empty;
        var animeTitle = fallbackTitle;

        if (infoMatch.Success)
        {
            try
            {
                using var doc = JsonDocument.Parse(infoMatch.Groups[1].Value);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() >= 3)
                {
                    var s = doc.RootElement[1].GetString();
                    var t = doc.RootElement[2].GetString();
                    if (!string.IsNullOrWhiteSpace(s)) slug = s;
                    if (!string.IsNullOrWhiteSpace(t)) animeTitle = t;
                }
            }
            catch
            {
            }
        }

        if (string.IsNullOrWhiteSpace(slug)) return items;

        var epMatch = EpisodesArrayRegex().Match(html);
        if (!epMatch.Success) return items;

        try
        {
            using var doc = JsonDocument.Parse(epMatch.Groups[1].Value);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return items;

            var seenEp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var idx = 0;
            foreach (var ep in doc.RootElement.EnumerateArray())
            {
                var epNum = ep.ToString();
                if (string.IsNullOrWhiteSpace(epNum) || !seenEp.Add(epNum)) continue;

                var epTag = $"Ep. {epNum}";
                items.Add(new CatalogItem
                {
                    Title = $"{animeTitle} - {epTag}",
                    AnimeTitle = animeTitle,
                    EpisodeTag = epTag,
                    CoverImageUrl = fallbackCover,
                    WebStreamPageUrl = $"{origin}/ver/{slug}-{epNum}",
                    ReleaseGroup = siteLabel,
                    PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-idx),
                    PublishedDisplay = siteLabel,
                    IsRecent = idx < 3,
                    Category = siteLabel,
                    PageOrder = idx++
                });
            }
        }
        catch
        {
        }

        return items;
    }

    private static List<VideoCandidate> ParseVideoArray(string jsonArray)
    {
        var list = new List<VideoCandidate>();
        try
        {
            using var doc = JsonDocument.Parse(jsonArray);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 2) continue;
                var server = entry[0].GetString() ?? "";
                var url = entry[1].GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(url))
                {
                    list.Add(new VideoCandidate(server, url));
                }
            }
        }
        catch
        {
        }
        return list;
    }

    private async Task<string> GetHtmlAsync(string url, string? referer, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        if (!string.IsNullOrWhiteSpace(referer))
        {
            req.Headers.TryAddWithoutValidation("Referer", referer);
        }

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static string CombineUrl(string origin, string pathOrUrl)
    {
        if (pathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return pathOrUrl;
        }
        if (pathOrUrl.StartsWith("//", StringComparison.Ordinal))
        {
            return "https:" + pathOrUrl;
        }
        return pathOrUrl.StartsWith('/') ? origin + pathOrUrl : $"{origin}/{pathOrUrl}";
    }

    private static string BuildGenreUrl(string origin, string genreSlug, int page)
    {
        var slug = genreSlug.Trim().ToLowerInvariant();
        if (slug == "gore")
        {
            return $"{origin}/directorio?genero[]=terror&genero[]=seinen&p={page}";
        }
        if (slug == "isekai")
        {
            return $"{origin}/directorio?q=isekai&p={page}";
        }
        return $"{origin}/directorio?genero[]={Uri.EscapeDataString(slug)}&p={page}";
    }

    private sealed record AnimeEntry(string Title, string Url, string? CoverUrl);
    private sealed record VideoCandidate(string Server, string Url);

    [GeneratedRegex(@"<article\s+class=""episode""[^>]*>\s*<a\s+href=""(?<href>[^""]+)""[^>]*>.*?<img[^>]+src=""(?<img>[^""]+)"".*?<h3\s+class=""title""[^>]*>(?<title>[^<]+)</h3>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex LatestEpisodeRegex();

    [GeneratedRegex(@"<article\s+class=""anime""[^>]*>\s*<a\s+href=""(?<href>[^""]+)""[^>]*>.*?<img[^>]+src=""(?<img>[^""]+)"".*?<h3\s+class=""title""[^>]*>(?<title>[^<]+)</h3>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SearchAnimeRegex();

    [GeneratedRegex(@"var\s+anime_info\s*=\s*(\[[^\]]+\])\s*;", RegexOptions.Singleline)]
    private static partial Regex AnimeInfoRegex();

    [GeneratedRegex(@"var\s+episodes\s*=\s*(\[[^\]]+\])\s*;", RegexOptions.Singleline)]
    private static partial Regex EpisodesArrayRegex();

    [GeneratedRegex(@"var\s+videos\s*=\s*(\[\[.*?\]\])\s*;", RegexOptions.Singleline)]
    private static partial Regex VideosArrayRegex();

    [GeneratedRegex(@"\s+(\d+(?:\.\d+)?)$")]
    private static partial Regex TrailingEpisodeNumRegex();
}
