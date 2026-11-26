using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed record ApiCallResult(bool Succeeded, int StatusCode, string Body, int Attempts, string Error);

/// <summary>
/// Sends user-configured API requests (alerts, uploads, API steps) through the run's own browser route: the loopback
/// gateway, which is the verified VPN tunnel in protected runs and never falls back to the normal connection. Redirects
/// are not followed (credentials never move to another host); TLS certificates are always verified. Secrets come only
/// from <see cref="ApiCredentialStore"/> and are never logged; error texts never include response bodies.
/// </summary>
public sealed class ApiCaller : IDisposable
{
    public const int MaximumResponseBytes = 1024 * 1024;
    private readonly HttpClient _client;
    private readonly ApiCredentialStore _credentials;
    /// <summary>Waits between attempts; tests replace it.</summary>
    public Func<int, CancellationToken, Task> Backoff { get; set; } = (attempt, ct) => Task.Delay(TimeSpan.FromMilliseconds(Math.Min(8000, 500 * Math.Pow(2, attempt - 1))), ct);

    /// <param name="loopbackProxy">The run's gateway (http://127.0.0.1:port). Required: AutoWeaver never sends these directly.</param>
    public ApiCaller(Uri loopbackProxy, ApiCredentialStore? credentials = null, HttpMessageHandler? handlerForTests = null)
    {
        _credentials = credentials ?? new ApiCredentialStore();
        _client = new HttpClient(handlerForTests ?? ApiValueProvider.CreateProxyHandler(loopbackProxy), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// A JSON (or empty) request. <paramref name="body"/> is already rendered. <paramref name="uncertainRetry"/>: whether
    /// an attempt whose outcome is unknown (timeout, dropped connection, 5xx) may be repeated. Alerts and uploads send a
    /// stable Idempotency-Key and are deduplicated by design (true); API Request steps decide from the method (below).
    /// </summary>
    public Task<ApiCallResult> SendAsync(ApiTarget target, WorkflowVariables variables, string? body, string? idempotencyKey, CancellationToken ct, bool uncertainRetry = true) =>
        SendCoreAsync(target, variables, () => body is { Length: > 0 } ? new StringContent(body, Encoding.UTF8, "application/json") : null, idempotencyKey, ct, uncertainRetry);

    /// <summary>Repeating these methods cannot create a second effect (HTTP's idempotent methods).</summary>
    public static bool IsIdempotent(string method) => method.ToUpperInvariant() is "GET" or "HEAD" or "OPTIONS" or "PUT" or "DELETE";

    /// <summary>Uploads a file: multipart (file part + "metadata" JSON part) or the raw bytes as the body.</summary>
    public Task<ApiCallResult> UploadAsync(ApiTarget target, WorkflowVariables variables, string path, string contentType, string metadataJson, string? idempotencyKey, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new InvalidOperationException("The file to upload does not exist.");
        return SendCoreAsync(target, variables, () =>
        {
            var file = new StreamContent(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan));
            file.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
            if (target.UploadMode == "raw") return file;
            var form = new MultipartFormDataContent();
            form.Add(file, target.FileField, Path.GetFileName(path));
            form.Add(new StringContent(metadataJson, Encoding.UTF8, "application/json"), "metadata");
            return form;
        }, idempotencyKey, ct);
    }

    private async Task<ApiCallResult> SendCoreAsync(ApiTarget target, WorkflowVariables variables, Func<HttpContent?> content, string? idempotencyKey, CancellationToken ct, bool uncertainRetry = true)
    {
        WorkflowLogic.ValidateTarget(target, "");
        var url = variables.Resolve(target.Url);
        var uri = ApiValueProvider.ValidateEndpoint(url);
        if (target.Auth != "none" && uri.Scheme != "https" && !uri.IsLoopback) throw new InvalidOperationException("Authenticated API calls need HTTPS.");
        var secret = target.Auth == "none" ? null : _credentials.Read(target.CredentialId);
        var error = "";
        var status = 0;
        for (var attempt = 1; attempt <= target.MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(target.TimeoutMs);
            try
            {
                using var request = new HttpRequestMessage(new HttpMethod(target.Method), uri) { Content = target.Method is "GET" or "DELETE" ? null : content() };
                request.Headers.Accept.ParseAdd("application/json, text/plain;q=0.9, */*;q=0.1");
                request.Headers.UserAgent.ParseAdd("AutoWeaver");
                if (idempotencyKey != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
                foreach (var header in target.Headers) request.Headers.TryAddWithoutValidation(header.Name, variables.Resolve(header.Value).Replace("\r", "").Replace("\n", ""));
                switch (target.Auth)
                {
                    case "bearer": request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret); break;
                    case "basic": request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(secret!))); break;
                    case "apiKey": request.Headers.TryAddWithoutValidation(target.ApiKeyHeader, secret); break;
                }
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                status = (int)response.StatusCode;
                var body = await ReadBoundedAsync(response, deadline.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return new(true, status, body, attempt, "");
                error = status is >= 300 and < 400 ? $"HTTP {status} redirect (not followed; enter the final URL)" : $"HTTP {status}";
                // Client errors other than throttling/timeouts will not succeed by repeating the same request.
                if (status is >= 400 and < 500 and not (408 or 425 or 429)) return new(false, status, body, attempt, error);
                if (status is >= 300 and < 400) return new(false, status, "", attempt, error);
                // 408, 425 and 429 say the request was not processed; so does 503 with Retry-After. Any other 5xx is an
                // uncertain outcome: the server may have acted before failing.
                var notProcessed = status is 408 or 425 or 429 || status == 503 && response.Headers.RetryAfter != null;
                if (!notProcessed && !uncertainRetry)
                    return new(false, status, body, attempt, error + " (not repeated: the server may already have acted on it)");
                if (attempt < target.MaxAttempts && response.Headers.RetryAfter is { } after)
                {
                    // Honour the server's Retry-After, bounded so a run never waits more than 30 s for one attempt.
                    var wait = after.Delta ?? (after.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.Zero);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 0, 30)), ct).ConfigureAwait(false);
                    continue;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                error = "timed out"; status = 0;
                if (!uncertainRetry) return new(false, 0, "", attempt, "timed out (not repeated: the server may already have acted on it)");
            }
            catch (HttpRequestException ex)
            {
                status = 0;
                // Failing to establish the connection means nothing was sent: always safe to repeat.
                var neverSent = ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ProxyTunnelError;
                error = neverSent ? "could not connect through the run's network route" : "the connection failed during the request";
                if (!neverSent && !uncertainRetry) return new(false, 0, "", attempt, error + " (not repeated: the server may already have acted on it)");
            }
            catch (IOException)
            {
                error = "the connection was interrupted"; status = 0;
                if (!uncertainRetry) return new(false, 0, "", attempt, error + " (not repeated: the server may already have acted on it)");
            }
            if (attempt < target.MaxAttempts) await Backoff(attempt, ct).ConfigureAwait(false);
        }
        return new(false, status, "", target.MaxAttempts, error);
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaximumResponseBytes) break;   // keep the first megabyte; the status still counts
            buffer.Write(chunk, 0, read);
        }
        try { return new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length); }
        catch (DecoderFallbackException) { return ""; }
    }

    public void Dispose() => _client.Dispose();
}
