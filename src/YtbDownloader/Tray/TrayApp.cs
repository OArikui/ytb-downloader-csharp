using System.IO;
using System.Reflection;
using System.Windows.Threading;
using YtbDownloader.Clipboard;
using YtbDownloader.Config;
using YtbDownloader.Logging;
using YtbDownloader.Queue;
using WinForms = System.Windows.Forms;

namespace YtbDownloader.Tray;

/// <summary>トレイの入力欄を解析した結果。</summary>
public sealed record TrayInput(
    string? Url,
    string? Mode,
    IReadOnlyList<string> ExtraArgs);

public sealed class TrayApp : IDisposable
{
    private readonly AppConfig _config;
    private readonly DownloadQueue _queue;
    private readonly Dispatcher _dispatcher;
    private readonly IReadOnlyList<string> _defaultExtraArgs;
    private readonly List<(ToastWindow Toast, DownloadRequest? Request)> _toasts = [];
    private WinForms.NotifyIcon? _notifyIcon;
    private ControlWindow? _controlWindow;
    private Action<QueueStatus>? _statusHandler;
    private Action<DownloadRequest>? _failureHandler;
    private Action<DownloadRequest>? _successHandler;
    private bool _confirming;
    private bool _disposed;

    public TrayApp(
        AppConfig config,
        DownloadQueue queue,
        Dispatcher dispatcher,
        IReadOnlyList<string>? defaultExtraArgs = null)
    {
        _config = config;
        _queue = queue;
        _dispatcher = dispatcher;
        _defaultExtraArgs = defaultExtraArgs ?? [];
    }

    public void Start()
    {
        _notifyIcon = new WinForms.NotifyIcon
        {
            Text = "YTB Downloader",
            Icon = LoadTrayIcon(),
            Visible = true,
        };
        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                OnClipboardDownload();
            else if (e.Button == WinForms.MouseButtons.Right)
                ShowControlWindow();
        };

