using System.IO;

namespace AnimeW.Services;

public static class ToolLocatorService
{
    private static string? _cachedAria2Path;
    private static string? _cachedFfmpegPath;
    private static string? _cachedFfprobePath;

    public static string? Aria2cPath => _cachedAria2Path ??= FindExecutable("aria2c.exe");
    public static string? FfmpegPath => _cachedFfmpegPath ??= FindExecutable("ffmpeg.exe");
    public static string? FfprobePath => _cachedFfprobePath ??= FindExecutable("ffprobe.exe");

    public static bool HasAria2c => !string.IsNullOrWhiteSpace(Aria2cPath) && File.Exists(Aria2cPath);
    public static bool HasFfmpeg => !string.IsNullOrWhiteSpace(FfmpegPath) && File.Exists(FfmpegPath);
    public static bool HasFfprobe => !string.IsNullOrWhiteSpace(FfprobePath) && File.Exists(FfprobePath);

    public static void InvalidateCache()
    {
        _cachedAria2Path = null;
        _cachedFfmpegPath = null;
        _cachedFfprobePath = null;
    }

    public static string? FindExecutable(string exeName)
    {
        // 1. Carpeta local tools/ en el directorio de la aplicación
        var appDir = AppDomain.CurrentDomain.BaseDirectory;
        var localTool = Path.Combine(appDir, "tools", exeName);
        if (File.Exists(localTool)) return localTool;

        var devTools = Path.Combine(@"d:\NierDEV\AnimeW\tools", exeName);
        if (File.Exists(devTools)) return devTools;

        // 2. WinGet links (%LOCALAPPDATA%\Microsoft\WinGet\Links\)
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var wingetLink = Path.Combine(localAppData, @"Microsoft\WinGet\Links", exeName);
        if (File.Exists(wingetLink)) return wingetLink;

        // 3. Buscar en WinGet Packages si existe
        var wingetPackages = Path.Combine(localAppData, @"Microsoft\WinGet\Packages");
        if (Directory.Exists(wingetPackages))
        {
            try
            {
                var match = Directory.EnumerateFiles(wingetPackages, exeName, SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(match)) return match;
            }
            catch
            {
            }
        }

        // 4. Buscar en todas las rutas del PATH (incluyendo cambios recientes en el registro sin reiniciar terminal)
        var userPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty;
        var machinePath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? string.Empty;
        var processPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Process) ?? string.Empty;

        var allPaths = $"{processPath};{userPath};{machinePath}"
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in allPaths)
        {
            try
            {
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
            }
        }

        // 5. Rutas estándar en Program Files
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string[] commonDirs =
        [
            Path.Combine(progFiles, "ffmpeg", "bin"),
            Path.Combine(progFilesX86, "ffmpeg", "bin"),
            Path.Combine(progFiles, "aria2"),
            Path.Combine(progFilesX86, "aria2"),
            @"C:\ffmpeg\bin",
            @"C:\aria2"
        ];

        foreach (var dir in commonDirs)
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }
}
