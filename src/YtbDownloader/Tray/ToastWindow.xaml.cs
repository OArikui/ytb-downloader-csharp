using System.Windows;
using System.Windows.Threading;

namespace YtbDownloader.Tray;

public partial class ToastWindow : Window
{
    private readonly DispatcherTimer? _timer;

    /// <param name="dismissAfterMs">0 の場合は自動で閉じない。</param>
    public ToastWindow(string message, int dismissAfterMs = 6000)
    {
        InitializeComponent();
        MessageText.Text = message;
        MouseLeftButtonUp += (_, _) => Close();
        if (dismissAfterMs > 0)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(dismissAfterMs) };
            _timer.Tick += (_, _) => Close();
            _timer.Start();
        }
    }

    public void Update(string message)
    {
        if (IsVisible) MessageText.Text = message;
    }

    /// <param name="bottomOffset">作業領域の下端から空ける高さ。</param>
    public void PositionAt(double bottomOffset)
    {
        var work = SystemParameters.WorkArea;
        Left = work.Right - ActualWidth - 8;
        Top = Math.Max(work.Top, work.Bottom - bottomOffset - ActualHeight - 8);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer?.Stop();
        base.OnClosed(e);
    }
}
