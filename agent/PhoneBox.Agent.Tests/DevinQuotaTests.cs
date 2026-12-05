using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>Devin daily/weekly quotas from fixture JSON and a fake session. These tests never read the real
/// state.vscdb or call the network.</summary>
public sealed class DevinQuotaTests
{
    private const string Token = "devin-session-token$fixture";
    private const string Org = "org-0123456789abcdef0123456789abcdef";

    private const string QuotaBody = """
        {"is_quota_plan":true,"has_quota_allocation":true,
         "daily_percentage":40.0,"weekly_percentage":16.0,
         "daily_reset_at":"2026-12-05T00:00:00-08:00","weekly_reset_at":"2026-12-06T00:00:00-08:00",
         "overage_balance":0.0,"hide_daily_quota":false}
        """;

    private static readonly long Now = DateTimeOffset.Parse("2026-12-04T12:00:00Z").ToUnixTimeMilliseconds();

    [Fact]
    public void ParseGivesDailyAndWeeklyUsedPercents()
    {
        var reading = DevinQuota.Parse(QuotaBody);
        Assert.NotNull(reading);
        Assert.Equal(2, reading.Value.Limits.Count);
        var daily = reading.Value.Limits[0];
        Assert.Equal("Daily", daily.Label);
        Assert.Equal(40, daily.Percent);
        Assert.Equal(86400, daily.WindowSec);
        Assert.NotNull(daily.ResetsAt);
        var weekly = reading.Value.Limits[1];
        Assert.Equal("Weekly", weekly.Label);
        Assert.Equal(16, weekly.Percent);
        Assert.Equal(7 * 86400, weekly.WindowSec);
        Assert.Null(reading.Value.Extra);
    }

    [Fact]
    public void HiddenDailyQuotaKeepsOnlyWeekly()
    {
        var reading = DevinQuota.Parse("""{"daily_percentage":40,"weekly_percentage":16,"hide_daily_quota":true}""");
        Assert.NotNull(reading);
        var limit = Assert.Single(reading.Value.Limits);
        Assert.Equal("Weekly", limit.Label);
    }

    [Fact]
    public void OverageBalanceBecomesTheExtraLine()
    {
        var reading = DevinQuota.Parse("""{"weekly_percentage":16,"overage_balance":12.5}""");
        Assert.NotNull(reading);
        Assert.Equal("Extra usage: $12.50", reading.Value.Extra);
    }

    [Fact]
    public void EmptyAndBrokenRepliesGiveNothing()
    {
        Assert.Null(DevinQuota.Parse("not json"));
        Assert.Null(DevinQuota.Parse("[]"));
        Assert.Null(DevinQuota.Parse("{}"));
        Assert.Null(DevinQuota.Parse("""{"hide_daily_quota":true}"""));
    }

    private static DevinQuota.Session Session() => new(Token, Org, "Free");

    private (QuotaMonitor Agent, Script Http) Agent(params DevinQuota.Session[] sessions)
    {
        var http = new Script { Reply = _ => Json(QuotaBody) };
        return (new QuotaMonitor(new ListLog())
        {
            DevinSessionSource = () => sessions,
            HttpHandler = http,
        }, http);
    }

    [Fact]
    public async Task ASessionGivesADevinCard()
    {
        var (agent, http) = Agent(Session());
        await agent.DevinTickAsync(Now, default);
        Assert.Single(http.Urls, u => u == $"https://app.devin.ai/api/{Org}/billing/quota/usage");
        var card = Assert.Single(agent.Snapshot(Now), p => p.Id == "devin");
        Assert.Equal("Devin", card.Name);
        Assert.Equal("Free", card.Plan);
        Assert.Equal(2, card.Limits.Count);
        Assert.Null(card.Error);
    }

    [Fact]
    public async Task NoSessionShowsWhyInsteadOfAsking()
    {
        var (agent, http) = Agent();
        await agent.DevinTickAsync(Now, default);
        Assert.Empty(http.Urls);
        var card = Assert.Single(agent.Snapshot(Now), p => p.Id == "devin");
        Assert.Equal(QuotaMonitor.DevinNoSessionMessage, card.Error);
    }

