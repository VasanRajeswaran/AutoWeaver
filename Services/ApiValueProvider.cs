using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>
/// Fetches a fresh text value through the embedded browser's route. The response remains runtime
/// data: it is never interpolated as variables, written to a workflow, or included in an error.
/// </summary>
public sealed class ApiValueProvider : IDisposable
{
    public const int MaximumCharacters = 100000;
    public const int MaximumBytes = 400000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly HttpClient _client;

    public ApiValueProvider(Uri loopbackHttpProxy, HttpMessageHandler? handlerForTests = null)
    {
        ValidateProxy(loopbackHttpProxy);
        _client = new HttpClient(handlerForTests ?? CreateProxyHandler(loopbackHttpProxy), disposeHandler: true)
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static HttpClientHandler CreateProxyHandler(Uri loopbackHttpProxy)
    {
        ValidateProxy(loopbackHttpProxy);
        return new HttpClientHandler
        {
            Proxy = new WebProxy(loopbackHttpProxy) { BypassProxyOnLocal = false }, UseProxy = true,
            AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            MaxResponseHeadersLength = 32
        };
    }

    private static void ValidateProxy(Uri proxy)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        if (!proxy.IsAbsoluteUri || proxy.Scheme != "http" || proxy.Host != "127.0.0.1" || proxy.Port is < 1 or > 65535
            || proxy.UserInfo.Length != 0 || proxy.AbsolutePath != "/" || proxy.Query.Length != 0 || proxy.Fragment.Length != 0)
            throw new ArgumentException("API input needs the embedded browser's local proxy address.", nameof(proxy));
    }

    public static Uri ValidateEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 20000 || endpoint != endpoint.Trim() || endpoint.Any(char.IsControl)
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("API endpoint must be an absolute HTTP(S) URL without embedded credentials or a fragment.");
        return uri;
    }

    public async Task<string> FetchAsync(string endpoint, int timeoutMs, CancellationToken token = default)
        => (await FetchResponseAsync(endpoint, timeoutMs, token).ConfigureAwait(false)).Value;

    public async Task<ApiInputValue> FetchInputAsync(string endpoint, int timeoutMs, ApiFieldSnapshot target, CancellationToken token = default)
        => new(await FetchResponseAsync(endpoint, timeoutMs, token).ConfigureAwait(false), target);

    public async Task<ApiValueResponse> FetchResponseAsync(string endpoint, int timeoutMs, CancellationToken token = default)
    {
        var uri = ValidateEndpoint(endpoint);
        if (timeoutMs is < 100 or > 300000) throw new InvalidDataException("API timeout must be between 100 and 300,000 ms.");
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeoutMs);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            request.Headers.Pragma.ParseAdd("no-cache");
            request.Headers.Accept.ParseAdd("text/plain, application/json;q=0.9, */*;q=0.1");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException((int)response.StatusCode is >= 300 and < 400
                    ? "API endpoint redirected. Enter its final URL so each step makes exactly one request."
                    : $"API endpoint returned HTTP {(int)response.StatusCode}. The step was stopped.");
            if (response.Content.Headers.ContentLength > MaximumBytes)
                throw new InvalidDataException("API response is too large (maximum 400 KB / 100,000 characters).");
            var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"').ToLowerInvariant();
            if (!string.IsNullOrEmpty(charset) && charset is not ("utf-8" or "utf8" or "us-ascii"))
                throw new InvalidDataException("API input requires a UTF-8 text response.");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var count = await stream.ReadAsync(chunk, deadline.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (buffer.Length + count > MaximumBytes) throw new InvalidDataException("API response is too large (maximum 400 KB / 100,000 characters).");
                buffer.Write(chunk, 0, count);
            }
            var data = buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length));
            var originalResponse = StrictUtf8.GetString(data);
            var decoding = new List<string>();
            if (data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) { data = data[3..]; decoding.Add("removed UTF-8 encoding signature U+FEFF before decoding the response value"); }
            var text = StrictUtf8.GetString(data);
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType?.Equals("application/json", StringComparison.OrdinalIgnoreCase) == true || mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true)
            {
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
                if (document.RootElement.ValueKind == JsonValueKind.String) decoding.Add("decoded JSON string; escaped characters preserved as their decoded characters");
                else if (document.RootElement.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)
                    decoding.Add("decoded JSON scalar; JSON syntax whitespace excluded from the scalar value");
                text = document.RootElement.ValueKind == JsonValueKind.String ? document.RootElement.GetString()!
                    : document.RootElement.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null
                        ? document.RootElement.GetRawText() : text;
            }
            if (text.Length > MaximumCharacters) throw new InvalidDataException("API response is too large (maximum 100,000 characters).");
            token.ThrowIfCancellationRequested();
            var result = new ApiValueResponse(originalResponse, text);
            result.DecodingTransformations.AddRange(decoding);
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("API input timed out while fetching the endpoint response. The step was stopped without using a previous value."); }
        catch (JsonException) { throw new InvalidDataException("API response declared JSON but was not valid JSON."); }
        catch (DecoderFallbackException) { throw new InvalidDataException("API response was not valid UTF-8 text."); }
        catch (HttpRequestException) { throw new InvalidOperationException("API input could not be fetched through the browser connection. Check the endpoint and browser VPN status."); }
        catch (IOException)
        { throw new InvalidOperationException("API input could not be read through the browser connection. No previous value was used."); }
    }

    public void Dispose() => _client.Dispose();
}
