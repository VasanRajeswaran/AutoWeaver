namespace AutoWeaver.Services;

public sealed partial class BrowserAutomation
{
    private string _recordingNest = "";
    private readonly HashSet<string> _recordingNestIds = new(StringComparer.Ordinal);
    public async Task SetRecordingNestAsync(string id)
    {
        if (id.Length > 0) _recordingNestIds.Add(id);
        // JavaScript flushes pending input before changing its nest ID.
        await ExecuteScriptAsync($"window.__autoweaver?.setRecordingNest({System.Text.Json.JsonSerializer.Serialize(id)})");
        _recordingNest = id;
    }
}
