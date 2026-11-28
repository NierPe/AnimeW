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
        "Impact",
        "Bahnschrift SemiBold Condensed",
        "Georgia",
        "Segoe UI Black",
        "Trebuchet MS"
    ];

    private readonly LocalApiServer _server = new();
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _cursorPollTimer;
    private NativePoint _lastCursorScreenPos;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private bool _overlayHookAttached;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private void OnVideoClickSurfaceLoaded(object sender, RoutedEventArgs e) => ApplyNoActivateToOverlayWindow();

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

    private LibVLC? _libVlc;
    private LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
    private Media? _currentMedia;
    private StreamMediaInput? _currentStreamInput;

    private bool _isShuttingDown;
    private bool _isDraggingSlider;
    private bool _isUpdatingCombos;
    private bool _tracksPopulatedForCurrentStream;
    private bool _spanishSubAutoSelected;
    private bool _isFullscreen;
    private bool _isPlayerActive;
    private bool _barsVisible = true;
    private double _currentTitleFillRatio;
    private double _animatedPulseRatio;
    private SessionVisualMetadata? _currentSessionMeta;
    private long _pendingResumeMs;
    private DateTime _lastHistorySaveUtc = DateTime.MinValue;
    private WindowState _prevWindowState = WindowState.Normal;
    private DateTime _lastMouseActivityUtc = DateTime.UtcNow;
    private readonly DispatcherTimer _hudTimer;
    private int _savedVolumeBeforeMute = 90;
    private readonly AniSkipService _aniSkip = new(new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) });
    private AniSkipService.SkipTimestamps? _skipTimestamps;
    private bool _nextPreloadedForSession;
    private bool _fallbackIntroSkipped;

    public MainWindow()
    {
        InitializeComponent();
        BrowserView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0, 0, 0);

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
            StatusText.Text = "Inicializando motor de video nativo (x265 / MKV / ASS)...";
            await Task.Run(() =>
            {
                Core.Initialize();
                _libVlc = new LibVLC(
                    "--avcodec-hw=none",
                    "--quiet",
                    "--no-video-title-show",
                    "--sub-autodetect-file");
                _mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(_libVlc)
                {
                    EnableHardwareDecoding = false,
                    Volume = 90
                };
            });

            VlcVideoView.MediaPlayer = _mediaPlayer;
            AttachMediaPlayerEvents(_mediaPlayer!);

            StatusText.Text = "Arrancando motor BitTorrent de alta velocidad...";
            _server.Updater.UpdateReadyToRestart += () =>
            {
                Dispatcher.BeginInvoke(() => Application.Current.Shutdown());
            };
            await _server.StartAsync();
            _server.Updater.CheckAndApplyInBackground();

            StatusText.Text = "Cargando plataforma...";
            var webViewDataDir = Path.Combine(_server.Store.DataDirectory, "webview2");
            Directory.CreateDirectory(webViewDataDir);

            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: webViewDataDir);

            await BrowserView.EnsureCoreWebView2Async(env);
            BrowserView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            BrowserView.CoreWebView2.Settings.IsStatusBarEnabled = false;

            BrowserView.NavigationCompleted += (_, _) =>
            {
                SplashOverlay.Visibility = Visibility.Collapsed;
                BrowserView.Visibility = Visibility.Visible;
            };

            BrowserView.Source = new Uri(_server.BaseUrl);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error al iniciar: {ex.Message}";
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
                PlayPauseLabel.Text = "Pausar";
                PauseIconPath.Visibility = Visibility.Visible;
                PlayIconPath.Visibility = Visibility.Collapsed;
            });
        };

        mp.Paused += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                PlayPauseLabel.Text = "Reproducir";
                PauseIconPath.Visibility = Visibility.Collapsed;
                PlayIconPath.Visibility = Visibility.Visible;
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

                if (args.Cache < 100f && !mp.IsPlaying)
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

                if (BufferingCard.Visibility == Visibility.Visible)
                {
                    SetTypographyFillRatio(1.0);
                    BufferingCard.Visibility = Visibility.Collapsed;
                }

                var len = mp.Length;
                CurrentTimeText.Text = FormatDuration(args.Time);
                if (len > 0)
                {
                    TotalTimeText.Text = FormatDuration(len);
                    if (!_isDraggingSlider)
                    {
                        TimelineSlider.Value = Math.Clamp((double)args.Time / len * 1000.0, 0, 1000);
                    }
                }

                if (!_tracksPopulatedForCurrentStream && args.Time > 300)
                {
                    PopulateAudioAndSubtitleTracks();
                }

                // Reanudación automática en el segundo exacto (estilo Continue Watching de Stremio)
                if (_pendingResumeMs > 3000 && len > 0 && args.Time > 100)
                {
                    var target = Math.Min(_pendingResumeMs, len - 4000);
                    _pendingResumeMs = 0;
                    if (target > 3000)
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
            Dispatcher.BeginInvoke(() =>
            {
                if (HasNextEpisodeAvailable())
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
                BufferingHeadline.Text = "⚠ Error al reproducir el video";
                BufferingDetail.Text = "El servidor devolvió un formato no válido o cerró la conexión.";
            });
        };
    }

    private void OnSessionStarting(SessionVisualMetadata meta)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _isPlayerActive = true;
            _currentSessionMeta = meta;
            _pendingResumeMs = meta.ResumePositionMs;
            _tracksPopulatedForCurrentStream = false;
            _spanishSubAutoSelected = false;
            _skipTimestamps = null;
            _nextPreloadedForSession = false;
            _fallbackIntroSkipped = false;
            SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
            _ = LoadSkipTimesAsync(meta.AnimeTitle, meta.EpisodeTag);
            _currentTitleFillRatio = 0.08;
            _animatedPulseRatio = 0.08;

            var alreadyDownloaded = _server.Streamer.FindExistingDownloadedFile(meta.EpisodeTitle) is not null;
            SaveChapterLabel.Text = alreadyDownloaded ? "✓ Descargado" : "Descargar";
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
            SetTypographyFillRatio(0.10);

            BufferingHeadline.Text = "Iniciando capítulo mientras se descarga...";
            BufferingDetail.Text = "Localizando seeds activos por DHT y Trackers UDP";

            CurrentTimeText.Text = "00:00";
            TotalTimeText.Text = "00:00";
            TimelineSlider.Value = 0;

            BrowserView.Visibility = Visibility.Collapsed;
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
            VideoClickSurface.IsHitTestVisible = true;
            var fg = Window.GetWindow(VideoClickSurface);
            if (fg is not null && !ReferenceEquals(fg, this))
            {
                if (!fg.IsVisible) fg.Show();
                ApplyNoActivateToOverlayWindow();
            }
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

    private void ApplyTypographyClip(double ratio)
    {
        var width = AnimeTitleFillText.ActualWidth;
        var height = AnimeTitleFillText.ActualHeight;
        if (width <= 0 || height <= 0) return;

        AnimeTitleFillText.Clip = new RectangleGeometry(new Rect(0, 0, width * Math.Clamp(ratio, 0.0, 1.0), height + 12));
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

            var oldMedia = _currentMedia;
            var oldInput = _currentStreamInput;

            var newInput = new StreamMediaInput(torrentStream);
            var newMedia = new Media(
                _libVlc,
                newInput,
                ":file-caching=1000",
                ":network-caching=1000",
                ":live-caching=1000",
                ":clock-jitter=0",
                ":clock-synchro=0");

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
        Dispatcher.BeginInvoke(async () =>
        {
            if (!_isPlayerActive) return;
            if (_libVlc is null || _mediaPlayer is null) return;

            _tracksPopulatedForCurrentStream = false;
            PlayerFileSubtitle.Text = fileName;
            if (_currentTitleFillRatio < 0.45)
            {
                SetTypographyFillRatio(0.45);
            }
            BufferingHeadline.Text = "Iniciando streaming web...";
            BufferingDetail.Text = "Conectando con el servidor de video";

            var oldMedia = _currentMedia;
            var oldInput = _currentStreamInput;

            var options = new List<string>
            {
                ":network-caching=1500",
                ":http-reconnect",
                ":http-user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
            };
            if (!string.IsNullOrWhiteSpace(referer))
            {
                options.Add($":http-referrer={referer}");
            }

            var newMedia = new Media(_libVlc, new Uri(streamUrl), options.ToArray());
            _currentStreamInput = null;
            _currentMedia = newMedia;

            await Task.Run(() =>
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
            BufferingHeadline.Text = "⚠ No se pudo iniciar el capítulo";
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
            SaveChapterLabel.Text = status.ActiveFileProgress >= 99.9
                ? "✓ Descargado"
                : $"{status.ActiveFileProgress:0}%";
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
        var len = _mediaPlayer?.Length ?? 0;
        var pos = _mediaPlayer?.Time ?? 0;
        var remainingMs = len - pos;
        var hasNext = HasNextEpisodeAvailable();

        NextEpisodeBarBtn.Visibility = hasNext ? Visibility.Visible : Visibility.Collapsed;

        if (hasNext && len > 180_000 && remainingMs > 0 && remainingMs <= 90_000)
        {
            var remSec = Math.Max(0, (int)(remainingMs / 1000));
            NextEpisodeOverlayTime.Text = $"({remSec}s)";
            NextEpisodeOverlayContainer.Visibility = Visibility.Visible;
        }
        else
        {
            NextEpisodeOverlayContainer.Visibility = Visibility.Collapsed;
        }

        if (hasNext && len > 120_000 && remainingMs > 0 && remainingMs <= 120_000 && !_nextPreloadedForSession)
        {
            _nextPreloadedForSession = true;
            if (_currentSessionMeta is { } nextMeta)
            {
                _ = _server.Streamer.PreloadNextEpisodeAsync(
                    nextMeta.NextEpisodeTorrentUrl,
                    nextMeta.NextEpisodeMagnetUri,
                    nextMeta.NextEpisodeWebStreamPageUrl);
            }
        }

        UpdateSkipIntroOverlay(pos, len);

        if ((DateTime.UtcNow - _lastMouseActivityUtc).TotalSeconds > 2.5 &&
            _mediaPlayer?.IsPlaying == true &&
            !_isDraggingSlider &&
            BufferingCard.Visibility != Visibility.Visible)
        {
            HideBarsAnimated();
            if (_isFullscreen)
            {
                Mouse.OverrideCursor = Cursors.None;
            }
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
                    TryAutoSelectSpanishSubtitle(_mediaPlayer, spuDesc);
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

    private async Task ExitNativePlayerAsync()
    {
        _isPlayerActive = false;
        _telemetryTimer.Stop();
        _cursorPollTimer.Stop();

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
        SeekbarPreviewPopup.IsOpen = false;
        PlayerHudToast.Opacity = 0;
        NextEpisodeOverlayContainer.Visibility = Visibility.Collapsed;
        SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
        BrowserView.Visibility = Visibility.Visible;
        Focus();

        if (_isFullscreen)
        {
            SetFullscreen(false);
        }

        if (_mediaPlayer is not null && _mediaPlayer.Length > 10_000 && _mediaPlayer.Time > 3000)
        {
            SaveCurrentWatchProgress(_mediaPlayer.Time, _mediaPlayer.Length);
        }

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
                await _server.Streamer.StopSessionAsync();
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
        if (_mediaPlayer is null || _mediaPlayer.Length <= 0) return;
        var target = Math.Clamp(_mediaPlayer.Time + deltaMs, 0, _mediaPlayer.Length - 500);
        SetTypographyFillRatio(0.45);
        BufferingCard.Visibility = Visibility.Visible;
        BufferingHeadline.Text = "Saltando a este punto del capítulo...";
        _mediaPlayer.Time = target;
    }

    private void OnTimelineMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSlider = true;
    }

    private void OnTimelineMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_mediaPlayer is not null && _mediaPlayer.Length > 0)
        {
            var ratio = TimelineSlider.Value / 1000.0;
            var targetMs = (long)(ratio * _mediaPlayer.Length);
            SetTypographyFillRatio(0.45);
            BufferingHeadline.Visibility = Visibility.Collapsed;
            BufferingDetail.Visibility = Visibility.Collapsed;
            BufferingCard.Visibility = Visibility.Visible;
            BufferingHeadline.Text = "Saltando a este minuto...";
            _mediaPlayer.Time = targetMs;
        }
        _isDraggingSlider = false;
    }

    private double _lastHoverSecond = -1;

    private async void OnTimelineMouseMove(object sender, MouseEventArgs e)
    {
        if (_mediaPlayer is null || _mediaPlayer.Length <= 0) return;

        var sliderWidth = TimelineSlider.ActualWidth;
        if (sliderWidth <= 0) return;

        var pos = e.GetPosition(TimelineSlider);
        var ratio = Math.Clamp(pos.X / sliderWidth, 0.0, 1.0);
        var hoverMs = (long)(ratio * _mediaPlayer.Length);
        var hoverSec = hoverMs / 1000.0;

        SeekbarPreviewTimeText.Text = FormatDuration(hoverMs);
        SeekbarPreviewPopup.HorizontalOffset = pos.X - 84;
        SeekbarPreviewPopup.IsOpen = true;

        if (Math.Abs(hoverSec - _lastHoverSecond) >= 2.0)
        {
            _lastHoverSecond = hoverSec;
            var videoPath = _server.Streamer.ActiveFileFullPath;
            if (!string.IsNullOrWhiteSpace(videoPath) && File.Exists(videoPath) && _server.Ffmpeg.IsAvailable)
            {
                var thumb = await _server.Ffmpeg.GetOrGenerateThumbnailAsync(videoPath, hoverSec);
                if (!string.IsNullOrWhiteSpace(thumb) && File.Exists(thumb))
                {
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.UriSource = new Uri(thumb);
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.EndInit();
                        bmp.Freeze();
                        SeekbarPreviewImage.Source = bmp;
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    private void OnTimelineMouseLeave(object sender, MouseEventArgs e)
    {
        SeekbarPreviewPopup.IsOpen = false;
        _lastHoverSecond = -1;
    }

    private void OnTimelineValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isDraggingSlider && _mediaPlayer is not null && _mediaPlayer.Length > 0)
        {
            var previewMs = (long)((TimelineSlider.Value / 1000.0) * _mediaPlayer.Length);
            CurrentTimeText.Text = FormatDuration(previewMs);
        }
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_mediaPlayer is not null)
        {
            _mediaPlayer.Volume = (int)VolumeSlider.Value;
        }
    }

    private async void OnEpisodeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingCombos || EpisodeCombo.SelectedValue is not int idx) return;
        _tracksPopulatedForCurrentStream = false;
        _spanishSubAutoSelected = false;
        SetTypographyFillRatio(0.20);
        BufferingCard.Visibility = Visibility.Visible;
        BufferingHeadline.Text = "Cambiando de capítulo...";
        await _server.Streamer.SelectFileAsync(idx);
    }

    private void OnAudioTrackSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingCombos || _mediaPlayer is null || AudioTrackCombo.SelectedValue is not int id) return;
        _mediaPlayer.SetAudioTrack(id);
    }

    private void OnSubtitleTrackSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingCombos || _mediaPlayer is null || SubtitleTrackCombo.SelectedValue is not int id) return;
        _mediaPlayer.SetSpu(id);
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
        _server.Streamer.MarkCurrentSessionForDownload();
        SaveChapterLabel.Text = "0%";
        SaveChapterBtn.IsEnabled = false;
        Focus();
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => SetFullscreen(!_isFullscreen);

    private void OnVideoDoubleClick(object sender, MouseButtonEventArgs e) => SetFullscreen(!_isFullscreen);

    private void OnVideoSurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        ShowBarsOnActivity();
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
        ShowBarsOnActivity();

        if (enable)
        {
            _prevWindowState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            FullscreenLabel.Text = "Salir Pantalla Completa";
        }
        else
        {
            Mouse.OverrideCursor = null;
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _prevWindowState == WindowState.Minimized ? WindowState.Normal : _prevWindowState;
            ShowBarsOnActivity();
            FullscreenLabel.Text = "Pantalla Completa";
        }
    }

    private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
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
                ShowHudToast("⏪ -10s");
                e.Handled = true;
                break;
            case Key.Right:
                SeekRelativeMs(10_000);
                ShowHudToast("+10s ⏩");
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
        ShowHudToast($"🔊 Volumen: {v}%");
    }

    private void ToggleMute()
    {
        if (_mediaPlayer is null) return;
        if (_mediaPlayer.Volume > 0)
        {
            _savedVolumeBeforeMute = _mediaPlayer.Volume;
            _mediaPlayer.Volume = 0;
            VolumeSlider.Value = 0;
            ShowHudToast("🔇 Silenciado");
        }
        else
        {
            var target = _savedVolumeBeforeMute > 0 ? _savedVolumeBeforeMute : 80;
            _mediaPlayer.Volume = target;
            VolumeSlider.Value = target;
            ShowHudToast($"🔊 Volumen: {target}%");
        }
    }

    private void CycleSubtitleTrack()
    {
        if (_mediaPlayer is null || SubtitleTrackCombo.Items.Count <= 1) return;
        var curIdx = SubtitleTrackCombo.SelectedIndex;
        var nextIdx = (curIdx + 1) % SubtitleTrackCombo.Items.Count;
        SubtitleTrackCombo.SelectedIndex = nextIdx;
        if (SubtitleTrackCombo.SelectedItem is TrackOption opt)
        {
            ShowHudToast($"💬 Subtítulo: {opt.Name}");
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
            ShowHudToast($"🔊 Audio: {opt.Name}");
        }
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

    private async Task LoadSkipTimesAsync(string? animeTitle, string? episodeTag)
    {
        var result = await _aniSkip.GetSkipTimesAsync(animeTitle, episodeTag);
        await Dispatcher.BeginInvoke(() =>
        {
            if (_isPlayerActive)
            {
                _skipTimestamps = result;
            }
        });
    }

    private void UpdateSkipIntroOverlay(long posMs, long lenMs)
    {
        if (!_isPlayerActive || _mediaPlayer is null || lenMs <= 60_000)
        {
            SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
            return;
        }

        if (_skipTimestamps?.Opening is { } op && posMs >= op.StartMs && posMs < op.EndMs - 1500)
        {
            SkipIntroOverlayLabel.Text = "⏭ Saltar Intro";
            SkipIntroOverlayContainer.Visibility = Visibility.Visible;
            return;
        }

        if (_skipTimestamps?.Ending is { } ed && posMs >= ed.StartMs && posMs < ed.EndMs - 1500)
        {
            SkipIntroOverlayLabel.Text = "⏭ Saltar Ending";
            SkipIntroOverlayContainer.Visibility = Visibility.Visible;
            return;
        }

        if (_skipTimestamps is null && !_fallbackIntroSkipped && lenMs > 240_000 && posMs >= 3_000 && posMs <= 115_000)
        {
            SkipIntroOverlayLabel.Text = "⏭ Saltar Intro (+85s)";
            SkipIntroOverlayContainer.Visibility = Visibility.Visible;
            return;
        }

        SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
    }

    private void OnSkipIntroClick(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer is null || _mediaPlayer.Length <= 0) return;
        var pos = _mediaPlayer.Time;
        var len = _mediaPlayer.Length;

        if (_skipTimestamps?.Opening is { } op && pos >= op.StartMs && pos < op.EndMs)
        {
            _mediaPlayer.Time = Math.Clamp(op.EndMs, 0, len - 500);
            ShowHudToast("⏭ Intro saltada");
        }
        else if (_skipTimestamps?.Ending is { } ed && pos >= ed.StartMs && pos < ed.EndMs)
        {
            _mediaPlayer.Time = Math.Clamp(ed.EndMs, 0, len - 500);
            ShowHudToast("⏭ Ending saltado");
        }
        else
        {
            _fallbackIntroSkipped = true;
            _mediaPlayer.Time = Math.Clamp(pos + 85_000, 0, len - 500);
            ShowHudToast("⏭ Intro saltada (+85s)");
        }

        SkipIntroOverlayContainer.Visibility = Visibility.Collapsed;
    }

    private async void OnNextEpisodeClick(object sender, RoutedEventArgs e)
    {
        var status = _server.Streamer.GetStatus();
        var videoFiles = status.Files.Where(f => f.IsVideo).ToList();
        if (videoFiles.Count > 1 && status.ActiveFileIndex >= 0)
        {
            var curPos = videoFiles.FindIndex(f => f.Index == status.ActiveFileIndex);
            if (curPos >= 0 && curPos < videoFiles.Count - 1)
            {
                var nextFile = videoFiles[curPos + 1];
                _tracksPopulatedForCurrentStream = false;
                _spanishSubAutoSelected = false;
                SetTypographyFillRatio(0.20);
                BufferingHeadline.Visibility = Visibility.Collapsed;
            BufferingDetail.Visibility = Visibility.Collapsed;
            BufferingCard.Visibility = Visibility.Visible;
                BufferingHeadline.Text = $"Pasando al siguiente capítulo: {nextFile.Name}";
                ShowHudToast($"⏭ Siguiente: {nextFile.Name}");
                await _server.Streamer.SelectFileAsync(nextFile.Index);
                return;
            }
        }

        if (_currentSessionMeta is { HasNextEpisode: true } meta)
        {
            BufferingHeadline.Visibility = Visibility.Collapsed;
            BufferingDetail.Visibility = Visibility.Collapsed;
            BufferingCard.Visibility = Visibility.Visible;
            BufferingHeadline.Text = $"Cargando siguiente capítulo: {meta.NextEpisodeTitle ?? "Siguiente"}...";
            ShowHudToast("⏭ Cargando siguiente capítulo...");
            try
            {
                await _server.Streamer.StartSessionAsync(new StartStreamRequest(
                    Title: meta.NextEpisodeTitle ?? meta.EpisodeTitle,
                    TorrentUrl: meta.NextEpisodeTorrentUrl,
                    MagnetUri: meta.NextEpisodeMagnetUri,
                    WebStreamPageUrl: meta.NextEpisodeWebStreamPageUrl,
                    AnimeTitle: meta.AnimeTitle,
                    EpisodeTag: meta.NextEpisodeTag,
                    CoverImageUrl: meta.CoverImageUrl,
                    BannerImageUrl: meta.BannerImageUrl,
                    AccentColor: meta.AccentColor,
                    ResumePositionMs: 0));
            }
            catch (Exception ex)
            {
                ShowHudToast($"⚠ Error: {ex.Message}");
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
}
