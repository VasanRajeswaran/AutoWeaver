using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>One AI request as recorded in the usage ledger (no prompt, no answer, no page content: counts only).</summary>
public sealed record AiUsageEntry(DateTimeOffset At, string AgentId, string Agent, string Provider, string Model, string Kind, string Workflow,
    int InputTokens, int OutputTokens, bool Succeeded, string Error);

/// <summary>
/// The AI usage ledger: one JSON line per request in the data folder, appended by every process (Studio, Background,
/// Server Worker), so the AI Completion Agents window can show usage and failures without the agents file being
/// rewritten from several processes. It holds counts and model names only, never prompts, answers or credentials.
/// </summary>
public static class AiUsageLedger
{
    private const long MaximumBytes = 4 * 1024 * 1024;
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(AppPaths.DataRoot, "ai-usage.jsonl");

    public static void Record(AiAgent agent, string model, string kind, string workflow, int inputTokens, int outputTokens, bool succeeded, string error = "")
    {
        try
        {
            var line = JsonSerializer.Serialize(new AiUsageEntry(DateTimeOffset.UtcNow, agent.Id, agent.Name, agent.Provider, model, kind, workflow,
                inputTokens, outputTokens, succeeded, AiProviders.Trim(error, 300)));
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaximumBytes) File.Move(FilePath, FilePath + ".1", true);   // keep one older file
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        using var writer = new StreamWriter(stream);
                        writer.WriteLine(line);
                        break;
                    }
                    catch (IOException) when (attempt < 5) { Thread.Sleep(40); }   // another process is appending
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* usage is informational: never fail a run for it */ }
    }

    /// <summary>The most recent entries first (both the current and the older file).</summary>
    public static List<AiUsageEntry> Read(int maximum = 5000)
    {
        var entries = new List<AiUsageEntry>();
        foreach (var path in new[] { FilePath, FilePath + ".1" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (line.Length == 0) continue;
                    try { if (JsonSerializer.Deserialize<AiUsageEntry>(line) is { } entry) entries.Add(entry); }
                    catch (JsonException) { /* a line cut by a crash */ }
                }
            }
            catch (IOException) { }
        }
        return entries.OrderByDescending(e => e.At).Take(maximum).ToList();
    }
}

/// <summary>
/// "Latest compatible" model upkeep: at most once a day per agent, before a scheduled run that uses AI, the catalog is
/// read through that run's own network route and a newer model is adopted only after it passes the connection test.
/// </summary>
public static class AiModelRefresh
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    public static bool Due(AiAgent agent, AiAgentSettings settings) => settings.AutoRefreshModels && agent.Enabled && agent.ModelChoice == "latest"
        && (agent.CatalogFetchedAt == null || DateTimeOffset.UtcNow - agent.CatalogFetchedAt > Interval);

    public static async Task RefreshDueAsync(Uri gateway, IEnumerable<string> agentIds, Action<string> log, CancellationToken ct)
    {
        var store = new AiAgentStore();
        AiAgentSettings settings;
        try { settings = store.Load(); } catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { return; }
        foreach (var id in agentIds.Distinct())
        {
            if (settings.Find(id) is not { } agent || !Due(agent, settings)) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            string outcome;
            try { outcome = await AiAgentVerifier.RefreshLatestAsync(agent, gateway, timeout.Token); }
            catch (Exception ex) when (ex is AiProviderException or OperationCanceledException or HttpRequestException or IOException)
            {
                if (ct.IsCancellationRequested) throw;
                agent.CatalogFetchedAt = DateTimeOffset.UtcNow; agent.CatalogError = ex.Message;   // retry tomorrow, keep the verified model
                outcome = $"could not read the model list ({ex.Message}); '{agent.EffectiveModel}' is kept";
            }
            log($"AI Completion Agent '{agent.Name}' daily model check: {outcome}");
            try
            {
                // Merge into the latest file: only this agent's model fields change (the window may have saved meanwhile).
                var latest = store.Load();
                if (latest.Agents.FirstOrDefault(a => a.Id == agent.Id) is { } saved)
                {
                    saved.Model = agent.Model; saved.VerifiedModel = agent.VerifiedModel; saved.Catalog = agent.Catalog; saved.CatalogFetchedAt = agent.CatalogFetchedAt;
                    saved.CatalogError = agent.CatalogError; saved.Capabilities = agent.Capabilities; saved.LastChecks = agent.LastChecks; saved.LastTestedAt = agent.LastTestedAt;
                    store.Save(latest);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { log("The model check result could not be saved: " + ex.Message); }
        }
    }
}
