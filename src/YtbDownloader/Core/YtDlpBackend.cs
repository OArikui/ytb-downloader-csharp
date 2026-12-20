using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using YtbDownloader.Config;
using YtbDownloader.Logging;
using YtbDownloader.Queue;
using YtbDownloader.Tray;

namespace YtbDownloader.Core;

public sealed class YtDlpBackend : IDownloadBackend
{
    // Older ffmpeg prints "SHA256=<hash>", newer versions print a bare hash
    // in the final CSV line. Accept both formats.
    private static readonly Regex StreamHashPattern = new(
        @"(?:SHA256=)?([0-9a-fA-F]{64})", RegexOptions.Compiled);

    // yt-dlp の進捗行 (例: [download]  45.2% of 10.00MiB at  1.20MiB/s ETA 00:12)
    private static readonly Regex ProgressPattern = new(
        @"\[download\]\s+(?<pct>\d+(?:\.\d+)?)%(?:\s+of\s+(?:~\s+)?[\d.]+\s*[KMGTPE]?i?B)?(?:\s+at\s+(?<speed>\S+))?(?:\s+ETA\s+(?<eta>\S+))?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 項目単位のエラー行 (例: ERROR: [youtube] dQw4w9WgXcQ: Video unavailable)
    private static readonly Regex ErrorEntryPattern = new(
        @"^ERROR:\s*\[(?<extractor>[^\]]+)\]\s*(?<id>[A-Za-z0-9_-]{6,}):\s*(?<reason>.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    // パイプラインが使用するオプションは上書きを許可しない。
    private static readonly HashSet<string> ReservedOptions = new(
        new[]
        {
            "o", "output", "print", "download-archive", "ignore-config",
            "newline", "progress", "no-progress", "continue",
            "dump-single-json", "skip-download", "flat-playlist",
            "ffmpeg-location", "source-address", "paths",
            "embed-metadata", "add-metadata", "parse-metadata", "encoding",
            "replace-in-metadata", "postprocessor-args", "ppa",
            "use-postprocessor",
        },
        StringComparer.OrdinalIgnoreCase);

    // 情報取得(JSON)の段階では、一覧表示系のオプションは JSON を壊すため除外する。
    private static readonly HashSet<string> NonJsonActions = new(
        new[]
        {
            "F", "list-formats", "list-subs", "list-thumbnails", "simulate",
            "get-url", "get-title", "get-id", "get-description",
            "get-duration", "get-thumbnail", "get-webpage-url", "print-to-file",
        },
        StringComparer.OrdinalIgnoreCase);

    // yt-dlp の --print filepath がコンソールコードページで出力されると、
    // 非ASCIIパスが文字化けして実ファイルを特定できなくなる。
    // 子プロセスの入出力を UTF-8 に固定する（metadata JSON は元々 UTF-8）。
    private static readonly IReadOnlyDictionary<string, string> YtDlpUtf8Environment =
        new Dictionary<string, string>
        {
            ["PYTHONUTF8"] = "1",
            ["PYTHONIOENCODING"] = "utf-8",
        };

    private readonly MusicBrainzGenreLookup _genreLookup = new();

    /// <summary> tray 実行中の問題点記録用。</summary>
    public TrayIssueRecorder? IssueRecorder { get; set; }

    /// <summary>
    /// URL から動画 ID を取り出し、アーカイブ済みかどうかを確認する。
    /// リンクリストの事前スキップ判定に使用する（Python 版の
    /// _video_id_from_url + _archive_contains 相当）。
    /// </summary>
    public static bool IsArchivedUrl(string url, AppConfig config) =>
        ArchiveContains(config, VideoIdFromUrl(url));

    /// <summary>
    /// ダウンロードせずにタイトル/種別を取得する。キューの全タスクに対して
    /// ダウンロードワーカーとは別に実行され、表示と割り込み判定に使われる。
    /// audio モードでは Python 版 build_audio_name 相当の曲名を確定する。
    /// </summary>
    public async Task<DownloadInfo> ProbeAsync(
        DownloadRequest request,
        AppConfig config,
        CancellationToken ct = default)
    {
        using var logScope = AppLogger.BeginDownload(request.DlId);
        AppLogger.Event(
            "metadata.probe.started",
            "キュー表示用のメタデータ取得を開始します。",
            new { url = request.Url, mode = request.Mode, video_id = request.VideoId ?? VideoIdFromUrl(request.Url) });

        var arguments = new List<string>
        {
            "--ignore-config",
            "--encoding", "utf-8",
            "--dump-single-json",
            "--skip-download",
            "--no-progress",
            "--flat-playlist",
        };
        if (config.ForceIpv4)
        {
            arguments.Add("--source-address");
            arguments.Add("0.0.0.0");
        }
        IReadOnlyList<string> infoArgs = FilterInfoArgs(request.ExtraArgs);
        AddSleepArguments(arguments, config, infoArgs, includeDownloadInterval: false);
        AddPortableArguments(arguments, config, infoArgs);
        arguments.AddRange(infoArgs);
        using CookieCopy cookies = AddCookies(arguments, config, request.ExtraArgs);
        arguments.Add(PreferSingleVideoUrl(request.Url, request.ExtraArgs));

        try
        {
            ProcessResult result = await RunProcessAsync(
                    ResolveYtDlp(config), arguments, progressCallback: null, ct: ct, dlId: request.DlId,
                    environment: YtDlpUtf8Environment, stopOnBotCheck: true)
                .ConfigureAwait(false);
            if (result.BotCheckDetected)
                throw new BotCheckException(BotCheckMessage);
            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout))
            {
                if (NetworkErrorClassifier.IsNetworkError(result.Stderr))
                {
                    throw new OfflineException(
                        "ネットワークに接続できません。オフラインのためタイトル取得を中断しました。");
                }
                AppLogger.Event(
                    "metadata.probe.failed",
                    "キュー表示用のメタデータを取得できませんでした。",
                    new { exit_code = result.ExitCode },
                    level: "WARN");
                return new DownloadInfo(null, null, null);
            }

            using JsonDocument document = ParseExtractionJson(result.Stdout, result.Stderr);
            JsonElement root = document.RootElement;
            Exception? rootFailure = NonObjectRootFailure(
                root,
                result.Stderr,
                "ネットワークに接続できません。オフラインのためタイトル取得を中断しました。");
            if (rootFailure is OfflineException)
                throw rootFailure;
            if (rootFailure is not null)
            {
                AppLogger.Event(
                    "metadata.probe.failed",
                    "キュー表示用のメタデータを取得できませんでした。",
                    new { exit_code = result.ExitCode },
                    level: "WARN");
                return new DownloadInfo(null, null, null);
            }
            string type = GetString(root, "_type");
            bool isPlaylist = type is "playlist" or "multi_video"
                || root.TryGetProperty("entries", out _);
            string title = GetString(root, "title");
            string uploader = GetString(root, "uploader");
            string id = GetString(root, "id");

            if (isPlaylist)
            {
                AppLogger.Event(
                    "metadata.probe.completed",
                    "キュー表示用のメタデータを取得しました。",
                    new { kind = "list", original_title = title, uploader, video_id = id, has_track = false, track = (string?)null, has_artist = false, artist = (string?)null });
                return new DownloadInfo("list", title, id, uploader);
            }

            string? track = GetStringOrNull(root, "track");
            string? artist = GetStringOrNull(root, "artist")
                ?? GetStringOrNull(root, "artists");
            NamingDecision? naming = request.Mode == "audio"
                ? NamingService.BuildAudioName(
                    title, uploader, track, artist, id, request.Url)
                : null;
            string? resolved = naming?.Filename;
            AppLogger.Event(
                "metadata.probe.completed",
                "キュー表示用のメタデータを取得しました。",
                new
                {
                    kind = "single", original_title = title, uploader, video_id = id,
                    has_track = !string.IsNullOrWhiteSpace(track), track,
                    has_artist = !string.IsNullOrWhiteSpace(artist), artist,
                    resolved_title = resolved,
                    naming_status = naming?.Status,
                    naming_reasons = naming?.Reasons
                });
            if (resolved is not null)
            {
                AppLogger.Event(
                    "naming.resolved",
                    "音声ファイルの命名候補を決定しました。",
                    new
                    {
                        file_name = resolved,
                        source = "metadata_probe",
                        status = naming!.Status,
                        reasons = naming.Reasons,
                    });
            }
            return new DownloadInfo(
                "single",
                resolved ?? title,
                id,
                uploader,
                track,
                artist,
                resolved);
        }
        catch (OperationCanceledException)
        {
            AppLogger.Event("metadata.probe.cancelled", "メタデータ取得がキャンセルされました。", level: "WARN");
            throw;
        }
        catch (Exception ex) when (ex is OfflineException or BotCheckException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (NetworkErrorClassifier.IsNetworkException(ex, ct))
            {
                throw new OfflineException(
                    "ネットワークに接続できません。オフラインのためタイトル取得を中断しました。", ex);
            }
            AppLogger.Event(
                "metadata.probe.failed",
                "キュー表示用のメタデータ取得に失敗しました。",
                new { exception_type = ex.GetType().FullName, error = ex.Message },
                level: "WARN");
            AppLogger.Warn($"タイトル情報の取得に失敗しました: {request.Url}: {ex.Message}", request.DlId);
            return new DownloadInfo(null, null, null);
        }
    }

    public async Task DownloadAsync(
        DownloadRequest request,
        AppConfig config,
        Action<DownloadInfo>? infoCallback,
        Action<DownloadProgress>? progressCallback = null,
        CancellationToken ct = default)
    {
        using var logScope = AppLogger.BeginDownload(request.DlId);
        AppLogger.Event(
            "download.started",
            "ダウンロードを開始します。",
            new { url = request.Url, mode = request.Mode, video_id = request.VideoId ?? VideoIdFromUrl(request.Url) });
        try
        {
            await DownloadCoreAsync(request, config, infoCallback, progressCallback, ct)
                .ConfigureAwait(false);
            string completedEvent = request.Skipped ? "download.skipped"
                : request.HasFailures ? "download.partially_completed" : "download.completed";
            AppLogger.Event(
                completedEvent,
                request.Skipped ? "アーカイブ済みのためダウンロードをスキップしました。"
                    : request.HasFailures ? "一部失敗を含むダウンロード処理が完了しました。" : "ダウンロード処理が完了しました。",
                new
                {
                    mode = request.Mode,
                    status = request.Skipped ? "skipped" : request.HasFailures ? "partial" : "completed",
                    video_id = request.VideoId ?? VideoIdFromUrl(request.Url),
                    title = request.ResolvedTitle ?? request.Title,
                    failure_count = request.FailureCount,
                    needs_review_count = request.NeedsReviewFiles.Count,
                    needs_review_files = request.NeedsReviewFiles.ToArray(),
                    failures = request.Failures.Select(f => new { url = f.Url, reason = f.Reason, title = f.Title }).ToArray(),
                    files = request.SavedFiles.Select(path => new
                    {
                        path,
                        file_name = Path.GetFileName(path),
                        audio_stream_sha256 = request.AudioStreamHashes.GetValueOrDefault(path)
                    }).ToArray()
                });
        }
        catch (OperationCanceledException)
        {
            AppLogger.Event("download.cancelled", "ダウンロードがキャンセルされました。", level: "WARN");
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Event(
                "download.failed",
                "ダウンロードに失敗しました。",
                new { stage = "download", exception_type = ex.GetType().FullName, error = ex.Message },
                level: "ERROR");
            throw;
        }
    }

    private async Task DownloadCoreAsync(
        DownloadRequest request,
        AppConfig config,
        Action<DownloadInfo>? infoCallback,
        Action<DownloadProgress>? progressCallback,
        CancellationToken ct)
    {
        if (request.Mode is not ("video" or "audio"))
            throw new ArgumentException($"不正なモードです:{request.Mode}", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Url))
            throw new ArgumentException("URLが指定されていません。", nameof(request));

        Directory.CreateDirectory(config.DownloadDir);
        Directory.CreateDirectory(Path.GetDirectoryName(config.ArchiveFile) ?? config.DownloadDir);

        AppLogger.Info("ダウンロードを開始します。");
        AppLogger.Info($"URL: {request.Url}");
        AppLogger.Info($"モード: {request.Mode}");
        AppLogger.Info($"IPv4固定: {(config.ForceIpv4 ? "有効" : "無効")}");
        IReadOnlyList<string> extraArgs = FilterExtraArgs(request.ExtraArgs);
        // cookie の値・パスはログに出さない。有効かどうかと出所だけ記録する。
        AppLogger.Info(
            "cookies: " + (HasCookieOption(extraArgs)
                ? "有効（オプション指定）"
                : string.IsNullOrWhiteSpace(config.Cookies) ? "無効" : "有効（config）"));
        AppLogger.Info(
            "sleep: " + (HasSleepPreset(extraArgs)
                ? "オプション指定（-t sleep）"
                : $"requests={FormatSeconds(config.SleepRequestsSeconds)}s " +
                  $"interval={FormatSeconds(config.SleepIntervalSeconds)}-" +
                  $"{FormatSeconds(config.MaxSleepIntervalSeconds)}s " +
                  $"subtitles={FormatSeconds(config.SleepSubtitlesSeconds)}s"));
        // portable パス自体はログに出さず、有効な項目だけ記録する。
        AppLogger.Info(
            "portable: " + string.Join(" ", new[]
            {
                ("deno", config.PortableDenoPath),
                ("bgutil_server_home", config.PortableBgutilServerHome),
                ("plugin_dir", config.PortablePluginDir),
                ("remote_components", ResolveRemoteComponents(config)),
            }.Select(item =>
                $"{item.Item1}={(string.IsNullOrWhiteSpace(item.Item2) ? "無効" : "有効")}")));

        string targetUrl = PreferSingleVideoUrl(request.Url, extraArgs);
        if (targetUrl != request.Url)
        {
            AppLogger.Info(
                "プレイリスト指定(list)は無視し、この動画1本だけをダウンロードします。" +
                "全体を取得するには --yes-playlist を指定してください。");
        }
        (string? playlistItem, string downloadUrl) = ResolvePlaylistItemSelection(targetUrl);
        ExtractionResult? extraction = await TryExtractAsync(
                request, downloadUrl, playlistItem, config, extraArgs, ct)
            .ConfigureAwait(false);
        if (extraction is null)
            return;

        int? playlistTotal = extraction.PlaylistCount
            ?? (playlistItem is null && extraction.Entries.Count > 0
                ? extraction.Entries.Count
                : null);
        if (playlistItem is not null
            && extraction.IsPlaylist
            && playlistTotal is int total
            && int.TryParse(playlistItem, out int requestedIndex)
            && requestedIndex > total)
        {
            AppLogger.Warn(
                $"プレイリストの index が範囲外です: {playlistItem}（全{total}件）。" +
                "単体動画としてダウンロードします。");
            playlistItem = null;
            downloadUrl = SingleVideoUrl(request.Url);
            extraction = await TryExtractAsync(
                    request, downloadUrl, null, config, extraArgs, ct)
                .ConfigureAwait(false);
            if (extraction is null)
                return;
        }

        // 情報取得の段階で判明した取得不可項目を記録する。
        foreach (DownloadFailure failure in extraction.Failures)
        {
            if (request.AddFailure(failure.Url, failure.Title, failure.Reason))
            {
                AppLogger.Warn(
                    $"取得できなかった項目: {failure.Url}: {failure.Reason}");
            }
        }

        // メタデータ取得で bot 判定が出た場合は、取得できた項目があっても
        // ダウンロードへ進まず中断する。進むと判定を重ねて叩くことになる。
        // 取得済み項目は archive により次回実行時にスキップされる。
        if (extraction.BotCheckDetected)
            throw new BotCheckException(BotCheckMessage);

