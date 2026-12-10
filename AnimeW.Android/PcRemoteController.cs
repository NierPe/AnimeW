using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Net.Wifi;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;

namespace AnimeW.Android;

public sealed class PcRemoteController : IDisposable
{
    private const int DiscoveryUdpPort = 48912;
    private const string DiscoveryMagic = "ANIMEW_DISCOVER_V1";
    private const string PrefsName = "animew_remote_prefs";
    private const string PrefHostKey = "last_host_port";
    private const string PrefPinKey = "last_pin";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    private sealed record DiscoveredPc(string Name, string Ip, int Port, string Version);

    private sealed record RemoteCatalogItem(
        string Title,
        string AnimeTitle,
        string? EpisodeTag,
        string? CoverImageUrl,
        string? BannerImageUrl,
        string AccentColor,
        string? TorrentUrl,
        string? MagnetUri,
        string? WebStreamPageUrl);

    private readonly Activity _activity;
    private readonly FrameLayout _rootLayout;
    private readonly float _density;

    private FrameLayout? _overlay;
    private TextView? _headerStatusBadge;

    // Vista de conexión
    private LinearLayout? _connectPanel;
    private Button? _discoverBtn;
    private LinearLayout? _discoveredList;
    private EditText? _hostInput;
    private EditText? _pinInput;
    private Button? _connectBtn;
    private TextView? _connectErrorText;

    // Tabs conectado (Mando / Buscar Anime)
    private LinearLayout? _connectedTabBar;
    private Button? _tabRemoteBtn;
    private Button? _tabSearchBtn;
    private bool _isSearchTabActive;

    // Vista de búsqueda en PC
    private LinearLayout? _searchPanel;
    private EditText? _searchInput;
    private Button? _searchGoBtn;
    private TextView? _searchStatusText;
    private LinearLayout? _searchResultsContainer;
    private bool _hasLoadedInitialCatalog;

    // Vista de mando conectado
    private ScrollView? _controlScroll;
    private ImageView? _posterImg;
    private TextView? _animeTitleText;
    private TextView? _episodeText;
    private SeekBar? _timelineSeek;
    private TextView? _timeCurrentText;
    private TextView? _timeTotalText;
    private ImageButton? _playPauseBtn;
    private ImageButton? _nextEpBtn;
    private ImageButton? _muteBtn;
    private SeekBar? _volumeSeek;
    private TextView? _volumePctText;
    private Button? _fullscreenBtn;
    private Button? _subBtn;
    private Button? _audioBtn;
    private Button? _speedBtn;
    private Button? _closePlayerBtn;

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _wsCts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private string _connectedHost = string.Empty;
    private int _connectedPort;
    private string _connectedPin = string.Empty;
    private string _connectedMachineName = "PC";
    private string? _lastPosterUrl;
    private long _durationMs;
    private bool _isDraggingTimeline;
    private bool _isDraggingVolume;
    private long _ignoreTimelineSyncUntilMs;
    private long _ignoreVolumeSyncUntilMs;
    private bool _isConnected;

    public bool IsOverlayVisible => _overlay?.Visibility == ViewStates.Visible;
    public bool IsConnected => _isConnected;

    public PcRemoteController(Activity activity, FrameLayout rootLayout)
    {
        _activity = activity;
        _rootLayout = rootLayout;
        _density = activity.Resources?.DisplayMetrics?.Density ?? 2.5f;
    }

    private int Dp(float value) => (int)Math.Round(value * _density);

    private GradientDrawable MakeRoundedBg(string hexColor, float radiusDp, string? strokeHex = null, float strokeDp = 1f)
    {
        var gd = new GradientDrawable();
        gd.SetShape(ShapeType.Rectangle);
        gd.SetCornerRadius(radiusDp * _density);
        gd.SetColor(Color.ParseColor(hexColor));
        if (!string.IsNullOrEmpty(strokeHex))
        {
            gd.SetStroke((int)Math.Max(1, Math.Round(strokeDp * _density)), Color.ParseColor(strokeHex));
        }
        return gd;
    }

    private void HapticTick(View? view = null)
    {
        try
        {
            view?.PerformHapticFeedback(FeedbackConstants.KeyboardTap);
        }
        catch
        {
        }
    }

    public void Show()
    {
        EnsureOverlayBuilt();
        if (_overlay is null) return;
        _overlay.Visibility = ViewStates.Visible;
        _overlay.BringToFront();
        UpdateConnectionUiState();

        if (!_isConnected && _discoveredList is not null && _discoveredList.ChildCount == 0)
        {
            _ = DiscoverPcsAsync();
        }
    }

    public void Hide()
    {
        if (_overlay is not null)
        {
            _overlay.Visibility = ViewStates.Gone;
        }
    }

    public bool HandleVolumeKey(Keycode keyCode)
    {
        if (!_isConnected || !IsOverlayVisible) return false;
        if (keyCode == Keycode.VolumeUp)
        {
            HapticTick(_overlay);
            _ = SendCommandAsync("volumeDelta", 5);
            return true;
        }
        if (keyCode == Keycode.VolumeDown)
        {
            HapticTick(_overlay);
            _ = SendCommandAsync("volumeDelta", -5);
            return true;
        }
        return false;
    }

