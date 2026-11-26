using System.IO;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>A consequential action an unattended run is waiting on, persisted so the Studio can answer it.</summary>
public sealed class AiApprovalRequest
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public string Workflow { get; set; } = "";
    public string Step { get; set; } = "";
    /// <summary>"action" (approve or reject an action) or "information" (the AI needs an answer only the owner has).</summary>
    public string Kind { get; set; } = "action";
    public string Action { get; set; } = "";
    public string Website { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>pending, approved, rejected, answered, expired.</summary>
    public string Status { get; set; } = "pending";
    public DateTimeOffset? DecidedAt { get; set; }
    /// <summary>The owner's answer to an "information" request (sent to the AI as the owner's instruction).</summary>
    public string Answer { get; set; } = "";
}

/// <summary>
/// The approval queue shared by the Server Worker and the Studio (a small file in the data folder). An unattended run
/// waits a limited time for an answer; silence is never approval: an unanswered request expires as "not approved".
/// Answers are given only inside AutoWeaver (no links, nothing that works without the owner's Windows session).
/// </summary>
public static class AiApprovals
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(AppPaths.DataRoot, "ai-approvals.json");

    private static List<AiApprovalRequest> Read()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<AiApprovalRequest>>(File.ReadAllText(FilePath)) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    private static T Update<T>(Func<List<AiApprovalRequest>, T> change)
    {
        lock (Gate)
        {
            using var mutex = CrossProcessLock.Create("ai-approvals");
            var owned = false;
            try
            {
                try { owned = mutex.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { owned = true; }
                var list = Read();
                foreach (var r in list.Where(r => r.Status == "pending" && r.ExpiresAt < DateTimeOffset.UtcNow)) { r.Status = "expired"; r.DecidedAt = r.ExpiresAt; }
                var result = change(list);
                // 0.20.0: without the cross-process lock nothing is written: another process may be writing, and a write
                // here could lose its change. A decision not saved stays pending (nothing is approved by it).
                if (!owned) return result;
                var keep = list.OrderByDescending(r => r.CreatedAt).Take(500).ToList();
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(keep, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, FilePath, true);
                return result;
            }
            finally { if (owned) mutex.ReleaseMutex(); }
        }
    }

    public static List<AiApprovalRequest> All() => Update(list => list.ToList());
    public static List<AiApprovalRequest> Pending() => All().Where(r => r.Status == "pending").ToList();

    public static AiApprovalRequest Create(AiApprovalRequest request) => Update(list => { list.Add(request); return request; });

    /// <summary>The owner's decision (approved, rejected or answered); refused once the request expired.</summary>
    public static bool Decide(string id, string status, string answer = "") => Update(list =>
    {
        if (list.FirstOrDefault(r => r.Id == id) is not { Status: "pending" } r || status is not ("approved" or "rejected" or "answered")) return false;
        r.Status = status; r.Answer = AiProviders.Trim(answer, 2000); r.DecidedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>Waits for the owner's decision; returns the request in its final state (expired when nobody answered).</summary>
    public static async Task<AiApprovalRequest> WaitAsync(string id, CancellationToken ct)
    {
        while (true)
        {
            var r = All().FirstOrDefault(x => x.Id == id) ?? new AiApprovalRequest { Id = id, Status = "expired" };
            if (r.Status != "pending") return r;
            await Task.Delay(TimeSpan.FromSeconds(TestIsolation.Active ? 0.3 : 3), ct);
        }
    }

    /// <summary>Tells the owner (WhatsApp alert, when configured) that a run waits for them. No link: answers are given in AutoWeaver.</summary>
    public static async Task NotifyAsync(AiApprovalRequest r, Action<string>? log)
    {
        if (TestIsolation.Active) { log?.Invoke("Approval notification: not sent from a test process."); return; }
        try
        {
            var settings = WhatsAppAlerts.Load();
            if (!settings.Enabled) { log?.Invoke("Approval notification: WhatsApp alerts are off; the request waits in AutoWeaver › Agents › Approvals."); return; }
            var throughVpn = true;
            try { throughVpn = JobReporting.Load().RouteThroughVpn; } catch { }
            using var client = ReportRoute.CreateClient(settings.Endpoint, throughVpn, TimeSpan.FromSeconds(15), out _);
            if (client == null) { log?.Invoke("Approval notification not sent: no verified VPN connection (alerts never use the normal connection)."); return; }
            var message = $"AutoWeaver needs your {(r.Kind == "information" ? "answer" : "approval")}\nWorkflow: {AiProviders.Trim(r.Workflow, 80)}\n{(r.Kind == "information" ? "Question" : "Proposed action")}: {AiProviders.Trim(r.Action, 120)}\nWebsite: {r.Website}\nAnswer in AutoWeaver › Agents › Approvals before {r.ExpiresAt.ToLocalTime():HH:mm}. No answer means not approved.";
            await WhatsAppAlerts.SendAsync(client, settings, message);
            log?.Invoke("Approval notification sent (WhatsApp).");
        }
        catch (Exception) { log?.Invoke("Approval notification could not be delivered; the request waits in AutoWeaver › Agents › Approvals."); }
    }
}
