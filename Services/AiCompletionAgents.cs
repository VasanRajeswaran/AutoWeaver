using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoWeaver.Services;

// =====================================================================================================================
// AI Completion Agents: saved provider connections ("agents"), their model catalogs and a provider-adapter interface.
// Every request goes through the run's own network route (the browser gateway), never a system proxy or direct
// fallback. Credentials are protected with DPAPI for this Windows account and never written to logs, workflows or
// exports. Capabilities are never assumed from a model's name: they are "unknown" until a connection test proves them.
// =====================================================================================================================

/// <summary>What a provider/model combination has been shown to do. Null = not tested yet.</summary>
public sealed class AiCapabilities
{
    public bool? Text { get; set; }
    public bool? StructuredOutput { get; set; }
    public bool? Vision { get; set; }
    public bool? ActionPlanning { get; set; }
    public bool? ImageGeneration { get; set; }
}

public sealed class AiModelInfo
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public DateTimeOffset? Created { get; set; }
    /// <summary>Only what the provider's catalog states (for example Gemini's token limits and methods).</summary>
    public string Notes { get; set; } = "";
    public int? InputTokenLimit { get; set; }
    public int? OutputTokenLimit { get; set; }
}

/// <summary>One verification step and its outcome ("not tested", "passed", "failed: …", "not supported").</summary>
public sealed record AiCheck(string Name, string Outcome);

public sealed class AiAgent
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "My AI agent";
    public bool Enabled { get; set; } = true;
    /// <summary>openai, azure-openai, openai-compatible, anthropic, gemini, chatgpt-account.</summary>
    public string Provider { get; set; } = "openai";
    /// <summary>Base URL for openai-compatible (for example http://127.0.0.1:11434/v1) and Azure (https://NAME.openai.azure.com).</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>"" = the provider's default (OpenAI: Responses API; others: Chat Completions), "responses" or "chat".</summary>
    public string Api { get; set; } = "";
    /// <summary>Stream answers (Responses API). Always on for a ChatGPT plan connection.</summary>
    public bool Stream { get; set; }
    /// <summary>Optional prices you pay per million tokens, for cost estimates in Usage and the live checks (0 = unknown).</summary>
    public decimal InputPricePerMillion { get; set; }
    public decimal OutputPricePerMillion { get; set; }
    /// <summary>What this agent is for (shown in pickers); profiles can be duplicated and customised.</summary>
    public string Description { get; set; } = "";
    /// <summary>The API actually used, after defaults.</summary>
    public string EffectiveApi => Api.Length > 0 ? Api : Provider is "openai" or "chatgpt-account" ? "responses" : "chat";
    /// <summary>Azure OpenAI only: the API version query value.</summary>
    public string ApiVersion { get; set; } = "2024-10-21";
    /// <summary>automatic, latest, specific.</summary>
    public string ModelChoice { get; set; } = "specific";
    public string Model { get; set; } = "";
    /// <summary>Last model that passed the connection test; kept when a newer "latest" model fails its test.</summary>
    public string VerifiedModel { get; set; } = "";
    public string ImageModel { get; set; } = "";
    /// <summary>Extra instructions sent with every request of this agent (never overrides the security rules).</summary>
    public string Instructions { get; set; } = "";
    public int MaxCallsPerRun { get; set; } = 40;
    public int MaxOutputTokens { get; set; } = 1200;
    /// <summary>Optional spending guard: stop after this many output tokens per run (0 = only the call limit).</summary>
    public int MaxOutputTokensPerRun { get; set; }
    public byte[] ProtectedKey { get; set; } = [];
    /// <summary>ChatGPT plan connection: the signed-in account's tokens, encrypted (see ChatGptSignIn).</summary>
    public byte[] ProtectedChatGpt { get; set; } = [];
    /// <summary>A ChatGPT plan connection may be used by scheduled runs (on by default; can be switched off per agent).</summary>
    public bool ChatGptScheduledUse { get; set; } = true;
    public AiCapabilities Capabilities { get; set; } = new();
    public List<AiCheck> LastChecks { get; set; } = new();
    public DateTimeOffset? LastTestedAt { get; set; }
    public List<AiModelInfo> Catalog { get; set; } = new();
    public DateTimeOffset? CatalogFetchedAt { get; set; }
    public string CatalogError { get; set; } = "";
    public long UsageCalls { get; set; }
    public long UsageInputTokens { get; set; }
    public long UsageOutputTokens { get; set; }
    /// <summary>The model actually used for requests (the verified one when "latest" has not verified a newer one).</summary>
    public string EffectiveModel => ModelChoice == "specific" || VerifiedModel.Length == 0 ? Model : VerifiedModel;
}

public sealed class AiAgentSettings
{
    public int Version { get; set; } = 1;
    public List<AiAgent> Agents { get; set; } = new();
    public string DefaultAgentId { get; set; } = "";
    /// <summary>Agents set to "latest compatible" check for a newer model once a day (before a scheduled run that uses AI).</summary>
    public bool AutoRefreshModels { get; set; } = true;
    public AiAgent? Find(string? id) => Agents.FirstOrDefault(a => a.Id == (string.IsNullOrEmpty(id) ? DefaultAgentId : id) && a.Enabled);
}

