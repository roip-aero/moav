using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Moav.Contracts.Errors;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Internal;

/// <summary>
/// REST transport: absolute URIs under the configured base address, the application ID header, Moav JSON, problem mapping and
/// the single retry owner for safe calls.
/// </summary>
internal sealed partial class RestTransport
{
    /// <summary>Header carrying <see cref="CommunicationClientOptions.ApplicationId"/>.</summary>
    public const string ApplicationIdHeader = "X-Moav-Application-Id";

    private readonly HttpClient http;
    private readonly CommunicationClientOptions options;
    private readonly Uri apiRoot;
    private readonly ILogger logger;

    public RestTransport(HttpClient http, CommunicationClientOptions options, ILogger logger)
    {
        this.http = http;
        this.options = options;
        this.logger = logger;
        apiRoot = new Uri(EnsureTrailingSlash(options.BaseAddress!), "api/v1/");
    }

    public static Uri EnsureTrailingSlash(Uri baseAddress) =>
        baseAddress.AbsoluteUri.EndsWith('/') ? baseAddress : new Uri(baseAddress.AbsoluteUri + "/");

    /// <summary>A sent request's outcome: the parsed body, or "not modified" for a conditional GET.</summary>
    public readonly record struct Response<T>(T? Value, bool NotModified, EntityTagHeaderValue? ETag);

    /// <summary>
    /// One GET attempt without retries, for callers that own the retry schedule (connect and reconnect verification). Failures
    /// carry <see cref="MoavApiException.RetryAfter"/>; the per-attempt budget is <see cref="CommunicationClientOptions.RequestTimeout"/>.
    /// </summary>
    public async Task<T> GetOnceAsync<T>(string relative, CancellationToken cancellationToken)
    {
        var response = await SendAsync<T>(HttpMethod.Get, relative, body: null, ifNoneMatch: null, cancellationToken, maxAttempts: 1).ConfigureAwait(false);
        return response.Value!;
    }

