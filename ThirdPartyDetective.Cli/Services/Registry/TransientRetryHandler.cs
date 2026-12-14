using System.Net;
using Microsoft.Extensions.Logging;

namespace ThirdPartyDetective.Cli.Services.Registry;

// Registries answer a busy moment with 429 or 5xx, and connections drop. Without a
// retry, one such answer left a package's license "not determined", which fails a
// --fail-on-unresolved run that a second request would have passed. Only GET and
// HEAD are retried, and the caller's cancellation (its own deadlines) always wins.
internal sealed class TransientRetryHandler : DelegatingHandler
{
    public const int MaxAttempts = 3;
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(10);

    // An upper bound on the time a request spends in this handler. HttpClient.Timeout
    // covers every attempt, so a shorter client timeout would cut the retries off.
    public static readonly TimeSpan MaxTotalTime = (AttemptTimeout + MaxDelay) * MaxAttempts;

    private readonly ILogger<TransientRetryHandler> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private readonly TimeSpan _attemptTimeout;

    public TransientRetryHandler(ILogger<TransientRetryHandler> logger)
        : this(logger, Task.Delay, AttemptTimeout)
    {
    }

    internal TransientRetryHandler(ILogger<TransientRetryHandler> logger, Func<TimeSpan, CancellationToken, Task> wait, TimeSpan attemptTimeout)
    {
        _logger = logger;
        _wait = wait;
        _attemptTimeout = attemptTimeout;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            return await base.SendAsync(request, cancellationToken);

        for (var attempt = 1; ; attempt++)
        {
            var isLastAttempt = attempt == MaxAttempts;
            string reason;
            TimeSpan? retryAfter = null;

            using (var attemptDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                attemptDeadline.CancelAfter(_attemptTimeout);
                try
                {
                    var response = await base.SendAsync(request, attemptDeadline.Token);
                    if (isLastAttempt || !IsTransient(response.StatusCode))
                        return response;

                    reason = $"HTTP {(int)response.StatusCode}";
                    retryAfter = RetryAfter(response);
                    response.Dispose();
                }
                catch (HttpRequestException ex) when (!isLastAttempt)
                {
                    reason = ex.Message;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Same shape as HttpClient's own timeout, which the lookups already handle.
                    if (isLastAttempt)
                        throw new TaskCanceledException(
                            $"No response within {_attemptTimeout.TotalSeconds:0.#} s on any of {MaxAttempts} attempts.",
                            new TimeoutException());
                    reason = $"no response within {_attemptTimeout.TotalSeconds:0.#} s";
                }
            }

            var delay = Delay(attempt, retryAfter);
            _logger.LogInformation("Retrying {Method} {Url} in {Seconds:0.#} s (attempt {Next} of {Max}): {Reason}",
                request.Method, request.RequestUri, delay.TotalSeconds, attempt + 1, MaxAttempts, reason);
            await _wait(delay, cancellationToken);
        }
    }

    internal static bool IsTransient(HttpStatusCode status) => status is
        HttpStatusCode.RequestTimeout or
        HttpStatusCode.TooManyRequests or
        HttpStatusCode.InternalServerError or
        HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or
        HttpStatusCode.GatewayTimeout;

    // Exponential backoff (1 s, 2 s, ...), or the server's Retry-After when it asks
    // for longer, never more than MaxDelay.
    internal static TimeSpan Delay(int attempt, TimeSpan? retryAfter)
    {
        var backoff = BaseDelay * Math.Pow(2, attempt - 1);
        if (retryAfter > backoff) backoff = retryAfter.Value;
        return backoff > MaxDelay ? MaxDelay : backoff;
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta;
        if (header?.Date is { } date) return date - DateTimeOffset.UtcNow;
        return null;
    }
}
