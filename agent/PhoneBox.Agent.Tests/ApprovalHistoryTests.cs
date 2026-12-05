using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

public sealed class ApprovalHistoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-history-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public ApprovalHistoryTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "approval-history.json");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private ApprovalStore Store(out PushStore push)
    {
        push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        return new ApprovalStore(push, NullLogger<ApprovalStore>.Instance, TimeProvider.System, _path);
    }

    private static Approval Card() => new(ApprovalStore.NewId(), "Devin", "s1", "phonebox", "/work/phonebox",
        "Run a command", "git status", null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60_000);

    [Fact]
    public async Task APhoneAnswerIsRecordedWithItsOutcome()
    {
        var store = Store(out _);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var ask = store.AskAsync(Card(), CancellationToken.None);
        var card = Assert.Single(store.Snapshot());
        Assert.True(store.Decide(card.Id, "deny"));
        Assert.Equal("deny", await ask);

        var entry = Assert.Single(store.History());
        Assert.Equal("Devin", entry.Source);
        Assert.Equal("Run a command", entry.Tool);
        Assert.Equal("git status", entry.Detail);
        Assert.Equal("deny", entry.Outcome);
        Assert.Null(entry.SessionRef); // this card was made by hand, without a session ref
        Assert.True(File.Exists(_path)); // it survives the process: the settings page reads the file
    }

    [Fact]
    public async Task NoPhoneRecordsNoPhone()
    {
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, 0);
        var store = Store(out _);
        Assert.Null(await store.AskAsync(Card(), CancellationToken.None));
        var entry = Assert.Single(store.History());
        Assert.Equal("no-phone", entry.Outcome);
    }

    [Fact]
    public async Task WithdrawRecordsAnsweredOnTheComputer()
    {
        var store = Store(out _);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var ask = store.AskAsync(Card(), CancellationToken.None);
        var card = Assert.Single(store.Snapshot());
        Assert.Equal(1, store.Withdraw("Devin", card.Session));
        Assert.Null(await ask);
        Assert.Equal("computer", Assert.Single(store.History()).Outcome);
    }

    [Fact]
    public void HistorySurvivesARestartAndClearDeletesTheFile()
    {
        var path = _path;
        // write through one store, read through another: what the settings page gets is the file
        var hist = new ApprovalHistoryStore(path);
        hist.Add(Card(), "allow");
        var again = new ApprovalHistoryStore(path);
        var entry = Assert.Single(again.All());
        Assert.Equal("allow", entry.Outcome);

        hist.Clear();
        Assert.False(File.Exists(path));
        Assert.Empty(new ApprovalHistoryStore(path).All()); // a store that already read keeps its copy, like the agent's
    }

    [Fact]
    public void TheFileIsCapped()
    {
        var store = new ApprovalHistoryStore(_path);
        for (var i = 0; i < ApprovalHistoryStore.MaxEntries + 20; i++) store.Add(Card(), "allow");
        Assert.Equal(ApprovalHistoryStore.MaxEntries, store.All().Count);
    }

    [Fact]
    public void ADamagedFileReadsAsEmpty()
    {
        File.WriteAllText(_path, "not json{");
        var store = new ApprovalHistoryStore(_path);
        Assert.Empty(store.All());
    }
}
