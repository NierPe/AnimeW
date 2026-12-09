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

        var host = uri.Host;
        var hostAndPath = $"{uri.Host}{uri.AbsolutePath}";
        foreach (var blocked in BlockedHosts)
        {
            var entry = blocked.Trim();
            if (entry.Length == 0)
            {
                continue;
            }

            // Entradas con ruta (p. ej. "yandex.ru/metrika") se comparan juntas.
            if (entry.Contains('/'))
            {
                if (hostAndPath.Contains(entry, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                continue;
            }

            // Dominio exacto o subdominio real: evita falsos positivos como
            // "notbet365.com" al bloquear "bet365".
            if (string.Equals(host, entry, StringComparison.OrdinalIgnoreCase) ||
                host.StartsWith(entry + ".", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + entry, StringComparison.OrdinalIgnoreCase) ||
                host.Contains("." + entry + ".", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
