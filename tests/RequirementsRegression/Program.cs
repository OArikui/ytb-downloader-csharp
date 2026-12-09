using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using YtbDownloader.Cli;
using YtbDownloader.Config;
using YtbDownloader.Core;
using YtbDownloader.Queue;

int fail = 0;
void Check(string name, bool condition, string detail = "")
{
    if (!condition) fail++;
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name}{(detail.Length == 0 ? "" : $" :: {detail}")}");
}

var ok = NamingService.BuildAudioName(
    "Original Title", "Uploader", "Song (feat. Guest) (Club Remix)", "Artist",
    "video123", "https://www.youtube.com/watch?v=video123");
Check("naming ok", ok.IsOk && ok.Filename == "Song (feat. Guest) (Club Remix) - Artist", ok.Filename ?? "null");
Check("naming ok reasons", ok.Reasons.Count == 0);

var feat = NamingService.BuildAudioName("t", "u", "Song ft Guest", "Artist");
Check("feat normalized", feat.Filename == "Song (feat. Guest) - Artist", feat.Filename ?? "null");

var cover = NamingService.BuildAudioName(
    "Song 歌ってみた【Someone】", "Someone", "Song", "Original Artist");
Check("cover title does not override metadata",
    cover.Filename == "Song - Original Artist", cover.Filename ?? "null");

var missingTrack = NamingService.BuildAudioName("Artist - Song", "Uploader", null, "Artist");
Check("missing track quarantined by decision",
    !missingTrack.IsOk && missingTrack.Filename is null
    && missingTrack.Reasons.SequenceEqual(["metadata_missing_track"]));
var missingArtist = NamingService.BuildAudioName("Artist - Song", "Uploader", "Song", " ");
Check("missing artist quarantined by decision",
    !missingArtist.IsOk && missingArtist.Filename is null
    && missingArtist.Reasons.SequenceEqual(["metadata_missing_artist"]));
var missingBoth = NamingService.BuildAudioName("Artist - Song", "Uploader", null, null);
Check("missing both reasons",
    missingBoth.Reasons.SequenceEqual(["metadata_missing_track", "metadata_missing_artist"]));

var reserved = NamingService.BuildAudioName("t", "u", "CON", "Artist");
Check("reserved prefix with suffix is valid", reserved.Filename == "CON - Artist", reserved.Filename ?? "null");
Check("reserved filename", NamingService.SanitizeFilename("CON") == "_CON");
var artistFeat = NamingService.BuildAudioName("t", "u", "Song", "Artist feat. Guest");
Check("artist feat normalized",
    artistFeat.Filename == "Song (feat. Guest) - Artist", artistFeat.Filename ?? "null");
string longVideoName = NamingService.BuildVideoName(new string('a', 300), "video123456");
Check("long video name keeps id",
    longVideoName.Length <= 200 && longVideoName.EndsWith(" [video123456]", StringComparison.Ordinal),
    longVideoName);
var longName = NamingService.BuildAudioName("t", "u", new string('a', 300), "Artist");
Check("long filename capped", longName.Filename is { Length: <= 200 }, longName.Filename?.Length.ToString() ?? "null");

