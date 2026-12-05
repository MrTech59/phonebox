using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace PhoneBox.Agent;

public sealed partial class SessionMonitor
{
    /// <summary>
    /// Devin CLI / Devin Desktop sessions, read from the CLI's own SQLite store
    /// (<c>&lt;devin config dir&gt;/cli/sessions.db</c>: %APPDATA%\devin on Windows, ~/.config/devin elsewhere —
    /// the same folder <see cref="DevinHook.ConfigPath"/> lives in). A session row counts as open only while
    /// its <c>session_locks/&lt;id&gt;.lock</c> is held by a live Devin process: the lock file either cannot be
    /// opened at all (a process holds it without sharing) or names a running devin process — stale locks with a
    /// dead pid are left files behind and do not count. Only metadata leaves this computer: the id, the working
    /// folder's basename, the model, the timestamps and (with the titles switch) the title Devin wrote — never a
    /// prompt, reply or tool argument, none of which this query even selects.
    /// </summary>
    /// <param name="cliDir">The cli folder to read (tests give their own); null finds the Devin one on this OS.</param>
    /// <param name="isAlive">Whether a lock's pid is a live Devin process; tests give their own.</param>
    /// <param name="nowMs">The clock to judge freshness on (tests give their own); defaults to now.</param>
    internal static IEnumerable<AgentSession> ReadDevin(string? cliDir = null, Func<int, bool>? isAlive = null,
        long? nowMs = null, bool titles = false)
    {
        var dir = cliDir ?? DevinCliDir();
        var db = dir is null ? null : Path.Combine(dir, "sessions.db");
        if (db is null || !File.Exists(db)) yield break;
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var alive = isAlive ?? DevinProcessAlive;

        List<DevinRow> rows;
        try
        {
            rows = ReadDevinRows(db);
        }
        catch (Exception) { yield break; } // a locked or mid-write database just means no rows this pass

        foreach (var row in rows)
        {
            if (!DevinSessionOpen(dir!, row.Id, alive, out var pid)) continue;
            var lastActivityMs = row.LastActivitySec * 1000;
            // Devin writes last_activity_at on every message and step; a session whose feed went quiet is between
            // turns (idle), and one still writing is working. There is no explicit "turn running" flag to read.
            var status = now - lastActivityMs < DevinBusyMs ? "busy" : "idle";
            var project = Path.GetFileName((row.Cwd ?? "").TrimEnd('\\', '/'));
            yield return new AgentSession(
                Id: "devin:" + row.Id,
                Tool: "devin",
                Name: string.IsNullOrEmpty(project) ? row.Id : project,
                Project: project,
                Status: status,
                WaitingFor: null,
                Since: lastActivityMs,
                StartedAt: row.CreatedSec * 1000,
                Pid: pid,
                Model: string.IsNullOrWhiteSpace(row.Model) ? null : row.Model,
                Title: titles ? CleanTitle(row.Title) : null);
        }
    }

    /// <summary>How fresh <c>last_activity_at</c> must be for a Devin session to read as working.</summary>
    internal const long DevinBusyMs = 120_000;

    private sealed record DevinRow(string Id, string? Cwd, string? Model, long CreatedSec, long LastActivitySec, string? Title);

    private static List<DevinRow> ReadDevinRows(string dbPath)
    {
        var rows = new List<DevinRow>();
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select id, working_directory, model, created_at, last_activity_at, title from sessions where hidden = 0 order by last_activity_at desc limit 40";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new DevinRow(
                reader.IsDBNull(0) ? "" : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
                reader.IsDBNull(4) ? 0 : reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }
        return rows;
    }

    /// <summary>The Devin CLI folder on this OS (the sibling of the user config.json <see cref="DevinHook"/> edits), or null.</summary>
    internal static string? DevinCliDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var candidates = OperatingSystem.IsWindows()
            ? new[] { Path.Combine(appData, "devin", "cli") }
            : OperatingSystem.IsMacOS()
                ? new[] { Path.Combine(home, "Library", "Application Support", "Devin", "cli"),
                          Path.Combine(home, "Library", "Application Support", "devin", "cli") }
                : new[] { Path.Combine(home, ".config", "devin", "cli"),
                          Path.Combine(home, ".config", "Devin", "cli") };
        return candidates.FirstOrDefault(Directory.Exists);
    }

    /// <summary>
    /// Whether the session's lock file marks it open: held without read sharing (the open fails), or naming a pid
    /// that is still a live Devin process. A lock file that cannot be read at all counts as held — a process has it.
    /// </summary>
    private static bool DevinSessionOpen(string cliDir, string id, Func<int, bool> isAlive, out int? pid)
    {
        pid = null;
        var path = Path.Combine(cliDir, "session_locks", id + ".lock");
        if (!File.Exists(path)) return false;
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception) { return true; } // held without sharing, or unreadable: a live process has it
        try
        {
            if (int.TryParse(File.ReadAllText(path).Trim(), out var p) && p > 0)
            {
                pid = p;
                return isAlive(p);
            }
        }
        catch (Exception) { /* being written: the next poll reads it again */ }
        return false;
    }

    /// <summary>The lock's pid is a live Devin process — the name check keeps a recycled pid from reviving a dead session.</summary>
    private static bool DevinProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.StartsWith("devin", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