    private void EnsureOverlayBuilt()
    {
        if (_overlay is not null) return;

        _overlay = new FrameLayout(_activity)
        {
            Clickable = true,
            Focusable = true,
            Visibility = ViewStates.Gone
        };
        _overlay.SetBackgroundColor(Color.ParseColor("#F50B0B0D"));

        var mainCol = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        mainCol.SetPadding(Dp(16), Dp(14), Dp(16), Dp(16));

        // Header
        var header = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(0, 0, 0, Dp(12));

        var titleText = new TextView(_activity)
        {
            Text = "Mando PC",
            TextSize = 20
        };
        titleText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        titleText.SetTextColor(Color.White);
        SetLeadingHiIcon(titleText, Resource.Drawable.hi_phone, 20, "#FFFFFF");
        header.AddView(titleText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        _headerStatusBadge = new TextView(_activity)
        {
            Text = "Desconectado",
            TextSize = 11.5f
        };
        _headerStatusBadge.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _headerStatusBadge.SetTextColor(Color.ParseColor("#9CA3AF"));
        _headerStatusBadge.SetPadding(Dp(10), Dp(4), Dp(10), Dp(4));
        _headerStatusBadge.Background = MakeRoundedBg("#1A1C24", 999f, "#2B2F3C", 1f);
        var badgeLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        badgeLp.SetMargins(0, 0, Dp(10), 0);
        header.AddView(_headerStatusBadge, badgeLp);

        var closeBtn = new ImageButton(_activity);
        closeBtn.SetScaleType(ImageView.ScaleType.CenterInside);
        closeBtn.Background = MakeRoundedBg("#1AF47521", 18f, "#59F47521", 1f);
        closeBtn.SetPadding(0, 0, 0, 0);
        closeBtn.SetImageDrawable(CreateHiIcon(Resource.Drawable.hi_close, 16, Color.ParseColor("#F47521")));
        closeBtn.ContentDescription = "Cerrar";
        closeBtn.Click += (_, _) => Hide();
        header.AddView(closeBtn, new LinearLayout.LayoutParams(Dp(36), Dp(36)));

        mainCol.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 1) Panel de Conexión / Descubrimiento
        _connectPanel = BuildConnectPanel();
        mainCol.AddView(_connectPanel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Barra de pestañas (visible al conectar)
        _connectedTabBar = new LinearLayout(_activity)
        {
            Orientation = Orientation.Horizontal,
            Visibility = ViewStates.Gone
        };
        _tabRemoteBtn = new Button(_activity) { Text = "Mando", TextSize = 13, Gravity = GravityFlags.Start | GravityFlags.CenterVertical };
        _tabRemoteBtn.SetAllCaps(false);
        _tabRemoteBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _tabRemoteBtn.SetPadding(Dp(14), 0, Dp(10), 0);
        SetLeadingHiIcon(_tabRemoteBtn, Resource.Drawable.hi_gamepad, 17, "#FFFFFF");
        _tabRemoteBtn.Click += (_, _) => { HapticTick(_tabRemoteBtn); SwitchTab(false); };

        _tabSearchBtn = new Button(_activity) { Text = "Buscar Anime", TextSize = 13, Gravity = GravityFlags.Start | GravityFlags.CenterVertical };
        _tabSearchBtn.SetAllCaps(false);
        _tabSearchBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _tabSearchBtn.SetPadding(Dp(14), 0, Dp(10), 0);
        SetLeadingHiIcon(_tabSearchBtn, Resource.Drawable.hi_search, 17, "#FFFFFF");
        _tabSearchBtn.Click += (_, _) => { HapticTick(_tabSearchBtn); SwitchTab(true); };

        _connectedTabBar.AddView(_tabRemoteBtn, MakeGridCellLp(true));
        _connectedTabBar.AddView(_tabSearchBtn, MakeGridCellLp(false));
        var tabBarLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        tabBarLp.SetMargins(0, 0, 0, Dp(10));
        mainCol.AddView(_connectedTabBar, tabBarLp);

        // 2) Panel de Mando Conectado
        _controlScroll = BuildControlPanel();
        _controlScroll.Visibility = ViewStates.Gone;
        mainCol.AddView(_controlScroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 3) Panel de Búsqueda de Animes en PC
        _searchPanel = BuildSearchPanel();
        _searchPanel.Visibility = ViewStates.Gone;
        mainCol.AddView(_searchPanel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _overlay.AddView(mainCol, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _rootLayout.AddView(_overlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        LoadSavedCredentials();
    }

    private LinearLayout BuildConnectPanel()
    {
        var panel = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        panel.SetPadding(0, Dp(6), 0, 0);

        var subtitle = new TextView(_activity)
        {
            Text = "Conecta tu móvil al AnimeW de tu PC en el mismo Wi-Fi para controlar la reproducción a distancia.",
            TextSize = 13
        };
        subtitle.SetTextColor(Color.ParseColor("#9CA3AF"));
        var subLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        subLp.SetMargins(0, 0, 0, Dp(14));
        panel.AddView(subtitle, subLp);

        _discoverBtn = new Button(_activity)
        {
            Text = "Buscar PC en Wi-Fi",
            TextSize = 14,
            Gravity = GravityFlags.Start | GravityFlags.CenterVertical
        };
        _discoverBtn.SetAllCaps(false);
        _discoverBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _discoverBtn.SetTextColor(Color.White);
        _discoverBtn.SetPadding(Dp(16), 0, Dp(16), 0);
        SetLeadingHiIcon(_discoverBtn, Resource.Drawable.hi_search, 18, "#FFFFFF");
        _discoverBtn.Background = MakeRoundedBg("#1F2430", 12f, "#F47521", 1.2f);
        _discoverBtn.Click += (_, _) =>
        {
            HapticTick(_discoverBtn);
            _ = DiscoverPcsAsync();
        };
        var discLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(46));
        discLp.SetMargins(0, 0, 0, Dp(12));
        panel.AddView(_discoverBtn, discLp);

        _discoveredList = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        var listLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        listLp.SetMargins(0, 0, 0, Dp(12));
        panel.AddView(_discoveredList, listLp);

        var formCard = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        formCard.SetPadding(Dp(14), Dp(14), Dp(14), Dp(14));
        formCard.Background = MakeRoundedBg("#14161D", 14f, "#262A36", 1f);

        var ipLabel = new TextView(_activity) { Text = "IP y Puerto del PC", TextSize = 12 };
        ipLabel.SetTextColor(Color.ParseColor("#9CA3AF"));
        formCard.AddView(ipLabel);

        _hostInput = new EditText(_activity)
        {
            Hint = "Ej. 192.168.1.45:51234",
            TextSize = 14
        };
        _hostInput.SetSingleLine(true);
        _hostInput.SetTextColor(Color.White);
        _hostInput.SetHintTextColor(Color.ParseColor("#6B7280"));
        _hostInput.Background = MakeRoundedBg("#0D0F14", 10f, "#2D3140", 1f);
        _hostInput.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        var ipInLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        ipInLp.SetMargins(0, Dp(4), 0, Dp(12));
        formCard.AddView(_hostInput, ipInLp);

        var pinLabel = new TextView(_activity) { Text = "PIN de emparejamiento (4 dígitos)", TextSize = 12 };
        pinLabel.SetTextColor(Color.ParseColor("#9CA3AF"));
        formCard.AddView(pinLabel);

        _pinInput = new EditText(_activity)
        {
            Hint = "Ej. 4829",
            TextSize = 16,
            InputType = InputTypes.ClassNumber
        };
        _pinInput.SetSingleLine(true);
        _pinInput.SetFilters([new InputFilterLengthFilter(4)]);
        _pinInput.SetTextColor(Color.White);
        _pinInput.SetHintTextColor(Color.ParseColor("#6B7280"));
        _pinInput.Background = MakeRoundedBg("#0D0F14", 10f, "#2D3140", 1f);
        _pinInput.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        var pinInLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        pinInLp.SetMargins(0, Dp(4), 0, Dp(14));
        formCard.AddView(_pinInput, pinInLp);

        _connectBtn = new Button(_activity)
        {
            Text = "Conectar al PC",
            TextSize = 15
        };
        _connectBtn.SetAllCaps(false);
        _connectBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _connectBtn.SetTextColor(Color.White);
        _connectBtn.Background = MakeRoundedBg("#F47521", 12f);
        _connectBtn.Click += (_, _) =>
        {
            HapticTick(_connectBtn);
            _ = ConnectAsync(_hostInput?.Text ?? string.Empty, _pinInput?.Text ?? string.Empty);
        };
        formCard.AddView(_connectBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(48)));

        _connectErrorText = new TextView(_activity)
        {
            Text = "",
            TextSize = 12.5f,
            Visibility = ViewStates.Gone
        };
        _connectErrorText.SetTextColor(Color.ParseColor("#FCA5A5"));
        var errLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        errLp.SetMargins(0, Dp(10), 0, 0);
        formCard.AddView(_connectErrorText, errLp);

        panel.AddView(formCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        return panel;
    }

    private ScrollView BuildControlPanel()
    {
        var scroll = new ScrollView(_activity);
        var col = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        col.SetPadding(0, Dp(4), 0, Dp(16));

        // 1) Tarjeta Now Playing
        var nowCard = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        nowCard.SetGravity(GravityFlags.CenterVertical);
        nowCard.SetPadding(Dp(12), Dp(12), Dp(12), Dp(12));
        nowCard.Background = MakeRoundedBg("#14161D", 14f, "#262A36", 1f);

        _posterImg = new ImageView(_activity);
        _posterImg.SetScaleType(ImageView.ScaleType.CenterCrop);
        _posterImg.Background = MakeRoundedBg("#1F2330", 10f);
        _posterImg.ClipToOutline = true;
        var posterLp = new LinearLayout.LayoutParams(Dp(62), Dp(88));
        posterLp.SetMargins(0, 0, Dp(12), 0);
        nowCard.AddView(_posterImg, posterLp);

        var metaCol = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        _animeTitleText = new TextView(_activity)
        {
            Text = "Sin reproducción activa",
            TextSize = 16
        };
        _animeTitleText.SetMaxLines(2);
        _animeTitleText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _animeTitleText.SetTextColor(Color.White);
        metaCol.AddView(_animeTitleText);

        _episodeText = new TextView(_activity)
        {
            Text = "Abre un anime en tu PC para controlarlo",
            TextSize = 13
        };
        _episodeText.SetMaxLines(2);
        _episodeText.SetTextColor(Color.ParseColor("#9CA3AF"));
        var epLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        epLp.SetMargins(0, Dp(4), 0, 0);
        metaCol.AddView(_episodeText, epLp);

        nowCard.AddView(metaCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var cardLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        cardLp.SetMargins(0, 0, 0, Dp(16));
        col.AddView(nowCard, cardLp);

        // 2) Timeline
        _timelineSeek = new SeekBar(_activity) { Max = 1000 };
        _timelineSeek.ProgressChanged += (_, e) =>
        {
            if (e.FromUser && _durationMs > 0 && _timeCurrentText is not null)
            {
                var targetMs = (long)(e.Progress / 1000.0 * _durationMs);
                _timeCurrentText.Text = FormatMs(targetMs);
            }
        };
        _timelineSeek.StartTrackingTouch += (_, _) => _isDraggingTimeline = true;
        _timelineSeek.StopTrackingTouch += (_, _) =>
        {
            _isDraggingTimeline = false;
            _ignoreTimelineSyncUntilMs = SystemClock.ElapsedRealtime() + 700;
            if (_durationMs > 0 && _timelineSeek is not null)
            {
                var targetMs = (long)(_timelineSeek.Progress / 1000.0 * _durationMs);
                _ = SendCommandAsync("seek", targetMs);
            }
        };
        col.AddView(_timelineSeek, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        var timeRow = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        _timeCurrentText = new TextView(_activity) { Text = "00:00", TextSize = 12 };
        _timeCurrentText.SetTextColor(Color.ParseColor("#D1D5DB"));
        _timeTotalText = new TextView(_activity) { Text = "00:00", TextSize = 12, Gravity = GravityFlags.End };
        _timeTotalText.SetTextColor(Color.ParseColor("#9CA3AF"));
        timeRow.AddView(_timeCurrentText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        timeRow.AddView(_timeTotalText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var timeRowLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        timeRowLp.SetMargins(Dp(6), Dp(2), Dp(6), Dp(16));
        col.AddView(timeRow, timeRowLp);

        // 3) Controles Principales de Transporte
        var transportRow = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        transportRow.SetGravity(GravityFlags.Center);

        var rw30Btn = MakeTransportBtn("-30s", 12.5f, false);
        rw30Btn.Click += (_, _) => { HapticTick(rw30Btn); _ = SendCommandAsync("seekRelative", -30_000); };
        transportRow.AddView(rw30Btn, MakeTransportLp(Dp(50), Dp(46), 6));

        var rw10Btn = MakeTransportIconBtn(Resource.Drawable.hi_back10, 22, "#E5E7EB", false);
        rw10Btn.Click += (_, _) => { HapticTick(rw10Btn); _ = SendCommandAsync("seekRelative", -10_000); };
        transportRow.AddView(rw10Btn, MakeTransportLp(Dp(62), Dp(50), 8));

        _playPauseBtn = MakeTransportIconBtn(Resource.Drawable.hi_play, 30, "#FFFFFF", true);
        _playPauseBtn.Click += (_, _) => { HapticTick(_playPauseBtn); _ = SendCommandAsync("toggle"); };
        transportRow.AddView(_playPauseBtn, MakeTransportLp(Dp(72), Dp(72), 10));

        var fw10Btn = MakeTransportIconBtn(Resource.Drawable.hi_forward10, 22, "#E5E7EB", false);
        fw10Btn.Click += (_, _) => { HapticTick(fw10Btn); _ = SendCommandAsync("seekRelative", 10_000); };
        transportRow.AddView(fw10Btn, MakeTransportLp(Dp(62), Dp(50), 8));

        _nextEpBtn = MakeTransportIconBtn(Resource.Drawable.hi_next, 24, "#FFFFFF", false);
        _nextEpBtn.Click += (_, _) => { HapticTick(_nextEpBtn); _ = SendCommandAsync("nextEpisode"); };
        transportRow.AddView(_nextEpBtn, MakeTransportLp(Dp(50), Dp(46), 6));

        var transLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        transLp.SetMargins(0, 0, 0, Dp(16));
        col.AddView(transportRow, transLp);

        // 4) Control de Volumen
        var volCard = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        volCard.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        volCard.Background = MakeRoundedBg("#14161D", 14f, "#262A36", 1f);

        var volRow = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        volRow.SetGravity(GravityFlags.CenterVertical);

        _muteBtn = new ImageButton(_activity);
        _muteBtn.SetScaleType(ImageView.ScaleType.CenterInside);
        _muteBtn.SetPadding(0, 0, 0, 0);
        _muteBtn.Background = MakeRoundedBg("#1E222D", 10f);
        _muteBtn.SetImageDrawable(CreateHiIcon(Resource.Drawable.hi_volume, 20, Color.White));
        _muteBtn.Click += (_, _) => { HapticTick(_muteBtn); _ = SendCommandAsync("mute"); };
        volRow.AddView(_muteBtn, new LinearLayout.LayoutParams(Dp(42), Dp(38)));

        _volumeSeek = new SeekBar(_activity) { Max = 100, Progress = 90 };
        _volumeSeek.StartTrackingTouch += (_, _) => _isDraggingVolume = true;
        _volumeSeek.StopTrackingTouch += (_, _) =>
        {
            _isDraggingVolume = false;
            _ignoreVolumeSyncUntilMs = SystemClock.ElapsedRealtime() + 700;
            if (_volumeSeek is not null) _ = SendCommandAsync("volume", _volumeSeek.Progress);
        };
        _volumeSeek.ProgressChanged += (_, e) =>
        {
            if (e.FromUser && _volumePctText is not null)
            {
                _volumePctText.Text = $"{e.Progress}%";
            }
        };
        var volSeekLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        volSeekLp.SetMargins(Dp(8), 0, Dp(8), 0);
        volRow.AddView(_volumeSeek, volSeekLp);

        _volumePctText = new TextView(_activity) { Text = "90%", TextSize = 13, Gravity = GravityFlags.End };
        _volumePctText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _volumePctText.SetTextColor(Color.White);
        volRow.AddView(_volumePctText, new LinearLayout.LayoutParams(Dp(42), ViewGroup.LayoutParams.WrapContent));

        volCard.AddView(volRow);

        var volTip = new TextView(_activity)
        {
            Text = "Tip: También puedes usar los botones físicos de volumen de tu móvil.",
            TextSize = 11
        };
        volTip.SetTextColor(Color.ParseColor("#6B7280"));
        var tipLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        tipLp.SetMargins(Dp(4), Dp(6), 0, 0);
        volCard.AddView(volTip, tipLp);

        var volCardLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        volCardLp.SetMargins(0, 0, 0, Dp(14));
        col.AddView(volCard, volCardLp);

        // 6) Acciones Rápidas (2 filas x 2 columnas)
        var gridRow1 = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        _fullscreenBtn = MakeQuickBtn("Pantalla Completa");
        SetLeadingHiIcon(_fullscreenBtn, Resource.Drawable.hi_fullscreen, 17);
        _fullscreenBtn.Click += (_, _) => { HapticTick(_fullscreenBtn); _ = SendCommandAsync("fullscreen"); };
        _subBtn = MakeQuickBtn("Subtítulos");
        SetLeadingHiIcon(_subBtn, Resource.Drawable.hi_subtitle, 17);
        _subBtn.Click += (_, _) => { HapticTick(_subBtn); _ = SendCommandAsync("cycleSubtitle"); };
        gridRow1.AddView(_fullscreenBtn, MakeGridCellLp(true));
        gridRow1.AddView(_subBtn, MakeGridCellLp(false));
        var r1Lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        r1Lp.SetMargins(0, 0, 0, Dp(8));
        col.AddView(gridRow1, r1Lp);

        var gridRow2 = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        _audioBtn = MakeQuickBtn("Audio");
        SetLeadingHiIcon(_audioBtn, Resource.Drawable.hi_volume, 17);
        _audioBtn.Click += (_, _) => { HapticTick(_audioBtn); _ = SendCommandAsync("cycleAudio"); };
        _speedBtn = MakeQuickBtn("1.0x");
        SetLeadingHiIcon(_speedBtn, Resource.Drawable.hi_speed, 17);
        _speedBtn.Click += (_, _) => { HapticTick(_speedBtn); _ = SendCommandAsync("cycleSpeed"); };
        gridRow2.AddView(_audioBtn, MakeGridCellLp(true));
        gridRow2.AddView(_speedBtn, MakeGridCellLp(false));
        var r2Lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        r2Lp.SetMargins(0, 0, 0, Dp(14));
        col.AddView(gridRow2, r2Lp);

        // 7) Cerrar Reproductor / Desconectar
        var bottomRow = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        _closePlayerBtn = MakeQuickBtn("Cerrar Player");
        _closePlayerBtn.SetTextColor(Color.ParseColor("#FCA5A5"));
        SetLeadingHiIcon(_closePlayerBtn, Resource.Drawable.hi_stop, 17, "#FCA5A5");
        _closePlayerBtn.Click += (_, _) => { HapticTick(_closePlayerBtn); _ = SendCommandAsync("closePlayer"); };

        var disconnectBtn = MakeQuickBtn("Desconectar");
        SetLeadingHiIcon(disconnectBtn, Resource.Drawable.hi_unplug, 17);
        disconnectBtn.Click += (_, _) =>
        {
            HapticTick(disconnectBtn);
            _ = DisconnectAsync();
        };

        bottomRow.AddView(_closePlayerBtn, MakeGridCellLp(true));
        bottomRow.AddView(disconnectBtn, MakeGridCellLp(false));
        col.AddView(bottomRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        scroll.AddView(col, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        return scroll;
    }

    private Drawable? CreateHiIcon(int resourceId, int sizeDp, Color tint)
    {
        var drawable = _activity.GetDrawable(resourceId);
        if (drawable is null) return null;
        drawable = drawable.Mutate();
        drawable.SetTint(tint.ToArgb());
        var size = Dp(sizeDp);
        drawable.SetBounds(0, 0, size, size);
        return drawable;
    }

    private void SetLeadingHiIcon(TextView view, int resourceId, int sizeDp = 18, string tintHex = "#E5E7EB")
    {
        var icon = CreateHiIcon(resourceId, sizeDp, Color.ParseColor(tintHex));
        view.SetCompoundDrawablesRelative(icon, null, null, null);
        view.CompoundDrawablePadding = Dp(8);
    }

    private ImageButton MakeTransportIconBtn(int resourceId, int sizeDp, string tintHex, bool primary)
    {
        var btn = new ImageButton(_activity);
        btn.SetScaleType(ImageView.ScaleType.CenterInside);
        btn.SetPadding(0, 0, 0, 0);
        btn.SetImageDrawable(CreateHiIcon(resourceId, sizeDp, Color.ParseColor(tintHex)));
        btn.Background = primary
            ? MakeRoundedBg("#F47521", 999f)
            : MakeRoundedBg("#191C26", 14f, "#2C3142", 1f);
        return btn;
    }

    private Button MakeTransportBtn(string text, float textSize, bool primary)
    {
        var btn = new Button(_activity)
        {
            Text = text,
            TextSize = textSize,
            Gravity = GravityFlags.Center
        };
        btn.SetAllCaps(false);
        btn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        btn.SetTextColor(Color.White);
        btn.SetPadding(0, 0, 0, 0);
        btn.Background = primary
            ? MakeRoundedBg("#F47521", 999f)
            : MakeRoundedBg("#191C26", 14f, "#2C3142", 1f);
        return btn;
    }

    private LinearLayout.LayoutParams MakeTransportLp(int w, int h, float marginDp)
    {
        var lp = new LinearLayout.LayoutParams(w, h);
        var m = Dp(marginDp) / 2;
        lp.SetMargins(m, 0, m, 0);
        return lp;
    }

    private Button MakeQuickBtn(string text)
    {
        var btn = new Button(_activity)
        {
            Text = text,
            TextSize = 12.5f,
            Gravity = GravityFlags.Start | GravityFlags.CenterVertical
        };
        btn.SetAllCaps(false);
        btn.SetMaxLines(1);
        btn.SetTextColor(Color.ParseColor("#E5E7EB"));
        btn.Background = MakeRoundedBg("#14161D", 12f, "#262A36", 1f);
        btn.SetPadding(Dp(12), 0, Dp(10), 0);
        return btn;
    }

    private LinearLayout.LayoutParams MakeGridCellLp(bool isLeft)
    {
        var lp = new LinearLayout.LayoutParams(0, Dp(44), 1f);
        lp.SetMargins(isLeft ? 0 : Dp(4), 0, isLeft ? Dp(4) : 0, 0);
        return lp;
    }

    private void LoadSavedCredentials()
    {
        try
        {
            var prefs = _activity.GetSharedPreferences(PrefsName, FileCreationMode.Private);
            var host = prefs?.GetString(PrefHostKey, "") ?? "";
            var pin = prefs?.GetString(PrefPinKey, "") ?? "";
            if (_hostInput is not null && !string.IsNullOrWhiteSpace(host)) _hostInput.Text = host;
            if (_pinInput is not null && !string.IsNullOrWhiteSpace(pin)) _pinInput.Text = pin;
        }
        catch
        {
        }
    }

    private void SaveCredentials(string hostPort, string pin)
    {
        try
        {
            var editor = _activity.GetSharedPreferences(PrefsName, FileCreationMode.Private)?.Edit();
            editor?.PutString(PrefHostKey, hostPort);
            editor?.PutString(PrefPinKey, pin);
            editor?.Apply();
        }
        catch
        {
        }
    }

    private async Task DiscoverPcsAsync()
    {
        _activity.RunOnUiThread(() =>
        {
            if (_discoverBtn is not null)
            {
                _discoverBtn.Enabled = false;
                _discoverBtn.Text = "Buscando PCs en tu Wi-Fi...";
            }
            _discoveredList?.RemoveAllViews();
        });

        var found = new Dictionary<string, DiscoveredPc>(StringComparer.OrdinalIgnoreCase);
        WifiManager.MulticastLock? multicastLock = null;

        try
        {
            try
            {
                var wifi = _activity.ApplicationContext?.GetSystemService(Context.WifiService) as WifiManager;
                multicastLock = wifi?.CreateMulticastLock("AnimeWRemoteDiscovery");
                multicastLock?.SetReferenceCounted(false);
                multicastLock?.Acquire();
            }
            catch
            {
            }

            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.EnableBroadcast = true;
            udp.Client.ReceiveTimeout = 400;

            var magic = Encoding.UTF8.GetBytes(DiscoveryMagic);
            var targets = new HashSet<IPAddress> { IPAddress.Broadcast };

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var b = ua.Address.GetAddressBytes();
                        if (b[0] == 127) continue;
                        targets.Add(new IPAddress([b[0], b[1], b[2], 255]));
                    }
                }
            }
            catch
            {
            }

            foreach (var ip in targets)
            {
                try
                {
                    await udp.SendAsync(magic, magic.Length, new IPEndPoint(ip, DiscoveryUdpPort)).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            var deadline = DateTime.UtcNow.AddMilliseconds(1800);
            while (DateTime.UtcNow < deadline)
            {
                var remaining = (int)Math.Max(100, (deadline - DateTime.UtcNow).TotalMilliseconds);
                using var cts = new CancellationTokenSource(remaining);
                try
                {
                    var res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    var json = Encoding.UTF8.GetString(res.Buffer);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("app", out var appEl) && appEl.GetString() == "AnimeW")
                    {
                        var name = root.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "PC" : "PC";
                        var port = root.TryGetProperty("port", out var pEl) ? pEl.GetInt32() : 0;
                        var ver = root.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? "" : "";
                        var senderIp = res.RemoteEndPoint.Address.ToString();
                        if (port > 0)
                        {
                            found[$"{senderIp}:{port}"] = new DiscoveredPc(name, senderIp, port, ver);
                        }
                    }
                }
                catch (System.OperationCanceledException)
                {
                    break;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        finally
        {
            try { multicastLock?.Release(); } catch { }
        }

        _activity.RunOnUiThread(() =>
        {
            if (_discoverBtn is not null)
            {
                _discoverBtn.Enabled = true;
                _discoverBtn.Text = "Buscar PC en Wi-Fi";
            }

            if (_discoveredList is null) return;
            _discoveredList.RemoveAllViews();

            if (found.Count == 0)
            {
                var emptyTv = new TextView(_activity)
                {
                    Text = "No se detectaron PCs automáticamente. Asegúrate de que AnimeW esté abierto en el PC o escribe la IP:Puerto abajo.",
                    TextSize = 12
                };
                emptyTv.SetTextColor(Color.ParseColor("#9CA3AF"));
                _discoveredList.AddView(emptyTv);
                return;
            }

            foreach (var pc in found.Values)
            {
                var itemBtn = new Button(_activity)
                {
                    Text = $"{pc.Name}   ·   {pc.Ip}:{pc.Port}",
                    TextSize = 13.5f,
                    Gravity = GravityFlags.Start | GravityFlags.CenterVertical
                };
                itemBtn.SetAllCaps(false);
                itemBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
                itemBtn.SetTextColor(Color.White);
                itemBtn.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
                itemBtn.Background = MakeRoundedBg("#19221C", 12f, "#22C55E", 1f);
                SetLeadingHiIcon(itemBtn, Resource.Drawable.hi_desktop, 18, "#86EFAC");
                itemBtn.Click += (_, _) =>
                {
                    HapticTick(itemBtn);
                    if (_hostInput is not null) _hostInput.Text = $"{pc.Ip}:{pc.Port}";
                    _pinInput?.RequestFocus();
                };
                var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
                lp.SetMargins(0, 0, 0, Dp(8));
                _discoveredList.AddView(itemBtn, lp);
            }
        });
    }

    private async Task ConnectAsync(string rawHostPort, string rawPin)
    {
        var hp = rawHostPort.Trim().Replace("http://", "", StringComparison.OrdinalIgnoreCase).TrimEnd('/');
        var pin = rawPin.Trim();

        var parts = hp.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var port) || port <= 0)
        {
            ShowConnectError("Introduce una IP y puerto válidos (ej. 192.168.1.45:51234).");
            return;
        }
        if (pin.Length != 4)
        {
            ShowConnectError("Introduce el PIN de 4 dígitos que aparece en el PC.");
            return;
        }

        var host = parts[0].Trim();
        HideConnectError();

        _activity.RunOnUiThread(() =>
        {
            if (_connectBtn is not null)
            {
                _connectBtn.Enabled = false;
                _connectBtn.Text = "Conectando...";
            }
        });

        await DisconnectAsync().ConfigureAwait(false);

        try
        {
            var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            var cts = new CancellationTokenSource();
            var deviceName = Uri.EscapeDataString(Build.Model ?? "Android");
            var uri = new Uri($"ws://{host}:{port}/ws/remote?pin={Uri.EscapeDataString(pin)}&device={deviceName}");

            using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, connectTimeout.Token);
            await ws.ConnectAsync(uri, linked.Token).ConfigureAwait(false);

            _ws = ws;
            _wsCts = cts;
            _connectedHost = host;
            _connectedPort = port;
            _connectedPin = pin;
            _hasLoadedInitialCatalog = false;
            _isConnected = true;

            SaveCredentials($"{host}:{port}", pin);

            _activity.RunOnUiThread(() =>
            {
                if (_connectBtn is not null)
                {
                    _connectBtn.Enabled = true;
                    _connectBtn.Text = "Conectar al PC";
                }
                UpdateConnectionUiState();
            });

            _ = Task.Run(() => ReceiveLoopAsync(ws, cts.Token));
        }
        catch (Exception ex)
        {
            _isConnected = false;
            _activity.RunOnUiThread(() =>
            {
                if (_connectBtn is not null)
                {
                    _connectBtn.Enabled = true;
                    _connectBtn.Text = "Conectar al PC";
                }
                ShowConnectError($"No se pudo conectar: {ex.Message}");
                UpdateConnectionUiState();
            });
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var ms = new MemoryStream();
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        var reason = res.CloseStatusDescription;
                        if (!string.IsNullOrWhiteSpace(reason) && reason.Contains("PIN", StringComparison.OrdinalIgnoreCase))
                        {
                            _activity.RunOnUiThread(() => ShowConnectError(reason));
                        }
                        return;
                    }
                    ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                var json = Encoding.UTF8.GetString(ms.ToArray());
                HandleServerMessage(json);
            }
        }
        catch
        {
        }
        finally
        {
            if (ReferenceEquals(_ws, ws))
            {
                _isConnected = false;
                _activity.RunOnUiThread(UpdateConnectionUiState);
            }
        }
    }

    private void HandleServerMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;

            if (type == "error")
            {
                var msg = root.TryGetProperty("message", out var mEl) ? mEl.GetString() : "Error de conexión";
                _activity.RunOnUiThread(() => ShowConnectError(msg ?? "Error de conexión"));
                return;
            }

            if (type == "welcome")
            {
                _connectedMachineName = root.TryGetProperty("machineName", out var mEl) ? mEl.GetString() ?? "PC" : "PC";
                _activity.RunOnUiThread(UpdateConnectionUiState);
                return;
            }

            if (type == "state" && root.TryGetProperty("state", out var st))
            {
                ApplyRemoteState(st);
            }
        }
        catch
        {
        }
    }

    private void ApplyRemoteState(JsonElement st)
    {
        var isActive = st.TryGetProperty("isPlayerActive", out var aEl) && aEl.GetBoolean();
        var isPlaying = st.TryGetProperty("isPlaying", out var pEl) && pEl.GetBoolean();
        var isMuted = st.TryGetProperty("isMuted", out var mEl) && mEl.GetBoolean();
        var isFullscreen = st.TryGetProperty("isFullscreen", out var fsEl) && fsEl.GetBoolean();
        var volume = st.TryGetProperty("volume", out var vEl) ? vEl.GetInt32() : 90;
        var posMs = st.TryGetProperty("positionMs", out var posEl) ? posEl.GetInt64() : 0;
        var durMs = st.TryGetProperty("durationMs", out var durEl) ? durEl.GetInt64() : 0;
        var speed = st.TryGetProperty("playbackSpeed", out var spEl) ? spEl.GetDouble() : 1.0;
        var title = st.TryGetProperty("title", out var tiEl) && tiEl.ValueKind == JsonValueKind.String ? tiEl.GetString() : null;
        var episode = st.TryGetProperty("episode", out var epEl) && epEl.ValueKind == JsonValueKind.String ? epEl.GetString() : null;
        var posterUrl = st.TryGetProperty("posterUrl", out var poEl) && poEl.ValueKind == JsonValueKind.String ? poEl.GetString() : null;
        var hasNext = st.TryGetProperty("hasNextEpisode", out var nxEl) && nxEl.GetBoolean();
        var subTrack = st.TryGetProperty("subtitleTrack", out var sbEl) && sbEl.ValueKind == JsonValueKind.String ? sbEl.GetString() : null;
        var audioTrack = st.TryGetProperty("audioTrack", out var auEl) && auEl.ValueKind == JsonValueKind.String ? auEl.GetString() : null;

        _durationMs = durMs;

        if (!string.Equals(_lastPosterUrl, posterUrl, StringComparison.Ordinal))
        {
            _lastPosterUrl = posterUrl;
            _ = LoadPosterAsync(posterUrl);
        }

        _activity.RunOnUiThread(() =>
        {
            if (_animeTitleText is not null)
            {
                _animeTitleText.Text = isActive && !string.IsNullOrWhiteSpace(title)
                    ? title
                    : (isActive ? "Reproduciendo en PC" : "Sin reproducción activa");
            }
            if (_episodeText is not null)
            {
                _episodeText.Text = isActive && !string.IsNullOrWhiteSpace(episode)
                    ? episode
                    : "Abre un anime en tu PC para controlarlo";
            }

            var nowMs = SystemClock.ElapsedRealtime();
            var allowTimelineSync = !_isDraggingTimeline && nowMs >= _ignoreTimelineSyncUntilMs;
            var allowVolumeSync = !_isDraggingVolume && nowMs >= _ignoreVolumeSyncUntilMs;

            if (allowTimelineSync && _timelineSeek is not null)
            {
                _timelineSeek.Enabled = isActive && durMs > 0;
                _timelineSeek.Progress = isActive && durMs > 0
                    ? (int)Math.Clamp((double)posMs / durMs * 1000.0, 0, 1000)
                    : 0;
            }

            if (allowTimelineSync && _timeCurrentText is not null)
            {
                _timeCurrentText.Text = isActive ? FormatMs(posMs) : "00:00";
            }
            if (_timeTotalText is not null)
            {
                _timeTotalText.Text = isActive ? FormatMs(durMs) : "00:00";
            }

            if (_playPauseBtn is not null)
            {
                _playPauseBtn.SetImageDrawable(CreateHiIcon(isPlaying ? Resource.Drawable.hi_pause : Resource.Drawable.hi_play, 30, Color.White));
                _playPauseBtn.Enabled = isActive;
            }
            if (_nextEpBtn is not null)
            {
                _nextEpBtn.Enabled = isActive && hasNext;
                _nextEpBtn.Alpha = isActive && hasNext ? 1.0f : 0.45f;
            }

            if (_muteBtn is not null)
            {
                _muteBtn.SetImageDrawable(CreateHiIcon(isMuted ? Resource.Drawable.hi_volume_mute : Resource.Drawable.hi_volume, 20, Color.White));
            }
            if (allowVolumeSync && _volumeSeek is not null) _volumeSeek.Progress = Math.Clamp(volume, 0, 100);
            if (allowVolumeSync && _volumePctText is not null) _volumePctText.Text = $"{Math.Clamp(volume, 0, 100)}%";

            if (_fullscreenBtn is not null)
            {
                _fullscreenBtn.Text = isFullscreen ? "Salir Pantalla Comp." : "Pantalla Completa";
                SetLeadingHiIcon(
                    _fullscreenBtn,
                    isFullscreen ? Resource.Drawable.hi_fullscreen_exit : Resource.Drawable.hi_fullscreen,
                    17);
                _fullscreenBtn.Background = isFullscreen
                    ? MakeRoundedBg("#243047", 12f, "#3B82F6", 1f)
                    : MakeRoundedBg("#14161D", 12f, "#262A36", 1f);
            }

            if (_subBtn is not null)
            {
                _subBtn.Text = string.IsNullOrWhiteSpace(subTrack) ? "Subtítulos" : subTrack;
            }
            if (_audioBtn is not null)
            {
                _audioBtn.Text = string.IsNullOrWhiteSpace(audioTrack) ? "Audio" : audioTrack;
            }
            if (_speedBtn is not null)
            {
                _speedBtn.Text = $"{speed:0.##}x";
            }
            if (_closePlayerBtn is not null)
            {
                _closePlayerBtn.Enabled = isActive;
                _closePlayerBtn.Alpha = isActive ? 1.0f : 0.45f;
            }
        });
    }

    private async Task LoadPosterAsync(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            _activity.RunOnUiThread(() => _posterImg?.SetImageBitmap(null));
            return;
        }

        try
        {
            var resolved = rawUrl.StartsWith("/", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(_connectedHost)
                ? $"http://{_connectedHost}:{_connectedPort}{rawUrl}"
                : rawUrl;
            var bytes = await Http.GetByteArrayAsync(resolved).ConfigureAwait(false);
            var bmp = await BitmapFactory.DecodeByteArrayAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            _activity.RunOnUiThread(() => _posterImg?.SetImageBitmap(bmp));
        }
        catch
        {
            _activity.RunOnUiThread(() => _posterImg?.SetImageBitmap(null));
        }
    }

    private async Task SendCommandAsync(string action, double? value = null)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open) return;

        var payload = value.HasValue
            ? JsonSerializer.Serialize(new { type = "cmd", action, value = value.Value })
            : JsonSerializer.Serialize(new { type = "cmd", action });
        var bytes = Encoding.UTF8.GetBytes(payload);

        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task DisconnectAsync()
    {
        _isConnected = false;
        _wsCts?.Cancel();
        var ws = _ws;
        _ws = null;
        if (ws is not null)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Desconectado", CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            ws.Dispose();
        }
        _activity.RunOnUiThread(UpdateConnectionUiState);
    }

    private void UpdateConnectionUiState()
    {
        if (_connectPanel is not null) _connectPanel.Visibility = _isConnected ? ViewStates.Gone : ViewStates.Visible;
        if (_connectedTabBar is not null) _connectedTabBar.Visibility = _isConnected ? ViewStates.Visible : ViewStates.Gone;

        if (!_isConnected)
        {
            if (_controlScroll is not null) _controlScroll.Visibility = ViewStates.Gone;
            if (_searchPanel is not null) _searchPanel.Visibility = ViewStates.Gone;
        }
        else
        {
            SwitchTab(_isSearchTabActive);
        }

        if (_headerStatusBadge is not null)
        {
            if (_isConnected)
            {
                _headerStatusBadge.Text = _connectedMachineName;
                _headerStatusBadge.SetTextColor(Color.ParseColor("#4ADE80"));
                _headerStatusBadge.Background = MakeRoundedBg("#14281D", 999f, "#22C55E", 1f);
                SetLeadingHiIcon(_headerStatusBadge, Resource.Drawable.hi_dot, 9, "#4ADE80");
            }
            else
            {
                _headerStatusBadge.Text = "Desconectado";
                _headerStatusBadge.SetTextColor(Color.ParseColor("#9CA3AF"));
                _headerStatusBadge.Background = MakeRoundedBg("#1A1C24", 999f, "#2B2F3C", 1f);
                _headerStatusBadge.SetCompoundDrawablesRelative(null, null, null, null);
            }
        }
    }

    private void ShowConnectError(string msg)
    {
        if (_connectErrorText is null) return;
        _connectErrorText.Text = msg;
        _connectErrorText.Visibility = ViewStates.Visible;
    }

    private void HideConnectError()
    {
        if (_connectErrorText is not null)
        {
            _connectErrorText.Visibility = ViewStates.Gone;
        }
    }

    private static string FormatMs(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    public void Dispose()
    {
        _ = DisconnectAsync();
        _wsCts?.Dispose();
        _sendLock.Dispose();
    }

    private LinearLayout BuildSearchPanel()
    {
        var panel = new LinearLayout(_activity) { Orientation = Orientation.Vertical };

        var searchBar = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        searchBar.SetGravity(GravityFlags.CenterVertical);

        _searchInput = new EditText(_activity)
        {
            Hint = "Buscar anime en el PC...",
            TextSize = 14
        };
        _searchInput.SetSingleLine(true);
        _searchInput.ImeOptions = global::Android.Views.InputMethods.ImeAction.Search;
        _searchInput.SetTextColor(Color.White);
        _searchInput.SetHintTextColor(Color.ParseColor("#6B7280"));
        _searchInput.Background = MakeRoundedBg("#14161D", 12f, "#2D3140", 1f);
        _searchInput.SetPadding(Dp(12), Dp(9), Dp(12), Dp(9));
        _searchInput.EditorAction += (_, e) =>
        {
            if (e.ActionId == global::Android.Views.InputMethods.ImeAction.Search || e.ActionId == global::Android.Views.InputMethods.ImeAction.Done)
            {
                _ = SearchPcCatalogAsync(_searchInput.Text ?? string.Empty);
                e.Handled = true;
            }
        };
        var inLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        inLp.SetMargins(0, 0, Dp(8), 0);
        searchBar.AddView(_searchInput, inLp);

        _searchGoBtn = new Button(_activity)
        {
            Text = "Buscar",
            TextSize = 13.5f
        };
        _searchGoBtn.SetAllCaps(false);
        _searchGoBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _searchGoBtn.SetTextColor(Color.White);
        _searchGoBtn.Background = MakeRoundedBg("#F47521", 12f);
        _searchGoBtn.SetPadding(Dp(14), 0, Dp(14), 0);
        _searchGoBtn.Click += (_, _) =>
        {
            HapticTick(_searchGoBtn);
            _ = SearchPcCatalogAsync(_searchInput?.Text ?? string.Empty);
        };
        searchBar.AddView(_searchGoBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(42)));

        var barLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        barLp.SetMargins(0, 0, 0, Dp(8));
        panel.AddView(searchBar, barLp);

        _searchStatusText = new TextView(_activity)
        {
            Text = "Escribe el nombre de un anime o explora los recientes.",
            TextSize = 12
        };
        _searchStatusText.SetTextColor(Color.ParseColor("#9CA3AF"));
        var stLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        stLp.SetMargins(0, 0, 0, Dp(8));
        panel.AddView(_searchStatusText, stLp);

        var scroll = new ScrollView(_activity);
        _searchResultsContainer = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        _searchResultsContainer.SetPadding(0, 0, 0, Dp(16));
        scroll.AddView(_searchResultsContainer, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        panel.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        return panel;
    }

    private void SwitchTab(bool showSearch)
    {
        _isSearchTabActive = showSearch;
        if (_controlScroll is not null) _controlScroll.Visibility = showSearch ? ViewStates.Gone : ViewStates.Visible;
        if (_searchPanel is not null) _searchPanel.Visibility = showSearch ? ViewStates.Visible : ViewStates.Gone;

        if (_tabRemoteBtn is not null)
        {
            _tabRemoteBtn.Background = !showSearch
                ? MakeRoundedBg("#F47521", 10f)
                : MakeRoundedBg("#14161D", 10f, "#262A36", 1f);
            _tabRemoteBtn.SetTextColor(Color.White);
        }
        if (_tabSearchBtn is not null)
        {
            _tabSearchBtn.Background = showSearch
                ? MakeRoundedBg("#F47521", 10f)
                : MakeRoundedBg("#14161D", 10f, "#262A36", 1f);
            _tabSearchBtn.SetTextColor(Color.White);
        }

        if (showSearch && _isConnected && !_hasLoadedInitialCatalog)
        {
            _hasLoadedInitialCatalog = true;
            _ = SearchPcCatalogAsync(_searchInput?.Text ?? string.Empty);
        }
    }

    private async Task SearchPcCatalogAsync(string query)
    {
        if (!_isConnected || string.IsNullOrWhiteSpace(_connectedHost)) return;

        _activity.RunOnUiThread(() =>
        {
            if (_searchGoBtn is not null) _searchGoBtn.Enabled = false;
            if (_searchStatusText is not null)
            {
                _searchStatusText.SetTextColor(Color.ParseColor("#9CA3AF"));
                _searchStatusText.Text = string.IsNullOrWhiteSpace(query) ? "Cargando catálogo del PC..." : $"Buscando \"{query.Trim()}\" en el PC...";
            }
            _searchResultsContainer?.RemoveAllViews();
        });

        try
        {
            var url = $"http://{_connectedHost}:{_connectedPort}/api/remote/search?pin={Uri.EscapeDataString(_connectedPin)}&q={Uri.EscapeDataString(query.Trim())}";
            var json = await Http.GetStringAsync(url).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            var items = new List<RemoteCatalogItem>();
            if (doc.RootElement.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                    var animeTitle = el.TryGetProperty("animeTitle", out var atEl) ? atEl.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(animeTitle)) animeTitle = title;
                    items.Add(new RemoteCatalogItem(
                        Title: title,
                        AnimeTitle: animeTitle,
                        EpisodeTag: el.TryGetProperty("episodeTag", out var epEl) ? epEl.GetString() : null,
                        CoverImageUrl: el.TryGetProperty("coverImageUrl", out var cvEl) ? cvEl.GetString() : null,
                        BannerImageUrl: el.TryGetProperty("bannerImageUrl", out var bnEl) ? bnEl.GetString() : null,
                        AccentColor: el.TryGetProperty("accentColor", out var acEl) ? acEl.GetString() ?? "#F47521" : "#F47521",
                        TorrentUrl: el.TryGetProperty("torrentUrl", out var toEl) ? toEl.GetString() : null,
                        MagnetUri: el.TryGetProperty("magnetUri", out var mgEl) ? mgEl.GetString() : null,
                        WebStreamPageUrl: el.TryGetProperty("webStreamPageUrl", out var wsEl) ? wsEl.GetString() : null));
                }
            }

            var grouped = items
                .GroupBy(i => i.AnimeTitle.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.ToList())
                .ToList();

            _activity.RunOnUiThread(() => RenderSearchGroups(grouped));
        }
        catch (Exception ex)
        {
            _activity.RunOnUiThread(() =>
            {
                if (_searchStatusText is not null)
                {
                    _searchStatusText.SetTextColor(Color.ParseColor("#FCA5A5"));
                    _searchStatusText.Text = $"Error al buscar en el PC: {ex.Message}";
                }
            });
        }
        finally
        {
            _activity.RunOnUiThread(() =>
            {
                if (_searchGoBtn is not null) _searchGoBtn.Enabled = true;
            });
        }
    }

