using AutoWeaver.Models;

namespace AutoWeaver.Services.Recipes;

public sealed class RecipeRunManifest
{
    public string WorkflowId { get; set; } = "";
    public string DefaultRecipeId { get; set; } = "";
    public bool MatchingEnabled { get; set; }
    public List<RecipeRunVersion> Versions { get; set; } = [];
}
public sealed class RecipeRunVersion
{
    public string RecipeId { get; set; } = "";
    public string RevisionId { get; set; } = "";
    public string Name { get; set; } = "";
    public int Number { get; set; }
    public bool Latest { get; set; }
    public RecipeRecording Recording { get; set; } = new();
}

internal static class RecipeRunPreparation
{
    internal static RecipeRunManifest? Prepare(Workflow workflow, ReplayOptions options)
    {
        if (!options.UseRecipeDefault) { options.RecipeManifest = null; return null; }
        var manifest = options.RecipeManifest;
        if (manifest == null && workflow.FilePath is { } path
            && System.IO.Path.GetExtension(path).Equals(".awflow", StringComparison.OrdinalIgnoreCase))
            manifest = WorkflowDatabase.PinRecipes(path, options.IncludePreviousRecipeVersions);
        if (manifest == null) return null;
        if (manifest.WorkflowId != workflow.Id) throw new System.IO.InvalidDataException("The recipe manifest belongs to another workflow.");
        var selected = manifest.Versions.SingleOrDefault(v => v.Latest && v.RecipeId == manifest.DefaultRecipeId)
            ?? throw new System.IO.InvalidDataException("The pinned default recipe is missing or duplicated.");
        if (manifest.Versions.Any(v => string.IsNullOrWhiteSpace(v.RecipeId) || string.IsNullOrWhiteSpace(v.RevisionId) || v.Number < 1)
            || manifest.Versions.Select(v => v.RevisionId).Distinct(StringComparer.Ordinal).Count() != manifest.Versions.Count
            || manifest.Versions.Where(v => v.Latest).GroupBy(v => v.RecipeId).Any(g => g.Count() != 1))
            throw new System.IO.InvalidDataException("The pinned recipe manifest contains invalid or duplicate versions.");
        foreach (var version in manifest.Versions) version.Recording.Validate();
        if (!selected.Recording.Matches(workflow))
            selected.Recording.ApplyTo(workflow);
        options.RecipeManifest = manifest;
        return manifest;
    }
}
