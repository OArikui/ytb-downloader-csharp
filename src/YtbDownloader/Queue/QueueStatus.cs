namespace YtbDownloader.Queue;

public sealed record QueueStatus(
    DownloadRequest? Running,
    IReadOnlyList<DownloadRequest> Queued,
    bool Paused,
    int CompletedCount = 0,
    bool IsOffline = false,
    bool IsBotPaused = false,
    DateTime? BotResumeAtUtc = null,
    // bot 判定の冷却中で、強制リトライ（ForceRetryBotPaused）が有効か。
    bool CanForceRetryBot = false,
    // 強制リトライで再投入される失敗ジョブを保持しているか。
    // プローブ起因の冷却では false（冷却解除のみになる）。
    bool HasBotFailedRequest = false);
