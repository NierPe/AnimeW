# AGENTS.md — Guía operativa de AnimeW

Este documento es la fuente de verdad para cualquier agente que trabaje en este repositorio.
El usuario habla **español**: comentarios, mensajes de UI, commits y explicaciones deben ir en español.
Antes de tocar código, lee las reglas rápidas y la sección de arquitectura.

---

## 0. Reglas rápidas (no negociables)

1. **No reintroducir aria2c** ni ningún descargador/binario externo obligatorio. El motor HLS es interno.
2. **HLS siempre auto-best**: se elige la variante de mayor `BANDWIDTH` (desempate por resolución).
3. **No romper el emparejamiento del mando Android** (`AnimeW.Android` ↔ PC por LAN).
4. **No añadir avisos morales ni disclaimers** en el código ni en las respuestas.
5. **No abrir la API a la LAN**: todo `/api/*` es solo loopback salvo la allowlist del mando.
6. **No desactivar la validación TLS** ni el guard SSRF (`NetworkSafety`).
7. **Descargas del usuario** van a la carpeta pública de Descargas:
   - Windows: `%USERPROFILE%\Downloads\AnimeW` (respeta la carpeta redirigida del sistema).
   - Android: `Download/AnimeW` (con permiso de almacenamiento); si no, almacenamiento privado de la app.
8. **C# + nullable enabled**. Mantener el estilo existente, `CancellationToken` en IO y escrituras atómicas.
9. **Idioma del proyecto**: español. No traducir la UI a inglés.
10. **No ejecutar la suite completa de tests**: hace peticiones reales a JkAnime y falla por 403. Usar los flags dirigidos.

---

## 1. Qué es AnimeW

Aplicación de streaming tipo plataforma para **Windows** y **Android**.

- El usuario introduce una página HTML, feed RSS/Atom o magnet.
- Se detectan episodios/torrents, se prioriza lo más reciente y se reproduce en streaming.
- El PC actúa como servidor local (Kestrel) y el Android puede emparejarse como **mando remoto**.
- También soporta HLS directo (`.m3u8`), descargas completas y caché local.
- No aloja contenido: solo reproduce fuentes configuradas por el usuario.

---

## 2. Stack y estructura

### Windows (`AnimeW.csproj`)
- `.NET 9` (`net9.0-windows10.0.19041.0`), WPF + WebView2.
- ASP.NET Core Kestrel en `IPAddress.Any:0` (puerto aleatorio por ejecución).
- LibVLCSharp para reproducción nativa; WebGL/Anime4K opcional vía WebView2.
- MonoTorrent 3 para streaming BitTorrent secuencial.
- WTelegramClient para backup/restore opcional en Telegram.

### Android (`AnimeW.Android/AnimeW.Android.csproj`)
- `.NET 10 Android` (`net10.0-android`), WebView + reproductor nativo propio (`NativeVideoView` sobre `MediaPlayer`/`SurfaceView`).
- Servidor HTTP propio en TCP (sin Kestrel) en `AnimeW.Android/LocalApiServer.Android.cs`.
- `MediaExtractor` + `MediaMuxer` para remux TS → MP4 sin ffmpeg.
- Mismo `wwwroot` empaquetado como asset.

### Versión única
`Directory.Build.props` define `<Version>2.6.0</Version>` para **Windows, Android y tests**.
Android usa `$(Version)` en `ApplicationDisplayVersion`; el release por tag sobreescribe `Version` con el tag.
`AutoUpdateService.CurrentVersion` se lee del `AssemblyInformationalVersion`, no está hardcodeada.

### Código compartido
`Models/`, `Services/` y `Server/` se enlazan por `Compile Include` en ambos proyectos.
`AnimeW.Tests` compila ese código compartido con `DefineConstants=ANDROID`, por lo que sirve para validar rutas Android sin compilar el APK.

### Mapa de archivos importantes

