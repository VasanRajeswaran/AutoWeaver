using System.Text.Json.Serialization;

namespace AutoWeaver.Models;

/// <summary>
/// Record-time page evidence of one step (0.20.6, still format 4; see docs/PAGE-GROUPING.md). Written while recording by
/// <see cref="Services.StepPageGrouping.Track"/>; used only to group steps by page. Replay ignores it.
/// <list type="bullet">
/// <item><see cref="Doc"/>: the recorder's random id of the top-level document the action happened in (one per page load,
/// a same-address POST included; frames report their top document's id). Empty for steps the app itself recorded.</item>
/// <item><see cref="Id"/>: the logical page the step belongs to: the ID of a step recorded on that page (normally its
/// first). Two neighbouring steps with different page IDs are on different pages; deleting or inserting steps never
/// changes another step's page.</item>
/// <item><see cref="Score"/> and <see cref="Reason"/>: the boundary evidence at this step when it was recorded (the same
/// score and words as the Log).</item>
/// </list>
/// Every value is bounded on load (a page cannot store text here: the host always replaces whatever the page sent).
/// </summary>
public sealed class StepPageInfo
{
    /// <summary>The schema of this object; 1 in 0.20.6. A newer schema is read as far as it is understood.</summary>
    public const int CurrentSchema = 1;
    private int _v = CurrentSchema;
    private string _doc = "", _id = "", _reason = "";
    private double _score;
    public int V { get => _v; set => _v = Math.Clamp(value, 1, 99); }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Doc { get => _doc; set => _doc = value is { Length: > 0 and <= 32 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'z') ? value : ""; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Id { get => _id; set => _id = Guid.TryParse(value, out var id) ? id.ToString("N") : ""; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Score { get => _score; set => _score = double.IsFinite(value) ? Math.Round(Math.Clamp(value, -99, 99), 2) : 0; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Reason { get => _reason; set => _reason = value is null ? "" : new string(value.Where(c => !char.IsControl(c)).Take(300).ToArray()); }
}
