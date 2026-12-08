using System.Net.NetworkInformation;

namespace YtbDownloader.Core;

/// <summary>
/// 接続状態の監視。テストで差し替え可能にするための抽象化。
/// 実コードは OS の接続状態を使い、テストでは偽モニタを使う。
/// </summary>
public interface IConnectivityMonitor
{
    /// <summary>OS から見てネットワークに接続されているかどうか。</summary>
    bool IsOnline { get; }
}

/// <summary>
/// <see cref="NetworkInterface.GetIsNetworkAvailable"/> による実監視。
/// インターフェイスが上がっているかどうかだけを見るため、
/// 実際の到達性は yt-dlp / HTTP のエラー分類で補う。
/// </summary>
public sealed class SystemConnectivityMonitor : IConnectivityMonitor
{
    public bool IsOnline => NetworkInterface.GetIsNetworkAvailable();
}