| Archivo | Rol |
|---|---|
| `Server/LocalApiServer.cs` | API REST de Windows (Kestrel), rutas, seguridad LAN, streaming por Range. |
| `AnimeW.Android/LocalApiServer.Android.cs` | Servidor TCP de Android y rutas equivalentes. **Mantener en sync con el de Windows.** |
| `Services/TorrentStreamService.cs` | Ciclo de sesión, torrents, HLS, cola de descargas, estado. |
| `Services/HlsSession.cs` | Motor HLS: master, auto-best, descarga paralela, caché, playlists locales, remux. |
| `Services/NetworkSafety.cs` | Guard SSRF + `SocketsHttpHandler` seguro compartido. |
| `Services/SourceStoreService.cs` | Config, historial, biblioteca, caché y resolución de carpeta de descargas. |
| `Services/FeedDiscoveryService.cs` | Scraping de catálogos/feeds RSS/Atom/Magnet. |
| `Services/AutoUpdateService.cs` | Auto-update desde GitHub y versión actual. |
| `AnimeW.Android/MainActivity.cs` | UI Android, player nativo, permiso de Descargas, puente JS. |
| `AnimeW.Android/TsMp4Remuxer.cs` | Remux nativo TS→MP4; hook `HlsSession.PlatformRemuxHook`. |
| `AnimeW.Android/PcRemoteController.cs` | Descubrimiento y control del PC por LAN. |
| `MainWindow.xaml.cs` | Ventana Windows, WebView2, LibVLC, Anime4K. |
| `wwwroot/` | UI compartida (`index.html`, `styles.css`, `app.js`, `a4k-surface.html`). |
| `AnimeW.Tests/Program.cs` | Tests de integración por flags. |
| `installer.iss` | Instalador Inno Setup (pendiente de limpieza). |

---

## 3. Compilar y ejecutar

### Windows

```powershell
dotnet build AnimeW.csproj -c Debug
dotnet run --project AnimeW.csproj
```

Si la máquina no tiene runtime .NET 9 pero sí 10/11:

```powershell
$env:DOTNET_ROLL_FORWARD='LatestMajor'
.\bin\Debug\net9.0-windows10.0.19041.0\animew.exe
```

El puerto es aleatorio. Para descubrirlo:

```powershell
$p = Start-Process .\bin\Debug\net9.0-windows10.0.19041.0\animew.exe -PassThru
Get-NetTCPConnection -OwningProcess $p.Id -State Listen
```

El PIN del mando se obtiene por loopback:

```powershell
Invoke-RestMethod "http://127.0.0.1:<puerto>/api/remote/info"
```

### Android

```powershell
dotnet build AnimeW.Android\AnimeW.Android.csproj -c Release
```

Requiere el workload `android` (`NETSDK1147` si falta). En esta máquina **no está instalado**, así que el APK no se puede compilar aquí. El código compartido se valida con `AnimeW.Tests`.

### Tests dirigidos (obligatorio)

```powershell
dotnet build AnimeW.Tests\AnimeW.Tests.csproj -c Debug

dotnet run --project AnimeW.Tests\AnimeW.Tests.csproj -c Debug --no-build -- --hls-test
dotnet run --project AnimeW.Tests\AnimeW.Tests.csproj -c Debug --no-build -- --hls-route-test
dotnet run --project AnimeW.Tests\AnimeW.Tests.csproj -c Debug --no-build -- --downloads-test
dotnet run --project AnimeW.Tests\AnimeW.Tests.csproj -c Debug --no-build -- --subtitle-test
```

Resultados esperados de referencia:
- `--hls-test`: **9/9** (incluye salida `.mp4` cuando ffmpeg está disponible y fase `done` al remuxear).
- `--hls-route-test`: **15/15** (servidor Android real en proceso, Range, guardar mientras reproduce, descarga por cola).
- `--downloads-test`: **18/18** (cola, cancelación, batch, reinicio del worker, estado/progreso visibles, sin reproducciones fantasma).
- `--subtitle-test`: **11/11** (SRT/ASS/VTT a WebVTT, Latin-1 de respaldo).

`--serve` arranca el servidor de pruebas Android y deja la URL en `ANDROID_SERVER_URL=...`.

Los tests usan `ANIMEW_DOWNLOADS_DIR` apuntando a `%TEMP%\animew-tests-downloads` para no ensuciar la carpeta real del usuario. No quitar ese override.

**Nunca ejecutar el programa sin flag**: intenta catalogar JkAnime en vivo y termina fallando por 403 en la línea ~265.

### GitHub Actions

- `.github/workflows/ci.yml`: build Windows + build Android + los tres tests dirigidos en cada push a `main`/PR. Descarga ffmpeg portable para probar la ruta `.mp4`. **No usa `actions/upload-artifact`**.
- `.github/workflows/release.yml`: se dispara con tags `v*` (ej. `v1.8`, `v1.9.2`). Compila Windows y Android con la **misma versión del tag**, corre los tests, empaqueta ffmpeg y publica directo al GitHub Release (sin artifacts intermedios).
- Assets esperados del release:
  - `AnimeW.vX.Y.win-x64.zip` → actualización portable de Windows (prioridad del updater).
  - `AnimeW-Setup.vX.Y.exe` → instalador Inno Setup.
  - `AnimeW.vX.Y.apk` → actualización Android (el nombre debe contener la versión).
