using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AnimeW.Models;
using AnimeW.Server;
using AnimeW.Services;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;

namespace AnimeW;

public partial class MainWindow : Window
{
    private sealed record TrackOption(int Id, string Name);
    private sealed record EpisodeOption(int Index, string Display);

    // Familias tipográficas expresivas para darle identidad visual propia al título de cada anime
    private static readonly string[] ExpressiveAnimeFonts =
    [
        "Bahnschrift SemiBold",
        "Segoe UI Variable Display Semibold",
        "Palatino Linotype",
        "Candara",
        "Franklin Gothic Medium"
    ];

    private readonly LocalApiServer _server = new();
    private readonly WindowsTrayService _tray = new();
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _cursorPollTimer;
    private readonly DispatcherTimer _fullscreenHoverTimer;
    private NativePoint _lastCursorScreenPos;
    private Window? _fullscreenTopBarWindow;
    private Border? _fullscreenTopBarPill;
    private TranslateTransform? _fullscreenTopBarTransform;
    private bool _fullscreenTopBarVisible;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int GWLP_WNDPROC = -4;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_CTLCOLORSTATIC = 0x0138;
    private const int MA_NOACTIVATE = 3;
    private const int BLACK_BRUSH = 4;
    private bool _overlayHookAttached;
    private IntPtr _subclassedVideoHostHwnd;
    private IntPtr _prevVideoHostWndProc;
    private WndProcDelegate? _videoHostWndProcDelegate;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public IntPtr hdc;
        public bool fErase;
        public NativeRect rcPaint;
        public bool fRestore;
        public bool fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref NativeRect lprc, IntPtr hbr);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PaintStruct lpPaint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hWnd, ref PaintStruct lpPaint);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    private static IntPtr SetWindowLongPtrSafe(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
        => IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
            : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    private void OnVideoClickSurfaceLoaded(object sender, RoutedEventArgs e)
    {
        ApplyNoActivateToOverlayWindow();
        HardenVideoHostWindow();
    }

    private void HardenVideoHostWindow()
    {
        VlcVideoView.ApplyTemplate();
        if (VlcVideoView.Template?.FindName("PART_PlayerHost", VlcVideoView) is not System.Windows.Interop.HwndHost host)
            return;

        var hwnd = host.Handle;
        if (hwnd == IntPtr.Zero) return;

        // Quitar WS_EX_TRANSPARENT del control Win32 "Static" de LibVLCSharp.WPF y activar recorte de hijos
        // para que jamás pinte el fondo gris/blanco del sistema (#F0F0F0) detrás o encima de Direct3D11.
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_TRANSPARENT) != 0)
        {
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle & ~WS_EX_TRANSPARENT);
        }

        var style = GetWindowLong(hwnd, GWL_STYLE);
        var desiredStyle = style | WS_CLIPCHILDREN | WS_CLIPSIBLINGS;
        if (style != desiredStyle)
        {
            SetWindowLong(hwnd, GWL_STYLE, desiredStyle);
        }

        if (_subclassedVideoHostHwnd != hwnd)
        {
            _videoHostWndProcDelegate = VideoHostWndProc;
            var fnPtr = Marshal.GetFunctionPointerForDelegate(_videoHostWndProcDelegate);
            var prev = SetWindowLongPtrSafe(hwnd, GWLP_WNDPROC, fnPtr);
            if (prev != IntPtr.Zero)
            {
                _subclassedVideoHostHwnd = hwnd;
                _prevVideoHostWndProc = prev;
            }
        }
    }

    private void SetVlcNativeHostVisible(bool visible)
    {
        VlcVideoView.ApplyTemplate();
        if (VlcVideoView.Template?.FindName("PART_PlayerHost", VlcVideoView) is System.Windows.Interop.HwndHost host)
        {
            host.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        }
    }

    private IntPtr VideoHostWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_ERASEBKGND)
        {
            if (!_isWebGlActive && wParam != IntPtr.Zero && GetClientRect(hWnd, out var rc))
            {
                FillRect(wParam, ref rc, GetStockObject(BLACK_BRUSH));
            }
            return (IntPtr)1;
        }

        if (msg == WM_PAINT)
        {
            var hdc = BeginPaint(hWnd, out var ps);
            if (!_isWebGlActive && hdc != IntPtr.Zero)
            {
                FillRect(hdc, ref ps.rcPaint, GetStockObject(BLACK_BRUSH));
            }
            EndPaint(hWnd, ref ps);
            return IntPtr.Zero;
        }

        return _prevVideoHostWndProc != IntPtr.Zero
            ? CallWindowProc(_prevVideoHostWndProc, hWnd, msg, wParam, lParam)
            : IntPtr.Zero;
    }

    private void ApplyNoActivateToOverlayWindow()
    {
        var fg = Window.GetWindow(VideoClickSurface);
        if (fg is null || ReferenceEquals(fg, this)) return;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(fg).Handle;
        if (hwnd == IntPtr.Zero) return;

        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_NOACTIVATE) == 0)
        {
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE);
        }

        if (!_overlayHookAttached)
        {
            _overlayHookAttached = true;
            System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(OverlayWndProc);
            fg.Activated += (_, _) =>
            {
                if (_isPlayerActive && IsVisible)
                {
                    Dispatcher.BeginInvoke(() => Activate());
                }
            };
        }
    }

    private IntPtr OverlayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return (IntPtr)MA_NOACTIVATE;
        }
        return IntPtr.Zero;
    }

    private IntPtr MainWindowWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CTLCOLORSTATIC)
        {
            handled = true;
            return GetStockObject(BLACK_BRUSH);
        }

        const int WM_APPCOMMAND = 0x0319;
        const int APPCOMMAND_MEDIA_NEXTTRACK = 11;
        const int APPCOMMAND_MEDIA_PREVIOUSTRACK = 12;
        const int APPCOMMAND_MEDIA_STOP = 13;
        const int APPCOMMAND_MEDIA_PLAY_PAUSE = 14;

        if (msg == WM_APPCOMMAND && _isPlayerActive)
        {
            var cmd = ((int)lParam.ToInt64() >> 16) & 0x0FFF;
            switch (cmd)
            {
                case APPCOMMAND_MEDIA_PLAY_PAUSE:
                    if ((DateTime.UtcNow - _lastSmtcPlayPauseUtc).TotalMilliseconds > 220)
                    {
                        TogglePlayPause();
                    }
                    handled = true;
                    break;
                case APPCOMMAND_MEDIA_NEXTTRACK:
                    if (HasNextEpisodeAvailable())
                    {
                        OnNextEpisodeClick(this, new RoutedEventArgs());
                    }
                    handled = true;
                    break;
                case APPCOMMAND_MEDIA_PREVIOUSTRACK:
                    SeekRelativeMs(-10_000);
                    handled = true;
                    break;
                case APPCOMMAND_MEDIA_STOP:
                    SetPlaybackPaused(true);
                    handled = true;
                    break;
            }
        }
        return IntPtr.Zero;
    }

    private LibVLC? _libVlc;
    private LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
    private Media? _currentMedia;
    private StreamMediaInput? _currentStreamInput;

    private bool _isShuttingDown;
    private bool _isDraggingSlider;
    private double _timelineDownValue = -1;
    private bool _isDraggingVolume;
    private DateTime _seekSuppressUntilUtc = DateTime.MinValue;
    private bool _isUpdatingCombos;
    private bool _tracksPopulatedForCurrentStream;
    private bool _sessionSubtitlesAttached;
    private bool _hasRenderedFirstFrame;
    private bool _spanishSubAutoSelected;
    private bool _isFullscreen;
    private bool _wasFullscreenBeforePlayer;
    private bool _isPlayerActive;
    private bool _isTransitioningEpisode;
    private bool _barsVisible = true;
    private double _currentTitleFillRatio;
    private bool _autoSkipEnabled;
    private bool _anime4kEnabled;
    private bool _isWebGlActive;
    private bool _isWebGlWarmingUp;
    private Task? _webGlSurfaceInitTask;
    private bool _webGlSurfaceReady;
    private long _webGlCurrentMs;
    private long _webGlDurationMs;
    private bool _webGlPaused;
    private CoreWebView2Environment? _webViewEnv;
    private bool _autoSkipOpeningTriggered;
    private bool _autoSkipEndingTriggered;
    private SeriesTrackPreference? _currentSeriesTrackPref;
    private CancellationTokenSource? _previewThumbCts;
    private long _lastPreviewBucketMs = -1;
    private int _speedIndex;
    private static readonly float[] PlaybackSpeeds = [1.0f, 1.25f, 1.5f, 2.0f, 0.5f, 0.75f];
    private bool _isPipMode;
    private WindowState _prePipWindowState;
    private Rect _prePipBounds;
    private double _animatedPulseRatio;
    private SessionVisualMetadata? _currentSessionMeta;
    private long _pendingResumeMs;
    private DateTime _lastHistorySaveUtc = DateTime.MinValue;
    private WindowState _prevWindowState = WindowState.Normal;
    private DateTime _lastMouseActivityUtc = DateTime.UtcNow;
    private readonly DispatcherTimer _hudTimer;
    private int _savedVolumeBeforeMute = 90;
    private readonly AniSkipService _aniSkip = new(new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) });
    private readonly DiscordRpcService _discordRpc = new();
    private readonly SmtcService _smtc = new();
    private DateTime _lastSmtcPlayPauseUtc = DateTime.MinValue;
    private AniSkipService.SkipTimestamps? _skipTimestamps;
    private string? _lastDirectStreamUrl;
    private string? _lastDirectStreamReferer;
    private int _directStreamRetryCount;
    private long _lastSeekTargetMs = -1;
    private bool _autoplayCancelledForSession;
    private bool _autoplayTriggeredForSession;
    private bool _nextEpisodePreloadedForSession;
    private bool _discordEnabled = true;
    private DateTime _lastDiscordSyncUtc = DateTime.MinValue;
    private bool _isApplyingSavedPrefs;

    public MainWindow()
    {
        InitializeComponent();
        BrowserView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0, 0, 0);

        _server.PickDownloadsDirectoryAsync = async initialDir =>
        {
            string? selected = null;
            await Dispatcher.InvokeAsync(() =>
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "Selecciona la carpeta para guardar animes offline",
                    InitialDirectory = initialDir
                };
                if (dlg.ShowDialog() == true)
                {
                    selected = dlg.FolderName;
                }
            });
            return selected;
        };

        _server.Streamer.SessionStarting += OnSessionStarting;
        _server.Streamer.StreamReady += OnStreamReady;
        _server.Streamer.DirectStreamReady += OnDirectStreamReady;
        _server.Streamer.SessionFailed += OnSessionFailed;

        _telemetryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _telemetryTimer.Tick += OnTelemetryTick;

        _cursorPollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _cursorPollTimer.Tick += OnCursorPollTick;

        _fullscreenHoverTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _fullscreenHoverTimer.Tick += OnFullscreenHoverTick;

        _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
        _hudTimer.Tick += (_, _) =>
        {
            _hudTimer.Stop();
            PlayerHudToast.Opacity = 0;
        };

        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(() =>
            {
                Core.Initialize();
                _libVlc = new LibVLC(
                    "--avcodec-hw=d3d11va",
                    "--no-avcodec-corrupt",
                    "--quiet",
                    "--no-video-title-show",
                    "--sub-autodetect-file");
                _mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(_libVlc)
                {
                    EnableHardwareDecoding = true,
                    Volume = 90
                };
            });

            VlcVideoView.MediaPlayer = _mediaPlayer;
            AttachMediaPlayerEvents(_mediaPlayer!);

            _server.Updater.UpdateReadyToRestart += () =>
            {
                Dispatcher.BeginInvoke(() => Application.Current.Shutdown());
            };
            await _server.StartAsync();
            _server.RemoteControl.CommandReceived += cmd => _ = Dispatcher.BeginInvoke(() => _ = HandleRemoteCommandAsync(cmd));
            _server.RemoteControl.ClientConnected += () => _ = Dispatcher.BeginInvoke(BroadcastRemoteState);
            _server.Updater.CheckAndApplyInBackground();

            // System Tray, Jump List y teclas multimedia (SMTC / Bluetooth)
            _tray.ShowRequested += () => Dispatcher.BeginInvoke(() =>
            {
                Show();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
            });
            _tray.PlayPauseRequested += () => Dispatcher.BeginInvoke(() =>
            {
                if (_isPlayerActive)
                {
                    TogglePlayPause();
                }
            });
            _tray.ExitRequested += () => Dispatcher.BeginInvoke(() => Close());
            _tray.Initialize();

            _ = Task.Run(async () =>
            {
                var cfg = await _server.Store.GetConfigAsync();
                _ = Dispatcher.BeginInvoke(() => WindowsTrayService.UpdateJumpList(cfg));
            });

            var mainHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (mainHwnd != IntPtr.Zero)
            {
                System.Windows.Interop.HwndSource.FromHwnd(mainHwnd)?.AddHook(MainWindowWndProc);
                InitializeSmtc(mainHwnd);
            }

            var webViewDataDir = Path.Combine(_server.Store.DataDirectory, "webview2");
            Directory.CreateDirectory(webViewDataDir);

            var webViewOpts = new CoreWebView2EnvironmentOptions("--disable-features=HardwareMediaKeyHandling");
            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: webViewDataDir,
                options: webViewOpts);
            _webViewEnv = env;

            await BrowserView.EnsureCoreWebView2Async(env);
            BrowserView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            BrowserView.CoreWebView2.Settings.IsStatusBarEnabled = false;

            // Bloqueador de anuncios y ventanas emergentes (popups) en WebView2
            BrowserView.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
            };
            BrowserView.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            BrowserView.CoreWebView2.WebResourceRequested += (_, args) =>
            {
                if (AdBlockService.IsAdUrl(args.Request.Uri))
                {
                    args.Response = BrowserView.CoreWebView2.Environment.CreateWebResourceResponse(
                        Stream.Null, 403, "Blocked", "Content-Type: text/plain");
                }
            };

            BrowserView.NavigationCompleted += (_, _) =>
            {
                SplashOverlay.Visibility = Visibility.Collapsed;
                BrowserView.Visibility = Visibility.Visible;
            };

            BrowserView.Source = new Uri(_server.BaseUrl);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            var res = MessageBox.Show(
                "AnimeW necesita Microsoft Edge WebView2 Runtime para mostrar la interfaz en Windows 10.\n\n¿Quieres abrir la página oficial de descarga ahora?",
                "AnimeW - Falta WebView2 Runtime",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res == MessageBoxResult.Yes)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "https://go.microsoft.com/fwlink/p/?LinkId=2124703",
                        UseShellExecute = true
                    });
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"No se pudo iniciar AnimeW:\n\n{ex.Message}",
                "AnimeW - Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void AttachMediaPlayerEvents(LibVLCSharp.Shared.MediaPlayer mp)
    {
        mp.Playing += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                AttachSessionSubtitlesOnce();
                PlayPauseLabel.Text = "Pausar";
                PauseIconPath.Visibility = Visibility.Visible;
                PlayIconPath.Visibility = Visibility.Collapsed;
                BroadcastRemoteState();
                SyncSmtcState(forceTimeline: true);
            });
        };

        mp.Paused += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                PlayPauseLabel.Text = "Reproducir";
                PauseIconPath.Visibility = Visibility.Collapsed;
                PlayIconPath.Visibility = Visibility.Visible;
                BroadcastRemoteState();
                SyncSmtcState(forceTimeline: true);
            });
        };

        mp.Buffering += (_, args) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_isPlayerActive)
                {
                    BufferingCard.Visibility = Visibility.Collapsed;
                    return;
                }

                var cacheRatio = Math.Clamp(args.Cache / 100.0, 0.0, 1.0);
                if (cacheRatio > _currentTitleFillRatio)
                {
                    SetTypographyFillRatio(cacheRatio);
                }

                if (args.Cache < 100f && !_hasRenderedFirstFrame)
                {
                    BufferingHeadline.Visibility = Visibility.Collapsed;
                    BufferingDetail.Visibility = Visibility.Collapsed;
                    BufferingCard.Visibility = Visibility.Visible;
                    BufferingHeadline.Text = $"Cargando buffer del capítulo ({args.Cache:0}%)...";
                }
                else if (args.Cache >= 100f)
                {
                    SetTypographyFillRatio(1.0);
                    BufferingCard.Visibility = Visibility.Collapsed;
                }
            });
        };

        mp.TimeChanged += (_, args) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_isPlayerActive)
                {
                    BufferingCard.Visibility = Visibility.Collapsed;
                    return;
                }

                if (args.Time > 0)
                {
                    _hasRenderedFirstFrame = true;
                }

                if (BufferingCard.Visibility == Visibility.Visible)
                {
                    SetTypographyFillRatio(1.0);
                    BufferingCard.Visibility = Visibility.Collapsed;
                }

                var len = mp.Length;
                if (_lastSeekTargetMs >= 0 && Math.Abs(args.Time - _lastSeekTargetMs) < 3500)
                {
                    _lastSeekTargetMs = -1;
                    _seekSuppressUntilUtc = DateTime.MinValue;
                }

                var isSuppressed = _isDraggingSlider || DateTime.UtcNow < _seekSuppressUntilUtc;
                if (!isSuppressed)
                {
                    CurrentTimeText.Text = FormatDuration(args.Time);
                }
                if (len > 0)
                {
                    TotalTimeText.Text = FormatDuration(len);
                    if (!isSuppressed)
                    {
                        TimelineSlider.Value = Math.Clamp((double)args.Time / len * 1000.0, 0, 1000);
                    }
                    SyncSmtcState();
                }

                if (!_tracksPopulatedForCurrentStream && args.Time > 300)
                {
                    PopulateAudioAndSubtitleTracks();
                }

                // Reanudación automática en el segundo exacto (estilo Continue Watching de Stremio)
                if (_pendingResumeMs > 500 && len > 0 && args.Time > 100)
                {
                    var target = Math.Min(_pendingResumeMs, Math.Max(500, len - 2000));
                    _pendingResumeMs = 0;
                    if (target > 500)
                    {
                        mp.Time = target;
                    }
                }

                // Guardar progreso cada 5 segundos en segundo plano
                if ((DateTime.UtcNow - _lastHistorySaveUtc).TotalSeconds >= 5.0 && len > 10_000)
                {
                    _lastHistorySaveUtc = DateTime.UtcNow;
                    SaveCurrentWatchProgress(args.Time, len);
                }
            });
        };

        mp.ESAdded += (_, _) =>
        {
            Dispatcher.BeginInvoke(PopulateAudioAndSubtitleTracks);
        };

        mp.EndReached += (_, _) =>
        {
            Dispatcher.BeginInvoke(async () =>
            {
                if (!_isPlayerActive) return;

                // Si LibVLC cerró prematuramente el stream HLS/HTTP antes de renderizar un solo frame, reintentar
                if (!_hasRenderedFirstFrame && _directStreamRetryCount < 2 && !string.IsNullOrWhiteSpace(_lastDirectStreamUrl))
                {
                    _directStreamRetryCount++;
                    await Task.Delay(500);
                    if (_isPlayerActive && !_hasRenderedFirstFrame && _lastDirectStreamUrl is not null)
                    {
                        PlayDirectMediaInternal(_lastDirectStreamUrl, _lastDirectStreamReferer);
                    }
                    return;
                }

                if (_hasRenderedFirstFrame && HasNextEpisodeAvailable())
                {
                    OnNextEpisodeClick(this, new RoutedEventArgs());
                }
            });
        };

        mp.EncounteredError += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_isPlayerActive) return;
                BufferingHeadline.Visibility = Visibility.Collapsed;
            BufferingDetail.Visibility = Visibility.Collapsed;
            BufferingCard.Visibility = Visibility.Visible;
                BufferingHeadline.Visibility = Visibility.Visible;
                BufferingDetail.Visibility = Visibility.Visible;
                BufferingHeadline.Text = "Error al reproducir el video";
                BufferingDetail.Text = "El servidor devolvió un formato no válido o cerró la conexión.";
            });
        };
    }

    private void OnSessionStarting(SessionVisualMetadata meta)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isPlayerActive)
            {
                _wasFullscreenBeforePlayer = _isFullscreen;
            }
            _isPlayerActive = true;
            _currentSessionMeta = meta;
            BroadcastRemoteState();
            _smtc.UpdateMetadata(
                meta.AnimeTitle,
                string.IsNullOrWhiteSpace(meta.EpisodeTitle) ? meta.EpisodeTag : meta.EpisodeTitle,
                meta.CoverImageUrl,
                meta.HasNextEpisode);
            SyncSmtcState(forceTimeline: true);
            _pendingResumeMs = meta.ResumePositionMs;
            _tracksPopulatedForCurrentStream = false;
            _sessionSubtitlesAttached = false;
            _hasRenderedFirstFrame = false;
            _lastDirectStreamUrl = null;
            _lastDirectStreamReferer = null;
            _directStreamRetryCount = 0;
            _spanishSubAutoSelected = false;
            _skipTimestamps = null;
            _autoplayCancelledForSession = false;
            _autoplayTriggeredForSession = false;
            _nextEpisodePreloadedForSession = false;
            _autoSkipOpeningTriggered = false;
            _autoSkipEndingTriggered = false;
            CancelAutoplayBtn.Visibility = Visibility.Collapsed;
            NextEpisodeOverlayLabel.Text = "Siguiente Episodio";
            _speedIndex = 0;
            SpeedLabel.Text = "1.0x";
            AudioMenuValueText.Text = "Por defecto";
            SubtitleMenuValueText.Text = "Automático";
            PlayerSettingsPanel.Visibility = Visibility.Collapsed;
            _mediaPlayer?.SetRate(1.0f);
            SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
            _ = LoadSkipTimesAsync(meta.AnimeTitle, meta.EpisodeTag, meta.EpisodeTitle);
            _ = LoadPlayerPreferencesAsync(meta.AnimeTitle);
            _currentTitleFillRatio = 0.08;
            _animatedPulseRatio = 0.08;

            var alreadyDownloaded = _server.Streamer.FindExistingDownloadedFile(meta.EpisodeTitle) is not null;
            UpdateSaveChapterProgressVisual(alreadyDownloaded, alreadyDownloaded ? 100.0 : 0.0);
            SaveChapterBtn.IsEnabled = !alreadyDownloaded;

            PlayerEpisodeTitle.Text = meta.EpisodeTitle;
            PlayerFileSubtitle.Text = "Conectando con peers en paralelo...";

            var heroTitle = string.IsNullOrWhiteSpace(meta.AnimeTitle)
                ? "CARGANDO CAPÍTULO"
                : meta.AnimeTitle.ToUpperInvariant();

            // Ajustar tamaño y tipografía expresiva propia según el nombre del anime
            var fontName = PickFontForTitle(heroTitle);
            var fontSize = heroTitle.Length > 26 ? 34.0 : heroTitle.Length > 16 ? 42.0 : 52.0;

            AnimeTitleBaseText.Text = heroTitle;
            AnimeTitleFillText.Text = heroTitle;
            AnimeTitleBaseText.FontFamily = new FontFamily(fontName);
            AnimeTitleFillText.FontFamily = new FontFamily(fontName);
            AnimeTitleBaseText.FontSize = fontSize;
            AnimeTitleFillText.FontSize = fontSize;

            ApplyAccentColor(meta.AccentColor);
            ApplyArtworkImages(meta.CoverImageUrl, meta.BannerImageUrl);
            AnimeLogoBaseImage.Visibility = Visibility.Collapsed;
            AnimeLogoFillImage.Visibility = Visibility.Collapsed;
            AnimeLogoBaseImage.Source = null;
            AnimeLogoFillImage.Source = null;
            AnimeTitleBaseText.Visibility = Visibility.Collapsed;
            AnimeTitleFillText.Visibility = Visibility.Collapsed;
            SetTypographyFillRatio(0.10);
            _ = LoadAnimeLogoAsync(meta.AnimeTitle);

            BufferingHeadline.Text = "Iniciando capítulo mientras se descarga...";
            BufferingDetail.Text = "Localizando seeds activos por DHT y Trackers UDP";

            CurrentTimeText.Text = "00:00";
            TotalTimeText.Text = "00:00";
            TimelineSlider.Value = 0;

            BrowserView.Visibility = Visibility.Collapsed;
            StopWebGlAnime4kSurface();
            VlcVideoView.Visibility = Visibility.Visible;
            BufferingHeadline.Visibility = Visibility.Collapsed;
            BufferingDetail.Visibility = Visibility.Collapsed;
            BufferingCard.Visibility = Visibility.Visible;
            PlayerTopBar.BeginAnimation(OpacityProperty, null);
            PlayerBottomBar.BeginAnimation(OpacityProperty, null);
            TopBarTransform.BeginAnimation(TranslateTransform.YProperty, null);
            BottomBarTransform.BeginAnimation(TranslateTransform.YProperty, null);
            PlayerTopBar.Opacity = 1;
            PlayerBottomBar.Opacity = 1;
            TopBarTransform.Y = 0;
            BottomBarTransform.Y = 0;
            PlayerTopBar.Visibility = Visibility.Visible;
            PlayerBottomBar.Visibility = Visibility.Visible;
            _barsVisible = true;
            NativePlayerRoot.Visibility = Visibility.Visible;
            BrowserView.Visibility = Visibility.Collapsed;
            _ = EnsureAnime4kSurfaceReadyAsync();
            VideoClickSurface.IsHitTestVisible = true;
            var fg = Window.GetWindow(VideoClickSurface);
            if (fg is not null && !ReferenceEquals(fg, this))
            {
                if (!fg.IsVisible) fg.Show();
                ApplyNoActivateToOverlayWindow();
            }
            HardenVideoHostWindow();
            Focus();
            Keyboard.Focus(NativePlayerRoot);
            _telemetryTimer.Start();
            _cursorPollTimer.Start();
        });
    }

    private void ApplyArtworkImages(string? coverUrl, string? bannerUrl)
    {
        var backdropSource = !string.IsNullOrWhiteSpace(bannerUrl) ? bannerUrl : coverUrl;
        if (!string.IsNullOrWhiteSpace(backdropSource) && Uri.TryCreate(backdropSource, UriKind.Absolute, out var bgUri))
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = bgUri;
            bmp.CacheOption = BitmapCacheOption.OnDemand;
            bmp.EndInit();
            LoadingBackdropImage.Source = bmp;
        }
        else
        {
            LoadingBackdropImage.Source = null;
        }

        if (!string.IsNullOrWhiteSpace(coverUrl) && Uri.TryCreate(coverUrl, UriKind.Absolute, out var covUri))
        {
            var covBmp = new BitmapImage();
            covBmp.BeginInit();
            covBmp.UriSource = covUri;
            covBmp.CacheOption = BitmapCacheOption.OnDemand;
            covBmp.EndInit();
            LoadingPosterImage.Source = covBmp;
            PosterFrame.Visibility = Visibility.Visible;
        }
        else
        {
            LoadingPosterImage.Source = null;
            PosterFrame.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyAccentColor(string hexColor)
    {
        try
        {
            var parsed = (Color)ColorConverter.ConvertFromString(hexColor);
            FillStopPrimary.Color = parsed;
            TitleGlowEffect.Color = parsed;
            PosterFrame.BorderBrush = new SolidColorBrush(parsed);
        }
        catch
        {
            FillStopPrimary.Color = Color.FromRgb(129, 140, 248);
            TitleGlowEffect.Color = Color.FromRgb(99, 102, 241);
        }
    }

    private static string PickFontForTitle(string title)
    {
        var hash = 0;
        foreach (var ch in title)
        {
            hash = (hash * 31) + ch;
        }
        return ExpressiveAnimeFonts[Math.Abs(hash) % ExpressiveAnimeFonts.Length];
    }

    private void OnTypographyContainerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyTypographyClip(_currentTitleFillRatio);
    }

    private void SetTypographyFillRatio(double ratio)
    {
        _currentTitleFillRatio = Math.Clamp(ratio, 0.0, 1.0);
        ApplyTypographyClip(_currentTitleFillRatio);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, BitmapImage> _logoBitmapCache = new(StringComparer.OrdinalIgnoreCase);

    private async Task LoadAnimeLogoAsync(string animeTitle)
    {
        if (string.IsNullOrWhiteSpace(animeTitle))
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isPlayerActive)
                {
                    AnimeTitleBaseText.Visibility = Visibility.Visible;
                    AnimeTitleFillText.Visibility = Visibility.Visible;
                    ApplyTypographyClip(_currentTitleFillRatio);
                }
            });
            return;
        }

        try
        {
            if (_logoBitmapCache.TryGetValue(animeTitle, out var cachedBmp))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!_isPlayerActive || !string.Equals(_currentSessionMeta?.AnimeTitle, animeTitle, StringComparison.OrdinalIgnoreCase))
                        return;

                    AnimeLogoBaseImage.Source = cachedBmp;
                    AnimeLogoFillImage.Source = cachedBmp;
                    AnimeLogoBaseImage.Visibility = Visibility.Visible;
                    AnimeLogoFillImage.Visibility = Visibility.Visible;
                    AnimeTitleBaseText.Visibility = Visibility.Collapsed;
                    AnimeTitleFillText.Visibility = Visibility.Collapsed;
                    ApplyTypographyClip(_currentTitleFillRatio);
                });
                return;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var logoUrl = await _server.Artwork.GetAnimeLogoUrlAsync(animeTitle, cts.Token);
            if (!string.IsNullOrWhiteSpace(logoUrl))
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                var bytes = await http.GetByteArrayAsync(logoUrl, cts.Token);
                if (bytes.Length > 0)
                {
                    var bmp = new BitmapImage();
                    using (var ms = new MemoryStream(bytes))
                    {
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = ms;
                        bmp.EndInit();
                    }
                    bmp.Freeze();
                    _logoBitmapCache[animeTitle] = bmp;

                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!_isPlayerActive || !string.Equals(_currentSessionMeta?.AnimeTitle, animeTitle, StringComparison.OrdinalIgnoreCase))
                            return;

                        AnimeLogoBaseImage.Source = bmp;
                        AnimeLogoFillImage.Source = bmp;
                        AnimeLogoBaseImage.Visibility = Visibility.Visible;
                        AnimeLogoFillImage.Visibility = Visibility.Visible;
                        AnimeTitleBaseText.Visibility = Visibility.Collapsed;
                        AnimeTitleFillText.Visibility = Visibility.Collapsed;
                        ApplyTypographyClip(_currentTitleFillRatio);
                    });
                    return;
                }
            }
        }
        catch
        {
        }

        // Solo mostrar tipografía de texto si no se encontró logo oficial
        await Dispatcher.InvokeAsync(() =>
        {
            if (!_isPlayerActive || !string.Equals(_currentSessionMeta?.AnimeTitle, animeTitle, StringComparison.OrdinalIgnoreCase))
                return;

            if (AnimeLogoFillImage.Visibility != Visibility.Visible)
            {
                AnimeTitleBaseText.Visibility = Visibility.Visible;
                AnimeTitleFillText.Visibility = Visibility.Visible;
                ApplyTypographyClip(_currentTitleFillRatio);
            }
        });
    }

    private void ApplyTypographyClip(double ratio)
    {
        var clamped = Math.Clamp(ratio, 0.0, 1.0);
        if (AnimeLogoFillImage.Visibility == Visibility.Visible)
        {
            var lw = AnimeLogoFillImage.ActualWidth;
            var lh = AnimeLogoFillImage.ActualHeight;
            if (lw > 0 && lh > 0)
            {
                AnimeLogoFillImage.Clip = new RectangleGeometry(new Rect(0, 0, lw * clamped, lh + 12));
            }
            return;
        }

        var width = AnimeTitleFillText.ActualWidth;
        var height = AnimeTitleFillText.ActualHeight;
        if (width <= 0 || height <= 0) return;

        AnimeTitleFillText.Clip = new RectangleGeometry(new Rect(0, 0, width * clamped, height + 12));
    }

    private void OnStreamReady(CancellableTorrentStream torrentStream, string fileName)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (!_isPlayerActive)
            {
                torrentStream.Dispose();
                return;
            }
            if (_libVlc is null || _mediaPlayer is null) return;

            _tracksPopulatedForCurrentStream = false;
            PlayerFileSubtitle.Text = fileName;
            if (_currentTitleFillRatio < 0.45)
            {
                SetTypographyFillRatio(0.45);
            }
            BufferingHeadline.Text = "Iniciando streaming en vivo...";
            BufferingDetail.Text = "Reproduciendo directamente en tiempo real sin esperar descarga completa";

            var st = _server.Streamer.GetStatus();
            if (_anime4kEnabled && st.Active && !string.IsNullOrWhiteSpace(st.StreamUrl))
            {
                torrentStream.Dispose();
                var resumeSec = _pendingResumeMs > 500 ? Math.Round(_pendingResumeMs / 1000.0, 2) : 0;
                _pendingResumeMs = 0;
                await StartWebGlAnime4kSurfaceAsync(st.StreamUrl, resumeSec, seamlessFromLibVlc: false);
                return;
            }

            var oldMedia = _currentMedia;
            var oldInput = _currentStreamInput;

            var newInput = new StreamMediaInput(torrentStream);
            var torrentOptions = new List<string>
            {
                ":file-caching=1000",
                ":network-caching=1000",
                ":live-caching=1000",
                ":clock-jitter=0",
                ":clock-synchro=0"
            };
            if (_anime4kEnabled)
            {
                torrentOptions.Add(":avcodec-hw=none");
                torrentOptions.Add(":video-filter=sharpen");
                torrentOptions.Add(":sharpen-sigma=0.60");
                torrentOptions.Add(":swscale-mode=2");
            }
            var newMedia = new Media(_libVlc, newInput, torrentOptions.ToArray());

            _currentStreamInput = newInput;
            _currentMedia = newMedia;

            await Task.Run(() =>
            {
                if (!_isPlayerActive)
                {
                    newMedia.Dispose();
                    newInput.Dispose();
                    return;
                }
                _mediaPlayer.Mute = false;
                _mediaPlayer.Play(newMedia);
                oldMedia?.Dispose();
                oldInput?.Dispose();
            });
        });
    }

    private void OnDirectStreamReady(string streamUrl, string fileName, string? referer)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isPlayerActive) return;
            if (_libVlc is null || _mediaPlayer is null) return;

            _tracksPopulatedForCurrentStream = false;
            _lastDirectStreamUrl = streamUrl;
            _lastDirectStreamReferer = referer;
            _directStreamRetryCount = 0;
            PlayerFileSubtitle.Text = fileName;
            if (_currentTitleFillRatio < 0.45)
            {
                SetTypographyFillRatio(0.45);
            }
            BufferingHeadline.Text = "Iniciando streaming web...";
            BufferingDetail.Text = "Conectando con el servidor de video";

            if (_anime4kEnabled)
            {
                var st = _server.Streamer.GetStatus();
                var proxyUrl = !string.IsNullOrWhiteSpace(st.StreamUrl) ? st.StreamUrl : streamUrl;
                var resumeSec = _pendingResumeMs > 500 ? Math.Round(_pendingResumeMs / 1000.0, 2) : 0;
                _pendingResumeMs = 0;
                _ = StartWebGlAnime4kSurfaceAsync(proxyUrl, resumeSec, seamlessFromLibVlc: false);
                return;
            }

            PlayDirectMediaInternal(streamUrl, referer);
        });
    }

    private string ResolveLocalMediaUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        if (Uri.TryCreate(url, UriKind.Absolute, out _)) return url;
        return _server.BaseUrl + (url.StartsWith('/') ? url : "/" + url);
    }

    private void PlayDirectMediaInternal(string streamUrl, string? referer)
    {
        if (_libVlc is null || _mediaPlayer is null) return;

        streamUrl = ResolveLocalMediaUrl(streamUrl);

        var oldMedia = _currentMedia;
        var oldInput = _currentStreamInput;

        var options = new List<string>
        {
            ":network-caching=3000",
            ":http-reconnect",
            ":http-user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
        };
        if (!string.IsNullOrWhiteSpace(referer))
        {
            options.Add($":http-referrer={referer}");
        }
        if (_anime4kEnabled)
        {
            options.Add(":avcodec-hw=none");
            options.Add(":video-filter=sharpen");
            options.Add(":sharpen-sigma=0.60");
            options.Add(":swscale-mode=2");
        }

        var newMedia = new Media(_libVlc, new Uri(streamUrl), options.ToArray());
        _currentStreamInput = null;
        _currentMedia = newMedia;

        _ = Task.Run(() =>
        {
            if (!_isPlayerActive)
            {
                newMedia.Dispose();
                return;
            }
            _mediaPlayer.Mute = false;
            _mediaPlayer.Play(newMedia);
            oldMedia?.Dispose();
            oldInput?.Dispose();
        });
    }

    private void OnSessionFailed(string error)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isPlayerActive) return;
            BufferingHeadline.Visibility = Visibility.Collapsed;
            BufferingDetail.Visibility = Visibility.Collapsed;
            BufferingCard.Visibility = Visibility.Visible;
            BufferingHeadline.Visibility = Visibility.Visible;
            BufferingDetail.Visibility = Visibility.Visible;
            BufferingHeadline.Text = "No se pudo iniciar el capítulo";
            BufferingDetail.Text = error;
        });
    }

    private void OnTelemetryTick(object? sender, EventArgs e)
    {
        if (!_isPlayerActive || NativePlayerRoot.Visibility != Visibility.Visible)
        {
            _telemetryTimer.Stop();
            _cursorPollTimer.Stop();
            BufferingCard.Visibility = Visibility.Collapsed;
            VlcVideoView.Visibility = Visibility.Collapsed;
            return;
        }

        var status = _server.Streamer.GetStatus();
        BroadcastRemoteState();
        if (!status.Active)
        {
            return;
        }

        var speedStr = FormatSpeed(status.DownloadSpeedBytes);
        LiveSpeedText.Text = speedStr;
        LivePeersText.Text = $"{status.Seeds} Seeds · {status.Leechs} Peers";
        LiveDownloadPctText.Text = _server.Streamer.IsSavingAsDownload
            ? $"Guardando: {status.ActiveFileProgress:0.0}%"
            : $"Stream en vivo: {status.ActiveFileProgress:0.0}%";

        if (_server.Streamer.IsSavingAsDownload)
        {
            UpdateSaveChapterProgressVisual(true, status.ActiveFileProgress);
        }
        else if (!SaveChapterBtn.IsEnabled && _server.Streamer.FindExistingDownloadedFile(PlayerEpisodeTitle.Text) is null)
        {
            UpdateSaveChapterProgressVisual(false, 0.0);
            SaveChapterBtn.IsEnabled = true;
        }

        if (BufferingCard.Visibility == Visibility.Visible)
        {
            var target = status.HasMetadata
                ? status.Seeds > 0 || status.DownloadSpeedBytes > 0 ? 0.90 : 0.48
                : 0.28;

            if (_animatedPulseRatio < target)
            {
                _animatedPulseRatio = Math.Min(target, _animatedPulseRatio + 0.03);
                if (_animatedPulseRatio > _currentTitleFillRatio)
                {
                    SetTypographyFillRatio(_animatedPulseRatio);
                }
            }

            BufferingDetail.Text = status.HasMetadata
                ? $"Streaming en vivo · {status.Seeds} Seeds ({status.AvailablePeers} disp.) · {speedStr}"
                : $"Conectando con peers · {status.AvailablePeers} encontrados";
        }

        var videoFiles = status.Files.Where(f => f.IsVideo).ToList();
        if (videoFiles.Count > 1)
        {
            EpisodePickerGroup.Visibility = Visibility.Visible;
            if (EpisodeCombo.Items.Count != videoFiles.Count)
            {
                _isUpdatingCombos = true;
                EpisodeCombo.ItemsSource = videoFiles
                    .Select(f => new EpisodeOption(f.Index, f.Name))
                    .ToList();
                EpisodeCombo.DisplayMemberPath = nameof(EpisodeOption.Display);
                EpisodeCombo.SelectedValuePath = nameof(EpisodeOption.Index);
                EpisodeCombo.SelectedValue = status.ActiveFileIndex;
                _isUpdatingCombos = false;
            }
        }
        else
        {
            EpisodePickerGroup.Visibility = Visibility.Collapsed;
        }

        // Detección de siguiente episodio y aviso en pantalla cuando queda < 90s (estilo Netflix/Crunchyroll)
        var len = _isWebGlActive ? _webGlDurationMs : (_mediaPlayer?.Length ?? 0);
        var pos = _isWebGlActive ? _webGlCurrentMs : (_mediaPlayer?.Time ?? 0);
        var isPlayingNow = _isWebGlActive ? !_webGlPaused : (_mediaPlayer?.IsPlaying == true);
        var remainingMs = len - pos;
        var hasNext = HasNextEpisodeAvailable();

        NextEpisodeBarBtn.Visibility = hasNext ? Visibility.Visible : Visibility.Collapsed;

        // Pre-carga del siguiente episodio en segundo plano (~2 min antes de terminar)
        if (hasNext && len > 180_000 && remainingMs > 0 && remainingMs <= 120_000 && !_nextEpisodePreloadedForSession)
        {
            _nextEpisodePreloadedForSession = true;
            var nextEp = _currentSessionMeta?.NextEpisodes?.FirstOrDefault();
            var nextTorrent = !string.IsNullOrWhiteSpace(nextEp?.TorrentUrl) ? nextEp.TorrentUrl : _currentSessionMeta?.NextEpisodeTorrentUrl;
            var nextMagnet = !string.IsNullOrWhiteSpace(nextEp?.MagnetUri) ? nextEp.MagnetUri : _currentSessionMeta?.NextEpisodeMagnetUri;
            var nextWeb = !string.IsNullOrWhiteSpace(nextEp?.WebStreamPageUrl) ? nextEp.WebStreamPageUrl : _currentSessionMeta?.NextEpisodeWebStreamPageUrl;
            _ = Task.Run(async () =>
            {
                var cfg = await _server.Store.GetConfigAsync();
                if (!cfg.PreloadNextEpisodeEnabled) return;
                await _server.Streamer.PreloadNextEpisodeAsync(nextTorrent, nextMagnet, nextWeb);
            });
        }

        if (hasNext && len > 180_000 && remainingMs > 0 && remainingMs <= 90_000)
        {
            if (remainingMs <= 6_000 && !_autoplayCancelledForSession)
            {
                var countSec = Math.Max(1, (int)Math.Ceiling(remainingMs / 1000.0));
                NextEpisodeOverlayLabel.Text = $"Siguiente en {countSec}s...";
                NextEpisodeOverlayTime.Text = "";
                CancelAutoplayBtn.Visibility = Visibility.Visible;

                if (remainingMs <= 850 && !_autoplayTriggeredForSession && !_isTransitioningEpisode)
                {
                    _autoplayTriggeredForSession = true;
                    OnNextEpisodeClick(this, new RoutedEventArgs());
                }
            }
            else
            {
                var remSec = Math.Max(0, (int)(remainingMs / 1000));
                NextEpisodeOverlayLabel.Text = "Siguiente Episodio";
                NextEpisodeOverlayTime.Text = $"({remSec}s)";
                CancelAutoplayBtn.Visibility = Visibility.Collapsed;
            }
            NextEpisodeOverlayContainer.Visibility = Visibility.Visible;
        }
        else
        {
            NextEpisodeOverlayContainer.Visibility = Visibility.Collapsed;
            CancelAutoplayBtn.Visibility = Visibility.Collapsed;
        }

        if (PlayerStatsPanel.Visibility == Visibility.Visible)
        {
            UpdatePlayerTechnicalStats(status);
        }

        if (_discordEnabled && isPlayingNow && _currentSessionMeta is { } dMeta &&
            (DateTime.UtcNow - _lastDiscordSyncUtc).TotalSeconds >= 14)
        {
            _lastDiscordSyncUtc = DateTime.UtcNow;
            _discordRpc.UpdateWatching(dMeta.AnimeTitle, dMeta.EpisodeTag ?? dMeta.EpisodeTitle, dMeta.CoverImageUrl, pos, len);
        }

        UpdateSkipIntroOverlay(pos, len);

        if ((DateTime.UtcNow - _lastMouseActivityUtc).TotalSeconds > 2.5 &&
            isPlayingNow &&
            !_isDraggingSlider &&
            PlayerSettingsPanel.Visibility != Visibility.Visible &&
            BufferingCard.Visibility != Visibility.Visible)
        {
            HideBarsAnimated();
            if (_isFullscreen)
            {
                Mouse.OverrideCursor = Cursors.None;
            }
        }
    }

    /// <summary>
    /// Agrega como slaves los subtítulos que vienen dentro del torrent. LibVLC los
    /// lista como pistas SPU normales, así el combo de subtítulos ya los muestra.
    /// </summary>
    private void AttachSessionSubtitlesOnce()
    {
        if (_sessionSubtitlesAttached || _mediaPlayer is null || _server is null)
        {
            return;
        }

        _sessionSubtitlesAttached = true;
        try
        {
            var tracks = _server.Streamer.GetStatus().SubtitleTracks;
            if (tracks.Count == 0)
            {
                return;
            }

            var baseUrl = _server.BaseUrl.TrimEnd('/');
            foreach (var track in tracks)
            {
                if (string.IsNullOrWhiteSpace(track.Url))
                {
                    continue;
                }

                var url = track.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? track.Url
                    : baseUrl + (track.Url.StartsWith('/') ? track.Url : "/" + track.Url);

                _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, url, select: false);
            }

            // LibVLC carga los slaves en segundo plano; refrescar el combo después.
            Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await Task.Delay(1500);
                    PopulateAudioAndSubtitleTracks();
                }
                catch
                {
                }
            });
        }
        catch
        {
        }
    }

    private void PopulateAudioAndSubtitleTracks()
    {
        if (_mediaPlayer is null) return;

        var audioDesc = _mediaPlayer.AudioTrackDescription;
        var spuDesc = _mediaPlayer.SpuDescription;

        if ((audioDesc is null || audioDesc.Length == 0) && (spuDesc is null || spuDesc.Length == 0))
        {
            return;
        }

        _isUpdatingCombos = true;
        try
        {
            if (audioDesc is not null && audioDesc.Length > 0)
            {
                if (!string.IsNullOrWhiteSpace(_currentSeriesTrackPref?.AudioTrackName))
                {
                    var preferredAudio = audioDesc.FirstOrDefault(t =>
                        t.Id != -1 &&
                        string.Equals(t.Name, _currentSeriesTrackPref.AudioTrackName, StringComparison.OrdinalIgnoreCase));
                    if (preferredAudio.Id > 0 && _mediaPlayer.AudioTrack != preferredAudio.Id)
                    {
                        _mediaPlayer.SetAudioTrack(preferredAudio.Id);
                    }
                }

                var audioItems = audioDesc.Select(t => new TrackOption(t.Id, t.Name)).ToList();
                AudioTrackCombo.ItemsSource = audioItems;
                AudioTrackCombo.DisplayMemberPath = nameof(TrackOption.Name);
                AudioTrackCombo.SelectedValuePath = nameof(TrackOption.Id);
                AudioTrackCombo.SelectedValue = _mediaPlayer.AudioTrack;
            }

            if (spuDesc is not null && spuDesc.Length > 0)
            {
                if (!_spanishSubAutoSelected)
                {
                    if (!string.IsNullOrWhiteSpace(_currentSeriesTrackPref?.SubtitleTrackName))
                    {
                        var preferredSub = spuDesc.FirstOrDefault(t =>
                            string.Equals(t.Name, _currentSeriesTrackPref.SubtitleTrackName, StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrEmpty(preferredSub.Name))
                        {
                            _mediaPlayer.SetSpu(preferredSub.Id);
                            _spanishSubAutoSelected = true;
                        }
                    }

                    if (!_spanishSubAutoSelected)
                    {
                        TryAutoSelectSpanishSubtitle(_mediaPlayer, spuDesc);
                    }
                }

                var subItems = spuDesc.Select(t => new TrackOption(t.Id, t.Name)).ToList();
                SubtitleTrackCombo.ItemsSource = subItems;
                SubtitleTrackCombo.DisplayMemberPath = nameof(TrackOption.Name);
                SubtitleTrackCombo.SelectedValuePath = nameof(TrackOption.Id);
                SubtitleTrackCombo.SelectedValue = _mediaPlayer.Spu;
            }

            _tracksPopulatedForCurrentStream = true;
        }
        finally
        {
            _isUpdatingCombos = false;
            RefreshPlayerSettingsMenuLabels();
        }
    }

    private void TryAutoSelectSpanishSubtitle(LibVLCSharp.Shared.MediaPlayer mp, LibVLCSharp.Shared.Structures.TrackDescription[] spuDesc)
    {
        var candidates = spuDesc.Where(t => t.Id != -1 && !string.IsNullOrWhiteSpace(t.Name)).ToList();
        if (candidates.Count == 0) return;

        string[] primaryPatterns = ["español", "espanol", "latino", "latin", "es-419", "es-es", "castellano", "spanish", "spa"];
        string[] shortPatterns = ["[es]", "(es)", " es "];

        foreach (var pattern in primaryPatterns)
        {
            var match = candidates.FirstOrDefault(t => t.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase));
            if (match.Id > 0)
            {
                mp.SetSpu(match.Id);
                _spanishSubAutoSelected = true;
                return;
            }
        }

        foreach (var pattern in shortPatterns)
        {
            var match = candidates.FirstOrDefault(t =>
                t.Name.Equals("es", StringComparison.OrdinalIgnoreCase) ||
                t.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase));
            if (match.Id > 0)
            {
                mp.SetSpu(match.Id);
                _spanishSubAutoSelected = true;
                return;
            }
        }
    }

    private async void OnBackToCatalogClick(object sender, RoutedEventArgs e)
    {
        await ExitNativePlayerAsync();
    }

    private Task EnsureAnime4kSurfaceReadyAsync()
    {
        return _webGlSurfaceInitTask ??= InitAnime4kSurfaceCoreAsync();
    }

    private async Task InitAnime4kSurfaceCoreAsync()
    {
        try
        {
            if (Anime4kWebView.Visibility == Visibility.Collapsed)
            {
                Anime4kWebView.Visibility = Visibility.Hidden;
            }
            await Anime4kWebView.EnsureCoreWebView2Async(_webViewEnv);
            Anime4kWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Anime4kWebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            Anime4kWebView.CoreWebView2.WebMessageReceived += OnAnime4kSurfaceMessageReceived;

            var tcs = new TaskCompletionSource<bool>();
            void OnNav(object? s, CoreWebView2NavigationCompletedEventArgs args)
            {
                Anime4kWebView.NavigationCompleted -= OnNav;
                _webGlSurfaceReady = args.IsSuccess;
                tcs.TrySetResult(args.IsSuccess);
            }
            Anime4kWebView.NavigationCompleted += OnNav;
            Anime4kWebView.Source = new Uri($"http://127.0.0.1:{_server.Port}/a4k-surface.html");
            await tcs.Task;
        }
        catch
        {
            _webGlSurfaceInitTask = null;
        }
    }

    private async Task StartWebGlAnime4kSurfaceAsync(string streamUrl, double posSeconds, bool seamlessFromLibVlc)
    {
        if (!_isPlayerActive || string.IsNullOrWhiteSpace(streamUrl)) return;

        streamUrl = ResolveLocalMediaUrl(streamUrl);

        await EnsureAnime4kSurfaceReadyAsync();
        if (!_isPlayerActive || !_webGlSurfaceReady || Anime4kWebView.CoreWebView2 is null) return;

        var rate = PlaybackSpeeds[_speedIndex];
        var vol = (int)Math.Round(VolumeSlider.Value);

        _webGlPaused = false;
        _webGlCurrentMs = (long)(posSeconds * 1000);
        Anime4kWebView.Visibility = Visibility.Visible;

        if (seamlessFromLibVlc)
        {
            // Mantener LibVLC reproduciendo encima (PART_PlayerHost visible) hasta que llegue first_frame de WebGL (0ms parpadeo negro)
            _isWebGlWarmingUp = true;
        }
        else
        {
            _isWebGlWarmingUp = false;
            _isWebGlActive = true;
            SetVlcNativeHostVisible(false);
            await Task.Run(() =>
            {
                _server.Streamer.CancelActiveRead();
                _mediaPlayer?.Stop();
            });
            UpdatePlayPauseIcon(isPlaying: true);
        }

        var urlJson = System.Text.Json.JsonSerializer.Serialize(streamUrl);
        var posStr = posSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var rateStr = rate.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var mutedStr = seamlessFromLibVlc ? "true" : "false";
        var shaderStr = _anime4kEnabled ? "true" : "false";
        _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync(
            $"window.a4kLoad && window.a4kLoad({urlJson}, {posStr}, {rateStr}, {vol}, {mutedStr}, {shaderStr});");
    }

    private void UpdatePlayPauseIcon(bool isPlaying)
    {
        PauseIconPath.Visibility = isPlaying ? Visibility.Visible : Visibility.Collapsed;
        PlayIconPath.Visibility = isPlaying ? Visibility.Collapsed : Visibility.Visible;
    }

    private void StopWebGlAnime4kSurface()
    {
        _isWebGlActive = false;
        _isWebGlWarmingUp = false;
        SetVlcNativeHostVisible(true);
        if (_webGlSurfaceReady)
        {
            Anime4kWebView.Visibility = Visibility.Hidden;
            if (Anime4kWebView.CoreWebView2 is not null)
            {
                _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync("window.a4kStop && window.a4kStop();");
            }
        }
    }

    private void OnAnime4kSurfaceMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!_isWebGlActive && !_isWebGlWarmingUp) return;
        try
        {
            var raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrWhiteSpace(raw)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;

            if (type == "first_frame")
            {
                var curSec = root.TryGetProperty("currentTime", out var cEl) && cEl.TryGetDouble(out var dCur) ? dCur : 0;
                var durSec = root.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dDur) ? dDur : 0;
                if (curSec > 0) _webGlCurrentMs = (long)(curSec * 1000);
                if (durSec > 0)
                {
                    _webGlDurationMs = (long)(durSec * 1000);
                    TotalTimeText.Text = FormatDuration(_webGlDurationMs);
                }

                var wasWarmingUp = _isWebGlWarmingUp;
                _isWebGlWarmingUp = false;
                _isWebGlActive = true;
                _hasRenderedFirstFrame = true;

                // Ocultar HWND nativo de LibVLC en el instante exacto en que el frame WebGL ya está dibujado
                SetVlcNativeHostVisible(false);
                BufferingCard.Visibility = Visibility.Collapsed;
                UpdatePlayPauseIcon(isPlaying: true);

                var vol = (int)Math.Round(VolumeSlider.Value);
                _ = Anime4kWebView.CoreWebView2?.ExecuteScriptAsync($"window.a4kUnmute && window.a4kUnmute({vol});");

                if (wasWarmingUp)
                {
                    _ = Task.Run(() =>
                    {
                        _server.Streamer.CancelActiveRead();
                        _mediaPlayer?.Stop();
                    });
                }
            }
            else if (type == "timeupdate")
            {
                if (!_isWebGlActive) return;
                var curSec = root.TryGetProperty("currentTime", out var cEl) && cEl.TryGetDouble(out var dCur) ? dCur : 0;
                var durSec = root.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dDur) ? dDur : 0;
                var paused = root.TryGetProperty("paused", out var pEl) && pEl.ValueKind == System.Text.Json.JsonValueKind.True;

                _webGlCurrentMs = (long)(curSec * 1000);
                if (durSec > 0) _webGlDurationMs = (long)(durSec * 1000);
                _webGlPaused = paused;

                if (!_isDraggingSlider && _webGlDurationMs > 0)
                {
                    CurrentTimeText.Text = FormatDuration(_webGlCurrentMs);
                    TotalTimeText.Text = FormatDuration(_webGlDurationMs);
                    TimelineSlider.Value = Math.Clamp((double)_webGlCurrentMs / _webGlDurationMs * 1000.0, 0, 1000);
                }
                UpdatePlayPauseIcon(!paused);
                SyncSmtcState();

                if ((DateTime.UtcNow - _lastHistorySaveUtc).TotalSeconds >= 5.0 && _webGlDurationMs > 10_000)
                {
                    _lastHistorySaveUtc = DateTime.UtcNow;
                    SaveCurrentWatchProgress(_webGlCurrentMs, _webGlDurationMs);
                }
            }
            else if (type == "ready")
            {
                var durSec = root.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dDur) ? dDur : 0;
                if (durSec > 0)
                {
                    _webGlDurationMs = (long)(durSec * 1000);
                    TotalTimeText.Text = FormatDuration(_webGlDurationMs);
                }
            }
            else if (type == "state")
            {
                if (!_isWebGlActive) return;
                var paused = root.TryGetProperty("paused", out var pEl) && pEl.ValueKind == System.Text.Json.JsonValueKind.True;
                _webGlPaused = paused;
                UpdatePlayPauseIcon(!paused);
                SyncSmtcState(forceTimeline: true);
            }
            else if (type == "ended")
            {
                if (!_isWebGlActive) return;
                if (HasNextEpisodeAvailable() && !_autoplayCancelledForSession && !_autoplayTriggeredForSession && !_isTransitioningEpisode)
                {
                    _autoplayTriggeredForSession = true;
                    OnNextEpisodeClick(this, new RoutedEventArgs());
                }
            }
            else if (type == "error")
            {
                var wasWarmingUp = _isWebGlWarmingUp;
                var curSec = root.TryGetProperty("currentTime", out var cEl) && cEl.TryGetDouble(out var dCur) ? dCur : 0;
                StopWebGlAnime4kSurface();
                if (!wasWarmingUp)
                {
                    var url = _lastDirectStreamUrl ?? _server.Streamer.GetStatus().StreamUrl;
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        if (curSec > 0.5) _pendingResumeMs = (long)(curSec * 1000);
                        PlayDirectMediaInternal(url, _lastDirectStreamUrl is not null ? _lastDirectStreamReferer : null);
                    }
                }
                ShowHudToast("Formato MKV/códec reproducido con filtro nativo");
            }
        }
        catch { }
    }

    private void SaveCurrentWatchProgress(long posMs, long durMs)
    {
        var meta = _currentSessionMeta;
        if (meta is null || string.IsNullOrWhiteSpace(meta.HistoryKey) || posMs < 3000)
        {
            return;
        }

        var entry = new WatchHistoryItem
        {
            Key = meta.HistoryKey,
            Title = meta.EpisodeTitle,
            AnimeTitle = meta.AnimeTitle,
            EpisodeTag = meta.EpisodeTag,
            CoverImageUrl = meta.CoverImageUrl,
            BannerImageUrl = meta.BannerImageUrl,
            AccentColor = meta.AccentColor,
            TorrentUrl = meta.TorrentUrl,
            MagnetUri = meta.MagnetUri,
            WebStreamPageUrl = meta.WebStreamPageUrl,
            DirectStreamUrl = meta.DirectStreamUrl,
            PositionMs = posMs,
            DurationMs = durMs
        };

        _ = _server.Store.UpsertWatchProgressAsync(entry);
    }

    private async Task ExitNativePlayerAsync(bool keepStreamSession = false)
    {
        _isPlayerActive = false;
        _telemetryTimer.Stop();
        _cursorPollTimer.Stop();
        BroadcastRemoteState();
        SyncSmtcState(forceTimeline: true);

        // 1. Ocultar inmediatamente todas las capas de video, barras flotantes y buffering para que no se queden pegadas
        PlayerTopBar.BeginAnimation(OpacityProperty, null);
        PlayerBottomBar.BeginAnimation(OpacityProperty, null);
        PlayerTopBar.Visibility = Visibility.Collapsed;
        PlayerBottomBar.Visibility = Visibility.Collapsed;
        _barsVisible = false;
        BufferingCard.Visibility = Visibility.Collapsed;
        VideoClickSurface.IsHitTestVisible = false;
        var fg = Window.GetWindow(VideoClickSurface);
        if (fg is not null && !ReferenceEquals(fg, this) && fg.IsVisible)
        {
            fg.Hide();
        }
        VlcVideoView.Visibility = Visibility.Collapsed;
        NativePlayerRoot.Visibility = Visibility.Collapsed;
        SeekbarPreviewBox.Opacity = 0;
        PlayerHudToast.Opacity = 0;
        NextEpisodeOverlayContainer.Visibility = Visibility.Collapsed;
        SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
        PlayerSettingsPanel.Visibility = Visibility.Collapsed;
        PlayerStatsPanel.Visibility = Visibility.Collapsed;
        StatsToggleLabel.Text = "OFF";
        StatsToggleLabel.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
        _discordRpc.Clear();
        BrowserView.Visibility = Visibility.Visible;
        Focus();

        if (_isPipMode)
        {
            SetPipMode(false);
        }

        if (_isFullscreen && !_wasFullscreenBeforePlayer)
        {
            SetFullscreen(false);
        }
        _wasFullscreenBeforePlayer = false;

        if (_isWebGlActive && _webGlDurationMs > 10_000 && _webGlCurrentMs > 3000)
        {
            SaveCurrentWatchProgress(_webGlCurrentMs, _webGlDurationMs);
        }
        else if (_mediaPlayer is not null && _mediaPlayer.Length > 10_000 && _mediaPlayer.Time > 3000)
        {
            SaveCurrentWatchProgress(_mediaPlayer.Time, _mediaPlayer.Length);
        }

        StopWebGlAnime4kSurface();

        // Avisar a la interfaz web para que actualice al instante la fila "Continuar Viendo" estilo Stremio Board
        if (BrowserView.CoreWebView2 is not null)
        {
            _ = BrowserView.CoreWebView2.ExecuteScriptAsync("window.refreshAppConfig && window.refreshAppConfig();");
        }

        var mp = _mediaPlayer;
        var oldMedia = _currentMedia;
        var oldInput = _currentStreamInput;
        _currentMedia = null;
        _currentStreamInput = null;

        await Task.Run(async () =>
        {
            try
            {
                // Desbloquear cualquier Read() pendiente en LibVLC antes de detener el MediaPlayer
                _server.Streamer.CancelActiveRead();
                mp?.Stop();
                if (!keepStreamSession)
                {
                    if (_server.Streamer.IsSavingAsDownload && _server.Streamer.GetStatus().ActiveFileProgress < 99.9)
                    {
                        await _server.Streamer.DetachPlaybackToBackgroundDownloadAsync();
                    }
                    else
                    {
                        await _server.Streamer.StopSessionAsync();
                    }
                }
                oldMedia?.Dispose();
                oldInput?.Dispose();
            }
            catch
            {
            }
        });
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void TogglePlayPause()
    {
        if (_isWebGlActive && _webGlSurfaceReady && Anime4kWebView.CoreWebView2 is not null)
        {
            _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync("window.a4kTogglePlay && window.a4kTogglePlay();");
            TriggerCenterPlayPauseEffect(_webGlPaused);
            return;
        }
        if (_mediaPlayer is null) return;
        var willPlay = !_mediaPlayer.IsPlaying;
        if (willPlay)
        {
            _mediaPlayer.Play();
            _mediaPlayer.Mute = false;
        }
        else
        {
            _mediaPlayer.Mute = true;
            _mediaPlayer.SetPause(true);
        }
        TriggerCenterPlayPauseEffect(willPlay);
    }

    private void OnRewindClick(object sender, RoutedEventArgs e) => SeekRelativeMs(-10_000);

    private void OnForwardClick(object sender, RoutedEventArgs e) => SeekRelativeMs(10_000);

    private void SeekRelativeMs(long deltaMs)
    {
        if (_isWebGlActive && _webGlDurationMs > 0 && Anime4kWebView.CoreWebView2 is not null)
        {
            var targetMs = Math.Clamp(_webGlCurrentMs + deltaMs, 0, Math.Max(0, _webGlDurationMs - 500));
            _webGlCurrentMs = targetMs;
            CurrentTimeText.Text = FormatDuration(targetMs);
            TimelineSlider.Value = Math.Clamp((double)targetMs / _webGlDurationMs * 1000.0, 0, 1000);
            var secStr = (targetMs / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync($"window.a4kSeek && window.a4kSeek({secStr});");
            return;
        }
        if (_mediaPlayer is null || _mediaPlayer.Length <= 0) return;
        var baseTime = _lastSeekTargetMs >= 0 && DateTime.UtcNow < _seekSuppressUntilUtc
            ? _lastSeekTargetMs
            : _mediaPlayer.Time;
        var target = Math.Clamp(baseTime + deltaMs, 0, _mediaPlayer.Length - 500);
        _lastSeekTargetMs = target;
        _seekSuppressUntilUtc = DateTime.UtcNow.AddMilliseconds(2200);
        CurrentTimeText.Text = FormatDuration(target);
        TimelineSlider.Value = Math.Clamp((double)target / _mediaPlayer.Length * 1000.0, 0, 1000);
        _mediaPlayer.Time = target;
    }

    private void UpdateTimelineValueFromMouse(MouseEventArgs e)
    {
        var sliderWidth = TimelineSlider.ActualWidth;
        if (sliderWidth <= 0) return;

        var pos = e.GetPosition(TimelineSlider);
        var ratio = Math.Clamp(pos.X / sliderWidth, 0.0, 1.0);
        TimelineSlider.Value = ratio * 1000.0;
    }

    private void CommitTimelineSeek()
    {
        if (_isWebGlActive && _webGlDurationMs > 0 && Anime4kWebView.CoreWebView2 is not null)
        {
            var ratio = Math.Clamp(TimelineSlider.Value / 1000.0, 0.0, 1.0);
            var targetMs = Math.Clamp((long)(ratio * _webGlDurationMs), 0, Math.Max(0, _webGlDurationMs - 500));
            _webGlCurrentMs = targetMs;
            CurrentTimeText.Text = FormatDuration(targetMs);
            var secStr = (targetMs / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync($"window.a4kSeek && window.a4kSeek({secStr});");
            return;
        }
        if (_mediaPlayer is not null && _mediaPlayer.Length > 0)
        {
            var ratio = Math.Clamp(TimelineSlider.Value / 1000.0, 0.0, 1.0);
            var targetMs = Math.Clamp((long)(ratio * _mediaPlayer.Length), 0, Math.Max(0, _mediaPlayer.Length - 500));
            _lastSeekTargetMs = targetMs;
            _seekSuppressUntilUtc = DateTime.UtcNow.AddMilliseconds(2200);
            CurrentTimeText.Text = FormatDuration(targetMs);
            _mediaPlayer.Time = targetMs;
        }
    }

    private void OnTimelineMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSlider = true;
        TimelineSlider.CaptureMouse();
        UpdateTimelineValueFromMouse(e);
        _timelineDownValue = TimelineSlider.Value;
        if (_mediaPlayer is not null && _mediaPlayer.Length > 0)
        {
            CurrentTimeText.Text = FormatDuration((long)((TimelineSlider.Value / 1000.0) * _mediaPlayer.Length));
        }
        e.Handled = true;
    }

    private void SetVolumeFromMouse(MouseEventArgs e)
    {
        var w = VolumeSlider.ActualWidth;
        if (w <= 0) return;
        var pos = e.GetPosition(VolumeSlider);
        var ratio = Math.Clamp(pos.X / w, 0.0, 1.0);
        VolumeSlider.Value = ratio * 100.0;
    }

    private void OnVolumeMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingVolume = true;
        SetVolumeFromMouse(e);
        e.Handled = true;
    }

    private void OnVolumeMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            _isDraggingVolume = true;
            SetVolumeFromMouse(e);
        }
        else if (_isDraggingVolume)
        {
            _isDraggingVolume = false;
        }
    }

    private void OnVolumeMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingVolume)
        {
            SetVolumeFromMouse(e);
            _isDraggingVolume = false;
        }
        e.Handled = true;
    }

    private void OnVolumeMouseLeave(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _isDraggingVolume = false;
        }
    }

    private void OnTimelineMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingSlider) return;

        UpdateTimelineValueFromMouse(e);
        _isDraggingSlider = false;
        if (TimelineSlider.IsMouseCaptured)
        {
            TimelineSlider.ReleaseMouseCapture();
        }
        CommitTimelineSeek();
        e.Handled = true;
    }

    private void OnTimelineLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDraggingSlider)
        {
            if (Math.Abs(TimelineSlider.Value - _timelineDownValue) > 1.5)
            {
                CommitTimelineSeek();
            }
            _isDraggingSlider = false;
        }
    }

    private void OnTimelineMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            _isDraggingSlider = true;
            UpdateTimelineValueFromMouse(e);
            if (_mediaPlayer is not null && _mediaPlayer.Length > 0)
            {
                CurrentTimeText.Text = FormatDuration((long)((TimelineSlider.Value / 1000.0) * _mediaPlayer.Length));
            }
        }
        else if (_isDraggingSlider)
        {
            if (Math.Abs(TimelineSlider.Value - _timelineDownValue) > 1.5)
            {
                CommitTimelineSeek();
            }
            _isDraggingSlider = false;
        }

        if (_mediaPlayer is null || _mediaPlayer.Length <= 0) return;

        var sliderWidth = TimelineSlider.ActualWidth;
        if (sliderWidth <= 0) return;

        var pos = e.GetPosition(TimelineSlider);
        var ratio = Math.Clamp(pos.X / sliderWidth, 0.0, 1.0);
        var hoverMs = (long)(ratio * _mediaPlayer.Length);

        SeekbarPreviewTimeText.Text = FormatDuration(hoverMs);
        var sliderOriginX = TimelineSlider.TranslatePoint(new Point(0, 0), PlayerBottomBar).X;
        var boxHalfW = SeekbarPreviewImage.Visibility == Visibility.Visible ? 90.0 : 28.0;
        var maxX = Math.Max(8.0, PlayerBottomBar.ActualWidth - (boxHalfW * 2) - 8.0);
        SeekbarPreviewTransform.X = Math.Clamp(sliderOriginX + pos.X - boxHalfW, 8.0, maxX);
        SeekbarPreviewBox.Opacity = 1;

        // Solo generar miniaturas con FFmpeg si el archivo local ya está 100% descargado (no atacar streams en vivo)
        var localPath = _server.Streamer.ActiveFileFullPath;
        var st = _server.Streamer.GetStatus();
        var isFullyLocal = !string.IsNullOrWhiteSpace(localPath) &&
                           File.Exists(localPath) &&
                           (!st.Active || st.ActiveFileProgress >= 99.9);

        if (isFullyLocal && ToolLocatorService.HasFfmpeg)
        {
            var bucket = hoverMs / 2000;
            if (bucket != _lastPreviewBucketMs)
            {
                _lastPreviewBucketMs = bucket;
                _previewThumbCts?.Cancel();
                var cts = new CancellationTokenSource();
                _previewThumbCts = cts;
                var cacheKey = _currentSessionMeta?.HistoryKey ?? localPath!;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(120, cts.Token);
                        var thumbPath = await _server.Ffmpeg.GetOrGenerateThumbnailAsync(localPath!, hoverMs / 1000.0, cacheKey, cts.Token);
                        if (!string.IsNullOrWhiteSpace(thumbPath) && File.Exists(thumbPath) && !cts.IsCancellationRequested)
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                if (cts.IsCancellationRequested || SeekbarPreviewBox.Opacity <= 0.01) return;
                                var bmp = new BitmapImage();
                                bmp.BeginInit();
                                bmp.CacheOption = BitmapCacheOption.OnLoad;
                                bmp.UriSource = new Uri(thumbPath);
                                bmp.EndInit();
                                SeekbarPreviewImage.Source = bmp;
                                SeekbarPreviewImage.Visibility = Visibility.Visible;
                            });
                        }
                    }
                    catch { }
                }, cts.Token);
            }
        }
        else
        {
            SeekbarPreviewImage.Visibility = Visibility.Collapsed;
        }
    }

    private void OnTimelineMouseLeave(object sender, MouseEventArgs e)
    {
        _previewThumbCts?.Cancel();
        _lastPreviewBucketMs = -1;
        SeekbarPreviewImage.Visibility = Visibility.Collapsed;
        SeekbarPreviewBox.Opacity = 0;
    }

    private void OnTimelineValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var activeLen = _isWebGlActive ? _webGlDurationMs : (_mediaPlayer?.Length ?? 0);
        if (_isDraggingSlider && activeLen > 0)
        {
            var previewMs = (long)((TimelineSlider.Value / 1000.0) * activeLen);
            CurrentTimeText.Text = FormatDuration(previewMs);
        }
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var vol = (int)Math.Round(VolumeSlider.Value);
        if (_mediaPlayer is not null)
        {
            _mediaPlayer.Volume = vol;
        }
        if (_isWebGlActive && _webGlSurfaceReady && Anime4kWebView.CoreWebView2 is not null)
        {
            _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync($"window.a4kSetVolume && window.a4kSetVolume({vol});");
        }
        if (_isPlayerActive && !_isApplyingSavedPrefs)
        {
            _ = _server.Store.SavePlayerVolumeAndSpeedAsync(vol, null);
        }
        BroadcastRemoteState();
    }

    private async void OnEpisodeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingCombos || EpisodeCombo.SelectedValue is not int idx) return;
        StopWebGlAnime4kSurface();
        _tracksPopulatedForCurrentStream = false;
        _hasRenderedFirstFrame = false;
        _spanishSubAutoSelected = false;
        SetTypographyFillRatio(0.20);
        BufferingCard.Visibility = Visibility.Visible;
        BufferingHeadline.Text = "Cambiando de capítulo...";
        await _server.Streamer.SelectFileAsync(idx);
    }

    private static string CleanTrackDisplayName(string? rawName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return fallback;
        var trimmed = rawName.Trim();
        if (string.Equals(trimmed, "Disable", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Disabled", StringComparison.OrdinalIgnoreCase))
        {
            return "Desactivados";
        }
        return trimmed;
    }

    private void RefreshPlayerSettingsMenuLabels()
    {
        if (AudioTrackCombo.SelectedItem is TrackOption aOpt)
            AudioMenuValueText.Text = CleanTrackDisplayName(aOpt.Name, "Por defecto");
        else if (AudioTrackCombo.Items.Count == 0)
            AudioMenuValueText.Text = "Única";

        if (SubtitleTrackCombo.SelectedItem is TrackOption sOpt)
            SubtitleMenuValueText.Text = CleanTrackDisplayName(sOpt.Name, "Automático");
        else if (SubtitleTrackCombo.Items.Count == 0)
            SubtitleMenuValueText.Text = "Integrados / Sin subs";
    }

    private void OnPlayerGearClick(object sender, RoutedEventArgs e)
    {
        ShowBarsOnActivity();
        RefreshPlayerSettingsMenuLabels();
        PlayerSettingsPanel.Visibility = PlayerSettingsPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnCycleAudioMenuClick(object sender, RoutedEventArgs e)
    {
        if (AudioTrackCombo.Items.Count <= 1)
        {
            ShowHudToast("Este capítulo tiene una sola pista de audio");
            return;
        }
        CycleAudioTrack();
        RefreshPlayerSettingsMenuLabels();
    }

    private void OnCycleSubtitleMenuClick(object sender, RoutedEventArgs e)
    {
        if (SubtitleTrackCombo.Items.Count <= 1)
        {
            ShowHudToast("No hay pistas opcionales (puedes cargar un .SRT/.ASS)");
            return;
        }
        CycleSubtitleTrack();
        RefreshPlayerSettingsMenuLabels();
    }

    private void OnSubDelayMinusClick(object sender, RoutedEventArgs e) => AdjustSubtitleDelayMs(-500);

    private void OnSubDelayPlusClick(object sender, RoutedEventArgs e) => AdjustSubtitleDelayMs(500);

    private void OnAudioTrackSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingCombos || _mediaPlayer is null || AudioTrackCombo.SelectedValue is not int id) return;
        _mediaPlayer.SetAudioTrack(id);
        RefreshPlayerSettingsMenuLabels();
        if (AudioTrackCombo.SelectedItem is TrackOption opt && !string.IsNullOrWhiteSpace(_currentSessionMeta?.AnimeTitle))
        {
            _ = _server.Store.SaveSeriesTrackPreferenceAsync(_currentSessionMeta.AnimeTitle, opt.Name, null);
        }
    }

    private void OnSubtitleTrackSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingCombos || _mediaPlayer is null || SubtitleTrackCombo.SelectedValue is not int id) return;
        _mediaPlayer.SetSpu(id);
        RefreshPlayerSettingsMenuLabels();
        if (SubtitleTrackCombo.SelectedItem is TrackOption opt && !string.IsNullOrWhiteSpace(_currentSessionMeta?.AnimeTitle))
        {
            _ = _server.Store.SaveSeriesTrackPreferenceAsync(_currentSessionMeta.AnimeTitle, null, opt.Name);
        }
    }

    private async Task LoadPlayerPreferencesAsync(string? animeTitle)
    {
        try
        {
            var cfg = await _server.Store.GetConfigAsync();
            SeriesTrackPreference? seriesPref = null;
            if (!string.IsNullOrWhiteSpace(animeTitle) && cfg.SeriesTrackPreferences is not null)
            {
                var cleanKey = AnimeArtworkService.ExtractCleanAnimeTitle(animeTitle).Trim();
                if (!cfg.SeriesTrackPreferences.TryGetValue(cleanKey, out seriesPref))
                {
                    cfg.SeriesTrackPreferences.TryGetValue(animeTitle.Trim(), out seriesPref);
                }
            }

            await Dispatcher.InvokeAsync(() =>
            {
                _isApplyingSavedPrefs = true;
                try
                {
                    _autoSkipEnabled = cfg.AutoSkipIntroOutro;
                    _anime4kEnabled = cfg.Anime4KEnabled;
                    _discordEnabled = cfg.DiscordRichPresenceEnabled;
                    _currentSeriesTrackPref = seriesPref;
                    AutoSkipLabel.Text = _autoSkipEnabled ? "ON" : "OFF";
                    AutoSkipLabel.Foreground = new SolidColorBrush(_autoSkipEnabled ? Color.FromRgb(52, 211, 153) : Color.FromRgb(148, 163, 184));
                    UpdateAnime4kUi();
                    ApplyNativeAnime4kFilter();

                    var prefVol = Math.Clamp(cfg.PreferredVolume, 0, 100);
                    VolumeSlider.Value = prefVol;
                    if (_mediaPlayer is not null) _mediaPlayer.Volume = prefVol;

                    var prefSpeed = (float)Math.Clamp(cfg.PreferredPlaybackSpeed <= 0 ? 1.0 : cfg.PreferredPlaybackSpeed, 0.5, 2.0);
                    var foundIdx = Array.FindIndex(PlaybackSpeeds, s => Math.Abs(s - prefSpeed) < 0.05f);
                    _speedIndex = foundIdx >= 0 ? foundIdx : 0;
                    var appliedRate = PlaybackSpeeds[_speedIndex];
                    SpeedLabel.Text = $"{appliedRate:0.##}x";
                    _mediaPlayer?.SetRate(appliedRate);
                }
                finally
                {
                    _isApplyingSavedPrefs = false;
                }
            });
        }
        catch { }
    }

    private async void OnAutoSkipToggleClick(object sender, RoutedEventArgs e)
    {
        _autoSkipEnabled = !_autoSkipEnabled;
        AutoSkipLabel.Text = _autoSkipEnabled ? "ON" : "OFF";
        AutoSkipLabel.Foreground = new SolidColorBrush(_autoSkipEnabled ? Color.FromRgb(52, 211, 153) : Color.FromRgb(148, 163, 184));
        ShowHudToast(_autoSkipEnabled ? "Auto-Skip de Intro/Ending activado" : "Auto-Skip desactivado");
        await _server.Store.SetAutoSkipIntroOutroAsync(_autoSkipEnabled);
    }

    private void UpdateAnime4kUi()
    {
        var activeColor = Color.FromRgb(56, 189, 248);
        var mutedColor = Color.FromRgb(148, 163, 184);
        Anime4kLabel.Text = _anime4kEnabled ? "ON" : "OFF";
        Anime4kLabel.Foreground = new SolidColorBrush(_anime4kEnabled ? activeColor : mutedColor);
        NormalAnime4kBtnText.Text = _anime4kEnabled ? "Anime4K: ON" : "Anime4K: OFF";
        NormalAnime4kBtnText.Foreground = new SolidColorBrush(_anime4kEnabled ? Color.FromRgb(224, 242, 254) : Color.FromRgb(203, 213, 225));
        NormalAnime4kBtn.BorderBrush = new SolidColorBrush(_anime4kEnabled ? activeColor : Color.FromRgb(71, 85, 105));
    }

    private void ApplyNativeAnime4kFilter()
    {
        if (_mediaPlayer is null) return;
        try
        {
            _mediaPlayer.SetAdjustInt(VideoAdjustOption.Enable, _anime4kEnabled ? 1 : 0);
            _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Contrast, _anime4kEnabled ? 1.04f : 1.0f);
            _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Saturation, _anime4kEnabled ? 1.04f : 1.0f);
        }
        catch { }
    }

    private void ReloadCurrentMediaForAnime4k(long resumeMs)
    {
        if (!_isPlayerActive || _libVlc is null || _mediaPlayer is null) return;

        var url = _lastDirectStreamUrl;
        var referer = _lastDirectStreamReferer;
        if (string.IsNullOrWhiteSpace(url))
        {
            var st = _server.Streamer.GetStatus();
            if (st.Active && !string.IsNullOrWhiteSpace(st.StreamUrl))
            {
                url = st.StreamUrl;
                referer = null;
            }
        }

        if (string.IsNullOrWhiteSpace(url)) return;

        if (resumeMs > 500)
        {
            _pendingResumeMs = resumeMs;
        }
        PlayDirectMediaInternal(url, referer);
    }

    private async void OnAnime4kToggleClick(object sender, RoutedEventArgs e)
    {
        _anime4kEnabled = !_anime4kEnabled;
        UpdateAnime4kUi();
        ApplyNativeAnime4kFilter();
        await _server.Store.SetAnime4KEnabledAsync(_anime4kEnabled);

        if (_isPlayerActive)
        {
            if (_isWebGlActive && _webGlSurfaceReady && Anime4kWebView.CoreWebView2 is not null)
            {
                // Conmutación instantánea en 0ms sin recargar stream ni parpadeo negro
                var flag = _anime4kEnabled ? "true" : "false";
                _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync($"window.a4kSetShader && window.a4kSetShader({flag});");
            }
            else if (_anime4kEnabled && !_isWebGlWarmingUp)
            {
                var st = _server.Streamer.GetStatus();
                var proxyUrl = !string.IsNullOrWhiteSpace(st.StreamUrl) ? st.StreamUrl : _lastDirectStreamUrl;
                if (!string.IsNullOrWhiteSpace(proxyUrl))
                {
                    var posSeconds = _mediaPlayer is not null && _mediaPlayer.Time > 0
                        ? Math.Round(_mediaPlayer.Time / 1000.0, 2)
                        : 0;
                    await StartWebGlAnime4kSurfaceAsync(proxyUrl, posSeconds, seamlessFromLibVlc: true);
                }
            }
            else if (!_anime4kEnabled && _isWebGlWarmingUp)
            {
                StopWebGlAnime4kSurface();
            }
        }

        ShowHudToast(_anime4kEnabled ? "Anime4K WebGL: ACTIVADO" : "Anime4K WebGL: DESACTIVADO");
    }

    private void OnSpeedCycleClick(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer is null) return;
        _speedIndex = (_speedIndex + 1) % PlaybackSpeeds.Length;
        var rate = PlaybackSpeeds[_speedIndex];
        _mediaPlayer.SetRate(rate);
        if (_isWebGlActive && _webGlSurfaceReady && Anime4kWebView.CoreWebView2 is not null)
        {
            var rateStr = rate.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync($"window.a4kSetRate && window.a4kSetRate({rateStr});");
        }
        SpeedLabel.Text = $"{rate:0.##}x";
        ShowHudToast($"Velocidad: {rate:0.##}x");
        _ = _server.Store.SavePlayerVolumeAndSpeedAsync(null, rate);
    }

    private void OnCancelAutoplayClick(object sender, RoutedEventArgs e)
    {
        _autoplayCancelledForSession = true;
        CancelAutoplayBtn.Visibility = Visibility.Collapsed;
        NextEpisodeOverlayLabel.Text = "Siguiente Episodio";
        ShowHudToast("Autoplay cancelado para este capítulo");
    }

    private void OnStatsToggleClick(object sender, RoutedEventArgs e)
    {
        var show = PlayerStatsPanel.Visibility != Visibility.Visible;
        PlayerStatsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        StatsToggleLabel.Text = show ? "ON" : "OFF";
        StatsToggleLabel.Foreground = new SolidColorBrush(show ? Color.FromRgb(56, 189, 248) : Color.FromRgb(148, 163, 184));
        if (show)
        {
            UpdatePlayerTechnicalStats(_server.Streamer.GetStatus());
        }
    }

    private async void OnOpenExternalPlayerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var cfg = await _server.Store.GetConfigAsync();
            if (_server.Streamer.OpenInExternalPlayer(cfg.CustomPlayerPath))
            {
                PlayerSettingsPanel.Visibility = Visibility.Collapsed;
                return;
            }

            MessageBox.Show(
                this,
                "El capítulo todavía no está listo o no se encontró VLC/mpv instalado.",
                "AnimeW",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "AnimeW", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnScreenshotClick(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer is null || !_isPlayerActive) return;
        try
        {
            var picsRoot = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            var targetDir = Path.Combine(picsRoot, "AnimeW");
            Directory.CreateDirectory(targetDir);
            var safeSeries = string.Join("_", (_currentSessionMeta?.AnimeTitle ?? "AnimeW").Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
            if (string.IsNullOrWhiteSpace(safeSeries)) safeSeries = "AnimeW";
            var fileName = $"{safeSeries}_{DateTime.Now:yyyyMMdd_HHmmss}.png";
            var fullPath = Path.Combine(targetDir, fileName);

            var ok = _mediaPlayer.TakeSnapshot(0, fullPath, 0, 0);
            ShowHudToast(ok ? $"Captura guardada en Imágenes\\AnimeW\\{fileName}" : "No se pudo capturar el fotograma actual");
        }
        catch (Exception ex)
        {
            ShowHudToast($"Error en captura: {ex.Message}");
        }
    }

    private static string DecodeFourCc(uint codec)
    {
        if (codec == 0) return "N/A";
        Span<char> chars =
        [
            (char)(codec & 0xFF),
            (char)((codec >> 8) & 0xFF),
            (char)((codec >> 16) & 0xFF),
            (char)((codec >> 24) & 0xFF)
        ];
        return new string(chars).Trim('\0', ' ').ToUpperInvariant();
    }

    private void UpdatePlayerTechnicalStats(StreamSessionStatus status)
    {
        if (_mediaPlayer is null) return;

        var resStr = "Detectando...";
        var vCodec = "N/A";
        var fpsStr = "";
        var aInfo = "N/A";

        try
        {
            var tracks = _mediaPlayer.Media?.Tracks;
            if (tracks is not null)
            {
                foreach (var t in tracks)
                {
                    if (t.TrackType == TrackType.Video)
                    {
                        vCodec = DecodeFourCc(t.Codec);
                        var w = t.Data.Video.Width;
                        var h = t.Data.Video.Height;
                        if (w > 0 && h > 0) resStr = $"{w}×{h}";
                        if (t.Data.Video.FrameRateDen > 0 && t.Data.Video.FrameRateNum > 0)
                        {
                            var fps = (double)t.Data.Video.FrameRateNum / t.Data.Video.FrameRateDen;
                            fpsStr = $" @ {fps:0.##} fps";
                        }
                    }
                    else if (t.TrackType == TrackType.Audio && aInfo == "N/A")
                    {
                        aInfo = $"{DecodeFourCc(t.Codec)} · {t.Data.Audio.Channels}ch · {t.Data.Audio.Rate / 1000.0:0.#} kHz";
                    }
                }
            }
        }
        catch { }

        var bitrateStr = "—";
        var droppedStr = "0";
        try
        {
            if (_mediaPlayer.Media?.Statistics is { } st)
            {
                if (st.DemuxBitrate > 0)
                    bitrateStr = $"{st.DemuxBitrate * 8.0:0.2} Mbps";
                droppedStr = $"{st.LostPictures} perdidos / {st.DisplayedPictures} mostrados";
            }
        }
        catch { }

        var p2pInfo = status.HasMetadata
            ? $"{FormatSpeed(status.DownloadSpeedBytes)} · {status.Seeds} seeds ({status.ActiveFileProgress:0.0}%)"
            : "Stream directo HTTP/Local";

        PlayerStatsText.Text =
            $"Video   : {resStr} · {vCodec}{fpsStr}\n" +
            $"Audio   : {aInfo}\n" +
            $"Bitrate : {bitrateStr} (Frames: {droppedStr})\n" +
            $"Red/P2P : {p2pInfo}";
    }

    private void OnPipToggleClick(object sender, RoutedEventArgs e)
    {
        SetPipMode(!_isPipMode);
    }

    private void SetPipMode(bool enable)
    {
        if (_isPipMode == enable) return;
        _isPipMode = enable;

        if (enable)
        {
            if (_isFullscreen) SetFullscreen(false);
            _prePipWindowState = WindowState;
            _prePipBounds = WindowState == WindowState.Maximized && RestoreBounds != Rect.Empty
                ? RestoreBounds
                : new Rect(Left, Top, Width, Height);

            MinWidth = 320;
            MinHeight = 180;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            Topmost = true;

            var work = SystemParameters.WorkArea;
            Width = 460;
            Height = 260;
            Left = work.Right - Width - 20;
            Top = work.Bottom - Height - 20;

            PipLabel.Text = "Restaurar";
            ShowHudToast("Modo Mini Reproductor (PiP) activado");
            UpdateLayout();
        }
        else
        {
            Topmost = false;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            MinWidth = 980;
            MinHeight = 620;

            if (_prePipBounds.Width > 200 && _prePipBounds.Height > 150)
            {
                Left = _prePipBounds.Left;
                Top = _prePipBounds.Top;
                Width = Math.Max(MinWidth, _prePipBounds.Width);
                Height = Math.Max(MinHeight, _prePipBounds.Height);
            }

            PipLabel.Text = "Mini";
            ShowHudToast("Ventana restaurada");

            var targetState = _prePipWindowState == WindowState.Minimized ? WindowState.Normal : _prePipWindowState;
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (targetState == WindowState.Maximized)
                {
                    WindowState = WindowState.Maximized;
                }
                InvalidateMeasure();
                InvalidateArrange();
                UpdateLayout();
            });
        }
    }

    private void OnLoadExternalSubtitleClick(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer is null) return;
        var dlg = new OpenFileDialog
        {
            Title = "Seleccionar archivo de subtítulos",
            Filter = "Subtítulos (*.srt;*.ass;*.ssa;*.vtt)|*.srt;*.ass;*.ssa;*.vtt|Todos los archivos (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            var fileUri = new Uri(dlg.FileName).AbsoluteUri;
            _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, fileUri, true);
            Dispatcher.InvokeAsync(PopulateAudioAndSubtitleTracks, DispatcherPriority.Background);
        }
    }

    private void OnSaveChapterClick(object sender, RoutedEventArgs e)
    {
        if (!SaveChapterBtn.IsEnabled) return;
        _server.Streamer.MarkCurrentSessionForDownload();
        UpdateSaveChapterProgressVisual(true, 0.0);
        SaveChapterBtn.IsEnabled = false;
        Focus();
    }

    private void UpdateSaveChapterProgressVisual(bool isSaving, double progressPct)
    {
        if (!isSaving)
        {
            SaveChapterIcon.Visibility = Visibility.Visible;
            SaveChapterProgressRing.Visibility = Visibility.Collapsed;
            SaveChapterBtn.ToolTip = "Guardar este capítulo en tu carpeta de descargas mientras lo ves";
            return;
        }

        SaveChapterIcon.Visibility = Visibility.Collapsed;
        SaveChapterProgressRing.Visibility = Visibility.Visible;

        var clamped = Math.Clamp(progressPct, 0.0, 100.0);
        var rounded = (int)Math.Round(clamped);
        var isDone = clamped >= 99.9;

        SaveChapterPctText.Text = $"{rounded}%";
        SaveChapterPctText.FontSize = rounded >= 100 ? 7.2 : 8.2;
        SaveChapterBtn.ToolTip = isDone
            ? "Capítulo descargado (100%)"
            : $"Descargando capítulo: {clamped:0.0}%";

        var arcColor = isDone
            ? Color.FromRgb(0x10, 0xB9, 0x81)
            : Color.FromRgb(0xFF, 0x9F, 0x43);
        SaveChapterProgressArc.Stroke = new SolidColorBrush(arcColor);
        SaveChapterPctText.Foreground = new SolidColorBrush(isDone
            ? Color.FromRgb(0x6E, 0xE7, 0xB7)
            : Color.FromRgb(0xF8, 0xFA, 0xFC));

        const double cx = 14.0;
        const double cy = 14.0;
        const double r = 11.5;

        if (clamped <= 0.1)
        {
            SaveChapterProgressArc.Data = Geometry.Empty;
        }
        else if (clamped >= 99.9)
        {
            SaveChapterProgressArc.Data = new EllipseGeometry(new System.Windows.Point(cx, cy), r, r);
        }
        else
        {
            var angleRad = (clamped / 100.0) * 2.0 * Math.PI;
            var startX = cx;
            var startY = cy - r;
            var endX = cx + r * Math.Sin(angleRad);
            var endY = cy - r * Math.Cos(angleRad);
            var isLargeArc = clamped > 50.0;

            var figure = new PathFigure
            {
                StartPoint = new System.Windows.Point(startX, startY),
                IsClosed = false,
                IsFilled = false
            };
            figure.Segments.Add(new ArcSegment(
                new System.Windows.Point(endX, endY),
                new System.Windows.Size(r, r),
                0,
                isLargeArc,
                SweepDirection.Clockwise,
                true));

            var geom = new PathGeometry();
            geom.Figures.Add(figure);
            SaveChapterProgressArc.Data = geom;
        }
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => SetFullscreen(!_isFullscreen);

    private void OnVideoDoubleClick(object sender, MouseButtonEventArgs e) => SetFullscreen(!_isFullscreen);

    private void OnVideoSurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        ShowBarsOnActivity();
        if (PlayerSettingsPanel.Visibility == Visibility.Visible)
        {
            PlayerSettingsPanel.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }
        if (e.ClickCount == 2)
        {
            SetFullscreen(!_isFullscreen);
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 1 && _mediaPlayer is not null)
        {
            TogglePlayPause();
            Focus();
            Keyboard.Focus(NativePlayerRoot);
            e.Handled = true;
        }
    }

    private void TriggerCenterPlayPauseEffect(bool isPlay)
    {
        CenterPlayIcon.Visibility = isPlay ? Visibility.Visible : Visibility.Collapsed;
        CenterPauseIcon.Visibility = isPlay ? Visibility.Collapsed : Visibility.Visible;

        var dur = TimeSpan.FromMilliseconds(420);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0.85, 0.0, dur) { EasingFunction = ease };
        var scale = new DoubleAnimation(0.88, 1.24, dur) { EasingFunction = ease };

        CenterPlayPauseFeedback.BeginAnimation(OpacityProperty, fade);
        CenterFeedbackScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        CenterFeedbackScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void OnPlayerMouseMove(object sender, MouseEventArgs e) => ShowBarsOnActivity();

    private void OnCursorPollTick(object? sender, EventArgs e)
    {
        if (!_isPlayerActive || NativePlayerRoot.Visibility != Visibility.Visible || !IsActive)
            return;

        if (Mouse.LeftButton == MouseButtonState.Pressed)
            return;

        if (!GetCursorPos(out var pt))
            return;

        var moved = Math.Abs(pt.X - _lastCursorScreenPos.X) > 2 || Math.Abs(pt.Y - _lastCursorScreenPos.Y) > 2;
        _lastCursorScreenPos = pt;

        var inHotZone = false;
        if (NativePlayerRoot.ActualWidth > 0 && NativePlayerRoot.ActualHeight > 0)
        {
            var local = NativePlayerRoot.PointFromScreen(new Point(pt.X, pt.Y));
            var w = NativePlayerRoot.ActualWidth;
            var h = NativePlayerRoot.ActualHeight;

            if (local.X >= 0 && local.X <= w && local.Y >= 0 && local.Y <= h)
            {
                var nearTop = local.Y <= 72;
                var nearBottom = local.Y >= h - 108;
                inHotZone = nearTop || nearBottom;
            }
        }

        if (moved || inHotZone)
        {
            ShowBarsOnActivity();
        }
    }

    private void ShowBarsOnActivity()
    {
        _lastMouseActivityUtc = DateTime.UtcNow;
        if (Mouse.OverrideCursor != null)
        {
            Mouse.OverrideCursor = null;
        }
        if (!_barsVisible)
        {
            _barsVisible = true;
            AnimateBars(show: true);
        }
    }

    private void HideBarsAnimated()
    {
        if (_barsVisible)
        {
            _barsVisible = false;
            AnimateBars(show: false);
        }
    }

    private void AnimateBars(bool show)
    {
        var dur = TimeSpan.FromMilliseconds(160);
        var ease = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };

        PlayerTopBar.IsHitTestVisible = show;
        PlayerBottomBar.IsHitTestVisible = show;

        var topY = new DoubleAnimation(show ? 0 : -56, dur) { EasingFunction = ease };
        var botY = new DoubleAnimation(show ? 0 : 92, dur) { EasingFunction = ease };
        var fade = new DoubleAnimation(show ? 1.0 : 0.0, dur) { EasingFunction = ease };

        TopBarTransform.BeginAnimation(TranslateTransform.YProperty, topY);
        BottomBarTransform.BeginAnimation(TranslateTransform.YProperty, botY);
        PlayerTopBar.BeginAnimation(OpacityProperty, fade);
        PlayerBottomBar.BeginAnimation(OpacityProperty, fade);
    }

    private void SetFullscreen(bool enable)
    {
        _isFullscreen = enable;
        if (NativePlayerRoot.Visibility == Visibility.Visible)
        {
            ShowBarsOnActivity();
        }

        if (enable)
        {
            _prevWindowState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            FullscreenLabel.Text = "Salir Pantalla Completa";
            EnsureFullscreenTopBarWindow();
            _fullscreenHoverTimer.Start();
        }
        else
        {
            Mouse.OverrideCursor = null;
            _fullscreenHoverTimer.Stop();
            SetFullscreenTopBarVisible(false, immediate: true);
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _prevWindowState == WindowState.Minimized ? WindowState.Normal : _prevWindowState;
            if (NativePlayerRoot.Visibility == Visibility.Visible)
            {
                ShowBarsOnActivity();
            }
            FullscreenLabel.Text = "Pantalla Completa";
        }
    }

    private void EnsureFullscreenTopBarWindow()
    {
        if (_fullscreenTopBarWindow is not null)
        {
            return;
        }

        var exitBtn = CreateFullscreenOverlayButton(
            tooltip: "Salir de pantalla completa (F11)",
            pathData: "M9,4 V9 H4 M15,4 V9 H20 M9,20 V15 H4 M15,20 V15 H20",
            hoverBackground: Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF),
            onClick: () => SetFullscreen(false));

        var closeBtn = CreateFullscreenOverlayButton(
            tooltip: "Cerrar AnimeW",
            pathData: "M6,6 L18,18 M18,6 L6,18",
            hoverBackground: Color.FromRgb(0xDC, 0x26, 0x26),
            onClick: Close);
        closeBtn.Margin = new Thickness(4, 0, 0, 0);

        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        stack.Children.Add(exitBtn);
        stack.Children.Add(closeBtn);

        _fullscreenTopBarTransform = new TranslateTransform(0, -18);
        _fullscreenTopBarPill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x10, 0x13, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6, 4, 6, 4),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransform = _fullscreenTopBarTransform,
            Child = stack
        };

        _fullscreenTopBarWindow = new Window
        {
            Owner = this,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Width = 104,
            Height = 46,
            Content = _fullscreenTopBarPill
        };
    }

    private static Button CreateFullscreenOverlayButton(string tooltip, string pathData, Color hoverBackground, Action onClick)
    {
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "Bd";
        borderFactory.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));

        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenterFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenterFactory);

        var hoverTrigger = new Trigger { Property = IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(hoverBackground), "Bd"));

        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        template.Triggers.Add(hoverTrigger);

        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            StrokeThickness = 2.1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform
        };

        var btn = new Button
        {
            Width = 36,
            Height = 32,
            Focusable = false,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Template = template,
            Content = icon
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void OnFullscreenHoverTick(object? sender, EventArgs e)
    {
        if (!_isFullscreen || !IsVisible || WindowState == WindowState.Minimized || _isShuttingDown)
        {
            SetFullscreenTopBarVisible(false, immediate: true);
            return;
        }

        if (!IsActive && !(_fullscreenTopBarWindow?.IsActive ?? false))
        {
            SetFullscreenTopBarVisible(false);
            return;
        }

        if (!GetCursorPos(out var pt))
        {
            return;
        }

        var local = PointFromScreen(new Point(pt.X, pt.Y));
        var inHorizontalBounds = local.X >= 0 && local.X <= ActualWidth;
        var inTopTrigger = inHorizontalBounds && local.Y >= 0 && local.Y <= 14;
        var inKeepAliveZone = _fullscreenTopBarVisible &&
                              inHorizontalBounds &&
                              local.Y >= 0 &&
                              (local.Y <= 44 || (local.Y <= 60 && local.X >= ActualWidth - 140));

        SetFullscreenTopBarVisible(inTopTrigger || inKeepAliveZone);
    }

    private void SetFullscreenTopBarVisible(bool show, bool immediate = false)
    {
        if (_fullscreenTopBarWindow is null || _fullscreenTopBarPill is null || _fullscreenTopBarTransform is null)
        {
            return;
        }

        if (show)
        {
            var source = PresentationSource.FromVisual(this);
            var toDip = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var topLeftDip = toDip.Transform(PointToScreen(new Point(0, 0)));
            _fullscreenTopBarWindow.Left = topLeftDip.X + ActualWidth - _fullscreenTopBarWindow.Width - 14;
            _fullscreenTopBarWindow.Top = topLeftDip.Y + 8;

            if (!_fullscreenTopBarWindow.IsVisible)
            {
                _fullscreenTopBarWindow.Show();
            }
        }

        if (_fullscreenTopBarVisible == show && !immediate)
        {
            return;
        }

        _fullscreenTopBarVisible = show;
        _fullscreenTopBarPill.IsHitTestVisible = show;

        if (immediate)
        {
            _fullscreenTopBarPill.BeginAnimation(OpacityProperty, null);
            _fullscreenTopBarTransform.BeginAnimation(TranslateTransform.YProperty, null);
            _fullscreenTopBarPill.Opacity = show ? 1.0 : 0.0;
            _fullscreenTopBarTransform.Y = show ? 0 : -18;
            if (!show && _fullscreenTopBarWindow.IsVisible)
            {
                _fullscreenTopBarWindow.Hide();
            }
            return;
        }

        var dur = TimeSpan.FromMilliseconds(150);
        var ease = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };
        var fade = new DoubleAnimation(show ? 1.0 : 0.0, dur) { EasingFunction = ease };
        var slide = new DoubleAnimation(show ? 0 : -18, dur) { EasingFunction = ease };

        if (!show)
        {
            fade.Completed += (_, _) =>
            {
                if (!_fullscreenTopBarVisible && _fullscreenTopBarWindow?.IsVisible == true)
                {
                    _fullscreenTopBarWindow.Hide();
                }
            };
        }

        _fullscreenTopBarPill.BeginAnimation(OpacityProperty, fade);
        _fullscreenTopBarTransform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            SetFullscreen(!_isFullscreen);
            e.Handled = true;
            return;
        }

        if (NativePlayerRoot.Visibility != Visibility.Visible)
        {
            return;
        }

        ShowBarsOnActivity();

        switch (e.Key)
        {
            case Key.Space:
                OnPlayPauseClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Left:
                SeekRelativeMs(-10_000);
                ShowHudToast("-10s");
                e.Handled = true;
                break;
            case Key.Right:
                SeekRelativeMs(10_000);
                ShowHudToast("+10s");
                e.Handled = true;
                break;
            case Key.Up:
                AdjustVolume(5);
                e.Handled = true;
                break;
            case Key.Down:
                AdjustVolume(-5);
                e.Handled = true;
                break;
            case Key.M:
                ToggleMute();
                e.Handled = true;
                break;
            case Key.N:
                if (HasNextEpisodeAvailable())
                {
                    OnNextEpisodeClick(this, new RoutedEventArgs());
                }
                e.Handled = true;
                break;
            case Key.S:
                CycleSubtitleTrack();
                e.Handled = true;
                break;
            case Key.A:
                CycleAudioTrack();
                e.Handled = true;
                break;
            case Key.P:
                OnPipToggleClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.C:
                OnScreenshotClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.I:
                OnStatsToggleClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.G:
            case Key.OemComma:
                AdjustSubtitleDelayMs(-500);
                e.Handled = true;
                break;
            case Key.H:
            case Key.OemPeriod:
                AdjustSubtitleDelayMs(500);
                e.Handled = true;
                break;
            case Key.F11:
            case Key.F:
                SetFullscreen(!_isFullscreen);
                e.Handled = true;
                break;
            case Key.Escape:
                if (_isFullscreen)
                {
                    SetFullscreen(false);
                }
                else
                {
                    await ExitNativePlayerAsync();
                }
                e.Handled = true;
                break;
        }
    }

    private void AdjustVolume(int delta)
    {
        if (_mediaPlayer is null) return;
        var v = Math.Clamp(_mediaPlayer.Volume + delta, 0, 100);
        _mediaPlayer.Volume = v;
        VolumeSlider.Value = v;
        ShowHudToast($"Volumen: {v}%");
    }

    private void ToggleMute()
    {
        if (_mediaPlayer is null) return;
        if (_mediaPlayer.Volume > 0)
        {
            _savedVolumeBeforeMute = _mediaPlayer.Volume;
            _mediaPlayer.Volume = 0;
            VolumeSlider.Value = 0;
            ShowHudToast("Silenciado");
        }
        else
        {
            var target = _savedVolumeBeforeMute > 0 ? _savedVolumeBeforeMute : 80;
            _mediaPlayer.Volume = target;
            VolumeSlider.Value = target;
            ShowHudToast($"Volumen: {target}%");
        }
        BroadcastRemoteState();
    }

    private void CycleSubtitleTrack()
    {
        if (_mediaPlayer is null || SubtitleTrackCombo.Items.Count <= 1) return;
        var curIdx = SubtitleTrackCombo.SelectedIndex;
        var nextIdx = (curIdx + 1) % SubtitleTrackCombo.Items.Count;
        SubtitleTrackCombo.SelectedIndex = nextIdx;
        if (SubtitleTrackCombo.SelectedItem is TrackOption opt)
        {
            ShowHudToast($"Subtítulo: {opt.Name}");
        }
    }

    private void CycleAudioTrack()
    {
        if (_mediaPlayer is null || AudioTrackCombo.Items.Count <= 1) return;
        var curIdx = AudioTrackCombo.SelectedIndex;
        var nextIdx = (curIdx + 1) % AudioTrackCombo.Items.Count;
        AudioTrackCombo.SelectedIndex = nextIdx;
        if (AudioTrackCombo.SelectedItem is TrackOption opt)
        {
            ShowHudToast($"Audio: {opt.Name}");
        }
    }

    private void AdjustSubtitleDelayMs(long deltaMs)
    {
        if (_mediaPlayer is null) return;
        var nextUs = _mediaPlayer.SpuDelay + (deltaMs * 1000L);
        _mediaPlayer.SetSpuDelay(nextUs);
        var sec = nextUs / 1_000_000.0;
        ShowHudToast($"Desfase subs: {sec:+0.0;-0.0;0.0}s");
    }

    private void ShowHudToast(string text)
    {
        PlayerHudToastText.Text = text;
        PlayerHudToast.Opacity = 1;
        _hudTimer.Stop();
        _hudTimer.Start();
    }

    private void OnVideoMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mediaPlayer is null) return;
        var delta = e.Delta > 0 ? 5 : -5;
        AdjustVolume(delta);
        ShowBarsOnActivity();
        e.Handled = true;
    }

    private bool HasNextEpisodeAvailable()
    {
        var status = _server.Streamer.GetStatus();
        var videoFiles = status.Files.Where(f => f.IsVideo).ToList();
        if (videoFiles.Count > 1 && status.ActiveFileIndex >= 0)
        {
            var curPos = videoFiles.FindIndex(f => f.Index == status.ActiveFileIndex);
            if (curPos >= 0 && curPos < videoFiles.Count - 1)
            {
                return true;
            }
        }
        return _currentSessionMeta?.HasNextEpisode == true;
    }

    private async Task LoadSkipTimesAsync(string? animeTitle, string? episodeTag, string? episodeTitle = null)
    {
        var result = await _aniSkip.GetSkipTimesAsync(animeTitle, episodeTag, episodeTitle);
        await Dispatcher.BeginInvoke(() =>
        {
            if (_isPlayerActive)
            {
                _skipTimestamps = result;
            }
        });
    }

    private void SeekActiveToMs(long targetMs)
    {
        if (_isWebGlActive && Anime4kWebView.CoreWebView2 is not null)
        {
            _webGlCurrentMs = targetMs;
            var secStr = (targetMs / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync($"window.a4kSeek && window.a4kSeek({secStr});");
        }
        else if (_mediaPlayer is not null)
        {
            _mediaPlayer.Time = targetMs;
        }
    }

    private void UpdateSkipIntroOverlay(long posMs, long lenMs)
    {
        if (!_isPlayerActive || (!_isWebGlActive && _mediaPlayer is null) || lenMs <= 60_000)
        {
            SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
            return;
        }

        if (_skipTimestamps?.Opening is { } op && posMs >= op.StartMs && posMs < op.EndMs - 1500)
        {
            if (_autoSkipEnabled && !_autoSkipOpeningTriggered)
            {
                _autoSkipOpeningTriggered = true;
                SeekActiveToMs(Math.Min(op.EndMs, lenMs - 1000));
                SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
                ShowHudToast("Intro saltado automáticamente");
                return;
            }
            SkipIntroOverlayLabel.Text = "Saltar Intro";
            SkipIntroOverlayContainer.Visibility = Visibility.Visible;
            return;
        }

        if (_skipTimestamps?.Ending is { } ed && posMs >= ed.StartMs && posMs < ed.EndMs - 1500)
        {
            if (_autoSkipEnabled && !_autoSkipEndingTriggered)
            {
                _autoSkipEndingTriggered = true;
                SeekActiveToMs(Math.Min(ed.EndMs, lenMs - 1000));
                SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
                ShowHudToast("Ending saltado automáticamente");
                return;
            }
            SkipIntroOverlayLabel.Text = "Saltar Ending";
            SkipIntroOverlayContainer.Visibility = Visibility.Visible;
            return;
        }

        SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
    }

    private void OnSkipIntroClick(object sender, RoutedEventArgs e)
    {
        var len = _isWebGlActive ? _webGlDurationMs : (_mediaPlayer?.Length ?? 0);
        var pos = _isWebGlActive ? _webGlCurrentMs : (_mediaPlayer?.Time ?? 0);
        if (len <= 0) return;

        if (_skipTimestamps?.Opening is { } op && pos >= op.StartMs && pos < op.EndMs)
        {
            SeekActiveToMs(Math.Clamp(op.EndMs, 0, len - 500));
            ShowHudToast("Intro saltada");
        }
        else if (_skipTimestamps?.Ending is { } ed && pos >= ed.StartMs && pos < ed.EndMs)
        {
            SeekActiveToMs(Math.Clamp(ed.EndMs, 0, len - 500));
            ShowHudToast("Ending saltado");
        }

        SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
    }

    private async void OnNextEpisodeClick(object sender, RoutedEventArgs e)
    {
        if (_isTransitioningEpisode) return;

        var status = _server.Streamer.GetStatus();
        var videoFiles = status.Files.Where(f => f.IsVideo).ToList();
        if (videoFiles.Count > 1 && status.ActiveFileIndex >= 0)
        {
            var curPos = videoFiles.FindIndex(f => f.Index == status.ActiveFileIndex);
            if (curPos >= 0 && curPos < videoFiles.Count - 1)
            {
                _isTransitioningEpisode = true;
                NextEpisodeBarBtn.IsEnabled = false;
                NextEpisodeOverlayBtn.IsEnabled = false;
                try
                {
                    var nextFile = videoFiles[curPos + 1];
                    _tracksPopulatedForCurrentStream = false;
                    _hasRenderedFirstFrame = false;
                    _spanishSubAutoSelected = false;
                    SetTypographyFillRatio(0.20);
                    BufferingHeadline.Text = $"Pasando al siguiente capítulo: {nextFile.Name}";
                    BufferingHeadline.Visibility = Visibility.Visible;
                    BufferingDetail.Visibility = Visibility.Collapsed;
                    BufferingCard.Visibility = Visibility.Visible;
                    ShowHudToast($"Siguiente: {nextFile.Name}");
                    var mp = _mediaPlayer;
                    if (mp is not null) await Task.Run(() => mp.Stop());
                    await _server.Streamer.SelectFileAsync(nextFile.Index);
                }
                finally
                {
                    NextEpisodeBarBtn.IsEnabled = true;
                    NextEpisodeOverlayBtn.IsEnabled = true;
                    _isTransitioningEpisode = false;
                }
                return;
            }
        }

        if (_currentSessionMeta is { HasNextEpisode: true } meta)
        {
            _isTransitioningEpisode = true;
            NextEpisodeBarBtn.IsEnabled = false;
            NextEpisodeOverlayBtn.IsEnabled = false;
            NextEpisodeOverlayContainer.Visibility = Visibility.Collapsed;

            var firstQueued = meta.NextEpisodes.FirstOrDefault();
            var nextTitle = meta.NextEpisodeTitle ?? firstQueued?.Title ?? meta.EpisodeTitle;
            var nextTag = meta.NextEpisodeTag ?? firstQueued?.EpisodeTag;
            var nextTorrent = meta.NextEpisodeTorrentUrl ?? firstQueued?.TorrentUrl;
            var nextMagnet = meta.NextEpisodeMagnetUri ?? firstQueued?.MagnetUri;
            var nextWeb = meta.NextEpisodeWebStreamPageUrl ?? firstQueued?.WebStreamPageUrl;
            var nextDirect = meta.NextEpisodeDirectStreamUrl ?? firstQueued?.DirectStreamUrl;

            var remainingQueue = meta.NextEpisodes.Count > 1
                ? meta.NextEpisodes.Skip(1).ToList()
                : [];
            var following = remainingQueue.FirstOrDefault();

            BufferingHeadline.Text = $"Cargando siguiente capítulo: {nextTitle ?? "Siguiente"}...";
            BufferingHeadline.Visibility = Visibility.Visible;
            BufferingDetail.Visibility = Visibility.Collapsed;
            BufferingCard.Visibility = Visibility.Visible;
            ShowHudToast("Cargando siguiente capítulo...");
            var mp = _mediaPlayer;
            if (mp is not null) await Task.Run(() => mp.Stop());

            try
            {
                await _server.Streamer.StartSessionAsync(new StartStreamRequest(
                    Title: nextTitle,
                    TorrentUrl: nextTorrent,
                    MagnetUri: nextMagnet,
                    WebStreamPageUrl: nextWeb,
                    DirectStreamUrl: nextDirect,
                    AnimeTitle: meta.AnimeTitle,
                    EpisodeTag: nextTag,
                    CoverImageUrl: meta.CoverImageUrl,
                    BannerImageUrl: meta.BannerImageUrl,
                    AccentColor: meta.AccentColor,
                    ResumePositionMs: 0,
                    NextEpisodeTorrentUrl: following?.TorrentUrl,
                    NextEpisodeMagnetUri: following?.MagnetUri,
                    NextEpisodeWebStreamPageUrl: following?.WebStreamPageUrl,
                    NextEpisodeDirectStreamUrl: following?.DirectStreamUrl,
                    NextEpisodeTitle: following?.Title,
                    NextEpisodeTag: following?.EpisodeTag,
                    NextEpisodes: remainingQueue));
            }
            catch (Exception ex)
            {
                ShowHudToast($"Error: {ex.Message}");
            }
            finally
            {
                NextEpisodeBarBtn.IsEnabled = true;
                NextEpisodeOverlayBtn.IsEnabled = true;
                _isTransitioningEpisode = false;
            }
        }
    }

    private static string FormatDuration(long totalMs)
    {
        if (totalMs <= 0) return "00:00";
        var ts = TimeSpan.FromMilliseconds(totalMs);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private static string FormatSpeed(long bytesPerSec)
    {
        if (bytesPerSec <= 0) return "0 KiB/s";
        var kib = bytesPerSec / 1024.0;
        return kib < 1024.0
            ? $"{kib:0.0} KiB/s"
            : $"{kib / 1024.0:0.00} MiB/s";
    }

    private async void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isShuttingDown) return;

        e.Cancel = true;
        _isShuttingDown = true;
        _telemetryTimer.Stop();
        _cursorPollTimer.Stop();
        _fullscreenHoverTimer.Stop();
        _tray.Dispose();
        _smtc.Dispose();
        _fullscreenTopBarWindow?.Close();
        Mouse.OverrideCursor = null;
        Hide();

        try
        {
            if (_mediaPlayer is not null && _mediaPlayer.Length > 10_000 && _mediaPlayer.Time > 3000)
            {
                SaveCurrentWatchProgress(_mediaPlayer.Time, _mediaPlayer.Length);
            }
            _server.Streamer.CancelActiveRead();
            await Task.WhenAny(_server.DisposeAsync().AsTask(), Task.Delay(1500));
            _mediaPlayer?.Stop();
            _currentMedia?.Dispose();
            _currentStreamInput?.Dispose();
            _mediaPlayer?.Dispose();
            _libVlc?.Dispose();
            BrowserView?.Dispose();
        }
        catch
        {
        }
        finally
        {
            Application.Current.Shutdown();
            Environment.Exit(0);
        }
    }

    private void BroadcastRemoteState()
    {
        if (!_server.RemoteControl.HasClients) return;

        var mp = _mediaPlayer;
        var durMs = _isWebGlActive
            ? Math.Max(0, _webGlDurationMs)
            : (mp is not null && mp.Length > 0 ? mp.Length : 0);
        var posMs = _isWebGlActive
            ? Math.Max(0, _webGlCurrentMs)
            : (mp is not null && mp.Length > 0 ? Math.Max(0, mp.Time) : 0);
        var vol = (!_isWebGlActive && mp is not null && mp.Volume >= 0)
            ? Math.Clamp(mp.Volume, 0, 100)
            : Math.Clamp((int)Math.Round(VolumeSlider.Value), 0, 100);
        var isMuted = (!_isWebGlActive && mp is not null && mp.Mute) || vol == 0;
        var isPlaying = _isPlayerActive && (_isWebGlActive ? !_webGlPaused : (mp is not null && mp.IsPlaying));

        var poster = _currentSessionMeta?.CoverImageUrl;
        if (!string.IsNullOrWhiteSpace(poster) && Uri.TryCreate(poster, UriKind.Absolute, out var posterUri) &&
            (posterUri.Host == "127.0.0.1" || posterUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            poster = posterUri.PathAndQuery;
        }

        var canSkip = _isPlayerActive && SkipIntroOverlayContainer.Visibility == Visibility.Visible;
        var skipLabel = canSkip ? SkipIntroOverlayLabel.Text : "Saltar Intro (+85s)";
        var hasNext = _isPlayerActive && (NextEpisodeBarBtn.Visibility == Visibility.Visible || (_currentSessionMeta?.HasNextEpisode ?? false));

        var state = new RemotePlayerState(
            IsPlayerActive: _isPlayerActive,
            IsPlaying: isPlaying,
            IsMuted: isMuted,
            IsFullscreen: _isFullscreen,
            Volume: vol,
            PositionMs: posMs,
            DurationMs: durMs,
            PlaybackSpeed: PlaybackSpeeds[_speedIndex],
            Title: _isPlayerActive ? _currentSessionMeta?.AnimeTitle : null,
            Episode: _isPlayerActive ? (_currentSessionMeta?.EpisodeTitle ?? PlayerEpisodeTitle.Text) : null,
            PosterUrl: _isPlayerActive ? poster : null,
            CanSkipIntro: canSkip,
            SkipLabel: skipLabel,
            HasNextEpisode: hasNext,
            SubtitleTrack: _isPlayerActive ? SubtitleMenuValueText.Text : null,
            AudioTrack: _isPlayerActive ? AudioMenuValueText.Text : null);

        _server.RemoteControl.BroadcastState(state);
    }

    private async Task HandleRemoteCommandAsync(RemoteCommand cmd)
    {
        try
        {
            switch (cmd.Action)
            {
                case "play":
                    if (_isPlayerActive && _mediaPlayer is not null && !_mediaPlayer.IsPlaying)
                    {
                        _mediaPlayer.Play();
                        _mediaPlayer.Mute = false;
                        TriggerCenterPlayPauseEffect(true);
                    }
                    break;

                case "pause":
                    if (_isPlayerActive && _mediaPlayer is not null && _mediaPlayer.IsPlaying)
                    {
                        _mediaPlayer.Mute = true;
                        _mediaPlayer.SetPause(true);
                        TriggerCenterPlayPauseEffect(false);
                    }
                    break;

                case "toggle":
                    if (_isPlayerActive) TogglePlayPause();
                    break;

                case "seek":
                    if (_isPlayerActive && cmd.Value is { } targetMsRaw)
                    {
                        if (_isWebGlActive && _webGlDurationMs > 0 && Anime4kWebView.CoreWebView2 is not null)
                        {
                            var target = Math.Clamp((long)targetMsRaw, 0, Math.Max(0, _webGlDurationMs - 500));
                            _webGlCurrentMs = target;
                            CurrentTimeText.Text = FormatDuration(target);
                            TimelineSlider.Value = Math.Clamp((double)target / _webGlDurationMs * 1000.0, 0, 1000);
                            var secStr = (target / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync($"window.a4kSeek && window.a4kSeek({secStr});");
                        }
                        else if (_mediaPlayer is not null && _mediaPlayer.Length > 0)
                        {
                            var target = Math.Clamp((long)targetMsRaw, 0, Math.Max(0, _mediaPlayer.Length - 500));
                            _lastSeekTargetMs = target;
                            _seekSuppressUntilUtc = DateTime.UtcNow.AddMilliseconds(2200);
                            CurrentTimeText.Text = FormatDuration(target);
                            TimelineSlider.Value = Math.Clamp((double)target / _mediaPlayer.Length * 1000.0, 0, 1000);
                            _mediaPlayer.Time = target;
                        }
                    }
                    break;

                case "seekRelative":
                    if (_isPlayerActive && cmd.Value is { } deltaMs)
                    {
                        SeekRelativeMs((long)deltaMs);
                    }
                    break;

                case "volume":
                    if (cmd.Value is { } volRaw)
                    {
                        var v = Math.Clamp((int)Math.Round(volRaw), 0, 100);
                        if (_mediaPlayer is not null)
                        {
                            _mediaPlayer.Volume = v;
                            if (v > 0) _mediaPlayer.Mute = false;
                        }
                        VolumeSlider.Value = v;
                        if (_isPlayerActive) ShowHudToast($"Volumen: {v}%");
                    }
                    break;

                case "volumeDelta":
                    if (cmd.Value is { } volDelta)
                    {
                        AdjustVolume((int)Math.Round(volDelta));
                    }
                    break;

                case "mute":
                    ToggleMute();
                    break;

                case "fullscreen":
                    if (_isPlayerActive) SetFullscreen(!_isFullscreen);
                    break;

                case "skipIntro":
                    if (_isPlayerActive)
                    {
                        if (SkipIntroOverlayContainer.Visibility == Visibility.Visible)
                        {
                            OnSkipIntroClick(this, new RoutedEventArgs());
                        }
                        else
                        {
                            SeekRelativeMs(85_000);
                            ShowHudToast("+85s (Skip)");
                        }
                    }
                    break;

                case "nextEpisode":
                    if (_isPlayerActive) OnNextEpisodeClick(this, new RoutedEventArgs());
                    break;

                case "cycleSubtitle":
                    if (_isPlayerActive) CycleSubtitleTrack();
                    break;

                case "cycleAudio":
                    if (_isPlayerActive) CycleAudioTrack();
                    break;

                case "cycleSpeed":
                    if (_isPlayerActive) OnSpeedCycleClick(this, new RoutedEventArgs());
                    break;

                case "closePlayer":
                    if (_isPlayerActive) await ExitNativePlayerAsync();
                    break;
            }
        }
        catch
        {
        }
        finally
        {
            BroadcastRemoteState();
        }
    }

    private void InitializeSmtc(IntPtr hwnd)
    {
        _smtc.PlayRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (!_isPlayerActive) return;
            _lastSmtcPlayPauseUtc = DateTime.UtcNow;
            SetPlaybackPaused(false);
        });
        _smtc.PauseRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (!_isPlayerActive) return;
            _lastSmtcPlayPauseUtc = DateTime.UtcNow;
            SetPlaybackPaused(true);
        });
        _smtc.StopRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (!_isPlayerActive) return;
            SetPlaybackPaused(true);
        });
        _smtc.NextRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (_isPlayerActive && HasNextEpisodeAvailable())
            {
                OnNextEpisodeClick(this, new RoutedEventArgs());
            }
        });
        _smtc.PreviousRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (_isPlayerActive)
            {
                SeekRelativeMs(-10_000);
            }
        });
        _smtc.FastForwardRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (_isPlayerActive)
            {
                SeekRelativeMs(10_000);
            }
        });
        _smtc.RewindRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (_isPlayerActive)
            {
                SeekRelativeMs(-10_000);
            }
        });
        _smtc.Initialize(hwnd);
    }

    private void SetPlaybackPaused(bool pause)
    {
        if (!_isPlayerActive) return;

        if (_isWebGlActive && _webGlSurfaceReady && Anime4kWebView.CoreWebView2 is not null)
        {
            if (_webGlPaused != pause)
            {
                _ = Anime4kWebView.CoreWebView2.ExecuteScriptAsync("window.a4kTogglePlay && window.a4kTogglePlay();");
                TriggerCenterPlayPauseEffect(!pause);
            }
            return;
        }

        if (_mediaPlayer is null) return;
        if (pause)
        {
            if (_mediaPlayer.IsPlaying)
            {
                _mediaPlayer.Mute = true;
                _mediaPlayer.SetPause(true);
                TriggerCenterPlayPauseEffect(false);
            }
        }
        else
        {
            if (!_mediaPlayer.IsPlaying)
            {
                _mediaPlayer.Play();
            }
            _mediaPlayer.Mute = false;
            TriggerCenterPlayPauseEffect(true);
        }
    }

    private void SyncSmtcState(bool forceTimeline = false)
    {
        if (!_smtc.IsAvailable) return;

        var len = _isWebGlActive ? _webGlDurationMs : (_mediaPlayer?.Length ?? 0);
        var pos = _isWebGlActive ? _webGlCurrentMs : (_mediaPlayer?.Time ?? 0);
        var isPlaying = _isPlayerActive && (_isWebGlActive ? !_webGlPaused : (_mediaPlayer?.IsPlaying == true));
        var hasNext = _isPlayerActive && HasNextEpisodeAvailable();

        _smtc.UpdatePlaybackState(_isPlayerActive, isPlaying, Math.Max(0, pos), Math.Max(0, len), hasNext, forceTimeline);
    }
}
