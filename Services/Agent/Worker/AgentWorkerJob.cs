using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services.Agent.Worker;

// =====================================================================================================================
// 0.19.2 components (design and status: docs/autonomy/WORKER-AGENT-DESIGN.md). The envelope that WOULD hand an
// authorised agent task to the Server Worker. NOTHING in the production Server Worker reads it: only test processes (the
// unit tests and --agent-worker-check) use these types. No secret ever appears in a job: the model is named by reference
// and a worker would read its key from its own DPAPI store under its own Windows account.
// =====================================================================================================================

/// <summary>Which AI Completion Agent the worker uses, by reference only (never a key, token or endpoint secret).</summary>
public sealed class AgentWorkerModelRef
{
    /// <summary>The AI Completion Agent's id (32 hex characters) in the worker account's own agent store.</summary>
    public string AgentId { get; set; } = "";
    /// <summary>The provider the person approved (openai, anthropic…): a different provider under the same id is refused.</summary>
    public string Provider { get; set; } = "";
    /// <summary>The model the person approved: a different effective model under the same id is refused.</summary>
    public string Model { get; set; } = "";
}

/// <summary>The network route the job needs. Only "protected" exists: a VPN tunnel or a configured proxy, never direct.</summary>
public sealed class AgentWorkerRoute
{
    public const string Protected = "protected";
    /// <summary>Must be <see cref="Protected"/>. A job without a route requirement is refused.</summary>
    public string Requirement { get; set; } = "";
    /// <summary>Optional: one VPN profile id; empty = the worker's normal automatic choice of a verified protected route.</summary>
    public string VpnProfileId { get; set; } = "";
}

/// <summary>What the person approved, as the app recorded it when they sent the task to the worker, sealed by the app.</summary>
public sealed class AgentWorkerApproval
{
    /// <summary>The policy exactly as the person approved it. The job's own policy may be narrower, never broader.</summary>
    public AgentPolicy Policy { get; set; } = new();
    /// <summary>SHA-256 (hex) of <see cref="Policy"/> in canonical JSON.</summary>
    public string PolicyHash { get; set; } = "";
    public DateTimeOffset ApprovedAt { get; set; }
    /// <summary>Where the person approved it: "app" (a confirmation card) or "check" (the check's stand-in person).</summary>
    public string Via { get; set; } = "app";
    /// <summary>HMAC-SHA256 (base64) over the whole job except this field, with the per-account seal key (<see cref="AgentWorkerSeal"/>).</summary>
    public string Seal { get; set; } = "";
}

/// <summary>
/// An agent task handed to the worker: one task, its goal, its frozen policy and what the person approved. What happens
/// to an action outside the authorised scope (Pause / Stop) is part of the policy (<see cref="AgentPolicy.WhenOutOfScope"/>),
/// decided by the permission engine like everywhere else; the job has no rule of its own.
/// </summary>
public sealed class AgentWorkerJob
{
    public const int CurrentSchema = 2;
    public const string BackgroundEngine = "background";
    public static readonly TimeSpan LongestValidity = TimeSpan.FromDays(7);

