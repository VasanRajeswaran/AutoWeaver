using System.Collections.ObjectModel;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services.Recipes;

/// <summary>A recording only, never another workflow or a recursive catalog of revisions.</summary>
public sealed class RecipeRecording
{
    public bool SideRecipe { get; set; }
    public string? EntrySignature { get; set; }
    public string StartUrl { get; set; } = "about:blank";
    public ObservableCollection<WorkflowStep> Steps { get; set; } = [];
    public List<StepGroup> Groups { get; set; } = [];
    public List<StepNest> Nests { get; set; } = [];

    private static RecipeRecording View(Workflow workflow) => new()
    { SideRecipe = workflow.RecipeEdit?.SideRecipe ?? false, EntrySignature = workflow.RecipeEdit?.EntrySignature, StartUrl = workflow.StartUrl, Steps = workflow.Steps, Groups = workflow.Groups, Nests = workflow.Nests };

    internal static RecipeRecording Capture(Workflow workflow) => Clone(View(workflow));

    // Compare the serialized view synchronously. Cloning and deserializing the
    // entire editor just to compare it used to allocate a second graph per run.
    internal bool Matches(Workflow workflow)
    {
        var current=JsonSerializer.SerializeToUtf8Bytes(View(workflow));
        byte[]? pinned=null;
        try
        {
            pinned=JsonSerializer.SerializeToUtf8Bytes(this);
            return current.AsSpan().SequenceEqual(pinned);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(current);
            if(pinned!=null)System.Security.Cryptography.CryptographicOperations.ZeroMemory(pinned);
        }
    }

    internal static RecipeRecording Clone(RecipeRecording recording) =>
        JsonSerializer.Deserialize<RecipeRecording>(JsonSerializer.SerializeToUtf8Bytes(recording))!;

    internal void ApplyTo(Workflow workflow)
    {
        var isolated = Clone(this);
        workflow.StartUrl = isolated.StartUrl; workflow.Steps = isolated.Steps;
        workflow.Groups = isolated.Groups; workflow.Nests = isolated.Nests;
        workflow.Editor = null;
    }

    internal void Validate()
    {
        if (SideRecipe && (EntrySignature is not { Length: 64 } || !EntrySignature.All(Uri.IsHexDigit)))
            throw new System.IO.InvalidDataException("A side recipe needs its recorded entry-page signature.");
        // Validate reads these collections synchronously. Cloning every step through
        // JSON here doubled deserialization during catalog reads. Editing and playback
        // still take their own isolated copies in ApplyTo.
        WorkflowStore.Validate(new Workflow { StartUrl=StartUrl, Steps=Steps, Groups=Groups, Nests=Nests, Editor=null });
    }
}

internal sealed record RecipeInfo(string Id, string Name, bool Enabled, string CurrentRevision,
    int Version, int Steps, DateTimeOffset SavedAt, long Runs, long Successes, DateTimeOffset? LastSuccess, bool SideRecipe = false)
{
    public override string ToString() => (SideRecipe ? "Side recipe · " : "") + Name + " · v" + Version + " · " + Steps + " steps" + (Enabled ? "" : " · disabled");
}
internal sealed record RecipeVersionInfo(string Id, string RecipeId, int Version, DateTimeOffset SavedAt,
    int Steps, string? Parent, string? RestoredFrom, string Digest)
{
    public string Description => $"Version {Version} · {SavedAt.ToLocalTime():g} · {Steps} step{(Steps == 1 ? "" : "s")}";
}
internal sealed record RecipeCatalog(string Revision, string OriginalRecipe, string DefaultRecipe,
    bool MatchingEnabled, IReadOnlyList<RecipeInfo> Recipes);

internal sealed record RecipeEditLease(string Path, string RecipeId, string RecipeName, string Revision, string CatalogRevision, bool SideRecipe = false, string? EntrySignature = null);
