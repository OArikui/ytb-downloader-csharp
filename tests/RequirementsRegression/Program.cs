using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using YtbDownloader.Cli;
using YtbDownloader.Config;
using YtbDownloader.Core;
using YtbDownloader.Queue;
using YtbDownloader.Tray;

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

// --- v0.11.0 feat full-width parentheses / artist deduplication ---
var fullWidthFeat = NamingService.BuildAudioName(
    "t", "u", "NEKO GABBER （feat. 星宮とと）", "TEMPLIME, TOTO HOSHIMIYA");
Check("full-width feat parentheses",
    fullWidthFeat.Filename == "NEKO GABBER (feat. 星宮とと) - TEMPLIME, TOTO HOSHIMIYA",
    fullWidthFeat.Filename ?? "null");
var fullWidthOpenFeat = NamingService.BuildAudioName(
    "t", "u", "スーパーノヴァ （feat. 音街ウナ)", "r-906, Una Otomachi");
Check("full-width open feat parenthesis",
    fullWidthOpenFeat.Filename == "スーパーノヴァ (feat. 音街ウナ) - r-906, Una Otomachi",
    fullWidthOpenFeat.Filename ?? "null");
var fullWidthNoCloseFeat = NamingService.BuildAudioName(
    "t", "u", "密かな晩夏、君の死のあとで （feat. 葛駄夜音", "garakuta kuraku, Kuzuda Yone UTAU");
Check("full-width feat without close",
    fullWidthNoCloseFeat.Filename
        == "密かな晩夏、君の死のあとで (feat. 葛駄夜音) - garakuta kuraku, Kuzuda Yone UTAU",
    fullWidthNoCloseFeat.Filename ?? "null");
Check("no double parenthesis from full-width feat",
    fullWidthFeat.Filename is not null && !fullWidthFeat.Filename.Contains("( (")
    && fullWidthOpenFeat.Filename is not null && !fullWidthOpenFeat.Filename.Contains("( (")
    && fullWidthNoCloseFeat.Filename is not null && !fullWidthNoCloseFeat.Filename.Contains("( ("));
var duplicatedArtists = NamingService.BuildAudioName(
    "t", "u", "Battle Gear",
    "BOURYOKUTEKINIKAWAII, Generation Z, gaburyu, nyankobrq, gaburyu, nyankobrq");
Check("artist list deduplicated in filename",
    duplicatedArtists.Filename
        == "Battle Gear - BOURYOKUTEKINIKAWAII, Generation Z, gaburyu, nyankobrq",
    duplicatedArtists.Filename ?? "null");
Check("artist list deduplicated in decision",
    duplicatedArtists.Artist == "BOURYOKUTEKINIKAWAII, Generation Z, gaburyu, nyankobrq",
    duplicatedArtists.Artist ?? "null");
Check("dedupe artists exact match only",
    NamingService.DedupeArtists("Artist, artist, Artist , Other, Other")
        == "Artist, artist, Other");
Check("dedupe artists empty parts",
    NamingService.DedupeArtists(" , Artist, ,") == "Artist"
    && NamingService.DedupeArtists("") == "");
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
        GenreSource = "recording",
        GenreRecordingId = "recording123",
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
        && m.GetProperty("genre_source").GetString() == "recording"
        && m.GetProperty("genre_recording_id").GetString() == "recording123"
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

    // --- v0.11.0 playlist quarantine subfolder ---
    string listDir = Path.Combine(downloads, "Fake Playlist");
    Directory.CreateDirectory(listDir);
    string listSource = Path.Combine(listDir, "Original Missing [missing123].mp3");
    File.WriteAllText(listSource, "audio");
    var listManifest = new QuarantineManifest
    {
        DlId = "dl-list",
        VideoId = "missing123",
        Reasons = ["metadata_missing_track"],
        PlaylistTitle = "Fake Playlist",
        PlaylistId = "playlist123",
    };
    QuarantinePlacement listPlacement = QuarantineService.Place(
        listSource, downloads, "Original Missing [missing123].mp3",
        listManifest, listDirectory: listDir);
    Check("playlist quarantine goes to subfolder",
        File.Exists(listPlacement.FilePath)
        && listPlacement.Manifest.CurrentFile
            == "Fake Playlist/_needs_review/Original Missing [missing123].mp3"
        && File.Exists(listPlacement.ManifestPath)
        && Path.GetDirectoryName(listPlacement.ManifestPath)
            == Path.Combine(listDir, "_needs_review"),
        listPlacement.Manifest.CurrentFile);
    Check("nested quarantine recognized",
        QuarantineService.IsInQuarantine(listPlacement.FilePath, downloads));
    Check("top-level quarantine recognized",
        QuarantineService.IsInQuarantine(placement.FilePath, downloads));
    Check("library file not in quarantine",
        !QuarantineService.IsInQuarantine(
            Path.Combine(listDir, "Song - Artist.mp3"), downloads)
        && !QuarantineService.IsInQuarantine(
            Path.Combine(downloads, "Song - Artist.mp3"), downloads));
    Check("outside download dir not in quarantine",
        !QuarantineService.IsInQuarantine(
            Path.Combine(root, "elsewhere", "_needs_review", "Song.mp3"), downloads));
    bool nestedManualRejected = false;
    try
    {
        QuarantineService.PlaceManual(listPlacement.FilePath, downloads, "dl-manual-3");
    }
    catch (InvalidOperationException)
    {
        nestedManualRejected = true;
    }
    Check("manual quarantine rejects nested quarantined file", nestedManualRejected);
    Check("quarantine directory for list",
        QuarantineService.QuarantineDirectory(downloads, listDir)
            == Path.Combine(listDir, "_needs_review")
        && QuarantineService.QuarantineDirectory(downloads, null)
            == Path.Combine(downloads, "_needs_review")); 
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


