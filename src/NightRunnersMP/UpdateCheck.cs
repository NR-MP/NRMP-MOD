using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using BepInEx.Logging;

namespace NightRunnersMP;

internal static class UpdateCheck
{
    public const string Page = "github.com/NR-MP/NRMP-MOD/releases";
    private const string Latest = "https://api.github.com/repos/NR-MP/NRMP-MOD/releases/latest";
    private const string ZipHead = "NRMP-";
    private const string ZipTail = "-game-";

    private static Task<string> _fetch;

    public static string Newer { get; private set; }

    public static string Notice => $"NRMP {Newer} is out, you have {Plugin.Version}. Get it at {Page}";

    public static void Start()
    {
        // off the game's thread, nothing in here may touch the game
        _fetch = Task.Run(Fetch);
    }

    private static async Task<string> Fetch()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        // github answers 403 without one
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NRMP");
        using var doc = JsonDocument.Parse(await http.GetStringAsync(Latest));
        return Read(doc.RootElement);
    }

    // the tags are typed by hand, 0.2.0 went out as v0.20. the zip names come from Plugin.Version
    private static string Read(JsonElement release)
    {
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : "";
                var end = name.IndexOf(ZipTail, StringComparison.Ordinal);
                if (name.StartsWith(ZipHead, StringComparison.Ordinal) && end > ZipHead.Length)
                    return name.Substring(ZipHead.Length, end - ZipHead.Length);
            }
        return release.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String ? tag.GetString() : "";
    }

    public static bool Tick(ManualLogSource log)
    {
        if (_fetch is not { IsCompleted: true })
            return false;
        var fetch = _fetch;
        _fetch = null;
        if (!fetch.IsCompletedSuccessfully)
        {
            log.LogInfo($"Update check failed: {fetch.Exception?.GetBaseException().Message}");
            return false;
        }
        var latest = Shared.SafeText.Clean(fetch.Result.TrimStart('v', 'V'), 16);
        if (!IsNewer(latest, Plugin.Version))
            return false;
        Newer = latest;
        log.LogWarning(Notice);
        return true;
    }

    internal static bool IsNewer(string theirs, string ours)
    {
        Split(theirs, out var a, out var aBeta);
        Split(ours, out var b, out var bBeta);
        if (a == null || b == null)
            return false;
        var order = a.CompareTo(b);
        if (order != 0)
            return order > 0;
        // 0.1.4 comes after 0.1.4b2
        if (aBeta.Length == 0 || bBeta.Length == 0)
            return aBeta.Length == 0 && bBeta.Length > 0;
        return string.CompareOrdinal(aBeta, bBeta) > 0;
    }

    private static void Split(string text, out Version numbers, out string beta)
    {
        var end = 0;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.'))
            end++;
        beta = text.Substring(end);
        Version.TryParse(text.Substring(0, end).TrimEnd('.'), out numbers);
    }
}