        _controlWindow = new ControlWindow(this);
        _statusHandler = status =>
            _dispatcher.BeginInvoke(() => ApplyStatus(status));
        _queue.StatusChanged += _statusHandler;
        _failureHandler = request =>
            _dispatcher.BeginInvoke(() => ShowFailureToast(request));
        _queue.DownloadFailed += _failureHandler;
        _successHandler = request =>
            _dispatcher.BeginInvoke(() => ShowToast(
                $"{DownloadRequest.DescribeResult(request)}: {DownloadRequest.Describe(request)}"));
        _queue.DownloadSucceeded += _successHandler;
        _queue.Start();
    }

    public DownloadQueue Queue => _queue;
    public AppConfig Config => _config;

    /// <summary>キューに追加できた場合は true。</summary>
    public bool EnqueueFromInput(string text, int priority = 0)
    {
        TrayInput input = ParseStackedInput(text);
        if (input.Url is null)
        {
            ShowToast("YouTube URLを入力してください。");
            return false;
        }

        var extraArgs = new List<string>(_defaultExtraArgs);
        extraArgs.AddRange(input.ExtraArgs);
        var req = _queue.Enqueue(
            input.Url,
            input.Mode ?? _config.DefaultMode,
            priority,
            extraArgs);
        string label = priority > 0 ? "即実行しました" : "スタックしました";
        ShowToast($"{label}: {DownloadRequest.Describe(req)}", req);
        return true;
    }

    /// <summary>
    /// 入力形式: &lt;YouTube URL&gt; [--mode audio|video|--audio|--video]
    /// [--yt-dlpオプション ...]
    /// --mode / --audio / --video 以外のオプションは yt-dlp へそのまま渡す。
    /// </summary>
    public static TrayInput ParseStackedInput(string text)
    {
        string? url = ClipboardHelper.FindYoutubeUrl(text);
        if (url is null) return new TrayInput(null, null, []);

        string? mode = null;
        var extraArgs = new List<string>();
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            if (string.Equals(token, url, StringComparison.Ordinal))
                continue;

            if (token == "--mode")
            {
                if (i + 1 < tokens.Length && tokens[i + 1] is "audio" or "video")
                    mode = tokens[++i];
                continue;
            }
            if (token.StartsWith("--mode=", StringComparison.Ordinal))
            {
                string value = token["--mode=".Length..];
                if (value is "audio" or "video") mode = value;
                continue;
            }
            if (token is "--audio" or "--video")
            {
                mode = token == "--audio" ? "audio" : "video";
                continue;
            }

            if (!token.StartsWith("-", StringComparison.Ordinal))
                continue;

            extraArgs.Add(token);
            // --proxy URL や --playlist-items 1-3 のような値を持つオプション。
            if (!token.Contains('=')
                && i + 1 < tokens.Length)
            {
                string next = tokens[i + 1];
                bool isValue = !next.StartsWith("-", StringComparison.Ordinal)
                    && !string.Equals(next, url, StringComparison.Ordinal);
                if (isValue)
                    extraArgs.Add(tokens[++i]);
            }
        }

        return new TrayInput(url, mode, extraArgs);
    }

    public void ClearQueue()
    {
        int count = _queue.Clear();
        ShowToast(count > 0 ? $"キューを消去しました({count}件)" : "キューに未処理のものはありません");
    }

    public void ShowControlWindow()
    {
        if (_controlWindow is null) return;
        _controlWindow.Show();
        _controlWindow.Activate();
        _controlWindow.RefreshStatus(_queue.Status());
    }

    private const int MaxToasts = 5;

    public void ShowToast(string text, DownloadRequest? req = null, bool keepOpen = false)
    {
        while (_toasts.Count >= MaxToasts)
        {
            ToastWindow oldest = _toasts[0].Toast;
            _toasts.RemoveAt(0);
            oldest.Close();
        }

        var toast = new ToastWindow(text, keepOpen ? 0 : 6000);
        var entry = (toast, req);
        _toasts.Add(entry);
        toast.Closed += (_, _) =>
        {
            _toasts.Remove(entry);
            RestackToasts();
        };
        toast.SizeChanged += (_, _) => RestackToasts();
        toast.Show();
        toast.UpdateLayout();
        RestackToasts();
    }

    /// <summary>通知が重ならないように、管理ウィンドウの上へ順に積む。</summary>
    private void RestackToasts()
    {
        double offset = _controlWindow?.ActualHeight ?? 0;
        if (offset <= 0)
            offset = 190;
        offset += 8;
        foreach ((ToastWindow toast, _) in _toasts)
        {
            toast.PositionAt(offset);
            offset += toast.ActualHeight + 8;
        }
    }

    /// <summary>
    /// ダウンロード失敗(全体/一部)をトーストで通知する。
    /// 詳細は tray_issues.txt とログに残る。
    /// </summary>
    private void ShowFailureToast(DownloadRequest request)
    {
        string label = request.Error is not null
            ? "ダウンロード失敗"
            : $"一部失敗({request.FailureCount}件)";
        string text = $"{label}: {DownloadRequest.Describe(request)}";
        AppLogger.Warn(text);
        string reason = DownloadRequest.SummarizeReason(
            request.Failures.FirstOrDefault()?.Reason ?? request.Error);
        if (reason.Length > 0)
            text += $"{Environment.NewLine}{reason}";
        ShowToast($"{text}{Environment.NewLine}(クリックで閉じる)", keepOpen: true);
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        // favicon.ico から生成した、ApplicationIcon / installer と同じ
        // 複数サイズアイコンを埋め込みリソースから読む。
        // 外部ファイルの有無に依存しない。
        Assembly assembly = typeof(TrayApp).Assembly;
        using Stream stream = assembly.GetManifestResourceStream(
                "YtbDownloader.favicon.ico")
            ?? throw new InvalidOperationException(
                "埋め込みトレイアイコンが見つかりません。");
        using var icon = new System.Drawing.Icon(
            stream,
            WinForms.SystemInformation.SmallIconSize);
        return (System.Drawing.Icon)icon.Clone();
    }

    private void OnClipboardDownload()
    {
        string? text = ClipboardHelper.GetClipboardText();
        if (ClipboardHelper.FindYoutubeUrl(text) is null)
        {
            ShowToast("クリップボードにYouTube URLをコピーしてください。");
            return;
        }
        ConfirmAndEnqueue(text ?? "");
    }

    /// <summary>
    /// クリップボードの内容は画面に見えていないため、yt-dlp のオプションが
    /// 含まれる場合は内容を示して確認してから実行する。
    /// </summary>
    private void ConfirmAndEnqueue(string text)
    {
        TrayInput input = ParseStackedInput(text);
        if (input.ExtraArgs.Count == 0)
        {
            EnqueueFromInput(text);
            return;
        }
        if (_confirming) return;

        string options = string.Join(" ", input.ExtraArgs);
        // 長すぎると全文を画面で確認できないため、ここからは実行しない。
        if (options.Length > 500)
        {
            ShowToast("オプションが長すぎるため実行しません。入力欄に貼り付けて内容を確認してください。");
            return;
        }

        _confirming = true;
        try
        {
            var answer = System.Windows.MessageBox.Show(
                "コピーした内容に yt-dlp のオプションが含まれています。\n" +
                "心当たりがない場合は「いいえ」を選んでください。\n\n" +
                $"URL: {input.Url}\nオプション: {options}\n\n実行しますか?",
                "YTB Downloader - オプションの確認",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No);
            if (answer == System.Windows.MessageBoxResult.Yes)
                EnqueueFromInput(text);
        }
        finally
        {
            _confirming = false;
        }
    }

    public void OpenDownloadFolder()
    {
        try
        {
            Directory.CreateDirectory(_config.DownloadDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _config.DownloadDir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"保存先を開けませんでした: {ex.Message}");
            ShowToast("保存先を開けませんでした。");
        }
    }

    /// <summary>実行中項目の進捗・速度を含む表示文字列。</summary>
    public static string DescribeRunning(DownloadRequest req)
    {
        string text = DownloadRequest.Describe(req);
        if (req.Progress is null)
            return text;

        var parts = new List<string>();
        if (req.Progress.Percent is double percent)
            parts.Add($"{percent:F1}%");
        if (!string.IsNullOrEmpty(req.Progress.Speed))
            parts.Add(req.Progress.Speed);
        if (!string.IsNullOrEmpty(req.Progress.Eta))
            parts.Add($"ETA {req.Progress.Eta}");
        return parts.Count > 0 ? $"{text} | {string.Join(" ", parts)}" : text;
    }

    private void ApplyStatus(QueueStatus status)
    {
        _controlWindow?.RefreshStatus(status);

        if (status.Running is not null)
        {
            foreach ((ToastWindow toast, DownloadRequest? request) in _toasts)
            {
                if (ReferenceEquals(request, status.Running))
                    toast.Update($"実行中: {DescribeRunning(status.Running)}");
            }
        }

        if (_notifyIcon is null)
            return;

        string tip = status.IsBotPaused
            ? $"YTB Downloader: bot判定 [冷却中] " +
              $"[{status.CompletedCount}完了/{status.Queued.Count}待ち]"
            : status.IsOffline
            ? $"YTB Downloader: オフライン [一時停止中] " +
              $"[{status.CompletedCount}完了/{status.Queued.Count}待ち]"
            : status.Running is not null
            ? $"YTB Downloader: {DescribeRunning(status.Running)} " +
              $"[{status.CompletedCount}完了/{status.Queued.Count}待ち]"
            : status.Queued.Count > 0
                ? $"YTB Downloader: キュー済み({status.Queued.Count}件)"
                : "YTB Downloader";
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip; // NotifyIcon.Text limit
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_statusHandler is not null)
        {
            _queue.StatusChanged -= _statusHandler;
            _statusHandler = null;
        }

        if (_failureHandler is not null)
        {
            _queue.DownloadFailed -= _failureHandler;
            _failureHandler = null;
        }

        if (_successHandler is not null)
        {
            _queue.DownloadSucceeded -= _successHandler;
            _successHandler = null;
        }

        _queue.Stop();

        var toasts = _toasts.ToArray();
        _toasts.Clear();
        foreach (var (toast, _) in toasts)
            toast.Close();

        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _controlWindow?.ClosePermanently();
        _controlWindow = null;
    }
}