        if (extraction.IsPlaylist && extraction.Entries.Count == 0)
        {
            if (request.HasFailures)
            {
                // 取得できた項目がなく失敗だけが記録されている場合は、
                // 例外を投げず、そのまま失敗ありで終了する。
                AppLogger.Warn(
                    "プレイリストの項目を取得できませんでした: " +
                    string.Join(
                        " / ",
                        request.Failures.Select(failure =>
                            failure.Reason ?? failure.Url)));
                return;
            }

            AppLogger.Info("すべて取得済みです。");
            request.Skipped = true;
            return;
        }

        if (extraction.IsPlaylist
            && playlistItem is null
            && extraction.Entries.Count > 0
            && extraction.Entries.All(entry => ArchiveContains(config, entry.Id)))
        {
            AppLogger.Info("すべて取得済みです。");
            request.Skipped = true;
            return;
        }

        MediaEntry? selectedEntry = null;
        if (playlistItem is not null && extraction.Entries.Count > 0)
        {
            int index = int.Parse(playlistItem);
            int entryIndex = extraction.Entries.Count == 1
                ? 0
                : Math.Min(index - 1, extraction.Entries.Count - 1);
            selectedEntry = extraction.Entries[entryIndex];
            if (ArchiveContains(config, selectedEntry.Id))
            {
                AppLogger.Info("すべて取得済みです。");
                request.Skipped = true;
                return;
            }
        }
        else if (!extraction.IsPlaylist)
        {
            selectedEntry = extraction.Entries.FirstOrDefault();
            if (selectedEntry is not null && ArchiveContains(config, selectedEntry.Id))
            {
                AppLogger.Info("すべて取得済みです。");
                request.Skipped = true;
                return;
            }
        }

        // audio モードでは entry ごとに命名判定を1回だけ作り、
        // 表示・配置・後処理・manifest で同じ結果を使う。
        var namingDecisions = new Dictionary<MediaEntry, NamingDecision>(ReferenceEqualityComparer.Instance);
        if (request.Mode == "audio")
        {
            foreach (MediaEntry entry in extraction.Entries)
            {
                namingDecisions[entry] = NamingService.BuildAudioName(
                    entry.Title,
                    entry.Uploader,
                    entry.Track,
                    entry.Artist,
                    entry.Id,
                    entry.Url ?? (entry.Id.Length > 0 ? WatchUrl(entry.Id) : request.Url));
            }
        }

        string? resolvedAudioTitle = null;
        if (request.Mode == "audio" && selectedEntry is not null
            && namingDecisions.TryGetValue(selectedEntry, out NamingDecision? selectedNaming))
        {
            resolvedAudioTitle = selectedNaming.Filename;
        }
        if (request.Mode == "audio")
        {
            request.ResolvedTitle = resolvedAudioTitle;
            if (!string.IsNullOrWhiteSpace(resolvedAudioTitle))
            {
                AppLogger.Event(
                    "naming.resolved",
                    "音声ファイル名をメタデータから決定しました。",
                    new
                    {
                        file_name = resolvedAudioTitle,
                        video_id = selectedEntry?.Id,
                        status = NamingService.StatusOk,
                        reasons = Array.Empty<string>(),
                    });
            }
        }

        infoCallback?.Invoke(new DownloadInfo(
            extraction.IsPlaylist ? "list" : "single",
            resolvedAudioTitle ?? extraction.Title,
            VideoIdFromUrl(downloadUrl) ?? extraction.Id,
            selectedEntry?.Uploader,
            selectedEntry?.Track,
            selectedEntry?.Artist,
            resolvedAudioTitle));

        string playlistDirectoryName = NamingService.SanitizeFilename(
            string.IsNullOrWhiteSpace(extraction.Title) ? "playlist" : extraction.Title);
        if (string.Equals(
                playlistDirectoryName,
                QuarantineService.DirectoryName,
                StringComparison.OrdinalIgnoreCase))
        {
            playlistDirectoryName += " (playlist)";
        }
        string outputDir = extraction.IsPlaylist
            ? Path.Combine(config.DownloadDir, playlistDirectoryName)
            : config.DownloadDir;
        Directory.CreateDirectory(outputDir);
        // プレイリスト／アルバム由来の隔離はリストフォルダ内の
        // _needs_review へ、単曲はトップレベルへ入れる。
        string? listDirectory = extraction.IsPlaylist ? outputDir : null;

