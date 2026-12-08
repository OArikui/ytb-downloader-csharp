using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace YtbDownloader.Core;

/// <summary>
/// yt-dlp の stderr や .NET の例外が「ネットワーク系」かどうかを判定する分類器。
/// トレイキューと CLI で共通に使う。
///
/// ネットワーク系とするもの: 名前解決失敗、接続タイムアウト／リセット／拒否、
/// ネットワーク到達不能、ホストへの経路なし、接続確立の失敗など。
/// ネットワーク系としないもの: HTTP 403 / 404 / 429 等の応答があったもの、
/// 非公開動画・年齢制限・動画自体の取得不可など、サーバに到達したうえでの失敗。
/// </summary>
public static class NetworkErrorClassifier
{
    // HTTP 応答が返っている場合はサーバに到達しているため、本文に
    // ネットワーク語が混ざっていてもオフライン扱いにしない。
    private static readonly string[] HttpErrorMarkers =
    [
        "HTTP Error 403",
        "HTTP Error 404",
        "HTTP Error 410",
        "HTTP Error 429",
        "HTTP Error 500",
        "HTTP Error 502",
        "HTTP Error 503",
    ];

    // yt-dlp / urllib / .NET のネットワーク系エラーメッセージに現れる語。
    // 大文字小文字を区別せず部分一致で判定する。
    private static readonly string[] NetworkMarkers =
    [
        // 名前解決
        "getaddrinfo failed",
        "Name or service not known",
        "Temporary failure in name resolution",
        "NameResolutionFailure",
        "nodename nor servname provided",
        "Could not resolve host",
        "The remote name could not be resolved",
        // 接続・到達性
        "Connection timed out",
        "Connection reset",
        "Connection refused",
        "Connection aborted",
        "Network is unreachable",
        "Network unreachable",
        "No route to host",
        "Unable to connect",
        "Failed to establish a new connection",
        "Max retries exceeded",
        "A connection attempt failed",
        "An established connection was aborted",
        "Unable to read data from the transport connection",
        "The connection was closed",
        // urllib / yt-dlp 固有
        "urlopen error",
        "timed out",
        // Windows ソケットエラー番号 (WSAETIMEDOUT / WSAECONNREFUSED /
        // WSAEHOSTUNREACH / WSAENETUNREACH)
        "[Errno 10060]",
        "[Errno 10061]",
        "[Errno 10065]",
        "[Errno 10051]",
        "[WinError 10060]",
        "[WinError 10061]",
        "[WinError 10065]",
        "[WinError 10051]",
        // POSIX errno (ETIMEDOUT / ECONNREFUSED / EHOSTUNREACH / ENETUNREACH)
        "[Errno 110]",
        "[Errno 111]",
        "[Errno 113]",
        "[Errno 101]",
        "[Errno -2]",
        "[Errno -3]",
    ];

    /// <summary>yt-dlp の stderr 等のテキストがネットワーク系エラーかどうか。</summary>
    public static bool IsNetworkError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        foreach (string marker in HttpErrorMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        foreach (string marker in NetworkMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>.NET の例外がネットワーク系かどうか。呼び出し元のキャンセルは含めない。</summary>
    public static bool IsNetworkException(Exception? exception, CancellationToken ct = default)
    {
        if (exception is null)
            return false;

        // 呼び出し元がキャンセルした場合はネットワーク障害ではない。
        if (ct.IsCancellationRequested)
            return false;

        // HttpClient のタイムアウトは TaskCanceledException として現れる。
        // トークン未要求でのキャンセルはタイムアウトとみなす。
        if (exception is TaskCanceledException)
            return true;

        if (exception is OperationCanceledException)
            return false;

        if (exception is HttpRequestException httpException)
        {
            // サーバから応答が返っている場合（503 等）は、到達したうえでの
            // 失敗でありネットワーク障害ではない。StatusCode が無いもの
            // （接続確立前の失敗）はネットワーク系とする。
            return httpException.StatusCode is null;
        }

        if (exception is SocketException
            or WebException
            or IOException)
        {
            return true;
        }

        return exception.InnerException is not null
            && IsNetworkException(exception.InnerException, ct);
    }
}
