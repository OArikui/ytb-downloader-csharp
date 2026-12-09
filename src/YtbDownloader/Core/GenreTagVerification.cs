using System.Text.Json;

namespace YtbDownloader.Core;

/// <summary>
/// 後処理後の最終ファイルに残った genre タグの検証。
/// yt-dlp の <c>--embed-metadata</c> は YouTube カテゴリ名
/// （<c>Music</c> 等）を genre に書き得るため、タグ付け後に ffprobe で
/// 実タグを確認し、残存していれば後処理失敗と同等に扱う。
/// 実タグは命名判定の根拠には使わず、結果の検証にだけ使う。
/// </summary>
public static class GenreTagVerification
{
    public const string ReasonGenreResidual = "genre_residual";
    public const string ReasonVerificationFailed = "genre_verification_failed";

    // YouTube のカテゴリ名。ジャンルとして意味を成さないため、
    // 照合で取得したジャンルと一致する場合を除き残存として扱う。
    private static readonly HashSet<string> CategoryNames = new(
        new[]
        {
            "Music",
            "People & Blogs",
            "Entertainment",
            "Film & Animation",
            "Gaming",
            "Autos & Vehicles",
            "Comedy",
            "Education",
            "Howto & Style",
            "News & Politics",
            "Nonprofits & Activism",
            "Pets & Animals",
            "Science & Technology",
            "Sports",
            "Travel & Events",
        },
        StringComparer.OrdinalIgnoreCase);

    public static bool IsCategoryName(string? genre) =>
        !string.IsNullOrWhiteSpace(genre) && CategoryNames.Contains(genre.Trim());

    /// <summary>
    /// 実タグの genre が、あるべき値と食い違って残っているかを判定する。
    /// 照合でジャンルが取れなかった場合は空欄であるべきで、
    /// 何か残っていれば残存。取れた場合はその値と一致すべきで、
    /// 違う値（カテゴリ名等）が残っていれば残存。
    /// </summary>
    public static bool IsResidual(string? tagGenre, string? expectedGenre)
    {
        string tag = (tagGenre ?? "").Trim();
        string expected = (expectedGenre ?? "").Trim();
        if (tag.Length == 0)
            return false;
        if (expected.Length == 0)
            return true;
        return !string.Equals(tag, expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ffprobe の <c>-show_entries format_tags=genre -of json</c> 出力から
    /// genre を取り出す。タグが無ければ null。JSONとして読めなければ例外。
    /// </summary>
    public static string? ParseFfprobeGenre(string stdout)
    {
        using JsonDocument document = JsonDocument.Parse(stdout);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("format", out JsonElement format)
            || format.ValueKind != JsonValueKind.Object
            || !format.TryGetProperty("tags", out JsonElement tags)
            || tags.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (JsonProperty property in tags.EnumerateObject())
        {
            if (string.Equals(property.Name, "genre", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                string value = (property.Value.GetString() ?? "").Trim();
                return value.Length == 0 ? null : value;
            }
        }
        return null;
    }
}
