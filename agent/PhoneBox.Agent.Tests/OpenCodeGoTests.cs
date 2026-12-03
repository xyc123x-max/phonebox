using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>OpenCode Zen "Go" usage from fixture JSON. These tests never read ~/.local/share/opencode or call the network.</summary>
public sealed class OpenCodeGoTests : IDisposable
{
    private const string Token = "oc_sk_fixture";
    private const string Usage = """
        {"usage":{
          "rolling":{"status":"ok","percent":0,"resetsAt":"2026-11-20T17:00:00.000Z"},
          "weekly":{"status":"ok","percent":30,"resetsAt":"2026-11-24T00:00:00.000Z"},
          "monthly":{"status":"ok","percent":63,"resetsAt":"2026-11-30T00:00:00.000Z"}}}
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-opencodego-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static long At(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUnixTimeMilliseconds();

    private static readonly long Now = At("2026-11-20T12:00:00Z");

    private static string AuthJson(string token) => "{\"opencode-go\":{\"type\":\"oauth\",\"key\":\"" + token + "\"}}";

    private void WriteAuth(string json) => File.WriteAllText(Path.Combine(_root, "auth.json"), json);

    private (QuotaMonitor Agent, Script Http) Agent()
    {
        var http = new Script();
        return (new QuotaMonitor(new ListLog()) { OpenCodeAuthPath = Path.Combine(_root, "auth.json"), HttpHandler = http }, http);
    }

    [Fact]
    public void The_auth_file_names_the_opencode_go_entry()
    {
        Assert.Equal(Token, OpenCodeGoQuota.ReadKey(AuthJson(Token)));
        Assert.Null(OpenCodeGoQuota.ReadKey("""{"claude":{"key":"other"}}"""));
        Assert.Null(OpenCodeGoQuota.ReadKey("""{"opencode-go":{"type":"oauth"}}"""));
        Assert.Null(OpenCodeGoQuota.ReadKey("not json"));
    }

    [Fact]
    public void The_usage_reply_maps_to_the_three_windows()
    {
        var limits = OpenCodeGoQuota.ParseUsage(Usage);
        Assert.NotNull(limits);
        Assert.Equal(["5-hour", "Weekly", "Monthly"], limits!.Select(l => l.Label));
        Assert.Equal([0d, 30d, 63d], limits.Select(l => l.Percent));
        Assert.Equal(18000L, limits[0].WindowSec);
        Assert.Equal(At("2026-11-20T17:00:00Z"), limits[0].ResetsAt);
        Assert.All(limits, l => Assert.Equal("normal", l.Severity));
    }

    [Fact]
    public void A_missing_window_is_left_out_instead_of_shown_as_zero()
    {
        var limits = OpenCodeGoQuota.ParseUsage("""{"usage":{"weekly":{"percent":30}}}""");
        Assert.NotNull(limits);
        Assert.Single(limits!);
        Assert.Equal("Weekly", limits![0].Label);
        Assert.Null(limits[0].ResetsAt);
    }

    [Fact]
    public void An_unrecognized_reply_is_not_read_as_zero_usage()
    {
        Assert.Null(OpenCodeGoQuota.ParseUsage("""{"error":{"message":"nope"}}"""));
        Assert.Null(OpenCodeGoQuota.ParseUsage("""{"usage":{}}"""));
        Assert.Null(OpenCodeGoQuota.ParseUsage("not json"));
    }

    [Fact]
    public async Task A_tick_sends_the_bearer_and_publishes_the_card()
    {
        WriteAuth(AuthJson(Token));
        var (agent, http) = Agent();
        await agent.OpenCodeGoTickAsync(Now, default);

        Assert.Equal("Bearer " + Token, http.Authorization);
        Assert.EndsWith("/zen/go/v1/usage", http.Url);
        var provider = agent.Snapshot(Now).Single(p => p.Id == "opencodego");
        Assert.Equal("OpenCode Go", provider.Name);
        Assert.Equal("Go", provider.Plan);
        Assert.Null(provider.Error);
        Assert.Equal(3, provider.Limits.Count);
        Assert.Equal(63d, provider.Limits[2].Percent);
    }

    [Fact]
    public async Task An_ungated_tick_does_not_ask_again_before_the_healthy_interval()
    {
        WriteAuth(AuthJson(Token));
        var (agent, http) = Agent();
        await agent.OpenCodeGoTickAsync(Now, default);
        await agent.OpenCodeGoTickAsync(Now + 1_000, default);
        Assert.Equal(1, http.Calls);
        await agent.OpenCodeGoTickAsync(Now + QuotaMonitor.OpenCodeGoHealthyMs, default);
        Assert.Equal(2, http.Calls);
    }

    [Fact]
    public async Task An_unsigned_in_cli_keeps_one_error_card_and_never_asks()
    {
        var (agent, http) = Agent();
        await agent.OpenCodeGoTickAsync(Now, default);
        var provider = agent.Snapshot(Now).Single(p => p.Id == "opencodego");
        Assert.Contains("Not signed in", provider.Error);
        Assert.Empty(provider.Limits);
        Assert.Equal(0, http.Calls);
    }

    [Fact]
    public async Task A_refused_bearer_keeps_the_last_reading()
    {
        WriteAuth(AuthJson(Token));
        var (agent, http) = Agent();
        await agent.OpenCodeGoTickAsync(Now, default);
        http.Status = HttpStatusCode.Unauthorized;
        await agent.OpenCodeGoTickAsync(Now + QuotaMonitor.OpenCodeGoHealthyMs, default);
        var provider = agent.Snapshot(Now + QuotaMonitor.OpenCodeGoHealthyMs).Single(p => p.Id == "opencodego");
        Assert.Contains("did not accept the sign-in", provider.Error);
        Assert.Equal(3, provider.Limits.Count);
    }

    private sealed class Script : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Calls { get; private set; }
        public string? Authorization { get; private set; }
        public string? Url { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Url = request.RequestUri?.ToString();
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent(Status == HttpStatusCode.OK ? Usage : "{}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class ListLog : ILogger<QuotaMonitor>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