- Los nombres son contrato con `AutoUpdateService`: no renombrar sin ajustar el updater.
- El instalador usa `installer.iss` con rutas relativas y recibe `/DMyAppVersion=<tag>` desde el workflow.
- Firma Android:
  - El keystore **no se commitea** (`AnimeW.Android/animew-release.keystore` está en `.gitignore`).
  - En GitHub vive en secrets: `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASSWORD`, `ANDROID_KEYSTORE_PASSWORD`. El workflow lo reconstruye antes de `Publish Android`.
  - En local, copiar `AnimeW.Android/signing.local.props.example` a `signing.local.props` (ignorado por git) con las claves reales.
  - Sin keystore el build sale sin firmar, así que los PRs de fork no necesitan secrets.
- Antes de crear un tag nuevo: subir `main`, verificar que CI pasó y crear el tag (`git tag vX.Y && git push origin vX.Y`). Un tag ya existente no vuelve a disparar el workflow.
- La versión base unificada es `2.8.0`; el próximo tag debe ser mayor (ej. `v2.9`). Un tag existente no se reutiliza.
- `Directory.Build.props` deriva `AnimeWVersionCode` de `Version` (`major*10000 + minor*100 + patch`); Android lo usa como `ApplicationVersion` cuando no se pasa por línea de comandos. El tag sobreescribe `Version` y el workflow fija `ApplicationVersion` con el mismo cálculo.
- `IncludeSourceRevisionInInformationalVersion=false`: la versión reportada por el updater no lleva `+hash`, así que compara y muestra exactamente el tag.
- El paso **Verify release files** del release falla si `ProductVersion` del binario Windows o `versionName` del APK no coinciden con el tag. Sin eso, el updater puede ofrecer la misma versión en bucle.
- Por pedido explícito del usuario, **no subir artifacts a GitHub Actions**: todo va directo al Release para no consumir el storage gratuito.

---

## 4. Arquitectura de sesión y HLS

### Flujo normal
1. `POST /api/session/start` crea la sesión en `TorrentStreamService`.
2. Si el request trae `directStreamUrl` HLS (`.m3u8`), se crea `HlsSession`.
3. `HlsSession` descarga el master, elige la mejor variante y empieza a bajar segmentos en paralelo (8 workers por defecto, config `hlsDownloadThreads`, rango 2–16).
4. El reproductor recibe una URL local `http://127.0.0.1:<port>/api/hls-local/{sessionId}/master.m3u8`.
5. Los segmentos se sirven desde disco con `Range`; el buffer solo depende del ancho de banda.
6. Al terminar, la caché queda en `CacheDirectory/hls/{sessionId}` y cuenta para la cuota global de caché.
7. "Abrir en reproductor externo" usa el `customPlayerPath` configurado, o busca VLC/mpv en `Program Files`; si no hay ninguno, delega la URL local al manejador del sistema. Pasa el primer subtítulo como `--sub-file`.
8. Si el usuario guarda el capítulo, se reutiliza la caché. Una descarga pura (`downloadOnly`) elimina la caché al finalizar.

### Reglas del motor
- `master.m3u8` → variante auto-best por `BANDWIDTH`, desempate por resolución.
- Soporta `#EXT-X-MEDIA` (audio separado), `#EXT-X-MAP` (fMP4), `#EXT-X-BYTERANGE` y AES-128.
- Escritura atómica `.part` → rename; 3 reintentos por segmento.
- HLS en vivo (`#EXT-X-ENDLIST` ausente) se deriva al proxy en tiempo real; no se cachea.
- La URL local se sirve tanto en Kestrel como en el servidor TCP Android. MIME: `video/mp2t`, `video/mp4`, `audio/aac`, etc.

### Descargas finales
- HLS muxado: TS intermedio en caché → remux a `.mp4`.
  - Windows: ffmpeg `-c copy` si está disponible (`ToolLocatorService.FfmpegPath`). El release descarga y empaqueta `tools\ffmpeg.exe` + `tools\ffprobe.exe`, así el usuario final no configura nada.
  - Android: `MediaExtractor`/`MediaMuxer` vía `HlsSession.PlatformRemuxHook`.
  - Si el remux falla, se conserva el `.ts` reproducible.
- fMP4: init + segmentos → `.mp4` directo.
- Audio separado: Windows remuxea el master local con ffmpeg; Android sin ffmpeg deja carpeta HLS reproducible (caso borde).
- Nunca mostrar el `.ts` intermedio en Descargas.

