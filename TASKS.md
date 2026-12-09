# Tareas de la revisión — 2026-12-09

Lista de trabajo derivada de la revisión completa del repositorio.
Convenciones:

- `[ ]` pendiente
- `[x]` completado y commiteado
- `[~]` cerrado con decisión (no se implementa / se documenta)

Cada subpunto se cierra con su propio commit para mantener el control.
Los commits van en español y se suben a `origin/main`. No se crean tags.

---

## A. Bugs

- [x] **A1. Guard SSRF en descargas directas resueltas por scraper**
  `Services/TorrentStreamService.cs`
  Validar con `NetworkSafety.IsSafePublicHttpUriAsync` la URL resuelta desde una
  página web antes de usarla como stream directo. Las URLs que el usuario pasa a
  mano (`DirectStreamUrl`) no se tocan: el endpoint ya es loopback.
  Hecho: `EnsureScrapedStreamUrlAllowedAsync` + validación en `StartSessionAsync`.

- [x] **A2. Carrera "sesión fantasma" al terminar descarga HLS**
  `Services/TorrentStreamService.cs` (`RunHlsDownloadAsync`)
  `DeleteCache()` se ejecuta antes de cerrar la sesión; un borrado de cientos de
  MB deja `/api/session/status` en `Active=true`. Movido: la sesión se cierra
  primero y la caché se borra en segundo plano. `--hls-route-test` 15/15 en dos
  ejecuciones seguidas.

- [x] **A3. `NormalizeForMatch` mutila palabras con "ep"**
  `Services/TorrentStreamService.cs:1801`
  Ahora quita `ep`/`episodio` solo como token completo; "Deep", "Step" o
  "Leopard" ya no se mutilan.

- [x] **A4. `SanitizeFileName` sin fallback de nombre vacío**
  `Services/TorrentStreamService.cs:1807`
  Ahora genera `AnimeW_<timestamp>` cuando el título queda vacío, igual que
  `HlsSession`.

- [x] **A5. AdBlock por subcadena**
  `Services/AdBlockService.cs`
  Ahora compara host exacto o subdominio real; las entradas con `/` comparan
  host + path. `notbet365.com` ya no se bloquea.

- [x] **A6. Stream de Telegram se corta con lecturas cortas**
  `Services/TelegramService.cs:482`
  Se eliminó el abandono por `bytes.Length < chunkSize`; el bucle sigue hasta
  cubrir `Content-Length` y solo corta en EOF real o falta de progreso.

- [x] **A7. Remux Android limitado a 2 MB por muestra**
  `AnimeW.Android/TsMp4Remuxer.cs`
  El buffer ahora se calcula con `max-input-size` del extractor (mínimo 2 MB,
  tope 64 MB, 8 MB por defecto). No compilable en esta máquina por falta del
  workload `android`; lo valida el CI.

- [x] **A8. Diccionarios de lockout del PIN sin poda**
  `Server/RemoteControlHub.cs`
  `ValidatePin` purga entradas caducadas cuando los diccionarios pasan de 256
  entradas.

- [x] **A9. Cache de artwork/programación no atómica**
  `Services/AnimeArtworkService.cs`
  Ambas cachés se escriben a `.tmp` y se publican con `File.Move(overwrite)`.

- [~] **A10. Storyboard/probe ausente en Android**
  `AnimeW.Android/LocalApiServer.Android.cs:975` devuelve 404 explícito. No lo
  usa la UI (`app.js` no llama a esas rutas), así que se documenta como gap de
  plataforma y no se implementa.

---

## B. Código muerto e incompleto

- [x] **B1. Restaurar respaldo local en Ajustes**
  `wwwroot/index.html`
  Añadida sección "Respaldo de configuración" con `exportBackupBtn`,
  `importBackupBtn` e `importBackupFileInput`. El JS y el backend ya existían en
  Windows y Android.

- [x] **B2. Cerrar código muerto de la UI**
  `wwwroot/app.js`
  Eliminado el bloque de QR LAN (`refreshLanQrInfo`, listeners y los `el`
  `lanQrImg`/`lanUrlInput`/`copyLanUrlBtn`). Los IDs `activeDlSubText`,
  `activeDlBarFill` y `activeDlRing` sí existen: se crean dinámicamente en
  `app.js`.
  Quedan bindings muertos inocuos (con guarda de null) de controles retirados en
  el rediseño: `homeBrandBtn`, `clearSearchBtn`, `lightweightToggleBtn`,
  `refreshBtn`, `qualityChips` y `sortSelect`. No afectan a la UI actual.

- [~] **B3. `installer.iss`**
  Pendiente de limpieza según AGENTS §9.1. Fuera del alcance de esta revisión.

- [~] **B4. APK Android**
  No hay workload `android` en esta máquina; solo se valida el código compartido
  con `AnimeW.Tests`. Lo compila el CI.

- [~] **B5. Suite completa de tests**
  Golpea JkAnime en vivo y falla por 403. La validación son los cuatro flags
  dirigidos documentados en AGENTS.

---

## C. Riesgos menores (revisados, sin cambio de código)

- [~] **C1. Mutex de instancia única sin `ReleaseMutex`**: el proceso libera el
  mutex al salir; aceptable.
- [~] **C2. `EnforceCacheQuotaInBackground` fire-and-forget**: excluye solo la
  sesión activa; riesgo bajo y comportamiento intencional.
- [~] **C3. `RunAutoCleanWatchedOfflineAsync` heurístico**: puede borrar un
  archivo del mismo anime; desactivado por defecto (`AutoCleanWatchedDays = 0`).
- [~] **C4. `async void` en eventos WPF**: patrón esperado en handlers de UI.

---

## D. Validación por tanda

- [x] Compilar Windows (`dotnet build AnimeW.csproj -c Debug`).
- [x] Compilar tests (`dotnet build AnimeW.Tests\AnimeW.Tests.csproj -c Debug`).
- [x] `--hls-test` → 9/9.
- [x] `--hls-route-test` → 15/15 (dos veces seguidas tras A2).
- [x] `--downloads-test` → 18/18.
- [x] `--subtitle-test` → 11/11.

---

## Registro de commits

| Commit | Tarea | Descripción |
|---|---|---|
| `6a082d7` | — | Lista de tareas. |
| `497852a` | base | PIN del mando con CSPRNG y lockout. |
| `7fc140e` | base | Hardening Android (WebView, APK provider, body chunked). |
| `1488a7c` | base | Instancia única. |
| `3c297c8` | base | Rutas escapadas del actualizador. |
| `f0de6eb` | base | Cache-bust de assets (v=257). |
| `a82814c` | A1 | Guard SSRF para streams resueltos por scraper. |
| `188c94e` | A2 | Cierre de sesión antes de borrar la caché HLS. |
| `8a80078` | A3 | `ep`/`episodio` solo como token completo. |
| `c25654d` | A4 | Fallback de nombre de archivo. |
| `d24e1c2` | A5 | AdBlock por host exacto/subdominio. |
| `10af890` | A6 | Telegram sin truncar por bloque corto. |
| `5da9294` | A7 | Buffer de remux según `max-input-size`. |
| `0ded960` | A8 | Poda del lockout de PIN. |
| `b1b553b` | A9 | Caché de artwork/programación atómica. |
| `f8a76cb` | B1 | Respaldo local restaurado en Ajustes. |
| `eef527f` | B2 | Bloque muerto del QR LAN retirado. |
| `-` | D | Validación completa (builds + 4 tests). |
