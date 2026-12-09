using System.IO;

namespace YtbDownloader.Core;

/// <summary>
/// yt-dlp の <c>--print after_move</c> で受け取ったパスが文字化け等で
/// 実ファイルと一致しない場合に、出力ディレクトリを実走査して
/// video_id から実ファイルを特定する。
///
/// 2026-12-07〜08 の実ログでは、非ASCIIを含むパスが置換文字 U+FFFD を
/// 含む形で届き、<c>File.Exists</c> が false になって命名・隔離・
/// 後処理（genreクリア）から外れた曲が67曲あった。FILEペイロードの
/// video_id 自体は壊れていないため、IDで対応付け直す。
/// </summary>
public static class DownloadedFileResolver
{
    public const string MethodFilenameMatch = "filename_match";
    public const string MethodVideoIdMtime = "video_id_mtime";
    public const string ReasonFileNotFound = "downloaded_file_not_found";
    public const string ReasonFileAmbiguous = "downloaded_file_ambiguous";

    // サイドカー（サムネイル・字幕・情報JSON）や未完了ファイルを
    // 本体として誤認しないための拡張子制限。
    private static readonly HashSet<string> MediaExtensions = new(
        new[]
        {
            ".mp3", ".m4a", ".aac", ".opus", ".ogg", ".wav", ".flac",
            ".mp4", ".mkv", ".webm", ".mov", ".m4v",
        },
        StringComparer.OrdinalIgnoreCase);

    public sealed record CandidateDetail(
        string Path,
        DateTime LastWriteTimeUtc,
        long DeltaTicks);

    public sealed record Resolution(
        string? Path,
        string? Method,
        string? FailureReason,
        IReadOnlyList<string> Candidates)
    {
        // 更新時刻が同点で絞れなかった候補。失敗記録にパスと時刻を残し、
        // 推測で選ばなかった理由を後から追えるようにする。
        public IReadOnlyList<CandidateDetail> AmbiguousCandidates { get; init; } = [];
    }

    /// <summary>
    /// 出力ディレクトリ直下から <c>[video_id]</c> を含む実ファイルを探す。
    /// 複数候補の優先順位は、報告されたファイル名との完全一致が最優先
    /// （部分一致は一致扱いにしない）、その次は更新時刻が
    /// ダウンロード完了時刻に最も近いもの。
    /// 同条件で絞れなければ推測で選ばず、曖昧として失敗を返す。
    /// </summary>
    public static Resolution Resolve(
        string outputDir,
        string videoId,
        string reportedPath,
        DateTime downloadCompletedUtc,
        IReadOnlyCollection<string> claimedPaths)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !Directory.Exists(outputDir))
            return new Resolution(null, null, ReasonFileNotFound, []);

        var claimed = new HashSet<string>(
            claimedPaths.Select(path => Path.GetFullPath(path)),
            StringComparer.OrdinalIgnoreCase);
        string idMarker = $"[{videoId}]";
        var candidates = new List<string>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(
                         outputDir, "*", SearchOption.TopDirectoryOnly))
            {
                if (!MediaExtensions.Contains(Path.GetExtension(file)))
                    continue;
                if (!Path.GetFileName(file).Contains(idMarker, StringComparison.Ordinal))
                    continue;
                string fullPath = Path.GetFullPath(file);
                if (claimed.Contains(fullPath))
                    continue;
                candidates.Add(fullPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Resolution(null, null, ReasonFileNotFound, candidates);
        }

        if (candidates.Count == 0)
            return new Resolution(null, null, ReasonFileNotFound, candidates);

        // 報告パス側のディレクトリだけが壊れている場合はファイル名が完全一致する。
        // 似た曲名の部分一致は誤認のもとなので一致扱いにせず、
        // 更新時刻判定へ回す。
        string reportedName = Path.GetFileName(reportedPath ?? "");
        List<string> filenameMatches = candidates
            .Where(candidate => string.Equals(
                Path.GetFileName(candidate), reportedName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (filenameMatches.Count == 1)
        {
            return new Resolution(
                filenameMatches[0], MethodFilenameMatch, null, candidates);
        }
        if (filenameMatches.Count > 1)
            candidates = filenameMatches;

        if (candidates.Count == 1)
        {
            return new Resolution(
                candidates[0], MethodVideoIdMtime, null, candidates);
        }

        // 更新時刻がダウンロード完了に最も近い候補を選ぶ。
        // 最も近い候補が複数同点なら、推測で選ばず失敗として返す。
        var ranked = candidates
            .Select(candidate =>
            {
                DateTime lastWriteTimeUtc = File.GetLastWriteTimeUtc(candidate);
                return new CandidateDetail(
                    candidate,
                    lastWriteTimeUtc,
                    Math.Abs(lastWriteTimeUtc.Ticks - downloadCompletedUtc.Ticks));
            })
            .OrderBy(item => item.DeltaTicks)
            .ToList();
        if (ranked.Count >= 2 && ranked[0].DeltaTicks == ranked[1].DeltaTicks)
        {
            return new Resolution(null, null, ReasonFileAmbiguous, candidates)
            {
                AmbiguousCandidates = ranked
                    .Where(item => item.DeltaTicks == ranked[0].DeltaTicks)
                    .ToList(),
            };
        }

        return new Resolution(ranked[0].Path, MethodVideoIdMtime, null, candidates);
    }
}
