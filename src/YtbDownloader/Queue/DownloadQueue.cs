using YtbDownloader.Config;
using YtbDownloader.Core;
using YtbDownloader.Logging;
using YtbDownloader.Tray;

namespace YtbDownloader.Queue;

public sealed class DownloadQueue
{
    private readonly AppConfig _config;
    private readonly IDownloadBackend _backend;
    private readonly IConnectivityMonitor _connectivity;
    private readonly object _lock = new();
    private readonly List<DownloadRequest> _queue = [];
    private readonly AutoResetEvent _newItems = new(false);
    private readonly SemaphoreSlim _probeSlots = new(3);
    private CancellationTokenSource _probeCts = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private bool _paused;
    private bool _offlinePaused;
    private DownloadRequest? _running;
    private long _nextSequence;
    private int _completed;
    private DateTime _lastProgressEmitUtc = DateTime.MinValue;

    /// <summary> tray 実行中の問題点記録用。</summary>
    public TrayIssueRecorder? IssueRecorder { get; set; }

    public event Action<QueueStatus>? StatusChanged;

    /// <summary>
    /// 1件の処理で取得できなかった項目があったときに発生する。
    /// 全体失敗(Error あり)と一部失敗(Failures のみ)の両方を含む。
    /// </summary>
    public event Action<DownloadRequest>? DownloadFailed;

    /// <summary>失敗が1件もなく終了したとき(スキップ・要確認を含む)に発生する。</summary>
    public event Action<DownloadRequest>? DownloadSucceeded;

    public DownloadQueue(
        AppConfig config,
        IDownloadBackend backend,
        IConnectivityMonitor? connectivityMonitor = null)
    {
        _config = config;
        _backend = backend;
        _connectivity = connectivityMonitor ?? new SystemConnectivityMonitor();
    }

    /// <summary>再接続の検知ポーリング間隔。設定値の下限は 1 秒。</summary>
    private TimeSpan ConnectivityCheckInterval =>
        TimeSpan.FromSeconds(Math.Max(1, _config.ConnectivityCheckIntervalSeconds));

    public void Start()
    {
        lock (_lock)
        {
            if (_worker is not null) return;
            _cts = new CancellationTokenSource();
            _worker = Task.Run(() => WorkerLoop(_cts.Token));
        }
    }

    public void Stop(TimeSpan? timeout = null)
    {
        CancellationTokenSource? cts;
        Task? worker;
        lock (_lock)
        {
            cts = _cts;
            worker = _worker;
            _cts = null;
            _worker = null;
        }
        cts?.Cancel();
        _probeCts.Cancel();
        _probeCts = new CancellationTokenSource();
        _newItems.Set();
        bool stopped = worker?.Wait(timeout ?? TimeSpan.FromSeconds(3)) ?? true;
        if (stopped)
            cts?.Dispose();
    }

    public DownloadRequest Enqueue(
        string url,
        string mode,
        int priority = 0,
        IReadOnlyList<string>? extraArgs = null)
    {
        var req = new DownloadRequest
        {
            Url = url,
            Mode = mode,
            VideoId = YtDlpBackend.VideoIdFromUrl(url),
            Priority = priority,
            Description = url,
            ExtraArgs = extraArgs ?? [],
            Sequence = Interlocked.Increment(ref _nextSequence),
        };
        using (AppLogger.BeginDownload(req.DlId))
        {
            AppLogger.Event(
                "queue.enqueued",
                "ダウンロード要求をキューに追加しました。",
                new { mode = req.Mode, priority = req.Priority, url = req.Url, video_id = req.VideoId });
        }

        lock (_lock)
        {
            if (priority > 0) _queue.Insert(0, req);
            else _queue.Add(req);
        }
        EmitStatus();
        _newItems.Set();

        // キューに積まれた全タスクのタイトルを、ダウンロードとは別に先行取得する。
        _ = ResolveTitleAsync(req);
        return req;
    }

    public DownloadRequest? PopNext()
    {
        lock (_lock)
        {
            if (_paused || _offlinePaused || _queue.Count == 0) return null;

            // 単動画は常にプレイリストより先に処理する。
            // 未取得(サイズ不明)のものは単動画とプレイリストの間に入れる。
            DownloadRequest item = _queue
                .OrderBy(x => x.Priority > 0 ? 0 : 1)
                .ThenBy(x => KindRank(x.Kind))
                .ThenBy(x => x.Sequence)
                .First();
            _queue.Remove(item);
            _running = item;
            return item;
        }
    }

