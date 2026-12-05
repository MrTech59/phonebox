using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

/// <summary>
/// Devin integration: a PermissionRequest command hook in the user config (%APPDATA%\devin\config.json on Windows,
/// ~/.config/devin/config.json elsewhere, under the "hooks" key) posts each permission prompt to the agent, which shows
/// it on the phone and returns Allow / Deny in Devin's own output shape ({"decision":"approve"} / {"decision":"block"}).
/// No answer prints nothing, and Devin asks in its normal UI as usual. Devin CLI, Devin Desktop and cloud sessions all
/// fire the same event; the hook command is installed once and applies to every session.
/// </summary>
public static class DevinHook
{
    public const string Endpoint = "/api/hooks/devin/permission";
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static readonly string ConfigPath = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "devin", "config.json")
        : Path.Combine(Home, ".config", "devin", "config.json");

    /// <summary>Handles one hook call; returns the JSON for the hook to print, or null for "no decision".</summary>
    public static async Task<object?> HandleAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor sessions, CancellationToken aborted)
    {
        var d = cfg.Get().Devin;
        if (!d.PhoneApprovals) { approvals.Skipped("Devin", "Ask on the phone is off"); return null; }
        if (d.OnlyWhenAway && Idle.Seconds() < 60)
        { approvals.Skipped("Devin", "the computer is in use (Only when I am away)"); return null; }
        if (ToPermissionRequest(input) is not { } request) return null;
        var decision = await ClaudeHook.DecideAsync(request, cfg, approvals, sessions, aborted, "Devin", "devin:",
            allowQuestions: false, timeoutSec: d.TimeoutSec);
        return Output(decision);
    }

    /// <summary>Devin's answer for a phone decision: approve (also for Allow always, which Devin has no rule for), block, or null.</summary>
    internal static object? Output(string? decision) => decision switch
    {
        "allow" or "always" => new { decision = "approve" },
        "deny" => new { decision = "block", reason = "Denied from the PhoneBox panel." },
        _ => null,
    };

    /// <summary>
    /// Devin's hook input in the PermissionRequest shape the approval flow reads: its tool names are mapped to the
    /// Claude Code names the card titles and the high-risk check know (exec → Bash, read → Read, …); an MCP tool keeps
    /// its mcp__name__tool form. Null for an input without a tool name.
    /// </summary>
    internal static JsonElement? ToPermissionRequest(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        if (Str(input, "tool_name") is not { Length: > 0 } tool) return null;
        var request = JsonNode.Parse(input.GetRawText()) as JsonObject ?? new JsonObject();
        request["tool_name"] = MapTool(tool);
        return JsonSerializer.SerializeToElement(request);
    }

    internal static string MapTool(string tool)
    {
        if (tool.StartsWith("mcp__", StringComparison.Ordinal)) return tool;
        return tool.ToLowerInvariant() switch
        {
            "exec" or "bash" or "shell" or "run_command" => "Bash",
            "read" => "Read",
            "edit" or "multiedit" or "notebookedit" => "Edit",
            "write" or "create" => "Write",
            "grep" or "search" => "Grep",
            "glob" or "find" or "ls" => "Glob",
            "webfetch" or "fetch" => "WebFetch",
            "websearch" or "search_web" => "WebSearch",
            "todowrite" => "TodoWrite",
            "askuserquestion" => "AskUserQuestion",
            _ => tool,
        };
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---------------------------------------------------------------- install / remove the hook in the user config.json

    /// <summary>
    /// The hook's command, the same curl the Claude Code hook uses: stdin is posted to the agent and its answer is the
    /// hook's stdout. Windows runs curl.exe (the hook may run in PowerShell, where curl is Invoke-WebRequest).
    /// </summary>
    private static string HookCommand(int port, bool windows) =>
        $"{(windows ? "curl.exe" : "curl")} -s --noproxy 127.0.0.1 --max-time 3600 -X POST http://127.0.0.1:{port}{Endpoint} -H \"Content-Type: application/json\" --data-binary \"@-\"";

    /// <summary>A PhoneBox hook: a command posting to 127.0.0.1:&lt;any port&gt;<see cref="Endpoint"/> (see ClaudeHook.IsOurs).</summary>
    internal static bool IsOurs(JsonNode? hook) => ClaudeHook.IsOurs(hook, Endpoint);

    public static bool Installed() => Installed(ConfigPath);

    internal static bool Installed(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return root is JsonObject obj
                && obj["hooks"] is JsonObject hooks
                && hooks["PermissionRequest"] is JsonArray groups
                && groups.Any(g => g is JsonObject go && go["hooks"] is JsonArray hs && hs.Any(IsOurs));
        }
        catch { return false; }
    }

    /// <summary>
    /// Adds (or, with install = false, removes) the PhoneBox hook under "hooks" in the Devin user config, keeping every
    /// other key, hook and a backup. Returns the first error, or null.
    /// </summary>
    public static string? Configure(bool install, int port, int timeoutSec) =>
        Configure(install, port, timeoutSec, ConfigPath, OperatingSystem.IsWindows());

    internal static string? Configure(bool install, int port, int timeoutSec, string path, bool windows)
    {
        try
        {
            JsonObject root;
            string? text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { text = null; }
            if (text is not null)
            {
                if (string.IsNullOrWhiteSpace(text)) root = new JsonObject();
                else
                {
                    root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                           ?? throw new InvalidDataException("config.json is not a JSON object");
                    if (!install && !HasAny(root)) return null; // nothing of PhoneBox's to remove: the file stays as written
                    AppPaths.WriteAllTextPrivate(path + ".phonebox.bak", text);
                }
            }
            else
            {
                if (!install) return null;
                root = new JsonObject { ["version"] = 1 };
            }

            // a value of another shape is the user's to fix: replacing or dropping it would lose what they wrote
            if (root["hooks"] is { } hooksNode && hooksNode is not JsonObject)
                throw new InvalidDataException("\"hooks\" in config.json is not a JSON object");
            var hooks = root["hooks"] as JsonObject ?? new JsonObject();
            if (hooks["PermissionRequest"] is { } prNode && prNode is not JsonArray)
                throw new InvalidDataException("\"hooks.PermissionRequest\" in config.json is not a list");
            var groups = hooks["PermissionRequest"] as JsonArray ?? new JsonArray();
            foreach (var g in groups.ToList())
            {
                if (g is not JsonObject go || go["hooks"] is not JsonArray hs) continue;
                foreach (var h in hs.Where(IsOurs).ToList()) hs.Remove(h);
                if (hs.Count == 0) groups.Remove(g);
            }
            if (install)
                groups.Add(new JsonObject
                {
                    // no matcher: every tool's permission request reaches the phone
                    ["hooks"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = HookCommand(port, windows),
                        // the phone's time to answer plus a margin, so Devin does not give up on a pending request
                        ["timeout"] = Math.Clamp(timeoutSec, 10, 3600) + 15,
                    }),
                });
            if (groups.Count > 0) { if (!ReferenceEquals(hooks["PermissionRequest"], groups)) hooks["PermissionRequest"] = groups; }
            else hooks.Remove("PermissionRequest");
            if (hooks.Count > 0) { if (!ReferenceEquals(root["hooks"], hooks)) root["hooks"] = hooks; }
            else root.Remove("hooks");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            AppPaths.WriteAllTextPrivate(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            try { File.Move(tmp, path, overwrite: true); }
            catch
            {
                try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    private static bool HasAny(JsonObject root) =>
        root["hooks"] is JsonObject hooks
        && hooks["PermissionRequest"] is JsonArray groups
        && groups.Any(g => g is JsonObject go && go["hooks"] is JsonArray hs && hs.Any(IsOurs));
}
