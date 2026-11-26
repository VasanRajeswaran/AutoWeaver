using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoWeaver.Services;

/// <summary>
/// Unit checks for AI Completion Agents that need no browser: the answer parser, provider requests and error mapping,
/// the staged connection test and "latest compatible" switching (against a fake provider handler, so nothing leaves
/// this computer), key storage, settings validation and the usage ledger. Part of --ai-recovery-check.
/// </summary>
public static class AiUnitChecks
{
    /// <summary>A stand-in provider endpoint. Records every request (method, URL, headers, body) for assertions.</summary>
    internal sealed class FakeProvider : HttpMessageHandler
    {
        public readonly List<(string Method, string Url, Dictionary<string, string> Headers, string Body)> Requests = new();
        public Func<string, string, string, (HttpStatusCode, string)>? Override;   // (method, url, body) → answer, or null for the default
        public List<(string Id, long Created)> Models = [("gpt-test-1", 1_700_000_000)];
        public HashSet<string> Broken = new();
        public bool Unreachable;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var url = request.RequestUri!.ToString();
            lock (Requests) Requests.Add((request.Method.Method, url, headers, body));
            if (Unreachable) throw new HttpRequestException("connection refused");
            var (status, text) = Override?.Invoke(request.Method.Method, url, body) is { } custom && custom.Item2 != null ? custom : Default(request.Method.Method, url, body);
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }

