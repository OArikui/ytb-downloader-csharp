using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YtbDownloader.Tray;

/// <summary>
/// トレイ1回分の稼働状態。状態ファイルに JSON で保存する。
/// </summary>
public sealed record TrayRunState(
    [property: JsonPropertyName("clean_exit")] bool CleanExit,
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("started_at")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("last_seen")] DateTimeOffset LastSeen,
    [property: JsonPropertyName("exited_at")] DateTimeOffset? ExitedAt,
    [property: JsonPropertyName("exit_code")] int? ExitCode,
    [property: JsonPropertyName("version")] string? Version);

/// <summary>
/// トレイの「前回どう終わったか」を次回起動時に追えるようにする状態ファイル。
///
/// 背景: 2026-12-17、スケジュールタスクの既定設定
/// (StopIfGoingOnBatteries=true) により AC→バッテリー遷移でタスクごと
/// 停止され、トレイが終了ログなしで消えた。アプリ側に痕跡が無く、
/// イベントログと電源イベントを突き合わせるまで原因が分からなかった。
///
/// 方式: ログ行を増やすのではなく、ログディレクトリ配下の状態ファイルを
/// 起動時に clean_exit=false で書き、5分ごとに last_seen だけ更新し、
/// 正常終了時に clean_exit=true にする。次回起動時に前回が
/// clean_exit=false のままなら、前回はタスク停止・電源断・クラッシュ等で
/// 異常終了したと分かる (最終生存時刻は last_seen)。
/// 設定ファイルごとに分離するため、ファイル名に config ハッシュを含める。
///
/// 状態ファイルの読み書き失敗でトレイ自体を落とさないよう、全て best-effort。
/// </summary>
public sealed class TrayStateFile : IDisposable
{
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly object _lock = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _heartbeatInterval;
    private System.Threading.Timer? _timer;
    private TrayRunState? _current;
    private bool _disposed;

    public TrayStateFile(
        string logDir,
        string configKey,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? heartbeatInterval = null)
    {
        string key = configKey.Length > 16 ? configKey[..16] : configKey;
        StateFilePath = Path.Combine(logDir, $"tray-state-{key}.json");
        _clock = clock ?? (() => DateTimeOffset.Now);
        _heartbeatInterval = heartbeatInterval ?? DefaultHeartbeatInterval;
    }

    public string StateFilePath { get; }

    /// <summary>
    /// 前回の状態を読み、今回分を clean_exit=false で書いてハートビートを開始する。
    /// 戻り値は前回の状態 (無ければ null)。呼び出し側が
    /// <see cref="TrayRunState.CleanExit"/> が false なら異常終了として警告する。
    /// </summary>
    public TrayRunState? Start(string? version = null)
    {
        TrayRunState? previous = TryRead(StateFilePath);
        DateTimeOffset now = _clock();
        lock (_lock)
        {
            _current = new TrayRunState(
                CleanExit: false,
                Pid: Environment.ProcessId,
                StartedAt: now,
                LastSeen: now,
                ExitedAt: null,
                ExitCode: null,
                Version: version);
            WriteLocked(_current);
            if (_heartbeatInterval > TimeSpan.Zero)
            {
                _timer = new System.Threading.Timer(
                    _ => Heartbeat(),
                    null,
                    _heartbeatInterval,
                    _heartbeatInterval);
            }
        }
        return previous;
    }

    /// <summary>last_seen を現在時刻に更新する (タイマーから定期実行)。</summary>
    public void Heartbeat()
    {
        lock (_lock)
        {
            if (_disposed || _current is null || _current.CleanExit)
                return;
            _current = _current with { LastSeen = _clock() };
            WriteLocked(_current);
        }
    }

    /// <summary>正常終了を記録する。異常終了時は呼ばないこと。</summary>
    public void MarkCleanExit(int exitCode)
    {
        lock (_lock)
        {
            if (_current is null)
                return;
            DateTimeOffset now = _clock();
            _current = _current with
            {
                CleanExit = true,
                LastSeen = now,
                ExitedAt = now,
                ExitCode = exitCode,
            };
            WriteLocked(_current);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>状態ファイルを読む。無い・壊れている場合は null。</summary>
    public static TrayRunState? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<TrayRunState>(json, JsonOptions);
        }
        catch
        {
            // 壊れた状態ファイルで起動を止めない。前回不明として扱う。
            return null;
        }
    }

    private void WriteLocked(TrayRunState state)
    {
        try
        {
            string? dir = Path.GetDirectoryName(StateFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            // 書き込み途中で電源が落ちても前回分が壊れないよう、
            // 一時ファイルへ書いてから置き換える。
            string tmp = StateFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tmp, StateFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"TrayStateFile write failed: {ex.Message}");
        }
    }
}
