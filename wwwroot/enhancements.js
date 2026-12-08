(() => {
  "use strict";

  const app = () => window.__animewApp;
  const $ = (id) => document.getElementById(id);
  const escapeHtml = (str) =>
    String(str ?? "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");

  // =========================================================================
  // 1. CATÁLOGO ALFABÉTICO (A-Z)
  // =========================================================================
  let currentAzLetter = "ALL";
  let currentAzPage = 1;
  const azPageSize = 20;
  let azInitialized = false;

  function initAzBar() {
    if (azInitialized) return;
    azInitialized = true;
    const bar = $("azLetterBar");
    const toggleBtn = $("azLetterToggleBtn");
    const toggleLabel = $("azLetterToggleLabel");
    const drawer = $("azLetterDrawer");
    if (!bar) return;

    const updateToggleLabel = (letter) => {
      if (toggleLabel) {
        toggleLabel.textContent = letter === "ALL" ? "Letra: Todos" : `Letra: ${letter}`;
      }
    };

    const setDrawerOpen = (open) => {
      if (!drawer || !toggleBtn) return;
      drawer.classList.toggle("open", open);
      toggleBtn.classList.toggle("open", open);
      toggleBtn.setAttribute("aria-expanded", open ? "true" : "false");
    };

    if (toggleBtn && drawer) {
      toggleBtn.addEventListener("click", () => {
        setDrawerOpen(!drawer.classList.contains("open"));
      });
    }

    const letters = ["ALL", "#", ..."ABCDEFGHIJKLMNOPQRSTUVWXYZ".split("")];
    bar.innerHTML = "";
    updateToggleLabel(currentAzLetter);
    for (const l of letters) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = `az-letter-btn ${l === currentAzLetter ? "active" : ""}`;
      btn.textContent = l === "ALL" ? "Todos" : l;
      btn.addEventListener("click", () => {
        currentAzLetter = l;
        currentAzPage = 1;
        for (const b of bar.querySelectorAll(".az-letter-btn")) b.classList.remove("active");
        btn.classList.add("active");
        updateToggleLabel(l);
        setDrawerOpen(false);
        loadAzCatalog(1);
      });
      bar.appendChild(btn);
    }

    const filterInput = $("azFilterInput");
    if (filterInput) {
      let timer = null;
      filterInput.addEventListener("input", () => {
        clearTimeout(timer);
        timer = setTimeout(() => {
          currentAzPage = 1;
          loadAzCatalog(1);
        }, 280);
      });
    }
  }

  function renderAzPagination(page, totalPages) {
    const bars = [$("azPaginationBarTop"), $("azPaginationBar")].filter(Boolean);
    if (bars.length === 0) return;

    for (const bar of bars) {
      bar.innerHTML = "";
      if (!totalPages || totalPages < 1) continue;

      const makeBtn = (label, targetPage, { active = false, disabled = false } = {}) => {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = `az-page-btn ${active ? "active" : ""}`;
        btn.textContent = label;
        btn.disabled = disabled;
        if (!disabled && !active) {
          btn.addEventListener("click", () => {
            currentAzPage = targetPage;
            loadAzCatalog(targetPage);
            $("azSection")?.scrollIntoView({ behavior: "smooth", block: "start" });
          });
        }
        return btn;
      };

      const addEllipsis = () => {
        const sp = document.createElement("span");
        sp.className = "az-page-ellipsis";
        sp.textContent = "...";
        bar.appendChild(sp);
      };

      bar.appendChild(makeBtn("«", Math.max(1, page - 1), { disabled: page <= 1 }));

      const tokens = [];
      if (totalPages <= 9) {
        for (let i = 1; i <= totalPages; i++) tokens.push(i);
      } else {
        const windowStart = Math.max(2, Math.min(page - 2, totalPages - 5));
        const windowEnd = Math.min(totalPages - 1, Math.max(page + 2, 6));
        tokens.push(1);
        if (windowStart > 2) tokens.push("...");
        for (let i = windowStart; i <= windowEnd; i++) tokens.push(i);
        if (windowEnd < totalPages - 1) tokens.push("...");
        tokens.push(totalPages);
      }

      for (const t of tokens) {
        if (t === "...") addEllipsis();
        else bar.appendChild(makeBtn(String(t), t, { active: t === page }));
      }

      bar.appendChild(makeBtn("»", Math.min(totalPages, page + 1), { disabled: page >= totalPages }));
    }
  }

  async function loadAzCatalog(page = currentAzPage) {
    initAzBar();
    const grid = $("azGrid");
    const badge = $("azCountBadge");
    const pagBar = $("azPaginationBar");
    const pagBarTop = $("azPaginationBarTop");
    if (!grid) return;

    currentAzPage = Math.max(1, page || 1);
    const ringCircumference = 263.89;
    grid.innerHTML = `
      <div class="az-loader-wrap">
        <div class="az-loader-ring-box">
          <svg class="az-loader-svg" viewBox="0 0 100 100" aria-hidden="true">
            <circle class="az-loader-track" cx="50" cy="50" r="42" />
            <circle id="azLoaderArc" class="az-loader-arc" cx="50" cy="50" r="42"
              stroke-dasharray="${ringCircumference}" stroke-dashoffset="${ringCircumference}" />
          </svg>
          <img src="assets/animew-icon.png" alt="AnimeW" class="az-loader-logo" />
        </div>
        <div class="az-loader-text">Cargando catálogo... <span id="azLoaderPct">0%</span></div>
      </div>`;
    if (pagBar) pagBar.innerHTML = "";
    if (pagBarTop) pagBarTop.innerHTML = "";

    let progressPct = 4;
    const setLoaderProgress = (pct) => {
      const clamped = Math.max(0, Math.min(100, Math.round(pct)));
      const arc = $("azLoaderArc");
      const pctEl = $("azLoaderPct");
      if (arc) {
        arc.style.strokeDashoffset = String(ringCircumference * (1 - clamped / 100));
      }
      if (pctEl) {
        pctEl.textContent = `${clamped}%`;
      }
    };
    setLoaderProgress(progressPct);
    const progressTimer = setInterval(() => {
      if (progressPct < 92) {
        progressPct += Math.max(1.2, (92 - progressPct) * 0.14);
        setLoaderProgress(progressPct);
      }
    }, 120);

    try {
      const q = ($("azFilterInput")?.value || "").trim();
      const res = await app().api(
        `/api/catalog/alphabetical?letter=${encodeURIComponent(currentAzLetter)}&q=${encodeURIComponent(q)}&page=${currentAzPage}&pageSize=${azPageSize}`
      );
      clearInterval(progressTimer);
      setLoaderProgress(100);
      await new Promise((r) => setTimeout(r, 140));
      const items = res?.items || [];
      const total = Number(res?.total ?? items.length);
      const activePage = Number(res?.page ?? currentAzPage);
      const totalPages = Number(res?.totalPages ?? 1);
      currentAzPage = activePage;

      if (badge) {
        badge.textContent = totalPages > 1
          ? `${total} animes · Pág. ${activePage}/${totalPages}`
          : `${total} animes`;
      }

      grid.innerHTML = "";
      if (items.length === 0) {
        grid.innerHTML = `<div style="color: var(--text-muted); padding: 18px;">No hay animes con ese filtro.</div>`;
        return;
      }

      for (const item of items) {
        grid.appendChild(buildSimplePosterCard(item));
      }
      renderAzPagination(activePage, totalPages);
    } catch (err) {
      clearInterval(progressTimer);
      grid.innerHTML = `<div style="color: var(--danger); padding: 18px;">Error: ${err.message}</div>`;
    }
  }

  function buildSimplePosterCard(item, extraBtn = null) {
    const card = document.createElement("article");
    card.className = "stremio-poster-card";
    card.tabIndex = 0;

    const animeName = item.animeTitle || item.title || "Anime";
    const wrap = document.createElement("div");
    wrap.className = "stremio-poster-wrap";
    if (app()?.gradientForTitle) {
      wrap.style.background = app().gradientForTitle(animeName);
    }

    const fb = document.createElement("div");
    fb.className = "poster-fallback";
    fb.textContent = animeName.slice(0, 2).toUpperCase();
    wrap.appendChild(fb);

    if (item.coverImageUrl) {
      const img = document.createElement("img");
      img.loading = "lazy";
      img.decoding = "async";
      img.src = item.coverImageUrl.startsWith("/api/proxy-image")
        ? item.coverImageUrl
        : `/api/proxy-image?url=${encodeURIComponent(item.coverImageUrl)}`;
      img.alt = animeName;
      img.addEventListener("load", () => fb.remove());
      img.addEventListener("error", () => img.remove());
      wrap.appendChild(img);
    }

    if (item.averageScore) {
      const score = document.createElement("div");
      score.className = "poster-score-pill";
      score.innerHTML = `<svg class="hi-icon" viewBox="0 0 24 24"><polygon points="12 2 15.09 8.26 22 9.27 17 14.14 18.18 21.02 12 17.77 5.82 21.02 7 14.14 2 9.27 8.91 8.26 12 2"/></svg> ${item.averageScore}%`;
      wrap.appendChild(score);
    }

    const foot = document.createElement("div");
    foot.className = "stremio-poster-footer";
    const nm = document.createElement("div");
    nm.className = `stremio-poster-name ${app().fontClassForTitle(animeName)}`;
    nm.textContent = animeName;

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
    openBtn.innerHTML = `<svg class="hi-icon" viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4"/></svg> Capítulos`;
    actions.appendChild(openBtn);
    if (extraBtn) actions.appendChild(extraBtn);
    foot.appendChild(actions);

    card.append(wrap, foot);
    card.addEventListener("click", () => {
      app().setItemsIfMissing(item);
      if (app().openAllEpisodesForAnime) {
        app().openAllEpisodesForAnime(item);
      } else {
        app().openMetaDetailsForAnime(animeName);
      }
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
      delBtn.innerHTML = `<svg class="hi-icon" viewBox="0 0 24 24"><path d="M18 6L6 18M6 6l12 12"/></svg>`;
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
      btn.innerHTML = `<svg class="hi-icon" viewBox="0 0 24 24"><path d="M20 6L9 17l-5-5"/></svg> Añadido`;
      setTimeout(() => { btn.textContent = "+ Lista"; }, 1400);
    }
  });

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

  for (const id of ["enhAnime4kToggle", "enhPreloadNextToggle"]) {
    $(id)?.addEventListener("change", async () => {
      const cfg = app().getConfig() || {};
      const updated = await app().api("/api/config/enhancements", {
        method: "POST",
        body: JSON.stringify({
          anime4KEnabled: !!$("enhAnime4kToggle")?.checked,
          audioNormalizerEnabled: !!cfg.audioNormalizerEnabled,
          nightModeAudioEnabled: !!cfg.nightModeAudioEnabled,
          ambilightEnabled: cfg.ambilightEnabled ?? true,
          preloadNextEpisodeEnabled: !!$("enhPreloadNextToggle")?.checked
        })
      });
      app().setConfig(updated);
    });
  }

  $("openSettingsBtn")?.addEventListener("click", () => {
    const cfg = app().getConfig() || {};
    if ($("autoCleanDaysInput")) $("autoCleanDaysInput").value = cfg.autoCleanWatchedDays ?? 0;
    if ($("tgAutoBackupToggle")) $("tgAutoBackupToggle").checked = !!cfg.autoTelegramBackupEnabled;
    if ($("enhAnime4kToggle")) $("enhAnime4kToggle").checked = !!cfg.anime4KEnabled;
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
      <div style="font-size: 16px; font-weight: 800; color: var(--primary); margin-bottom: 8px;"><svg class="hi-icon" viewBox="0 0 24 24"><rect x="3" y="3" width="18" height="18" rx="3"/><circle cx="8.5" cy="8.5" r="1" fill="currentColor"/><circle cx="15.5" cy="8.5" r="1" fill="currentColor"/><circle cx="15.5" cy="15.5" r="1" fill="currentColor"/><circle cx="8.5" cy="15.5" r="1" fill="currentColor"/><circle cx="12" cy="12" r="1" fill="currentColor"/></svg> ${escapeHtml(title)}</div>
      <button type="button" id="rndOpenPickedBtn" class="btn btn-primary btn-sm">Abrir Ficha</button>
    `;
    $("rndOpenPickedBtn")?.addEventListener("click", () => {
      $("randomPickerModal")?.classList.add("hidden");
      app().setItemsIfMissing(pick);
      if (app().openAllEpisodesForAnime) {
        app().openAllEpisodesForAnime(pick);
      } else {
        app().openMetaDetailsForAnime(title);
      }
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
