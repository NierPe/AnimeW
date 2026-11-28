(() => {
  const SAMPLE_OPEN_FEED = "https://framatube.org/feeds/videos.xml?sort=-publishedAt";
  const LIGHT_KEYWORDS_REGEX = /\b(?:x265|hevc|h\.?265|av1|ligero)\b/i;

  const state = {
    config: {
      lastSourceUrl: "",
      torrentProfile: "ultra-fast",
      maxCacheSizeGb: 6,
      savedSources: [],
      continueWatching: [],
      library: []
    },
    activeNav: "board", // board | series | library
    catalog: null,
    items: [],
    nsfwItems: [],
    nsfwPage: 1,
    downloads: [],
    activeQualityFilter: "all",
    activeGenre: "",
    currentPage: 1,
    isLoadingMore: false,
    currentSearchText: "",
    forceLightweight: false,
    sortBy: "recent",
    suggestTimer: null,
    activeMetaSeries: null,
    activeMetaEpisodeFilter: "ALL"
  };

  const el = {
    railBtns: document.querySelectorAll(".rail-btn[data-nav]"),
    homeBrandBtn: document.getElementById("homeBrandBtn"),
    recentHomeBtn: document.getElementById("recentHomeBtn"),
    searchForm: document.getElementById("searchForm"),
    mainSearchInput: document.getElementById("mainSearchInput"),
    searchTypoMirror: document.getElementById("searchTypoMirror"),
    searchSuggestMenu: document.getElementById("searchSuggestMenu"),
    clearSearchBtn: document.getElementById("clearSearchBtn"),
    lightweightToggleBtn: document.getElementById("lightweightToggleBtn"),
    refreshBtn: document.getElementById("refreshBtn"),
    openSettingsBtn: document.getElementById("openSettingsBtn"),

    alertBanner: document.getElementById("alertBanner"),
    emptyState: document.getElementById("emptyState"),
    emptyOpenSettingsBtn: document.getElementById("emptyOpenSettingsBtn"),
    noResultsState: document.getElementById("noResultsState"),
    noResultsText: document.getElementById("noResultsText"),
    resetSearchBtn: document.getElementById("resetSearchBtn"),
    loadingState: document.getElementById("loadingState"),
    loadingTitleFill: document.getElementById("loadingTitleFill"),
    loadingText: document.getElementById("loadingText"),

    librarySection: document.getElementById("librarySection"),
    libraryCountBadge: document.getElementById("libraryCountBadge"),
    libraryGrid: document.getElementById("libraryGrid"),
    downloadsSection: document.getElementById("downloadsSection"),
    downloadsCountBadge: document.getElementById("downloadsCountBadge"),
    downloadsGrid: document.getElementById("downloadsGrid"),
    nsfwSection: document.getElementById("nsfwSection"),
    nsfwCountBadge: document.getElementById("nsfwCountBadge"),
    nsfwGrid: document.getElementById("nsfwGrid"),
    nsfwEmptyMsg: document.getElementById("nsfwEmptyMsg"),
    nsfwLoadMoreBtn: document.getElementById("nsfwLoadMoreBtn"),

    catalogSection: document.getElementById("catalogSection"),
    continueWatchingSection: document.getElementById("continueWatchingSection"),
    continueWatchingRow: document.getElementById("continueWatchingRow"),
    heroBanner: document.getElementById("heroBanner"),
    feedTitleHeading: document.getElementById("feedTitleHeading"),
    itemCountBadge: document.getElementById("itemCountBadge"),
    activeModePill: document.getElementById("activeModePill"),
    qualityChips: document.getElementById("qualityChips"),
    genreSelect: document.getElementById("genreSelect"),
    sortSelect: document.getElementById("sortSelect"),
    catalogGrid: document.getElementById("catalogGrid"),
    loadMoreWrap: document.getElementById("loadMoreWrap"),
    loadMoreBtn: document.getElementById("loadMoreBtn"),

    // Panel MetaDetails + StreamsList (Stremio)
    metaDetailsDrawer: document.getElementById("metaDetailsDrawer"),
    metaDrawerBg: document.getElementById("metaDrawerBg"),
    closeMetaDrawerBtn: document.getElementById("closeMetaDrawerBtn"),
    metaPosterImg: document.getElementById("metaPosterImg"),
    metaSeriesTitle: document.getElementById("metaSeriesTitle"),
    metaBadgesRow: document.getElementById("metaBadgesRow"),
    metaSynopsis: document.getElementById("metaSynopsis"),
    toggleLibraryBtn: document.getElementById("toggleLibraryBtn"),
    metaStreamsSubtitle: document.getElementById("metaStreamsSubtitle"),
    metaEpisodePills: document.getElementById("metaEpisodePills"),
    metaStreamsList: document.getElementById("metaStreamsList"),

    // Modal Opciones
    settingsModal: document.getElementById("settingsModal"),
    closeSettingsBtn: document.getElementById("closeSettingsBtn"),
    settingsSourceForm: document.getElementById("settingsSourceForm"),
    settingsUrlInput: document.getElementById("settingsUrlInput"),
    settingsNameInput: document.getElementById("settingsNameInput"),
    savedSourcesList: document.getElementById("savedSourcesList"),
    loadSampleBtn: document.getElementById("loadSampleBtn"),
    engineSettingsForm: document.getElementById("engineSettingsForm"),
    torrentProfileSelect: document.getElementById("torrentProfileSelect"),
    cacheSizeSelect: document.getElementById("cacheSizeSelect"),
    directMagnetForm: document.getElementById("directMagnetForm"),
    directMagnetInput: document.getElementById("directMagnetInput"),
    autoUpdateForm: document.getElementById("autoUpdateForm"),
    autoUpdateToggle: document.getElementById("autoUpdateToggle"),
    updateFolderInput: document.getElementById("updateFolderInput"),
    checkUpdateNowBtn: document.getElementById("checkUpdateNowBtn"),
    updateStatusText: document.getElementById("updateStatusText"),
    appVersionBadge: document.getElementById("appVersionBadge"),
    welcomeModal: document.getElementById("welcomeModal"),
    welcomeCloseBtn: document.getElementById("welcomeCloseBtn"),
    copyWalletBtn: document.getElementById("copyWalletBtn"),
    supportWalletInput: document.getElementById("supportWalletInput")
  };

  async function api(path, options = {}) {
    const resp = await fetch(path, {
      headers: { "Content-Type": "application/json" },
      ...options
    });
    const data = await resp.json().catch(() => ({}));
    if (!resp.ok) {
      throw new Error(data.error || `Error HTTP ${resp.status}`);
    }
    return data;
  }

  // Expuesto para que MainWindow refresque "Continuar Viendo" al volver del reproductor nativo
  window.refreshAppConfig = async () => {
    try {
      state.config = await api("/api/config");
      await refreshDownloads();
      renderContinueWatching();
      if (state.activeNav === "library") {
        renderLibraryView();
      } else if (state.items.length > 0) {
        renderCatalogView();
      }
    } catch {}
  };

  function showAlert(msg) {
    if (!msg) {
      el.alertBanner.classList.add("hidden");
      el.alertBanner.textContent = "";
      return;
    }
    el.alertBanner.textContent = `⚠ ${msg}`;
    el.alertBanner.classList.remove("hidden");
  }

  function fontClassForTitle(title) {
    let hash = 0;
    const str = (title || "").toUpperCase();
    for (let i = 0; i < str.length; i++) {
      hash = (hash * 31) + str.charCodeAt(i);
    }
    return `anime-font-${Math.abs(hash) % 4}`;
  }

  function cleanDisplayQuery(raw) {
    return (raw || "")
      .replace(LIGHT_KEYWORDS_REGEX, "")
      .replace(/\b(?:1080p|720p|4k|2160p)\b/gi, "")
      .trim();
  }

  function formatMsToClock(ms) {
    const totalSec = Math.max(0, Math.floor((ms || 0) / 1000));
    const m = Math.floor(totalSec / 60);
    const s = totalSec % 60;
    return `${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
  }

  function updateSearchVisualState(isSearchingNow = false) {
    const val = el.mainSearchInput.value;
    if (el.clearSearchBtn) el.clearSearchBtn.classList.toggle("hidden", val.length === 0);

    const hasLightKeyword = LIGHT_KEYWORDS_REGEX.test(val);
    if (el.lightweightToggleBtn) el.lightweightToggleBtn.classList.toggle("active", state.forceLightweight || hasLightKeyword);
    el.searchForm.classList.toggle("searching-active", isSearchingNow);

    const isFocused = document.activeElement === el.mainSearchInput;
    if (val.trim().length > 0 && (isSearchingNow || !isFocused)) {
      const cleanName = cleanDisplayQuery(val) || val.trim();
      el.searchTypoMirror.className = `search-typo-mirror ${fontClassForTitle(cleanName)}`;
      el.searchTypoMirror.textContent = cleanName + ((state.forceLightweight || hasLightKeyword) ? " · x265" : "");
      el.mainSearchInput.classList.add("typo-overlay-mode");
    } else {
      el.searchTypoMirror.textContent = "";
      el.mainSearchInput.classList.remove("typo-overlay-mode");
    }
  }

  function parseTitleMetadata(rawTitle) {
    const tags = [];
    if (/\b2160p|4k\b/i.test(rawTitle)) tags.push("4K");
    else if (/\b1080p\b/i.test(rawTitle)) tags.push("1080p");
    else if (/\b720p\b/i.test(rawTitle)) tags.push("720p");

    if (/\b10[\s\-]?bit|hi10p\b/i.test(rawTitle)) tags.push("10-BIT");
    if (/\bdual[\s\-]?audio|multi[\s\-]?sub|espa[ñn]ol|latino\b/i.test(rawTitle)) tags.push("MULTI/SUB");

    return tags.slice(0, 3);
  }

  function gradientForTitle(title) {
    let hash = 0;
    for (let i = 0; i < title.length; i++) {
      hash = title.charCodeAt(i) + ((hash << 5) - hash);
    }
    const h1 = Math.abs(hash) % 360;
    const h2 = (h1 + 48) % 360;
    return `linear-gradient(135deg, hsla(${h1}, 68%, 27%, 0.95), hsla(${h2}, 72%, 14%, 0.98))`;
  }

  function isAdultSourceUrl(url) {
    return /tiohentai/i.test(url || "");
  }

  function isAdultItem(item) {
    if (!item) return false;
    return /tiohentai/i.test(`${item.releaseGroup || ""} ${item.category || ""} ${item.webStreamPageUrl || ""}`);
  }

  function switchNavigation(navName) {
    state.activeNav = navName;
    for (const b of el.railBtns) {
      b.classList.toggle("active", b.dataset.nav === navName);
    }

    el.catalogSection.classList.add("hidden");
    el.librarySection.classList.add("hidden");
    if (el.downloadsSection) el.downloadsSection.classList.add("hidden");
    if (el.nsfwSection) el.nsfwSection.classList.add("hidden");
    el.emptyState.classList.add("hidden");
    el.noResultsState.classList.add("hidden");

    if (navName === "library") {
      renderLibraryView();
      el.librarySection.classList.remove("hidden");
      return;
    }

    if (navName === "downloads") {
      renderDownloadsView();
      if (el.downloadsSection) el.downloadsSection.classList.remove("hidden");
      return;
    }

    if (navName === "nsfw") {
      if (el.nsfwSection) el.nsfwSection.classList.remove("hidden");
      fetchAndRenderNsfwCatalog();
      return;
    }

    if (state.items.length > 0) {
      el.catalogSection.classList.remove("hidden");
      renderCatalogView();
    } else {
      fetchAndRenderCatalog();
    }
  }

  // =========================================================
  // CONTINUAR VIENDO (Stremio Board)
  // =========================================================
  function renderContinueWatching() {
    const list = state.config.continueWatching || [];
    if (list.length === 0 || state.activeNav !== "board" || state.currentSearchText) {
      el.continueWatchingSection.classList.add("hidden");
      return;
    }

    el.continueWatchingSection.classList.remove("hidden");
    el.continueWatchingRow.innerHTML = "";

    for (const cw of list) {
      const card = document.createElement("div");
      card.className = "continue-card";
      card.style.background = gradientForTitle(cw.animeTitle || cw.title);

      const artSrc = cw.bannerImageUrl || cw.coverImageUrl;
      if (artSrc) {
        const bg = document.createElement("img");
        bg.className = "continue-bg";
        bg.src = artSrc;
        card.appendChild(bg);
      }

      const scrim = document.createElement("div");
      scrim.className = "continue-scrim";
      card.appendChild(scrim);

      const delBtn = document.createElement("button");
      delBtn.className = "continue-remove-btn";
      delBtn.textContent = "✕";
      delBtn.title = "Quitar de Continuar Viendo";
      delBtn.addEventListener("click", async (ev) => {
        ev.stopPropagation();
        state.config = await api(`/api/history/${encodeURIComponent(cw.key)}`, { method: "DELETE" });
        renderContinueWatching();
      });
      card.appendChild(delBtn);

      const info = document.createElement("div");
      info.className = "continue-info";

      const title = document.createElement("div");
      title.className = `continue-anime ${fontClassForTitle(cw.animeTitle || cw.title)}`;
      title.textContent = cw.animeTitle || cw.title;

      const meta = document.createElement("div");
      meta.className = "continue-meta";
      const epPart = cw.episodeTag ? `${cw.episodeTag} · ` : "";
      meta.textContent = `▶ ${epPart}${formatMsToClock(cw.positionMs)} / ${formatMsToClock(cw.durationMs)}`;

      const barTrack = document.createElement("div");
      barTrack.className = "continue-bar-track";
      const barFill = document.createElement("div");
      barFill.className = "continue-bar-fill";
      barFill.style.width = `${Math.min(100, cw.progressPercent || 10)}%`;
      barTrack.appendChild(barFill);

      info.append(title, meta, barTrack);
      card.appendChild(info);

      card.addEventListener("click", async () => {
        if (!cw.torrentUrl && !cw.magnetUri && !cw.webStreamPageUrl && !cw.directStreamUrl) {
          // Entrada antigua sin URL web guardada: buscar por nombre para reanudar
          triggerSearchWithTitle(cw.animeTitle || cw.title, false);
          return;
        }
        startStreamingItem({
          title: cw.title,
          torrentUrl: cw.torrentUrl,
          magnetUri: cw.magnetUri,
          webStreamPageUrl: cw.webStreamPageUrl,
          directStreamUrl: cw.directStreamUrl,
          animeTitle: cw.animeTitle,
          episodeTag: cw.episodeTag,
          coverImageUrl: cw.coverImageUrl,
          bannerImageUrl: cw.bannerImageUrl,
          accentColor: cw.accentColor,
          resumePositionMs: cw.positionMs
        });
      });

      el.continueWatchingRow.appendChild(card);
    }
  }

  // =========================================================
  // MI BIBLIOTECA (Stremio Library)
  // =========================================================
  async function deleteDownloadedFile(fileName) {
    try {
      await api("/api/downloads/delete", {
        method: "POST",
        body: JSON.stringify({ fileName })
      });
      await refreshDownloads();
    } catch (err) {
      showAlert("No se pudo eliminar la descarga: " + err.message);
    }
  }

  async function refreshDownloads() {
    try {
      state.downloads = await api("/api/downloads");
    } catch {
      state.downloads = [];
    }
  }

  function findDownloadedMatch(title) {
    if (!title || !Array.isArray(state.downloads) || state.downloads.length === 0) return null;
    const norm = (s) => (s || "").toLowerCase().replace(/\b(ep|episodio)\b/g, "").replace(/[^a-z0-9]+/g, "");
    const target = norm(title);
    if (!target) return null;
    return state.downloads.find((d) => norm(d.title) === target || norm(d.title).includes(target) || target.includes(norm(d.title))) || null;
  }

  function resolveSafeCoverUrl(url) {
    if (!url) return null;
    if (url.startsWith("/api/proxy-image")) return url;
    if (/animeflv|tioanime|tiohentai/i.test(url)) {
      return `/api/proxy-image?url=${encodeURIComponent(url)}`;
    }
    return url;
  }

  function findCoverForTitle(title) {
    const norm = (s) => (s || "").toLowerCase().replace(/\b(ep|episodio)\b/g, "").replace(/[^a-z0-9]+/g, "");
    const target = norm(title);
    if (!target) return null;
    const all = [...(state.items || []), ...(state.config.continueWatching || []), ...(state.config.library || [])];
    for (const x of all) {
      const k = norm(x.animeTitle || x.title);
      if (k && (target.includes(k) || k.includes(target)) && (x.coverImageUrl || x.bannerImageUrl)) {
        return resolveSafeCoverUrl(x.coverImageUrl || x.bannerImageUrl);
      }
    }
    return null;
  }

  async function renderDownloadsView() {
    if (!el.downloadsGrid) return;
    await refreshDownloads();
    const downloads = state.downloads || [];
    if (el.downloadsCountBadge) {
      el.downloadsCountBadge.textContent = `${downloads.length} capítulo${downloads.length === 1 ? "" : "s"}`;
    }
    el.downloadsGrid.innerHTML = "";

    if (downloads.length === 0) {
      const addBtn = document.createElement("button");
      addBtn.type = "button";
      addBtn.className = "btn btn-secondary";
      addBtn.title = "Ir a Inicio";
      addBtn.style.width = "52px";
      addBtn.style.height = "52px";
      addBtn.style.borderRadius = "14px";
      addBtn.style.fontSize = "24px";
      addBtn.style.fontWeight = "600";
      addBtn.style.color = "var(--primary)";
      addBtn.style.borderColor = "rgba(244, 117, 33, 0.4)";
      addBtn.textContent = "+";
      addBtn.addEventListener("click", () => switchNavigation("board"));
      el.downloadsGrid.appendChild(addBtn);
      return;
    }

    for (const dl of downloads) {
      const card = document.createElement("div");
      card.className = "stremio-poster-card";

      const wrap = document.createElement("div");
      wrap.className = "stremio-poster-wrap";
      wrap.style.background = gradientForTitle(dl.title);

      const cover = findCoverForTitle(dl.title);
      if (cover) {
        const img = document.createElement("img");
        img.src = cover;
        img.addEventListener("error", () => img.remove());
        wrap.appendChild(img);
      }

      const badge = document.createElement("span");
      badge.className = "poster-streams-count";
      badge.style.display = "inline-flex";
      badge.style.alignItems = "center";
      badge.style.gap = "4px";
      badge.innerHTML = `<svg class="glow-icon-sm" style="width:12px;height:12px;stroke:#fff;" viewBox="0 0 24 24"><path d="M12 4v11"/><path d="M7 11l5 5 5-5"/><path d="M4 19h16"/></svg> Capítulo descargado`;
      wrap.appendChild(badge);

      const foot = document.createElement("div");
      foot.className = "stremio-poster-footer";
      const nm = document.createElement("div");
      nm.className = `stremio-poster-name ${fontClassForTitle(dl.title)}`;
      nm.textContent = dl.title;
      const sb = document.createElement("div");
      sb.className = "stremio-poster-sub";
      sb.textContent = `${dl.sizeDisplay} · Sin conexión`;

      const dlActions = document.createElement("div");
      dlActions.className = "card-actions";
      const playOffBtn = document.createElement("button");
      playOffBtn.type = "button";
      playOffBtn.className = "btn btn-cr-play btn-xs";
      playOffBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4"/></svg><span>Ver</span>`;
      playOffBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        await api("/api/downloads/play", {
          method: "POST",
          body: JSON.stringify({ fileName: dl.fileName })
        });
      });

      const delOffBtn = document.createElement("button");
      delOffBtn.type = "button";
      delOffBtn.className = "btn btn-secondary btn-xs btn-lib-active";
      delOffBtn.title = "Borrar de descargados";
      delOffBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polyline points="3 6 5 6 21 6"/><path d="M19 6l-1 14H6L5 6"/><path d="M10 11v6"/><path d="M14 11v6"/><path d="M9 6V4h6v2"/></svg>`;
      delOffBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        await deleteDownloadedFile(dl.fileName);
        renderDownloadsView();
      });

      dlActions.append(playOffBtn, delOffBtn);
      foot.append(nm, sb, dlActions);
      card.append(wrap, foot);
      card.addEventListener("click", async () => {
        await api("/api/downloads/play", {
          method: "POST",
          body: JSON.stringify({ fileName: dl.fileName })
        });
      });
      el.downloadsGrid.appendChild(card);
    }
  }

  function renderLibraryView() {
    const lib = state.config.library || [];
    el.libraryGrid.innerHTML = "";
    el.libraryCountBadge.textContent = `${lib.length} guardado${lib.length === 1 ? "" : "s"}`;

    if (lib.length === 0) {
      const addBtn = document.createElement("button");
      addBtn.type = "button";
      addBtn.className = "btn btn-secondary";
      addBtn.title = "Explorar animes para añadir a Mi Biblioteca";
      addBtn.style.width = "52px";
      addBtn.style.height = "52px";
      addBtn.style.borderRadius = "14px";
      addBtn.style.fontSize = "24px";
      addBtn.style.fontWeight = "600";
      addBtn.style.color = "var(--primary)";
      addBtn.style.borderColor = "rgba(244, 117, 33, 0.4)";
      addBtn.textContent = "+";
      addBtn.addEventListener("click", () => switchNavigation("board"));
      el.libraryGrid.appendChild(addBtn);
      return;
    }

    for (const entry of lib) {
      const card = document.createElement("div");
      card.className = "stremio-poster-card";

      const wrap = document.createElement("div");
      wrap.className = "stremio-poster-wrap";
      wrap.style.background = gradientForTitle(entry.animeTitle);
      const coverSrc = resolveSafeCoverUrl(entry.coverImageUrl) || findCoverForTitle(entry.animeTitle);
      if (coverSrc) {
        const img = document.createElement("img");
        img.src = coverSrc;
        img.addEventListener("error", () => img.remove());
        wrap.appendChild(img);
      }

      if (entry.averageScore) {
        const sc = document.createElement("span");
        sc.className = "poster-score-pill";
        sc.textContent = `★ ${entry.averageScore}%`;
        wrap.appendChild(sc);
      }

      const foot = document.createElement("div");
      foot.className = "stremio-poster-footer";
      const nm = document.createElement("div");
      nm.className = `stremio-poster-name ${fontClassForTitle(entry.animeTitle)}`;
      nm.textContent = entry.animeTitle;
      const sb = document.createElement("div");
      sb.className = "stremio-poster-sub";
      sb.textContent = "Buscar capítulos recientes →";

      const libActions = document.createElement("div");
      libActions.className = "card-actions";
      const removeBtn = document.createElement("button");
      removeBtn.type = "button";
      removeBtn.className = "btn btn-secondary btn-xs btn-lib-active";
      removeBtn.style.width = "100%";
      removeBtn.title = "Quitar de Mi Biblioteca";
      removeBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polyline points="3 6 5 6 21 6"/><path d="M19 6l-1 14H6L5 6"/><path d="M10 11v6"/><path d="M14 11v6"/><path d="M9 6V4h6v2"/></svg><span>Quitar</span>`;
      removeBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        state.config = await api("/api/library/toggle", {
          method: "POST",
          body: JSON.stringify({ animeTitle: entry.animeTitle })
        });
        renderLibraryView();
      });
      libActions.appendChild(removeBtn);

      foot.append(nm, sb, libActions);
      card.append(wrap, foot);

      card.addEventListener("click", () => {
        switchNavigation("board");
        triggerSearchWithTitle(entry.animeTitle, state.forceLightweight);
      });

      el.libraryGrid.appendChild(card);
    }
  }

  // =========================================================
  // METADETAILS + STREAMSLIST DRAWER (Estilo Stremio)
  // =========================================================
  async function openAllEpisodesForAnime(lead) {
    const animeTitle = lead.animeTitle || lead.title;
    openMetaDetailsForAnime(animeTitle);

    const currentStreams = state.activeMetaSeries?.streams || [];
    if (currentStreams.length <= 2 && lead.webStreamPageUrl && animeTitle) {
      try {
        const saved = state.config.savedSources || [];
        const sourceUrl = (state.config.lastSourceUrl || "").trim();
        const effectiveUrl = saved.length > 1 ? "all" : sourceUrl;
        if (!effectiveUrl) return;

        const data = await api("/api/catalog/fetch", {
          method: "POST",
          body: JSON.stringify({
            url: effectiveUrl,
            query: animeTitle,
            forceLightweight: false,
            sortMode: "recent"
          })
        });

        const cleanTarget = animeTitle.trim().toLowerCase();
        const matched = (data.items || []).filter(
          (i) => (i.animeTitle || i.title || "").trim().toLowerCase().includes(cleanTarget) ||
                 cleanTarget.includes((i.animeTitle || i.title || "").trim().toLowerCase())
        );

        if (matched.length > currentStreams.length && state.activeMetaSeries) {
          state.activeMetaSeries.streams = matched;
          renderMetaDetailsModal();
        }
      } catch {
      }
    }
  }

  function openMetaDetailsForAnime(animeTitle) {
    const matching = state.items.filter(
      (i) => (i.animeTitle || "").toLowerCase() === (animeTitle || "").toLowerCase()
    );
    if (matching.length === 0) return;

    const primary = matching[0];
    state.activeMetaSeries = {
      animeTitle: primary.animeTitle || primary.title,
      coverImageUrl: primary.coverImageUrl,
      bannerImageUrl: primary.bannerImageUrl,
      accentColor: primary.accentColor,
      averageScore: primary.averageScore,
      year: primary.year,
      genres: primary.genres || [],
      synopsis: primary.synopsis,
      streams: matching
    };
    state.activeMetaEpisodeFilter = "ALL";

    renderMetaDetailsModal();
    el.metaDetailsDrawer.classList.remove("hidden");
  }

  function renderMetaDetailsModal() {
    const meta = state.activeMetaSeries;
    if (!meta) return;

    const bg = meta.bannerImageUrl || meta.coverImageUrl;
    el.metaDrawerBg.style.backgroundImage = bg ? `url("${bg}")` : "none";

    if (meta.coverImageUrl) {
      el.metaPosterImg.src = meta.coverImageUrl;
      el.metaPosterImg.classList.remove("hidden");
    } else {
      el.metaPosterImg.classList.add("hidden");
    }

    el.metaSeriesTitle.className = `meta-series-title ${fontClassForTitle(meta.animeTitle)}`;
    el.metaSeriesTitle.textContent = meta.animeTitle;

    el.metaBadgesRow.innerHTML = "";
    if (meta.averageScore) {
      const sp = document.createElement("span");
      sp.className = "meta-pill";
      sp.style.color = "#fde68a";
      sp.textContent = `★ ${meta.averageScore}%`;
      el.metaBadgesRow.appendChild(sp);
    }
    if (meta.year) {
      const yp = document.createElement("span");
      yp.className = "meta-pill";
      yp.textContent = String(meta.year);
      el.metaBadgesRow.appendChild(yp);
    }
    for (const g of meta.genres || []) {
      const gp = document.createElement("span");
      gp.className = "meta-pill";
      gp.textContent = g;
      el.metaBadgesRow.appendChild(gp);
    }

    el.metaSynopsis.textContent = meta.synopsis || "Selecciona el episodio y la fuente de streaming que prefieras a la derecha.";

    const inLib = (state.config.library || []).some(
      (x) => x.animeTitle.toLowerCase() === meta.animeTitle.toLowerCase()
    );
    el.toggleLibraryBtn.textContent = inLib ? "♥ Guardado en Mi Biblioteca" : "+ Añadir a Mi Biblioteca";

    // Píldoras de episodios únicos
    const episodeSet = [];
    const seenEp = new Set();
    for (const st of meta.streams) {
      const ep = st.episodeTag || "Especial / Otro";
      if (!seenEp.has(ep)) {
        seenEp.add(ep);
        episodeSet.push(ep);
      }
    }

    el.metaEpisodePills.innerHTML = "";
    const allPill = document.createElement("button");
    allPill.type = "button";
    allPill.className = "ep-pill" + (state.activeMetaEpisodeFilter === "ALL" ? " active" : "");
    allPill.textContent = `Todos (${meta.streams.length})`;
    allPill.addEventListener("click", () => {
      state.activeMetaEpisodeFilter = "ALL";
      renderMetaDetailsModal();
    });
    el.metaEpisodePills.appendChild(allPill);

    for (const ep of episodeSet) {
      const p = document.createElement("button");
      p.type = "button";
      p.className = "ep-pill" + (state.activeMetaEpisodeFilter === ep ? " active" : "");
      p.textContent = ep;
      p.addEventListener("click", () => {
        state.activeMetaEpisodeFilter = ep;
        renderMetaDetailsModal();
      });
      el.metaEpisodePills.appendChild(p);
    }

    const epNumFor = (st) => {
      if (st.episodeTag) {
        const m = st.episodeTag.match(/\d+(?:\.\d+)?/);
        if (m) return parseFloat(m[0]);
      }
      const m2 = (st.title || "").match(/(?:ep\.?|episodio|\-)\s*(\d+(?:\.\d+)?)\s*$/i);
      return m2 ? parseFloat(m2[1]) : Number.MAX_SAFE_INTEGER;
    };

    const epKeyFor = (st) => {
      const n = epNumFor(st);
      return n < Number.MAX_SAFE_INTEGER ? `ep_${n}` : (st.title || "").toLowerCase();
    };
    const scoreStream = (st) => {
      let s = 0;
      if (findDownloadedMatch(st.title)) s += 10000;
      const t = (st.title || "").toLowerCase();
      if (t.includes("2160p") || t.includes("4k")) s += 400;
      else if (t.includes("1080p")) s += 300;
      else if (t.includes("720p")) s += 200;
      else if (t.includes("480p")) s += 100;
      if (st.seeders != null) s += Math.min(st.seeders, 99);
      if ((st.releaseGroup || "").toLowerCase().includes("tioanime")) s += 50;
      if ((st.releaseGroup || "").toLowerCase().includes("animeflv")) s += 20;
      return s;
    };

    const rawList = state.activeMetaEpisodeFilter === "ALL"
      ? [...meta.streams]
      : meta.streams.filter((s) => (s.episodeTag || "Especial / Otro") === state.activeMetaEpisodeFilter);

    const bestByEpisode = new Map();
    for (const st of rawList) {
      const k = epKeyFor(st);
      const prev = bestByEpisode.get(k);
      if (!prev || scoreStream(st) > scoreStream(prev)) {
        bestByEpisode.set(k, st);
      }
    }

    const visibleStreams = Array.from(bestByEpisode.values()).sort((a, b) => epNumFor(a) - epNumFor(b));

    el.metaStreamsList.innerHTML = "";
    for (const st of visibleStreams) {
      const row = document.createElement("div");
      row.className = "stremio-stream-row";

      const provCol = document.createElement("div");
      provCol.className = "stream-provider-col";
      const grp = document.createElement("div");
      grp.className = "stream-group-name";
      grp.textContent = st.releaseGroup ? `[${st.releaseGroup}]` : "Torrent P2P";

      const res = document.createElement("div");
      res.className = "stream-res-tag";
      const resLabel = /\b2160p|4k\b/i.test(st.title) ? "4K UHD"
        : /\b1080p\b/i.test(st.title) ? "1080p FHD"
        : /\b720p\b/i.test(st.title) ? "720p HD" : "Video";
      res.textContent = resLabel + (st.isLightweight ? " · 🪶 x265" : "");
      provCol.append(grp, res);

      const descCol = document.createElement("div");
      descCol.className = "stream-desc-col";
      const rawName = document.createElement("div");
      rawName.className = "stream-raw-name";
      rawName.textContent = st.title;

      const metrics = document.createElement("div");
      metrics.className = "stream-metrics";
      const seedBadge = st.seeders != null
        ? (st.seeders >= 100 ? `⚡ ▲ ${st.seeders} Seeds (Muy rápido)`
          : st.seeders >= 25 ? `🟢 ▲ ${st.seeders} Seeds (Rápido)`
          : `▲ ${st.seeders} Seeds`)
        : st.webStreamPageUrl ? "Stream Web" : "P2P Directo";
      metrics.textContent = `💾 ${st.sizeDisplay}   ·   ${seedBadge}   ·   🕒 ${st.publishedDisplay}`;
      descCol.append(rawName, metrics);

      const playBtn = document.createElement("button");
      playBtn.type = "button";
      playBtn.className = "btn btn-primary btn-sm";
      playBtn.style.flexShrink = "0";
      playBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4"/></svg> Reproducir`;
      const playEpisode = (e) => {
        if (e) e.stopPropagation();
        el.metaDetailsDrawer.classList.add("hidden");
        startStreamingItem(st);
      };
      playBtn.addEventListener("click", playEpisode);
      row.addEventListener("click", playEpisode);

      const dlMatch = findDownloadedMatch(st.title);
      if (dlMatch) {
        const dlBadge = document.createElement("span");
        dlBadge.className = "meta-pill";
        dlBadge.title = "Capítulo descargado";
        dlBadge.style.display = "inline-flex";
        dlBadge.style.alignItems = "center";
        dlBadge.style.gap = "4px";
        dlBadge.style.color = "#ffb066";
        dlBadge.innerHTML = `<svg class="glow-icon-sm" style="width:13px;height:13px;" viewBox="0 0 24 24"><path d="M12 4v11"/><path d="M7 11l5 5 5-5"/><path d="M4 19h16"/></svg> Descargado`;

        const delDlBtn = document.createElement("button");
        delDlBtn.type = "button";
        delDlBtn.className = "btn btn-secondary btn-xs btn-lib-active";
        delDlBtn.title = "Borrar de descargados";
        delDlBtn.style.flexShrink = "0";
        delDlBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polyline points="3 6 5 6 21 6"/><path d="M19 6l-1 14H6L5 6"/><path d="M10 11v6"/><path d="M14 11v6"/><path d="M9 6V4h6v2"/></svg>`;
        delDlBtn.addEventListener("click", async (e) => {
          e.stopPropagation();
          await deleteDownloadedFile(dlMatch.fileName);
          renderMetaDetailsModal();
          renderCatalogView();
        });

        row.append(provCol, descCol, dlBadge, delDlBtn, playBtn);
      } else {
        row.append(provCol, descCol, playBtn);
      }
      el.metaStreamsList.appendChild(row);
    }
  }

  // Autocompletado visual
  function scheduleSuggestions() {
    clearTimeout(state.suggestTimer);
    const raw = el.mainSearchInput.value.trim();
    const clean = cleanDisplayQuery(raw);

    if (clean.length < 2) {
      el.searchSuggestMenu.classList.add("hidden");
      return;
    }

    state.suggestTimer = setTimeout(async () => {
      try {
        const list = await api(`/api/artwork/suggest?q=${encodeURIComponent(clean)}`);
        if (!list || list.length === 0 || document.activeElement !== el.mainSearchInput) {
          el.searchSuggestMenu.classList.add("hidden");
          return;
        }

        el.searchSuggestMenu.innerHTML = "";
        for (const anime of list) {
          const item = document.createElement("div");
          item.className = "suggest-item";

          const left = document.createElement("div");
          left.className = "suggest-left";

          const img = document.createElement("img");
          img.className = "suggest-thumb";
          img.src = anime.coverUrl;
          img.alt = anime.displayTitle;

          const textWrap = document.createElement("div");
          textWrap.style.minWidth = "0";

          const titleEl = document.createElement("div");
          titleEl.className = `suggest-title ${fontClassForTitle(anime.displayTitle)}`;
          titleEl.textContent = anime.displayTitle;

          const yearEl = document.createElement("div");
          yearEl.className = "suggest-year";
          yearEl.textContent = (anime.year ? `${anime.year}` : "Anime") + (anime.averageScore ? ` · ★ ${anime.averageScore}%` : "");

          textWrap.append(titleEl, yearEl);
          left.append(img, textWrap);

          const actions = document.createElement("div");
          actions.className = "suggest-actions";

          const btnNormal = document.createElement("button");
          btnNormal.type = "button";
          btnNormal.className = "btn btn-secondary btn-sm";
          btnNormal.textContent = "Ver";
          btnNormal.addEventListener("click", (ev) => {
            ev.stopPropagation();
            triggerSearchWithTitle(anime.displayTitle, false);
          });

          const btnX265 = document.createElement("button");
          btnX265.type = "button";
          btnX265.className = "btn btn-primary btn-sm";
          btnX265.textContent = "🪶 x265";
          btnX265.addEventListener("click", (ev) => {
            ev.stopPropagation();
            triggerSearchWithTitle(anime.displayTitle, true);
          });

          actions.append(btnNormal, btnX265);
          item.append(left, actions);
          item.addEventListener("click", () => triggerSearchWithTitle(anime.displayTitle, state.forceLightweight));
          el.searchSuggestMenu.appendChild(item);
        }

        el.searchSuggestMenu.classList.remove("hidden");
      } catch {
        el.searchSuggestMenu.classList.add("hidden");
      }
    }, 260);
  }

  function triggerSearchWithTitle(animeName, useX265) {
    el.searchSuggestMenu.classList.add("hidden");
    const finalQuery = useX265 ? `${animeName} x265` : animeName;
    el.mainSearchInput.value = finalQuery;
    el.mainSearchInput.blur();
    state.currentSearchText = finalQuery;
    if (state.activeNav === "library") {
      switchNavigation("board");
    } else {
      fetchAndRenderCatalog();
    }
  }

  function openSettingsModal() {
    el.settingsUrlInput.value = state.config.lastSourceUrl === "all" ? "" : (state.config.lastSourceUrl || "");
    el.settingsNameInput.value = "";
    el.torrentProfileSelect.value = state.config.torrentProfile || "ultra-fast";
    el.cacheSizeSelect.value = String(state.config.maxCacheSizeGb || 6);
    if (el.autoUpdateToggle) el.autoUpdateToggle.checked = state.config.autoUpdateEnabled !== false;
    if (el.updateFolderInput) el.updateFolderInput.value = state.config.updateFolderUrl || "https://app.mediafire.com/folder/5t179wadqxyzb";
    if (el.updateStatusText) el.updateStatusText.textContent = "";
    renderSettingsSourcesList();
    el.settingsModal.classList.remove("hidden");
  }

  function closeSettingsModal() {
    el.settingsModal.classList.add("hidden");
  }

  function renderSettingsSourcesList() {
    const list = state.config.savedSources || [];
    el.savedSourcesList.innerHTML = "";

    if (list.length === 0) {
      const empty = document.createElement("div");
      empty.style.fontSize = "12.5px";
      empty.style.color = "var(--text-muted)";
      empty.textContent = "Aún no tienes fuentes guardadas.";
      el.savedSourcesList.appendChild(empty);
      return;
    }

    const activeUrl = (state.config.lastSourceUrl || "").toLowerCase();

    if (list.length > 1) {
      const multiRow = document.createElement("div");
      multiRow.className = "saved-source-row" + (activeUrl === "all" ? " active" : "");

      const multiInfo = document.createElement("div");
      multiInfo.className = "saved-source-info";

      const multiName = document.createElement("div");
      multiName.className = "saved-source-name";
      multiName.textContent = "⚡ Usar todas las fuentes a la vez";

      const multiDesc = document.createElement("div");
      multiDesc.className = "saved-source-url";
      multiDesc.textContent = `Combina en paralelo tus ${list.length} webs guardadas`;

      multiInfo.append(multiName, multiDesc);

      const useAllBtn = document.createElement("button");
      useAllBtn.type = "button";
      useAllBtn.className = "btn btn-ghost";
      useAllBtn.textContent = activeUrl === "all" ? "Activa" : "Activar";
      useAllBtn.addEventListener("click", async () => {
        state.config = await api("/api/config/use-all", { method: "POST" });
        closeSettingsModal();
        await fetchAndRenderCatalog();
      });

      multiRow.append(multiInfo, useAllBtn);
      el.savedSourcesList.appendChild(multiRow);
    }

    for (const src of list) {
      const row = document.createElement("div");
      row.className = "saved-source-row" + (src.url.toLowerCase() === activeUrl ? " active" : "");

      const info = document.createElement("div");
      info.className = "saved-source-info";

      const name = document.createElement("div");
      name.className = "saved-source-name";
      name.textContent = src.name;

      const url = document.createElement("div");
      url.className = "saved-source-url";
      url.textContent = src.url;

      info.append(name, url);

      const actions = document.createElement("div");
      actions.style.display = "flex";
      actions.style.gap = "6px";

      const useBtn = document.createElement("button");
      useBtn.type = "button";
      useBtn.className = "btn btn-primary btn-sm";
      useBtn.textContent = "Usar";
      useBtn.addEventListener("click", async () => {
        state.config.lastSourceUrl = src.url;
        el.settingsUrlInput.value = src.url;
        closeSettingsModal();
        await fetchAndRenderCatalog();
      });

      const delBtn = document.createElement("button");
      delBtn.type = "button";
      delBtn.className = "btn btn-danger btn-sm";
      delBtn.textContent = "✕";
      delBtn.addEventListener("click", async () => {
        state.config = await api(`/api/config/sources/${encodeURIComponent(src.id)}`, { method: "DELETE" });
        renderSettingsSourcesList();
      });

      actions.append(useBtn, delBtn);
      row.append(info, actions);
      el.savedSourcesList.appendChild(row);
    }
  }

  async function fetchAndRenderCatalog() {
    const saved = state.config.savedSources || [];
    let sourceUrl = (state.config.lastSourceUrl || "").trim();
    if (isAdultSourceUrl(sourceUrl)) {
      const sfw = saved.find((s) => !isAdultSourceUrl(s.url));
      sourceUrl = sfw ? sfw.url : "";
    }
    if (!sourceUrl) {
      el.catalogSection.classList.add("hidden");
      el.librarySection.classList.add("hidden");
      if (el.nsfwSection) el.nsfwSection.classList.add("hidden");
      el.noResultsState.classList.add("hidden");
      el.loadingState.classList.add("hidden");
      el.emptyState.classList.remove("hidden");
      return;
    }

    el.searchSuggestMenu.classList.add("hidden");
    showAlert("");
    el.emptyState.classList.add("hidden");
    el.noResultsState.classList.add("hidden");
    el.librarySection.classList.add("hidden");
    el.catalogSection.classList.add("hidden");
    el.loadingState.classList.remove("hidden");

    const queryText = state.currentSearchText.trim();
    const genreSlug = (state.activeGenre || "").trim();
    state.currentPage = 1;
    const displayAnime = cleanDisplayQuery(queryText) || (genreSlug ? genreSlug.toUpperCase() : "ESTRENOS RECIENTES");
    const fontCls = fontClassForTitle(displayAnime);

    el.loadingTitleFill.className = `loading-typo-fill ${fontCls}`;
    el.loadingTitleFill.textContent = displayAnime.toUpperCase();
    el.loadingTitleFill.setAttribute("data-text", displayAnime.toUpperCase());
    el.loadingText.textContent = genreSlug
      ? `Buscando los mejores animes de ${genreSlug} en tus webs...`
      : queryText
        ? "Buscando capítulos recientes, sinopsis y portadas oficiales..."
        : "Cargando las subidas más recientes y sus portadas...";

    updateSearchVisualState(true);

    try {
      const remoteSort = state.sortBy === "seeders" ? "seeders" : "recent";
      const sfwSaved = saved.filter((s) => !isAdultSourceUrl(s.url));
      const singleSourceUrl = sourceUrl.toLowerCase() === "all"
        ? (sfwSaved[0]?.url || sourceUrl)
        : sourceUrl;
      const effectiveUrl = (queryText || genreSlug) && sfwSaved.length > 1 ? "all" : singleSourceUrl;

      const data = await api("/api/catalog/fetch", {
        method: "POST",
        body: JSON.stringify({
          url: effectiveUrl,
          query: queryText || null,
          genre: genreSlug || null,
          page: 1,
          forceLightweight: state.forceLightweight,
          sortMode: remoteSort
        })
      });

      state.catalog = data;
      state.items = data.items || [];

      // Si estamos en Inicio sin búsqueda/género y hay pocos elementos para llenar filas simétricas, pedir página 2
      if (!queryText && !genreSlug && state.items.length > 0 && state.items.length < 24) {
        try {
          const page2 = await api("/api/catalog/fetch", {
            method: "POST",
            body: JSON.stringify({
              url: singleSourceUrl,
              query: null,
              genre: null,
              page: 2,
              forceLightweight: state.forceLightweight,
              sortMode: remoteSort
            })
          });
          if (Array.isArray(page2.items) && page2.items.length > 0) {
            state.currentPage = 2;
            const seen = new Set(state.items.map((x) => (x.animeTitle || x.title).toLowerCase()));
            for (const extra of page2.items) {
              const k = (extra.animeTitle || extra.title).toLowerCase();
              if (!seen.has(k)) {
                seen.add(k);
                state.items.push(extra);
              }
            }
          }
        } catch {
        }
      }

      if (state.items.length === 0) {
        el.noResultsText.textContent = queryText
          ? `No se encontraron resultados para "${queryText}"${data.lightweightMode ? " en formato x265/HEVC" : ""}.`
          : "La fuente configurada no devolvió episodios en este momento.";
        el.noResultsState.classList.remove("hidden");
      } else {
        el.feedTitleHeading.textContent = data.feedTitle || "Subidas recientes";
        if (data.lightweightMode) {
          el.activeModePill.textContent = "🪶 Modo Ligero x265/HEVC · Más recientes";
          el.activeModePill.classList.add("light-pill");
        } else {
          el.activeModePill.textContent = "⚡ Priorizando más recientes";
          el.activeModePill.classList.remove("light-pill");
        }

        renderCatalogView();
        el.catalogSection.classList.remove("hidden");
      }
    } catch (err) {
      showAlert(err.message);
      if (!state.catalog) {
        el.emptyState.classList.remove("hidden");
      } else {
        el.catalogSection.classList.remove("hidden");
      }
    } finally {
      el.loadingState.classList.add("hidden");
      updateSearchVisualState(false);
    }
  }

  function getFilteredAndSortedItems() {
    let list = state.items.filter((item) => !isAdultItem(item));

    if (state.activeQualityFilter === "recent") {
      list = list.filter((item) => item.isRecent);
    } else if (state.activeQualityFilter.startsWith("genre:")) {
      const gNeedle = state.activeQualityFilter.slice(6).toLowerCase();
      list = list.filter((item) =>
        Array.isArray(item.genres) && item.genres.some((g) => g.toLowerCase().includes(gNeedle))
      );
    } else if (state.activeQualityFilter !== "all") {
      const needle = state.activeQualityFilter.toLowerCase();
      list = list.filter((item) => item.title.toLowerCase().includes(needle));
    }

    switch (state.sortBy) {
      case "recent":
        list.sort((a, b) => {
          const hasA = a.publishedUnixMs != null ? 1 : 0;
          const hasB = b.publishedUnixMs != null ? 1 : 0;
          if (hasA !== hasB) return hasB - hasA;
          if (a.publishedUnixMs !== b.publishedUnixMs) {
            return (b.publishedUnixMs || 0) - (a.publishedUnixMs || 0);
          }
          return a.pageOrder - b.pageOrder;
        });
        break;
      case "seeders":
        list.sort((a, b) => (b.seeders ?? -1) - (a.seeders ?? -1));
        break;
      case "size_asc":
        list.sort((a, b) => (a.sizeBytes ?? Number.MAX_SAFE_INTEGER) - (b.sizeBytes ?? Number.MAX_SAFE_INTEGER));
        break;
      case "size_desc":
        list.sort((a, b) => (b.sizeBytes ?? 0) - (a.sizeBytes ?? 0));
        break;
    }

    return list;
  }

  async function fetchAndRenderNsfwCatalog(append = false) {
    if (!el.nsfwGrid) return;
    const saved = state.config.savedSources || [];
    const adultSource = saved.find((s) => isAdultSourceUrl(s.url))
      || (isAdultSourceUrl(state.config.lastSourceUrl) ? { url: state.config.lastSourceUrl } : null);

    if (!adultSource) {
      if (el.nsfwEmptyMsg) el.nsfwEmptyMsg.classList.remove("hidden");
      if (el.nsfwLoadMoreBtn) el.nsfwLoadMoreBtn.classList.add("hidden");
      el.nsfwGrid.innerHTML = "";
      if (el.nsfwCountBadge) el.nsfwCountBadge.textContent = "0 series";
      return;
    }

    if (el.nsfwEmptyMsg) el.nsfwEmptyMsg.classList.add("hidden");
    if (!append) {
      state.nsfwPage = 1;
      state.nsfwItems = [];
      el.nsfwGrid.innerHTML = "<div style='color:#94a3b8;padding:16px;'>Cargando contenido +18...</div>";
    } else {
      state.nsfwPage += 1;
      if (el.nsfwLoadMoreBtn) {
        el.nsfwLoadMoreBtn.disabled = true;
        el.nsfwLoadMoreBtn.textContent = "Cargando...";
      }
    }

    try {
      const data = await api("/api/catalog/fetch", {
        method: "POST",
        body: JSON.stringify({
          url: adultSource.url,
          query: state.currentSearchText.trim() || null,
          page: state.nsfwPage,
          forceLightweight: false,
          sortMode: "recent"
        })
      });

      const incoming = data.items || [];
      if (append) {
        const seen = new Set(state.nsfwItems.map((x) => (x.animeTitle || x.title).toLowerCase()));
        for (const it of incoming) {
          const k = (it.animeTitle || it.title).toLowerCase();
          if (!seen.has(k)) {
            seen.add(k);
            state.nsfwItems.push(it);
          }
        }
      } else {
        state.nsfwItems = incoming;
      }

      renderNsfwView();
    } catch (err) {
      showAlert(err.message);
      el.nsfwGrid.innerHTML = "";
    } finally {
      if (el.nsfwLoadMoreBtn) {
        el.nsfwLoadMoreBtn.disabled = false;
        el.nsfwLoadMoreBtn.textContent = "Ver más";
      }
    }
  }

  function renderNsfwView() {
    if (!el.nsfwGrid) return;
    const groups = new Map();
    for (const item of state.nsfwItems) {
      const key = (item.animeTitle || item.title).toLowerCase();
      if (!groups.has(key)) {
        groups.set(key, { lead: item, count: 1 });
      } else {
        groups.get(key).count++;
      }
    }

    const allGroups = Array.from(groups.values());
    if (el.nsfwCountBadge) el.nsfwCountBadge.textContent = `${allGroups.length} series`;
    if (el.nsfwLoadMoreBtn) el.nsfwLoadMoreBtn.classList.toggle("hidden", allGroups.length === 0);

    el.nsfwGrid.innerHTML = "";
    for (const { lead, count } of allGroups) {
      const card = document.createElement("div");
      card.className = "stremio-poster-card";

      const wrap = document.createElement("div");
      wrap.className = "stremio-poster-wrap";
      wrap.style.background = gradientForTitle(lead.animeTitle || lead.title);

      if (lead.coverImageUrl) {
        const img = document.createElement("img");
        img.loading = "lazy";
        img.src = resolveSafeCoverUrl(lead.coverImageUrl);
        img.addEventListener("error", () => img.remove());
        wrap.appendChild(img);
      }

      const cnt = document.createElement("span");
      cnt.className = "poster-streams-count";
      cnt.textContent = `${count} ep${count === 1 ? "" : "s"}`;
      wrap.appendChild(cnt);

      const foot = document.createElement("div");
      foot.className = "stremio-poster-footer";
      const nm = document.createElement("div");
      nm.className = `stremio-poster-name ${fontClassForTitle(lead.animeTitle || lead.title)}`;
      nm.textContent = lead.animeTitle || lead.title;

      const sb = document.createElement("div");
      sb.className = "stremio-poster-sub";
      sb.textContent = lead.episodeTag ? `${lead.episodeTag} · ${lead.publishedDisplay}` : lead.publishedDisplay;

      const posterActions = document.createElement("div");
      posterActions.className = "card-actions";
      posterActions.style.marginTop = "6px";
      posterActions.style.gap = "5px";

      const quickPlayBtn = document.createElement("button");
      quickPlayBtn.type = "button";
      quickPlayBtn.className = "btn btn-cr-play btn-xs";
      quickPlayBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4"/></svg><span>Ver</span>`;
      quickPlayBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        startStreamingItem(lead);
      });

      const quickInfoBtn = document.createElement("button");
      quickInfoBtn.type = "button";
      quickInfoBtn.className = "btn btn-secondary btn-xs";
      quickInfoBtn.title = "Ver todos los episodios";
      quickInfoBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><circle cx="12" cy="12" r="9"/><line x1="12" y1="10" x2="12" y2="16"/><circle cx="12" cy="7" r="0.8" fill="#93c5fd"/></svg>`;
      quickInfoBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        openAllEpisodesForAnime(lead);
      });

      posterActions.append(quickPlayBtn, quickInfoBtn);
      foot.append(nm, sb, posterActions);
      card.append(wrap, foot);
      card.addEventListener("click", () => openAllEpisodesForAnime(lead));
      el.nsfwGrid.appendChild(card);
    }
  }

  function renderCatalogView() {
    renderContinueWatching();

    const filtered = getFilteredAndSortedItems();

    // Ventana principal agrupada en muro de pósters estilo Stremio Discover
    el.heroBanner.classList.add("hidden");
    const groups = new Map();
    for (const item of filtered) {
      const key = (item.animeTitle || item.title).toLowerCase();
      if (!groups.has(key)) {
        groups.set(key, { lead: item, count: 1 });
      } else {
        groups.get(key).count++;
      }
    }

    const allGroups = Array.from(groups.values());
    const gridW = el.catalogGrid.clientWidth || Math.max(400, window.innerWidth - 150);
    const cols = Math.max(2, Math.floor((gridW + 20) / (185 + 20)));
    const symCount = allGroups.length >= cols
      ? Math.floor(allGroups.length / cols) * cols
      : allGroups.length;
    const visibleGroups = allGroups.slice(0, symCount);

    el.itemCountBadge.textContent = `${visibleGroups.length} series`;
    el.catalogGrid.className = "poster-wall-grid";
    el.catalogGrid.innerHTML = "";

    for (const { lead, count } of visibleGroups) {
      const card = document.createElement("div");
      card.className = "stremio-poster-card";

      const wrap = document.createElement("div");
      wrap.className = "stremio-poster-wrap";
      wrap.style.background = gradientForTitle(lead.animeTitle || lead.title);

      if (lead.coverImageUrl) {
        const img = document.createElement("img");
        img.loading = "lazy";
        img.src = lead.coverImageUrl;
        img.addEventListener("error", () => img.remove());
        wrap.appendChild(img);
      }

      if (lead.averageScore) {
        const sc = document.createElement("span");
        sc.className = "poster-score-pill";
        sc.textContent = `★ ${lead.averageScore}%`;
        wrap.appendChild(sc);
      }

      const cnt = document.createElement("span");
      cnt.className = "poster-streams-count";
      cnt.textContent = `${count} ep${count === 1 ? "" : "s"}`;
      wrap.appendChild(cnt);

      const dlCardMatch = findDownloadedMatch(lead.title) || findDownloadedMatch(lead.animeTitle);
      if (dlCardMatch) {
        const dlPill = document.createElement("div");
        dlPill.className = "poster-dl-pill";
        dlPill.title = "Capítulo descargado";
        dlPill.innerHTML = `<svg class="glow-icon-sm" style="width:12px;height:12px;" viewBox="0 0 24 24"><path d="M12 4v11"/><path d="M7 11l5 5 5-5"/><path d="M4 19h16"/></svg>`;

        const delCardDlBtn = document.createElement("button");
        delCardDlBtn.type = "button";
        delCardDlBtn.className = "poster-dl-del";
        delCardDlBtn.title = "Eliminar descarga";
        delCardDlBtn.innerHTML = `<svg style="width:12px;height:12px;stroke:currentColor;fill:none;stroke-width:2;stroke-linecap:round;stroke-linejoin:round;" viewBox="0 0 24 24"><polyline points="3 6 5 6 21 6"/><path d="M19 6l-1 14H6L5 6"/><path d="M10 11v6"/><path d="M14 11v6"/><path d="M9 6V4h6v2"/></svg>`;
        delCardDlBtn.addEventListener("click", async (e) => {
          e.stopPropagation();
          await deleteDownloadedFile(dlCardMatch.fileName);
          renderCatalogView();
        });

        dlPill.appendChild(delCardDlBtn);
        wrap.appendChild(dlPill);
      }

      const foot = document.createElement("div");
      foot.className = "stremio-poster-footer";
      const nm = document.createElement("div");
      nm.className = `stremio-poster-name ${fontClassForTitle(lead.animeTitle || lead.title)}`;
      nm.textContent = lead.animeTitle || lead.title;

      const sb = document.createElement("div");
      sb.className = "stremio-poster-sub";
      sb.textContent = lead.episodeTag ? `${lead.episodeTag} · ${lead.publishedDisplay}` : lead.publishedDisplay;

      const posterActions = document.createElement("div");
      posterActions.className = "card-actions";
      posterActions.style.marginTop = "6px";
      posterActions.style.gap = "5px";

      const quickPlayBtn = document.createElement("button");
      quickPlayBtn.type = "button";
      quickPlayBtn.className = "btn btn-cr-play btn-xs";
      quickPlayBtn.title = "Reproducir ahora";
      quickPlayBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4"/></svg><span>Ver</span>`;
      quickPlayBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        startStreamingItem(lead);
      });

      const quickInfoBtn = document.createElement("button");
      quickInfoBtn.type = "button";
      quickInfoBtn.className = "btn btn-secondary btn-xs";
      quickInfoBtn.title = "Ver todos los episodios";
      quickInfoBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><circle cx="12" cy="12" r="9"/><line x1="12" y1="10" x2="12" y2="16"/><circle cx="12" cy="7" r="0.8" fill="#93c5fd"/></svg>`;
      quickInfoBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        openAllEpisodesForAnime(lead);
      });

      const quickLibBtn = createQuickLibraryButton({
        animeTitle: lead.animeTitle || lead.title,
        coverImageUrl: lead.coverImageUrl,
        bannerImageUrl: lead.bannerImageUrl,
        accentColor: lead.accentColor,
        averageScore: lead.averageScore,
        year: lead.year,
        genres: lead.genres || [],
        synopsis: lead.synopsis
      });

      posterActions.append(quickPlayBtn, quickInfoBtn, quickLibBtn);

      foot.append(nm, sb, posterActions);
      card.append(wrap, foot);
      card.addEventListener("click", () => openAllEpisodesForAnime(lead));
      el.catalogGrid.appendChild(card);
    }

    if (el.loadMoreWrap) {
      el.loadMoreWrap.classList.toggle("hidden", allGroups.length === 0);
    }
  }

  function isAnimeInLibrary(animeTitle) {
    const target = (animeTitle || "").trim().toLowerCase();
    if (!target) return false;
    return (state.config.library || []).some((x) => (x.animeTitle || "").trim().toLowerCase() === target);
  }

  function createQuickLibraryButton(animePayload) {
    const btn = document.createElement("button");
    btn.type = "button";
    const syncState = () => {
      const saved = isAnimeInLibrary(animePayload.animeTitle);
      btn.className = "btn btn-secondary btn-xs" + (saved ? " btn-lib-active" : "");
      btn.title = saved ? "Quitar de Mi Biblioteca" : "Agregar a Mi Biblioteca";
      btn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><path d="M12 20.5s-7-4.5-9-9.2C1.4 7.5 4.2 4 7.8 4c2 0 3.5 1.1 4.2 2.4C12.7 5.1 14.2 4 16.2 4c3.6 0 6.4 3.5 4.8 7.3-2 4.7-9 9.2-9 9.2z"/></svg>`;
    };
    syncState();
    btn.addEventListener("click", async (e) => {
      e.stopPropagation();
      if (!animePayload.animeTitle) return;
      state.config = await api("/api/library/toggle", {
        method: "POST",
        body: JSON.stringify(animePayload)
      });
      syncState();
    });
    return btn;
  }

  function createStreamCard(item) {
    const card = document.createElement("article");
    card.className = "stream-card";

    if (item.torrentUrl) {
      card.addEventListener("mouseenter", () => {
        fetch("/api/session/prefetch", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ title: item.title, torrentUrl: item.torrentUrl, magnetUri: item.magnetUri })
        }).catch(() => {});
      }, { once: true });
    }

    const poster = document.createElement("div");
    poster.className = "card-poster";
    poster.style.background = gradientForTitle(item.animeTitle || item.title);
    poster.addEventListener("click", () => startStreamingItem(item));

    const cardImageSrc = item.coverImageUrl || item.bannerImageUrl;
    if (cardImageSrc) {
      const img = document.createElement("img");
      img.className = "card-art-img";
      img.loading = "lazy";
      img.src = cardImageSrc;
      img.alt = item.animeTitle || item.title;
      img.addEventListener("error", () => img.remove());
      poster.appendChild(img);
    }

    const scrim = document.createElement("div");
    scrim.className = "card-art-scrim";
    poster.appendChild(scrim);

    const posterTop = document.createElement("div");
    posterTop.className = "card-poster-top";

    const timeBadge = document.createElement("span");
    timeBadge.className = "time-badge";
    timeBadge.textContent = `🕒 ${item.publishedDisplay}`;
    posterTop.appendChild(timeBadge);

    const badgeCluster = document.createElement("div");
    badgeCluster.className = "badge-cluster";

    if (item.isLightweight) {
      const lightBadge = document.createElement("span");
      lightBadge.className = "light-badge";
      lightBadge.textContent = item.codecBadge || "x265 · LIGERO";
      badgeCluster.appendChild(lightBadge);
    }

    if (item.isRecent) {
      const newBadge = document.createElement("span");
      newBadge.className = "new-badge";
      newBadge.textContent = "NUEVO";
      badgeCluster.appendChild(newBadge);
    }

    posterTop.appendChild(badgeCluster);

    const posterBottom = document.createElement("div");
    posterBottom.className = "card-poster-bottom";

    const tagRow = document.createElement("div");
    tagRow.className = "tag-row";
    if (item.episodeTag) {
      const epSpan = document.createElement("span");
      epSpan.className = "tech-tag";
      epSpan.textContent = item.episodeTag;
      tagRow.appendChild(epSpan);
    }
    const tags = parseTitleMetadata(item.title);
    for (const t of tags) {
      const span = document.createElement("span");
      span.className = "tech-tag";
      span.textContent = t;
      tagRow.appendChild(span);
    }

    posterBottom.append(tagRow);
    poster.append(posterTop, posterBottom);

    const content = document.createElement("div");
    content.className = "card-content";

    const titleGroup = document.createElement("div");
    if (item.animeTitle) {
      const seriesEl = document.createElement("div");
      seriesEl.className = `card-anime-series ${fontClassForTitle(item.animeTitle)}`;
      seriesEl.title = "Ver detalles, sinopsis y todos los streams de este anime";
      seriesEl.textContent = item.animeTitle;
      if (item.accentColor) seriesEl.style.color = item.accentColor;
      seriesEl.addEventListener("click", () => openMetaDetailsForAnime(item.animeTitle));
      titleGroup.appendChild(seriesEl);
    }

    const titleEl = document.createElement("div");
    titleEl.className = "card-title";
    titleEl.title = item.title;
    titleEl.textContent = item.title;
    titleGroup.appendChild(titleEl);

    const stats = document.createElement("div");
    stats.className = "card-stats";
    const sizeSpan = document.createElement("span");
    sizeSpan.textContent = `📦 ${item.sizeDisplay}`;

    const peersSpan = document.createElement("span");
    if (item.seeders != null) {
      peersSpan.className = item.seeders > 0 ? "seeds-good" : "";
      const fastPrefix = item.seeders >= 100 ? "⚡ " : "";
      peersSpan.textContent = `${fastPrefix}▲ ${item.seeders}` + (item.leechers != null ? ` · ▼ ${item.leechers}` : "");
    } else {
      peersSpan.textContent = "P2P Directo";
    }
    stats.append(sizeSpan, peersSpan);

    const actions = document.createElement("div");
    actions.className = "card-actions";

    const playBtn = document.createElement("button");
    playBtn.type = "button";
    playBtn.className = "btn btn-primary btn-xs";
    playBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4"/></svg> Reproducir`;
    playBtn.addEventListener("click", () => startStreamingItem(item));
    actions.appendChild(playBtn);

    const streamsBtn = document.createElement("button");
    streamsBtn.type = "button";
    streamsBtn.className = "btn btn-secondary btn-xs";
    streamsBtn.title = "Abrir ficha del anime y comparar streams (Estilo Stremio)";
    streamsBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><circle cx="12" cy="12" r="9"/><line x1="12" y1="10" x2="12" y2="16"/><circle cx="12" cy="7" r="0.8" fill="#93c5fd"/></svg> Info`;
    streamsBtn.addEventListener("click", () => openMetaDetailsForAnime(item.animeTitle));
    actions.appendChild(streamsBtn);

    const quickLibBtn = createQuickLibraryButton({
      animeTitle: item.animeTitle || item.title,
      coverImageUrl: item.coverImageUrl,
      bannerImageUrl: item.bannerImageUrl,
      accentColor: item.accentColor,
      averageScore: item.averageScore,
      year: item.year,
      genres: item.genres || [],
      synopsis: item.synopsis
    });
    actions.appendChild(quickLibBtn);

    content.append(titleGroup, stats, actions);
    card.append(poster, content);
    return card;
  }

  async function startStreamingItem(item) {
    showAlert("");

    // Detección del siguiente episodio en la serie o catálogo para transición automática
    let nextItem = null;
    const cleanCurrentTitle = (item.animeTitle || item.title || "").toLowerCase();

    const epNumFromItem = (it) => {
      const m = (it.episodeTag || it.title || "").match(/(\d+(?:\.\d+)?)/);
      return m ? parseFloat(m[1]) : Number.MAX_SAFE_INTEGER;
    };

    if (state.activeMetaSeries && Array.isArray(state.activeMetaSeries.streams)) {
      const streams = [...state.activeMetaSeries.streams].sort((a, b) => epNumFromItem(a) - epNumFromItem(b));
      const curEp = epNumFromItem(item);
      nextItem = streams.find((s) => epNumFromItem(s) > curEp) || null;
    } else if (Array.isArray(state.items)) {
      const sameAnimeStreams = state.items
        .filter((s) => (s.animeTitle || s.title || "").toLowerCase() === cleanCurrentTitle)
        .sort((a, b) => epNumFromItem(a) - epNumFromItem(b));
      const curEp = epNumFromItem(item);
      nextItem = sameAnimeStreams.find((s) => epNumFromItem(s) > curEp) || null;
    }

    try {
      await api("/api/session/start", {
        method: "POST",
        body: JSON.stringify({
          title: item.title,
          torrentUrl: item.torrentUrl,
          magnetUri: item.magnetUri,
          webStreamPageUrl: item.webStreamPageUrl || null,
          directStreamUrl: item.directStreamUrl || null,
          animeTitle: item.animeTitle || null,
          episodeTag: item.episodeTag || null,
          coverImageUrl: item.coverImageUrl || null,
          bannerImageUrl: item.bannerImageUrl || null,
          accentColor: item.accentColor || null,
          resumePositionMs: item.resumePositionMs || 0,
          nextEpisodeTorrentUrl: nextItem ? nextItem.torrentUrl : null,
          nextEpisodeMagnetUri: nextItem ? nextItem.magnetUri : null,
          nextEpisodeWebStreamPageUrl: nextItem ? nextItem.webStreamPageUrl : null,
          nextEpisodeTitle: nextItem ? nextItem.title : null,
          nextEpisodeTag: nextItem ? nextItem.episodeTag : null
        })
      });
    } catch (err) {
      showAlert("No se pudo iniciar la reproducción: " + err.message);
    }
  }

  // Eventos barra lateral Stremio
  for (const b of el.railBtns) {
    b.addEventListener("click", () => switchNavigation(b.dataset.nav));
  }

  // Eventos MetaDetails Drawer
  el.closeMetaDrawerBtn.addEventListener("click", () => {
    el.metaDetailsDrawer.classList.add("hidden");
  });

  el.metaDetailsDrawer.addEventListener("click", (e) => {
    if (e.target === el.metaDetailsDrawer) el.metaDetailsDrawer.classList.add("hidden");
  });

  el.toggleLibraryBtn.addEventListener("click", async () => {
    const meta = state.activeMetaSeries;
    if (!meta) return;
    state.config = await api("/api/library/toggle", {
      method: "POST",
      body: JSON.stringify({
        animeTitle: meta.animeTitle,
        coverImageUrl: meta.coverImageUrl,
        bannerImageUrl: meta.bannerImageUrl,
        accentColor: meta.accentColor,
        averageScore: meta.averageScore,
        year: meta.year,
        genres: meta.genres,
        synopsis: meta.synopsis
      })
    });
    renderMetaDetailsModal();
  });

  // Eventos buscador
  el.mainSearchInput.addEventListener("focus", () => {
    updateSearchVisualState(false);
    scheduleSuggestions();
  });

  el.mainSearchInput.addEventListener("blur", () => {
    setTimeout(() => {
      el.searchSuggestMenu.classList.add("hidden");
      updateSearchVisualState(false);
    }, 180);
  });

  el.mainSearchInput.addEventListener("input", () => {
    updateSearchVisualState(false);
    scheduleSuggestions();
  });

  el.searchForm.addEventListener("submit", (e) => {
    e.preventDefault();
    el.mainSearchInput.blur();
    state.currentSearchText = el.mainSearchInput.value.trim();
    if (state.activeNav === "nsfw") fetchAndRenderNsfwCatalog(false);
    else if (state.activeNav === "library" || state.activeNav === "downloads") switchNavigation("board");
    else fetchAndRenderCatalog();
  });

  if (el.clearSearchBtn) {
    el.clearSearchBtn.addEventListener("click", () => {
      el.mainSearchInput.value = "";
      state.currentSearchText = "";
      el.searchSuggestMenu.classList.add("hidden");
      updateSearchVisualState(false);
      fetchAndRenderCatalog();
    });
  }

  if (el.lightweightToggleBtn) {
    el.lightweightToggleBtn.addEventListener("click", () => {
      state.forceLightweight = !state.forceLightweight;
      updateSearchVisualState(false);
      fetchAndRenderCatalog();
    });
  }

  function goToRecentHome() {
    el.mainSearchInput.value = "";
    state.currentSearchText = "";
    state.forceLightweight = false;
    state.sortBy = "recent";
    el.sortSelect.value = "recent";
    updateSearchVisualState(false);
    switchNavigation("board");
    fetchAndRenderCatalog();
  }

  if (el.homeBrandBtn) el.homeBrandBtn.addEventListener("click", goToRecentHome);
  el.recentHomeBtn.addEventListener("click", goToRecentHome);
  el.resetSearchBtn.addEventListener("click", goToRecentHome);
  el.refreshBtn.addEventListener("click", fetchAndRenderCatalog);

  if (el.sortSelect) {
    el.sortSelect.addEventListener("change", () => {
      const prev = state.sortBy;
      state.sortBy = el.sortSelect.value;
      if (prev === "seeders" || state.sortBy === "seeders") {
        fetchAndRenderCatalog();
      } else {
        renderCatalogView();
      }
    });
  }

  if (el.qualityChips) {
    el.qualityChips.addEventListener("click", (e) => {
      const btn = e.target.closest(".chip");
      if (!btn) return;
      for (const c of el.qualityChips.querySelectorAll(".chip")) c.classList.remove("active");
      btn.classList.add("active");

      if (btn.dataset.genre) {
        state.activeGenre = btn.dataset.genre;
        state.activeQualityFilter = "all";
        if (el.genreSelect) el.genreSelect.value = btn.dataset.genre;
        state.currentSearchText = "";
        el.mainSearchInput.value = "";
        fetchAndRenderCatalog();
        return;
      }

      const wasGenreActive = Boolean(state.activeGenre);
      state.activeGenre = "";
      if (el.genreSelect) el.genreSelect.value = "";
      state.activeQualityFilter = btn.dataset.filter || "all";
      if (wasGenreActive) {
        fetchAndRenderCatalog();
      } else {
        renderCatalogView();
      }
    });
  }

  if (el.genreSelect) {
    el.genreSelect.addEventListener("change", () => {
      const val = el.genreSelect.value;
      if (el.qualityChips) {
        for (const c of el.qualityChips.querySelectorAll(".chip")) c.classList.remove("active");
      }
      state.activeGenre = val;
      state.activeQualityFilter = "all";
      state.currentSearchText = "";
      el.mainSearchInput.value = "";
      fetchAndRenderCatalog();
    });
  }

  if (el.loadMoreBtn) {
    el.loadMoreBtn.addEventListener("click", async () => {
      if (state.isLoadingMore) return;
      state.isLoadingMore = true;
      el.loadMoreBtn.disabled = true;
      el.loadMoreBtn.textContent = "Cargando...";
      try {
        const sourceUrl = (state.config.lastSourceUrl || "").trim();
        const saved = state.config.savedSources || [];
        const singleSourceUrl = sourceUrl.toLowerCase() === "all"
          ? (saved[0]?.url || sourceUrl)
          : sourceUrl;
        const queryText = state.currentSearchText.trim();
        const genreSlug = (state.activeGenre || "").trim();
        const effectiveUrl = (queryText || genreSlug) && saved.length > 1 ? "all" : singleSourceUrl;

        state.currentPage += 1;
        const data = await api("/api/catalog/fetch", {
          method: "POST",
          body: JSON.stringify({
            url: effectiveUrl,
            query: queryText || null,
            genre: genreSlug || null,
            page: state.currentPage,
            forceLightweight: state.forceLightweight,
            sortMode: state.sortBy === "seeders" ? "seeders" : "recent"
          })
        });

        const incoming = data.items || [];
        if (incoming.length > 0) {
          const seen = new Set(state.items.map((x) => (x.animeTitle || x.title).toLowerCase()));
          for (const item of incoming) {
            const k = (item.animeTitle || item.title).toLowerCase();
            if (!seen.has(k)) {
              seen.add(k);
              state.items.push(item);
            }
          }
          renderCatalogView();
        } else {
          el.loadMoreBtn.textContent = "No hay más animes";
          setTimeout(() => { el.loadMoreBtn.textContent = "Ver más"; }, 1800);
        }
      } catch (err) {
        showAlert(err.message);
      } finally {
        state.isLoadingMore = false;
        el.loadMoreBtn.disabled = false;
        if (el.loadMoreBtn.textContent === "Cargando...") {
          el.loadMoreBtn.textContent = "Ver más";
        }
      }
    });
  }

  let resizeSymTimer = null;
  window.addEventListener("resize", () => {
    clearTimeout(resizeSymTimer);
    resizeSymTimer = setTimeout(() => {
      if (state.activeNav === "board" && state.items.length > 0) {
        renderCatalogView();
      }
    }, 150);
  });

  // Eventos Opciones
  el.openSettingsBtn.addEventListener("click", openSettingsModal);
  el.emptyOpenSettingsBtn.addEventListener("click", openSettingsModal);
  el.closeSettingsBtn.addEventListener("click", closeSettingsModal);

  el.settingsModal.addEventListener("click", (e) => {
    if (e.target === el.settingsModal) closeSettingsModal();
  });

  if (el.nsfwLoadMoreBtn) {
    el.nsfwLoadMoreBtn.addEventListener("click", () => fetchAndRenderNsfwCatalog(true));
  }

  el.settingsSourceForm.addEventListener("submit", async (e) => {
    e.preventDefault();
    const url = el.settingsUrlInput.value.trim();
    const name = el.settingsNameInput.value.trim();
    if (!url) return;

    state.config = await api("/api/config/sources", {
      method: "POST",
      body: JSON.stringify({ name, url })
    });

    closeSettingsModal();
    if (isAdultSourceUrl(url)) {
      switchNavigation("nsfw");
    } else {
      switchNavigation("board");
      await fetchAndRenderCatalog();
    }
  });

  el.engineSettingsForm.addEventListener("submit", async (e) => {
    e.preventDefault();
    state.config = await api("/api/config/engine", {
      method: "POST",
      body: JSON.stringify({
        torrentProfile: el.torrentProfileSelect.value,
        maxCacheSizeGb: parseInt(el.cacheSizeSelect.value, 10) || 6
      })
    });
    closeSettingsModal();
  });

  if (el.autoUpdateForm) {
    el.autoUpdateForm.addEventListener("submit", async (e) => {
      e.preventDefault();
      state.config = await api("/api/config/updater", {
        method: "POST",
        body: JSON.stringify({
          autoUpdateEnabled: el.autoUpdateToggle?.checked !== false,
          updateFolderUrl: el.updateFolderInput?.value.trim() || null
        })
      });
      if (el.updateStatusText) el.updateStatusText.textContent = "Preferencias de actualización guardadas.";
    });
  }

  const useGitHubUpdateBtn = document.getElementById("useGitHubUpdateBtn");
  const useMediaFireUpdateBtn = document.getElementById("useMediaFireUpdateBtn");
  if (useGitHubUpdateBtn && el.updateFolderInput) {
    useGitHubUpdateBtn.addEventListener("click", () => {
      el.updateFolderInput.value = "https://github.com/NierPe/AnimeW";
      if (el.updateStatusText) el.updateStatusText.textContent = "Origen seleccionado: GitHub Releases (pulsa Guardar para aplicar).";
    });
  }
  if (useMediaFireUpdateBtn && el.updateFolderInput) {
    useMediaFireUpdateBtn.addEventListener("click", () => {
      el.updateFolderInput.value = "https://app.mediafire.com/folder/5t179wadqxyzb";
      if (el.updateStatusText) el.updateStatusText.textContent = "Origen seleccionado: MediaFire (pulsa Guardar para aplicar).";
    });
  }

  if (el.checkUpdateNowBtn) {
    el.checkUpdateNowBtn.addEventListener("click", async () => {
      if (el.updateStatusText) el.updateStatusText.textContent = "Comprobando actualizaciones...";
      el.checkUpdateNowBtn.disabled = true;
      try {
        const res = await api("/api/update/check", { method: "POST" });
        if (el.updateStatusText) el.updateStatusText.textContent = res.message || "Comprobación completada.";
      } catch (err) {
        if (el.updateStatusText) el.updateStatusText.textContent = `Error: ${err.message}`;
      } finally {
        el.checkUpdateNowBtn.disabled = false;
      }
    });
  }

  el.loadSampleBtn.addEventListener("click", async () => {
    state.config = await api("/api/config/sources", {
      method: "POST",
      body: JSON.stringify({ name: "PeerTube Abierto (Ejemplo)", url: SAMPLE_OPEN_FEED })
    });
    closeSettingsModal();
    await fetchAndRenderCatalog();
  });

  el.directMagnetForm.addEventListener("submit", (e) => {
    e.preventDefault();
    const magnet = el.directMagnetInput.value.trim();
    if (!magnet.startsWith("magnet:?")) {
      showAlert("Introduce un enlace magnet:? válido.");
      return;
    }
    closeSettingsModal();
    startStreamingItem({
      title: "Enlace Magnet Directo",
      magnetUri: magnet,
      torrentUrl: null
    });
  });

  if (el.copyWalletBtn && el.supportWalletInput) {
    el.copyWalletBtn.addEventListener("click", async () => {
      try {
        await navigator.clipboard.writeText("0x132809aE259f5Ae49cE57B0A9F2cefdAfb667a4d");
        el.copyWalletBtn.textContent = "¡Copiada!";
        setTimeout(() => { el.copyWalletBtn.textContent = "Copiar"; }, 1800);
      } catch {
        el.supportWalletInput.select();
      }
    });
  }

  for (const btn of document.querySelectorAll(".welcome-add-src")) {
    btn.addEventListener("click", async () => {
      const name = btn.dataset.name;
      const url = btn.dataset.url;
      if (!url) return;
      btn.disabled = true;
      btn.textContent = "Agregada ✓";
      state.config = await api("/api/config/sources", {
        method: "POST",
        body: JSON.stringify({ name, url })
      });
      await fetchAndRenderCatalog();
    });
  }

  if (el.welcomeCloseBtn && el.welcomeModal) {
    el.welcomeCloseBtn.addEventListener("click", async () => {
      el.welcomeModal.classList.add("hidden");
      try {
        state.config = await api("/api/config/welcome-seen", { method: "POST" });
      } catch {
      }
    });
  }

  (async function init() {
    try {
      state.config = await api("/api/config");
      await refreshDownloads();
      updateSearchVisualState(false);
      if (el.welcomeModal && !state.config.hasSeenWelcome) {
        el.welcomeModal.classList.remove("hidden");
      }
      await fetchAndRenderCatalog();
    } catch (err) {
      showAlert("Error conectando con el motor local: " + err.message);
    }
  })();
})();
