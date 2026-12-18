using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using YtbDownloader.Cli;
using YtbDownloader.Config;
using YtbDownloader.Core;
using YtbDownloader.Logging;
using YtbDownloader.Queue;
using YtbDownloader.Tray;

namespace YtbDownloader;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // トレイ起動はコンソールがないため、起動エラーはダイアログで知らせる。
        bool showDialogOnError = false;
        try
        {
            CliOptions options = CliOptions.Parse(args);
            if (options.ShowHelp)
            {
                Console.WriteLine(CliOptions.HelpText);
                return 0;
            }
            if (options.ShowVersion)
            {
                Console.WriteLine($"YTB downloader {VersionInfo.AppVersion}");
                return 0;
            }
            showDialogOnError = string.IsNullOrWhiteSpace(options.Url)
                && options.LinkListPath is null
                && options.QuarantinePath is null;
            if (options.Error is not null)
            {
                Console.Error.WriteLine(options.Error);
                if (showDialogOnError)
                    ShowStartupMessage(options.Error);
                WaitForKeyPressIfConsoleAvailable();
                return 2;
            }

            string appDir = AppContext.BaseDirectory;
            string configPath = options.ConfigPath ?? Path.Combine(appDir, "config.toml");
            // --config で明示されたパスは自動作成しない(指定ミスを隠さないため)。
            bool configCreated = options.ConfigPath is null
                && DefaultConfig.WriteIfMissing(configPath);
            AppConfig config = ConfigLoader.Load(configPath, appDir);
            LoggingSetup.Configure(config.LogDir);
            // 未処理例外で落ちてもログに痕跡を残す (記録のみ、延命しない)。
            UnhandledExceptionLogging.Register();
            bool isTray = string.IsNullOrWhiteSpace(options.Url)
                && options.LinkListPath is null
                && options.QuarantinePath is null;
            using Process currentProcess = Process.GetCurrentProcess();
            AppLogger.Info(
                $"YTB downloader v{VersionInfo.AppVersion} started." +
                (isTray ? " tray" : "") +
                $" pid={currentProcess.Id} session={currentProcess.SessionId}");
            if (configCreated)
                AppLogger.Info($"設定ファイルを作成しました: {configPath}");

            if (isTray)
            {
                if (!OperatingSystem.IsWindows())
                {
                    AppLogger.Error("URLまたは --linklist を指定してください。");
                    return 2;
                }

                // 同じ設定ファイルでの多重起動を防ぐ(キューや記録の競合を避ける)。
                string configKey = Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(Path.GetFullPath(configPath).ToUpperInvariant())));
                using var instanceMutex = new Mutex(
                    false, $"Local\\YtbDownloader.Tray.{configKey}", out bool firstInstance);
                if (!firstInstance)
                {
                    // 自動起動が二重 (タスク + Runキー等) だと毎ログオンここに来る。
                    // 本体の起動ログと区別できるよう、ダイアログの前に明示する。
                    AppLogger.Warn(
                        $"多重起動のため終了します (pid={Environment.ProcessId})。" +
                        "本体はすでに起動しています。");
                    AppLogger.Event(
                        "tray.duplicate_instance",
                        "多重起動のため終了します。",
                        new { pid = Environment.ProcessId },
                        level: "WARN");
                    ShowStartupMessage("YTB Downloader はすでに起動しています。タスクトレイを確認してください。");
                    return 0;
                }
                // インストーラが起動中を検出するための固定名(installer の AppMutex)。
                using var runningMutex = new Mutex(false, "YtbDownloaderTrayRunning");

                var backend = new YtDlpBackend();
                var queue = new DownloadQueue(config, backend);
                var issueRecorder = new TrayIssueRecorder(
                    Path.Combine(appDir, "tray_issues.txt"));
                backend.IssueRecorder = issueRecorder;
                queue.IssueRecorder = issueRecorder;
                // 前回どう終わったかを次回起動時に追えるよう、状態ファイルを
                // clean_exit=false で書き、正常終了時のみ true にする。
                // タスクスケジューラ停止・電源断・クラッシュでは false のまま残る。
                var trayState = new TrayStateFile(config.LogDir, configKey);
                TrayRunState? previous = trayState.Start(VersionInfo.AppVersion);
                if (previous is { CleanExit: false })
                {
                    AppLogger.Warn(
                        "前回のトレイは正常終了していません " +
                        $"(pid={previous.Pid}, started_at={previous.StartedAt:yyyy-MM-dd HH:mm:ss}, " +
                        $"last_seen={previous.LastSeen:yyyy-MM-dd HH:mm:ss})。" +
                        "タスクスケジューラ停止・電源断・クラッシュ等が考えられます。");
                    AppLogger.Event(
                        "tray.previous_unclean_exit",
                        "前回のトレイは正常終了していません。",
                        new
                        {
                            previous_pid = previous.Pid,
                            previous_started_at = previous.StartedAt.ToString("O"),
                            previous_last_seen = previous.LastSeen.ToString("O"),
                            previous_version = previous.Version,
                        },
                        level: "WARN");
                }

                var app = new App
                {
                    BootstrapConfig = config,
                    BootstrapQueue = queue,
                    BootstrapExtraArgs = options.ExtraArgs,
                };
                app.InitializeComponent();
                var uptime = Stopwatch.StartNew();
                int exitCode;
                try
                {
                    exitCode = app.Run();
                    trayState.MarkCleanExit(exitCode);
                }
                finally
                {
                    // 例外で抜けた場合は clean_exit=false のまま残す。
                    trayState.Dispose();
                }
                uptime.Stop();
                AppLogger.Info(
                    $"トレイを終了しました (exit_code={exitCode}, " +
                    $"uptime={uptime.Elapsed:dd\\.hh\\:mm\\:ss})。");
                AppLogger.Event(
                    "tray.exited",
                    "トレイを終了しました。",
                    new
                    {
                        exit_code = exitCode,
                        uptime_seconds = (long)uptime.Elapsed.TotalSeconds,
                        pid = Environment.ProcessId,
                    });
                issueRecorder.Dispose();
                return exitCode;
            }

            if (options.QuarantinePath is not null)
            {
                string dlId = Guid.NewGuid().ToString("N");
                using var logScope = AppLogger.BeginDownload(dlId);
                try
                {
                    QuarantinePlacement placement = QuarantineService.PlaceManual(
                        options.QuarantinePath,
                        config.DownloadDir,
                        dlId);
                    AppLogger.Event(
                        "quarantine.placed",
                        "ファイルを手動で隔離しました。",
                        new
                        {
                            file = Path.GetFileName(placement.FilePath),
                            current_file = placement.Manifest.CurrentFile,
                            manifest_file = Path.GetFileName(placement.ManifestPath),
                            status = placement.Manifest.Status,
                            reasons = placement.Manifest.Reasons,
                            video_id = placement.Manifest.VideoId,
                            source_url = placement.Manifest.SourceUrl,
                            original_title = placement.Manifest.OriginalTitle,
                        });
                    AppLogger.Info($"隔離しました: {placement.FilePath}");
                    return 0;
                }
                catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException)
                {
                    AppLogger.Error(ex.Message);
                    return 2;
                }
                catch (Exception ex)
                {
                    AppLogger.Exception("手動隔離に失敗しました。", ex);
                    return 1;
                }
            }

            var downloadBackend = new YtDlpBackend();

            // CLI は待機して再接続を待たない。開始時にオフラインなら即エラー終了する。
            // 終了コードは他のダウンロード失敗と同じ 1（2 は引数・設定エラー用）。
            if (!new SystemConnectivityMonitor().IsOnline)
                return FailOffline();

            if (options.LinkListPath is not null)
            {
                IReadOnlyList<LinkListItem> items = LinkListLoader.Load(options.LinkListPath);
                int success = 0;
                int skipped = 0;
                int failed = 0;
                int partial = 0;

                foreach (LinkListItem item in items)
                {
                    string? url = ResolveUrl(item.Url);
                    string mode = item.Mode ?? options.Mode ?? config.DefaultMode;
                    try
                    {
                        if (string.IsNullOrWhiteSpace(url))
                            throw new InvalidOperationException("URLが指定されていません。");
                        if (mode is not ("audio" or "video"))
                            throw new InvalidOperationException($"不正なモードです:{mode}");

                        if (YtDlpBackend.IsArchivedUrl(url, config))
                        {
                            AppLogger.Info($"アーカイブ済みのためスキップします: {url}");
                            skipped++;
                            continue;
                        }

                        DownloadRequest request = RunDownload(url, mode, config, downloadBackend);
                        if (request.Skipped)
                            skipped++;
                        else
                            success++;

                        // プレイリスト/アルバム内の一部だけ失敗した場合も、
                        // 取得できた項目は保存済みとして扱い、失敗数を集計する。
                        if (request.HasFailures)
                        {
                            partial += request.FailureCount;
                            AppLogger.Warn(
                                $"一部の項目を取得できませんでした: {url} " +
                                $"({request.FailureCount}件)");
                        }
                    }
                    catch (OfflineException)
                    {
                        // 実行中の切断: 残りの項目を処理せず、その場で中断してエラー終了する。
                        AppLogger.Warn(
                            $"リンクリストの処理を中断します（残りは未処理です）: {url}");
                        return FailOffline();
                    }
                    catch (BotCheckException)
                    {
                        // bot 判定: 残りの項目を叩き続けず、その場で中断してエラー終了する。
                        AppLogger.Warn(
                            $"リンクリストの処理を中断します（残りは未処理です）: {url}");
                        return FailBotCheck();
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        AppLogger.Exception(
                            $"リンクリストの処理に失敗しました: {url}", ex);
                    }
                }

                AppLogger.Info(
                    $"リンクリスト処理結果: 成功={success}, " +
                    $"スキップ={skipped}, 失敗={failed}, 一部失敗={partial}件");
                return failed > 0 || partial > 0 ? 1 : 0;
            }

            string? singleUrl = ResolveUrl(options.Url);
            if (string.IsNullOrWhiteSpace(singleUrl))
            {
                AppLogger.Error("URLを指定してください。");
                return 2;
            }

            string singleMode = options.Mode ?? config.DefaultMode;
            if (singleMode is not ("audio" or "video"))
            {
                AppLogger.Error($"不正なモードです:{singleMode}");
                return 2;
            }

            DownloadRequest singleRequest;
            try
            {
                singleRequest = RunDownload(singleUrl, singleMode, config, downloadBackend);
            }
            catch (OfflineException)
            {
                return FailOffline();
            }
            catch (BotCheckException)
            {
                return FailBotCheck();
            }
            if (singleRequest.HasFailures)
            {
                AppLogger.Warn(
                    $"{singleRequest.FailureCount}件の項目を取得できませんでした。" +
                    "取得できた項目は保存済みです。");
                AppLogger.Info("処理が終了しました。");
                return 1;
            }

            AppLogger.Info("処理が終了しました。");
            return 0;
        }
        catch (Exception ex)
        {
            // 設定読込より前の失敗はログ先が未定のため、既定の場所に残す。
            if (AppLogger.LogFile is null)
                AppLogger.Initialize(Path.Combine(AppContext.BaseDirectory, "logs"));
            AppLogger.Exception("処理中にエラーが発生しました。", ex);
            if (showDialogOnError)
                ShowStartupMessage(ex.Message);
            WaitForKeyPressIfConsoleAvailable();
            return 1;
        }
        finally
        {
            AppLogger.Shutdown();
        }
    }

    /// <summary>
    /// オフライン中断の共通終了処理。ログと標準エラーに出し、終了コード 1 で終える。
    /// 1 は他のダウンロード失敗と同じ区分（2 は引数・設定エラー用）。
    /// </summary>
    private static int FailOffline()
    {
        const string message = "オフラインのため中断しました。ネットワークに接続してから再度実行してください。";
        AppLogger.Error(message);
        Console.Error.WriteLine(message);
        return 1;
    }

    private static void ShowStartupMessage(string message) =>
        System.Windows.MessageBox.Show(
            message,
            "YTB Downloader",
            System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Warning);

    /// <summary>
    /// bot 判定中断の共通終了処理。CLI は冷却を待たず、ログと標準エラーに
    /// 出して終了コード 1 で終える（オフライン中断と同じ区分）。
    /// </summary>
    private static int FailBotCheck()
    {
        const string message =
            "YouTube の bot 判定のため中断しました。時間を置いてから再度実行してください。";
        AppLogger.Error(message);
        Console.Error.WriteLine(message);
        return 1;
    }

    private static void WaitForKeyPressIfConsoleAvailable()
    {
        try
        {
            Console.WriteLine("エラーが発生しました。何かキーを押すと終了します。");
            Console.ReadKey(true);
        }
        catch
        {
            // コンソールが接続されていない(WinExe)場合は何もしない。
        }
    }

    private static DownloadRequest RunDownload(
        string url,
        string mode,
        AppConfig config,
        YtDlpBackend backend)
    {
        var request = new DownloadRequest
        {
            Url = url,
            Mode = mode,
            Description = url,
        };

        backend.DownloadAsync(
            request,
            config,
            info => AppLogger.Info(
                $"情報: {info.Kind ?? "unknown"} | {info.ResolvedTitle ?? info.Title} [{info.VideoId}]"),
            ct: CancellationToken.None).GetAwaiter().GetResult();

        return request;
    }

    private static string? ResolveUrl(string? cliUrl)
    {
        if (!string.IsNullOrWhiteSpace(cliUrl))
            return cliUrl;
        return Environment.GetEnvironmentVariable("YTB_DOWNLOADER_URL");
    }
}
