using System.Text;
using System.Text.RegularExpressions;

namespace YtbDownloader.Core;

/// <summary>
/// 音声ファイル名の決定結果。track / artist のメタデータが両方ある場合だけ
/// <see cref="Status"/> が ok になり、欠けた場合は推測せず needs_review になる。
/// </summary>
public sealed record NamingDecision(
    string? Filename,
    string Status,
    IReadOnlyList<string> Reasons,
    string? Track,
    string? Artist,
    string? VideoId,
    string? SourceUrl,
    string OriginalTitle,
    string Uploader)
{
    public bool IsOk => Status == "ok";
}

public static class NamingService
{
    public const string StatusOk = "ok";
    public const string StatusNeedsReview = "needs_review";
    public const string ReasonMissingTrack = "metadata_missing_track";
    public const string ReasonMissingArtist = "metadata_missing_artist";

    // Windows のファイル名上限に対して、拡張子と衝突時の連番分の余裕を残す。
    private const int MaxFilenameStemLength = 200;

    private static readonly Regex InvalidFilenameChars = new(
        @"[<>:""/\\|?*\x00-\x1f]", RegexOptions.Compiled);

    private static readonly Regex Whitespace = new(
        @"\s+", RegexOptions.Compiled);

    private static readonly Regex FeatPattern = new(
        @"\b(?:feat(?:uring)?\.?|ft\.?)\s*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // feat の括弧は全角（（feat. ○○））でも書かれる。全角開き括弧を
    // 見落とすと基底に「（」が残り、FormKC 正規化で "( (feat." になる。
    private static readonly Regex ParenthesizedFeatPattern = new(
        @"[(\uFF08]\s*(?:feat(?:uring)?\.?|ft\.?)\s*([^()\uFF08\uFF09]*)[)\uFF09]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RemixPattern = new(
        @"\(([^()]*(?:remix|mix)[^()]*)\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ReservedNames = new(
        new[]
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        },
        StringComparer.OrdinalIgnoreCase);

    public static string SanitizeFilename(string value)
    {
        value = (value ?? "").Normalize(NormalizationForm.FormKC);
        value = InvalidFilenameChars.Replace(value, "_");
        value = Whitespace.Replace(value, " ");
        value = value.Trim(' ', '.');
        if (value.Length == 0)
            value = "untitled";

        string stem = value.Split('.')[0];
        if (ReservedNames.Contains(stem))
            value = "_" + value;
        if (value.Length > MaxFilenameStemLength)
            value = Truncate(value, MaxFilenameStemLength).TrimEnd(' ', '.');
        return value.Length == 0 ? "untitled" : value;
    }

    public static string NormalizeFeat(string text)
    {
        text = FeatPattern.Replace(text, "feat. ");
        text = Whitespace.Replace(text, " ");
        return text.Trim();
    }

    public static (string Track, string Feat) ExtractFeat(string text)
    {
        Match parenthesized = ParenthesizedFeatPattern.Match(text);
        if (parenthesized.Success)
        {
            string featArtists = DedupeArtists(
                Whitespace.Replace(parenthesized.Groups[1].Value, " ").Trim());
            string track = Whitespace.Replace(
                text.Remove(parenthesized.Index, parenthesized.Length), " ").Trim();
            return featArtists.Length == 0
                ? (track, "")
                : (track, $"(feat. {featArtists})");
        }

        text = NormalizeFeat(text);
        Match match = Regex.Match(
            text,
            @"\bfeat\.\s*(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
            return (text.Trim(), "");

        string artists = DedupeArtists(
            match.Groups[1].Value.Trim().Trim('(', ')', '\uFF08', '\uFF09').Trim());
        string baseTrack = text[..match.Index].Trim().TrimEnd('(', '\uFF08').Trim();
        return artists.Length == 0
            ? (baseTrack, "")
            : (baseTrack, $"(feat. {artists})");
    }

    /// <summary>
    /// アーティスト一覧（カンマ区切り）の重複を、順序を保ったまま
    /// 完全一致のみで除去する。元メタデータに同じ名前が2回入っていても
    /// ファイル名と artist タグに繰り返し出さないためのもの。
    /// </summary>
    public static string DedupeArtists(string artists)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (string part in (artists ?? "").Split(','))
        {
            string name = Whitespace.Replace(part, " ").Trim();
            if (name.Length == 0)
                continue;
            if (seen.Add(name))
                result.Add(name);
        }
        return string.Join(", ", result);
    }

