using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Media;
using AndroidUri = Android.Net.Uri;
using Android.Views;
using Android.Widget;

namespace AnimeW.Android;

/// <summary>
/// Reproductor nativo basado en MediaPlayer + SurfaceView.
/// Reemplaza a VideoView: su listener interno llamaba getVideoWidth() sobre un
/// MediaPlayer ya liberado y abortaba la app con IllegalStateException.
/// </summary>
public sealed class NativeVideoView : FrameLayout, ISurfaceHolderCallback
{
    public sealed class VideoErrorEventArgs(int what, int extra, string? message) : EventArgs
    {
        public int What { get; } = what;
        public int Extra { get; } = extra;
        public string? Message { get; } = message;
        public bool Handled { get; set; }
    }

    private readonly SurfaceView _surface;
    private MediaPlayer? _player;
    private AndroidUri? _source;
    private IDictionary<string, string>? _headers;
    private int _generation;
    private bool _prepared;
    private int _videoWidth;
    private int _videoHeight;

    public event EventHandler? Prepared;
    public event EventHandler? Completion;
    public event EventHandler<VideoErrorEventArgs>? Error;

    public NativeVideoView(Context context) : base(context)
    {
        _surface = new SurfaceView(context);
        var holder = _surface.Holder;
        holder?.SetType(SurfaceType.PushBuffers);
        holder?.AddCallback(this);
        AddView(_surface, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        {
            Gravity = GravityFlags.Center
        });
    }

    public bool IsPlaying
    {
        get
        {
            if (!_prepared || _player is null) return false;
            try { return _player.IsPlaying; } catch { return false; }
        }
    }

    public int Duration
    {
        get
        {
            if (!_prepared || _player is null) return 0;
            try { return _player.Duration; } catch { return 0; }
        }
    }

    public int CurrentPosition
    {
        get
        {
            if (!_prepared || _player is null) return 0;
            try { return _player.CurrentPosition; } catch { return 0; }
        }
    }

    public void SetVideoURI(AndroidUri uri, IDictionary<string, string>? headers)
    {
        _source = uri;
        _headers = headers;
        ReleasePlayer();
        if (_surface.Holder?.Surface?.IsValid == true)
        {
            OpenPlayer();
        }
    }

    public void Start()
    {
        if (!_prepared || _player is null) return;
        try { _player.Start(); } catch { }
    }

    public void Pause()
    {
        if (!_prepared || _player is null) return;
        try { _player.Pause(); } catch { }
    }

    public void SeekTo(int ms)
    {
        if (!_prepared || _player is null) return;
        try { _player.SeekTo(Math.Max(0, ms)); } catch { }
    }

    public void StopPlayback()
    {
        ReleasePlayer();
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        if (_source is not null && !_prepared)
        {
            OpenPlayer();
        }
    }

    public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height)
    {
        UpdateSurfaceLayout();
    }

    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        ReleasePlayer();
    }

    private void OpenPlayer()
    {
        ReleasePlayer();
        if (_source is null || _surface.Holder?.Surface?.IsValid != true)
        {
            return;
        }

        var generation = _generation;
        var player = new MediaPlayer();
        _player = player;

        try
        {
            player.SetAudioAttributes(new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.Media)
                .SetContentType(AudioContentType.Movie)
                .Build());
            player.SetDisplay(_surface.Holder);
            if (_headers is { Count: > 0 })
            {
                player.SetDataSource(Context!, _source, _headers);
            }
            else
            {
                player.SetDataSource(Context!, _source);
            }

            player.Prepared += (_, _) =>
            {
                if (generation != _generation || !ReferenceEquals(_player, player)) return;
                _prepared = true;
                try
                {
                    _videoWidth = player.VideoWidth;
                    _videoHeight = player.VideoHeight;
                }
                catch
                {
                    _videoWidth = 0;
                    _videoHeight = 0;
                }
                UpdateSurfaceLayout();
                Prepared?.Invoke(this, EventArgs.Empty);
            };

            player.Completion += (_, _) =>
            {
                if (generation != _generation || !ReferenceEquals(_player, player)) return;
                Completion?.Invoke(this, EventArgs.Empty);
            };

            player.Error += (_, e) =>
            {
                if (generation != _generation || !ReferenceEquals(_player, player)) return;
                _prepared = false;
                var args = new VideoErrorEventArgs((int)e.What, e.Extra, null);
                Error?.Invoke(this, args);
                e.Handled = args.Handled;
            };

            player.PrepareAsync();
        }
        catch (Exception ex)
        {
            _prepared = false;
            Error?.Invoke(this, new VideoErrorEventArgs(-1, 0, ex.Message));
        }
    }

    private void ReleasePlayer()
    {
        _generation++;
        _prepared = false;
        _videoWidth = 0;
        _videoHeight = 0;

        var player = _player;
        _player = null;
        if (player is null) return;

        try
        {
            player.SetDisplay(null);
        }
        catch
        {
        }

        try
        {
            player.Release();
        }
        catch
        {
        }

        try
        {
            player.Dispose();
        }
        catch
        {
        }
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        UpdateSurfaceLayout();
    }

    private void UpdateSurfaceLayout()
    {
        if (_videoWidth <= 0 || _videoHeight <= 0) return;

        var viewWidth = Width;
        var viewHeight = Height;
        if (viewWidth <= 0 || viewHeight <= 0) return;

        var scale = Math.Min((double)viewWidth / _videoWidth, (double)viewHeight / _videoHeight);
        var targetWidth = Math.Max(1, (int)Math.Round(_videoWidth * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(_videoHeight * scale));

        if (_surface.LayoutParameters is LayoutParams lp)
        {
            if (lp.Width == targetWidth && lp.Height == targetHeight) return;
            lp.Width = targetWidth;
            lp.Height = targetHeight;
            lp.Gravity = GravityFlags.Center;
            _surface.LayoutParameters = lp;
        }
        else
        {
            _surface.LayoutParameters = new LayoutParams(targetWidth, targetHeight)
            {
                Gravity = GravityFlags.Center
            };
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ReleasePlayer();
            _surface.Holder?.RemoveCallback(this);
        }
        base.Dispose(disposing);
    }
}
