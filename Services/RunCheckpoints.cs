using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Restart checkpoints for scheduled runs. Just before each direct page load (a navigate step) the run saves where it
/// is: the request, the step and the run's variables (DPAPI-protected: run inputs may be private). When the Server
/// Worker restarts in the middle of a run, a continuation starts at that page load with the same browser profile (so
/// sign-ins survive); steps before it, including any submissions, are never repeated. Only straight workflows (no
/// conditions or groups), only a checkpoint after the first step, and only within 30 minutes of the interruption.
/// </summary>
public static class RunCheckpoints
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoWeaver.RunCheckpoint.v1");
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(30);

    public sealed class Checkpoint
    {
        public string JobId { get; set; } = "";
        public string StepId { get; set; } = "";
        public int Index { get; set; }
        public string Label { get; set; } = "";
        public DateTimeOffset SavedAt { get; set; }
        public BackgroundExecutionRequest Request { get; set; } = new();
        public Dictionary<string, string> Variables { get; set; } = new();
    }

    public static string FolderFor(string queueRoot) => Path.Combine(queueRoot, "Checkpoints");

    internal static void Save(string file, BackgroundExecutionRequest request, WorkflowStep step, int index, IDictionary<string, string> variables, WorkflowVariables? vars)
    {
        try
        {
            var checkpoint = new Checkpoint
            {
                JobId = Path.GetFileNameWithoutExtension(file), StepId = step.Id, Index = index, Label = step.Label, SavedAt = DateTimeOffset.UtcNow, Request = request,
                Variables = variables.Where(v => !v.Key.Contains('.')).ToDictionary(v => v.Key, v => v.Value),
            };
            var plain = JsonSerializer.SerializeToUtf8Bytes(checkpoint);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var temp = file + ".tmp";
                File.WriteAllBytes(temp, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
                File.Move(temp, file, true);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { /* a run never fails for its checkpoint */ }
    }

    public static Checkpoint? Read(string file)
    {
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(file), Entropy, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<Checkpoint>(plain); } finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException) { return null; }
    }

    public static void Delete(string? file) { try { if (file != null && File.Exists(file)) File.Delete(file); } catch (IOException) { } }

    /// <summary>
    /// After a worker start: for each scheduled run that the restart interrupted and that has a recent checkpoint, a
    /// continuation is queued. Every checkpoint file is removed afterwards (each is used at most once).
    /// </summary>
    public static List<string> ResumeInterrupted(BackgroundJobStore store, DateTimeOffset now)
    {
        var notes = new List<string>();
        var folder = FolderFor(store.RootDirectory);
        if (!Directory.Exists(folder)) return notes;
        var jobs = store.GetJobs().ToDictionary(j => j.Id);
        foreach (var file in Directory.GetFiles(folder, "*.json"))
        {
            var checkpoint = Read(file);
            var id = Path.GetFileNameWithoutExtension(file);
            if (!jobs.TryGetValue(id, out var job) || job.Status == BackgroundJobStatus.Running) continue;   // a run still in progress keeps its file
            Delete(file);
            if (checkpoint == null || job.Status != BackgroundJobStatus.Interrupted || job.ScheduleId == null || now - checkpoint.SavedAt > MaximumAge) continue;
            var request = checkpoint.Request;
            request.Options.ResumeAtStepId = checkpoint.StepId;
            foreach (var (name, value) in checkpoint.Variables) request.Options.Variables[name] = value;
            var continuation = store.Enqueue(request, now);
            notes.Add($"'{request.Workflow.Name}' was interrupted by a restart; it continues from step {checkpoint.Index + 1} '{checkpoint.Label}' (job {continuation.Id[..8]}).");
        }
        return notes;
    }
}