    private void RenderSearchGroups(List<List<RemoteCatalogItem>> groups)
    {
        if (_searchResultsContainer is null) return;
        _searchResultsContainer.RemoveAllViews();

        if (groups.Count == 0)
        {
            if (_searchStatusText is not null) _searchStatusText.Text = "No se encontraron resultados.";
            return;
        }

        if (_searchStatusText is not null)
        {
            _searchStatusText.SetTextColor(Color.ParseColor("#9CA3AF"));
            _searchStatusText.Text = $"{groups.Count} anime(s) encontrado(s). Toca uno para elegir capítulo:";
        }

        foreach (var group in groups)
        {
            var first = group[0];
            var card = new LinearLayout(_activity) { Orientation = Orientation.Horizontal, Clickable = true };
            card.SetGravity(GravityFlags.CenterVertical);
            card.SetPadding(Dp(10), Dp(10), Dp(12), Dp(10));
            card.Background = MakeRoundedBg("#14161D", 12f, "#262A36", 1f);

            var thumb = new ImageView(_activity);
            thumb.SetScaleType(ImageView.ScaleType.CenterCrop);
            thumb.Background = MakeRoundedBg("#1F2330", 8f);
            thumb.ClipToOutline = true;
            var thumbLp = new LinearLayout.LayoutParams(Dp(46), Dp(64));
            thumbLp.SetMargins(0, 0, Dp(12), 0);
            card.AddView(thumb, thumbLp);
            _ = LoadImageIntoViewAsync(first.CoverImageUrl, thumb);

            var textCol = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
            var titleTv = new TextView(_activity)
            {
                Text = first.AnimeTitle,
                TextSize = 14.5f
            };
            titleTv.SetMaxLines(2);
            titleTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            titleTv.SetTextColor(Color.White);
            textCol.AddView(titleTv);

            var subTv = new TextView(_activity)
            {
                Text = group.Count == 1
                    ? (string.IsNullOrWhiteSpace(first.EpisodeTag) ? first.Title : first.EpisodeTag)
                    : $"{group.Count} episodios disponibles",
                TextSize = 12
            };
            subTv.SetTextColor(Color.ParseColor("#F47521"));
            var subLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            subLp.SetMargins(0, Dp(3), 0, 0);
            textCol.AddView(subTv, subLp);

            card.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            var arrowTv = new TextView(_activity) { Text = "›", TextSize = 20 };
            arrowTv.SetTextColor(Color.ParseColor("#9CA3AF"));
            card.AddView(arrowTv);

            card.Click += (_, _) =>
            {
                HapticTick(card);
                if (group.Count == 1)
                {
                    _ = PlayOnPcAsync(group[0], []);
                }
                else
                {
                    ShowEpisodePicker(group, groups);
                }
            };

            var cardLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            cardLp.SetMargins(0, 0, 0, Dp(8));
            _searchResultsContainer.AddView(card, cardLp);
        }
    }