public sealed class AiAgentStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoWeaver.AiCompletionAgents.v1");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string FilePath { get; }
    public AiAgentStore(string? path = null) => FilePath = path ?? Path.Combine(AppPaths.DataRoot, "ai-completion-agents.json");

    public AiAgentSettings Load()
    {
        if (!File.Exists(FilePath)) return Migrate();
        if (new FileInfo(FilePath).Length > 4 * 1024 * 1024) throw new InvalidDataException("The AI Completion Agents file is too large.");
        return JsonSerializer.Deserialize<AiAgentSettings>(File.ReadAllText(FilePath)) ?? new();
    }

    /// <summary>Settings from the earlier single "hosted AI" configuration become the first agent (once).</summary>
    private AiAgentSettings Migrate()
    {
        var settings = new AiAgentSettings();
        try
        {
            var old = new HostedModelStore().Load();
            if (old.ProtectedKey.Length > 0 && Uri.TryCreate(old.Endpoint, UriKind.Absolute, out var endpoint))
            {
                var isOpenAi = endpoint.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase);
                settings.Agents.Add(new AiAgent
                {
                    Name = "OpenAI (from earlier AI settings)", Provider = isOpenAi ? "openai" : "openai-compatible",
                    Endpoint = isOpenAi ? "" : old.Endpoint.Replace("/chat/completions", "", StringComparison.OrdinalIgnoreCase),
                    Model = old.Model, MaxCallsPerRun = old.MaximumCallsPerRun, ProtectedKey = old.ProtectedKey,
                });
                settings.DefaultAgentId = settings.Agents[0].Id;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { }
        return settings;
    }

    public void Save(AiAgentSettings settings)
    {
        foreach (var agent in settings.Agents) Validate(agent);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
        File.Move(temp, FilePath, true);
    }

    public static void SetKey(AiAgent agent, string key)
    {
        if (key.Length > 8192 || key.Any(char.IsControl)) throw new InvalidDataException("That key contains characters an API key cannot have.");
        var plain = Encoding.UTF8.GetBytes(key);
        try { agent.ProtectedKey = plain.Length == 0 ? [] : ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static string ReadKey(AiAgent agent)
    {
        if (agent.ProtectedKey.Length == 0) return "";
        byte[] bytes;
        try { bytes = ProtectedData.Unprotect(agent.ProtectedKey, Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException)
        {
            // The migrated key from the earlier AI settings was protected with that store's entropy.
            try { return HostedModelStore.ReadKey(new HostedModelSettings { ProtectedKey = agent.ProtectedKey }); }
            catch (InvalidDataException) { throw new InvalidDataException($"The key of '{agent.Name}' cannot be decrypted by this Windows account. Enter it again."); }
        }
        try { return Encoding.UTF8.GetString(bytes); } finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>The last four characters only, for display.</summary>
    public static string MaskedKey(AiAgent agent)
    {
        try { var key = ReadKey(agent); return key.Length == 0 ? "not set" : "••••" + key[^Math.Min(4, key.Length)..]; }
        catch (InvalidDataException) { return "cannot be read (enter it again)"; }
    }

    public static void Validate(AiAgent agent)
    {
        if (string.IsNullOrWhiteSpace(agent.Name) || agent.Name.Length > 100) throw new InvalidDataException("Give the agent a name (up to 100 characters).");
        if (agent.Provider is not ("openai" or "azure-openai" or "openai-compatible" or "anthropic" or "gemini" or "chatgpt-account" or "local-ai")) throw new InvalidDataException("Choose a provider.");
        if (agent.Provider is "openai-compatible" or "azure-openai")
        {
            if (!Uri.TryCreate(agent.Endpoint, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || uri.Query.Length > 0)
                throw new InvalidDataException("Enter the provider's base address (no user name, password or query in it).");
            // Plain HTTP only to this computer (a local inference server); everything else needs HTTPS.
            if (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) throw new InvalidDataException("Use HTTPS (plain HTTP is accepted only for a server on this computer).");
        }
        if (agent.Model.Length > 200 || agent.Model.Any(char.IsControl) || agent.ImageModel.Length > 200 || agent.ImageModel.Any(char.IsControl)) throw new InvalidDataException("That model ID is not valid.");
        if (agent.ModelChoice is not ("automatic" or "latest" or "specific")) throw new InvalidDataException("Choose how the model is selected.");
        if (agent.MaxCallsPerRun is < 1 or > 500) throw new InvalidDataException("Calls per run must be between 1 and 500.");
        if (agent.MaxOutputTokens is < 64 or > 32000) throw new InvalidDataException("Output tokens per call must be between 64 and 32,000.");
        if (agent.MaxOutputTokensPerRun is < 0 or > 10_000_000) throw new InvalidDataException("Output tokens per run must be between 0 and 10,000,000.");
        if (agent.Instructions.Length > 8000) throw new InvalidDataException("Agent instructions are limited to 8,000 characters.");
        if (agent.Api is not ("" or "responses" or "chat")) throw new InvalidDataException("Choose the API: Responses or Chat Completions.");
        if (agent.Api == "responses" && agent.Provider is "azure-openai" or "anthropic" or "gemini") throw new InvalidDataException("The Responses API is offered for OpenAI and OpenAI-compatible servers here.");
        if (agent.InputPricePerMillion is < 0 or > 10000 || agent.OutputPricePerMillion is < 0 or > 10000) throw new InvalidDataException("Prices per million tokens must be between 0 and 10,000.");
        if (agent.Description.Length > 300) throw new InvalidDataException("The description is limited to 300 characters.");
    }
}

// ------------------------------------------------------------------------------------------------- requests

public sealed record AiImage(byte[] Bytes, string MediaType);

/// <summary>A request in provider-neutral form. <see cref="Schema"/> asks for structured JSON matching that schema.</summary>
public sealed record AiRequest(string System, string User, IReadOnlyList<AiImage>? Images = null, string? SchemaName = null, JsonObject? Schema = null, int? MaxOutputTokens = null);

public sealed record AiResult(string Text, string Model, int InputTokens, int OutputTokens);

/// <summary>ContextTooLong: the request (history, page text, screenshots) exceeds what the model or the API accepts: compact and retry.</summary>
public enum AiFailure { Authentication, Access, Quota, RateLimit, ModelUnavailable, BadRequest, Network, Unsupported, InvalidResponse, Refused, Timeout, ContextTooLong }

public sealed class AiProviderException(AiFailure kind, string message) : Exception(message) { public AiFailure Kind { get; } = kind; }

/// <summary>A provider adapter: authentication, model discovery, inference, image generation, typed errors.</summary>
public interface IAiProvider : IDisposable
{
    /// <summary>What the adapter itself can do at all (a model may still lack it; the connection test decides).</summary>
    bool SupportsModelCatalog { get; }
    bool SupportsImages { get; }
    bool SupportsImageGeneration { get; }
    Task<List<AiModelInfo>> ListModelsAsync(CancellationToken ct);
    Task<AiResult> CompleteAsync(string model, AiRequest request, CancellationToken ct);
    Task<byte[]> GenerateImageAsync(string model, string prompt, string size, CancellationToken ct);
}

public static class AiProviders
{
    public static readonly (string Value, string Label, string Help)[] Kinds =
    [
        ("openai", "OpenAI (API key)", "The OpenAI API with your API key. Models are discovered from your account."),
        ("chatgpt-account", "ChatGPT account (Sign in with ChatGPT)", "Use your ChatGPT plan through OpenAI's Sign in with ChatGPT (browser sign-in; Responses API; your plan's usage limits)."),
        ("azure-openai", "Microsoft Azure OpenAI", "Your Azure OpenAI resource and a model deployment name."),
        ("anthropic", "Anthropic Claude", "The Anthropic API with your API key. Models are discovered from your account."),
        ("gemini", "Google Gemini", "The Gemini API with your API key. Models are discovered from your account."),
        ("openai-compatible", "OpenAI-compatible or local server", "Any server with the OpenAI chat-completions interface: OpenRouter, a hosted gateway, or a local server such as Ollama or LM Studio."),
        ("local-ai", "Built-in Local AI (this PC)", "A model run by AutoWeaver on this computer (Preferences › AI › Local AI): no Python or separate install; nothing leaves the PC. Small models are fast but limited."),
    ];

    /// <summary>
    /// OpenAI's "Sign in with ChatGPT" for third-party apps requires an OAuth client registered with OpenAI for the
    /// app (launch partners in 2026). AutoWeaver has no such registration, and reusing another app's client (for
    /// example the Codex CLI's) would impersonate that app, so this method is disabled here; the API key is used.
    /// </summary>
    public const string ChatGptAccountUnavailable = "Sign in with ChatGPT uses OpenAI's official dynamic registration for locally hosted apps: AutoWeaver registers its own client the first time you sign in (no other app's credentials). OpenAI describes ChatGPT plan usage as available to open-source partners and selected private clients; AutoWeaver is a private app, so whether it may keep using this is your decision after testing (OpenAI interest form: " + ChatGptSignIn.InterestForm + "). Requests use your ChatGPT plan's limits, not an API account.";

    public static IAiProvider Create(AiAgent agent, Uri gateway, HttpMessageHandler? handlerForTests = null)
    {
        AiAgentStore.Validate(agent);
        if (agent.Provider == "chatgpt-account")
        {
            ChatGptSignIn.RequireAllowed(agent, unattended: false);
            var authHttp = new HttpClient(handlerForTests ?? ApiValueProvider.CreateProxyHandler(gateway), disposeHandler: handlerForTests == null) { Timeout = TimeSpan.FromSeconds(60) };
            var apiHttp = new HttpClient(handlerForTests ?? ApiValueProvider.CreateProxyHandler(gateway), disposeHandler: handlerForTests == null) { Timeout = Timeout.InfiniteTimeSpan };
            return new OpenAiResponsesProvider(apiHttp, ChatGptSignIn.ApiBase, ct => ChatGptSignIn.AccessTokenAsync(agent, authHttp, ct), chatGptPlan: true, stream: true, owned: authHttp);
        }
        // Built-in Local AI: the managed runtime on 127.0.0.1 (no key, no gateway, never a cloud fallback).
        if (agent.Provider == "local-ai") return new LocalAi.LocalAiProvider(agent);
        var key = AiAgentStore.ReadKey(agent);
        if (key.Length == 0 && agent.Provider != "openai-compatible") throw new AiProviderException(AiFailure.Authentication, $"'{agent.Name}' has no API key yet.");
        var handler = handlerForTests ?? ApiValueProvider.CreateProxyHandler(gateway);
        var http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        return agent.Provider switch
        {
            "openai" when agent.EffectiveApi == "responses" => new OpenAiResponsesProvider(http, "https://api.openai.com/v1", _ => Task.FromResult(key), chatGptPlan: false, stream: agent.Stream),
            "openai" => new OpenAiProvider(http, "https://api.openai.com/v1", key, azureVersion: null, structuredAsJsonSchema: true),
            "openai-compatible" when agent.EffectiveApi == "responses" => new OpenAiResponsesProvider(http, agent.Endpoint.TrimEnd('/'), _ => Task.FromResult(key), chatGptPlan: false, stream: agent.Stream),
            "openai-compatible" => new OpenAiProvider(http, agent.Endpoint.TrimEnd('/'), key, azureVersion: null, structuredAsJsonSchema: true),
            "azure-openai" => new OpenAiProvider(http, agent.Endpoint.TrimEnd('/'), key, azureVersion: agent.ApiVersion, structuredAsJsonSchema: true),
            "anthropic" => new AnthropicProvider(http, key),
            "gemini" => new GeminiProvider(http, key),
            _ => throw new AiProviderException(AiFailure.Unsupported, "Unknown provider."),
        };
    }

    internal static async Task<JsonDocument> SendAsync(HttpClient http, HttpRequestMessage request, string provider, CancellationToken ct, int timeoutSeconds = 90)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new AiProviderException(AiFailure.Timeout, $"{provider} did not answer within {timeoutSeconds} s."); }
        catch (HttpRequestException) { throw new AiProviderException(AiFailure.Network, $"{provider} could not be reached through this connection (VPN, proxy or gateway)."); }
        using (response)
        {
            var bytes = await ReadLimitedAsync(response, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                // The provider's error text is summarised, never logged in full (it can echo request content).
                var detail = "";
                try { using var error = JsonDocument.Parse(bytes); detail = ErrorText(error.RootElement); } catch (JsonException) { }
                var status = (int)response.StatusCode;
                var lowered = detail.ToLowerInvariant();
                var raw = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 4096)).ToLowerInvariant();
                var tooLong = lowered.Contains("prompt is too long") || lowered.Contains("context length") || lowered.Contains("context window") || lowered.Contains("maximum context")
                    || raw.Contains("context_length_exceeded") || lowered.Contains("too many tokens");
                // A spend cap answers 429 without retry-after (Anthropic: enforced_spend_limit_reached) or 400: never retried.
                var spendCap = raw.Contains("enforced_spend_limit_reached") || lowered.Contains("spend limit") || lowered.Contains("credit balance is too low");
                var kind = status switch
                {
                    _ when spendCap => AiFailure.Quota,
                    400 when tooLong => AiFailure.ContextTooLong,
                    413 => AiFailure.ContextTooLong,
                    401 => AiFailure.Authentication,
                    403 => AiFailure.Access,
                    404 => AiFailure.ModelUnavailable,
                    429 when lowered.Contains("quota") || lowered.Contains("billing") || lowered.Contains("insufficient") => AiFailure.Quota,
                    429 => AiFailure.RateLimit,
                    402 => AiFailure.Quota,
                    400 when lowered.Contains("model") => AiFailure.ModelUnavailable,
                    >= 400 and < 500 => AiFailure.BadRequest,
                    _ => AiFailure.Network,
                };
                var words = kind switch
                {
                    AiFailure.Authentication => "the key was not accepted",
                    AiFailure.Access => "this key has no access to that resource or model",
                    AiFailure.ModelUnavailable => "the model is not available to this account",
                    AiFailure.Quota => "the account has no remaining quota or credit",
                    AiFailure.RateLimit => "the rate limit was reached (try again later)",
                    AiFailure.BadRequest => "the request was refused",
                    AiFailure.ContextTooLong => "the request is larger than the model accepts (too much history or page content)",
                    _ => "the provider had a problem",
                };
                throw new AiProviderException(kind, $"{provider}: {words} (HTTP {status}{(detail.Length > 0 ? ": " + Trim(detail, 160) : "")}).");
            }
            try { return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 }); }
            catch (JsonException) { throw new AiProviderException(AiFailure.InvalidResponse, $"{provider} returned something that is not JSON."); }
        }
    }

    private static string ErrorText(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? "";
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)) return message.GetString() ?? "";
        }
        return "";
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        const int limit = 32 * 1024 * 1024;   // generated images arrive as base64 text
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream(); var chunk = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0) break;
            if (buffer.Length + read > limit) throw new AiProviderException(AiFailure.InvalidResponse, "The provider's answer is larger than AutoWeaver accepts.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    internal static string Trim(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    /// <summary>A model's JSON answer, tolerating a code fence around it (some providers add one).</summary>
    public static string ExtractJson(string text)
    {
        var t = text.Trim();
        if (t.StartsWith("```", StringComparison.Ordinal)) { var start = t.IndexOf('\n'); var end = t.LastIndexOf("```", StringComparison.Ordinal); if (start > 0 && end > start) t = t[(start + 1)..end].Trim(); }
        var open = t.IndexOf('{'); var close = t.LastIndexOf('}');
        return open >= 0 && close > open ? t[open..(close + 1)] : t;
    }
}

