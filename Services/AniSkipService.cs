using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnimeW.Services;

public sealed partial class AniSkipService
{
    public sealed record SkipWindow(long StartMs, long EndMs);
    public sealed record SkipTimestamps(SkipWindow? Opening, SkipWindow? Ending);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, int?> _malIdCache = new(StringComparer.OrdinalIgnoreCase);

    public AniSkipService(HttpClient http)
    {
        _http = http;
    }

    public async Task<SkipTimestamps?> GetSkipTimesAsync(string? animeTitle, string? episodeTag, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(animeTitle)) return null;
        var epMatch = EpisodeDigitsRegex().Match(episodeTag ?? string.Empty);
        if (!epMatch.Success || !int.TryParse(epMatch.Groups[1].Value, out var epNum) || epNum <= 0)
        {
            return null;
        }

        try
        {
            var malId = await ResolveMalIdAsync(animeTitle.Trim(), ct);
            if (malId is null or <= 0) return null;

            var url = $"https://api.aniskip.com/v2/skip-times/{malId.Value}/{epNum}?types[]=op&types[]=ed&episodeLength=0";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("AnimeW/1.0");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("found", out var foundEl) || foundEl.ValueKind != JsonValueKind.True)
            {
                return null;
            }
            if (!doc.RootElement.TryGetProperty("results", out var resultsEl) || resultsEl.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            SkipWindow? op = null;
            SkipWindow? ed = null;

            foreach (var item in resultsEl.EnumerateArray())
            {
                var skipType = item.TryGetProperty("skipType", out var stEl) ? stEl.GetString() ?? "" : "";
                if (!item.TryGetProperty("interval", out var ivEl)) continue;

                var startSec = ivEl.TryGetProperty("startTime", out var sEl) ? sEl.GetDouble() : 0;
                var endSec = ivEl.TryGetProperty("endTime", out var eEl) ? eEl.GetDouble() : 0;
                if (endSec <= startSec + 5) continue;

                var win = new SkipWindow((long)(startSec * 1000), (long)(endSec * 1000));
                if (skipType.Equals("op", StringComparison.OrdinalIgnoreCase) && op is null) op = win;
                else if (skipType.Equals("ed", StringComparison.OrdinalIgnoreCase) && ed is null) ed = win;
            }

            return (op is null && ed is null) ? null : new SkipTimestamps(op, ed);
        }
        catch
        {
            return null;
        }
    }

    private async Task<int?> ResolveMalIdAsync(string title, CancellationToken ct)
    {
        if (_malIdCache.TryGetValue(title, out var cached))
        {
            return cached;
        }

        try
        {
            var url = $"https://api.jikan.moe/v4/anime?q={Uri.EscapeDataString(title)}&limit=1";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("AnimeW/1.0");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _malIdCache[title] = null;
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var dataEl) &&
                dataEl.ValueKind == JsonValueKind.Array &&
                dataEl.GetArrayLength() > 0 &&
                dataEl[0].TryGetProperty("mal_id", out var idEl) &&
                idEl.TryGetInt32(out var malId))
            {
                _malIdCache[title] = malId;
                return malId;
            }
        }
        catch
        {
        }

        _malIdCache[title] = null;
        return null;
    }

    [GeneratedRegex(@"(\d+)")]
    private static partial Regex EpisodeDigitsRegex();
}
