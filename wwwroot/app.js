(() => {
  const LIGHT_KEYWORDS_REGEX = /\b(?:x265|hevc|h\.?265|av1|ligero)\b/i;
  let catalogFetchToken = 0;

  const state = {
    config: {
      lastSourceUrl: "",
      torrentProfile: "ultra-fast",
      maxCacheSizeGb: 6,
      savedSources: [],
      continueWatching: [],
      library: []
    },
    activeNav: "board", // board | nsfw | library | downloads | schedule
    lastCatalogNav: "board",
    catalog: null,
    items: [],
    scheduleItems: [],
    activeScheduleDay: -1,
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
    activeMetaEpisodeFilter: "ALL",
    activeLibraryTab: "all"
  };

  const el = {
    railBtns: document.querySelectorAll(".rail-btn[data-nav]"),
    homeBrandBtn: document.getElementById("homeBrandBtn"),
    sidebarCollapseBtn: document.getElementById("sidebarCollapseBtn"),
    sidebarExpandBtn: document.getElementById("sidebarExpandBtn"),
    appShell: document.querySelector(".app-shell"),
    recentHomeBtn: document.getElementById("recentHomeBtn"),
    searchForm: document.getElementById("searchForm"),
    searchToggleBtn: document.getElementById("searchToggleBtn"),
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
    loadingLogoLoader: document.getElementById("loadingLogoLoader"),
    loadingText: document.getElementById("loadingText"),

    librarySection: document.getElementById("librarySection"),
    libraryCountBadge: document.getElementById("libraryCountBadge"),
    libraryGrid: document.getElementById("libraryGrid"),
    downloadsSection: document.getElementById("downloadsSection"),
    downloadsCountBadge: document.getElementById("downloadsCountBadge"),
    downloadsGrid: document.getElementById("downloadsGrid"),
    scheduleSection: document.getElementById("scheduleSection"),
    scheduleCountBadge: document.getElementById("scheduleCountBadge"),
    scheduleDayPills: document.getElementById("scheduleDayPills"),
    scheduleGrid: document.getElementById("scheduleGrid"),

    catalogSection: document.getElementById("catalogSection"),
    continueWatchingSection: document.getElementById("continueWatchingSection"),
    continueWatchingRow: document.getElementById("continueWatchingRow"),
    heroBanner: document.getElementById("heroBanner"),
    feedTitleHeading: document.getElementById("feedTitleHeading"),
    itemCountBadge: document.getElementById("itemCountBadge"),
    activeModePill: document.getElementById("activeModePill"),
    qualityChips: document.getElementById("qualityChips"),
    homeSourceSelect: document.getElementById("homeSourceSelect"),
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
    downloadsDirForm: document.getElementById("downloadsDirForm"),
    downloadsDirInput: document.getElementById("downloadsDirInput"),
    pickDownloadsDirBtn: document.getElementById("pickDownloadsDirBtn"),
    downloadsDirStatusText: document.getElementById("downloadsDirStatusText"),
    telegramStatusBadge: document.getElementById("telegramStatusBadge"),
    telegramLoginForm: document.getElementById("telegramLoginForm"),
    tgApiIdInput: document.getElementById("tgApiIdInput"),
    tgApiHashInput: document.getElementById("tgApiHashInput"),
    tgPhoneInput: document.getElementById("tgPhoneInput"),
    tgConnectBtn: document.getElementById("tgConnectBtn"),
    tgLogoutBtn: document.getElementById("tgLogoutBtn"),
    telegramVerifyForm: document.getElementById("telegramVerifyForm"),
    tgVerifyInput: document.getElementById("tgVerifyInput"),
    resetThemeBtn: document.getElementById("resetThemeBtn"),
    themePresetRow: document.getElementById("themePresetRow"),
    cardDensityRow: document.getElementById("cardDensityRow"),
    exportBackupBtn: document.getElementById("exportBackupBtn"),
    importBackupBtn: document.getElementById("importBackupBtn"),
    importBackupFileInput: document.getElementById("importBackupFileInput"),
    libraryStatusTabs: document.getElementById("libraryStatusTabs"),
    surpriseMeBtn: document.getElementById("surpriseMeBtn"),
    metaLibraryStatusGroup: document.getElementById("metaLibraryStatusGroup"),
    lanQrImg: document.getElementById("lanQrImg"),
    lanUrlInput: document.getElementById("lanUrlInput"),
    copyLanUrlBtn: document.getElementById("copyLanUrlBtn"),
    themePrimaryInput: document.getElementById("themePrimaryInput"),
    themeAccentInput: document.getElementById("themeAccentInput"),
    themeBgInput: document.getElementById("themeBgInput"),
    themeSurfaceInput: document.getElementById("themeSurfaceInput"),
    themeTextInput: document.getElementById("themeTextInput"),
    autoUpdateForm: document.getElementById("autoUpdateForm"),
    autoUpdateToggle: document.getElementById("autoUpdateToggle"),
    updateFolderInput: document.getElementById("updateFolderInput"),
    checkUpdateNowBtn: document.getElementById("checkUpdateNowBtn"),
    updateStatusText: document.getElementById("updateStatusText"),
    appVersionBadge: document.getElementById("appVersionBadge"),
    welcomeModal: document.getElementById("welcomeModal"),
    welcomeCloseBtn: document.getElementById("welcomeCloseBtn"),
    updatePromptModal: document.getElementById("updatePromptModal"),
    updatePromptText: document.getElementById("updatePromptText"),
    updatePromptStatus: document.getElementById("updatePromptStatus"),
    dismissUpdateBtn: document.getElementById("dismissUpdateBtn"),
    confirmUpdateNowBtn: document.getElementById("confirmUpdateNowBtn"),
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
    el.searchForm.classList.toggle("searching-active", isSearchingNow && val.trim().length > 0);
    if (val.trim().length > 0) {
      el.searchForm.classList.add("expanded");
    }

    el.searchTypoMirror.textContent = "";
    el.mainSearchInput.classList.remove("typo-overlay-mode");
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

  function switchNavigation(navName, options = {}) {
    const prevNav = state.activeNav;
    state.activeNav = navName;
    for (const b of el.railBtns) {
      b.classList.toggle("active", b.dataset.nav === navName);
    }

    el.catalogSection.classList.add("hidden");
    el.librarySection.classList.add("hidden");
    if (el.downloadsSection) el.downloadsSection.classList.add("hidden");
    if (el.scheduleSection) el.scheduleSection.classList.add("hidden");
    const azSec = document.getElementById("azSection");
    const plSec = document.getElementById("playlistsSection");
    if (azSec) azSec.classList.add("hidden");
    if (plSec) plSec.classList.add("hidden");
    el.emptyState.classList.add("hidden");
    el.noResultsState.classList.add("hidden");

    if (navName === "az" || navName === "playlists") {
      const target = navName === "az" ? azSec : plSec;
      if (target) target.classList.remove("hidden");
      window.dispatchEvent(new CustomEvent("animew:nav", { detail: { navName } }));
      return;
    }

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

    if (navName === "schedule") {
      if (el.scheduleSection) el.scheduleSection.classList.remove("hidden");
      fetchAndRenderSchedule();
      return;
    }

    if (state.lastCatalogNav !== navName && (navName === "nsfw" || navName === "board")) {
      state.lastCatalogNav = navName;
      state.currentSearchText = "";
      if (el.mainSearchInput) el.mainSearchInput.value = "";
      state.activeGenre = "";
      if (el.genreSelect) el.genreSelect.value = "";
      state.activeQualityFilter = "all";
      if (el.qualityChips) {
        for (const c of el.qualityChips.querySelectorAll(".chip")) {
          c.classList.toggle("active", c.dataset.filter === "all");
        }
      }
      state.items = [];
      updateSearchVisualState(false);
      if (!options.keepSearch) {
        fetchAndRenderCatalog();
        return;
      }
    }

    if (navName === "board" || navName === "nsfw") {
      state.lastCatalogNav = navName;
    }

    if (!options.keepSearch && navName === "board" && (prevNav === "board" || state.items.length === 0)) {
      state.currentSearchText = "";
      if (el.mainSearchInput) el.mainSearchInput.value = "";
      state.activeGenre = "";
      if (el.genreSelect) el.genreSelect.value = "";
      state.activeQualityFilter = "all";
      if (el.qualityChips) {
        for (const c of el.qualityChips.querySelectorAll(".chip")) {
          c.classList.toggle("active", c.dataset.filter === "all");
        }
      }
      state.items = [];
      updateSearchVisualState(false);
      fetchAndRenderCatalog();
      return;
    }

    if (options.keepSearch) {
      fetchAndRenderCatalog();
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
  async function fetchAndRenderSchedule() {
    if (!el.scheduleGrid) return;
    if (state.scheduleItems.length === 0) {
      el.scheduleGrid.innerHTML = "<div style='color:#94a3b8;padding:16px;'>Cargando calendario semanal...</div>";
      try {
        const data = await api("/api/schedule");
        state.scheduleItems = data.items || [];
      } catch (err) {
        el.scheduleGrid.innerHTML = `<div style='color:#f87171;padding:16px;'>Error cargando calendario: ${err.message}</div>`;
        return;
      }
    }
    renderScheduleView();
  }

  function renderScheduleView() {
    if (!el.scheduleGrid || !el.scheduleDayPills) return;
    const dayNames = ["Dom", "Lun", "Mar", "Mié", "Jue", "Vie", "Sáb"];
    const todayDow = new Date().getDay();

    const pills = [
      { key: -1, label: "Todos (7 días)" },
      { key: todayDow, label: `Hoy (${dayNames[todayDow]})` }
    ];
    for (let offset = 1; offset < 7; offset++) {
      const dow = (todayDow + offset) % 7;
      pills.push({ key: dow, label: dayNames[dow] });
    }

    el.scheduleDayPills.innerHTML = "";
    for (const p of pills) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "chip" + (state.activeScheduleDay === p.key ? " active" : "");
      btn.textContent = p.label;
      btn.addEventListener("click", () => {
        state.activeScheduleDay = p.key;
        renderScheduleView();
      });
      el.scheduleDayPills.appendChild(btn);
    }

    const filtered = state.activeScheduleDay === -1
      ? state.scheduleItems
      : state.scheduleItems.filter((it) => new Date(it.airingAtUnix * 1000).getDay() === state.activeScheduleDay);

    if (el.scheduleCountBadge) el.scheduleCountBadge.textContent = `${filtered.length} estrenos`;
    el.scheduleGrid.innerHTML = "";

    for (const item of filtered) {
      const dt = new Date(item.airingAtUnix * 1000);
      const timeStr = dt.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
      const dayLabel = `${dayNames[dt.getDay()]} · ${timeStr}`;
      const inLib = isAnimeInLibrary(item.title);

      const card = document.createElement("div");
      card.className = "stremio-poster-card";

      const wrap = document.createElement("div");
      wrap.className = "stremio-poster-wrap";
      wrap.style.background = gradientForTitle(item.title);

      if (item.coverUrl) {
        const img = document.createElement("img");
        img.loading = "lazy";
        img.src = item.coverUrl;
        img.addEventListener("error", () => img.remove());
        wrap.appendChild(img);
      }

      if (item.averageScore) {
        const sc = document.createElement("span");
        sc.className = "poster-score-pill";
        sc.textContent = `★ ${item.averageScore}%`;
        wrap.appendChild(sc);
      }

      const cnt = document.createElement("span");
      cnt.className = "poster-streams-count";
      cnt.textContent = `Ep. ${item.episode}`;
      wrap.appendChild(cnt);

      const foot = document.createElement("div");
      foot.className = "stremio-poster-footer";

      const nm = document.createElement("div");
      nm.className = `stremio-poster-name ${fontClassForTitle(item.title)}`;
      nm.textContent = item.title;

      const sb = document.createElement("div");
      sb.className = "stremio-poster-sub";
      sb.textContent = inLib ? `♥ En biblioteca · ${dayLabel}` : dayLabel;

      foot.append(nm, sb);
      card.append(wrap, foot);
      card.addEventListener("click", () => triggerSearchWithTitle(item.title, false, true));
      el.scheduleGrid.appendChild(card);
    }
  }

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
    if (/animeflv|tioanime|tiohentai|jkanime|monoschinos/i.test(url)) {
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

      const keepBtn = document.createElement("button");
      keepBtn.type = "button";
      const isProtected = (state.config?.protectedOfflineFiles || []).some(
        (f) => f.toLowerCase() === (dl.fileName || "").toLowerCase()
      );
      keepBtn.className = `btn btn-ghost btn-xs ${isProtected ? "btn-lib-active" : ""}`;
      keepBtn.title = isProtected ? "Protegido contra auto-limpieza" : "Conservar (no borrar al auto-limpiar)";
      keepBtn.textContent = isProtected ? "🔒" : "🔓";
      keepBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        state.config = await api("/api/downloads/protect", {
          method: "POST",
          body: JSON.stringify({ fileName: dl.fileName })
        });
        renderDownloadsView();
      });

      dlActions.append(playOffBtn, keepBtn, delOffBtn);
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

  const LIB_STATUS_LABELS = {
    watching: "▶ Viendo",
    plan: "⏳ Pendiente",
    completed: "✓ Completado",
    favorite: "★ Favorito"
  };

  function isEpisodeWatched(animeTitle, episodeTagOrTitle) {
    const completed = state.config?.completedEpisodes || [];
    if (!completed.length) return false;
    const key = `${(animeTitle || "").trim().toLowerCase()}::${(episodeTagOrTitle || "").trim().toLowerCase()}`;
    return completed.some((k) => k.toLowerCase() === key);
  }

  function renderLibraryView() {
    const allLib = state.config.library || [];
    const activeTab = state.activeLibraryTab || "all";
    const lib = activeTab === "all"
      ? allLib
      : allLib.filter((x) => (x.status || "watching") === activeTab);

    if (el.libraryStatusTabs) {
      for (const b of el.libraryStatusTabs.querySelectorAll("[data-lib-tab]")) {
        b.classList.toggle("active", b.dataset.libTab === activeTab);
      }
    }

    el.libraryGrid.innerHTML = "";
    el.libraryCountBadge.textContent = `${lib.length} anime${lib.length === 1 ? "" : "s"}`;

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

      const stBadge = document.createElement("span");
      stBadge.className = "lib-status-badge";
      stBadge.textContent = LIB_STATUS_LABELS[entry.status || "watching"] || LIB_STATUS_LABELS.watching;
      wrap.appendChild(stBadge);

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
    openMetaDetailsForAnime(animeTitle, lead.releaseGroup || null);

    const currentStreams = state.activeMetaSeries?.streams || [];
    if (currentStreams.length <= 2 && lead.webStreamPageUrl && animeTitle) {
      try {
        const saved = state.config.savedSources || [];
        const isNsfwMode = state.activeNav === "nsfw";
        const poolSources = isNsfwMode
          ? saved.filter((s) => isAdultSourceUrl(s.url))
          : saved.filter((s) => !isAdultSourceUrl(s.url));
        let effectiveUrl = (state.config.lastSourceUrl || "").trim();
        if (isNsfwMode && !isAdultSourceUrl(effectiveUrl)) {
          effectiveUrl = poolSources[0]?.url || "";
        } else if (!isNsfwMode && isAdultSourceUrl(effectiveUrl)) {
          effectiveUrl = poolSources[0]?.url || "";
        }
        if (!effectiveUrl || effectiveUrl.toLowerCase() === "all") {
          effectiveUrl = poolSources[0]?.url || effectiveUrl;
        }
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

  function openMetaDetailsForAnime(animeTitle, preferredReleaseGroup = null) {
    let matching = state.items.filter(
      (i) => (i.animeTitle || "").toLowerCase() === (animeTitle || "").toLowerCase()
    );
    if (preferredReleaseGroup) {
      const bySource = matching.filter(
        (i) => (i.releaseGroup || "").toLowerCase() === preferredReleaseGroup.toLowerCase()
      );
      if (bySource.length > 0) matching = bySource;
    }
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

    const libEntry = (state.config.library || []).find(
      (x) => x.animeTitle.toLowerCase() === meta.animeTitle.toLowerCase()
    );
    const inLib = Boolean(libEntry);
    el.toggleLibraryBtn.textContent = inLib ? "♥ Guardado en Mi Biblioteca" : "+ Añadir a Mi Biblioteca";

    if (el.metaLibraryStatusGroup) {
      el.metaLibraryStatusGroup.classList.toggle("hidden", !inLib);
      if (inLib) {
        const curSt = libEntry.status || "watching";
        for (const b of el.metaLibraryStatusGroup.querySelectorAll("[data-meta-status]")) {
          b.classList.toggle("active", b.dataset.metaStatus === curSt);
        }
      }
    }

    // Píldoras de episodios únicos
    const episodeSet = [];
    const seenEp = new Set();
    let watchedCountInSeries = 0;
    for (const st of meta.streams) {
      const ep = st.episodeTag || "Especial / Otro";
      if (!seenEp.has(ep)) {
        seenEp.add(ep);
        episodeSet.push(ep);
        if (isEpisodeWatched(meta.animeTitle, st.episodeTag || st.title)) {
          watchedCountInSeries++;
        }
      }
    }

    if (watchedCountInSeries > 0) {
      const wp = document.createElement("span");
      wp.className = "meta-pill";
      wp.style.color = "#6ee7b7";
      wp.textContent = `✓ ${watchedCountInSeries} visto${watchedCountInSeries === 1 ? "" : "s"}`;
      el.metaBadgesRow.appendChild(wp);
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
      const epWatched = isEpisodeWatched(meta.animeTitle, ep);
      const p = document.createElement("button");
      p.type = "button";
      p.className = "ep-pill" + (state.activeMetaEpisodeFilter === ep ? " active" : "") + (epWatched ? " watched" : "");
      p.textContent = epWatched ? `✓ ${ep}` : ep;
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

      const epTagKey = st.episodeTag || st.title;
      const watchedNow = isEpisodeWatched(meta.animeTitle, epTagKey);
      const watchedBtn = document.createElement("button");
      watchedBtn.type = "button";
      watchedBtn.className = "watched-ep-badge" + (watchedNow ? " is-watched" : "");
      watchedBtn.title = watchedNow ? "Marcar como no visto" : "Marcar como visto";
      watchedBtn.textContent = watchedNow ? "✓ Visto" : "○ Visto";
      watchedBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        state.config = await api("/api/history/watched", {
          method: "POST",
          body: JSON.stringify({ animeTitle: meta.animeTitle, episodeTag: epTagKey })
        });
        renderMetaDetailsModal();
      });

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

        row.append(provCol, descCol, watchedBtn, dlBadge, delDlBtn, playBtn);
      } else {
        row.append(provCol, descCol, watchedBtn, playBtn);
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

  function triggerSearchWithTitle(animeName, useX265, singleHomeSourceOnly = false) {
    el.searchSuggestMenu.classList.add("hidden");
    const finalQuery = useX265 ? `${animeName} x265` : animeName;
    el.mainSearchInput.value = finalQuery;
    el.mainSearchInput.blur();
    state.currentSearchText = finalQuery;
    state.searchSingleSourceOnly = Boolean(singleHomeSourceOnly);
    if (state.activeNav !== "board" && state.activeNav !== "nsfw") {
      switchNavigation("board", { keepSearch: true });
    } else {
      fetchAndRenderCatalog();
    }
  }

  function openSettingsModal() {
    el.settingsUrlInput.value = state.config.lastSourceUrl === "all" ? "" : (state.config.lastSourceUrl || "");
    el.settingsNameInput.value = "";
    if (el.downloadsDirInput) el.downloadsDirInput.value = state.config.customDownloadsDir || "";
    if (el.downloadsDirStatusText) el.downloadsDirStatusText.textContent = "";
    if (el.autoUpdateToggle) el.autoUpdateToggle.checked = state.config.autoUpdateEnabled !== false;
    if (el.updateFolderInput) {
      const u = state.config.updateFolderUrl || "";
      el.updateFolderInput.value = (!u || /mediafire\.com/i.test(u))
        ? "https://github.com/NierPe/AnimeW"
        : u;
    }
    if (el.updateStatusText) el.updateStatusText.textContent = "";
    if (el.tgApiIdInput && state.config.telegramApiId) el.tgApiIdInput.value = state.config.telegramApiId;
    if (el.tgApiHashInput && state.config.telegramApiHash) el.tgApiHashInput.value = state.config.telegramApiHash;
    if (el.tgPhoneInput && state.config.telegramPhone) el.tgPhoneInput.value = state.config.telegramPhone;
    refreshTelegramStatus();
    renderSettingsSourcesList();
    el.settingsModal.classList.remove("hidden");
  }

  function renderTelegramStatus(st) {
    if (!el.telegramStatusBadge) return;
    if (st.authState === "connected") {
      el.telegramStatusBadge.style.color = "var(--success, #22c55e)";
      el.telegramStatusBadge.textContent = `Conectado como ${st.connectedUser || st.phoneNumber || "Usuario Telegram"}`;
      if (el.telegramVerifyForm) el.telegramVerifyForm.classList.add("hidden");
      if (el.tgLogoutBtn) el.tgLogoutBtn.classList.remove("hidden");
    } else if (st.authState === "waiting_code") {
      el.telegramStatusBadge.style.color = "var(--accent)";
      el.telegramStatusBadge.textContent = "Introduce el código de verificación enviado a tu Telegram:";
      if (el.telegramVerifyForm) el.telegramVerifyForm.classList.remove("hidden");
      if (el.tgVerifyInput) el.tgVerifyInput.placeholder = "Código de verificación";
    } else if (st.authState === "waiting_password") {
      el.telegramStatusBadge.style.color = "var(--accent)";
      el.telegramStatusBadge.textContent = "Tu cuenta tiene verificación en dos pasos (2FA). Introduce tu contraseña:";
      if (el.telegramVerifyForm) el.telegramVerifyForm.classList.remove("hidden");
      if (el.tgVerifyInput) el.tgVerifyInput.placeholder = "Contraseña 2FA";
    } else {
      el.telegramStatusBadge.style.color = st.lastError ? "#ef4444" : "var(--text-muted)";
      el.telegramStatusBadge.textContent = st.lastError
        ? `Error: ${st.lastError}`
        : "Desconectado · Obtén tu API ID y API Hash en my.telegram.org";
      if (el.telegramVerifyForm) el.telegramVerifyForm.classList.add("hidden");
      if (el.tgLogoutBtn) el.tgLogoutBtn.classList.toggle("hidden", !st.hasSession);
    }
  }

  async function refreshTelegramStatus() {
    try {
      const st = await api("/api/telegram/status");
      renderTelegramStatus(st);
    } catch {}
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
        state.config = await api("/api/config/sources/select", {
          method: "POST",
          body: JSON.stringify({ url: src.url })
        });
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
    const myToken = ++catalogFetchToken;
    const saved = state.config.savedSources || [];
    const isNsfwMode = state.activeNav === "nsfw";
    let sourceUrl = (state.config.lastSourceUrl || "").trim();

    if (isNsfwMode) {
      const adultSrc = saved.find((s) => isAdultSourceUrl(s.url));
      sourceUrl = adultSrc ? adultSrc.url : (isAdultSourceUrl(sourceUrl) ? sourceUrl : "");
      if (!sourceUrl) {
        el.catalogSection.classList.add("hidden");
        el.librarySection.classList.add("hidden");
        el.emptyState.classList.add("hidden");
        el.loadingState.classList.add("hidden");
        el.noResultsText.textContent = "Sin fuente +18 configurada. Agrega https://tiohentai.com/ en ⚙ Opciones para ver contenido +18 aquí.";
        el.noResultsState.classList.remove("hidden");
        return;
      }
    } else {
      if (isAdultSourceUrl(sourceUrl)) {
        const sfw = saved.find((s) => !isAdultSourceUrl(s.url));
        sourceUrl = sfw ? sfw.url : "";
      }
      if (!sourceUrl) {
        el.catalogSection.classList.add("hidden");
        el.librarySection.classList.add("hidden");
        el.noResultsState.classList.add("hidden");
        el.loadingState.classList.add("hidden");
        el.emptyState.classList.remove("hidden");
        return;
      }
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

    if (!queryText && !genreSlug) {
      if (el.loadingLogoLoader) el.loadingLogoLoader.classList.remove("hidden");
      el.loadingTitleFill.classList.add("hidden");
      el.loadingText.textContent = "Estrenos recientes";
    } else {
      if (el.loadingLogoLoader) el.loadingLogoLoader.classList.add("hidden");
      el.loadingTitleFill.classList.remove("hidden");
      const displayAnime = cleanDisplayQuery(queryText) || genreSlug.toUpperCase();
      el.loadingTitleFill.className = "loading-typo-fill";
      el.loadingTitleFill.textContent = displayAnime.toUpperCase();
      el.loadingTitleFill.setAttribute("data-text", displayAnime.toUpperCase());
      el.loadingText.textContent = genreSlug
        ? `Buscando los mejores animes de ${genreSlug} en tus webs...`
        : "Buscando capítulos recientes, sinopsis y portadas oficiales...";
    }

    updateSearchVisualState(true);

    try {
      const remoteSort = state.sortBy === "seeders" ? "seeders" : "recent";
      const poolSources = isNsfwMode
        ? saved.filter((s) => isAdultSourceUrl(s.url))
        : saved.filter((s) => !isAdultSourceUrl(s.url));
      const singleSourceUrl = sourceUrl.toLowerCase() === "all"
        ? (poolSources[0]?.url || sourceUrl)
        : sourceUrl;
      const useSingleSourceOnly = Boolean(state.searchSingleSourceOnly);
      state.searchSingleSourceOnly = false;
      const effectiveUrl = (!useSingleSourceOnly && (queryText || genreSlug) && poolSources.length > 1)
        ? "all"
        : singleSourceUrl;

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
      if (myToken !== catalogFetchToken) return;

      state.catalog = data;
      state.items = data.items || [];

      if (state.items.length === 0) {
        el.noResultsText.textContent = queryText
          ? `No se encontraron resultados para "${queryText}"${data.lightweightMode ? " en formato x265/HEVC" : ""}.`
          : "La fuente configurada no devolvió episodios en este momento.";
        el.noResultsState.classList.remove("hidden");
      } else {
        el.feedTitleHeading.textContent = queryText
          ? `Resultados para "${queryText}"`
          : (data.feedTitle && !data.feedTitle.includes(" + ") ? data.feedTitle : "Subidas recientes");
        if (data.lightweightMode) {
          el.activeModePill.textContent = "🪶 Modo Ligero x265/HEVC · Más recientes";
          el.activeModePill.classList.add("light-pill");
        } else {
          el.activeModePill.textContent = "⚡ Priorizando más recientes";
          el.activeModePill.classList.remove("light-pill");
        }

        // Renderizar página 1 inmediatamente sin bloquear esperando página 2
        renderCatalogView();
        el.catalogSection.classList.remove("hidden");
        if (!queryText && !genreSlug && state.activeNav === "board") {
          checkLibraryNewEpisodesNotification();
        }

        // Si estamos en Inicio sin búsqueda/género y hay pocos elementos, completar página 2 en segundo plano
        if (!queryText && !genreSlug && state.items.length > 0 && state.items.length < 24) {
          api("/api/catalog/fetch", {
            method: "POST",
            body: JSON.stringify({
              url: singleSourceUrl,
              query: null,
              genre: null,
              page: 2,
              forceLightweight: state.forceLightweight,
              sortMode: remoteSort
            })
          }).then((page2) => {
            if (myToken !== catalogFetchToken) return;
            if (Array.isArray(page2?.items) && page2.items.length > 0) {
              state.currentPage = 2;
              const seen = new Set(state.items.map((x) => (x.animeTitle || x.title).toLowerCase()));
              let added = false;
              for (const extra of page2.items) {
                const k = (extra.animeTitle || extra.title).toLowerCase();
                if (!seen.has(k)) {
                  seen.add(k);
                  state.items.push(extra);
                  added = true;
                }
              }
              if (added) renderCatalogView();
            }
          }).catch(() => { });
        }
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
    const isNsfwMode = state.activeNav === "nsfw";
    let list = state.items.filter((item) => isNsfwMode ? isAdultItem(item) : !isAdultItem(item));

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

  function formatSourceLabel(raw) {
    const s = (raw || "").trim();
    if (/animeflv/i.test(s)) return "AnimeFLV";
    if (/jkanime/i.test(s)) return "JKAnime";
    if (/monoschinos/i.test(s)) return "MonosChinos";
    if (/animeav1/i.test(s)) return "AnimeAV1";
    if (/tioanime/i.test(s)) return "TioAnime";
    if (/bibliokudo/i.test(s)) return "BiblioKudo";
    return s.replace(/^https?:\/\/(www\.)?/i, "").replace(/\/+$/, "");
  }

  function renderHomeSourceSelector() {
    if (!el.homeSourceSelect) return;
    const saved = state.config.savedSources || [];
    const sfwSources = saved.filter((s) => !isAdultSourceUrl(s.url));

    if (state.activeNav === "nsfw" || sfwSources.length === 0) {
      el.homeSourceSelect.classList.add("hidden");
      return;
    }

    el.homeSourceSelect.classList.remove("hidden");
    el.homeSourceSelect.innerHTML = "";

    for (const src of sfwSources) {
      const opt = document.createElement("option");
      opt.value = src.url;
      opt.textContent = `🌐 ${formatSourceLabel(src.name || src.url)}`;
      el.homeSourceSelect.appendChild(opt);
    }

    if (sfwSources.length > 1) {
      const allOpt = document.createElement("option");
      allOpt.value = "all";
      allOpt.textContent = "⚡ Todas (Inicio: 1ª)";
      el.homeSourceSelect.appendChild(allOpt);
    }

    const active = (state.config.lastSourceUrl || "").trim();
    const match = Array.from(el.homeSourceSelect.options).find(
      (o) => o.value.toLowerCase() === active.toLowerCase()
    );
    el.homeSourceSelect.value = match ? match.value : sfwSources[0].url;
  }

  function renderCatalogView() {
    renderContinueWatching();
    renderHomeSourceSelector();
    if (el.genreSelect) {
      el.genreSelect.classList.toggle("hidden", state.activeNav === "nsfw");
    }

    const filtered = getFilteredAndSortedItems();

    // Ventana principal agrupada en muro de pósters estilo Stremio Discover
    el.heroBanner.classList.add("hidden");
    const isSearching = Boolean(state.currentSearchText.trim());
    const epNumOf = (it) => {
      const m = (it.episodeTag || it.title || "").match(/(?:Ep\.?|Episodio|Cap\.?|E)?\s*0*(\d+(?:\.\d+)?)/i);
      return m ? parseFloat(m[1]) : Number.MAX_SAFE_INTEGER;
    };
    const groups = new Map();
    for (const item of filtered) {
      const baseKey = (item.animeTitle || item.title).toLowerCase().trim();
      const key = isSearching
        ? `${baseKey}||${(item.releaseGroup || "").toLowerCase().trim()}`
        : baseKey;
      if (!groups.has(key)) {
        groups.set(key, { lead: item, firstEp: item, count: 1 });
      } else {
        const g = groups.get(key);
        g.count++;
        if (epNumOf(item) < epNumOf(g.firstEp)) {
          g.firstEp = item;
        }
        if (!g.lead.coverImageUrl && item.coverImageUrl) {
          g.lead.coverImageUrl = item.coverImageUrl;
        }
      }
    }

    const allGroups = Array.from(groups.values());
    const gridW = el.catalogGrid.clientWidth || Math.max(400, window.innerWidth - 150);
    const cols = Math.max(2, Math.floor((gridW + 20) / (185 + 20)));
    const symCount = allGroups.length >= cols
      ? Math.floor(allGroups.length / cols) * cols
      : allGroups.length;
    const visibleGroups = allGroups.slice(0, symCount);

    // Conservar elementos <img> ya cargados en pantalla para que jamás parpadeen ni desaparezcan al pulsar "Ver más"
    const loadedImgBySeries = new Map();
    for (const prevCard of el.catalogGrid.querySelectorAll(".stremio-poster-card[data-series-key]")) {
      const sKey = prevCard.dataset.seriesKey;
      const prevImg = prevCard.querySelector(".stremio-poster-wrap > img");
      if (sKey && prevImg && prevImg.complete && prevImg.naturalWidth > 0) {
        loadedImgBySeries.set(sKey, prevImg);
      }
    }

    el.itemCountBadge.textContent = `${visibleGroups.length} series`;
    let savedDensity = "normal";
    try { savedDensity = localStorage.getItem("animew.cardDensity") || "normal"; } catch { }
    el.catalogGrid.className = "poster-wall-grid"
      + (savedDensity === "compact" ? " density-compact" : savedDensity === "large" ? " density-large" : "");
    el.catalogGrid.innerHTML = "";

    for (const { lead, count } of visibleGroups) {
      const seriesKey = (lead.animeTitle || lead.title || "").toLowerCase().trim();
      const card = document.createElement("div");
      card.className = "stremio-poster-card";
      card.dataset.seriesKey = seriesKey;

      const wrap = document.createElement("div");
      wrap.className = "stremio-poster-wrap";
      wrap.style.background = gradientForTitle(lead.animeTitle || lead.title);

      const reusedImg = loadedImgBySeries.get(seriesKey);
      const coverSrc = resolveSafeCoverUrl(lead.coverImageUrl || lead.bannerImageUrl) || findCoverForTitle(lead.animeTitle || lead.title);
      if (reusedImg) {
        wrap.appendChild(reusedImg);
      } else if (coverSrc) {
        const rawOriginal = lead.coverImageUrl || lead.bannerImageUrl || coverSrc;
        const img = document.createElement("img");
        img.decoding = "async";
        img.src = coverSrc;
        img.addEventListener("error", () => {
          if (!img.dataset.retriedProxy && rawOriginal && !img.src.includes("/api/proxy-image")) {
            img.dataset.retriedProxy = "1";
            img.src = `/api/proxy-image?url=${encodeURIComponent(rawOriginal)}`;
            return;
          }
          img.remove();
        });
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
      if (lead.episodeTag) {
        cnt.textContent = count > 1 ? `${lead.episodeTag} · ${count} eps` : lead.episodeTag;
      } else {
        cnt.textContent = `${count} ep${count === 1 ? "" : "s"}`;
      }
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
      const subBase = lead.episodeTag ? `${lead.episodeTag} · ${lead.publishedDisplay}` : lead.publishedDisplay;
      sb.textContent = isSearching && lead.releaseGroup ? `🌐 ${lead.releaseGroup} · ${subBase}` : subBase;

      const posterActions = document.createElement("div");
      posterActions.className = "card-actions";
      posterActions.style.marginTop = "8px";

      const quickPlayBtn = document.createElement("button");
      quickPlayBtn.type = "button";
      quickPlayBtn.className = "btn btn-cr-play-circle";
      quickPlayBtn.title = "Reproducir ahora";
      quickPlayBtn.innerHTML = `<svg viewBox="0 0 24 24"><path d="M7.5 5.2C7.5 4.2 8.6 3.6 9.5 4.2l10.2 6.8c.8.5.8 1.5 0 2L9.5 19.8c-.9.6-2 0-2-1V5.2z" fill="currentColor"/></svg>`;
      quickPlayBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        startStreamingItem(isSearching ? (group.firstEp || lead) : lead);
      });

      const quickInfoBtn = document.createElement("button");
      quickInfoBtn.type = "button";
      quickInfoBtn.className = "btn btn-secondary btn-icon-circle";
      quickInfoBtn.title = "Ver todos los episodios";
      quickInfoBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><path d="M5 7h14M5 12h14M5 17h9" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" fill="none"/></svg>`;
      quickInfoBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        openAllEpisodesForAnime(lead);
      });

      const quickDlBtn = document.createElement("button");
      quickDlBtn.type = "button";
      quickDlBtn.className = "btn btn-secondary btn-icon-circle";
      quickDlBtn.title = "Descargar este capítulo";
      quickDlBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><path d="M12 4.5v10m0 0-3.5-3.5m3.5 3.5 3.5-3.5M5 18.5h14" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" fill="none"/></svg>`;
      quickDlBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        quickDlBtn.disabled = true;
        quickDlBtn.style.color = "#ff9f43";
        try {
          await api("/api/downloads/start", {
            method: "POST",
            body: JSON.stringify({
              title: lead.title,
              torrentUrl: lead.torrentUrl || null,
              magnetUri: lead.magnetUri || null,
              webStreamPageUrl: lead.webStreamPageUrl || null,
              directStreamUrl: lead.directStreamUrl || null,
              animeTitle: lead.animeTitle || null,
              episodeTag: lead.episodeTag || null
            })
          });
          await refreshDownloads();
          quickDlBtn.title = "Descarga iniciada";
        } catch (err) {
          showAlert("No se pudo descargar: " + err.message);
          quickDlBtn.disabled = false;
          quickDlBtn.style.color = "";
        }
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

      posterActions.append(quickPlayBtn, quickInfoBtn, quickDlBtn, quickLibBtn);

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
      btn.className = "btn btn-secondary btn-icon-circle" + (saved ? " btn-lib-active" : "");
      btn.title = saved ? "Quitar de Mi Biblioteca" : "Agregar a Mi Biblioteca";
      btn.innerHTML = saved
        ? `<svg class="glow-icon-sm" viewBox="0 0 24 24"><path d="M6.5 4.8A2.3 2.3 0 0 1 8.8 2.5h6.4a2.3 2.3 0 0 1 2.3 2.3v16.1a.9.9 0 0 1-1.45.72L12 18.4l-4.05 3.22A.9.9 0 0 1 6.5 20.9V4.8z" fill="currentColor" stroke="none"/></svg>`
        : `<svg class="glow-icon-sm" viewBox="0 0 24 24"><path d="M6.5 4.8A2.3 2.3 0 0 1 8.8 2.5h6.4a2.3 2.3 0 0 1 2.3 2.3v16.1a.9.9 0 0 1-1.45.72L12 18.4l-4.05 3.22A.9.9 0 0 1 6.5 20.9V4.8z" stroke="currentColor" stroke-width="2" fill="none"/></svg>`;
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
    playBtn.className = "btn btn-cr-play-circle";
    playBtn.title = "Reproducir ahora";
    playBtn.innerHTML = `<svg viewBox="0 0 24 24"><path d="M7.5 5.2C7.5 4.2 8.6 3.6 9.5 4.2l10.2 6.8c.8.5.8 1.5 0 2L9.5 19.8c-.9.6-2 0-2-1V5.2z" fill="currentColor"/></svg>`;
    playBtn.addEventListener("click", () => startStreamingItem(item));
    actions.appendChild(playBtn);

    const streamsBtn = document.createElement("button");
    streamsBtn.type = "button";
    streamsBtn.className = "btn btn-secondary btn-xs";
    streamsBtn.title = "Abrir ficha del anime y comparar streams (Estilo Stremio)";
    streamsBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><path d="M5 7h14M5 12h14M5 17h9" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" fill="none"/></svg> Info`;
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

    // Detección de todos los episodios siguientes en la serie o catálogo para transición continua
    let nextEpisodes = [];
    const cleanCurrentTitle = (item.animeTitle || item.title || "").toLowerCase();

    const epNumFromItem = (it) => {
      const m = (it.episodeTag || it.title || "").match(/(\d+(?:\.\d+)?)/);
      return m ? parseFloat(m[1]) : Number.MAX_SAFE_INTEGER;
    };

    if (state.activeMetaSeries && Array.isArray(state.activeMetaSeries.streams)) {
      const streams = [...state.activeMetaSeries.streams].sort((a, b) => epNumFromItem(a) - epNumFromItem(b));
      const curEp = epNumFromItem(item);
      nextEpisodes = streams.filter((s) => epNumFromItem(s) > curEp);
    } else if (Array.isArray(state.items)) {
      const sameAnimeStreams = state.items
        .filter((s) => (s.animeTitle || s.title || "").toLowerCase() === cleanCurrentTitle)
        .sort((a, b) => epNumFromItem(a) - epNumFromItem(b));
      const curEp = epNumFromItem(item);
      nextEpisodes = sameAnimeStreams.filter((s) => epNumFromItem(s) > curEp);
    }
    const nextItem = nextEpisodes[0] || null;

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
          nextEpisodeDirectStreamUrl: nextItem ? nextItem.directStreamUrl : null,
          nextEpisodeTitle: nextItem ? nextItem.title : null,
          nextEpisodeTag: nextItem ? nextItem.episodeTag : null,
          nextEpisodes: nextEpisodes.map((ep) => ({
            title: ep.title,
            episodeTag: ep.episodeTag || null,
            torrentUrl: ep.torrentUrl || null,
            magnetUri: ep.magnetUri || null,
            webStreamPageUrl: ep.webStreamPageUrl || null,
            directStreamUrl: ep.directStreamUrl || null
          }))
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

  // Eventos buscador (lupa expandible animada)
  function openSearchBar(focusInput = true) {
    el.searchForm.classList.add("expanded");
    if (focusInput) {
      requestAnimationFrame(() => {
        setTimeout(() => {
          el.mainSearchInput.focus();
        }, 60);
      });
    }
  }

  function closeSearchBarIfEmpty() {
    if (el.mainSearchInput.value.trim().length === 0 && !el.searchForm.classList.contains("searching-active")) {
      el.searchForm.classList.remove("expanded");
      el.searchSuggestMenu.classList.add("hidden");
    }
  }

  if (el.searchToggleBtn) {
    el.searchToggleBtn.addEventListener("click", (e) => {
      e.preventDefault();
      if (!el.searchForm.classList.contains("expanded")) {
        openSearchBar(true);
      } else if (el.mainSearchInput.value.trim().length > 0) {
        el.searchForm.requestSubmit();
      } else {
        el.mainSearchInput.blur();
        closeSearchBarIfEmpty();
      }
    });
  }

  el.mainSearchInput.addEventListener("focus", () => {
    el.searchForm.classList.add("expanded");
    updateSearchVisualState(false);
    scheduleSuggestions();
  });

  el.mainSearchInput.addEventListener("blur", () => {
    setTimeout(() => {
      const active = document.activeElement;
      if (el.searchForm.contains(active) || el.searchSuggestMenu.contains(active)) {
        return;
      }
      el.searchSuggestMenu.classList.add("hidden");
      updateSearchVisualState(false);
      closeSearchBarIfEmpty();
    }, 180);
  });

  el.mainSearchInput.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      el.searchSuggestMenu.classList.add("hidden");
      el.mainSearchInput.blur();
      closeSearchBarIfEmpty();
    }
  });

  el.mainSearchInput.addEventListener("input", () => {
    updateSearchVisualState(false);
    scheduleSuggestions();
  });

  el.searchForm.addEventListener("submit", (e) => {
    e.preventDefault();
    el.mainSearchInput.blur();
    state.currentSearchText = el.mainSearchInput.value.trim();
    if (state.activeNav !== "board" && state.activeNav !== "nsfw") {
      switchNavigation("board", { keepSearch: true });
    } else {
      fetchAndRenderCatalog();
    }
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
    state.activeGenre = "";
    if (el.genreSelect) el.genreSelect.value = "";
    state.activeQualityFilter = "all";
    if (el.qualityChips) {
      for (const c of el.qualityChips.querySelectorAll(".chip")) {
        c.classList.toggle("active", c.dataset.filter === "all");
      }
    }
    state.forceLightweight = false;
    state.sortBy = "recent";
    if (el.sortSelect) el.sortSelect.value = "recent";
    state.items = [];
    updateSearchVisualState(false);
    closeSearchBarIfEmpty();
    switchNavigation("board");
  }

  if (el.homeBrandBtn) el.homeBrandBtn.addEventListener("click", goToRecentHome);
  el.recentHomeBtn.addEventListener("click", goToRecentHome);

  if (el.appShell) {
    const setSidebarCollapsed = (collapsed) => {
      el.appShell.classList.toggle("sidebar-collapsed", collapsed);
      try {
        localStorage.setItem("animew.sidebarCollapsed", collapsed ? "1" : "0");
      } catch {}
    };

    try {
      if (localStorage.getItem("animew.sidebarCollapsed") === "1") {
        setSidebarCollapsed(true);
      }
    } catch {}

    if (el.sidebarCollapseBtn) {
      el.sidebarCollapseBtn.addEventListener("click", () => setSidebarCollapsed(true));
    }
    if (el.sidebarExpandBtn) {
      el.sidebarExpandBtn.addEventListener("click", () => setSidebarCollapsed(false));
    }
  }
  el.resetSearchBtn.addEventListener("click", goToRecentHome);
  if (el.refreshBtn) el.refreshBtn.addEventListener("click", fetchAndRenderCatalog);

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

  if (el.homeSourceSelect) {
    el.homeSourceSelect.addEventListener("change", async () => {
      const val = el.homeSourceSelect.value;
      if (!val) return;
      try {
        if (val === "all") {
          state.config = await api("/api/config/use-all", { method: "POST" });
        } else {
          state.config = await api("/api/config/sources/select", {
            method: "POST",
            body: JSON.stringify({ url: val })
          });
        }
        state.items = [];
        updateSearchVisualState(Boolean(state.currentSearchText));
        await fetchAndRenderCatalog();
      } catch (err) {
        showAlert(err.message);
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
        const isNsfwMode = state.activeNav === "nsfw";
        const saved = state.config.savedSources || [];
        const poolSources = isNsfwMode
          ? saved.filter((s) => isAdultSourceUrl(s.url))
          : saved.filter((s) => !isAdultSourceUrl(s.url));
        let sourceUrl = (state.config.lastSourceUrl || "").trim();
        if (isNsfwMode && !isAdultSourceUrl(sourceUrl)) {
          sourceUrl = poolSources[0]?.url || "";
        } else if (!isNsfwMode && isAdultSourceUrl(sourceUrl)) {
          sourceUrl = poolSources[0]?.url || "";
        }
        const singleSourceUrl = sourceUrl.toLowerCase() === "all"
          ? (poolSources[0]?.url || sourceUrl)
          : sourceUrl;
        const queryText = state.currentSearchText.trim();
        const genreSlug = (state.activeGenre || "").trim();
        const effectiveUrl = (queryText || genreSlug) && poolSources.length > 1 ? "all" : singleSourceUrl;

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
          const byKey = new Map();
          for (const existing of state.items) {
            const ek = (existing.animeTitle || existing.title || "").toLowerCase().trim();
            if (ek && !byKey.has(ek)) byKey.set(ek, existing);
          }
          for (const item of incoming) {
            const k = (item.animeTitle || item.title || "").toLowerCase().trim();
            if (!byKey.has(k)) {
              byKey.set(k, item);
              state.items.push(item);
            } else {
              const prev = byKey.get(k);
              if (prev && !prev.coverImageUrl && item.coverImageUrl) {
                prev.coverImageUrl = item.coverImageUrl;
              }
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

  if (el.downloadsDirForm) {
    el.downloadsDirForm.addEventListener("submit", async (e) => {
      e.preventDefault();
      try {
        const res = await api("/api/config/downloads-dir", {
          method: "POST",
          body: JSON.stringify({ directory: el.downloadsDirInput?.value.trim() || null })
        });
        state.config = res.config;
        if (el.downloadsDirStatusText) {
          el.downloadsDirStatusText.textContent = `Carpeta guardada: ${res.effectiveDir}`;
        }
        if (state.activeNav === "downloads") {
          renderDownloadsView();
        }
      } catch (err) {
        if (el.downloadsDirStatusText) el.downloadsDirStatusText.textContent = `Error: ${err.message}`;
      }
    });
  }

  if (el.pickDownloadsDirBtn) {
    el.pickDownloadsDirBtn.addEventListener("click", async () => {
      try {
        const res = await api("/api/config/downloads-dir/pick", { method: "POST" });
        if (!res.cancelled && res.directory && el.downloadsDirInput) {
          el.downloadsDirInput.value = res.directory;
        }
      } catch (err) {
        if (el.downloadsDirStatusText) el.downloadsDirStatusText.textContent = `Error: ${err.message}`;
      }
    });
  }

  if (el.telegramLoginForm) {
    el.telegramLoginForm.addEventListener("submit", async (e) => {
      e.preventDefault();
      const apiId = parseInt(el.tgApiIdInput?.value || "0", 10);
      const apiHash = (el.tgApiHashInput?.value || "").trim();
      const phoneNumber = (el.tgPhoneInput?.value || "").trim();
      if (!apiId || !apiHash || !phoneNumber) {
        if (el.telegramStatusBadge) {
          el.telegramStatusBadge.style.color = "#ef4444";
          el.telegramStatusBadge.textContent = "Completa API ID, API Hash y número de teléfono.";
        }
        return;
      }
      if (el.tgConnectBtn) el.tgConnectBtn.disabled = true;
      try {
        const st = await api("/api/telegram/login", {
          method: "POST",
          body: JSON.stringify({ apiId, apiHash, phoneNumber })
        });
        state.config = await api("/api/config");
        renderTelegramStatus(st);
      } catch (err) {
        if (el.telegramStatusBadge) {
          el.telegramStatusBadge.style.color = "#ef4444";
          el.telegramStatusBadge.textContent = `Error: ${err.message}`;
        }
      } finally {
        if (el.tgConnectBtn) el.tgConnectBtn.disabled = false;
      }
    });
  }

  if (el.telegramVerifyForm) {
    el.telegramVerifyForm.addEventListener("submit", async (e) => {
      e.preventDefault();
      const value = (el.tgVerifyInput?.value || "").trim();
      if (!value) return;
      try {
        const st = await api("/api/telegram/verify", {
          method: "POST",
          body: JSON.stringify({ value })
        });
        if (el.tgVerifyInput) el.tgVerifyInput.value = "";
        renderTelegramStatus(st);
      } catch (err) {
        if (el.telegramStatusBadge) {
          el.telegramStatusBadge.style.color = "#ef4444";
          el.telegramStatusBadge.textContent = `Error: ${err.message}`;
        }
      }
    });
  }

  if (el.tgLogoutBtn) {
    el.tgLogoutBtn.addEventListener("click", async () => {
      try {
        const st = await api("/api/telegram/logout", { method: "POST" });
        renderTelegramStatus(st);
      } catch {}
    });
  }

  let updatePromptDismissed = false;
  function showUpdatePrompt(res) {
    if (!el.updatePromptModal || !res || !res.updateFound) return;
    if (el.updatePromptText) {
      el.updatePromptText.textContent = `Encontramos una actualización en GitHub (v${res.latestVersion || "nueva"}). Tu versión actual es v${res.currentVersion}. ¿Deseas actualizar ahora?`;
    }
    if (el.updatePromptStatus) el.updatePromptStatus.textContent = "";
    if (el.confirmUpdateNowBtn) {
      el.confirmUpdateNowBtn.disabled = false;
      el.confirmUpdateNowBtn.textContent = "Actualizar ahora";
    }
    el.updatePromptModal.classList.remove("hidden");
  }

  if (el.dismissUpdateBtn && el.updatePromptModal) {
    el.dismissUpdateBtn.addEventListener("click", () => {
      updatePromptDismissed = true;
      el.updatePromptModal.classList.add("hidden");
    });
  }

  if (el.confirmUpdateNowBtn) {
    el.confirmUpdateNowBtn.addEventListener("click", async () => {
      el.confirmUpdateNowBtn.disabled = true;
      el.confirmUpdateNowBtn.textContent = "Actualizando...";
      if (el.updatePromptStatus) el.updatePromptStatus.textContent = "Descargando e instalando actualización desde GitHub...";
      try {
        const res = await api("/api/update/install", { method: "POST" });
        if (el.updatePromptStatus) el.updatePromptStatus.textContent = res.message || "Actualización iniciada.";
      } catch (err) {
        if (el.updatePromptStatus) el.updatePromptStatus.textContent = `Error al actualizar: ${err.message}`;
        el.confirmUpdateNowBtn.disabled = false;
        el.confirmUpdateNowBtn.textContent = "Reintentar";
      }
    });
  }

  setTimeout(async () => {
    if (updatePromptDismissed) return;
    try {
      const pending = await api("/api/update/pending");
      if (pending && pending.updateFound) {
        showUpdatePrompt(pending);
      }
    } catch {
    }
  }, 2500);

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

  if (el.checkUpdateNowBtn) {
    el.checkUpdateNowBtn.addEventListener("click", async () => {
      if (el.updateStatusText) el.updateStatusText.textContent = "Comprobando actualizaciones...";
      el.checkUpdateNowBtn.disabled = true;
      try {
        const res = await api("/api/update/check", { method: "POST" });
        if (el.updateStatusText) el.updateStatusText.textContent = res.message || "Comprobación completada.";
        if (res.updateFound) {
          showUpdatePrompt(res);
        }
      } catch (err) {
        if (el.updateStatusText) el.updateStatusText.textContent = `Error: ${err.message}`;
      } finally {
        el.checkUpdateNowBtn.disabled = false;
      }
    });
  }

  const THEME_STORAGE_KEY = "animew_custom_theme";
  const DEFAULT_THEME = {
    primary: "#f47521",
    accent: "#ff9f43",
    bg: "#000000",
    surface: "#141519",
    text: "#ffffff"
  };
  const THEME_PRESETS = {
    crunchy: { primary: "#f47521", accent: "#ff9f43", bg: "#000000", surface: "#141519", text: "#ffffff" },
    cyber: { primary: "#00e5ff", accent: "#a855f7", bg: "#050814", surface: "#0d1326", text: "#f8fafc" },
    emerald: { primary: "#10b981", accent: "#34d399", bg: "#040b09", surface: "#0e1b17", text: "#ecfdf5" },
    purple: { primary: "#a855f7", accent: "#ec4899", bg: "#070510", surface: "#141026", text: "#faf5ff" },
    crimson: { primary: "#ef4444", accent: "#f97316", bg: "#0a0506", surface: "#1a0f12", text: "#fef2f2" }
  };

  function applyCustomTheme(theme, persist = true) {
    const t = { ...DEFAULT_THEME, ...(theme || {}) };
    const root = document.documentElement.style;
    root.setProperty("--primary", t.primary);
    root.setProperty("--primary-hover", t.accent);
    root.setProperty("--accent-cyan", t.accent);
    root.setProperty("--bg-base", t.bg);
    root.setProperty("--bg-surface", t.surface);
    root.setProperty("--bg-elevated", `color-mix(in srgb, ${t.surface} 82%, ${t.text} 18%)`);
    root.setProperty("--bg-card-hover", `color-mix(in srgb, ${t.surface} 74%, ${t.primary} 26%)`);
    root.setProperty("--border-strong", `color-mix(in srgb, ${t.primary} 60%, transparent)`);
    root.setProperty("--text-main", t.text);

    if (el.themePrimaryInput) el.themePrimaryInput.value = t.primary;
    if (el.themeAccentInput) el.themeAccentInput.value = t.accent;
    if (el.themeBgInput) el.themeBgInput.value = t.bg;
    if (el.themeSurfaceInput) el.themeSurfaceInput.value = t.surface;
    if (el.themeTextInput) el.themeTextInput.value = t.text;

    if (persist) {
      try {
        localStorage.setItem(THEME_STORAGE_KEY, JSON.stringify(t));
      } catch {
      }
    }
  }

  try {
    const savedThemeRaw = localStorage.getItem(THEME_STORAGE_KEY);
    if (savedThemeRaw) applyCustomTheme(JSON.parse(savedThemeRaw), false);
    else applyCustomTheme(DEFAULT_THEME, false);
  } catch {
    applyCustomTheme(DEFAULT_THEME, false);
  }

  const themeInputs = [
    el.themePrimaryInput,
    el.themeAccentInput,
    el.themeBgInput,
    el.themeSurfaceInput,
    el.themeTextInput
  ];
  for (const inp of themeInputs) {
    if (!inp) continue;
    inp.addEventListener("input", () => {
      applyCustomTheme({
        primary: el.themePrimaryInput?.value || DEFAULT_THEME.primary,
        accent: el.themeAccentInput?.value || DEFAULT_THEME.accent,
        bg: el.themeBgInput?.value || DEFAULT_THEME.bg,
        surface: el.themeSurfaceInput?.value || DEFAULT_THEME.surface,
        text: el.themeTextInput?.value || DEFAULT_THEME.text
      });
    });
  }

  if (el.themePresetRow) {
    el.themePresetRow.addEventListener("click", (e) => {
      const btn = e.target.closest(".theme-preset-btn");
      if (!btn) return;
      const preset = THEME_PRESETS[btn.dataset.preset];
      if (preset) applyCustomTheme(preset, true);
    });
  }

  if (el.resetThemeBtn) {
    el.resetThemeBtn.addEventListener("click", () => {
      try { localStorage.removeItem(THEME_STORAGE_KEY); } catch { }
      applyCustomTheme(DEFAULT_THEME, false);
    });
  }

  function applyCardDensity(density) {
    const mode = density === "compact" || density === "large" ? density : "normal";
    if (el.catalogGrid) {
      el.catalogGrid.classList.toggle("density-compact", mode === "compact");
      el.catalogGrid.classList.toggle("density-large", mode === "large");
    }
    if (el.cardDensityRow) {
      for (const b of el.cardDensityRow.querySelectorAll("[data-density]")) {
        b.classList.toggle("active", b.dataset.density === mode);
      }
    }
    try { localStorage.setItem("animew.cardDensity", mode); } catch { }
  }

  if (el.cardDensityRow) {
    el.cardDensityRow.addEventListener("click", (e) => {
      const btn = e.target.closest("[data-density]");
      if (btn) applyCardDensity(btn.dataset.density);
    });
    try {
      applyCardDensity(localStorage.getItem("animew.cardDensity") || "normal");
    } catch { }
  }

  function checkLibraryNewEpisodesNotification() {
    const lib = state.config?.library || [];
    if (!lib.length || !state.items?.length) return;

    const history = state.config?.continueWatching || [];
    const watchedKeys = new Set(history.map((h) => `${(h.animeTitle || "").toLowerCase().trim()}::${(h.episodeTag || "").toLowerCase().trim()}`));
    const libNames = new Set(lib.map((l) => (l.animeTitle || "").toLowerCase().trim()).filter(Boolean));

    const newMatches = [];
    const seen = new Set();
    for (const item of state.items) {
      const titleKey = (item.animeTitle || item.title || "").toLowerCase().trim();
      const epKey = `${titleKey}::${(item.episodeTag || "").toLowerCase().trim()}`;
      if (libNames.has(titleKey) && !watchedKeys.has(epKey) && !seen.has(titleKey)) {
        seen.add(titleKey);
        newMatches.push(`${item.animeTitle || item.title}${item.episodeTag ? ` (${item.episodeTag})` : ""}`);
        if (newMatches.length >= 3) break;
      }
    }

    if (newMatches.length > 0) {
      showAlert(`🔔 Nuevos capítulos en tu Biblioteca: ${newMatches.join(" · ")}`);
    }
  }

  if (el.exportBackupBtn) {
    el.exportBackupBtn.addEventListener("click", async () => {
      try {
        const res = await fetch("/api/config/export");
        if (!res.ok) throw new Error("No se pudo exportar el respaldo");
        const blob = await res.blob();
        const url = URL.createObjectURL(blob);
        const a = document.createElement("a");
        a.href = url;
        a.download = `animew-backup-${new Date().toISOString().slice(0, 10)}.json`;
        document.body.appendChild(a);
        a.click();
        a.remove();
        URL.revokeObjectURL(url);
      } catch (err) {
        showAlert(err.message);
      }
    });
  }

  if (el.importBackupBtn && el.importBackupFileInput) {
    el.importBackupBtn.addEventListener("click", () => {
      el.importBackupFileInput.value = "";
      el.importBackupFileInput.click();
    });
    el.importBackupFileInput.addEventListener("change", async () => {
      const file = el.importBackupFileInput.files?.[0];
      if (!file) return;
      try {
        const raw = await file.text();
        const parsed = JSON.parse(raw);
        state.config = await api("/api/config/import", {
          method: "POST",
          body: JSON.stringify(parsed)
        });
        renderSourcesList();
        renderLibraryView();
        await fetchAndRenderCatalog();
        showAlert("✅ Respaldo importado correctamente.");
      } catch (err) {
        showAlert("Error importando respaldo: " + err.message);
      }
    });
  }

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

  const settingsCopyWalletBtn = document.getElementById("settingsCopyWalletBtn");
  const settingsSupportWalletInput = document.getElementById("settingsSupportWalletInput");
  if (settingsCopyWalletBtn && settingsSupportWalletInput) {
    settingsCopyWalletBtn.addEventListener("click", async () => {
      try {
        await navigator.clipboard.writeText("0x132809aE259f5Ae49cE57B0A9F2cefdAfb667a4d");
        settingsCopyWalletBtn.textContent = "¡Copiada!";
        setTimeout(() => { settingsCopyWalletBtn.textContent = "Copiar"; }, 1800);
      } catch {
        settingsSupportWalletInput.select();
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

  if (el.libraryStatusTabs) {
    el.libraryStatusTabs.addEventListener("click", (e) => {
      const btn = e.target.closest("[data-lib-tab]");
      if (!btn) return;
      state.activeLibraryTab = btn.dataset.libTab || "all";
      renderLibraryView();
    });
  }

  if (el.metaLibraryStatusGroup) {
    el.metaLibraryStatusGroup.addEventListener("click", async (e) => {
      const btn = e.target.closest("[data-meta-status]");
      if (!btn || !state.activeMetaSeries) return;
      state.config = await api("/api/library/status", {
        method: "POST",
        body: JSON.stringify({
          animeTitle: state.activeMetaSeries.animeTitle,
          status: btn.dataset.metaStatus
        })
      });
      renderMetaDetailsModal();
      if (state.activeNav === "library") renderLibraryView();
    });
  }

  if (el.surpriseMeBtn) {
    el.surpriseMeBtn.addEventListener("click", () => {
      window.dispatchEvent(new CustomEvent("animew:open-random-picker"));
    });
  }
  if (false && el.surpriseMeBtn) {
    el.surpriseMeBtn.addEventListener("click", () => {
      const candidates = getFilteredAndSortedItems();
      const bySeries = new Map();
      for (const it of candidates) {
        const k = (it.animeTitle || it.title || "").toLowerCase().trim();
        if (k && !bySeries.has(k)) bySeries.set(k, it);
      }
      const list = Array.from(bySeries.values());
      if (list.length === 0) {
        showAlert("Aún no hay animes cargados en el catálogo para elegir al azar.");
        return;
      }
      const pick = list[Math.floor(Math.random() * list.length)];
      openAllEpisodesForAnime(pick);
    });
  }

  async function refreshLanQrInfo() {
    if (!el.lanUrlInput || !el.lanQrImg) return;
    try {
      const info = await api("/api/lan/info");
      const primaryUrl = (info.urls && info.urls[0]) || window.location.origin;
      el.lanUrlInput.value = primaryUrl;
      el.lanQrImg.src = `/api/lan/qr.svg?text=${encodeURIComponent(primaryUrl)}`;
    } catch { }
  }

  if (el.openSettingsBtn) {
    el.openSettingsBtn.addEventListener("click", refreshLanQrInfo);
  }

  if (el.copyLanUrlBtn && el.lanUrlInput) {
    el.copyLanUrlBtn.addEventListener("click", async () => {
      try {
        await navigator.clipboard.writeText(el.lanUrlInput.value);
        el.copyLanUrlBtn.textContent = "¡Copiado!";
        setTimeout(() => { el.copyLanUrlBtn.textContent = "Copiar"; }, 1600);
      } catch {
        el.lanUrlInput.select();
      }
    });
  }

  window.addEventListener("focus", async () => {
    try {
      state.config = await api("/api/config");
      if (!el.metaDetailsDrawer.classList.contains("hidden") && state.activeMetaSeries) {
        renderMetaDetailsModal();
      }
    } catch { }
  });

  window.__animewApp = {
    api,
    getConfig: () => state.config,
    setConfig: (c) => { state.config = c; },
    getItems: () => state.items,
    setItemsIfMissing: (item) => {
      if (!item) return;
      const t = (item.animeTitle || item.title || "").toLowerCase();
      if (t && !state.items.some((x) => (x.animeTitle || x.title || "").toLowerCase() === t)) {
        state.items.push(item);
      }
    },
    getActiveMetaSeries: () => state.activeMetaSeries,
    openMetaDetailsForAnime,
    showAlert,
    switchNavigation,
    refreshDownloads,
    fontClassForTitle
  };

  async function setupRemoteControlUi() {
    const openBtn = document.getElementById("openRemoteModalBtn");
    const modal = document.getElementById("remoteControlModal");
    const closeBtn = document.getElementById("closeRemoteModalBtn");
    const regenBtn = document.getElementById("remoteRegenPinBtn");
    const addrEl = document.getElementById("remoteAddressText");
    const pinEl = document.getElementById("remotePinText");
    const badgeEl = document.getElementById("remoteConnectedBadge");
    const statusEl = document.getElementById("remoteStatusText");
    if (!openBtn || !modal) return;

    if (window.AnimeWAndroid && typeof window.AnimeWAndroid.openPcRemote === "function") {
      openBtn.classList.remove("hidden");
      openBtn.addEventListener("click", () => {
        window.AnimeWAndroid.openPcRemote();
      });
      return;
    }

    let pollTimer = null;

    async function refreshRemoteInfo() {
      try {
        const res = await fetch("/api/remote/info", { cache: "no-store" });
        if (!res.ok) return false;
        const data = await res.json();
        if (!data || !data.supported) return false;

        openBtn.classList.remove("hidden");
        const primaryIp = Array.isArray(data.ips) && data.ips.length > 0 ? data.ips[0] : "127.0.0.1";
        if (addrEl) addrEl.textContent = `${primaryIp}:${data.port}`;
        if (pinEl) pinEl.textContent = data.pin || "----";
        const count = Number(data.connectedCount || 0);
        if (badgeEl) {
          badgeEl.textContent = count === 1 ? "1 conectado" : `${count} conectados`;
          badgeEl.style.background = count > 0 ? "rgba(34,197,94,0.18)" : "rgba(244,117,33,0.16)";
          badgeEl.style.color = count > 0 ? "#4ade80" : "#f47521";
        }
        if (statusEl) {
          statusEl.textContent = count > 0 ? `Mando activo (${data.machineName || "PC"})` : "Esperando dispositivo...";
        }
        return true;
      } catch {
        return false;
      }
    }

    function closeRemoteModal() {
      modal.classList.add("hidden");
      if (pollTimer) {
        clearInterval(pollTimer);
        pollTimer = null;
      }
    }

    openBtn.addEventListener("click", async () => {
      await refreshRemoteInfo();
      modal.classList.remove("hidden");
      if (pollTimer) clearInterval(pollTimer);
      pollTimer = setInterval(refreshRemoteInfo, 2500);
    });

    closeBtn?.addEventListener("click", closeRemoteModal);
    modal.addEventListener("click", (e) => {
      if (e.target === modal) closeRemoteModal();
    });

    regenBtn?.addEventListener("click", async () => {
      try {
        const res = await fetch("/api/remote/regenerate-pin", { method: "POST" });
        if (res.ok) {
          const data = await res.json();
          if (pinEl && data.pin) pinEl.textContent = data.pin;
        }
      } catch { }
    });

    await refreshRemoteInfo();
  }

  (async function init() {
    try {
      state.config = await api("/api/config");
      await refreshDownloads();
      refreshLanQrInfo();
      void setupRemoteControlUi();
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