// --- v0.10.0 genre decoupling: uploader normalization ---
Check("normalize EminemMusic",
    MusicBrainzGenreLookup.NormalizeUploaderArtist("EminemMusic")
        .SequenceEqual(["Eminem"]));
Check("normalize YOASOBI",
    MusicBrainzGenreLookup.NormalizeUploaderArtist("YOASOBI")
        .SequenceEqual(["YOASOBI"]));
Check("normalize jawed",
    MusicBrainzGenreLookup.NormalizeUploaderArtist("jawed")
        .SequenceEqual(["jawed"]));
Check("normalize generic only",
    MusicBrainzGenreLookup.NormalizeUploaderArtist("Official Music").Count == 0);
Check("normalize split parts",
    MusicBrainzGenreLookup.NormalizeUploaderArtist("Ayase / YOASOBI")
        .SequenceEqual(["Ayase", "YOASOBI"]));
Check("normalize spaced suffixes",
    MusicBrainzGenreLookup.NormalizeUploaderArtist("Artist Official Channel")
        .SequenceEqual(["Artist"]));
Check("normalize vevo tail",
    MusicBrainzGenreLookup.NormalizeUploaderArtist("EminemVEVO")
        .SequenceEqual(["Eminem"]));
Check("normalize caps at two",
    MusicBrainzGenreLookup.NormalizeUploaderArtist("A One / B Two / C Three").Count == 2);
Check("normalize empty",
    MusicBrainzGenreLookup.NormalizeUploaderArtist(" ").Count == 0
    && MusicBrainzGenreLookup.NormalizeUploaderArtist(null).Count == 0);

// --- v0.10.0 genre decoupling: acceptance gates ---
var gateReject = MusicBrainzGenreLookup.AcceptCandidate(
    "Me At The Zoo", ["Kotter548"], 100, "Me at the zoo", "jawed");
Check("gate rejects nonsense artist",
    !gateReject.Accepted && gateReject.RejectedGate == "artist");
var gateAccept = MusicBrainzGenreLookup.AcceptCandidate(
    "Mockingbird (video)", ["Eminem"], 100,
    "Eminem - Mockingbird [Official Music Video]", "Eminem");
Check("gate accepts correct candidate", gateAccept.Accepted);
var gateScore = MusicBrainzGenreLookup.AcceptCandidate(
    "Mockingbird", ["Eminem"], 80,
    "Eminem - Mockingbird [Official Music Video]", "Eminem");
Check("gate rejects low score",
    !gateScore.Accepted && gateScore.RejectedGate == "score");
var gateTitle = MusicBrainzGenreLookup.AcceptCandidate(
    "Completely Different", ["Eminem"], 100,
    "Eminem - Mockingbird [Official Music Video]", "Eminem");
Check("gate rejects unrelated title",
    !gateTitle.Accepted && gateTitle.RejectedGate == "title");
var gateJapanese = MusicBrainzGenreLookup.AcceptCandidate(
    "夜に駆ける", ["YOASOBI"], 100, "YOASOBI - 夜に駆ける (Official Music Video)", "YOASOBI");
Check("gate accepts japanese title", gateJapanese.Accepted);

// --- v0.10.0 ffprobe genre verification ---
Check("residual Music when expected empty",
    GenreTagVerification.IsResidual("Music", null));
