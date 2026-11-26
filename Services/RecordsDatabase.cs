using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>One captured record: the workflow it belongs to, the capture (version) it came from, when, where, and its fields.</summary>
public sealed record RecordRow(string WorkflowId, string WorkflowName, string VersionId, DateTimeOffset CapturedAt, string Url, IReadOnlyDictionary<string, string> Fields, string SourceFile, int Line);

public sealed class RecordQuery
{
    /// <summary>Matches any field, the address or the workflow name (case-insensitive).</summary>
    public string Text { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }
    /// <summary>With <see cref="FieldValue"/>: that field contains the value.</summary>
    public string Field { get; set; } = "";
    public string FieldValue { get; set; } = "";
}

/// <summary>
/// The searchable records database: every record Data Fetch has saved (records.jsonl in each workflow's archive
/// folder, or in a folder the step names), read into one index with filtering, timestamps, workflow associations, the
/// history of a record across captures, and CSV / JSON export. It only READS the record files: existing records and
/// archives are never changed, moved or rewritten. Damaged lines are skipped and counted, never "repaired".
/// </summary>
public static class RecordsDatabase
{
    public sealed record LoadResult(List<RecordRow> Rows, int Files, int SkippedLines);
    public sealed record Workflow(string Id, string Name, IReadOnlyList<string> CustomFolders);

