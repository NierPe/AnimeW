using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace AnimeW.Android;

[Service(
    Name = "com.nierpe.animew.DownloadForegroundService",
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class DownloadForegroundService : Service
{
    public const string ActionUpdate = "com.nierpe.animew.action.DL_UPDATE";
    public const string ActionStop = "com.nierpe.animew.action.DL_STOP";
    public const string ExtraTitle = "title";
    public const string ExtraProgress = "progress";
    public const string ExtraQueued = "queued";

    private const string ChannelId = "animew_downloads";
    private const int NotificationId = 202601;

    private PowerManager.WakeLock? _wakeLock;
    private bool _isForegroundStarted;

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        EnsureChannel();
        try
        {
            if (GetSystemService(PowerService) is PowerManager pm)
            {
                _wakeLock = pm.NewWakeLock(WakeLockFlags.Partial, "AnimeW::DownloadWakeLock");
                _wakeLock?.SetReferenceCounted(false);
            }
        }
        catch { }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var action = intent?.Action;
        if (action == ActionStop)
        {
            ReleaseWakeLock();
            try { StopForeground(StopForegroundFlags.Remove); } catch { }
            _isForegroundStarted = false;
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        var title = intent?.GetStringExtra(ExtraTitle) ?? "Descargando capítulo...";
        var progress = Math.Clamp(intent?.GetIntExtra(ExtraProgress, 0) ?? 0, 0, 100);
        var queued = Math.Max(0, intent?.GetIntExtra(ExtraQueued, 0) ?? 0);

        AcquireWakeLock();
        var notification = BuildNotification(title, progress, queued);

        try
        {
            if (!_isForegroundStarted)
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(29))
                {
                    StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
                }
                else
                {
                    StartForeground(NotificationId, notification);
                }
                _isForegroundStarted = true;
            }
            else if (GetSystemService(NotificationService) is NotificationManager nm)
            {
                nm.Notify(NotificationId, notification);
            }
        }
        catch { }

        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        ReleaseWakeLock();
        _isForegroundStarted = false;
        base.OnDestroy();
    }

    private void AcquireWakeLock()
    {
        try
        {
            if (_wakeLock is not null && !_wakeLock.IsHeld)
            {
                _wakeLock.Acquire(60 * 60 * 1000L); // máx 1h de seguridad
            }
        }
        catch { }
    }

    private void ReleaseWakeLock()
    {
        try
        {
            if (_wakeLock is not null && _wakeLock.IsHeld)
            {
                _wakeLock.Release();
            }
        }
        catch { }
    }

    private void EnsureChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        if (GetSystemService(NotificationService) is not NotificationManager nm) return;
        if (nm.GetNotificationChannel(ChannelId) is not null) return;

        var channel = new NotificationChannel(ChannelId, "Descargas de AnimeW", NotificationImportance.Low)
        {
            Description = "Progreso de descargas en segundo plano"
        };
        channel.SetSound(null, null);
        channel.EnableVibration(false);
        nm.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification(string title, int progress, int queued)
    {
        var openIntent = new Intent(this, typeof(MainActivity));
        openIntent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var pendingFlags = OperatingSystem.IsAndroidVersionAtLeast(23)
            ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
            : PendingIntentFlags.UpdateCurrent;
        var pendingIntent = PendingIntent.GetActivity(this, 0, openIntent, pendingFlags);

        var subtitle = queued > 0
            ? $"{progress}% · +{queued} en cola"
            : $"{progress}%";

        var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);

        builder
            .SetContentTitle($"Descargando: {title}")
            .SetContentText(subtitle)
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysDownload)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetProgress(100, progress, progress <= 0)
            .SetContentIntent(pendingIntent);

        return builder.Build();
    }
}