// ------------------------------------------------------------------------------------------------- adapters

/// <summary>OpenAI, Azure OpenAI and OpenAI-compatible servers (chat completions; structured outputs; vision; images).</summary>
internal sealed class OpenAiProvider(HttpClient http, string baseUrl, string key, string? azureVersion, bool structuredAsJsonSchema) : IAiProvider
{
    private string Name => azureVersion != null ? "Azure OpenAI" : baseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase) ? "OpenAI" : "The compatible server";
    public bool SupportsModelCatalog => azureVersion == null;
    public bool SupportsImages => true;
    public bool SupportsImageGeneration => true;

    private HttpRequestMessage Request(HttpMethod method, string path, JsonNode? body)
    {
        var url = azureVersion != null ? $"{baseUrl}/openai/deployments/{path}?api-version={Uri.EscapeDataString(azureVersion)}" : baseUrl + "/" + path;
        var request = new HttpRequestMessage(method, url);
        if (key.Length > 0) { if (azureVersion != null) request.Headers.Add("api-key", key); else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key); }
        if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    public async Task<List<AiModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        if (azureVersion != null) throw new AiProviderException(AiFailure.Unsupported, "Azure OpenAI deployments are not listed with an API key: type the deployment name.");
        using var doc = await AiProviders.SendAsync(http, Request(HttpMethod.Get, "models", null), Name, ct, 30);
        return doc.RootElement.GetProperty("data").EnumerateArray().Select(m => new AiModelInfo
        {
            Id = m.GetProperty("id").GetString() ?? "", DisplayName = m.GetProperty("id").GetString() ?? "",
            Created = m.TryGetProperty("created", out var c) && c.TryGetInt64(out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null,
            Notes = m.TryGetProperty("owned_by", out var o) ? "owned by " + o.GetString() : "",
        }).Where(m => m.Id.Length > 0).OrderByDescending(m => m.Created).ToList();
    }

    public async Task<AiResult> CompleteAsync(string model, AiRequest r, CancellationToken ct)
    {
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = r.User } };
        foreach (var image in r.Images ?? []) content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Bytes)}", ["detail"] = "auto" } });
        var body = new JsonObject
        {
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = r.System }, new JsonObject { ["role"] = "user", ["content"] = content } },
        };
        if (azureVersion == null) body["model"] = model;
        if (baseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase)) { body["store"] = false; body["max_completion_tokens"] = r.MaxOutputTokens ?? 1200; }
        else body["max_tokens"] = r.MaxOutputTokens ?? 1200;
        if (r.Schema != null && structuredAsJsonSchema)
            body["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = r.SchemaName ?? "response", ["strict"] = true, ["schema"] = r.Schema.DeepClone() } };
        using var doc = await AiProviders.SendAsync(http, Request(HttpMethod.Post, azureVersion != null ? $"{Uri.EscapeDataString(model)}/chat/completions" : "chat/completions", body), Name, ct);
        var choice = doc.RootElement.GetProperty("choices")[0];
        var message = choice.GetProperty("message");
        if (message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String) throw new AiProviderException(AiFailure.Refused, "The model declined this request.");
        if (choice.TryGetProperty("finish_reason", out var finish) && finish.GetString() == "length") throw new AiProviderException(AiFailure.InvalidResponse, "The answer was cut off at the output-token limit.");
        var text = message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
        var usage = doc.RootElement.TryGetProperty("usage", out var u) ? u : default;
        int Tokens(string name) => usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
        return new(text, doc.RootElement.TryGetProperty("model", out var m) ? m.GetString() ?? model : model, Tokens("prompt_tokens"), Tokens("completion_tokens"));
    }

    public async Task<byte[]> GenerateImageAsync(string model, string prompt, string size, CancellationToken ct)
    {
        var body = new JsonObject { ["prompt"] = prompt, ["size"] = size, ["n"] = 1 };
        if (azureVersion == null) body["model"] = model;
        using var doc = await AiProviders.SendAsync(http, Request(HttpMethod.Post, azureVersion != null ? $"{Uri.EscapeDataString(model)}/images/generations" : "images/generations", body), Name, ct, 180);
        var item = doc.RootElement.GetProperty("data")[0];
        if (item.TryGetProperty("b64_json", out var b64) && b64.ValueKind == JsonValueKind.String) return Convert.FromBase64String(b64.GetString()!);
        // A provider that answers with a link: AutoWeaver does not fetch arbitrary URLs from a model answer.
        throw new AiProviderException(AiFailure.Unsupported, "The provider returned an image link instead of the image itself; AutoWeaver only accepts the image data.");
    }

    public void Dispose() => http.Dispose();
}

