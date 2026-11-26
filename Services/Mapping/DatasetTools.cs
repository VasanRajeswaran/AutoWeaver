using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services.Mapping;

/// <summary>A field of a dataset to export, with the column name to use (field mapping).</summary>
public sealed record ExportColumn(string Field, string Header);

/// <summary>One record that differs between two captures, with the fields that changed (old → new).</summary>
public sealed record ChangedRecord(string Key, RecordRow Before, RecordRow After, IReadOnlyList<(string Field, string Old, string New)> Fields);

public sealed record CaptureComparison(IReadOnlyList<RecordRow> Added, IReadOnlyList<RecordRow> Removed, IReadOnlyList<ChangedRecord> Changed, int Unchanged);

/// <summary>
/// The Dataset Manager's operations on the records Data Fetch saves (records.jsonl; read by <see cref="RecordsDatabase"/>):
/// record identity, comparing two captures, the current records (latest per key, which also merges incremental
/// captures), duplicates, exports with chosen and renamed fields, and retention. Everything except retention only reads.
/// </summary>
public static class DatasetTools
{
    /// <summary>
    /// A record's identity: the key Information Mapping stored (_key), else the chosen key field, else its content.
    /// </summary>
    public static string KeyOf(RecordRow row, string? keyField)
    {
        // Per website: the same key captured from two sites is two records (cross-site identity separation).
        var site = Uri.TryCreate(row.Url, UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() + "\u001f" : "";
        if (row.Fields.TryGetValue(RecordMapper.KeyField, out var stored) && stored.Length > 0) return site + stored;
        if (!string.IsNullOrEmpty(keyField) && row.Fields.TryGetValue(keyField, out var value)) return site + keyField + "=" + value.Trim();
        return site + "content:" + ContentOf(row);
    }

    /// <summary>A fingerprint of a record's values (AutoWeaver's own fields excluded).</summary>
    public static string ContentOf(RecordRow row) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join("\u001f", row.Fields.Where(f => !f.Key.StartsWith('_')).OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + "=" + f.Value.Trim())))))[..16];

    /// <summary>The records of one capture (version) of a workflow.</summary>
    public static List<RecordRow> Capture(IEnumerable<RecordRow> rows, string workflowId, string versionId) =>
        rows.Where(r => r.WorkflowId == workflowId && r.VersionId == versionId).ToList();

    /// <summary>
    /// Compares two captures by record identity: records only in the newer capture (added), only in the older one
    /// (removed), and in both with different values (changed, with each changed field).
    /// </summary>
    public static CaptureComparison Compare(IReadOnlyList<RecordRow> older, IReadOnlyList<RecordRow> newer, string? keyField)
    {
        var before = older.GroupBy(r => KeyOf(r, keyField)).ToDictionary(g => g.Key, g => g.First());
        var after = newer.GroupBy(r => KeyOf(r, keyField)).ToDictionary(g => g.Key, g => g.First());
        var added = after.Where(a => !before.ContainsKey(a.Key)).Select(a => a.Value).ToList();
        var removed = before.Where(b => !after.ContainsKey(b.Key)).Select(b => b.Value).ToList();
        var changed = new List<ChangedRecord>(); var unchanged = 0;
        foreach (var (key, now) in after)
        {
            if (!before.TryGetValue(key, out var then)) continue;
            var fields = now.Fields.Keys.Union(then.Fields.Keys).Where(f => !f.StartsWith('_'))
                .Select(f => (Field: f, Old: then.Fields.GetValueOrDefault(f) ?? "", New: now.Fields.GetValueOrDefault(f) ?? ""))
                .Where(f => f.Old.Trim() != f.New.Trim()).ToList();
            if (fields.Count == 0) unchanged++; else changed.Add(new ChangedRecord(key, then, now, fields));
        }
        return new(added, removed, changed, unchanged);
    }

    /// <summary>
    /// The current records of a workflow: the latest version of each record across all captures (incremental captures
    /// save only new and changed records, so this is how their full, current dataset is seen).
    /// </summary>
    public static List<RecordRow> Current(IEnumerable<RecordRow> rows, string workflowId, string? keyField)
    {
        var mine = rows.Where(r => r.WorkflowId == workflowId).ToList();
        if (mine.Count == 0) return mine;
        // A full capture is the whole dataset at that moment (records missing from it were removed). Incremental captures
        // (records marked with _change) hold only what changed since. So: the latest full capture, then the incremental
        // captures made after it, the latest version of each record winning.
        // Incremental only when marked so: a full capture also carries change marks (compared with the previous capture),
        // so change marks alone made every later full capture look incremental and removed records never disappeared.
        var captures = mine.GroupBy(r => r.VersionId).Select(g => (Id: g.Key, At: g.Max(r => r.CapturedAt), Incremental: g.Any(r => r.Fields.ContainsKey(RecordMapper.IncrementalField))))
            .OrderByDescending(c => c.At).ToList();
        var full = captures.FirstOrDefault(c => !c.Incremental);
        var since = full.Id == null ? DateTimeOffset.MinValue : full.At;
        // A set, not a scan of every capture per record (0.20.4: records × captures on the window's thread).
        var incremental = captures.Where(c => c.Incremental && c.At > since).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var relevant = mine.Where(r => full.Id != null && r.VersionId == full.Id || incremental.Contains(r.VersionId));
        return relevant.GroupBy(r => KeyOf(r, keyField)).Select(g => g.OrderByDescending(r => r.CapturedAt).ThenByDescending(r => r.Line).First()).OrderByDescending(r => r.CapturedAt).ToList();
    }

    /// <summary>Records that share an identity within the same capture (the same item read twice).</summary>
    public static List<IGrouping<string, RecordRow>> Duplicates(IEnumerable<RecordRow> rows, string? keyField) =>
        rows.GroupBy(r => r.VersionId + "\u001f" + KeyOf(r, keyField)).Where(g => g.Count() > 1).ToList();

    // ------------------------------------------------------------------ export with field mapping

    public static string Export(IReadOnlyCollection<RecordRow> rows, IReadOnlyList<ExportColumn> columns, string format, bool includeSource)
    {
        static string Value(RecordRow r, string field) => field switch
        {
            "@captured_at" => r.CapturedAt.ToString("O", CultureInfo.InvariantCulture), "@workflow" => r.WorkflowName, "@version" => r.VersionId, "@url" => r.Url,
            _ => r.Fields.GetValueOrDefault(field) ?? ""
        };
        var all = (includeSource ? new[] { new ExportColumn("@captured_at", "captured_at"), new ExportColumn("@workflow", "workflow"), new ExportColumn("@url", "url") } : []).Concat(columns).ToList();
        switch (format)
        {
            case "csv":
                static string Cell(string s)
                {
                    if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s;   // a spreadsheet must not run it as a formula
                    return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
                }
                var csv = new StringBuilder(string.Join(",", all.Select(c => Cell(c.Header)))).Append("\r\n");
                foreach (var r in rows) csv.Append(string.Join(",", all.Select(c => Cell(Value(r, c.Field))))).Append("\r\n");
                return csv.ToString();
            case "jsonl":
                var lines = new StringBuilder();
                foreach (var r in rows) lines.Append(JsonSerializer.Serialize(all.ToDictionary(c => c.Header, c => Value(r, c.Field)), Options)).Append('\n');
                return lines.ToString();
            default:
                return JsonSerializer.Serialize(rows.Select(r => all.ToDictionary(c => c.Header, c => Value(r, c.Field))), new JsonSerializerOptions(Options) { WriteIndented = true });
        }
    }

    private static readonly JsonSerializerOptions Options = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ------------------------------------------------------------------ retention

    /// <summary>
    /// Removes records captured before <paramref name="cutoff"/> from one records file. The file is rewritten only when
    /// something is removed: the original is moved to the Recycle Bin first (recoverable), under the same cross-process
    /// lock runs use when they append. Damaged lines are kept as they are. Returns (kept, removed).
    /// </summary>
    public static (int Kept, int Removed) ApplyRetention(string file, DateTimeOffset cutoff, Action<string>? recycle = null)
    {
        using var mutex = CrossProcessLock.Create("records-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.ToLowerInvariant())))[..16]);
        if (!CrossProcessLock.Wait(mutex, TimeSpan.FromSeconds(30))) throw new TimeoutException("A run is writing these records; try again in a moment. Nothing was changed.");
        try
        {
            var kept = new StringBuilder(); int keep = 0, removed = 0;
            foreach (var line in File.ReadLines(file))
            {
                if (line.Length == 0) continue;
                var old = false;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    old = doc.RootElement.TryGetProperty("capturedAt", out var c) && DateTimeOffset.TryParse(c.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at < cutoff;
                }
                catch (JsonException) { }   // a damaged line is not judged; it stays
                if (old) removed++; else { keep++; kept.Append(line).Append(Environment.NewLine); }
            }
            if (removed == 0) return (keep, 0);
            var temporary = file + ".retention-" + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllText(temporary, kept.ToString());
            (recycle ?? DataArchive.Recycle)(file);
            File.Move(temporary, file);
            return (keep, removed);
        }
        finally { mutex.ReleaseMutex(); }
    }
}
