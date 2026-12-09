using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace YtbDownloader.Core;

/// <summary>
/// 隔離ファイル1件分の調査用 manifest。ファイル本体の隣に
/// <c>&lt;video_id&gt;.&lt;item_id&gt;.json</c> として保存する。
/// </summary>
public sealed class QuarantineManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("item_id")]
    public string ItemId { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("dl_id")]
    public string DlId { get; set; } = "";

    [JsonPropertyName("video_id")]
    public string? VideoId { get; set; }

    [JsonPropertyName("source_url")]
    public string? SourceUrl { get; set; }

    [JsonPropertyName("original_title")]
    public string? OriginalTitle { get; set; }

    [JsonPropertyName("uploader")]
    public string? Uploader { get; set; }

    [JsonPropertyName("track")]
    public string? Track { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = NamingService.StatusNeedsReview;

    [JsonPropertyName("reasons")]
    public List<string> Reasons { get; set; } = [];

    [JsonPropertyName("current_file")]
    public string CurrentFile { get; set; } = "";

    [JsonPropertyName("playlist_title")]
    public string? PlaylistTitle { get; set; }

    [JsonPropertyName("playlist_id")]
    public string? PlaylistId { get; set; }

    [JsonPropertyName("genre")]
    public string? Genre { get; set; }

    [JsonPropertyName("genre_status")]
    public string GenreStatus { get; set; } = "not_applicable";

    [JsonPropertyName("genre_source")]
    public string? GenreSource { get; set; }

    [JsonPropertyName("genre_recording_id")]
    public string? GenreRecordingId { get; set; }

    [JsonPropertyName("audio_stream_sha256")]
    public string? AudioStreamSha256 { get; set; }

    [JsonPropertyName("created_at")]
    public string CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");

    [JsonPropertyName("app_version")]
    public string AppVersion { get; set; } = VersionInfo.AppVersion;
}

public sealed record QuarantinePlacement(
    string FilePath,
    string ManifestPath,
    QuarantineManifest Manifest);

/// <summary>
/// ファイル移動後に manifest 書き込みだけが失敗したことを表す。
/// 呼び出し側は通常保存先の旧パスではなく、実際の隔離先パスを記録できる。
/// </summary>
public sealed class QuarantineManifestException : IOException
{
    public QuarantineManifestException(
        string message,
        QuarantinePlacement placement,
        Exception innerException)
        : base(message, innerException)
    {
        Placement = placement;
    }

    public QuarantinePlacement Placement { get; }
}

public static class QuarantineService
{
    public const string DirectoryName = "_needs_review";
    public const string ReasonManualQuarantine = "manual_quarantine";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // YouTube video IDs are 11 characters. Do not infer an ID from
    // arbitrary bracketed words such as [official].
    private static readonly Regex VideoIdSuffix = new(
        @"\[([A-Za-z0-9_-]{11})\]\s*$", RegexOptions.Compiled);

    public static string QuarantineDirectory(string downloadDir) =>
        Path.Combine(Path.GetFullPath(downloadDir), DirectoryName);

    /// <summary>
    /// 隔離先ディレクトリ。プレイリスト／アルバム由来（listDirectory 指定時）は
    /// そのリストフォルダ内の <c>_needs_review</c>、単曲・手動隔離は
    /// トップレベルの <c>_needs_review</c>。
    /// </summary>
    public static string QuarantineDirectory(string downloadDir, string? listDirectory) =>
        listDirectory is null
            ? QuarantineDirectory(downloadDir)
            : Path.Combine(Path.GetFullPath(listDirectory), DirectoryName);