    public static (string Track, List<string> Remixes) ExtractRemixes(string text)
    {
        var remixes = RemixPattern.Matches(text)
            .Select(match => $"({Whitespace.Replace(match.Groups[1].Value, " ").Trim()})")
            .ToList();
        string remaining = RemixPattern.Replace(text, "");
        remaining = Whitespace.Replace(remaining, " ").Trim();
        return (remaining, remixes);
    }

    /// <summary>
    /// メタデータだけで命名を決定する。原タイトルと uploader は調査用の
    /// 原情報として保持するだけで、track / artist の推測には使わない。
    /// </summary>
    public static NamingDecision BuildAudioName(
        string title,
        string uploader,
        string? metadataTrack,
        string? metadataArtist,
        string? videoId = null,
        string? sourceUrl = null)
    {
        string originalTitle = (title ?? "").Trim();
        string originalUploader = (uploader ?? "").Trim();
        string? track = NullIfWhiteSpace(metadataTrack);
        string? artist = NullIfWhiteSpace(metadataArtist);

        var reasons = new List<string>();
        if (track is null)
            reasons.Add(ReasonMissingTrack);
        if (artist is null)
            reasons.Add(ReasonMissingArtist);

        if (reasons.Count > 0)
        {
            return new NamingDecision(
                null,
                StatusNeedsReview,
                reasons,
                track,
                artist,
                NullIfWhiteSpace(videoId),
                NullIfWhiteSpace(sourceUrl),
                originalTitle,
                originalUploader);
        }

        string normalizedArtist = Whitespace.Replace(artist!, " ").Trim();
        (normalizedArtist, string artistFeat) = ExtractFeat(normalizedArtist);
        normalizedArtist = DedupeArtists(
            Whitespace.Replace(normalizedArtist, " ").Trim());
        (string baseTrack, List<string> remixes) = ExtractRemixes(track!);
        (baseTrack, string feat) = ExtractFeat(baseTrack);
        feat = MergeFeat(feat, artistFeat);
        baseTrack = Whitespace.Replace(baseTrack, " ").Trim();

        if (baseTrack.Length == 0 || normalizedArtist.Length == 0)
        {
            return new NamingDecision(
                null,
                StatusNeedsReview,
                [baseTrack.Length == 0 ? ReasonMissingTrack : ReasonMissingArtist],
                track,
                artist,
                NullIfWhiteSpace(videoId),
                NullIfWhiteSpace(sourceUrl),
                originalTitle,
                originalUploader);
        }

        var suffixParts = new List<string>();
        if (feat.Length > 0)
            suffixParts.Add(feat);
        suffixParts.AddRange(remixes);
        string suffix = suffixParts.Count == 0
            ? $" - {normalizedArtist}"
            : $" {string.Join(" ", suffixParts)} - {normalizedArtist}";

        string filename = baseTrack + suffix;
        if (filename.Length > MaxFilenameStemLength)
        {
            int trackLength = Math.Max(1, MaxFilenameStemLength - suffix.Length);
            filename = Truncate(baseTrack, trackLength).TrimEnd() + suffix;
        }

        return new NamingDecision(
            SanitizeFilename(filename),
            StatusOk,
            [],
            baseTrack,
            normalizedArtist,
            NullIfWhiteSpace(videoId),
            NullIfWhiteSpace(sourceUrl),
            originalTitle,
            originalUploader);
    }

    public static string BuildVideoName(string title, string id)
    {
        title = string.IsNullOrWhiteSpace(title) ? "untitled" : title.Trim();
        id = string.IsNullOrWhiteSpace(id) ? "unknown" : id.Trim();
        string suffix = $" [{id}]";
        string sanitizedTitle = SanitizeFilename(title);
        int titleLength = Math.Max(1, MaxFilenameStemLength - suffix.Length);
        return Truncate(sanitizedTitle, titleLength).TrimEnd(' ', '.') + suffix;
    }

    private static string MergeFeat(string first, string second)
    {
        if (first.Length == 0)
            return second;
        if (second.Length == 0)
            return first;
        string firstArtists = first["(feat. ".Length..^1];
        string secondArtists = second["(feat. ".Length..^1];
        return $"(feat. {DedupeArtists(firstArtists + ", " + secondArtists)})";
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
            return value;
        int length = Math.Max(0, maxLength);
        if (length > 0 && char.IsHighSurrogate(value[length - 1]))
            length--;
        return value[..length];
    }

    private static string? NullIfWhiteSpace(string? value)
    {
        string trimmed = (value ?? "").Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