        string? thumbnailWorkDir = null;
        bool isolatedThumbnailOutput = request.Mode == "audio" && config.AudioFormat == "mp3"
            && config.EmbedAlbumArt && !config.Thumbnails;
        if (isolatedThumbnailOutput)
        {
            thumbnailWorkDir = Path.Combine(
                outputDir, ".ytb-downloader-thumbnails-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(thumbnailWorkDir);
        }

        List<string> arguments;
        CookieCopy cookies;
        try
        {
            arguments = BuildDownloadArguments(
                config,
                request.Mode,
                outputDir,
                playlistItem,
                extraArgs,
                thumbnailWorkDir);
            cookies = AddCookies(arguments, config, extraArgs);
            arguments.Add(downloadUrl);
        }
        catch
        {
            if (thumbnailWorkDir is not null)
                CleanupEmbedThumbnails(Array.Empty<string>(), thumbnailWorkDir);
            throw;
        }
        using CookieCopy cookieScope = cookies;

        bool conversionRequested = request.Mode == "video"
            || (request.Mode == "audio" && config.AudioFormat == "mp3");
        string conversionAction = request.Mode == "video" ? "merge_video_audio" : "extract_audio_to_mp3";
        string conversionFormat = request.Mode == "video" ? "mp4" : config.AudioFormat;
        string conversionQuality = request.Mode == "video" ? "bestvideo+bestaudio/best" : config.AudioBitrate.ToString();
        bool thumbnailRequested = config.Thumbnails
            || (request.Mode == "audio" && config.AudioFormat == "mp3" && config.EmbedAlbumArt);
        bool thumbnailEmbedRequested = request.Mode == "audio" && config.AudioFormat == "mp3" && config.EmbedAlbumArt;
        bool taggingRequested = request.Mode == "audio" && config.EmbedMetadata;
        if (conversionRequested)
            AppLogger.Event("conversion.started", "メディア変換／結合を開始します。",
                new { action = conversionAction, mode = request.Mode, format = conversionFormat, quality = conversionQuality });
        if (thumbnailRequested)
            AppLogger.Event("thumbnail.started", "サムネイルの取得／埋め込みを開始します。",
                new { download_requested = config.Thumbnails || thumbnailEmbedRequested, embed_requested = thumbnailEmbedRequested });
        if (taggingRequested)
            AppLogger.Event("tagging.started", "yt-dlpによる音声メタデータの埋め込みを開始します。",
                new { stage = "yt_dlp", format = config.AudioFormat, embed_metadata = config.EmbedMetadata });
        // Candidate tracking is needed only when MP3 album-art recovery can run.
        // In ordinary video/audio downloads, do not enumerate or read output images.
        bool trackThumbnailCandidates = isolatedThumbnailOutput
            || (request.Mode == "audio" && config.AudioFormat == "mp3"
                && config.EmbedAlbumArt && config.Thumbnails);
        string thumbnailSearchDir = thumbnailWorkDir ?? outputDir;
        bool hashThumbnailContents = thumbnailWorkDir is not null;
        Dictionary<string, ThumbnailFingerprint> preexistingThumbnailFiles =
            trackThumbnailCandidates
                ? SnapshotThumbnailFiles(thumbnailSearchDir, hashThumbnailContents)
                : new Dictionary<string, ThumbnailFingerprint>(StringComparer.OrdinalIgnoreCase);
        var ownedThumbnailFiles = new List<string>();
        ProcessResult result;
        // 一部ファイルが取得できたうえでのネットワーク中断は、取得済み
        // ファイルの後処理を終えてからオフライン中断として投げる。
        bool networkInterrupted = false;
        // bot 判定で yt-dlp を止めた場合も、取得済みファイルの後処理を
        // 終えてから BotCheckException を投げる（部分成功を失わない）。
        bool botInterrupted = false;
        try
        {
            result = await RunProcessAsync(
                    ResolveYtDlp(config), arguments, progressCallback, ct, request.DlId,
                    YtDlpUtf8Environment, stopOnBotCheck: true)
                .ConfigureAwait(false);
            botInterrupted = result.BotCheckDetected;
        }
        catch (OperationCanceledException)
        {
            if (trackThumbnailCandidates)
                ownedThumbnailFiles.AddRange(FindNewThumbnailFiles(
                    thumbnailSearchDir, preexistingThumbnailFiles, hashThumbnailContents));
            if (thumbnailWorkDir is not null)
                CleanupEmbedThumbnails(ownedThumbnailFiles, thumbnailWorkDir);
            if (conversionRequested)
                AppLogger.Event("conversion.cancelled", "メディア変換／結合がキャンセルされました。", level: "WARN");
            if (thumbnailRequested)
                AppLogger.Event("thumbnail.cancelled", "サムネイル処理がキャンセルされました。", level: "WARN");
            if (taggingRequested)
                AppLogger.Event("tagging.cancelled", "タグ処理がキャンセルされました。", level: "WARN");
            throw;
        }
        catch (Exception ex)
        {
            if (trackThumbnailCandidates)
                ownedThumbnailFiles.AddRange(FindNewThumbnailFiles(
                    thumbnailSearchDir, preexistingThumbnailFiles, hashThumbnailContents));
            if (thumbnailWorkDir is not null)
                CleanupEmbedThumbnails(ownedThumbnailFiles, thumbnailWorkDir);
            if (conversionRequested)
                AppLogger.Event("conversion.failed", "メディア変換／結合を実行できませんでした。",
                    new { action = conversionAction, error = ex.Message }, level: "ERROR");
            if (thumbnailRequested)
                AppLogger.Event("thumbnail.failed", "サムネイル処理を実行できませんでした。",
                    new { error = ex.Message }, level: "ERROR");
            if (taggingRequested)
                AppLogger.Event("tagging.failed", "yt-dlpによるタグ処理を実行できませんでした。",
                    new { stage = "yt_dlp", error = ex.Message }, level: "ERROR");
            throw;
        }
        if (trackThumbnailCandidates)
            ownedThumbnailFiles.AddRange(FindNewThumbnailFiles(
                thumbnailSearchDir, preexistingThumbnailFiles, hashThumbnailContents));
        // ファイル特定フォールバックで更新時刻の近さを比べる基準時刻。
        DateTime downloadCompletedUtc = DateTime.UtcNow;

        // 終了コードにかかわらず、stderr の項目単位エラーを記録する。
        // ただしネットワーク系の失敗は再試行する前提のため記録しない。
        // （記録すると再試行後の成功時にも失敗扱いが残ってしまう）
        bool networkError = result.ExitCode != 0
            && NetworkErrorClassifier.IsNetworkError(result.Stderr);
        if (!networkError)
        {
            RecordDownloadFailures(
                request, extraction, result.Stderr, result.ExitCode != 0);
        }
        if (result.ExitCode != 0)
        {
            Log403Diagnostics(result.Stderr, config);
            if (result.Files.Count == 0)
            {
                if (thumbnailWorkDir is not null)
                {
                    int removed = CleanupEmbedThumbnails(ownedThumbnailFiles, thumbnailWorkDir);
                    AppLogger.Event("thumbnail.cleanup", "取得した一時サムネイルを整理しました。",
                        new { deleted_file_count = removed });
                }
                if (conversionRequested)
                    AppLogger.Event("conversion.failed", "メディア変換／結合に失敗しました。",
                        new { action = conversionAction, exit_code = result.ExitCode, failures = request.Failures.Select(f => new { url = f.Url, reason = f.Reason }).ToArray() },
                        level: "ERROR");
                if (thumbnailRequested)
                    AppLogger.Event("thumbnail.failed", "サムネイル処理に失敗しました。",
                        new { exit_code = result.ExitCode, failures = request.Failures.Select(f => new { url = f.Url, reason = f.Reason }).ToArray() }, level: "WARN");
                if (taggingRequested)
                    AppLogger.Event("tagging.failed", "yt-dlpによるタグ処理に失敗しました。",
                        new { stage = "yt_dlp", exit_code = result.ExitCode }, level: "WARN");
                if (networkError)
                {
                    throw new OfflineException(
                        "ネットワークに接続できません。オフラインのためダウンロードを中断しました。");
                }
                if (botInterrupted)
                    throw new BotCheckException(BotCheckMessage);
                throw new InvalidOperationException(
                    $"yt-dlp の実行に失敗しました（終了コード {result.ExitCode}）: " +
                    Tail(result.Stderr, 2000));
            }

            // 取得できたファイルがある場合も、stderr がネットワーク系なら
            // 残りの項目は未処理のまま中断されたものとして扱う。
            // 取得済みファイルの後処理を終えてから投げるため、ここでは記録だけする。
            if (networkError)
                networkInterrupted = true;

            // v0.3.0 partial-failure contract: keep successful files and report failures.
            if (conversionRequested)
                AppLogger.Event("conversion.partially_failed", "一部の項目で変換／取得に失敗しましたが、成功ファイルの処理を継続します。",
                    new
                    {
                        action = conversionAction,
                        exit_code = result.ExitCode,
                        successful_file_count = result.Files.Count,
                        failures = request.Failures.Select(f => new { url = f.Url, title = f.Title, reason = f.Reason }).ToArray()
                    },
                    level: "WARN");
            AppLogger.Warn(
                $"一部の項目をダウンロードできませんでした（{request.FailureCount}件）。取得できた項目のみ保存します。");
        }
        else if (conversionRequested)
        {
            AppLogger.Event("conversion.completed", "メディア変換／結合が完了しました。",
                new { action = conversionAction, format = conversionFormat, quality = conversionQuality, file_count = result.Files.Count });
        }
        if (result.ExitCode != 0 && result.Files.Count > 0)
        {
            // The non-zero yt-dlp exit code does not identify which post-processing
            // stage failed. Emit neutral completion records instead of misattributing
            // download/conversion failures to thumbnail or tagging.
            if (thumbnailRequested)
                AppLogger.Event("thumbnail.finished", "サムネイル処理を終了しました（項目単位の失敗箇所は特定できません）。",
                    new { exit_code = result.ExitCode, successful_file_count = result.Files.Count }, level: "WARN");
            if (taggingRequested)
                AppLogger.Event("tagging.finished", "タグ処理を終了しました（項目単位の失敗箇所は特定できません）。",
                    new { stage = "yt_dlp", exit_code = result.ExitCode, successful_file_count = result.Files.Count }, level: "WARN");
        }
        else
        {
            if (thumbnailRequested)
                AppLogger.Event("thumbnail.completed", "サムネイル処理が完了しました。",
                    new { download_requested = config.Thumbnails || thumbnailEmbedRequested, embed_requested = thumbnailEmbedRequested, file_count = result.Files.Count });
            if (taggingRequested)
                AppLogger.Event("tagging.completed", "yt-dlpによる音声タグ処理が完了しました。",
                    new { stage = "yt_dlp", file_count = result.Files.Count });
        }

        var downloaded = new List<(
            string File,
            MediaEntry Entry,
            string? Thumbnail,
            NamingDecision? Naming,
            QuarantinePlacement? Placement)>();
        Dictionary<string, MediaEntry> entriesById = extraction.Entries
            .Where(entry => !string.IsNullOrEmpty(entry.Id))
            .GroupBy(entry => entry.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        if (result.Files.Count == 0)
        {
            if (!botInterrupted
                && extraction.Entries.Any(entry => ArchiveContains(config, entry.Id)))
            {
                AppLogger.Info("すべて取得済みです。");
                if (thumbnailWorkDir is not null)
                    CleanupEmbedThumbnails(ownedThumbnailFiles, thumbnailWorkDir);
                request.Skipped = true;
                return;
            }

            AppLogger.Warn("ダウンロードされたファイルパスを取得できませんでした。");
        }

        var claimedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int missingFileCount = 0;
        int placementFailedCount = 0;
        for (int i = 0; i < result.Files.Count; i++)
        {
            string reportedFile = result.Files[i].Path;
            string file = reportedFile;
            string id = result.Files[i].Id;
            if (!File.Exists(file))
            {
                // 報告パスが文字化け等で実ファイルと一致しない場合は、
                // 出力ディレクトリを走査して video_id で特定し直す。
                // 特定できない曲を静かに捨てず、失敗として記録する。
                DownloadedFileResolver.Resolution resolution =
                    DownloadedFileResolver.Resolve(
                        outputDir, id, reportedFile, downloadCompletedUtc, claimedFiles);
                if (resolution.Path is null)
                {
                    missingFileCount++;
                    MediaEntry? missingEntry = id.Length > 0
                        && entriesById.TryGetValue(id, out MediaEntry? foundEntry)
                        ? foundEntry
                        : null;
                    string failureUrl = id.Length > 0 ? WatchUrl(id) : request.Url;
                    AppLogger.Event(
                        "download.file_missing",
                        "ダウンロードファイルを特定できませんでした。",
                        new
                        {
                            video_id = id.Length > 0 ? id : null,
                            reported_path = reportedFile,
                            candidate_count = resolution.Candidates.Count,
                            candidates = resolution.Candidates.ToArray(),
                            ambiguous_candidates = resolution.AmbiguousCandidates
                                .Select(candidate => new
                                {
                                    path = candidate.Path,
                                    last_write_time_utc = candidate.LastWriteTimeUtc
                                        .ToString("O"),
                                    delta_ticks = candidate.DeltaTicks,
                                })
                                .ToArray(),
                            download_completed_utc = downloadCompletedUtc.ToString("O"),
                            reason_code = resolution.FailureReason,
                            selection_failure_reason = resolution.FailureReason
                                == DownloadedFileResolver.ReasonFileAmbiguous
                                ? "mtime_delta_tie"
                                : null,
                        },
                        level: "ERROR");
                    request.AddFailure(
                        failureUrl,
                        missingEntry?.Title,
                        resolution.FailureReason
                            == DownloadedFileResolver.ReasonFileAmbiguous
                            ? "ダウンロードファイルを一意に特定できませんでした"
                            : "ダウンロードファイルが見つかりませんでした");
                    IssueRecorder?.AddFailed(failureUrl, missingEntry?.Title);
                    continue;
                }

                file = resolution.Path;
                AppLogger.Event(
                    "download.file_resolved_fallback",
                    "報告パスが一致しないため、video_idで実ファイルを特定しました。",
                    new
                    {
                        video_id = id,
                        reported_path = reportedFile,
                        resolved_path = file,
                        method = resolution.Method,
                        candidate_count = resolution.Candidates.Count,
                    },
                    level: "WARN");
            }
            claimedFiles.Add(Path.GetFullPath(file));

            if (string.IsNullOrEmpty(id))
                id = VideoIdFromFileName(file);
            MediaEntry? entry = null;
            bool entryMatched = id.Length > 0
                && entriesById.TryGetValue(id, out entry);
            if (!entryMatched && id.Length == 0
                && !extraction.IsPlaylist && selectedEntry is not null)
            {
                entry = selectedEntry;
                entryMatched = true;
            }
            entry ??= new MediaEntry(
                id.Length > 0 ? id : extraction.Id,
                // An unmatched file must not inherit playlist/single-entry
                // title or uploader as if they were its original metadata.
                "",
                "",
                null,
                null,
                id.Length > 0 ? WatchUrl(id) : request.Url);

            NamingDecision? naming = null;
            if (request.Mode == "audio")
            {
                if (entryMatched && namingDecisions.TryGetValue(entry, out NamingDecision? decision))
                {
                    naming = decision;
                }
                else
                {
                    naming = NamingService.BuildAudioName(
                        entry.Title,
                        entry.Uploader,
                        entry.Track,
                        entry.Artist,
                        entry.Id,
                        entry.Url ?? request.Url);
                    if (!entryMatched)
                    {
                        naming = naming with
                        {
                            Filename = null,
                            Status = NamingService.StatusNeedsReview,
                            Reasons = naming.Reasons
                                .Append("metadata_entry_unmatched")
                                .Distinct(StringComparer.Ordinal)
                                .ToArray(),
                        };
                    }
                }
            }

            string? thumbnailFile = FindThumbnailForMedia(
                file, ownedThumbnailFiles, result.Files.Count == 1);
            string originalFile = file;
            List<string> sidecarFiles = FindSidecarFiles(file);
            QuarantinePlacement? placement = null;

            AppLogger.Event(
                "naming.started",
                "ダウンロードファイルの保存名を決定します。",
                new { mode = request.Mode, original_name = Path.GetFileName(file) });
            try
            {
                string extension = Path.GetExtension(file);
                if (request.Mode == "video")
                {
                    string desired = NamingService.BuildVideoName(
                        entry.Title, entry.Id.Length > 0 ? entry.Id : id);
                    string target = Path.Combine(
                        Path.GetDirectoryName(file) ?? outputDir,
                        desired + extension);
                    AppLogger.Event(
                        "naming.resolved",
                        "ダウンロードファイルの保存名を決定しました。",
                        new
                        {
                            video_id = entry.Id.Length > 0 ? entry.Id : id,
                            file_name = Path.GetFileName(target),
                            method = "title_and_video_id",
                            status = "resolved",
                            reason_code = "video_title_id",
                        });
                    file = MoveDownloadedFile(file, target);
                }
                else if (naming!.IsOk)
                {
                    string target = Path.Combine(outputDir, naming.Filename! + extension);
                    AppLogger.Event(
                        "naming.resolved",
                        "ダウンロードファイルの保存名を決定しました。",
                        new
                        {
                            video_id = naming.VideoId,
                            source_url = naming.SourceUrl,
                            original_title = naming.OriginalTitle,
                            uploader = naming.Uploader,
                            track = naming.Track,
                            artist = naming.Artist,
                            file_name = Path.GetFileName(target),
                            method = "metadata_track_artist",
                            status = naming.Status,
                            reasons = naming.Reasons,
                            reason_code = "metadata_available",
                        });
                    file = MoveDownloadedFile(file, target);
                }
                else
                {
                    string quarantineName = NamingService.BuildVideoName(
                        naming.OriginalTitle,
                        naming.VideoId ?? (id.Length > 0 ? id : "unknown")) + extension;
                    var manifest = new QuarantineManifest
                    {
                        DlId = request.DlId,
                        VideoId = naming.VideoId,
                        SourceUrl = naming.SourceUrl,
                        OriginalTitle = naming.OriginalTitle,
                        Uploader = naming.Uploader,
                        Track = naming.Track,
                        Artist = naming.Artist,
                        Status = naming.Status,
                        Reasons = naming.Reasons.ToList(),
                        PlaylistTitle = extraction.IsPlaylist ? extraction.Title : null,
                        PlaylistId = extraction.IsPlaylist ? extraction.Id : null,
                        GenreStatus = "not_applicable",
                    };
                    placement = QuarantineService.Place(
                        file,
                        config.DownloadDir,
                        quarantineName,
                        manifest,
                        listDirectory: listDirectory);
                    file = placement.FilePath;
                    IssueRecorder?.AddNoName(request.Url, Path.GetFileName(file));
                    AppLogger.Event(
                        "naming.resolved",
                        "メタデータ不足のため音声ファイルを隔離しました。",
                        new
                        {
                            video_id = naming.VideoId,
                            source_url = naming.SourceUrl,
                            original_title = naming.OriginalTitle,
                            uploader = naming.Uploader,
                            track = naming.Track,
                            artist = naming.Artist,
                            file_name = Path.GetFileName(file),
                            method = "metadata_incomplete_quarantine",
                            status = naming.Status,
                            reasons = naming.Reasons,
                            reason_code = naming.Reasons.FirstOrDefault(),
                        },
                        level: "WARN");
                    AppLogger.Event(
                        "quarantine.placed",
                        "音声ファイルを隔離先へ保存しました。",
                        new
                        {
                            dl_id = request.DlId,
                            item_id = manifest.ItemId,
                            video_id = manifest.VideoId,
                            source_url = manifest.SourceUrl,
                            original_title = manifest.OriginalTitle,
                            uploader = manifest.Uploader,
                            track = manifest.Track,
                            artist = manifest.Artist,
                            status = manifest.Status,
                            reasons = manifest.Reasons,
                            current_file = manifest.CurrentFile,
                            manifest_file = Path.GetFileName(placement.ManifestPath),
                            playlist_title = manifest.PlaylistTitle,
                            playlist_id = manifest.PlaylistId,
                            genre = manifest.Genre,
                            genre_status = manifest.GenreStatus,
                        },
                        level: "WARN");
                }
            }
            catch (QuarantineManifestException ex)
            {
                placement = ex.Placement;
                file = placement.FilePath;
                IssueRecorder?.AddNoName(request.Url, Path.GetFileName(file));
                AppLogger.Event(
                    "quarantine.manifest_failed",
                    "隔離ファイルは移動しましたが manifest を書き込めませんでした。",
                    new
                    {
                        item_id = placement.Manifest.ItemId,
                        video_id = placement.Manifest.VideoId,
                        source_url = placement.Manifest.SourceUrl,
                        original_title = placement.Manifest.OriginalTitle,
                        uploader = placement.Manifest.Uploader,
                        track = placement.Manifest.Track,
                        artist = placement.Manifest.Artist,
                        status = placement.Manifest.Status,
                        reasons = placement.Manifest.Reasons,
                        current_file = placement.Manifest.CurrentFile,
                        manifest_file = Path.GetFileName(placement.ManifestPath),
                        exception_type = ex.GetType().FullName,
                        error = ex.Message,
                        reason_code = "quarantine_manifest_failed",
                    },
                    level: "ERROR");
                request.AddFailure(
                    naming?.SourceUrl ?? entry.Url ?? request.Url,
                    entry.Title,
                    $"隔離 manifest の書き込みに失敗しました: {ex.Message}");
            }
            catch (Exception ex)
            {
                AppLogger.Event(
                    "naming.failed",
                    "ダウンロードファイルの命名、配置、または隔離に失敗しました。",
                    new
                    {
                        original_name = Path.GetFileName(file),
                        video_id = entry.Id.Length > 0 ? entry.Id : id,
                        source_url = naming?.SourceUrl ?? entry.Url ?? request.Url,
                        original_title = naming?.OriginalTitle ?? entry.Title,
                        uploader = naming?.Uploader ?? entry.Uploader,
                        track = naming?.Track ?? entry.Track,
                        artist = naming?.Artist ?? entry.Artist,
                        status = naming?.Status ?? "failed",
                        reasons = naming?.Reasons,
                        exception_type = ex.GetType().FullName,
                        error = ex.Message,
                        reason_code = naming is { IsOk: false }
                            ? "quarantine_placement_failed_unquarantined"
                            : "filename_resolution_failed",
                    },
                    level: "ERROR");
                request.AddFailure(
                    naming?.SourceUrl ?? entry.Url ?? request.Url,
                    entry.Title,
                    naming is { IsOk: false }
                        ? $"隔離に失敗し、通常保存先に未隔離ファイルが残っています: {file}: {ex.Message}"
                        : $"ファイル配置に失敗しました: {ex.Message}");
                placementFailedCount++;
                continue;
            }

            thumbnailFile = MoveSidecarFiles(
                request, sidecarFiles, originalFile, file, thumbnailFile);
            downloaded.Add((file, entry, thumbnailFile, naming, placement));
            request.SavedFiles.Add(file);
            if (placement is not null)
                request.NeedsReviewFiles.Add(file);
        }

        // 成功ファイル全件が、特定済み・特定失敗・配置失敗のいずれかに
        // 入ったことを件数で照合する。合わなければ失敗として残す。
        bool fileAccountingBalanced = result.Files.Count
            == downloaded.Count + missingFileCount + placementFailedCount;
        AppLogger.Event(
            "download.file_accounting",
            "ダウンロードファイルの件数照合を記録します。",
            new
            {
                reported_file_count = result.Files.Count,
                identified_file_count = downloaded.Count,
                missing_file_count = missingFileCount,
                placement_failed_count = placementFailedCount,
                saved_file_count = request.SavedFiles.Count,
                postprocess_target_count = request.Mode == "audio" ? downloaded.Count : 0,
                balanced = fileAccountingBalanced,
            },
            level: fileAccountingBalanced ? "INFO" : "ERROR");
        if (!fileAccountingBalanced)
        {
            request.AddFailure(
                request.Url,
                extraction.Title,
                "ダウンロードファイルの件数照合に失敗しました");
        }

        if (request.Mode == "audio")
        {
            try
            {
                foreach ((string file, MediaEntry entry, string? thumbnailFile, NamingDecision? naming, QuarantinePlacement? placement) in downloaded)
                {
                    try
                    {
                        string finalFile = await PostProcessAudioAsync(
                            request,
                            file,
                            entry,
                            thumbnailFile,
                            naming!,
                            placement,
                            extraction.IsPlaylist ? extraction.Title : null,
                            extraction.IsPlaylist ? extraction.Id : null,
                            listDirectory,
                            config,
                            ct).ConfigureAwait(false);
                        if (!string.Equals(file, finalFile, StringComparison.OrdinalIgnoreCase))
                        {
                            int savedIndex = request.SavedFiles.FindIndex(
                                path => string.Equals(path, file, StringComparison.OrdinalIgnoreCase));
                            if (savedIndex >= 0)
                                request.SavedFiles[savedIndex] = finalFile;
                            else
                                request.SavedFiles.Add(finalFile);
                            if (request.AudioStreamHashes.Remove(file, out string? movedHash))
                                request.AudioStreamHashes[finalFile] = movedHash;
                            if (!request.NeedsReviewFiles.Contains(
                                    finalFile, StringComparer.OrdinalIgnoreCase))
                            {
                                request.NeedsReviewFiles.Add(finalFile);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OfflineException)
                    {
                        // ジャンル照合等のネットワーク中断は、その場で
                        // 失敗扱いにせずキューへ返して再接続を待たせる。
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Event(
                            "audio.postprocess.failed",
                            "音声の後処理に失敗しました。",
                            new { file = Path.GetFileName(file), exception_type = ex.GetType().FullName, error = ex.Message },
                            level: "WARN");
                        AppLogger.Warn($"音声の後処理に失敗しました: {file}: {ex.Message}");
                        request.AddFailure(
                            naming?.SourceUrl ?? entry.Url ?? request.Url,
                            entry.Title,
                            $"音声の後処理に失敗しました: {ex.Message}");
                        if (config.EmbedAlbumArt && config.AudioFormat == "mp3")
                        {
                            try
                            {
                                await EnsureJacketAsync(
                                    file, thumbnailFile, entry.Id, config, request.DlId, ct)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception jacketException)
                            {
                                AppLogger.Event("jacket.missing", "ジャケ写の検証またはリカバリに失敗しました。",
                                    new { file = Path.GetFileName(file), video_id = entry.Id,
                                        result = "missing", reason_code = "verification_failed",
                                        error = jacketException.Message }, level: "WARN");
                            }
                        }
                    }
                }
            }
            finally
            {
                int removedThumbnails = thumbnailWorkDir is not null
                    ? CleanupEmbedThumbnails(ownedThumbnailFiles, thumbnailWorkDir)
                    : 0;
                if (thumbnailWorkDir is not null)
                {
                    AppLogger.Event(
                        "thumbnail.cleanup",
                        "アルバムアート埋め込み後の一時サムネイルを整理しました。",
                        new { deleted_file_count = removedThumbnails });
                }
            }
        }

        if (botInterrupted)
            throw new BotCheckException(BotCheckMessage);

        if (networkInterrupted)
        {
            throw new OfflineException(
                "ネットワークに接続できません。オフラインのためダウンロードを中断しました。");
        }

        AppLogger.Info("ダウンロード処理が完了しました。");
    }

    private static List<string> BuildDownloadArguments(
        AppConfig config,
        string mode,
        string outputDir,
        string? playlistItem,
        IReadOnlyList<string> extraArgs,
        string? thumbnailWorkDir)
    {
        // 配置先と最終名はダウンロード後に命名判定で決める。
        // テンプレートには同定用の原タイトルと ID だけを使い、
        // 推測命名や既存ファイルとの衝突処理を yt-dlp 側へ委ねない。
        string extensionTemplate = "%(title)s [%(id)s].%(ext)s";

        var arguments = new List<string>
        {
            "--ignore-config",
            "--encoding", "utf-8",
            "--newline",
            "--progress",
            "--continue",
            // プレイリスト/アルバム内の1件が失敗しても次の項目を続ける。
            // (yt-dlp の既定動作だが、意図を明示して将来の変更に備える)
            "--no-abort-on-error",
            "--retries", "3",
            "--fragment-retries", "3",
            "--download-archive", config.ArchiveFile,
            "-o", Path.Combine(outputDir, extensionTemplate),
            "--print", "after_move:FILE:%(id)s|%(filepath)s",
        };

        // A rooted generic -o template wins over --paths thumbnail:<dir> in yt-dlp.
        // Use the dedicated output-template namespace so thumbnails are physically
        // written into this request's isolated directory.
        if (!string.IsNullOrWhiteSpace(thumbnailWorkDir))
        {
            arguments.Add("-o");
            arguments.Add("thumbnail:" + Path.Combine(thumbnailWorkDir, extensionTemplate));
        }

        if (config.ForceIpv4)
        {
            arguments.Add("--source-address");
            arguments.Add("0.0.0.0");
        }

        string? ffmpeg = ResolveFfmpeg(config);
        if (ffmpeg is not null
            && (Path.IsPathRooted(ffmpeg) || ffmpeg.Contains('\\') || ffmpeg.Contains('/'))
            && (File.Exists(ffmpeg) || Directory.Exists(ffmpeg)))
        {
            arguments.Add("--ffmpeg-location");
            arguments.Add(ffmpeg);
        }

        if (config.Subtitles)
        {
            arguments.Add("--write-subs");
            arguments.Add("--all-subs");
        }

        bool writeThumbnail = config.Thumbnails
            || (mode == "audio"
                && config.AudioFormat == "mp3"
                && config.EmbedAlbumArt);
        if (writeThumbnail)
            arguments.Add("--write-thumbnail");

        if (mode == "video")
        {
            arguments.Add("-f");
            arguments.Add("bestvideo+bestaudio/best");
            arguments.Add("--merge-output-format");
            arguments.Add("mp4");
        }
        else
        {
            arguments.Add("-f");
            arguments.Add("bestaudio/best");

            if (config.AudioFormat == "mp3")
            {
                arguments.Add("-x");
                arguments.Add("--audio-format");
                arguments.Add("mp3");
                arguments.Add("--audio-quality");
                arguments.Add(config.AudioBitrate.ToString());

                if (config.EmbedAlbumArt)
                    arguments.Add("--embed-thumbnail");
                if (config.EmbedMetadata)
                    arguments.Add("--embed-metadata");

                var audioArgs = new List<string>();
                if (config.AudioSampleRate is int sampleRate)
                {
                    audioArgs.Add("-ar");
                    audioArgs.Add(sampleRate.ToString());
                }
                if (config.AudioBitDepth is int bitDepth)
                {
                    audioArgs.Add("-sample_fmt");
                    audioArgs.Add(bitDepth == 16 ? "s16p" : "s32p");
                }
                if (audioArgs.Count > 0)
                {
                    arguments.Add("--postprocessor-args");
                    arguments.Add("FFmpegExtractAudio:" + string.Join(" ", audioArgs));
                }
            }
            else if (config.EmbedMetadata)
            {
                arguments.Add("--embed-metadata");
            }
        }

        AddSleepArguments(arguments, config, extraArgs, includeDownloadInterval: true);
        AddPortableArguments(arguments, config, extraArgs);
        arguments.AddRange(extraArgs);

        if (playlistItem is not null)
        {
            arguments.Add("--playlist-items");
            arguments.Add(playlistItem);
        }

        return arguments;
    }

    private static async Task<ExtractionResult> ExtractWithEventsAsync(
        string url,
        string? playlistItem,
        AppConfig config,
        IReadOnlyList<string> extraArgs,
        string dlId,
        CancellationToken ct)
    {
        AppLogger.Event(
            "metadata.started",
            "ダウンロード対象のメタデータ取得を開始します。",
            new { url, playlist_item = playlistItem });
        try
        {
            ExtractionResult result = await ExtractAsync(
                    url, playlistItem, config, extraArgs, dlId, ct)
                .ConfigureAwait(false);
            AppLogger.Event(
                "metadata.completed",
                "ダウンロード対象のメタデータを取得しました。",
                new
                {
                    kind = result.IsPlaylist ? "list" : "single",
                    title = result.Title,
                    video_id = result.Id,
                    entry_count = result.Entries.Count,
                    playlist_count = result.PlaylistCount,
                    source_url = url,
                    original_title = result.Title,
                    uploader = result.Uploader,
                    entries = result.Entries.Select(entry => new
                    {
                        video_id = entry.Id,
                        original_title = entry.Title,
                        uploader = entry.Uploader,
                        has_track = !string.IsNullOrWhiteSpace(entry.Track),
                        track = entry.Track,
                        has_artist = !string.IsNullOrWhiteSpace(entry.Artist),
                        artist = entry.Artist
                    }).ToArray()
                });
            return result;
        }
        catch (OperationCanceledException)
        {
            AppLogger.Event("metadata.cancelled", "メタデータ取得がキャンセルされました。", level: "WARN");
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Event(
                "metadata.failed",
                "ダウンロード対象のメタデータ取得に失敗しました。",
                new { exception_type = ex.GetType().FullName, error = ex.Message },
                level: "ERROR");
            throw;
        }
    }

    /// <summary>
    /// メタデータ取得を試み、失敗したらダウンロード失敗として記録して null を返す。
    /// 年齢制限などで動画情報が取れない場合も、例外を外へ逃がさず穏当に終了する。
    /// オフラインによる中断 (OfflineException) とキャンセルはそのまま投げる。
    /// </summary>
    private static async Task<ExtractionResult?> TryExtractAsync(
        DownloadRequest request,
        string downloadUrl,
        string? playlistItem,
        AppConfig config,
        IReadOnlyList<string> extraArgs,
        CancellationToken ct)
    {
        try
        {
            return await ExtractWithEventsAsync(
                    downloadUrl, playlistItem, config, extraArgs, request.DlId, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OfflineException or BotCheckException)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            request.AddFailure(downloadUrl, null, ex.Message);
            AppLogger.Warn(
                $"動画情報を取得できなかったため失敗として記録しました: {downloadUrl}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// yt-dlp の --dump-single-json 出力をパースする。
    /// 不正な JSON は動画情報の取得失敗として扱う。
    /// </summary>
    private static JsonDocument ParseExtractionJson(string stdout, string stderr)
    {
        try
        {
            return JsonDocument.Parse(stdout);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(MetadataFailureMessage(stderr));
        }
    }

    /// <summary>
    /// メタデータ取得失敗の理由文を作る。
    /// 年齢制限の場合はその旨を明記する。
    /// </summary>
    private static string MetadataFailureMessage(string stderr) =>
        stderr.Contains("Sign in to confirm your age", StringComparison.OrdinalIgnoreCase)
            ? "年齢確認が必要なため動画情報を取得できませんでした。"
            : "動画情報を取得できませんでした。";

    /// <summary>
    /// 抽出JSONのrootがObjectでない場合の失敗を作る。
    /// null JSONは年齢制限だけでなくDNS失敗でも出力されるため、
    /// 汎用の取得失敗にする前にstderrのネットワーク分類を確認する。
    /// </summary>
    private static Exception? NonObjectRootFailure(
        JsonElement root,
        string stderr,
        string offlineMessage)
    {
        if (root.ValueKind == JsonValueKind.Object)
            return null;
        if (NetworkErrorClassifier.IsNetworkError(stderr))
            return new OfflineException(offlineMessage);
        return new InvalidOperationException(MetadataFailureMessage(stderr));
    }

    private static async Task<ExtractionResult> ExtractAsync(
        string url,
        string? playlistItem,
        AppConfig config,
        IReadOnlyList<string> extraArgs,
        string dlId,
        CancellationToken ct)
    {
        var arguments = new List<string>
        {
            "--ignore-config",
            "--encoding", "utf-8",
            "--dump-single-json",
            "--skip-download",
            "--no-progress",
            // 取得できない項目があっても、残りの項目の情報は出力する。
            "--no-abort-on-error",
        };

        if (config.ForceIpv4)
        {
            arguments.Add("--source-address");
            arguments.Add("0.0.0.0");
        }

        IReadOnlyList<string> infoArgs = FilterInfoArgs(extraArgs);
        AddSleepArguments(arguments, config, infoArgs, includeDownloadInterval: false);
        AddPortableArguments(arguments, config, infoArgs);
        arguments.AddRange(infoArgs);
        if (playlistItem is not null)
        {
            arguments.Add("--playlist-items");
            arguments.Add(playlistItem);
        }

        using CookieCopy cookies = AddCookies(arguments, config, extraArgs);
        arguments.Add(url);

        ProcessResult result = await RunProcessAsync(
                ResolveYtDlp(config), arguments, progressCallback: null, ct: ct, dlId: dlId,
                environment: YtDlpUtf8Environment, stopOnBotCheck: true)
            .ConfigureAwait(false);
        if (result.BotCheckDetected && string.IsNullOrWhiteSpace(result.Stdout))
        {
            // bot 判定で止めたため JSON は得られていない。
            // 残りの項目を叩き続けないよう、そのまま中断として投げる。
            throw new BotCheckException(BotCheckMessage);
        }
        if (result.ExitCode != 0)
        {
            Log403Diagnostics(result.Stderr, config);
            // プレイリスト/アルバムでは一部の項目が取得できなくても、
            // 残りの情報を JSON として出力して非ゼロ終了することがある。
            // JSON が得られている場合は取得できた項目で続行する。
            if (string.IsNullOrWhiteSpace(result.Stdout))
            {
                if (NetworkErrorClassifier.IsNetworkError(result.Stderr))
                {
                    throw new OfflineException(
                        "ネットワークに接続できません。オフラインのため動画情報の取得を中断しました。");
                }
                throw new InvalidOperationException(
                    "動画情報を取得できませんでした: " + Tail(result.Stderr, 2000));
            }

            AppLogger.Warn(
                "動画情報の取得で一部エラーが発生しました。" +
                "取得できた項目のみ処理します。");
        }
        if (string.IsNullOrWhiteSpace(result.Stdout))
        {
            if (NetworkErrorClassifier.IsNetworkError(result.Stderr))
            {
                throw new OfflineException(
                    "ネットワークに接続できません。オフラインのため動画情報の取得を中断しました。");
            }
            throw new InvalidOperationException(MetadataFailureMessage(result.Stderr));
        }

        using JsonDocument document = ParseExtractionJson(result.Stdout, result.Stderr);
        JsonElement root = document.RootElement;
        Exception? rootFailure = NonObjectRootFailure(
            root,
            result.Stderr,
            "ネットワークに接続できません。オフラインのため動画情報の取得を中断しました。");
        if (rootFailure is not null)
        {
            // 年齢制限やDNS失敗などで yt-dlp が JSON の null だけを出力した場合。
            // このまま GetString を呼ぶと System.Text.Json の例外で落ちるため、
            // ネットワーク起因ならオフライン中断、それ以外は取得失敗として扱う。
            throw rootFailure;
        }
        string type = GetString(root, "_type");
        if (type == "channel")
        {
            throw new InvalidOperationException(
                "チャンネル全動画の一括ダウンロードには対応していません。");
        }

        bool isPlaylist = type is "playlist" or "multi_video";
        string title = GetString(root, "title");
        string uploader = GetString(root, "uploader");
        string id = GetString(root, "id");

        int? playlistCount = null;
        if (root.TryGetProperty("playlist_count", out JsonElement countElement)
            && countElement.ValueKind == JsonValueKind.Number
            && countElement.TryGetInt32(out int count))
        {
            playlistCount = count;
        }

        var entries = new List<MediaEntry>();
        if (root.TryGetProperty("entries", out JsonElement entriesElement)
            && entriesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in entriesElement.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object)
                    entries.Add(ToMediaEntry(entry, title, uploader));
            }
        }
        else if (!isPlaylist)
        {
            entries.Add(ToMediaEntry(root, title, uploader));
        }

        List<DownloadFailure> failures = CollectFailedEntries(
            result.Stderr,
            entries,
            isPlaylist,
            id,
            title,
            url);

        return new ExtractionResult(
            isPlaylist,
            title,
            uploader,
            id,
            entries,
            playlistCount,
            failures,
            result.BotCheckDetected || IsBotCheck(result.Stderr));
    }

    private static MediaEntry ToMediaEntry(
        JsonElement element,
        string fallbackTitle,
        string fallbackUploader)
    {
        string id = GetString(element, "id");
        string title = GetString(element, "title");
        if (title.Length == 0)
            title = fallbackTitle;
        string uploader = GetString(element, "uploader");
        if (uploader.Length == 0)
            uploader = fallbackUploader;

        string? track = GetStringOrNull(element, "track");
        string? artist = GetStringOrNull(element, "artist")
            ?? GetStringOrNull(element, "artists");

        string? url = GetStringOrNull(element, "webpage_url");
        if (url is null)
        {
            string flatUrl = GetString(element, "url");
            if (flatUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                url = flatUrl;
        }

        return new MediaEntry(id, title, uploader, track, artist, url);
    }

    /// <summary>
    /// yt-dlp の stderr から項目単位のエラー行を拾い、
    /// 取得できなかった動画の URL とタイトルを組み立てる。
    /// </summary>
    private static List<DownloadFailure> CollectFailedEntries(
        string stderr,
        IReadOnlyList<MediaEntry> entries,
        bool isPlaylist,
        string playlistId,
        string? playlistTitle,
        string playlistUrl)
    {
        var failures = new List<DownloadFailure>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in ErrorEntryPattern.Matches(stderr))
        {
            string id = match.Groups["id"].Value;
            if (id.Length == 0 || !seen.Add(id))
                continue;

            string extractor = match.Groups["extractor"].Value;
            string reason = match.Groups["reason"].Value.Trim();
            MediaEntry? entry = entries.FirstOrDefault(
                candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));

            string url;
            string? title;
            if (entry is not null)
            {
                url = entry.Url ?? WatchUrl(entry.Id);
                title = entry.Title;
            }
            else if (isPlaylist
                && string.Equals(id, playlistId, StringComparison.Ordinal))
            {
                url = playlistUrl;
                title = playlistTitle;
            }
            else if (extractor.StartsWith("youtube", StringComparison.OrdinalIgnoreCase))
            {
                url = WatchUrl(id);
                title = null;
            }
            else
            {
                url = playlistUrl;
                title = null;
            }

            failures.Add(new DownloadFailure(url, title, reason));
        }

        return failures;
    }

    /// <summary>
    /// ダウンロード実行後の stderr から失敗項目を request に記録する。
    /// </summary>
    private static void RecordDownloadFailures(
        DownloadRequest request,
        ExtractionResult extraction,
        string stderr,
        bool failed)
    {
        List<DownloadFailure> failures = CollectFailedEntries(
            stderr,
            extraction.Entries,
            extraction.IsPlaylist,
            extraction.Id,
            extraction.Title,
            request.Url);

        foreach (DownloadFailure failure in failures)
        {
            if (request.AddFailure(failure.Url, failure.Title, failure.Reason))
            {
                AppLogger.Warn(
                    $"取得できなかった項目: {failure.Url}: {failure.Reason}");
            }
        }

        // 個別の動画を特定できないエラーでも、失敗があったことは記録する。
        if (failed && failures.Count == 0 && !request.HasFailures)
        {
            request.AddFailure(
                request.Url,
                extraction.Title,
                "yt-dlp がエラーで終了しました");
            AppLogger.Warn(
                $"ダウンロードに失敗しました: {request.Url} " +
                "(詳細はログを確認してください)");
        }
    }

    private static string WatchUrl(string id) =>
        $"https://www.youtube.com/watch?v={Uri.EscapeDataString(id)}";

    private async Task<string> PostProcessAudioAsync(
        DownloadRequest request,
        string file,
        MediaEntry entry,
        string? thumbnailFile,
        NamingDecision naming,
        QuarantinePlacement? placement,
        string? playlistTitle,
        string? playlistId,
        string? listDirectory,
        AppConfig config,
        CancellationToken ct)
    {
        string fileName = Path.GetFileName(file);
        string issueUrl = naming.SourceUrl ?? request.Url;
        string? genre = null;
        string genreStatus;
        string? genreReason = null;
        string lookupMode = "none";
        GenreLookupResult? lookup = null;

        if (!config.EmbedMetadata)
        {
            genreStatus = "disabled";
            AppLogger.Event(
                "genre.lookup.skipped",
                "メタデータ埋め込みが無効なためジャンル照合をスキップしました。",
                new
                {
                    enabled = config.GenreLookup,
                    embed_metadata = false,
                    lookup_mode = lookupMode,
                    video_id = naming.VideoId,
                    source_url = naming.SourceUrl,
                    original_title = naming.OriginalTitle,
                    uploader = naming.Uploader,
                    track = naming.Track,
                    artist = naming.Artist,
                    genre_status = genreStatus,
                    reason_code = "embed_metadata_disabled",
                });
        }
        else if (!config.GenreLookup)
        {
            genreStatus = "disabled";
            AppLogger.Event(
                "genre.lookup.skipped",
                "ジャンル照合が無効なためスキップしました。",
                new
                {
                    enabled = false,
                    lookup_mode = lookupMode,
                    video_id = naming.VideoId,
                    source_url = naming.SourceUrl,
                    original_title = naming.OriginalTitle,
                    uploader = naming.Uploader,
                    track = naming.Track,
                    artist = naming.Artist,
                    genre_status = genreStatus,
                    reason_code = "genre_lookup_disabled",
                });
        }
        else
        {
            // 命名が確定していれば track / artist で、確定していなければ
            // 原タイトル＋正規化 uploader で照合する（命名とは切り離す）。
            lookupMode = naming.IsOk ? "named" : "decoupled";
            AppLogger.Event(
                "genre.lookup.started",
                "MusicBrainzのジャンル照合を開始します。",
                new
                {
                    lookup_mode = lookupMode,
                    video_id = naming.VideoId,
                    source_url = naming.SourceUrl,
                    original_title = naming.OriginalTitle,
                    uploader = naming.Uploader,
                    track = naming.Track,
                    artist = naming.Artist,
                });
            lookup = naming.IsOk
                ? await _genreLookup
                    .LookupGenreAsync(naming.Track!, naming.Artist!, ct)
                    .ConfigureAwait(false)
                : await _genreLookup
                    .LookupGenreByTitleAsync(naming.OriginalTitle, naming.Uploader, ct)
                    .ConfigureAwait(false);
            genre = lookup.Genre?.Trim();
            // "Music" はジャンルとして意味を成さないため、取得できなかったものとして扱う。
            if (string.IsNullOrEmpty(genre)
                || string.Equals(genre, "Music", StringComparison.OrdinalIgnoreCase))
            {
                genre = null;
            }

            if (lookup.ReasonCode == "artist_unknown")
            {
                genreStatus = "not_applicable";
                genreReason = "artist_unknown";
                AppLogger.Event(
                    "genre.lookup.skipped",
                    "uploaderからアーティスト候補を作れないためジャンル照合をスキップしました。",
                    new
                    {
                        lookup_mode = lookupMode,
                        video_id = naming.VideoId,
                        source_url = naming.SourceUrl,
                        original_title = naming.OriginalTitle,
                        uploader = naming.Uploader,
                        track = naming.Track,
                        artist = naming.Artist,
                        artist_candidates = lookup.ArtistCandidates,
                        genre_status = genreStatus,
                        reason_code = genreReason,
                    });
            }
            else if (lookup.Failed)
            {
                genreStatus = "lookup_failed";
                genreReason = "genre_lookup_failed";
                AppLogger.Event(
                    "genre.lookup.failed",
                    "MusicBrainzのジャンル照合に失敗しました。",
                    new
                    {
                        lookup_mode = lookupMode,
                        video_id = naming.VideoId,
                        source_url = naming.SourceUrl,
                        original_title = naming.OriginalTitle,
                        uploader = naming.Uploader,
                        track = naming.Track,
                        artist = naming.Artist,
                        query = lookup.Query,
                        normalized_artist = lookup.NormalizedArtist,
                        artist_candidates = lookup.ArtistCandidates,
                        candidates_checked = lookup.CandidatesChecked,
                        found = false,
                        genre = (string?)null,
                        applied = false,
                        genre_status = genreStatus,
                        reason_code = genreReason,
                        exception_type = lookup.ExceptionType,
                        error = lookup.Error,
                    },
                    level: "WARN");
                // MusicBrainz への HTTP 問い合わせのネットワーク失敗は、
                // 照合失敗として片付けずオフライン中断として扱う。
                // 503 等の応答あり失敗は NetworkError=false のためここでは投げない。
                if (lookup.NetworkError)
                {
                    throw new OfflineException(
                        "ネットワークに接続できません。オフラインのためジャンル照合を中断しました。");
                }
            }
            else
            {
                genreStatus = genre is null ? "not_found" : "found";
                genreReason = genre is null ? "genre_not_found" : null;
                AppLogger.Event(
                    "genre.lookup.completed",
                    genre is null ? "ジャンルは見つかりませんでした。" : "ジャンルを取得しました。",
                    new
                    {
                        lookup_mode = lookupMode,
                        video_id = naming.VideoId,
                        source_url = naming.SourceUrl,
                        original_title = naming.OriginalTitle,
                        uploader = naming.Uploader,
                        track = naming.Track,
                        artist = naming.Artist,
                        query = lookup.Query,
                        normalized_artist = lookup.NormalizedArtist,
                        artist_candidates = lookup.ArtistCandidates,
                        candidates_checked = lookup.CandidatesChecked,
                        accepted_recording_id = lookup.AcceptedRecordingId,
                        accepted_title = lookup.AcceptedTitle,
                        accepted_artist = lookup.AcceptedArtist,
                        genre_source = lookup.GenreSource,
                        top_candidate = lookup.TopCandidate,
                        rejected_gate = lookup.RejectedGate,
                        found = genre is not null,
                        genre,
                        applied = false,
                        genre_status = genreStatus,
                        reason_code = genreReason,
                    });
            }
            // 隔離済みファイルのジャンルなしもトレイ issue に上げる。
            if (genre is null)
                IssueRecorder?.AddNoGenre(issueUrl, fileName);
        }

        string? hash = null;
        if (config.RecordAudioHash)
            hash = await CalculateAudioStreamHashAsync(file, config, request.DlId, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(hash))
            request.AudioStreamHashes[file] = hash;

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (config.EmbedMetadata)
        {
            if (naming.IsOk)
            {
                metadata["title"] = naming.Filename!;
                metadata["track"] = naming.Track!;
                metadata["artist"] = naming.Artist!;
                metadata["album_artist"] = "";
            }
            else
            {
                // yt-dlp が埋めた推測値を持ち越さず、取得できた値だけを残す。
                metadata["title"] = Path.GetFileNameWithoutExtension(file);
                metadata["track"] = naming.Track ?? "";
                // artist タグでも一覧の重複を除去する（ファイル名側は
                // NamingService.BuildAudioName で除去済み）。
                metadata["artist"] = naming.Artist is null
                    ? ""
                    : NamingService.DedupeArtists(naming.Artist);
                metadata["album_artist"] = "";
            }
            // yt-dlp --embed-metadata は YouTube categories の "Music" を
            // genre に書き得るため、未取得時は空文字で明示的に消す。
            metadata["genre"] = genre ?? "";
        }

        if (!string.IsNullOrEmpty(hash))
            metadata["AUDIO_STREAM_SHA256"] = hash;

        bool taggingSucceeded = metadata.Count == 0;
        if (metadata.Count == 0)
        {
            AppLogger.Event(
                "tagging.skipped",
                "埋め込む音声タグがありません。",
                new { file = fileName });
        }
        else
        {
            AppLogger.Event(
                "tagging.started",
                "音声タグの埋め込みを開始します。",
                new { stage = "ffmpeg_postprocess", file = fileName, fields = metadata.Keys.ToArray(), values = metadata });
            try
            {
                bool tagged = await EmbedAudioMetadataAsync(
                        file, metadata, config, request.DlId, ct)
                    .ConfigureAwait(false);
                taggingSucceeded = tagged;
                AppLogger.Event(
                    tagged ? "tagging.completed" : "tagging.failed",
                    tagged ? "音声タグの埋め込みが完了しました。" : "音声タグを埋め込めませんでした。",
                    new
                    {
                        stage = "ffmpeg_postprocess",
                        file = fileName,
                        fields = metadata.Keys.ToArray(),
                        values = metadata,
                        reason_code = tagged
                            ? null
                            : config.EmbedMetadata && genre is null
                                ? "genre_clear_failed"
                                : "tagging_failed",
                    },
                    level: tagged ? "INFO" : "WARN");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLogger.Event(
                    "tagging.failed",
                    "音声タグの埋め込み中にエラーが発生しました。",
                    new
                    {
                        stage = "ffmpeg_postprocess",
                        file = fileName,
                        exception_type = ex.GetType().FullName,
                        error = ex.Message,
                        reason_code = config.EmbedMetadata && genre is null
                            ? "genre_clear_failed"
                            : "tagging_failed",
                    },
                    level: "ERROR");
            }
        }

        bool genreClearFailed = config.EmbedMetadata
            && genre is null
            && !taggingSucceeded;
        if (config.EmbedMetadata && config.GenreLookup)
        {
            AppLogger.Event(
                "genre.applied",
                "ジャンルタグの適用結果を記録します。",
                new
                {
                    lookup_mode = lookupMode,
                    video_id = naming.VideoId,
                    source_url = naming.SourceUrl,
                    original_title = naming.OriginalTitle,
                    uploader = naming.Uploader,
                    track = naming.Track,
                    artist = naming.Artist,
                    genre,
                    genre_source = lookup?.GenreSource,
                    accepted_recording_id = lookup?.AcceptedRecordingId,
                    applied = taggingSucceeded,
                    genre_status = genreStatus,
                    reason_code = genreClearFailed ? "genre_clear_failed" : genreReason,
                },
                level: genreClearFailed ? "ERROR" : "INFO");
        }

        if (config.EmbedAlbumArt && config.AudioFormat == "mp3")
        {
            await EnsureJacketAsync(
                file, thumbnailFile, entry.Id, config, request.DlId, ct).ConfigureAwait(false);
        }

        // 最終ファイルの実タグを ffprobe で検証する。Music／カテゴリ名が
        // 残っていたら後処理失敗と同等に扱い、通常ライブラリへ置かない。
        string? residualGenre = null;
        bool genreResidual = false;
        bool genreVerificationFailed = false;
        if (config.EmbedMetadata || config.AudioFormat == "mp3")
        {
            (string? tagGenre, bool verified, string? verifyError, bool probeUnavailable) =
                await VerifyGenreTagAsync(file, config, request.DlId, ct).ConfigureAwait(false);
            if (probeUnavailable)
            {
                AppLogger.Event(
                    "genre.verification.skipped",
                    "ffprobeを実行できないためジャンルタグ検証をスキップしました。",
                    new
                    {
                        file = fileName,
                        video_id = naming.VideoId,
                        error = verifyError,
                        reason_code = "ffprobe_unavailable",
                    },
                    level: "WARN");
            }
            else if (!verified)
            {
                genreVerificationFailed = true;
                AppLogger.Event(
                    "genre.verification.failed",
                    "ジャンルタグの検証に失敗しました。",
                    new
                    {
                        file = fileName,
                        video_id = naming.VideoId,
                        expected_genre = genre,
                        error = verifyError,
                        reason_code = GenreTagVerification.ReasonVerificationFailed,
                    },
                    level: "ERROR");
            }
            else
            {
                residualGenre = tagGenre;
                genreResidual = GenreTagVerification.IsResidual(tagGenre, genre);
                AppLogger.Event(
                    genreResidual ? "genre.verification.residual" : "genre.verification.completed",
                    genreResidual
                        ? "ジャンルタグに残存値が見つかりました。"
                        : "ジャンルタグの検証が完了しました。",
                    new
                    {
                        file = fileName,
                        video_id = naming.VideoId,
                        tag_genre = tagGenre,
                        expected_genre = genre,
                        is_category_name = GenreTagVerification.IsCategoryName(tagGenre),
                        genre_status = genreStatus,
                        reason_code = genreResidual
                            ? GenreTagVerification.ReasonGenreResidual
                            : null,
                    },
                    level: genreResidual ? "ERROR" : "INFO");
            }
            if (genreResidual || genreVerificationFailed)
                IssueRecorder?.AddNoGenre(issueUrl, fileName);
        }

        if (placement is not null)
        {
            placement.Manifest.Genre = genre;
            placement.Manifest.GenreStatus = genreStatus;
            placement.Manifest.GenreSource = genre is null ? null : lookup?.GenreSource;
            placement.Manifest.GenreRecordingId = lookup?.AcceptedRecordingId;
            if (genreResidual
                && !placement.Manifest.Reasons.Contains(GenreTagVerification.ReasonGenreResidual))
            {
                placement.Manifest.Reasons.Add(GenreTagVerification.ReasonGenreResidual);
            }
            if (genreVerificationFailed
                && !placement.Manifest.Reasons.Contains(GenreTagVerification.ReasonVerificationFailed))
            {
                placement.Manifest.Reasons.Add(GenreTagVerification.ReasonVerificationFailed);
            }
            if (!string.IsNullOrEmpty(hash))
                placement.Manifest.AudioStreamSha256 = hash;
            try
            {
                QuarantineService.WriteManifestAtomic(
                    placement.ManifestPath,
                    placement.Manifest);
                AppLogger.Event(
                    "quarantine.manifest_updated",
                    "隔離 manifest を更新しました。",
                    new
                    {
                        item_id = placement.Manifest.ItemId,
                        current_file = placement.Manifest.CurrentFile,
                        manifest_file = Path.GetFileName(placement.ManifestPath),
                        genre,
                        genre_status = genreStatus,
                        genre_source = placement.Manifest.GenreSource,
                        genre_recording_id = placement.Manifest.GenreRecordingId,
                        residual_genre = genreResidual ? residualGenre : null,
                        audio_stream_sha256 = hash,
                    });
            }
            catch (Exception ex)
            {
                AppLogger.Event(
                    "quarantine.manifest_failed",
                    "隔離 manifest の更新に失敗しました。",
                    new
                    {
                        item_id = placement.Manifest.ItemId,
                        video_id = placement.Manifest.VideoId,
                        source_url = placement.Manifest.SourceUrl,
                        original_title = placement.Manifest.OriginalTitle,
                        uploader = placement.Manifest.Uploader,
                        track = placement.Manifest.Track,
                        artist = placement.Manifest.Artist,
                        status = placement.Manifest.Status,
                        reasons = placement.Manifest.Reasons,
                        current_file = placement.Manifest.CurrentFile,
                        genre,
                        genre_status = genreStatus,
                        genre_source = placement.Manifest.GenreSource,
                        genre_recording_id = placement.Manifest.GenreRecordingId,
                        audio_stream_sha256 = hash,
                        exception_type = ex.GetType().FullName,
                        error = ex.Message,
                    },
                    level: "ERROR");
                request.AddFailure(
                    naming.SourceUrl ?? request.Url,
                    naming.OriginalTitle,
                    $"隔離 manifest の更新に失敗しました: {ex.Message}");
            }
            if (genreResidual || genreVerificationFailed)
            {
                request.AddFailure(
                    issueUrl,
                    naming.OriginalTitle,
                    genreResidual
                        ? $"ジャンルタグに残存値があります: {residualGenre}"
                        : "ジャンルタグの検証に失敗しました");
            }
            return file;
        }

        bool quarantineGenre = naming.IsOk
            && (genreResidual
                || genreVerificationFailed
                || (config.EmbedMetadata
                    && genre is null
                    && (genreClearFailed
                        || (config.GenreLookup
                            && config.QuarantineGenreNotFound
                            && genreReason is not null))));
        if (!quarantineGenre)
            return file;

        var quarantineReasons = new List<string>();
        if (genreReason is not null)
            quarantineReasons.Add(genreReason);
        if (genreClearFailed)
            quarantineReasons.Add("genre_clear_failed");
        if (genreResidual)
            quarantineReasons.Add(GenreTagVerification.ReasonGenreResidual);
        if (genreVerificationFailed)
            quarantineReasons.Add(GenreTagVerification.ReasonVerificationFailed);

        var genreManifest = new QuarantineManifest
        {
            DlId = request.DlId,
            VideoId = naming.VideoId,
            SourceUrl = naming.SourceUrl,
            OriginalTitle = naming.OriginalTitle,
            Uploader = naming.Uploader,
            Track = naming.Track,
            Artist = naming.Artist,
            Status = NamingService.StatusNeedsReview,
            Reasons = quarantineReasons,
            PlaylistTitle = playlistTitle,
            PlaylistId = playlistId,
            Genre = genre,
            GenreStatus = genreStatus,
            GenreSource = genre is null ? null : lookup?.GenreSource,
            GenreRecordingId = lookup?.AcceptedRecordingId,
            AudioStreamSha256 = hash,
        };
        try
        {
            QuarantinePlacement genrePlacement = QuarantineService.Place(
                file,
                config.DownloadDir,
                Path.GetFileName(file),
                genreManifest,
                listDirectory: listDirectory);
            AppLogger.Event(
                "quarantine.placed",
                "ジャンル後処理のため音声ファイルを隔離しました。",
                new
                {
                    dl_id = request.DlId,
                    item_id = genreManifest.ItemId,
                    video_id = genreManifest.VideoId,
                    source_url = genreManifest.SourceUrl,
                    original_title = genreManifest.OriginalTitle,
                    uploader = genreManifest.Uploader,
                    track = genreManifest.Track,
                    artist = genreManifest.Artist,
                    status = genreManifest.Status,
                    reasons = genreManifest.Reasons,
                    current_file = genreManifest.CurrentFile,
                    manifest_file = Path.GetFileName(genrePlacement.ManifestPath),
                    playlist_title = genreManifest.PlaylistTitle,
                    playlist_id = genreManifest.PlaylistId,
                    genre = genreManifest.Genre,
                    genre_status = genreManifest.GenreStatus,
                    genre_source = genreManifest.GenreSource,
                    genre_recording_id = genreManifest.GenreRecordingId,
                    residual_genre = genreResidual ? residualGenre : null,
                    audio_stream_sha256 = hash,
                },
                level: "WARN");
            return genrePlacement.FilePath;
        }
        catch (QuarantineManifestException ex)
        {
            AppLogger.Event(
                "quarantine.manifest_failed",
                "ジャンル隔離ファイルは移動しましたが manifest を書き込めませんでした。",
                new
                {
                    dl_id = request.DlId,
                    item_id = genreManifest.ItemId,
                    video_id = genreManifest.VideoId,
                    source_url = genreManifest.SourceUrl,
                    original_title = genreManifest.OriginalTitle,
                    uploader = genreManifest.Uploader,
                    track = genreManifest.Track,
                    artist = genreManifest.Artist,
                    status = genreManifest.Status,
                    reasons = genreManifest.Reasons,
                    current_file = genreManifest.CurrentFile,
                    manifest_file = Path.GetFileName(ex.Placement.ManifestPath),
                    playlist_title = genreManifest.PlaylistTitle,
                    playlist_id = genreManifest.PlaylistId,
                    genre = genreManifest.Genre,
                    genre_status = genreManifest.GenreStatus,
                    genre_source = genreManifest.GenreSource,
                    genre_recording_id = genreManifest.GenreRecordingId,
                    residual_genre = genreResidual ? residualGenre : null,
                    audio_stream_sha256 = hash,
                    exception_type = ex.GetType().FullName,
                    error = ex.Message,
                    reason_code = "quarantine_manifest_failed",
                },
                level: "ERROR");
            request.AddFailure(
                naming.SourceUrl ?? request.Url,
                naming.OriginalTitle,
                $"ジャンル隔離 manifest の書き込みに失敗しました: {ex.Message}");
            return ex.Placement.FilePath;
        }
        catch (Exception ex)
        {
            AppLogger.Event(
                "quarantine.failed",
                "ジャンル後処理ファイルの隔離に失敗しました。",
                new
                {
                    dl_id = request.DlId,
                    item_id = genreManifest.ItemId,
                    video_id = genreManifest.VideoId,
                    source_url = genreManifest.SourceUrl,
                    original_title = genreManifest.OriginalTitle,
                    uploader = genreManifest.Uploader,
                    track = genreManifest.Track,
                    artist = genreManifest.Artist,
                    status = genreManifest.Status,
                    reasons = genreManifest.Reasons,
                    current_file = file,
                    playlist_title = genreManifest.PlaylistTitle,
                    playlist_id = genreManifest.PlaylistId,
                    genre = genreManifest.Genre,
                    genre_status = genreManifest.GenreStatus,
                    genre_source = genreManifest.GenreSource,
                    genre_recording_id = genreManifest.GenreRecordingId,
                    residual_genre = genreResidual ? residualGenre : null,
                    audio_stream_sha256 = hash,
                    exception_type = ex.GetType().FullName,
                    error = ex.Message,
                },
                level: "ERROR");
            request.AddFailure(
                naming.SourceUrl ?? request.Url,
                naming.OriginalTitle,
                $"ジャンル後処理ファイルの隔離に失敗しました: {ex.Message}");
            return file;
        }
    }

    private static async Task<(
        string? TagGenre,
        bool Verified,
        string? Error,
        bool ProbeUnavailable)> VerifyGenreTagAsync(
        string file,
        AppConfig config,
        string dlId,
        CancellationToken ct)
    {
        string ffprobe = ResolveFfprobe(config);
        ProcessResult result;
        try
        {
            result = await RunProcessAsync(ffprobe,
                new[] { "-v", "error", "-show_entries", "format_tags=genre",
                    "-of", "json", file },
                null, ct, dlId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception
                                   || ex.InnerException is Win32Exception)
        {
            // ffprobe 自体が無い環境では検証不能として扱い、隔離はしない。
            return (null, false, ex.Message, true);
        }
        catch (Exception ex)
        {
            return (null, false, ex.Message, false);
        }

        if (result.ExitCode != 0)
            return (null, false, Tail(result.Stderr, 800), false);
        try
        {
            return (GenreTagVerification.ParseFfprobeGenre(result.Stdout), true, null, false);
        }
        catch (JsonException ex)
        {
            return (null, false, ex.Message, false);
        }
    }

    private static async Task<string?> CalculateAudioStreamHashAsync(
        string file,
        AppConfig config,
        string dlId,
        CancellationToken ct)
    {
        string? ffmpeg = ResolveFfmpeg(config);
        if (ffmpeg is null)
            return null;

        var arguments = new List<string>
        {
            "-v", "error",
            "-i", file,
            "-map", "0:a:0",
            "-f", "streamhash",
            "-hash", "sha256",
            "-",
        };

        ProcessResult result = await RunProcessAsync(ffmpeg, arguments, null, ct, dlId)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            AppLogger.Warn(
                $"音声ストリームハッシュの計算に失敗しました: {file}: " +
                Tail(result.Stderr, 1000));
            return null;
        }

        Match match = StreamHashPattern.Match(result.Stdout);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static async Task<bool> EmbedAudioMetadataAsync(
        string file,
        IReadOnlyDictionary<string, string> metadata,
        AppConfig config,
        string dlId,
        CancellationToken ct)
    {
        string? ffmpeg = ResolveFfmpeg(config);
        if (ffmpeg is null)
            return false;

        string directory = Path.GetDirectoryName(file) ?? ".";
        string temporary = Path.Combine(
            directory,
            Path.GetRandomFileName() + Path.GetExtension(file));

        var arguments = new List<string>
        {
            "-v", "error",
            "-i", file,
            "-map", "0",
            "-codec", "copy",
        };

        foreach ((string key, string value) in metadata)
        {
            arguments.Add("-metadata");
            arguments.Add($"{key}={value.ReplaceLineEndings(" ")}");
        }

        arguments.Add("-y");
        arguments.Add(temporary);

        try
        {
            ProcessResult result = await RunProcessAsync(ffmpeg, arguments, null, ct, dlId)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                AppLogger.Warn(
                    $"音声メタデータの埋め込みに失敗しました: {file}: " +
                    Tail(result.Stderr, 1000), dlId);
                return false;
            }

            File.Move(temporary, file, overwrite: true);
            return true;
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
                // ignore cleanup errors
            }
        }
    }

    private static readonly HashSet<string> ThumbnailExtensions = new(
        new[] { ".jpg", ".jpeg", ".webp", ".png" }, StringComparer.OrdinalIgnoreCase);

    private sealed record ThumbnailFingerprint(long Length, long LastWriteUtcTicks, string? Sha256);

    private static Dictionary<string, ThumbnailFingerprint> SnapshotThumbnailFiles(
        string directory, bool hashContents)
    {
        var snapshot = new Dictionary<string, ThumbnailFingerprint>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(directory))
            return snapshot;

        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            if (!ThumbnailExtensions.Contains(Path.GetExtension(file)))
                continue;
            try
            {
                var info = new FileInfo(file);
                string? sha256 = hashContents
                    ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))
                    : null;
                snapshot[Path.GetFullPath(file)] = new ThumbnailFingerprint(
                    info.Length, info.LastWriteTimeUtc.Ticks, sha256);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return snapshot;
    }

