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
    public string? HeroBannerUrl { get; set; }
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
    public string Status { get; set; } = "watching"; // watching | plan | completed | favorite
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
    public string? NextEpisodeDirectStreamUrl { get; set; }
    public string? NextEpisodeTitle { get; set; }
    public string? NextEpisodeTag { get; set; }
    public List<EpisodeQueueItem> NextEpisodes { get; set; } = [];
    public bool HasNextEpisode =>
        !string.IsNullOrWhiteSpace(NextEpisodeTorrentUrl) ||
        !string.IsNullOrWhiteSpace(NextEpisodeMagnetUri) ||
        !string.IsNullOrWhiteSpace(NextEpisodeWebStreamPageUrl) ||
        !string.IsNullOrWhiteSpace(NextEpisodeDirectStreamUrl) ||
        NextEpisodes.Count > 0;
}

public sealed record EpisodeQueueItem(
    string? Title,
    string? EpisodeTag = null,
    string? TorrentUrl = null,
    string? MagnetUri = null,
    string? WebStreamPageUrl = null,
    string? DirectStreamUrl = null);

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
    public int HlsDownloadThreads { get; set; } = 8; // Hilos paralelos para segmentos HLS (2-16)
    public bool CleanCacheOnExit { get; set; } = false;
    public string? CustomPlayerPath { get; set; }
    public string? CustomDownloadsDir { get; set; }
    public bool AutoUpdateEnabled { get; set; } = true;
    public string UpdateFolderUrl { get; set; } = "https://github.com/NierPe/AnimeW";
    public bool HasSeenWelcome { get; set; } = false;
    public int? TelegramApiId { get; set; }
    public string? TelegramApiHash { get; set; }
    public string? TelegramPhone { get; set; }
    public bool AutoSkipIntroOutro { get; set; } = false;
    public int PreferredVolume { get; set; } = 90;
    public double PreferredPlaybackSpeed { get; set; } = 1.0;
    public bool DiscordRichPresenceEnabled { get; set; } = true;
    public Dictionary<string, SeriesTrackPreference> SeriesTrackPreferences { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<SavedSource> SavedSources { get; set; } = [];
    public List<WatchHistoryItem> ContinueWatching { get; set; } = [];
    public List<string> CompletedEpisodes { get; set; } = [];
    public List<LibraryAnimeItem> Library { get; set; } = [];
    public List<CustomPlaylist> Playlists { get; set; } = [];
    public int AutoCleanWatchedDays { get; set; } = 0; // 0 = desactivado
    public List<string> ProtectedOfflineFiles { get; set; } = [];
    public bool AutoTelegramBackupEnabled { get; set; } = false;
    public DateTimeOffset? LastTelegramBackupAt { get; set; }
    public bool Anime4KEnabled { get; set; } = false;
    public bool AudioNormalizerEnabled { get; set; } = false;
    public bool NightModeAudioEnabled { get; set; } = false;
    public bool AmbilightEnabled { get; set; } = true;
    public bool PreloadNextEpisodeEnabled { get; set; } = true;
}

public sealed class CustomPlaylist
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<LibraryAnimeItem> Items { get; set; } = [];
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
    public bool IsSavingAsDownload { get; set; }
    public long DownloadSpeedBytes { get; set; }
    /// <summary>Fase de la descarga activa: "downloading", "remuxing" o "done".</summary>
    public string? DownloadPhase { get; set; }
    public long UploadSpeedBytes { get; set; }
    public int Seeds { get; set; }
    public int Leechs { get; set; }
    public int AvailablePeers { get; set; }
    public int ActiveFileIndex { get; set; } = -1;
    public string? ActiveFileName { get; set; }
    public string? StreamUrl { get; set; }
    public bool IsHls { get; set; }
    public int HlsCachedSegments { get; set; }
    public int HlsTotalSegments { get; set; }
    public long HlsCacheBytes { get; set; }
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

