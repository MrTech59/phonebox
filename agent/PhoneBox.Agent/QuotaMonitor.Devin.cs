using System.Net;
using System.Net.Http.Headers;

namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    /// <summary>
    /// Where Devin sessions come from: the desktop app's state database by default. Tests give sessions of their own
    /// instead of reading the real one.
    /// </summary>
    internal Func<IReadOnlyList<DevinQuota.Session>> DevinSessionSource { get; init; } = () => DevinQuota.FindSessions();

    private volatile QuotaProvider? _devin;
    private long _devinNextAt;
    private int _devinFailures;
    private int _devinOffline;
    private string? _devinRefused;
    private long _devinRefusedAt;

    /// <summary>Grok's interval; the quota endpoint is a cheap local read for the app.devin.ai backend.</summary>
    internal const long DevinHealthyMs = 180_000;
    private const long DevinSessionRecheckMs = 60_000;
    private const long DevinRefusedRetryMs = 1_800_000;
    private const long DevinOfflineRetryMs = 30_000;
    internal const int DevinOfflineRetries = 3;
    private const long DevinUnrecognizedMs = 900_000;
    private const long DevinMaxWaitMs = 3_605_000;
    private const string DevinName = "Devin";
    private const string DevinPlan = "Devin";
    internal const string DevinRefusedMessage = "Devin did not accept the session; open Devin Desktop or app.devin.ai to sign in again";
    internal const string DevinNoSessionMessage = "No Devin sign-in found; sign in to the Devin desktop app or app.devin.ai";
    internal const string DevinNoOrgMessage = "Devin organization not found; open the organization's Usage & Limits page at app.devin.ai once";

    private enum DevinResult { Ok, Limited, Refused, Offline, Unrecognized, Failed, WrongOrg }

    /// <summary>Devin is polled only while an enabled page shows Devin quotas. Unit tests without a config poll it.</summary>
    internal bool IsDevinEnabled() => config is null || config.Get().ShowDevinQuota();

    /// <summary>
    /// One pass of the usage loop for Devin. The token goes to app.devin.ai and nowhere else, and it is not written
    /// into the quota snapshot or the log.
    /// </summary>
    internal async Task DevinTickAsync(long nowMs, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        // Only while an enabled page shows Devin quotas: otherwise the session is not read and nothing is sent.
        if (!IsDevinEnabled())
        {
            _devin = null;
            return;
        }
        // A clock set back would otherwise hold the next check for as long as it moved.
        if (_devinNextAt - nowMs > DevinMaxWaitMs) _devinNextAt = nowMs + DevinMaxWaitMs;
        if (nowMs < _devinNextAt) return;

        IReadOnlyList<DevinQuota.Session> sessions;
        try { sessions = DevinSessionSource(); }
        catch (Exception) { sessions = []; }
        if (sessions.Count == 0)
        {
            _devin = KeepDevin(DevinNoSessionMessage);
            _devinNextAt = nowMs + DevinSessionRecheckMs;
            return;
        }

        // The same token signs in to every organization: a refusal applies to all of them, a wrong org only to that one.
        var print = Fingerprint(sessions[0].Token);
        if (print == _devinRefused && nowMs - _devinRefusedAt is >= 0 and < DevinRefusedRetryMs)
        {
            _devin = KeepDevin(DevinRefusedMessage);
            _devinNextAt = nowMs + DevinSessionRecheckMs;
            return;
        }

        (DevinResult Result, TimeSpan? RetryAfter, bool Tried) best = (DevinResult.Failed, null, false);
        foreach (var session in sessions)
        {
            if (session.OrgId is null)
            {
                _devin = KeepDevin(DevinNoOrgMessage);
                _devinNextAt = nowMs + DevinSessionRecheckMs;
                return;
            }
            var (result, retryAfter) = await FetchDevin(session, nowMs, ct);
            best = (result, retryAfter, true);
            if (result is DevinResult.Ok or DevinResult.Limited or DevinResult.Refused or DevinResult.Offline) break;
            // WrongOrg and Unrecognized/Failed for one org may still work for another.
        }
        if (!best.Tried) { _devinNextAt = nowMs + DevinSessionRecheckMs; return; }
        if (best.Result == DevinResult.WrongOrg) _devin = KeepDevin(DevinNoOrgMessage);

        // Retry-After counts from the answer, not from when the request left.
        var answeredMs = nowMs + Math.Max(0, Environment.TickCount64 - started);
        long next;
        switch (best.Result)
        {
            case DevinResult.Ok:
                _devinFailures = _devinOffline = 0;
                next = nowMs + DevinHealthyMs;
                break;
            case DevinResult.Refused:
                _devinRefused = print;
                _devinRefusedAt = nowMs;
                next = nowMs + DevinSessionRecheckMs;
                break;
            case DevinResult.Offline when _devinOffline <= DevinOfflineRetries:
                next = nowMs + DevinOfflineRetryMs;
                break;
            case DevinResult.Unrecognized:
                next = nowMs + DevinUnrecognizedMs;
                break;
            case DevinResult.Limited:
                next = answeredMs + (long)Math.Clamp((best.RetryAfter ?? TimeSpan.FromMinutes(5)).TotalMilliseconds, 0, 3_600_000);
                _devin = KeepDevin($"Devin is limiting quota checks; trying again at {DateTimeOffset.FromUnixTimeMilliseconds(next).ToLocalTime():HH:mm}");
                break;
            default:
                if (best.Result != DevinResult.Offline) _devinOffline = 0;
                next = nowMs + DevinBackoffMs(++_devinFailures);
                break;
        }
        _devinNextAt = next;
    }

    private async Task<(DevinResult Result, TimeSpan? RetryAfter)> FetchDevin(DevinQuota.Session session, long nowMs, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{DevinQuota.ApiBase}/api/{session.OrgId}/billing/quota/usage");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
            req.Headers.Add("x-cog-org-id", session.OrgId);
            req.Headers.Accept.ParseAdd("application/json");
            using var res = await Http.SendAsync(req, ct);
            _devinOffline = 0;
            if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                return (DevinResult.Limited, RetryAfter(res.Headers.RetryAfter) ?? TimeSpan.FromMinutes(5));
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                _devin = KeepDevin(DevinRefusedMessage);
                return (DevinResult.Refused, null);
            }
            if (res.StatusCode == HttpStatusCode.NotFound)
                return (DevinResult.WrongOrg, null);
            if (!res.IsSuccessStatusCode)
            {
                log.LogDebug("devin quota: HTTP {Status}", (int)res.StatusCode);
                _devin = KeepDevin($"Could not fetch quota (HTTP {(int)res.StatusCode})");
                return (DevinResult.Failed, null);
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            if (DevinQuota.Parse(body) is not { } reading)
            {
                log.LogDebug("devin quota: unrecognized reply ({Length} bytes)", body.Length);
                _devin = KeepDevin("Devin sent a quota reply this version doesn't recognize");
                return (DevinResult.Unrecognized, null);
            }
            _devin = new QuotaProvider("devin", DevinName, session.Plan ?? DevinPlan, reading.Limits, reading.Extra, nowMs, null);
            return (DevinResult.Ok, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            log.LogDebug("devin quota: {Msg}", ex.Message);
            if (++_devinOffline > DevinOfflineRetries || _devin is not { UpdatedAt: not null })
                _devin = KeepDevin("Could not reach Devin: " + ex.Message);
            return (DevinResult.Offline, null);
        }
        catch (Exception ex)
        {
            log.LogDebug("devin quota: {Msg}", ex.Message);
            _devin = KeepDevin("Could not fetch quota: " + ex.Message);
            return (DevinResult.Failed, null);
        }
    }

    private static long DevinBackoffMs(int failures) =>
        (long)TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Clamp(failures, 1, 10) - 1))).TotalMilliseconds;

    /// <summary>
    /// The last good reading stays on the card with the error beside it; with none, a card with only the error.
    /// </summary>
    private QuotaProvider KeepDevin(string error) =>
        _devin is { UpdatedAt: not null } prev ? prev with { Error = error }
            : new QuotaProvider("devin", DevinName, DevinPlan, [], null, null, error);
}
