using System.IO;

namespace YtbDownloader.Config;

public sealed record AppConfig
{
    public required string DownloadDir { get; init; }
    public required string ArchiveFile { get; init; }
    public required string LogDir { get; init; }
    public string DefaultMode { get; init; } = "video"; // video|audio
    public string AudioFormat { get; init; } = "mp3";   // mp3|original
    public required string FfmpegLocation { get; init; }
    public string YtDlpLocation { get; init; } = "yt-dlp";
    public bool ForceIpv4 { get; init; } = true;
    public bool Subtitles { get; init; }
    public bool Thumbnails { get; init; }
    public bool EmbedMetadata { get; init; }
    public string? Cookies { get; init; }
    public bool EmbedAlbumArt { get; init; } = true;
    public int AudioBitrate { get; init; } = 256;
    public int? AudioBitDepth { get; init; }
    public int? AudioSampleRate { get; init; }
    public bool GenreLookup { get; init; } = true;
    public bool QuarantineGenreNotFound { get; init; }
    public bool RecordAudioHash { get; init; } = true;
    public bool OfflinePause { get; init; } = true;
    public int ConnectivityCheckIntervalSeconds { get; init; } = 10;

    // yt-dlp の頻度制限（-t sleep プリセット準拠）。0 でその項目だけ無効。
    public double SleepRequestsSeconds { get; init; } = 0.75;
    public double SleepIntervalSeconds { get; init; } = 10;
    public double MaxSleepIntervalSeconds { get; init; } = 20;
    public double SleepSubtitlesSeconds { get; init; } = 5;

    // YouTube の bot 判定検出後、キューを止めて冷却する時間（分）。
    // 0 の場合は自動再開せず、手動再開（Resume）まで止まる。
    public double BotCooldownMinutes { get; init; } = 60;

    // portable 配置（config.toml の [portable] セクション）。
    // deno / bgutil provider / yt-dlp plugin をアプリ配下に置き、
    // %APPDATA%・%USERPROFILE%・PATH に触らずに yt-dlp へ渡すためのパス。
    // 未設定（null）の項目は yt-dlp へ渡さない（従来動作）。
    public string? PortableDenoPath { get; init; }
    public string? PortableBgutilServerHome { get; init; }
    public string? PortablePluginDir { get; init; }

    // yt-dlp の --remote-components（JS チャレンジソルバー等の取得元）。
    // null（未設定）かつ deno_path 設定ありの場合は "ejs:github" が既定で
    // 渡される。空文字は無効化、値指定はその値を渡す。
    public string? PortableRemoteComponents { get; init; }

    public static AppConfig CreateDefault(string appDir) => new()
    {
        DownloadDir = Path.GetFullPath(Path.Combine(appDir, "downloads")),
        ArchiveFile = Path.GetFullPath(Path.Combine(appDir, "archive.txt")),
        LogDir = Path.GetFullPath(Path.Combine(appDir, "logs")),
        FfmpegLocation = Path.GetFullPath(Path.Combine(appDir, "ffmpeg")),
        YtDlpLocation = "yt-dlp",
    };
}
