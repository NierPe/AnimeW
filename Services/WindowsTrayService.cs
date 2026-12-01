#if !ANDROID
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Shell;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed class WindowsTrayService : IDisposable
{
    private System.Windows.Forms.NotifyIcon? _notifyIcon;
    private bool _disposed;

    public bool MinimizeToTrayOnClose { get; set; }

    public event Action? ShowRequested;
    public event Action? PlayPauseRequested;
    public event Action? ExitRequested;

    public void Initialize()
    {
        if (_notifyIcon is not null)
        {
            return;
        }

        System.Drawing.Icon? icon = null;
        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "AnimeW.ico");
            if (File.Exists(icoPath))
            {
                icon = new System.Drawing.Icon(icoPath);
            }
            else if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            {
                icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            }
        }
        catch
        {
        }

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Abrir AnimeW", null, (_, _) => ShowRequested?.Invoke());
        menu.Items.Add("Reproducir / Pausar", null, (_, _) => PlayPauseRequested?.Invoke());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Salir", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "AnimeW — Plataforma de Streaming",
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowRequested?.Invoke();
    }

    public void ShowBalloon(string title, string text)
    {
        try
        {
            _notifyIcon?.ShowBalloonTip(2500, title, text, System.Windows.Forms.ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    public static void UpdateJumpList(AppConfig cfg)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return;
            }

            var jumpList = new JumpList
            {
                ShowFrequentCategory = false,
                ShowRecentCategory = false
            };

            foreach (var item in cfg.ContinueWatching.Take(4))
            {
                var ep = string.IsNullOrWhiteSpace(item.EpisodeTag) ? "" : $" · {item.EpisodeTag}";
                jumpList.JumpItems.Add(new JumpTask
                {
                    Title = $"{item.AnimeTitle}{ep}",
                    Description = $"Continuar viendo {item.AnimeTitle}",
                    ApplicationPath = exePath,
                    Arguments = $"--resume \"{item.Key}\"",
                    IconResourcePath = exePath,
                    CustomCategory = "Continuar viendo"
                });
            }

            jumpList.JumpItems.Add(new JumpTask
            {
                Title = "Explorar Estrenos",
                Description = "Abrir AnimeW en Estrenos",
                ApplicationPath = exePath,
                Arguments = "--nav schedule",
                IconResourcePath = exePath,
                CustomCategory = "Accesos rápidos"
            });

            jumpList.JumpItems.Add(new JumpTask
            {
                Title = "Mi Biblioteca",
                Description = "Abrir Mi Biblioteca",
                ApplicationPath = exePath,
                Arguments = "--nav library",
                IconResourcePath = exePath,
                CustomCategory = "Accesos rápidos"
            });

            JumpList.SetJumpList(System.Windows.Application.Current, jumpList);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_notifyIcon is not null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
        }
        catch
        {
        }
    }
}
#endif
