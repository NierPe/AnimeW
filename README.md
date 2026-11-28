# AnimeW — Plataforma de Streaming P2P Ligera para Windows

Reproductor de escritorio para Windows estilo plataforma de streaming que permite introducir manualmente cualquier **dirección web (HTML)**, **feed RSS/Atom** o **enlace Magnet**, detecta los torrents disponibles, **prioriza automáticamente las subidas más recientes** y transmite el video en tiempo real sin esperar a que termine la descarga.

## Tecnologías utilizadas (Rápido y ligero en PC)
- **C# / .NET 9 (`net9.0-windows`)**: Ejecución nativa en Windows aprovechando el runtime de `.NET` ya instalado en el sistema.
- **WPF + Microsoft Edge WebView2 nativo**: Ventana nativa ligera sin empaquetar Chromium/Electron.
- **MonoTorrent 3 (`StreamProvider`)**: Descarga secuencial inteligente centrada en las piezas requeridas por el punto de reproducción actual.
- **ASP.NET Core Kestrel (`127.0.0.1`)**: Servidor local con soporte completo `HTTP 206 Partial Content` (`Range` requests) para adelantar/retroceder al instante y conversión automática de subtítulos `.srt`/`.ass` a `WebVTT`.

## Estructura del código fuente
- `AnimeW.csproj` — Definición del proyecto Windows Desktop (`.NET 9`).
- `App.xaml` / `MainWindow.xaml(.cs)` — Ventana nativa oscura e inicialización de `WebView2` y servidor local.
- `Models/StreamModels.cs` — Modelos del catálogo, configuración y telemetría de sesión.
- `Services/FeedDiscoveryService.cs` — Lector genérico de páginas HTML, feeds RSS/Atom/MediaRSS/Torznab y enlaces Magnet con ordenamiento estricto por fecha más reciente.
- `Services/TorrentStreamService.cs` — Motor BitTorrent secuencial, selector de episodios y conversión de subtítulos.
- `Services/SourceStoreService.cs` — Persistencia local de fuentes guardadas (`data/config.json`).
- `Server/LocalApiServer.cs` — API REST local + endpoint de streaming de video por rangos HTTP.
- `wwwroot/` (`index.html`, `styles.css`, `app.js`) — Interfaz tipo plataforma de streaming y reproductor Modo Cine.

## Aviso Legal / Disclaimer
**AnimeW** es un reproductor multimedia y cliente genérico de escritorio para Windows. Esta aplicación **no aloja, indexa, distribuye ni enlaza** contenido audiovisual protegido por derechos de autor. Todas las fuentes web, feeds RSS o enlaces deben ser configurados manualmente por el usuario bajo su propia responsabilidad y conforme a las leyes de su país.

## Cómo ejecutar
```powershell
dotnet run --project AnimeW.csproj
```
