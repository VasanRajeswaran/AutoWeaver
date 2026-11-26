using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoWeaver.Services;

// =====================================================================================================================
// The OpenAI Responses API (POST /v1/responses) and tool calling.
// * Single requests: instructions + input items (text and images), strict JSON-schema output, optional streaming.
// * Tool sessions: native function tools with multi-turn tool results. Requests are stateless (store:false): the
//   session keeps every input and output item itself and sends them back, including encrypted reasoning items, so
//   nothing depends on server-side conversation state.
// * Other providers get the same tool-session interface through structured output (one JSON decision per turn).
// =====================================================================================================================

/// <summary>A function the model may call. Parameters is a JSON schema object (strict: every property required).</summary>
public sealed record AiTool(string Name, string Description, JsonObject Parameters);

/// <summary>One tool call the model asked for. Arguments is the JSON text the model produced (validated by the caller).</summary>
public sealed record AiToolCall(string CallId, string Name, string Arguments);

/// <summary>One model turn: its text (may be empty) and any tool calls, with token counts.</summary>
public sealed record AiTurn(string Text, IReadOnlyList<AiToolCall> ToolCalls, string Model, int InputTokens, int OutputTokens);

/// <summary>A multi-turn conversation in which the model can call tools and receive their results.</summary>
public interface IAiToolSession
{
    /// <summary>"native" (provider tool calls) or "structured" (emulated through a JSON answer).</summary>
    string Kind { get; }
    void AddUser(string text, IReadOnlyList<AiImage>? images = null);
    void AddToolResult(AiToolCall call, string output);
    Task<AiTurn> NextAsync(CancellationToken ct);
}

/// <summary>Providers that can run native tool sessions.</summary>
public interface IAiToolProvider
{
    IAiToolSession StartSession(string model, string instructions, IReadOnlyList<AiTool> tools, int maxOutputTokens);
}

public static class AiToolSessions
{
    /// <summary>A native session where the provider supports it, otherwise the structured emulation (any provider).</summary>
    public static IAiToolSession Start(IAiProvider provider, string model, string instructions, IReadOnlyList<AiTool> tools, int maxOutputTokens = 1200) =>
        provider is IAiToolProvider native ? native.StartSession(model, instructions, tools, maxOutputTokens) : new StructuredToolSession(provider, model, instructions, tools, maxOutputTokens);
}

/// <summary>
/// Tool calling for providers without a native tool API in AutoWeaver (Chat Completions, Gemini, local
/// servers): each turn asks for one JSON object naming a tool and its arguments, or a final message.
/// </summary>
public sealed class StructuredToolSession(IAiProvider provider, string model, string instructions, IReadOnlyList<AiTool> tools, int maxOutputTokens) : IAiToolSession
{
    private readonly StringBuilder _transcript = new();
    private List<AiImage>? _images;
    private int _calls;
    public string Kind => "structured";

    public void AddUser(string text, IReadOnlyList<AiImage>? images = null)
    {
        _transcript.Append("\n<user>\n").Append(text).Append("\n</user>\n");
        _images = images?.ToList();   // only the latest images are sent (they describe the current page)
    }

    public void AddToolResult(AiToolCall call, string output) =>
        _transcript.Append($"\n<tool_result name=\"{call.Name}\" call=\"{call.CallId}\">\n").Append(output).Append("\n</tool_result>\n");

    public async Task<AiTurn> NextAsync(CancellationToken ct)
    {
        var names = tools.Select(t => t.Name).Append("final_answer").ToArray();
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["tool"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()) },
                ["arguments_json"] = new JsonObject { ["type"] = "string", ["description"] = "The tool's arguments as a JSON object, or \"{}\"." },
                ["message"] = new JsonObject { ["type"] = "string", ["description"] = "Your message to the user (required for final_answer)." },
            },
            ["required"] = new JsonArray("tool", "arguments_json", "message"),
            ["additionalProperties"] = false,
        };
        var toolText = string.Join("\n", tools.Select(t => $"- {t.Name}: {t.Description} Arguments schema: {t.Parameters.ToJsonString()}"));
        var system = instructions + "\n\nTOOLS\nAnswer with exactly one JSON object choosing one tool per turn, or final_answer when you are done.\n" + toolText;
        var result = await provider.CompleteAsync(model, new AiRequest(system, "<conversation>" + _transcript + "</conversation>", _images, "tool_turn", schema, maxOutputTokens), ct);
        _images = null;
        using var doc = JsonDocument.Parse(AiProviders.ExtractJson(result.Text));
        var tool = doc.RootElement.GetProperty("tool").GetString() ?? "final_answer";
        var message = doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        var args = doc.RootElement.TryGetProperty("arguments_json", out var a) ? a.GetString() ?? "{}" : "{}";
        _transcript.Append($"\n<assistant tool=\"{tool}\">{message} {args}</assistant>\n");
        if (tool == "final_answer" || !tools.Any(t => t.Name == tool)) return new(message, [], result.Model, result.InputTokens, result.OutputTokens);
        return new(message, [new AiToolCall("call_" + (++_calls), tool, args)], result.Model, result.InputTokens, result.OutputTokens);
    }
}