    public static LoadResult Load(IEnumerable<Workflow> workflows, string? root = null, CancellationToken ct = default)
    {
        root ??= DataArchive.Root;
        var known = workflows.ToList();
        var sources = new List<(string File, string Id, string Name)>();
        if (Directory.Exists(root))
            foreach (var folder in Directory.GetDirectories(root))
                // data\records.jsonl (beside the versions), and the legacy records.jsonl one level up that 0.11-0.13 wrote.
                foreach (var file in RecordFiles(folder))
                {
                    // Archive folders are named "<workflow name>-<first 8 characters of its ID>".
                    var name = Path.GetFileName(folder); var dash = name.LastIndexOf('-');
                    var prefix = dash >= 0 ? name[(dash + 1)..] : "";
                    var match = known.FirstOrDefault(w => prefix.Length > 0 && w.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                    sources.Add((file, match?.Id ?? prefix, match?.Name ?? (dash > 0 ? name[..dash] : name) + (match == null ? " (deleted workflow)" : "")));
                }
        foreach (var w in known)
            foreach (var folder in w.CustomFolders.Where(f => Path.IsPathFullyQualified(f)))
                foreach (var file in RecordFiles(Path.GetFullPath(folder)))
                    if (sources.All(s => !s.File.Equals(file, StringComparison.OrdinalIgnoreCase))) sources.Add((file, w.Id, w.Name));
        var rows = new List<RecordRow>(); var skipped = 0;
        // Field names repeat on every record: one string per distinct name (0.20.4; about 4 strings fewer per record kept).
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (file, id, name) in sources)
        {
            if (new FileInfo(file).Length > 1024L * 1024 * 1024) { skipped++; continue; }   // over 1 GB: not loaded (reported as skipped)
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);   // a run may be appending
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var number = 0;
            for (var line = reader.ReadLine(); line != null; line = reader.ReadLine())
            {
                number++;
                if ((number & 1023) == 0) ct.ThrowIfCancellationRequested();   // the Records window closed meanwhile
                if (line.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (r.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Object)
                        foreach (var p in f.EnumerateObject())
                        {
                            var key = p.Name;
                            if (!names.TryGetValue(key, out var shared)) names[key] = shared = key;
                            fields[shared] = p.Value.ValueKind switch
                            {
                                JsonValueKind.String => p.Value.GetString() ?? "", JsonValueKind.Null => "",
                                JsonValueKind.Array => string.Join("; ", p.Value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.GetRawText())),
                                _ => p.Value.GetRawText(),
                            };
                        }
                    var at = r.TryGetProperty("capturedAt", out var c) && DateTimeOffset.TryParse(c.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.MinValue;
                    rows.Add(new(id, name, r.TryGetProperty("versionId", out var v) ? v.GetString() ?? "" : "", at, r.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "", fields, file, number));
                }
                catch (JsonException) { skipped++; }
            }
        }
        return new(rows.OrderByDescending(r => r.CapturedAt).ToList(), sources.Count, skipped);
    }

    private static IEnumerable<string> RecordFiles(string folder) =>
        new[] { Path.Combine(folder, "data", "records.jsonl"), Path.Combine(folder, "records.jsonl") }.Where(File.Exists);

    /// <summary>
    /// The rows matching <paramref name="q"/>, in their order. 0.20.5: cancellable (the Records window searches off its
    /// thread and abandons a search the moment a newer one starts or the window closes), the cheap tests first, and no
    /// enumerator or closure per field (the text test was a LINQ Any over every record's values).
    /// </summary>
    public static List<RecordRow> Query(IEnumerable<RecordRow> rows, RecordQuery q, CancellationToken ct = default)
    {
        var result = new List<RecordRow>();
        var n = 0;
        foreach (var r in rows)
        {
            if ((++n & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (Matches(r, q)) result.Add(r);
        }
        return result;
    }

    private static bool Matches(RecordRow r, RecordQuery q)
    {
        if (q.WorkflowId.Length > 0 && r.WorkflowId != q.WorkflowId) return false;
        if (q.From != null && r.CapturedAt < q.From || q.To != null && r.CapturedAt > q.To) return false;
        if (q.Field.Length > 0 && !(r.Fields.TryGetValue(q.Field, out var value) && value.Contains(q.FieldValue, StringComparison.OrdinalIgnoreCase))) return false;
        if (q.Text.Length == 0 || r.WorkflowName.Contains(q.Text, StringComparison.OrdinalIgnoreCase) || r.Url.Contains(q.Text, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.Fields is Dictionary<string, string> fields)
        {
            foreach (var v in fields.Values) if (v.Contains(q.Text, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        foreach (var pair in r.Fields) if (pair.Value.Contains(q.Text, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>The captures (versions) of a workflow, newest first, with how many records each produced.</summary>
    public static List<(string VersionId, DateTimeOffset CapturedAt, int Records)> Versions(IEnumerable<RecordRow> rows, string workflowId) =>
        rows.Where(r => r.WorkflowId == workflowId).GroupBy(r => r.VersionId).Select(g => (g.Key, g.Max(r => r.CapturedAt), g.Count())).OrderByDescending(v => v.Item2).ToList();

    /// <summary>
    /// The history of one record across captures: every record of the workflow whose key field has this value, oldest
    /// first, with the fields that differ from the capture before.
    /// </summary>
    public static List<(RecordRow Row, List<string> Changed)> History(IEnumerable<RecordRow> rows, string workflowId, string keyField, string keyValue)
    {
        var list = rows.Where(r => r.WorkflowId == workflowId && r.Fields.TryGetValue(keyField, out var k) && k == keyValue).OrderBy(r => r.CapturedAt).ThenBy(r => r.Line).ToList();
        var result = new List<(RecordRow, List<string>)>();
        RecordRow? before = null;
        foreach (var r in list)
        {
            var changed = before == null ? [] : r.Fields.Keys.Union(before.Fields.Keys).Where(f => r.Fields.GetValueOrDefault(f) != before.Fields.GetValueOrDefault(f)).ToList();
            result.Add((r, changed)); before = r;
        }
        return result;
    }

    public static List<string> FieldNames(IEnumerable<RecordRow> rows, CancellationToken ct = default)
    {
        // 0.20.5: one set, no SelectMany/Distinct chain; records of one capture share their key strings (Load), so the set
        // sees the same few string instances again and again.
        var names = new HashSet<string>(StringComparer.Ordinal);
        var n = 0;
        foreach (var r in rows)
        {
            if ((++n & 4095) == 0) ct.ThrowIfCancellationRequested();
            foreach (var key in r.Fields.Keys) names.Add(key);
        }
        var list = names.ToList();
        list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a, b) is var c && c != 0 ? c : string.CompareOrdinal(a, b));   // deterministic for names differing only in case
        return list;
    }

    /// <summary>CSV for a spreadsheet: one row per record; cells a spreadsheet would run as formulas are prefixed.</summary>
    public static string ToCsv(IReadOnlyCollection<RecordRow> rows)
    {
        var fields = FieldNames(rows);
        static string Cell(string s)
        {
            if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s;
            return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
        var text = new StringBuilder(string.Join(",", new[] { "captured_at", "workflow", "version", "url" }.Concat(fields).Select(Cell))).Append("\r\n");
        foreach (var r in rows)
            text.Append(string.Join(",", new[] { r.CapturedAt.ToString("O", CultureInfo.InvariantCulture), r.WorkflowName, r.VersionId, r.Url }.Concat(fields.Select(f => r.Fields.GetValueOrDefault(f) ?? "")).Select(Cell))).Append("\r\n");
        return text.ToString();
    }

    public static string ToJson(IEnumerable<RecordRow> rows) => JsonSerializer.Serialize(rows.Select(r => new
    {
        capturedAt = r.CapturedAt.ToString("O", CultureInfo.InvariantCulture), workflowId = r.WorkflowId, workflow = r.WorkflowName, versionId = r.VersionId, url = r.Url, fields = r.Fields,
    }), new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });   // readable £, + and accents in an exported file
}
