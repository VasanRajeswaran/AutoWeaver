using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Restart checkpoints for scheduled runs. Just before each direct page load (a navigate step) the run saves where it
/// is, with DPAPI protection. The new browser session starts at the saved direct navigation, without
/// replaying the prefix. Only straight workflows with an unchanged source and schedule are eligible.
/// </summary>
public static class RunCheckpoints
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoWeaver.RunCheckpoint.v1");
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(30);

    public sealed class Checkpoint
    {
        public string JobId { get; set; } = "";
        public string? Source { get; set; }
        public Dictionary<string,string>? Choices { get; set; }
        public string StepId { get; set; } = "";
        public int Index { get; set; }
        public string Label { get; set; } = "";
        public DateTimeOffset SavedAt { get; set; }
        public BackgroundExecutionRequest Request { get; set; } = new();
        public Dictionary<string, string> Variables { get; set; } = new();
    }

    public static string FolderFor(string queueRoot) => Path.Combine(queueRoot, "Checkpoints");

    private static string Digest(Workflow workflow, Recipes.RecipeRunManifest? manifest)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            workflow.Id, workflow.StartUrl, workflow.BrowserProfile, workflow.Nests, workflow.Groups,
            workflow.Steps, workflow.ConsolePolicy, workflow.UseAiRecovery,
            DefaultRevision = manifest?.Versions.Single(v => v.Latest && v.RecipeId == manifest.DefaultRecipeId).RevisionId
        });
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static void ValidateSource(Workflow source, BackgroundExecutionRequest request)
    {
        var fresh = new ReplayOptions { UseRecipeDefault = request.Options.UseRecipeDefault };
        var manifest = Recipes.RecipeRunPreparation.Prepare(source, fresh);
        if (manifest?.MatchingEnabled == true || request.RestartDigest != Digest(source,manifest))
            throw new InvalidDataException("The workflow or default recipe changed since the restart checkpoint.");
        ValidateStart(source,request.Options);
    }

    internal static void ValidateStart(Workflow workflow, ReplayOptions options)
    {
        if (options.ResumeAtStepId is not { } id) return;
        var enabled = workflow.Steps.Where(s=>s.Enabled).ToArray();
        var matches = enabled.Where(s=>s.Id==id).ToArray();
        if (options.RepeatCount != 1 || options.RecipeManifest?.MatchingEnabled == true || WorkflowLogic.UsesFlow(workflow) ||
            matches.Length != 1 || enabled[0].Id == id || matches[0] is not { Kind:"navigate", Value:not "checkpoint", Context.Page:"main" } ||
            matches[0].NestId.Length != 0 || matches[0].Context.Frames.Count != 0)
            throw new InvalidDataException("Restart checkpoint is not a unique, enabled main page navigation in this workflow.");
        foreach (var slot in StepNests.Slots(workflow,enabled))
            if (slot.Nest != null && (options.ResumeNestChoices == null ||
                !options.ResumeNestChoices.TryGetValue(slot.Nest.Id,out var chosen) || !slot.Steps.Any(s=>s.Id==chosen)))
                throw new InvalidDataException("Restart checkpoint has no matching choice for a recorded nest.");
    }

    internal static void Save(string file, BackgroundExecutionRequest request, WorkflowStep step, int index,
        IDictionary<string, string> variables, WorkflowVariables? vars, Dictionary<string,string>? choices = null)
    {
        try
        {
            if (request.Options.RecipeManifest is { MatchingEnabled: true })
            {
                // The current restart format has no confirmed server-side effect journal.
                // Never replay a pre-switch checkpoint after an adaptive run was interrupted.
                Delete(file); return;
            }
            var checkpoint = new Checkpoint
            {
                JobId = Path.GetFileNameWithoutExtension(file), StepId = step.Id, Index = index, Label = step.Label, SavedAt = DateTimeOffset.UtcNow, Request = request,
                Source = request.Workflow.FilePath, Choices = choices,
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // An older checkpoint may now point behind the current page.
            InvalidateBeforeAction(file);
        }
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

    // A locked checkpoint must stop dispatch. Otherwise a later restart can repeat the action.
    internal static void InvalidateBeforeAction(string? file)
    {
        if (file == null) return;
        try { File.Delete(file); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException("Could not retire the restart checkpoint. Review the run before continuing.", ex); }
    }

    public static void Delete(string? file)
    {
        try { if (file != null) File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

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
            var id = Path.GetFileNameWithoutExtension(file);
            if (!jobs.TryGetValue(id, out var job)) { Delete(file); continue; }
            if (job.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused) continue;
            var checkpoint = Read(file);
            Delete(file);
            if (File.Exists(file) || checkpoint == null || checkpoint.JobId != id || job.CancelRequested ||
                !job.RestartEligible || job.Status != BackgroundJobStatus.Interrupted || job.ScheduleId == null ||
                now - checkpoint.SavedAt > MaximumAge || checkpoint.SavedAt > now.AddMinutes(1)) continue;
            try
            {
                var request = checkpoint.Request;
                if (request?.Workflow == null || request.Options == null || request.ProfileSession ||
                    request.Options.RecipeManifest?.MatchingEnabled == true || request.Workflow.Id != job.WorkflowId ||
                    request.CredentialScope != job.ScheduleId || request.Workflow.BrowserProfile != job.BrowserProfile ||
                    checkpoint.Variables == null || checkpoint.Source == null && !TestIsolation.Active ||
                    string.IsNullOrEmpty(checkpoint.StepId)) throw new InvalidDataException();
                using var keyScope = WorkflowKeys.Unattended(job.ScheduleId);
                request.Workflow.FilePath = checkpoint.Source;
                request.Options.ResumeAtStepId = checkpoint.StepId;
                request.Options.ResumeNestChoices = checkpoint.Choices;
                ValidateStart(request.Workflow,request.Options);
                var slots = StepNests.Slots(request.Workflow,request.Workflow.Steps);
                if (checkpoint.Index <= 0 || checkpoint.Index >= slots.Count || slots[checkpoint.Index].Steps[0].Id != checkpoint.StepId)
                    throw new InvalidDataException();
                request.RestartDigest = Digest(request.Workflow,request.Options.RecipeManifest);
                foreach (var (name, value) in checkpoint.Variables) request.Options.Variables[name] = value;
                var continuation = store.EnqueueRestart(request, job, now);
                notes.Add($"'{request.Workflow.Name}' was interrupted by a restart. It continues from step {checkpoint.Index + 1} '{checkpoint.Label}' (job {continuation.Id[..8]}).");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                InvalidOperationException or ArgumentException or JsonException or CryptographicException)
            {
                notes.Add($"Skipped restart of job {id[..8]}. Its checkpoint, schedule or workflow could not be verified ({ex.GetType().Name}).");
            }
        }
        return notes;
    }
}