/// <summary>
/// OpenAI Responses API. <paramref name="chatGptPlan"/>: requests made with a "Sign in with ChatGPT" token, which must
/// stream, may not set max_output_tokens and read the model list in its own format.
/// </summary>
internal sealed class OpenAiResponsesProvider(HttpClient http, string baseUrl, Func<CancellationToken, Task<string>> bearer, bool chatGptPlan, bool stream, IDisposable? owned = null) : IAiProvider, IAiToolProvider
{
    private string Name => chatGptPlan ? "ChatGPT" : "OpenAI";
    public bool SupportsModelCatalog => true;
    public bool SupportsImages => true;
    public bool SupportsImageGeneration => !chatGptPlan;   // the plan-usage route does not offer image generation

    private async Task<HttpRequestMessage> RequestAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, baseUrl.TrimEnd('/') + "/" + path);
        var token = await bearer(ct);
        if (token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    public async Task<List<AiModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        using var doc = await AiProviders.SendAsync(http, await RequestAsync(HttpMethod.Get, "models", null, ct), Name, ct, 30);
        var root = doc.RootElement;
        if (root.TryGetProperty("models", out var plan))   // the ChatGPT plan list: slug, visibility
            return plan.EnumerateArray().Where(m => !m.TryGetProperty("visibility", out var v) || v.GetString() == "list")
                .Select(m => new AiModelInfo { Id = m.TryGetProperty("slug", out var s) ? s.GetString() ?? "" : m.GetProperty("id").GetString() ?? "", DisplayName = m.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "" })
                .Where(m => m.Id.Length > 0).ToList();
        return root.GetProperty("data").EnumerateArray().Select(m => new AiModelInfo
        {
            Id = m.GetProperty("id").GetString() ?? "", DisplayName = m.GetProperty("id").GetString() ?? "",
            Created = m.TryGetProperty("created", out var c) && c.TryGetInt64(out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null,
        }).Where(m => m.Id.Length > 0).OrderByDescending(m => m.Created).ToList();
    }

    internal static JsonObject UserItem(string text, IReadOnlyList<AiImage>? images)
    {
        var content = new JsonArray { new JsonObject { ["type"] = "input_text", ["text"] = text } };
        foreach (var image in images ?? []) content.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Bytes)}", ["detail"] = "auto" });
        return new JsonObject { ["role"] = "user", ["content"] = content };
    }

    internal JsonObject Body(string model, string instructions, JsonArray input, int? maxOutputTokens, string? schemaName, JsonObject? schema, IReadOnlyList<AiTool>? tools)
    {
        var body = new JsonObject { ["model"] = model, ["instructions"] = instructions, ["input"] = input, ["store"] = false };
        if (!chatGptPlan && maxOutputTokens is { } max) body["max_output_tokens"] = max;
        if (stream || chatGptPlan) body["stream"] = true;
        if (schema != null) body["text"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["name"] = schemaName ?? "response", ["strict"] = true, ["schema"] = schema.DeepClone() } };
        if (tools is { Count: > 0 })
        {
            body["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject { ["type"] = "function", ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Parameters.DeepClone(), ["strict"] = true }).ToArray());
            body["tool_choice"] = "auto";
            body["parallel_tool_calls"] = false;   // one action at a time: each is validated against the page it was meant for
            body["include"] = new JsonArray("reasoning.encrypted_content");   // stateless multi-turn: reasoning travels with the items
        }
        return body;
    }

    /// <summary>Sends one request and returns the final response object (streamed or not).</summary>
    internal async Task<JsonElement> SendAsync(JsonObject body, CancellationToken ct, Action<string>? onDelta = null)
    {
        var request = await RequestAsync(HttpMethod.Post, "responses", body, ct);
        if (body["stream"]?.GetValue<bool>() != true)
        {
            using var doc = await AiProviders.SendAsync(http, request, Name, ct, 120);
            return Check(doc.RootElement.Clone());
        }
        // Server-sent events: deltas while writing; the full response arrives with response.completed.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(180));
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new AiProviderException(AiFailure.Timeout, $"{Name} did not answer within 180 s."); }
        catch (HttpRequestException) { throw new AiProviderException(AiFailure.Network, $"{Name} could not be reached through this connection (VPN, proxy or gateway)."); }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                // Reuse the shared error mapping by replaying the error body through it.
                var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
                using var replay = new HttpClient(new FixedResponseHandler(response.StatusCode, bytes));
                using var _ = await AiProviders.SendAsync(replay, new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/"), Name, ct);
                throw new AiProviderException(AiFailure.InvalidResponse, $"{Name} answered HTTP {(int)response.StatusCode}.");
            }
            await using var streamBody = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var reader = new StreamReader(streamBody, Encoding.UTF8);
            string? eventName = null; var data = new StringBuilder(); long total = 0;
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
            {
                total += line.Length;
                if (total > 32 * 1024 * 1024) throw new AiProviderException(AiFailure.InvalidResponse, "The streamed answer is larger than AutoWeaver accepts.");
                if (line.StartsWith("event:", StringComparison.Ordinal)) { eventName = line[6..].Trim(); continue; }
                if (line.StartsWith("data:", StringComparison.Ordinal)) { data.Append(line[5..].TrimStart()); continue; }
                if (line.Length != 0 || data.Length == 0) continue;
                var payload = data.ToString(); data.Clear();
                if (payload == "[DONE]") break;
                JsonDocument evt;
                try { evt = JsonDocument.Parse(payload); } catch (JsonException) { continue; }
                using (evt)
                {
                    var type = evt.RootElement.TryGetProperty("type", out var t) ? t.GetString() : eventName;
                    switch (type)
                    {
                        case "response.output_text.delta":
                            onDelta?.Invoke(evt.RootElement.TryGetProperty("delta", out var d) ? d.GetString() ?? "" : "");
                            break;
                        case "response.completed":
                        case "response.incomplete":
                            return Check(evt.RootElement.GetProperty("response").Clone());
                        case "response.failed":
                            return Check(evt.RootElement.GetProperty("response").Clone());
                        case "error":
                            throw StreamError(evt.RootElement);
                    }
                }
            }
            throw new AiProviderException(AiFailure.InvalidResponse, $"{Name} ended the stream without a completed response; the answer is not used.");
        }
    }

    private AiProviderException StreamError(JsonElement error)
    {
        // The details may sit in the event itself, in its "error" object, or in "response.error".
        var inner = error.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e
            : error.TryGetProperty("response", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("error", out var re) && re.ValueKind == JsonValueKind.Object ? re : error;
        string S(JsonElement x, string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var code = S(inner, "code").Length > 0 ? S(inner, "code") : S(inner, "type");
        var message = S(inner, "message");
        if (S(inner, "param") is { Length: > 0 } param) message += $" (parameter: {param})";
        if (code.Length == 0 && message.Length == 0) message = "unexpected error event: " + AiProviders.Trim(error.GetRawText(), 240);
        return code.Contains("usage_limit") || code.Contains("usage_unavailable") || code.Contains("quota")
            ? new AiProviderException(AiFailure.Quota, $"{Name}: the plan's usage limit was reached or is unavailable ({code}).")
            : new AiProviderException(AiFailure.InvalidResponse, $"{Name}: {AiProviders.Trim(code + " " + message, 160).Trim()}");
    }

    /// <summary>Failed and cut-off responses become typed errors; a refusal is reported as such.</summary>
    private JsonElement Check(JsonElement response)
    {
        var status = response.TryGetProperty("status", out var s) ? s.GetString() : "completed";
        if (status == "failed") throw StreamError(response.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : response);
        if (status == "incomplete")
        {
            var reason = response.TryGetProperty("incomplete_details", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("reason", out var r) ? r.GetString() : "";
            throw new AiProviderException(AiFailure.InvalidResponse, reason == "max_output_tokens" ? "The answer was cut off at the output-token limit." : $"{Name} stopped before finishing ({reason}).");
        }
        foreach (var item in Items(response))
            if (item.TryGetProperty("type", out var type) && type.GetString() == "message" && item.TryGetProperty("content", out var content))
                foreach (var part in content.EnumerateArray())
                    if (part.TryGetProperty("type", out var pt) && pt.GetString() == "refusal") throw new AiProviderException(AiFailure.Refused, "The model declined this request.");
        return response;
    }

    private static IEnumerable<JsonElement> Items(JsonElement response) =>
        response.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array ? output.EnumerateArray() : [];

    internal static (string Text, List<AiToolCall> Calls, int In, int Out, string Model) Read(JsonElement response, string model)
    {
        var text = new StringBuilder(); var calls = new List<AiToolCall>();
        foreach (var item in Items(response))
        {
            var type = item.TryGetProperty("type", out var t) ? t.GetString() : "";
            if (type == "message" && item.TryGetProperty("content", out var content))
                foreach (var part in content.EnumerateArray())
                    if (part.TryGetProperty("type", out var pt) && pt.GetString() == "output_text") text.Append(part.GetProperty("text").GetString());
            if (type == "function_call")
                calls.Add(new(item.GetProperty("call_id").GetString() ?? "", item.GetProperty("name").GetString() ?? "", item.TryGetProperty("arguments", out var a) ? a.GetString() ?? "{}" : "{}"));
        }
        var usage = response.TryGetProperty("usage", out var u) ? u : default;
        int Tokens(string name) => usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
        return (text.ToString(), calls, Tokens("input_tokens"), Tokens("output_tokens"), response.TryGetProperty("model", out var m) ? m.GetString() ?? model : model);
    }

    public async Task<AiResult> CompleteAsync(string model, AiRequest r, CancellationToken ct)
    {
        var response = await SendAsync(Body(model, r.System, new JsonArray { UserItem(r.User, r.Images) }, r.MaxOutputTokens ?? 1200, r.SchemaName, r.Schema, null), ct);
        var (text, _, input, output, used) = Read(response, model);
        return new(text, used, input, output);
    }

    /// <summary>Like CompleteAsync, but always streamed: <paramref name="onDelta"/> receives the text as it is written.</summary>
    public async Task<AiResult> CompleteStreamingAsync(string model, AiRequest r, Action<string> onDelta, CancellationToken ct)
    {
        var body = Body(model, r.System, new JsonArray { UserItem(r.User, r.Images) }, r.MaxOutputTokens ?? 1200, r.SchemaName, r.Schema, null);
        body["stream"] = true;
        var response = await SendAsync(body, ct, onDelta);
        var (text, _, input, output, used) = Read(response, model);
        return new(text, used, input, output);
    }

    public async Task<byte[]> GenerateImageAsync(string model, string prompt, string size, CancellationToken ct)
    {
        if (chatGptPlan) throw new AiProviderException(AiFailure.Unsupported, "Image generation is not available with a ChatGPT plan connection.");
        var body = new JsonObject { ["model"] = model, ["prompt"] = prompt, ["size"] = size, ["n"] = 1 };
        using var doc = await AiProviders.SendAsync(http, await RequestAsync(HttpMethod.Post, "images/generations", body, ct), Name, ct, 180);
        var item = doc.RootElement.GetProperty("data")[0];
        if (item.TryGetProperty("b64_json", out var b64) && b64.ValueKind == JsonValueKind.String) return Convert.FromBase64String(b64.GetString()!);
        throw new AiProviderException(AiFailure.Unsupported, "The provider returned an image link instead of the image itself; AutoWeaver only accepts the image data.");
    }

    public IAiToolSession StartSession(string model, string instructions, IReadOnlyList<AiTool> tools, int maxOutputTokens) => new Session(this, model, instructions, tools, maxOutputTokens);

    /// <summary>Releases the API client and anything else the provider owns (the sign-in client of a ChatGPT agent).</summary>
    public void Dispose() { http.Dispose(); owned?.Dispose(); }

    /// <summary>A stateless multi-turn session: every item (user input, model output, tool results) is kept and resent.</summary>
    private sealed class Session(OpenAiResponsesProvider owner, string model, string instructions, IReadOnlyList<AiTool> tools, int maxOutputTokens) : IAiToolSession
    {
        private readonly JsonArray _items = new();
        private readonly HashSet<string> _pendingCalls = new();
        public string Kind => "native";
        public void AddUser(string text, IReadOnlyList<AiImage>? images = null) => _items.Add(UserItem(text, images));
        public void AddToolResult(AiToolCall call, string output)
        {
            if (!_pendingCalls.Remove(call.CallId)) throw new InvalidOperationException("That tool call is not waiting for a result.");
            _items.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = call.CallId, ["output"] = output });
        }
        public async Task<AiTurn> NextAsync(CancellationToken ct)
        {
            if (_pendingCalls.Count > 0) throw new InvalidOperationException("Every tool call needs its result before the next turn.");
            var response = await owner.SendAsync(owner.Body(model, instructions, (JsonArray)_items.DeepClone(), maxOutputTokens, null, null, tools), ct);
            // The model's output items (reasoning with its encrypted content, messages, function calls) join the history.
            foreach (var item in Items(response))
            {
                var node = JsonNode.Parse(item.GetRawText())!.AsObject();
                node.Remove("status");
                _items.Add(node);
            }
            var (text, calls, input, output, used) = Read(response, model);
            foreach (var call in calls) _pendingCalls.Add(call.CallId);
            return new(text, calls, used, input, output);
        }
    }

    /// <summary>Lets an error body from a stream go through the shared error mapping.</summary>
    private sealed class FixedResponseHandler(System.Net.HttpStatusCode status, byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
    }
}