/// <summary>
/// Anthropic Messages API (anthropic-version 2023-06-01). Structured answers use JSON outputs (output_config.format) on
/// current models, which reject a forced tool_choice, and a forced tool call on older ones. Tool sessions are native:
/// each assistant response is appended unchanged (thinking blocks included, which the API requires), all tool results
/// go back in one user message, and every tool_use gets a result.
/// </summary>
internal sealed class AnthropicProvider(HttpClient http, string key) : IAiProvider, IAiToolProvider
{
    private HttpClient Http => http;
    public bool SupportsModelCatalog => true;
    public bool SupportsImages => true;
    public bool SupportsImageGeneration => false;

    /// <summary>
    /// Models with JSON outputs and strict tools (Claude Fable, Mythos, Opus 5.x and 4.8, Sonnet 5.x, Haiku 5.x and 4.5).
    /// Fable 5.1/5.2, Mythos 5.1/5.2, Opus 5.5 and Sonnet 5.5 reject a forced tool_choice, so they need this path.
    /// </summary>
    internal static bool UsesJsonOutputs(string model) =>
        System.Text.RegularExpressions.Regex.IsMatch(model, @"^claude-(fable|mythos|opus-5|sonnet-5|haiku-5|opus-4-8|haiku-4-5)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Models that think when no thinking setting is sent (Fable, Mythos, Opus 5.x, Sonnet 5.x, Haiku 5.x): thinking
    /// tokens count toward max_tokens, so a small cap would cut answers off. Opus 4.8 and Haiku 4.5 do not think unless
    /// asked, so their requested cap stands.
    /// </summary>
    internal static int OutputCap(string model, int requested) =>
        System.Text.RegularExpressions.Regex.IsMatch(model, @"^claude-(fable|mythos|opus-5|sonnet-5|haiku-5)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? Math.Max(requested, 16000) : requested;

    private HttpRequestMessage Request(HttpMethod method, string path, JsonNode? body)
    {
        var request = new HttpRequestMessage(method, "https://api.anthropic.com/v1/" + path);
        request.Headers.Add("x-api-key", key);
        request.Headers.Add("anthropic-version", "2023-06-01");
        if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    public async Task<List<AiModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        // Raw HTTP pages itself (has_more / last_id → after_id); bounded to 10 pages.
        var list = new List<AiModelInfo>(); string? after = null;
        for (var page = 0; page < 10; page++)
        {
            using var doc = await AiProviders.SendAsync(http, Request(HttpMethod.Get, "models?limit=100" + (after != null ? "&after_id=" + Uri.EscapeDataString(after) : ""), null), "Anthropic", ct, 30);
            list.AddRange(doc.RootElement.GetProperty("data").EnumerateArray().Select(m => new AiModelInfo
            {
                Id = m.GetProperty("id").GetString() ?? "", DisplayName = m.TryGetProperty("display_name", out var d) ? d.GetString() ?? "" : "",
                Created = m.TryGetProperty("created_at", out var c) && DateTimeOffset.TryParse(c.GetString(), out var at) ? at : null,
            }));
            if (!(doc.RootElement.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True && doc.RootElement.TryGetProperty("last_id", out var last) && last.GetString() is { Length: > 0 } next)) break;
            after = next;
        }
        return list.Where(m => m.Id.Length > 0).GroupBy(m => m.Id).Select(g => g.First()).OrderByDescending(m => m.Created).ToList();
    }

    private static JsonArray UserContent(string text, IReadOnlyList<AiImage>? images)
    {
        var content = new JsonArray();
        foreach (var image in images ?? []) content.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = image.MediaType, ["data"] = Convert.ToBase64String(image.Bytes) } });
        content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        return content;
    }

    /// <summary>Stop reasons that mean the answer cannot be used: a refusal, or output cut off (max_tokens, or the context window).</summary>
    private static void CheckStop(JsonElement root)
    {
        var stop = root.TryGetProperty("stop_reason", out var s) ? s.GetString() : null;
        if (stop == "max_tokens") throw new AiProviderException(AiFailure.InvalidResponse, "The answer was cut off at the output-token limit.");
        if (stop == "model_context_window_exceeded") throw new AiProviderException(AiFailure.ContextTooLong, "The answer was cut off: the conversation filled the model's context window.");
        if (stop == "refusal")
        {
            var category = root.TryGetProperty("stop_details", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            throw new AiProviderException(AiFailure.Refused, "Claude declined this request" + (category != null ? $" (category: {category})" : "") + ".");
        }
    }

    private static (int Input, int Output) Usage(JsonElement root)
    {
        var usage = root.TryGetProperty("usage", out var u) ? u : default;
        int Tokens(string name) => usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
        // Cached input is part of the prompt too: counted in full, so the cost meter stops early, never late.
        return (Tokens("input_tokens") + Tokens("cache_read_input_tokens") + Tokens("cache_creation_input_tokens"), Tokens("output_tokens"));
    }

    public async Task<AiResult> CompleteAsync(string model, AiRequest r, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model, ["max_tokens"] = OutputCap(model, r.MaxOutputTokens ?? 1200), ["system"] = r.System,
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = UserContent(r.User, r.Images) } },
        };
        if (r.Schema != null && UsesJsonOutputs(model))
            body["output_config"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = r.Schema.DeepClone() } };
        else if (r.Schema != null)
        {
            body["tools"] = new JsonArray { new JsonObject { ["name"] = r.SchemaName ?? "respond", ["description"] = "Return the answer in this structure.", ["input_schema"] = r.Schema.DeepClone() } };
            body["tool_choice"] = new JsonObject { ["type"] = "tool", ["name"] = r.SchemaName ?? "respond" };
        }
        using var doc = await AiProviders.SendAsync(http, Request(HttpMethod.Post, "messages", body), "Anthropic", ct);
        var root = doc.RootElement;
        CheckStop(root);
        string text = "";
        foreach (var block in root.GetProperty("content").EnumerateArray())
        {
            var type = block.GetProperty("type").GetString();
            if (type == "tool_use") { text = block.GetProperty("input").GetRawText(); break; }
            if (type == "text") text += block.GetProperty("text").GetString();
        }
        var (input, output) = Usage(root);
        return new(text, root.TryGetProperty("model", out var m) ? m.GetString() ?? model : model, input, output);
    }

    public Task<byte[]> GenerateImageAsync(string model, string prompt, string size, CancellationToken ct) =>
        throw new AiProviderException(AiFailure.Unsupported, "Anthropic models do not generate images.");

    public IAiToolSession StartSession(string model, string instructions, IReadOnlyList<AiTool> tools, int maxOutputTokens) => new Session(this, model, instructions, tools, maxOutputTokens);

    public void Dispose() => http.Dispose();

    /// <summary>A stateless multi-turn tool session: the full history is resent each turn (prompt caching keeps that cheap).</summary>
    private sealed class Session(AnthropicProvider owner, string model, string instructions, IReadOnlyList<AiTool> tools, int maxOutputTokens) : IAiToolSession
    {
        private readonly JsonArray _messages = new();
        private readonly JsonArray _results = new();
        private readonly JsonArray _pendingUser = new();
        private readonly List<string> _open = new();
        public string Kind => "native";

        public void AddUser(string text, IReadOnlyList<AiImage>? images = null)
        {
            foreach (var block in UserContent(text, images)) _pendingUser.Add(block!.DeepClone());
        }

        public void AddToolResult(AiToolCall call, string output)
        {
            if (!_open.Remove(call.CallId)) throw new InvalidOperationException("That tool call is not waiting for a result.");
            _results.Add(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = call.CallId, ["content"] = output });
        }

        public async Task<AiTurn> NextAsync(CancellationToken ct)
        {
            // Every tool_use needs a tool_result in the next user message; one the caller did not run is answered as not run.
            foreach (var id in _open) _results.Add(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = "Not run: AutoWeaver carries out one action at a time. Ask again if it is still needed.", ["is_error"] = true });
            _open.Clear();
            // One user message, tool results first. New text and images that arrive with results go INSIDE the last
            // result (a tool_result's content may hold text and image blocks): text after tool_result blocks can make
            // the model end its turn empty (platform.claude.com/docs/en/build-with-claude/handling-stop-reasons).
            var content = new JsonArray();
            foreach (var block in _results) content.Add(block!.DeepClone());
            if (content.Count > 0 && _pendingUser.Count > 0)
            {
                var last = content[^1]!.AsObject();
                var inner = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = last["content"] is JsonValue v ? v.GetValue<string>() : "" } };
                if (last["content"] is JsonArray already) { inner.Clear(); foreach (var b in already) inner.Add(b!.DeepClone()); }
                foreach (var block in _pendingUser) inner.Add(block!.DeepClone());
                last["content"] = inner;
            }
            else foreach (var block in _pendingUser) content.Add(block!.DeepClone());
            _results.Clear(); _pendingUser.Clear();
            if (content.Count > 0) _messages.Add(new JsonObject { ["role"] = "user", ["content"] = content });
            if (_messages.Count == 0) throw new InvalidOperationException("The session has no message to answer yet.");
            var strict = UsesJsonOutputs(model);
            var toolList = new JsonArray();
            foreach (var t in tools)
            {
                var tool = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = t.Parameters.DeepClone() };
                if (strict) tool["strict"] = true;
                toolList.Add(tool);
            }
            var body = new JsonObject
            {
                ["model"] = model, ["max_tokens"] = OutputCap(model, maxOutputTokens), ["system"] = instructions,
                ["tools"] = toolList,
                // auto (forced choices are rejected by current models); one action per turn, validated against the page it was meant for.
                ["tool_choice"] = new JsonObject { ["type"] = "auto", ["disable_parallel_tool_use"] = true },
                ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
                ["messages"] = _messages.DeepClone(),
            };
            using var doc = await AiProviders.SendAsync(owner.Http, owner.Request(HttpMethod.Post, "messages", body), "Anthropic", ct);
            var root = doc.RootElement;
            var stop = root.TryGetProperty("stop_reason", out var s) ? s.GetString() : null;
            var blocks = root.GetProperty("content");
            var calls = new List<AiToolCall>();
            var text = new StringBuilder();
            foreach (var block in blocks.EnumerateArray())
            {
                var type = block.GetProperty("type").GetString();
                if (type == "text") text.Append(block.GetProperty("text").GetString());
                else if (type == "tool_use") calls.Add(new AiToolCall(block.GetProperty("id").GetString() ?? "", block.GetProperty("name").GetString() ?? "", block.GetProperty("input").GetRawText()));
            }
            // A cut-off turn may hold a partial tool call: it is never run.
            if (stop is "max_tokens" or "refusal" or "model_context_window_exceeded") CheckStop(root);
            // The assistant turn joins the history exactly as returned (thinking blocks must come back unchanged).
            _messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = JsonNode.Parse(blocks.GetRawText()) });
            foreach (var call in calls) _open.Add(call.CallId);
            var (input, output) = Usage(root);
            return new(text.ToString(), calls, root.TryGetProperty("model", out var m) ? m.GetString() ?? model : model, input, output);
        }
    }
}

