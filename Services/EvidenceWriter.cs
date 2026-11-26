using System.IO;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>
/// Keeps a run's evidence file (steps.json: a JSON array) current after every step without rewriting it: new entries are
/// appended in front of the closing bracket, so the file is a complete, valid array after each save, and the cost of a
/// save no longer grows with the length of the run (0.13 re-serialised and rewrote the whole list after every step:
/// 120 MB of writes for a 1,000-step run). The file stays open for the run (readers may still read it), so a save is one
/// small write rather than an open, write and close that antivirus software rescans each time. If the list was cleared
/// or replaced (a new run), the file is written afresh.
/// </summary>
public sealed class EvidenceWriter(string path) : IAsyncDisposable
{
    private static readonly byte[] Close = Encoding.UTF8.GetBytes("\n]");
    private FileStream? _stream;
    private int _written;
    public string Path { get; } = path;

    public async Task SaveAsync(IReadOnlyList<object> entries)
    {
        if (_stream != null && (entries.Count < _written || !File.Exists(Path))) { await _stream.DisposeAsync(); _stream = null; }
        if (_stream == null) { _stream = new FileStream(Path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete); _written = 0; }
        else if (entries.Count == _written) return;
        var text = new StringBuilder();
        if (_written == 0) text.Append('[');
        for (var i = _written; i < entries.Count; i++) text.Append(i == 0 ? "\n  " : ",\n  ").Append(JsonSerializer.Serialize(entries[i]));
        if (_written > 0) _stream.Seek(-Close.Length, SeekOrigin.End);   // overwrite the closing bracket
        else _stream.SetLength(0);
        await _stream.WriteAsync(Encoding.UTF8.GetBytes(text.ToString()));
        await _stream.WriteAsync(Close);
        _stream.SetLength(_stream.Position);
        await _stream.FlushAsync();   // visible to readers (and safe in the OS cache) after every step
        _written = entries.Count;
    }

    public async ValueTask DisposeAsync()
    {
        if (_stream != null) { await _stream.DisposeAsync(); _stream = null; }
    }
}
