namespace AnimeW.Services;

public static class AdBlockService
{
    private static readonly string[] BlockedHosts =
    [
        "popads.net",
        "popcash.net",
        "onclickads.net",
        "propellerads.com",
        "adsterra.com",
        "highperformanceformat.com",
        "topcreativeformat.com",
        "juicyads.com",
        "exoclick.com",
        "realsrv.com",
        "tsyndicate.com",
        "trafficjunky.net",
        "doubleclick.net",
        "googlesyndication.com",
        "googleadservices.com",
        "google-analytics.com",
        "googletagmanager.com",
        "acscdn.com",
        "acint.net",
        "cpmstar.com",
        "mgid.com",
        "outbrain.com",
        "taboola.com",
        "adnxs.com",
        "hilltopads.net",
        "monetag.com",
        "a-ads.com",
        "admaven.com",
        "adskeeper.co.uk",
        "bet365",
        "1xbet",
        "melbet",
        "histats.com",
        "amung.us",
        "yandex.ru/metrika",
        "mc.yandex.ru",
        "aarems.org"
    ];

    public static bool IsAdUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var hostAndPath = $"{uri.Host}{uri.AbsolutePath}";
        foreach (var blocked in BlockedHosts)
        {
            if (hostAndPath.Contains(blocked, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
