using System.Windows;
using System.Windows.Input;
using YtbDownloader.Logging;
using YtbDownloader.Queue;

namespace YtbDownloader.Tray;

public partial class ControlWindow : Window
{
    private readonly TrayApp _app;
    private bool _allowClose;
    private string? _lastQueueSignature;

    public ControlWindow(TrayApp app)
    {
        _app = app;
        InitializeComponent();
        // 右下への配置は最初の1回だけ。以降は利用者が動かした位置を保ち、
        // 高さが変わったときは下端の位置を揃える。
        Loaded += (_, _) => PositionNearBottomRight();
        SizeChanged += (_, e) =>
        {
            if (!e.HeightChanged || e.PreviousSize.Height <= 0) return;
            Top = Math.Max(
                SystemParameters.WorkArea.Top,
                Top - (e.NewSize.Height - e.PreviousSize.Height));
        };
    }

    public void RefreshStatus(QueueStatus status)
    {
        int total = status.CompletedCount
            + status.Queued.Count
            + (status.Running is not null ? 1 : 0);
        string progress = status.Running is not null
            ? $"実行中 ({status.CompletedCount}/{total}完了, 待ち {status.Queued.Count}): " +
              TrayApp.DescribeRunning(status.Running)
            : $"待機中 (待ち {status.Queued.Count}件, 完了 {status.CompletedCount}件)";
        StatusText.Text = status.IsBotPaused
            ? progress + (status.BotResumeAtUtc is DateTime resumeAt
                ? $" [bot判定・冷却中 {resumeAt.ToLocalTime():HH:mm}まで]"
                : " [bot判定・停止中]")
            : status.IsOffline
            ? progress + " [オフライン]"
            : status.Paused ? progress + " [一時停止]" : progress;

        var items = status.Queued.Count == 0
            ? new[] { "(キューなし)" }
            : status.Queued
                .Select((item, index) => $"{index + 1}. {DownloadRequest.Describe(item)}")
                .ToArray();

        // 進捗更新ではキュー内容は変わらないため、再バインドしてスクロール位置を
        // リセットしないようにする。
        string signature = string.Join("\n", items);
        if (signature != _lastQueueSignature)
        {
            _lastQueueSignature = signature;
            QueueList.ItemsSource = items;
        }

        PauseButton.Content = status.Paused ? "Resume/再開" : "Pause/一時停止";

        // 強制リトライは bot 判定の冷却中だけ出す。再投入する失敗項目が
        // 無い冷却（プローブ起因）では冷却解除のみであることを示す。
        RetryButton.Visibility = status.CanForceRetryBot
            ? Visibility.Visible
            : Visibility.Collapsed;
        RetryButton.ToolTip = status.HasBotFailedRequest
            ? "bot判定の冷却を解除し、失敗した項目を再投入して即実行します"
            : "bot判定の冷却を解除して即実行します（再投入する失敗項目はありません）";
    }

    private void PositionNearBottomRight()
    {
        var work = SystemParameters.WorkArea;
        UpdateLayout();
        Left = work.Right - ActualWidth - 8;
        Top = work.Bottom - ActualHeight - 8;
    }

    public void ClosePermanently()
    {
        _allowClose = true;
        Close();
    }

    private void StackButton_Click(object sender, RoutedEventArgs e) => Submit(0);
    private void RunNowButton_Click(object sender, RoutedEventArgs e) => Submit(1);
    private void FolderButton_Click(object sender, RoutedEventArgs e) => _app.OpenDownloadFolder();

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_app.Queue.Status().Paused) _app.Queue.Resume();
        else _app.Queue.Pause();
    }

    private void RetryButton_Click(object sender, RoutedEventArgs e) =>
        _app.Queue.ForceRetryBotPaused();

    private void Submit(int priority)
    {
        if (_app.EnqueueFromInput(InputBox.Text, priority))
            InputBox.Clear();
    }
    private void ClearButton_Click(object sender, RoutedEventArgs e) => _app.ClearQueue();
    private void QuitButton_Click(object sender, RoutedEventArgs e)
    {
        QueueStatus status = _app.Queue.Status();
        if ((status.Running is not null || status.Queued.Count > 0)
            && System.Windows.MessageBox.Show(
                "実行中または待機中の項目があります。終了するとキューは失われます。\n終了しますか?",
                "YTB Downloader",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes)
        {
            return;
        }
        // 意図的な終了だったことを後から切り分けるため記録する。
        QueueStatus quitStatus = _app.Queue.Status();
        AppLogger.Info(
            "Quit操作によりトレイを終了します " +
            $"(running={quitStatus.Running is not null}, " +
            $"queued={quitStatus.Queued.Count}, " +
            $"completed={quitStatus.CompletedCount})。");
        AppLogger.Event(
            "tray.quit_requested",
            "Quit操作によりトレイを終了します。",
            new
            {
                running = quitStatus.Running is not null,
                queued = quitStatus.Queued.Count,
                completed = quitStatus.CompletedCount,
            });
        _app.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private void InputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Submit(0);
            e.Handled = true;
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
        {
            base.OnClosing(e);
            return;
        }

        // Hide instead of close, like Python behavior.
        e.Cancel = true;
        Hide();
    }
}
