using System;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Rimlight.Capture;
using Rimlight.Text;

namespace Rimlight;

/// <summary>A release newer than this build, with what is needed to install it.</summary>
/// <param name="Notes">The release text, cut down for reading inside the program.</param>
/// <param name="ExeUrl">The program file attached to the release, if there is one.</param>
/// <param name="Sha256">Its digest as GitHub reports it, lower-case hex; null if absent.</param>
sealed record Release(Version Version, string Page, string Notes, string? ExeUrl, string? Sha256, long Size);

/// <summary>
/// Asks GitHub once, at startup, whether a release newer than this build exists.
///
/// The releases API rather than the tag list: it answers with the one release marked
/// latest, skipping drafts and pre-releases without any of that having to be decided here.
/// Sixty unauthenticated calls an hour is the published limit, and this makes one per run.
/// The notes, the file and its digest come in the same answer, so installing costs no
/// further API call.
/// </summary>
static class UpdateCheck
{
    const string Api = "https://api.github.com/repos/Wa1den/Rimlight/releases/latest";

    /// <summary>Where to send the user if the answer carried no link of its own.</summary>
    const string Page = "https://github.com/Wa1den/Rimlight/releases/latest";

    /// <summary>The asset the release workflow uploads; the name is fixed by gh release create.</summary>
    const string ExeAsset = "Rimlight.exe";

    /// <summary>
    /// Long enough for a slow connection, short enough that a black hole is not waited on.
    /// Nothing is waiting for the answer, but a socket left open for minutes is still a
    /// socket left open.
    /// </summary>
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static string UserAgent(Version current) => "Rimlight/" + Three(current);

    /// <summary>
    /// The newer release, or null - which covers every way this can fail as well as the
    /// ordinary case of already being up to date. A failed check is not something to tell
    /// the user about: they did not ask a question.
    /// </summary>
    public static async Task<Release?> FindNewerAsync(Version current)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api);

            // GitHub answers 403 to a request without a User-Agent, and this is the name
            // that ends up in their logs
            request.Headers.UserAgent.ParseAdd(UserAgent(current));
            request.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                Log($"{(int)response.StatusCode} {response.ReasonPhrase}");
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;

            string tag = Str(root, "tag_name") ?? "";
            string url = Str(root, "html_url") ?? Page;

            if (!TryReadTag(tag, out var latest))
            {
                Log(Loc.P($"тег не разобран: {tag}", $"could not read the tag: {tag}"));
                return null;
            }
            if (latest <= Three(current)) return null;

            string? exeUrl = null, sha = null;
            long size = 0;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    if (!string.Equals(Str(a, "name"), ExeAsset, StringComparison.OrdinalIgnoreCase)) continue;
                    exeUrl = Str(a, "browser_download_url");
                    size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out long n) ? n : 0;

                    // "sha256:<hex>"; releases older than mid-2025 have no digest at all
                    string? digest = Str(a, "digest");
                    if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        sha = digest[7..].Trim().ToLowerInvariant();
                    break;
                }
            }

            return new Release(latest, url, CleanNotes(Str(root, "body") ?? ""), exeUrl, sha, size);
        }
        catch (Exception ex)
        {
            Log(ex.Message);
            return null;
        }
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// The release text is Markdown written for the GitHub page. Inside the program it is
    /// shown as plain text: links keep their words, emphasis marks go. The closing
    /// paragraph about downloading Rimlight.exe and putting it in place of the old one is
    /// dropped, since the button below does exactly that.
    /// </summary>
    internal static string CleanNotes(string body)
    {
        var paragraphs = Regex.Split(body.Replace("\r\n", "\n").Trim(), @"\n\s*\n");
        int count = paragraphs.Length;
        if (count > 1 && paragraphs[^1].Contains(ExeAsset, StringComparison.OrdinalIgnoreCase)) count--;

        var kept = new string[count];
        for (int i = 0; i < count; i++)
        {
            string p = paragraphs[i].Trim();
            p = Regex.Replace(p, @"\[([^\]]+)\]\([^)]*\)", "$1");   // [текст](ссылка) -> текст
            p = Regex.Replace(p, @"(\*\*|__|`)", "");
            p = Regex.Replace(p, @"^#+\s*", "", RegexOptions.Multiline);
            kept[i] = p;
        }
        return string.Join("\n\n", kept);
    }

    /// <summary>
    /// Assembly versions carry four numbers and release tags carry three, and Version
    /// counts a missing fourth as lower than a zero - so 1.6.0 from a tag would read as
    /// older than 1.6.0.0 from the build. Both sides are cut to three.
    /// </summary>
    static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    static bool TryReadTag(string tag, out Version version)
    {
        version = new Version(0, 0, 0);

        string text = tag.Trim().TrimStart('v', 'V');
        if (!Version.TryParse(text, out var parsed)) return false;

        version = Three(parsed);
        return true;
    }

    static void Log(string message) =>
        ProbeLog.Log(Loc.P("обновление", "update"),
                     Loc.P("проверка не удалась: ", "check failed: ") + message);
}