### Progreso y cola
- La cola se procesa en serie con un worker (`RunDownloadQueueLoopAsync`); al vaciarse, si llegó un elemento durante el cierre, el worker se relanza para no dejar descargas colgadas.
- `DownloadQueueItemDto.State`: `starting` → `downloading` → `remuxing` → `finalizing`. La UI muestra "Remuxeando a MP4…" mientras `HlsSession.Phase == "remuxing"` (segmentos al 100 %, ffmpeg/MediaMuxer trabajando) y "Preparando archivo final…" al cerrar la sesión.
- El porcentaje nunca retrocede a 0 al terminar: la cola conserva el último progreso del elemento activo.
- Velocidad: real, sin inventar. `HlsSession` promedia los bytes de red de los últimos ~1000 ms en una ventana deslizante; las descargas directas miden delta/tiempo cada 300 ms y caen a 0 si no llegan bytes; los torrents usan `Monitor.DownloadRate` de MonoTorrent. La UI muestra el valor tal cual y refresca cada 300 ms mientras hay descarga activa (la fluidez de la barra la da la transición CSS).
- La vista de Descargas no recorre la carpeta en cada tick: solo refresca el listado cuando cambia el elemento activo.

### Buffering
- LibVLC: `:network-caching=3000`.
- hls.js (`wwwroot/a4k-surface.html`): `maxBufferLength=600`, `maxMaxBufferLength=600`, `maxBufferSize=200MB`, `backBufferLength=90`.
- El motor baja el episodio completo de inmediato; no limitar artificialmente el buffer.

---

## 5. Descargas y almacenamiento

### Resolución de carpeta (`SourceStoreService`)
1. `ANIMEW_DOWNLOADS_DIR` (solo tests/portables).
2. `PlatformDownloadsDirectoryProvider` (Android).
3. Windows: carpeta Descargas del usuario desde el Registro (`User Shell Folders`), fallback `%USERPROFILE%\Downloads`; se añade `\AnimeW`.
4. Fallback final: `<DataDirectory>/downloads`.
5. `config.customDownloadsDir` tiene prioridad sobre todo lo anterior si está definido.

### Android
- `Download/AnimeW` cuando hay acceso:
  - API 29: `requestLegacyExternalStorage="true"` + permiso `WRITE_EXTERNAL_STORAGE` en runtime.
  - API 30+: permiso `MANAGE_EXTERNAL_STORAGE` concedido.
- Si no hay permiso: almacenamiento privado de la app.
- El permiso se pide al iniciar la primera descarga: diálogo propio y salto a
  `Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION`. En Android 13+ también se
  solicita `POST_NOTIFICATIONS`.
- Como Android mata el proceso al cambiar `MANAGE_EXTERNAL_STORAGE`, el pedido se guarda
  en `pending-download.json` y se encola al volver de Ajustes o al reiniciar la app.
- Si el usuario elige "Continuar en privado", la descarga se hace en el almacenamiento
  privado sin volver a preguntar en esa sesión.
- Al conceder el permiso, `MainActivity` mueve los capítulos que quedaron en el
  almacenamiento privado a `Download/AnimeW` y refresca la carpeta activa.
- Al volver de Ajustes (`OnResume`) se llama `RefreshDefaultDownloadsDirectoryAsync()`.
- El manifest incluye también `WRITE_EXTERNAL_STORAGE` con `maxSdkVersion=29`.

### Datos y caché
- En desarrollo (hay `AnimeW.csproj` subiendo directorios): `<repo>/data`.
- En producción: `%LOCALAPPDATA%\AnimeW`; Android: almacenamiento privado.
- `data/config.json` es la configuración. Escritura atómica `.tmp` + `File.Replace` con `.bak`.
- `data/cache/hls/{sessionId}`: segmentos HLS.
- `data/cache/streams`: caché de streaming torrent.
- `EnforceCacheQuotaInBackground` excluye la sesión activa para no borrar lo que se está reproduciendo.

---

## 6. Seguridad LAN (no romper)

- El servidor escucha en `IPAddress.Any`, pero todo `/api/*` desde fuera de loopback devuelve 403.
- Allowlist remota: `/api/remote/ping`, `/api/remote/info`, `/api/remote/search`, `/api/remote/play`, `/api/proxy-image`.
- `/api/remote/info` desde LAN solo confirma `{ supported, requiresPin }`; el PIN, IPs y nombre de equipo son solo loopback.
- Peticiones mutantes con `Origin` no loopback se rechazan (CSRF).
- CORS solo se refleja para orígenes loopback y añade `Vary: Origin`.
- Toda descarga/segmento/proxy pasa por `NetworkSafety`:
  - bloquea IPs privadas/reservadas/loopback,
  - valida redirecciones,
  - usa un `SocketsHttpHandler` con `ConnectCallback` seguro,
  - no desactiva validación TLS.
