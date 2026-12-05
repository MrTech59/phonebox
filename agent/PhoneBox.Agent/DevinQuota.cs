using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace PhoneBox.Agent;

/// <summary>
/// Reads Devin's included daily and weekly usage quotas from
/// <c>GET https://app.devin.ai/api/&lt;org&gt;/billing/quota/usage</c> (the endpoint CodexBar uses).
/// The session token and organization id come from the Devin desktop app's state database
/// (<c>state.vscdb</c>, ItemTable <c>windsurfAuthStatus</c>), the same sign-in the app itself uses;
/// the token is only read and never refreshed. Nothing here stores the token, logs it, or puts it
/// on a <see cref="QuotaProvider"/>.
/// </summary>
internal static class DevinQuota
{
    internal const string ApiBase = "https://app.devin.ai";

    /// <summary><paramref name="Plan"/> is the card's subtitle when the app cached a plan name ("Free", "Pro", …).</summary>
    internal readonly record struct Reading(IReadOnlyList<QuotaLimit> Limits, string? Extra, string? Plan = null);

    /// <summary>One sign-in: the bearer token, an internal organization id (<c>org-…</c>), and a cached plan name.</summary>
    internal sealed record Session(string Token, string? OrgId, string? Plan);

    private static readonly Regex OrgIdPattern = new(@"\borg[-_][0-9A-Za-z]{16,}\b", RegexOptions.Compiled);

    /// <summary>The Devin desktop app's global-storage state database on this OS, if it exists.</summary>
    internal static IReadOnlyList<string> StatePaths()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var candidates = OperatingSystem.IsWindows()
            ? new[] { Path.Combine(appData, "devin", "User", "globalStorage", "state.vscdb") }
            : OperatingSystem.IsMacOS()
                ? new[] { Path.Combine(home, "Library", "Application Support", "Devin", "User", "globalStorage", "state.vscdb") }
                : new[]
                {
                    Path.Combine(home, ".config", "Devin", "User", "globalStorage", "state.vscdb"),
                    Path.Combine(home, ".config", "devin", "User", "globalStorage", "state.vscdb"),
                };
        return candidates.Where(File.Exists).ToList();
    }

    /// <summary>
    /// Sessions found in <paramref name="paths"/> (the default state databases). A database without a
    /// usable token yields nothing; one without an organization id yields a session with a null org so the
    /// caller can say what to do instead of silently showing nothing.
    /// </summary>
    internal static IReadOnlyList<Session> FindSessions(IEnumerable<string>? paths = null)
    {
        var sessions = new List<Session>();
        foreach (var path in paths ?? StatePaths())
        {
            try
            {
                using var conn = Open(path);
                if (conn is null) continue;
                var token = Scalar(conn, "select value from ItemTable where key = 'windsurfAuthStatus'");
                var apiKey = token is null ? null : ApiKey(token);
                if (string.IsNullOrEmpty(apiKey)) continue;

                string? plan = null;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "select value from ItemTable where key like 'windsurf.reactSettings.cachedPlanInfoData%' limit 1";
                    if (cmd.ExecuteScalar() is string planJson)
                        plan = PlanName(planJson);
                }

                var orgIds = new List<string>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "select key from ItemTable";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                        foreach (Match m in OrgIdPattern.Matches(reader.GetString(0)))
                            if (!orgIds.Contains(m.Value)) orgIds.Add(m.Value);
                }
                if (orgIds.Count == 0) sessions.Add(new Session(apiKey, null, plan));
                else foreach (var org in orgIds) sessions.Add(new Session(apiKey, org, plan));
            }
            catch (Exception) { /* an unreadable or locked database just means no Devin card */ }
        }
        return sessions;
    }

    /// <summary>Opens the database read-only; null when it cannot be opened at all.</summary>
    private static SqliteConnection? Open(string path)
    {
        try
        {
            var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
            conn.Open();
            return conn;
        }
        catch (Exception) { return null; }
    }

    private static string? Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>The <c>apiKey</c> of the windsurfAuthStatus JSON (<c>devin-session-token$…</c>).</summary>
    internal static string? ApiKey(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("apiKey", out var k)
                && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? PlanName(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("planName", out var p)
                && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString())
                ? p.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The quota reply: <c>daily_percentage</c>/<c>weekly_percentage</c> are the share of each included window
    /// already used, with ISO reset times. <c>hide_daily_quota</c> drops the daily window (weekly and the extra
    /// balance stay). <c>overage_balance</c> above zero becomes the extra line. Null when there is nothing to show.
    /// </summary>
    internal static Reading? Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var root = doc.RootElement;
            var limits = new List<QuotaLimit>();
            var hideDaily = Bool(root, "hide_daily_quota") == true;
            if (!hideDaily && Finite(Prop(root, "daily_percentage")) is { } daily)
                limits.Add(Limit("Daily", daily, Str(root, "daily_reset_at"), 86400));
            if (Finite(Prop(root, "weekly_percentage")) is { } weekly)
                limits.Add(Limit("Weekly", weekly, Str(root, "weekly_reset_at"), 7 * 86400));

            var extra = Finite(Prop(root, "overage_balance")) is { } overage && overage > 0
                ? "Extra usage: $" + overage.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : null;
            if (limits.Count == 0 && extra is null) return null;
            return new Reading(limits, extra);
        }
    }

    private static QuotaLimit Limit(string label, double used, string? resetsAt, long windowSec)
    {
        var percent = Math.Clamp(used, 0, 100);
        return new QuotaLimit(label, percent, IsoMs(resetsAt), windowSec,
            percent >= 95 ? "critical" : percent >= 80 ? "warning" : "normal");
    }

    private static long? IsoMs(string? value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToUnixTimeMilliseconds() : null;

    private static double? Finite(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;

    private static bool? Bool(JsonElement e, string key) =>
        Prop(e, key) is { ValueKind: JsonValueKind.True or JsonValueKind.False } v ? v.GetBoolean() : null;

    private static JsonElement Prop(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value) ? value : default;

    private static string? Str(JsonElement e, string key) =>
        Prop(e, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
