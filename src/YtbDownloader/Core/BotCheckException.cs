namespace YtbDownloader.Core;

/// <summary>
/// YouTube の bot 判定（Sign in to confirm you're not a bot）による中断を表す例外。
/// InvalidOperationException を継承するため、既存の汎用失敗処理では
/// 通常のダウンロード失敗として扱われつつ、型で区別できる。
/// トレイキューはこれを受けてジョブを失敗として記録し、冷却時間だけ
/// キューを一時停止して後続ジョブを叩き続けないようにする。
/// CLI はこれを受けて待機せずエラー終了する。
/// </summary>
public sealed class BotCheckException : InvalidOperationException
{
    public BotCheckException(string message)
        : base(message)
    {
    }

    public BotCheckException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