Check("residual category when expected empty",
    GenreTagVerification.IsResidual("People & Blogs", ""));
Check("residual mismatch genre",
    GenreTagVerification.IsResidual("Music", "hip hop"));
Check("no residual matching genre",
    !GenreTagVerification.IsResidual("hip hop", "Hip Hop"));
Check("no residual empty tag",
    !GenreTagVerification.IsResidual(null, null)
    && !GenreTagVerification.IsResidual(" ", "hip hop"));
Check("category name detection",
    GenreTagVerification.IsCategoryName("Gaming")
    && !GenreTagVerification.IsCategoryName("hip hop"));
Check("parse ffprobe genre",
    GenreTagVerification.ParseFfprobeGenre(
        """{"format":{"tags":{"genre":"Music"}}}""") == "Music");
Check("parse ffprobe genre uppercase key",
    GenreTagVerification.ParseFfprobeGenre(
        """{"format":{"tags":{"GENRE":"J-Pop"}}}""") == "J-Pop");
Check("parse ffprobe no tags",
    GenreTagVerification.ParseFfprobeGenre("""{"format":{}}""") is null);

// --- v0.10.0 downloaded file identification fallback ---
string resolverRoot = Path.Combine(
    Path.GetTempPath(), "ytb-requirements-resolver-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(resolverRoot);
try
{
    DateTime completed = new(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
    string actual = Path.Combine(resolverRoot, "日本語タイトル [mojibake123].mp3");
    File.WriteAllText(actual, "audio");
    File.SetLastWriteTimeUtc(actual, completed.AddMinutes(-1));
    string reported = Path.Combine(resolverRoot, "�^�C�g�� [mojibake123].mp3");
    var resolved = DownloadedFileResolver.Resolve(
        resolverRoot, "mojibake123", reported, completed, []);
    Check("resolver finds mojibake path by video id",
        resolved.Path == Path.GetFullPath(actual)
        && resolved.Method == DownloadedFileResolver.MethodVideoIdMtime,
        resolved.Path ?? "null");

    string exactName = Path.Combine(resolverRoot, "Exact [exact12345].mp3");
    string otherName = Path.Combine(resolverRoot, "Other [exact12345].mp3");
    File.WriteAllText(exactName, "audio");
    File.WriteAllText(otherName, "audio");
    File.SetLastWriteTimeUtc(exactName, completed.AddHours(-2));
    File.SetLastWriteTimeUtc(otherName, completed);
    var filenameFirst = DownloadedFileResolver.Resolve(
        resolverRoot, "exact12345",
        Path.Combine(resolverRoot, "Exact [exact12345].mp3"), completed, []);
    Check("resolver filename match wins over mtime",
        filenameFirst.Path == Path.GetFullPath(exactName)
        && filenameFirst.Method == DownloadedFileResolver.MethodFilenameMatch,
        filenameFirst.Path ?? "null");

    string partialName = Path.Combine(resolverRoot, "Song (Live) [partial123].mp3");
    string partialOther = Path.Combine(resolverRoot, "Other [partial123].mp3");
    File.WriteAllText(partialName, "audio");
    File.WriteAllText(partialOther, "audio");
    File.SetLastWriteTimeUtc(partialName, completed.AddHours(-2));
    File.SetLastWriteTimeUtc(partialOther, completed.AddMinutes(-1));
    var partialNotMatch = DownloadedFileResolver.Resolve(
        resolverRoot, "partial123",
        Path.Combine(resolverRoot, "Song [partial123].mp3"), completed, []);
    Check("resolver partial filename is not a match",
        partialNotMatch.Path == Path.GetFullPath(partialOther)
        && partialNotMatch.Method == DownloadedFileResolver.MethodVideoIdMtime,
        partialNotMatch.Path ?? "null");

    string older = Path.Combine(resolverRoot, "Older [mtime12345].mp3");
    string newer = Path.Combine(resolverRoot, "Newer [mtime12345].mp3");
    File.WriteAllText(older, "audio");
    File.WriteAllText(newer, "audio");
    File.SetLastWriteTimeUtc(older, completed.AddHours(-1));
    File.SetLastWriteTimeUtc(newer, completed.AddMinutes(-1));
    var mtimeFirst = DownloadedFileResolver.Resolve(
        resolverRoot, "mtime12345",
        Path.Combine(resolverRoot, "� [mtime12345].mp3"), completed, []);
    Check("resolver mtime closest wins",
        mtimeFirst.Path == Path.GetFullPath(newer),
        mtimeFirst.Path ?? "null");

    string ambigA = Path.Combine(resolverRoot, "A [ambig12345].mp3");
    string ambigB = Path.Combine(resolverRoot, "B [ambig12345].mp3");
    File.WriteAllText(ambigA, "audio");
    File.WriteAllText(ambigB, "audio");
    File.SetLastWriteTimeUtc(ambigA, completed.AddMinutes(-5));
    File.SetLastWriteTimeUtc(ambigB, completed.AddMinutes(-5));
    var ambiguous = DownloadedFileResolver.Resolve(
        resolverRoot, "ambig12345",
        Path.Combine(resolverRoot, "� [ambig12345].mp3"), completed, []);
    Check("resolver ambiguous tie fails",
        ambiguous.Path is null
        && ambiguous.FailureReason == DownloadedFileResolver.ReasonFileAmbiguous
        && ambiguous.AmbiguousCandidates.Count == 2
        && ambiguous.AmbiguousCandidates.All(candidate =>
            candidate.LastWriteTimeUtc == completed.AddMinutes(-5)
            && candidate.DeltaTicks == TimeSpan.FromMinutes(5).Ticks)
        && ambiguous.AmbiguousCandidates.Select(candidate => candidate.Path)
            .OrderBy(path => path, StringComparer.Ordinal)
            .SequenceEqual(
                new[] { Path.GetFullPath(ambigA), Path.GetFullPath(ambigB) }
                    .OrderBy(path => path, StringComparer.Ordinal)));

    var claimed = DownloadedFileResolver.Resolve(
        resolverRoot, "mojibake123", reported, completed, [actual]);
    Check("resolver excludes claimed file",
        claimed.Path is null
        && claimed.FailureReason == DownloadedFileResolver.ReasonFileNotFound);

    string sidecar = Path.Combine(resolverRoot, "Thumb [sidecar123].jpg");
    File.WriteAllText(sidecar, "image");
    var sidecarOnly = DownloadedFileResolver.Resolve(
        resolverRoot, "sidecar123",
        Path.Combine(resolverRoot, "� [sidecar123].mp3"), completed, []);
    Check("resolver ignores sidecar files", sidecarOnly.Path is null);

    var notFound = DownloadedFileResolver.Resolve(
        resolverRoot, "missing9999",
        Path.Combine(resolverRoot, "� [missing9999].mp3"), completed, []);
    Check("resolver not found fails",
        notFound.Path is null
        && notFound.FailureReason == DownloadedFileResolver.ReasonFileNotFound);
}
finally
{
    try { Directory.Delete(resolverRoot, recursive: true); } catch { }
}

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

// --- 0.11.1 small fixes ---
var privateStatic = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
var filterExtra = typeof(YtDlpBackend).GetMethod("FilterExtraArgs", privateStatic)!;
string Filtered(params string[] input) => string.Join(" ",
    (IReadOnlyList<string>)filterExtra.Invoke(null, [(IReadOnlyList<string>)input])!);

foreach (string[] reservedInput in new string[][]
{
    ["-o", "x"], ["-ox"], ["-xo", "x"], ["-P", "dir"], ["-Pdir"], ["-O", "title"],
    ["--output=x"], ["--download-arch", "a.txt"], ["--paths", "dir"], ["--ffmpeg-loc=x"],
})
{
    string rest = Filtered(reservedInput);
    Check($"reserved removed: {string.Join(" ", reservedInput)}", rest.Length == 0, rest);
}
string allowed = "--exec=calc --proxy http://h:1 -f best --yes-playlist -x --no-download-archive -F";
Check("run options are kept", Filtered(allowed.Split(' ')) == allowed, Filtered(allowed.Split(' ')));

var preferSingle = typeof(YtDlpBackend).GetMethod("PreferSingleVideoUrl", privateStatic)!;
string Prefer(string url, params string[] extra) =>
    (string)preferSingle.Invoke(null, [url, (IReadOnlyList<string>)extra])!;
Check("watch with list becomes single",
    !Prefer("https://www.youtube.com/watch?v=abc123&list=RDabc").Contains("list="));
Check("youtu.be with list becomes single",
    Prefer("https://youtu.be/abc123?list=PL1") == "https://youtu.be/abc123");
foreach (string keep in new[]
{
    "https://www.youtube.com/playlist?list=PL1",
    "https://www.youtube.com/watch?v=abc123&list=PL1&index=2",
    "https://www.youtube.com/watch?v=abc123",
})
    Check($"url unchanged: {keep}", Prefer(keep) == keep, Prefer(keep));
Check("--yes-playlist keeps list",
    Prefer("https://www.youtube.com/watch?v=abc123&list=PL1", "--yes-playlist").Contains("list=PL1"));

var reasonRequest = new DownloadRequest { Url = "u", Mode = "video" };
Check("result label: nothing saved", DownloadRequest.DescribeResult(reasonRequest).Contains("保存されたファイルなし"));
reasonRequest.SavedFiles.Add("a.mp3");
Check("result label: done", DownloadRequest.DescribeResult(reasonRequest) == "完了");
reasonRequest.NeedsReviewFiles.Add("a.mp3");
Check("result label: needs review", DownloadRequest.DescribeResult(reasonRequest).Contains("要確認 1件"));
reasonRequest.Skipped = true;
Check("result label: skipped", DownloadRequest.DescribeResult(reasonRequest).Contains("スキップ"));
Check("reason uses last ERROR line",
    DownloadRequest.SummarizeReason("failed (code 1)\r\nWARNING: w\nERROR: first\nERROR: last\n") == "ERROR: last");
Check("reason is truncated", DownloadRequest.SummarizeReason(new string('a', 300)).Length == 201);

var successMonitor = new FakeConnectivityMonitor();
var successQueue = new DownloadQueue(
    AppConfig.CreateDefault(Path.GetTempPath()),
    new FakeOfflineBackend { Monitor = successMonitor, FailDownloadTimes = 0 },
    successMonitor);
using (var succeeded = new ManualResetEventSlim())
{
    successQueue.DownloadSucceeded += _ => succeeded.Set();
    successQueue.Start();
    successQueue.Enqueue("https://youtu.be/fake12345", "video");
    Check("success event raised", succeeded.Wait(TimeSpan.FromSeconds(10)));
    successQueue.Stop();
}

// --- bot 判定冷却中の強制リトライ／冷却明け自動再投入 ---
AppConfig BotConfig(double cooldownMinutes) => new()
{
    DownloadDir = Path.Combine(Path.GetTempPath(), "ytb-bot-test-downloads"),
    ArchiveFile = Path.Combine(Path.GetTempPath(), "ytb-bot-test-archive.txt"),
    LogDir = Path.Combine(Path.GetTempPath(), "ytb-bot-test-logs"),
    FfmpegLocation = "ffmpeg",
    OfflinePause = false,
    BotCooldownMinutes = cooldownMinutes,
};
var botMonitor = new FakeConnectivityMonitor();

// 失敗ジョブを再投入して即実行し、後続ジョブより先に成功する。
{
    var backend = new FakeBotBackend { FailDownloadTimes = 1 };
    var queue = new DownloadQueue(BotConfig(60), backend, botMonitor);
    queue.Start();
    Check("force retry: false when not cooling", !queue.ForceRetryBotPaused());
    DownloadRequest failed = queue.Enqueue(
        "https://www.youtube.com/watch?v=botfail1234", "audio",
        extraArgs: ["--proxy", "http://example.invalid:1"]);
    bool cooling = SpinWait.SpinUntil(
        () => failed.Done && queue.Status().IsBotPaused, TimeSpan.FromSeconds(10));
    Check("force retry: bot failure starts cooldown", cooling);
    QueueStatus coolingStatus = queue.Status();
    Check("force retry: status exposes retry availability",
        coolingStatus.CanForceRetryBot && coolingStatus.HasBotFailedRequest);
    queue.Enqueue("https://www.youtube.com/watch?v=nextjob1234", "video");
    Check("force retry: accepted during cooldown", queue.ForceRetryBotPaused());
    bool finished = SpinWait.SpinUntil(
        () => queue.Status().CompletedCount == 3, TimeSpan.FromSeconds(10));
    Check("force retry: retry and next job complete", finished,
        queue.Status().CompletedCount.ToString());
    IReadOnlyList<DownloadRequest> calls = backend.DownloadRequests;
    Check("force retry: failed job requeued first",
        calls.Count == 3
        && calls[1].Url == failed.Url
        && calls[2].Url == "https://www.youtube.com/watch?v=nextjob1234",
        string.Join(",", calls.Select(c => c.Url)));
    Check("force retry: retry is a new request carrying metadata",
        calls.Count == 3
        && calls[1].DlId != failed.DlId
        && calls[1].Mode == "audio"
        && calls[1].Priority == 1
        && calls[1].ExtraArgs.SequenceEqual(["--proxy", "http://example.invalid:1"])
        && calls[1].Title == "Fake Title"
        && calls[1].ResolvedTitle == "Fake Song"
        && calls[1].Error is null
        && calls[1].SavedFiles.Count == 1);
    Check("force retry: false after cooldown cleared", !queue.ForceRetryBotPaused());
    queue.Stop();
}

// 手動 Resume では保持ジョブを破棄し、後日の冷却で古い失敗を再投入しない。
{
    var backend = new FakeBotBackend { FailDownloadTimes = 2 };
    var queue = new DownloadQueue(BotConfig(60), backend, botMonitor);
    queue.Start();
    DownloadRequest first = queue.Enqueue(
        "https://www.youtube.com/watch?v=firstbot123", "video");
    bool cooling = SpinWait.SpinUntil(
        () => first.Done && queue.Status().IsBotPaused, TimeSpan.FromSeconds(10));
    Check("force retry: resume case cools down", cooling);
    queue.Resume();
    Check("force retry: resume discards held job",
        !queue.Status().HasBotFailedRequest && !queue.ForceRetryBotPaused());
    Thread.Sleep(500);
    Check("force retry: resume does not requeue", backend.DownloadCalls == 1,
        backend.DownloadCalls.ToString());
    DownloadRequest second = queue.Enqueue(
        "https://www.youtube.com/watch?v=secondbot12", "video");
    bool coolingAgain = SpinWait.SpinUntil(
        () => second.Done && queue.Status().IsBotPaused, TimeSpan.FromSeconds(10));
    Check("force retry: second bot failure cools down", coolingAgain);
    Check("force retry: accepted for second failure", queue.ForceRetryBotPaused());
    bool finished = SpinWait.SpinUntil(
        () => backend.DownloadCalls == 3 && queue.Status().CompletedCount == 3,
        TimeSpan.FromSeconds(10));
    IReadOnlyList<DownloadRequest> calls = backend.DownloadRequests;
    Check("force retry: only the latest failure is retried",
        finished && calls.Count == 3 && calls[2].Url == second.Url,
        string.Join(",", calls.Select(c => c.Url)));
    queue.Stop();
}

// 自然冷却明けでは失敗ジョブを先頭に再投入し、後続より先に実行する。
{
    var backend = new FakeBotBackend { FailDownloadTimes = 1 };
    var queue = new DownloadQueue(BotConfig(0.02), backend, botMonitor);
    queue.Start();
    DownloadRequest failed = queue.Enqueue(
        "https://www.youtube.com/watch?v=expirebot12", "audio",
        extraArgs: ["--proxy", "http://example.invalid:1"]);
    bool cooling = SpinWait.SpinUntil(
        () => failed.Done && queue.Status().IsBotPaused, TimeSpan.FromSeconds(10));
    Check("cooldown expiry: short cooldown starts", cooling);
    queue.Enqueue("https://www.youtube.com/watch?v=afterbot123", "video");
    bool finished = SpinWait.SpinUntil(
        () => queue.Status().CompletedCount == 3, TimeSpan.FromSeconds(15));
    Check("cooldown expiry: retry and next job complete", finished,
        queue.Status().CompletedCount.ToString());
    IReadOnlyList<DownloadRequest> calls = backend.DownloadRequests;
    Check("cooldown expiry: failed job requeued first",
        calls.Count == 3
        && calls[1].Url == failed.Url
        && calls[2].Url == "https://www.youtube.com/watch?v=afterbot123",
        string.Join(",", calls.Select(c => c.Url)));
    Check("cooldown expiry: retry is a new request carrying metadata",
        calls.Count == 3
        && calls[1].DlId != failed.DlId
        && calls[1].Mode == "audio"
        && calls[1].Priority == 1
        && calls[1].ExtraArgs.SequenceEqual(["--proxy", "http://example.invalid:1"])
        && calls[1].Title == "Fake Title"
        && calls[1].ResolvedTitle == "Fake Song"
        && calls[1].Error is null
        && calls[1].SavedFiles.Count == 1);
    Check("cooldown expiry: no held job after requeue",
        !queue.Status().IsBotPaused
        && !queue.Status().HasBotFailedRequest
        && !queue.Status().CanForceRetryBot
        && !queue.ForceRetryBotPaused());
    queue.Stop();
}

// 再投入ジョブが再度 bot 判定になったら再冷却し、明けたらまた再投入する。
{
    var backend = new FakeBotBackend { FailDownloadTimes = 2 };
    var queue = new DownloadQueue(BotConfig(0.02), backend, botMonitor);
    queue.Start();
    DownloadRequest failed = queue.Enqueue(
        "https://www.youtube.com/watch?v=loopbot1234", "video");
    bool cooling = SpinWait.SpinUntil(
        () => failed.Done && queue.Status().IsBotPaused, TimeSpan.FromSeconds(10));
    Check("cooldown expiry: loop case first cooldown", cooling);
    // 1回目の冷却明け再投入も bot 判定で失敗し、2回目の冷却に入る。
    bool coolingAgain = SpinWait.SpinUntil(
        () => backend.DownloadCalls == 2
            && queue.Status().IsBotPaused
            && queue.Status().HasBotFailedRequest,
        TimeSpan.FromSeconds(15));
    Check("cooldown expiry: retry bot failure re-cools", coolingAgain,
        backend.DownloadCalls.ToString());
    bool finished = SpinWait.SpinUntil(
        () => queue.Status().CompletedCount == 3, TimeSpan.FromSeconds(15));
    IReadOnlyList<DownloadRequest> calls = backend.DownloadRequests;
    Check("cooldown expiry: second retry eventually succeeds",
        finished
        && calls.Count == 3
        && calls.All(c => c.Url == failed.Url)
        && calls[2].Error is null
        && calls[2].SavedFiles.Count == 1,
        string.Join(",", calls.Select(c => c.Url)));
    queue.Stop();
}

// プローブ起因の冷却では保持ジョブが無く、強制リトライは冷却解除のみ。
{
    var backend = new FakeBotBackend
    {
        FailDownloadTimes = 0,
        ProbeBotTimes = 1,
        DownloadGate = new ManualResetEventSlim(false),
    };
    var queue = new DownloadQueue(BotConfig(60), backend, botMonitor);
    queue.Start();
    DownloadRequest queued = queue.Enqueue(
        "https://www.youtube.com/watch?v=probebot123", "video");
    bool cooling = SpinWait.SpinUntil(
        () => queue.Status().IsBotPaused, TimeSpan.FromSeconds(10));
    Check("force retry: probe bot check starts cooldown", cooling);
    QueueStatus status = queue.Status();
    Check("force retry: probe cooldown holds no failed job",
        status.CanForceRetryBot && !status.HasBotFailedRequest);
    Check("force retry: probe cooldown can be force-cleared",
        queue.ForceRetryBotPaused());
    backend.DownloadGate.Set();
    bool done = SpinWait.SpinUntil(() => queued.Done, TimeSpan.FromSeconds(10));
    IReadOnlyList<DownloadRequest> calls = backend.DownloadRequests;
    Check("force retry: original job runs after probe cooldown cleared",
        done && calls.Count == 1 && calls[0].DlId == queued.DlId
        && queued.Error is null,
        calls.Count.ToString());
    queue.Stop();
}

// --- tray lifecycle state file (previous unclean exit detection) ---
{
    string stateDir = Path.Combine(
        Path.GetTempPath(), "ytb-tray-state-test-" + Guid.NewGuid().ToString("N"));
    var clock = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.FromHours(9));
    try
    {
        using var first = new TrayStateFile(
            stateDir, "0123456789abcdef0123456789abcdef",
            clock: () => clock, heartbeatInterval: TimeSpan.Zero);
        TrayRunState? previous = first.Start("0.12.0");
        Check("tray state: no previous on first start", previous is null);
        Check("tray state: file name separated by config hash",
            Path.GetFileName(first.StateFilePath) == "tray-state-0123456789abcdef.json",
            first.StateFilePath);
        TrayRunState? written = TrayStateFile.TryRead(first.StateFilePath);
        Check("tray state: clean_exit=false while running",
            written is { CleanExit: false, Version: "0.12.0" }
            && written.StartedAt == clock && written.LastSeen == clock);

        clock = clock.AddMinutes(5);
        first.Heartbeat();
        written = TrayStateFile.TryRead(first.StateFilePath);
        Check("tray state: heartbeat updates last_seen only",
            written is { CleanExit: false }
            && written.LastSeen == clock
            && written.StartedAt == clock.AddMinutes(-5));

        // Simulate an unclean exit (task stop / power loss): a new instance
        // must see the previous run as clean_exit=false with its last_seen.
        clock = clock.AddHours(1);
        using var second = new TrayStateFile(
            stateDir, "0123456789abcdef0123456789abcdef",
            clock: () => clock, heartbeatInterval: TimeSpan.Zero);
        TrayRunState? seenPrevious = second.Start("0.12.0");
        Check("tray state: previous unclean exit detected",
            seenPrevious is { CleanExit: false }
            && seenPrevious.LastSeen == clock.AddHours(-1));

        second.MarkCleanExit(0);
        written = TrayStateFile.TryRead(second.StateFilePath);
        Check("tray state: clean exit recorded with code and time",
            written is { CleanExit: true, ExitCode: 0 }
            && written.ExitedAt == clock);

        using var third = new TrayStateFile(
            stateDir, "0123456789abcdef0123456789abcdef",
            clock: () => clock, heartbeatInterval: TimeSpan.Zero);
        Check("tray state: previous clean exit not flagged",
            third.Start("0.12.0") is { CleanExit: true });

        // A corrupt state file must not block startup.
        File.WriteAllText(third.StateFilePath, "{not json");
        Check("tray state: corrupt file reads as null",
            TrayStateFile.TryRead(third.StateFilePath) is null);
    }
    finally
    {
        try { Directory.Delete(stateDir, recursive: true); } catch { }
    }
}

// --- portable remote_components (ejs JS challenge solver) ---
{
    var addPortable = typeof(YtDlpBackend).GetMethod(
        "AddPortableArguments",
        System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static)!;
    string PortableArgs(AppConfig cfg, params string[] extra)
    {
        var args = new List<string>();
        addPortable.Invoke(null, [args, cfg, (IReadOnlyList<string>)extra]);
        return string.Join(" ", args);
    }
    AppConfig Base() => AppConfig.CreateDefault(Path.GetTempPath());

    Check("remote_components: default ejs:github when deno set",
        PortableArgs(Base() with { PortableDenoPath = "deno.exe" })
            .Contains("--remote-components ejs:github"));
    Check("remote_components: empty string disables",
        !PortableArgs(Base() with
        {
            PortableDenoPath = "deno.exe",
            PortableRemoteComponents = "",
        }).Contains("--remote-components"));
    Check("remote_components: explicit value passed",
        PortableArgs(Base() with
        {
            PortableDenoPath = "deno.exe",
            PortableRemoteComponents = "ejs:npm",
        }).Contains("--remote-components ejs:npm"));
    Check("remote_components: ExtraArgs takes precedence",
        !PortableArgs(
            Base() with { PortableDenoPath = "deno.exe" },
            "--remote-components", "ejs:npm")
            .Contains("ejs:github"));
    Check("remote_components: no default without deno",
        !PortableArgs(Base()).Contains("--remote-components"));
    Check("remote_components: explicit value without deno still passed",
        PortableArgs(Base() with { PortableRemoteComponents = "ejs:github" })
            .Contains("--remote-components ejs:github"));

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

/// <summary>
/// bot 判定の冷却・強制リトライ確認用。指定回数だけダウンロード／
/// プローブで BotCheckException を投げ、以降は成功する。
/// </summary>
sealed class FakeBotBackend : IDownloadBackend
{
    private readonly object _lock = new();
    private readonly List<DownloadRequest> _downloadRequests = [];
    private int _downloadCalls;
    private int _probeCalls;

    public int FailDownloadTimes { get; init; }
    public int ProbeBotTimes { get; init; }

    /// <summary>ダウンロード開始を止めるゲート（プローブ起因ケースの競合回避用）。</summary>
    public ManualResetEventSlim? DownloadGate { get; init; }

    public int DownloadCalls => Volatile.Read(ref _downloadCalls);

    public IReadOnlyList<DownloadRequest> DownloadRequests
    {
        get { lock (_lock) return _downloadRequests.ToArray(); }
    }

    public Task<DownloadInfo> ProbeAsync(
        DownloadRequest request, AppConfig config, CancellationToken ct = default)
    {
        if (Interlocked.Increment(ref _probeCalls) <= ProbeBotTimes)
            throw new BotCheckException("fake bot check probe");
        return Task.FromResult(new DownloadInfo(
            "single", "Fake Title", "fake12345", ResolvedTitle: "Fake Song"));
    }

    public Task DownloadAsync(
        DownloadRequest request,
        AppConfig config,
        Action<DownloadInfo>? infoCallback,
        Action<DownloadProgress>? progressCallback = null,
        CancellationToken ct = default)
    {
        int call = Interlocked.Increment(ref _downloadCalls);
        lock (_lock) _downloadRequests.Add(request);
        DownloadGate?.Wait(TimeSpan.FromSeconds(15));
        // 失敗時もメタデータは確定している前提で、保持ジョブへ引き継がせる。
        infoCallback?.Invoke(new DownloadInfo(
            "single", "Fake Title", "fake12345", ResolvedTitle: "Fake Song"));
        if (call <= FailDownloadTimes)
            throw new BotCheckException("fake bot check download");
        request.SavedFiles.Add(Path.Combine(config.DownloadDir, "Fake Title [fake12345].mp4"));
        return Task.CompletedTask;
    }
}