using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The permission prompts the phone was offered and how each ended, kept in
/// <c>approval-history.json</c> next to config.json for the settings page's "Recent requests" list. Written whole on
/// every finished request (they are human-paced, so a rewrite is cheap), capped at <see cref="MaxEntries"/>. The file
/// holds the same details the phone's cards did — commands, paths — so it is owner-only and never a phone path
/// (the endpoint lives under /api/settings, which Lan.AllowedOverLan does not pass).
/// </summary>
public sealed class ApprovalHistoryStore
{
    public const int MaxEntries = 200;
    internal const int MaxDetailChars = 500;

    /// <param name="Outcome">How the request ended: the phone's answer ("allow", "deny", "always", "skip", or a
    /// question's answer text), or "expired" (no answer in time), "cancelled" (the hook went away), "computer"
    /// (Withdraw: the agent went on without the phone), "done" (Done on a reply card) or "no-phone".</param>
    public sealed record Entry(long At, string Source, string Project, string Tool, string Detail, string Kind, string Outcome, long DecidedAt)
    {
        /// <summary>The session's id as the phone's sessions widget knows it (see Approval.SessionRef); the settings
        /// page does not use it, the phone's session details do.</summary>
        public string? SessionRef { get; init; }
    }

    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly Lock _gate = new();
    private List<Entry> _entries = [];
    private bool _loaded;

    public ApprovalHistoryStore(string path) => _path = path;

    /// <summary>Records one finished request, newest first. Best-effort: a file that cannot be read or written is
    /// skipped, never thrown into the hook's answer path.</summary>
    public void Add(Approval a, string outcome)
    {
        var detail = a.Detail.Length > MaxDetailChars ? a.Detail[..MaxDetailChars] + "…" : a.Detail;
        var entry = new Entry(a.CreatedAt, a.Source, a.Project, a.Tool, detail, a.Kind, outcome, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        { SessionRef = a.SessionRef };
        lock (_gate)
        {
            try
            {
                Load();
                _entries.Insert(0, entry);
                if (_entries.Count > MaxEntries) _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
                var tmp = _path + ".tmp";
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                AppPaths.WriteAllTextPrivate(tmp, JsonSerializer.Serialize(_entries, WriteOpts));
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                try { File.Delete(_path + ".tmp"); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Everything recorded, newest first; empty when there is no file or it cannot be read.</summary>
    public IReadOnlyList<Entry> All()
    {
        lock (_gate)
        {
            Load();
            return _entries.ToList();
        }
    }

    /// <summary>Forgets everything: the file is deleted.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries = [];
            _loaded = true;
            try { File.Delete(_path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Called under the gate. A file that is there but cannot be read reads as empty rather than replacing it: the
    // entries stay unloaded, so the next Add tries again instead of writing over what it could not see.
    private void Load()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(_path)) { _entries = []; return; }
            _entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_path), WriteOpts) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _entries = [];
            _loaded = false; // try again next time: the file may only be locked for a moment
        }
    }
}
