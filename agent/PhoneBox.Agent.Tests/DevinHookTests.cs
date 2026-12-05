using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

public sealed class DevinHookTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static (ConfigStore cfg, ApprovalStore approvals, SessionMonitor sessions, string dir) Setup(string configJson)
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-devin-hook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cfgPath = Path.Combine(dir, "config.json");
        File.WriteAllText(cfgPath, configJson);
        var cfg = new ConfigStore(cfgPath);
        var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance, TimeProvider.System,
            Path.Combine(dir, "approval-history.json"));
        var sessions = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return (cfg, approvals, sessions, dir);
    }

    private const string On = """{"devin":{"phoneApprovals":true,"onlyWhenAway":false,"timeoutSec":30}}""";

    [Fact]
    public async Task PermissionRequestIsShownAsDevinAndAllowBecomesApprove()
    {
        var (cfg, approvals, sessions, dir) = Setup(On);
        try
        {
            var pending = DevinHook.HandleAsync(Json("""
                {"hook_event_name":"PermissionRequest","session_id":"sess-1","cwd":"/work/phonebox",
                 "tool_name":"exec","tool_input":{"command":"npm test","description":"Run the test suite"}}
                """), cfg, approvals, sessions, CancellationToken.None);

            var approval = Assert.Single(approvals.Snapshot());
            Assert.Equal("Devin", approval.Source);
            Assert.Equal("phonebox", approval.Project);
            Assert.Equal("Run a command", approval.Tool); // exec is shown with the Bash title
            Assert.Equal("npm test", approval.Detail);
            Assert.Equal("Run the test suite", approval.Description);
            Assert.Equal("devin:sess-1", approval.SessionRef); // the id a sessions widget would list it under
            Assert.True(approvals.Decide(approval.Id, "allow"));

            var output = await pending;
            Assert.NotNull(output);
            Assert.Contains("\"decision\":\"approve\"", JsonSerializer.Serialize(output));

            var entry = Assert.Single(approvals.History()); // the history the sessions widget reads per session
            Assert.Equal("devin:sess-1", entry.SessionRef);
            Assert.Equal("allow", entry.Outcome);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task DenyBecomesBlock()
    {
        var (cfg, approvals, sessions, dir) = Setup(On);
        try
        {
            var pending = DevinHook.HandleAsync(Json("""
                {"tool_name":"read","tool_input":{"file_path":"/work/phonebox/a.txt"},"cwd":"/work/phonebox","session_id":"s"}
                """), cfg, approvals, sessions, CancellationToken.None);
            var approval = Assert.Single(approvals.Snapshot());
            Assert.True(approvals.Decide(approval.Id, "deny"));
            var json = JsonSerializer.Serialize(await pending);
            Assert.Contains("\"decision\":\"block\"", json);
            Assert.Contains("Denied from the PhoneBox panel", json);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task NoAnswerLeavesDevinItsNormalPrompt()
    {
        var (cfg, approvals, sessions, dir) = Setup(On);
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel(); // the hook's request went away: the wait ends with no decision
            var output = await DevinHook.HandleAsync(Json("""{"tool_name":"exec","tool_input":{"command":"ls"},"cwd":"/w","session_id":"s"}"""),
                cfg, approvals, sessions, cts.Token);
            Assert.Null(output);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task PhoneApprovalsOffReturnsNoOutputAndNoCard()
    {
        var (cfg, approvals, sessions, dir) = Setup("""{"devin":{"phoneApprovals":false}}""");
        try
        {
            var output = await DevinHook.HandleAsync(Json("""{"tool_name":"exec","tool_input":{"command":"ls"},"cwd":"/w","session_id":"s"}"""),
                cfg, approvals, sessions, CancellationToken.None);
            Assert.Null(output);
            Assert.Empty(approvals.Snapshot());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void DevinToolNamesMapToTheCardTitles()
    {
        Assert.Equal("Bash", DevinHook.MapTool("exec"));
        Assert.Equal("Bash", DevinHook.MapTool("run_command"));
        Assert.Equal("Edit", DevinHook.MapTool("edit"));
        Assert.Equal("Write", DevinHook.MapTool("write"));
        Assert.Equal("Read", DevinHook.MapTool("read"));
        Assert.Equal("mcp__github__create_issue", DevinHook.MapTool("mcp__github__create_issue"));
        Assert.Equal("custom_tool", DevinHook.MapTool("custom_tool"));
    }

    [Fact]
    public void OutputShape()
    {
        Assert.Null(DevinHook.Output(null));
        Assert.Null(DevinHook.Output("skip"));
        Assert.Equal("{\"decision\":\"approve\"}", JsonSerializer.Serialize(DevinHook.Output("allow")));
        Assert.Equal("{\"decision\":\"approve\"}", JsonSerializer.Serialize(DevinHook.Output("always")));
    }

    [Fact]
    public void ConfigurePreservesOtherConfigAndRemovesOnlyPhoneBox()
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-devin-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, """
                {"version":1,"hooks":{"PermissionRequest":[{"matcher":"exec","hooks":[{"type":"command","command":"echo mine"}]}],"PostToolUse":[{"hooks":[{"type":"command","command":"echo done"}]}]},"devin":{"phoneApprovals":true}}
                """);

            Assert.Null(DevinHook.Configure(true, 18765, 30, path, windows: true));
            Assert.True(DevinHook.Installed(path));
            Assert.Contains(DevinHook.Endpoint, File.ReadAllText(path));
            Assert.True(File.Exists(path + ".phonebox.bak"));

            Assert.Null(DevinHook.Configure(false, 18765, 30, path, windows: true));
            Assert.False(DevinHook.Installed(path));
            var text = File.ReadAllText(path);
            Assert.Contains("echo mine", text);
            Assert.Contains("echo done", text);
            Assert.Contains("\"devin\"", text);
            Assert.DoesNotContain(DevinHook.Endpoint, text);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ConfigureCreatesTheFileWhenMissing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-devin-new-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "devin", "config.json");
            Assert.Null(DevinHook.Configure(true, 18765, 30, path, windows: false));
            Assert.True(DevinHook.Installed(path));
            var text = File.ReadAllText(path);
            Assert.Contains("curl -s", text);
            Assert.Contains("--noproxy 127.0.0.1", text);
            Assert.Contains("/api/hooks/devin/permission", text);

            Assert.Null(DevinHook.Configure(false, 18765, 30, path, windows: false));
            Assert.False(DevinHook.Installed(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void UnrelatedHookAtTheSameEndpointIsNotOurs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-devin-unrelated-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, """
                {"hooks":{"PermissionRequest":[{"hooks":[{"type":"command","command":"curl http://127.0.0.1:9000/api/hooks/devin/permission-audit -d @-"}]}]}}
                """);
            Assert.False(DevinHook.Installed(path));
            Assert.Null(DevinHook.Configure(true, 18765, 30, path, windows: true));
            Assert.Null(DevinHook.Configure(false, 18765, 30, path, windows: true));
            Assert.Contains("permission-audit", File.ReadAllText(path));
        }
        finally { Directory.Delete(dir, true); }
    }
}
