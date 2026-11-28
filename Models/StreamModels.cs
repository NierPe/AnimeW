namespace AnimeW.Models;

public sealed class CatalogItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string AnimeTitle { get; set; } = string.Empty;
    public string ReleaseGroup { get; set; } = string.Empty;
    public string? EpisodeTag { get; set; }
    public string? CoverImageUrl { get; set; }
    public string? BannerImageUrl { get; set; }
    public string AccentColor { get; set; } = "#6366F1";
    public int? AverageScore { get; set; }
    public List<string> Genres { get; set; } = [];
    public string? Synopsis { get; set; }
    public int? Year { get; set; }
    public int? TotalEpisodes { get; set; }
    public string? TorrentUrl { get; set; }
    public string? MagnetUri { get; set; }
    public string? InfoHash { get; set; }
    public string? WebStreamPageUrl { get; set; }
    public string? DirectStreamUrl { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public long? PublishedUnixMs => PublishedAt?.ToUnixTimeMilliseconds();
    public string PublishedDisplay { get; set; } = "Reciente";
    public bool IsRecent { get; set; }
    public string SizeDisplay { get; set; } = "—";
    public long? SizeBytes { get; set; }
    public int? Seeders { get; set; }
    public int? Leechers { get; set; }
    public bool IsLightweight { get; set; }
    public string CodecBadge { get; set; } = string.Empty;
    public string Category { get; set; } = "Video";
    public int PageOrder { get; set; }
}

public sealed class AnimeArtworkInfo
{
    public string SearchKey { get; set; } = string.Empty;
    public string DisplayTitle { get; set; } = string.Empty;
    public string? CoverUrl { get; set; }
    public string? BannerUrl { get; set; }
    public string AccentColor { get; set; } = "#6366F1";
    public int? Year { get; set; }
    public int? AverageScore { get; set; }
    public int? TotalEpisodes { get; set; }
    public List<string> Genres { get; set; } = [];
    public string? Synopsis { get; set; }
}

