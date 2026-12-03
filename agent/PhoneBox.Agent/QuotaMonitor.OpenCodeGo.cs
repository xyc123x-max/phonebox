using System.Net;
using System.Net.Http.Headers;

namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    /// <summary>The OpenCode CLI's auth file (read only). Tests point it at a file of their own.</summary>
    internal string OpenCodeAuthPath { get; init; } = OpenCodeGoQuota.DefaultAuthPath();

    private volatile QuotaProvider? _openCodeGo;
    private long _openCodeGoNextAt;
    private int _openCodeGoFailures;
    private int _openCodeGoOffline;

    internal const long OpenCodeGoHealthyMs = 180_000;
    private const long OpenCodeGoTokenRecheckMs = 60_000;
    private const long OpenCodeGoOfflineRetryMs = 30_000;
    internal const int OpenCodeGoOfflineRetries = 3;
    private const long OpenCodeGoUnrecognizedMs = 900_000;
    private const long OpenCodeGoMaxWaitMs = 3_605_000;
    private const string OpenCodeGoId = "opencodego";
    private const string OpenCodeGoRefusedMessage = "OpenCode Go did not accept the sign-in; it refreshes when the CLI runs";

    private enum OpenCodeGoResult { Ok, Limited, Refused, Offline, Unrecognized, Failed }

    /// <summary>
    /// One pass of the usage loop for OpenCode Go. The CLI's bearer is sent to opencode.ai's usage endpoint and
    /// nowhere else.
    /// </summary>
    internal async Task OpenCodeGoTickAsync(long nowMs, CancellationToken ct)
    {
        // nowMs was read before this pass; the auth read and the request take time too.
        var started = Environment.TickCount64;
        // Only while an enabled page shows OpenCode Go quotas: otherwise the auth file is not read and nothing is sent.
        if (!IsOpenCodeGoEnabled())
        {
            _openCodeGo = null;
            return;
        }
        // A clock set back would otherwise hold the next check for as long as it moved; a clock set forward
        // keeps a pending Retry-After instead of asking at once.
        if (_openCodeGoNextAt - nowMs > OpenCodeGoMaxWaitMs) _openCodeGoNextAt = nowMs + OpenCodeGoMaxWaitMs;
        if (nowMs < _openCodeGoNextAt) return;

        string? json = null;
        try
        {
            if (File.Exists(OpenCodeAuthPath)) json = await File.ReadAllTextAsync(OpenCodeAuthPath, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // the CLI may be rewriting the file; the next pass reads it
        }
        var key = string.IsNullOrWhiteSpace(json) ? null : OpenCodeGoQuota.ReadKey(json);
        if (key is null)
        {
            _openCodeGo = KeepOpenCodeGo("Not signed in to OpenCode Go");
            _openCodeGoNextAt = nowMs + OpenCodeGoTokenRecheckMs;
            return;
        }

        var (result, retryAfter) = await FetchOpenCodeGo(key, nowMs, ct);
        // Retry-After counts from the answer, not from when the request left.
        var answeredMs = nowMs + Math.Max(0, Environment.TickCount64 - started);
        long next;
        switch (result)
        {
            case OpenCodeGoResult.Ok:
                _openCodeGoFailures = _openCodeGoOffline = 0;
                next = nowMs + OpenCodeGoHealthyMs;
                break;
            case OpenCodeGoResult.Refused:
                next = nowMs + OpenCodeGoTokenRecheckMs;
                break;
            case OpenCodeGoResult.Offline when _openCodeGoOffline <= OpenCodeGoOfflineRetries:
                next = nowMs + OpenCodeGoOfflineRetryMs;
                break;
            case OpenCodeGoResult.Unrecognized:
                next = nowMs + OpenCodeGoUnrecognizedMs;
                break;
            case OpenCodeGoResult.Limited:
                next = answeredMs + (long)Math.Clamp((retryAfter ?? TimeSpan.FromMinutes(5)).TotalMilliseconds, 0, 3_600_000);
                _openCodeGo = KeepOpenCodeGo($"OpenCode Go is limiting quota checks; trying again at {DateTimeOffset.FromUnixTimeMilliseconds(next).ToLocalTime():HH:mm}");
                break;
            default:
                if (result != OpenCodeGoResult.Offline) _openCodeGoOffline = 0;
                next = nowMs + OpenCodeGoBackoffMs(++_openCodeGoFailures);
                break;
        }
        _openCodeGoNextAt = next;
    }

    private async Task<(OpenCodeGoResult Result, TimeSpan? RetryAfter)> FetchOpenCodeGo(string key, long nowMs, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, OpenCodeGoQuota.UsageUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.ParseAdd("application/json");
            using var res = await Http.SendAsync(req, ct);
            _openCodeGoOffline = 0;
            if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                return (OpenCodeGoResult.Limited, RetryAfter(res.Headers.RetryAfter) ?? TimeSpan.FromMinutes(5));
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                _openCodeGo = KeepOpenCodeGo(OpenCodeGoRefusedMessage);
                return (OpenCodeGoResult.Refused, null);
            }
            if (!res.IsSuccessStatusCode)
            {
                log.LogDebug("opencode go quota: HTTP {Status}", (int)res.StatusCode);
                _openCodeGo = KeepOpenCodeGo($"Could not fetch quota (HTTP {(int)res.StatusCode})");
                return (OpenCodeGoResult.Failed, null);
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            var limits = OpenCodeGoQuota.ParseUsage(body);
            if (limits is null)
            {
                log.LogDebug("opencode go quota: unrecognized reply ({Length} bytes)", body.Length);
                _openCodeGo = KeepOpenCodeGo("OpenCode Go sent a quota reply this version doesn't recognize");
                return (OpenCodeGoResult.Unrecognized, null);
            }
            _openCodeGo = new QuotaProvider(OpenCodeGoId, "OpenCode Go", "Go", limits, null, nowMs, null);
            return (OpenCodeGoResult.Ok, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            log.LogDebug("opencode go quota: {Msg}", ex.Message);
            if (++_openCodeGoOffline > OpenCodeGoOfflineRetries || _openCodeGo is not { Limits.Count: > 0 })
                _openCodeGo = KeepOpenCodeGo("Could not reach OpenCode: " + ex.Message);
            return (OpenCodeGoResult.Offline, null);
        }
        catch (Exception ex)
        {
            log.LogDebug("opencode go quota: {Msg}", ex.Message);
            _openCodeGo = KeepOpenCodeGo("Could not fetch quota: " + ex.Message);
            return (OpenCodeGoResult.Failed, null);
        }
    }

    private static long OpenCodeGoBackoffMs(int failures) =>
        Math.Min(1_800_000L, 120_000L << Math.Clamp(failures - 1, 0, 4));

    private QuotaProvider KeepOpenCodeGo(string error) =>
        _openCodeGo is { Limits.Count: > 0 } prev ? prev with { Plan = "Go", Error = error }
            : new QuotaProvider(OpenCodeGoId, "OpenCode Go", "Go", [], null, null, error);
}