/// <summary>Google Gemini API (generateContent; JSON schema answers; images as inline data).</summary>
internal sealed class GeminiProvider(HttpClient http, string key) : IAiProvider
{
    public bool SupportsModelCatalog => true;
    public bool SupportsImages => true;
    public bool SupportsImageGeneration => false;

    private HttpRequestMessage Request(HttpMethod method, string path, JsonNode? body)
    {
        var request = new HttpRequestMessage(method, "https://generativelanguage.googleapis.com/v1beta/" + path);
        request.Headers.Add("x-goog-api-key", key);   // the key in a header, never in the URL
        if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    public async Task<List<AiModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        using var doc = await AiProviders.SendAsync(http, Request(HttpMethod.Get, "models?pageSize=200", null), "Gemini", ct, 30);
        return doc.RootElement.GetProperty("models").EnumerateArray()
            .Where(m => m.TryGetProperty("supportedGenerationMethods", out var g) && g.EnumerateArray().Any(x => x.GetString() == "generateContent"))
            .Select(m => new AiModelInfo
            {
                Id = (m.GetProperty("name").GetString() ?? "").Replace("models/", "", StringComparison.Ordinal),
                DisplayName = m.TryGetProperty("displayName", out var d) ? d.GetString() ?? "" : "",
                InputTokenLimit = m.TryGetProperty("inputTokenLimit", out var i) && i.TryGetInt32(out var iv) ? iv : null,
                OutputTokenLimit = m.TryGetProperty("outputTokenLimit", out var o) && o.TryGetInt32(out var ov) ? ov : null,
                Notes = m.TryGetProperty("description", out var desc) ? AiProviders.Trim(desc.GetString() ?? "", 120) : "",
            }).Where(m => m.Id.Length > 0).ToList();
    }