    private static int KindRank(string? kind) => kind switch
    {
        "single" => 0,
        null => 1,
        _ => 2,
    };

    public int Clear()
    {
        int count;
        lock (_lock)
        {
            count = _queue.Count;
            _queue.Clear();
        }
        EmitStatus();
        return count;
    }

    public bool Remove(DownloadRequest req)
    {
        bool found;
        lock (_lock) found = _queue.Remove(req);
        if (found) EmitStatus();
        return found;
    }

    public void Pause() { lock (_lock) _paused = true; EmitStatus(); }
    public void Resume() { lock (_lock) _paused = false; _newItems.Set(); EmitStatus(); }

    public QueueStatus Status()
    {
        lock (_lock)
        {
            return new QueueStatus(_running, _queue.ToArray(), _paused, _completed, _offlinePaused);
        }
    }

    /// <summary>
    /// オフライン一時停止の状態遷移。遷移時に一度だけ
    /// network.offline / queue.paused_offline / network.online を記録する。
    /// 手動の一時停止とは別枠で、再接続時に自動で解除される。
    /// </summary>
    private void SetOfflinePaused(bool offline)
    {
        bool changed;
        lock (_lock)
        {
            changed = _offlinePaused != offline;
            _offlinePaused = offline;
        }
        if (!changed)
            return;

        if (offline)
        {
            AppLogger.Event("network.offline", "ネットワークが切断されました。", level: "WARN");
            AppLogger.Event(
                "queue.paused_offline",
                "オフラインのためキューを一時停止しました。再接続後に自動で再開します。",
                level: "WARN");
        }
        else
        {
            AppLogger.Event("network.online", "ネットワークに再接続しました。キューを再開します。");
        }
        EmitStatus();
    }

    /// <summary>
    /// 再接続するまでポーリングで待つ。すでにオンラインなら即座に戻る。
    /// 停止要求が来たら OperationCanceledException で抜ける。
    /// </summary>
    private async Task WaitForReconnectAsync(CancellationToken ct)
    {
        SetOfflinePaused(true);
        while (!ct.IsCancellationRequested)
        {
            if (_connectivity.IsOnline)
            {
                SetOfflinePaused(false);
                return;
            }
            await Task.Delay(ConnectivityCheckInterval, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    private async Task ResolveTitleAsync(DownloadRequest req, int attempt = 0)
    {
        using var logScope = AppLogger.BeginDownload(req.DlId);
        CancellationToken ct = _probeCts.Token;
        try
        {
            await _probeSlots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                DownloadInfo info = await _backend
                    .ProbeAsync(req, _config, ct)
                    .ConfigureAwait(false);
                lock (_lock)
                {
                    if (string.IsNullOrEmpty(req.Kind) && info.Kind is not null)
                        req.Kind = info.Kind;
                    if (string.IsNullOrEmpty(req.Title) && info.Title is not null)
                        req.Title = info.Title;
                    if (string.IsNullOrEmpty(req.VideoId) && info.VideoId is not null)
                        req.VideoId = info.VideoId;
                    if (req.Mode == "audio"
                        && string.IsNullOrEmpty(req.ResolvedTitle)
                        && info.ResolvedTitle is not null)
                    {
                        req.ResolvedTitle = info.ResolvedTitle;
                    }
                    req.TitleProbed = true;
                }
                EmitStatus();
            }
            finally
            {
                _probeSlots.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // 停止中のプローブは無視する。
        }
        catch (OfflineException ex)
        {
            // オフライン中のプローブ失敗は失敗扱いにせず、再接続後に再試行する。
            AppLogger.Warn($"タイトルの取得をオフラインのため延期します: {req.Url}: {ex.Message}");
            if (attempt < 3)
            {
                try
                {
                    await WaitForReconnectAsync(ct).ConfigureAwait(false);
                    await ResolveTitleAsync(req, attempt + 1).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 停止中の再試行は無視する。
                }
            }
            else
            {
                AppLogger.Warn($"タイトルの取得を諦めました: {req.Url}");
                lock (_lock) req.TitleProbed = true;
                EmitStatus();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"タイトルの取得に失敗しました: {req.Url}: {ex.Message}");
            lock (_lock) req.TitleProbed = true;
            EmitStatus();
        }
    }

    private async Task WorkerLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_config.OfflinePause && !_connectivity.IsOnline)
            {
                try
                {
                    await WaitForReconnectAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 停止時はそのまま抜ける。
                }
                continue;
            }

            var item = PopNext();
            if (item is null)
            {
                _newItems.WaitOne(TimeSpan.FromMilliseconds(200));
                continue;
            }
            EmitStatus();

            using (AppLogger.BeginDownload(item.DlId))
            {
                AppLogger.Event("queue.processing.started", "キューからダウンロード要求を取り出しました。",
                    new { mode = item.Mode, sequence = item.Sequence, video_id = item.VideoId });
                bool requeued = false;
                try
                {
                    await RunAsync(item, ct).ConfigureAwait(false);
                }
                catch (OfflineException ex) when (_config.OfflinePause)
                {
                    // 実行中の yt-dlp は中断され、途中ファイルは残る。
                    // --continue 付きで再実行するため、中断したタスクは
                    // 先頭に戻し、再接続後に途中から続行する。
                    AppLogger.Warn(
                        $"オフラインのためダウンロードを中断しました: {item.Url} " +
                        $"(再接続後に先頭から続行します): {ex.Message}");
                    lock (_lock)
                    {
                        if (ReferenceEquals(_running, item)) _running = null;
                        _queue.Insert(0, item);
                    }
                    requeued = true;
                    try
                    {
                        await WaitForReconnectAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // 停止時はそのまま抜ける。
                    }
                }
                catch (OfflineException ex)
                {
                    // offline_pause=false: オフラインでも待機せず失敗として扱う。
                    item.Error = ex.Message;
                    if (!item.HasFailures)
                        item.AddFailure(item.Url, item.Title, ex.Message);
                    AppLogger.Exception("キューの処理に失敗しました。", ex);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    item.Error = "キャンセルされました";
                    if (!item.HasFailures)
                        item.AddFailure(item.Url, item.Title, item.Error);
                    AppLogger.Event("queue.processing.cancelled", "キュー処理がキャンセルされました。", level: "WARN");
                }
                catch (Exception ex)
                {
                    item.Error = ex.Message;
                    if (!item.HasFailures)
                        item.AddFailure(item.Url, item.Title, ex.Message);
                    AppLogger.Exception("キューの処理に失敗しました。", ex);
                }
                finally
                {
                    if (!requeued)
                    {
                        ReportFailures(item);
                        lock (_lock)
                        {
                            if (ReferenceEquals(_running, item)) _running = null;
                            item.Done = true;
                            _completed++;
                        }
                        ReportSuccess(item);
                    }
                    EmitStatus();
                }
            }
        }
    }

