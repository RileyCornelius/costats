using System.Net;
using System.Text;
using costats.Core.Pulse;
using costats.Infrastructure.Providers;
using costats.Infrastructure.Providers.Antigravity;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace costats.Tests.Providers;

public sealed class AntigravityUsageFetcherTests
{
    private const string SummaryJson = """
        {"response":{"groups":[
          {"displayName":"Gemini Models","buckets":[
            {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.6,"resetTime":"2099-12-06T00:00:00Z"},
            {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.3,"resetTime":"2099-11-30T01:00:00Z"}]},
          {"displayName":"Claude and GPT models","buckets":[
            {"bucketId":"3p-weekly","window":"weekly","remainingFraction":0.9,"resetTime":"2099-12-06T00:00:00Z"},
            {"bucketId":"3p-5h","window":"5h","remainingFraction":1}]}]}}
        """;

    private const string UserStatusJson = """
        {"userStatus":{"email":"person@example.com","userTier":{"name":"Google AI Pro"}}}
        """;

    [Fact]
    public async Task FetchAsync_ReadsSummaryAndIdentity_SendingConnectHeaders()
    {
        var handler = new RoutingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("RetrieveUserQuotaSummary")
            ? Json(SummaryJson)
            : Json(UserStatusJson));
        using var fetcher = CreateFetcher(handler, new AntigravityEndpoint(new Uri("https://127.0.0.1:5001/"), "tok", "hub"));

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.Success, result.Status);
        Assert.NotNull(result.Payload);
        Assert.Equal(4, result.Payload.Buckets.Count);
        Assert.Equal("person@example.com", result.Payload.Email);
        Assert.Equal("Pro", result.Payload.Plan);

        var first = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, first.Method);
        Assert.Equal("/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary", first.Path);
        Assert.Equal("tok", first.CsrfToken);
        Assert.Equal("1", first.ConnectVersion);
    }

    [Fact]
    public async Task FetchAsync_SkipsUnreachableEndpoints()
    {
        var handler = new RoutingHandler(request => request.RequestUri!.Port == 5001
            ? throw new HttpRequestException("connection refused")
            : request.RequestUri.AbsolutePath.EndsWith("RetrieveUserQuotaSummary") ? Json(SummaryJson) : Json(UserStatusJson));
        using var fetcher = CreateFetcher(
            handler,
            new AntigravityEndpoint(new Uri("https://127.0.0.1:5001/"), "tok", "hub"),
            new AntigravityEndpoint(new Uri("http://127.0.0.1:5000/"), "tok", "hub"));

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.Success, result.Status);
    }

    [Fact]
    public async Task FetchAsync_FallsBackToModelRows_WhenSummaryUnimplemented()
    {
        const string statusWithModels = """
            {"userStatus":{"email":"person@example.com","cascadeModelConfigData":{"clientModelConfigs":[
              {"label":"Gemini 4 Neon (High)","modelId":"gemini-4-neon-high","quotaInfo":{"remainingFraction":0.5,"resetTime":"2099-11-30T01:00:00Z"}}]}}}
            """;
        var handler = new RoutingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("RetrieveUserQuotaSummary")
            ? new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent("""{"code":"unimplemented"}""") }
            : Json(statusWithModels));
        using var fetcher = CreateFetcher(handler, new AntigravityEndpoint(new Uri("https://127.0.0.1:5001/"), "tok", "process"));

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.Success, result.Status);
        var bucket = Assert.Single(result.Payload!.Buckets);
        Assert.Equal(AntigravityPool.Gemini, bucket.Pool);
        Assert.Equal(0.5, bucket.RemainingFraction);
    }

    [Fact]
    public async Task FetchAsync_ReportsUnauthorized_WhenServerRejectsToken()
    {
        var handler = new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var fetcher = CreateFetcher(handler, new AntigravityEndpoint(new Uri("https://127.0.0.1:5001/"), "stale", "hub"));

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.Unauthorized, result.Status);
    }

    [Fact]
    public async Task FetchAsync_SkipsEndpointsWithoutToken_AndReportsNoToken()
    {
        // agy hosts its server in-process with a token it never publishes.
        var handler = new RoutingHandler(_ => throw new InvalidOperationException("no request expected"));
        using var fetcher = CreateFetcher(
            handler,
            new AntigravityEndpoint(new Uri("https://127.0.0.1:5001/"), null, "process 1"),
            new AntigravityEndpoint(new Uri("http://127.0.0.1:5001/"), null, "process 1"));

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.NoToken, result.Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task FetchAsync_ReportsFailed_WhenServerAnswersWithoutQuota()
    {
        var handler = new RoutingHandler(_ => Json("{}"));
        using var fetcher = CreateFetcher(handler, new AntigravityEndpoint(new Uri("https://127.0.0.1:5001/"), "tok", "hub"));

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.Failed, result.Status);
    }

    [Fact]
    public async Task FetchAsync_ReportsNotRunning_WhenNoEndpoints()
    {
        using var fetcher = CreateFetcher(new RoutingHandler(_ => throw new InvalidOperationException("no request expected")));

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.NotRunning, result.Status);
    }

    [Fact]
    public void BuildReading_MapsGeminiFiveHourToSessionAndGeminiWeeklyToWeek()
    {
        var now = DateTimeOffset.Parse("2099-11-29T22:00:00Z");
        var payload = AntigravityUsageFetcher.BuildPayload(SummaryJson, UserStatusJson, now)!;

        var reading = AntigravityUsageSource.BuildReading(payload, now, live: true);

        Assert.NotNull(reading.Usage);
        Assert.Equal("antigravity", reading.Usage.ProviderId);

        // Gemini 5h: 30% left.
        Assert.Equal(70, reading.Usage.SessionUsed);
        Assert.Equal(100, reading.Usage.SessionLimit);
        Assert.Equal(TimeSpan.FromHours(5), reading.Usage.SessionWindow!.Duration);
        Assert.Equal(DateTimeOffset.Parse("2099-11-30T01:00:00Z"), reading.Usage.SessionWindow.ResetsAt);

        // Gemini weekly: 60% left. The Claude + GPT pool is not shown.
        Assert.Equal(40, reading.Usage.WeekUsed);
        Assert.Equal(100, reading.Usage.WeekLimit);
        Assert.Equal(TimeSpan.FromDays(7), reading.Usage.WeekWindow!.Duration);
        Assert.Equal(DateTimeOffset.Parse("2099-12-06T00:00:00Z"), reading.Usage.WeekWindow.ResetsAt);

        Assert.Equal("Pro", reading.Identity!.Plan);
        Assert.Equal("person@example.com", reading.Identity.Email);
        Assert.Equal(ReadingConfidence.High, reading.Confidence);
        Assert.Null(reading.Usage.Consumption);
    }

    [Fact]
    public void BuildReading_FlagsOnlyStaleOrMissingQuotaAsUnavailable()
    {
        var now = DateTimeOffset.Parse("2099-11-29T22:00:00Z");
        var payload = AntigravityUsageFetcher.BuildPayload(SummaryJson, UserStatusJson, now)!;
        var noQuota = payload with { Buckets = [] };

        Assert.Equal(ReadingAlert.None, AntigravityUsageSource.BuildReading(payload, now, live: true).Alert);
        Assert.Equal(ReadingAlert.QuotaUnavailable, AntigravityUsageSource.BuildReading(payload, now, live: false).Alert);
        Assert.Equal(ReadingAlert.QuotaUnavailable, AntigravityUsageSource.BuildReading(noQuota, now, live: true).Alert);
    }

    [Fact]
    public void BuildReading_CachedReadingTreatsPassedResetsAsRefilled()
    {
        var fetchedAt = DateTimeOffset.Parse("2099-11-30T00:00:00Z");
        var payload = AntigravityUsageFetcher.BuildPayload(SummaryJson, UserStatusJson, fetchedAt)!;
        var later = DateTimeOffset.Parse("2099-11-30T06:00:00Z"); // After the Gemini 5h reset.

        var reading = AntigravityUsageSource.BuildReading(payload, later, live: false);

        // The 5h bucket has refilled; weekly (60% left) is unchanged.
        Assert.Equal(0, reading.Usage!.SessionUsed);
        Assert.Equal(TimeSpan.FromHours(5), reading.Usage.SessionWindow!.Duration);
        Assert.Null(reading.Usage.SessionWindow.ResetsAt);
        Assert.Equal(40, reading.Usage.WeekUsed);
        Assert.Equal(ReadingConfidence.Low, reading.Confidence);
        Assert.StartsWith("Antigravity unavailable", reading.StatusSummary);
    }

    internal const string AgyUsageJson = """
        {"conversation_id":"","status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[
            {"id":"gemini-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":0.0173,"reset_time":"2099-12-06T03:24:02Z"},
            {"id":"gemini-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":1,"reset_time":"2099-12-01T10:55:58Z"}]},
          {"name":"Claude and GPT models","buckets":[
            {"id":"3p-weekly","window":"weekly","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"},
            {"id":"3p-5h","window":"5h","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"}]}]}}}
        """;

    [Fact]
    public async Task FetchAsync_FallsBackToAgyUsage_WhenNoAppServer()
    {
        var runner = new FakeRunner(AgyUsageJson);
        using var fetcher = CreateFetcher(runner, new ManualTime(DateTimeOffset.Parse("2099-12-01T08:00:00Z")));

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.Success, result.Status);
        Assert.Equal(1, runner.Runs);
        var reading = AntigravityUsageSource.BuildReading(result.Payload!, DateTimeOffset.Parse("2099-12-01T08:00:00Z"), live: true);
        Assert.Equal(0, reading.Usage!.SessionUsed);
        Assert.Equal(98, reading.Usage.WeekUsed);
    }

    [Theory]
    [InlineData("Google AI Plus", "Plus")]
    [InlineData("Google AI Pro", "Pro")]
    [InlineData("Google AI Ultra", "Ultra")]
    public async Task FetchAsync_UsesTheSignedInCliPlanOnTheFirstRead(string tier, string expected)
    {
        var now = DateTimeOffset.Parse("2099-12-01T08:00:00Z");
        var runner = new FakeRunner(AgyUsageJson, "cli@example.com", tier);
        using var fetcher = CreateFetcher(runner, new ManualTime(now));

        var result = await fetcher.FetchAsync(CancellationToken.None);
        var reading = AntigravityUsageSource.BuildReading(result.Payload!, now, live: true);

        Assert.Equal("cli@example.com", reading.Identity!.Email);
        Assert.Equal(expected, reading.Identity.Plan);
        Assert.Equal(98, reading.Usage!.WeekUsed);
    }

    [Fact]
    public async Task FetchAsync_KeepsDetectedPlanUntilTheAccountChanges()
    {
        var runner = new FakeRunner(AgyUsageJson);
        var time = new ManualTime(DateTimeOffset.Parse("2099-12-01T08:00:00Z"));
        var statusJson = UserStatusJson;
        var serverAvailable = false;
        var handler = new RoutingHandler(request =>
        {
            if (!serverAvailable)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            return request.RequestUri!.AbsolutePath.EndsWith("RetrieveUserQuotaSummary") ? Json(SummaryJson) : Json(statusJson);
        });
        using var fetcher = new AntigravityUsageFetcher(
            new FixedEndpoints([new AntigravityEndpoint(new Uri("https://127.0.0.1:5001/"), "tok", "hub")]),
            NullLogger<AntigravityUsageFetcher>.Instance, runner, handler, time);

        Assert.Null((await fetcher.FetchAsync(CancellationToken.None)).Payload!.Plan);

        serverAvailable = true;
        Assert.Equal("Pro", (await fetcher.FetchAsync(CancellationToken.None)).Payload!.Plan);
        statusJson = """{"userStatus":{"email":"person@example.com"}}""";
        Assert.Equal("Pro", (await fetcher.FetchAsync(CancellationToken.None)).Payload!.Plan);

        serverAvailable = false;
        Assert.Equal("Pro", (await fetcher.FetchAsync(CancellationToken.None)).Payload!.Plan);
        Assert.Equal(1, runner.Runs);

        serverAvailable = true;
        statusJson = """{"userStatus":{"email":"other@example.com"}}""";
        Assert.Null((await fetcher.FetchAsync(CancellationToken.None)).Payload!.Plan);
    }

    [Fact]
    public async Task FetchAsync_ThrottlesAgyRuns()
    {
        var runner = new FakeRunner(AgyUsageJson);
        var time = new ManualTime(DateTimeOffset.Parse("2099-12-01T08:00:00Z"));
        using var fetcher = CreateFetcher(runner, time);

        await fetcher.FetchAsync(CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(1);
        var cached = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(1, runner.Runs);
        Assert.Equal(AntigravityFetchStatus.Success, cached.Status);

        time.Now += AntigravityUsageFetcher.CliMinInterval;
        await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(2, runner.Runs);
    }

    [Fact]
    public async Task FetchAsync_ReportsAppStatus_WhenAgyUnavailable()
    {
        var runner = new FakeRunner(null);
        using var fetcher = CreateFetcher(runner, new ManualTime(DateTimeOffset.Parse("2099-12-01T08:00:00Z")));

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.NotRunning, result.Status);
        Assert.Equal(1, runner.Runs);
    }

    [Fact]
    public async Task FetchAsync_DoesNotRunAgy_WhenAppServerAnswers()
    {
        var runner = new FakeRunner(AgyUsageJson);
        var handler = new RoutingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("RetrieveUserQuotaSummary")
            ? Json(SummaryJson)
            : Json(UserStatusJson));
        using var fetcher = new AntigravityUsageFetcher(
            new FixedEndpoints([new AntigravityEndpoint(new Uri("https://127.0.0.1:5001/"), "tok", "hub")]),
            NullLogger<AntigravityUsageFetcher>.Instance,
            runner,
            handler);

        var result = await fetcher.FetchAsync(CancellationToken.None);

        Assert.Equal(AntigravityFetchStatus.Success, result.Status);
        Assert.Equal(0, runner.Runs);
    }

    private static AntigravityUsageFetcher CreateFetcher(IAgyUsageRunner runner, TimeProvider time) =>
        new(
            new FixedEndpoints([]),
            NullLogger<AntigravityUsageFetcher>.Instance,
            runner,
            new RoutingHandler(_ => throw new InvalidOperationException("no request expected")),
            time);

    private sealed class FakeRunner(string? output, string? email = null, string? plan = null) : IAgyUsageRunner
    {
        public int Runs { get; private set; }

        public Task<AgyUsageResult?> RunAsync(CancellationToken cancellationToken)
        {
            Runs++;
            return Task.FromResult(output is null ? null : new AgyUsageResult(output, email, plan));
        }
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static AntigravityUsageFetcher CreateFetcher(HttpMessageHandler handler, params AntigravityEndpoint[] endpoints) =>
        new(new FixedEndpoints(endpoints), NullLogger<AntigravityUsageFetcher>.Instance, httpMessageHandler: handler);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FixedEndpoints(IReadOnlyList<AntigravityEndpoint> endpoints) : IAntigravityEndpointSource
    {
        public IEnumerable<AntigravityEndpoint> Locate() => endpoints;
    }

    private sealed record CapturedRequest(HttpMethod Method, string Path, string? CsrfToken, string? ConnectVersion);

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!.AbsolutePath,
                request.Headers.TryGetValues("X-Codeium-Csrf-Token", out var tokens) ? tokens.Single() : null,
                request.Headers.TryGetValues("Connect-Protocol-Version", out var versions) ? versions.Single() : null));

            return Task.FromResult(route(request));
        }
    }
}
