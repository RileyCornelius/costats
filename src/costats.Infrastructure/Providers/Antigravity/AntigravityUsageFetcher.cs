using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;

namespace costats.Infrastructure.Providers.Antigravity;

public enum AntigravityFetchStatus
{
    Success = 0,

    /// <summary>No reachable language server: Antigravity is not running.</summary>
    NotRunning = 1,

    /// <summary>A server answered but rejected the request (missing or wrong CSRF token).</summary>
    Unauthorized = 2,

    Failed = 3,

    /// <summary>
    /// Only servers without a discoverable CSRF token are running. The <c>agy</c> CLI hosts its
    /// server in-process and never publishes its token, so its quota cannot be read.
    /// </summary>
    NoToken = 4
}

public sealed record AntigravityFetchResult(
    AntigravityFetchStatus Status,
    AntigravityQuotaPayload? Payload,
    string StatusSummary)
{
    public static AntigravityFetchResult Success(AntigravityQuotaPayload payload) =>
        new(AntigravityFetchStatus.Success, payload, "Success");

    public static AntigravityFetchResult NotRunning() =>
        new(AntigravityFetchStatus.NotRunning, null, "Antigravity not found — sign in to the agy CLI or open the Antigravity app");

    public static AntigravityFetchResult Unauthorized() =>
        new(AntigravityFetchStatus.Unauthorized, null, "Antigravity rejected the request — restart Antigravity");

    public static AntigravityFetchResult NoToken() =>
        new(AntigravityFetchStatus.NoToken, null, "Could not read quota through agy — open the Antigravity app");

    public static AntigravityFetchResult Failed(string summary) =>
        new(AntigravityFetchStatus.Failed, null, summary);
}

/// <summary>
/// Reads quota from the language server the Antigravity app runs on loopback, over
/// Connect-JSON. When no app server can be read, falls back to agy's <c>/usage</c> command, at
/// most once per <see cref="CliMinInterval"/>. costats reads no OAuth token on either path.
/// </summary>
public sealed class AntigravityUsageFetcher : IDisposable
{
    private const string ServicePath = "exa.language_server_pb.LanguageServerService/";
    private const string QuotaSummaryMethod = "RetrieveUserQuotaSummary";
    private const string UserStatusMethod = "GetUserStatus";
    private const string QuotaSummaryBody = """{"forceRefresh":true}""";
    private const string UserStatusBody =
        """{"metadata":{"ideName":"antigravity","extensionName":"antigravity","ideVersion":"unknown","locale":"en"}}""";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Each agy run boots a language server and writes a log file, so cap the rate.</summary>
    internal static readonly TimeSpan CliMinInterval = TimeSpan.FromMinutes(4);

    private readonly IAntigravityEndpointSource _locator;
    private readonly IAgyUsageRunner? _cliRunner;
    private readonly TimeProvider _timeProvider;
    private readonly object _cliGate = new();
    private DateTimeOffset? _lastCliRunAt;
    private AntigravityFetchResult? _lastCliResult;
    private (string? Email, string? Plan) _lastIdentity;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AntigravityUsageFetcher> _logger;

