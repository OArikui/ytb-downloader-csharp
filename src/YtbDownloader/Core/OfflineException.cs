namespace YtbDownloader.Core;

/// <summary>
/// ネットワーク切断による中断を表す例外。
/// InvalidOperationException を継承するため、既存の汎用失敗処理では
/// 通常のダウンロード失敗として扱われつつ、型で区別できる。
/// トレイキューはこれを受けてタスクを先頭に戻し、再接続を待つ。
/// CLI はこれを受けて待機せずエラー終了する。
/// </summary>
public sealed class OfflineException : InvalidOperationException
{
    public OfflineException(string message)
        : base(message)
    {
    }

    public OfflineException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
