using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Media;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using AnimeW.Models;
using AnimeW.Server;
using AnimeW.Services;
using AndroidUri = Android.Net.Uri;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;

namespace AnimeW.Android;

[Activity(
    Label = "AnimeW",
    MainLauncher = true,
    Exported = true,
    Theme = "@android:style/Theme.Material.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.UiMode,
    WindowSoftInputMode = SoftInput.AdjustResize)]
public class MainActivity : Activity
{
    private static readonly HttpClient ImageHttp = new() { Timeout = TimeSpan.FromSeconds(12) };

    private LocalApiServer? _server;
    private WebView? _webView;
    private FrameLayout? _rootLayout;
    private PcRemoteController? _remoteController;
    private bool _privateDownloadsAllowedForSession;
    private int _downloadsRefreshRunning;
    private int _pendingDownloadProcessing;
    private volatile bool _appUiReady;
    private TaskCompletionSource<DownloadAccessDecision>? _pendingAccessTcs;
    private readonly SemaphoreSlim _downloadsAccessGate = new(1, 1);
    private const int StoragePermissionRequestCode = 4711;
    private const int NotificationPermissionRequestCode = 4712;

    private static readonly HashSet<string> DownloadableVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".avi", ".m4v", ".ts"
    };

    // Escenario nativo del Reproductor + Pantalla de Carga Cinematográfica
    private FrameLayout? _playerOverlay;
    private NativeVideoView? _videoView;
    private TextView? _subtitleOverlay;
    private List<SubtitleCue> _subtitleCues = [];
    private int _subtitleLoadGeneration;

    private readonly record struct SubtitleCue(long StartMs, long EndMs, string Text);

    // BufferingCard (igual que en PC: Backdrop + Póster + Nombre del Anime + Episodio + Progreso)
    private FrameLayout? _bufferingCard;
    private ImageView? _loadingBackdropImg;
    private ImageView? _loadingPosterImg;
    private TextView? _loadingAnimeTitle;
    private TextView? _loadingEpisodeTag;
    private ProgressBar? _loadingProgressBar;
    private TextView? _loadingStatusText;

    // Controles OSD estilo Crunchyroll/Stremio
    private FrameLayout? _osdContainer;
    private TextView? _osdAnimeTitle;
    private TextView? _osdEpisodeSub;
    private TextView? _playerTimeCurrent;
    private TextView? _playerTimeTotal;
    private ImageButton? _bottomPlayPauseBtn;
    private Bitmap? _playIconBmp;
    private Bitmap? _pauseIconBmp;
    private Button? _nextEpisodeBtn;
    private CircularDownloadProgressView? _saveChapterBtn;
    private SeekBar? _seekBar;
    private TextView? _gestureHudText;
    private TextView? _tapCenterAnimView;
    private TextView? _tapLeftAnimView;
    private TextView? _tapRightAnimView;
    private Java.Lang.Runnable? _hideHudRunnable;

    private SessionVisualMetadata? _currentMeta;
    private string? _activePlaybackUrl;
    private bool _isPlayerVisible;
    private bool _isVideoPlayingReady;
    private bool _isDraggingSeek;
    private long _lastSavedHistoryMs;
    private DateTimeOffset _lastUserInteraction = DateTimeOffset.UtcNow;
    private CancellationTokenSource? _artworkLoadCts;
    private FrameLayout? _startupSplashOverlay;
    private MediaPlayer? _startupPlayer;
    private long _splashShownAtMs;
    private bool _splashDismissed;

    private Handler? _uiHandler;
    private Java.Lang.Runnable? _telemetryRunnable;

    private int Dp(float value)
    {
        var density = Resources?.DisplayMetrics?.Density ?? 2.5f;
        return (int)Math.Round(value * density);
    }

    private static GradientDrawable MakeRoundedBg(string hexColor, float radiusDp, float density, string? strokeHex = null, float strokeDp = 1f)
    {
        var gd = new GradientDrawable();
        gd.SetShape(ShapeType.Rectangle);
        gd.SetCornerRadius(radiusDp * density);
        gd.SetColor(Color.ParseColor(hexColor));
        if (!string.IsNullOrEmpty(strokeHex))
        {
            gd.SetStroke((int)Math.Max(1, Math.Round(strokeDp * density)), Color.ParseColor(strokeHex));
        }
        return gd;
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogCrash(ex);
        };
        global::Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (_, args) =>
        {
            args.Handled = true;
            LogCrash(args.Exception);
            if (!_appUiReady) ShowFatalError(args.Exception);
        };

        try
        {
            SourceStoreService.PlatformDownloadsDirectoryProvider = ResolveAndroidDownloadsDirectory;
            TsMp4Remuxer.Register();

            _uiHandler = new Handler(Looper.MainLooper!);

            _rootLayout = new FrameLayout(this)
            {
                LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
            };
            _rootLayout.SetBackgroundColor(Color.ParseColor("#0B0B0D"));

            _webView = CreateWebView();
            _rootLayout.AddView(_webView, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

            _remoteController = new PcRemoteController(this, _rootLayout);
            _webView.AddJavascriptInterface(new AndroidJsBridge(this), "AnimeWAndroid");

            SetContentView(_rootLayout);
            ConfigureSystemBarsAndInsets(_rootLayout);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(0, new BackInvokedCallback(this));
            }
            ShowStartupSplashAndPlaySound();

            _webView.LoadDataWithBaseURL(
                null,
                "<html><body style='margin:0;background:#0b0b0d;color:#fff;font-family:sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;'><div style='text-align:center'><div style='font-size:26px;font-weight:800;letter-spacing:2px;color:#fff;margin-bottom:2px;'>ANIME<span style='color:#f47521'>W</span></div><div style='font-size:10px;color:rgba(255,255,255,0.42);margin-bottom:10px;'>developed by @Nier93</div><div style='font-size:13px;color:#a0a0a8;'>Cargando interfaz...</div></div></body></html>",
                "text/html",
                "utf-8",
                null);

            _ = InitializeBackendAsync();
        }
        catch (Exception ex)
        {
            ShowFatalError(ex);
        }
    }

    private async Task InitializeBackendAsync()
    {
        try
        {
            await ExtractWwwRootAsync().ConfigureAwait(false);

            var srv = new LocalApiServer();
            srv.Streamer.SessionStarting += OnSessionStarting;
            srv.Streamer.StreamReady += OnStreamReady;
            srv.Streamer.DirectStreamReady += OnDirectStreamReady;
            srv.Streamer.SessionFailed += OnSessionFailed;
            srv.Streamer.DownloadStateChanged += OnDownloadStateChanged;
            srv.Updater.AndroidApkReadyToInstall += apkPath => RunOnUiThread(() => InstallDownloadedApk(apkPath));
            srv.OpenDownloadsFolder = dir => RunOnUiThread(() => OpenAndroidDownloadsFolder(dir));
            srv.EnsureDownloadsAccessAsync = EnsureDownloadsAccessAsync;

            await srv.StartAsync().ConfigureAwait(false);
            _server = srv;
            srv.Updater.CheckAndApplyInBackground();

            RunOnUiThread(() =>
            {
                _webView?.LoadUrl(srv.BaseUrl);
                RefreshDownloadsDirectoryIfNeeded();
                _uiHandler?.PostDelayed(EnsureNotificationPermission, 2500);
            });

            _ = ProcessPendingDownloadAsync();
        }
        catch (Exception ex)
        {
            ShowFatalError(ex);
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        RefreshDownloadsDirectoryIfNeeded();
        _ = ProcessPendingDownloadAsync();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == StoragePermissionRequestCode)
        {
            RefreshDownloadsDirectoryIfNeeded();

            var pending = Interlocked.Exchange(ref _pendingAccessTcs, null);
            if (pending is not null)
            {
                _ = CompleteLegacyAccessAsync(pending);
            }
        }
    }

    /// <summary>
    /// Android 10 concede WRITE_EXTERNAL_STORAGE con el diálogo del sistema; hay que
    /// refrescar la carpeta antes de dejar que la descarga arranque.
    /// </summary>
    private async Task CompleteLegacyAccessAsync(TaskCompletionSource<DownloadAccessDecision> pending)
    {
        try
        {
            if (HasPublicDownloadsAccess())
            {
                var store = _server?.Store;
                var target = ResolveAndroidDownloadsDirectory();
                if (store is not null && target is not null &&
                    !string.Equals(store.DownloadsDirectory, target, StringComparison.Ordinal))
                {
                    await store.RefreshDefaultDownloadsDirectoryAsync().ConfigureAwait(false);
                }
            }
        }
        catch
        {
        }

        pending.TrySetResult(HasPublicDownloadsAccess()
            ? DownloadAccessDecision.Proceed
            : DownloadAccessDecision.Cancelled);
    }

    private static bool HasPublicDownloadsAccess()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            return global::Android.OS.Environment.IsExternalStorageManager;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            // Android 10 usa almacenamiento heredado: hace falta el permiso clásico.
            return global::Android.App.Application.Context.CheckSelfPermission(
                global::Android.Manifest.Permission.WriteExternalStorage) == Permission.Granted;
        }

        return true;
    }

    private static string? ResolveAndroidDownloadsDirectory()
    {
        if (!HasPublicDownloadsAccess())
        {
            return null;
        }

        try
        {
#pragma warning disable CA1422
            var publicDownloads = global::Android.OS.Environment.GetExternalStoragePublicDirectory(
                global::Android.OS.Environment.DirectoryDownloads)?.AbsolutePath;
#pragma warning restore CA1422
            if (string.IsNullOrWhiteSpace(publicDownloads))
            {
                return null;
            }

            var target = Path.Combine(publicDownloads, "AnimeW");
            Directory.CreateDirectory(target);
            return target;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Se invoca antes de iniciar una descarga. Si falta el permiso, guarda el pedido
    /// para encolarlo cuando el usuario conceda el acceso (Android puede matar el
    /// proceso al cambiar MANAGE_EXTERNAL_STORAGE).
    /// </summary>
    private async Task<DownloadAccessDecision> EnsureDownloadsAccessAsync(string gateJson)
    {
        if (HasPublicDownloadsAccess() || _privateDownloadsAllowedForSession)
        {
            return DownloadAccessDecision.Proceed;
        }

        await _downloadsAccessGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (HasPublicDownloadsAccess() || _privateDownloadsAllowedForSession)
            {
                return DownloadAccessDecision.Proceed;
            }

            var tcs = new TaskCompletionSource<DownloadAccessDecision>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                // Android 10: el permiso clásico se pide con el diálogo del sistema.
                RunOnUiThread(() =>
                {
                    if (HasPublicDownloadsAccess())
                    {
                        tcs.TrySetResult(DownloadAccessDecision.Proceed);
                        return;
                    }

                    _pendingAccessTcs = tcs;
                    try
                    {
                        RequestPermissions(
                            new[] { global::Android.Manifest.Permission.WriteExternalStorage },
                            StoragePermissionRequestCode);
                    }
                    catch
                    {
                        Interlocked.Exchange(ref _pendingAccessTcs, null);
                        tcs.TrySetResult(DownloadAccessDecision.Cancelled);
                    }
                });

                return await tcs.Task.ConfigureAwait(false);
            }

            RunOnUiThread(() =>
            {
                if (HasPublicDownloadsAccess())
                {
                    tcs.TrySetResult(DownloadAccessDecision.Proceed);
                    return;
                }

                try
                {
                    var builder = new AlertDialog.Builder(this);
                    builder.SetTitle("Permiso para guardar en Descargas");
                    builder.SetMessage("Concede el permiso de \"Todos los archivos\" para guardar el capítulo en Descargas/AnimeW. La descarga se iniciará al volver de Ajustes. Si prefieres no concederlo, quedará en el almacenamiento privado de la app.");
                    builder.SetPositiveButton("Conceder", (_, _) =>
                    {
                        SavePendingDownload(gateJson);
                        if (!OpenAllFilesAccessSettings())
                        {
                            DeletePendingDownload();
                            tcs.TrySetResult(DownloadAccessDecision.Cancelled);
                        }
                        else
                        {
                            tcs.TrySetResult(DownloadAccessDecision.Deferred);
                        }
                    });
                    builder.SetNegativeButton("Continuar en privado", (_, _) =>
                    {
                        _privateDownloadsAllowedForSession = true;
                        DeletePendingDownload();
                        tcs.TrySetResult(DownloadAccessDecision.Proceed);
                    });
                    builder.SetCancelable(false);

                    using var dialog = builder.Create();
                    dialog?.Show();
                }
                catch
                {
                    tcs.TrySetResult(DownloadAccessDecision.Cancelled);
                }
            });

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _downloadsAccessGate.Release();
        }
    }

    /// <summary>
    /// Encola la descarga que quedó guardada tras conceder el permiso.
    /// </summary>
    private async Task ProcessPendingDownloadAsync()
    {
        var server = _server;
        var path = GetPendingDownloadPath();
        if (server is null || path is null || !File.Exists(path))
        {
            return;
        }

        if (!HasPublicDownloadsAccess() && !_privateDownloadsAllowedForSession)
        {
            return;
        }

        if (Interlocked.Exchange(ref _pendingDownloadProcessing, 1) == 1)
        {
            return;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                try { File.Delete(path); } catch { }
                return;
            }

            try
            {
                var store = server.Store;
                var target = ResolveAndroidDownloadsDirectory();
                if (target is not null &&
                    !string.Equals(store.DownloadsDirectory, target, StringComparison.Ordinal))
                {
                    await store.RefreshDefaultDownloadsDirectoryAsync().ConfigureAwait(false);
                }
            }
            catch
            {
            }

            if (server.ResumePendingDownload(json))
            {
                try { File.Delete(path); } catch { }
            }
        }
        catch
        {
        }
        finally
        {
            Interlocked.Exchange(ref _pendingDownloadProcessing, 0);
        }
    }

    private string? GetPendingDownloadPath()
    {
        var dataDir = _server?.Store.DataDirectory;
        return string.IsNullOrWhiteSpace(dataDir)
            ? null
            : Path.Combine(dataDir, "pending-download.json");
    }

    private void SavePendingDownload(string json)
    {
        try
        {
            var path = GetPendingDownloadPath();
            if (path is null)
            {
                return;
            }

            var temp = path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
        }
    }

    private void DeletePendingDownload()
    {
        try
        {
            var path = GetPendingDownloadPath();
            if (path is not null && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private void EnsureNotificationPermission()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33) || IsFinishing)
        {
            return;
        }

        try
        {
            if (CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            {
                RequestPermissions(
                    new[] { global::Android.Manifest.Permission.PostNotifications },
                    NotificationPermissionRequestCode);
            }
        }
        catch
        {
        }
    }

    private bool OpenAllFilesAccessSettings()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            return false;
        }