    public AntigravityUsageFetcher(
        IAntigravityEndpointSource locator,
        ILogger<AntigravityUsageFetcher> logger,
        IAgyUsageRunner? cliRunner = null,
        HttpMessageHandler? httpMessageHandler = null,
        TimeProvider? timeProvider = null)
    {
        _locator = locator;
        _logger = logger;
        _cliRunner = cliRunner;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _httpClient = new HttpClient(httpMessageHandler ?? CreateLoopbackHandler());
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async Task<AntigravityFetchResult> FetchAsync(CancellationToken cancellationToken)
    {
        var result = await FetchLocalAsync(cancellationToken).ConfigureAwait(false);
        if (result.Status != AntigravityFetchStatus.Success)
        {
            result = await FetchFromCliAsync(cancellationToken).ConfigureAwait(false) ?? result;
        }

        if (result.Payload is not { } payload)
        {
            return result;
        }

        lock (_cliGate)
        {
            var sameAccount = payload.Email is null || string.Equals(payload.Email, _lastIdentity.Email, StringComparison.OrdinalIgnoreCase);
            var email = payload.Email ?? _lastIdentity.Email;
            var plan = payload.Plan ?? (sameAccount ? _lastIdentity.Plan : null);
            _lastIdentity = (email, plan);
            return result with { Payload = payload with { Email = email, Plan = plan } };
        }
    }

    /// <summary>
    /// Runs agy's <c>/usage</c>. Between runs, returns the previous result. Null when agy is not
    /// installed or not signed in, so the caller reports the app server's status instead.
    /// </summary>
    private async Task<AntigravityFetchResult?> FetchFromCliAsync(CancellationToken cancellationToken)
    {
        if (_cliRunner is null)
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow();
        lock (_cliGate)
        {
            if (_lastCliRunAt is { } lastRun && now - lastRun < CliMinInterval)
            {
                return _lastCliResult;
            }

            _lastCliRunAt = now;
        }

        var usage = await _cliRunner.RunAsync(cancellationToken).ConfigureAwait(false);
        AntigravityFetchResult? result = null;
        if (usage is not null)
        {
            IReadOnlyList<AntigravityBucket>? buckets = null;
            try
            {
                buckets = AntigravityResponseParser.ParseQuotaSummary(usage.QuotaJson, now);
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger.LogDebug(ex, "agy /usage output was not JSON");
            }

            var plan = AntigravityResponseParser.NormalizePlan(usage.Plan);
            result = buckets is null
                ? AntigravityFetchResult.Failed("agy /usage returned no quota data")
                : AntigravityFetchResult.Success(new AntigravityQuotaPayload(buckets, usage.Email, plan, now));
        }

        lock (_cliGate)
        {
            _lastCliResult = result;
        }

        return result;
    }

    private async Task<AntigravityFetchResult> FetchLocalAsync(CancellationToken cancellationToken)
    {
        var sawUnauthorized = false;
        var sawServer = false;
        var sawTokenless = false;
        foreach (var endpoint in _locator.Locate())
        {
            // Every method needs the CSRF token, so a request without one can only fail. Skipping
            // it also keeps the HTTP-on-HTTPS probe from printing TLS errors into agy's terminal.
            if (string.IsNullOrEmpty(endpoint.CsrfToken))
            {
                sawTokenless = true;
                continue;
            }

            var summary = await PostAsync(endpoint, QuotaSummaryMethod, QuotaSummaryBody, cancellationToken).ConfigureAwait(false);
            if (summary.Kind == ResponseKind.Unreachable)
            {
                continue;
            }

            if (summary.Kind == ResponseKind.Unauthorized)
            {
                sawUnauthorized = true;
                continue;
            }

            // The server answered, so this is the right endpoint even if it lacks the summary
            // method (IDE builds return 404/501); identity and model rows come from GetUserStatus.
            var status = await PostAsync(endpoint, UserStatusMethod, UserStatusBody, cancellationToken).ConfigureAwait(false);
            if (status.Kind == ResponseKind.Unauthorized && summary.Kind != ResponseKind.Ok)
            {
                sawUnauthorized = true;
                continue;
            }

            sawServer = true;
            var now = DateTimeOffset.UtcNow;
            var payload = BuildPayload(summary.Body, status.Body, now);

            if (payload is not null)
            {
                _logger.LogDebug("Antigravity quota read from {Endpoint} ({Origin})", endpoint.BaseUri, endpoint.Origin);
                return AntigravityFetchResult.Success(payload);
            }
        }

        if (sawServer)
        {
            return AntigravityFetchResult.Failed("Antigravity returned no quota data");
        }

        if (sawUnauthorized)
        {
            return AntigravityFetchResult.Unauthorized();
        }

        return sawTokenless ? AntigravityFetchResult.NoToken() : AntigravityFetchResult.NotRunning();
    }

    /// <summary>
    /// Combines both responses. The quota summary is the source of truth; per-model rows are
    /// used only when there is no summary, because they do not match the pool buckets.
    /// </summary>
    internal static AntigravityQuotaPayload? BuildPayload(string? summaryJson, string? userStatusJson, DateTimeOffset now)
    {
        var buckets = TryParse(summaryJson, json => AntigravityResponseParser.ParseQuotaSummary(json, now));
        var userStatus = TryParse(userStatusJson, json => AntigravityResponseParser.ParseUserStatus(json, now));

        if (buckets is null && userStatus?.ModelBuckets is { Count: > 0 } modelBuckets)
        {
            buckets = modelBuckets;
        }

        if (buckets is null)
        {
            return null;
        }

        return new AntigravityQuotaPayload(buckets, userStatus?.Email, userStatus?.Plan, now);
    }

    private static T? TryParse<T>(string? json, Func<string, T?> parse) where T : class
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private enum ResponseKind
    {
        Ok,
        Unreachable,
        Unauthorized,
        NotSupported
    }

    private sealed record PostResult(ResponseKind Kind, string? Body);

    private async Task<PostResult> PostAsync(AntigravityEndpoint endpoint, string method, string body, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.BaseUri, ServicePath + method));
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            request.Headers.Add("Connect-Protocol-Version", "1");
            request.Headers.Add("X-Codeium-Csrf-Token", endpoint.CsrfToken);

            using var response = await _httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new PostResult(ResponseKind.Unauthorized, null);
            }

            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                return new PostResult(ResponseKind.Ok, content);
            }

            // 404 / 501 "unimplemented" means the server is there but lacks this method. A 400
            // usually means the wrong scheme on this port ("HTTP request to an HTTPS server").
            return response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented
                ? new PostResult(ResponseKind.NotSupported, null)
                : new PostResult(ResponseKind.Unreachable, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            _logger.LogTrace(ex, "Antigravity {Method} unreachable at {Endpoint}", method, endpoint.BaseUri);
            return new PostResult(ResponseKind.Unreachable, null);
        }
    }

    /// <summary>
    /// The language server serves HTTPS with a self-signed certificate. Accept it for loopback
    /// addresses only; everything else gets normal validation.
    /// </summary>
    private static HttpMessageHandler CreateLoopbackHandler() => new HttpClientHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (request, _, _, errors) =>
            errors == System.Net.Security.SslPolicyErrors.None
            || (request.RequestUri is { } uri && uri.IsLoopback)
    };

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}
