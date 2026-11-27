using System.IO;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed record RecordedViewport(int Width, int Height)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Width is >= 320 and <= 8192 && Height is >= 200 and <= 8192;
    public static RecordedViewport? Infer(Workflow workflow) => workflow.Steps
        .Where(s => s.Enabled && s.Kind != "scroll" && s.Context.Frames.Count == 0 && s.Hints != null)
        .Select(s => new RecordedViewport((int)Math.Round(s.Hints!.ViewportWidth), (int)Math.Round(s.Hints.ViewportHeight)))
        .Where(v => v.IsValid).GroupBy(v => v).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
    public static void Validate(RecordedViewport? viewport)
    {
        if (viewport is { IsValid: false }) throw new InvalidDataException("Adapted viewport must be 320–8192 pixels wide and 200–8192 pixels high.");
    }
}
