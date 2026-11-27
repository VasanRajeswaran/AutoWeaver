using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>
/// OpenAI "Sign in with ChatGPT" (ChatGPT plan usage), implemented as OpenAI documents it for locally hosted apps:
/// dynamic registration (client_id=dynamic_agent_client on first sign-in; the issued oaiapp_… id is saved and reused),
/// a loopback callback on 127.0.0.1, PKCE (S256), state and nonce, a persistent per-host id, ID-token validation, rotating
/// refresh tokens and revocation on sign-out. No other application's client id is used.
///
/// It is ON for the owner's evaluation (owner's decision, 17 Nov 2026). OpenAI states plan usage is available to
/// open-source partners and selected private clients, and AutoWeaver is a private app, so the window shows that notice
/// and the interest-form link; whether to keep it is the owner's decision after testing. Scheduled use can be switched
/// off per agent.
/// Tokens are encrypted with DPAPI inside the agent record; they never appear in logs, URLs or exports.
/// </summary>
public static class ChatGptSignIn
{
    public const string InterestForm = "https://openai.com/form/sign-in-with-chatgpt-interest/";
    public const string UsageSettings = "https://chatgpt.com/settings/usage";
    public const string Scopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    public const string Resource = "https://api.openai.com/v1";
    public const string AppName = "AutoWeaver";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoWeaver.ChatGptSignIn.v1");

    /// <summary>The issuer. Test processes may point it at a local stand-in (never honoured otherwise).</summary>
    internal static string Issuer => TestIsolation.Active && IssuerForTests is { } test ? test : "https://auth.openai.com";
    internal static string? IssuerForTests;
    internal static string AuthorizeUrl => Issuer + "/api/accounts/authorize";
    internal static string TokenUrl => Issuer + "/api/accounts/oauth/token";
    /// <summary>The API base for plan usage (the public API). Test processes may use a local stand-in.</summary>
    internal static string ApiBase => TestIsolation.Active && ApiBaseForTests is { } test ? test : Resource;
    internal static string? ApiBaseForTests;

    /// <summary>The tokens of one signed-in ChatGPT account (stored encrypted in the agent).</summary>
    public sealed class Account
    {
        public string Email { get; set; } = "";
        public string Issuer { get; set; } = "";
        public string Subject { get; set; } = "";
        public string ClientId { get; set; } = "";
        public string HostId { get; set; } = "";
        public string IdToken { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public DateTimeOffset ExpiresAt { get; set; }
        public string Scopes { get; set; } = "";
        public DateTimeOffset SavedAt { get; set; }
    }

    // ------------------------------------------------------------------ storage

