using System.IO;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>The library remembers locations only. No workflow content is cached here.</summary>
internal sealed class WorkflowReferences(string directory)
{
    internal sealed record Entry(string Id, string Path);
    private string Index => Path.Combine(directory, "references.json");
    internal List<Entry> Read() => File.Exists(Index)
        ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(Index)) ?? [] : [];
    internal void Register(string id, string path) => Change(items =>
    { var full=Path.GetFullPath(path); items.RemoveAll(e => e.Id == id || string.Equals(e.Path,full,StringComparison.OrdinalIgnoreCase)); items.Add(new(id, full)); });
    internal void Remove(string id, string path) => Change(items => items.RemoveAll(e => e.Id == id && string.Equals(e.Path,path,StringComparison.OrdinalIgnoreCase)));
    private void Change(Action<List<Entry>> action)
    {
        Directory.CreateDirectory(directory);
        using var guard = new FileStream(Index + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var items = Read(); action(items);
        var temp = Index + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(file, items); file.Flush(true); }
            File.Move(temp, Index, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