    public async Task<AiResult> CompleteAsync(string model, AiRequest r, CancellationToken ct)
    {
        var parts = new JsonArray { new JsonObject { ["text"] = r.User } };
        foreach (var image in r.Images ?? []) parts.Add(new JsonObject { ["inline_data"] = new JsonObject { ["mime_type"] = image.MediaType, ["data"] = Convert.ToBase64String(image.Bytes) } });
        var config = new JsonObject { ["maxOutputTokens"] = r.MaxOutputTokens ?? 1200 };
        if (r.Schema != null) config["responseMimeType"] = "application/json";
        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray { new JsonObject { ["text"] = r.System + (r.Schema != null ? "\nAnswer with JSON matching this schema exactly: " + r.Schema.ToJsonString() : "") } } },
            ["contents"] = new JsonArray { new JsonObject { ["role"] = "user", ["parts"] = parts } },
            ["generationConfig"] = config,
        };
        using var doc = await AiProviders.SendAsync(http, Request(HttpMethod.Post, $"models/{Uri.EscapeDataString(model)}:generateContent", body), "Gemini", ct);
        var root = doc.RootElement;
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0) throw new AiProviderException(AiFailure.Refused, "Gemini returned no answer (it may have been blocked by its safety settings).");
        var candidate = candidates[0];
        if (candidate.TryGetProperty("finishReason", out var finish) && finish.GetString() == "MAX_TOKENS") throw new AiProviderException(AiFailure.InvalidResponse, "The answer was cut off at the output-token limit.");
        var text = string.Concat(candidate.GetProperty("content").GetProperty("parts").EnumerateArray().Where(p => p.TryGetProperty("text", out _)).Select(p => p.GetProperty("text").GetString()));
        var usage = root.TryGetProperty("usageMetadata", out var u) ? u : default;
        int Tokens(string name) => usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
        return new(text, model, Tokens("promptTokenCount"), Tokens("candidatesTokenCount"));
    }

    public Task<byte[]> GenerateImageAsync(string model, string prompt, string size, CancellationToken ct) =>
        throw new AiProviderException(AiFailure.Unsupported, "Image generation is not available through this Gemini connection in AutoWeaver yet.");

    public void Dispose() => http.Dispose();
}