    [Fact]
    public async Task ARejectedTokenWaitsBeforeAskingAgain()
    {
        var http = new Script { Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) };
        var agent = new QuotaMonitor(new ListLog())
        {
            DevinSessionSource = () => [Session()],
            HttpHandler = http,
        };
        await agent.DevinTickAsync(Now, default);
        await agent.DevinTickAsync(Now + 60_000, default);
        Assert.Single(http.Urls);
        Assert.Equal(QuotaMonitor.DevinRefusedMessage, Assert.Single(agent.Snapshot(Now), p => p.Id == "devin").Error);
    }

    [Fact]
    public async Task AWrongOrgTriesTheNextOne()
    {
        var other = new DevinQuota.Session(Token, "org-ffffffffffffffffffffffffffffffff", "Free");
        var calls = 0;
        var http = new Script
        {
            Reply = _ => ++calls == 1
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json(QuotaBody),
        };
        var agent = new QuotaMonitor(new ListLog())
        {
            DevinSessionSource = () => [Session(), other],
            HttpHandler = http,
        };
        await agent.DevinTickAsync(Now, default);
        Assert.Equal(2, http.Urls.Count);
        Assert.Contains(http.Urls, u => u.Contains("org-ffff"));
        Assert.Null(Assert.Single(agent.Snapshot(Now), p => p.Id == "devin").Error);
    }

    // A second, enabled page without quotas: the agent re-enables the first page when every page is off.
    private static string Page(string widget, bool enabled = true) =>
        "{\"pages\":[{\"id\":\"p\",\"title\":\"P\",\"enabled\":" + (enabled ? "true" : "false") + ",\"widgets\":[" + widget + "]},"
        + "{\"id\":\"other\",\"title\":\"Other\",\"enabled\":true,\"widgets\":[{\"id\":\"n\",\"type\":\"note\",\"x\":0,\"y\":0,\"w\":4,\"h\":2,\"options\":{}}]}]}";

    [Theory]
    [InlineData("""{"id":"q","type":"quotas","x":0,"y":0,"w":12,"h":6,"options":{"providers":["claude","devin"]}}""", true)]
    [InlineData("""{"id":"q","type":"codexbar","x":0,"y":0,"w":12,"h":6,"options":{"providers":["devin"]}}""", true)]
    [InlineData("""{"id":"q","type":"quotas","x":0,"y":0,"w":12,"h":6,"options":{"providers":["claude","grok"]}}""", false)]
    [InlineData("""{"id":"r","type":"quotaring","x":0,"y":0,"w":3,"h":3,"options":{"provider":"devin"}}""", true)]
    [InlineData("""{"id":"c","type":"clock","x":0,"y":0,"w":6,"h":4,"options":{"status":true,"providers":["devin"]}}""", true)]
    [InlineData("""{"id":"c","type":"clock","x":0,"y":0,"w":6,"h":4,"options":{"status":false,"providers":["devin"]}}""", false)]
    public async Task DevinIsAskedOnlyWhileAnEnabledPageShowsIt(string widget, bool asked)
    {
        var path = Path.Combine(Path.GetTempPath(), "phonebox-devin-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, Page(widget));
            var http = new Script { Reply = _ => Json(QuotaBody) };
            var agent = new QuotaMonitor(new ConfigStore(path), new ListLog())
            {
                DevinSessionSource = () => [Session()],
                HttpHandler = http,
            };
            await agent.DevinTickAsync(Now, default);
            Assert.Equal(asked, http.Urls.Count > 0);
            if (!asked) Assert.DoesNotContain(agent.Snapshot(Now), p => p.Id == "devin");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task AQuotasWidgetWithoutItsOwnListFollowsTheSharedOne()
    {
        var widget = """{"id":"q","type":"quotas","x":0,"y":0,"w":12,"h":6,"options":{}}""";
        var mk = (string providers) =>
        {
            var path = Path.Combine(Path.GetTempPath(), "phonebox-devin-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, Page(widget)[..^1] + ",\"codexBar\":{\"providers\":[" + providers + "]}}");
            var http = new Script { Reply = _ => Json(QuotaBody) };
            return (new QuotaMonitor(new ConfigStore(path), new ListLog())
            {
                DevinSessionSource = () => [Session()],
                HttpHandler = http,
            }, http, path);
        };
        var (on, onHttp, onPath) = mk("\"claude\",\"devin\"");
        try
        {
            await on.DevinTickAsync(Now, default);
            Assert.NotEmpty(onHttp.Urls);
        }
        finally { File.Delete(onPath); }
        var (off, offHttp, offPath) = mk("\"claude\",\"grok\"");
        try
        {
            await off.DevinTickAsync(Now, default);
            Assert.Empty(offHttp.Urls);
        }
        finally { File.Delete(offPath); }
    }

    private static HttpResponseMessage Json(string body)
    {
        var res = new HttpResponseMessage(HttpStatusCode.OK);
        res.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return res;
    }

    private sealed class Script : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Reply { get; set; } = static _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Reply(request));
        }
    }

    private sealed class ListLog : ILogger<QuotaMonitor>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
