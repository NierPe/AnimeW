(() => {
  "use strict";

  const app = () => window.__animewApp;
  const $ = (id) => document.getElementById(id);

  // =========================================================================
  // 1. CATÁLOGO ALFABÉTICO (A-Z)
  // =========================================================================
  let currentAzLetter = "ALL";
  let azInitialized = false;

  function initAzBar() {
    if (azInitialized) return;
    azInitialized = true;
    const bar = $("azLetterBar");
    if (!bar) return;

    const letters = ["ALL", "#", ..."ABCDEFGHIJKLMNOPQRSTUVWXYZ".split("")];
    bar.innerHTML = "";
    for (const l of letters) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = `az-letter-btn ${l === currentAzLetter ? "active" : ""}`;
      btn.textContent = l === "ALL" ? "Todos" : l;
      btn.addEventListener("click", () => {
        currentAzLetter = l;
        for (const b of bar.querySelectorAll(".az-letter-btn")) b.classList.remove("active");
        btn.classList.add("active");
        loadAzCatalog();
      });
      bar.appendChild(btn);
    }

    const filterInput = $("azFilterInput");
    if (filterInput) {
      let timer = null;
      filterInput.addEventListener("input", () => {
        clearTimeout(timer);
        timer = setTimeout(loadAzCatalog, 280);
      });
    }
  }

  async function loadAzCatalog() {
    initAzBar();
    const grid = $("azGrid");
    const badge = $("azCountBadge");
    if (!grid) return;

    grid.innerHTML = `<div style="color: var(--text-muted); padding: 18px;">Cargando catálogo alfabético...</div>`;
    try {
      const q = ($("azFilterInput")?.value || "").trim();
      const res = await app().api(`/api/catalog/alphabetical?letter=${encodeURIComponent(currentAzLetter)}&q=${encodeURIComponent(q)}`);
      const items = res?.items || [];
      if (badge) badge.textContent = `${items.length} animes`;

      grid.innerHTML = "";
      if (items.length === 0) {
        grid.innerHTML = `<div style="color: var(--text-muted); padding: 18px;">No hay animes con ese filtro.</div>`;
        return;
      }

      for (const item of items) {
        grid.appendChild(buildSimplePosterCard(item));
      }
    } catch (err) {
      grid.innerHTML = `<div style="color: var(--danger); padding: 18px;">Error: ${err.message}</div>`;
    }
  }

  function buildSimplePosterCard(item, extraBtn = null) {
    const card = document.createElement("article");
    card.className = "stremio-poster-card";
    card.tabIndex = 0;

    const wrap = document.createElement("div");
    wrap.className = "stremio-poster-wrap";
    if (item.coverImageUrl) {
      const img = document.createElement("img");
      img.loading = "lazy";
      img.src = `/api/proxy-image?url=${encodeURIComponent(item.coverImageUrl)}`;
      img.alt = item.animeTitle || item.title;
      wrap.appendChild(img);
    } else {
      const fb = document.createElement("div");
      fb.className = "poster-fallback";
      fb.textContent = (item.animeTitle || item.title || "AW").slice(0, 2).toUpperCase();
      wrap.appendChild(fb);
    }

    if (item.averageScore) {
      const score = document.createElement("div");
      score.className = "poster-score-pill";
      score.textContent = `★ ${(item.averageScore / 10).toFixed(1)}`;
      wrap.appendChild(score);
    }

    const foot = document.createElement("div");
    foot.className = "stremio-poster-footer";
    const nm = document.createElement("div");
    nm.className = `stremio-poster-name ${app().fontClassForTitle(item.animeTitle || item.title)}`;
    nm.textContent = item.animeTitle || item.title;

    const metaParts = [item.releaseGroup || "Anime"];
    if (item.episodeTag) metaParts.push(item.episodeTag);
    if (item.year) metaParts.push(String(item.year));
    const sb = document.createElement("div");
    sb.className = "stremio-poster-sub";
    sb.textContent = metaParts.join(" · ");

    foot.append(nm, sb);

    if (item.synopsis) {
      const syn = document.createElement("p");
      syn.className = "az-card-synopsis";
      syn.textContent = item.synopsis.replace(/<[^>]+>/g, "").trim();
      foot.appendChild(syn);
    }

    const actions = document.createElement("div");
    actions.className = "card-actions";
    const openBtn = document.createElement("button");
    openBtn.type = "button";
    openBtn.className = "btn btn-cr-play btn-xs";
    openBtn.textContent = "▶ Ver / Capítulos";
    actions.appendChild(openBtn);
    if (extraBtn) actions.appendChild(extraBtn);
    foot.appendChild(actions);

    card.append(wrap, foot);
    card.addEventListener("click", () => {
      app().setItemsIfMissing(item);
      app().openMetaDetailsForAnime(item.animeTitle || item.title);
    });
    return card;
  }

  // =========================================================================
  // 2. LISTAS PERSONALIZADAS (PLAYLISTS)
  // =========================================================================
  let activePlaylistId = null;

  function renderPlaylistsView() {
    const cfg = app().getConfig() || {};
    const playlists = cfg.playlists || [];
    const badge = $("playlistsCountBadge");
    const tabsBar = $("playlistTabsBar");
    const grid = $("playlistsGrid");
    if (!tabsBar || !grid) return;

    if (badge) badge.textContent = `${playlists.length} listas`;
    if (!activePlaylistId || !playlists.some((p) => p.id === activePlaylistId)) {
      activePlaylistId = playlists[0]?.id || null;
    }

    tabsBar.innerHTML = "";
    grid.innerHTML = "";

    if (playlists.length === 0) {
      grid.innerHTML = `<div style="color: var(--text-muted); padding: 18px;">Aún no tienes listas personalizadas. Crea una arriba (ej. "Para ver el finde").</div>`;
      return;
    }

    for (const pl of playlists) {
      const wrap = document.createElement("div");
      wrap.style.display = "inline-flex";
      wrap.style.alignItems = "center";
      wrap.style.gap = "4px";

      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = `theme-preset-btn ${pl.id === activePlaylistId ? "active" : ""}`;
      btn.textContent = `${pl.name} (${(pl.items || []).length})`;
      btn.addEventListener("click", () => {
        activePlaylistId = pl.id;
        renderPlaylistsView();
      });

      const delBtn = document.createElement("button");
      delBtn.type = "button";
      delBtn.className = "btn btn-ghost btn-xs";
      delBtn.textContent = "✕";
      delBtn.title = "Eliminar lista";
      delBtn.addEventListener("click", async () => {
        const updated = await app().api(`/api/playlists/${encodeURIComponent(pl.id)}`, { method: "DELETE" });
        app().setConfig(updated);
        renderPlaylistsView();
        syncPlaylistDropdown();
      });

      wrap.append(btn, delBtn);
      tabsBar.appendChild(wrap);
    }

    const active = playlists.find((p) => p.id === activePlaylistId);
    if (!active || !active.items || active.items.length === 0) {
      grid.innerHTML = `<div style="color: var(--text-muted); padding: 18px;">Esta lista está vacía. Abre cualquier anime y pulsa "+ Lista".</div>`;
      return;
    }

    for (const item of active.items) {
      const rmBtn = document.createElement("button");
      rmBtn.type = "button";
      rmBtn.className = "btn btn-ghost btn-xs";
      rmBtn.textContent = "Quitar";
      rmBtn.style.marginTop = "4px";
      rmBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        const updated = await app().api(`/api/playlists/${encodeURIComponent(active.id)}/items?animeTitle=${encodeURIComponent(item.animeTitle)}`, {
          method: "DELETE"
        });
        app().setConfig(updated);
        renderPlaylistsView();
      });
      grid.appendChild(buildSimplePosterCard(item, rmBtn));
    }
  }

  function syncPlaylistDropdown() {
    const sel = $("metaPlaylistSelect");
    if (!sel) return;
    const playlists = app().getConfig()?.playlists || [];
    sel.innerHTML = "";
    if (playlists.length === 0) {
      const opt = document.createElement("option");
      opt.value = "";
      opt.textContent = "Sin listas (crea una en Listas)";
      sel.appendChild(opt);
      return;
    }
    for (const pl of playlists) {
      const opt = document.createElement("option");
      opt.value = pl.id;
      opt.textContent = pl.name;
      sel.appendChild(opt);
    }
  }

  $("createPlaylistBtn")?.addEventListener("click", async () => {
    const inp = $("newPlaylistNameInput");
    const name = (inp?.value || "").trim();
    if (!name) return;
    const updated = await app().api("/api/playlists", {
      method: "POST",
      body: JSON.stringify({ name })
    });
    app().setConfig(updated);
    if (inp) inp.value = "";
    activePlaylistId = updated.playlists?.[updated.playlists.length - 1]?.id || null;
    renderPlaylistsView();
    syncPlaylistDropdown();
  });

  $("addToPlaylistBtn")?.addEventListener("click", async () => {
    const sel = $("metaPlaylistSelect");
    const playlistId = sel?.value;
    const series = app().getActiveMetaSeries();
    if (!playlistId || !series) return;
    const updated = await app().api("/api/playlists/items", {
      method: "POST",
      body: JSON.stringify({
        playlistId,
        item: {
          animeTitle: series.animeTitle,
          status: "plan",
          coverImageUrl: series.coverImageUrl,
          bannerImageUrl: series.bannerImageUrl,
          accentColor: series.accentColor || "#f47521",
          averageScore: series.averageScore,
          year: series.year,
          genres: series.genres || [],
          synopsis: series.synopsis
        }
      })
    });
    app().setConfig(updated);
    const btn = $("addToPlaylistBtn");
    if (btn) {
      btn.textContent = "✓ Añadido";
      setTimeout(() => { btn.textContent = "+ Lista"; }, 1400);
    }
  });

  // =========================================================================
  // 3. WATCH PARTY (WEBSOCKETS)
  // =========================================================================
  let wpSocket = null;
  let wpSuppressSync = false;

  function appendWpChat(sender, text, isSystem = false) {
    const box = $("wpChatMessages");
    if (!box) return;
    const row = document.createElement("div");
    row.style.color = isSystem ? "var(--accent-cyan)" : "#fff";
    row.innerHTML = isSystem
      ? `<em>${escapeHtml(text)}</em>`
      : `<strong style="color: var(--primary);">${escapeHtml(sender)}:</strong> ${escapeHtml(text)}`;
    box.appendChild(row);
    box.scrollTop = box.scrollHeight;
  }

  function escapeHtml(s) {
    return String(s || "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }

  function connectWatchParty(roomCode) {
    if (wpSocket) {
      try { wpSocket.close(); } catch { }
      wpSocket = null;
    }
    const name = ($("wpUserNameInput")?.value || "Otaku").trim();
    const proto = location.protocol === "https:" ? "wss:" : "ws:";
    const url = `${proto}//${location.host}/ws/watchparty?room=${encodeURIComponent(roomCode || "")}&name=${encodeURIComponent(name)}`;
    wpSocket = new WebSocket(url);

    wpSocket.onmessage = (ev) => {
      try {
        const msg = JSON.parse(ev.data);
        if (msg.type === "room_state") {
          if ($("wpRoomCodeInput")) $("wpRoomCodeInput").value = msg.room;
          if ($("wpStatusBadge")) $("wpStatusBadge").textContent = `Sala: ${msg.room}`;
          if ($("wpPeersInfo")) $("wpPeersInfo").textContent = `Conectados (${(msg.peers || []).length}): ${(msg.peers || []).join(", ")}`;
          appendWpChat("", `Conectado a sala ${msg.room}`, true);
        } else if (msg.type === "system") {
          if ($("wpPeersInfo") && msg.peers) $("wpPeersInfo").textContent = `Conectados (${msg.peers.length}): ${msg.peers.join(", ")}`;
          appendWpChat("", msg.text, true);
        } else if (msg.type === "chat") {
          appendWpChat(msg.sender, msg.text, false);
        } else if (msg.type === "sync") {
          const vid = $("webCinemaVideo");
          if (!vid) return;
          wpSuppressSync = true;
          if (msg.streamUrl && vid.src !== msg.streamUrl) {
            vid.src = msg.streamUrl;
          }
          if (typeof msg.position === "number" && Math.abs(vid.currentTime - msg.position) > 1.2) {
            vid.currentTime = msg.position;
          }
          if (msg.isPlaying && vid.paused) vid.play().catch(() => { });
          if (!msg.isPlaying && !vid.paused) vid.pause();
          setTimeout(() => { wpSuppressSync = false; }, 250);
        }
      } catch { }
    };

    wpSocket.onclose = () => {
      if ($("wpStatusBadge")) $("wpStatusBadge").textContent = "Desconectado";
    };
  }

  function sendWpSync(action) {
    if (wpSuppressSync || !wpSocket || wpSocket.readyState !== WebSocket.OPEN) return;
    const vid = $("webCinemaVideo");
    if (!vid) return;
    wpSocket.send(JSON.stringify({
      type: "sync",
      action,
      position: vid.currentTime || 0,
      isPlaying: !vid.paused,
      title: $("webCinemaTitle")?.textContent || "",
      streamUrl: vid.currentSrc || vid.src || ""
    }));
  }

  $("wpCreateRoomBtn")?.addEventListener("click", () => {
    const code = `AW-${Math.floor(1000 + Math.random() * 9000)}`;
    connectWatchParty(code);
  });

  $("wpJoinRoomBtn")?.addEventListener("click", () => {
    const code = ($("wpRoomCodeInput")?.value || "").trim();
    if (!code) return;
    connectWatchParty(code);
  });

  $("wpChatForm")?.addEventListener("submit", (e) => {
    e.preventDefault();
    const inp = $("wpChatInput");
    const text = (inp?.value || "").trim();
    if (!text || !wpSocket || wpSocket.readyState !== WebSocket.OPEN) return;
    wpSocket.send(JSON.stringify({ type: "chat", text }));
    if (inp) inp.value = "";
  });

  // =========================================================================
  // 4. MODO CINE WEB (ANIME4K WEBGL + WEB AUDIO + AMBILIGHT + SEEK PREVIEW)
  // =========================================================================
  let audioCtx = null;
  let audioSource = null;
  let compressorNode = null;
  let nightFilterNode = null;
  let cinemaAnimId = null;
  let activeStoryboard = null;
  let preloadedNext = false;
  let glProgram = null;
  let glTex = null;

  function setupWebAudio(videoEl) {
    if (!audioCtx) {
      const AC = window.AudioContext || window.webkitAudioContext;
      if (!AC) return;
      audioCtx = new AC();
      audioSource = audioCtx.createMediaElementSource(videoEl);
      compressorNode = audioCtx.createDynamicsCompressor();
      compressorNode.threshold.value = -26;
      compressorNode.knee.value = 18;
      compressorNode.ratio.value = 8;
      compressorNode.attack.value = 0.004;
      compressorNode.release.value = 0.25;

      nightFilterNode = audioCtx.createBiquadFilter();
      nightFilterNode.type = "lowpass";
      nightFilterNode.frequency.value = 22000;

      audioSource.connect(compressorNode);
      compressorNode.connect(nightFilterNode);
      nightFilterNode.connect(audioCtx.destination);
    }
    if (audioCtx.state === "suspended") audioCtx.resume().catch(() => { });

    const cfg = app().getConfig() || {};
    if (compressorNode) {
      compressorNode.ratio.value = cfg.audioNormalizerEnabled ? 10 : 1;
      compressorNode.threshold.value = cfg.audioNormalizerEnabled ? -28 : 0;
    }
    if (nightFilterNode) {
      nightFilterNode.frequency.value = cfg.nightModeAudioEnabled ? 3600 : 22000;
    }
  }

  function initAnime4kGl(canvas, video) {
    const gl = canvas.getContext("webgl");
    if (!gl) return null;
    if (!glProgram) {
      const vs = `attribute vec2 aPos; varying vec2 vUv; void main(){ vUv = aPos*0.5+0.5; vUv.y = 1.0 - vUv.y; gl_Position = vec4(aPos,0.0,1.0); }`;
      // Anime4K-inspired adaptive luma sharpening + deblocking shader
      const fs = `
        precision mediump float;
        uniform sampler2D uTex;
        uniform vec2 uStep;
        varying vec2 vUv;
        float luma(vec3 c){ return dot(c, vec3(0.299, 0.587, 0.114)); }
        void main(){
          vec3 c = texture2D(uTex, vUv).rgb;
          vec3 n = texture2D(uTex, vUv + vec2(0.0, -uStep.y)).rgb;
          vec3 s = texture2D(uTex, vUv + vec2(0.0,  uStep.y)).rgb;
          vec3 e = texture2D(uTex, vUv + vec2( uStep.x, 0.0)).rgb;
          vec3 w = texture2D(uTex, vUv + vec2(-uStep.x, 0.0)).rgb;
          float lc = luma(c);
          float avg = (luma(n)+luma(s)+luma(e)+luma(w))*0.25;
          float edge = clamp((lc - avg) * 1.45, -0.18, 0.18);
          gl_FragColor = vec4(clamp(c + edge, 0.0, 1.0), 1.0);
        }`;
      const compile = (type, src) => {
        const sh = gl.createShader(type);
        gl.shaderSource(sh, src);
        gl.compileShader(sh);
        return sh;
      };
      glProgram = gl.createProgram();
      gl.attachShader(glProgram, compile(gl.VERTEX_SHADER, vs));
      gl.attachShader(glProgram, compile(gl.FRAGMENT_SHADER, fs));
      gl.linkProgram(glProgram);
      gl.useProgram(glProgram);

      const buf = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, buf);
      gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
      const loc = gl.getAttribLocation(glProgram, "aPos");
      gl.enableVertexAttribArray(loc);
      gl.vertexAttribPointer(loc, 2, gl.FLOAT, false, 0, 0);

      glTex = gl.createTexture();
      gl.bindTexture(gl.TEXTURE_2D, glTex);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    }
    return gl;
  }

  function renderCinemaFrame() {
    const modal = $("webCinemaModal");
    const vid = $("webCinemaVideo");
    if (!modal || modal.classList.contains("hidden") || !vid) {
      cinemaAnimId = null;
      return;
    }

    const cfg = app().getConfig() || {};
    if (cfg.ambilightEnabled && vid.readyState >= 2) {
      const amb = $("ambilightCanvas");
      if (amb) {
        const ctx = amb.getContext("2d");
        if (ctx) {
          amb.width = 48;
          amb.height = 27;
          ctx.drawImage(vid, 0, 0, 48, 27);
        }
      }
    }

    const a4kCanvas = $("anime4kCanvas");
    if (cfg.anime4KEnabled && a4kCanvas && vid.readyState >= 2 && vid.videoWidth > 0) {
      a4kCanvas.classList.remove("hidden");
      vid.style.opacity = "0";
      vid.style.position = "absolute";
      if (a4kCanvas.width !== vid.videoWidth || a4kCanvas.height !== vid.videoHeight) {
        a4kCanvas.width = vid.videoWidth;
        a4kCanvas.height = vid.videoHeight;
      }
      const gl = initAnime4kGl(a4kCanvas, vid);
      if (gl) {
        gl.viewport(0, 0, a4kCanvas.width, a4kCanvas.height);
        gl.bindTexture(gl.TEXTURE_2D, glTex);
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, vid);
        gl.uniform2f(gl.getUniformLocation(glProgram, "uStep"), 1.0 / a4kCanvas.width, 1.0 / a4kCanvas.height);
        gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
      }
    } else if (a4kCanvas) {
      a4kCanvas.classList.add("hidden");
      vid.style.opacity = "1";
      vid.style.position = "static";
    }

    cinemaAnimId = requestAnimationFrame(renderCinemaFrame);
  }

  function formatSec(sec) {
    if (!isFinite(sec) || sec < 0) return "00:00";
    const m = Math.floor(sec / 60);
    const s = Math.floor(sec % 60);
    return `${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
  }

  async function openWebCinema(streamUrl, title, offlineFileName = null) {
    const modal = $("webCinemaModal");
    const vid = $("webCinemaVideo");
    if (!modal || !vid) return;

    $("webCinemaTitle").textContent = title || "AnimeW · Modo Cine";
    modal.classList.remove("hidden");
    preloadedNext = false;
    activeStoryboard = null;

    if (streamUrl) {
      vid.src = streamUrl;
    }

    // Windows SMTC via WebView2 MediaSession API
    if ("mediaSession" in navigator) {
      navigator.mediaSession.metadata = new MediaMetadata({
        title: title || "AnimeW",
        artist: "AnimeW Streaming",
        artwork: [{ src: "/assets/animew-icon.png", sizes: "512x512", type: "image/png" }]
      });
      navigator.mediaSession.setActionHandler("play", () => vid.play());
      navigator.mediaSession.setActionHandler("pause", () => vid.pause());
    }

    setupWebAudio(vid);
    vid.play().catch(() => { });
    if (!cinemaAnimId) cinemaAnimId = requestAnimationFrame(renderCinemaFrame);

    // Storyboard para Seek Preview
    try {
      const q = offlineFileName ? `?file=${encodeURIComponent(offlineFileName)}` : "";
      const sb = await app().api(`/api/video/storyboard${q}`);
      if (sb && sb.imageUrl) activeStoryboard = sb;
    } catch { }
  }

  $("wpOpenCinemaBtn")?.addEventListener("click", async () => {
    try {
      const st = await app().api("/api/session/status");
      if (st?.active && st.streamUrl) {
        openWebCinema(st.streamUrl, st.title || "Watch Party");
      } else {
        openWebCinema("", "Watch Party · Esperando reproducción");
      }
    } catch {
      openWebCinema("", "Watch Party");
    }
  });

  $("closeWebCinemaBtn")?.addEventListener("click", () => {
    const modal = $("webCinemaModal");
    const vid = $("webCinemaVideo");
    if (vid) vid.pause();
    if (modal) modal.classList.add("hidden");
    if (cinemaAnimId) {
      cancelAnimationFrame(cinemaAnimId);
      cinemaAnimId = null;
    }
  });

  const cinemaVid = $("webCinemaVideo");
  if (cinemaVid) {
    cinemaVid.addEventListener("play", () => {
      $("cinemaPlayPauseBtn").textContent = "⏸";
      sendWpSync("play");
    });
    cinemaVid.addEventListener("pause", () => {
      $("cinemaPlayPauseBtn").textContent = "▶";
      sendWpSync("pause");
    });
    cinemaVid.addEventListener("seeked", () => sendWpSync("seek"));
    cinemaVid.addEventListener("timeupdate", () => {
      const dur = cinemaVid.duration || 0;
      const cur = cinemaVid.currentTime || 0;
      $("cinemaTimeLabel").textContent = `${formatSec(cur)} / ${formatSec(dur)}`;
      if (dur > 0) {
        $("cinemaSeekBar").value = Math.round((cur / dur) * 1000);
        // Pre-carga del siguiente episodio cuando faltan <= 120s
        if (!preloadedNext && dur - cur <= 120 && (app().getConfig()?.preloadNextEpisodeEnabled ?? true)) {
          preloadedNext = true;
          const nextUrl = app().getActiveMetaSeries()?.nextEpisodeTorrentUrl;
          if (nextUrl) {
            app().api("/api/session/prefetch", {
              method: "POST",
              body: JSON.stringify({ torrentUrl: nextUrl })
            }).catch(() => { });
          }
        }
      }
    });
  }

  $("cinemaPlayPauseBtn")?.addEventListener("click", () => {
    if (!cinemaVid) return;
    if (cinemaVid.paused) cinemaVid.play().catch(() => { });
    else cinemaVid.pause();
  });

  $("cinemaSeekBar")?.addEventListener("input", (e) => {
    if (!cinemaVid || !cinemaVid.duration) return;
    cinemaVid.currentTime = (Number(e.target.value) / 1000) * cinemaVid.duration;
  });

  $("cinemaSeekBar")?.addEventListener("mousemove", (e) => {
    const preview = $("cinemaSeekPreview");
    const thumb = $("cinemaPreviewThumb");
    const timeEl = $("cinemaPreviewTime");
    if (!preview || !cinemaVid || !cinemaVid.duration) return;

    const rect = e.target.getBoundingClientRect();
    const pct = Math.max(0, Math.min(1, (e.clientX - rect.left) / rect.width));
    const sec = pct * cinemaVid.duration;
    preview.style.left = `${pct * 100}%`;
    timeEl.textContent = formatSec(sec);

    if (activeStoryboard) {
      const idx = Math.min(activeStoryboard.totalFrames - 1, Math.floor(sec / activeStoryboard.intervalSeconds));
      const col = idx % activeStoryboard.columns;
      const row = Math.floor(idx / activeStoryboard.columns);
      thumb.style.backgroundImage = `url(${activeStoryboard.imageUrl})`;
      thumb.style.backgroundPosition = `-${col * activeStoryboard.thumbWidth}px -${row * activeStoryboard.thumbHeight}px`;
      thumb.style.display = "block";
    } else {
      thumb.style.display = "none";
    }
    preview.classList.remove("hidden");
  });

  $("cinemaSeekBar")?.addEventListener("mouseleave", () => {
    $("cinemaSeekPreview")?.classList.add("hidden");
  });

  $("cinemaFullscreenBtn")?.addEventListener("click", () => {
    const stage = $("webCinemaModal");
    if (!document.fullscreenElement) stage?.requestFullscreen?.().catch(() => { });
    else document.exitFullscreen?.().catch(() => { });
  });

  $("cinemaPartyToggleBtn")?.addEventListener("click", () => {
    $("webCinemaPartyOverlay")?.classList.toggle("hidden");
  });

  async function toggleEnhancement(key, btnId) {
    const cfg = app().getConfig() || {};
    cfg[key] = !cfg[key];
    const updated = await app().api("/api/config/enhancements", {
      method: "POST",
      body: JSON.stringify({
        anime4KEnabled: !!cfg.anime4KEnabled,
        audioNormalizerEnabled: !!cfg.audioNormalizerEnabled,
        nightModeAudioEnabled: !!cfg.nightModeAudioEnabled,
        ambilightEnabled: cfg.ambilightEnabled ?? true,
        preloadNextEpisodeEnabled: cfg.preloadNextEpisodeEnabled ?? true
      })
    });
    app().setConfig(updated);
    $(btnId)?.classList.toggle("active-toggle", !!updated[key]);
    if (cinemaVid) setupWebAudio(cinemaVid);
  }

  $("cinemaAnime4kBtn")?.addEventListener("click", () => toggleEnhancement("anime4KEnabled", "cinemaAnime4kBtn"));
  $("cinemaNormalizerBtn")?.addEventListener("click", () => toggleEnhancement("audioNormalizerEnabled", "cinemaNormalizerBtn"));
  $("cinemaNightBtn")?.addEventListener("click", () => toggleEnhancement("nightModeAudioEnabled", "cinemaNightBtn"));
  $("cinemaAmbilightBtn")?.addEventListener("click", () => toggleEnhancement("ambilightEnabled", "cinemaAmbilightBtn"));

  // =========================================================================
  // 5. AJUSTES: SCRAPERS MODULARES, AUTO-LIMPIEZA, TELEGRAM BACKUP, MEJORAS
  // =========================================================================
  async function loadModularScrapersList() {
    const box = $("modularScrapersList");
    if (!box) return;
    try {
      const res = await app().api("/api/scrapers");
      const list = res?.scrapers || [];
      if (list.length === 0) {
        box.textContent = `Carpeta: ${res?.directory || "data/scrapers"} (sin scrapers personalizados aún)`;
        return;
      }
      box.innerHTML = "";
      for (const s of list) {
        const row = document.createElement("div");
        row.style.display = "flex";
        row.style.justifyContent = "space-between";
        row.style.alignItems = "center";
        row.style.padding = "4px 0";
        row.innerHTML = `<span><strong>${escapeHtml(s.name)}</strong> (${escapeHtml((s.hostPatterns || []).join(", "))})</span>`;
        const del = document.createElement("button");
        del.type = "button";
        del.className = "btn btn-ghost btn-xs";
        del.textContent = "Eliminar";
        del.addEventListener("click", async () => {
          await app().api(`/api/scrapers/${encodeURIComponent(s.id)}`, { method: "DELETE" });
          loadModularScrapersList();
        });
        row.appendChild(del);
        box.appendChild(row);
      }
    } catch { }
  }

  $("reloadScrapersBtn")?.addEventListener("click", async () => {
    await app().api("/api/scrapers/reload", { method: "POST" });
    loadModularScrapersList();
  });

  $("saveModularScraperBtn")?.addEventListener("click", async () => {
    const name = ($("modScraperNameInput")?.value || "").trim();
    const host = ($("modScraperHostInput")?.value || "").trim();
    const browse = ($("modScraperBrowseInput")?.value || "").trim();
    const search = ($("modScraperSearchInput")?.value || "").trim();
    const regex = ($("modScraperRegexInput")?.value || "").trim();
    if (!name || !host || !regex) return;

    await app().api("/api/scrapers", {
      method: "POST",
      body: JSON.stringify({
        name,
        enabled: true,
        baseUrl: browse || `https://${host}`,
        hostPatterns: [host],
        browseUrlTemplate: browse || null,
        searchUrlTemplate: search || null,
        itemRegex: regex
      })
    });
    loadModularScrapersList();
  });

  $("saveAutoCleanBtn")?.addEventListener("click", async () => {
    const days = Number($("autoCleanDaysInput")?.value || 0);
    const cfg = await app().api("/api/cache/cleanup", {
      method: "POST",
      body: JSON.stringify({ autoCleanWatchedDays: days })
    });
    app().setConfig(cfg);
  });

  $("runAutoCleanNowBtn")?.addEventListener("click", async () => {
    const res = await app().api("/api/cache/cleanup/run", { method: "POST" });
    app().refreshDownloads();
    app().showAlert(`Limpieza completada: ${res?.deleted || 0} archivo(s) eliminados.`);
  });

  $("tgBackupNowBtn")?.addEventListener("click", async () => {
    const st = $("tgBackupStatusText");
    if (st) st.textContent = "Subiendo respaldo a Telegram...";
    try {
      const res = await app().api("/api/telegram/backup", { method: "POST" });
      if (st) st.textContent = `Respaldo subido (${new Date(res.lastBackupAt).toLocaleString()}).`;
    } catch (err) {
      if (st) st.textContent = `Error: ${err.message}`;
    }
  });

  $("tgRestoreNowBtn")?.addEventListener("click", async () => {
    const st = $("tgBackupStatusText");
    if (st) st.textContent = "Buscando respaldo en Mensajes Guardados...";
    try {
      const res = await app().api("/api/telegram/restore", { method: "POST" });
      if (res?.config) app().setConfig(res.config);
      if (st) st.textContent = "Respaldo restaurado correctamente.";
    } catch (err) {
      if (st) st.textContent = `Error: ${err.message}`;
    }
  });

  $("tgAutoBackupToggle")?.addEventListener("change", async (e) => {
    const cfg = await app().api("/api/telegram/backup-settings", {
      method: "POST",
      body: JSON.stringify({ autoTelegramBackupEnabled: !!e.target.checked })
    });
    app().setConfig(cfg);
  });

  for (const id of ["enhAnime4kToggle", "enhNormalizerToggle", "enhNightModeToggle", "enhAmbilightToggle", "enhPreloadNextToggle"]) {
    $(id)?.addEventListener("change", async () => {
      const cfg = await app().api("/api/config/enhancements", {
        method: "POST",
        body: JSON.stringify({
          anime4KEnabled: !!$("enhAnime4kToggle")?.checked,
          audioNormalizerEnabled: !!$("enhNormalizerToggle")?.checked,
          nightModeAudioEnabled: !!$("enhNightModeToggle")?.checked,
          ambilightEnabled: !!$("enhAmbilightToggle")?.checked,
          preloadNextEpisodeEnabled: !!$("enhPreloadNextToggle")?.checked
        })
      });
      app().setConfig(cfg);
    });
  }

  $("openSettingsBtn")?.addEventListener("click", () => {
    const cfg = app().getConfig() || {};
    if ($("autoCleanDaysInput")) $("autoCleanDaysInput").value = cfg.autoCleanWatchedDays ?? 0;
    if ($("tgAutoBackupToggle")) $("tgAutoBackupToggle").checked = !!cfg.autoTelegramBackupEnabled;
    if ($("enhAnime4kToggle")) $("enhAnime4kToggle").checked = !!cfg.anime4KEnabled;
    if ($("enhNormalizerToggle")) $("enhNormalizerToggle").checked = !!cfg.audioNormalizerEnabled;
    if ($("enhNightModeToggle")) $("enhNightModeToggle").checked = !!cfg.nightModeAudioEnabled;
    if ($("enhAmbilightToggle")) $("enhAmbilightToggle").checked = cfg.ambilightEnabled ?? true;
    if ($("enhPreloadNextToggle")) $("enhPreloadNextToggle").checked = cfg.preloadNextEpisodeEnabled ?? true;
    loadModularScrapersList();
  });

  // =========================================================================
  // 6. BIG PICTURE + GAMEPAD API
  // =========================================================================
  $("bigPictureToggleBtn")?.addEventListener("click", () => {
    document.body.classList.toggle("big-picture-mode");
    if (document.body.classList.contains("big-picture-mode")) {
      document.documentElement.requestFullscreen?.().catch(() => { });
    } else if (document.fullscreenElement) {
      document.exitFullscreen?.().catch(() => { });
    }
  });

  let gpFocusIndex = -1;
  let gpLastInputAt = 0;

  function pollGamepad() {
    const pads = navigator.getGamepads ? navigator.getGamepads() : [];
    const pad = Array.from(pads || []).find((p) => p && p.connected);
    const now = performance.now();

    if (pad && now - gpLastInputAt > 170) {
      const up = pad.buttons[12]?.pressed || pad.axes[1] < -0.6;
      const down = pad.buttons[13]?.pressed || pad.axes[1] > 0.6;
      const left = pad.buttons[14]?.pressed || pad.axes[0] < -0.6;
      const right = pad.buttons[15]?.pressed || pad.axes[0] > 0.6;
      const btnA = pad.buttons[0]?.pressed;
      const btnB = pad.buttons[1]?.pressed;

      if (up || down || left || right) {
        gpLastInputAt = now;
        const focusables = Array.from(document.querySelectorAll(".stremio-poster-card, .rail-btn, .btn"))
          .filter((el) => el.offsetParent !== null);
        if (focusables.length > 0) {
          for (const el of focusables) el.classList.remove("gamepad-focused");
          const step = down || right ? 1 : -1;
          gpFocusIndex = (gpFocusIndex + step + focusables.length) % focusables.length;
          const target = focusables[gpFocusIndex];
          target.classList.add("gamepad-focused");
          target.scrollIntoView({ block: "nearest", behavior: "smooth" });
        }
      } else if (btnA) {
        gpLastInputAt = now;
        document.querySelector(".gamepad-focused")?.click();
      } else if (btnB) {
        gpLastInputAt = now;
        $("closeMetaDrawerBtn")?.click();
        $("closeSettingsBtn")?.click();
        $("closeRandomPickerBtn")?.click();
        $("closeWebCinemaBtn")?.click();
      }
    }
    requestAnimationFrame(pollGamepad);
  }
  requestAnimationFrame(pollGamepad);

  // =========================================================================
  // 7. SELECTOR ALEATORIO ("¿QUÉ VEO HOY?")
  // =========================================================================
  window.addEventListener("animew:open-random-picker", () => {
    $("randomPickerModal")?.classList.remove("hidden");
    $("rndResultBox")?.classList.add("hidden");
  });

  $("closeRandomPickerBtn")?.addEventListener("click", () => {
    $("randomPickerModal")?.classList.add("hidden");
  });

  $("spinRandomBtn")?.addEventListener("click", () => {
    const cfg = app().getConfig() || {};
    const onlyPlan = !!$("rndOnlyPlanToggle")?.checked;
    const shortOnly = !!$("rndShortOnlyToggle")?.checked;
    const genre = ($("rndGenreSelect")?.value || "").toLowerCase();

    let pool = onlyPlan
      ? (cfg.library || []).filter((i) => i.status === "plan")
      : (app().getItems() || []);

    if (shortOnly) {
      pool = pool.filter((i) => !i.totalEpisodes || i.totalEpisodes <= 12);
    }
    if (genre) {
      pool = pool.filter((i) => (i.genres || []).some((g) => g.toLowerCase().includes(genre)));
    }

    const resBox = $("rndResultBox");
    if (!resBox) return;
    resBox.classList.remove("hidden");

    if (pool.length === 0) {
      resBox.innerHTML = `<p style="color: var(--text-muted);">No hay animes que coincidan con esos filtros.</p>`;
      return;
    }

    const pick = pool[Math.floor(Math.random() * pool.length)];
    const title = pick.animeTitle || pick.title;
    resBox.innerHTML = `
      <div style="font-size: 16px; font-weight: 800; color: var(--primary); margin-bottom: 8px;">✨ ${escapeHtml(title)}</div>
      <button type="button" id="rndOpenPickedBtn" class="btn btn-primary btn-sm">Abrir Ficha</button>
    `;
    $("rndOpenPickedBtn")?.addEventListener("click", () => {
      $("randomPickerModal")?.classList.add("hidden");
      app().setItemsIfMissing(pick);
      app().openMetaDetailsForAnime(title);
    });
  });

  // =========================================================================
  // EVENTOS GLOBALES
  // =========================================================================
  window.addEventListener("animew:nav", (e) => {
    const nav = e.detail?.navName;
    if (nav === "az") loadAzCatalog();
    if (nav === "playlists") renderPlaylistsView();
  });

  // Sincronizar dropdown de listas al abrir el drawer de un anime
  const observer = new MutationObserver(() => {
    const drawer = $("metaDetailsDrawer");
    if (drawer && !drawer.classList.contains("hidden")) {
      syncPlaylistDropdown();
    }
  });
  const drawerEl = $("metaDetailsDrawer");
  if (drawerEl) observer.observe(drawerEl, { attributes: true, attributeFilter: ["class"] });
})();