        private (HttpStatusCode, string) Default(string method, string url, string body)
        {
            if (method == "GET" && url.EndsWith("/models", StringComparison.Ordinal))
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new { data = Models.Select(m => new { id = m.Id, created = m.Created, owned_by = "test" }) }));
            if (method == "POST" && url.EndsWith("/chat/completions", StringComparison.Ordinal))
            {
                var request = JsonNode.Parse(body)!;
                var model = request["model"]?.GetValue<string>() ?? "";
                if (Broken.Contains(model)) return (HttpStatusCode.NotFound, """{"error":{"message":"The model does not exist or you do not have access to it."}}""");
                var user = request["messages"]![1]!["content"]!.AsArray();
                var text = user[0]!["text"]!.GetValue<string>();
                var schema = request["response_format"]?["json_schema"]?["name"]?.GetValue<string>();
                var answer = schema switch
                {
                    "probe" => """{"colour":"blue","count":3}""",
                    "recovery_decision" => """{"decision":"ACTION","action":{"type":"click","element_id":"E002","value":null},"reason":"Next continues the survey","expected_result":"question 2","confidence":0.9,"requires_approval":false}""",
                    _ when user.Count > 1 => "Red.",
                    _ when text.Contains("READY", StringComparison.Ordinal) => "READY",
                    _ => "ok",
                };
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new { model, choices = new[] { new { finish_reason = "stop", message = new { content = answer } } }, usage = new { prompt_tokens = 12, completion_tokens = 3 } }));
            }
            if (method == "POST" && url.EndsWith("/responses", StringComparison.Ordinal))
            {
                var request = JsonNode.Parse(body)!;
                var model = request["model"]?.GetValue<string>() ?? "";
                if (Broken.Contains(model)) return (HttpStatusCode.NotFound, """{"error":{"message":"The model does not exist or you do not have access to it."}}""");
                var user = request["input"]![0]!["content"]!.AsArray();
                var text = user[0]!["text"]!.GetValue<string>();
                var schema = request["text"]?["format"]?["name"]?.GetValue<string>();
                var answer = schema switch
                {
                    "probe" => """{"colour":"blue","count":3}""",
                    "recovery_decision" => """{"decision":"ACTION","action":{"type":"click","element_id":"E002","value":null},"reason":"Next continues the survey","expected_result":"question 2","confidence":0.9,"requires_approval":false}""",
                    _ when user.Count > 1 => "Red.",
                    _ when text.Contains("READY", StringComparison.Ordinal) => "READY",
                    _ => "ok",
                };
                return (HttpStatusCode.OK, ResponsesAnswer(model, answer, request["stream"]?.GetValue<bool>() == true));
            }
            return (HttpStatusCode.NotFound, """{"error":{"message":"unknown path"}}""");
        }

        /// <summary>A Responses API answer, as JSON or as a server-sent event stream with two text deltas.</summary>
        internal static string ResponsesAnswer(string model, string text, bool stream, JsonArray? extraItems = null)
        {
            var output = new JsonArray();
            foreach (var item in extraItems ?? []) output.Add(item!.DeepClone());
            if (text.Length > 0) output.Add(new JsonObject { ["type"] = "message", ["id"] = "msg_1", ["status"] = "completed", ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text }) });
            var response = new JsonObject { ["id"] = "resp_1", ["model"] = model, ["status"] = "completed", ["output"] = output, ["usage"] = new JsonObject { ["input_tokens"] = 12, ["output_tokens"] = 3 } };
            if (!stream) return response.ToJsonString();
            var half = text.Length / 2;
            return $"event: response.created\ndata: {{\"type\":\"response.created\"}}\n\n"
                + $"event: response.output_text.delta\ndata: {new JsonObject { ["type"] = "response.output_text.delta", ["delta"] = text[..half] }.ToJsonString()}\n\n"
                + $"event: response.output_text.delta\ndata: {new JsonObject { ["type"] = "response.output_text.delta", ["delta"] = text[half..] }.ToJsonString()}\n\n"
                + $"event: response.completed\ndata: {new JsonObject { ["type"] = "response.completed", ["response"] = response }.ToJsonString()}\n\n";
        }
    }

    /// <summary>A stand-in model that answers "Generated: " + the first input (or the instructions) and records what it was sent.</summary>
    internal sealed class EchoProvider : IAiProvider
    {
        public readonly List<string> Users = new();
        public bool SupportsModelCatalog => false; public bool SupportsImages => true; public bool SupportsImageGeneration => false;
        public Task<List<AiModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult(new List<AiModelInfo>());
        public Task<AiResult> CompleteAsync(string model, AiRequest request, CancellationToken ct)
        {
            lock (Users) Users.Add(request.User);
            var input = System.Text.RegularExpressions.Regex.Match(request.User, "<input name=\"[^\"]+\">\n(.*?)\n</input>", System.Text.RegularExpressions.RegexOptions.Singleline);
            return Task.FromResult(new AiResult("Generated: " + (input.Success ? input.Groups[1].Value : "text"), model, 10, 5));
        }
        public Task<byte[]> GenerateImageAsync(string model, string prompt, string size, CancellationToken ct) => throw new AiProviderException(AiFailure.Unsupported, "no images");
        public void Dispose() { }
    }

    /// <summary>A stand-in for OpenAI's sign-in service and the plan-usage API (discovery, JWKS, token, revocation, models, responses).</summary>
    internal sealed class FakeChatGpt : HttpMessageHandler
    {
        public readonly System.Security.Cryptography.RSA Key = System.Security.Cryptography.RSA.Create(2048);
        public const string Issuer = "https://auth.chatgpt.test", Api = "https://api.chatgpt.test/v1";
        public string Nonce = "", Challenge = "", ClientId = "oaiapp_unit123", AccessToken = "plan-access-1", RefreshToken = "plan-refresh-1";
        public bool ForgeSignature; public int Refreshes; public bool Revoked;
        public readonly List<(string Url, Dictionary<string, string> Form, string Authorization)> Calls = new();
        private string Jwt(object payload)
        {
            var head = ChatGptSignIn.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", kid = "k1", typ = "JWT" })) + "." + ChatGptSignIn.Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
            var signature = Key.SignData(Encoding.ASCII.GetBytes(head), System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            if (ForgeSignature) signature[5] ^= 0xFF;
            return head + "." + ChatGptSignIn.Base64Url(signature);
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var form = body.Contains('=') && !body.StartsWith("{") ? body.Split('&').Select(x => x.Split('=', 2)).ToDictionary(x => Uri.UnescapeDataString(x[0]), x => Uri.UnescapeDataString(x[1].Replace('+', ' '))) : new();
            lock (Calls) Calls.Add((url, form, request.Headers.Authorization?.ToString() ?? ""));
            HttpResponseMessage Json(object o, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(o is string t ? t : JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
            if (url == Issuer + "/.well-known/openid-configuration") return Json(new { issuer = Issuer, jwks_uri = Issuer + "/jwks", revocation_endpoint = Issuer + "/oauth/revoke" });
            if (url == Issuer + "/jwks") { var k = Key.ExportParameters(false); return Json(new { keys = new[] { new { kty = "RSA", kid = "k1", alg = "RS256", n = ChatGptSignIn.Base64Url(k.Modulus!), e = ChatGptSignIn.Base64Url(k.Exponent!) } } }); }
            if (url == Issuer + "/oauth/revoke") { Revoked = form.GetValueOrDefault("token") == RefreshToken && form.GetValueOrDefault("client_id") == ClientId; return new(HttpStatusCode.OK); }
            if (url == Issuer + "/api/accounts/oauth/token")
            {
                if (form.GetValueOrDefault("client_id") != ClientId || form.GetValueOrDefault("resource") != ChatGptSignIn.Resource) return Json("{\"error\":\"invalid_client\"}", HttpStatusCode.BadRequest);
                if (form.GetValueOrDefault("grant_type") == "authorization_code")
                {
                    if (ChatGptSignIn.Challenge(form.GetValueOrDefault("code_verifier") ?? "") != Challenge || form.GetValueOrDefault("code") != "code-1") return Json("{\"error\":\"invalid_grant\"}", HttpStatusCode.BadRequest);
                    return Json(new { access_token = AccessToken, refresh_token = RefreshToken, id_token = Jwt(new { iss = Issuer, aud = ClientId, sub = "user-1", email = "owner@example.test", nonce = Nonce, exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() }), token_type = "Bearer", expires_in = 3600, scope = ChatGptSignIn.Scopes });
                }
                if (form.GetValueOrDefault("grant_type") == "refresh_token")
                {
                    if (form.GetValueOrDefault("refresh_token") != RefreshToken || form.ContainsKey("scope")) return Json("{\"error\":\"refresh_token_reused\"}", HttpStatusCode.BadRequest);
                    Refreshes++; AccessToken = "plan-access-" + (Refreshes + 1); RefreshToken = "plan-refresh-" + (Refreshes + 1);
                    return Json(new { access_token = AccessToken, refresh_token = RefreshToken, token_type = "Bearer", expires_in = 3600, scope = ChatGptSignIn.Scopes });
                }
            }
            if (url == Api + "/models") return Json("{\"models\":[{\"slug\":\"gpt-plan-1\",\"title\":\"Plan model\",\"visibility\":\"list\"},{\"slug\":\"internal-x\",\"visibility\":\"hidden\"}]}");
            if (url == Api + "/responses")
            {
                if (request.Headers.Authorization?.Parameter != AccessToken) return Json("{\"error\":{\"message\":\"bad token\"}}", HttpStatusCode.Unauthorized);
                var sent = JsonNode.Parse(body)!;
                if (sent["stream"]?.GetValue<bool>() != true || sent["max_output_tokens"] != null || sent["store"]?.GetValue<bool>() != false) return Json("{\"error\":{\"message\":\"plan usage needs stream:true, store:false and no max_output_tokens\"}}", HttpStatusCode.BadRequest);
                return new(HttpStatusCode.OK) { Content = new StringContent(FakeProvider.ResponsesAnswer("gpt-plan-1", "READY", true), Encoding.UTF8, "text/event-stream") };
            }
            return Json("{\"error\":\"not found\"}", HttpStatusCode.NotFound);
        }
    }

    public static async Task RunAsync(Func<string, Func<Task<(bool, string)>>, Task> check, string root)
    {
        Directory.CreateDirectory(root);
        var gateway = new Uri("http://127.0.0.1:9");   // never used: the fake handler answers
        AiAgent Agent(string provider = "openai", string model = "gpt-test-1")
        {
            var agent = new AiAgent { Name = "Unit " + provider, Provider = provider, Model = model, Endpoint = provider is "azure-openai" ? "https://unit.openai.azure.com" : provider == "openai-compatible" ? "http://127.0.0.1:11434/v1" : "" };
            AiAgentStore.SetKey(agent, "sk-unit-secret-key-9876");
            return agent;
        }

        await check("Answer parser: valid decisions are accepted; unknown decisions, malformed element ids and template values are rejected; a code fence is tolerated", () =>
        {
            var ok = AiRecoveryPrompt.Parse("```json\n" + """{"decision":"ACTION","action":{"type":"fill","element_id":"E004","value":"@recorded:abc"},"reason":"r","expected_result":"e","confidence":1.4,"requires_approval":false}""" + "\n```");
            var rejected = new[]
            {
                """{"decision":"RUN_SCRIPT","action":{"type":"click","element_id":"E001","value":null},"reason":"","expected_result":"","confidence":1,"requires_approval":false}""",
                """{"decision":"ACTION","action":{"type":"click","element_id":"#submit","value":null},"reason":"","expected_result":"","confidence":1,"requires_approval":false}""",
                """{"decision":"ACTION","action":{"type":"fill","element_id":"E001","value":"{{password}}"},"reason":"","expected_result":"","confidence":1,"requires_approval":false}""",
                """{"decision":"ACTION","action":{"type":"evaluate","element_id":"E001","value":"alert(1)"},"reason":"","expected_result":"","confidence":1,"requires_approval":false}""",
                "I think you should click Next.",
            }.Count(text => { try { AiRecoveryPrompt.Parse(text); return false; } catch (AiProviderException e) { return e.Kind == AiFailure.InvalidResponse; } });
            return Task.FromResult((ok.Decision == "ACTION" && ok.ElementId == "E004" && ok.Value == "@recorded:abc" && ok.Confidence == 1 && rejected == 5, $"accepted {ok.Decision} {ok.ActionType} {ok.ElementId} (confidence clamped to {ok.Confidence}); rejected {rejected}/5"));
        });

        await check("Responses API request (OpenAI's default): instructions, input_text + input_image, store:false, strict json_schema, max_output_tokens; text and usage read from the output items", async () =>
        {
            var fake = new FakeProvider();
            using var provider = AiProviders.Create(Agent(), gateway, fake);
            var schema = JsonNode.Parse("""{"type":"object","properties":{"colour":{"type":"string"},"count":{"type":"integer"}},"required":["colour","count"],"additionalProperties":false}""")!.AsObject();
            var r = await provider.CompleteAsync("gpt-test-1", new AiRequest("Return the JSON.", "colour blue, count 3", [new AiImage([1, 2, 3], "image/png")], "probe", schema, 300), CancellationToken.None);
            var sent = fake.Requests.Single(); var body = JsonNode.Parse(sent.Body)!;
            var ok = sent.Url == "https://api.openai.com/v1/responses" && body["store"]?.GetValue<bool>() == false && body["instructions"]?.GetValue<string>() == "Return the JSON."
                && body["input"]![0]!["content"]![0]!["type"]!.GetValue<string>() == "input_text" && body["input"]![0]!["content"]![1]!["image_url"]!.GetValue<string>().StartsWith("data:image/png;base64,")
                && body["text"]?["format"]?["strict"]?.GetValue<bool>() == true && body["max_output_tokens"]?.GetValue<int>() == 300 && body["stream"] == null
                && r.Text == """{"colour":"blue","count":3}""" && r.InputTokens == 12 && r.OutputTokens == 3 && sent.Headers.GetValueOrDefault("Authorization") == "Bearer sk-unit-secret-key-9876";
            return (ok, $"URL {sent.Url}; answer {r.Text}; tokens {r.InputTokens}/{r.OutputTokens}");
        });

        await check("Responses API streaming: text deltas arrive in order and the answer is taken from response.completed; a stream without it, or a usage-limit failure, is an error (never a partial answer)", async () =>
        {
            var fake = new FakeProvider();
            var agent = Agent(); agent.Stream = true;
            using var provider = (OpenAiResponsesProvider)AiProviders.Create(agent, gateway, fake);
            var deltas = new List<string>();
            var body = provider.Body("gpt-test-1", "s", new JsonArray { OpenAiResponsesProvider.UserItem("Reply with the word READY.", null) }, 200, null, null, null);
            var response = await provider.SendAsync(body, CancellationToken.None, deltas.Add);
            var text = OpenAiResponsesProvider.Read(response, "gpt-test-1").Text;
            fake.Override = (_, _, _) => (HttpStatusCode.OK, "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"REA\"}\n\n");
            var cut = ""; try { await provider.CompleteAsync("gpt-test-1", new AiRequest("s", "u"), CancellationToken.None); } catch (AiProviderException ex) { cut = ex.Kind + ": " + ex.Message; }
            fake.Override = (_, _, _) => (HttpStatusCode.OK, "event: response.failed\ndata: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"code\":\"subscription_sharing_usage_limit_exceeded\",\"message\":\"limit\"}}}\n\n");
            var limit = AiFailure.Network; try { await provider.CompleteAsync("gpt-test-1", new AiRequest("s", "u"), CancellationToken.None); } catch (AiProviderException ex) { limit = ex.Kind; }
            var streamed = JsonNode.Parse(fake.Requests[0].Body)!["stream"]?.GetValue<bool>() == true;
            var ok = streamed && text == "READY" && string.Concat(deltas) == "READY" && deltas.Count == 2 && cut.StartsWith("InvalidResponse") && limit == AiFailure.Quota;
            return (ok, $"stream requested {streamed}; deltas {string.Join("|", deltas)} → '{text}'; no completed event → {AiProviders.Trim(cut, 70)}; usage limit → {limit}");
        });

        await check("Responses API tool session: a function call, its result and the encrypted reasoning go back statelessly (store:false); one call at a time; results are required before the next turn", async () =>
        {
            var fake = new FakeProvider(); var turn = 0;
            fake.Override = (_, url, body) =>
            {
                if (!url.EndsWith("/responses")) return (HttpStatusCode.NotFound, "{}");
                turn++;
                var extra = turn == 1 ? new JsonArray(new JsonObject { ["type"] = "reasoning", ["id"] = "rs_1", ["encrypted_content"] = "enc-1", ["summary"] = new JsonArray() },
                    new JsonObject { ["type"] = "function_call", ["id"] = "fc_1", ["status"] = "completed", ["call_id"] = "call_1", ["name"] = "click", ["arguments"] = """{"element_id":"E002"}""" }) : null;
                return (HttpStatusCode.OK, FakeProvider.ResponsesAnswer("gpt-test-1", turn == 1 ? "" : "Done: I clicked Next.", false, extra));
            };
            using var provider = AiProviders.Create(Agent(), gateway, fake);
            var click = new AiTool("click", "Click an element.", JsonNode.Parse("""{"type":"object","properties":{"element_id":{"type":"string"}},"required":["element_id"],"additionalProperties":false}""")!.AsObject());
            var session = AiToolSessions.Start(provider, "gpt-test-1", "You operate a web page.", [click]);
            session.AddUser("Go to question 2. Elements: E001 Privacy, E002 Next.");
            var first = await session.NextAsync(CancellationToken.None);
            var early = false; try { await session.NextAsync(CancellationToken.None); } catch (InvalidOperationException) { early = true; }
            var stranger = false; try { session.AddToolResult(new AiToolCall("call_x", "click", "{}"), "x"); } catch (InvalidOperationException) { stranger = true; }
            session.AddToolResult(first.ToolCalls[0], "clicked; the page now shows Question 2");
            var second = await session.NextAsync(CancellationToken.None);
            var body1 = JsonNode.Parse(fake.Requests[0].Body)!; var body2 = JsonNode.Parse(fake.Requests[^1].Body)!;
            var items = body2["input"]!.AsArray().Select(i => i!["type"]?.GetValue<string>() ?? i!["role"]?.GetValue<string>()).ToList();
            var reasoning = body2["input"]!.AsArray().FirstOrDefault(i => i!["type"]?.GetValue<string>() == "reasoning");
            var ok = session.Kind == "native" && first.ToolCalls.Single().Name == "click" && first.ToolCalls[0].Arguments.Contains("E002") && early && stranger
                && items.SequenceEqual(new[] { "user", "reasoning", "function_call", "function_call_output" }) && reasoning?["encrypted_content"]?.GetValue<string>() == "enc-1"
                && body1["store"]?.GetValue<bool>() == false && body1["parallel_tool_calls"]?.GetValue<bool>() == false && body1["tools"]![0]!["strict"]?.GetValue<bool>() == true
                && body1["include"]![0]!.GetValue<string>() == "reasoning.encrypted_content" && second.ToolCalls.Count == 0 && second.Text.StartsWith("Done");
            return (ok, $"turn 1: {first.ToolCalls[0].Name}({first.ToolCalls[0].Arguments}); turn 2 input: {string.Join(" → ", items)}; final '{second.Text}'; early turn refused {early}; unknown result refused {stranger}");
        });

        await check("Tool sessions for other providers (Chat Completions, Claude, Gemini, local): the same interface through one structured decision per turn", async () =>
        {
            var fake = new FakeProvider(); var turn = 0;
            fake.Override = (_, url, body) =>
            {
                turn++;
                var content = turn == 1 ? """{"tool":"click","arguments_json":"{\"element_id\":\"E002\"}","message":"Clicking Next."}""" : """{"tool":"final_answer","arguments_json":"{}","message":"Question 2 is open."}""";
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new { model = "m", choices = new[] { new { finish_reason = "stop", message = new { content } } } }));
            };
            var agent = Agent(); agent.Api = "chat";
            using var provider = AiProviders.Create(agent, gateway, fake);
            var click = new AiTool("click", "Click an element.", JsonNode.Parse("""{"type":"object","properties":{"element_id":{"type":"string"}},"required":["element_id"],"additionalProperties":false}""")!.AsObject());
            var session = AiToolSessions.Start(provider, "gpt-test-1", "You operate a web page.", [click]);
            session.AddUser("Go to question 2.");
            var first = await session.NextAsync(CancellationToken.None);
            session.AddToolResult(first.ToolCalls[0], "clicked");
            var second = await session.NextAsync(CancellationToken.None);
            var lastUser = JsonNode.Parse(fake.Requests[^1].Body)!["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>();
            var ok = session.Kind == "structured" && fake.Requests.All(r => r.Url.EndsWith("/chat/completions")) && first.ToolCalls.Single().Arguments.Contains("E002") && second.ToolCalls.Count == 0
                && second.Text == "Question 2 is open." && lastUser.Contains("<tool_result name=\"click\"");
            return (ok, $"kind {session.Kind}; turn 1 {first.ToolCalls[0].Name}; turn 2 '{second.Text}'; the result was sent back {lastUser.Contains("tool_result")}");
        });

        await check("OpenAI Chat Completions request (API set to Chat Completions): Bearer key in the header only, store:false, strict JSON schema, image as data URL; the key never appears in errors", async () =>
        {
            var fake = new FakeProvider();
            var chatAgent = Agent(); chatAgent.Api = "chat";
            using var provider = AiProviders.Create(chatAgent, gateway, fake);
            var schema = JsonNode.Parse("""{"type":"object","properties":{"a":{"type":"string"}},"required":["a"],"additionalProperties":false}""")!.AsObject();
            await provider.CompleteAsync("gpt-test-1", new AiRequest("sys", "look", [new AiImage([1, 2, 3], "image/png")], "result", schema, 300), CancellationToken.None);
            var r = fake.Requests.Single();
            var body = JsonNode.Parse(r.Body)!;
            fake.Override = (_, _, _) => (HttpStatusCode.Unauthorized, """{"error":{"message":"Incorrect API key provided: sk-unit-********9876"}}""");
            string error = "";
            try { await provider.CompleteAsync("gpt-test-1", new AiRequest("s", "u"), CancellationToken.None); } catch (AiProviderException ex) { error = ex.Message; }
            var ok = r.Url == "https://api.openai.com/v1/chat/completions" && r.Headers.GetValueOrDefault("Authorization") == "Bearer sk-unit-secret-key-9876" && !r.Url.Contains("sk-unit") && !r.Body.Contains("sk-unit")
                && body["store"]?.GetValue<bool>() == false && body["max_completion_tokens"]?.GetValue<int>() == 300 && body["response_format"]?["json_schema"]?["strict"]?.GetValue<bool>() == true
                && body["messages"]![1]!["content"]![1]!["image_url"]!["url"]!.GetValue<string>().StartsWith("data:image/png;base64,") && !error.Contains("secret-key");
            return (ok, $"URL {r.Url}; store {body["store"]}; strict {body["response_format"]?["json_schema"]?["strict"]}; error shown: {AiProviders.Trim(error, 90)}");
        });

        await check("Azure OpenAI, Anthropic and Gemini requests: api-key / x-api-key / x-goog-api-key headers (never in the URL), deployment path, forced tool for structure", async () =>
        {
            var fake = new FakeProvider();
            fake.Override = (_, url, _) => url.Contains("anthropic") ? (HttpStatusCode.OK, """{"model":"claude-test","content":[{"type":"tool_use","name":"result","input":{"a":"b"}}],"usage":{"input_tokens":5,"output_tokens":2}}""")
                : url.Contains("googleapis") ? (HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"{\"a\":\"b\"}"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":5,"candidatesTokenCount":2}}""")
                : (HttpStatusCode.OK, """{"model":"dep","choices":[{"finish_reason":"stop","message":{"content":"{\"a\":\"b\"}"}}]}""");
            var schema = JsonNode.Parse("""{"type":"object","properties":{"a":{"type":"string"}},"required":["a"],"additionalProperties":false}""")!.AsObject();
            var answers = new List<string>();
            foreach (var kind in new[] { "azure-openai", "anthropic", "gemini" })
            {
                using var provider = AiProviders.Create(Agent(kind, kind == "azure-openai" ? "my-deployment" : "model-x"), gateway, fake);
                answers.Add((await provider.CompleteAsync(kind == "azure-openai" ? "my-deployment" : "model-x", new AiRequest("s", "u", SchemaName: "result", Schema: schema), CancellationToken.None)).Text);
            }
            var (azure, claude, gemini) = (fake.Requests[0], fake.Requests[1], fake.Requests[2]);
            var anthropicBody = JsonNode.Parse(claude.Body)!;
            var ok = azure.Url.StartsWith("https://unit.openai.azure.com/openai/deployments/my-deployment/chat/completions?api-version=", StringComparison.Ordinal) || azure.Url.Contains("/my-deployment/chat/completions");
            ok &= azure.Headers.GetValueOrDefault("api-key") == "sk-unit-secret-key-9876" && !azure.Headers.ContainsKey("Authorization");
            ok &= claude.Headers.GetValueOrDefault("x-api-key") == "sk-unit-secret-key-9876" && anthropicBody["tool_choice"]?["name"]?.GetValue<string>() == "result";
            ok &= gemini.Headers.GetValueOrDefault("x-goog-api-key") == "sk-unit-secret-key-9876" && !gemini.Url.Contains("key=");
            ok &= fake.Requests.All(r => !r.Url.Contains("sk-unit")) && answers.All(a => a.Replace(" ", "") == "{\"a\":\"b\"}");
            return (ok, $"Azure {azure.Url}; Claude tool_choice {anthropicBody["tool_choice"]?["name"]}; Gemini {gemini.Url}; answers {string.Join(" | ", answers)}");
        });

        await check("Every schema AutoWeaver sends as a strict tool or JSON output follows the documented grammar (objects closed with additionalProperties false, every property required, no numeric/string-length limits, minItems 0 or 1, no $ref)", () =>
        {
            var problems = new List<string>();
            void Walk(JsonNode? node, string path)
            {
                if (node is not JsonObject o) return;
                foreach (var banned in new[] { "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength", "$ref" })
                    if (o.ContainsKey(banned)) problems.Add($"{path}: '{banned}' is not supported");
                if (o["minItems"] is JsonValue mi && mi.GetValue<int>() > 1) problems.Add($"{path}: minItems above 1");
                if (o["type"]?.ToString() == "object")
                {
                    if (o["additionalProperties"] is not JsonValue ap || ap.GetValue<bool>()) problems.Add($"{path}: additionalProperties must be false");
                    var props = (o["properties"] as JsonObject)?.Select(kv => kv.Key).ToList() ?? new();
                    var required = (o["required"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToHashSet() ?? new();
                    foreach (var missing in props.Where(n => !required.Contains(n))) problems.Add($"{path}.{missing}: not in required");
                    foreach (var kv in (o["properties"] as JsonObject) ?? new JsonObject()) Walk(kv.Value, path + "." + kv.Key);
                }
                if (o["items"] is { } items) Walk(items, path + "[]");
                foreach (var key in new[] { "anyOf", "oneOf", "allOf" }) if (o[key] is JsonArray alts) for (var i = 0; i < alts.Count; i++) Walk(alts[i], $"{path}.{key}[{i}]");
            }
            var schemas = AiModeSession.Tools.Select(t => ("AI Mode tool " + t.Name, (JsonNode)t.Parameters))
                .Concat(AutoWeaver.Services.Agent.AutonomousAgentRuntime.AllTools.Select(t => ("agent tool " + t.Name, (JsonNode)t.Parameters)))
                .Append(("AI Recovery decision", AiRecoveryPrompt.ResponseSchema())).ToList();
            foreach (var (name, schema) in schemas) Walk(schema, name);
            return Task.FromResult((problems.Count == 0, problems.Count == 0 ? $"{schemas.Count} schemas checked" : string.Join("; ", problems.Take(12))));
        });

        await check("Anthropic on current models (claude-opus-5-5): JSON outputs instead of a forced tool; native tool session replays thinking blocks unchanged, returns every tool result in one user message, answers an unrun parallel call; refusal and cut-off turns are errors", async () =>
        {
            var fake = new FakeProvider();
            var turn = 0;
            var thinking = """{"type":"thinking","thinking":"","signature":"sig-ABC123"}""";
            fake.Override = (_, url, body) =>
            {
                if (!url.Contains("anthropic")) return (HttpStatusCode.OK, null!);
                var request = JsonNode.Parse(body)!;
                if (request["tools"] == null) return (HttpStatusCode.OK, """{"model":"claude-opus-5-5","stop_reason":"end_turn","content":[""" + thinking + """,{"type":"text","text":"{\"a\":\"b\"}"}],"usage":{"input_tokens":5,"output_tokens":2}}""");
                turn++;
                return turn switch
                {
                    1 => (HttpStatusCode.OK, """{"model":"claude-opus-5-5","stop_reason":"tool_use","content":[""" + thinking + """,{"type":"text","text":"Reading first."},{"type":"tool_use","id":"toolu_1","name":"read_page","input":{"part":"all"}}],"usage":{"input_tokens":100,"cache_read_input_tokens":900,"cache_creation_input_tokens":50,"output_tokens":20}}"""),
                    2 => (HttpStatusCode.OK, """{"model":"claude-opus-5-5","stop_reason":"tool_use","content":[{"type":"tool_use","id":"toolu_2","name":"read_page","input":{"part":"a"}},{"type":"tool_use","id":"toolu_3","name":"read_page","input":{"part":"b"}}],"usage":{"input_tokens":10,"output_tokens":5}}"""),
                    3 => (HttpStatusCode.OK, """{"model":"claude-opus-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"Done."}],"usage":{"input_tokens":10,"output_tokens":2}}"""),
                    4 => (HttpStatusCode.OK, """{"model":"claude-opus-5-5","stop_reason":"refusal","stop_details":{"type":"refusal","category":"cyber","explanation":"x"},"content":[],"usage":{"input_tokens":10,"output_tokens":0}}"""),
                    5 => (HttpStatusCode.OK, """{"model":"claude-opus-5-5","stop_reason":"max_tokens","content":[{"type":"tool_use","id":"toolu_9","name":"read_page","input":{}}],"usage":{"input_tokens":10,"output_tokens":16000}}"""),
                    _ => (HttpStatusCode.OK, """{"model":"claude-opus-5-5","stop_reason":"model_context_window_exceeded","content":[{"type":"text","text":"partial"}],"usage":{"input_tokens":10,"output_tokens":3}}"""),
                };
            };
            var schema = JsonNode.Parse("""{"type":"object","properties":{"a":{"type":"string"}},"required":["a"],"additionalProperties":false}""")!.AsObject();
            using var provider = AiProviders.Create(Agent("anthropic", "claude-opus-5-5"), gateway, fake);
            var answer = await provider.CompleteAsync("claude-opus-5-5", new AiRequest("s", "u", SchemaName: "result", Schema: schema), CancellationToken.None);
            var single = JsonNode.Parse(fake.Requests[0].Body)!;
            var ok = single["tool_choice"] == null && single["tools"] == null && single["output_config"]?["format"]?["type"]?.GetValue<string>() == "json_schema"
                && single["max_tokens"]!.GetValue<int>() >= 16000 && answer.Text == "{\"a\":\"b\"}";
            var why = new List<string> { $"JSON outputs {ok}" };

            var tool = new AiTool("read_page", "Reads the page.", JsonNode.Parse("""{"type":"object","properties":{"part":{"type":"string"}},"required":["part"],"additionalProperties":false}""")!.AsObject());
            var session = ((IAiToolProvider)provider).StartSession("claude-opus-5-5", "You operate a page.", [tool], 1200);
            session.AddUser("Goal: read it.");
            var t1 = await session.NextAsync(CancellationToken.None);
            ok &= session.Kind == "native" && t1.ToolCalls.Single().CallId == "toolu_1" && t1.Text == "Reading first." && t1.InputTokens == 1050;
            session.AddToolResult(t1.ToolCalls[0], "page text");
            session.AddUser("Observation: the page changed.");
            var t2 = await session.NextAsync(CancellationToken.None);
            var r2 = JsonNode.Parse(fake.Requests[^1].Body)!;
            var msgs = r2["messages"]!.AsArray();
            var echoed = msgs[1]!["content"]![0]!;
            var lastUser = msgs[2]!["content"]!.AsArray();
            var shape = msgs.Count == 3 && msgs[1]!["role"]!.GetValue<string>() == "assistant" && echoed["type"]!.GetValue<string>() == "thinking" && echoed["signature"]!.GetValue<string>() == "sig-ABC123"
                // No text after the tool result: the new observation travels inside the result's own content.
                && lastUser.Count == 1 && lastUser[0]!["type"]!.GetValue<string>() == "tool_result" && lastUser[0]!["tool_use_id"]!.GetValue<string>() == "toolu_1"
                && lastUser[0]!["content"]![0]!["text"]!.GetValue<string>() == "page text" && lastUser[0]!["content"]![1]!["text"]!.GetValue<string>() == "Observation: the page changed."
                && r2["tool_choice"]!["type"]!.GetValue<string>() == "auto" && r2["tool_choice"]!["disable_parallel_tool_use"]!.GetValue<bool>()
                && r2["tools"]![0]!["strict"]!.GetValue<bool>() && r2["cache_control"]?["type"]?.GetValue<string>() == "ephemeral";
            ok &= shape; why.Add($"turn-2 shape {shape}");
            // Two calls came back: the caller runs only the first; the second is answered as not run (the API needs a result for each).
            session.AddToolResult(t2.ToolCalls[0], "part a");
            var t3 = await session.NextAsync(CancellationToken.None);
            var results = JsonNode.Parse(fake.Requests[^1].Body)!["messages"]!.AsArray()[^1]!["content"]!.AsArray();
            var both = t2.ToolCalls.Count == 2 && results.Count == 2 && results.All(r => r!["type"]!.GetValue<string>() == "tool_result")
                && results[1]!["tool_use_id"]!.GetValue<string>() == "toolu_3" && results[1]!["is_error"]!.GetValue<bool>() && t3.Text == "Done." && t3.ToolCalls.Count == 0;
            ok &= both; why.Add($"unrun parallel call answered {both}");
            session.AddUser("Next.");
            string Fail(Func<Task> a) { try { a().GetAwaiter().GetResult(); return "none"; } catch (AiProviderException e) { return e.Kind + ": " + e.Message; } }
            var refused = Fail(() => session.NextAsync(CancellationToken.None));
            session.AddUser("Again.");
            var cut = Fail(() => session.NextAsync(CancellationToken.None));
            session.AddUser("Once more.");
            var full = Fail(() => session.NextAsync(CancellationToken.None));
            ok &= refused.StartsWith("Refused") && refused.Contains("cyber") && cut.StartsWith("InvalidResponse") && full.StartsWith("ContextTooLong");
            why.Add($"refusal → {refused}; cut-off → {cut}; context window → {full}");
            // Opus 4.8 and Haiku 4.5 do not think unless asked: their requested output cap stands; current models get the floor.
            var caps = AnthropicProvider.OutputCap("claude-opus-4-8", 600) == 600 && AnthropicProvider.OutputCap("claude-haiku-4-5", 600) == 600
                && AnthropicProvider.OutputCap("claude-sonnet-5-5", 600) == 16000 && AnthropicProvider.OutputCap("claude-3-7-sonnet", 600) == 600;
            ok &= caps; why.Add($"output caps {caps}");
            ok &= fake.Requests.All(r => r.Headers.GetValueOrDefault("anthropic-version") == "2023-06-01" && !r.Url.Contains("sk-unit"));
            return (ok, string.Join("; ", why));
        });

        await check("Provider errors map to clear types: 401 key, 403 access, 404 model, 429 quota vs rate limit vs spend cap, context too long (400/413), 5xx, non-JSON, unreachable route (no direct fallback)", async () =>
        {
            var cases = new (HttpStatusCode Status, string Body, AiFailure Expected)[]
            {
                (HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}""", AiFailure.Authentication),
                (HttpStatusCode.Forbidden, """{"error":{"message":"no access"}}""", AiFailure.Access),
                (HttpStatusCode.NotFound, """{"error":{"message":"model not found"}}""", AiFailure.ModelUnavailable),
                ((HttpStatusCode)429, """{"error":{"message":"You exceeded your current quota, please check your plan and billing details."}}""", AiFailure.Quota),
                ((HttpStatusCode)429, """{"error":{"message":"Rate limit reached for requests"}}""", AiFailure.RateLimit),
                // Context limits (compact and retry) and spend caps (never retried), per the providers' documented errors.
                (HttpStatusCode.BadRequest, """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens > 200000 maximum"}}""", AiFailure.ContextTooLong),
                (HttpStatusCode.BadRequest, """{"error":{"message":"This model's maximum context length is 128000 tokens.","code":"context_length_exceeded"}}""", AiFailure.ContextTooLong),
                ((HttpStatusCode)413, """{"type":"error","error":{"type":"request_too_large","message":"Request exceeds the maximum allowed number of bytes."}}""", AiFailure.ContextTooLong),
                ((HttpStatusCode)429, """{"type":"error","error":{"type":"rate_limit_error","message":"Spend limit reached","details":{"error_code":"enforced_spend_limit_reached"}}}""", AiFailure.Quota),
                (HttpStatusCode.BadGateway, "<html>bad gateway</html>", AiFailure.Network),
                (HttpStatusCode.OK, "<html>not json</html>", AiFailure.InvalidResponse),
            };
            var got = new List<string>(); var ok = true;
            foreach (var c in cases)
            {
                var fake = new FakeProvider { Override = (_, _, _) => (c.Status, c.Body) };
                using var provider = AiProviders.Create(Agent(), gateway, fake);
                try { await provider.CompleteAsync("gpt-test-1", new AiRequest("s", "u"), CancellationToken.None); ok = false; got.Add("no error"); }
                catch (AiProviderException ex) { ok &= ex.Kind == c.Expected; got.Add($"{(int)c.Status}→{ex.Kind}"); }
            }
            var down = new FakeProvider { Unreachable = true };
            using (var provider = AiProviders.Create(Agent(), gateway, down))
            {
                try { await provider.CompleteAsync("gpt-test-1", new AiRequest("s", "u"), CancellationToken.None); ok = false; }
                catch (AiProviderException ex) { ok &= ex.Kind == AiFailure.Network && down.Requests.Count == 1; got.Add($"unreachable→{ex.Kind} ({down.Requests.Count} attempt)"); }
            }
            return (ok, string.Join(", ", got));
        });

        await check("Staged connection test (fake provider): credentials, catalog, model + READY, structured output, vision, action planning; the model becomes the verified one", async () =>
        {
            var fake = new FakeProvider();
            var agent = Agent();
            var checks = await AiAgentVerifier.VerifyAsync(agent, gateway, testImageGeneration: false, CancellationToken.None, fake);
            var passed = checks.Count(c => c.Outcome.StartsWith("passed"));
            var ok = passed == 7 && agent.VerifiedModel == "gpt-test-1" && agent.Capabilities is { Text: true, StructuredOutput: true, Vision: true, ActionPlanning: true } && agent.Catalog.Count == 1;
            return (ok, $"{passed} passed: {string.Join("; ", checks.Select(c => c.Name + " " + c.Outcome.Split(' ')[0]))}");
        });

        await check("Staged connection test: a wrong key stops at authentication; an unavailable model fails the inference step and is not marked verified", async () =>
        {
            var badKey = new FakeProvider { Override = (_, _, _) => (HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}""") };
            var a1 = Agent();
            var c1 = await AiAgentVerifier.VerifyAsync(a1, gateway, false, CancellationToken.None, badKey);
            var noModel = new FakeProvider { Broken = { "gpt-test-1" } };
            var a2 = Agent();
            var c2 = await AiAgentVerifier.VerifyAsync(a2, gateway, false, CancellationToken.None, noModel);
            var ok = c1.Last().Outcome.StartsWith("failed") && badKey.Requests.Count == 1 && a1.VerifiedModel == ""
                && c2.Any(c => c.Name.StartsWith("Selected model accessible") && c.Outcome.StartsWith("failed")) && a2.VerifiedModel == "" && a2.Capabilities.Text == false;
            return (ok, $"wrong key: {c1.Last().Name} {AiProviders.Trim(c1.Last().Outcome, 70)} after {badKey.Requests.Count} request; no model: {AiProviders.Trim(c2.First(c => c.Name.StartsWith("Selected")).Outcome, 70)}");
        });

        await check("Latest compatible: a newer model that fails its test is not adopted (the verified one stays); embeddings/speech entries are never tried; a newer model that passes is adopted", async () =>
        {
            var fake = new FakeProvider { Models = [("text-embedding-new", 1_800_000_300), ("gpt-test-2", 1_800_000_000), ("gpt-test-1", 1_700_000_000)], Broken = { "gpt-test-2" } };
            var agent = Agent(); agent.ModelChoice = "latest"; agent.VerifiedModel = "gpt-test-1";
            var first = await AiAgentVerifier.RefreshLatestAsync(agent, gateway, CancellationToken.None, fake);
            var kept = agent.EffectiveModel;
            var triedEmbedding = fake.Requests.Any(r => r.Body.Contains("text-embedding-new"));
            fake.Broken.Clear();
            var second = await AiAgentVerifier.RefreshLatestAsync(agent, gateway, CancellationToken.None, fake);
            var ok = kept == "gpt-test-1" && !triedEmbedding && agent.EffectiveModel == "gpt-test-2" && agent.VerifiedModel == "gpt-test-2";
            return (ok, $"first: {AiProviders.Trim(first, 110)} → in use {kept}; second: {second} → in use {agent.EffectiveModel}; embedding tried {triedEmbedding}");
        });

        await check("Agent store: the key is encrypted (DPAPI) and never in the file, shown masked; HTTP only for this computer; a ChatGPT agent without sign-in cannot be used", () =>
        {
            var store = new AiAgentStore(Path.Combine(root, "agents.json"));
            var agent = Agent();
            store.Save(new AiAgentSettings { Agents = { agent }, DefaultAgentId = agent.Id });
            var file = File.ReadAllText(store.FilePath);
            var loaded = store.Load().Find("")!;
            var masked = AiAgentStore.MaskedKey(loaded);
            bool Rejected(Action a) { try { a(); return false; } catch (InvalidDataException) { return true; } }
            var http = Rejected(() => AiAgentStore.Validate(new AiAgent { Name = "x", Provider = "openai-compatible", Endpoint = "http://example.com/v1" }));
            var local = !Rejected(() => AiAgentStore.Validate(new AiAgent { Name = "x", Provider = "openai-compatible", Endpoint = "http://127.0.0.1:11434/v1" }));
            var userInfo = Rejected(() => AiAgentStore.Validate(new AiAgent { Name = "x", Provider = "openai-compatible", Endpoint = "https://user:pw@example.com/v1" }));
            var chatgpt = false;
            try { AiProviders.Create(new AiAgent { Name = "c", Provider = "chatgpt-account" }, gateway, new FakeProvider()); } catch (AiProviderException ex) { chatgpt = ex.Kind == AiFailure.Authentication; }
            var ok = !file.Contains("sk-unit-secret") && AiAgentStore.ReadKey(loaded) == "sk-unit-secret-key-9876" && masked.EndsWith("9876") && !masked.Contains("secret") && http && local && userInfo && chatgpt;
            return Task.FromResult((ok, $"key in file {file.Contains("sk-unit-secret")}; shown as {masked}; http://example.com refused {http}; loopback accepted {local}; user:password refused {userInfo}; ChatGPT agent without sign-in refused {chatgpt}"));
        });

        await check("AI Recovery settings validation: limits, allowed actions, https-only extra websites", () =>
        {
            bool Rejected(AiRecoverySettings s) { try { AiRecoveryRules.Validate(s); return false; } catch (InvalidDataException) { return true; } }
            var defaults = !Rejected(new AiRecoverySettings());
            var bad = new[]
            {
                new AiRecoverySettings { AllowedActions = [] }, new AiRecoverySettings { AllowedActions = ["click", "run_script"] }, new AiRecoverySettings { MaxActionsPerIncident = 31 },
                new AiRecoverySettings { MaxIncidentsPerRun = 0 }, new AiRecoverySettings { MaxSecondsPerIncident = 5 }, new AiRecoverySettings { ExtraOrigins = ["http://login.example.com"] },
                new AiRecoverySettings { WhenUnrecovered = "ignore" }, new AiRecoverySettings { SharedVariables = ["bad name"] },
            }.Count(Rejected);
            return Task.FromResult((defaults && bad == 8, $"defaults accepted {defaults}; invalid rejected {bad}/8"));
        });

        await check("Sign in with ChatGPT (local stand-in for OpenAI's sign-in): dynamic registration, PKCE, signed ID token; plan requests stream with the token; refresh rotates; the issued client id is reused; sign-out revokes; refusals", async () =>
        {
            var fake = new FakeChatGpt();
            ChatGptSignIn.IssuerForTests = FakeChatGpt.Issuer; ChatGptSignIn.ApiBaseForTests = FakeChatGpt.Api;
            try
            {
                var storePath = Path.Combine(root, "chatgpt-agents.json"); var store = new AiAgentStore(storePath);
                var agent = new AiAgent { Name = "ChatGPT unit", Provider = "chatgpt-account", ModelChoice = "specific" };
                using var http = new HttpClient(fake, disposeHandler: false);
                var urls = new List<string>();
                async Task Browser(string url, Dictionary<string, string>? replace)
                {
                    urls.Add(url);
                    var q = url[(url.IndexOf('?') + 1)..].Split('&').Select(x => x.Split('=', 2)).ToDictionary(x => x[0], x => Uri.UnescapeDataString(x[1]));
                    fake.Nonce = q["nonce"]; fake.Challenge = q["code_challenge"];
                    var answer = new Dictionary<string, string> { ["code"] = "code-1", ["state"] = q["state"], ["scope"] = ChatGptSignIn.Scopes };
                    if (q["client_id"] == "dynamic_agent_client") answer["client_id"] = fake.ClientId;
                    foreach (var (k, v) in replace ?? new()) { if (v.Length == 0) answer.Remove(k); else answer[k] = v; }
                    using var browser = new HttpClient();
                    await browser.GetStringAsync(q["redirect_uri"] + "?" + string.Join("&", answer.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value))));
                }
                Task<ChatGptSignIn.Account> SignIn(AiAgent a, Dictionary<string, string>? replace = null) => ChatGptSignIn.SignInAsync(a, http, url => _ = Task.Run(() => Browser(url, replace)), CancellationToken.None, port: 0);
                async Task<string> Refused(Func<Task> attempt) { try { await attempt(); return "accepted"; } catch (InvalidDataException) { return "refused"; } }

                var account = await SignIn(agent);
                var first = urls[0];
                store.Save(new AiAgentSettings { Agents = { agent }, DefaultAgentId = agent.Id });
                var fileHasToken = File.ReadAllText(storePath).Contains("plan-access");
                using var provider = AiProviders.Create(agent, gateway, fake);
                var models = await provider.ListModelsAsync(CancellationToken.None);
                var answer = await provider.CompleteAsync("gpt-plan-1", new AiRequest("s", "Reply with the word READY.", MaxOutputTokens: 300), CancellationToken.None);
                // The staged connection test must go past "credentials" for a ChatGPT agent (its outcome text differs).
                agent.Model = "gpt-plan-1";
                var staged = await AiAgentVerifier.VerifyAsync(agent, gateway, false, CancellationToken.None, fake);
                var stagedOk = staged.Any(c => c.Name.StartsWith("Selected model accessible") && c.Outcome.StartsWith("passed"));
                var responsesCall = fake.Calls.Last(c => c.Url.EndsWith("/responses"));
                // Expire the access token: the next request refreshes (the refresh token rotates) and the new tokens are saved.
                var saved = ChatGptSignIn.Read(agent)!; saved.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1); ChatGptSignIn.Write(agent, saved);
                var settings = store.Load(); settings.Agents[0].ProtectedChatGpt = agent.ProtectedChatGpt; store.Save(settings);
                var token = await ChatGptSignIn.AccessTokenAsync(agent, http, CancellationToken.None, store);
                var rotatedSaved = ChatGptSignIn.Read(store.Load().Agents[0])!.RefreshToken == fake.RefreshToken;
                // A second sign-in reuses the issued client id (no new registration, no name hint).
                await SignIn(agent);
                var second = urls[^1];
                var wrongState = await Refused(() => SignIn(new AiAgent { Name = "x", Provider = "chatgpt-account" }, new() { ["state"] = "forged" }));
                var noClient = await Refused(() => SignIn(new AiAgent { Name = "y", Provider = "chatgpt-account" }, new() { ["client_id"] = "" }));
                fake.ForgeSignature = true;
                var forged = await Refused(() => SignIn(new AiAgent { Name = "z", Provider = "chatgpt-account" }));
                fake.ForgeSignature = false;
                agent.ChatGptScheduledUse = false;
                var scheduledRefused = false; try { ChatGptSignIn.RequireAllowed(agent, unattended: true); } catch (AiProviderException) { scheduledRefused = true; }
                var revoked = await ChatGptSignIn.SignOutAsync(agent, http, CancellationToken.None);
                var after = ChatGptSignIn.Read(agent)!;
                var ok = first.Contains("client_id=dynamic_agent_client") && first.Contains("agent_name_hint=AutoWeaver") && first.Contains("code_challenge_method=S256") && first.Contains("ext_agent_host_id=urn%3Auuid%3A")
                    && first.Contains("redirect_uri=http%3A%2F%2F127.0.0.1%3A") && first.Contains("resource=https%3A%2F%2Fapi.openai.com%2Fv1") && first.Contains("chatgpt.tokens.use.direct")
                    && account.ClientId == "oaiapp_unit123" && account.Email == "owner@example.test" && !fileHasToken
                    && models.Select(m => m.Id).SequenceEqual(new[] { "gpt-plan-1" }) && answer.Text == "READY" && responsesCall.Authorization == "Bearer plan-access-1"
                    && fake.Refreshes == 1 && token == "plan-access-2" && rotatedSaved && second.Contains("client_id=oaiapp_unit123") && !second.Contains("agent_name_hint")
                    && stagedOk && wrongState == "refused" && noClient == "refused" && forged == "refused" && scheduledRefused && revoked && fake.Revoked && after.AccessToken == "" && after.ClientId == "oaiapp_unit123" && !ChatGptSignIn.SignedIn(agent);
                return (ok, $"issued {account.ClientId}; staged test reached the model {stagedOk} ({staged.Count} stages); tokens in the file {fileHasToken}; plan models [{string.Join(",", models.Select(m => m.Id))}]; answer '{answer.Text}' (stream, store:false, no token limit); refreshes {fake.Refreshes}, rotated and saved {rotatedSaved}; second sign-in reuses the id {second.Contains("oaiapp_unit123")}; wrong state {wrongState}, missing id {noClient}, forged signature {forged}; scheduled use off → refused {scheduledRefused}; sign-out revoked {revoked}");
            }
            finally { ChatGptSignIn.IssuerForTests = null; ChatGptSignIn.ApiBaseForTests = null; }
        });

        await check("Addresses sent to a model hide sensitive parameter values (password, token, key, code, session…) and e-mail addresses", () =>
        {
            var url = AiRecoveryOrchestrator.RedactUrl("https://shop.test/saved?name=Kettle&pw=hunter2&access_token=abc.def&qty=3&email=ada@example.test#code=999");
            var ok = !url.Contains("hunter2") && !url.Contains("abc.def") && !url.Contains("999") && !url.Contains("ada@example") && url.Contains("name=Kettle") && url.Contains("qty=3");
            return Task.FromResult((ok, url));
        });

        await check("Approval queue: an unanswered request expires as \"not approved\" (silence is never approval); a decision after expiry is refused", async () =>
        {
            var request = AiApprovals.Create(new AiApprovalRequest { Workflow = "Unit", Action = "click 'Delete'", Website = "https://example.test", ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(1) });
            var final = await AiApprovals.WaitAsync(request.Id, CancellationToken.None);
            var late = AiApprovals.Decide(request.Id, "approved");
            return (final.Status == "expired" && !late, $"after the wait: {final.Status}; approving afterwards accepted {late}");
        });

        await check("Usage ledger: counts and model names only (no prompts, answers or keys), newest first, safe across processes", () =>
        {
            var agent = Agent();
            AiUsageLedger.Record(agent, "gpt-test-1", "step:text", "Unit workflow", 100, 20, true);
            AiUsageLedger.Record(agent, "gpt-test-1", "recovery", "Unit workflow", 0, 0, false, "RateLimit: slow down");
            var entries = AiUsageLedger.Read().Where(e => e.Workflow == "Unit workflow").ToList();
            var text = File.ReadAllText(AiUsageLedger.FilePath);
            var ok = entries.Count >= 2 && entries[0].Kind == "recovery" && !entries[0].Succeeded && entries[1].InputTokens == 100 && !text.Contains("sk-unit") && !text.Contains("prompt");
            return Task.FromResult((ok, $"{entries.Count} entries; newest {entries[0].Kind} succeeded={entries[0].Succeeded}; file holds no key: {!text.Contains("sk-unit")}"));
        });
        await check("AI Mode: a claimed success after a failed or refused browser action is marked 'not confirmed'; a confirmed one is not", () =>
        {
            var afterFailure = AiModeSession.Unconfirmed(true, "failed: the element was covered");
            var afterRefusal = AiModeSession.Unconfirmed(true, "refused: the user rejected this action; do not try it again");
            var afterDone = AiModeSession.Unconfirmed(true, "done; the page changed to https://example.test/saved");
            var honestFailure = AiModeSession.Unconfirmed(false, "failed: timeout");
            var ok = afterFailure?.StartsWith("Not confirmed") == true && afterRefusal?.Contains("refused") == true && afterDone == null && honestFailure == null;
            return Task.FromResult((ok, $"after failure: {(afterFailure == null ? "unmarked" : "marked")}; after refusal: {(afterRefusal == null ? "unmarked" : "marked")}; after a done action: {(afterDone == null ? "unmarked" : "MARKED")}; model admitted failure: {(honestFailure == null ? "unmarked" : "MARKED")}"));
        });
        await check("AI Mode: an instruction typed in Ask mode is recognised (the user is told to switch to Act); a question is not", () =>
        {
            string[] instructions = ["Click Save", "please fill in the form", "Can you open the settings?", "sign in with my account", "Go to reports"];
            string[] questions = ["What does this page do?", "Where is the clicker game?", "Explain the opening hours", "Is typing allowed here?"];
            var missed = instructions.Where(t => !AutoWeaver.AiModePanel.LooksLikeInstruction(t)).ToList();
            var wrong = questions.Where(AutoWeaver.AiModePanel.LooksLikeInstruction).ToList();
            return Task.FromResult((missed.Count == 0 && wrong.Count == 0, $"instructions recognised {instructions.Length - missed.Count}/{instructions.Length}{(missed.Count > 0 ? " missed: " + string.Join(", ", missed) : "")}; questions taken as instructions {wrong.Count}{(wrong.Count > 0 ? ": " + string.Join(", ", wrong) : "")}"));
        });
        await AiRuntimeReliabilityChecks.RunAsync(check);   // 0.20.4: Local AI start/stop bookkeeping (stand-in server)
    }
}