    public static bool IsInQuarantine(string file, string downloadDir)
    {
        string fullDownloadDir = Path.GetFullPath(downloadDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullFile = Path.GetFullPath(file);
        string relative = Path.GetRelativePath(fullDownloadDir, fullFile);
        if (relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative == ".."
            || Path.IsPathRooted(relative))
        {
            return false;
        }
        // トップレベルだけでなく、リストフォルダ内に入れ子になった
        // _needs_review（およびその失敗時フォールバック）も隔離先として認識する。
        string[] segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], DirectoryName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    segments[i], DirectoryName + "_failed", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// ファイルを隔離先へ移動し、manifest を書く。manifest 書き込みに失敗した場合、
    /// ダウンロード由来の隔離では通常ライブラリへ戻さず例外で知らせる。
    /// 手動隔離では呼び出し側の指定により元の場所へ戻す。
    /// </summary>
    public static QuarantinePlacement Place(
        string file,
        string downloadDir,
        string desiredFileName,
        QuarantineManifest manifest,
        bool rollbackOnManifestFailure = false,
        string? listDirectory = null)
    {
        string source = Path.GetFullPath(file);
        if (!File.Exists(source))
            throw new FileNotFoundException("隔離対象ファイルが見つかりません。", source);

        string quarantineDir = QuarantineDirectory(downloadDir, listDirectory);
        string target;
        try
        {
            Directory.CreateDirectory(quarantineDir);
            target = MoveToUniquePath(
                source,
                Path.Combine(quarantineDir, Path.GetFileName(desiredFileName)));
        }
        catch (Exception primaryException) when (!rollbackOnManifestFailure)
        {
            // Do not leave a needs-review file in the normal library just
            // because _needs_review itself is blocked (for example, a file
            // with that name already exists). A clearly named fallback
            // directory keeps it quarantined and manifest current_file
            // records the actual location.
            string fallbackDir = Path.Combine(
                listDirectory is null
                    ? Path.GetFullPath(downloadDir)
                    : Path.GetFullPath(listDirectory),
                DirectoryName + "_failed");
            try
            {
                Directory.CreateDirectory(fallbackDir);
                quarantineDir = fallbackDir;
                target = MoveToUniquePath(
                    source,
                    Path.Combine(quarantineDir, Path.GetFileName(desiredFileName)));
            }
            catch
            {
                throw new IOException(
                    $"隔離先へ移動できませんでした: {primaryException.Message}",
                    primaryException);
            }
        }
        manifest.CurrentFile = RelativePath(downloadDir, target);
        string manifestPath = ManifestPath(quarantineDir, manifest);
        var placement = new QuarantinePlacement(target, manifestPath, manifest);

        try
        {
            WriteManifestAtomic(manifestPath, manifest);
        }
        catch (Exception ex)
        {
            if (rollbackOnManifestFailure)
            {
                try
                {
                    File.Move(target, source);
                }
                catch
                {
                    // 元の manifest 例外を優先する。戻せなかった場合は
                    // 隔離先にファイルが残るため、通常ライブラリへは混入しない。
                }
                throw;
            }
            throw new QuarantineManifestException(
                $"隔離 manifest を書き込めませんでした: {ex.Message}",
                placement,
                ex);
        }

        return placement;
    }

    public static QuarantinePlacement PlaceManual(
        string file,
        string downloadDir,
        string dlId)
    {
        string source = Path.GetFullPath(file);
        if (!File.Exists(source))
            throw new FileNotFoundException("隔離対象ファイルが見つかりません。", source);
        if (IsInQuarantine(source, downloadDir))
            throw new InvalidOperationException("既に隔離先にあるファイルです。");

        string stem = Path.GetFileNameWithoutExtension(source);
        Match match = VideoIdSuffix.Match(stem);
        string? videoId = match.Success ? match.Groups[1].Value : null;
        var manifest = new QuarantineManifest
        {
            DlId = dlId,
            VideoId = videoId,
            SourceUrl = videoId is null
                ? null
                : $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}",
            // The file name is not evidence of the original title.
            OriginalTitle = null,
            Reasons = [ReasonManualQuarantine],
        };
        return Place(
            source,
            downloadDir,
            Path.GetFileName(source),
            manifest,
            rollbackOnManifestFailure: true);
    }

    public static void WriteManifestAtomic(string manifestPath, QuarantineManifest manifest)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath)) ?? ".";
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(
            directory,
            $".{Path.GetFileName(manifestPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            string json = JsonSerializer.Serialize(manifest, JsonOptions);
            File.WriteAllText(temporary, json + Environment.NewLine);
            File.Move(temporary, manifestPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch
            {
                // 一時ファイルの後片付け失敗で manifest 本体の成否を変えない。
            }
        }
    }

    public static string EnsureUniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return path;

        string directory = Path.GetDirectoryName(path) ?? ".";
        string name = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(directory, $"{name} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }

    public static string MoveToUniquePath(string source, string desiredTarget)
    {
        string sourceFull = Path.GetFullPath(source);
        string target = Path.GetFullPath(desiredTarget);
        if (string.Equals(sourceFull, target, StringComparison.OrdinalIgnoreCase))
            return sourceFull;

        for (int attempt = 0; attempt < 100; attempt++)
        {
            target = EnsureUniquePath(target);
            try
            {
                File.Move(sourceFull, target);
                return target;
            }
            catch (IOException) when (File.Exists(target) || Directory.Exists(target))
            {
                // 同時実行で候補を取られた場合は連番を進めて再試行する。
            }
        }

        throw new IOException($"ファイルの移動先を確保できませんでした: {desiredTarget}");
    }

    private static string ManifestPath(string quarantineDir, QuarantineManifest manifest)
    {
        string prefix = string.IsNullOrWhiteSpace(manifest.VideoId)
            ? "manual"
            : NamingService.SanitizeFilename(manifest.VideoId);
        return Path.Combine(quarantineDir, $"{prefix}.{manifest.ItemId}.json");
    }

    private static string RelativePath(string downloadDir, string file)
    {
        string relative = Path.GetRelativePath(
            Path.GetFullPath(downloadDir),
            Path.GetFullPath(file));
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }
}