    private static List<string> FindNewThumbnailFiles(
        string directory,
        Dictionary<string, ThumbnailFingerprint> preexisting,
        bool compareContentHash)
    {
        var changed = new List<string>();
        if (!Directory.Exists(directory))
            return changed;

        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            if (!ThumbnailExtensions.Contains(Path.GetExtension(file)))
                continue;
            string fullPath = Path.GetFullPath(file);
            try
            {
                var info = new FileInfo(fullPath);
                if (!preexisting.TryGetValue(fullPath, out ThumbnailFingerprint? previous))
                {
                    changed.Add(fullPath);
                    continue;
                }

                // The regular output directory is metadata-gated: unrelated image
                // contents are never read. A changed size or write timestamp is
                // sufficient evidence that yt-dlp touched this candidate during
                // this request. The isolated per-request directory may additionally
                // compare hashes because it contains only this request's thumbnails.
                bool metadataChanged = previous.Length != info.Length
                    || previous.LastWriteUtcTicks != info.LastWriteTimeUtc.Ticks;
                if (!metadataChanged)
                    continue;

                if (compareContentHash && previous.Sha256 is not null)
                {
                    string currentHash = Convert.ToHexString(
                        SHA256.HashData(File.ReadAllBytes(fullPath)));
                    if (string.Equals(previous.Sha256, currentHash, StringComparison.Ordinal))
                        continue;
                }

                changed.Add(fullPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return changed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? FindThumbnailForMedia(
        string mediaFile, IReadOnlyCollection<string> ownedFiles,
        bool allowSingleFileFallback)
    {
        string stem = Path.GetFileNameWithoutExtension(mediaFile);
        string? exact = ownedFiles.FirstOrDefault(file =>
            string.Equals(Path.GetFileNameWithoutExtension(file), stem, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        return allowSingleFileFallback && ownedFiles.Count == 1 ? ownedFiles.First() : null;
    }

    private static int CleanupEmbedThumbnails(
        IEnumerable<string> ownedFiles, string? ownedDirectory = null)
    {
        int deleted = 0;
        foreach (string file in ownedFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    deleted++;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"サムネイルの削除に失敗しました: {file}: {ex.Message}");
            }
        }
        if (!string.IsNullOrWhiteSpace(ownedDirectory) && Directory.Exists(ownedDirectory))
        {
            try
            {
                Directory.Delete(ownedDirectory);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"一時サムネイルフォルダの削除に失敗しました: {ownedDirectory}: {ex.Message}");
            }
        }
        return deleted;
    }

    private static async Task EnsureJacketAsync(
        string audioFile,
        string? thumbnailFile,
        string videoId,
        AppConfig config,
        string dlId,
        CancellationToken ct)
    {
        string fileName = Path.GetFileName(audioFile);
        (bool? HasPicture, string? Error) initial = await VerifyAttachedPictureAsync(
            audioFile, config, dlId, ct).ConfigureAwait(false);
        if (initial.HasPicture == true)
        {
            AppLogger.Event("jacket.verified", "最終MP3のAPICフレームを確認しました。",
                new { file = fileName, video_id = videoId, result = "present", reason_code = "already_embedded" });
            return;
        }

        string? reason = initial.HasPicture is null ? "verification_failed" : null;
        if (initial.HasPicture is null)
            AppLogger.Warn($"APIC検証に失敗しました: {fileName}: {initial.Error}", dlId);

        if (string.IsNullOrWhiteSpace(thumbnailFile) || !File.Exists(thumbnailFile))
        {
            reason ??= "thumbnail_unavailable";
            AppLogger.Event("jacket.missing", "ジャケ写を埋め込めませんでした。",
                new { file = fileName, video_id = videoId, result = "missing", reason_code = reason });
            return;
        }

        string? ffmpeg = ResolveFfmpeg(config);
        if (ffmpeg is null)
        {
            AppLogger.Event("jacket.missing", "ジャケ写を埋め込めませんでした。",
                new { file = fileName, video_id = videoId, result = "missing", reason_code = "embed_failed" });
            return;
        }

        string directory = Path.GetDirectoryName(audioFile) ?? ".";
        string? convertedJpeg = null;
        string imageForEmbedding = thumbnailFile;
        try
        {
            if (!Path.GetExtension(thumbnailFile).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                && !Path.GetExtension(thumbnailFile).Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                convertedJpeg = Path.Combine(directory, Path.GetRandomFileName() + ".jpg");
                ProcessResult conversion = await RunProcessAsync(ffmpeg,
                    new[] { "-v", "error", "-i", thumbnailFile, "-frames:v", "1", "-q:v", "2", "-y", convertedJpeg },
                    null, ct, dlId).ConfigureAwait(false);
                if (conversion.ExitCode != 0 || !File.Exists(convertedJpeg))
                {
                    AppLogger.Event("jacket.missing", "サムネイル画像をJPEGへ変換できませんでした。",
                        new { file = fileName, video_id = videoId, result = "missing", reason_code = "unsupported_format" },
                        level: "WARN");
                    return;
                }
                imageForEmbedding = convertedJpeg;
            }

            string temporary = Path.Combine(directory, Path.GetRandomFileName() + Path.GetExtension(audioFile));
            try
            {
                ProcessResult embed = await RunProcessAsync(ffmpeg,
                    new[]
                    {
                        "-v", "error", "-i", audioFile, "-i", imageForEmbedding,
                        "-map", "0:a:0", "-map", "1:v:0", "-map_metadata", "0", "-map_chapters", "0",
                        "-c", "copy", "-id3v2_version", "3", "-disposition:v:0", "attached_pic",
                        "-metadata:s:v", "title=Album cover", "-metadata:s:v", "comment=Cover (front)",
                        "-y", temporary
                    }, null, ct, dlId).ConfigureAwait(false);
                if (embed.ExitCode == 0 && File.Exists(temporary))
                    File.Move(temporary, audioFile, overwrite: true);
                else
                    AppLogger.Warn($"ジャケ写のリカバリ埋め込みに失敗しました: {fileName}: {Tail(embed.Stderr, 800)}", dlId);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"ジャケ写のリカバリ処理に失敗しました: {fileName}: {ex.Message}", dlId);
        }
        finally
        {
            if (convertedJpeg is not null && File.Exists(convertedJpeg))
                File.Delete(convertedJpeg);
        }

        (bool? HasPicture, string? Error) final = await VerifyAttachedPictureAsync(
            audioFile, config, dlId, ct).ConfigureAwait(false);
        if (final.HasPicture == true)
        {
            AppLogger.Event("jacket.verified", "最終MP3のAPICフレームを確認しました。",
                new { file = fileName, video_id = videoId, result = "present", reason_code = "recovery_embedded" });
        }
        else
        {
            string reasonCode = final.HasPicture is null ? "verification_failed" : "embed_failed";
            AppLogger.Event("jacket.missing", "最終MP3にAPICフレームがありません。",
                new { file = fileName, video_id = videoId, result = "missing", reason_code = reasonCode });
        }
    }

    private static async Task<(bool? HasPicture, string? Error)> VerifyAttachedPictureAsync(
        string audioFile, AppConfig config, string dlId, CancellationToken ct)
    {
        string ffprobe = ResolveFfprobe(config);
        ProcessResult result;
        try
        {
            result = await RunProcessAsync(ffprobe,
                new[] { "-v", "error", "-select_streams", "v", "-show_entries",
                    "stream_disposition=attached_pic", "-of", "json", audioFile },
                null, ct, dlId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (null, ex.Message); }

        if (result.ExitCode != 0)
            return (null, Tail(result.Stderr, 800));
        try
        {
            using JsonDocument document = JsonDocument.Parse(result.Stdout);
            if (!document.RootElement.TryGetProperty("streams", out JsonElement streams))
                return (false, null);
            foreach (JsonElement stream in streams.EnumerateArray())
            {
                if (stream.TryGetProperty("disposition", out JsonElement disposition)
                    && disposition.TryGetProperty("attached_pic", out JsonElement attached)
                    && attached.GetInt32() == 1)
                    return (true, null);
            }
            return (false, null);
        }
        catch (JsonException ex) { return (null, ex.Message); }
    }

    private static string ResolveFfprobe(AppConfig config)
    {
        string value = config.FfmpegLocation;
        if (Directory.Exists(value))
        {
            string candidate = Path.Combine(value, "ffprobe.exe");
            if (File.Exists(candidate)) return candidate;
            candidate = Path.Combine(value, "ffprobe");
            if (File.Exists(candidate)) return candidate;
            return "ffprobe";
        }
        if (File.Exists(value))
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(value));
            string candidate = Path.Combine(directory ?? ".", OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
            if (File.Exists(candidate)) return candidate;
        }
        return "ffprobe";
    }

    private static (string? PlaylistItem, string DownloadUrl) ResolvePlaylistItemSelection(
        string url)
    {
        Uri uri;
        List<KeyValuePair<string, string>> query;
        try
        {
            uri = new Uri(url);
            query = ParseQueryPairs(uri.Query);
        }
        catch
        {
            return (null, url);
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> pair in query)
            values[pair.Key] = pair.Value;

        if (!values.TryGetValue("v", out string? videoId)
            || string.IsNullOrEmpty(videoId)
            || !values.TryGetValue("list", out string? listId)
            || string.IsNullOrEmpty(listId))
        {
            return (null, url);
        }

        if (IsYouTubeMusicWatchUrl(uri))
        {
            AppLogger.Info(
                "YouTube Music の視聴URLが指定されたため、" +
                "v で指定された1曲のみダウンロードします。");
            return (null, SingleVideoUrl(url));
        }

        List<string> indexValues = query
            .Where(pair => pair.Key.Equals("index", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value)
            .ToList();

        if (indexValues.Count == 0)
            return (null, url);

        if (indexValues.Count != 1)
        {
            AppLogger.Warn(
                $"プレイリストの index が複数指定されています: " +
                $"{string.Join(",", indexValues)}。単体動画としてダウンロードします。");
            return (null, SingleVideoUrl(url));
        }

        string index = indexValues[0];
        if (!int.TryParse(index, out int parsed) || parsed < 1)
        {
            AppLogger.Warn(
                $"プレイリストの index が不正です: {index}。" +
                "単体動画としてダウンロードします。");
            return (null, SingleVideoUrl(url));
        }

        return (index, url);
    }

    private static List<KeyValuePair<string, string>> ParseQueryPairs(string query)
    {
        var result = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrEmpty(query))
            return result;

        foreach (string part in query.TrimStart('?')
                     .Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = part.IndexOf('=');
            string key = equals >= 0 ? part[..equals] : part;
            string value = equals >= 0 ? part[(equals + 1)..] : "";
            result.Add(new KeyValuePair<string, string>(
                Uri.UnescapeDataString(key),
                Uri.UnescapeDataString(value)));
        }

        return result;
    }

    private static string SingleVideoUrl(string url)
    {
        var uri = new Uri(url);
        List<KeyValuePair<string, string>> pairs = ParseQueryPairs(uri.Query)
            .Where(pair => !pair.Key.Equals("list", StringComparison.OrdinalIgnoreCase)
                && !pair.Key.Equals("index", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var builder = new UriBuilder(uri)
        {
            Query = string.Join(
                "&",
                pairs.Select(pair =>
                    $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}")),
        };
        return builder.Uri.ToString();
    }

    private static bool IsYouTubeMusicWatchUrl(Uri uri)
    {
        string host = uri.Host.ToLowerInvariant();
        bool isMusicHost = host == "music.youtube.com"
            || host.EndsWith(".music.youtube.com", StringComparison.Ordinal);
        return isMusicHost
            && uri.AbsolutePath.TrimEnd('/').EndsWith("/watch", StringComparison.OrdinalIgnoreCase);
    }

    public static string? VideoIdFromUrl(string url)
    {
        Match match = Regex.Match(url, @"[?&]v=([^&#]+)");
        if (match.Success)
            return Uri.UnescapeDataString(match.Groups[1].Value);

        try
        {
            var uri = new Uri(url);
            if (uri.Host.EndsWith("youtu.be", StringComparison.OrdinalIgnoreCase))
            {
                string id = uri.AbsolutePath.Trim('/');
                return id.Length > 0 ? id : null;
            }
        }
        catch
        {
            // ignore invalid URLs
        }

        return null;
    }

    private static string VideoIdFromFileName(string file)
    {
        Match match = Regex.Match(
            Path.GetFileNameWithoutExtension(file),
            @"\[([^\]]+)\]\s*$");
        return match.Success ? match.Groups[1].Value : "";
    }

    private static string MoveDownloadedFile(string file, string target)
    {
        if (string.Equals(
                Path.GetFullPath(file),
                Path.GetFullPath(target),
                StringComparison.OrdinalIgnoreCase))
        {
            return file;
        }

        string moved = QuarantineService.MoveToUniquePath(file, target);
        AppLogger.Info(
            $"ファイル名を変更しました: {Path.GetFileName(file)} -> " +
            $"{Path.GetFileName(moved)}");
        AppLogger.Event(
            "naming.renamed",
            "ダウンロードファイルの名前を変更しました。",
            new { old_name = Path.GetFileName(file), new_name = Path.GetFileName(moved) });
        return moved;
    }



    private static List<string> FindSidecarFiles(string mediaFile)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(mediaFile)) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(mediaFile);
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp",
            ".srt", ".vtt", ".ass", ".ssa", ".lrc", ".json",
        };
        try
        {
            return Directory.EnumerateFiles(directory)
                .Where(path =>
                {
                    string name = Path.GetFileName(path);
                    return name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)
                        && extensions.Contains(Path.GetExtension(path))
                        && !string.Equals(path, mediaFile, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string? MoveSidecarFiles(
        DownloadRequest request,
        IReadOnlyList<string> sidecarFiles,
        string originalFile,
        string finalFile,
        string? thumbnailFile)
    {
        string originalStem = Path.GetFileNameWithoutExtension(originalFile);
        string finalDirectory = Path.GetDirectoryName(Path.GetFullPath(finalFile)) ?? ".";
        string finalStem = Path.GetFileNameWithoutExtension(finalFile);
        foreach (string sidecar in sidecarFiles)
        {
            if (!File.Exists(sidecar))
                continue;
            string name = Path.GetFileName(sidecar);
            string suffix = name[originalStem.Length..];
            string target = Path.Combine(finalDirectory, finalStem + suffix);
            try
            {
                string moved = QuarantineService.MoveToUniquePath(sidecar, target);
                if (thumbnailFile is not null
                    && string.Equals(
                        Path.GetFullPath(thumbnailFile),
                        Path.GetFullPath(sidecar),
                        StringComparison.OrdinalIgnoreCase))
                {
                    thumbnailFile = moved;
                }
                AppLogger.Event(
                    "sidecar.moved",
                    "サイドカーファイルを本体に追随させました。",
                    new { old_name = name, new_name = Path.GetFileName(moved) });
            }
            catch (Exception ex)
            {
                AppLogger.Event(
                    "sidecar.move_failed",
                    "サイドカーファイルの移動に失敗しました。",
                    new { file = name, error = ex.Message },
                    level: "WARN");
                request.AddFailure(
                    request.Url,
                    Path.GetFileName(finalFile),
                    $"サイドカーファイルの移動に失敗しました: {name}: {ex.Message}");
            }
        }
        return thumbnailFile;
    }

    private static bool ArchiveContains(AppConfig config, string? videoId)
    {
        if (string.IsNullOrEmpty(videoId) || !File.Exists(config.ArchiveFile))
            return false;

        try
        {
            foreach (string line in File.ReadLines(config.ArchiveFile, Encoding.UTF8))
            {
                if (line.Trim().Equals($"youtube {videoId}", StringComparison.Ordinal))
                    return true;
            }
        }
        catch
        {
            // ignore archive read errors
        }

        return false;
    }

    private static string ResolveYtDlp(AppConfig config)
    {
        string value = string.IsNullOrWhiteSpace(config.YtDlpLocation)
            ? "yt-dlp"
            : config.YtDlpLocation;

        if (Path.IsPathRooted(value) || value.Contains('\\') || value.Contains('/'))
        {
            string full = Path.GetFullPath(value);
            if (File.Exists(full))
                return full;
        }

        string appCandidate = Path.Combine(AppContext.BaseDirectory, value);
        if (File.Exists(appCandidate))
            return appCandidate;
        if (File.Exists(appCandidate + ".exe"))
            return appCandidate + ".exe";

        return value;
    }

    private static string? ResolveFfmpeg(AppConfig config)
    {
        string value = config.FfmpegLocation;
        if (Directory.Exists(value))
        {
            string exe = Path.Combine(value, "ffmpeg.exe");
            if (File.Exists(exe))
                return exe;
            string noExtension = Path.Combine(value, "ffmpeg");
            if (File.Exists(noExtension))
                return noExtension;
            AppLogger.Warn($"ffmpegの配置先が存在しません: {value}");
            return "ffmpeg";
        }

        if (File.Exists(value))
            return value;

        if (!value.Contains('\\') && !value.Contains('/') && !Path.IsPathRooted(value))
            return value;

        AppLogger.Warn($"ffmpegの配置先が存在しません: {value}");
        return "ffmpeg";
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Action<DownloadProgress>? progressCallback,
        CancellationToken ct,
        string? dlId = null,
        IReadOnlyDictionary<string, string>? environment = null,
        bool stopOnBotCheck = false)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (environment is not null)
        {
            foreach ((string key, string value) in environment)
                startInfo.Environment[key] = value;
        }
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var files = new List<(string Id, string Path)>();
        int botCheckDetected = 0;

        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is null)
                return;

            stdout.AppendLine(eventArgs.Data);
            if (eventArgs.Data.StartsWith("FILE:", StringComparison.Ordinal))
            {
                string payload = eventArgs.Data[5..].Trim();
                int separator = payload.IndexOf('|');
                files.Add(separator >= 0
                    ? (payload[..separator].Trim(), payload[(separator + 1)..].Trim())
                    : ("", payload));
            }
            else if (eventArgs.Data.Contains("[download]", StringComparison.Ordinal)
                     && eventArgs.Data.Contains('%'))
            {
                // Progress is intentionally not logged line-by-line; keep the callback/UI update only.
                DownloadProgress? progress = ParseProgress(eventArgs.Data);
                if (progress is not null)
                    progressCallback?.Invoke(progress);
            }
        };

        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is null)
                return;

            stderr.AppendLine(eventArgs.Data);
            if (!string.IsNullOrWhiteSpace(eventArgs.Data))
                AppLogger.Event(
                    "process.stderr",
                    eventArgs.Data.Trim(),
                    level: "WARN",
                    dlId: dlId);

            // bot 判定が出た時点で yt-dlp を止める。プレイリストの残りや
            // 後続ジョブを叩き続けると判定を悪化させるため。
            // 完了済み項目は FILE: 行と archive に記録済みで、途中ファイルは
            // --continue で再開できる。呼び出し側が部分成功を後処理する。
            if (stopOnBotCheck
                && IsBotCheck(eventArgs.Data)
                && Interlocked.Exchange(ref botCheckDetected, 1) == 0)
            {
                AppLogger.Event(
                    "bot_check.detected",
                    "YouTube の bot 判定を検出しました。yt-dlp を停止します。",
                    level: "WARN",
                    dlId: dlId);
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort: the process may already have exited.
                }
            }
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"実行ファイルを起動できませんでした: {fileName}", ex);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
            catch
            {
                // Best effort: the process may already have exited.
            }

            throw;
        }

