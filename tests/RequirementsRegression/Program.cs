using System.Reflection;
using System.Text.Json;
using YtbDownloader.Cli;
using YtbDownloader.Core;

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

Console.WriteLine(fail == 0 ? "ALL PASS" : $"{fail} FAILED");
return fail == 0 ? 0 : 1;
