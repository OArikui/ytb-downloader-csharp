using System.Reflection;
using System.Text.Json;
using YtbDownloader.Logging;

// 実装レポート §3 の全31例を、実際の AppLogger.Redact / SanitizeData(リフレクション)で実行する。
// 使い方: dotnet run --project tests/RedactionRegression   (全件 PASS なら終了コード 0)
const BindingFlags Bf = BindingFlags.NonPublic | BindingFlags.Static;
var redact = typeof(AppLogger).GetMethod("Redact", Bf) ?? throw new InvalidOperationException("Redact not found");
var sanitize = typeof(AppLogger).GetMethod("SanitizeData", Bf) ?? throw new InvalidOperationException("SanitizeData not found");
string R(string s) => (string)redact.Invoke(null, new object[] { s })!;

int fail = 0;
void Keep(int no, string input, string? expected = null)
{
    string o = R(input); bool ok = o == (expected ?? input);
    if (!ok) fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} #{no,2} keep  {input}  ->  {o}");
}
void Mask(int no, string input, params string[] mustNotAppear)
{
    string o = R(input); bool ok = mustNotAppear.All(s => !o.Contains(s, StringComparison.Ordinal)) && o.Contains("[REDACTED]");
    if (!ok) fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} #{no,2} mask  {input}  ->  {o}");
}

// 保持されるべき 1-12, 16-19
Keep(1, "https://www.youtube.com/@SomeChannel");
Keep(2, "https://youtube.com/@abc");
Keep(3, @"C:\Users\me\Music\Live@Tokyo.mp3");
Keep(4, "Artist: Song Live@Budokan.mp3");
Keep(5, "Secret: Garden.mp3");
Keep(6, "Prelude Key: C minor");
Keep(7, "Sid: Vicious Live");
Keep(8, "Token=Of Love.mp3");
Keep(9, "Cookie: The Musical [abc].mp3");
Keep(10, "Artist -U and Me.mp3");
Keep(11, "Hi-p Hop Mix");
Keep(12, "https://example.com?contact=a@b.com&v=abc");
Keep(16, "https://www.youtube.com/watch?v=abc");
Keep(17, "https://www.youtube.com/watch?v=abc&list=PL123");
Keep(18, "https://www.youtube.com/watch?v=abc&index=3");
Keep(19, "https://www.youtube.com/watch?v=abc&t=42s");

// 13-15: 構造化データのキー(SanitizeData 経由)
var data = new Dictionary<string, object?> { ["exit_code"] = 1, ["author"] = "a", ["state"] = "done", ["password"] = "p", ["video_id"] = "abc" };
string json = JsonSerializer.Serialize(sanitize.Invoke(null, new object?[] { data }));
Console.WriteLine("data -> " + json);
foreach (var (no, key) in new[] { (13, "exit_code"), (14, "author"), (15, "state") })
{
    bool ok = json.Contains($"\"{key}\":") && !json.Contains($"\"{key}\":\"[REDACTED]\"");
    if (!ok) fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} #{no} keep key {key}");
}
{ bool ok = json.Contains("\"password\":\"[REDACTED]\""); if (!ok) fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} (extra) password key redacted"); }

// 伏せられるべき 20-31
Mask(20, "{\"password\": \"SECRET\"}", "SECRET");
Mask(21, "{\"access_token\":\"SECRET\"}", "SECRET");
Mask(22, "'api_key': 'SECRET'", "SECRET");
Mask(23, "\"Authorization\": \"SECRET\"", "SECRET");
Mask(24, "{\"Cookie\":\"SID=SECRET\"}", "SECRET");
Mask(25, "http://user:SE@CRET@host", "SE@", "CRET", "SECRET");
Mask(26, "user:SECRET@localhost:8080", "SECRET");
Mask(27, "user:SE@CRET@example.com", "SE@", "CRET");
Mask(28, "?lsig=SECRET&auth=SECRET", "SECRET");
Mask(29, "Authorization=Basic dXNlcjpwYXNzd29yZA==", "dXNlcjpwYXNzd29yZA");
Mask(30, "password=SECRET", "SECRET");
Mask(31, "access_token=SECRET", "SECRET");

// 参考(合否に数えない): レビューで見つけた境界例。結果を見て判断すること。
Console.WriteLine("--- info (not counted) ---");
foreach (var s in new[] {
    "Artist:Live@Tokyo.mp3", "Contact:me@example.com", "Secret=Garden.mp3", "Secret: The Song.mp3",
    "Password: The Song.mp3", "token=SECRET", "password=ab,SECRET",
    "{\"password\": \"a\\\"b\"}", "{\"password\": 12345}", "video_id=abc" })
    Console.WriteLine($"INFO  {s}  ->  {R(s)}");

Console.WriteLine(fail == 0 ? "ALL PASS" : $"{fail} FAILED");
return fail == 0 ? 0 : 1;