    private static double ExtractEpisodeNumber(RemoteCatalogItem item)
    {
        var text = string.IsNullOrWhiteSpace(item.EpisodeTag) ? item.Title : item.EpisodeTag;
        if (string.IsNullOrWhiteSpace(text)) return double.MaxValue;
        var m = System.Text.RegularExpressions.Regex.Match(text, @"(\d+(?:\.\d+)?)");
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var num)
            ? num
            : double.MaxValue;
    }

    private void ShowEpisodePicker(List<RemoteCatalogItem> episodes, List<List<RemoteCatalogItem>> allGroups)
    {
        if (_searchResultsContainer is null) return;
        _searchResultsContainer.RemoveAllViews();

        var ordered = episodes.OrderBy(ExtractEpisodeNumber).ToList();

        var backBtn = new Button(_activity)
        {
            Text = $"Volver  ·  {ordered[0].AnimeTitle}",
            TextSize = 13.5f,
            Gravity = GravityFlags.Start | GravityFlags.CenterVertical
        };
        backBtn.SetAllCaps(false);
        backBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        backBtn.SetTextColor(Color.White);
        backBtn.Background = MakeRoundedBg("#1E222D", 12f, "#303647", 1f);
        backBtn.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        SetLeadingHiIcon(backBtn, Resource.Drawable.hi_back, 17, "#FFFFFF");
        backBtn.Click += (_, _) => { HapticTick(backBtn); RenderSearchGroups(allGroups); };
        var backLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        backLp.SetMargins(0, 0, 0, Dp(10));
        _searchResultsContainer.AddView(backBtn, backLp);

        for (var i = 0; i < ordered.Count; i++)
        {
            var ep = ordered[i];
            var idx = i;
            var epBtn = new Button(_activity)
            {
                Text = string.IsNullOrWhiteSpace(ep.EpisodeTag) ? ep.Title : $"{ep.EpisodeTag} — {ep.Title}",
                TextSize = 13.5f,
                Gravity = GravityFlags.Start | GravityFlags.CenterVertical
            };
            epBtn.SetAllCaps(false);
            epBtn.SetTextColor(Color.ParseColor("#E5E7EB"));
            epBtn.Background = MakeRoundedBg("#14161D", 10f, "#262A36", 1f);
            epBtn.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
            SetLeadingHiIcon(epBtn, Resource.Drawable.hi_play, 15, "#F47521");
            epBtn.Click += (_, _) =>
            {
                HapticTick(epBtn);
                var remaining = ordered.Skip(idx + 1).ToList();
                _ = PlayOnPcAsync(ep, remaining);
            };
            var epLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            epLp.SetMargins(0, 0, 0, Dp(6));
            _searchResultsContainer.AddView(epBtn, epLp);
        }
    }

    private async Task PlayOnPcAsync(RemoteCatalogItem ep, List<RemoteCatalogItem> nextEpisodes)
    {
        if (!_isConnected || string.IsNullOrWhiteSpace(_connectedHost)) return;

        _activity.RunOnUiThread(() =>
        {
            if (_searchStatusText is not null)
            {
                _searchStatusText.SetTextColor(Color.ParseColor("#4ADE80"));
                _searchStatusText.Text = $"Abriendo en el PC: {ep.AnimeTitle}...";
            }
        });

        try
        {
            var nextList = nextEpisodes.Select(n => new
            {
                title = n.Title,
                torrentUrl = n.TorrentUrl,
                magnetUri = n.MagnetUri,
                webStreamPageUrl = n.WebStreamPageUrl,
                episodeTag = n.EpisodeTag
            }).ToList();

            var firstNext = nextEpisodes.FirstOrDefault();
            var bodyObj = new
            {
                title = ep.Title,
                torrentUrl = ep.TorrentUrl,
                magnetUri = ep.MagnetUri,
                webStreamPageUrl = ep.WebStreamPageUrl,
                animeTitle = ep.AnimeTitle,
                episodeTag = ep.EpisodeTag,
                coverImageUrl = ep.CoverImageUrl,
                bannerImageUrl = ep.BannerImageUrl,
                accentColor = ep.AccentColor,
                nextEpisodeTorrentUrl = firstNext?.TorrentUrl,
                nextEpisodeMagnetUri = firstNext?.MagnetUri,
                nextEpisodeWebStreamPageUrl = firstNext?.WebStreamPageUrl,
                nextEpisodeTitle = firstNext?.Title,
                nextEpisodeTag = firstNext?.EpisodeTag,
                nextEpisodes = nextList
            };

            var jsonBody = JsonSerializer.Serialize(bodyObj);
            using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            var url = $"http://{_connectedHost}:{_connectedPort}/api/remote/play?pin={Uri.EscapeDataString(_connectedPin)}";
            var res = await Http.PostAsync(url, content).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                var err = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                _activity.RunOnUiThread(() =>
                {
                    if (_searchStatusText is not null)
                    {
                        _searchStatusText.SetTextColor(Color.ParseColor("#FCA5A5"));
                        _searchStatusText.Text = $"No se pudo reproducir en el PC: {err}";
                    }
                });
                return;
            }

            _activity.RunOnUiThread(() => SwitchTab(false));
        }
        catch (Exception ex)
        {
            _activity.RunOnUiThread(() =>
            {
                if (_searchStatusText is not null)
                {
                    _searchStatusText.SetTextColor(Color.ParseColor("#FCA5A5"));
                    _searchStatusText.Text = $"Error al enviar al PC: {ex.Message}";
                }
            });
        }
    }

    private async Task LoadImageIntoViewAsync(string? rawUrl, ImageView target)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return;
        try
        {
            var resolved = rawUrl.StartsWith("/", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(_connectedHost)
                ? $"http://{_connectedHost}:{_connectedPort}{rawUrl}"
                : rawUrl;
            var bytes = await Http.GetByteArrayAsync(resolved).ConfigureAwait(false);
            var bmp = await BitmapFactory.DecodeByteArrayAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            _activity.RunOnUiThread(() => target.SetImageBitmap(bmp));
        }
        catch
        {
        }
    }
}