#pragma warning disable CA1416 // Solo se invoca en Android 11+.
        try
        {
            var intent = new Intent(
                global::Android.Provider.Settings.ActionManageAppAllFilesAccessPermission,
                AndroidUri.Parse("package:" + PackageName));
            StartActivity(intent);
            return true;
        }
        catch
        {
            try
            {
                StartActivity(new Intent(global::Android.Provider.Settings.ActionManageAllFilesAccessPermission));
                return true;
            }
            catch
            {
                return false;
            }
        }
#pragma warning restore CA1416
    }

    private void RefreshDownloadsDirectoryIfNeeded()
    {
        var store = _server?.Store;
        if (store is null)
        {
            return;
        }

        if (Interlocked.Exchange(ref _downloadsRefreshRunning, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var target = ResolveAndroidDownloadsDirectory();
                if (target is not null &&
                    !string.Equals(store.DownloadsDirectory, target, StringComparison.Ordinal))
                {
                    await store.RefreshDefaultDownloadsDirectoryAsync().ConfigureAwait(false);
                }

                await MigratePrivateDownloadsAsync(store).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _downloadsRefreshRunning, 0);
            }
        });
    }

    /// <summary>
    /// Cuando el usuario concede "Todos los archivos", mueve los capítulos que
    /// quedaron en el almacenamiento privado a Descargas/AnimeW.
    /// </summary>
    private async Task MigratePrivateDownloadsAsync(SourceStoreService store)
    {
        if (!HasPublicDownloadsAccess())
        {
            return;
        }

        var target = ResolveAndroidDownloadsDirectory();
        if (string.IsNullOrWhiteSpace(target) ||
            !string.Equals(store.DownloadsDirectory, target, StringComparison.Ordinal))
        {
            return;
        }

        var privateDir = store.ResolvePrivateDownloadsDirectory();
        if (string.Equals(privateDir, target, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(privateDir))
        {
            return;
        }

        var config = await store.GetConfigAsync().ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(config.CustomDownloadsDir))
        {
            return;
        }

        Directory.CreateDirectory(target);
        var moved = 0;
        foreach (var source in Directory.EnumerateFiles(privateDir))
        {
            if (!DownloadableVideoExtensions.Contains(Path.GetExtension(source)))
            {
                continue;
            }

            var destination = Path.Combine(target, Path.GetFileName(source));
            if (File.Exists(destination))
            {
                continue;
            }

            try
            {
                using (var input = File.OpenRead(source))
                using (var output = File.Create(destination))
                {
                    await input.CopyToAsync(output).ConfigureAwait(false);
                }

                File.Delete(source);
                moved++;
            }
            catch
            {
                try { File.Delete(destination); } catch { }
            }
        }

        if (moved > 0)
        {
            RunOnUiThread(() =>
                Toast.MakeText(this, $"{moved} capítulo(s) movido(s) a Descargas/AnimeW.", ToastLength.Long)?.Show());
        }
    }

    private void ConfigureSystemBarsAndInsets(View rootView)
    {
        try
        {
            if (Window is not null)
            {
                Window.AddFlags(WindowManagerFlags.DrawsSystemBarBackgrounds);
#pragma warning disable CA1422
                Window.SetStatusBarColor(Color.ParseColor("#000000"));
                Window.SetNavigationBarColor(Color.ParseColor("#141519"));
#pragma warning restore CA1422

                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    Window.DecorView?.WindowInsetsController?.SetSystemBarsAppearance(
                        0,
                        (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars));
                }
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                rootView.SetOnApplyWindowInsetsListener(new SafeAreaInsetsListener());
                rootView.RequestApplyInsets();
            }
        }
        catch
        {
        }
    }

    private void SetImmersiveFullscreen(bool fullscreen)
    {
        try
        {
            if (Window is null) return;
            if (fullscreen)
            {
                Window.AddFlags(WindowManagerFlags.KeepScreenOn);
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    Window.DecorView?.WindowInsetsController?.Hide(WindowInsets.Type.StatusBars() | WindowInsets.Type.NavigationBars());
                    if (Window.DecorView?.WindowInsetsController is { } ic)
                        ic.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
                }
            }
            else
            {
                Window.ClearFlags(WindowManagerFlags.KeepScreenOn);
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    Window.DecorView?.WindowInsetsController?.Show(WindowInsets.Type.StatusBars() | WindowInsets.Type.NavigationBars());
                }
            }
        }
        catch { }
    }

    private sealed class SafeAreaInsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var mask = WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout();
                var bars = insets.GetInsets(mask);
                v.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
            }
            return insets;
        }
    }

    private void ShowFatalError(Exception ex)
    {
        LogCrash(ex);

        // Con la app ya cargada no reemplazamos la interfaz: un error aislado
        // (por ejemplo durante la reproducción) no debe dejar la pantalla en negro.
        if (_appUiReady)
        {
            RunOnUiThread(() =>
            {
                try
                {
                    Toast.MakeText(this, "AnimeW registró un error; la reproducción puede continuar.", ToastLength.Long)?.Show();
                }
                catch
                {
                }
            });
            return;
        }

        RunOnUiThread(() =>
        {
            try
            {
                var scroll = new ScrollView(this);
                scroll.SetBackgroundColor(Color.Black);
                var tv = new TextView(this)
                {
                    Text = $"Error en AnimeW:\n\n{ex}",
                    TextSize = 13
                };
                tv.SetTextColor(Color.White);
                tv.SetPadding(Dp(20), Dp(40), Dp(20), Dp(20));
                scroll.AddView(tv);
                SetContentView(scroll);
            }
            catch { }
        });
    }

    private static readonly object CrashLogLock = new();

    private static void LogCrash(Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "AnimeW");
            Directory.CreateDirectory(dir);
            var entry =
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] Hilo: {System.Environment.CurrentManagedThreadId}{System.Environment.NewLine}" +
                $"{ex}{System.Environment.NewLine}{System.Environment.NewLine}";
            lock (CrashLogLock)
            {
                File.AppendAllText(Path.Combine(dir, "crash.log"), entry);
            }
        }
        catch
        {
        }

        try
        {
            global::Android.Util.Log.Error("AnimeW", ex.ToString());
        }
        catch
        {
        }
    }

    private WebView CreateWebView()
    {
        var wv = new WebView(this);
        wv.SetBackgroundColor(Color.ParseColor("#0B0B0D"));
        var settings = wv.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.MediaPlaybackRequiresUserGesture = false;
        settings.UseWideViewPort = true;
        settings.LoadWithOverviewMode = false;
        settings.TextZoom = 100;
        settings.BuiltInZoomControls = false;
        settings.DisplayZoomControls = false;
        // La UI se sirve por http://127.0.0.1, así que no necesita contenido mixto
        // ni acceso a file://; limitarlo reduce la superficie si algo navega fuera.
        settings.MixedContentMode = MixedContentHandling.CompatibilityMode;
        settings.AllowFileAccess = false;
        settings.AllowContentAccess = false;

        wv.SetWebViewClient(new AnimeWebViewClient(this));
        wv.SetWebChromeClient(new WebChromeClient());
        return wv;
    }

    private void ShowStartupSplashAndPlaySound()
    {
        if (_rootLayout is null || _startupSplashOverlay is not null) return;
        var density = Resources?.DisplayMetrics?.Density ?? 2.5f;
        _splashShownAtMs = SystemClock.ElapsedRealtime();
        _splashDismissed = false;

        var overlay = new FrameLayout(this)
        {
            Clickable = true,
            Focusable = true
        };
        overlay.SetBackgroundColor(Color.ParseColor("#07090E"));

        // Resplandor radial naranja sutil detrás del logo
        var glowSize = (int)(320 * density);
        var glowView = new View(this);
        var glowDrawable = new GradientDrawable();
        glowDrawable.SetShape(ShapeType.Oval);
        glowDrawable.SetGradientType(GradientType.RadialGradient);
        glowDrawable.SetGradientRadius(glowSize / 2f);
        glowDrawable.SetColors([Color.Argb(105, 244, 117, 33), Color.Argb(32, 244, 117, 33), Color.Transparent]);
        glowView.Background = glowDrawable;
        glowView.Alpha = 0f;
        glowView.ScaleX = 0.65f;
        glowView.ScaleY = 0.65f;
        overlay.AddView(glowView, new FrameLayout.LayoutParams(glowSize, glowSize) { Gravity = GravityFlags.Center });

        var centerBox = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical
        };
        centerBox.SetGravity(GravityFlags.CenterHorizontal);

        // Logo oficial AnimeW desde Assets (fallback al ícono launcher)
        var logoView = new ImageView(this);
        logoView.SetScaleType(ImageView.ScaleType.FitCenter);
        try
        {
            using var s = Assets?.Open("wwwroot/assets/animew-logo.png");
            if (s is not null)
            {
                var bmp = BitmapFactory.DecodeStream(s);
                if (bmp is not null) logoView.SetImageBitmap(bmp);
            }
        }
        catch
        {
            logoView.SetImageResource(Resource.Drawable.ic_launcher_foreground);
        }

        logoView.Alpha = 0f;
        logoView.ScaleX = 0.72f;
        logoView.ScaleY = 0.72f;
        logoView.TranslationY = 18 * density;
        centerBox.AddView(logoView, new LinearLayout.LayoutParams((int)(230 * density), (int)(74 * density)));

        var subText = new TextView(this)
        {
            Text = "Tu universo anime",
            TextSize = 12f
        };
        subText.SetTextColor(Color.Argb(185, 228, 228, 231));
        subText.Gravity = GravityFlags.CenterHorizontal;
        subText.Alpha = 0f;
        var subLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(8 * density)
        };
        centerBox.AddView(subText, subLp);

        // Barra fina animada de carga en naranja
        var trackW = (int)(136 * density);
        var trackH = Math.Max(3, (int)(3 * density));
        var barTrack = new FrameLayout(this)
        {
            Background = MakeRoundedBg("#1E2028", 99, density)
        };
        var barFill = new View(this)
        {
            Background = MakeRoundedBg("#F47521", 99, density),
            PivotX = 0f,
            ScaleX = 0.04f
        };
        barTrack.AddView(barFill, new FrameLayout.LayoutParams(trackW, trackH));
        barTrack.Alpha = 0f;
        var barLp = new LinearLayout.LayoutParams(trackW, trackH)
        {
            TopMargin = (int)(20 * density)
        };
        centerBox.AddView(barTrack, barLp);

        overlay.AddView(centerBox, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Center
        });

        _startupSplashOverlay = overlay;
        _rootLayout.AddView(overlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Animaciones de entrada suaves
        glowView.Animate()?.Alpha(1f).ScaleX(1.18f).ScaleY(1.18f).SetDuration(1100)?.Start();
        logoView.Animate()?
            .Alpha(1f)
            .ScaleX(1f)
            .ScaleY(1f)
            .TranslationY(0f)
            .SetDuration(650)?
            .SetInterpolator(new global::Android.Views.Animations.OvershootInterpolator(1.25f))?
            .Start();
        subText.Animate()?.Alpha(1f).SetStartDelay(220)?.SetDuration(480)?.Start();
        barTrack.Animate()?.Alpha(1f).SetStartDelay(260)?.SetDuration(300)?.Start();
        barFill.Animate()?.ScaleX(1f).SetStartDelay(260)?.SetDuration(1350)?.Start();

        // Sonido armónico nativo al iniciar
        try
        {
            var player = MediaPlayer.Create(this, Resource.Raw.startup_chime);
            if (player is not null)
            {
                player.SetVolume(0.75f, 0.75f);
                player.Completion += (_, _) =>
                {
                    try { player.Release(); } catch { }
                    if (ReferenceEquals(_startupPlayer, player)) _startupPlayer = null;
                };
                _startupPlayer = player;
                player.Start();
            }
        }
        catch
        {
        }

        // Seguridad: nunca dejar bloqueado el splash más de 5 segundos
        _uiHandler?.PostDelayed(() => DismissStartupSplash(forceNow: true), 5000);
    }

    private void DismissStartupSplash(bool forceNow = false)
    {
        if (_splashDismissed || _startupSplashOverlay is null) return;
        var elapsed = SystemClock.ElapsedRealtime() - _splashShownAtMs;
        const long minSplashMs = 1650;
        if (!forceNow && elapsed < minSplashMs)
        {
            _uiHandler?.PostDelayed(() => DismissStartupSplash(forceNow: true), minSplashMs - elapsed);
            return;
        }

        _splashDismissed = true;
        var overlay = _startupSplashOverlay;
        overlay.Animate()?
            .Alpha(0f)
            .ScaleX(1.04f)
            .ScaleY(1.04f)
            .SetDuration(340)?
            .WithEndAction(new Java.Lang.Runnable(() =>
            {
                try
                {
                    _rootLayout?.RemoveView(overlay);
                }
                catch
                {
                }
                if (ReferenceEquals(_startupSplashOverlay, overlay))
                {
                    _startupSplashOverlay = null;
                }
            }))?
            .Start();
    }

    private void EnsurePlayerOverlayBuilt()
    {
        if (_playerOverlay is not null || _rootLayout is null) return;
        var density = Resources?.DisplayMetrics?.Density ?? 2.5f;

        _playerOverlay = new FrameLayout(this) { Clickable = true, Focusable = true };
        _playerOverlay.SetBackgroundColor(Color.Black);

        // 1) Lienzo de video centrado manteniendo relación de aspecto
        var videoContainer = new FrameLayout(this);
        videoContainer.SetBackgroundColor(Color.Black);
        _videoView = new NativeVideoView(this);
        var videoLp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        {
            Gravity = GravityFlags.Center
        };
        videoContainer.AddView(_videoView, videoLp);
        _playerOverlay.AddView(videoContainer, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _videoView.Prepared += (_, _) =>
        {
            if (!_isPlayerVisible)
            {
                try { _videoView.StopPlayback(); } catch { }
                return;
            }
            _isVideoPlayingReady = true;
            if (_bufferingCard is not null) _bufferingCard.Visibility = ViewStates.Gone;
            if (_osdContainer is not null) _osdContainer.Visibility = ViewStates.Visible;
            _lastUserInteraction = DateTimeOffset.UtcNow;

            if (_currentMeta is { ResumePositionMs: > 3000 } meta && _videoView.Duration > meta.ResumePositionMs + 5000)
            {
                _videoView.SeekTo((int)meta.ResumePositionMs);
            }

            _videoView.Start();
            _bottomPlayPauseBtn?.SetImageBitmap(_pauseIconBmp);
        };

        _videoView.Completion += (_, _) =>
        {
            if (_currentMeta is { HasNextEpisode: true })
            {
                _ = PlayNextEpisodeAsync();
            }
            else
            {
                _bottomPlayPauseBtn?.SetImageBitmap(_playIconBmp);
                if (_osdContainer is not null) _osdContainer.Visibility = ViewStates.Visible;
            }
        };

        _videoView.Error += (_, e) =>
        {
            _isVideoPlayingReady = false;
            if (_loadingStatusText is not null)
            {
                _loadingStatusText.SetTextColor(Color.ParseColor("#FCA5A5"));
                _loadingStatusText.Text = $"Este códec requiere reproductor externo ({e.What}). Pulsa 'App Externa'.";
            }
            if (_bufferingCard is not null) _bufferingCard.Visibility = ViewStates.Visible;
            e.Handled = true;
        };

        // 2) Controles OSD durante la reproducción
        _osdContainer = new FrameLayout(this);

        // Barra superior OSD minimalista
        var topBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        topBar.SetGravity(GravityFlags.CenterVertical);
        topBar.SetBackgroundColor(Color.Argb(165, 7, 9, 14));
        topBar.SetPadding(Dp(12), Dp(7), Dp(12), Dp(7));

        var backBtn = MakeVectorIconButton((canvas, paint, s) =>
        {
            var path = new global::Android.Graphics.Path();
            path.MoveTo(s * 0.58f, s * 0.28f);
            path.LineTo(s * 0.36f, s * 0.50f);
            path.LineTo(s * 0.58f, s * 0.72f);
            canvas.DrawPath(path, paint);
        }, 34f, "#1EFFFFFF", density);
        backBtn.ContentDescription = "Volver";
        backBtn.Click += async (_, _) => await ClosePlayerAsync();

        var titleStack = new LinearLayout(this) { Orientation = Orientation.Vertical };
        titleStack.SetPadding(Dp(10), 0, Dp(8), 0);

        _osdAnimeTitle = new TextView(this) { Text = "ANIME", TextSize = 13.5f };
        _osdAnimeTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _osdAnimeTitle.SetTextColor(Color.White);
        _osdAnimeTitle.SetSingleLine(true);
        _osdAnimeTitle.Ellipsize = TextUtils.TruncateAt.End;

        _osdEpisodeSub = new TextView(this) { Text = "", TextSize = 11f };
        _osdEpisodeSub.SetTextColor(Color.ParseColor("#FFB066"));
        _osdEpisodeSub.SetSingleLine(true);
        _osdEpisodeSub.Ellipsize = TextUtils.TruncateAt.End;

        titleStack.AddView(_osdAnimeTitle);
        titleStack.AddView(_osdEpisodeSub);

        var rotateBtn = MakeVectorIconButton((canvas, paint, s) =>
        {
            var m = s * 0.28f;
            var len = s * 0.14f;
            var r = s - m;
            // Esquinas minimalistas de rotación / pantalla completa
            canvas.DrawLine(m, m, m + len, m, paint);
            canvas.DrawLine(m, m, m, m + len, paint);
            canvas.DrawLine(r, m, r - len, m, paint);
            canvas.DrawLine(r, m, r, m + len, paint);
            canvas.DrawLine(m, r, m + len, r, paint);
            canvas.DrawLine(m, r, m, r - len, paint);
            canvas.DrawLine(r, r, r - len, r, paint);
            canvas.DrawLine(r, r, r, r - len, paint);
        }, 34f, "#1EFFFFFF", density);
        rotateBtn.ContentDescription = "Girar pantalla";
        rotateBtn.Click += (_, _) => ToggleOrientation();

        _saveChapterBtn = new CircularDownloadProgressView(this, density)
        {
            ContentDescription = "Descargar capítulo"
        };
        _saveChapterBtn.Click += (_, _) =>
        {
            _lastUserInteraction = DateTimeOffset.UtcNow;
            if (_server is null || _saveChapterBtn.IsDownloading) return;
            _server.Streamer.MarkCurrentSessionForDownload();
            _saveChapterBtn.SetDownloadState(true, 0.0);
        };

        topBar.AddView(backBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)));
        topBar.AddView(titleStack, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        topBar.AddView(_saveChapterBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { RightMargin = Dp(8) });
        topBar.AddView(rotateBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)));

        _osdContainer.AddView(topBar, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Top
        });

        // Barra inferior minimalista (Tiempo + SeekBar + Comandos + Siguiente Episodio)
        var bottomStack = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bottomStack.SetBackgroundColor(Color.Argb(180, 7, 9, 14));
        bottomStack.SetPadding(Dp(12), Dp(6), Dp(12), Dp(8));

        var seekRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        seekRow.SetGravity(GravityFlags.CenterVertical);

        _playerTimeCurrent = new TextView(this) { Text = "00:00", TextSize = 11.5f };
        _playerTimeCurrent.SetTextColor(Color.White);

        _seekBar = new SeekBar(this) { Max = 1000 };
        _seekBar.ProgressTintList = ColorStateList.ValueOf(Color.ParseColor("#F47521"));
        _seekBar.ThumbTintList = ColorStateList.ValueOf(Color.ParseColor("#FF9F43"));
        _seekBar.StartTrackingTouch += (_, _) =>
        {
            _isDraggingSeek = true;
            _lastUserInteraction = DateTimeOffset.UtcNow;
        };
        _seekBar.StopTrackingTouch += (_, e) =>
        {
            _isDraggingSeek = false;
            _lastUserInteraction = DateTimeOffset.UtcNow;
            if (_videoView is { Duration: > 0 } vv && e.SeekBar is not null)
            {
                vv.SeekTo((int)(e.SeekBar.Progress / 1000.0 * vv.Duration));
            }
        };

        _playerTimeTotal = new TextView(this) { Text = "00:00", TextSize = 11.5f };
        _playerTimeTotal.SetTextColor(Color.ParseColor("#A0A0A8"));

        seekRow.AddView(_playerTimeCurrent);
        seekRow.AddView(_seekBar, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            LeftMargin = Dp(8),
            RightMargin = Dp(8)
        });
        seekRow.AddView(_playerTimeTotal);
        bottomStack.AddView(seekRow);

        // Fila inferior de comandos minimalistas cuando se abre la barra de tiempo
        var cmdRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        cmdRow.SetGravity(GravityFlags.CenterVertical);
        cmdRow.SetPadding(0, Dp(2), 0, 0);

        var cmdLeft = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        cmdLeft.SetGravity(GravityFlags.CenterVertical);

        var bottomRewBtn = MakeMinimalOsdButton("−10s", "#14FFFFFF", null, density);
        bottomRewBtn.Click += (_, _) => SeekRelativeMs(-10000);

        _playIconBmp = MakeVectorBitmap((canvas, paint, s) =>
        {
            paint.SetStyle(Paint.Style.Fill);
            var p = new global::Android.Graphics.Path();
            p.MoveTo(s * 0.36f, s * 0.26f);
            p.LineTo(s * 0.72f, s * 0.50f);
            p.LineTo(s * 0.36f, s * 0.74f);
            p.Close();
            canvas.DrawPath(p, paint);
        }, 32f, density);
        _pauseIconBmp = MakeVectorBitmap((canvas, paint, s) =>
        {
            paint.StrokeWidth = Math.Max(2.2f, 2.2f * density);
            canvas.DrawLine(s * 0.38f, s * 0.28f, s * 0.38f, s * 0.72f, paint);
            canvas.DrawLine(s * 0.62f, s * 0.28f, s * 0.62f, s * 0.72f, paint);
        }, 32f, density);

        _bottomPlayPauseBtn = new ImageButton(this);
        _bottomPlayPauseBtn.SetImageBitmap(_pauseIconBmp);
        _bottomPlayPauseBtn.SetScaleType(ImageView.ScaleType.CenterInside);
        _bottomPlayPauseBtn.SetPadding(0, 0, 0, 0);
        _bottomPlayPauseBtn.Background = MakeRoundedBg("#14FFFFFF", 16f, density);
        _bottomPlayPauseBtn.Click += (_, _) => TogglePlayPause();

        var bottomFwdBtn = MakeMinimalOsdButton("+10s", "#14FFFFFF", null, density);
        bottomFwdBtn.Click += (_, _) => SeekRelativeMs(10000);

        var bottomRotateBtn = MakeVectorIconButton((canvas, paint, s) =>
        {
            var m = s * 0.28f;
            var len = s * 0.14f;
            var r = s - m;
            canvas.DrawLine(m, m, m + len, m, paint);
            canvas.DrawLine(m, m, m, m + len, paint);
            canvas.DrawLine(r, m, r - len, m, paint);
            canvas.DrawLine(r, m, r, m + len, paint);
            canvas.DrawLine(m, r, m + len, r, paint);
            canvas.DrawLine(m, r, m, r - len, paint);
            canvas.DrawLine(r, r, r - len, r, paint);
            canvas.DrawLine(r, r, r, r - len, paint);
        }, 32f, "#14FFFFFF", density);
        bottomRotateBtn.Click += (_, _) =>
        {
            _lastUserInteraction = DateTimeOffset.UtcNow;
            ToggleOrientation();
        };

        var bottomSubBtn = MakeMinimalOsdButton("CC", "#14FFFFFF", null, density);
        bottomSubBtn.ContentDescription = "Subtítulos";
        bottomSubBtn.Click += (_, _) => ShowSubtitlePicker();

        cmdLeft.AddView(bottomRewBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(6) });
        cmdLeft.AddView(_bottomPlayPauseBtn, new LinearLayout.LayoutParams(Dp(32), Dp(32)) { RightMargin = Dp(6) });
        cmdLeft.AddView(bottomFwdBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(6) });
        cmdLeft.AddView(bottomSubBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(6) });
        cmdLeft.AddView(bottomRotateBtn, new LinearLayout.LayoutParams(Dp(32), Dp(32)));

        _nextEpisodeBtn = MakeMinimalOsdButton("Siguiente", "#E6F47521", "#FF9F43", density);
        _nextEpisodeBtn.Visibility = ViewStates.Gone;
        _nextEpisodeBtn.Click += async (_, _) => await PlayNextEpisodeAsync();

        cmdRow.AddView(cmdLeft, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        cmdRow.AddView(_nextEpisodeBtn);
        bottomStack.AddView(cmdRow);

        _osdContainer.AddView(bottomStack, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Bottom
        });

        _playerOverlay.AddView(_osdContainer, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Subtítulos del capítulo (encima de la barra inferior)
        _subtitleOverlay = new TextView(this)
        {
            Gravity = GravityFlags.Center,
            TextSize = 17f,
            Visibility = ViewStates.Gone
        };
        _subtitleOverlay.SetTextColor(Color.White);
        _subtitleOverlay.SetShadowLayer(5f, 0f, 2f, Color.Black);
        _subtitleOverlay.SetBackgroundColor(Color.Argb(115, 0, 0, 0));
        _subtitleOverlay.SetPadding(Dp(12), Dp(4), Dp(12), Dp(4));
        _playerOverlay.AddView(_subtitleOverlay, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Bottom,
            LeftMargin = Dp(28),
            RightMargin = Dp(28),
            BottomMargin = Dp(92)
        });

        // HUD flotante minimalista para Brillo / Volumen / Doble toque
        _gestureHudText = new TextView(this)
        {
            Text = "",
            TextSize = 15f,
            Visibility = ViewStates.Gone
        };
        _gestureHudText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _gestureHudText.SetTextColor(Color.White);
        _gestureHudText.Background = MakeRoundedBg("#CC141519", 999f, density, "#44FFFFFF", 1f);
        _gestureHudText.SetPadding(Dp(18), Dp(9), Dp(18), Dp(9));
        _playerOverlay.AddView(_gestureHudText, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.CenterHorizontal | GravityFlags.Top,
            TopMargin = Dp(58)
        });

        // Animaciones rápidas y translúcidas de toque (Play/Pause centro, -10s izq, +10s der)
        _tapCenterAnimView = MakeTapAnimBubble(78, 26f, density);
        _playerOverlay.AddView(_tapCenterAnimView, new FrameLayout.LayoutParams(Dp(78), Dp(78))
        {
            Gravity = GravityFlags.Center
        });

        _tapLeftAnimView = MakeTapAnimBubble(74, 14f, density);
        _playerOverlay.AddView(_tapLeftAnimView, new FrameLayout.LayoutParams(Dp(74), Dp(74))
        {
            Gravity = GravityFlags.Left | GravityFlags.CenterVertical,
            LeftMargin = Dp(56)
        });

        _tapRightAnimView = MakeTapAnimBubble(74, 14f, density);
        _playerOverlay.AddView(_tapRightAnimView, new FrameLayout.LayoutParams(Dp(74), Dp(74))
        {
            Gravity = GravityFlags.Right | GravityFlags.CenterVertical,
            RightMargin = Dp(56)
        });

        // Gestos táctiles en el reproductor:
        // - 1 toque en zona media: Play / Pause con animación translúcida
        // - 1 toque fuera de zona media: Mostrar / Ocultar controles (pantalla limpia)
        // - Doble toque izq/der: -10s / +10s con animación translúcida
        // - Deslizar vertical izq: Brillo | der: Volumen
        var gestureDetector = new GestureDetector(this, new PlayerGestureListener(
            onSingleTap: (x, y) =>
            {
                if (!_isVideoPlayingReady) return;
                var w = Math.Max(1f, videoContainer.Width);
                var h = Math.Max(1f, videoContainer.Height);
                var inCenterZone = x >= w * 0.28f && x <= w * 0.72f && y >= h * 0.20f && y <= h * 0.80f;
                if (inCenterZone)
                {
                    TogglePlayPause();
                }
                else if (_osdContainer is not null)
                {
                    _lastUserInteraction = DateTimeOffset.UtcNow;
                    _osdContainer.Visibility = _osdContainer.Visibility == ViewStates.Visible
                        ? ViewStates.Gone
                        : ViewStates.Visible;
                }
            },
            onDoubleTap: (x) =>
            {
                if (!_isVideoPlayingReady) return;
                var half = Math.Max(1f, videoContainer.Width / 2f);
                SeekRelativeMs(x >= half ? 10000 : -10000);
            }));

        float dragStartX = 0f;
        float dragStartY = 0f;
        bool isVerticalGesture = false;
        int startVolume = 0;
        float startBrightness = 0.5f;

        videoContainer.Touch += (_, e) =>
        {
            var ev = e.Event;
            if (ev is null)
            {
                e.Handled = false;
                return;
            }

            gestureDetector.OnTouchEvent(ev);

            switch (ev.ActionMasked)
            {
                case MotionEventActions.Down:
                    dragStartX = ev.GetX();
                    dragStartY = ev.GetY();
                    isVerticalGesture = false;
                    if (GetSystemService(AudioService) is global::Android.Media.AudioManager amDown)
                    {
                        startVolume = amDown.GetStreamVolume(global::Android.Media.Stream.Music);
                    }
                    var attr = Window?.Attributes;
                    startBrightness = attr is { ScreenBrightness: >= 0f } ? attr.ScreenBrightness : 0.5f;
                    break;

                case MotionEventActions.Move:
                    if (!_isVideoPlayingReady) break;
                    var dx = ev.GetX() - dragStartX;
                    var dy = dragStartY - ev.GetY();
                    if (!isVerticalGesture && Math.Abs(dy) > Dp(18) && Math.Abs(dy) > Math.Abs(dx) * 1.3f)
                    {
                        isVerticalGesture = true;
                    }
                    if (isVerticalGesture)
                    {
                        var containerH = Math.Max(200f, videoContainer.Height * 0.72f);
                        var deltaRatio = dy / containerH;
                        var half = Math.Max(1f, videoContainer.Width / 2f);

                        if (dragStartX >= half)
                        {
                            if (GetSystemService(AudioService) is global::Android.Media.AudioManager amMove)
                            {
                                var maxVol = Math.Max(1, amMove.GetStreamMaxVolume(global::Android.Media.Stream.Music));
                                var targetVol = Math.Clamp((int)Math.Round(startVolume + deltaRatio * maxVol), 0, maxVol);
                                amMove.SetStreamVolume(global::Android.Media.Stream.Music, targetVol, 0);
                                var pct = (int)Math.Round(targetVol * 100.0 / maxVol);
                                ShowGestureHud($"Volumen {pct}%");
                            }
                        }
                        else if (Window is not null)
                        {
                            var lp = Window.Attributes;
                            if (lp is not null)
                            {
                                var targetBright = Math.Clamp(startBrightness + deltaRatio, 0.02f, 1.0f);
                                lp.ScreenBrightness = targetBright;
                                Window.Attributes = lp;
                                var pct = (int)Math.Round(targetBright * 100.0);
                                ShowGestureHud($"Brillo {pct}%");
                            }
                        }
                    }
                    break;
            }

            e.Handled = true;
        };

        // 3) BufferingCard Cinematográfica (idéntica a la pantalla de carga de PC)
        _bufferingCard = new FrameLayout(this) { Clickable = true };
        _bufferingCard.SetBackgroundColor(Color.ParseColor("#07090F"));

        _loadingBackdropImg = new ImageView(this);
        _loadingBackdropImg.SetScaleType(ImageView.ScaleType.CenterCrop);
        _loadingBackdropImg.Alpha = 0.26f;
        _bufferingCard.AddView(_loadingBackdropImg, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        var scrimView = new View(this);
        scrimView.SetBackgroundColor(Color.Argb(175, 7, 9, 15));
        _bufferingCard.AddView(scrimView, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Barra superior en BufferingCard (botón cerrar minimalista X)
        var loadingTopRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        loadingTopRow.SetPadding(Dp(16), Dp(14), Dp(16), Dp(10));
        loadingTopRow.SetGravity(GravityFlags.CenterVertical | GravityFlags.Right);

        var cancelLoadBtn = MakeVectorIconButton((canvas, paint, s) =>
        {
            var m = s * 0.34f;
            var r = s - m;
            canvas.DrawLine(m, m, r, r, paint);
            canvas.DrawLine(r, m, m, r, paint);
        }, 36f, "#22FFFFFF", density);
        cancelLoadBtn.ContentDescription = "Cancelar";
        cancelLoadBtn.Click += async (_, _) => await ClosePlayerAsync();

        loadingTopRow.AddView(cancelLoadBtn, new LinearLayout.LayoutParams(Dp(36), Dp(36)));

        _bufferingCard.AddView(loadingTopRow, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Top
        });

        // Tarjeta central con Póster + Nombre del Anime + Episodio + Barra de carga
        var centerCard = new LinearLayout(this) { Orientation = Orientation.Vertical };
        centerCard.SetGravity(GravityFlags.CenterHorizontal);
        centerCard.SetPadding(Dp(24), Dp(20), Dp(24), Dp(20));

        var posterFrame = new FrameLayout(this)
        {
            Background = MakeRoundedBg("#141519", 14f, density, "#55FFFFFF", 1.5f),
            ClipToOutline = true
        };
        posterFrame.SetPadding(Dp(2), Dp(2), Dp(2), Dp(2));

        _loadingPosterImg = new ImageView(this);
        _loadingPosterImg.SetScaleType(ImageView.ScaleType.CenterCrop);
        posterFrame.AddView(_loadingPosterImg, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        centerCard.AddView(posterFrame, new LinearLayout.LayoutParams(Dp(126), Dp(180))
        {
            BottomMargin = Dp(16)
        });

        _loadingAnimeTitle = new TextView(this)
        {
            Text = "CARGANDO ANIME",
            TextSize = 21,
            Gravity = GravityFlags.Center
        };
        _loadingAnimeTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _loadingAnimeTitle.SetTextColor(Color.White);
        _loadingAnimeTitle.SetMaxLines(2);
        _loadingAnimeTitle.Ellipsize = TextUtils.TruncateAt.End;
        centerCard.AddView(_loadingAnimeTitle, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(6)
        });

        _loadingEpisodeTag = new TextView(this)
        {
            Text = "",
            TextSize = 14,
            Gravity = GravityFlags.Center
        };
        _loadingEpisodeTag.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _loadingEpisodeTag.SetTextColor(Color.ParseColor("#F47521"));
        _loadingEpisodeTag.SetSingleLine(true);
        _loadingEpisodeTag.Ellipsize = TextUtils.TruncateAt.End;
        centerCard.AddView(_loadingEpisodeTag, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(18)
        });

        _loadingProgressBar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Indeterminate = true,
            Max = 100
        };
        _loadingProgressBar.IndeterminateTintList = ColorStateList.ValueOf(Color.ParseColor("#F47521"));
        _loadingProgressBar.ProgressTintList = ColorStateList.ValueOf(Color.ParseColor("#F47521"));
        centerCard.AddView(_loadingProgressBar, new LinearLayout.LayoutParams(Dp(240), Dp(8))
        {
            BottomMargin = Dp(10)
        });

        _loadingStatusText = new TextView(this)
        {
            Text = "Conectando con la fuente...",
            TextSize = 12.5f,
            Gravity = GravityFlags.Center
        };
        _loadingStatusText.SetTextColor(Color.ParseColor("#CBD5E1"));
        centerCard.AddView(_loadingStatusText);

        _bufferingCard.AddView(centerCard, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Center
        });

        _playerOverlay.AddView(_bufferingCard, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _playerOverlay.Visibility = ViewStates.Gone;
        _rootLayout.AddView(_playerOverlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    private Bitmap MakeVectorBitmap(Action<Canvas, Paint, float> drawIcon, float sizeDp, float density)
    {
        var px = (int)Math.Round(sizeDp * density);
        var bmp = Bitmap.CreateBitmap(px, px, Bitmap.Config.Argb8888!);
        using (var canvas = new Canvas(bmp))
        using (var paint = new Paint(PaintFlags.AntiAlias))
        {
            paint.Color = Color.White;
            paint.SetStyle(Paint.Style.Stroke);
            paint.StrokeWidth = Math.Max(2f, 1.9f * density);
            paint.StrokeCap = Paint.Cap.Round;
            paint.StrokeJoin = Paint.Join.Round;
            drawIcon(canvas, paint, px);
        }
        return bmp;
    }

    private ImageButton MakeVectorIconButton(Action<Canvas, Paint, float> drawIcon, float sizeDp, string bgHex, float density)
    {
        var bmp = MakeVectorBitmap(drawIcon, sizeDp, density);

        var btn = new ImageButton(this);
        btn.SetImageBitmap(bmp);
        btn.SetScaleType(ImageView.ScaleType.CenterInside);
        btn.SetPadding(0, 0, 0, 0);
        btn.Background = MakeRoundedBg(bgHex, sizeDp / 2f, density);
        return btn;
    }

    private Button MakeMinimalOsdButton(string text, string bgHex, string? strokeHex, float density, float textSizeSp = 11.5f)
    {
        var b = new Button(this)
        {
            Text = text,
            TextSize = textSizeSp
        };
        b.SetAllCaps(false);
        b.SetTextColor(Color.White);
        b.Background = MakeRoundedBg(bgHex, 999f, density, strokeHex, 0.8f);
        b.SetPadding(Dp(10), Dp(3), Dp(10), Dp(3));
        b.SetMinHeight(0);
        b.SetMinimumHeight(Dp(28));
        b.SetMinWidth(0);
        b.SetMinimumWidth(0);
        return b;
    }

    private Button MakePillButton(string text, string bgHex, string strokeHex, float density)
    {
        var b = new Button(this)
        {
            Text = text,
            TextSize = 12.5f
        };
        b.SetAllCaps(false);
        b.SetTextColor(Color.White);
        b.Background = MakeRoundedBg(bgHex, 10f, density, strokeHex, 1f);
        b.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
        b.SetMinimumHeight(Dp(36));
        b.SetMinimumWidth(0);
        return b;
    }

    private Button MakeCircleButton(string text, float sizeDp, string bgHex, string strokeHex, float density, float fontSizeSp)
    {
        var b = new Button(this)
        {
            Text = text,
            TextSize = fontSizeSp
        };
        b.SetAllCaps(false);
        b.SetTextColor(Color.White);
        b.Background = MakeRoundedBg(bgHex, sizeDp / 2f, density, strokeHex, 1.5f);
        b.SetPadding(0, 0, 0, 0);
        b.SetMinimumHeight(0);
        b.SetMinimumWidth(0);
        return b;
    }

    private void ToggleOrientation()
    {
        _lastUserInteraction = DateTimeOffset.UtcNow;
        RequestedOrientation = RequestedOrientation == ScreenOrientation.SensorLandscape
            ? ScreenOrientation.Portrait
            : ScreenOrientation.SensorLandscape;
    }

    private void OnSessionStarting(SessionVisualMetadata meta)
    {
        RunOnUiThread(() =>
        {
            try
            {
                EnsurePlayerOverlayBuilt();
                _currentMeta = meta;
                ClearActiveSubtitle();
                _activePlaybackUrl = null;
                _isVideoPlayingReady = false;
                _isPlayerVisible = true;
                _lastSavedHistoryMs = 0;

                _videoView?.StopPlayback();

                var cleanAnime = !string.IsNullOrWhiteSpace(meta.AnimeTitle) ? meta.AnimeTitle : meta.EpisodeTitle;
                var epSub = !string.IsNullOrWhiteSpace(meta.EpisodeTag) ? meta.EpisodeTag : meta.EpisodeTitle;

                if (_loadingAnimeTitle is not null) _loadingAnimeTitle.Text = cleanAnime.ToUpperInvariant();
                if (_loadingEpisodeTag is not null) _loadingEpisodeTag.Text = epSub;
                if (_loadingStatusText is not null)
                {
                    _loadingStatusText.SetTextColor(Color.ParseColor("#CBD5E1"));
                    _loadingStatusText.Text = "Obteniendo stream del episodio...";
                }
                if (_loadingProgressBar is not null) _loadingProgressBar.Indeterminate = true;

                if (_osdAnimeTitle is not null) _osdAnimeTitle.Text = cleanAnime;
                if (_osdEpisodeSub is not null) _osdEpisodeSub.Text = epSub;
                if (_nextEpisodeBtn is not null)
                    _nextEpisodeBtn.Visibility = meta.HasNextEpisode ? ViewStates.Visible : ViewStates.Gone;

                var alreadyDownloaded = _server?.Streamer.FindExistingDownloadedFile(meta.EpisodeTitle) is not null;
                _saveChapterBtn?.SetDownloadState(alreadyDownloaded, alreadyDownloaded ? 100.0 : 0.0);

                if (_loadingPosterImg is not null) _loadingPosterImg.SetImageBitmap(null);
                if (_loadingBackdropImg is not null) _loadingBackdropImg.SetImageBitmap(null);

                if (_osdContainer is not null) _osdContainer.Visibility = ViewStates.Gone;
                if (_bufferingCard is not null) _bufferingCard.Visibility = ViewStates.Visible;
                if (_playerOverlay is not null) _playerOverlay.Visibility = ViewStates.Visible;

                SetImmersiveFullscreen(true);
                StartTelemetryAndProgressTicker();
                _ = LoadArtworkBitmapsAsync(meta.CoverImageUrl, meta.BannerImageUrl ?? meta.CoverImageUrl);
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show();
            }
        });
    }

    private async Task LoadArtworkBitmapsAsync(string? posterUrl, string? backdropUrl)
    {
        _artworkLoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _artworkLoadCts = cts;

        try
        {
            if (!string.IsNullOrWhiteSpace(posterUrl))
            {
                var bmp = await FetchBitmapAsync(posterUrl, cts.Token).ConfigureAwait(false);
                if (bmp is not null && !cts.IsCancellationRequested)
                {
                    RunOnUiThread(() => _loadingPosterImg?.SetImageBitmap(bmp));
                }
            }

            if (!string.IsNullOrWhiteSpace(backdropUrl))
            {
                var bgBmp = await FetchBitmapAsync(backdropUrl, cts.Token).ConfigureAwait(false);
                if (bgBmp is not null && !cts.IsCancellationRequested)
                {
                    RunOnUiThread(() => _loadingBackdropImg?.SetImageBitmap(bgBmp));
                }
            }
        }
        catch { }
    }

    private async Task<Bitmap?> FetchBitmapAsync(string rawUrl, CancellationToken ct)
    {
        try
        {
            var fullUrl = rawUrl.StartsWith("/", StringComparison.Ordinal) && _server is not null
                ? $"{_server.BaseUrl}{rawUrl}"
                : rawUrl;
            var bytes = await ImageHttp.GetByteArrayAsync(fullUrl, ct).ConfigureAwait(false);
            return await Task.Run(() => DecodeSampledBitmap(bytes), ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    // Las portadas y banners suelen venir en 2K/4K. Decodificarlas a tamaño completo
    // durante la reproducción sumaba presión de memoria y podía cerrar la app.
    private Bitmap? DecodeSampledBitmap(byte[] bytes)
    {
        try
        {
            var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bounds);
            if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0)
            {
                return BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length);
            }

            var maxWidth = Math.Max(1, Resources?.DisplayMetrics?.WidthPixels ?? 1080);
            var maxHeight = Math.Max(1, Resources?.DisplayMetrics?.HeightPixels ?? 1920);
            var sample = 1;
            while (sample < 8 &&
                   (bounds.OutWidth / sample > maxWidth || bounds.OutHeight / sample > maxHeight))
            {
                sample *= 2;
            }

            var options = new BitmapFactory.Options { InSampleSize = sample };
            return BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
        }
        catch
        {
            return null;
        }
    }

    private void OnStreamReady(CancellableTorrentStream stream, string title)
    {
        if (_server is null) return;
        var st = _server.Streamer.GetStatus();
        var fileName = Uri.EscapeDataString(st.ActiveFileName ?? "video.mp4");
        var url = $"http://127.0.0.1:{_server.Port}/api/stream/{st.SessionId}/{Math.Max(0, st.ActiveFileIndex)}/{fileName}";
        StartPlaybackOnUi(url, title, null);
    }

    private void OnDirectStreamReady(string streamUrl, string title, string? referer)
    {
        var effectiveUrl = streamUrl;
        var effectiveReferer = referer;

        if (_server is not null && streamUrl.Contains("/api/proxy-stream/", StringComparison.OrdinalIgnoreCase))
        {
            var (rawTarget, rawRef) = _server.Streamer.GetDirectStreamTarget();
            if (!string.IsNullOrWhiteSpace(rawTarget) &&
                !rawTarget.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase))
            {
                effectiveUrl = rawTarget;
                effectiveReferer ??= rawRef;
            }
        }

        StartPlaybackOnUi(effectiveUrl, title, effectiveReferer);
    }

    private void OnSessionFailed(string message)
    {
        RunOnUiThread(() =>
        {
            if (_isPlayerVisible && _loadingStatusText is not null)
            {
                _loadingStatusText.SetTextColor(Color.ParseColor("#FCA5A5"));
                _loadingStatusText.Text = $"No se pudo cargar: {message}";
                if (_loadingProgressBar is not null) _loadingProgressBar.Indeterminate = false;
                if (_bufferingCard is not null) _bufferingCard.Visibility = ViewStates.Visible;
            }
            else
            {
                Toast.MakeText(this, $"Error de stream: {message}", ToastLength.Long)?.Show();
            }
        });
    }

    private void StartPlaybackOnUi(string streamUrl, string title, string? referer)
    {
        RunOnUiThread(() =>
        {
            try
            {
                if (!_isPlayerVisible) return;
                EnsurePlayerOverlayBuilt();
                _activePlaybackUrl = streamUrl;

                if (_osdEpisodeSub is not null && !string.IsNullOrWhiteSpace(title))
                {
                    _osdEpisodeSub.Text = title;
                }

                if (_loadingStatusText is not null)
                {
                    _loadingStatusText.SetTextColor(Color.ParseColor("#6EE7B7"));
                    _loadingStatusText.Text = "Abriendo stream de video...";
                }

                if (_playerOverlay is not null) _playerOverlay.Visibility = ViewStates.Visible;
                RequestedOrientation = ScreenOrientation.SensorLandscape;
                SetImmersiveFullscreen(true);

                if (_videoView is not null)
                {
                    _videoView.StopPlayback();
                    var headers = new System.Collections.Generic.Dictionary<string, string>
                    {
                        ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
                    };
                    if (!string.IsNullOrWhiteSpace(referer))
                    {
                        headers["Referer"] = referer;
                        if (Uri.TryCreate(referer, UriKind.Absolute, out var refUri))
                        {
                            headers["Origin"] = $"{refUri.Scheme}://{refUri.Authority}";
                        }
                    }

                    _videoView.SetVideoURI(AndroidUri.Parse(streamUrl), headers);
                    _videoView.RequestFocus();
                    _videoView.Start();
                }

                StartTelemetryAndProgressTicker();
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, $"No se pudo reproducir: {ex.Message}", ToastLength.Long)?.Show();
            }
        });
    }

    private async Task PlayNextEpisodeAsync()
    {
        if (_server is null || _currentMeta is not { HasNextEpisode: true } meta) return;

        var nextList = meta.NextEpisodes ?? [];
        var first = nextList.FirstOrDefault();
        var nextTorrent = meta.NextEpisodeTorrentUrl ?? first?.TorrentUrl;
        var nextMagnet = meta.NextEpisodeMagnetUri ?? first?.MagnetUri;
        var nextWeb = meta.NextEpisodeWebStreamPageUrl ?? first?.WebStreamPageUrl;
        var nextDirect = meta.NextEpisodeDirectStreamUrl ?? first?.DirectStreamUrl;
        var nextTitle = meta.NextEpisodeTitle ?? first?.Title ?? meta.AnimeTitle;
        var nextTag = meta.NextEpisodeTag ?? first?.EpisodeTag;
        var remaining = nextList.Count > 1 ? nextList.Skip(1).ToList() : [];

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
                NextEpisodes: remaining));
        }
        catch (Exception ex)
        {
            RunOnUiThread(() => Toast.MakeText(this, $"Error en siguiente episodio: {ex.Message}", ToastLength.Long)?.Show());
        }
    }

    private void OpenInExternalAndroidPlayer()
    {
        if (string.IsNullOrWhiteSpace(_activePlaybackUrl))
        {
            Toast.MakeText(this, "Aún obteniendo enlace del stream, espera un segundo...", ToastLength.Short)?.Show();
            return;
        }
        try
        {
            var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(AndroidUri.Parse(_activePlaybackUrl), "video/*");
            intent.AddFlags(ActivityFlags.NewTask);
            StartActivity(Intent.CreateChooser(intent, "Reproducir anime en..."));
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, $"No se encontró reproductor externo: {ex.Message}", ToastLength.Short)?.Show();
        }
    }

    private void ShowSubtitlePicker()
    {
        _lastUserInteraction = DateTimeOffset.UtcNow;
        var tracks = _server?.Streamer.GetStatus().SubtitleTracks ?? [];
        if (tracks.Count == 0)
        {
            Toast.MakeText(this, "Este capítulo no trae subtítulos.", ToastLength.Short)?.Show();
            return;
        }

        var options = new string[tracks.Count + 1];
        options[0] = "Desactivado";
        for (var i = 0; i < tracks.Count; i++)
        {
            options[i + 1] = tracks[i].Label;
        }

        var builder = new AlertDialog.Builder(this);
        builder.SetTitle("Subtítulos");
        builder.SetItems(options, (_, args) =>
        {
            if (args.Which == 0)
            {
                ClearActiveSubtitle();
                return;
            }

            _ = LoadSubtitleTrackAsync(tracks[args.Which - 1]);
        });
        builder.Show();
    }

    private async Task LoadSubtitleTrackAsync(SubtitleTrackInfo track)
    {
        var server = _server;
        if (server is null)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _subtitleLoadGeneration);
        Toast.MakeText(this, "Cargando subtítulo...", ToastLength.Short)?.Show();

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(75) };
            var url = track.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? track.Url
                : server.BaseUrl.TrimEnd('/') + (track.Url.StartsWith('/') ? track.Url : "/" + track.Url);

            var vtt = await http.GetStringAsync(url).ConfigureAwait(false);
            var cues = ParseVtt(vtt);
            if (generation != Volatile.Read(ref _subtitleLoadGeneration))
            {
                return;
            }

            RunOnUiThread(() =>
            {
                if (generation != _subtitleLoadGeneration)
                {
                    return;
                }

                _subtitleCues = cues;
                if (_subtitleOverlay is not null)
                {
                    _subtitleOverlay.Text = "";
                }
                UpdateSubtitleOverlay(_videoView?.CurrentPosition ?? 0);
            });
        }
        catch (Exception ex)
        {
            if (generation != Volatile.Read(ref _subtitleLoadGeneration))
            {
                return;
            }

            RunOnUiThread(() => Toast.MakeText(
                this,
                $"No se pudo cargar el subtítulo: {ex.Message}",
                ToastLength.Long)?.Show());
        }
    }

    private void ClearActiveSubtitle()
    {
        Interlocked.Increment(ref _subtitleLoadGeneration);
        _subtitleCues = [];
        if (_subtitleOverlay is not null)
        {
            _subtitleOverlay.Text = "";
            _subtitleOverlay.Visibility = ViewStates.Gone;
        }
    }

    private static List<SubtitleCue> ParseVtt(string vtt)
    {
        var cues = new List<SubtitleCue>();
        var normalized = vtt.Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (var block in normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n');
            var timingIndex = Array.FindIndex(lines, l => l.Contains("-->", StringComparison.Ordinal));
            if (timingIndex < 0)
            {
                continue;
            }

            var timing = lines[timingIndex];
            var arrow = timing.IndexOf("-->", StringComparison.Ordinal);
            if (arrow < 0)
            {
                continue;
            }

            var startText = timing[..arrow].Trim();
            var endText = timing[(arrow + 3)..].Trim().Split(' ')[0];
            if (!TryParseVttTime(startText, out var start) || !TryParseVttTime(endText, out var end))
            {
                continue;
            }

            var text = string.Join("\n", lines.Skip(timingIndex + 1)).Trim();
            if (text.Length == 0)
            {
                continue;
            }

            text = Regex.Replace(text, "<[^>]+>", string.Empty);
            cues.Add(new SubtitleCue((long)start.TotalMilliseconds, (long)end.TotalMilliseconds, text));
        }

        cues.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return cues;
    }

    private static bool TryParseVttTime(string value, out TimeSpan result)
        => TimeSpan.TryParse(value.Trim(), CultureInfo.InvariantCulture, out result) && result >= TimeSpan.Zero;

    private void UpdateSubtitleOverlay(int positionMs)
    {
        if (_subtitleOverlay is null)
        {
            return;
        }

        if (_subtitleCues.Count == 0)
        {
            if (_subtitleOverlay.Visibility != ViewStates.Gone)
            {
                _subtitleOverlay.Text = "";
                _subtitleOverlay.Visibility = ViewStates.Gone;
            }
            return;
        }

        SubtitleCue? active = null;
        var lo = 0;
        var hi = _subtitleCues.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var cue = _subtitleCues[mid];
            if (positionMs < cue.StartMs)
            {
                hi = mid - 1;
            }
            else if (positionMs > cue.EndMs)
            {
                lo = mid + 1;
            }
            else
            {
                active = cue;
                break;
            }
        }

        if (active is null)
        {
            if (_subtitleOverlay.Visibility != ViewStates.Gone)
            {
                _subtitleOverlay.Text = "";
                _subtitleOverlay.Visibility = ViewStates.Gone;
            }
            return;
        }

        if (_subtitleOverlay.Text != active.Value.Text)
        {
            _subtitleOverlay.Text = active.Value.Text;
        }
        _subtitleOverlay.Visibility = ViewStates.Visible;
    }

    private void StartTelemetryAndProgressTicker()
    {
        if (_uiHandler is null) return;
        if (_telemetryRunnable is not null)
            _uiHandler.RemoveCallbacks(_telemetryRunnable);

        _telemetryRunnable = new Java.Lang.Runnable(() =>
        {
            if (!_isPlayerVisible) return;

            try
            {
                if (_server is not null)
                {
                    var st = _server.Streamer.GetStatus();
                    if (!_isVideoPlayingReady && st.Active && st.DownloadSpeedBytes > 0 && _loadingStatusText is not null)
                    {
                        var mbps = st.DownloadSpeedBytes / (1024.0 * 1024.0);
                        _loadingStatusText.Text = $"Cargando P2P · {mbps:0.0} MB/s · {st.Seeds} seeds ({st.ActiveFileProgress:0}%)";
                    }

                    if (_saveChapterBtn is not null)
                    {
                        if (_server.Streamer.IsSavingAsDownload)
                        {
                            _saveChapterBtn.SetDownloadState(true, st.ActiveFileProgress);
                        }
                        else if (_saveChapterBtn.IsDownloading && _server.Streamer.FindExistingDownloadedFile(_currentMeta?.EpisodeTitle) is null)
                        {
                            _saveChapterBtn.SetDownloadState(false, 0.0);
                        }
                    }
                }

                if (_isVideoPlayingReady && _videoView is { Duration: > 0 } vv)
                {
                    var pos = vv.CurrentPosition;
                    var len = vv.Duration;
                    if (!_isDraggingSeek && _seekBar is not null)
                    {
                        _seekBar.Progress = (int)Math.Clamp(pos * 1000.0 / len, 0, 1000);
                    }
                    if (_playerTimeCurrent is not null) _playerTimeCurrent.Text = FormatMs(pos);
                    if (_playerTimeTotal is not null) _playerTimeTotal.Text = FormatMs(len);
                    UpdateSubtitleOverlay(pos);

                    // Auto-ocultar OSD tras 4 segundos de reproducción continua
                    if (vv.IsPlaying && _osdContainer is { Visibility: ViewStates.Visible } &&
                        (DateTimeOffset.UtcNow - _lastUserInteraction).TotalSeconds > 4.0)
                    {
                        _osdContainer.Visibility = ViewStates.Gone;
                    }

                    // Guardar progreso en "Continuar Viendo" cada 5s
                    if (Math.Abs(pos - _lastSavedHistoryMs) >= 5000)
                    {
                        _lastSavedHistoryMs = pos;
                        _ = SaveWatchProgressAsync(pos, len);
                    }
                }
            }
            catch { }

            _uiHandler.PostDelayed(_telemetryRunnable!, 450);
        });
        _uiHandler.Post(_telemetryRunnable);
    }

    private async Task SaveWatchProgressAsync(long posMs, long durMs)
    {
        if (_server is null || _currentMeta is null || durMs <= 0) return;
        try
        {
            await _server.Store.UpsertWatchProgressAsync(new WatchHistoryItem
            {
                Key = _currentMeta.HistoryKey,
                Title = _currentMeta.EpisodeTitle,
                AnimeTitle = _currentMeta.AnimeTitle,
                EpisodeTag = _currentMeta.EpisodeTag,
                CoverImageUrl = _currentMeta.CoverImageUrl,
                BannerImageUrl = _currentMeta.BannerImageUrl,
                AccentColor = _currentMeta.AccentColor,
                TorrentUrl = _currentMeta.TorrentUrl,
                MagnetUri = _currentMeta.MagnetUri,
                WebStreamPageUrl = _currentMeta.WebStreamPageUrl,
                DirectStreamUrl = _currentMeta.DirectStreamUrl,
                PositionMs = posMs,
                DurationMs = durMs
            }).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task ClosePlayerAsync()
    {
        if (_videoView is { Duration: > 0, CurrentPosition: > 3000 } vv)
        {
            await SaveWatchProgressAsync(vv.CurrentPosition, vv.Duration);
        }

        _isPlayerVisible = false;
        _isVideoPlayingReady = false;
        _artworkLoadCts?.Cancel();
        ClearActiveSubtitle();

        if (_uiHandler is not null && _telemetryRunnable is not null)
            _uiHandler.RemoveCallbacks(_telemetryRunnable);

        _videoView?.StopPlayback();
        if (_playerOverlay is not null) _playerOverlay.Visibility = ViewStates.Gone;

        SetImmersiveFullscreen(false);
        RequestedOrientation = ScreenOrientation.Unspecified;
        if (Window?.Attributes is { } winAttr)
        {
            winAttr.ScreenBrightness = -1f;
            Window.Attributes = winAttr;
        }

        if (_server is not null)
        {
            try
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
            catch { }
            RunOnUiThread(() => _webView?.EvaluateJavascript("window.refreshAppConfig && window.refreshAppConfig()", null));
        }
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (_remoteController?.IsOverlayVisible == true)
        {
            if (keyCode == Keycode.Back)
            {
                _remoteController.Hide();
                return true;
            }
            if (_remoteController.HandleVolumeKey(keyCode))
            {
                return true;
            }
        }

        if (keyCode == Keycode.Back)
        {
            return HandleBackNavigation();
        }
        return base.OnKeyDown(keyCode, e);
    }

    [Obsolete("Deprecated in Android 13; mantenido para Android <= 12")]
    public override void OnBackPressed()
    {
        HandleBackNavigation();
    }

    private sealed class BackInvokedCallback(MainActivity activity) : Java.Lang.Object, global::Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked() => activity.RunOnUiThread(() => activity.HandleBackNavigation());
    }

    private bool HandleBackNavigation()
    {
        // El mando PC es una capa nativa: atrás siempre debe cerrarla antes de
        // delegar al WebView, o la app quedaba con la pantalla negra.
        if (_remoteController?.IsOverlayVisible == true)
        {
            _remoteController.Hide();
            if (_webView is not null)
            {
                _webView.Visibility = ViewStates.Visible;
                _webView.RequestFocus();
            }
            return true;
        }

        if (_isPlayerVisible)
        {
            _ = ClosePlayerAsync();
            return true;
        }

        // Nunca navegar el historial del WebView: la primera entrada es el splash
        // local y volver a ella dejaba la interfaz en blanco/negro para siempre.
        if (_webView is not null && IsAppUrl(_webView.Url))
        {
            _webView.EvaluateJavascript(
                "(function(){ try { if (window.animewHandleAndroidBack) return window.animewHandleAndroidBack(); } catch (e) { return 'exit'; } return 'exit'; })()",
                new BackJsCallback(this));
            return true;
        }

        MoveTaskToBack(true);
        return true;
    }

    private static bool IsAppUrl(string? url)
    {
        return !string.IsNullOrWhiteSpace(url) &&
            (url.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
             url.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class BackJsCallback(MainActivity activity) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value)
        {
            var str = value?.ToString()?.Trim('"');
            if (str == "handled" || str == "closed") return;
            if (activity.IsFinishing || activity.IsDestroyed) return;
            activity.MoveTaskToBack(true);
        }
    }

    private async Task ExtractWwwRootAsync()
    {
        var targetRoot = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "AnimeW",
            "wwwroot");
        Directory.CreateDirectory(targetRoot);

        await Task.Run(() =>
        {
            CopyAssetFolder("wwwroot", targetRoot);
        }).ConfigureAwait(false);
    }

    private void CopyAssetFolder(string assetPath, string targetDir)
    {
        var entries = Assets?.List(assetPath);
        if (entries is null || entries.Length == 0)
        {
            try
            {
                using var src = Assets?.Open(assetPath);
                if (src is null) return;
                var dir = Path.GetDirectoryName(targetDir);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                using var dst = File.Create(targetDir);
                src.CopyTo(dst);
            }
            catch (Java.IO.FileNotFoundException)
            {
            }
            return;
        }

        Directory.CreateDirectory(targetDir);
        foreach (var entry in entries)
        {
            CopyAssetFolder($"{assetPath}/{entry}", Path.Combine(targetDir, entry));
        }
    }

    private static string FormatMs(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    protected override void OnDestroy()
    {
        base.OnDestroy();
        _artworkLoadCts?.Cancel();
        try
        {
            _startupPlayer?.Stop();
            _startupPlayer?.Release();
            _startupPlayer = null;
        }
        catch
        {
        }
        _remoteController?.Dispose();
        _videoView?.StopPlayback();
        if (_server is not null)
        {
            _ = _server.DisposeAsync().AsTask();
        }
    }

    private void OpenAndroidDownloadsFolder(string dir)
    {
        try
        {
            var intent = new Intent(global::Android.App.DownloadManager.ActionViewDownloads);
            intent.AddFlags(ActivityFlags.NewTask);
            StartActivity(intent);
        }
        catch
        {
            Toast.MakeText(this, $"Carpeta: {dir}", ToastLength.Long)?.Show();
        }
    }

    private DateTimeOffset _lastNotifUpdateUtc = DateTimeOffset.MinValue;
    private bool _fgDownloadServiceActive;

    private void OnDownloadStateChanged(bool isDownloading, string? title, double progressPct, int queuedCount)
    {
        var now = DateTimeOffset.UtcNow;
        if (isDownloading && _fgDownloadServiceActive && (now - _lastNotifUpdateUtc).TotalMilliseconds < 1200)
        {
            return;
        }
        _lastNotifUpdateUtc = now;

        try
        {
            if (isDownloading)
            {
                _fgDownloadServiceActive = true;
                var intent = new Intent(this, typeof(DownloadForegroundService));
                intent.SetAction(DownloadForegroundService.ActionUpdate);
                intent.PutExtra(DownloadForegroundService.ExtraTitle, title ?? "Capítulo");
                intent.PutExtra(DownloadForegroundService.ExtraProgress, (int)Math.Clamp(Math.Round(progressPct), 0, 100));
                intent.PutExtra(DownloadForegroundService.ExtraQueued, queuedCount);
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    StartForegroundService(intent);
                else
                    StartService(intent);
            }
            else if (_fgDownloadServiceActive)
            {
                _fgDownloadServiceActive = false;
                var intent = new Intent(this, typeof(DownloadForegroundService));
                intent.SetAction(DownloadForegroundService.ActionStop);
                StartService(intent);
            }
        }
        catch { }
    }

    private void InstallDownloadedApk(string apkPath)
    {
        try
        {
            if (!File.Exists(apkPath))
            {
                Toast.MakeText(this, "No se encontró el APK descargado.", ToastLength.Short)?.Show();
                return;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(26) && PackageManager is { } pm && !pm.CanRequestPackageInstalls())
            {
                Toast.MakeText(this, "Activa 'Permitir desde esta fuente' para instalar la actualización.", ToastLength.Long)?.Show();
                var permIntent = new Intent(
                    global::Android.Provider.Settings.ActionManageUnknownAppSources,
                    AndroidUri.Parse($"package:{PackageName}"));
                permIntent.AddFlags(ActivityFlags.NewTask);
                StartActivity(permIntent);
                return;
            }

            ApkContentProvider.ActiveApkPath = apkPath;
            var contentUri = AndroidUri.Parse($"content://{ApkContentProvider.Authority}/{Uri.EscapeDataString(Path.GetFileName(apkPath))}");
            var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(contentUri, "application/vnd.android.package-archive");
            intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            StartActivity(intent);
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, $"No se pudo abrir el instalador: {ex.Message}", ToastLength.Long)?.Show();
        }
    }

    private TextView MakeTapAnimBubble(float sizeDp, float textSizeSp, float density)
    {
        var tv = new TextView(this)
        {
            Text = "",
            TextSize = textSizeSp,
            Gravity = GravityFlags.Center,
            Visibility = ViewStates.Gone
        };
        tv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        tv.SetTextColor(Color.Argb(235, 255, 255, 255));
        tv.Background = MakeRoundedBg("#4D000000", sizeDp / 2f, density, "#33FFFFFF", 1f);
        return tv;
    }

    private void PlayTapBurstAnimation(TextView? view, string label)
    {
        if (view is null) return;
        view.Animate()?.Cancel();
        view.Text = label;
        view.Visibility = ViewStates.Visible;
        view.Alpha = 0.85f;
        view.ScaleX = 0.72f;
        view.ScaleY = 0.72f;
        view.Animate()
            ?.ScaleX(1.06f)
            .ScaleY(1.06f)
            .Alpha(0.92f)
            .SetDuration(120)
            .WithEndAction(new Java.Lang.Runnable(() =>
            {
                view.Animate()
                    ?.ScaleX(1.18f)
                    .ScaleY(1.18f)
                    .Alpha(0f)
                    .SetDuration(280)
                    .WithEndAction(new Java.Lang.Runnable(() =>
                    {
                        view.Visibility = ViewStates.Gone;
                    }))
                    .Start();
            }))
            .Start();
    }

    private void TogglePlayPause()
    {
        if (_videoView is null) return;
        _lastUserInteraction = DateTimeOffset.UtcNow;
        if (_osdContainer is not null) _osdContainer.Visibility = ViewStates.Visible;
        if (_videoView.IsPlaying)
        {
            _videoView.Pause();
            _bottomPlayPauseBtn?.SetImageBitmap(_playIconBmp);
            PlayTapBurstAnimation(_tapCenterAnimView, "Pausado");
        }
        else
        {
            _videoView.Start();
            _bottomPlayPauseBtn?.SetImageBitmap(_pauseIconBmp);
            PlayTapBurstAnimation(_tapCenterAnimView, "Play");
        }
    }

    private void SeekRelativeMs(int deltaMs)
    {
        _lastUserInteraction = DateTimeOffset.UtcNow;
        if (_videoView is { Duration: > 0 } vv)
        {
            var target = Math.Clamp(vv.CurrentPosition + deltaMs, 0, vv.Duration);
            vv.SeekTo(target);
            if (_seekBar is not null)
            {
                _seekBar.Progress = (int)Math.Clamp(target * 1000.0 / vv.Duration, 0, 1000);
            }
            if (_playerTimeCurrent is not null) _playerTimeCurrent.Text = FormatMs(target);
            if (deltaMs >= 0)
            {
                PlayTapBurstAnimation(_tapRightAnimView, "+10s");
            }
            else
            {
                PlayTapBurstAnimation(_tapLeftAnimView, "-10s");
            }
        }
    }

    private void ShowGestureHud(string text)
    {
        if (_gestureHudText is null) return;
        _gestureHudText.Text = text;
        _gestureHudText.Visibility = ViewStates.Visible;
        if (_uiHandler is not null)
        {
            if (_hideHudRunnable is not null) _uiHandler.RemoveCallbacks(_hideHudRunnable);
            _hideHudRunnable = new Java.Lang.Runnable(() =>
            {
                if (_gestureHudText is not null) _gestureHudText.Visibility = ViewStates.Gone;
            });
            _uiHandler.PostDelayed(_hideHudRunnable, 900);
        }
    }

    private sealed class PlayerGestureListener(Action<float, float> onSingleTap, Action<float> onDoubleTap)
        : GestureDetector.SimpleOnGestureListener
    {
        public override bool OnSingleTapConfirmed(MotionEvent e)
        {
            onSingleTap(e.GetX(), e.GetY());
            return true;
        }

        public override bool OnDoubleTap(MotionEvent e)
        {
            onDoubleTap(e.GetX());
            return true;
        }
    }

    private sealed class AndroidJsBridge(MainActivity activity) : Java.Lang.Object
    {
        [JavascriptInterface]
        [Java.Interop.Export("openPcRemote")]
        public void OpenPcRemote()
        {
            // El objeto puente vive en el WebView y se invoca desde el hilo JavaBridge;
            // leer _webView.Url dentro del hilo UI evita IllegalStateException.
            activity.RunOnUiThread(() =>
            {
                if (!IsAppLocalUrl(activity._webView?.Url)) return;
                activity._remoteController?.Show();
            });
        }
    }

    private static bool IsAppLocalUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        (url.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
         url.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase));

    private sealed class AnimeWebViewClient(MainActivity activity) : WebViewClient
    {
        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
        {
            return false;
        }

        public override void OnPageFinished(WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            if (IsAppLocalUrl(url))
            {
                activity._appUiReady = true;
                activity.DismissStartupSplash();
            }
        }
    }

    private sealed class CircularDownloadProgressView : global::Android.Views.View
    {
        private readonly float _density;
        private readonly Paint _bgPaint = new(PaintFlags.AntiAlias);
        private readonly Paint _iconPaint = new(PaintFlags.AntiAlias);
        private readonly Paint _trackPaint = new(PaintFlags.AntiAlias);
        private readonly Paint _arcPaint = new(PaintFlags.AntiAlias);
        private readonly Paint _textPaint = new(PaintFlags.AntiAlias);
        private readonly RectF _arcRect = new();

        public bool IsDownloading { get; private set; }
        public double ProgressPercent { get; private set; }

        public CircularDownloadProgressView(global::Android.Content.Context context, float density) : base(context)
        {
            _density = density;
            Clickable = true;
            Focusable = true;

            _bgPaint.SetStyle(Paint.Style.Fill);
            _bgPaint.Color = Color.ParseColor("#1EFFFFFF");

            _iconPaint.SetStyle(Paint.Style.Stroke);
            _iconPaint.Color = Color.White;
            _iconPaint.StrokeWidth = Math.Max(2f, 1.9f * density);
            _iconPaint.StrokeCap = Paint.Cap.Round;
            _iconPaint.StrokeJoin = Paint.Join.Round;

            _trackPaint.SetStyle(Paint.Style.Stroke);
            _trackPaint.Color = Color.ParseColor("#33FFFFFF");
            _trackPaint.StrokeWidth = Math.Max(2.2f, 2.4f * density);

            _arcPaint.SetStyle(Paint.Style.Stroke);
            _arcPaint.Color = Color.ParseColor("#FF9F43");
            _arcPaint.StrokeWidth = Math.Max(2.2f, 2.4f * density);
            _arcPaint.StrokeCap = Paint.Cap.Round;

            _textPaint.SetStyle(Paint.Style.Fill);
            _textPaint.Color = Color.White;
            _textPaint.TextAlign = Paint.Align.Center;
            _textPaint.SetTypeface(Typeface.DefaultBold);
        }

        public void SetDownloadState(bool isDownloading, double progressPercent)
        {
            var clamped = Math.Clamp(progressPercent, 0.0, 100.0);
            if (IsDownloading == isDownloading && Math.Abs(ProgressPercent - clamped) < 0.2)
                return;

            IsDownloading = isDownloading;
            ProgressPercent = clamped;
            Invalidate();
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            var w = Width;
            var h = Height;
            var s = Math.Min(w, h);
            if (s <= 0) return;

            var cx = w / 2f;
            var cy = h / 2f;
            var outerR = s / 2f;

            canvas.DrawCircle(cx, cy, outerR, _bgPaint);

            if (!IsDownloading)
            {
                // Icono de descarga: flecha abajo + barra inferior
                canvas.DrawLine(cx, s * 0.24f, cx, s * 0.60f, _iconPaint);
                canvas.DrawLine(s * 0.34f, s * 0.47f, cx, s * 0.61f, _iconPaint);
                canvas.DrawLine(s * 0.66f, s * 0.47f, cx, s * 0.61f, _iconPaint);
                canvas.DrawLine(s * 0.28f, s * 0.74f, s * 0.72f, s * 0.74f, _iconPaint);
                return;
            }

            var pad = Math.Max(2.5f * _density, _arcPaint.StrokeWidth / 2f + 1.5f);
            var ringR = outerR - pad;
            _arcRect.Set(cx - ringR, cy - ringR, cx + ringR, cy + ringR);

            canvas.DrawCircle(cx, cy, ringR, _trackPaint);

            var isDone = ProgressPercent >= 99.9;
            _arcPaint.Color = Color.ParseColor(isDone ? "#10B981" : "#FF9F43");
            if (ProgressPercent > 0.1)
            {
                var sweep = (float)(Math.Clamp(ProgressPercent, 0.0, 100.0) * 3.6);
                canvas.DrawArc(_arcRect, -90f, sweep, false, _arcPaint);
            }

            var pctInt = Math.Clamp((int)Math.Round(ProgressPercent), 0, 100);
            _textPaint.Color = Color.ParseColor(isDone ? "#6EE7B7" : "#F8FAFC");
            _textPaint.TextSize = (pctInt >= 100 ? 7.8f : 9.0f) * _density;
            var fm = _textPaint.GetFontMetrics();
            var textY = fm is not null ? cy - (fm.Ascent + fm.Descent) / 2f : cy + (_textPaint.TextSize * 0.35f);
            canvas.DrawText($"{pctInt}%", cx, textY, _textPaint);
        }
    }
}