string root = Path.Combine(Path.GetTempPath(), "ytb-requirements-" + Guid.NewGuid().ToString("N"));
string downloads = Path.Combine(root, "downloads");
Directory.CreateDirectory(downloads);
try
{
    string source = Path.Combine(downloads, "Original [video123].mp3");
    File.WriteAllText(source, "audio");
    var manifest = new QuarantineManifest
    {
        DlId = "dl-test",
        VideoId = "video123",
        SourceUrl = "https://www.youtube.com/watch?v=video123",
        OriginalTitle = "Original",
        Uploader = "Uploader",
        Artist = "Artist",
        Reasons = ["metadata_missing_track"],
        PlaylistTitle = "Playlist",
        PlaylistId = "playlist123",
    };
    QuarantinePlacement placement = QuarantineService.Place(
        source, downloads, "Original [video123].mp3", manifest);
    Check("quarantine file moved",
        File.Exists(placement.FilePath)
        && placement.Manifest.CurrentFile == "_needs_review/Original [video123].mp3",
        placement.Manifest.CurrentFile);
    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(placement.ManifestPath));
    JsonElement m = doc.RootElement;
    Check("manifest fields",
        m.GetProperty("dl_id").GetString() == "dl-test"
        && m.GetProperty("video_id").GetString() == "video123"
        && m.GetProperty("track").ValueKind == JsonValueKind.Null
        && m.GetProperty("artist").GetString() == "Artist"
        && m.GetProperty("reasons")[0].GetString() == "metadata_missing_track"
        && m.GetProperty("playlist_id").GetString() == "playlist123");

    string manualSource = Path.Combine(downloads, "Manual [manual12345].mp3");
    File.WriteAllText(manualSource, "audio");
    QuarantinePlacement manual = QuarantineService.PlaceManual(
        manualSource, downloads, "dl-manual");
    Check("manual quarantine",
        File.Exists(manual.FilePath)
        && manual.Manifest.VideoId == "manual12345"
        && manual.Manifest.Reasons.SequenceEqual(["manual_quarantine"]));

    bool alreadyQuarantined = false;
    try
    {
        QuarantineService.PlaceManual(manual.FilePath, downloads, "dl-manual-2");
    }
    catch (InvalidOperationException)
    {
        alreadyQuarantined = true;
    }
    Check("manual quarantine rejects quarantined file", alreadyQuarantined);

    string ambiguousSource = Path.Combine(downloads, "Song [official].mp3");
    File.WriteAllText(ambiguousSource, "audio");
    QuarantinePlacement ambiguous = QuarantineService.PlaceManual(
        ambiguousSource, downloads, "dl-manual-ambiguous");
    Check("manual quarantine does not infer ambiguous id",
        ambiguous.Manifest.VideoId is null
        && ambiguous.Manifest.SourceUrl is null
        && ambiguous.Manifest.OriginalTitle is null);

    string blockedDownloads = Path.Combine(root, "blocked-downloads");
    Directory.CreateDirectory(blockedDownloads);
    File.WriteAllText(Path.Combine(blockedDownloads, "_needs_review"), "blocked");
    string blockedSource = Path.Combine(blockedDownloads, "Blocked [blocked1234].mp3");
    File.WriteAllText(blockedSource, "audio");
    QuarantinePlacement blocked = QuarantineService.Place(
        blockedSource,
        blockedDownloads,
        "Blocked [blocked1234].mp3",
        new QuarantineManifest
        {
            DlId = "dl-blocked",
            VideoId = "blocked1234",
            Reasons = ["metadata_missing_track"],
        });
    Check("blocked quarantine uses fallback",
        File.Exists(blocked.FilePath)
        && blocked.Manifest.CurrentFile.StartsWith(
            "_needs_review_failed/", StringComparison.Ordinal),
        blocked.Manifest.CurrentFile);

    string collisionDir = Path.Combine(root, "collision");
    Directory.CreateDirectory(Path.Combine(collisionDir, "Song.mp3"));
    Check("unique path avoids directory collision",
        QuarantineService.EnsureUniquePath(Path.Combine(collisionDir, "Song.mp3"))
            == Path.Combine(collisionDir, "Song (1).mp3"));
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}

CliOptions quarantine = CliOptions.Parse(["--quarantine", "song.mp3"]);
Check("cli quarantine", quarantine.QuarantinePath == "song.mp3" && quarantine.Error is null);
CliOptions conflict = CliOptions.Parse(["--quarantine", "song.mp3", "https://youtu.be/video123"]);
Check("cli quarantine conflict", conflict.Error is not null);
Check("cli quarantine tray conflict",
    CliOptions.Parse(["--quarantine", "song.mp3", "--tray"]).Error is not null);
Check("cli quarantine empty value",
    CliOptions.Parse(["--quarantine="]).Error is not null);
Check("cli quarantine option as value",
    CliOptions.Parse(["--quarantine", "--config", "config.toml"]).Error is not null);
Check("cli quarantine duplicate",
    CliOptions.Parse(["--quarantine", "a.mp3", "--quarantine", "b.mp3"]).Error is not null);