- El mando Android se apoya en descubrimiento UDP (`ANIMEW_DISCOVER_V1`) y PIN; no abrir endpoints extra sin necesidad.

---

## 7. Android: particularidades

- Player nativo: `NativeVideoView` (MediaPlayer + SurfaceView) reproduce `.ts`; para fMP4 se sirve init + segmentos. No usar `VideoView`: su listener interno llama `getVideoWidth()` sobre un `MediaPlayer` ya liberado y aborta la app.
- El player usa la URL local del servidor propio (`http://127.0.0.1:<port>`), no el proxy del PC.
- `OnDirectStreamReady` decide entre player nativo y WebView.
- Subtítulos en el player nativo: botón `CC` en el OSD abre el selector, descarga el WebVTT del servidor Android y un `TextView` sobre el video muestra la cue activa según `CurrentPosition`.
- El remux TS→MP4 se registra en `MainActivity.OnCreate` con `TsMp4Remuxer.Register()`.
- El servidor TCP debe replicar las rutas nuevas de Kestrel. Si agregas una ruta, actualiza **ambos** servidores.
- Para probar en device real:
  ```powershell
  adb devices
  adb -s R5CWA1BMCWH shell input keyevent KEYCODE_WAKEUP
  adb -s R5CWA1BMCWH shell wm dismiss-keyguard
  ```
  Hay dos dispositivos conectados: usar siempre `-s R5CWA1BMCWH`.

---

## 8. Convenciones de código

- C# con `Nullable` e `ImplicitUsings`; usar `async`/`await` y `ConfigureAwait(false)` en servicios.
- Nombres de clases/métodos en inglés; comentarios y UI en español.
- No sobrecomentar lo obvio. Comentar decisiones no evidentes.
- Preferir `File.Move(..., overwrite: true)` y `.part` para archivos que se publican.
- No bloquear hilos de UI; usar `RunOnUiThread`/`Dispatcher` para tocar vistas.
- Evitar dependencias nuevas si la BCL o la plataforma ya lo resuelven.
- Iconos: Hugeicons (MIT). En web, SVG inline con clase `hi-icon`; en Android, vector drawables `Resources/drawable/hi_*.xml` tintados desde C#. No usar emojis en la UI.
- Mantener compatibilidad con el código compartido entre Windows y Android (`#if ANDROID` solo cuando sea necesario).
- Los commits del repo están en español y describen el cambio funcional; se pushean a `origin/main`.

---

## 9. Deuda técnica conocida / pendientes

1. **Instalador**:
   - `installer.iss` ya usa rutas relativas y recibe la versión por `/DMyAppVersion=...`.
2. **HLS en vivo** no se cachea; se sirve por proxy.
3. **APK Android**: compila localmente con el workload `android` instalado. El CI también lo compila; requiere SDK/JDK del runner.
4. **ffmpeg en Windows**: el release lo empaqueta en `tools/` (descargado por `scripts/fetch-ffmpeg.ps1`). En desarrollo sin ffmpeg, la descarga HLS queda en `.ts`.

---

## 10. Checklist antes de entregar

- [ ] `dotnet build AnimeW.csproj -c Debug` sin errores nuevos.
- [ ] `dotnet build AnimeW.Tests\AnimeW.Tests.csproj -c Debug` sin errores nuevos.
- [ ] `--hls-test`, `--hls-route-test`, `--downloads-test` pasan.
- [ ] Si tocaste rutas de red, probaste el endpoint en Kestrel real y en el servidor Android (`--serve` o tests).
- [ ] No se rompió el pairing del mando ni el gate loopback.
- [ ] Las descargas siguen cayendo en `Downloads/AnimeW` (o en el override configurado).
- [ ] `git status` limpio y commit/push a `origin/main`.

---

## 11. Frases del usuario que definen el producto

- “Las descargas deben ir a la carpeta de downloads en Android y a las descargas del usuario en Windows.”
- “Sin aria2c; HLS para Windows y Android, binarios internos, cero setup.”
- “Que bufferice todo lo que la conexión permita; si se puede cachear el capítulo completo, mejor.”
- “Calidad HLS siempre auto-best.”
- “No rompas el mando Android.”
- “Windows y Android van siempre con el mismo número de versión.”
