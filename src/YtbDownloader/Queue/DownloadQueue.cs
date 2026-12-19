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
    private bool _botPaused;
    private DateTime? _botResumeAtUtc;

    /// <summary>
    /// ダウンロード中の bot 判定で失敗したジョブ。冷却中の強制リトライ
    /// または自然冷却明けに再投入するために保持する。プローブ起因の
    /// 冷却では保持しない（そのジョブはキューに残っている）。
    /// 手動再開では破棄する。
    /// </summary>
    private DownloadRequest? _botFailedRequest;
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
            _botFailedRequest = null;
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
            if (_paused || _offlinePaused || IsBotPausedLocked() || _queue.Count == 0) return null;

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

    /// <summary>
    /// 手動再開。bot 判定による冷却停止も解除する。保持していた
    /// bot 判定失敗ジョブは破棄する（再投入は強制リトライと
    /// 自然冷却明けだけが行う）。
    /// </summary>
    public void Resume()
    {
        bool botWasPaused;
        lock (_lock)
        {
            _paused = false;
            botWasPaused = _botPaused;
            _botPaused = false;
            _botResumeAtUtc = null;
            _botFailedRequest = null;
        }
        if (botWasPaused)
        {
            AppLogger.Event(
                "queue.resumed_bot_check",
                "bot 判定によるキュー一時停止を手動で解除しました。",
                level: "WARN");
        }
        _newItems.Set();
        EmitStatus();
    }

    /// <summary>
    /// bot 判定の冷却中だけ有効な強制リトライ。冷却と手動一時停止を
    /// 解除し、ダウンロード中の bot 判定で失敗したジョブが保持されて
    /// いれば、同一 URL/Mode/ExtraArgs の新規リクエストとして先頭に
    /// 再投入して即実行する（取得済み分は archive でスキップされる）。
    /// プローブ起因の冷却では保持ジョブが無いため冷却解除のみ行う。
    /// 冷却中でなければ何もせず false を返す。
    /// </summary>
    public bool ForceRetryBotPaused()
    {
        DownloadRequest? retry = null;
        string? previousDlId = null;
        lock (_lock)
        {
            if (!IsBotPausedLocked())
                return false;

            DownloadRequest? failed = _botFailedRequest;
            _botFailedRequest = null;
            _botPaused = false;
            _botResumeAtUtc = null;
            _paused = false;

            if (failed is not null)
            {
                previousDlId = failed.DlId;
                retry = CreateBotRetryLocked(failed);
            }
        }

        if (retry is not null)
            LogBotRetryEnqueued(retry, previousDlId, "強制リトライ");
        AppLogger.Event(
            "queue.force_retry_bot_check",
            retry is not null
                ? "bot 判定の冷却を強制解除し、失敗した項目を再投入して即実行します。"
                : "bot 判定の冷却を強制解除しました（再投入する失敗項目はありません）。",
            new
            {
                requeued = retry is not null,
                url = retry?.Url,
                mode = retry?.Mode,
                previous_dl_id = previousDlId,
                dl_id = retry?.DlId,
            },
            level: "WARN");
        EmitStatus();
        _newItems.Set();

        // タイトル未取得のまま失敗していた場合だけ先行取得をやり直す。
        if (retry is not null && !retry.TitleProbed)
            _ = ResolveTitleAsync(retry);
        return true;
    }

    /// <summary>
    /// bot 判定で失敗したジョブの再投入リクエストを作り、キューの
    /// 先頭へ入れる（呼び出し側で _lock 取得済み）。同一 URL/Mode/
    /// ExtraArgs の新規リクエスト（新 DlId、Priority=1）とし、
    /// Title/Kind/VideoId/ResolvedTitle/TitleProbed を引き継いで
    /// タイトル再取得で余分に YouTube を叩かない。取得済み分は
    /// archive でスキップされる。
    /// </summary>
    private DownloadRequest CreateBotRetryLocked(DownloadRequest failed)
    {
        var retry = new DownloadRequest
        {
            Url = failed.Url,
            Mode = failed.Mode,
            Description = failed.Description,
            Kind = failed.Kind,
            VideoId = failed.VideoId,
            Title = failed.Title,
            ResolvedTitle = failed.ResolvedTitle,
            TitleProbed = failed.TitleProbed,
            Priority = 1,
            ExtraArgs = failed.ExtraArgs,
            Sequence = Interlocked.Increment(ref _nextSequence),
        };
        _queue.Insert(0, retry);
        return retry;
    }

    private static void LogBotRetryEnqueued(
        DownloadRequest retry, string? previousDlId, string reason)
    {
        using (AppLogger.BeginDownload(retry.DlId))
        {
            AppLogger.Event(
                "queue.enqueued",
                $"bot 判定で失敗したダウンロード要求を{reason}で再投入しました。",
                new
                {
                    mode = retry.Mode,
                    priority = retry.Priority,
                    url = retry.Url,
                    video_id = retry.VideoId,
                    previous_dl_id = previousDlId,
                });
        }
    }

    /// <summary>bot 判定の冷却停止中かどうか（呼び出し側で _lock 取得済み）。</summary>
    private bool IsBotPausedLocked() =>
        _botPaused
        && (_botResumeAtUtc is null || DateTime.UtcNow < _botResumeAtUtc.Value);

    private bool IsBotPaused
    {
        get { lock (_lock) return IsBotPausedLocked(); }
    }

    /// <summary>
    /// bot 判定検出時にキューを冷却停止する。既に停止中の場合は
    /// 再開時刻を後ろへ延ばさない（最初の検出を基準にする）。
    /// bot_cooldown_minutes = 0 の場合は自動再開せず、手動再開まで止まる。
    /// ダウンロード中の失敗（<paramref name="failedRequest"/>）は
    /// 再投入（強制リトライ／自然冷却明け）用に保持する。プローブ起因では渡さない。
    /// </summary>
    private void SetBotPaused(DownloadRequest? failedRequest = null)
    {
        DateTime? resumeAtUtc;
        lock (_lock)
        {
            if (failedRequest is not null)
                _botFailedRequest = failedRequest;
            // 冷却中（期限内）なら再開時刻を延ばさない。期限切れのまま
            // 解除処理が走っていない場合は新しい冷却として張り直す。
            if (IsBotPausedLocked())
                return;
            if (failedRequest is null)
                _botFailedRequest = null;
            _botPaused = true;
            _botResumeAtUtc = _config.BotCooldownMinutes > 0
                ? DateTime.UtcNow.AddMinutes(_config.BotCooldownMinutes)
                : null;
            resumeAtUtc = _botResumeAtUtc;
        }
        AppLogger.Event(
            "queue.paused_bot_check",
            resumeAtUtc is null
                ? "YouTube の bot 判定のためキューを一時停止しました。自動再開は無効です。"
                : "YouTube の bot 判定のためキューを一時停止しました。冷却後に自動で再開します。",
            new
            {
                cooldown_minutes = _config.BotCooldownMinutes,
                resume_at_utc = resumeAtUtc?.ToString("O"),
            },
            level: "WARN");
        EmitStatus();
    }

    /// <summary>
    /// bot 判定の冷却が終わるまで待つ。冷却終了時に、保持していた
    /// 失敗ジョブがあれば先頭に再投入してからキューを再開し、
    /// 一度だけ queue.resumed_bot_check を記録する。再投入ジョブが
    /// 再度 bot 判定になれば再び冷却し、明けたらまた再投入する
    /// （回数上限なし。冷却時間が間隔になる）。停止要求で抜ける。
    /// </summary>
    private async Task WaitForBotCooldownAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            DateTime? resumeAtUtc;
            lock (_lock)
            {
                if (!_botPaused)
                    return;
                resumeAtUtc = _botResumeAtUtc;
            }
            if (resumeAtUtc is not null && DateTime.UtcNow >= resumeAtUtc.Value)
            {
                DownloadRequest? retry = null;
                string? previousDlId = null;
                lock (_lock)
                {
                    // 複数の待機者（ワーカー／プローブ）が同時に期限切れを
                    // 見ても、解除と再投入は最初の一人だけが行う。
                    if (!_botPaused
                        || _botResumeAtUtc is null
                        || DateTime.UtcNow < _botResumeAtUtc.Value)
                    {
                        // 他の待機者が解除済み、または新しい冷却が
                        // 張り直されている。ループ先頭で再判定する。
                        continue;
                    }
                    DownloadRequest? failed = _botFailedRequest;
                    _botFailedRequest = null;
                    _botPaused = false;
                    _botResumeAtUtc = null;
                    if (failed is not null)
                    {
                        previousDlId = failed.DlId;
                        retry = CreateBotRetryLocked(failed);
                    }
                }
                if (retry is not null)
                    LogBotRetryEnqueued(retry, previousDlId, "冷却明け");
                AppLogger.Event(
                    "queue.resumed_bot_check",
                    retry is not null
                        ? "bot 判定の冷却時間が経過しました。失敗した項目を再投入してキューを再開します。"
                        : "bot 判定の冷却時間が経過しました。キューを再開します。",
                    new
                    {
                        requeued = retry is not null,
                        url = retry?.Url,
                        mode = retry?.Mode,
                        previous_dl_id = previousDlId,
                        dl_id = retry?.DlId,
                    });
                EmitStatus();
                _newItems.Set();
                // タイトル未取得のまま失敗していた場合だけ先行取得をやり直す。
                if (retry is not null && !retry.TitleProbed)
                    _ = ResolveTitleAsync(retry);
                return;
            }
            TimeSpan wait = resumeAtUtc is null
                ? TimeSpan.FromMilliseconds(200)
                : resumeAtUtc.Value - DateTime.UtcNow;
            if (wait > TimeSpan.FromSeconds(1))
                wait = TimeSpan.FromSeconds(1);
            if (wait < TimeSpan.FromMilliseconds(50))
                wait = TimeSpan.FromMilliseconds(50);
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    public QueueStatus Status()
    {
        lock (_lock)
        {
            bool botPaused = IsBotPausedLocked();
            return new QueueStatus(
                _running, _queue.ToArray(), _paused, _completed, _offlinePaused,
                botPaused, _botResumeAtUtc,
                CanForceRetryBot: botPaused,
                // 期限切れ直後、解除処理が保持ジョブを再投入するまでの間も
                // 「再投入可能」とは表示しない。
                HasBotFailedRequest: botPaused && _botFailedRequest is not null);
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
            // bot 判定の冷却中はタイトル取得でも YouTube を叩かない。
            await WaitForBotCooldownAsync(ct).ConfigureAwait(false);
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
        catch (BotCheckException ex)
        {
            // タイトル取得で bot 判定が出た場合もキューを冷却停止する。
            // プローブ自体は再試行しない（ダウンロード時に改めて取得する）。
            AppLogger.Warn($"タイトルの取得を bot 判定のため中断します: {req.Url}: {ex.Message}");
            SetBotPaused();
            lock (_lock) req.TitleProbed = true;
            EmitStatus();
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
            if (IsBotPaused)
            {
                try
                {
                    await WaitForBotCooldownAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 停止時はそのまま抜ける。
                }
                continue;
            }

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
                catch (BotCheckException ex)
                {
                    // bot 判定: ジョブは失敗として記録し（部分成功分は保存済み）、
                    // キューを冷却停止して後続ジョブを叩き続けない。
                    // 残り項目は archive により再投入時に取得済み分がスキップされる。
                    item.Error = ex.Message;
                    if (!item.HasFailures)
                        item.AddFailure(item.Url, item.Title, ex.Message);
                    AppLogger.Exception("bot 判定のためダウンロードを中断しました。", ex);
                    // 冷却中の強制リトライで再投入できるよう失敗ジョブを保持する。
                    SetBotPaused(item);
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
