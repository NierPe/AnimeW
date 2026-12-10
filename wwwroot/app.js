(() => {
  const LIGHT_KEYWORDS_REGEX = /\b(?:x265|hevc|h\.?265|av1|ligero)\b/i;
  let catalogFetchToken = 0;

  function escHtml(s) {
    return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;", "'": "&#39;" }[c]));
  }

  const HI_PATHS = {
    alert: '<path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/><line x1="12" y1="9" x2="12" y2="13"/><line x1="12" y1="17" x2="12.01" y2="17"/>',
    star: '<polygon points="12 2 15.09 8.26 22 9.27 17 14.14 18.18 21.02 12 17.77 5.82 21.02 7 14.14 2 9.27 8.91 8.26 12 2"/>',
    heart: '<path d="M19.5 12.572l-7.5 7.428-7.5-7.428A5 5 0 1 1 12 6.006a5 5 0 1 1 7.5 6.572z"/>',
    play: '<polygon points="6 4 20 12 6 20 6 4"/>',
    clock: '<circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/>',
    check: '<path d="M20 6L9 17l-5-5"/>',
    close: '<path d="M18 6L6 18M6 6l12 12"/>',
    circle: '<circle cx="12" cy="12" r="8"/>',
    flash: '<polygon points="13 2 3 14 12 14 11 22 21 10 12 10 13 2"/>',
    feather: '<path d="M20.24 12.24a6 6 0 0 0-8.49-8.49L5 10.5V19h8.5z"/><line x1="16" y1="8" x2="2" y2="22"/><line x1="17.5" y1="15" x2="9" y2="15"/>',
    database: '<ellipse cx="12" cy="5" rx="9" ry="3"/><path d="M21 12c0 1.66-4 3-9 3s-9-1.34-9-3"/><path d="M3 5v14c0 1.66 4 3 9 3s9-1.34 9-3V5"/>',
    up: '<path d="M12 19V5M5 12l7-7 7 7"/>',
    download: '<path d="M12 4.5v10m0 0-3.5-3.5m3.5 3.5 3.5-3.5M5 18.5h14"/>',
    globe: '<circle cx="12" cy="12" r="9"/><path d="M3.6 9h16.8M3.6 15h16.8M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18"/>',
    bell: '<path d="M18 8A6 6 0 0 0 6 8c0 7-3 9-3 9h18s-3-2-3-9"/><path d="M13.73 21a2 2 0 0 1-3.46 0"/>',
    box: '<path d="M21 16V8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73l7 4a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16z"/><polyline points="3.27 6.96 12 12.01 20.73 6.96"/><line x1="12" y1="22.08" x2="12" y2="12"/>',
    settings: '<circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 1 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06A1.65 1.65 0 0 0 4.68 15a1.65 1.65 0 0 0-1.51-1H3a2 2 0 1 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06A1.65 1.65 0 0 0 9 4.68V4a2 2 0 1 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06A1.65 1.65 0 0 0 19.4 9c.2.64.77 1.09 1.44 1.12H21a2 2 0 1 1 0 4h-.09c-.67.03-1.24.48-1.51 1z"/>'
  };

  function hi(name, cls = "hi-icon") {
    return `<svg class="${cls}" viewBox="0 0 24 24" aria-hidden="true">${HI_PATHS[name] || ""}</svg>`;
  }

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
    lastDlActiveId: null,
    suggestTimer: null,
    activeMetaSeries: null,
    activeMetaEpisodeFilter: "ALL",
    activeLibraryTab: "all",
    downloadsRenderSig: "",
    // Tras terminar una descarga el listado de archivos puede tardar un tick en
    // aparecer; mantenemos el aviso y reintentamos para no perder la información.
    finishedDlTitle: null,
    finishedDlUntil: 0
  };

  const el = {
    railBtns: document.querySelectorAll(".rail-btn[data-nav]"),
    homeBrandBtn: document.getElementById("homeBrandBtn"),
    sidebarCollapseBtn: document.getElementById("sidebarCollapseBtn"),
    sidebarExpandBtn: document.getElementById("sidebarExpandBtn"),
    appShell: document.querySelector(".app-shell"),
    topbar: document.querySelector(".topbar"),
    recentHomeBtn: document.getElementById("recentHomeBtn"),
    searchForm: document.getElementById("searchForm"),
    searchToggleBtn: document.getElementById("searchToggleBtn"),
    closeSearchMobileBtn: document.getElementById("closeSearchMobileBtn"),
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
    downloadSeasonBtn: document.getElementById("downloadSeasonBtn"),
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

  window.animewHandleAndroidBack = function () {
    const modalIds = [
      "mobileCardMenuSheet",
      "mobileAccountSheet",
      "metaDetailsDrawer",
      "settingsModal",
      "randomPickerModal",
      "welcomeModal",
      "updatePromptModal",
      "remoteControlModal"
    ];
    for (const id of modalIds) {
      const m = document.getElementById(id);
      if (m && !m.classList.contains("hidden")) {
        m.classList.add("hidden");
        return "handled";
      }
    }

    const sf = document.getElementById("searchForm");
    if (sf && sf.classList.contains("expanded")) {
      sf.classList.remove("expanded");
      document.querySelector(".topbar")?.classList.remove("search-open");
      return "handled";
    }

    if (state.currentSearchText && state.currentSearchText.trim()) {
      state.currentSearchText = "";
      if (el.mainSearchInput) el.mainSearchInput.value = "";
      updateSearchVisualState(false);
      renderCatalogView();
      return "handled";
    }

    if (Array.isArray(state.navHistory) && state.navHistory.length > 0) {
      const prev = state.navHistory.pop();
      if (prev && prev !== state.activeNav) {
        switchNavigation(prev, { isBack: true });
        return "handled";
      }
    }

    if (state.activeNav && state.activeNav !== "board") {
      switchNavigation("board", { isBack: true });
      return "handled";
    }

    return "exit";
  };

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
    el.alertBanner.innerHTML = `${hi("alert")} ${escHtml(msg)}`;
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
    if (el.topbar) {
      el.topbar.classList.toggle("search-open", el.searchForm.classList.contains("expanded"));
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
    if (!options.isBack && prevNav && prevNav !== navName) {
      if (!Array.isArray(state.navHistory)) state.navHistory = [];
      state.navHistory.push(prevNav);
      if (state.navHistory.length > 20) state.navHistory.shift();
    }
    state.activeNav = navName;
    if (navName !== "downloads" && state.downloadsPollTimer) {
      clearTimeout(state.downloadsPollTimer);
      state.downloadsPollTimer = null;
    }
    if (navName === "downloads" && state.globalDlPollTimer) {
      // La vista de Descargas ya tiene su propio poll: no duplicar peticiones.
      clearTimeout(state.globalDlPollTimer);
      state.globalDlPollTimer = null;
    }
    if (navName !== "downloads" && (state.activeDownload || (state.seasonQueue?.length ?? 0) > 0)) {
      ensureGlobalDownloadTracker();
    }
    const awSubViews = new Set(["nsfw"]);
    for (const b of el.railBtns) {
      b.classList.toggle("active", b.dataset.nav === navName);
    }
    const awMenuBtn = document.getElementById("railAwMenuBtn");
    if (awMenuBtn) {
      awMenuBtn.classList.toggle("active", awSubViews.has(navName));
    }
    syncMobileChrome(navName);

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
        sc.innerHTML = `${hi("star")} ${item.averageScore}%`;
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
      sb.innerHTML = inLib ? `${hi("heart")} En biblioteca · ${escHtml(dayLabel)}` : escHtml(dayLabel);

      foot.append(nm, sb);
      card.append(wrap, foot);
      card.addEventListener("click", () => triggerSearchWithTitle(item.title, false, true));
      el.scheduleGrid.appendChild(card);
    }
  }

  const continueArtLookupCache = new Map();

  function cleanArtworkQuery(raw) {
    return (raw || "")
      .replace(/\s*[—–\-:|/]+\s*$/g, "")
      .replace(/\s+/g, " ")
      .trim();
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

      const candidates = [];
      for (const rawUrl of [cw.bannerImageUrl, cw.coverImageUrl, findCoverForTitle(cw.animeTitle || cw.title)]) {
        const safe = resolveSafeCoverUrl(rawUrl);
        if (safe && !candidates.includes(safe)) {
          candidates.push(safe);
        }
      }

      const bg = document.createElement("img");
      bg.className = "continue-bg";
      let candIdx = 0;
      const applyFallbackArtwork = () => {
        const q = cleanArtworkQuery(cw.animeTitle || cw.title);
        if (!q) {
          bg.remove();
          return;
        }
        if (continueArtLookupCache.has(q)) {
          const cached = continueArtLookupCache.get(q);
          if (cached) {
            bg.src = cached;
            if (!bg.parentNode) card.prepend(bg);
          } else {
            bg.remove();
          }
          return;
        }
        continueArtLookupCache.set(q, null);
        api(`/api/artwork/suggest?q=${encodeURIComponent(q)}`)
          .then((hits) => {
            const hit = Array.isArray(hits) ? hits.find((h) => h && (h.bannerUrl || h.coverUrl)) : null;
            const found = hit ? resolveSafeCoverUrl(hit.bannerUrl || hit.coverUrl) : null;
            continueArtLookupCache.set(q, found || null);
            if (found) {
              cw.bannerImageUrl = cw.bannerImageUrl || hit.bannerUrl || null;
              cw.coverImageUrl = cw.coverImageUrl || hit.coverUrl || null;
              bg.onerror = () => bg.remove();
              bg.src = found;
              if (!bg.parentNode) card.prepend(bg);
            } else {
              bg.remove();
            }
          })
          .catch(() => bg.remove());
      };

      bg.onerror = () => {
        candIdx++;
        if (candIdx < candidates.length) {
          bg.src = candidates[candIdx];
        } else {
          bg.onerror = null;
          applyFallbackArtwork();
        }
      };

      if (candidates.length > 0) {
        bg.src = candidates[0];
        card.appendChild(bg);
      } else {
        applyFallbackArtwork();
      }

      const scrim = document.createElement("div");
      scrim.className = "continue-scrim";
      card.appendChild(scrim);

      const delBtn = document.createElement("button");
      delBtn.className = "continue-remove-btn";
      delBtn.innerHTML = hi("close");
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
      meta.innerHTML = `${hi("play")} ${escHtml(epPart)}${formatMsToClock(cw.positionMs)} / ${formatMsToClock(cw.durationMs)}`;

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

  function normalizeDownloadTitle(s) {
    return (s || "").toLowerCase().replace(/\b(ep|episodio)\b/g, "").replace(/[^a-z0-9]+/g, "");
  }

  function downloadsContainTitle(title) {
    const target = normalizeDownloadTitle(title);
    if (!target) return false;
    return (state.downloads || []).some((d) => {
      const current = normalizeDownloadTitle(d.title);
      return Boolean(current) && (current === target || current.includes(target) || target.includes(current));
    });
  }

  function markDownloadJustFinished(title) {
    if (!title) return;
    state.finishedDlTitle = title;
    state.finishedDlUntil = Date.now() + 15000;
  }

  function isWaitingForFinishedDownload() {
    return Boolean(state.finishedDlTitle) &&
      state.finishedDlUntil > Date.now() &&
      !downloadsContainTitle(state.finishedDlTitle);
  }

  function findDownloadedMatch(title) {
    if (!title || !Array.isArray(state.downloads) || state.downloads.length === 0) return null;
    const norm = (s) => (s || "").toLowerCase().replace(/\b(ep|episodio)\b/g, "").replace(/[^a-z0-9]+/g, "");
    const target = norm(title);
    if (!target) return null;
    return state.downloads.find((d) => norm(d.title) === target) || null;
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

  function formatDownloadSpeed(bytesPerSec) {
    const bps = Number(bytesPerSec) || 0;
    if (bps <= 0) return "";
    if (bps >= 1024 * 1024) return `${(bps / (1024 * 1024)).toFixed(1)} MB/s`;
    if (bps >= 1024) return `${Math.round(bps / 1024)} KiB/s`;
    return `${Math.round(bps)} B/s`;
  }

  // El backend entrega porcentaje y velocidad reales en cada muestra; no se
  // inventan valores intermedios. La fluidez la da el poll rápido (~300 ms) y
  // la transición CSS de la barra.

  function extractSeriesAndEpFromDownloadTitle(rawTitle) {
    const clean = (rawTitle || "").replace(/^\[[^\]]+\]\s*/, "").trim();
    const epMatch = clean.match(/\s*(?:—|-|–)?\s*(?:Ep\.?|Episodio|Cap\.?|E)\s*0*(\d+(?:\.\d+)?)\b.*$/i)
      || clean.match(/\s*(?:—|-|–)?\s*S\d+\s*E0*(\d+(?:\.\d+)?)\b.*$/i)
      || clean.match(/\s+(?:-|–)\s*0*(\d+(?:\.\d+)?)\b.*$/);
    if (epMatch && epMatch.index > 0) {
      return {
        animeTitle: clean.slice(0, epMatch.index).trim(),
        episodeTag: `Ep. ${epMatch[1]}`,
        episodeNum: parseFloat(epMatch[1]) || 0
      };
    }
    return {
      animeTitle: clean || "Descarga",
      episodeTag: "Capítulo",
      episodeNum: Number.MAX_SAFE_INTEGER
    };
  }

  function findSeriesMetadataForTitle(animeTitle) {
    const target = (animeTitle || "").toLowerCase().trim();
    if (!target) return null;
    const match = (state.items || []).find((it) => {
      const a = (it.animeTitle || it.title || "").toLowerCase().trim();
      return a && (a === target || a.includes(target) || target.includes(a));
    });
    return match || null;
  }

  function openDownloadedSeriesModal(grp) {
    const ref = findSeriesMetadataForTitle(grp.animeTitle);
    const streams = grp.episodes.map((dl) => ({
      title: dl.title,
      episodeTag: dl._epTag || "Capítulo",
      releaseGroup: "Offline",
      sizeDisplay: dl.sizeDisplay || "",
      publishedDisplay: "Descargado",
      offlineFileName: dl.fileName,
      animeTitle: grp.animeTitle
    }));

    state.activeMetaSeries = {
      animeTitle: grp.animeTitle,
      coverImageUrl: grp.coverImageUrl || ref?.coverImageUrl || findCoverForTitle(grp.animeTitle) || null,
      bannerImageUrl: ref?.bannerImageUrl || ref?.coverImageUrl || grp.coverImageUrl || null,
      averageScore: ref?.averageScore || null,
      year: ref?.year || null,
      genres: ref?.genres || [],
      synopsis: ref?.synopsis || "Capítulos descargados disponibles para ver sin conexión.",
      isOfflineDownloadsModal: true,
      streams
    };
    state.activeMetaEpisodeFilter = "ALL";
    renderMetaDetailsModal();
    el.metaDetailsDrawer.classList.remove("hidden");
  }

  async function renderDownloadsView(isPollTick = false) {
    if (!el.downloadsGrid) return;
    if (state.downloadsPollTimer) {
      clearTimeout(state.downloadsPollTimer);
      state.downloadsPollTimer = null;
    }

    const queueSnap = await api("/api/downloads/queue").catch(() => null);

    if (queueSnap) {
      applyQueueSnapshot(queueSnap);
    }

    const activeSec = document.getElementById("activeDownloadsSection");
    const activeList = document.getElementById("activeDownloadsList");
    const completedHeading = document.getElementById("completedDownloadsHeading");

    const activeItem = queueSnap?.active || null;
    const activeItemId = activeItem?.id || null;
    const isActivelyDownloading = Boolean(activeItem);
    const queuedWaiting = Array.isArray(queueSnap?.queued) ? queueSnap.queued : [];

    // El listado de archivos solo cambia al empezar/terminar una descarga; no
    // hace falta recorrer la carpeta en cada tick de progreso. Mientras se espera
    // el archivo recién terminado, sí refrescamos para no perder su información.
    if (!isPollTick || activeItemId !== state.lastDlActiveId || isWaitingForFinishedDownload()) {
      await refreshDownloads();
      state.lastDlActiveId = activeItemId;
    }

    const allFiles = state.downloads || [];
    const completedDownloads = allFiles.filter((d) => !d.isDownloading);
    const waitingForFinished = isWaitingForFinishedDownload();

    const isRemuxing = activeItem?.state === "remuxing";
    const isFinalizing = activeItem?.state === "finalizing";
    const isTransitioning = isRemuxing || isFinalizing;

    const sig = [
      isActivelyDownloading ? `1:${activeItem.id}:${activeItem.state || "downloading"}:${activeItem.title || ""}` : "0",
      queuedWaiting.map((q) => `${q.id}:${q.title}`).join("|"),
      completedDownloads.map((d) => d.fileName).join("|"),
      waitingForFinished ? `wait:${state.finishedDlTitle || ""}` : "0"
    ].join("::");

    const pct = Math.max(0, Math.min(100, Number(activeItem?.progress ?? 0)));
    const displayPct = isRemuxing ? 100 : pct;
    const displaySpeed = isTransitioning ? 0 : Math.max(0, Number(activeItem?.downloadSpeedBytes) || 0);
    const rounded = Math.round(displayPct);
    const metaParts = [];
    if (isRemuxing) {
      metaParts.push("Remuxeando a MP4…");
    } else if (isFinalizing) {
      metaParts.push("Preparando archivo final…");
    } else if (activeItem?.state === "starting") {
      metaParts.push("Iniciando descarga…");
    } else {
      const speedStr = formatDownloadSpeed(displaySpeed);
      if (speedStr) metaParts.push(speedStr);
      if (activeItem?.seeds > 0) metaParts.push(`${activeItem.seeds} seeds`);
      metaParts.push(`${displayPct.toFixed(1)}%`);
    }
    if (queuedWaiting.length > 0) {
      metaParts.push(`+${queuedWaiting.length} en cola`);
    }

    if (isPollTick && sig === state.downloadsRenderSig) {
      if (isActivelyDownloading) {
        const subEl = document.getElementById("activeDlSubText");
        const barFill = document.getElementById("activeDlBarFill");
        const ring = document.getElementById("activeDlRing");
        if (subEl) subEl.textContent = metaParts.join(" · ");
        if (barFill) {
          barFill.style.width = isRemuxing ? "100%" : `${displayPct.toFixed(1)}%`;
          barFill.classList.toggle("dl-bar-remux", isRemuxing);
        }
        if (ring) {
          setQuickDownloadRing(ring, isRemuxing ? 100 : displayPct);
          ring.title = isRemuxing
            ? "Remuxeando a MP4…"
            : isFinalizing
              ? "Preparando archivo final…"
              : `Descargando: ${rounded}%`;
        }
      }
      if ((isActivelyDownloading || queuedWaiting.length > 0 || waitingForFinished) && state.activeNav === "downloads") {
        state.downloadsPollTimer = setTimeout(() => {
          if (state.activeNav === "downloads") renderDownloadsView(true);
        }, 300);
      }
      return;
    }

    state.downloadsRenderSig = sig;

    if (activeSec && activeList) {
      activeList.innerHTML = "";
      if (isActivelyDownloading) {
        activeSec.classList.remove("hidden");

        const row = document.createElement("div");
        row.style.cssText = "display:flex;align-items:center;gap:14px;padding:12px 14px;border-radius:14px;background:rgba(255,159,67,0.08);border:1px solid rgba(255,159,67,0.32);";

        const thumb = document.createElement("div");
        thumb.style.cssText = `width:46px;height:62px;border-radius:8px;overflow:hidden;flex-shrink:0;background:${gradientForTitle(activeItem.title)};`;
        const cover = findCoverForTitle(activeItem.title);
        if (cover) {
          const img = document.createElement("img");
          img.src = cover;
          img.style.cssText = "width:100%;height:100%;object-fit:cover;display:block;";
          img.addEventListener("error", () => img.remove());
          thumb.appendChild(img);
        }

        const info = document.createElement("div");
        info.style.cssText = "flex:1;min-width:0;";
        const titleEl = document.createElement("div");
        titleEl.style.cssText = "font-size:14px;font-weight:700;color:#f8fafc;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;";
        titleEl.textContent = activeItem.title || "Descargando capítulo...";

        const subEl = document.createElement("div");
        subEl.id = "activeDlSubText";
        subEl.style.cssText = "font-size:12px;color:#ffb066;margin-top:3px;";
        subEl.textContent = metaParts.join(" · ");

        const barTrack = document.createElement("div");
        barTrack.style.cssText = "margin-top:8px;height:6px;border-radius:999px;background:rgba(255,255,255,0.12);overflow:hidden;";
        const barFill = document.createElement("div");
        barFill.id = "activeDlBarFill";
        barFill.style.cssText = `height:100%;width:${isRemuxing ? 100 : displayPct.toFixed(1)}%;background:linear-gradient(90deg,#f47521,#ff9f43);border-radius:999px;transition:width 0.3s linear;`;
        if (isRemuxing) barFill.classList.add("dl-bar-remux");
        barTrack.appendChild(barFill);

        info.append(titleEl, subEl, barTrack);

        const ring = document.createElement("div");
        ring.id = "activeDlRing";
        ring.style.cssText = "width:42px;height:42px;flex-shrink:0;";
        setQuickDownloadRing(ring, isRemuxing ? 100 : displayPct);
        ring.title = isRemuxing
          ? "Remuxeando a MP4…"
          : isFinalizing
            ? "Preparando archivo final…"
            : `Descargando: ${rounded}%`;

        const cancelDlBtn = document.createElement("button");
        cancelDlBtn.type = "button";
        cancelDlBtn.className = "btn btn-secondary btn-icon-circle cancel-dl-btn";
        cancelDlBtn.title = "Cancelar esta descarga";
        cancelDlBtn.style.cssText = "width:34px;height:34px;flex-shrink:0;color:#f87171;border-color:rgba(248,113,113,0.35);background:rgba(239,68,68,0.10);";
        cancelDlBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24" aria-hidden="true">
          <path d="M12 4.5v10m0 0-3.5-3.5m3.5 3.5 3.5-3.5M5 18.5h14" stroke="#cbd5e1" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" fill="none" opacity="0.72"/>
          <path d="M4.5 19.5L19.5 4.5" stroke="#0b0f17" stroke-width="3.6" stroke-linecap="round" fill="none"/>
          <path d="M4.5 19.5L19.5 4.5" stroke="#ef4444" stroke-width="2.2" stroke-linecap="round" fill="none"/>
        </svg>`;
        cancelDlBtn.addEventListener("click", async (e) => {
          e.stopPropagation();
          cancelDlBtn.disabled = true;
          try {
            const res = await api("/api/downloads/cancel", {
              method: "POST",
              body: JSON.stringify({ id: activeItem.id, title: activeItem.title })
            });
            if (res?.queue) applyQueueSnapshot(res.queue);
            state.finishedDlTitle = null;
            state.finishedDlUntil = 0;
            await renderDownloadsView();
          } catch (err) {
            cancelDlBtn.disabled = false;
            showAlert("No se pudo cancelar: " + err.message);
          }
        });

        row.append(thumb, info, ring, cancelDlBtn);
        activeList.appendChild(row);
      }

      if (queuedWaiting.length > 0) {
        activeSec.classList.remove("hidden");
        queuedWaiting.forEach((qItem, idx) => {
          const qRow = document.createElement("div");
          qRow.style.cssText = "display:flex;align-items:center;gap:12px;padding:9px 14px;border-radius:12px;background:rgba(255,255,255,0.04);border:1px solid rgba(255,255,255,0.10);";

          const qThumb = document.createElement("div");
          qThumb.style.cssText = `width:36px;height:48px;border-radius:6px;overflow:hidden;flex-shrink:0;background:${gradientForTitle(qItem.title)};`;
          const qCover = findCoverForTitle(qItem.title);
          if (qCover) {
            const qImg = document.createElement("img");
            qImg.src = qCover;
            qImg.style.cssText = "width:100%;height:100%;object-fit:cover;display:block;";
            qImg.addEventListener("error", () => qImg.remove());
            qThumb.appendChild(qImg);
          }

          const qInfo = document.createElement("div");
          qInfo.style.cssText = "flex:1;min-width:0;";
          const qTitle = document.createElement("div");
          qTitle.style.cssText = "font-size:13px;font-weight:600;color:#e2e8f0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;";
          qTitle.textContent = qItem.title || "Episodio en cola";
          const qSub = document.createElement("div");
          qSub.style.cssText = "font-size:11.5px;color:#94a3b8;margin-top:2px;";
          qSub.textContent = `En cola (#${idx + (isActivelyDownloading ? 2 : 1)}) · Esperando turno`;
          qInfo.append(qTitle, qSub);

          const removeQBtn = document.createElement("button");
          removeQBtn.type = "button";
          removeQBtn.className = "btn btn-secondary btn-icon-circle cancel-dl-btn";
          removeQBtn.title = "Quitar de la cola";
          removeQBtn.style.cssText = "width:30px;height:30px;flex-shrink:0;color:#f87171;border-color:rgba(248,113,113,0.3);background:rgba(239,68,68,0.08);font-size:12px;";
          removeQBtn.innerHTML = hi("close");
          removeQBtn.addEventListener("click", async (e) => {
            e.stopPropagation();
            removeQBtn.disabled = true;
            try {
              const res = await api("/api/downloads/cancel", {
                method: "POST",
                body: JSON.stringify({ id: qItem.id, title: qItem.title })
              });
              if (res?.queue) applyQueueSnapshot(res.queue);
              await renderDownloadsView();
            } catch (err) {
              removeQBtn.disabled = false;
              showAlert("No se pudo quitar de la cola: " + err.message);
            }
          });

          qRow.append(qThumb, qInfo, removeQBtn);
          activeList.appendChild(qRow);
        });
      } else if (waitingForFinished) {
        // Mientras el archivo recién terminado aparece en disco, mostramos la
        // confirmación con su título para que la descarga no se "pierda" en la UI.
        activeSec.classList.remove("hidden");
        const doneRow = document.createElement("div");
        doneRow.style.cssText = "display:flex;align-items:center;gap:12px;padding:12px 14px;border-radius:14px;background:rgba(34,197,94,0.10);border:1px solid rgba(34,197,94,0.35);";
        const doneIcon = document.createElement("div");
        doneIcon.style.cssText = "width:34px;height:34px;flex-shrink:0;border-radius:50%;display:flex;align-items:center;justify-content:center;background:rgba(34,197,94,0.18);color:#4ade80;";
        doneIcon.innerHTML = hi("check");
        const doneInfo = document.createElement("div");
        doneInfo.style.cssText = "flex:1;min-width:0;";
        const doneTitle = document.createElement("div");
        doneTitle.style.cssText = "font-size:13.5px;font-weight:700;color:#dcfce7;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;";
        doneTitle.textContent = state.finishedDlTitle || "Capítulo descargado";
        const doneSub = document.createElement("div");
        doneSub.style.cssText = "font-size:11.5px;color:#86efac;margin-top:2px;";
        doneSub.textContent = "Descarga completada · guardando en la biblioteca…";
        doneInfo.append(doneTitle, doneSub);
        doneRow.append(doneIcon, doneInfo);
        activeList.appendChild(doneRow);
      } else if (!isActivelyDownloading) {
        activeSec.classList.add("hidden");
      }
    }

    if (completedHeading) {
      completedHeading.classList.toggle("hidden", !((isActivelyDownloading || waitingForFinished) && completedDownloads.length > 0));
    }

    if (el.downloadsCountBadge) {
      if (isActivelyDownloading) {
        el.downloadsCountBadge.textContent = `1 descargando · ${completedDownloads.length} descargado${completedDownloads.length === 1 ? "" : "s"}`;
      } else {
        el.downloadsCountBadge.textContent = `${completedDownloads.length} capítulo${completedDownloads.length === 1 ? "" : "s"}`;
      }
    }

    el.downloadsGrid.innerHTML = "";

    if (completedDownloads.length === 0 && !isActivelyDownloading) {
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

    for (const dl of completedDownloads) {
      const parsed = extractSeriesAndEpFromDownloadTitle(dl.title);
      dl._epTag = parsed.episodeTag;
      dl._epNum = parsed.episodeNum;
    }

    const groupMap = new Map();
    for (const dl of completedDownloads) {
      const parsed = extractSeriesAndEpFromDownloadTitle(dl.title);
      const key = parsed.animeTitle.toLowerCase().trim();
      if (!groupMap.has(key)) {
        groupMap.set(key, {
          animeTitle: parsed.animeTitle,
          coverImageUrl: findCoverForTitle(parsed.animeTitle) || findCoverForTitle(dl.title),
          episodes: []
        });
      }
      groupMap.get(key).episodes.push(dl);
    }

    const seriesGroups = Array.from(groupMap.values());
    for (const grp of seriesGroups) {
      grp.episodes.sort((a, b) => (a._epNum ?? 0) - (b._epNum ?? 0));

      const card = document.createElement("div");
      card.className = "stremio-poster-card";

      const wrap = document.createElement("div");
      wrap.className = "stremio-poster-wrap";
      wrap.style.background = gradientForTitle(grp.animeTitle);

      if (grp.coverImageUrl) {
        const img = document.createElement("img");
        img.src = grp.coverImageUrl;
        img.addEventListener("error", () => img.remove());
        wrap.appendChild(img);
      }

      const epCount = grp.episodes.length;
      const badge = document.createElement("span");
      badge.className = "poster-streams-count";
      badge.style.display = "inline-flex";
      badge.style.alignItems = "center";
      badge.style.gap = "4px";
      badge.innerHTML = `<svg class="glow-icon-sm" style="width:12px;height:12px;stroke:#fff;" viewBox="0 0 24 24"><path d="M12 4v11"/><path d="M7 11l5 5 5-5"/><path d="M4 19h16"/></svg> ${epCount} capítulo${epCount === 1 ? "" : "s"}`;
      wrap.appendChild(badge);

      const foot = document.createElement("div");
      foot.className = "stremio-poster-footer";
      const nm = document.createElement("div");
      nm.className = `stremio-poster-name ${fontClassForTitle(grp.animeTitle)}`;
      nm.textContent = grp.animeTitle;
      const sb = document.createElement("div");
      sb.className = "stremio-poster-sub";
      sb.textContent = epCount === 1
        ? `${grp.episodes[0].sizeDisplay} · Sin conexión`
        : `${epCount} episodios · Sin conexión`;

      const dlActions = document.createElement("div");
      dlActions.className = "card-actions";
      const playOffBtn = document.createElement("button");
      playOffBtn.type = "button";
      playOffBtn.className = "btn btn-cr-play btn-xs";
      playOffBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4"/></svg><span>Ver</span>`;
      playOffBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        if (epCount === 1) {
          await api("/api/downloads/play", {
            method: "POST",
            body: JSON.stringify({ fileName: grp.episodes[0].fileName })
          });
        } else {
          openDownloadedSeriesModal(grp);
        }
      });

      const openFolderBtn = document.createElement("button");
      openFolderBtn.type = "button";
      openFolderBtn.className = "btn btn-secondary btn-icon-circle";
      openFolderBtn.title = "Abrir carpeta donde se descargó";
      openFolderBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7z" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round" fill="none"/></svg>`;
      openFolderBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        try {
          await api("/api/downloads/open-folder", {
            method: "POST",
            body: JSON.stringify({ fileName: grp.episodes[0].fileName })
          });
        } catch (err) {
          showAlert("No se pudo abrir la carpeta: " + err.message);
        }
      });

      const delOffBtn = document.createElement("button");
      delOffBtn.type = "button";
      delOffBtn.className = "btn btn-secondary btn-icon-circle btn-lib-active";
      delOffBtn.title = epCount === 1 ? "Borrar de descargados" : "Ver capítulos para borrar";
      delOffBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polyline points="3 6 5 6 21 6"/><path d="M19 6l-1 14H6L5 6"/><path d="M10 11v6"/><path d="M14 11v6"/><path d="M9 6V4h6v2"/></svg>`;
      delOffBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        if (epCount === 1) {
          await deleteDownloadedFile(grp.episodes[0].fileName);
          renderDownloadsView();
        } else {
          openDownloadedSeriesModal(grp);
        }
      });

      dlActions.append(playOffBtn, openFolderBtn, delOffBtn);
      foot.append(nm, sb, dlActions);
      card.append(wrap, foot);
      card.addEventListener("click", () => openDownloadedSeriesModal(grp));
      el.downloadsGrid.appendChild(card);
    }

    if ((isActivelyDownloading || queuedWaiting.length > 0 || waitingForFinished) && state.activeNav === "downloads") {
      state.downloadsPollTimer = setTimeout(() => {
        if (state.activeNav === "downloads") {
          renderDownloadsView(true);
        }
      }, 300);
    }
  }

  const LIB_STATUS_LABELS = {
    watching: `${hi("play")} Viendo`,
    plan: `${hi("clock")} Pendiente`,
    completed: `${hi("check")} Completado`,
    favorite: `${hi("star")} Favorito`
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
        sc.innerHTML = `${hi("star")} ${entry.averageScore}%`;
        wrap.appendChild(sc);
      }

      const stBadge = document.createElement("span");
      stBadge.className = "lib-status-badge";
      stBadge.innerHTML = LIB_STATUS_LABELS[entry.status || "watching"] || LIB_STATUS_LABELS.watching;
      wrap.appendChild(stBadge);

      const foot = document.createElement("div");
      foot.className = "stremio-poster-footer";
      const nm = document.createElement("div");
      nm.className = `stremio-poster-name ${fontClassForTitle(entry.animeTitle)}`;
      nm.textContent = entry.animeTitle;
      const sb = document.createElement("div");
      sb.className = "stremio-poster-sub";
      sb.innerHTML = `Ver capítulos <svg class="hi-icon hi-icon-sm" viewBox="0 0 24 24" aria-hidden="true"><path d="M18.5 12L4.99997 12"/><path d="M13 18C13 18 19 13.5811 19 12C19 10.4188 13 6 13 6"/></svg>`;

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
        const cleanTitle = (entry.animeTitle || "").trim().toLowerCase();
        const existing = state.items.find(
          (i) => (i.animeTitle || "").trim().toLowerCase() === cleanTitle
        );
        openAllEpisodesForAnime(existing || {
          animeTitle: entry.animeTitle,
          title: entry.animeTitle,
          coverImageUrl: entry.coverImageUrl || null,
          averageScore: entry.averageScore || null
        });
      });

      el.libraryGrid.appendChild(card);
    }
  }

  // =========================================================
  // METADETAILS + STREAMSLIST DRAWER (Estilo Stremio)
  // =========================================================
  const animeEpisodesCache = new Map();

  async function openAllEpisodesForAnime(lead) {
    const animeTitle = lead.animeTitle || lead.title;
    openMetaDetailsForAnime(animeTitle, lead.releaseGroup || null, lead);

    const currentStreams = state.activeMetaSeries?.streams || [];
    const cacheKey = `${animeTitle.trim().toLowerCase()}||${(lead.releaseGroup || "").trim().toLowerCase()}`;
    const cached = animeEpisodesCache.get(cacheKey);
    if (cached && (Date.now() - cached.ts) < 300000 && cached.items.length > currentStreams.length) {
      if (state.activeMetaSeries && state.activeMetaSeries.animeTitle === animeTitle) {
        state.activeMetaSeries.streams = cached.items;
        renderMetaDetailsModal();
      }
      return;
    }

    if (currentStreams.length <= 2 && animeTitle) {
      const subEl = document.getElementById("metaStreamsSubtitle");
      const prevSub = subEl ? subEl.textContent : "";
      if (subEl) subEl.textContent = "Cargando capítulos anteriores...";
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
        if (!effectiveUrl && !lead.webStreamPageUrl) return;

        const data = await api("/api/anime/episodes", {
          method: "POST",
          body: JSON.stringify({
            webStreamPageUrl: lead.webStreamPageUrl || null,
            sourceUrl: effectiveUrl || lead.webStreamPageUrl,
            animeTitle,
            coverImageUrl: lead.coverImageUrl || null
          })
        });

        const cleanTarget = animeTitle.trim().toLowerCase();
        const rawItems = data.items || [];
        let matched = rawItems.filter(
          (i) => (i.animeTitle || i.title || "").trim().toLowerCase().includes(cleanTarget) ||
                 cleanTarget.includes((i.animeTitle || i.title || "").trim().toLowerCase())
        );
        if (matched.length === 0 && rawItems.length > 0 && lead.webStreamPageUrl) {
          matched = rawItems;
        }

        if (matched.length > 0) {
          animeEpisodesCache.set(cacheKey, { ts: Date.now(), items: matched });
        }

        if (matched.length > currentStreams.length &&
            state.activeMetaSeries &&
            state.activeMetaSeries.animeTitle === animeTitle) {
          state.activeMetaSeries.streams = matched;
          renderMetaDetailsModal();
        }
      } catch {
      } finally {
        if (subEl && subEl.textContent === "Cargando capítulos anteriores...") {
          subEl.textContent = prevSub;
        }
      }
    }
  }

  function openMetaDetailsForAnime(animeTitle, preferredReleaseGroup = null, fallbackLead = null) {
    let matching = state.items.filter(
      (i) => (i.animeTitle || "").toLowerCase() === (animeTitle || "").toLowerCase()
    );
    if (preferredReleaseGroup) {
      const bySource = matching.filter(
        (i) => (i.releaseGroup || "").toLowerCase() === preferredReleaseGroup.toLowerCase()
      );
      if (bySource.length > 0) matching = bySource;
    }
    if (matching.length === 0 && !fallbackLead) return;

    const primary = matching[0] || fallbackLead;
    state.activeMetaSeries = {
      animeTitle: primary.animeTitle || primary.title || animeTitle,
      coverImageUrl: primary.coverImageUrl || findCoverForTitle(animeTitle),
      bannerImageUrl: primary.bannerImageUrl || null,
      accentColor: primary.accentColor || null,
      averageScore: primary.averageScore || null,
      year: primary.year || null,
      genres: primary.genres || [],
      synopsis: primary.synopsis || null,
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
      sp.innerHTML = `${hi("star")} ${meta.averageScore}%`;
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
    el.toggleLibraryBtn.innerHTML = inLib ? `${hi("heart")} Guardado en Mi Biblioteca` : "+ Añadir a Mi Biblioteca";
    updateSeasonDownloadButtonState();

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
      wp.innerHTML = `${hi("check")} ${watchedCountInSeries} visto${watchedCountInSeries === 1 ? "" : "s"}`;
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
      p.innerHTML = epWatched ? `${hi("check")} ${escHtml(ep)}` : escHtml(ep);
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
      res.innerHTML = escHtml(resLabel) + (st.isLightweight ? ` · ${hi("feather")} x265` : "");
      provCol.append(grp, res);

      const descCol = document.createElement("div");
      descCol.className = "stream-desc-col";
      const rawName = document.createElement("div");
      rawName.className = "stream-raw-name";
      rawName.textContent = st.title;

      const metrics = document.createElement("div");
      metrics.className = "stream-metrics";
      const seedBadge = st.seeders != null
        ? (st.seeders >= 100 ? `${hi("flash")} ${hi("up")} ${st.seeders} Seeds (Muy rápido)`
          : st.seeders >= 25 ? `${hi("up")} ${st.seeders} Seeds (Rápido)`
          : `${hi("up")} ${st.seeders} Seeds`)
        : st.webStreamPageUrl ? "Stream Web" : "P2P Directo";
      metrics.innerHTML = `${hi("database")} ${escHtml(st.sizeDisplay)}   ·   ${seedBadge}   ·   ${hi("clock")} ${escHtml(st.publishedDisplay)}`;
      descCol.append(rawName, metrics);

      const playBtn = document.createElement("button");
      playBtn.type = "button";
      playBtn.className = "btn btn-primary btn-sm";
      playBtn.style.flexShrink = "0";
      playBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4"/></svg> Reproducir`;
      const playEpisode = async (e) => {
        if (e) e.stopPropagation();
        el.metaDetailsDrawer.classList.add("hidden");
        if (st.offlineFileName) {
          await api("/api/downloads/play", {
            method: "POST",
            body: JSON.stringify({ fileName: st.offlineFileName })
          });
        } else {
          startStreamingItem(st);
        }
      };
      playBtn.addEventListener("click", playEpisode);
      row.addEventListener("click", playEpisode);

      const epTagKey = st.episodeTag || st.title;
      const watchedNow = isEpisodeWatched(meta.animeTitle, epTagKey);
      const watchedBtn = document.createElement("button");
      watchedBtn.type = "button";
      watchedBtn.className = "watched-ep-badge" + (watchedNow ? " is-watched" : "");
      watchedBtn.title = watchedNow ? "Marcar como no visto" : "Marcar como visto";
      watchedBtn.innerHTML = watchedNow ? `${hi("check")} Visto` : `${hi("circle")} Visto`;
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
          if (meta.isOfflineDownloadsModal) {
            meta.streams = meta.streams.filter((s) => s.offlineFileName !== dlMatch.fileName);
            if (meta.streams.length === 0) {
              el.metaDetailsDrawer.classList.add("hidden");
            } else {
              renderMetaDetailsModal();
            }
            if (state.activeNav === "downloads") renderDownloadsView();
            return;
          }
          renderMetaDetailsModal();
          renderCatalogView();
        });

        if (meta.isOfflineDownloadsModal) {
          const folderModalBtn = document.createElement("button");
          folderModalBtn.type = "button";
          folderModalBtn.className = "btn btn-secondary btn-icon-circle";
          folderModalBtn.title = "Abrir carpeta";
          folderModalBtn.style.flexShrink = "0";
          folderModalBtn.innerHTML = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7z" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round" fill="none"/></svg>`;
          folderModalBtn.addEventListener("click", async (e) => {
            e.stopPropagation();
            await api("/api/downloads/open-folder", {
              method: "POST",
              body: JSON.stringify({ fileName: dlMatch.fileName })
            });
          });
          row.append(provCol, descCol, watchedBtn, folderModalBtn, delDlBtn, playBtn);
        } else {
          row.append(provCol, descCol, watchedBtn, dlBadge, delDlBtn, playBtn);
        }
      } else {
        const epDlBtn = createQuickDownloadButton(st);
        row.append(provCol, descCol, watchedBtn, epDlBtn, playBtn);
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
          yearEl.innerHTML = escHtml(anime.year ? `${anime.year}` : "Anime") + (anime.averageScore ? ` · ${hi("star")} ${anime.averageScore}%` : "");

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
          btnX265.innerHTML = `${hi("feather")} x265`;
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
      multiName.innerHTML = `${hi("flash")} Usar todas las fuentes a la vez`;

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
      delBtn.innerHTML = hi("close");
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
      document.body.classList.remove("is-loading-screen");
        el.noResultsText.textContent = "Sin fuente +18 configurada. Agrega https://tiohentai.com/ en Opciones para ver contenido +18 aquí.";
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
      document.body.classList.remove("is-loading-screen");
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
    document.body.classList.add("is-loading-screen");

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
          el.activeModePill.innerHTML = `${hi("feather")} Modo Ligero x265/HEVC · Más recientes`;
          el.activeModePill.classList.add("light-pill");
        } else {
          el.activeModePill.innerHTML = `${hi("flash")} Priorizando más recientes`;
          el.activeModePill.classList.remove("light-pill");
        }

        // Mostrar sección antes de medir columnas de la cuadrícula para evitar clientWidth = 0
        el.catalogSection.classList.remove("hidden");
        renderCatalogView();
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
      document.body.classList.remove("is-loading-screen");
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
      opt.textContent = formatSourceLabel(src.name || src.url);
      el.homeSourceSelect.appendChild(opt);
    }

    if (sfwSources.length > 1) {
      const allOpt = document.createElement("option");
      allOpt.value = "all";
      allOpt.textContent = "Todas (Inicio: 1ª)";
      el.homeSourceSelect.appendChild(allOpt);
    }

    const active = (state.config.lastSourceUrl || "").trim();
    let match = Array.from(el.homeSourceSelect.options).find(
      (o) => o.value.toLowerCase() === active.toLowerCase()
    );
    if (!match && active && active.toLowerCase() !== "all" && !isAdultSourceUrl(active)) {
      const customOpt = document.createElement("option");
      customOpt.value = active;
      customOpt.textContent = formatSourceLabel(active);
      el.homeSourceSelect.insertBefore(customOpt, el.homeSourceSelect.firstChild);
      match = customOpt;
    }
    el.homeSourceSelect.value = match ? match.value : sfwSources[0].url;
  }

  function setQuickDownloadRing(btn, pct) {
    const clamped = Math.max(0, Math.min(100, Number(pct) || 0));
    const rounded = Math.round(clamped);
    const isDone = clamped >= 99.9;
    const r = 13;
    const c = 2 * Math.PI * r;
    const offset = c * (1 - clamped / 100);
    const strokeColor = isDone ? "#10b981" : "#ff9f43";
    const textColor = isDone ? "#6ee7b7" : "#f8fafc";
    const fontSize = rounded >= 100 ? "7.5" : "8.5";

    btn.classList.add("is-downloading-ring");
    btn.style.padding = "0";
    btn.title = isDone ? "Capítulo descargado (100%)" : `Descargando: ${clamped.toFixed(0)}%`;
    btn.innerHTML = `<svg viewBox="0 0 32 32" style="width:100%;height:100%;display:block;">
      <circle cx="16" cy="16" r="${r}" fill="rgba(0,0,0,0.28)" stroke="rgba(255,255,255,0.2)" stroke-width="2.4"></circle>
      <circle cx="16" cy="16" r="${r}" fill="none" stroke="${strokeColor}" stroke-width="2.4" stroke-linecap="round"
              stroke-dasharray="${c.toFixed(2)}" stroke-dashoffset="${offset.toFixed(2)}"
              transform="rotate(-90 16 16)"></circle>
      <text x="16" y="16" text-anchor="middle" dominant-baseline="central"
            fill="${textColor}" font-size="${fontSize}" font-weight="700">${rounded}%</text>
    </svg>`;
  }

  const QUICK_DL_DEFAULT_ICON = `<svg class="glow-icon-sm" viewBox="0 0 24 24"><path d="M12 4.5v10m0 0-3.5-3.5m3.5 3.5 3.5-3.5M5 18.5h14" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" fill="none"/></svg>`;

  function normDownloadTitle(t) {
    return (t || "").toLowerCase().replace(/[^a-z0-9]/g, "");
  }

  function isTitleMatchingActiveDownload(title) {
    if (!state.activeDownload || !title) return false;
    const a = normDownloadTitle(title);
    const b = normDownloadTitle(state.activeDownload.title);
    return Boolean(a && b && a === b);
  }

  function isTitleInDownloadQueue(title) {
    if (!title || !Array.isArray(state.seasonQueue) || state.seasonQueue.length === 0) return false;
    const a = normDownloadTitle(title);
    if (!a) return false;
    return state.seasonQueue.some((q) => {
      const b = normDownloadTitle(q.title);
      return Boolean(b && a === b);
    });
  }

  function syncQuickDownloadButtonsInDom() {
    for (const btn of document.querySelectorAll("button[data-dl-title]")) {
      const title = btn.dataset.dlTitle || "";
      if (findDownloadedMatch(title)) {
        setQuickDownloadRing(btn, 100);
        btn.disabled = true;
      } else if (isTitleMatchingActiveDownload(title)) {
        setQuickDownloadRing(btn, state.activeDownload.progress || 0);
        btn.disabled = true;
      } else if (isTitleInDownloadQueue(title)) {
        setQuickDownloadRing(btn, 0);
        btn.title = "En cola de descarga";
        btn.disabled = true;
      } else if (btn.classList.contains("is-downloading-ring")) {
        btn.disabled = false;
        btn.style.padding = "";
        btn.classList.remove("is-downloading-ring");
        btn.innerHTML = QUICK_DL_DEFAULT_ICON;
        btn.title = "Descargar este capítulo";
      }
    }
  }

  function applyQueueSnapshot(snap) {
    if (!snap) return;
    const previousActive = state.activeDownload ? { ...state.activeDownload } : null;
    state.activeDownload = snap.active
      ? {
          id: snap.active.id,
          title: snap.active.title,
          progress: Number(snap.active.progress ?? 0),
          state: snap.active.state || "downloading",
          downloadSpeedBytes: Number(snap.active.downloadSpeedBytes ?? 0)
        }
      : null;

    if (previousActive && !state.activeDownload &&
        (Number(previousActive.progress) >= 99.5 ||
         previousActive.state === "remuxing" ||
         previousActive.state === "finalizing")) {
      markDownloadJustFinished(previousActive.title);
    }

    state.seasonQueue = Array.isArray(snap.queued) ? snap.queued : [];
    state.seasonQueueRunning = Boolean(snap.active || state.seasonQueue.length > 0);
    syncQuickDownloadButtonsInDom();
    updateSeasonDownloadButtonState();
  }

  function ensureGlobalDownloadTracker() {
    if (state.globalDlPollTimer) return;
    const tick = async () => {
      state.globalDlPollTimer = null;
      const prevActiveId = state.activeDownload?.id || null;
      try {
        const snap = await api("/api/downloads/queue");
        applyQueueSnapshot(snap);
        const nowActiveId = state.activeDownload?.id || null;
        if (prevActiveId && prevActiveId !== nowActiveId) {
          await refreshDownloads();
          syncQuickDownloadButtonsInDom();
          if (state.activeNav === "downloads") renderDownloadsView();
        }

        // El archivo final puede tardar un instante en aparecer en disco; seguimos
        // refrescando para que la descarga terminada no desaparezca de la lista.
        if (isWaitingForFinishedDownload()) {
          await refreshDownloads();
        }

        if (snap && (snap.active ||
          (Array.isArray(snap.queued) && snap.queued.length > 0) ||
          isWaitingForFinishedDownload())) {
          state.globalDlPollTimer = setTimeout(tick, 300);
          return;
        }
      } catch {
        // ignore transient errors
      }
      await refreshDownloads();
      syncQuickDownloadButtonsInDom();
    };
    state.globalDlPollTimer = setTimeout(tick, 300);
  }

  function createQuickDownloadButton(lead) {
    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "btn btn-secondary btn-icon-circle";
    btn.dataset.dlTitle = lead.title || "";
    btn.title = "Descargar este capítulo";
    btn.innerHTML = QUICK_DL_DEFAULT_ICON;

    if (findDownloadedMatch(lead.title)) {
      setQuickDownloadRing(btn, 100);
      btn.disabled = true;
      return btn;
    }

    if (isTitleMatchingActiveDownload(lead.title)) {
      setQuickDownloadRing(btn, state.activeDownload.progress || 0);
      btn.disabled = true;
      ensureGlobalDownloadTracker();
    } else if (isTitleInDownloadQueue(lead.title)) {
      setQuickDownloadRing(btn, 0);
      btn.title = "En cola de descarga";
      btn.disabled = true;
    }

    btn.addEventListener("click", async (e) => {
      e.stopPropagation();
      if (btn.disabled) return;
      await enqueueDownloadItem(lead);
    });
    return btn;
  }

  async function enqueueDownloadItem(lead) {
    if (!lead || findDownloadedMatch(lead.title) || isTitleMatchingActiveDownload(lead.title) || isTitleInDownloadQueue(lead.title)) {
      return;
    }

    try {
      const snap = await api("/api/downloads/start", {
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
      applyQueueSnapshot(snap);
      ensureGlobalDownloadTracker();
      if (state.activeNav === "downloads") renderDownloadsView();
    } catch (err) {
      showAlert("No se pudo añadir a descargas: " + err.message);
    }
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

    let savedDensity = "normal";
    try { savedDensity = localStorage.getItem("animew.cardDensity") || "normal"; } catch { }
    el.catalogGrid.className = "poster-wall-grid"
      + (savedDensity === "compact" ? " density-compact" : savedDensity === "large" ? " density-large" : "");

    const allGroups = Array.from(groups.values());
    let cols = 2;
    try {
      const tpl = window.getComputedStyle(el.catalogGrid).gridTemplateColumns;
      if (tpl && tpl !== "none" && el.catalogGrid.clientWidth > 0) {
        const trackCount = tpl.trim().split(/\s+/).length;
        if (trackCount >= 1) cols = trackCount;
      } else {
        const gridW = el.catalogGrid.clientWidth || Math.max(280, window.innerWidth - 90);
        cols = window.innerWidth <= 520 ? 2 : Math.max(2, Math.floor((gridW + 16) / (170 + 16)));
      }
    } catch {
      cols = window.innerWidth <= 520 ? 2 : 4;
    }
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
    el.catalogGrid.innerHTML = "";

    const mobileHomeMode = isMobileUi() && !isSearching && !state.activeGenre && allGroups.length > 0;
    const desktopHomeMode = !isMobileUi() && !isSearching && !state.activeGenre && allGroups.length > 0;
    const mobileHeroEl = document.getElementById("mobileHeroCarousel");
    const mobileRowsEl = document.getElementById("mobileHomeRows");
    const desktopHeroEl = document.getElementById("desktopHeroCarousel");
    const desktopRowsEl = document.getElementById("desktopHomeRows");
    const mainContainerEl = document.querySelector(".main-container");

    if (mobileHomeMode && mobileHeroEl && mobileRowsEl) {
      if (desktopHeroEl) { desktopHeroEl.classList.add("hidden"); desktopHeroEl.innerHTML = ""; }
      if (desktopRowsEl) { desktopRowsEl.classList.add("hidden"); desktopRowsEl.innerHTML = ""; }
      renderMobileHeroCarousel(allGroups.slice(0, 6));
      renderMobileHomeRows(allGroups);
      el.catalogGrid.classList.add("hidden");
      if (mainContainerEl) mainContainerEl.classList.add("mobile-has-hero");
      syncMobileChrome(state.activeNav);
    syncChronologicalSection(!isSearching && !state.activeGenre && state.activeNav === "board");
      if (el.loadMoreWrap) {
        el.loadMoreWrap.classList.toggle("hidden", allGroups.length === 0);
      }
      return;
    }

    if (mobileHeroEl) {
      mobileHeroEl.classList.add("hidden");
      mobileHeroEl.innerHTML = "";
    }
    if (mobileRowsEl) {
      mobileRowsEl.classList.add("hidden");
      mobileRowsEl.innerHTML = "";
    }
    if (mainContainerEl) mainContainerEl.classList.remove("mobile-has-hero");

    let gridGroups = visibleGroups;
    if (desktopHomeMode && desktopHeroEl && desktopRowsEl) {
      renderDesktopHeroCarousel(allGroups.slice(0, 6));
      renderDesktopHomeRows(allGroups);
      gridGroups = allGroups.slice(24);
      el.catalogGrid.classList.toggle("hidden", gridGroups.length === 0);
    } else {
      if (desktopHeroEl) { desktopHeroEl.classList.add("hidden"); desktopHeroEl.innerHTML = ""; }
      if (desktopRowsEl) { desktopRowsEl.classList.add("hidden"); desktopRowsEl.innerHTML = ""; }
      el.catalogGrid.classList.remove("hidden");
    }

    syncMobileChrome(state.activeNav);
    syncChronologicalSection(!isSearching && !state.activeGenre && state.activeNav === "board");

    for (const { lead, firstEp, count } of gridGroups) {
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
        sc.innerHTML = `${hi("star")} ${lead.averageScore}%`;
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
      sb.innerHTML = isSearching && lead.releaseGroup ? `${hi("globe")} ${escHtml(lead.releaseGroup)} · ${escHtml(subBase)}` : escHtml(subBase);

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
        startStreamingItem(isSearching ? (firstEp || lead) : lead);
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

      const quickDlBtn = createQuickDownloadButton(lead);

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
    timeBadge.innerHTML = `${hi("clock")} ${escHtml(item.publishedDisplay)}`;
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
    sizeSpan.innerHTML = `${hi("box")} ${escHtml(item.sizeDisplay)}`;

    const peersSpan = document.createElement("span");
    if (item.seeders != null) {
      peersSpan.className = item.seeders > 0 ? "seeds-good" : "";
      const fastPrefix = item.seeders >= 100 ? `${hi("flash")} ` : "";
      peersSpan.innerHTML = `${fastPrefix}${hi("up")} ${item.seeders}` + (item.leechers != null ? ` · ${item.leechers}` : "");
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

  function updateSeasonDownloadButtonState() {
    if (!el.downloadSeasonBtn) return;
    const meta = state.activeMetaSeries;
    if (meta?.isOfflineDownloadsModal) {
      el.downloadSeasonBtn.classList.add("hidden");
      return;
    }
    el.downloadSeasonBtn.classList.remove("hidden");
    const queuedCount = (state.activeDownload ? 1 : 0) + (Array.isArray(state.seasonQueue) ? state.seasonQueue.length : 0);
    if (queuedCount > 0 && meta && state.seasonQueueTitle === meta.animeTitle) {
      el.downloadSeasonBtn.disabled = true;
      el.downloadSeasonBtn.innerHTML = `${hi("download")} Descargando temporada (${queuedCount} pendientes)...`;
      return;
    }
    el.downloadSeasonBtn.disabled = false;
    el.downloadSeasonBtn.innerHTML = `${hi("download")} Descargar temporada completa`;
  }

  async function startSeasonDownload(meta) {
    if (!meta || !Array.isArray(meta.streams) || meta.streams.length === 0) return;
    await refreshDownloads();

    const scoreQuality = (st) => {
      const t = (st.title || "").toLowerCase();
      let s = 0;
      if (t.includes("2160p") || t.includes("4k")) s += 400;
      else if (t.includes("1080p")) s += 300;
      else if (t.includes("720p")) s += 200;
      else if (t.includes("480p")) s += 100;
      if (st.seeders != null) s += Math.min(st.seeders, 99);
      return s;
    };

    const byEp = new Map();
    for (const st of meta.streams) {
      const key = (st.episodeTag || st.title || "").trim().toLowerCase();
      const prev = byEp.get(key);
      if (!prev || scoreQuality(st) > scoreQuality(prev)) byEp.set(key, st);
    }

    const uniqueEps = Array.from(byEp.values()).sort((a, b) => {
      const na = parseFloat((a.episodeTag || "").replace(/[^0-9.]/g, "")) || 0;
      const nb = parseFloat((b.episodeTag || "").replace(/[^0-9.]/g, "")) || 0;
      return na - nb;
    });

    const pending = uniqueEps.filter((ep) => !findDownloadedMatch(ep.title));
    if (pending.length === 0) {
      showAlert("Todos los episodios disponibles de esta temporada ya están descargados.");
      return;
    }

    try {
      state.seasonQueueTitle = meta.animeTitle;
      const snap = await api("/api/downloads/enqueue-batch", {
        method: "POST",
        body: JSON.stringify({
          items: pending.map((ep) => ({
            title: ep.title,
            torrentUrl: ep.torrentUrl || null,
            magnetUri: ep.magnetUri || null,
            webStreamPageUrl: ep.webStreamPageUrl || null,
            directStreamUrl: ep.directStreamUrl || null,
            animeTitle: ep.animeTitle || meta.animeTitle || null,
            episodeTag: ep.episodeTag || null
          }))
        })
      });
      applyQueueSnapshot(snap);
      ensureGlobalDownloadTracker();
      if (state.activeNav === "downloads") renderDownloadsView();
    } catch (err) {
      state.seasonQueueTitle = "";
      showAlert("No se pudo encolar la temporada: " + err.message);
    }
  }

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

  if (el.downloadSeasonBtn) {
    el.downloadSeasonBtn.addEventListener("click", async () => {
      const meta = state.activeMetaSeries;
      if (!meta || state.seasonQueueRunning) return;
      await startSeasonDownload(meta);
    });
  }

  // Eventos buscador (lupa expandible animada)
  function openSearchBar(focusInput = true) {
    el.searchForm.classList.add("expanded");
    if (el.topbar) el.topbar.classList.add("search-open");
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
      if (el.topbar) el.topbar.classList.remove("search-open");
      el.searchSuggestMenu.classList.add("hidden");
    }
  }

  if (el.closeSearchMobileBtn) {
    el.closeSearchMobileBtn.addEventListener("click", (e) => {
      e.preventDefault();
      e.stopPropagation();
      const hadActiveSearch = Boolean(state.currentSearchText.trim());
      el.mainSearchInput.value = "";
      state.currentSearchText = "";
      el.searchForm.classList.remove("expanded", "searching-active");
      if (el.topbar) el.topbar.classList.remove("search-open");
      el.searchSuggestMenu.classList.add("hidden");
      el.mainSearchInput.blur();
      if (hadActiveSearch && (state.activeNav === "board" || state.activeNav === "nsfw")) {
        fetchAndRenderCatalog();
      }
    });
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
  let updateProgressPollTimer = null;

  function formatUpdateBytes(bytes) {
    const b = Math.max(0, Number(bytes) || 0);
    if (b >= 1024 * 1024 * 1024) return `${(b / (1024 * 1024 * 1024)).toFixed(2)} GB`;
    if (b >= 1024 * 1024) return `${(b / (1024 * 1024)).toFixed(1)} MB`;
    if (b >= 1024) return `${(b / 1024).toFixed(0)} KB`;
    return `${b} B`;
  }

  function renderUpdateDownloadProgress(prog) {
    const wrap = document.getElementById("updateProgressWrap");
    const fill = document.getElementById("updateProgressBarFill");
    const sizeEl = document.getElementById("updateProgressSize");
    const speedEl = document.getElementById("updateProgressSpeed");
    const pctEl = document.getElementById("updateProgressPct");
    if (!wrap || !prog) return;

    wrap.classList.remove("hidden");
    const pct = Math.max(0, Math.min(100, Number(prog.progressPercent) || 0));
    const dl = Number(prog.downloadedBytes) || 0;
    const total = Number(prog.totalBytes) || 0;
    const speed = Number(prog.speedBytesPerSecond) || 0;

    if (fill) fill.style.width = `${pct.toFixed(1)}%`;
    if (pctEl) pctEl.textContent = `${pct.toFixed(0)}%`;
    if (sizeEl) {
      sizeEl.textContent = total > 0
        ? `${formatUpdateBytes(dl)} / ${formatUpdateBytes(total)}`
        : formatUpdateBytes(dl);
    }
    if (speedEl) {
      speedEl.textContent = speed > 0 ? `${formatUpdateBytes(speed)}/s` : (prog.stage === "installing" || prog.stage === "ready" ? "Instalando..." : "Conectando...");
    }
    if (el.updatePromptStatus) {
      if (prog.stage === "installing" || prog.stage === "ready") {
        el.updatePromptStatus.textContent = "Descarga completada. Abriendo instalador...";
      } else if (prog.filename) {
        el.updatePromptStatus.textContent = `Descargando ${prog.filename}...`;
      }
    }
  }

  function stopUpdateProgressPolling() {
    if (updateProgressPollTimer) {
      clearInterval(updateProgressPollTimer);
      updateProgressPollTimer = null;
    }
  }

  function showUpdatePrompt(res) {
    if (!el.updatePromptModal || !res || !res.updateFound) return;
    stopUpdateProgressPolling();
    if (el.updatePromptText) {
      el.updatePromptText.textContent = `Encontramos una actualización en GitHub (v${res.latestVersion || "nueva"}). Tu versión actual es v${res.currentVersion}. ¿Deseas actualizar ahora?`;
    }
    if (el.updatePromptStatus) el.updatePromptStatus.textContent = "";
    document.getElementById("updateProgressWrap")?.classList.add("hidden");
    if (el.confirmUpdateNowBtn) {
      el.confirmUpdateNowBtn.disabled = false;
      el.confirmUpdateNowBtn.textContent = "Actualizar ahora";
    }
    el.updatePromptModal.classList.remove("hidden");
  }

  if (el.dismissUpdateBtn && el.updatePromptModal) {
    el.dismissUpdateBtn.addEventListener("click", () => {
      updatePromptDismissed = true;
      stopUpdateProgressPolling();
      el.updatePromptModal.classList.add("hidden");
    });
  }

  if (el.confirmUpdateNowBtn) {
    el.confirmUpdateNowBtn.addEventListener("click", async () => {
      el.confirmUpdateNowBtn.disabled = true;
      el.confirmUpdateNowBtn.textContent = "Descargando...";
      if (el.updatePromptStatus) el.updatePromptStatus.textContent = "Conectando con GitHub...";
      renderUpdateDownloadProgress({ progressPercent: 0, downloadedBytes: 0, totalBytes: 0, speedBytesPerSecond: 0, stage: "downloading" });

      stopUpdateProgressPolling();
      updateProgressPollTimer = setInterval(async () => {
        try {
          const prog = await api("/api/update/progress");
          if (prog && (prog.downloading || prog.stage === "installing" || prog.stage === "ready")) {
            renderUpdateDownloadProgress(prog);
          }
        } catch {}
      }, 250);

      try {
        const res = await api("/api/update/install", { method: "POST" });
        try {
          const finalProg = await api("/api/update/progress");
          if (finalProg) renderUpdateDownloadProgress(finalProg);
        } catch {}
        if (el.updatePromptStatus) el.updatePromptStatus.textContent = res.message || "Actualización iniciada.";
      } catch (err) {
        if (el.updatePromptStatus) el.updatePromptStatus.textContent = `Error al actualizar: ${err.message}`;
        el.confirmUpdateNowBtn.disabled = false;
        el.confirmUpdateNowBtn.textContent = "Reintentar";
      } finally {
        stopUpdateProgressPolling();
      }
    });
  }

  if (el.appVersionBadge) {
    api("/api/app/info")
      .then((info) => {
        if (info && info.version) {
          el.appVersionBadge.textContent = `Version ${info.version}`;
        }
      })
      .catch(() => {});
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
      showAlert(`Nuevos capítulos en tu Biblioteca: ${newMatches.join(" · ")}`);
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
        renderSettingsSourcesList();
        renderLibraryView();
        await fetchAndRenderCatalog();
        showAlert("Respaldo importado correctamente.");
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
      btn.innerHTML = `Agregada ${hi("check")}`;
      state.config = await api("/api/config/sources", {
        method: "POST",
        body: JSON.stringify({ name, url })
      });
      await fetchAndRenderCatalog();
    });
  }

  if (el.welcomeCloseBtn && el.welcomeModal) {
    const closeWelcome = async () => {
      el.welcomeModal.classList.add("hidden");
      try {
        state.config = await api("/api/config/welcome-seen", { method: "POST" });
      } catch {
      }
    };
    el.welcomeCloseBtn.addEventListener("click", closeWelcome);
    document.getElementById("welcomeCloseXBtn")?.addEventListener("click", closeWelcome);
    el.welcomeModal.addEventListener("click", (e) => {
      if (e.target === el.welcomeModal) closeWelcome();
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
    openAllEpisodesForAnime,
    gradientForTitle,
    resolveSafeCoverUrl,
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

  // =========================================================
  // INTERFAZ MÓVIL ESTILO CRUNCHYROLL
  // =========================================================
  let mobileHeroIndex = 0;
  let mobileHeroTimer = null;
  let mobileHeroSlidesData = [];

  function isMobileUi() {
    return window.matchMedia && window.matchMedia("(max-width: 900px)").matches;
  }

  function syncMobileChrome(navName) {
    const bottomNav = document.getElementById("mobileBottomNav");
    if (bottomNav) {
      const accountViews = new Set(["playlists", "nsfw"]);
      for (const btn of bottomNav.querySelectorAll(".mobile-nav-btn")) {
        const target = btn.dataset.mobileNav;
        const isActive = target === navName || (target === "account" && accountViews.has(navName));
        btn.classList.toggle("active", isActive);
      }
    }

    const mainContainerEl = document.querySelector(".main-container");
    const heroEl = document.getElementById("mobileHeroCarousel");
    const hasHero = Boolean(
      isMobileUi() &&
      (navName === "board" || navName === "nsfw") &&
      heroEl &&
      !heroEl.classList.contains("hidden")
    );
    if (mainContainerEl) {
      mainContainerEl.classList.toggle("mobile-has-hero", hasHero);
    }

    if (el.topbar) {
      const searchOpen = el.topbar.classList.contains("search-open");
      const isHome = navName === "board" || navName === "nsfw";
      const scrolled = window.scrollY > 36;
      const shouldFade = isHome && !searchOpen && scrolled;
      el.topbar.classList.toggle("mobile-scrolled-fade", shouldFade);
      el.topbar.classList.toggle("mobile-solid", !hasHero && !shouldFade);
    }
  }

  function setImgWithFallback(img, primaryUrl, fallbackUrl) {
    const safePrimary = resolveSafeCoverUrl(primaryUrl);
    const safeFallback = resolveSafeCoverUrl(fallbackUrl);
    img.decoding = "async";
    img.src = safePrimary || safeFallback || "";
    img.addEventListener("error", () => {
      if (!img.dataset.retriedProxy && primaryUrl && !img.src.includes("/api/proxy-image")) {
        img.dataset.retriedProxy = "1";
        img.src = `/api/proxy-image?url=${encodeURIComponent(primaryUrl)}`;
        return;
      }
      if (!img.dataset.triedFallback && safeFallback && img.src !== safeFallback) {
        img.dataset.triedFallback = "1";
        img.src = safeFallback;
        return;
      }
      img.style.display = "none";
    });
  }

  async function toggleAnimeInLibrary(lead) {
    const title = lead.animeTitle || lead.title;
    state.config = await api("/api/library/toggle", {
      method: "POST",
      body: JSON.stringify({
        animeTitle: title,
        coverImageUrl: lead.coverImageUrl,
        bannerImageUrl: lead.bannerImageUrl,
        accentColor: lead.accentColor,
        averageScore: lead.averageScore,
        year: lead.year,
        genres: lead.genres || [],
        synopsis: lead.synopsis
      })
    });
    return isAnimeInLibrary(title);
  }

  function resolveHeroBannersForMap(heroImgByTitle) {
    const pendingHdTitles = [];
    for (const [title, entry] of heroImgByTitle.entries()) {
      if (!entry.lead.bannerImageUrl || !entry.lead.bannerImageUrl.startsWith("/api/proxy-image?url=")) {
        pendingHdTitles.push(title);
      }
    }
    if (pendingHdTitles.length === 0) return;

    api("/api/anime/hero-banners", {
      method: "POST",
      body: JSON.stringify({ titles: pendingHdTitles })
    }).then((res) => {
      const banners = res?.banners || {};
      for (const [title, entry] of heroImgByTitle.entries()) {
        const hdUrl = banners[title];
        if (hdUrl) {
          entry.lead.bannerImageUrl = hdUrl;
          entry.img.style.display = "";
          entry.img.style.opacity = "1";
          entry.img.src = hdUrl;
        } else if (!entry.img.src && entry.fallback) {
          entry.img.style.opacity = "1";
          setImgWithFallback(entry.img, entry.fallback, entry.fallback);
        }
      }
    }).catch(() => {
      for (const entry of heroImgByTitle.values()) {
        if (!entry.img.src && entry.fallback) {
          entry.img.style.opacity = "1";
          setImgWithFallback(entry.img, entry.fallback, entry.fallback);
        }
      }
    });
  }

  function renderMobileHeroCarousel(groups) {
    const container = document.getElementById("mobileHeroCarousel");
    if (!container) return;

    if (mobileHeroTimer) {
      clearInterval(mobileHeroTimer);
      mobileHeroTimer = null;
    }

    if (!groups || groups.length === 0) {
      container.classList.add("hidden");
      container.innerHTML = "";
      return;
    }

    mobileHeroSlidesData = groups;
    if (mobileHeroIndex >= groups.length) mobileHeroIndex = 0;

    container.classList.remove("hidden");
    container.innerHTML = "";

    const slides = [];
    const bars = [];

    const goToSlide = (idx) => {
      mobileHeroIndex = ((idx % groups.length) + groups.length) % groups.length;
      slides.forEach((s, i) => s.classList.toggle("active", i === mobileHeroIndex));
      bars.forEach((b, i) => {
        b.classList.remove("active");
        if (i === mobileHeroIndex) {
          void b.offsetWidth;
          b.classList.add("active");
        }
      });
    };

    const restartAutoAdvance = () => {
      if (mobileHeroTimer) clearInterval(mobileHeroTimer);
      if (groups.length > 1) {
        mobileHeroTimer = setInterval(() => goToSlide(mobileHeroIndex + 1), 6000);
      }
    };

    groups.forEach(({ lead, firstEp }, idx) => {
      const slide = document.createElement("div");
      slide.className = "mobile-hero-slide" + (idx === mobileHeroIndex ? " active" : "");

      const bgImg = document.createElement("img");
      bgImg.className = "mobile-hero-bg";
      const animeName = lead.animeTitle || lead.title || "Anime";
      bgImg.alt = animeName;
      const fallbackCover = findCoverForTitle(animeName) || lead.bannerImageUrl || "";
      const preferredPoster = resolveSafeCoverUrl(lead.coverImageUrl) || lead.coverImageUrl || fallbackCover;
      bgImg.addEventListener("load", () => {
        if (bgImg.naturalWidth > 0 && bgImg.naturalHeight > 0) {
          const ratio = bgImg.naturalWidth / bgImg.naturalHeight;
          bgImg.classList.toggle("is-landscape", ratio > 1.3);
        }
      });
      setImgWithFallback(bgImg, preferredPoster, fallbackCover);

      const scrim = document.createElement("div");
      scrim.className = "mobile-hero-scrim";

      const content = document.createElement("div");
      content.className = "mobile-hero-content";

      const titleEl = document.createElement("h1");
      titleEl.className = `mobile-hero-title ${fontClassForTitle(lead.animeTitle || lead.title)}`;
      titleEl.textContent = lead.animeTitle || lead.title;
      titleEl.addEventListener("click", () => openAllEpisodesForAnime(lead));

      const metaEl = document.createElement("div");
      metaEl.className = "mobile-hero-meta";
      const badgeEl = document.createElement("span");
      badgeEl.className = "mobile-hero-age-badge";
      badgeEl.innerHTML = lead.averageScore ? `${hi("star")} ${lead.averageScore}%` : "HD";
      metaEl.appendChild(badgeEl);

      const genresText = Array.isArray(lead.genres) && lead.genres.length > 0
        ? lead.genres.slice(0, 3).join(", ")
        : (lead.releaseGroup || "Anime");
      const epLabel = lead.episodeTag || (firstEp && firstEp.episodeTag) || "Serie";
      const metaText = document.createElement("span");
      metaText.textContent = `• Sub | ${epLabel} • ${genresText}`;
      metaEl.appendChild(metaText);

      const descEl = document.createElement("p");
      descEl.className = "mobile-hero-desc";
      descEl.textContent = (lead.synopsis || "").replace(/<[^>]+>/g, "").trim()
        || `Disfruta de ${lead.animeTitle || lead.title} en streaming instantáneo y alta calidad en AnimeW.`;
      descEl.addEventListener("click", () => openAllEpisodesForAnime(lead));

      const actionsEl = document.createElement("div");
      actionsEl.className = "mobile-hero-actions";

      const playBtn = document.createElement("button");
      playBtn.type = "button";
      playBtn.className = "mobile-hero-play-btn";
      const targetEp = firstEp || lead;
      const playLabel = targetEp.episodeTag ? `Comenzar a ver ${targetEp.episodeTag}` : "Comenzar a ver";
      playBtn.innerHTML = `<svg viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4" stroke="currentColor" stroke-width="2.1" stroke-linejoin="round" fill="none"/></svg><span>${playLabel}</span>`;
      playBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        startStreamingItem(targetEp);
      });

      const bmBtn = document.createElement("button");
      bmBtn.type = "button";
      const syncBm = (saved) => {
        bmBtn.className = "mobile-hero-bookmark-btn" + (saved ? " saved" : "");
        bmBtn.setAttribute("aria-label", saved ? "Quitar de Mis listas" : "Añadir a Mis listas");
        bmBtn.innerHTML = saved
          ? `<svg viewBox="0 0 24 24"><path d="M6 3.8A1.8 1.8 0 0 1 7.8 2h8.4A1.8 1.8 0 0 1 18 3.8V21l-6-3.8L6 21V3.8z" fill="currentColor" stroke="none"/></svg>`
          : `<svg viewBox="0 0 24 24"><path d="M6 3.8A1.8 1.8 0 0 1 7.8 2h8.4A1.8 1.8 0 0 1 18 3.8V21l-6-3.8L6 21V3.8z" fill="none" stroke="currentColor" stroke-width="2" stroke-linejoin="round"/></svg>`;
      };
      syncBm(isAnimeInLibrary(lead.animeTitle || lead.title));
      bmBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        try {
          const saved = await toggleAnimeInLibrary(lead);
          syncBm(saved);
          renderMobileHomeRows(mobileHeroSlidesData._allGroupsRef || groups);
        } catch (err) {
          showAlert("Error actualizando lista: " + err.message);
        }
      });

      actionsEl.append(playBtn, bmBtn);
      content.append(titleEl, metaEl, descEl, actionsEl);
      slide.append(bgImg, scrim, content);
      container.appendChild(slide);
      slides.push(slide);
    });

    if (groups.length > 1) {
      const indicators = document.createElement("div");
      indicators.className = "mobile-hero-indicators";
      groups.forEach((_, idx) => {
        const bar = document.createElement("button");
        bar.type = "button";
        bar.className = "mobile-hero-bar" + (idx === mobileHeroIndex ? " active" : "");
        bar.setAttribute("aria-label", `Slide ${idx + 1}`);
        bar.innerHTML = `<span class="mobile-hero-bar-fill"></span>`;
        bar.addEventListener("click", (e) => {
          e.stopPropagation();
          goToSlide(idx);
          restartAutoAdvance();
        });
        indicators.appendChild(bar);
        bars.push(bar);
      });
      container.appendChild(indicators);

      let touchStartX = 0;
      container.addEventListener("touchstart", (e) => {
        touchStartX = e.changedTouches[0]?.clientX || 0;
      }, { passive: true });
      container.addEventListener("touchend", (e) => {
        const dx = (e.changedTouches[0]?.clientX || 0) - touchStartX;
        if (Math.abs(dx) > 40) {
          goToSlide(dx < 0 ? mobileHeroIndex + 1 : mobileHeroIndex - 1);
          restartAutoAdvance();
        }
      }, { passive: true });

      restartAutoAdvance();
    }
  }

  function createMobileCrCard(group) {
    const { lead, firstEp, count } = group;
    const seriesTitle = lead.animeTitle || lead.title;
    const card = document.createElement("div");
    card.className = "mobile-cr-card";

    const posterWrap = document.createElement("div");
    posterWrap.className = "mobile-cr-poster-wrap";
    posterWrap.style.background = gradientForTitle(seriesTitle);

    const coverSrc = resolveSafeCoverUrl(lead.coverImageUrl || lead.bannerImageUrl) || findCoverForTitle(seriesTitle);
    if (coverSrc || lead.coverImageUrl) {
      const img = document.createElement("img");
      img.alt = seriesTitle;
      setImgWithFallback(img, lead.coverImageUrl || lead.bannerImageUrl || coverSrc, coverSrc);
      posterWrap.appendChild(img);
    }

    if (isAnimeInLibrary(seriesTitle)) {
      const ribbon = document.createElement("div");
      ribbon.className = "mobile-cr-saved-ribbon";
      ribbon.title = "En Mis listas";
      posterWrap.appendChild(ribbon);
    }

    if (lead.episodeTag || count > 1) {
      const epBadge = document.createElement("span");
      epBadge.className = "mobile-cr-ep-badge";
      epBadge.textContent = lead.episodeTag
        ? (count > 1 ? `${lead.episodeTag} · ${count}` : lead.episodeTag)
        : `${count} eps`;
      posterWrap.appendChild(epBadge);
    }

    const body = document.createElement("div");
    body.className = "mobile-cr-card-body";

    const textCol = document.createElement("div");
    textCol.className = "mobile-cr-card-text";

    const titleEl = document.createElement("div");
    titleEl.className = "mobile-cr-card-title";
    titleEl.textContent = seriesTitle;

    const subEl = document.createElement("div");
    subEl.className = "mobile-cr-card-sub";
    const subParts = [];
    if (lead.episodeTag) subParts.push(lead.episodeTag);
    if (lead.releaseGroup) subParts.push(lead.releaseGroup);
    else if (lead.publishedDisplay) subParts.push(lead.publishedDisplay);
    subEl.textContent = subParts.join(" · ") || "Sub | HD";

    textCol.append(titleEl, subEl);

    const dotsBtn = document.createElement("button");
    dotsBtn.type = "button";
    dotsBtn.className = "mobile-cr-dots-btn";
    dotsBtn.setAttribute("aria-label", "Opciones de anime");
    dotsBtn.innerHTML = `<svg width="16" height="16" viewBox="0 0 24 24" fill="currentColor"><circle cx="12" cy="5" r="2"/><circle cx="12" cy="12" r="2"/><circle cx="12" cy="19" r="2"/></svg>`;
    dotsBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      openMobileCardMenu(lead, firstEp || lead);
    });

    body.append(textCol, dotsBtn);
    card.append(posterWrap, body);
    card.addEventListener("click", () => openAllEpisodesForAnime(lead));
    return card;
  }

  function renderMobileHomeRows(allGroups) {
    const container = document.getElementById("mobileHomeRows");
    if (!container) return;

    mobileHeroSlidesData._allGroupsRef = allGroups;
    container.classList.remove("hidden");
    container.innerHTML = "";

    const rows = [];
    if (allGroups.length > 0) {
      rows.push({
        title: "Nuestras recomendaciones",
        items: allGroups.slice(0, 12)
      });
    }
    if (allGroups.length > 6) {
      rows.push({
        title: state.activeNav === "nsfw" ? "Subidas recientes +18" : "¡Subidas recientes!",
        items: allGroups.slice(6, 20)
      });
    }
    if (allGroups.length > 20) {
      rows.push({
        title: "Más para explorar",
        items: allGroups.slice(20, 38)
      });
    }

    for (const row of rows) {
      if (!row.items.length) continue;
      const block = document.createElement("div");
      block.className = "mobile-row-block";

      const header = document.createElement("div");
      header.className = "mobile-row-header";
      const h3 = document.createElement("h3");
      h3.className = "mobile-row-title";
      h3.textContent = row.title;
      header.appendChild(h3);

      const scroll = document.createElement("div");
      scroll.className = "mobile-row-scroll";
      for (const grp of row.items) {
        scroll.appendChild(createMobileCrCard(grp));
      }

      block.append(header, scroll);
      container.appendChild(block);
    }

    if (allGroups.length > 38) {
      const moreBlock = document.createElement("div");
      moreBlock.className = "mobile-row-block";

      const header = document.createElement("div");
      header.className = "mobile-row-header";
      const h3 = document.createElement("h3");
      h3.className = "mobile-row-title";
      h3.textContent = `Más en el catálogo (${allGroups.length - 38})`;
      header.appendChild(h3);

      const grid = document.createElement("div");
      grid.className = "mobile-more-grid";
      for (const grp of allGroups.slice(38)) {
        grid.appendChild(createMobileCrCard(grp));
      }

      moreBlock.append(header, grid);
      container.appendChild(moreBlock);
    }
  }

  let activeMobileMenuTarget = null;

  function openMobileCardMenu(lead, firstEp) {
    const sheet = document.getElementById("mobileCardMenuSheet");
    if (!sheet) return;
    activeMobileMenuTarget = { lead, firstEp };

    const titleEl = document.getElementById("mobileCardMenuTitle");
    const subEl = document.getElementById("mobileCardMenuSub");
    const posterEl = document.getElementById("mobileCardMenuPoster");
    const libTextEl = document.getElementById("mobileMenuLibraryText");

    const title = lead.animeTitle || lead.title;
    if (titleEl) titleEl.textContent = title;
    if (subEl) subEl.textContent = lead.episodeTag ? `${lead.episodeTag} · ${lead.releaseGroup || ""}` : (lead.releaseGroup || "Anime");
    if (posterEl) {
      const coverSrc = resolveSafeCoverUrl(lead.coverImageUrl || lead.bannerImageUrl) || findCoverForTitle(title);
      posterEl.src = coverSrc || "";
    }
    if (libTextEl) {
      libTextEl.textContent = isAnimeInLibrary(title) ? "Quitar de Mis listas" : "Añadir a Mis listas";
    }
    sheet.classList.remove("hidden");
  }

  // =========================================================
  // INTERFAZ DESKTOP / PC ESTILO CRUNCHYROLL WIDESCREEN
  // =========================================================
  let desktopHeroIndex = 0;
  let desktopHeroTimer = null;

  function renderDesktopHeroCarousel(groups) {
    const container = document.getElementById("desktopHeroCarousel");
    if (!container) return;

    if (desktopHeroTimer) {
      clearInterval(desktopHeroTimer);
      desktopHeroTimer = null;
    }

    if (!groups || groups.length === 0) {
      container.classList.add("hidden");
      container.innerHTML = "";
      return;
    }

    if (desktopHeroIndex >= groups.length) desktopHeroIndex = 0;
    container.classList.remove("hidden");
    container.innerHTML = "";

    const slides = [];
    const bars = [];
    const heroImgByTitle = new Map();

    const goToSlide = (idx) => {
      desktopHeroIndex = ((idx % groups.length) + groups.length) % groups.length;
      slides.forEach((s, i) => s.classList.toggle("active", i === desktopHeroIndex));
      bars.forEach((b, i) => {
        b.classList.remove("active");
        if (i === desktopHeroIndex) {
          void b.offsetWidth;
          b.classList.add("active");
        }
      });
    };

    const restartAutoAdvance = () => {
      if (desktopHeroTimer) clearInterval(desktopHeroTimer);
      if (groups.length > 1) {
        desktopHeroTimer = setInterval(() => goToSlide(desktopHeroIndex + 1), 6000);
      }
    };

    groups.forEach(({ lead, firstEp }, idx) => {
      const slide = document.createElement("div");
      slide.className = "desktop-hero-slide" + (idx === desktopHeroIndex ? " active" : "");

      const mediaWrap = document.createElement("div");
      mediaWrap.className = "desktop-hero-media-wrap";

      const bgImg = document.createElement("img");
      bgImg.className = "desktop-hero-bg";
      const animeName = lead.animeTitle || lead.title || "Anime";
      bgImg.alt = animeName;
      const rawBanner = lead.bannerImageUrl || lead.coverImageUrl || findCoverForTitle(animeName) || "";
      const isTinyThumb = /\/thumbnails\//i.test(rawBanner);
      if (!isTinyThumb) {
        setImgWithFallback(bgImg, rawBanner, lead.coverImageUrl || findCoverForTitle(animeName));
      } else {
        bgImg.style.opacity = "0";
      }
      mediaWrap.appendChild(bgImg);
      heroImgByTitle.set(animeName, { img: bgImg, lead, fallback: rawBanner });

      const scrim = document.createElement("div");
      scrim.className = "desktop-hero-scrim";

      const content = document.createElement("div");
      content.className = "desktop-hero-content";

      const titleEl = document.createElement("h1");
      titleEl.className = `desktop-hero-title ${fontClassForTitle(lead.animeTitle || lead.title)}`;
      titleEl.textContent = lead.animeTitle || lead.title;
      titleEl.addEventListener("click", () => openAllEpisodesForAnime(lead));

      const metaEl = document.createElement("div");
      metaEl.className = "desktop-hero-meta";
      const badgeEl = document.createElement("span");
      badgeEl.className = "desktop-hero-badge";
      badgeEl.innerHTML = lead.averageScore ? `${hi("star")} ${lead.averageScore}%` : "HD";
      metaEl.appendChild(badgeEl);

      const genresText = Array.isArray(lead.genres) && lead.genres.length > 0
        ? lead.genres.slice(0, 3).join(", ")
        : (lead.releaseGroup || "Anime");
      const epLabel = lead.episodeTag || (firstEp && firstEp.episodeTag) || "Serie";
      const metaText = document.createElement("span");
      metaText.textContent = `• Sub | ${epLabel} • ${genresText}`;
      metaEl.appendChild(metaText);

      const descEl = document.createElement("p");
      descEl.className = "desktop-hero-desc";
      descEl.textContent = (lead.synopsis || "").replace(/<[^>]+>/g, "").trim()
        || `Disfruta de ${lead.animeTitle || lead.title} en streaming instantáneo y alta calidad en AnimeW.`;
      descEl.addEventListener("click", () => openAllEpisodesForAnime(lead));

      const actionsEl = document.createElement("div");
      actionsEl.className = "desktop-hero-actions";

      const playBtn = document.createElement("button");
      playBtn.type = "button";
      playBtn.className = "desktop-hero-play-btn";
      const targetEp = firstEp || lead;
      const playLabel = targetEp.episodeTag ? `Comenzar a ver ${targetEp.episodeTag}` : "Comenzar a ver";
      playBtn.innerHTML = `<svg viewBox="0 0 24 24"><polygon points="6 4 20 12 6 20 6 4" stroke="currentColor" stroke-width="2.1" stroke-linejoin="round" fill="none"/></svg><span>${playLabel}</span>`;
      playBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        startStreamingItem(targetEp);
      });

      const bmBtn = document.createElement("button");
      bmBtn.type = "button";
      const syncBm = (saved) => {
        bmBtn.className = "desktop-hero-bookmark-btn" + (saved ? " saved" : "");
        bmBtn.title = saved ? "Quitar de Mi Biblioteca" : "Añadir a Mi Biblioteca";
        bmBtn.innerHTML = saved
          ? `<svg viewBox="0 0 24 24"><path d="M6 3.8A1.8 1.8 0 0 1 7.8 2h8.4A1.8 1.8 0 0 1 18 3.8V21l-6-3.8L6 21V3.8z" fill="currentColor" stroke="none"/></svg>`
          : `<svg viewBox="0 0 24 24"><path d="M6 3.8A1.8 1.8 0 0 1 7.8 2h8.4A1.8 1.8 0 0 1 18 3.8V21l-6-3.8L6 21V3.8z" fill="none" stroke="currentColor" stroke-width="2" stroke-linejoin="round"/></svg>`;
      };
      syncBm(isAnimeInLibrary(lead.animeTitle || lead.title));
      bmBtn.addEventListener("click", async (e) => {
        e.stopPropagation();
        try {
          const saved = await toggleAnimeInLibrary(lead);
          syncBm(saved);
          renderCatalogView();
        } catch (err) {
          showAlert("Error actualizando biblioteca: " + err.message);
        }
      });

      actionsEl.append(playBtn, bmBtn);
      content.append(titleEl, metaEl, descEl, actionsEl);
      slide.append(mediaWrap, scrim, content);
      container.appendChild(slide);
      slides.push(slide);
    });

    if (groups.length > 1) {
      const prevBtn = document.createElement("button");
      prevBtn.type = "button";
      prevBtn.className = "desktop-hero-arrow prev";
      prevBtn.setAttribute("aria-label", "Anterior");
      prevBtn.innerHTML = `<svg class="hi-icon hi-icon-md" viewBox="0 0 24 24" aria-hidden="true"><path d="M15 18C15 18 9.00001 13.5811 9 12C8.99999 10.4188 15 6 15 6"/></svg>`;
      prevBtn.addEventListener("click", () => {
        goToSlide(desktopHeroIndex - 1);
        restartAutoAdvance();
      });

      const nextBtn = document.createElement("button");
      nextBtn.type = "button";
      nextBtn.className = "desktop-hero-arrow next";
      nextBtn.setAttribute("aria-label", "Siguiente");
      nextBtn.innerHTML = `<svg class="hi-icon hi-icon-md" viewBox="0 0 24 24" aria-hidden="true"><path d="M9.00005 18C9.00005 18 15 13.5811 15 12C15 10.4188 9 6 9 6"/></svg>`;
      nextBtn.addEventListener("click", () => {
        goToSlide(desktopHeroIndex + 1);
        restartAutoAdvance();
      });

      container.append(prevBtn, nextBtn);

      const indicators = document.createElement("div");
      indicators.className = "desktop-hero-indicators";
      groups.forEach((_, idx) => {
        const bar = document.createElement("button");
        bar.type = "button";
        bar.className = "desktop-hero-bar" + (idx === desktopHeroIndex ? " active" : "");
        bar.setAttribute("aria-label", `Slide ${idx + 1}`);
        bar.innerHTML = `<span class="desktop-hero-bar-fill"></span>`;
        bar.addEventListener("click", () => {
          goToSlide(idx);
          restartAutoAdvance();
        });
        indicators.appendChild(bar);
        bars.push(bar);
      });
      container.appendChild(indicators);
      restartAutoAdvance();
    }

    resolveHeroBannersForMap(heroImgByTitle);
  }

  function createDesktopCrCard(group) {
    const { lead, firstEp, count } = group;
    const seriesTitle = lead.animeTitle || lead.title;
    const card = document.createElement("div");
    card.className = "desktop-cr-card";

    const posterWrap = document.createElement("div");
    posterWrap.className = "desktop-cr-poster-wrap";
    posterWrap.style.background = gradientForTitle(seriesTitle);

    const coverSrc = resolveSafeCoverUrl(lead.coverImageUrl || lead.bannerImageUrl) || findCoverForTitle(seriesTitle);
    if (coverSrc || lead.coverImageUrl) {
      const img = document.createElement("img");
      img.alt = seriesTitle;
      setImgWithFallback(img, lead.coverImageUrl || lead.bannerImageUrl || coverSrc, coverSrc);
      posterWrap.appendChild(img);
    }

    if (isAnimeInLibrary(seriesTitle)) {
      const ribbon = document.createElement("div");
      ribbon.className = "mobile-cr-saved-ribbon";
      ribbon.style.display = "block";
      ribbon.title = "En Mi Biblioteca";
      posterWrap.appendChild(ribbon);
    }

    if (lead.episodeTag || count > 1) {
      const epBadge = document.createElement("span");
      epBadge.className = "mobile-cr-ep-badge";
      epBadge.style.display = "inline-block";
      epBadge.textContent = lead.episodeTag
        ? (count > 1 ? `${lead.episodeTag} · ${count} eps` : lead.episodeTag)
        : `${count} eps`;
      posterWrap.appendChild(epBadge);
    }

    const titleEl = document.createElement("div");
    titleEl.className = "desktop-cr-card-title";
    titleEl.textContent = seriesTitle;

    const subEl = document.createElement("div");
    subEl.className = "desktop-cr-card-sub";
    const subParts = [];
    if (lead.episodeTag) subParts.push(lead.episodeTag);
    if (lead.releaseGroup) subParts.push(lead.releaseGroup);
    else if (lead.publishedDisplay) subParts.push(lead.publishedDisplay);
    subEl.textContent = subParts.join(" · ") || "Sub | HD";

    const posterActions = document.createElement("div");
    posterActions.className = "card-actions";

    const quickPlayBtn = document.createElement("button");
    quickPlayBtn.type = "button";
    quickPlayBtn.className = "btn btn-cr-play-circle";
    quickPlayBtn.title = "Reproducir ahora";
    quickPlayBtn.innerHTML = `<svg viewBox="0 0 24 24"><path d="M7.5 5.2C7.5 4.2 8.6 3.6 9.5 4.2l10.2 6.8c.8.5.8 1.5 0 2L9.5 19.8c-.9.6-2 0-2-1V5.2z" fill="currentColor"/></svg>`;
    quickPlayBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      startStreamingItem(firstEp || lead);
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

    const quickDlBtn = createQuickDownloadButton(lead);

    const libBtn = createQuickLibraryButton({
      animeTitle: seriesTitle,
      coverImageUrl: lead.coverImageUrl,
      bannerImageUrl: lead.bannerImageUrl,
      accentColor: lead.accentColor,
      averageScore: lead.averageScore,
      year: lead.year,
      genres: lead.genres || [],
      synopsis: lead.synopsis
    });

    posterActions.append(quickPlayBtn, quickInfoBtn, quickDlBtn, libBtn);
    card.append(posterWrap, titleEl, subEl, posterActions);
    card.addEventListener("click", () => openAllEpisodesForAnime(lead));
    return card;
  }

  function renderDesktopHomeRows(allGroups) {
    const container = document.getElementById("desktopHomeRows");
    if (!container) return;

    container.classList.remove("hidden");
    container.innerHTML = "";

    const rows = [
      { title: "Nuestras recomendaciones", items: allGroups.slice(0, 14) },
      { title: state.activeNav === "nsfw" ? "Subidas recientes +18" : "¡Subidas recientes!", items: allGroups.slice(8, 24) }
    ];

    for (const row of rows) {
      if (!row.items.length) continue;
      const block = document.createElement("div");
      block.className = "desktop-row-block";

      const header = document.createElement("div");
      header.className = "desktop-row-header";
      const h3 = document.createElement("h3");
      h3.className = "desktop-row-title";
      h3.textContent = row.title;

      const nav = document.createElement("div");
      nav.className = "desktop-row-nav";
      const prev = document.createElement("button");
      prev.type = "button";
      prev.className = "desktop-row-nav-btn";
      prev.innerHTML = `<svg class="hi-icon hi-icon-sm" viewBox="0 0 24 24" aria-hidden="true"><path d="M15 18C15 18 9.00001 13.5811 9 12C8.99999 10.4188 15 6 15 6"/></svg>`;
      const next = document.createElement("button");
      next.type = "button";
      next.className = "desktop-row-nav-btn";
      next.innerHTML = `<svg class="hi-icon hi-icon-sm" viewBox="0 0 24 24" aria-hidden="true"><path d="M9.00005 18C9.00005 18 15 13.5811 15 12C15 10.4188 9 6 9 6"/></svg>`;
      nav.append(prev, next);

      header.append(h3, nav);

      const scroll = document.createElement("div");
      scroll.className = "desktop-row-scroll";
      for (const grp of row.items) {
        scroll.appendChild(createDesktopCrCard(grp));
      }

      prev.addEventListener("click", () => scroll.scrollBy({ left: -560, behavior: "smooth" }));
      next.addEventListener("click", () => scroll.scrollBy({ left: 560, behavior: "smooth" }));

      block.append(header, scroll);
      container.appendChild(block);
    }
  }

  function initMobileNavigation() {
    const bottomNav = document.getElementById("mobileBottomNav");
    const accountSheet = document.getElementById("mobileAccountSheet");
    const closeAccountBtn = document.getElementById("closeMobileAccountSheetBtn");
    const cardMenuSheet = document.getElementById("mobileCardMenuSheet");
    const closeCardMenuBtn = document.getElementById("closeMobileCardMenuBtn");
    const mobileCastBtn = document.getElementById("mobileCastBtn");

    if (bottomNav) {
      for (const btn of bottomNav.querySelectorAll(".mobile-nav-btn")) {
        btn.addEventListener("click", () => {
          const target = btn.dataset.mobileNav;
          if (target === "account") {
            if (accountSheet) accountSheet.classList.remove("hidden");
            return;
          }
          if (accountSheet) accountSheet.classList.add("hidden");
          switchNavigation(target);
          window.scrollTo({ top: 0, behavior: "instant" });
        });
      }
    }

    if (accountSheet) {
      closeAccountBtn?.addEventListener("click", () => accountSheet.classList.add("hidden"));
      accountSheet.addEventListener("click", (e) => {
        if (e.target === accountSheet) accountSheet.classList.add("hidden");
      });

      for (const item of accountSheet.querySelectorAll("[data-account-action]")) {
        item.addEventListener("click", () => {
          const action = item.dataset.accountAction;
          accountSheet.classList.add("hidden");
          if (action === "settings") {
            el.openSettingsBtn?.click();
          } else if (action === "remote") {
            if (window.AnimeWAndroid && typeof window.AnimeWAndroid.openPcRemote === "function") {
              window.AnimeWAndroid.openPcRemote();
            } else {
              document.getElementById("openRemoteModalBtn")?.click();
            }
          } else {
            switchNavigation(action);
            window.scrollTo({ top: 0, behavior: "instant" });
          }
        });
      }
    }

    if (mobileCastBtn) {
      mobileCastBtn.addEventListener("click", () => {
        if (window.AnimeWAndroid && typeof window.AnimeWAndroid.openPcRemote === "function") {
          window.AnimeWAndroid.openPcRemote();
        } else {
          const remoteBtn = document.getElementById("openRemoteModalBtn");
          if (remoteBtn && !remoteBtn.classList.contains("hidden")) {
            remoteBtn.click();
          } else {
            el.openSettingsBtn?.click();
          }
        }
      });
    }

    if (cardMenuSheet) {
      const closeMenu = () => cardMenuSheet.classList.add("hidden");
      closeCardMenuBtn?.addEventListener("click", closeMenu);
      cardMenuSheet.addEventListener("click", (e) => {
        if (e.target === cardMenuSheet) closeMenu();
      });

      document.getElementById("mobileMenuPlayBtn")?.addEventListener("click", () => {
        if (!activeMobileMenuTarget) return;
        const { lead, firstEp } = activeMobileMenuTarget;
        closeMenu();
        startStreamingItem(firstEp || lead);
      });

      document.getElementById("mobileMenuDetailsBtn")?.addEventListener("click", () => {
        if (!activeMobileMenuTarget) return;
        const { lead } = activeMobileMenuTarget;
        closeMenu();
        openAllEpisodesForAnime(lead);
      });

      document.getElementById("mobileMenuLibraryBtn")?.addEventListener("click", async () => {
        if (!activeMobileMenuTarget) return;
        const { lead } = activeMobileMenuTarget;
        closeMenu();
        try {
          await toggleAnimeInLibrary(lead);
          renderCatalogView();
        } catch (err) {
          showAlert("No se pudo actualizar Mis listas: " + err.message);
        }
      });

      document.getElementById("mobileMenuDownloadBtn")?.addEventListener("click", async () => {
        if (!activeMobileMenuTarget) return;
        const { lead } = activeMobileMenuTarget;
        closeMenu();
        await enqueueDownloadItem(lead);
      });
    }

    const awMenuBtn = document.getElementById("railAwMenuBtn");
    const awPopover = document.getElementById("railAwPopover");
    const railEl = document.querySelector(".stremio-rail");

    const setAwMenuOpen = (open) => {
      if (!awPopover) return;
      awPopover.classList.toggle("is-open", open);
      if (railEl) railEl.classList.toggle("aw-menu-open", open);
    };

    if (awMenuBtn && awPopover) {
      for (const rb of document.querySelectorAll(".stremio-rail .rail-btn")) {
        if (rb.id === "railAwMenuBtn") continue;
        rb.addEventListener("click", () => {
          rb.classList.remove("rail-tap-anim");
          void rb.offsetWidth;
          rb.classList.add("rail-tap-anim");
          setTimeout(() => rb.classList.remove("rail-tap-anim"), 520);
        });
      }

      awMenuBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        setAwMenuOpen(!awPopover.classList.contains("is-open"));
      });

      document.addEventListener("click", (e) => {
        if (awPopover.classList.contains("is-open") &&
            !awPopover.contains(e.target) &&
            !awMenuBtn.contains(e.target)) {
          setAwMenuOpen(false);
        }
      });

      document.getElementById("awPopSettingsBtn")?.addEventListener("click", () => {
        setAwMenuOpen(false);
        el.openSettingsBtn?.click();
      });
      document.getElementById("awPopDownloadsBtn")?.addEventListener("click", () => {
        setAwMenuOpen(false);
        switchNavigation("downloads");
        window.scrollTo({ top: 0, behavior: "instant" });
      });
      document.getElementById("awPopNsfwBtn")?.addEventListener("click", () => {
        setAwMenuOpen(false);
        switchNavigation("nsfw");
        window.scrollTo({ top: 0, behavior: "instant" });
      });
      document.getElementById("awPopRemoteBtn")?.addEventListener("click", () => {
        setAwMenuOpen(false);
        document.getElementById("openRemoteModalBtn")?.click();
      });
    }

    const syncDesktopScrollFade = () => {
      if (!el.topbar) return;
      if (isMobileUi()) {
        el.topbar.classList.remove("desktop-scrolled-fade");
        return;
      }
      const isHome = state.activeNav === "board" || state.activeNav === "nsfw";
      const searchOpen = el.topbar.classList.contains("search-open");
      const shouldFade = isHome && !searchOpen && window.scrollY > 90;
      el.topbar.classList.toggle("desktop-scrolled-fade", shouldFade);
    };

    window.addEventListener("scroll", () => {
      if (isMobileUi()) syncMobileChrome(state.activeNav);
      else syncDesktopScrollFade();
    }, { passive: true });

    if (window.matchMedia) {
      const mq = window.matchMedia("(max-width: 900px)");
      mq.addEventListener("change", () => {
        if (state.activeNav === "board" || state.activeNav === "nsfw") {
          renderCatalogView();
        }
        syncMobileChrome(state.activeNav);
    syncChronologicalSection(!isSearching && !state.activeGenre && state.activeNav === "board");
        syncDesktopScrollFade();
      });
    }
  }

  (async function init() {
    try {
      initMobileNavigation();
      state.config = await api("/api/config");
      await refreshDownloads();
      void setupRemoteControlUi();
      updateSearchVisualState(false);
      if (el.welcomeModal && !state.config.hasSeenWelcome) {
        el.welcomeModal.classList.remove("hidden");
      }
      await fetchAndRenderCatalog();
      ensureGlobalDownloadTracker();
    } catch (err) {
      showAlert("Error conectando con el motor local: " + err.message);
    }
  })();

  const chronoState = {
    page: 0,
    hasNextPage: true,
    loading: false,
    loadedCount: 0,
    total: 0,
    observer: null
  };

  function syncChronologicalSection(visible) {
    const sec = document.getElementById("chronologicalSection");
    if (!sec) return;
    sec.classList.toggle("hidden", !visible);
    if (!visible) return;

    setupChronologicalObserver();
    if (chronoState.page === 0 && !chronoState.loading) {
      void loadChronologicalPage();
    }
  }

  function setupChronologicalObserver() {
    if (chronoState.observer) return;
    const sentinel = document.getElementById("chronoSentinel");
    const loadBtn = document.getElementById("chronoLoadMoreBtn");
    if (loadBtn) {
      loadBtn.addEventListener("click", () => {
        if (!chronoState.loading && chronoState.hasNextPage) {
          void loadChronologicalPage();
        }
      });
    }
    if (!sentinel || typeof IntersectionObserver === "undefined") return;

    chronoState.observer = new IntersectionObserver((entries) => {
      const sec = document.getElementById("chronologicalSection");
      if (!sec || sec.classList.contains("hidden")) return;
      if (entries.some((e) => e.isIntersecting) && chronoState.hasNextPage && !chronoState.loading) {
        void loadChronologicalPage();
      }
    }, { rootMargin: "320px 0px" });

    chronoState.observer.observe(sentinel);
  }

  async function loadChronologicalPage() {
    if (chronoState.loading || !chronoState.hasNextPage) return;
    const grid = document.getElementById("chronologicalGrid");
    const badge = document.getElementById("chronoCountBadge");
    const loadBtn = document.getElementById("chronoLoadMoreBtn");
    const loadingText = document.getElementById("chronoLoadingText");
    if (!grid) return;

    chronoState.loading = true;
    if (loadingText) loadingText.classList.remove("hidden");
    if (loadBtn) loadBtn.classList.add("hidden");

    try {
      const nextPage = chronoState.page + 1;
      const data = await api(`/api/catalog/chronological?page=${nextPage}&perPage=24`);
      const items = data.items || [];
      chronoState.page = nextPage;
      chronoState.hasNextPage = Boolean(data.hasNextPage) && items.length > 0;
      if (data.total > 0) chronoState.total = data.total;

      for (const item of items) {
        chronoState.loadedCount++;
        const rank = chronoState.loadedCount;

        const card = document.createElement("article");
        card.className = "chrono-card";

        const coverWrap = document.createElement("div");
        coverWrap.className = "chrono-card-cover";
        coverWrap.style.background = gradientForTitle(item.title);

        if (item.coverUrl) {
          const img = document.createElement("img");
          img.loading = "lazy";
          img.decoding = "async";
          img.src = resolveSafeCoverUrl(item.coverUrl);
          img.alt = item.title;
          img.addEventListener("error", () => img.remove());
          coverWrap.appendChild(img);
        }

        const rankPill = document.createElement("span");
        rankPill.className = rank <= 3 ? "chrono-rank-pill is-top" : "chrono-rank-pill";
        rankPill.textContent = `#${rank}`;
        coverWrap.appendChild(rankPill);

        if (item.year) {
          const yearPill = document.createElement("span");
          yearPill.className = "chrono-year-pill";
          yearPill.textContent = String(item.year);
          coverWrap.appendChild(yearPill);
        }

        if (item.averageScore) {
          const scorePill = document.createElement("span");
          scorePill.className = "chrono-score-pill";
          scorePill.innerHTML = `${hi("star")} ${item.averageScore}%`;
          coverWrap.appendChild(scorePill);
        }

        const body = document.createElement("div");
        body.className = "chrono-card-body";

        const titleEl = document.createElement("h3");
        titleEl.className = `chrono-card-title ${fontClassForTitle(item.title)}`;
        titleEl.textContent = item.title;

        const metaEl = document.createElement("div");
        metaEl.className = "chrono-card-meta";
        const metaParts = [`📅 ${item.startDateDisplay || item.year || "Sin fecha"}`];
        if (item.year) metaParts.push(`${item.year}`);
        if (item.episodes) metaParts.push(`${item.episodes} eps`);
        metaEl.textContent = metaParts.join(" · ");

        const descEl = document.createElement("p");
        descEl.className = "chrono-card-desc";
        descEl.textContent = item.shortDescription || "Sin descripción disponible.";

        body.append(titleEl, metaEl, descEl);
        card.append(coverWrap, body);

        card.addEventListener("click", () => {
          const existing = state.items.find(
            (x) => (x.animeTitle || "").trim().toLowerCase() === (item.title || "").trim().toLowerCase()
          );
          openAllEpisodesForAnime(existing || {
            animeTitle: item.title,
            title: item.title,
            webStreamPageUrl: item.webStreamPageUrl || null,
            coverImageUrl: item.coverUrl || null,
            year: item.year || null,
            averageScore: item.averageScore || null,
            genres: item.genres || [],
            synopsis: item.shortDescription || null
          });
        });

        grid.appendChild(card);
      }

      if (badge) {
        badge.textContent = chronoState.total > 0
          ? `${chronoState.loadedCount} de ${chronoState.total.toLocaleString("es-ES")} animes`
          : `${chronoState.loadedCount} animes`;
      }
      if (loadBtn) {
        loadBtn.classList.toggle("hidden", !chronoState.hasNextPage);
      }
    } catch (err) {
      if (badge && chronoState.loadedCount === 0) {
        badge.textContent = "Sin conexión al catálogo";
      }
      if (loadBtn && chronoState.hasNextPage) {
        loadBtn.classList.remove("hidden");
      }
    } finally {
      chronoState.loading = false;
      if (loadingText) loadingText.classList.add("hidden");
    }
  }
})();