public sealed class WatchHistoryItem
{
    public string Key { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string AnimeTitle { get; set; } = string.Empty;
    public string? EpisodeTag { get; set; }
    public string? CoverImageUrl { get; set; }
    public string? BannerImageUrl { get; set; }
    public string AccentColor { get; set; } = "#6366F1";
    public string? TorrentUrl { get; set; }
    public string? MagnetUri { get; set; }
    public string? WebStreamPageUrl { get; set; }
    public string? DirectStreamUrl { get; set; }
    public long PositionMs { get; set; }
    public long DurationMs { get; set; }
    public double ProgressPercent => DurationMs > 0 ? Math.Clamp((double)PositionMs / DurationMs * 100.0, 0, 100) : 0;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class LibraryAnimeItem
{
    public string AnimeTitle { get; set; } = string.Empty;
    public string? CoverImageUrl { get; set; }
    public string? BannerImageUrl { get; set; }
    public string AccentColor { get; set; } = "#6366F1";
    public int? AverageScore { get; set; }
    public int? Year { get; set; }
    public List<string> Genres { get; set; } = [];
    public string? Synopsis { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SessionVisualMetadata
{
    public string HistoryKey { get; set; } = string.Empty;
    public string EpisodeTitle { get; set; } = string.Empty;
    public string AnimeTitle { get; set; } = string.Empty;
    public string? EpisodeTag { get; set; }
    public string? CoverImageUrl { get; set; }
    public string? BannerImageUrl { get; set; }
    public string AccentColor { get; set; } = "#6366F1";
    public string? TorrentUrl { get; set; }
    public string? MagnetUri { get; set; }
    public string? WebStreamPageUrl { get; set; }
    public string? DirectStreamUrl { get; set; }
    public long ResumePositionMs { get; set; }
    public string? NextEpisodeTorrentUrl { get; set; }
    public string? NextEpisodeMagnetUri { get; set; }
    public string? NextEpisodeWebStreamPageUrl { get; set; }
    public string? NextEpisodeTitle { get; set; }
    public string? NextEpisodeTag { get; set; }
    public bool HasNextEpisode =>
        !string.IsNullOrWhiteSpace(NextEpisodeTorrentUrl) ||
        !string.IsNullOrWhiteSpace(NextEpisodeMagnetUri) ||
        !string.IsNullOrWhiteSpace(NextEpisodeWebStreamPageUrl);
}

public sealed class CatalogResponse
{
    public string SourceUrl { get; set; } = string.Empty;
    public string SourceType { get; set; } = "web";
    public string FeedTitle { get; set; } = string.Empty;
    public string AppliedQuery { get; set; } = string.Empty;
    public bool LightweightMode { get; set; }
    public DateTimeOffset FetchedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<CatalogItem> Items { get; set; } = [];
}

public sealed class SavedSource
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class AppConfig
{
    public string LastSourceUrl { get; set; } = string.Empty;
    public string TorrentProfile { get; set; } = "ultra-fast"; // default | fast | ultra-fast (inspirado en Stremio)
    public int MaxCacheSizeGb { get; set; } = 6; // Límite automático de caché en disco estilo stremio-cache
    public bool CleanCacheOnExit { get; set; } = false;
    public string? CustomPlayerPath { get; set; }
    public bool AutoUpdateEnabled { get; set; } = true;
    public string UpdateFolderUrl { get; set; } = "https://app.mediafire.com/folder/5t179wadqxyzb";
    public bool HasSeenWelcome { get; set; } = false;
    public List<SavedSource> SavedSources { get; set; } = [];
    public List<WatchHistoryItem> ContinueWatching { get; set; } = [];
    public List<LibraryAnimeItem> Library { get; set; } = [];
}

public sealed class TorrentFileItem
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public long Length { get; set; }
    public string SizeDisplay { get; set; } = string.Empty;
    public double Progress { get; set; }
    public bool IsVideo { get; set; }
    public bool IsSubtitle { get; set; }
}

public sealed class StreamSessionStatus
{
    public bool Active { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string State { get; set; } = "Idle";
    public bool HasMetadata { get; set; }
    public double Progress { get; set; }
    public double ActiveFileProgress { get; set; }
    public long DownloadSpeedBytes { get; set; }
    public long UploadSpeedBytes { get; set; }
    public int Seeds { get; set; }
    public int Leechs { get; set; }
    public int AvailablePeers { get; set; }
    public int ActiveFileIndex { get; set; } = -1;
    public string? ActiveFileName { get; set; }
    public string? StreamUrl { get; set; }
    public List<SubtitleTrackInfo> SubtitleTracks { get; set; } = [];
    public List<TorrentFileItem> Files { get; set; } = [];
    public string? ErrorMessage { get; set; }
}

public sealed class SubtitleTrackInfo
{
    public int FileIndex { get; set; }
    public string Label { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
}

public sealed record FetchCatalogRequest(
    string Url,
    string? Query = null,
    bool ForceLightweight = false,
    string? SortMode = "recent",
    string? Genre = null,
    int Page = 1);

public sealed record AddSourceRequest(string Name, string Url);

public sealed record UpdateEngineSettingsRequest(string TorrentProfile, int MaxCacheSizeGb);

public sealed record UpdateAutoUpdaterSettingsRequest(bool AutoUpdateEnabled, string? UpdateFolderUrl);

public sealed record PlayOfflineRequest(string FileName);

public sealed record UpdateCheckResult(bool UpdateFound, string CurrentVersion, string? LatestVersion, string Message);

public sealed record StartStreamRequest(
    string? Title,
    string? TorrentUrl,
    string? MagnetUri,
    string? WebStreamPageUrl = null,
    string? DirectStreamUrl = null,
    string? AnimeTitle = null,
    string? EpisodeTag = null,
    string? CoverImageUrl = null,
    string? BannerImageUrl = null,
    string? AccentColor = null,
    long ResumePositionMs = 0,
    string? NextEpisodeTorrentUrl = null,
    string? NextEpisodeMagnetUri = null,
    string? NextEpisodeWebStreamPageUrl = null,
    string? NextEpisodeTitle = null,
    string? NextEpisodeTag = null);

public sealed record SelectFileRequest(int FileIndex);

public sealed class VideoProbeResult
{
    public string FilePath { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string VideoCodec { get; set; } = string.Empty;
    public List<string> AudioStreams { get; set; } = [];
    public List<string> SubtitleStreams { get; set; } = [];
}

public sealed class AriaDownloadProgress
{
    public string TaskId { get; set; } = string.Empty;
    public double Percent { get; set; }
    public string SpeedDisplay { get; set; } = "0 KiB/s";
    public string EtaDisplay { get; set; } = "--";
    public string DownloadedDisplay { get; set; } = "0 B";
    public string TotalDisplay { get; set; } = "0 B";
    public bool IsComplete { get; set; }
    public string? ErrorMessage { get; set; }
}

