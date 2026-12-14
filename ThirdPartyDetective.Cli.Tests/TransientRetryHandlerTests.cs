using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ThirdPartyDetective.Cli.Services;
using ThirdPartyDetective.Cli.Services.Registry;
using ThirdPartyDetective.Cli.Tests.Infrastructure;

namespace ThirdPartyDetective.Cli.Tests;

public class TransientRetryHandlerTests
{
    private const string Url = "https://api.nuget.org/v3/registration5-gz-semver2/pkg/1.0.0.json";

    // Answers each request with the next step; a step can throw or hang until cancelled.
    private sealed class ScriptedHandler(params Func<CancellationToken, Task<HttpResponseMessage>>[] steps) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var step = steps[Math.Min(Interlocked.Increment(ref _calls), steps.Length) - 1];
            return step(cancellationToken);
        }
    }

    private static Func<CancellationToken, Task<HttpResponseMessage>> Status(HttpStatusCode status, Action<HttpResponseMessage>? configure = null) =>
        _ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            configure?.Invoke(response);
            return Task.FromResult(response);
        };

    private static Func<CancellationToken, Task<HttpResponseMessage>> Json(string body) =>
        _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    private static Func<CancellationToken, Task<HttpResponseMessage>> ConnectionDrop() =>
        _ => Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection reset by peer"));

    private static Func<CancellationToken, Task<HttpResponseMessage>> NoAnswer() =>
        async cancellationToken =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        };

    private sealed record Run(ScriptedHandler Inner, HttpClient Client, List<TimeSpan> Waits, CapturingLoggerProvider Logs);

    // The waits are recorded instead of slept, so backoff is checked without delaying the suite.
    private static Run Through(params Func<CancellationToken, Task<HttpResponseMessage>>[] steps) => Through(TransientRetryHandler.AttemptTimeout, steps);

    private static Run Through(TimeSpan attemptTimeout, params Func<CancellationToken, Task<HttpResponseMessage>>[] steps)
    {
        var waits = new List<TimeSpan>();
        var logs = new CapturingLoggerProvider();
        var inner = new ScriptedHandler(steps);
        var handler = new TransientRetryHandler(
            new Logger<TransientRetryHandler>(new LoggerFactory([logs])),
            (delay, _) => { waits.Add(delay); return Task.CompletedTask; },
            attemptTimeout)
        {
            InnerHandler = inner
        };
        return new Run(inner, new HttpClient(handler), waits, logs);
    }

    [Fact]
    public async Task Retries_a_503_and_returns_the_answer_that_follows()
    {
        var run = Through(Status(HttpStatusCode.ServiceUnavailable), Status(HttpStatusCode.OK));

        using var response = await run.Client.GetAsync(Url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, run.Inner.Calls);
        Assert.Equal([TimeSpan.FromSeconds(1)], run.Waits);
        Assert.Equal([$"Information: Retrying GET {Url} in 1 s (attempt 2 of 3): HTTP 503"], run.Logs.Lines);
    }

    [Fact]
    public async Task Backs_off_and_returns_the_last_answer_when_every_attempt_is_transient()
    {
        var run = Through(Status(HttpStatusCode.BadGateway));

        using var response = await run.Client.GetAsync(Url);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(TransientRetryHandler.MaxAttempts, run.Inner.Calls);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], run.Waits);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(120, 10)]
    public async Task Waits_as_long_as_Retry_After_asks_up_to_ten_seconds(int retryAfterSeconds, int expectedWaitSeconds)
    {
        var run = Through(
            Status(HttpStatusCode.TooManyRequests, r => r.Headers.RetryAfter = new(TimeSpan.FromSeconds(retryAfterSeconds))),
            Status(HttpStatusCode.OK));

        using var response = await run.Client.GetAsync(Url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([TimeSpan.FromSeconds(expectedWaitSeconds)], run.Waits);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Does_not_retry_an_answer_that_will_not_change(HttpStatusCode status)
    {
        var run = Through(Status(status), Status(HttpStatusCode.OK));

        using var response = await run.Client.GetAsync(Url);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(1, run.Inner.Calls);
        Assert.Empty(run.Waits);
    }

    [Fact]
    public async Task Does_not_retry_a_request_that_is_not_a_read()
    {
        var run = Through(Status(HttpStatusCode.ServiceUnavailable), Status(HttpStatusCode.OK));

        using var response = await run.Client.PostAsync(Url, new StringContent("{}"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, run.Inner.Calls);
    }

    [Fact]
    public async Task Retries_a_dropped_connection_and_rethrows_when_every_attempt_drops()
    {
        var recovered = Through(ConnectionDrop(), Status(HttpStatusCode.OK));
        using (var response = await recovered.Client.GetAsync(Url))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var failed = Through(ConnectionDrop());
        await Assert.ThrowsAsync<HttpRequestException>(() => failed.Client.GetAsync(Url));
        Assert.Equal(TransientRetryHandler.MaxAttempts, failed.Inner.Calls);
    }

    [Fact]
    public async Task Retries_an_attempt_that_gets_no_answer_in_time()
    {
        var recovered = Through(TimeSpan.FromMilliseconds(1), NoAnswer(), Status(HttpStatusCode.OK));
        using (var response = await recovered.Client.GetAsync(Url))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var failed = Through(TimeSpan.FromMilliseconds(1), NoAnswer());
        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => failed.Client.GetAsync(Url));
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Equal(TransientRetryHandler.MaxAttempts, failed.Inner.Calls);
    }

    [Fact]
    public async Task Stops_at_once_when_the_caller_cancels()
    {
        var run = Through(NoAnswer(), Status(HttpStatusCode.OK));
        using var cancellation = new CancellationTokenSource();

        var request = run.Client.GetAsync(Url, cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Equal(1, run.Inner.Calls);
        Assert.Empty(run.Waits);
    }

    [Fact]
    public void The_client_timeout_leaves_room_for_every_attempt_and_wait()
    {
        var worstCase = TransientRetryHandler.AttemptTimeout * TransientRetryHandler.MaxAttempts
                        + TransientRetryHandler.Delay(1, TimeSpan.MaxValue) * (TransientRetryHandler.MaxAttempts - 1);

        Assert.True(TransientRetryHandler.MaxTotalTime >= worstCase);
    }

    [Fact]
    public async Task A_NuGet_lookup_resolves_the_license_when_the_registry_is_busy_at_first()
    {
        var run = Through(
            Status(HttpStatusCode.ServiceUnavailable),
            Json("""{ "catalogEntry": { "licenseExpression": "MIT", "authors": "Jane Doe" } }"""));
        var licenseList = new BundledSpdxLicenseList();
        var detector = new LicenseTextDetector(new HttpClient(FakeHttpHandler.Empty()), new LicenseMatcher(licenseList), NullLogger<LicenseTextDetector>.Instance);
        var lookup = new NuGetLicenseLookup(run.Client, detector, NullLogger<NuGetLicenseLookup>.Instance);

        var result = await lookup.LookupLicenseAsync("Pkg", "1.0.0");

        Assert.Equal("MIT", result?.Expression);
        Assert.Equal(2, run.Inner.Calls);
    }
}
