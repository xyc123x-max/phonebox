using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Reads the OpenCode CLI's auth file and the OpenCode Zen "Go" plan usage reply. The bearer token is sent to
/// opencode.ai and nowhere else; it is not refreshed and is never written into the quota snapshot.
/// </summary>
internal static class OpenCodeGoQuota
{
    internal const string UsageUrl = "https://opencode.ai/zen/go/v1/usage";

    /// <summary>
    /// The CLI's auth file (read only). Honors XDG_DATA_HOME, then ~/.local/share, then %LOCALAPPDATA%: the
    /// package writes the same name in each place depending on how it was installed.
    /// </summary>
    internal static string DefaultAuthPath()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdg)) return Path.Combine(xdg, "opencode", "auth.json");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var shared = Path.Combine(home, ".local", "share", "opencode", "auth.json");
        if (File.Exists(shared)) return shared;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(local) ? shared : Path.Combine(local, "opencode", "auth.json");
    }

    /// <summary>The "opencode-go" bearer token from the CLI's auth file, or null when it is absent or not JSON.</summary>
    internal static string? ReadKey(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("opencode-go", out var entry) || entry.ValueKind != JsonValueKind.Object) return null;
            if (!entry.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String) return null;
            var value = key.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (JsonException) { return null; }
    }

    private static readonly (string Key, string Label, long? WindowSec)[] Windows =
    [
        ("rolling", "5-hour", 18000),
        ("weekly", "Weekly", 604800),
        ("monthly", "Monthly", 2592000),
    ];

    /// <summary>The three usage windows, or null when the reply has no recognizable usage object.</summary>
    internal static IReadOnlyList<QuotaLimit>? ParseUsage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return null;
            List<QuotaLimit> limits = [];
            foreach (var (key, label, windowSec) in Windows)
            {
                if (!usage.TryGetProperty(key, out var window) || window.ValueKind != JsonValueKind.Object) continue;
                if (!window.TryGetProperty("percent", out var pct) || pct.ValueKind != JsonValueKind.Number) continue;
                var percent = Math.Clamp(pct.GetDouble(), 0, 100);
                var resetsAt = window.TryGetProperty("resetsAt", out var reset) && reset.ValueKind == JsonValueKind.String
                    ? Iso(reset.GetString()) : null;
                var severity = percent >= 95 ? "critical" : percent >= 80 ? "warning" : "normal";
                limits.Add(new QuotaLimit(label, percent, resetsAt, windowSec, severity));
            }
            return limits.Count == 0 ? null : limits;
        }
        catch (JsonException) { return null; }
    }

    private static long? Iso(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var at)
            ? at.ToUnixTimeMilliseconds() : null;
}