// ------------------------------------------------------------------------------------------------- verification and catalog

public static class AiAgentVerifier
{
    /// <summary>A 64×64 PNG with a pure red square, for the vision test.</summary>
    internal static byte[] RedSquarePng()
    {
        var pixels = new byte[64 * 64 * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 0; pixels[i + 1] = 0; pixels[i + 2] = 230; pixels[i + 3] = 255; }
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(64, 64, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 64 * 4);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream(); encoder.Save(stream); return stream.ToArray();
    }

    /// <summary>
    /// The staged connection test: credentials, catalog, model access and test inference, structured output, vision,
    /// action planning and (only when asked, as it can cost money) image generation. Results replace "Connected".
    /// </summary>
    public static async Task<List<AiCheck>> VerifyAsync(AiAgent agent, Uri gateway, bool testImageGeneration, CancellationToken ct, HttpMessageHandler? handlerForTests = null)
    {
        var checks = new List<AiCheck>();
        var caps = new AiCapabilities();
        checks.Add(new("Credentials configured", agent.Provider == "chatgpt-account" ? (ChatGptSignIn.SignedIn(agent) ? "passed (signed in to ChatGPT)" : "failed: not signed in to ChatGPT")
            : agent.ProtectedKey.Length > 0 || agent.Provider == "openai-compatible" ? "passed" : "failed: no API key"));
        if (!checks[^1].Outcome.StartsWith("passed", StringComparison.Ordinal)) { agent.LastChecks = checks; return checks; }
        using var provider = AiProviders.Create(agent, gateway, handlerForTests);
        if (provider.SupportsModelCatalog)
        {
            try
            {
                var models = await provider.ListModelsAsync(ct);
                agent.Catalog = models; agent.CatalogFetchedAt = DateTimeOffset.UtcNow; agent.CatalogError = "";
                checks.Add(new("Authentication verified", "passed"));
                checks.Add(new("Model catalog available", $"passed ({models.Count} models)"));
                if (agent.Model.Length > 0 && models.Count > 0 && models.All(m => m.Id != agent.Model)) checks.Add(new("Selected model listed", $"failed: '{agent.Model}' is not in this account's catalog"));
            }
            catch (AiProviderException ex) { checks.Add(new("Authentication and model catalog", "failed: " + ex.Message)); agent.CatalogError = ex.Message; if (ex.Kind is AiFailure.Authentication or AiFailure.Network or AiFailure.Timeout) { agent.LastChecks = checks; return checks; } }
        }
        else checks.Add(new("Model catalog available", "not supported by this provider (type the model or deployment name)"));
        var model = agent.Model;
        if (model.Length == 0) { checks.Add(new("Selected model accessible", "failed: choose a model first")); agent.LastChecks = checks; return checks; }
        async Task<AiCheck> Try(string name, Func<Task<string>> test)
        {
            try { return new(name, await test()); }
            catch (AiProviderException ex) { return new(name, (ex.Kind == AiFailure.Unsupported ? "not supported: " : "failed: ") + ex.Message); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return new(name, "failed: unexpected answer (" + ex.GetType().Name + ")"); }
        }
        var text = await Try("Selected model accessible and test inference", async () =>
        {
            var r = await provider.CompleteAsync(model, new AiRequest("Answer with exactly one word.", "Reply with the word READY.", MaxOutputTokens: 200), ct);
            return r.Text.Contains("READY", StringComparison.OrdinalIgnoreCase) ? $"passed ({r.Model})" : "failed: the model answered something else";
        });
        checks.Add(text); caps.Text = text.Outcome.StartsWith("passed");
        if (caps.Text == true)
        {
            var schema = JsonNode.Parse("""{"type":"object","properties":{"colour":{"type":"string"},"count":{"type":"integer"}},"required":["colour","count"],"additionalProperties":false}""")!.AsObject();
            var structured = await Try("Structured output", async () =>
            {
                var r = await provider.CompleteAsync(model, new AiRequest("Return the requested JSON.", "Return colour \"blue\" and count 3.", SchemaName: "probe", Schema: schema, MaxOutputTokens: 300), ct);
                using var doc = JsonDocument.Parse(AiProviders.ExtractJson(r.Text));
                return doc.RootElement.GetProperty("colour").GetString() == "blue" && doc.RootElement.GetProperty("count").GetInt32() == 3 ? "passed" : "failed: the structure did not match";
            });
            checks.Add(structured); caps.StructuredOutput = structured.Outcome.StartsWith("passed");
            var vision = await Try("Vision (reads an image)", async () =>
            {
                if (!provider.SupportsImages) throw new AiProviderException(AiFailure.Unsupported, "this adapter cannot send images");
                var r = await provider.CompleteAsync(model, new AiRequest("Answer with one word.", "What colour is this square? Answer red, green or blue.", [new AiImage(RedSquarePng(), "image/png")], MaxOutputTokens: 200), ct);
                return r.Text.Contains("red", StringComparison.OrdinalIgnoreCase) ? "passed" : "failed: the image was not read correctly";
            });
            checks.Add(vision); caps.Vision = vision.Outcome.StartsWith("passed");
            var planning = await Try("Action planning (picks a control from a list)", async () =>
            {
                var r = await provider.CompleteAsync(model, new AiRequest(AiRecoveryPrompt.System, AiRecoveryPrompt.ProbeContext, SchemaName: "recovery_decision", Schema: AiRecoveryPrompt.ResponseSchema(), MaxOutputTokens: 600), ct);
                var decision = AiRecoveryPrompt.Parse(r.Text);
                return decision.Decision == "ACTION" && decision.ElementId == "E002" && decision.ActionType == "click" ? "passed" : $"failed: chose {decision.Decision} {decision.ActionType} {decision.ElementId}";
            });
            checks.Add(planning); caps.ActionPlanning = planning.Outcome.StartsWith("passed");
        }
        if (testImageGeneration && agent.ImageModel.Length > 0)
        {
            var image = await Try("Image generation", async () =>
            {
                var bytes = await provider.GenerateImageAsync(agent.ImageModel, "A plain purple square on a white background.", "1024x1024", ct);
                return bytes.Length > 100 ? $"passed ({bytes.Length / 1024} KB)" : "failed: empty image";
            });
            checks.Add(image); caps.ImageGeneration = image.Outcome.StartsWith("passed");
        }
        else checks.Add(new("Image generation", agent.ImageModel.Length == 0 ? "not tested (no image model chosen)" : "not tested (tick \"include image generation\"; it can cost money)"));
        agent.Capabilities = caps; agent.LastChecks = checks; agent.LastTestedAt = DateTimeOffset.UtcNow;
        if (caps.Text == true && caps.StructuredOutput == true) agent.VerifiedModel = model;
        return checks;
    }

