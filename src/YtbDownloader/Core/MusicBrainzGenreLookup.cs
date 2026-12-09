using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace YtbDownloader.Core;

/// <summary>
/// ジャンル照合の結果と診断情報。照合の根拠（クエリ・採用候補・
/// ジャンルの出所）をログと manifest に残せるようにする。
/// </summary>
public sealed record GenreLookupResult(
    string? Genre,
    bool Failed,
    string? Error,
    string? ExceptionType,
    bool NetworkError,
    string? Query = null,
    string? NormalizedArtist = null,
    IReadOnlyList<string>? ArtistCandidates = null,
    int CandidatesChecked = 0,
    string? AcceptedRecordingId = null,
    string? AcceptedTitle = null,
    string? AcceptedArtist = null,
    string? GenreSource = null,
    string? TopCandidate = null,
    string? RejectedGate = null,
    string? ReasonCode = null);

public sealed class MusicBrainzGenreLookup
{
    private const string ApiBase = "https://musicbrainz.org/ws/2";
    private static readonly string UserAgent =
        $"YTB-downloader/{VersionInfo.AppVersion} (MusicBrainz genre lookup)";
    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromSeconds(1);

    private static readonly HttpClient Http = CreateClient();
    private static readonly object RateLock = new();
    private static DateTime _lastRequestUtc = DateTime.MinValue;

    private readonly Dictionary<string, GenreLookupResult> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    // uploader の末尾に付く既知チャンネル接尾辞（固定リスト）。
    private static readonly string[] ChannelSuffixes =
        ["music", "official", "vevo", "tv", "records", "channel", "jp", "hd", "4k"];

    // 汎用語だけの部分はアーティスト候補にしない。
    private static readonly HashSet<string> GenericNames = new(
        new[] { "official", "music", "vevo", "tv", "channel", "records" },
        StringComparer.OrdinalIgnoreCase);

    private static readonly Regex UploaderSeparators = new(
        @"\s*/\s*|\s+-\s+|\s*\|\s*|・|、",
        RegexOptions.Compiled);