public sealed record FetchAnimeEpisodesRequest(
    string? WebStreamPageUrl = null,
    string? SourceUrl = null,
    string? AnimeTitle = null,
    string? CoverImageUrl = null);

public sealed record ResolveHeroBannersRequest(List<string> Titles);

public sealed record AddSourceRequest(string Name, string Url);

public sealed record SelectSourceRequest(string Url);

public sealed record UpdateEngineSettingsRequest(string TorrentProfile, int MaxCacheSizeGb);

public sealed record UpdateAutoUpdaterSettingsRequest(bool AutoUpdateEnabled, string? UpdateFolderUrl);

public sealed record UpdateDownloadsDirRequest(string? Directory);

public sealed record PlayOfflineRequest(string FileName);

public sealed record UpdateLibraryStatusRequest(string AnimeTitle, string Status);

public sealed record ToggleWatchedEpisodeRequest(string AnimeTitle, string EpisodeTag);

public sealed record UpdateCheckResult(bool UpdateFound, string CurrentVersion, string? LatestVersion, string Message);

public sealed record UpdateProgressSnapshot(
    bool Downloading,
    string Stage,
    double ProgressPercent,
    long DownloadedBytes,
    long TotalBytes,
    double SpeedBytesPerSecond,
    string? Filename = null,
    string? Error = null);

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
    string? NextEpisodeDirectStreamUrl = null,
    string? NextEpisodeTitle = null,
    string? NextEpisodeTag = null,
    List<EpisodeQueueItem>? NextEpisodes = null,
    bool DownloadOnly = false);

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

public sealed class SeriesTrackPreference
{
    public string? AudioTrackName { get; set; }
    public string? SubtitleTrackName { get; set; }
}

public sealed class TelegramStatusDto
{
    public bool HasCredentials { get; set; }
    public bool HasSession { get; set; }
    public string AuthState { get; set; } = "disconnected";
    public string? PhoneNumber { get; set; }
    public string? ConnectedUser { get; set; }
    public string? LastError { get; set; }
}

public sealed record TelegramLoginRequest(int ApiId, string ApiHash, string PhoneNumber);

public sealed record TelegramVerifyRequest(string Value);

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

public sealed record CreatePlaylistRequest(string Name, string? Description = null);

public sealed record PlaylistItemRequest(string PlaylistId, LibraryAnimeItem Item);

public sealed record UpdateCacheCleanupRequest(int AutoCleanWatchedDays);

public sealed record ToggleProtectOfflineRequest(string FileName);

public sealed record UpdatePlayerEnhancementsRequest(
    bool Anime4KEnabled,
    bool AudioNormalizerEnabled,
    bool NightModeAudioEnabled,
    bool AmbilightEnabled,
    bool PreloadNextEpisodeEnabled);

public sealed record UpdateTelegramBackupSettingsRequest(bool AutoTelegramBackupEnabled);

public sealed class StoryboardResult
{
    public string Id { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public int IntervalSeconds { get; set; }
    public int Columns { get; set; }
    public int Rows { get; set; }
    public int ThumbWidth { get; set; }
    public int ThumbHeight { get; set; }
    public int TotalFrames { get; set; }
    public double DurationSeconds { get; set; }
}

public sealed record CancelDownloadRequest(string? Id = null, string? Title = null);

public sealed record EnqueueBatchDownloadRequest(List<StartStreamRequest> Items);

public sealed class DownloadQueueItemDto
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? AnimeTitle { get; set; }
    public string? EpisodeTag { get; set; }
    /// <summary>queued | downloading | remuxing | finalizing</summary>
    public string State { get; set; } = "queued";
    public double Progress { get; set; }
    public long DownloadSpeedBytes { get; set; }
    public int Seeds { get; set; }
}

public sealed class DownloadQueueSnapshot
{
    public DownloadQueueItemDto? Active { get; set; }
    public List<DownloadQueueItemDto> Queued { get; set; } = [];
    public int TotalCount => (Active is not null ? 1 : 0) + Queued.Count;
}