    private async Task RunAsync(DownloadRequest item, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item.Url))
        {
            item.Url = Environment.GetEnvironmentVariable("YTB_DOWNLOADER_URL")
                ?? item.Url;
        }

        await _backend.DownloadAsync(
            item,
            _config,
            info =>
            {
                lock (_lock)
                {
                    item.Kind = info.Kind ?? item.Kind;
                    item.Title = info.Title ?? item.Title;
                    item.VideoId = info.VideoId ?? item.VideoId;
                    if (item.Mode == "audio" && !string.IsNullOrEmpty(info.ResolvedTitle))
                        item.ResolvedTitle = info.ResolvedTitle;
                }
                EmitStatus();
            },
            progress => EmitProgress(item, progress),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 取得できなかった項目を tray_issues.txt に記録し、購読者へ通知する。
    /// プレイリストの一部失敗でも、取得できた項目の処理は継続する。
    /// </summary>
    private void ReportFailures(DownloadRequest item)
    {
        IReadOnlyList<DownloadFailure> failures = item.Failures;
        if (failures.Count == 0)
            return;

        foreach (DownloadFailure failure in failures)
            IssueRecorder?.AddFailed(failure.Url, failure.Title);

        try
        {
            DownloadFailed?.Invoke(item);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"ダウンロード失敗の通知に失敗しました: {ex.Message}");
        }
    }

    private void ReportSuccess(DownloadRequest item)
    {
        if (item.HasFailures || item.Error is not null)
            return;

        try
        {
            DownloadSucceeded?.Invoke(item);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"ダウンロード完了の通知に失敗しました: {ex.Message}");
        }
    }

    private void EmitProgress(DownloadRequest item, DownloadProgress progress)
    {
        lock (_lock) item.Progress = progress;

        DateTime now = DateTime.UtcNow;
        if (progress.Percent < 100
            && now - _lastProgressEmitUtc < TimeSpan.FromMilliseconds(200))
        {
            return;
        }
        _lastProgressEmitUtc = now;
        EmitStatus();
    }

    private void EmitStatus()
    {
        var status = Status();
        try
        {
            StatusChanged?.Invoke(status);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"キューステータスの通知に失敗しました: {ex.Message}");
        }
    }
}