    private static readonly Regex BracketedSegment = new(
        @"\([^)]*\)|\[[^\]]*\]",
        RegexOptions.Compiled);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    /// <summary>
    /// track / artist が既知の場合の従来照合（lookup_mode="named"）。
    /// </summary>
    public async Task<GenreLookupResult> LookupGenreAsync(
        string track,
        string artist,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track) || string.IsNullOrWhiteSpace(artist))
            return new GenreLookupResult(null, false, null, null, false);

        string cacheKey = $"named\u001f{track}\u001f{artist}";
        if (TryGetCached(cacheKey, out GenreLookupResult cached))
            return cached;

        string query =
            $"recording:\"{EscapeQueryValue(track)}\" AND artistname:\"{EscapeQueryValue(artist)}\"";
        try
        {
            List<SearchCandidate> candidates = await SearchRecordingsAsync(query, ct)
                .ConfigureAwait(false);
            int checkedCount = 0;
            foreach (SearchCandidate candidate in candidates)
            {
                checkedCount++;
                (string? genre, string? source) = await RecordingGenreAsync(candidate.Id, ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrEmpty(genre))
                {
                    var result = new GenreLookupResult(
                        genre, false, null, null, false,
                        Query: query,
                        NormalizedArtist: artist,
                        ArtistCandidates: [artist],
                        CandidatesChecked: checkedCount,
                        AcceptedRecordingId: candidate.Id,
                        AcceptedTitle: candidate.Title,
                        AcceptedArtist: candidate.Artists.FirstOrDefault(),
                        GenreSource: source);
                    StoreCache(cacheKey, result);
                    return result;
                }
            }

            var notFound = new GenreLookupResult(
                null, false, null, null, false,
                Query: query,
                NormalizedArtist: artist,
                ArtistCandidates: [artist],
                CandidatesChecked: checkedCount,
                TopCandidate: DescribeCandidate(candidates.FirstOrDefault()));
            StoreCache(cacheKey, notFound);
            return notFound;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Only caller-requested cancellation propagates; HttpClient timeouts are lookup failures.
            throw;
        }
        catch (Exception ex)
        {
            // 一時的な障害をセッション中固定化しないため、失敗はキャッシュしない。
            return FailureResult(ex, ct, query, artist, [artist]);
        }
    }

    /// <summary>
    /// 命名が確定していない曲の照合（lookup_mode="decoupled"）。
    /// 原タイトルを自由文とし、正規化した uploader をアーティスト条件に
    /// 加える。タイトルから track / artist を抽出することはしない。
    /// 候補は受け入れゲート（score・アーティスト一致・タイトル共通
    /// トークン）を全部通った最初の1件だけを採用する。
    /// </summary>
    public async Task<GenreLookupResult> LookupGenreByTitleAsync(
        string rawTitle,
        string uploader,
        CancellationToken ct = default)
    {
        string title = (rawTitle ?? "").Trim();
        IReadOnlyList<string> artistCandidates = NormalizeUploaderArtist(uploader);
        if (title.Length == 0 || artistCandidates.Count == 0)
        {
            return new GenreLookupResult(
                null, false, null, null, false,
                ArtistCandidates: artistCandidates,
                ReasonCode: "artist_unknown");
        }

        string cacheKey = $"decoupled\u001f{title}\u001f{uploader}";
        if (TryGetCached(cacheKey, out GenreLookupResult cached))
            return cached;

        int checkedCount = 0;
        string? topCandidate = null;
        string? rejectedGate = null;
        string? lastQuery = null;
        try
        {
            foreach (string artist in artistCandidates)
            {
                string query =
                    $"{FreeTextTitle(title)} AND artistname:\"{EscapeQueryValue(artist)}\"";
                lastQuery = query;
                List<SearchCandidate> candidates = await SearchRecordingsAsync(query, ct)
                    .ConfigureAwait(false);
                foreach (SearchCandidate candidate in candidates)
                {
                    checkedCount++;
                    (bool accepted, string? gate) = AcceptCandidate(
                        candidate.Title, candidate.Artists, candidate.Score, title, artist);
                    if (!accepted)
                    {
                        if (topCandidate is null)
                        {
                            topCandidate = DescribeCandidate(candidate);
                            rejectedGate = gate;
                        }
                        continue;
                    }

                    (string? genre, string? source) = await RecordingGenreAsync(candidate.Id, ct)
                        .ConfigureAwait(false);
                    var result = new GenreLookupResult(
                        genre, false, null, null, false,
                        Query: query,
                        NormalizedArtist: artist,
                        ArtistCandidates: artistCandidates,
                        CandidatesChecked: checkedCount,
                        AcceptedRecordingId: candidate.Id,
                        AcceptedTitle: candidate.Title,
                        AcceptedArtist: candidate.Artists.FirstOrDefault(
                            name => NamesEqual(name, artist)) ?? candidate.Artists.FirstOrDefault(),
                        GenreSource: source,
                        TopCandidate: topCandidate,
                        RejectedGate: rejectedGate);
                    StoreCache(cacheKey, result);
                    return result;
                }
            }

            var notFound = new GenreLookupResult(
                null, false, null, null, false,
                Query: lastQuery,
                NormalizedArtist: artistCandidates.FirstOrDefault(),
                ArtistCandidates: artistCandidates,
                CandidatesChecked: checkedCount,
                TopCandidate: topCandidate,
                RejectedGate: rejectedGate);
            StoreCache(cacheKey, notFound);
            return notFound;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return FailureResult(
                ex, ct, lastQuery, artistCandidates.FirstOrDefault(), artistCandidates);
        }
    }

    /// <summary>
    /// uploader からアーティスト候補を作る純粋関数。
    /// 区切りで分割し、末尾の既知チャンネル接尾辞を除き、汎用語だけの
    /// 部分を捨てる。候補は最大2つまで（順序保持・重複除去）。
    /// </summary>
    public static IReadOnlyList<string> NormalizeUploaderArtist(string? uploader)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(uploader))
            return result;

        foreach (string part in UploaderSeparators.Split(uploader))
        {
            string candidate = StripChannelSuffixes(part.Trim());
            if (candidate.Length == 0 || GenericNames.Contains(candidate))
                continue;
            if (result.Any(existing =>
                    string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase)))
                continue;
            result.Add(candidate);
            if (result.Count >= 2)
                break;
        }
        return result;
    }

    private static string StripChannelSuffixes(string value)
    {
        string current = value.Trim().TrimEnd(' ', '-', '_', '.', '・');
        while (current.Length > 0)
        {
            bool stripped = false;
            foreach (string suffix in ChannelSuffixes)
            {
                // 空白区切りの接尾辞（例: "Eminem Music"、"Artist Official Channel"）。
                if (current.Length > suffix.Length + 1
                    && current.EndsWith(" " + suffix, StringComparison.OrdinalIgnoreCase))
                {
                    current = current[..^(suffix.Length + 1)]
                        .Trim().TrimEnd(' ', '-', '_', '.', '・');
                    stripped = true;
                    break;
                }

                // 連結した接尾辞（例: "EminemMusic"、"EminemVEVO"）。
                // 誤って名前の一部を削らないよう、接尾辞の先頭が大文字の
                // 場合だけ除く。
                if (current.Length > suffix.Length
                    && current.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    && char.IsUpper(current[^suffix.Length]))
                {
                    current = current[..^suffix.Length]
                        .Trim().TrimEnd(' ', '-', '_', '.', '・');
                    stripped = true;
                    break;
                }
            }
            if (!stripped)
                break;
        }
        return current;
    }

    /// <summary>
    /// 切り離し照合の受け入れゲート。score は弱い sanity チェックに
    /// 過ぎず（デタラメ一致も score 100 になり得る）、アーティスト一致と
    /// タイトル共通トークンが主ゲート。
    /// </summary>
    public static (bool Accepted, string? RejectedGate) AcceptCandidate(
        string candidateTitle,
        IReadOnlyList<string> candidateArtists,
        int score,
        string rawTitle,
        string normalizedArtist)
    {
        if (score < 90)
            return (false, "score");
        if (!candidateArtists.Any(name => NamesEqual(name, normalizedArtist)))
            return (false, "artist");

        HashSet<string> rawTokens = TitleTokens(rawTitle);
        HashSet<string> candidateTokens = TitleTokens(candidateTitle);
        if (!rawTokens.Overlaps(candidateTokens))
            return (false, "title");

        return (true, null);
    }

    private static HashSet<string> TitleTokens(string title)
    {
        string withoutBrackets = BracketedSegment.Replace(title ?? "", " ");
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string token in Regex.Split(withoutBrackets, @"[^\p{L}\p{N}]+"))
        {
            if (token.Length >= 2)
                tokens.Add(token);
        }
        return tokens;
    }

    private static bool NamesEqual(string? left, string? right)
    {
        string a = RemoveWhitespace(left);
        string b = RemoveWhitespace(right);
        return a.Length > 0
            && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string RemoveWhitespace(string? value) =>
        new((value ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());

    private sealed record SearchCandidate(
        string Id,
        string Title,
        int Score,
        IReadOnlyList<string> Artists);

    private static string? DescribeCandidate(SearchCandidate? candidate) =>
        candidate is null
            ? null
            : $"{candidate.Title} / {string.Join(", ", candidate.Artists)} (score {candidate.Score})";

    private async Task<List<SearchCandidate>> SearchRecordingsAsync(
        string query,
        CancellationToken ct)
    {
        string searchUrl =
            $"{ApiBase}/recording?query={Uri.EscapeDataString(query)}&fmt=json&limit=5";
        using JsonDocument search = await GetJsonAsync(searchUrl, ct).ConfigureAwait(false);
        return ParseSearchCandidates(search.RootElement);
    }

    private static List<SearchCandidate> ParseSearchCandidates(JsonElement root)
    {
        var candidates = new List<SearchCandidate>();
        if (!root.TryGetProperty("recordings", out JsonElement recordings)
            || recordings.ValueKind != JsonValueKind.Array)
        {
            return candidates;
        }

        foreach (JsonElement recording in recordings.EnumerateArray())
        {
            if (candidates.Count >= 5)
                break;
            if (recording.ValueKind != JsonValueKind.Object
                || !recording.TryGetProperty("id", out JsonElement id)
                || id.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(id.GetString()))
            {
                continue;
            }

            string title = recording.TryGetProperty("title", out JsonElement titleElement)
                && titleElement.ValueKind == JsonValueKind.String
                ? titleElement.GetString() ?? ""
                : "";
            int score = recording.TryGetProperty("score", out JsonElement scoreElement)
                && scoreElement.ValueKind == JsonValueKind.Number
                && scoreElement.TryGetInt32(out int parsedScore)
                ? parsedScore
                : 0;

            var artists = new List<string>();
            if (recording.TryGetProperty("artist-credit", out JsonElement credits)
                && credits.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement credit in credits.EnumerateArray())
                {
                    if (credit.ValueKind != JsonValueKind.Object)
                        continue;
                    if (credit.TryGetProperty("name", out JsonElement creditName)
                        && creditName.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(creditName.GetString()))
                    {
                        artists.Add(creditName.GetString()!.Trim());
                    }
                    if (credit.TryGetProperty("artist", out JsonElement artist)
                        && artist.ValueKind == JsonValueKind.Object
                        && artist.TryGetProperty("name", out JsonElement artistName)
                        && artistName.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(artistName.GetString()))
                    {
                        string name = artistName.GetString()!.Trim();
                        if (!artists.Contains(name, StringComparer.OrdinalIgnoreCase))
                            artists.Add(name);
                    }
                }
            }

            candidates.Add(new SearchCandidate(id.GetString()!, title, score, artists));
        }
        return candidates;
    }

    /// <summary>
    /// 録音 genres → release-group genres → アーティスト genres／tags の順で
    /// ジャンルを決める。詳細取得には artist-credits を含める
    /// （含めないとアーティストレベル・フォールバックが発火しない）。
    /// </summary>
    private static async Task<(string? Genre, string? Source)> RecordingGenreAsync(
        string recordingId,
        CancellationToken ct)
    {
        string detailUrl =
            $"{ApiBase}/recording/{Uri.EscapeDataString(recordingId)}"
            + "?fmt=json&inc=genres+releases+artist-credits";
        using JsonDocument detailDocument = await GetJsonAsync(detailUrl, ct)
            .ConfigureAwait(false);
        JsonElement detail = detailDocument.RootElement;

        List<string> genres = SortedGenres(detail, "genres");
        if (genres.Count > 0)
            return (genres[0], "recording");

        if (detail.TryGetProperty("releases", out JsonElement releases)
            && releases.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement release in releases.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object
                    || !release.TryGetProperty("release-group", out JsonElement group)
                    || group.ValueKind != JsonValueKind.Object
                    || !group.TryGetProperty("id", out JsonElement groupId)
                    || groupId.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string id = groupId.GetString() ?? "";
                if (id.Length == 0)
                    continue;

                using JsonDocument groupDetail = await GetJsonAsync(
                    $"{ApiBase}/release-group/{Uri.EscapeDataString(id)}?inc=genres&fmt=json",
                    ct).ConfigureAwait(false);
                genres = SortedGenres(groupDetail.RootElement, "genres");
                if (genres.Count > 0)
                    return (genres[0], "release_group");
            }
        }

        if (detail.TryGetProperty("artist-credit", out JsonElement credits)
            && credits.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement credit in credits.EnumerateArray())
            {
                if (credit.ValueKind != JsonValueKind.Object
                    || !credit.TryGetProperty("artist", out JsonElement artist)
                    || artist.ValueKind != JsonValueKind.Object
                    || !artist.TryGetProperty("id", out JsonElement artistId)
                    || artistId.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string id = artistId.GetString() ?? "";
                if (id.Length == 0)
                    continue;

                // tags も含める（含めないとタグ由来フォールバックが発火しない）。
                using JsonDocument artistDetail = await GetJsonAsync(
                    $"{ApiBase}/artist/{Uri.EscapeDataString(id)}?inc=genres+tags&fmt=json",
                    ct).ConfigureAwait(false);
                genres = SortedGenres(artistDetail.RootElement, "genres");
                if (genres.Count > 0)
                    return (genres[0], "artist");

                List<string> tags = SortedGenres(artistDetail.RootElement, "tags");
                if (tags.Count > 0)
                    return (tags[0], "artist");
            }
        }

        return (null, null);
    }

    private bool TryGetCached(string cacheKey, out GenreLookupResult result)
    {
        lock (_cache)
        {
            return _cache.TryGetValue(cacheKey, out result!);
        }
    }

    private void StoreCache(string cacheKey, GenreLookupResult result)
    {
        lock (_cache) _cache[cacheKey] = result;
    }

    private static GenreLookupResult FailureResult(
        Exception ex,
        CancellationToken ct,
        string? query,
        string? normalizedArtist,
        IReadOnlyList<string> artistCandidates) =>
        new(
            null,
            true,
            ex.Message,
            ex.GetType().FullName,
            // 例外オブジェクトで分類する。503 等の応答あり失敗は
            // HttpRequestException でもネットワーク系にしない。
            NetworkErrorClassifier.IsNetworkException(ex, ct),
            Query: query,
            NormalizedArtist: normalizedArtist,
            ArtistCandidates: artistCandidates);

    private static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        await ThrottleAsync(ct).ConfigureAwait(false);
        using HttpResponseMessage response = await Http.GetAsync(url, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonDocument.Parse(text);
    }

    private static async Task ThrottleAsync(CancellationToken ct)
    {
        TimeSpan wait;
        lock (RateLock)
        {
            DateTime now = DateTime.UtcNow;
            TimeSpan elapsed = now - _lastRequestUtc;
            wait = elapsed < MinRequestInterval ? MinRequestInterval - elapsed : TimeSpan.Zero;
            _lastRequestUtc = now + wait;
        }

        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, ct).ConfigureAwait(false);
    }

    private static string EscapeQueryValue(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // 自由文タイトル中の二重引用符とバックスラッシュはクエリ構造を
    // 壊すため空白に置き換える。それ以外は原タイトルのまま使う。
    private static string FreeTextTitle(string title) =>
        title.Replace('"', ' ').Replace('\\', ' ').Trim();

    /// <summary>
    /// ジャンルとして意味を成さない汎用名。Python 版の実データで
    /// MusicBrainz の "Music" が最上位に来ることがあるため除外する。
    /// 除外された場合、他に候補がなければ「ジャンル不明」として記録される。
    /// </summary>
    private static bool IsMeaninglessGenre(string name) =>
        string.Equals(name.Trim(), "Music", StringComparison.OrdinalIgnoreCase);

    private static List<string> SortedGenres(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out JsonElement items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var values = new List<(string Name, int Count)>();
        foreach (JsonElement item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("name", out JsonElement name)
                || name.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            int count = 0;
            if (item.TryGetProperty("count", out JsonElement countElement)
                && countElement.ValueKind == JsonValueKind.Number
                && countElement.TryGetInt32(out int parsed))
            {
                count = parsed;
            }

            string genreName = (name.GetString() ?? "").Trim();
            if (genreName.Length == 0 || IsMeaninglessGenre(genreName))
                continue;

            values.Add((genreName, count));
        }

        values.Sort((a, b) => b.Count.CompareTo(a.Count));
        return values.Select(value => value.Name).ToList();
    }
}