    public int Schema { get; set; } = CurrentSchema;
    public string JobId { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>The agent task (AgentTaskStore id) this job runs or continues.</summary>
    public string TaskId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>After this moment the worker refuses to start or resume the job (the person approves again).</summary>
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddDays(1);
    public string Goal { get; set; } = "";
    /// <summary>Where a new task starts (http/https), or empty. A resumed task re-opens its own last address.</summary>
    public string StartUrl { get; set; } = "";
    /// <summary>The policy the worker runs with (frozen; equal to or narrower than <see cref="AgentWorkerApproval.Policy"/>).</summary>
    public AgentPolicy Policy { get; set; } = new();
    public int PolicyVersion { get; set; } = 1;
    public AgentWorkerModelRef Model { get; set; } = new();
    /// <summary>Always "background" (the worker has no Studio window).</summary>
    public string Engine { get; set; } = BackgroundEngine;
    public AgentWorkerRoute? Route { get; set; }
    /// <summary>After an interruption (worker restart, provider outage) the worker may continue the task by itself. Never for an uncertain outcome.</summary>
    public bool ResumeAfterInterruption { get; set; } = true;
    public AgentWorkerApproval? Approval { get; set; }
}

/// <summary>A job the worker will not run, with every reason found. Thrown or returned before any route or browser starts.</summary>
public sealed class AgentWorkerJobRefusedException(IReadOnlyList<string> problems)
    : Exception("The agent job was refused: " + string.Join("; ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>
/// The per-account seal key: 32 random bytes protected with DPAPI (CurrentUser) in the data folder. The app that creates
/// a job and the worker that verifies it must run under the same Windows account. Another account cannot read the key,
/// so it cannot forge a job or an answer. (Malware running as the same account can: see the design's security section.)
/// </summary>
public sealed class AgentWorkerSeal
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoWeaver.AgentWorker.Seal.v1");
    private readonly byte[] _key;

    public AgentWorkerSeal(byte[] key)
    {
        if (key is not { Length: >= 32 }) throw new ArgumentException("The seal key must have at least 32 bytes.", nameof(key));
        _key = key.ToArray();
    }

    public static string DefaultFolder => Path.Combine(AppPaths.DataRoot, "agent-worker");

    /// <summary>
    /// The account's seal key. <paramref name="create"/>: the app creates it the first time it seals a job; the worker
    /// never creates one (a missing key means nothing it reads can be trusted, so every job is refused).
    /// </summary>
    public static AgentWorkerSeal ForCurrentUser(string? folder = null, bool create = false)
    {
        folder ??= DefaultFolder;
        var path = Path.Combine(folder, "seal.key");
        if (!File.Exists(path))
        {
            if (!create) throw new InvalidDataException("This Windows account has no agent job seal key, so no agent job can be verified.");
            Directory.CreateDirectory(folder);
            var fresh = RandomNumberGenerator.GetBytes(32);
            try
            {
                var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                File.WriteAllBytes(temp, ProtectedData.Protect(fresh, Entropy, DataProtectionScope.CurrentUser));
                try { File.Move(temp, path, overwrite: false); }
                catch (IOException) { File.Delete(temp); }   // created meanwhile by another process: use that one
            }
            finally { CryptographicOperations.ZeroMemory(fresh); }
        }
        byte[] plain;
        try { plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { throw new InvalidDataException("The agent job seal key cannot be read by this Windows account (another account, or a damaged key)."); }
        try { return new AgentWorkerSeal(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>HMAC-SHA256 of the purpose and the canonical text (base64). Purposes keep a job seal from passing as an answer seal.</summary>
    public string Sign(string purpose, string canonical) =>
        Convert.ToBase64String(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(purpose + "\n" + canonical)));

    public bool Verify(string purpose, string canonical, string seal)
    {
        byte[] given;
        try { given = Convert.FromBase64String(seal ?? ""); } catch (FormatException) { return false; }
        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(purpose + "\n" + canonical));
        return given.Length == expected.Length && CryptographicOperations.FixedTimeEquals(given, expected);
    }
}

/// <summary>Reading, writing, sealing and validating agent jobs. Pure and deterministic (apart from the clock passed in).</summary>
public static class AgentWorkerJobs
{
    public const int MaximumBytes = 256 * 1024;
    public const string JobPurpose = "agent-worker-job";
    private static readonly Regex Hex32 = new("^[a-f0-9]{32}$", RegexOptions.Compiled);

    /// <summary>Strict: an unknown property anywhere (an injected "ProtectedKey", "RequireProtectedRoute"…) refuses the job.</summary>
    private static readonly JsonSerializerOptions Strict = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions Canonical = new() { WriteIndented = false };

    public static string Serialize(AgentWorkerJob job) => JsonSerializer.Serialize(job, Indented);

    /// <summary>Parses a job (strict). Throws <see cref="AgentWorkerJobRefusedException"/> for anything unreadable.</summary>
    public static AgentWorkerJob Parse(string json)
    {
        if (json == null || Encoding.UTF8.GetByteCount(json) > MaximumBytes) throw new AgentWorkerJobRefusedException(["the job file is empty or larger than 256 KB"]);
        try
        {
            using (var doc = JsonDocument.Parse(json))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new AgentWorkerJobRefusedException(["the job file is not a JSON object"]);
                if (!doc.RootElement.TryGetProperty(nameof(AgentWorkerJob.Schema), out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var number) || number != AgentWorkerJob.CurrentSchema)
                    throw new AgentWorkerJobRefusedException([$"unsupported job schema (this AutoWeaver reads schema {AgentWorkerJob.CurrentSchema} only)"]);
            }
            return JsonSerializer.Deserialize<AgentWorkerJob>(json, Strict) ?? throw new AgentWorkerJobRefusedException(["the job file is empty"]);
        }
        catch (JsonException ex) { throw new AgentWorkerJobRefusedException(["the job file is not a valid agent job (" + AiProviders.Trim(ex.Message, 160) + ")"]); }
        catch (FormatException ex) { throw new AgentWorkerJobRefusedException(["the job file is not a valid agent job (" + AiProviders.Trim(ex.Message, 160) + ")"]); }
        catch (InvalidOperationException ex) { throw new AgentWorkerJobRefusedException(["the job file is not a valid agent job (" + AiProviders.Trim(ex.Message, 160) + ")"]); }
    }

    // ---- at rest: DPAPI (CurrentUser), like the existing worker's protected request files

    private static readonly byte[] FileEntropy = Encoding.UTF8.GetBytes("AutoWeaver.AgentWorker.Job.v1");

    public static void WriteFile(string path, AgentWorkerJob job)
    {
        var plain = Encoding.UTF8.GetBytes(Serialize(job));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllBytes(temp, ProtectedData.Protect(plain, FileEntropy, DataProtectionScope.CurrentUser));
            File.Move(temp, path, overwrite: true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>Reads a protected job file. Refused when it cannot be decrypted by this account or is not a valid job.</summary>
    public static AgentWorkerJob ReadFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > MaximumBytes * 2) throw new AgentWorkerJobRefusedException(["the job file is missing or too large"]);
        byte[] plain;
        try { plain = ProtectedData.Unprotect(File.ReadAllBytes(path), FileEntropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { throw new AgentWorkerJobRefusedException(["the job file cannot be decrypted by this Windows account (written by another account, or altered)"]); }
        try { return Parse(Encoding.UTF8.GetString(plain)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // ---- sealing

    public static string PolicyHash(AgentPolicy policy) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(policy, Canonical))).ToLowerInvariant();

    /// <summary>The canonical text the seal covers: the whole job, in canonical JSON, with the seal itself empty.</summary>
    public static string CanonicalText(AgentWorkerJob job)
    {
        var node = JsonSerializer.SerializeToNode(job, Canonical)!.AsObject();
        if (node[nameof(AgentWorkerJob.Approval)] is JsonObject approval) approval[nameof(AgentWorkerApproval.Seal)] = "";
        return node.ToJsonString(Canonical);
    }

    /// <summary>
    /// The app's side, when the person confirms "continue in the background" on a card that shows the policy: records
    /// what they approved and seals the job. <paramref name="approved"/> is the policy shown on the card; the job runs
    /// <paramref name="policy"/> (null: the same). Not called by any shipped UI in this build (tests and checks only).
    /// </summary>
    public static AgentWorkerJob Create(string taskId, string goal, string startUrl, AgentPolicy approved, AgentWorkerModelRef model, AgentWorkerSeal seal,
        AgentPolicy? policy = null, string vpnProfileId = "", DateTimeOffset? now = null, TimeSpan? validFor = null, int policyVersion = 1, string via = "app")
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var job = new AgentWorkerJob
        {
            TaskId = taskId, Goal = goal, StartUrl = startUrl, Policy = (policy ?? approved).Clone(), PolicyVersion = policyVersion,
            Model = new AgentWorkerModelRef { AgentId = model.AgentId, Provider = model.Provider, Model = model.Model },
            Route = new AgentWorkerRoute { Requirement = AgentWorkerRoute.Protected, VpnProfileId = vpnProfileId },
            CreatedAt = at, ExpiresAt = at + (validFor ?? TimeSpan.FromDays(1)),
            Approval = new AgentWorkerApproval { Policy = approved.Clone(), PolicyHash = PolicyHash(approved), ApprovedAt = at, Via = via },
        };
        Seal(job, seal);
        return job;
    }

    public static void Seal(AgentWorkerJob job, AgentWorkerSeal seal)
    {
        job.Approval ??= new AgentWorkerApproval();
        job.Approval.Seal = "";
        job.Approval.Seal = seal.Sign(JobPurpose, CanonicalText(job));
    }

    /// <summary>
    /// Every reason the worker must not run this job (empty: it may). Checked before any route, model or browser starts:
    /// schema, identities, engine (Background only), route requirement (protected), limits, expiry, the person's approval
    /// (policy hash, seal) and that the job's policy is not broader than what the person approved.
    /// </summary>
    public static List<string> Validate(AgentWorkerJob job, AgentWorkerSeal? seal, DateTimeOffset now)
    {
        var problems = new List<string>();
        if (job == null) return ["no job"];
        if (job.Schema != AgentWorkerJob.CurrentSchema) problems.Add($"unsupported job schema {job.Schema}");
        if (!Hex32.IsMatch(job.JobId ?? "")) problems.Add("the job id is not valid");
        if (!Hex32.IsMatch(job.TaskId ?? "")) problems.Add("the task id is not valid");
        if (string.IsNullOrWhiteSpace(job.Goal) || job.Goal.Length > 8000) problems.Add("the goal is missing or too long");
        if (job.StartUrl is { Length: > 0 } start && !(Uri.TryCreate(start, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")) problems.Add("the start address is not an http(s) address");
        if (job.Engine != AgentWorkerJob.BackgroundEngine) problems.Add($"the engine must be the Background engine (the worker has no Studio window), not '{job.Engine}'");
        if (job.Route == null || string.IsNullOrEmpty(job.Route.Requirement)) problems.Add("the job has no route requirement (it must require a protected route: VPN tunnel or proxy)");
        else if (job.Route.Requirement != AgentWorkerRoute.Protected) problems.Add($"the route requirement must be '{AgentWorkerRoute.Protected}', not '{job.Route.Requirement}' (agent jobs never run on the direct route)");
        if (job.Route is { VpnProfileId.Length: > 0 } r)
            try { VpnProfileStore.ValidateId(r.VpnProfileId); } catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { problems.Add("the VPN profile id is not valid"); }
        if (job.PolicyVersion < 1) problems.Add("the policy version is not valid");
        if (job.Model == null || !Hex32.IsMatch(job.Model.AgentId ?? "") || string.IsNullOrWhiteSpace(job.Model.Provider) || string.IsNullOrWhiteSpace(job.Model.Model))
            problems.Add("the model reference (agent id, provider, model) is incomplete");
        // Validated on a copy: AgentPolicy.Validate normalises some values, which must never change the sealed job.
        if (job.Policy == null) problems.Add("the job has no policy");
        else
            try { job.Policy.Clone().Validate(); } catch (InvalidDataException ex) { problems.Add("the policy is not valid: " + ex.Message); }
        if (job.ExpiresAt <= now) problems.Add("the job's approval has expired; approve it again in AutoWeaver");
        if (job.ExpiresAt - job.CreatedAt > AgentWorkerJob.LongestValidity) problems.Add("the job is valid for longer than 7 days");
        if (job.CreatedAt > now.AddMinutes(10)) problems.Add("the job was created in the future (clock or file problem)");
        if (job.Approval == null || job.Approval.Policy == null) { problems.Add("the job has no record of the person's approval"); return problems; }
        if (PolicyHash(job.Approval.Policy) != job.Approval.PolicyHash) problems.Add("the approved policy does not match its recorded hash (altered)");
        if (seal == null) problems.Add("no seal key: the job's approval cannot be verified");
        else if (!seal.Verify(JobPurpose, CanonicalText(job), job.Approval.Seal)) problems.Add("the job's seal does not verify (altered after the person approved it, or sealed by another account)");
        if (job.Policy != null)
            foreach (var wider in AgentWorkerPolicyScope.Broadening(job.Approval.Policy, job.Policy)) problems.Add("the job's policy is broader than the person approved: " + wider);
        return problems;
    }

    /// <summary>Validate, throwing <see cref="AgentWorkerJobRefusedException"/> with every reason.</summary>
    public static void Require(AgentWorkerJob job, AgentWorkerSeal? seal, DateTimeOffset now)
    {
        var problems = Validate(job, seal, now);
        if (problems.Count > 0) throw new AgentWorkerJobRefusedException(problems);
    }
}

/// <summary>
/// Is a policy within another? The field-by-field comparison is the runtime's own (<see cref="AgentPolicyComparison"/>,
/// matrix row C1: the same check that decides whether a chat instruction narrows or widens); the worker adds only two
/// fail-closed rules of its own: recorded spending may never go down, and a property the comparison does not know (a
/// field added later, at the top level or in the purchase scope) must be identical, or it counts as broader.
/// </summary>
public static class AgentWorkerPolicyScope
{
    /// <summary>The policy properties <see cref="AgentPolicyComparison"/> compares (everything else must be equal).</summary>
    private static readonly string[] Known =
    [
        nameof(AgentPolicy.Mode), nameof(AgentPolicy.WhenOutOfScope), nameof(AgentPolicy.AutoApprove), nameof(AgentPolicy.ApproveSubmissions), nameof(AgentPolicy.SubmissionSites),
        nameof(AgentPolicy.ApproveAccountChanges), nameof(AgentPolicy.AccountChangeSites), nameof(AgentPolicy.ApproveUploads), nameof(AgentPolicy.ApprovePurchases),
        nameof(AgentPolicy.AllowedSiteSuffixes), nameof(AgentPolicy.AllowUnblockingDefaultTypes), nameof(AgentPolicy.AllowFill), nameof(AgentPolicy.AutoSubmit),
        nameof(AgentPolicy.AllowedSites), nameof(AgentPolicy.BlockedSites), nameof(AgentPolicy.AllowDownloads), nameof(AgentPolicy.DownloadFolder), nameof(AgentPolicy.MaxDownloadBytes),
        nameof(AgentPolicy.BlockedDownloadTypes), nameof(AgentPolicy.AllowUploads), nameof(AgentPolicy.UploadFolders), nameof(AgentPolicy.Purchases),
        nameof(AgentPolicy.MaxActions), nameof(AgentPolicy.MaxMinutes), nameof(AgentPolicy.MaxCostUsd),
    ];
    private static readonly string[] KnownPurchase =
    [
        nameof(PurchasePolicy.Merchants), nameof(PurchasePolicy.Currency), nameof(PurchasePolicy.MaxPerOrder), nameof(PurchasePolicy.MaxTotal), nameof(PurchasePolicy.Spent),
        nameof(PurchasePolicy.DeliveryPostcodes), nameof(PurchasePolicy.DeliveryCountries),
    ];

    /// <summary>Every way <paramref name="candidate"/> grants more than <paramref name="approved"/> (empty: within it).</summary>
    public static List<string> Broadening(AgentPolicy approved, AgentPolicy candidate)
    {
        var wider = AgentPolicyComparison.Widenings(approved, candidate).Select(w => w + " widened").ToList();
        if ((candidate.Purchases?.Spent ?? 0) < (approved.Purchases?.Spent ?? 0)) wider.Add("spending already recorded was reduced");
        // The comparison treats the cost limit as a plain number, but 0 means NO cost limit (the runtime's LimitReached):
        // removing a limit is broader (reported to WS-A as a defect of AgentPolicyComparison; fail closed here meanwhile).
        if (approved.MaxCostUsd > 0 && candidate.MaxCostUsd <= 0) wider.Add("the cost limit removed (0 = no limit)");
        var a = JsonSerializer.SerializeToNode(approved)!.AsObject();
        var c = JsonSerializer.SerializeToNode(candidate)!.AsObject();
        wider.AddRange(UnknownDifferences(a, c, Known, ""));
        if (a[nameof(AgentPolicy.Purchases)] is JsonObject ap && c[nameof(AgentPolicy.Purchases)] is JsonObject cp) wider.AddRange(UnknownDifferences(ap, cp, KnownPurchase, "purchase scope: "));
        return wider;
    }

    /// <summary>Properties this code does not know must be identical (a new permission added later is never widened silently).</summary>
    internal static IEnumerable<string> UnknownDifferences(JsonObject approved, JsonObject candidate, IReadOnlyCollection<string>? known = null, string prefix = "")
    {
        known ??= Known;
        foreach (var name in approved.Select(p => p.Key).Union(candidate.Select(p => p.Key)).Where(n => !known.Contains(n)).Distinct())
        {
            var x = approved[name]?.ToJsonString() ?? "null";
            var y = candidate[name]?.ToJsonString() ?? "null";
            if (x != y) yield return $"{prefix}'{name}' differs from the approved value (not a setting the worker can compare, so any change is refused)";
        }
    }
}
