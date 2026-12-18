namespace YtbDownloader.Logging;

/// <summary>
/// 未処理例外をログに残すための登録口。
///
/// 背景: トレイ常駐中に未処理例外で落ちても、従来はアプリログに何も
/// 残らなかった。「無言で消えた」原因の切り分け (クラッシュか、
/// タスクスケジューラ停止か、電源断か) ができるよう、最低限の記録を残す。
///
/// 方針: 記録するだけで延命しない。Dispatcher 経由の例外は
/// App 側で Handled=false のまま従来通り落とす。状態不明のまま
/// 常駐し続ける方が、調査も運用も悪いため。
/// </summary>
public static class UnhandledExceptionLogging
{
    private static readonly object Sync = new();
    private static WeakReference<Exception>? _lastLogged;
    private static bool _registered;

    /// <summary>
    /// AppDomain / TaskScheduler の未処理例外を記録するハンドラを登録する。
    /// 二重登録はしない。Dispatcher 分は App 側で
    /// <see cref="LogOnce"/> を呼ぶこと。
    /// </summary>
    public static void Register()
    {
        lock (Sync)
        {
            if (_registered)
                return;
            _registered = true;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                LogOnce(ex, $"AppDomain.UnhandledException (isTerminating={e.IsTerminating})");
            else
                AppLogger.Error(
                    $"未処理例外を記録しました (AppDomain.UnhandledException, isTerminating={e.IsTerminating}): {e.ExceptionObject}");
        };

        // .NET では既定でプロセスは落ちない。記録のみで、観測済みにはしない。
        TaskScheduler.UnobservedTaskException += (_, e) =>
            LogOnce(e.Exception, "TaskScheduler.UnobservedTaskException");
    }

    /// <summary>
    /// 同じ例外オブジェクトを二重に記録しない。
    /// DispatcherUnhandledException の後に AppDomain.UnhandledException が
    /// 同じ例外で発火する経路があるため。
    /// </summary>
    public static void LogOnce(Exception exception, string source)
    {
        lock (Sync)
        {
            if (_lastLogged is not null
                && _lastLogged.TryGetTarget(out Exception? last)
                && ReferenceEquals(last, exception))
            {
                return;
            }
            _lastLogged = new WeakReference<Exception>(exception);
        }

        try
        {
            AppLogger.Exception($"未処理例外を記録しました ({source})。", exception);
        }
        catch
        {
            // 記録失敗で終了処理を妨げない。AppLogger 自体も例外を外に出さない設計。
        }
    }
}