    public static Account? Read(AiAgent agent)
    {
        if (agent.ProtectedChatGpt.Length == 0) return null;
        try
        {
            var plain = ProtectedData.Unprotect(agent.ProtectedChatGpt, Entropy, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<Account>(plain); } finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (CryptographicException) { throw new InvalidDataException($"The ChatGPT sign-in of '{agent.Name}' cannot be decrypted by this Windows account. Sign in again."); }
    }

    public static void Write(AiAgent agent, Account? account)
    {
        if (account == null) { agent.ProtectedChatGpt = []; return; }
        var plain = JsonSerializer.SerializeToUtf8Bytes(account);
        try { agent.ProtectedChatGpt = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); } finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>One opaque id per computer (urn:uuid), created once; OpenAI distinguishes hosts by it.</summary>
    public static string HostId()
    {
        var path = Path.Combine(AppPaths.DataRoot, "chatgpt-host-id.txt");
        try { if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 9 } saved && saved.StartsWith("urn:uuid:", StringComparison.Ordinal)) return saved; } catch (IOException) { }
        var id = "urn:uuid:" + Guid.NewGuid().ToString("D");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, id);
        return id;
    }

    /// <summary>Whether this agent may be used: the owner's confirmation, and for scheduled runs a second one.</summary>
    public static void RequireAllowed(AiAgent agent, bool unattended)
    {
        if (agent.Provider != "chatgpt-account") return;
        if (unattended && !agent.ChatGptScheduledUse) throw new AiProviderException(AiFailure.Access, $"'{agent.Name}' uses a ChatGPT plan and \"Use in scheduled runs\" is switched off for it (Preferences › AI › Agents & connections › Edit).");
        if (!SignedIn(agent)) throw new AiProviderException(AiFailure.Authentication, $"'{agent.Name}' is not signed in to ChatGPT yet.");
    }

    // ------------------------------------------------------------------ PKCE and the authorize URL

    internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    internal static string Random(int bytes = 32) => Base64Url(RandomNumberGenerator.GetBytes(bytes));
    internal static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    internal static string BuildAuthorizeUrl(string clientId, string redirectUri, string state, string nonce, string challenge, string hostId, string? loginHint)
    {
        var query = new List<(string, string)>
        {
            ("client_id", clientId), ("response_type", "code"), ("redirect_uri", redirectUri), ("scope", Scopes), ("resource", Resource),
            ("state", state), ("nonce", nonce), ("code_challenge", challenge), ("code_challenge_method", "S256"), ("ext_agent_host_id", hostId),
        };
        if (clientId == "dynamic_agent_client") query.Add(("agent_name_hint", AppName));   // only on first registration
        if (!string.IsNullOrEmpty(loginHint)) query.Add(("login_hint", loginHint));
        return AuthorizeUrl + "?" + string.Join("&", query.Select(q => q.Item1 + "=" + Uri.EscapeDataString(q.Item2)));
    }

    // ------------------------------------------------------------------ sign-in

    /// <summary>
    /// Runs the browser sign-in. <paramref name="openBrowser"/> opens the system browser at the authorize URL (the
    /// person signs in and approves there). Token requests go through <paramref name="http"/> (the protected route).
    /// </summary>
    public static async Task<Account> SignInAsync(AiAgent agent, HttpClient http, Action<string> openBrowser, CancellationToken ct, int port = 1455)
    {
        var previous = agent.ProtectedChatGpt.Length > 0 ? Read(agent) : null;
        var clientId = previous?.ClientId is { Length: > 0 } issued ? issued : "dynamic_agent_client";
        var hostId = previous?.HostId is { Length: > 0 } h ? h : HostId();
        var listener = StartListener(port);
        var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/auth/callback";
        var (state, nonce, verifier) = (Random(), Random(), Random(48));
        try
        {
            openBrowser(BuildAuthorizeUrl(clientId, redirect, state, nonce, Challenge(verifier), hostId, previous?.Email));
            var callback = await WaitForCallbackAsync(listener, ct);
            if (callback.GetValueOrDefault("state") != state) throw new InvalidDataException("The sign-in answer did not match this request (state); nothing was saved.");
            if (callback.TryGetValue("error", out var error)) throw new InvalidDataException("ChatGPT sign-in was not completed: " + AiProviders.Trim(error + " " + callback.GetValueOrDefault("error_description"), 160));
            var code = callback.GetValueOrDefault("code") ?? throw new InvalidDataException("The sign-in answer had no authorization code.");
            if (clientId == "dynamic_agent_client")
            {
                clientId = callback.GetValueOrDefault("client_id") ?? "";
                if (!clientId.StartsWith("oaiapp_", StringComparison.Ordinal)) throw new InvalidDataException("OpenAI did not issue a client id for AutoWeaver; the registration is incomplete and nothing was saved.");
            }
            var tokens = await TokenRequestAsync(http, new() { ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code, ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["resource"] = Resource }, ct);
            var claims = await ValidateIdTokenAsync(http, tokens.IdToken, clientId, nonce, ct);
            if (!tokens.Scope.Split(' ').Contains("chatgpt.tokens.use.direct")) throw new InvalidDataException("The ChatGPT account did not grant plan usage to AutoWeaver (the chatgpt.tokens.use.direct permission is missing).");
            var account = new Account
            {
                Email = claims.GetValueOrDefault("email") ?? "", Issuer = claims.GetValueOrDefault("iss") ?? "", Subject = claims.GetValueOrDefault("sub") ?? "", ClientId = clientId, HostId = hostId,
                IdToken = tokens.IdToken, AccessToken = tokens.AccessToken, RefreshToken = tokens.RefreshToken, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(tokens.ExpiresIn), Scopes = tokens.Scope, SavedAt = DateTimeOffset.UtcNow,
            };
            Write(agent, account);
            return account;
        }
        finally { listener.Stop(); }
    }

    private static TcpListener StartListener(int port)
    {
        // The documented callback host is 127.0.0.1; only the port may vary (another one is used if this one is busy).
        foreach (var candidate in new[] { port, 0 })
        {
            try { var l = new TcpListener(IPAddress.Loopback, candidate); l.Start(); return l; }
            catch (SocketException) when (candidate != 0) { }
        }
        throw new InvalidOperationException("No local port is free for the sign-in callback.");
    }

    private static async Task<Dictionary<string, string>> WaitForCallbackAsync(TcpListener listener, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = client.GetStream();
            var buffer = new byte[8192]; var read = await stream.ReadAsync(buffer, timeout.Token);
            var line = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0];
            var target = line.Split(' ').ElementAtOrDefault(1) ?? "";
            var isCallback = target.StartsWith("/auth/callback", StringComparison.Ordinal);
            var page = isCallback ? "<!doctype html><meta charset=utf-8><title>AutoWeaver</title><body style='font-family:sans-serif;padding:40px'><h2>You can close this tab.</h2><p>Return to AutoWeaver to finish connecting your ChatGPT account.</p>" : "Not found";
            var body = Encoding.UTF8.GetBytes(page);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {(isCallback ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n"), timeout.Token);
            await stream.WriteAsync(body, timeout.Token);
            if (!isCallback) continue;   // a browser asking for a favicon, for example
            var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
            return query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
                .GroupBy(p => Uri.UnescapeDataString(p[0])).ToDictionary(g => g.Key, g => Uri.UnescapeDataString((g.First().ElementAtOrDefault(1) ?? "").Replace('+', ' ')));
        }
    }

    private sealed record TokenSet(string AccessToken, string RefreshToken, string IdToken, int ExpiresIn, string Scope);

    private static async Task<TokenSet> TokenRequestAsync(HttpClient http, Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = new FormUrlEncodedContent(form) };
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
        var root = doc.RootElement;
        string S(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        if (!response.IsSuccessStatusCode)
        {
            var error = S("error");
            var signInAgain = error is "invalid_grant" or "invalid_refresh_token" or "token_expired" or "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused";
            throw new AiProviderException(signInAgain ? AiFailure.Authentication : AiFailure.BadRequest,
                signInAgain ? "The ChatGPT sign-in has expired or was withdrawn. Sign in again." : $"ChatGPT sign-in failed ({AiProviders.Trim(error, 60)}).");
        }
        var expires = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds) ? seconds : 3600;
        return new(S("access_token"), S("refresh_token"), S("id_token"), expires, S("scope"));
    }

    // ------------------------------------------------------------------ ID token

    /// <summary>Checks the ID token's signature (JWKS from the discovery document), issuer, audience, expiry and nonce.</summary>
    internal static async Task<Dictionary<string, string>> ValidateIdTokenAsync(HttpClient http, string idToken, string clientId, string nonce, CancellationToken ct)
    {
        var parts = idToken.Split('.');
        if (parts.Length != 3) throw new InvalidDataException("The ID token is malformed.");
        using var header = JsonDocument.Parse(FromBase64Url(parts[0]));
        if (header.RootElement.GetProperty("alg").GetString() != "RS256") throw new InvalidDataException("The ID token uses an unexpected signature algorithm.");
        var kid = header.RootElement.TryGetProperty("kid", out var k) ? k.GetString() : null;
        using var discovery = JsonDocument.Parse(await http.GetStringAsync(Issuer + "/.well-known/openid-configuration", ct));
        var jwksUri = discovery.RootElement.GetProperty("jwks_uri").GetString()!;
        var issuer = discovery.RootElement.GetProperty("issuer").GetString()!;
        using var jwks = JsonDocument.Parse(await http.GetStringAsync(jwksUri, ct));
        var key = jwks.RootElement.GetProperty("keys").EnumerateArray().FirstOrDefault(j => kid == null || (j.TryGetProperty("kid", out var id) && id.GetString() == kid));
        if (key.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The ID token's signing key was not found.");
        using var rsa = RSA.Create(new RSAParameters { Modulus = FromBase64Url(key.GetProperty("n").GetString()!), Exponent = FromBase64Url(key.GetProperty("e").GetString()!) });
        if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("The ID token's signature is not valid.");
        using var payload = JsonDocument.Parse(FromBase64Url(parts[1]));
        var p = payload.RootElement;
        string S(string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var audience = p.TryGetProperty("aud", out var aud) ? aud.ValueKind == JsonValueKind.Array ? aud.EnumerateArray().Select(a => a.GetString()).ToList() : [aud.GetString()] : [];
        var expiry = p.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var x) ? DateTimeOffset.FromUnixTimeSeconds(x) : DateTimeOffset.MinValue;
        if (S("iss") != issuer) throw new InvalidDataException("The ID token comes from an unexpected issuer.");
        if (!audience.Contains(clientId)) throw new InvalidDataException("The ID token was not issued for AutoWeaver's client.");
        if (expiry < DateTimeOffset.UtcNow.AddMinutes(-2)) throw new InvalidDataException("The ID token has expired.");
        if (S("nonce") != nonce) throw new InvalidDataException("The ID token does not belong to this sign-in (nonce).");
        return new() { ["iss"] = S("iss"), ["sub"] = S("sub"), ["email"] = S("email") };
    }

    internal static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    // ------------------------------------------------------------------ access tokens, refresh, sign-out

    /// <summary>
    /// A valid access token, refreshed shortly before expiry. Refresh tokens rotate, so refreshes are serialised across
    /// processes (Studio and the Server Worker) and the new tokens are saved before they are used.
    /// </summary>
    public static async Task<string> AccessTokenAsync(AiAgent agent, HttpClient http, CancellationToken ct, AiAgentStore? store = null)
    {
        var account = Read(agent) ?? throw new AiProviderException(AiFailure.Authentication, $"'{agent.Name}' is not signed in to ChatGPT.");
        if (account.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5)) return account.AccessToken;
        using var mutex = CrossProcessLock.Create("ChatGPT-" + agent.Id);
        var owned = false;
        try
        {
            try { owned = mutex.WaitOne(TimeSpan.FromSeconds(30)); } catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw new AiProviderException(AiFailure.Timeout, "Another AutoWeaver process is renewing the ChatGPT sign-in.");
            // Another process may have refreshed meanwhile: use the saved record if it is fresh.
            store ??= new AiAgentStore();
            if (store.Load().Agents.FirstOrDefault(a => a.Id == agent.Id) is { } saved && Read(saved) is { } latest && latest.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5))
            { agent.ProtectedChatGpt = saved.ProtectedChatGpt; return latest.AccessToken; }
            var tokens = await TokenRequestAsync(http, new() { ["grant_type"] = "refresh_token", ["client_id"] = account.ClientId, ["refresh_token"] = account.RefreshToken, ["resource"] = Resource }, ct);
            account.AccessToken = tokens.AccessToken;
            if (tokens.RefreshToken.Length > 0) account.RefreshToken = tokens.RefreshToken;
            if (tokens.IdToken.Length > 0) account.IdToken = tokens.IdToken;
            account.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(tokens.ExpiresIn); account.SavedAt = DateTimeOffset.UtcNow;
            Write(agent, account);
            var current = store.Load();
            if (current.Agents.FirstOrDefault(a => a.Id == agent.Id) is { } entry) { entry.ProtectedChatGpt = agent.ProtectedChatGpt; store.Save(current); }
            return account.AccessToken;
        }
        finally { if (owned) mutex.ReleaseMutex(); }
    }

    /// <summary>Revokes the refresh token at OpenAI, then forgets the tokens (keeping the client id and host id for later).</summary>
    public static async Task<bool> SignOutAsync(AiAgent agent, HttpClient http, CancellationToken ct)
    {
        var account = Read(agent);
        if (account == null) return true;
        var revoked = false;
        try
        {
            using var discovery = JsonDocument.Parse(await http.GetStringAsync(Issuer + "/.well-known/openid-configuration", ct));
            var endpoint = discovery.RootElement.GetProperty("revocation_endpoint").GetString()!;
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = account.RefreshToken, ["token_type_hint"] = "refresh_token", ["client_id"] = account.ClientId }) };
            using var response = await http.SendAsync(request, ct);
            revoked = response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or OperationCanceledException) { }
        Write(agent, new Account { ClientId = account.ClientId, HostId = account.HostId, Email = account.Email });   // tokens cleared; ids kept
        return revoked;
    }

    public static bool SignedIn(AiAgent agent) { try { return Read(agent) is { AccessToken.Length: > 0 }; } catch (InvalidDataException) { return false; } }
}
