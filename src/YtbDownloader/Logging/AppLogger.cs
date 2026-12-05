using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Threading;

namespace YtbDownloader.Logging;

public static class AppLogger
{
    private static readonly object Sync = new();
    private static readonly AsyncLocal<string?> CurrentDlId = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex SecretKeyPattern = new(
        @"(?i)^(password|passwd|passphrase|pwd|(access|refresh|id|oauth|auth)?[_-]?token|client[_-]?secret|secret|api[_-]?key|private[_-]?key|authorization|cookie|signature|sig|key|jwt|session[_-]?id|sid)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex[] TextPatterns =
    [
        // Scheme URLs: consume only the authority userinfo, never a path @handle.
        new(@"(?i)((?:https?|socks[45]?|ftp)://)[^/?#\s""']+@", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        // Quoted JSON/config keys must be handled before the unquoted-key patterns.
        new(@"(?i)([""'](?:password|passwd|passphrase|pwd|access[_-]?token|refresh[_-]?token|id[_-]?token|oauth[_-]?token|auth[_-]?token|token|client[_-]?secret|secret|api[_-]?key|private[_-]?key|signature|sig|lsig|jwt|session[_-]?id|sid|authorization|proxy-authorization|cookie|set-cookie)[""']\s*[=:]\s*)(""[^""]*""|'[^']*')", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?im)(\b(?:authorization|proxy-authorization)\s*[:=]\s*)[^\r\n]*", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?im)(\b(?:cookie|set-cookie)\s*[:=]\s*)(?=[^;\s,]+=)[^\r\n]*", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?i)([?&#](?:password|passwd|passphrase|pwd|access[_-]?token|refresh[_-]?token|id[_-]?token|oauth[_-]?token|auth|auth[_-]?token|token|client[_-]?secret|secret|api[_-]?key|private[_-]?key|authorization|cookie|signature|sig|lsig|key|jwt|session[_-]?id|sid)=)[^&#\s]*", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?i)(?<![\w""'?&#])((?:password|passwd|passphrase|pwd)\s*[=:]\s*)(?!\[REDACTED\])(""[^""]*""|'[^']*'|[^,;\r\n}]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?i)(?<![\w""'?&#])((?:access[_-]?token|refresh[_-]?token|id[_-]?token|oauth[_-]?token|auth[_-]?token|client[_-]?secret|api[_-]?key|private[_-]?key|signature|sig|jwt|session[_-]?id)\s*[=:]\s*)(?!\[REDACTED\])(""[^""]*""|'[^']*'|[^\s,;&}\]]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        // A bare "Secret: filename.mp3" is more likely a title/filename than a credential label.
        new(@"(?i)(?<![\w""'?&#])(secret\s*[=:]\s*)(?!\[REDACTED\])(?![^\s,;&}\]]+\.(?:mp3|m4a|flac|wav|aac|ogg|opus|wma|mp4|mkv|webm|jpg|jpeg|png|webp)(?=$|[\s,;&}\]]))(""[^""]*""|'[^']*'|[^\s,;&}\]]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?i)\bBearer\s+[A-Za-z0-9._~+/-]+=*", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(--(?:password|username|api-key|video-password|ap-password|ap-username|cookies|cookies-from-browser|netrc-cmd|add-header)(?:=|\s+)|(?<!\S)-(?:u|p)\s+)(""[^""]*""|'[^']*'|\S+)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?i)(\bsecret\s*=\s*)(""[^""]*""|'[^']*'|[^\s,;&}\]]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        // Scheme-less user:password@host; constrain both password and host to avoid matching prose/paths.
        new(@"(?i)(?<![\w.+\-/])([^:/@\s""'\\]+):(?!//)([^/\\\s""']+)@((?:localhost(?![\w.-])|[\w-]+(?:\.[\w-]+)+|[\w-]+(?=:\d)))(?=[:/?#\s""']|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
    ];
    private static StreamWriter? _logWriter;
    private static StreamWriter? _jsonlWriter;
    private static string? _logFile;
    private static string? _jsonlFile;
    private static int _diagnosticWritten;

    public static string? LogFile { get { lock (Sync) return _logFile; } }
    public static string? JsonlFile { get { lock (Sync) return _jsonlFile; } }

    public static void Initialize(string logDir)
    {
        try
        {
            lock (Sync)
            {
                if (_logWriter is not null || _jsonlWriter is not null) return;
                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string baseName = $"ytbdl_{timestamp}";
                _logFile = Path.Combine(logDir, $"{baseName}.log");
                _jsonlFile = Path.Combine(logDir, $"{baseName}.jsonl");
                var encoding = new UTF8Encoding(false);
                try
                {
                    Directory.CreateDirectory(logDir);
                    _logWriter = new StreamWriter(_logFile, true, encoding) { AutoFlush = true };
                }
                catch (Exception ex) { _logWriter = null; ReportLoggerFailureOnce("log initialization failed", ex); }
                try
                {
                    Directory.CreateDirectory(logDir);
                    _jsonlWriter = new StreamWriter(_jsonlFile, true, encoding) { AutoFlush = true };
                }
                catch (Exception ex) { _jsonlWriter = null; ReportLoggerFailureOnce("JSONL initialization failed", ex); }
            }
        }
        catch (Exception ex) { ReportLoggerFailureOnce("logger initialization failed", ex); }
    }

    public static IDisposable BeginDownload(string dlId)
    {
        string? previous = CurrentDlId.Value;
        CurrentDlId.Value = string.IsNullOrWhiteSpace(dlId) ? null : dlId;
        return new DownloadLogScope(previous);
    }

    public static void Info(string message, string? dlId = null) => Write("INFO", message, dlId, "log", null);
    public static void Warn(string message, string? dlId = null) => Write("WARN", message, dlId, "log", null);
    public static void Error(string message, string? dlId = null) => Write("ERROR", message, dlId, "log", null);
    public static void Exception(string message, Exception exception, string? dlId = null) =>
        Write("ERROR", $"{message}{Environment.NewLine}{exception}", dlId, "exception",
            new { exception_type = exception.GetType().FullName });

    public static void Event(string eventName, string message, object? data = null,
        string level = "INFO", string? dlId = null) =>
        Write(level, message, dlId, eventName, data);

    private static void Write(string level, string message, string? dlId, string eventName, object? data)
    {
        // This method is an isolation boundary: no serialization, file, console, or disposal error escapes.
        try
        {
            string? effectiveDlId = string.IsNullOrWhiteSpace(dlId) ? CurrentDlId.Value : dlId;
            string safeMessage = Redact(message ?? string.Empty);
            object? safeData = SanitizeData(data);
            DateTimeOffset timestamp = DateTimeOffset.UtcNow;
            string localLine = $"{timestamp.LocalDateTime:yyyy-MM-dd HH:mm:ss} [{level}]";
            if (!string.IsNullOrEmpty(effectiveDlId)) localLine += $" [dl_id={effectiveDlId}]";
            if (!string.Equals(eventName, "log", StringComparison.Ordinal)) localLine += $" [{Redact(eventName)}]";
            localLine += $" {safeMessage}";
            if (safeData is not null) localLine += " " + JsonSerializer.Serialize(safeData, JsonOptions);
            var record = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["timestamp"] = timestamp.ToString("O"), ["level"] = level, ["dl_id"] = effectiveDlId,
                ["event"] = eventName, ["message"] = safeMessage, ["data"] = safeData,
            };
            string jsonLine = JsonSerializer.Serialize(record, JsonOptions);

            lock (Sync)
            {
                try { _logWriter?.WriteLine(localLine); } catch (Exception ex) { ReportLoggerFailureOnce("log write failed", ex); }
                try { _jsonlWriter?.WriteLine(jsonLine); } catch (Exception ex) { ReportLoggerFailureOnce("JSONL write failed", ex); }
            }
            try { Console.WriteLine(localLine); } catch { }
        }
        catch (Exception ex) { ReportLoggerFailureOnce("logger write failed", ex); }
    }

    private static object? SanitizeData(object? data)
    {
        if (data is null) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(data, JsonOptions));
            return SanitizeElement(document.RootElement);
        }
        catch { return Redact(data.ToString() ?? string.Empty); }
    }

    private static object? SanitizeElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (JsonProperty property in element.EnumerateObject())
                    values[property.Name] = IsSecretKey(property.Name) ? "[REDACTED]" : SanitizeElement(property.Value);
                return values;
            case JsonValueKind.Array: return element.EnumerateArray().Select(SanitizeElement).ToArray();
            case JsonValueKind.String: return Redact(element.GetString() ?? string.Empty);
            case JsonValueKind.Number: return element.Clone();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            default: return null;
        }
    }

    private static bool IsSecretKey(string key) => SecretKeyPattern.IsMatch(key);

    private static string Redact(string value)
    {
        string result = value;
        result = TextPatterns[0].Replace(result, "$1[REDACTED]@");
        result = TextPatterns[1].Replace(result, "$1[REDACTED]");
        result = TextPatterns[2].Replace(result, "$1[REDACTED]");
        result = TextPatterns[3].Replace(result, "$1[REDACTED]");
        result = TextPatterns[4].Replace(result, "$1[REDACTED]");
        result = TextPatterns[5].Replace(result, "$1[REDACTED]");
        result = TextPatterns[6].Replace(result, "$1[REDACTED]");
        result = TextPatterns[7].Replace(result, "$1[REDACTED]");
        result = TextPatterns[8].Replace(result, "Bearer [REDACTED]");
        result = TextPatterns[9].Replace(result, "$1[REDACTED]");
        result = TextPatterns[10].Replace(result, "$1[REDACTED]");
        result = TextPatterns[11].Replace(result, "$1:[REDACTED]@$3");
        return result;
    }

    private static void ReportLoggerFailureOnce(string operation, Exception exception)
    {
        if (Interlocked.Exchange(ref _diagnosticWritten, 1) != 0)
            return;

        // Keep diagnostics useful in Release builds without allowing logger failures
        // to interrupt downloads. Do not write exception messages, which may contain secrets.
        string diagnostic =
            $"[YtbDownloader] {operation}: {exception.GetType().Name}";
        try
        {
            Trace.WriteLine(diagnostic);
        }
        catch { }

        try
        {
            string diagnosticPath = Path.Combine(
                Path.GetTempPath(),
                "YtbDownloader-logger-failure.txt");
            using var stream = new FileStream(
                diagnosticPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.WriteLine($"{DateTimeOffset.Now:O} {diagnostic}");
        }
        catch
        {
            // Diagnostics are best-effort; never fail a download because this write failed.
        }
    }

    public static void Shutdown()
    {
        try
        {
            lock (Sync)
            {
                try { _logWriter?.Dispose(); } catch { }
                try { _jsonlWriter?.Dispose(); } catch { }
                _logWriter = null;
                _jsonlWriter = null;
            }
        }
        catch { }
    }

    private sealed class DownloadLogScope(string? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            CurrentDlId.Value = previous;
            _disposed = true;
        }
    }
}
