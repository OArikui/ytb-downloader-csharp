using System.Windows;
using YtbDownloader.Config;
using YtbDownloader.Logging;
using YtbDownloader.Queue;
using YtbDownloader.Tray;

namespace YtbDownloader;

public partial class App : System.Windows.Application
{
    public AppConfig? BootstrapConfig { get; init; }
    public DownloadQueue? BootstrapQueue { get; init; }
    public IReadOnlyList<string> BootstrapExtraArgs { get; init; } = [];

    private TrayApp? _trayApp;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // UIスレッドの未処理例外を記録する。Handled=false のまま
        // 従来通り落とす (握りつぶして延命しない)。
        DispatcherUnhandledException += (_, args) =>
        {
            UnhandledExceptionLogging.LogOnce(
                args.Exception, "DispatcherUnhandledException");
            args.Handled = false;
        };

        if (BootstrapConfig is not null && BootstrapQueue is not null)
        {
            _trayApp = new TrayApp(
                BootstrapConfig, BootstrapQueue, Dispatcher, BootstrapExtraArgs);
            _trayApp.Start();
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // ログオフ/シャットダウンで消えたのかを後から切り分けるため記録する。
        // 終了はキャンセルしない。
        AppLogger.Warn(
            $"セッション終了を検知しました (reason={e.ReasonSessionEnding})。トレイを終了します。");
        AppLogger.Event(
            "tray.session_ending",
            "セッション終了を検知しました。",
            new { reason = e.ReasonSessionEnding.ToString() },
            level: "WARN");
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayApp?.Dispose();
        base.OnExit(e);
    }
}
