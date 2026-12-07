using YtbDownloader.Core;

namespace YtbDownloader.Queue;

/// <summary>
/// ダウンロードできなかった項目。プレイリスト/アルバムの一部失敗や、
/// リンクリストの1件失敗を表す。
/// </summary>
public sealed record DownloadFailure(string Url, string? Title, string? Reason);

public sealed class DownloadRequest
{
    /// <summary>ログをダウンロード要求単位で相関付ける一意ID。</summary>
    public string DlId { get; init; } = Guid.NewGuid().ToString("N");

    private readonly object _failuresLock = new();
    private readonly List<DownloadFailure> _failures = [];

    public required string Url { get; set; }
    public required string Mode { get; set; } // audio|video
    public string Description { get; set; } = "";
    public string? Kind { get; set; } // "list" | "single" | null
    public string? VideoId { get; set; }
    public string? Title { get; set; }
    public int Priority { get; init; }
    public bool Done { get; set; }
    public bool Skipped { get; set; }
    public string? Error { get; set; }

    /// <summary>正常に保存できた出力ファイルと、取得済みのハッシュ。</summary>
    public List<string> SavedFiles { get; } = [];
    public List<string> NeedsReviewFiles { get; } = [];
    public Dictionary<string, string> AudioStreamHashes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取得できなかった項目の一覧(スレッドセーフなスナップショット)。</summary>
    public IReadOnlyList<DownloadFailure> Failures
    {
        get
        {
            lock (_failuresLock) return _failures.ToArray();
        }
    }

    public int FailureCount
    {
        get
        {
            lock (_failuresLock) return _failures.Count;
        }
    }

    public bool HasFailures => FailureCount > 0;

    /// <summary>
    /// 取得できなかった項目を記録する。新規に追加した場合のみ true を返す
    /// (同じ URL は重複しない)。
    /// </summary>
    public bool AddFailure(string? url, string? title = null, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        lock (_failuresLock)
        {
            if (_failures.Any(failure =>
                    string.Equals(failure.Url, url, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            _failures.Add(new DownloadFailure(url, title, reason));
            return true;
        }
    }

    /// <summary>トレイ入力で指定された yt-dlp オプション。</summary>
    public IReadOnlyList<string> ExtraArgs { get; init; } = [];

    /// <summary>情報取得時に確定した Python 版準拠の曲名(audio モード用)。</summary>
    public string? ResolvedTitle { get; set; }

    /// <summary>キューの安定した FIFO 順序用の連番。</summary>
    public long Sequence { get; set; }

    /// <summary>タイトルの先行取得が完了したか。</summary>
    public bool TitleProbed { get; set; }

    /// <summary>実行中の進捗(percent/speed/ETA)。</summary>
    public DownloadProgress? Progress { get; set; }

    public static string Describe(DownloadRequest req)
    {
        string kindLabel = req.Kind switch
        {
            "list" => "プレイリスト",
            "single" => "単体",
            _ => "",
        };
        string title = !string.IsNullOrEmpty(req.ResolvedTitle) ? req.ResolvedTitle
            : !string.IsNullOrEmpty(req.Title) ? req.Title
            : !string.IsNullOrEmpty(req.Description) ? req.Description
            : req.Url;
        string video = !string.IsNullOrEmpty(req.VideoId) ? $" [{req.VideoId}]" : "";
        return string.IsNullOrEmpty(kindLabel)
            ? $"{req.Mode} | {title}{video}"
            : $"{req.Mode} | {kindLabel} | {title}{video}";
    }
}