    /// <summary>
    /// "Latest compatible": the newest catalog model that is newer than the verified one AND passes the connection test
    /// becomes the model; otherwise the verified model is kept (the workflow's behaviour never changes unverified).
    /// </summary>
    internal static bool NotAChatModel(string id) => System.Text.RegularExpressions.Regex.IsMatch(id,
        "embed|tts|whisper|transcri|dall-e|moderation|audio|realtime|speech|search|image|sora|davinci|babbage", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static async Task<string> RefreshLatestAsync(AiAgent agent, Uri gateway, CancellationToken ct, HttpMessageHandler? handlerForTests = null)
    {
        if (agent.ModelChoice != "latest") return "The model is chosen by hand; nothing changed.";
        using var provider = AiProviders.Create(agent, gateway, handlerForTests);
        if (!provider.SupportsModelCatalog) return "This provider has no model catalog; nothing changed.";
        var models = await provider.ListModelsAsync(ct);
        agent.Catalog = models; agent.CatalogFetchedAt = DateTimeOffset.UtcNow;
        var current = models.FirstOrDefault(m => m.Id == agent.VerifiedModel);
        // Candidates: newer than the verified model and not a catalog entry that is plainly another kind of service
        // (embeddings, speech, moderation…). Whether a candidate really works is decided by the test, never the name.
        var candidates = models.Where(m => m.Created != null && (current?.Created == null || m.Created > current.Created) && m.Id != agent.VerifiedModel && !NotAChatModel(m.Id))
            .OrderByDescending(m => m.Created).Take(3).ToList();
        if (candidates.Count == 0) return $"'{agent.EffectiveModel}' is still the newest compatible model.";
        var previous = agent.Model; var previousVerified = agent.VerifiedModel; var previousCaps = agent.Capabilities; var previousChecks = agent.LastChecks;
        var failures = new List<string>();
        foreach (var newer in candidates)
        {
            agent.Model = newer.Id;
            var checks = await VerifyAsync(agent, gateway, testImageGeneration: false, ct, handlerForTests);
            if (agent.VerifiedModel == newer.Id) { agent.ModelChoice = "latest"; return $"Switched to '{newer.Id}' after it passed the connection test (previously '{previousVerified}')."; }
            failures.Add($"'{newer.Id}' ({string.Join("; ", checks.Where(c => c.Outcome.StartsWith("failed")).Select(c => c.Name))})");
        }
        agent.Model = previous; agent.VerifiedModel = previousVerified; agent.Capabilities = previousCaps; agent.LastChecks = previousChecks;
        return $"newer models did not pass the test: {string.Join(", ", failures)}; '{previousVerified}' is kept.";
    }
}