var sortedGenres = typeof(MusicBrainzGenreLookup).GetMethod(
    "SortedGenres", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new InvalidOperationException("SortedGenres not found");
using JsonDocument genreDoc = JsonDocument.Parse(
    """{"genres":[{"name":" Music ","count":100},{"name":" ","count":90},{"name":"J-Pop","count":10}]}""");
var genres = (List<string>)sortedGenres.Invoke(
    null, new object[] { genreDoc.RootElement, "genres" })!;
Check("Music genre excluded", genres.SequenceEqual(["J-Pop"]), string.Join(",", genres));

// --- v0.8.0 offline pause/resume: network error classification ---
Check("classifier dns failure",
    NetworkErrorClassifier.IsNetworkError(
        "ERROR: [youtube] abc12345678: Unable to download webpage: <urlopen error [Errno 11001] getaddrinfo failed>"));
Check("classifier name resolution",
    NetworkErrorClassifier.IsNetworkError(
        "ERROR: [youtube] abc12345678: Unable to download webpage: <urlopen error [Errno -3] Temporary failure in name resolution>"));
Check("classifier timeout",
    NetworkErrorClassifier.IsNetworkError(
        "ERROR: [youtube] abc12345678: Unable to download webpage: <urlopen error [Errno 110] Connection timed out>"));
Check("classifier reset",
    NetworkErrorClassifier.IsNetworkError(
        "ERROR: Unable to download webpage: <urlopen error [Errno 104] Connection reset by peer>"));
Check("classifier unreachable",
    NetworkErrorClassifier.IsNetworkError(
        "ERROR: [youtube] abc12345678: Unable to download webpage: <urlopen error [Errno 101] Network is unreachable>"));
Check("classifier no route",
    NetworkErrorClassifier.IsNetworkError(
        "ERROR: [youtube] abc12345678: Unable to download webpage: <urlopen error [Errno 113] No route to host>"));
Check("classifier 403 not network",
    !NetworkErrorClassifier.IsNetworkError(
        "ERROR: [youtube] abc12345678: Unable to download webpage: HTTP Error 403: Forbidden"));
Check("classifier 404 not network",
    !NetworkErrorClassifier.IsNetworkError(
        "ERROR: [youtube] abc12345678: Unable to download webpage: HTTP Error 404: Not Found"));
Check("classifier private not network",
    !NetworkErrorClassifier.IsNetworkError(
        "ERROR: [youtube] abc12345678: Private video. Sign in if you've been granted access to this video"));
Check("classifier age restriction not network",
    !NetworkErrorClassifier.IsNetworkError(
        "ERROR: [youtube] abc12345678: Sign in to confirm your age"));
Check("classifier empty not network",
    !NetworkErrorClassifier.IsNetworkError(null) && !NetworkErrorClassifier.IsNetworkError(""));
Check("classifier http exception",
    NetworkErrorClassifier.IsNetworkException(
        new HttpRequestException("x", new SocketException(11001))));
Check("classifier socket exception",
    NetworkErrorClassifier.IsNetworkException(new SocketException(10060)));
Check("classifier generic exception not network",
    !NetworkErrorClassifier.IsNetworkException(new InvalidOperationException("x")));
Check("classifier caller cancellation not network",
    !NetworkErrorClassifier.IsNetworkException(
        new OperationCanceledException(), new CancellationToken(canceled: true)));
Check("classifier http 503 not network",
    !NetworkErrorClassifier.IsNetworkException(
        new HttpRequestException("x", null, System.Net.HttpStatusCode.ServiceUnavailable)));
Check("classifier http no status is network",
    NetworkErrorClassifier.IsNetworkException(new HttpRequestException("x")));
Check("offline exception is invalid operation",
    new OfflineException("x") is InvalidOperationException);

// --- v0.9.0 age restriction: metadata failure recorded, not crashed ---
var metadataFailureMessage = typeof(YtDlpBackend).GetMethod(
    "MetadataFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new InvalidOperationException("MetadataFailureMessage not found");
Check("metadata failure age message",
    (string)metadataFailureMessage.Invoke(
        null, new object[] { "ERROR: [youtube] x: Sign in to confirm your age. This video may be inappropriate." })!
        == "年齢確認が必要なため動画情報を取得できませんでした。");
Check("metadata failure generic message",
    (string)metadataFailureMessage.Invoke(null, new object[] { "ERROR: something else" })!
        == "動画情報を取得できませんでした。");

var parseExtractionJson = typeof(YtDlpBackend).GetMethod(
    "ParseExtractionJson", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new InvalidOperationException("ParseExtractionJson not found");
using (JsonDocument nullDoc = (JsonDocument)parseExtractionJson.Invoke(null, new object[] { "null", "" })!)
{
    Check("parse null json root is null", nullDoc.RootElement.ValueKind == JsonValueKind.Null);
}
bool parseInvalidThrows = false;
try
{
    parseExtractionJson.Invoke(null, new object[] { "not json", "" });
}
catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException inner
    && inner.Message == "動画情報を取得できませんでした。")
{
    parseInvalidThrows = true;
}
Check("parse invalid json throws clean failure", parseInvalidThrows);

var nonObjectRootFailure = typeof(YtDlpBackend).GetMethod(
    "NonObjectRootFailure", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new InvalidOperationException("NonObjectRootFailure not found");
using (JsonDocument nullDoc = JsonDocument.Parse("null"))
{
    Exception? dnsFailure = (Exception?)nonObjectRootFailure.Invoke(
        null,
        new object[]
        {
            nullDoc.RootElement,
            "ERROR: [youtube] x: Unable to download API page: Failed to resolve 'www.youtube.com' ([Errno 11001] getaddrinfo failed)",
            "offline",
        });
    Check("null json with DNS failure is offline", dnsFailure is OfflineException);

    Exception? ageFailure = (Exception?)nonObjectRootFailure.Invoke(
        null,
        new object[]
        {
            nullDoc.RootElement,
            "ERROR: [youtube] x: Sign in to confirm your age. This video may be inappropriate.",
            "offline",
        });
    Check("null json with age restriction is clean failure",
        ageFailure is InvalidOperationException
        && ageFailure is not OfflineException
        && ageFailure.Message == "年齢確認が必要なため動画情報を取得できませんでした。");
}

// --- v0.8.0 offline pause/resume: queue with fake monitor + fake backend ---
// 実ネットワークの切断には依存しない。偽モニタでオフライン→オンラインを再現する。
string queueRoot = Path.Combine(Path.GetTempPath(), "ytb-requirements-queue-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(queueRoot);
try
{
    var fakeMonitor = new FakeConnectivityMonitor { IsOnline = false };
    var fakeBackend = new FakeOfflineBackend { Monitor = fakeMonitor, FailDownloadTimes = 1 };
    var queueConfig = new AppConfig
    {
        DownloadDir = Path.Combine(queueRoot, "downloads"),
        ArchiveFile = Path.Combine(queueRoot, "archive.txt"),
        LogDir = Path.Combine(queueRoot, "logs"),
        FfmpegLocation = "ffmpeg",
        OfflinePause = true,
        ConnectivityCheckIntervalSeconds = 1,
    };
    var queue = new DownloadQueue(queueConfig, fakeBackend, fakeMonitor);
    bool seenOffline = false;
    queue.StatusChanged += status => { if (status.IsOffline) seenOffline = true; };
    queue.Start();
    DownloadRequest queued = queue.Enqueue("https://www.youtube.com/watch?v=fake12345", "video");
    Thread.Sleep(2500);
    Check("queue does not start while offline", fakeBackend.DownloadCalls == 0,
        fakeBackend.DownloadCalls.ToString());
    Check("queue reports offline", queue.Status().IsOffline);
    Check("probe waits for reconnect", !queued.TitleProbed);
    fakeMonitor.IsOnline = true;
    bool done = SpinWait.SpinUntil(() => queued.Done, TimeSpan.FromSeconds(15));
    Check("queue resumes after reconnect", done);
    Check("interrupted download retried", fakeBackend.DownloadCalls == 2,
        fakeBackend.DownloadCalls.ToString());
    Check("queue completed count", queue.Status().CompletedCount == 1,
        queue.Status().CompletedCount.ToString());
    Check("queue online after reconnect", !queue.Status().IsOffline);
    Check("offline status observed", seenOffline);
    // プローブの再試行はダウンロードとは別タスクのため、完了を待ってから判定する。
    bool probed = SpinWait.SpinUntil(() => queued.TitleProbed, TimeSpan.FromSeconds(10));
    Check("probe retried after reconnect",
        probed && queued.Title == "Fake Title", queued.Title ?? "null");
    queue.Stop();
}
finally
{
    try { Directory.Delete(queueRoot, recursive: true); } catch { }
}

Console.WriteLine(fail == 0 ? "ALL PASS" : $"{fail} FAILED");
return fail == 0 ? 0 : 1;

sealed class FakeConnectivityMonitor : IConnectivityMonitor
{
    public bool IsOnline { get; set; } = true;
}

sealed class FakeOfflineBackend : IDownloadBackend
{
    public required FakeConnectivityMonitor Monitor { get; init; }
    public int DownloadCalls { get; private set; }
    public int FailDownloadTimes { get; init; } = 1;

    public Task<DownloadInfo> ProbeAsync(
        DownloadRequest request, AppConfig config, CancellationToken ct = default)
    {
        if (!Monitor.IsOnline)
            throw new OfflineException("fake offline probe");
        return Task.FromResult(new DownloadInfo("single", "Fake Title", "fake12345"));
    }

    public Task DownloadAsync(
        DownloadRequest request,
        AppConfig config,
        Action<DownloadInfo>? infoCallback,
        Action<DownloadProgress>? progressCallback = null,
        CancellationToken ct = default)
    {
        DownloadCalls++;
        if (DownloadCalls <= FailDownloadTimes)
            throw new OfflineException("fake offline download");
        request.SavedFiles.Add(Path.Combine(config.DownloadDir, "Fake Title [fake12345].mp4"));
        return Task.CompletedTask;
    }
}