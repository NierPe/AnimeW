using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace AnimeW;

public partial class App : System.Windows.Application
{
    private const string LogFileName = "crash.log";
    private const string SingleInstanceMutexName = @"Local\AnimeW.SingleInstance";
    private static readonly object LogLock = new();

    // Mantiene el mutex vivo mientras dure el proceso. Sin esto, dos
    // instancias comparten data/config.json y la caché HLS.
    private readonly Mutex? _singleInstanceMutex;

    public App()
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show(
                "AnimeW ya está abierto. Usa la ventana existente.",
                "AnimeW",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("UI", e.Exception);

        try
        {
            MessageBox.Show(
                $"AnimeW encontró un error inesperado y se cerrará.\n\n{e.Exception.Message}\n\nDetalles en:\n{GetLogPath()}",
                "AnimeW",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
        }

        e.Handled = true;
        Shutdown(1);
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogCrash("AppDomain", ex);
            if (e.IsTerminating)
            {
                try
                {
                    MessageBox.Show(
                        $"AnimeW encontró un error fatal y debe cerrarse.\n\n{ex.Message}\n\nDetalles en:\n{GetLogPath()}",
                        "AnimeW - Error fatal",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                catch
                {
                }
            }
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash("Task", e.Exception);
        e.SetObserved();
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            var path = GetLogPath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{source}] {ex}{Environment.NewLine}{Environment.NewLine}";
            lock (LogLock)
            {
                File.AppendAllText(path, entry);
            }
        }
        catch
        {
        }
    }

    private static string GetLogPath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AnimeW",
            LogFileName);
}
