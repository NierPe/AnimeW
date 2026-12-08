#if !ANDROID
using System.Runtime.InteropServices;
using Windows.Media;
using Windows.Storage.Streams;
using WinRT;

namespace AnimeW.Services;

/// <summary>
/// Integración con Windows System Media Transport Controls (SMTC) para
/// soportar botones multimedia de auriculares Bluetooth (AVRCP), teclado y flyout de Windows
/// incluso cuando AnimeW está en segundo plano o WebView2 tiene el foco.
/// </summary>
public sealed class SmtcService : IDisposable
{
    private SystemMediaTransportControls? _smtc;
    private bool _disposed;
    private string? _lastTitle;
    private string? _lastSubtitle;
    private string? _lastArtworkUrl;
    private DateTime _lastTimelineUpdateUtc = DateTime.MinValue;
    private MediaPlaybackStatus _lastStatus = MediaPlaybackStatus.Closed;

    public bool IsAvailable => _smtc is not null && !_disposed;

    public event Action? PlayRequested;
    public event Action? PauseRequested;
    public event Action? StopRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;
    public event Action? FastForwardRequested;
    public event Action? RewindRequested;

    public void Initialize(IntPtr hwnd)
    {
        if (_smtc is not null || _disposed || hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var smtc = GetForWindow(hwnd);
            if (smtc is null)
            {
                return;
            }

            smtc.IsEnabled = false;
            smtc.IsPlayEnabled = true;
            smtc.IsPauseEnabled = true;
            smtc.IsStopEnabled = true;
            smtc.IsPreviousEnabled = true;
            smtc.IsNextEnabled = false;
            smtc.IsFastForwardEnabled = true;
            smtc.IsRewindEnabled = true;
            smtc.PlaybackStatus = MediaPlaybackStatus.Closed;

            smtc.ButtonPressed += OnButtonPressed;
            _smtc = smtc;
        }
        catch
        {
            _smtc = null;
        }
    }

    public void UpdateMetadata(string? title, string? subtitle, string? artworkUrl, bool hasNext)
    {
        if (_smtc is null || _disposed) return;

        try
        {
            _smtc.IsEnabled = true;
            _smtc.IsNextEnabled = hasNext;

            var cleanTitle = string.IsNullOrWhiteSpace(title) ? "AnimeW" : title.Trim();
            var cleanSub = string.IsNullOrWhiteSpace(subtitle) ? "Reproduciendo" : subtitle.Trim();

            if (string.Equals(_lastTitle, cleanTitle, StringComparison.Ordinal) &&
                string.Equals(_lastSubtitle, cleanSub, StringComparison.Ordinal) &&
                string.Equals(_lastArtworkUrl, artworkUrl, StringComparison.Ordinal))
            {
                return;
            }

            _lastTitle = cleanTitle;
            _lastSubtitle = cleanSub;
            _lastArtworkUrl = artworkUrl;

            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Video;
            updater.VideoProperties.Title = cleanTitle;
            updater.VideoProperties.Subtitle = cleanSub;

            if (!string.IsNullOrWhiteSpace(artworkUrl) &&
                Uri.TryCreate(artworkUrl, UriKind.Absolute, out var artUri) &&
                (artUri.Scheme == Uri.UriSchemeHttp || artUri.Scheme == Uri.UriSchemeHttps || artUri.IsFile))
            {
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(artUri);
            }
            else
            {
                updater.Thumbnail = null;
            }

            updater.Update();
        }
        catch
        {
        }
    }

    public void UpdatePlaybackState(bool isActive, bool isPlaying, long positionMs, long durationMs, bool hasNext, bool forceTimeline = false)
    {
        if (_smtc is null || _disposed) return;

        try
        {
            if (!isActive)
            {
                if (_lastStatus != MediaPlaybackStatus.Closed)
                {
                    _lastStatus = MediaPlaybackStatus.Closed;
                    _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
                    _smtc.IsEnabled = false;
                    _smtc.DisplayUpdater.ClearAll();
                    _smtc.DisplayUpdater.Update();
                    _lastTitle = null;
                    _lastSubtitle = null;
                    _lastArtworkUrl = null;
                }
                return;
            }

            _smtc.IsEnabled = true;
            _smtc.IsNextEnabled = hasNext;

            var targetStatus = isPlaying ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
            if (_lastStatus != targetStatus)
            {
                _lastStatus = targetStatus;
                _smtc.PlaybackStatus = targetStatus;
                forceTimeline = true;
            }

            var now = DateTime.UtcNow;
            if (durationMs > 0 && (forceTimeline || (now - _lastTimelineUpdateUtc).TotalSeconds >= 2.0))
            {
                _lastTimelineUpdateUtc = now;
                var timeline = new SystemMediaTransportControlsTimelineProperties
                {
                    StartTime = TimeSpan.Zero,
                    MinSeekTime = TimeSpan.Zero,
                    Position = TimeSpan.FromMilliseconds(Math.Clamp(positionMs, 0, durationMs)),
                    MaxSeekTime = TimeSpan.FromMilliseconds(durationMs),
                    EndTime = TimeSpan.FromMilliseconds(durationMs)
                };
                _smtc.UpdateTimelineProperties(timeline);
            }
        }
        catch
        {
        }
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        switch (args.Button)
        {
            case SystemMediaTransportControlsButton.Play:
                PlayRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Pause:
                PauseRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Stop:
                StopRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Next:
                NextRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Previous:
                PreviousRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.FastForward:
                FastForwardRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Rewind:
                RewindRequested?.Invoke();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_smtc is not null)
            {
                _smtc.ButtonPressed -= OnButtonPressed;
                _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
                _smtc.IsEnabled = false;
                _smtc = null;
            }
        }
        catch
        {
        }
    }

    private static SystemMediaTransportControls? GetForWindow(IntPtr hwnd)
    {
        const string classId = "Windows.Media.SystemMediaTransportControls";
        var hr = WindowsCreateString(classId, classId.Length, out var hString);
        if (hr != 0) return null;

        IntPtr factoryPtr = IntPtr.Zero;
        IntPtr smtcPtr = IntPtr.Zero;
        try
        {
            var interopIid = typeof(ISystemMediaTransportControlsInterop).GUID;
            hr = RoGetActivationFactory(hString, ref interopIid, out factoryPtr);
            if (hr != 0 || factoryPtr == IntPtr.Zero) return null;

            var interop = (ISystemMediaTransportControlsInterop)Marshal.GetObjectForIUnknown(factoryPtr);
            var smtcIid = new Guid("99FA3FF4-1742-42A6-902E-087D41F965EC"); // ISystemMediaTransportControls
            smtcPtr = interop.GetForWindow(hwnd, ref smtcIid);
            if (smtcPtr == IntPtr.Zero) return null;

            return MarshalInspectable<SystemMediaTransportControls>.FromAbi(smtcPtr);
        }
        finally
        {
            if (smtcPtr != IntPtr.Zero) Marshal.Release(smtcPtr);
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
            WindowsDeleteString(hString);
        }
    }

    [ComImport]
    [Guid("ddb0472d-c911-4a1f-86d9-dc3d71a95f5a")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    private interface ISystemMediaTransportControlsInterop
    {
        IntPtr GetForWindow([In] IntPtr appWindow, [In] ref Guid riid);
    }

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);
}
#endif
