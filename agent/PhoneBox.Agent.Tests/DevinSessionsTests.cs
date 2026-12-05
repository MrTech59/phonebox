using Microsoft.Data.Sqlite;
using PhoneBox.Agent;
using Xunit;

public sealed class DevinSessionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-devin-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string CliDir()
    {
        var cli = Path.Combine(_dir, "cli");
        Directory.CreateDirectory(Path.Combine(cli, "session_locks"));
        return cli;
    }

    private static void AddSession(string db, string id, string cwd, long created, long activity, string? title = null, int hidden = 0)
    {
        using var conn = new SqliteConnection($"Data Source={db};Mode=ReadWrite");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "insert into sessions (id, working_directory, backend_type, model, agent_mode, created_at, last_activity_at, title, hidden) values ($id, $cwd, 'windsurf', 'swe-2-flash-medium', 'bypass', $c, $a, $t, $h)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$cwd", cwd);
        cmd.Parameters.AddWithValue("$c", created);
        cmd.Parameters.AddWithValue("$a", activity);
        cmd.Parameters.AddWithValue("$t", title is null ? DBNull.Value : title);
        cmd.Parameters.AddWithValue("$h", hidden);
        cmd.ExecuteNonQuery();
    }

    private string NewDb(params (string Id, string Cwd, long Created, long Activity, string? Title, int Hidden)[] sessions)
    {
        var cli = CliDir();
        var db = Path.Combine(cli, "sessions.db");
        using (var conn = new SqliteConnection($"Data Source={db}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "create table sessions (id TEXT PRIMARY KEY, working_directory TEXT NOT NULL, backend_type TEXT NOT NULL, model TEXT NOT NULL, agent_mode TEXT NOT NULL, created_at INTEGER NOT NULL, last_activity_at INTEGER NOT NULL, title TEXT, hidden INTEGER NOT NULL DEFAULT 0)";
            cmd.ExecuteNonQuery();
        }
        foreach (var s in sessions) AddSession(db, s.Id, s.Cwd, s.Created, s.Activity, s.Title, s.Hidden);
        return cli;
    }

    private static string Lock(string cli, string id, string contents)
    {
        var path = Path.Combine(cli, "session_locks", id + ".lock");
        File.WriteAllText(path, contents);
        return path;
    }

    [Fact]
    public void ReadsOnlySessionsWithALiveLock()
    {
        var cli = NewDb(
            ("held-session", @"G:\Dev\PhoneBox", 1000, 2000, "Setup phonebox", 0),
            ("pid-session", @"G:\Dev\Other", 900, 1900, null, 0),
            ("dead-session", @"G:\Dev\Dead", 800, 1800, null, 0),
            ("no-lock", @"G:\Dev\None", 700, 1700, null, 0),
            ("hidden-one", @"G:\Dev\Hidden", 600, 1600, null, 1));

        // held-session's lock is exclusively held, like a live Devin process keeps it
        var held = Lock(cli, "held-session", "");
        var heldStream = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Lock(cli, "pid-session", "4321");
            Lock(cli, "dead-session", "9999");
            var rows = SessionMonitor.ReadDevin(cli, isAlive: pid => pid == 4321, nowMs: 2_000_000 + 60_000, titles: true).ToList();

            Assert.Equal(2, rows.Count);
            var first = rows[0];
            Assert.Equal("devin:held-session", first.Id);
            Assert.Equal("devin", first.Tool);
            Assert.Equal("PhoneBox", first.Project);
            Assert.Equal("Setup phonebox", first.Title);
            Assert.Equal("swe-2-flash-medium", first.Model);
            Assert.Null(first.Pid); // the held lock cannot be read for its pid
            Assert.Equal("busy", first.Status); // last activity 60 s ago
            Assert.Equal(2_000_000, first.Since);
            Assert.Equal(1_000_000, first.StartedAt);

            var second = rows[1];
            Assert.Equal("devin:pid-session", second.Id);
            Assert.Equal(4321, second.Pid);
            Assert.Null(second.Title);
            Assert.Equal("idle", second.Status); // last activity 160 s ago
        }
        finally { heldStream.Dispose(); }
    }

    [Fact]
    public void StatusFollowsActivityFreshness()
    {
        var cli = NewDb(("s", @"G:\Dev\X", 100, 1000, null, 0));
        Lock(cli, "s", "7");
        var busy = Assert.Single(SessionMonitor.ReadDevin(cli, isAlive: _ => true, nowMs: 1_000_000 + 119_999));
        Assert.Equal("busy", busy.Status);
        var idle = Assert.Single(SessionMonitor.ReadDevin(cli, isAlive: _ => true, nowMs: 1_000_000 + 120_000));
        Assert.Equal("idle", idle.Status);
    }

    [Fact]
    public void TitlesStayOffUnlessAsked()
    {
        var cli = NewDb(("s", @"G:\Dev\X", 100, 1000, "A private title", 0));
        Lock(cli, "s", "7");
        Assert.Null(Assert.Single(SessionMonitor.ReadDevin(cli, isAlive: _ => true, nowMs: 2_000_000)).Title);
        Assert.Equal("A private title", Assert.Single(SessionMonitor.ReadDevin(cli, isAlive: _ => true, nowMs: 2_000_000, titles: true)).Title);
    }

    [Fact]
    public void MissingStoreReadsEmpty()
    {
        Assert.Empty(SessionMonitor.ReadDevin(Path.Combine(_dir, "nope"), isAlive: _ => true));
    }
}
