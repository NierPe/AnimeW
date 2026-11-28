using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class BiblioKudoService
{
    private const string RootUrl = "https://bibliokudo.wixsite.com/bibliokudo";

    private static readonly (int StartEp, int EndEp, string Slug)[] SectionRanges =
    [
        (1, 50, "dc-001-050"),
        (51, 99, "dc-051-099"),
        (100, 199, "100-199-online"),
        (200, 299, "dc-200"),
        (300, 399, "dc-300"),
        (400, 499, "dc-400"),
        (500, 599, "dc-500"),
        (600, 699, "dc-600"),
        (700, 799, "700-799-online"),
        (800, 899, "800-899-online"),
        (900, 999, "900-999-online"),
        (1000, 1099, "1000-online"),
        (1100, 1199, "1100-online"),
        (1200, 1299, "dc-1200")
    ];

    private readonly HttpClient _http;
    private readonly AnimeFlvService _extractor;

    public BiblioKudoService(HttpClient http, AnimeFlvService extractor)
    {
        _http = http;
        _extractor = extractor;
    }

    public static bool IsBiblioKudoUri(Uri uri)
        => uri.Host.Contains("bibliokudo.wixsite.com", StringComparison.OrdinalIgnoreCase);

    public static bool IsDirectEmbedUri(Uri uri)
        => uri.Host.Contains("streamtape", StringComparison.OrdinalIgnoreCase) ||
           uri.Host.Contains("stapadblockuser", StringComparison.OrdinalIgnoreCase);

    public async Task<CatalogResponse> FetchCatalogAsync(
        Uri baseUri,
        string? rawQuery,
        int page = 1,
        CancellationToken ct = default)
    {
        var query = rawQuery?.Trim() ?? string.Empty;
        var safePage = Math.Max(1, page);

        if (!string.IsNullOrWhiteSpace(query))
        {
            if (int.TryParse(query, out var targetEp) && targetEp > 0)
            {
                var range = SectionRanges.FirstOrDefault(r => targetEp >= r.StartEp && targetEp <= r.EndEp);
                var slug = !string.IsNullOrWhiteSpace(range.Slug) ? range.Slug : SectionRanges[0].Slug;
                var startEp = !string.IsNullOrWhiteSpace(range.Slug) ? range.StartEp : 1;
                var url = $"{RootUrl}/{slug}";
                var html = await GetHtmlAsync(url, ct);
                var all = ParseEpisodesFromHtml(html, startEp);
                var filtered = all
                    .Where(i => string.Equals(i.EpisodeTag, $"Ep. {targetEp}", StringComparison.OrdinalIgnoreCase) ||
                                i.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                return new CatalogResponse
                {
                    SourceUrl = url,
                    SourceType = "bibliokudo",
                    FeedTitle = $"BiblioKudo · \"{query}\"",
                    AppliedQuery = query,
                    Items = filtered
                };
            }

            var tasks = SectionRanges.Take(3)
                .Select(async r =>
                {
                    try
                    {
                        var html = await GetHtmlAsync($"{RootUrl}/{r.Slug}", ct);
                        return ParseEpisodesFromHtml(html, r.StartEp);
                    }
                    catch
                    {
                        return [];
                    }
                })
                .ToArray();

            var lists = await Task.WhenAll(tasks);
            var matched = lists
                .SelectMany(x => x)
                .Where(i => i.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            (i.AnimeTitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();

            return new CatalogResponse
            {
                SourceUrl = RootUrl,
                SourceType = "bibliokudo",
                FeedTitle = $"BiblioKudo · \"{query}\"",
                AppliedQuery = query,
                Items = matched
            };
        }

        // Si el usuario pegó una subpágina específica (p. ej. /100-199-online), cargarla directo en página 1
        var pathTrimmed = baseUri.AbsolutePath.Trim('/');
        if (safePage == 1 &&
            !string.IsNullOrWhiteSpace(pathTrimmed) &&
            !pathTrimmed.Equals("bibliokudo", StringComparison.OrdinalIgnoreCase))
        {
            var matchedRange = SectionRanges.FirstOrDefault(r =>
                pathTrimmed.EndsWith(r.Slug, StringComparison.OrdinalIgnoreCase));
            var startEp = !string.IsNullOrWhiteSpace(matchedRange.Slug) ? matchedRange.StartEp : 1;
            var directUrl = baseUri.ToString();
            var html = await GetHtmlAsync(directUrl, ct);
            var items = ParseEpisodesFromHtml(html, startEp);

            return new CatalogResponse
            {
                SourceUrl = directUrl,
                SourceType = "bibliokudo",
                FeedTitle = "BiblioKudo · Detective Conan",
                AppliedQuery = string.Empty,
                Items = items
            };
        }

        var idx = safePage - 1;
        if (idx >= SectionRanges.Length)
        {
            return new CatalogResponse
            {
                SourceUrl = RootUrl,
                SourceType = "bibliokudo",
                FeedTitle = "BiblioKudo · Detective Conan",
                AppliedQuery = string.Empty,
                Items = []
            };
        }

        var sec = SectionRanges[idx];
        var pageUrl = $"{RootUrl}/{sec.Slug}";
        var pageHtml = await GetHtmlAsync(pageUrl, ct);
        var pageItems = ParseEpisodesFromHtml(pageHtml, sec.StartEp);

        return new CatalogResponse
        {
            SourceUrl = pageUrl,
            SourceType = "bibliokudo",
            FeedTitle = $"BiblioKudo · Detective Conan ({sec.StartEp:000}-{sec.EndEp:000})",
            AppliedQuery = string.Empty,
            Items = pageItems
        };
    }

    public async Task<AnimeFlvService.ResolvedWebStream> ResolveEpisodeStreamAsync(string embedUrl, CancellationToken ct)
    {
        var normalized = NormalizeStreamtapeUrl(embedUrl);
        var resolved = await _extractor.TryExtractFromEmbedAsync("Streamtape", normalized, RootUrl, ct);
        if (resolved is not null)
        {
            return resolved;
        }

        throw new InvalidOperationException("No se pudo extraer el video de Streamtape desde BiblioKudo.");
    }

    private static List<CatalogItem> ParseEpisodesFromHtml(string html, int fallbackStartEp)
    {
        var items = new List<CatalogItem>();
        var seenEp = new HashSet<int>();
        var seqOffset = 0;

        foreach (Match m in StreamtapeLinkRegex().Matches(html))
        {
            var rawUrl = WebUtility.HtmlDecode(m.Value);
            var normalizedUrl = NormalizeStreamtapeUrl(rawUrl);

            var lookbackStart = Math.Max(0, m.Index - 2200);
            var chunk = html[lookbackStart..m.Index];
            var textNodes = string.Join(" ",
                TextNodeRegex().Matches(chunk)
                    .Select(t => WebUtility.HtmlDecode(t.Groups[1].Value).Trim())
                    .Where(t => !string.IsNullOrWhiteSpace(t)));

            int epNum = -1;
            string? epTitle = null;

            var titleMatches = NumberedEpisodeRegex().Matches(textNodes);
            if (titleMatches.Count > 0)
            {
                var last = titleMatches[^1];
                if (int.TryParse(last.Groups[1].Value, out var parsedNum) && parsedNum > 0 && parsedNum <= 2000)
                {
                    epNum = parsedNum;
                    epTitle = last.Groups[2].Value.Trim();
                }
            }

            if (epNum <= 0)
            {
                var dcMatch = FileEpisodeNumRegex().Match(rawUrl);
                if (dcMatch.Success && int.TryParse(dcMatch.Groups[1].Value, out var fnNum))
                {
                    epNum = fnNum;
                }
            }

            if (epNum <= 0)
            {
                epNum = fallbackStartEp + seqOffset;
            }

            if (!seenEp.Add(epNum))
            {
                continue;
            }

            seqOffset++;
            var epTag = $"Ep. {epNum}";
            var fullTitle = string.IsNullOrWhiteSpace(epTitle)
                ? $"Detective Conan - {epTag}"
                : $"Detective Conan - {epTag}: {epTitle}";

            items.Add(new CatalogItem
            {
                Title = fullTitle,
                AnimeTitle = "Detective Conan",
                EpisodeTag = epTag,
                WebStreamPageUrl = normalizedUrl,
                ReleaseGroup = "BiblioKudo",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-items.Count),
                PublishedDisplay = "BiblioKudo",
                IsRecent = items.Count < 3,
                Category = "BiblioKudo",
                PageOrder = items.Count
            });
        }

        return items;
    }

    private static string NormalizeStreamtapeUrl(string rawUrl)
    {
        var m = StreamtapeIdRegex().Match(rawUrl);
        return m.Success
            ? $"https://streamtape.com/e/{m.Groups[1].Value}"
            : rawUrl;
    }

    private async Task<string> GetHtmlAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    [GeneratedRegex(@"https?://(?:streamtape\.com|stapadblockuser\.info)/[ev]/[a-zA-Z0-9]+(?:/[^""'\s<>\\]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex StreamtapeLinkRegex();

    [GeneratedRegex(@"/(?:e|v)/([a-zA-Z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StreamtapeIdRegex();

    [GeneratedRegex(@">([^<]+)<", RegexOptions.Singleline)]
    private static partial Regex TextNodeRegex();

    [GeneratedRegex(@"(?:^|\s)(\d{1,4})\.\s+([A-Za-zÁÉÍÓÚÜÑáéíóúüñ0-9¿¡""'\(\)\-:,\.\s]{3,85}?)(?=\s*(?:\[|Enlace|Online|\||$))")]
    private static partial Regex NumberedEpisodeRegex();

    [GeneratedRegex(@"DC_(\d{1,4})_", RegexOptions.IgnoreCase)]
    private static partial Regex FileEpisodeNumRegex();
}