[ContentProvider(["com.nierpe.animew.apkprovider"], Exported = false, GrantUriPermissions = true)]
public sealed class ApkContentProvider : ContentProvider
{
    public const string Authority = "com.nierpe.animew.apkprovider";
    public static string? ActiveApkPath { get; set; }

    public override bool OnCreate() => true;

    public override ParcelFileDescriptor? OpenFile(AndroidUri uri, string mode)
    {
        var path = ActiveApkPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new Java.IO.FileNotFoundException("APK no disponible");

        // La URI debe apuntar al APK activo; no se sirve cualquier ruta pedida.
        var requested = uri.LastPathSegment ?? string.Empty;
        var expected = Path.GetFileName(path);
        if (!string.Equals(requested, expected, StringComparison.Ordinal) &&
            !string.Equals(Uri.UnescapeDataString(requested), expected, StringComparison.Ordinal))
        {
            throw new Java.IO.FileNotFoundException("APK no disponible");
        }

        return ParcelFileDescriptor.Open(new Java.IO.File(path), ParcelFileMode.ReadOnly);
    }

    public override string? GetType(AndroidUri uri) => "application/vnd.android.package-archive";
    public override global::Android.Database.ICursor? Query(AndroidUri uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder) => null;
    public override AndroidUri? Insert(AndroidUri uri, ContentValues? values) => null;
    public override int Delete(AndroidUri uri, string? selection, string[]? selectionArgs) => 0;
    public override int Update(AndroidUri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;
}