        process.WaitForExit();

        return new ProcessResult(
            process.ExitCode,
            stdout.ToString(),
            stderr.ToString(),
            files,
            botCheckDetected != 0);
    }

    private static string GetString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out JsonElement value))
            return "";

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.ToString(),
            _ => "",
        };
    }

    private static string? GetStringOrNull(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out JsonElement value))
            return null;

        if (value.ValueKind == JsonValueKind.String)
        {
            string text = value.GetString() ?? "";
            return text.Length > 0 ? text : null;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            string text = string.Join(
                ", ",
                value.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()));
            return text.Length > 0 ? text : null;
        }

        return null;
    }

    private static IReadOnlyList<string> FilterInfoArgs(IReadOnlyList<string> extraArgs)
    {
        IReadOnlyList<string> filtered = FilterExtraArgs(extraArgs);
        var result = new List<string>();
        for (int i = 0; i < filtered.Count; i++)
        {
            string token = filtered[i];
            string name = token.TrimStart('-');
            int equals = name.IndexOf('=');
            if (equals >= 0)
                name = name[..equals];

            if (NonJsonActions.Contains(name))
            {
                if (equals < 0 && i + 1 < filtered.Count
                    && !filtered[i + 1].StartsWith("-", StringComparison.Ordinal))
                {
                    i++;
                }
                continue;
            }

            result.Add(token);
        }
        return result;
    }

    private static DownloadProgress? ParseProgress(string line)
    {
        Match match = ProgressPattern.Match(line);
        if (!match.Success)
            return null;

        double? percent = double.TryParse(
            match.Groups["pct"].Value,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out double parsed)
                ? parsed
                : null;
        string speed = match.Groups["speed"].Success ? match.Groups["speed"].Value : "";
        string eta = match.Groups["eta"].Success ? match.Groups["eta"].Value : "";
        return new DownloadProgress(
            percent,
            speed.Length > 0 ? speed : null,
            eta.Length > 0 ? eta : null);
    }

    /// <summary>
    /// トレイ入力から渡された yt-dlp オプションのうち、内部的に
    /// 使用中で上書きすると動作が壊れるものだけを取り除く。
    /// </summary>
    private static IReadOnlyList<string> FilterExtraArgs(IReadOnlyList<string> extraArgs)
    {
        var result = new List<string>();
        for (int i = 0; i < extraArgs.Count; i++)
        {
            string token = extraArgs[i];
            if (IsReservedToken(token, out bool valueMayFollow))
            {
                if (valueMayFollow && i + 1 < extraArgs.Count
                    && !extraArgs[i + 1].StartsWith("-", StringComparison.Ordinal))
                {
                    i++;
                }
                AppLogger.Warn($"内部で使用するオプションは指定できないため除外しました: {token}");
                continue;
            }

            result.Add(token);
        }
        return result;
    }

    /// <summary>
    /// 内部オプションかどうかを、yt-dlp が受け付ける書き方まで含めて判定する。
    /// 長いオプションは省略形(--download-arch)、短いオプションは
    /// 値の連結(-ox)やまとめ書き(-xo)でも指定できる。
    /// </summary>
    private static bool IsReservedToken(string token, out bool valueMayFollow)
    {
        valueMayFollow = false;
        if (token.StartsWith("--", StringComparison.Ordinal))
        {
            string name = token[2..];
            int equals = name.IndexOf('=');
            if (equals >= 0)
                name = name[..equals];
            if (name.Length < 2)
                return false;

            valueMayFollow = equals < 0;
            return ReservedOptions.Any(reserved =>
                reserved.StartsWith(name, StringComparison.OrdinalIgnoreCase));
        }

        if (token.Length < 2 || token[0] != '-')
            return false;

        for (int i = 1; i < token.Length; i++)
        {
            char c = token[i];
            // -o(出力), -O(print), -P(paths), -J(dump-single-json)
            if (c is 'o' or 'O' or 'P' or 'J')
            {
                valueMayFollow = i == token.Length - 1 && c != 'J';
                return true;
            }
            // 値を取る短いオプション以降の文字は値なので調べない。
            if ("fSIrRNaup2t".Contains(c))
                return false;
        }
        return false;
    }

    private static bool HasCookieOption(IReadOnlyList<string> args)
    {
        foreach (string token in args)
        {
            string name = token.TrimStart('-');
            int equals = name.IndexOf('=');
            if (equals >= 0)
                name = name[..equals];
            if (name.Equals("cookies", StringComparison.OrdinalIgnoreCase)
                || name.Equals("cookies-from-browser", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// config の [portable]（deno / bgutil provider / plugin の portable 配置）を
    /// yt-dlp へ渡す。%APPDATA%・%USERPROFILE%・PATH に触らずに済ませるための指定で、
    /// 未設定の項目は渡さない（従来動作）。
    /// - deno: --js-runtimes deno:&lt;path&gt;（yt-dlp 本体の EJS 解決と、
    ///   bgutil plugin の script-deno provider の両方がこのパスを使う）
    /// - plugin: --plugin-dirs &lt;path&gt;
    /// - bgutil: --extractor-args youtubepot-bgutilscript:server_home=&lt;path&gt;
    ///   （bgutil plugin 2.0.2 の getpot_bgutil.py が
    ///   ie_key='youtubepot-bgutilscript' / key='server_home' で読む）
    /// - remote_components: --remote-components &lt;value&gt;（JS チャレンジ
    ///   ソルバー等。未設定かつ deno 設定ありなら "ejs:github" が既定。
    ///   空文字で無効化、値指定はその値。deno 未設定時は既定では渡さない）
    /// ExtraArgs で明示指定された項目は config 側を追加しない（二重指定回避）。
    /// パスの有無はここでは判定しない。存在しない場合の扱いは yt-dlp に委ねる。
    /// </summary>
    private static void AddPortableArguments(
        List<string> arguments,
        AppConfig config,
        IReadOnlyList<string> filteredExtraArgs)
    {
        if (!string.IsNullOrWhiteSpace(config.PortableDenoPath)
            && !HasOption(filteredExtraArgs, "js-runtimes"))
        {
            arguments.Add("--js-runtimes");
            arguments.Add($"deno:{config.PortableDenoPath}");
        }
        if (!string.IsNullOrWhiteSpace(config.PortablePluginDir)
            && !HasOption(filteredExtraArgs, "plugin-dirs"))
        {
            arguments.Add("--plugin-dirs");
            arguments.Add(config.PortablePluginDir);
        }
        if (!string.IsNullOrWhiteSpace(config.PortableBgutilServerHome)
            && !HasBgutilExtractorArg(filteredExtraArgs))
        {
            arguments.Add("--extractor-args");
            arguments.Add(
                $"youtubepot-bgutilscript:server_home={config.PortableBgutilServerHome}");
        }
        string? remoteComponents = ResolveRemoteComponents(config);
        if (remoteComponents is not null
            && !HasOption(filteredExtraArgs, "remote-components"))
        {
            arguments.Add("--remote-components");
            arguments.Add(remoteComponents);
        }
    }

    /// <summary>
    /// --remote-components に渡す値を決める。明示指定（空文字含む）が
    /// あればそれに従い、未設定の場合は deno 設定ありのときだけ
    /// JS チャレンジソルバー "ejs:github" を既定とする
    /// （JS ランタイムなしでは ejs が動かないため）。
    /// </summary>
    private static string? ResolveRemoteComponents(AppConfig config)
    {
        if (config.PortableRemoteComponents is { } specified)
            return string.IsNullOrWhiteSpace(specified) ? null : specified.Trim();
        return string.IsNullOrWhiteSpace(config.PortableDenoPath)
            ? null
            : "ejs:github";
    }

    /// <summary>
    /// ExtraArgs に bgutil script provider 向け extractor-args
    /// （youtubepot-bgutilscript:...）の明示指定があるか。
    /// 他の extractor 向け --extractor-args は併存できるため対象にしない。
    /// </summary>
    private static bool HasBgutilExtractorArg(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            string token = args[i];
            string? value = null;
            if (token.Equals("--extractor-args", StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Count)
            {
                value = args[i + 1];
            }
            else if (token.StartsWith(
                         "--extractor-args=", StringComparison.OrdinalIgnoreCase))
            {
                value = token["--extractor-args=".Length..];
            }
            if (value is not null
                && value.Contains(
                    "youtubepot-bgutilscript", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 1本の動画を指す URL に list が付いているだけ(index なし)の場合は、
    /// プレイリスト／ミックス全体ではなくその1本だけを対象にする。
    /// 全体が欲しい場合は --yes-playlist を指定する。
    /// </summary>
    private static string PreferSingleVideoUrl(string url, IReadOnlyList<string> extraArgs)
    {
        if (extraArgs.Contains("--yes-playlist")
            || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || string.IsNullOrEmpty(VideoIdFromUrl(url)))
        {
            return url;
        }

        List<KeyValuePair<string, string>> query = ParseQueryPairs(uri.Query);
        bool hasList = query.Any(pair => pair.Key.Equals("list", StringComparison.OrdinalIgnoreCase));
        bool hasIndex = query.Any(pair => pair.Key.Equals("index", StringComparison.OrdinalIgnoreCase));
        return hasList && !hasIndex ? SingleVideoUrl(url) : url;
    }

    /// <summary>
    /// config の cookies を yt-dlp に渡す。yt-dlp は終了時に cookie ファイルを
    /// 書き戻すため、並行実行で元ファイルが壊れないよう一時コピーを使う。
    /// </summary>
    private static CookieCopy AddCookies(
        List<string> arguments, AppConfig config, IReadOnlyList<string> extraArgs)
    {
        if (string.IsNullOrEmpty(config.Cookies)
            || extraArgs.Any(arg => arg.StartsWith("--cookies", StringComparison.Ordinal)))
        {
            return new CookieCopy(null);
        }
        if (!File.Exists(config.Cookies))
        {
            AppLogger.Warn("cookies に指定されたファイルが見つからないため、使用しません。");
            return new CookieCopy(null);
        }

        string copy = Path.Combine(Path.GetTempPath(), $"ytbdl-cookies-{Guid.NewGuid():N}.txt");
        File.Copy(config.Cookies, copy);
        arguments.Add("--cookies");
        arguments.Add(copy);
        return new CookieCopy(copy);
    }

    private sealed class CookieCopy(string? path) : IDisposable
    {
        public void Dispose()
        {
            if (path is null) return;
            try { File.Delete(path); }
            catch (Exception ex) { AppLogger.Warn($"一時 cookie ファイルを削除できませんでした: {ex.GetType().Name}"); }
        }
    }

    private const string BotCheckMessage =
        "YouTube の bot 判定（Sign in to confirm you're not a bot）により中断しました。" +
        "時間を置いてから再度実行してください。";

    /// <summary>
    /// yt-dlp の stderr が YouTube の bot 判定かどうか。
    /// アポストロフィは ’（U+2019）と ' の両表記がありうるため正規化する。
    /// 年齢確認（Sign in to confirm your age）は対象にしない。
    /// </summary>
    private static bool IsBotCheck(string text) =>
        text.Replace('\u2019', '\'')
            .Contains(
                "Sign in to confirm you're not a bot",
                StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// config の頻度制限を yt-dlp へ渡す。既定値は yt-dlp の -t sleep
    /// プリセット（--sleep-subtitles 5 --sleep-requests 0.75
    /// --sleep-interval 10 --max-sleep-interval 20）準拠。
    /// --sleep-requests はデータ抽出中のリクエスト間隔、
    /// --sleep-interval / --max-sleep-interval は各ダウンロード前の
    /// ランダムな待機範囲、--sleep-subtitles は字幕取得前の待機。
    /// 情報取得（probe / extract）では抽出リクエスト間隔だけを渡し、
    /// ダウンロード本体では全て渡す。0 の項目は渡さない。
    /// ExtraArgs で明示指定された項目（-t sleep プリセット含む）は
    /// config 側を追加しない（二重指定回避、明示指定優先）。
    /// </summary>
    private static void AddSleepArguments(
        List<string> arguments,
        AppConfig config,
        IReadOnlyList<string> filteredExtraArgs,
        bool includeDownloadInterval)
    {
        if (HasSleepPreset(filteredExtraArgs))
            return;

        AddSleepOption(arguments, filteredExtraArgs,
            "sleep-requests", config.SleepRequestsSeconds);
        if (!includeDownloadInterval)
            return;

        // --sleep-interval の別名 --min-sleep-interval も明示指定として扱う。
        if (!HasOption(filteredExtraArgs, "sleep-interval")
            && !HasOption(filteredExtraArgs, "min-sleep-interval")
            && config.SleepIntervalSeconds > 0)
        {
            arguments.Add("--sleep-interval");
            arguments.Add(FormatSeconds(config.SleepIntervalSeconds));
        }
        AddSleepOption(arguments, filteredExtraArgs,
            "max-sleep-interval", config.MaxSleepIntervalSeconds);
        AddSleepOption(arguments, filteredExtraArgs,
            "sleep-subtitles", config.SleepSubtitlesSeconds);
    }

    private static void AddSleepOption(
        List<string> arguments,
        IReadOnlyList<string> filteredExtraArgs,
        string name,
        double seconds)
    {
        if (seconds <= 0 || HasOption(filteredExtraArgs, name))
            return;
        arguments.Add("--" + name);
        arguments.Add(FormatSeconds(seconds));
    }

    private static string FormatSeconds(double seconds) =>
        seconds.ToString("0.###", CultureInfo.InvariantCulture);

    private static bool HasOption(IReadOnlyList<string> args, string name)
    {
        foreach (string token in args)
        {
            string tokenName = token.TrimStart('-');
            int equals = tokenName.IndexOf('=');
            if (equals >= 0)
                tokenName = tokenName[..equals];
            if (tokenName.Equals(name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>ExtraArgs に -t sleep / --preset-alias sleep があるか。</summary>
    private static bool HasSleepPreset(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            string token = args[i];
            if (token.Equals("--preset-alias=sleep", StringComparison.OrdinalIgnoreCase)
                || token.Equals("-tsleep", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if ((token == "-t"
                    || token.Equals("--preset-alias", StringComparison.OrdinalIgnoreCase))
                && i + 1 < args.Count
                && args[i + 1].Equals("sleep", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void Log403Diagnostics(string stderr, AppConfig config)
    {
        if (!stderr.Contains("HTTP Error 403", StringComparison.OrdinalIgnoreCase))
            return;

        AppLogger.Error(
            "YouTubeからメディアデータを取得できませんでした（HTTP 403）。");
        if (config.ForceIpv4)
        {
            AppLogger.Error(
                "IPv4固定は有効です。yt-dlpの更新状況、動画の配信条件、" +
                "PO Token関連の要件、ネットワーク側の拒否を確認してください。");
        }
        else
        {
            AppLogger.Error(
                "IPv4固定は無効です。config.tomlのforce_ipv4 = trueを" +
                "試してください。");
        }
    }

    private static string Tail(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[^maxLength..];

    private sealed record MediaEntry(
        string Id,
        string Title,
        string Uploader,
        string? Track,
        string? Artist,
        string? Url = null);

    private sealed record ExtractionResult(
        bool IsPlaylist,
        string Title,
        string Uploader,
        string Id,
        List<MediaEntry> Entries,
        int? PlaylistCount,
        List<DownloadFailure> Failures,
        bool BotCheckDetected = false);

    private sealed record ProcessResult(
        int ExitCode,
        string Stdout,
        string Stderr,
        List<(string Id, string Path)> Files,
        bool BotCheckDetected = false);
}