    public async Task<T> GetAsync<T>(string relative, CancellationToken cancellationToken)
    {
        var response = await SendAsync<T>(HttpMethod.Get, relative, body: null, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
        return response.Value!;
    }

    public async Task<TResult> PostIdempotentAsync<TBody, TResult>(string relative, TBody body, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, MoavJson.Options);
        var response = await SendAsync<TResult>(HttpMethod.Post, relative, bytes, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
        return response.Value!;
    }

    /// <summary>
    /// Sends a safe request with up to <see cref="CommunicationClientOptions.MaxRetryAttempts"/> attempts inside one
    /// <see cref="CommunicationClientOptions.RequestTimeout"/> budget. Caller cancellation surfaces as
    /// <see cref="OperationCanceledException"/>; the SDK's own timeout as <see cref="MoavConnectionException"/>.
    /// </summary>
    public async Task<Response<T>> SendAsync<T>(HttpMethod method, string relative, byte[]? body, EntityTagHeaderValue? ifNoneMatch, CancellationToken cancellationToken, int? maxAttempts = null, Stream? destination = null, Contracts.History.ExportFormat? format = null)
    {
        var attempts = maxAttempts ?? options.MaxRetryAttempts;
        cancellationToken.ThrowIfCancellationRequested();
        var uri = new Uri(apiRoot, relative);
        var time = options.TimeProvider;
        using var deadline = options.RequestTimeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(options.RequestTimeout, time);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var started = time.GetUtcNow();
        for (var attempt = 1; ; attempt++)
        {
            TimeSpan? retryAfter = null;
            Exception failure;
            try
            {
                using var request = new HttpRequestMessage(method, uri);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(destination == null ? "application/json" : "*/*"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/problem+json"));
                if (options.ApplicationId is { } applicationId)
                {
                    request.Headers.TryAddWithoutValidation(ApplicationIdHeader, applicationId);
                }

                if (ifNoneMatch is not null)
                {
                    request.Headers.IfNoneMatch.Add(ifNoneMatch);
                }

                if (body is not null)
                {
                    request.Content = new ByteArrayContent(body);
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                }

                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotModified && ifNoneMatch is not null)
                {
                    return new Response<T>(default, true, response.Headers.ETag);
                }

                if (response.IsSuccessStatusCode)
                {
                    if (destination != null)
                    {
                        // Once copying starts a retry could append a second file to a partial export.
                        attempts = attempt;
                        if (response.StatusCode != HttpStatusCode.OK)
                        {
                            throw new MoavConnectionException("Expected a complete export response.");
                        }
                        await ExportStream.CopyCheckedAsync(response.Content, destination, format!.Value, budget.Token).ConfigureAwait(false);
                        return new Response<T>(default, false, response.Headers.ETag);
                    }

                    var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
                    await using (stream.ConfigureAwait(false))
                    {
                        var value = await JsonSerializer.DeserializeAsync<T>(stream, MoavJson.Options, budget.Token).ConfigureAwait(false)
                            ?? throw new MoavConnectionException($"The gateway returned an empty body for {method} {uri.AbsolutePath}.");
                        return new Response<T>(value, false, response.Headers.ETag);
                    }
                }

                retryAfter = RetryAfter(response, time);
                failure = await ReadProblemAsync(response, retryAfter, budget.Token).ConfigureAwait(false);
                if (!IsTransient(response.StatusCode))
                {
                    throw failure;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
            {
                throw new MoavConnectionException($"{method} {uri.AbsolutePath} timed out after {options.RequestTimeout}.", ex);
            }
            catch (JsonException ex)
            {
                throw new MoavConnectionException($"The gateway returned an unreadable body for {method} {uri.AbsolutePath}.", ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                // Sending, or reading a body that arrives after the headers (ResponseHeadersRead), failed: transient.
                failure = new MoavConnectionException($"{method} {uri.AbsolutePath} failed: {ex.Message}", ex);
            }
            catch (OperationCanceledException ex)
            {
                // HttpClient.Timeout of an injected client elapsed: transient, like a transport failure.
                failure = new MoavConnectionException($"{method} {uri.AbsolutePath} timed out.", ex);
            }

            if (attempt >= attempts)
            {
                throw failure;
            }

            var delay = Backoff(attempt, retryAfter);
            if (options.RequestTimeout != Timeout.InfiniteTimeSpan && time.GetUtcNow() - started + delay >= options.RequestTimeout)
            {
                // Waiting would exceed the caller's budget: fail now with the real cause instead of a timeout.
                throw failure;
            }

            LogRetry(logger, method.Method, uri.AbsolutePath, attempt, delay.TotalMilliseconds, failure.Message);
            try
            {
                await ReconnectPolicy.DelayAsync(delay, time, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new MoavConnectionException($"{method} {uri.AbsolutePath} timed out after {options.RequestTimeout}.", ex);
            }
        }
    }

    /// <summary>Transient statuses: 408, 429, 502, 503 and 504. Every other 4xx and 5xx (including 500 and 501) is permanent.</summary>
    public static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    internal async Task<bool> ExportAsync(Contracts.History.ExportRequest export, Stream destination, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var body = JsonSerializer.SerializeToUtf8Bytes(export, MoavJson.Options);
        await SendAsync<bool>(HttpMethod.Post, "history/export", body, null, token, destination: destination, format: export.Format).ConfigureAwait(false);
        return true;
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response, TimeProvider time)
    {
        if (response.Headers.RetryAfter is not { } header)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta;
        }

        return header.Date is { } date ? date - time.GetUtcNow() : null;
    }

    private TimeSpan Backoff(int attempt, TimeSpan? retryAfter)
    {
        // Exponential with full jitter in [0.5, 1.0] of the step: 1x, 2x, 4x the base delay.
        var step = options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        var jittered = TimeSpan.FromMilliseconds(step * (0.5 + (Random.Shared.NextDouble() / 2)));
        return retryAfter is { } server && server > jittered ? server : jittered;
    }

    private static async Task<MoavApiException> ReadProblemAsync(HttpResponseMessage response, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        string? code = null, title = null, detail = null, traceId = null;
        JsonElement? errors = null;
        IReadOnlyList<StreamRejection>? rejections = null;
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    code = String(root, ProblemExtensions.Code);
                    title = String(root, "title");
                    detail = String(root, "detail");
                    traceId = String(root, ProblemExtensions.TraceId);
                    if (root.TryGetProperty(ProblemExtensions.Errors, out var errorElement))
                    {
                        errors = errorElement.Clone();
                        if (errorElement.ValueKind == JsonValueKind.Array)
                        {
                            rejections = TryReadRejections(errorElement);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Not a problem document: keep the status only.
            }
        }

        return new MoavApiException(response.StatusCode, code, title ?? response.ReasonPhrase, detail, traceId, errors, rejections) { RetryAfter = retryAfter };
    }

    private static List<StreamRejection>? TryReadRejections(JsonElement errors)
    {
        try
        {
            return errors.Deserialize<List<StreamRejection>>(MoavJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? String(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Builds <c>path?name=value&amp;...</c> skipping null values.</summary>
    public static string Query(string path, params (string Name, string? Value)[] parameters)
    {
        var builder = new StringBuilder(path);
        var separator = '?';
        foreach (var (name, value) in parameters)
        {
            if (value is null)
            {
                continue;
            }

            builder.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        return builder.ToString();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Retrying {Method} {Path} after attempt {Attempt} in {DelayMs} ms: {Reason}")]
    private static partial void LogRetry(ILogger logger, string method, string path, int attempt, double delayMs, string reason);
}
