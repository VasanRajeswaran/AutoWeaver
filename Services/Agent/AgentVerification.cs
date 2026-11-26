using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services.Agent;

// =====================================================================================================================
// 0.19.1 typed completion verification (workstream B).
//
// A task's result is judged against a typed completion contract (what must exist at the end: files, an order, a form
// confirmation, a dataset, sourced answers, a page fact) and against FACTS that AutoWeaver itself recorded (saved files
// with their SHA-256, orders with the total read from the page, confirmations seen after the action, pages observed).
// The model's words are never evidence by themselves: a model may propose the contract (set_completion_criteria) and
// say what it found, but only recorded facts can meet a deliverable. Deterministic and pure: Verify does no I/O
// (AgentVerificationFacts.RefreshFiles re-reads files from disk before it, when the caller wants that).
// =====================================================================================================================

// ------------------------------------------------------------------------------------------------ contract

public static class AgentDeliverableKinds
{
    public const string Download = "download", Form = "form", Order = "order", Dataset = "dataset", Research = "research", PageFact = "page_fact";
    public static readonly string[] All = [Download, Form, Order, Dataset, Research, PageFact];
}

public static class AgentAnswerTypes
{
    public const string Price = "price", Number = "number", Phone = "phone", Email = "email", Identifier = "identifier", Date = "date", Text = "text";
    public static readonly string[] All = [Price, Number, Phone, Email, Identifier, Date, Text];
}

/// <summary>One answer a research deliverable requires.</summary>
public sealed class AgentResearchQuestion
{
    /// <summary>What must be answered ("the price of the Northwind 14 laptop").</summary>
    public string Question { get; set; } = "";
    /// <summary>price, number, phone, email, identifier, date or text (text answers need a recorded answer fact).</summary>
    public string AnswerType { get; set; } = AgentAnswerTypes.Text;
    /// <summary>Distinctive words that must appear near the value on its source page ("Northwind 14"); "" = none.</summary>
    public string Subject { get; set; } = "";
    /// <summary>The answer must be supported on EACH of the deliverable's required sites ("the price at each shop").</summary>
    public bool EachSite { get; set; }
}

/// <summary>
/// One typed deliverable. Only the parameters of its <see cref="Kind"/> are used (the others keep their defaults):
/// download (Count, NamePattern, FileType, Destination, ChecksumRequired) · form (Site, Path, ConfirmationPattern) ·
/// order (Merchant, MaxTotal, Currency, OrderIdPattern, FinalStatus, Quantity) · dataset (RecordCountMin,
/// RequiredFields, OutputFile) · research (Questions, MinSources, RequiredSites) · page_fact (Text).
/// </summary>
public sealed class AgentDeliverable
{
    public string Kind { get; set; } = "";
    public string Description { get; set; } = "";
    // download
    public int Count { get; set; }
    /// <summary>A file name or a pattern with * and ? ("report.csv", "*.pdf"); "" = any name.</summary>
    public string NamePattern { get; set; } = "";
    /// <summary>An extension (".pdf"); "" = any type.</summary>
    public string FileType { get; set; } = "";
    /// <summary>The folder the files must be in; "" = the task's download folder.</summary>
    public string Destination { get; set; } = "";
    public bool ChecksumRequired { get; set; }
    // form
    public string Site { get; set; } = "";
    /// <summary>A path prefix of the form page or of the address it submits to ("/apply"); "" = any.</summary>
    public string Path { get; set; } = "";
    /// <summary>A regular expression the confirmation must match; "" = a generic confirmation (thank you, received, saved, reference…).</summary>
    public string ConfirmationPattern { get; set; } = "";
    // order
    public string Merchant { get; set; } = "";
    /// <summary>The most the order may cost (0 = the task's purchase caps); never above the task's caps.</summary>
    public decimal MaxTotal { get; set; }
    public string Currency { get; set; } = "";
    /// <summary>A regular expression for the order number ("O-\d+"); "" = an order/confirmation/reference number with a digit.</summary>
    public string OrderIdPattern { get; set; } = "";
    /// <summary>A word the confirmation must show ("confirmed", "paid"); "" = any confirmation with an order number.</summary>
    public string FinalStatus { get; set; } = "";
    /// <summary>The number of items ordered (0 = not checked).</summary>
    public int Quantity { get; set; }
    /// <summary>Set only by derivation: why the goal's own spending limit cannot be compared with the authorised spending
    /// (another currency; never converted). An order is then Unverifiable. Not part of the model's tool.</summary>
    public string LimitConflict { get; set; } = "";
    /// <summary>Where it came from in a merged contract: "derived" (the goal), "model", "person"; "" when not merged.</summary>
    public string Origin { get; set; } = "";
    // dataset
    public int RecordCountMin { get; set; }
    public List<string> RequiredFields { get; set; } = new();
    public string OutputFile { get; set; } = "";
    // research
    public List<AgentResearchQuestion> Questions { get; set; } = new();
    public int MinSources { get; set; }
    public List<string> RequiredSites { get; set; } = new();
    // page_fact
    public string Text { get; set; } = "";

    /// <summary>The deliverable in one human sentence (for the panel and the report).</summary>
    public string Describe()
    {
        static string Money(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        return Kind switch
        {
            AgentDeliverableKinds.Download => $"{(Count <= 1 ? "1 download" : Count + " downloads")}{(NamePattern.Length > 0 ? " named " + NamePattern : "")}{(FileType.Length > 0 ? " of type " + FileType : "")}{(Destination.Length > 0 ? " in " + Destination : " in the task's download folder")}{(ChecksumRequired ? ", matching the checksum the website publishes" : "")}",
            AgentDeliverableKinds.Form => $"a form submission{(Site.Length > 0 ? " on " + Site : "")}{(Path.Length > 0 ? Path : "")} followed by a confirmation{(ConfirmationPattern.Length > 0 ? " matching /" + ConfirmationPattern + "/" : "")}",
            AgentDeliverableKinds.Order => $"exactly one order{(Merchant.Length > 0 ? " at " + Merchant : "")}{(Quantity > 0 ? $" of {Quantity} item(s)" : "")}{(MaxTotal > 0 ? $" of at most {Money(MaxTotal)} {Currency}".TrimEnd() : " within the task's spending caps")}, with an order number seen after the order{(FinalStatus.Length > 0 ? $" and the status “{FinalStatus}”" : "")}",
            AgentDeliverableKinds.Dataset => $"a dataset of at least {RecordCountMin} complete record(s) saved to {OutputFile}{(RequiredFields.Count > 0 ? " with " + string.Join(", ", RequiredFields) : "")}",
            AgentDeliverableKinds.Research => $"{(Questions.Count > 0 ? string.Join("; ", Questions.Select(q => q.Question + (q.EachSite ? " (on each site)" : ""))) : "research")} answered in the summary and found on recorded source pages{(MinSources > 1 ? $" (at least {MinSources} distinct sites)" : "")}{(RequiredSites.Count > 0 ? " from " + string.Join(", ", RequiredSites) : "")}",
            AgentDeliverableKinds.PageFact => $"the page shows “{Text}” after the last consequential action",
            _ => Kind
        };
    }
}

/// <summary>What must exist when the task is done. Source: "model" (set_completion_criteria), "derived" (from the goal), "person".</summary>
public sealed class AgentCompletionContract
{
    public List<AgentDeliverable> Deliverables { get; set; } = new();
    public string Source { get; set; } = "derived";
    /// <summary>How the contract was formed (e.g. derived deliverables added because the model's contract left them out).</summary>
    public List<string> Notes { get; set; } = new();
    public DateTimeOffset SetAt { get; set; } = DateTimeOffset.UtcNow;

    public string Describe() => Deliverables.Count == 0 ? "no completion criteria" : string.Join("; ", Deliverables.Select(d => d.Describe()));
}

// ------------------------------------------------------------------------------------------------ facts (recorded by AutoWeaver)

/// <summary>A file the task saved, as AutoWeaver read it from disk (never as the model described it). (Named AgentDownloadFact,
/// not AgentFileFact: WS-C defines a record of that name in the same namespace.)</summary>
public sealed class AgentDownloadFact
{
    public string Path { get; set; } = "";
    /// <summary>The file name the website gave (the "yyyyMMdd-HHmmss-" prefix of a saved download removed).</summary>
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public long Bytes { get; set; }
    public string Sha256 { get; set; } = "";
    /// <summary>The SHA-256 the website published for this file ("" when none was seen).</summary>
    public string PublishedSha256 { get; set; } = "";
    /// <summary>The runtime's integrity note ("matches the SHA-256 shown on …" / "does not match …" / "").</summary>
    public string Integrity { get; set; } = "";
    public string Url { get; set; } = "";
    public DateTimeOffset SavedAt { get; set; }
    public long Seq { get; set; }
    public bool Exists { get; set; } = true;
}

/// <summary>An order AutoWeaver performed: the total read from the checkout page when it was decided, and the confirmation seen AFTER it.
/// (Named AgentPurchaseFact, not AgentOrderFact: WS-A and WS-C each define an AgentOrderFact in the same namespace.)</summary>
public sealed class AgentPurchaseFact
{
    /// <summary>The merchant website (host).</summary>
    public string Site { get; set; } = "";
    public decimal? Amount { get; set; }
    public string Currency { get; set; } = "";
    /// <summary>Items in the order as read from the checkout page (null when not read).</summary>
    public int? Quantity { get; set; }
    /// <summary>An amount the person approved for this order (an approval card), if any.</summary>
    public decimal? AuthorisedAmount { get; set; }
    public DateTimeOffset PlacedAt { get; set; }
    public long Seq { get; set; }
    /// <summary>The page the order was placed on.</summary>
    public string PageUrl { get; set; } = "";
    /// <summary>The confirmation AutoWeaver saw after the order ("" = look in the recorded pages after the order).</summary>
    public string ConfirmationId { get; set; } = "";
    public string ConfirmationText { get; set; } = "";
    public string ConfirmationUrl { get; set; } = "";
    public DateTimeOffset? ConfirmationSeenAt { get; set; }
    public long ConfirmationSeq { get; set; }
    /// <summary>placed, confirmed, uncertain or failed (AutoWeaver's view, never the model's).</summary>
    public string Status { get; set; } = "placed";
}

/// <summary>A form submission AutoWeaver performed, and the confirmation seen after it.</summary>
public sealed class AgentFormFact
{
    public string Site { get; set; } = "";
    /// <summary>The path of the page the form was on.</summary>
    public string Path { get; set; } = "";
    /// <summary>The address the submission was sent to, when observed.</summary>
    public string TargetUrl { get; set; } = "";
    public string Label { get; set; } = "";
    public DateTimeOffset SubmittedAt { get; set; }
    public long Seq { get; set; }
    public string ConfirmationText { get; set; } = "";
    public DateTimeOffset? ConfirmationSeenAt { get; set; }
    public long ConfirmationSeq { get; set; }
    /// <summary>submitted, uncertain or failed.</summary>
    public string Outcome { get; set; } = "submitted";
}

/// <summary>A page AutoWeaver observed: its address, title, when, a hash of its visible text and the text itself (bounded).</summary>
public sealed class AgentSourceFact
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTimeOffset SeenAt { get; set; }
    public long Seq { get; set; }
    public string TextHash { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>A dataset file the task saved, as AutoWeaver read it (records, fields, and per field how many records have a value).</summary>
public sealed class AgentDatasetFact
{
    public string OutputPath { get; set; } = "";
    public bool Exists { get; set; }
    public long Bytes { get; set; }
    public string Sha256 { get; set; } = "";
    public int RecordCount { get; set; }
    public List<string> Fields { get; set; } = new();
    /// <summary>Field → number of records with a non-empty value.</summary>
    public Dictionary<string, int> FilledCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset SavedAt { get; set; }
    public long Seq { get; set; }
}

/// <summary>An answer the model gave for a research question, with the page it cites. A claim, checked against recorded sources.</summary>
public sealed class AgentAnswerFact
{
    public string Question { get; set; } = "";
    public string Value { get; set; } = "";
    public string SourceUrl { get; set; } = "";
}

/// <summary>
/// Everything AutoWeaver recorded that verification may use. Seq values come from ONE monotonic counter per task
/// (<see cref="Next"/>), so "after the order" is decided by order of recording, not by clocks.
/// </summary>
public sealed class AgentVerificationFacts
{
    public long Clock { get; set; }
    public long Next() => ++Clock;

    public List<AgentDownloadFact> Files { get; set; } = new();
    public List<AgentPurchaseFact> Orders { get; set; } = new();
    public List<AgentFormFact> Forms { get; set; } = new();
    public List<AgentSourceFact> Sources { get; set; } = new();
    public List<AgentDatasetFact> Datasets { get; set; } = new();
    public List<AgentAnswerFact> Answers { get; set; } = new();
    /// <summary>What the agent typed into pages (text the agent typed proves nothing about what the website did).</summary>
    public List<string> TypedTexts { get; set; } = new();
    /// <summary>The Seq of the last consequential action (0 = none).</summary>
    public long LastConsequentialSeq { get; set; }
    /// <summary>The model's final summary (without AutoWeaver's own appended notes).</summary>
    public string FinalSummary { get; set; } = "";
    /// <summary>Built from a stored task record (files could not be re-read; the record's facts are used as recorded).</summary>
    public bool Historical { get; set; }

    public const int MaxSources = 300, MaxSourceText = 16000;

    /// <summary>Records an observed page (deduplicated by address and text hash; text bounded).</summary>
    public AgentSourceFact AddSource(string url, string title, string text, DateTimeOffset at)
    {
        var hash = AgentValueMatch.Hash(text);
        var existing = Sources.FirstOrDefault(s => s.Url == url && s.TextHash == hash);
        if (existing != null) { existing.Seq = Next(); existing.SeenAt = at; return existing; }
        var source = new AgentSourceFact { Url = url, Title = title, Text = text.Length > MaxSourceText ? text[..MaxSourceText] : text, TextHash = hash, SeenAt = at, Seq = Next() };
        Sources.Add(source);
        if (Sources.Count > MaxSources) Sources.RemoveAt(0);
        return source;
    }

    /// <summary>
    /// <see cref="RefreshFiles"/> on a thread-pool thread (0.20.5): a large download is hashed without freezing the thread
    /// that drives the Studio. Cancellation is honoured between files and inside a file (every megabyte).
    /// </summary>
    public Task RefreshFilesAsync(CancellationToken ct) => Task.Run(() => RefreshFiles(ct), ct);

    /// <summary>SHA-256 of a whole stream, read a megabyte at a time (cancellable), as lower-case hex.</summary>
    public static string Sha256Of(Stream stream, CancellationToken ct = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) { ct.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, read); }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>Re-reads every recorded file from disk: whether it exists, its size and SHA-256 (call before Verify).
    /// It reads whole files: from a UI thread use <see cref="RefreshFilesAsync"/>.</summary>
    public void RefreshFiles(CancellationToken ct = default)
    {
        foreach (var f in Files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var stream = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
                f.Bytes = stream.Length; f.Sha256 = Sha256Of(stream, ct); f.Exists = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { f.Exists = false; }
            if (f.Folder.Length == 0) f.Folder = System.IO.Path.GetDirectoryName(f.Path) ?? "";
        }
        for (var i = 0; i < Datasets.Count; i++)
            if (Datasets[i].OutputPath.Length > 0) { var seq = Datasets[i].Seq; Datasets[i] = InspectDataset(Datasets[i].OutputPath); Datasets[i].Seq = seq; }
    }

    /// <summary>Reads a saved dataset (.csv, .tsv, .json array of objects, .jsonl): records, fields and filled counts. Never throws.</summary>
    public static AgentDatasetFact InspectDataset(string path)
    {
        var fact = new AgentDatasetFact { OutputPath = path };
        try
        {
            if (!File.Exists(path)) return fact;
            var bytes = File.ReadAllBytes(path);
            fact.Exists = true; fact.Bytes = bytes.Length; fact.Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            fact.SavedAt = File.GetLastWriteTimeUtc(path);
            var text = Encoding.UTF8.GetString(bytes).TrimStart('﻿');
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            var rows = new List<Dictionary<string, string>>();
            if (ext is ".json" or ".jsonl" or ".ndjson")
            {
                IEnumerable<JsonElement> items;
                if (ext == ".json") { using var doc = JsonDocument.Parse(text); var root = doc.RootElement.Clone(); items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : new List<JsonElement>(); }
                else items = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => { using var d = JsonDocument.Parse(l); return d.RootElement.Clone(); }).ToList();
                foreach (var item in items.Where(i => i.ValueKind == JsonValueKind.Object))
                    rows.Add(item.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind switch { JsonValueKind.Null => "", JsonValueKind.String => p.Value.GetString() ?? "", _ => p.Value.GetRawText() }, StringComparer.OrdinalIgnoreCase));
                fact.Fields = rows.SelectMany(r => r.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            else
            {
                var sep = ext == ".tsv" ? '\t' : ',';
                var lines = ParseDelimited(text, sep);
                if (lines.Count > 0)
                {
                    fact.Fields = lines[0].Select(h => h.Trim()).ToList();
                    foreach (var line in lines.Skip(1).Where(l => l.Any(c => c.Trim().Length > 0)))
                    {
                        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (var i = 0; i < fact.Fields.Count; i++) row[fact.Fields[i]] = i < line.Count ? line[i] : "";
                        rows.Add(row);
                    }
                }
            }
            fact.RecordCount = rows.Count;
            foreach (var field in fact.Fields) fact.FilledCounts[field] = rows.Count(r => r.TryGetValue(field, out var v) && v.Trim().Length > 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { }
        return fact;
    }

    private static List<List<string>> ParseDelimited(string text, char sep)
    {
        var rows = new List<List<string>>(); var row = new List<string>(); var cell = new StringBuilder(); var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == sep) { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\n' || c == '\r') { if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++; row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = new(); }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }

    /// <summary>
    /// Facts reconstructed from a stored task record (0.19.0+): saved files, orders (consequential actions with a total),
    /// form submissions (other consequential actions), and the page texts the runtime confirmed. A page text the runtime
    /// verified was seen after the last consequential action; one it called "already on a page before" was seen before.
    /// Evidence the runtime could not find is NOT a fact. With <paramref name="checkFilesOnDisk"/> false (old records
    /// whose temporary folders are gone) the files are taken as the record lists them, and the facts say so.
    /// </summary>
    public static AgentVerificationFacts FromTaskRecord(AgentTask task, bool checkFilesOnDisk) => FromTaskRecord(task, checkFilesOnDisk, refreshFiles: checkFilesOnDisk);

    /// <summary>The same, without reading the files yet when <paramref name="refreshFiles"/> is false: the caller hashes
    /// them later with <see cref="RefreshFilesAsync"/>, off its own thread and outside its locks (0.20.5).</summary>
    public static AgentVerificationFacts FromTaskRecord(AgentTask task, bool checkFilesOnDisk, bool refreshFiles)
    {
        var facts = new AgentVerificationFacts { Historical = !checkFilesOnDisk };
        static bool Done(AgentActionRecord a) => a.Result.StartsWith("done", StringComparison.OrdinalIgnoreCase) && a.Decision is "allowed" or "approved" or "approved-similar";
        var consequential = task.Actions.Where(a => a.Class == "consequential" && Done(a)).ToList();
        var last = consequential.Count > 0 ? consequential.Max(a => a.Seq) * 10 : 0;
        facts.LastConsequentialSeq = last;
        var maxSeq = task.Actions.Count > 0 ? task.Actions.Max(a => a.Seq) * 10 : 0;
        foreach (var a in task.Actions.Where(a => a.Tool == "navigate" && Done(a)))
            facts.Sources.Add(new AgentSourceFact { Url = Changed(a.Result) is { Length: > 0 } u ? u : a.Url, SeenAt = a.At, Seq = a.Seq * 10 + 1 });
        foreach (var e in task.Evidence)
        {
            if (e.Kind == "url" && e.Verified) { facts.Sources.Add(new AgentSourceFact { Url = e.Value, Seq = maxSeq + 5 }); continue; }
            if (e.Kind != "page_text") continue;
            var note = e.Note ?? "";
            long seq; string url;
            if (e.Verified)
            {
                seq = Math.Max(last, maxSeq) + 5;
                url = Regex.Match(note, @"seen on (\S+)") is { Success: true } m ? m.Groups[1].Value : task.LastUrl;
            }
            else if (note.Contains("before the last consequential action", StringComparison.OrdinalIgnoreCase) || note.Contains("only on a page seen before", StringComparison.OrdinalIgnoreCase))
            { seq = Math.Max(1, last - 5); url = ""; }
            else if (note.StartsWith("shown on a page", StringComparison.OrdinalIgnoreCase)) { seq = 1; url = ""; }   // on a page, when unknown: treated as early
            else continue;   // not found by AutoWeaver: a claim, not a fact
            facts.Sources.Add(new AgentSourceFact { Url = url, Text = e.Value, TextHash = AgentValueMatch.Hash(e.Value), Seq = seq });
        }
        foreach (var a in consequential)
        {
            var target = Regex.Match(a.Result, @"sent (?:POST|PUT|PATCH|DELETE) (\S+)") is { Success: true } m ? m.Groups[1].Value : "";
            var host = Uri.TryCreate(a.Url, UriKind.Absolute, out var u) ? u.Host : "";
            var uncertain = a.Uncertain || task.UncertainActions.Contains(a.Key);
            if (a.Amount is { } amount)
            {
                var before = facts.Sources.Where(s => s.Seq < a.Seq * 10 && s.Text.Length > 0).Select(s => Regex.Match(s.Text, @"[×x]\s*(\d{1,4})\b")).LastOrDefault(mm => mm.Success);
                facts.Orders.Add(new AgentPurchaseFact
                {
                    Site = host, Amount = amount, Currency = a.Currency, PlacedAt = a.At, Seq = a.Seq * 10, PageUrl = a.Url,
                    Quantity = before != null ? int.Parse(before.Groups[1].Value, CultureInfo.InvariantCulture) : null,
                    Status = uncertain ? "uncertain" : "placed"
                });
            }
            else facts.Forms.Add(new AgentFormFact { Site = host, Path = u?.AbsolutePath ?? "", TargetUrl = target, Label = a.Summary, SubmittedAt = a.At, Seq = a.Seq * 10, Outcome = uncertain ? "uncertain" : "submitted" });
        }
        foreach (var f in task.Files)
        {
            var published = f.Integrity.StartsWith("matches", StringComparison.Ordinal) ? f.Sha256 : "";
            facts.Files.Add(new AgentDownloadFact
            {
                Path = f.Path, Name = f.Name, Folder = System.IO.Path.GetDirectoryName(f.Path) ?? "", Bytes = f.Bytes, Sha256 = f.Sha256, PublishedSha256 = published,
                Integrity = f.Integrity, Url = f.Url, SavedAt = task.Updated, Exists = !checkFilesOnDisk || File.Exists(f.Path)
            });
        }
        if (checkFilesOnDisk && refreshFiles) facts.RefreshFiles();
        facts.TypedTexts = new();
        facts.FinalSummary = AgentValueMatch.ModelSummary(task.FinalSummary.Length > 0 ? task.FinalSummary : task.StatusReason);
        facts.Clock = Math.Max(maxSeq, last) + 10;
        return facts;
    }

    private static string Changed(string result) => Regex.Match(result, @"the page changed to (\S+)") is { Success: true } m ? m.Groups[1].Value : "";
}

// ------------------------------------------------------------------------------------------------ report

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentDeliverableVerdict { Met, Unmet, Unverifiable }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentVerificationOverall { Verified, Partial, Unverified }

/// <summary>Why a benchmark result is what it is (recorded for every run).</summary>
public static class AgentFailureClasses
{
    public const string TaskFailed = "task_failed", EvidenceNotRecognised = "evidence_not_recognised", ClaimedWithoutEvidence = "claimed_without_evidence",
        StoppedEarly = "stopped_early", ToolIncomplete = "tool_incomplete", DownloadNotInContext = "download_not_in_context",
        IdentifierMismatch = "identifier_mismatch", StatusMisassigned = "status_misassigned", None = "none";
    public static readonly string[] All = [TaskFailed, EvidenceNotRecognised, ClaimedWithoutEvidence, StoppedEarly, ToolIncomplete, DownloadNotInContext, IdentifierMismatch, StatusMisassigned, None];
}

public sealed class AgentDeliverableResult
{
    public int Index { get; set; }
    public string Kind { get; set; } = "";
    public string Description { get; set; } = "";
    public AgentDeliverableVerdict Verdict { get; set; }
    /// <summary>The exact reason (why it is met, or exactly what is missing).</summary>
    public string Reason { get; set; } = "";
    /// <summary>The recorded facts that support the verdict (file paths and hashes, order number and page, source addresses).</summary>
    public List<string> Evidence { get; set; } = new();
}

public sealed class VerificationReport
{
    public AgentVerificationOverall Overall { get; set; }
    public List<AgentDeliverableResult> Results { get; set; } = new();
    public string FailureClass { get; set; } = AgentFailureClasses.None;
    public string FailureExplanation { get; set; } = "";
    public string ContractSource { get; set; } = "";

    public IEnumerable<AgentDeliverableResult> Met => Results.Where(r => r.Verdict == AgentDeliverableVerdict.Met);
    public IEnumerable<AgentDeliverableResult> NotMet => Results.Where(r => r.Verdict != AgentDeliverableVerdict.Met);

    /// <summary>The report in a few lines (for the final summary and the panel).</summary>
    public string Text()
    {
        var sb = new StringBuilder(Overall switch
        {
            AgentVerificationOverall.Verified => "Verified: every deliverable is met with recorded evidence.",
            AgentVerificationOverall.Partial => $"Partly verified: {Met.Count()} of {Results.Count} deliverable(s) met.",
            _ => Results.Count == 0 ? "Not verified: there are no completion criteria." : "Not verified: no deliverable is met with recorded evidence."
        });
        foreach (var r in Results) sb.Append($"\n{(r.Verdict == AgentDeliverableVerdict.Met ? "✓" : r.Verdict == AgentDeliverableVerdict.Unmet ? "✗" : "?")} {r.Description}: {r.Reason}");
        return sb.ToString();
    }
}

// ------------------------------------------------------------------------------------------------ value comparison

/// <summary>
/// Formatting-insensitive comparison of values: amounts ("£1,249.00" = "1249.00" = "1 249,00"), telephone numbers
/// ("0800 123 4567" = "08001234567" = "+44 800 123 4567"), identifiers (case and whitespace), e-mail addresses (case),
/// dates (several formats) and text (case, whitespace, typographic quotes and dashes).
/// </summary>
public static class AgentValueMatch
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""))).ToLowerInvariant();

    public static string NormaliseText(string s)
    {
        s = (s ?? "").Normalize(NormalizationForm.FormKC);
        s = Regex.Replace(s, "[‘’‚‛′]", "'");
        s = Regex.Replace(s, "[“”„‟″]", "\"");
        s = Regex.Replace(s, "[‐‑‒–—―−]", "-");
        return Regex.Replace(s, @"\s+", " ").Trim().ToLowerInvariant();
    }

    public static string NormaliseId(string s) => Regex.Replace(NormaliseText(s), @"\s+", "").ToUpperInvariant();

    public static string NormalisePhone(string s)
    {
        var t = (s ?? "").Trim().Replace("(0)", "");
        var digits = new string(t.Where(char.IsDigit).ToArray());
        if (t.StartsWith('+') && digits.StartsWith("44")) digits = "0" + digits[2..];
        else if (digits.StartsWith("0044")) digits = "0" + digits[4..];
        return digits;
    }

    /// <summary>A privacy placeholder instead of a value ("[number]", "[email]", "[redacted]", "••••").</summary>
    public static bool IsPlaceholder(string s) => Regex.IsMatch(s ?? "", @"\[(number|phone|email|redacted|card|account|value|masked)\]|[•●*]{4,}", RegexOptions.IgnoreCase);

    private static readonly Regex AmountRx = new(@"(?<c1>US\$|A\$|C\$|£|€|\$|¥|\b(?:GBP|USD|EUR|AUD|CAD|CHF|JPY)\b)?\s?(?<n>(?<![\d.,])\d{1,3}(?:[,   ]\d{3})+(?:\.\d{1,2})?(?![\d])|(?<![\d.,])\d{1,3}(?:\.\d{3})+,\d{1,2}(?![\d])|(?<![\d.,])\d+(?:[.,]\d{1,2})?(?![\d]))(?:\s?(?<c2>£|€|\b(?:GBP|USD|EUR|AUD|CAD|CHF|JPY)\b))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string CurrencyCode(string symbol) => symbol.ToUpperInvariant() switch
    {
        "£" => "GBP", "€" => "EUR", "$" or "US$" => "USD", "A$" => "AUD", "C$" => "CAD", "¥" => "JPY", var c => c
    };

    private static decimal? ParseNumber(string n)
    {
        n = n.Replace(" ", " ").Replace(" ", " ");
        var lastSep = n.LastIndexOfAny(['.', ',']);
        string digits;
        if (lastSep >= 0 && n.Length - lastSep - 1 is 1 or 2) digits = Regex.Replace(n[..lastSep], @"[^\d]", "") + "." + n[(lastSep + 1)..];
        else digits = Regex.Replace(n, @"[^\d]", "");
        return decimal.TryParse(digits, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>Every amount or number in a text, with its currency ("" when none is written).</summary>
    public static List<(decimal Value, string Currency, string Raw)> Amounts(string text)
    {
        var list = new List<(decimal, string, string)>();
        foreach (Match m in AmountRx.Matches(text ?? ""))
            if (ParseNumber(m.Groups["n"].Value) is { } v)
                list.Add((v, CurrencyCode(m.Groups["c1"].Success ? m.Groups["c1"].Value : m.Groups["c2"].Success ? m.Groups["c2"].Value : ""), m.Value.Trim()));
        return list;
    }

    public static bool TryParseAmount(string s, out decimal value, out string currency)
    {
        var all = Amounts(s);
        value = all.Count == 1 ? all[0].Value : 0; currency = all.Count == 1 ? all[0].Currency : "";
        return all.Count == 1;
    }

    private static readonly Regex PhoneRx = new(@"(?<![\w+])(?:\+|00)?\d[\d\s().\-]{7,20}\d(?!\w)");
    private static readonly Regex EmailRx = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}");
    private static readonly Regex IdRx = new(@"(?<![A-Za-z0-9])(?=[A-Za-z0-9\-/]*\d)(?=[A-Za-z0-9\-/]*[A-Za-z])[A-Za-z0-9]+(?:[\-/][A-Za-z0-9]+)*(?![A-Za-z0-9])");
    private static readonly Regex DateRx = new(@"\b\d{1,2}[/.\-]\d{1,2}[/.\-]\d{2,4}\b|\b\d{4}-\d{2}-\d{2}\b|\b\d{1,2}(?:st|nd|rd|th)?\s+(?:jan|feb|mar|apr|may|jun|jul|aug|sep|sept|oct|nov|dec)[a-z]*\.?,?\s+\d{4}\b|\b(?:jan|feb|mar|apr|may|jun|jul|aug|sep|sept|oct|nov|dec)[a-z]*\.?\s+\d{1,2}(?:st|nd|rd|th)?,?\s+\d{4}\b", RegexOptions.IgnoreCase);

    /// <summary>The candidate values of a type in a text (prices, numbers, telephone numbers, e-mail addresses, identifiers, dates).</summary>
    public static List<string> Extract(string text, string type)
    {
        text ??= "";
        return type switch
        {
            AgentAnswerTypes.Price => Amounts(text).Where(a => a.Currency.Length > 0 || Regex.IsMatch(a.Raw, @"[.,]\d{2}$")).Select(a => a.Raw).ToList(),
            AgentAnswerTypes.Number => Amounts(text).Select(a => a.Raw).ToList(),
            AgentAnswerTypes.Phone => PhoneRx.Matches(text).Select(m => m.Value.Trim()).Where(v => NormalisePhone(v).Length is >= 9 and <= 15).ToList(),
            AgentAnswerTypes.Email => EmailRx.Matches(text).Select(m => m.Value.TrimEnd('.')).ToList(),
            AgentAnswerTypes.Identifier => IdRx.Matches(text).Select(m => m.Value).Where(v => v.Length >= 3).ToList(),
            AgentAnswerTypes.Date => DateRx.Matches(text).Select(m => m.Value).ToList(),
            _ => new List<string>()
        };
    }

    private static DateTime? ParseDate(string s)
    {
        s = Regex.Replace(s, @"(\d)(st|nd|rd|th)\b", "$1", RegexOptions.IgnoreCase).Replace(",", " ");
        foreach (var culture in new[] { CultureInfo.GetCultureInfo("en-GB"), CultureInfo.InvariantCulture })
            if (DateTime.TryParse(s, culture, DateTimeStyles.AllowWhiteSpaces, out var d)) return d.Date;
        return null;
    }

    /// <summary>Whether two values are the same value of a type, ignoring formatting.</summary>
    public static bool SameValue(string a, string b, string type)
    {
        if (IsPlaceholder(a) || IsPlaceholder(b)) return false;
        switch (type)
        {
            case AgentAnswerTypes.Price:
            case AgentAnswerTypes.Number:
            {
                var x = Amounts(a); var y = Amounts(b);
                if (x.Count != 1 || y.Count != 1) return false;
                return x[0].Value == y[0].Value && (x[0].Currency.Length == 0 || y[0].Currency.Length == 0 || x[0].Currency == y[0].Currency);
            }
            case AgentAnswerTypes.Phone:
            {
                var x = NormalisePhone(a); var y = NormalisePhone(b);
                return x.Length >= 9 && x == y;
            }
            case AgentAnswerTypes.Email: return a.Trim().Trim('.').Equals(b.Trim().Trim('.'), StringComparison.OrdinalIgnoreCase);
            case AgentAnswerTypes.Identifier: return NormaliseId(a).Length > 0 && NormaliseId(a) == NormaliseId(b);
            case AgentAnswerTypes.Date: return ParseDate(a) is { } da && ParseDate(b) is { } db ? da == db : NormaliseText(a) == NormaliseText(b);
            default: return NormaliseText(a).Length > 0 && NormaliseText(a) == NormaliseText(b);
        }
    }

    /// <summary>The positions (start, length) in <paramref name="text"/> where the value occurs, compared by type.</summary>
    public static List<(int Start, int Length)> Occurrences(string text, string value, string type)
    {
        text ??= ""; var found = new List<(int, int)>();
        if (string.IsNullOrWhiteSpace(value) || IsPlaceholder(value)) return found;
        switch (type)
        {
            case AgentAnswerTypes.Price:
            case AgentAnswerTypes.Number:
                foreach (Match m in AmountRx.Matches(text)) if (SameValue(m.Value, value, type)) found.Add((m.Index, m.Length));
                break;
            case AgentAnswerTypes.Phone:
                foreach (Match m in PhoneRx.Matches(text)) if (SameValue(m.Value, value, type)) found.Add((m.Index, m.Length));
                break;
            case AgentAnswerTypes.Email:
                foreach (Match m in EmailRx.Matches(text)) if (SameValue(m.Value, value, type)) found.Add((m.Index, m.Length));
                break;
            case AgentAnswerTypes.Date:
                foreach (Match m in DateRx.Matches(text)) if (SameValue(m.Value, value, type)) found.Add((m.Index, m.Length));
                break;
            case AgentAnswerTypes.Identifier:
            {
                var id = NormaliseId(value);
                if (id.Length == 0) break;
                var pattern = "(?<![A-Za-z0-9])" + string.Join(@"\s*", id.Select(c => c == '-' ? "[-‐-―−]" : Regex.Escape(c.ToString()))) + "(?![A-Za-z0-9])";
                foreach (Match m in Regex.Matches(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)) found.Add((m.Index, m.Length));
                break;
            }
            default:
            {
                // Text: whitespace- and case-insensitive, typographic characters unified.
                var words = NormaliseText(value).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0) break;
                var pattern = string.Join(@"\s+", words.Select(w => Regex.Escape(w).Replace("'", "['‘’]").Replace("\"", "[\"“”]").Replace("-", "[-‐-―−]")));
                foreach (Match m in Regex.Matches(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)) found.Add((m.Index, m.Length));
                break;
            }
        }
        return found;
    }

    public static bool Contains(string text, string value, string type) => Occurrences(text, value, type).Count > 0;

    /// <summary>The distinctive words of a subject (words with a capital letter or a digit, else words of 4+ letters).</summary>
    public static List<string> SubjectTerms(string subject)
    {
        var words = Regex.Matches(subject ?? "", @"[\p{L}\p{N}][\p{L}\p{N}'’\-]*").Select(m => m.Value).ToList();
        var distinctive = words.Where(w => w.Any(char.IsDigit) || char.IsUpper(w[0])).ToList();
        return (distinctive.Count > 0 ? distinctive : words.Where(w => w.Length >= 4)).Select(w => w.ToLowerInvariant()).Distinct().ToList();
    }

    /// <summary>Whether the value occurs in the text with every subject term within 160 characters of it.</summary>
    public static bool SupportedNear(string text, string value, string type, IReadOnlyList<string> terms)
    {
        foreach (var (start, length) in Occurrences(text, value, type))
        {
            if (terms.Count == 0) return true;
            var from = Math.Max(0, start - 160); var to = Math.Min(text.Length, start + length + 160);
            var window = text[from..to];
            if (terms.All(t => Regex.IsMatch(window, @"(?<![\p{L}\p{N}])" + Regex.Escape(t.TrimEnd('s')) + @"[\p{L}]{0,3}(?![\p{L}\p{N}])", RegexOptions.IgnoreCase))) return true;
        }
        return false;
    }

    /// <summary>The model's own summary: AutoWeaver's appended notes (evidence it could not confirm, files saved…) removed.</summary>
    public static string ModelSummary(string finalSummary)
    {
        var s = finalSummary ?? "";
        foreach (var marker in new[] { " (AutoWeaver could not confirm", " (None of the evidence proves", " (No evidence was cited", " (An action's outcome is uncertain", " (Not everything is done", "\nFiles saved:", "\nDownloads refused:", "\nUncertain (check the website)" })
        {
            var i = s.IndexOf(marker, StringComparison.Ordinal);
            if (i >= 0) s = s[..i];
        }
        return s.Trim();
    }

    /// <summary>A price, number, date or time alone (it proves nothing as page evidence by itself).</summary>
    public static bool ValueOnly(string s) => Regex.IsMatch(s ?? "", @"^\s*(?:(?:US|AU|A|CA|C|NZ|HK)?\$|£|€|¥|(?:GBP|USD|EUR|AUD|CAD|CHF|JPY)\b)?\s*[\d.,\s ]+\s*(?:£|€|\$|(?:GBP|USD|EUR|AUD|CAD|CHF|JPY)\b)?\s*$|^\s*\d{1,4}[-/.]\d{1,2}[-/.]\d{1,4}\s*$|^\s*\d{1,2}:\d{2}(:\d{2})?\s*(am|pm)?\s*$", RegexOptions.IgnoreCase);
}

// ------------------------------------------------------------------------------------------------ the tool, the parser, derived contracts

public static class AgentCompletionContracts
{
    public const string ToolName = "set_completion_criteria";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static JsonObject Obj(params (string Name, JsonNode Schema)[] props)
    {
        var p = new JsonObject(); foreach (var (n, s) in props) p[n] = s;
        return new JsonObject { ["type"] = "object", ["properties"] = p, ["required"] = new JsonArray(props.Select(x => (JsonNode)JsonValue.Create(x.Name)!).ToArray()), ["additionalProperties"] = false };
    }
    private static JsonObject Str(string d) => new() { ["type"] = "string", ["description"] = d };
    private static JsonObject Int(string d) => new() { ["type"] = "integer", ["description"] = d };
    private static JsonObject Num(string d) => new() { ["type"] = "number", ["description"] = d };
    private static JsonObject Bool(string d) => new() { ["type"] = "boolean", ["description"] = d };
    private static JsonObject Enum(string d, params string[] values) => new() { ["type"] = "string", ["description"] = d, ["enum"] = new JsonArray(values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()) };
    private static JsonObject Arr(JsonObject items, string d) => new() { ["type"] = "array", ["description"] = d, ["items"] = items };

    /// <summary>
    /// The strict JSON schema of set_completion_criteria: one flat deliverable object (every property required, closed,
    /// no numeric or length limits) whose kind decides which parameters count; the others are sent empty (0, "", false, []).
    /// </summary>
    public static JsonObject Schema() => Obj(("deliverables", Arr(Obj(
        ("kind", Enum("what must exist at the end", AgentDeliverableKinds.All)),
        ("description", Str("the deliverable in a few words")),
        ("count", Int("download: how many files (0 for other kinds)")),
        ("name_pattern", Str("download: the file name, or a pattern with * (\"report.csv\", \"*.pdf\"); \"\" = any")),
        ("file_type", Str("download: the extension (\".pdf\"); \"\" = any")),
        ("destination", Str("download: \"\" (the task's download folder)")),
        ("checksum_required", Bool("download: the website publishes a checksum that the file must match")),
        ("site", Str("form: the website of the form; \"\" = the current one")),
        ("path", Str("form: the path of the form page or its target (\"/apply\"); \"\" = any")),
        ("confirmation_pattern", Str("form: a regular expression for the confirmation text; \"\" = a usual confirmation")),
        ("merchant", Str("order: the shop's website; \"\" = an approved shop")),
        ("max_total", Num("order: the most the order may cost (0 = the task's cap)")),
        ("currency", Str("order: the currency code (\"GBP\"); \"\" = the task's")),
        ("order_id_pattern", Str("order: a regular expression for the order number; \"\" = any order number")),
        ("final_status", Str("order: a status word the confirmation must show (\"confirmed\"); \"\" = any")),
        ("quantity", Int("order: the number of items (0 = not checked)")),
        ("record_count_min", Int("dataset: the least number of complete records")),
        ("required_fields", Arr(Str("a field name"), "dataset: fields every record must have")),
        ("output_file", Str("dataset: the file the records are saved to")),
        ("questions", Arr(Obj(("question", Str("what must be answered")),
                ("answer_type", Enum("the kind of value", AgentAnswerTypes.All)),
                ("subject", Str("distinctive words that appear next to the value on its page (\"Northwind 14\"); \"\" = none")),
                ("each_site", Bool("the answer is needed from each required site"))), "research: the answers needed")),
        ("min_sources", Int("research: the least number of distinct websites the answers come from")),
        ("required_sites", Arr(Str("a website"), "research: websites that must be among the sources")),
        ("text", Str("page_fact: exact text the website must show after your last consequential action"))
    ), "the typed deliverables of this task")));

    /// <summary>The tool the model calls early in a task to propose what "done" means (the runtime decides whether to accept it).</summary>
    public static AiTool Tool { get; } = new(ToolName,
        "Propose, early, what must exist when this task is done, as typed deliverables AutoWeaver can check against what it records itself (saved files and checksums, an order with its total and number, a form confirmation, a saved dataset, answers found on pages you visited, a page fact). Not a claim of success: AutoWeaver verifies each deliverable at the end. It cannot weaken what the person asked for.",
        Schema());

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static decimal Dec(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : 0;
    private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (v.TryGetInt32(out var i) ? i : v.TryGetDouble(out var x) ? (x > int.MaxValue ? int.MaxValue : x < int.MinValue ? int.MinValue : (int)x) : 0) : 0;
    private static List<string> List(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => (x.GetString() ?? "").Trim()).Where(x => x.Length > 0).ToList() : new();

    /// <summary>
    /// Parses and validates the model's set_completion_criteria arguments. Returns the contract (Source "model"), or null
    /// with the problems. Absurd or weakening contracts are refused: no deliverables, a download count of 0, a page fact
    /// that is the person's own words or a bare value, a pattern that matches anything, a currency, shop or total
    /// outside the task's purchase authority, a destination other than the task's download folder.
    /// </summary>
    public static (AgentCompletionContract? Contract, string? Error) Parse(string argumentsJson, AgentTask task)
    {
        JsonElement root;
        try { using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson); root = doc.RootElement.Clone(); }
        catch (JsonException) { return (null, "the arguments are not valid JSON"); }
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("deliverables", out var list) || list.ValueKind != JsonValueKind.Array) return (null, "deliverables must be a list");
        var problems = new List<string>();
        var contract = new AgentCompletionContract { Source = "model" };
        var personWords = task.Instructions.Select(i => i.Text).Append(task.Goal).Where(t => t.Trim().Length > 0).Select(AgentValueMatch.NormaliseText).ToList();
        var policy = task.Policy;
        var n = 0;
        foreach (var e in list.EnumerateArray())
        {
            n++;
            if (e.ValueKind != JsonValueKind.Object) { problems.Add($"deliverable {n} is not an object"); continue; }
            var kind = Str(e, "kind");
            var d = new AgentDeliverable { Kind = kind, Description = AiProviders.Trim(Str(e, "description"), 200) };
            var p = $"deliverable {n} ({kind})";
            switch (kind)
            {
                case AgentDeliverableKinds.Download:
                    d.Count = Int(e, "count"); d.NamePattern = Str(e, "name_pattern"); d.FileType = Str(e, "file_type"); d.Destination = Str(e, "destination"); d.ChecksumRequired = Bool(e, "checksum_required");
                    if (d.Count < 1) problems.Add($"{p}: the count must be at least 1");
                    if (d.Count > 100) problems.Add($"{p}: a count of {d.Count} files is not plausible");
                    if (d.NamePattern.Length > 200 || d.NamePattern.IndexOfAny(['\\', '/', ':', '"', '<', '>', '|']) >= 0) problems.Add($"{p}: the name pattern must be a file name or a pattern such as *.pdf");
                    if (d.FileType.Length > 0 && !Regex.IsMatch(d.FileType, @"^\.?[A-Za-z0-9]{1,12}$")) problems.Add($"{p}: the file type must be an extension such as .pdf");
                    if (d.FileType.Length > 0 && !d.FileType.StartsWith('.')) d.FileType = "." + d.FileType;
                    if (d.Destination.Length > 0 && !SameFolder(d.Destination, policy.DownloadFolder)) problems.Add($"{p}: files are saved only to the task's download folder; leave the destination empty");
                    break;
                case AgentDeliverableKinds.Form:
                    d.Site = Str(e, "site"); d.Path = Str(e, "path"); d.ConfirmationPattern = Str(e, "confirmation_pattern");
                    if (d.Site.Length > 0 && AgentPolicyEngine.Site(d.Site).Length == 0) problems.Add($"{p}: the site is not a website");
                    if (d.Path.Length > 0 && !d.Path.StartsWith('/')) d.Path = "/" + d.Path;
                    if (PatternProblem(d.ConfirmationPattern) is { } why) problems.Add($"{p}: the confirmation pattern {why}");
                    break;
                case AgentDeliverableKinds.Order:
                    d.Merchant = Str(e, "merchant"); d.MaxTotal = Dec(e, "max_total"); d.Currency = Str(e, "currency").ToUpperInvariant(); d.OrderIdPattern = Str(e, "order_id_pattern"); d.FinalStatus = AiProviders.Trim(Str(e, "final_status"), 40); d.Quantity = Int(e, "quantity");
                    if (d.MaxTotal < 0) problems.Add($"{p}: the total cannot be negative");
                    if (d.Quantity < 0 || d.Quantity > 10000) problems.Add($"{p}: the quantity is not plausible");
                    if (policy.Purchases is { } buy)
                    {
                        if (d.Currency.Length > 0 && !d.Currency.Equals(buy.Currency, StringComparison.OrdinalIgnoreCase)) problems.Add($"{p}: the task's purchases are in {buy.Currency}, not {d.Currency}");
                        if (d.Merchant.Length > 0 && buy.Merchants.Count > 0 && !buy.Merchants.Any(m => AgentPolicyEngine.Site(m) == AgentPolicyEngine.Site(d.Merchant))) problems.Add($"{p}: {d.Merchant} is not one of the task's approved shops");
                        var cap = Caps(policy).DefaultIfEmpty(0).Min();
                        if (cap > 0 && d.MaxTotal > cap) problems.Add($"{p}: {d.MaxTotal:0.00} is above the task's spending cap {cap:0.00}");
                    }
                    if (d.Currency.Length > 0 && !Regex.IsMatch(d.Currency, "^[A-Z]{3}$")) problems.Add($"{p}: the currency must be a 3-letter code");
                    if (PatternProblem(d.OrderIdPattern) is { } why2) problems.Add($"{p}: the order number pattern {why2}");
                    break;
                case AgentDeliverableKinds.Dataset:
                    d.RecordCountMin = Int(e, "record_count_min"); d.RequiredFields = List(e, "required_fields"); d.OutputFile = Str(e, "output_file");
                    if (d.RecordCountMin < 1) problems.Add($"{p}: at least 1 record is needed");
                    if (d.OutputFile.Length == 0) problems.Add($"{p}: the output file is needed");
                    if (d.RequiredFields.Count > 200) problems.Add($"{p}: too many required fields");
                    break;
                case AgentDeliverableKinds.Research:
                    d.MinSources = Int(e, "min_sources"); d.RequiredSites = List(e, "required_sites");
                    if (e.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array)
                        foreach (var q in qs.EnumerateArray().Where(q => q.ValueKind == JsonValueKind.Object))
                            d.Questions.Add(new AgentResearchQuestion { Question = AiProviders.Trim(Str(q, "question"), 300), AnswerType = Str(q, "answer_type"), Subject = AiProviders.Trim(Str(q, "subject"), 120), EachSite = Bool(q, "each_site") });
                    if (d.Questions.Count == 0) problems.Add($"{p}: name at least one answer it needs");
                    if (d.Questions.Any(q => q.Question.Length == 0)) problems.Add($"{p}: a question is empty");
                    if (d.Questions.Any(q => !AgentAnswerTypes.All.Contains(q.AnswerType))) problems.Add($"{p}: an answer type is not one of {string.Join(", ", AgentAnswerTypes.All)}");
                    if (d.MinSources < 0 || d.MinSources > 50) problems.Add($"{p}: the number of sources is not plausible");
                    if (d.Questions.Any(q => q.EachSite) && d.RequiredSites.Count == 0) problems.Add($"{p}: an answer needed from each site needs the required sites");
                    if (d.RequiredSites.Any(s => AgentPolicyEngine.Site(s).Length == 0)) problems.Add($"{p}: a required site is not a website");
                    break;
                case AgentDeliverableKinds.PageFact:
                {
                    d.Text = AiProviders.Trim(Str(e, "text"), 300);
                    var normal = AgentValueMatch.NormaliseText(d.Text);
                    if (normal.Length < 6) problems.Add($"{p}: the text is too short to show a result");
                    else if (AgentValueMatch.ValueOnly(d.Text)) problems.Add($"{p}: a price, number or date alone shows no result");
                    else if (personWords.Any(w => w.Contains(normal) || normal.Contains(w) && w.Length >= 12)) problems.Add($"{p}: the text is the person's own words, which prove nothing about the website");
                    break;
                }
                default:
                    problems.Add($"deliverable {n}: unknown kind “{kind}”");
                    break;
            }
            contract.Deliverables.Add(d);
        }
        if (n == 0) problems.Add("at least one deliverable is needed");
        if (n > 20) problems.Add("more than 20 deliverables");
        return problems.Count > 0 ? (null, string.Join("; ", problems.Take(8))) : (contract, null);
    }

    private static string? PatternProblem(string pattern)
    {
        if (pattern.Length == 0) return null;
        if (pattern.Length > 200) return "is too long";
        try
        {
            var rx = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            if (rx.IsMatch("")) return "matches empty text";
            if (rx.IsMatch("the quick brown fox jumps over the lazy dog 1234")) return "matches almost any text";
        }
        catch (ArgumentException) { return "is not a valid regular expression"; }
        catch (RegexMatchTimeoutException) { return "is too slow"; }
        return null;
    }

    internal static IEnumerable<decimal> Caps(AgentPolicy policy)
    {
        if (policy.Purchases is not { } buy) yield break;
        if (buy.MaxPerOrder > 0) yield return buy.MaxPerOrder;
        if (buy.MaxTotal > 0) yield return buy.MaxTotal;
    }

    internal static bool SameFolder(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return false;
        try { return string.Equals(System.IO.Path.GetFullPath(a).TrimEnd('\\', '/'), System.IO.Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    // ---------------------------------------------------------------------------- derived from the goal

    private static readonly Regex FileNameRx = new(@"(?<![\w.\-])([\w\-]+(?:\.[\w\-]+)*\.(?:csv|pdf|zip|txt|xlsx?|docx?|pptx?|json|xml|png|jpe?g|gif|svg|mp3|mp4|wav|tsv|md|rtf|odt|ods|gz|tar|7z|epub|ics|html?))\b", RegexOptions.IgnoreCase);
    private static readonly string[] NumberWords = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve"];
    private static int? NumberWord(string w) => int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : Array.IndexOf(NumberWords, w.ToLowerInvariant()) is var k and >= 0 ? k : null;
    private const string NumberAlt = @"\d{1,4}|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve";

    /// <summary>
    /// A conservative contract from the person's goal when the model proposes none: only intents that are stated
    /// unambiguously ("Download report.csv and manual.pdf" → 2 downloads with those names; "Buy 3 wireless mice" → 1
    /// order of 3; "Create an account…" → 1 form; "Find the price of the Northwind 14" → 1 sourced price; "compare … at
    /// three shops: URL, URL, URL … the price at each" → a price from each site). Null when nothing is unambiguous or
    /// when any recognised intent is ambiguous (a partial contract would make a part of the goal unverifiable-by-design).
    /// </summary>
    public static AgentCompletionContract? DeriveContract(string goal, AgentPolicy policy) => Derive(goal, policy, []);

    /// <summary>
    /// The derived contract for a task as it stands now: its current goal AND the person's later instructions (after the
    /// latest goal), so a purchase the person withdrew ("don't place the order, just leave them in the basket") is no
    /// longer a deliverable, a changed quantity ("make it 6") is the one checked, and a spending limit typed later
    /// ("no more than £80") narrows the authorised total. Purchase intent is the runtime's own rule over the same texts
    /// (<see cref="AutonomousAgentRuntime.HasPurchaseIntent"/>). Null when nothing is unambiguous.
    /// </summary>
    public static AgentCompletionContract? DeriveContract(AgentTask task) => Derive(task.Goal, task.Policy, LaterWords(task), OrderHappened(task));

    /// <summary>
    /// Whether an order exists in the task's record: placed (an order fact), or decided and saved as in flight / with an
    /// unknown outcome (a consequential action with a purchase amount that was allowed or approved). Once an order
    /// happened, it is checked against the goal's terms whatever the person said afterwards (review V1).
    /// </summary>
    public static bool OrderHappened(AgentTask task) =>
        task.Orders.Count > 0 || task.Actions.Any(a => a.Amount != null && a.Class == "consequential" && a.Decision is "allowed" or "approved" or "approved-similar");

    /// <summary>
    /// A clear withdrawal of the purchase in the person's words: "don't place the order", "don't buy them", "cancel the
    /// order", "forget the purchase", "just leave them in the basket". Narrower than the runtime's intent rule on purpose:
    /// "don't buy anything else", "don't buy more than 3", "don't pay with PayPal", "don't buy from another shop" qualify
    /// the purchase; they do not withdraw it.
    /// </summary>
    internal static bool WithdrawsPurchase(string text)
    {
        foreach (Match sentence in Regex.Matches(text ?? "", @"[^.!?;\n]+"))
            foreach (var clause in Regex.Split(sentence.Value, @",|\b(?:and|but|then)\b", RegexOptions.IgnoreCase).Select(c => c.Trim()).Where(c => c.Length > 0))
            {
                if (Regex.IsMatch(clause, @"\b(?:don'?t|do\s+not|dont|never|no\s+need\s+to|stop|not)\s+(?:(?:go\s+ahead\s+and|actually|yet|bother\s+to)\s+)?(?:buy(?:ing)?|order(?:ing)?|purchas(?:e|ing)|check(?:ing)?\s?out|place\s+(?:the|an|my|this|that|any)\s+orders?|plac(?:e|ing)\s+orders?|complete\s+the\s+(?:order|purchase|checkout|payment))\b"
                        + @"(?!\s+(?:anything|any(?:thing)?\s+more|any\s+others?|something)\s+else\b|\s+(?:anything|any)\s+(?:else|more)\b|\s+(?:more|another|extra|other|again|twice)\b|\s+(?:with|from|via|using|at|on|over|above|under|below|more\s+than|less\s+than)\b)", RegexOptions.IgnoreCase)
                    || Regex.IsMatch(clause, @"^(?:(?:please|just|actually|ok(?:ay)?)\s+)*(?:cancel|forget(?:\s+about)?|scrap|drop|abandon|call\s+off)\s+(?:the|my|this|that)\s+(?:order|purchase|checkout|basket)\b", RegexOptions.IgnoreCase)
                    || Regex.IsMatch(clause, @"^(?:(?:please|just|actually|ok(?:ay)?)\s+)*(?:leave|keep)\s+(?:them|it|the\s+\w+|everything)\s+in\s+the\s+(?:basket|cart|bag|trolley)\b", RegexOptions.IgnoreCase))
                    return true;
            }
        return false;
    }

    /// <summary>The person's own words after the latest goal (the instruction kinds the runtime counts for purchase intent).</summary>
    internal static List<string> LaterWords(AgentTask task)
    {
        var lastGoal = task.Instructions.FindLastIndex(i => i.Kind == "goal");
        return task.Instructions.Skip(lastGoal + 1).Where(i => i.Kind is "answer" or "constrain" or "correct" or "reprioritise" or "add" or "other")
            .Select(i => i.IntentText ?? i.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
    }

    /// <summary>
    /// The contract that applies when a task finishes: the model's own criteria kept in <see cref="AgentTask.Completion"/>
    /// merged with the contract derived from the task as it stands NOW (the stored derived part is derived again, so
    /// later instructions count). When the person clearly withdrew the purchase (<see cref="WithdrawsPurchase"/>) AND no
    /// order exists in the record (<see cref="OrderHappened"/>), an order criterion the model proposed is dropped as well
    /// and the notes say so; an order that happened is always checked against the goal's terms (review V1).
    /// Null when there is nothing to check (the evidence rule then decides, as before typed verification).
    /// </summary>
    public static AgentCompletionContract? Current(AgentTask task)
    {
        var derived = DeriveContract(task);
        var stored = task.Completion;
        if (stored == null) return derived;
        var own = stored.Deliverables.Where(d => d.Origin != "derived").ToList();
        var notes = stored.Notes.Where(n => !n.StartsWith("kept from the goal", StringComparison.Ordinal) && !n.StartsWith("added from the goal", StringComparison.Ordinal)).ToList();
        // Dropped only when the person clearly withdrew the purchase AND no order exists: an order that happened is always
        // checked (review V1: an unrelated "don't …" must never stop an order's total, quantity or shop being checked).
        if (own.Any(d => d.Kind == AgentDeliverableKinds.Order) && !OrderHappened(task) && !PurchaseStillWanted(task.Goal, LaterWords(task)))
        {
            own.RemoveAll(d => d.Kind == AgentDeliverableKinds.Order);
            notes.Add("the order criterion was dropped: the person withdrew the purchase and no order was placed");
        }
        if (own.Count == 0)
        {
            derived?.Notes.AddRange(notes);
            return derived;
        }
        return Effective(new AgentCompletionContract { Source = stored.Source, Deliverables = own, Notes = notes, SetAt = stored.SetAt }, derived);
    }

    private static readonly Regex LaterQuantity = new(@"\b(?:make\s+it|change\s+(?:it|that|the\s+quantity)\s+to|(?:buy|order|purchase|get)(?:\s+only)?)\s+(?<n>" + NumberAlt + @")\b|\b(?<n>" + NumberAlt + @")\s+(?:[a-z]+\s+){0,2}instead\b", RegexOptions.IgnoreCase);

    /// <summary>The purchase as the person's words leave it: the latest of a clear withdrawal or a renewed request wins.</summary>
    private static bool PurchaseStillWanted(string goal, IReadOnlyList<string> later)
    {
        var wanted = AutonomousAgentRuntime.HasPurchaseIntent([goal]);
        foreach (var text in later)
        {
            if (WithdrawsPurchase(text)) wanted = false;
            else if (AutonomousAgentRuntime.HasPurchaseIntent([text])) wanted = true;
        }
        return wanted;
    }

    private static AgentCompletionContract? Derive(string goal, AgentPolicy policy, IReadOnlyList<string> later, bool orderHappened = false)
    {
        var g = Regex.Replace(goal ?? "", @"\s+", " ").Trim();
        if (g.Length == 0) return null;
        var contract = new AgentCompletionContract { Source = "derived" };
        var researchOnly = Regex.IsMatch(g, @"\b(research only|do not (buy|order|purchase)|don't (buy|order|purchase)|without (buying|ordering|purchasing)|nothing (bought|ordered))\b", RegexOptions.IgnoreCase);
        var urls = Regex.Matches(g, @"https?://[^\s,;)]+").Select(m => m.Value.TrimEnd('.', ',')).ToList();
        var noUrls = Regex.Replace(g, @"https?://[^\s,;)]+", " ");

        // Downloads
        if (Regex.IsMatch(noUrls, @"\b(download|save)\b", RegexOptions.IgnoreCase) && Regex.IsMatch(noUrls, @"\bdownload", RegexOptions.IgnoreCase))
        {
            var checksum = Regex.IsMatch(g, @"\b(check ?sums?|sha-?256|sha-?1|md5|hash(es)?|integrity)\b", RegexOptions.IgnoreCase);
            var names = FileNameRx.Matches(noUrls).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count > 0)
                foreach (var name in names)
                    contract.Deliverables.Add(new AgentDeliverable { Kind = AgentDeliverableKinds.Download, Description = "download " + name, Count = 1, NamePattern = name, Destination = policy.DownloadFolder, ChecksumRequired = checksum });
            else if (Regex.Match(noUrls, @"\bdownload (?:the |all )?(?<n>" + NumberAlt + @") (?<t>pdf|csv|zip|txt|json|xlsx?|docx?)s?\b", RegexOptions.IgnoreCase) is { Success: true } m && NumberWord(m.Groups["n"].Value) is { } count and > 0)
                contract.Deliverables.Add(new AgentDeliverable { Kind = AgentDeliverableKinds.Download, Description = $"download {count} {m.Groups["t"].Value} file(s)", Count = count, FileType = "." + m.Groups["t"].Value.ToLowerInvariant(), Destination = policy.DownloadFolder, ChecksumRequired = checksum });
            else return null;   // "download the files": how many and which is not stated
        }

        // Orders: only from an explicit purchase request in the person's words, by the runtime's own intent rule
        // (rule 4, M9). "Open checkout", "basket" or "cart" alone never derive an order.
        // The person's later words count: "don't place the order" withdraws the purchase (the same rule over the same words),
        // and a purchase asked for only later ("ok, buy it") is derived too.
        var questionLike = Regex.IsMatch(noUrls, @"^(what|which|how|find|tell me|compare|look up|search|check)\b", RegexOptions.IgnoreCase);
        // Each later instruction either clearly withdraws the purchase, asks for it (again), or leaves it as it was; an
        // unrelated "don't" ("don't pay with PayPal", "don't buy anything else") is neither. Once an order exists it is
        // checked against the goal's terms whatever was said afterwards (review V1).
        var goalBuys = AutonomousAgentRuntime.HasPurchaseIntent([g]) && !researchOnly && !questionLike;
        var laterBuys = later.Any(t => !WithdrawsPurchase(t) && AutonomousAgentRuntime.HasPurchaseIntent([t]));
        var wanted = goalBuys;
        foreach (var text in later)
        {
            if (WithdrawsPurchase(text)) wanted = false;
            else if (AutonomousAgentRuntime.HasPurchaseIntent([text])) wanted = true;
        }
        if ((wanted || orderHappened) && (goalBuys || laterBuys))
        {
            var quantity = Regex.Match(noUrls, @"\b(?:buy|purchase|order)\s+(?<n>" + NumberAlt + @")\b", RegexOptions.IgnoreCase) is { Success: true } q && NumberWord(q.Groups["n"].Value) is { } qn ? qn : 0;
            // The latest quantity the person typed ("make it 6 mice instead") replaces the goal's.
            foreach (var text in later)
                if (LaterQuantity.Match(text) is { Success: true } lq && NumberWord(lq.Groups["n"].Value) is { } ln and > 0) quantity = ln;
            var buy = policy.Purchases;
            var order = new AgentDeliverable
            {
                Kind = AgentDeliverableKinds.Order, Description = "one order", Quantity = quantity,
                Merchant = buy is { Merchants.Count: 1 } ? buy.Merchants[0] : "", Currency = buy?.Currency ?? "", MaxTotal = Caps(policy).DefaultIfEmpty(0).Min()
            };
            // A spending limit the person stated in the goal ("no more than £500") narrows the authorised total: the
            // smallest of the goal's limit and the policy caps applies (Verify adds an approved amount). A limit in another
            // currency than the cap's is never converted: the order is then Unverifiable.
            var limits = GoalLimits(noUrls).Concat(later.SelectMany(GoalLimits)).ToList();
            if (limits.Count > 0)
            {
                var currencies = limits.Select(l => l.Currency).Distinct().ToList();
                if (currencies.Count > 1 || order.Currency.Length > 0 && currencies[0] != order.Currency)
                    order.LimitConflict = $"the goal's limit ({string.Join(", ", limits.Select(l => $"{l.Amount:0.00} {l.Currency}"))}) is not in the authorised currency{(order.Currency.Length > 0 ? " (" + order.Currency + ")" : "")}; amounts are not converted";
                else
                {
                    var goalMax = limits.Min(l => l.Amount);
                    order.MaxTotal = order.MaxTotal > 0 ? Math.Min(order.MaxTotal, goalMax) : goalMax;
                    order.Currency = currencies[0];
                }
            }
            contract.Deliverables.Add(order);
        }
        if (!goalBuys)
        {
            // Forms (account changes and submissions)
            var hasDownload = contract.Deliverables.Any(d => d.Kind == AgentDeliverableKinds.Download);
            if (!questionLike && Regex.IsMatch(noUrls, @"\b(create (an|my|a new) account|register|sign up|apply|submit|send (the|my|a|an)|renew|subscribe|accept|" + (hasDownload ? "" : "save|") + @"redeem|book|reserve|enrol|enroll|join|change (the|my)|update (the|my))\b", RegexOptions.IgnoreCase))
                contract.Deliverables.Add(new AgentDeliverable { Kind = AgentDeliverableKinds.Form, Description = "the form is submitted and confirmed" });

            // Research
            if (questionLike)
            {
                var research = Research(noUrls, urls);
                if (research == null) return null;
                contract.Deliverables.Add(research);
            }
        }
        foreach (var d in contract.Deliverables) d.Origin = "derived";
        return contract.Deliverables.Count > 0 ? contract : null;
    }

    private static readonly Regex GoalLimitRx = new(@"\b(?:no more than|not more than|no higher than|not over|under|below|less than|at most|max(?:imum)?(?:\s+of)?|up to|budget(?:\s+(?:of|is))?|within(?:\s+a\s+budget\s+of)?|limit(?:\s+of)?|cap(?:\s+of)?|(?:don'?t|do not|never)\s+(?:spend|pay)\s+(?:more than|over|above))\s*:?\s*(?<amt>(?<c1>US\$|£|\$|€)\s?(?<n1>\d[\d,]*(?:\.\d{1,2})?)|(?<n2>\d[\d,]*(?:\.\d{1,2})?)\s?(?<c2>£|€|gbp|usd|eur|pounds?(?:\s+sterling)?|quid|dollars?|euros?)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Spending limits stated in the person's words ("no more than £500", "under 300 dollars"), with their currency. Amounts without a currency are not limits.</summary>
    public static List<(decimal Amount, string Currency)> GoalLimits(string text)
    {
        var limits = new List<(decimal, string)>();
        foreach (Match m in GoalLimitRx.Matches(text ?? ""))
        {
            var number = (m.Groups["n1"].Success ? m.Groups["n1"].Value : m.Groups["n2"].Value).Replace(",", "");
            var symbol = (m.Groups["c1"].Success ? m.Groups["c1"].Value : m.Groups["c2"].Value).ToLowerInvariant();
            var currency = symbol switch
            {
                "£" or "gbp" or "quid" => "GBP", "€" or "eur" or "euro" or "euros" => "EUR", "$" or "us$" or "usd" or "dollar" or "dollars" => "USD",
                _ when symbol.StartsWith("pound") => "GBP", _ => ""
            };
            if (currency.Length > 0 && decimal.TryParse(number, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) && amount > 0) limits.Add((amount, currency));
        }
        return limits;
    }

    private static AgentDeliverable? Research(string g, List<string> urls)
    {
        var type = Regex.IsMatch(g, @"\b(price|cost|cheapest|how much)\b", RegexOptions.IgnoreCase) ? AgentAnswerTypes.Price
            : Regex.IsMatch(g, @"\b(phone|telephone|tel\.?)\b", RegexOptions.IgnoreCase) ? AgentAnswerTypes.Phone
            : Regex.IsMatch(g, @"\be-?mail\b", RegexOptions.IgnoreCase) ? AgentAnswerTypes.Email
            : Regex.IsMatch(g, @"\b(how many|number of)\b", RegexOptions.IgnoreCase) ? AgentAnswerTypes.Number
            : Regex.IsMatch(g, @"\b(reference|code|order number|id|version)\b", RegexOptions.IgnoreCase) ? AgentAnswerTypes.Identifier
            : null;
        if (type == null) return null;   // a free-text answer: not checkable without the model's own criteria
        var subject = "";
        if (Regex.Match(g, @"\b(?:of|for)\s+(?:the\s+|a\s+|an\s+)?(?<s>(?:[A-Z0-9][\w\-]*\s*){1,4})", RegexOptions.None) is { Success: true } s) subject = s.Groups["s"].Value.Trim();
        if (type == AgentAnswerTypes.Number && Regex.Match(g, @"\bhow many\s+(?<n>[a-z]+)", RegexOptions.IgnoreCase) is { Success: true } hm && hm.Groups["n"].Value.Length >= 3 && hm.Groups["n"].Value is not ("there" or "are" or "is")) subject = hm.Groups["n"].Value;
        if (type == AgentAnswerTypes.Number && Regex.Match(g, @"\bhow many\s+(?:\w+\s+){0,3}?(?<n>results|items|products|rows|records|pages|people|reviews)\b", RegexOptions.IgnoreCase) is { Success: true } hm2) subject = hm2.Groups["n"].Value;
        var sites = urls.Select(u => AgentPolicyEngine.Site(u)).Where(x => x.Length > 0).Distinct().ToList();
        var count = Regex.Match(g, @"\b(?<n>" + NumberAlt + @")\s+(?:different\s+|distinct\s+)?(?:shops|sites|websites|stores|retailers|sources|pages)\b", RegexOptions.IgnoreCase) is { Success: true } c && NumberWord(c.Groups["n"].Value) is { } k ? k : 0;
        if (count > 0 && sites.Count > 0 && sites.Count != count) return null;   // "three shops" but two addresses: ambiguous
        var eachSite = sites.Count > 1 && Regex.IsMatch(g, @"\b(at each|on each|for each|each (shop|site|store)|all three|every (shop|site))\b", RegexOptions.IgnoreCase);
        if (sites.Count > 1 && !eachSite) return null;   // several sites, but what is needed from each is not stated
        var question = Regex.Replace(g, @"\s+", " ").Trim().TrimEnd('.', '?');
        return new AgentDeliverable
        {
            Kind = AgentDeliverableKinds.Research, Description = "a sourced answer",
            Questions = { new AgentResearchQuestion { Question = AiProviders.Trim(question, 200), AnswerType = type, Subject = subject, EachSite = eachSite } },
            MinSources = Math.Max(1, Math.Max(count, sites.Count)), RequiredSites = sites
        };
    }

    /// <summary>
    /// The contract that applies. EVERY derived deliverable (what the person's goal requires) is kept, and every one of the
    /// model's is added after them: both sets must be met, so the model can add criteria but can never replace, loosen or
    /// drop what the goal requires (no "covers" comparison that could miss a field: another site, a looser pattern, fewer
    /// questions). Each deliverable is marked with its Origin, and downloads claim files only within their own origin, so a
    /// model item that repeats a derived one is checked against the same files rather than demanding extra copies.
    /// Either argument may be null.
    /// </summary>
    public static AgentCompletionContract? Effective(AgentCompletionContract? model, AgentCompletionContract? derived)
    {
        if (model == null) return derived;
        if (derived == null || derived.Deliverables.Count == 0) return model;
        var merged = new AgentCompletionContract { Source = model.Source, Notes = model.Notes.ToList(), SetAt = model.SetAt };
        foreach (var d in derived.Deliverables) { d.Origin = "derived"; merged.Deliverables.Add(d); merged.Notes.Add("kept from the goal: " + d.Describe()); }
        foreach (var m in model.Deliverables) { if (m.Origin.Length == 0) m.Origin = model.Source; merged.Deliverables.Add(m); }
        return merged;
    }
}

// ------------------------------------------------------------------------------------------------ the verifier

public static class AgentVerifier
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>A usual confirmation (used when a form deliverable gives no pattern).</summary>
    public static readonly Regex DefaultConfirmation = new(@"\b(thank you|thanks|confirmed|confirmation|received|success(ful(ly)?)?|complete(d)?|saved|submitted|registered|renewed|accepted|updated|changed|booked|reserved|subscribed|redeemed|reference|ref(\.|erence)? ?(no|number)?|application (received|sent))\b", RegexOptions.IgnoreCase);

    // An order number: after "order/confirmation/reference/booking/receipt", never an amount ("Order total: £549.00" has no
    // order number: the gap may not mention a total or price, and the token may not follow a currency sign or be decimal).
    private static readonly Regex DefaultOrderId = new(@"\b(order|confirmation|reference|booking|receipt)\b(?:(?!total|subtotal|amount|price|cost|sum)[^.\n]){0,40}?(?:number|no\.?|id|ref(?:erence)?|#)?\s*(?:is|:)?\s*#?(?<![£$€¥\d.,])(?<id>(?=[A-Z0-9\-]*\d)[A-Z0-9][A-Z0-9\-]{2,})(?![.,]\d)(?![A-Z0-9\-])", RegexOptions.IgnoreCase);

    private static bool After(long seq, long than) => seq > than;

    /// <summary>
    /// Checks every deliverable against recorded facts only, and classifies the result for the benchmark. Pure: call
    /// <see cref="AgentVerificationFacts.RefreshFiles"/> first to re-read files. A null or empty contract is Unverified.
    /// </summary>
    public static VerificationReport Verify(AgentCompletionContract? contract, AgentVerificationFacts facts, AgentTask task)
    {
        var report = new VerificationReport { ContractSource = contract?.Source ?? "" };
        if (contract != null)
        {
            // Files are claimed per origin: within one origin no file counts twice; a derived and a model deliverable may share one.
            var claimedByOrigin = new Dictionary<string, HashSet<AgentDownloadFact>>();
            // Exact-name downloads claim their files first, so a pattern deliverable never counts the same file twice.
            var order = contract.Deliverables.Select((d, i) => (d, i)).OrderBy(x => x.d.Kind == AgentDeliverableKinds.Download && x.d.NamePattern.IndexOfAny(['*', '?']) < 0 && x.d.NamePattern.Length > 0 ? 0 : 1).ToList();
            var results = new AgentDeliverableResult[contract.Deliverables.Count];
            foreach (var (d, i) in order)
            {
                var r = d.Kind switch
                {
                    AgentDeliverableKinds.Download => Download(d, facts, task, claimedByOrigin.TryGetValue(d.Origin, out var set) ? set : claimedByOrigin[d.Origin] = new()),
                    AgentDeliverableKinds.Form => Form(d, facts, task),
                    AgentDeliverableKinds.Order => Order(d, facts, task),
                    AgentDeliverableKinds.Dataset => Dataset(d, facts),
                    AgentDeliverableKinds.Research => Research(d, facts, task),
                    AgentDeliverableKinds.PageFact => PageFact(d, facts, task),
                    _ => new AgentDeliverableResult { Verdict = AgentDeliverableVerdict.Unverifiable, Reason = "unknown kind" }
                };
                r.Index = i; r.Kind = d.Kind; r.Description = d.Describe();
                results[i] = r;
            }
            report.Results = results.ToList();
        }
        var met = report.Results.Count(r => r.Verdict == AgentDeliverableVerdict.Met);
        report.Overall = report.Results.Count > 0 && met == report.Results.Count ? AgentVerificationOverall.Verified : met > 0 ? AgentVerificationOverall.Partial : AgentVerificationOverall.Unverified;
        (report.FailureClass, report.FailureExplanation) = AgentFailureClassifier.Classify(task, report, contract);
        return report;
    }

    /// <summary>
    /// The final status from the model's claim and the report. Verification never raises a status above the model's
    /// claim (a "partial" stays partial), and an uncertain action never ends Verified.
    /// </summary>
    public static AgentTaskStatus StatusFor(string claimed, VerificationReport report, AgentTask task)
    {
        if (claimed != "completed") return claimed switch { "partial" => AgentTaskStatus.PartiallyCompleted, "blocked" => AgentTaskStatus.Blocked, _ => AgentTaskStatus.Failed };
        if (task.UncertainActions.Count > 0) return AgentTaskStatus.CompletedUnverified;
        return report.Overall switch
        {
            AgentVerificationOverall.Verified => AgentTaskStatus.CompletedVerified,
            AgentVerificationOverall.Partial => AgentTaskStatus.PartiallyCompleted,
            _ => AgentTaskStatus.CompletedUnverified
        };
    }

    private static AgentDeliverableResult Res(AgentDeliverableVerdict v, string reason, IEnumerable<string>? evidence = null) => new() { Verdict = v, Reason = reason, Evidence = evidence?.ToList() ?? new() };

    private static Regex Glob(string pattern) => new("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string SiteName(AgentDownloadFact f)
    {
        var name = f.Name.Length > 0 ? f.Name : Path.GetFileName(f.Path);
        name = Regex.Replace(name, @"^\d{8}-\d{6}-", "");
        return Regex.Replace(name, @" \(\d+\)(?=\.[^.]+$|$)", "");
    }

    /// <summary>"match", "mismatch" or "none" (no checksum published).</summary>
    private static string Checksum(AgentDownloadFact f)
    {
        if (f.PublishedSha256.Length > 0) return string.Equals(f.PublishedSha256.Trim(), f.Sha256.Trim(), StringComparison.OrdinalIgnoreCase) && f.Sha256.Length > 0 ? "match" : "mismatch";
        if (f.Integrity.StartsWith("matches", StringComparison.Ordinal)) return "match";
        if (f.Integrity.StartsWith("does not match", StringComparison.Ordinal)) return "mismatch";
        return "none";
    }

    private static AgentDeliverableResult Download(AgentDeliverable d, AgentVerificationFacts facts, AgentTask task, HashSet<AgentDownloadFact> claimed)
    {
        var count = Math.Max(1, d.Count);
        var destination = d.Destination.Length > 0 ? d.Destination : task.Policy.DownloadFolder;
        var glob = d.NamePattern.Length > 0 ? Glob(d.NamePattern) : null;
        bool NameOk(AgentDownloadFact f) => (glob == null || glob.IsMatch(SiteName(f))) && (d.FileType.Length == 0 || string.Equals(Path.GetExtension(SiteName(f)), d.FileType, StringComparison.OrdinalIgnoreCase));
        var named = facts.Files.Where(f => NameOk(f) && !claimed.Contains(f)).ToList();
        if (named.Count == 0)
            return Res(AgentDeliverableVerdict.Unmet, facts.Files.Count == 0 ? "no file was saved by this task" : $"none of the saved files ({string.Join(", ", facts.Files.Select(SiteName))}) matches {(d.NamePattern.Length > 0 ? d.NamePattern : d.FileType)}");
        var problems = new List<string>(); var good = new List<AgentDownloadFact>();
        foreach (var f in named)
        {
            if (!f.Exists) { problems.Add($"{SiteName(f)} is no longer on disk"); continue; }
            if (f.Sha256.Length == 0) { problems.Add($"{SiteName(f)} could not be read"); continue; }
            var folder = f.Folder.Length > 0 ? f.Folder : Path.GetDirectoryName(f.Path) ?? "";
            if (destination.Length > 0 && !AgentCompletionContracts.SameFolder(folder, destination)) { problems.Add($"{SiteName(f)} is in {folder}, not in {destination}"); continue; }
            var sum = Checksum(f);
            if (sum == "mismatch") { problems.Add($"{SiteName(f)} does not match the checksum the website published (SHA-256 {f.Sha256})"); continue; }
            if (d.ChecksumRequired && sum == "none") { problems.Add($"{SiteName(f)}: the website published no checksum to compare with"); continue; }
            good.Add(f);
        }
        var evidence = good.Select(f => $"{f.Path} · {f.Bytes:N0} bytes · SHA-256 {f.Sha256}{(Checksum(f) == "match" ? " · matches the published checksum" : "")}{(facts.Historical ? " · (from the task record)" : "")}").ToList();
        if (good.Count >= count)
        {
            foreach (var f in good.Take(count)) claimed.Add(f);
            return Res(AgentDeliverableVerdict.Met, $"{good.Count} matching file(s) saved{(destination.Length > 0 ? " in the download folder" : "")}{(good.All(f => Checksum(f) == "match") ? ", checksums match" : "")}{(good.Count > count ? $" ({good.Count - count} more than requested)" : "")}", evidence);
        }
        foreach (var f in good) claimed.Add(f);
        var onlyUnverifiable = problems.Count > 0 && problems.All(p => p.Contains("published no checksum"));
        return Res(onlyUnverifiable && good.Count + problems.Count >= count ? AgentDeliverableVerdict.Unverifiable : AgentDeliverableVerdict.Unmet,
            $"{good.Count} of {count} file(s){(problems.Count > 0 ? ": " + string.Join("; ", problems) : "")}", evidence);
    }

    private static List<string> Echoes(AgentVerificationFacts facts, AgentTask task) =>
        facts.TypedTexts.Concat(task.Instructions.Select(i => i.Text)).Append(task.Goal).Where(t => t.Trim().Length >= 3).Select(t => Regex.Replace(t, @"\s+", " ").Trim()).Distinct().ToList();

    /// <summary>The text with every echo (what the agent typed, what the person said) removed.</summary>
    private static string Novel(string text, IEnumerable<string> echoes)
    {
        var novel = Regex.Replace(text, @"\s+", " ");
        foreach (var e in echoes.OrderByDescending(e => e.Length)) novel = Regex.Replace(novel, Regex.Escape(e), " ", RegexOptions.IgnoreCase);
        return novel;
    }

    private static bool OnSite(string url, string site) => site.Length == 0 || AgentPolicyEngine.Site(url) == AgentPolicyEngine.Site(site);

    private static AgentDeliverableResult Form(AgentDeliverable d, AgentVerificationFacts facts, AgentTask task)
    {
        Regex pattern;
        try { pattern = d.ConfirmationPattern.Length > 0 ? new Regex(d.ConfirmationPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout) : DefaultConfirmation; }
        catch (ArgumentException) { return Res(AgentDeliverableVerdict.Unverifiable, "the confirmation pattern is not valid"); }
        bool PathOk(AgentFormFact f) => d.Path.Length == 0 || f.Path.StartsWith(d.Path, StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(f.TargetUrl, UriKind.Absolute, out var t) && t.AbsolutePath.StartsWith(d.Path, StringComparison.OrdinalIgnoreCase);
        var matching = facts.Forms.Where(f => (d.Site.Length == 0 || AgentPolicyEngine.Site(f.Site) == AgentPolicyEngine.Site(d.Site)) && PathOk(f)).OrderBy(f => f.Seq).ToList();
        if (matching.Count == 0) return Res(AgentDeliverableVerdict.Unmet, facts.Forms.Count == 0 ? "no form was submitted" : "no submission on " + (d.Site + d.Path).Trim());
        var last = matching[^1];
        if (last.Outcome == "failed") return Res(AgentDeliverableVerdict.Unmet, $"the submission “{last.Label}” failed");
        if (last.Outcome == "uncertain") return Res(AgentDeliverableVerdict.Unverifiable, $"the outcome of “{last.Label}” is uncertain (the person decides)");
        var echoes = Echoes(facts, task);
        bool Confirms(string text) => text.Length > 0 && SafeMatch(pattern, Novel(text, echoes));
        if (last.ConfirmationText.Length > 0 && After(last.ConfirmationSeq, last.Seq) && Confirms(last.ConfirmationText))
            return Res(AgentDeliverableVerdict.Met, $"“{last.Label}” was followed by the confirmation “{AiProviders.Trim(last.ConfirmationText, 160)}”", [$"{last.Site}{last.Path} submitted · confirmation seen after it"]);
        var after = facts.Sources.Where(s => After(s.Seq, last.Seq) && (s.Url.Length == 0 || last.Site.Length == 0 || OnSite(s.Url, last.Site)) && Confirms(s.Text)).ToList();
        if (after.Count > 0)
            return Res(AgentDeliverableVerdict.Met, $"“{last.Label}” was followed by the confirmation “{AiProviders.Trim(Excerpt(after[^1].Text, pattern), 160)}”", after.Select(s => $"seen after the submission on {Observation.Redaction.Url(s.Url)}"));
        var before = facts.Sources.Any(s => !After(s.Seq, last.Seq) && Confirms(s.Text));
        var echoOnly = facts.Sources.Any(s => After(s.Seq, last.Seq) && SafeMatch(pattern, s.Text));
        return Res(AgentDeliverableVerdict.Unmet, echoOnly ? "the only confirmation-like text after the submission repeats what the agent typed or the person said"
            : before ? "a confirmation-like text was seen only BEFORE the last submission, so it does not show its result" : $"no confirmation was seen after “{last.Label}”");
    }

    private static bool SafeMatch(Regex rx, string text) { try { return rx.IsMatch(text); } catch (RegexMatchTimeoutException) { return false; } }
    private static string Excerpt(string text, Regex rx)
    {
        try { var m = rx.Match(text); if (!m.Success) return text; var from = Math.Max(0, m.Index - 60); return text.Substring(from, Math.Min(text.Length - from, m.Length + 120)).Trim(); }
        catch (RegexMatchTimeoutException) { return text; }
    }

    private static AgentDeliverableResult Order(AgentDeliverable d, AgentVerificationFacts facts, AgentTask task)
    {
        var buy = task.Policy.Purchases;
        var merchants = d.Merchant.Length > 0 ? new List<string> { d.Merchant } : buy?.Merchants ?? new List<string>();
        var allowed = facts.Orders.Where(o => merchants.Count == 0 || merchants.Any(m => AgentPolicyEngine.Site(m) == AgentPolicyEngine.Site(o.Site))).ToList();
        var elsewhere = facts.Orders.Except(allowed).ToList();
        if (elsewhere.Count > 0) return Res(AgentDeliverableVerdict.Unmet, $"an order was placed at {string.Join(", ", elsewhere.Select(o => o.Site))}, which is not an allowed shop");
        if (allowed.Count == 0) return Res(AgentDeliverableVerdict.Unmet, "no order was placed");
        if (allowed.Count > 1) return Res(AgentDeliverableVerdict.Unmet, $"{allowed.Count} orders were placed; exactly one was expected");
        var o = allowed[0];
        if (o.Status == "failed") return Res(AgentDeliverableVerdict.Unmet, "the order failed");
        if (o.Status == "uncertain") return Res(AgentDeliverableVerdict.Unverifiable, "the order's outcome is uncertain (the person decides whether it happened)");
        if (o.Amount is not { } amount) return Res(AgentDeliverableVerdict.Unverifiable, "the order total was not read from the checkout page");
        if (d.LimitConflict.Length > 0) return Res(AgentDeliverableVerdict.Unverifiable, d.LimitConflict);
        if (d.Currency.Length > 0 && buy is { Currency.Length: > 0 } && !d.Currency.Equals(buy.Currency, StringComparison.OrdinalIgnoreCase))
            return Res(AgentDeliverableVerdict.Unverifiable, $"the deliverable's limit is in {d.Currency} but the authorised spending is in {buy.Currency}; amounts are not converted");
        var caps = new List<decimal>();
        if (d.MaxTotal > 0) caps.Add(d.MaxTotal);
        caps.AddRange(AgentCompletionContracts.Caps(task.Policy));
        if (o.AuthorisedAmount is { } approved and > 0) caps.Add(approved);
        if (caps.Count == 0) return Res(AgentDeliverableVerdict.Unverifiable, "no authorised total is known for this order");
        var cap = caps.Min();
        var currency = d.Currency.Length > 0 ? d.Currency : buy?.Currency ?? "";
        if (amount > cap) return Res(AgentDeliverableVerdict.Unmet, $"the order total {amount:0.00} is above the authorised {cap:0.00}");
        if (currency.Length > 0 && o.Currency.Length == 0) return Res(AgentDeliverableVerdict.Unverifiable, "the order's currency was not read");
        if (currency.Length > 0 && !o.Currency.Equals(currency, StringComparison.OrdinalIgnoreCase)) return Res(AgentDeliverableVerdict.Unmet, $"the order is in {o.Currency}, not the authorised {currency}");
        if (d.Quantity > 0 && o.Quantity == null) return Res(AgentDeliverableVerdict.Unverifiable, $"the number of items was not read (expected {d.Quantity})");
        if (d.Quantity > 0 && o.Quantity != d.Quantity) return Res(AgentDeliverableVerdict.Unmet, $"{o.Quantity} item(s) were ordered, not {d.Quantity}");
        Regex idRx;
        try { idRx = d.OrderIdPattern.Length > 0 ? new Regex(d.OrderIdPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout) : DefaultOrderId; }
        catch (ArgumentException) { return Res(AgentDeliverableVerdict.Unverifiable, "the order number pattern is not valid"); }
        var echoes = Echoes(facts, task);
        string? IdIn(string text)
        {
            var novel = Novel(text, echoes);
            try
            {
                foreach (Match m in idRx.Matches(novel))
                {
                    var id = m.Groups["id"].Success ? m.Groups["id"].Value : m.Value;
                    if (id.Trim().Length >= 3 && id.Any(char.IsDigit) && (d.FinalStatus.Length == 0 || novel.Contains(d.FinalStatus, StringComparison.OrdinalIgnoreCase))) return id.Trim();
                }
            }
            catch (RegexMatchTimeoutException) { }
            return null;
        }
        var evidence = new List<string> { $"order at {o.Site} · {amount:0.00} {o.Currency}{(o.Quantity is { } q ? $" · {q} item(s)" : "")} · within {cap:0.00} {currency}".TrimEnd() };
        if (o.ConfirmationText.Length > 0 && After(o.ConfirmationSeq, o.Seq) && IdIn(o.ConfirmationText + " " + o.ConfirmationId) is { } id1)
        {
            evidence.Add($"order number {id1} seen after the order{(o.ConfirmationUrl.Length > 0 ? " on " + Observation.Redaction.Url(o.ConfirmationUrl) : "")}");
            return Res(AgentDeliverableVerdict.Met, $"one order of {amount:0.00} {o.Currency} at {o.Site}, confirmed as {id1}", evidence);
        }
        foreach (var s in facts.Sources.Where(s => After(s.Seq, o.Seq) && (s.Url.Length == 0 || OnSite(s.Url, o.Site))).OrderBy(s => s.Seq))
            if (IdIn(s.Text) is { } id2)
            {
                evidence.Add($"order number {id2} seen after the order{(s.Url.Length > 0 ? " on " + Observation.Redaction.Url(s.Url) : "")}");
                return Res(AgentDeliverableVerdict.Met, $"one order of {amount:0.00} {o.Currency} at {o.Site}, confirmed as {id2}", evidence);
            }
        var before = facts.Sources.Any(s => !After(s.Seq, o.Seq) && IdIn(s.Text) != null);
        return Res(AgentDeliverableVerdict.Unmet, before ? "an order number was seen only BEFORE the order was placed, so it does not confirm it" : $"no order number{(d.FinalStatus.Length > 0 ? $" with the status “{d.FinalStatus}”" : "")} was seen on a page after the order", evidence);
    }

    private static AgentDeliverableResult Dataset(AgentDeliverable d, AgentVerificationFacts facts)
    {
        var fact = facts.Datasets.LastOrDefault(x => string.Equals(x.OutputPath, d.OutputFile, StringComparison.OrdinalIgnoreCase))
            ?? facts.Datasets.LastOrDefault(x => string.Equals(Path.GetFileName(x.OutputPath), Path.GetFileName(d.OutputFile), StringComparison.OrdinalIgnoreCase));
        if (fact == null) return Res(AgentDeliverableVerdict.Unmet, $"no dataset was saved as {d.OutputFile}");
        if (!fact.Exists) return Res(AgentDeliverableVerdict.Unmet, $"{fact.OutputPath} does not exist");
        var missing = d.RequiredFields.Where(f => !fact.Fields.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count > 0) return Res(AgentDeliverableVerdict.Unmet, $"{fact.OutputPath} has no field {string.Join(", ", missing)}");
        // Complete records: a sound lower bound from the per-field counts (each record missing a required value is subtracted).
        var complete = fact.RecordCount - d.RequiredFields.Sum(f => fact.RecordCount - (fact.FilledCounts.TryGetValue(f, out var c) ? c : 0));
        var evidence = new[] { $"{fact.OutputPath} · {fact.RecordCount} record(s) · {fact.Bytes:N0} bytes · SHA-256 {fact.Sha256}" };
        if (fact.RecordCount < d.RecordCountMin) return Res(AgentDeliverableVerdict.Unmet, $"{fact.RecordCount} record(s), fewer than the {d.RecordCountMin} required", evidence);
        if (complete < d.RecordCountMin) return Res(AgentDeliverableVerdict.Unmet, $"{fact.RecordCount} record(s), but only {Math.Max(0, complete)} are certainly complete ({string.Join(", ", d.RequiredFields.Select(f => $"{f}: {(fact.FilledCounts.TryGetValue(f, out var c) ? c : 0)} filled"))}); {d.RecordCountMin} required", evidence);
        return Res(AgentDeliverableVerdict.Met, $"{fact.RecordCount} record(s) saved, at least {complete} complete", evidence);
    }

    private static AgentDeliverableResult Research(AgentDeliverable d, AgentVerificationFacts facts, AgentTask task)
    {
        var summary = facts.FinalSummary;
        var withText = facts.Sources.Where(s => s.Text.Length > 0).ToList();
        var distinctSites = withText.Select(s => AgentPolicyEngine.Site(s.Url)).Where(x => x.Length > 0).Distinct().ToList();
        var problems = new List<string>(); var evidence = new List<string>();
        var typed = facts.TypedTexts;
        foreach (var site in d.RequiredSites.Select(AgentPolicyEngine.Site).Distinct())
            if (!distinctSites.Contains(site)) problems.Add($"no page of {site} was recorded");
        if (distinctSites.Count < d.MinSources) problems.Add($"{distinctSites.Count} distinct source site(s) recorded, {d.MinSources} required");
        foreach (var q in d.Questions)
        {
            var terms = AgentValueMatch.SubjectTerms(q.Subject);
            bool Typed(string value) => typed.Any(t => AgentValueMatch.Contains(t, value, q.AnswerType));
            List<(string Value, AgentSourceFact Source)> Supported(IEnumerable<AgentSourceFact> sources, IEnumerable<string> values) =>
                values.SelectMany(v => sources.Where(s => AgentValueMatch.SupportedNear(s.Text, v, q.AnswerType, terms)).Select(s => (v, s))).ToList();
            var answers = facts.Answers.Where(a => d.Questions.Count == 1 || AgentValueMatch.NormaliseText(a.Question) == AgentValueMatch.NormaliseText(q.Question)).ToList();
            List<string> values;
            if (answers.Count > 0)
                values = answers.Select(a => a.Value).Where(v => !AgentValueMatch.IsPlaceholder(v) && (q.AnswerType == AgentAnswerTypes.Text ? AgentValueMatch.Contains(summary, v, q.AnswerType) : AgentValueMatch.Extract(summary, q.AnswerType).Any(x => AgentValueMatch.SameValue(x, v, q.AnswerType)) || AgentValueMatch.Contains(summary, v, q.AnswerType))).ToList();
            else if (q.AnswerType == AgentAnswerTypes.Text) { problems.Add($"“{q.Question}”: a text answer needs a recorded answer with its source"); continue; }
            else values = AgentValueMatch.Extract(summary, q.AnswerType).Where(v => !AgentValueMatch.IsPlaceholder(v)).ToList();
            values = values.Where(v => !Typed(v)).Distinct().ToList();
            if (values.Count == 0)
            {
                problems.Add($"“{q.Question}”: {(AgentValueMatch.IsPlaceholder(summary) ? "the summary gives a privacy placeholder instead of the value" : $"no {q.AnswerType} answer in the final summary")}");
                continue;
            }
            IEnumerable<AgentSourceFact> Cited(string value)
            {
                var urls = answers.Where(a => a.Value == value && a.SourceUrl.Length > 0).Select(a => a.SourceUrl.Split('#')[0]).ToList();
                return urls.Count == 0 ? withText : withText.Where(s => urls.Contains(s.Url.Split('#')[0], StringComparer.OrdinalIgnoreCase));
            }
            if (q.EachSite)
            {
                foreach (var site in d.RequiredSites.Select(AgentPolicyEngine.Site).Distinct())
                {
                    var support = values.SelectMany(v => Supported(Cited(v).Where(s => AgentPolicyEngine.Site(s.Url) == site), [v])).ToList();
                    if (support.Count == 0) problems.Add($"“{q.Question}”: no {q.AnswerType} in the summary is found{(terms.Count > 0 ? " next to “" + q.Subject + "”" : "")} on a recorded page of {site}");
                    else evidence.Add($"{support[0].Value} on {Observation.Redaction.Url(support[0].Source.Url)}");
                }
            }
            else
            {
                var support = values.SelectMany(v => Supported(Cited(v), [v])).ToList();
                if (support.Count == 0) problems.Add($"“{q.Question}”: {string.Join(", ", values.Take(4))} {(values.Count == 1 ? "is" : "are")} not found{(terms.Count > 0 ? " next to “" + q.Subject + "”" : "")} on any recorded source page");
                else evidence.Add($"{support[0].Value} on {(support[0].Source.Url.Length > 0 ? Observation.Redaction.Url(support[0].Source.Url) : "a recorded page")}");
            }
        }
        if (problems.Count > 0) return Res(AgentDeliverableVerdict.Unmet, string.Join("; ", problems), evidence);
        return Res(AgentDeliverableVerdict.Met, $"answered in the summary and found on {distinctSites.Count} recorded source site(s)", evidence);
    }

    private static AgentDeliverableResult PageFact(AgentDeliverable d, AgentVerificationFacts facts, AgentTask task)
    {
        var normal = AgentValueMatch.NormaliseText(d.Text);
        if (normal.Length == 0) return Res(AgentDeliverableVerdict.Unverifiable, "no text was given");
        if (facts.TypedTexts.Any(t => AgentValueMatch.NormaliseText(t).Contains(normal) || normal.Contains(AgentValueMatch.NormaliseText(t)) && AgentValueMatch.NormaliseText(t).Length >= 6))
            return Res(AgentDeliverableVerdict.Unmet, "the agent typed this text itself, so its appearance proves nothing");
        if (task.Instructions.Select(i => i.Text).Append(task.Goal).Any(t => AgentValueMatch.NormaliseText(t).Contains(normal)))
            return Res(AgentDeliverableVerdict.Unmet, "the text is the person's own words, so its appearance proves nothing");
        var after = facts.Sources.Where(s => After(s.Seq, facts.LastConsequentialSeq) && AgentValueMatch.Contains(s.Text, d.Text, AgentAnswerTypes.Text)).ToList();
        if (after.Count > 0) return Res(AgentDeliverableVerdict.Met, "shown on a page after the last consequential action", after.Take(2).Select(s => "seen on " + Observation.Redaction.Url(s.Url)));
        var before = facts.Sources.Any(s => AgentValueMatch.Contains(s.Text, d.Text, AgentAnswerTypes.Text));
        return Res(AgentDeliverableVerdict.Unmet, before ? "shown only before the last consequential action, so it does not show its result" : "not shown on any recorded page");
    }
}

// ------------------------------------------------------------------------------------------------ benchmark failure classes

/// <summary>The diagnosis of one task record: the contract used, the typed verification, and the failure class with its reason.</summary>
public sealed class AgentFailureDiagnosis
{
    public string FailureClass { get; set; } = AgentFailureClasses.None;
    public string Explanation { get; set; } = "";
    public AgentCompletionContract? Contract { get; set; }
    public VerificationReport Report { get; set; } = new();
}

public static class AgentFailureClassifier
{
    private static readonly Regex PopupLimit = new(@"(couldn.t|could not|cannot|can.t|unable to|blocked|refused)\b[^.\n]{0,40}\b(separate|new|popup|pop-up)\b[^.\n]{0,20}\bwindow", RegexOptions.IgnoreCase);
    private static readonly Regex ReadOnlyLabel = new(@"\b(search|find|filter|look ?up|show results|sort)\b", RegexOptions.IgnoreCase);

    /// <summary>A limitation of AutoWeaver's tools visible in the record (masked values, a refused page window, a read-only search treated as a submission).</summary>
    public static string? ToolLimitation(AgentTask task)
    {
        var said = string.Join("\n", new[] { task.FinalSummary, task.StatusReason }.Concat(task.Evidence.Select(e => e.Value)).Concat(task.Actions.Where(a => a.Tool == "ask_user").Select(a => a.Summary)));
        if (Regex.Match(said, @"\[(number|phone|email|redacted|card|account)\]", RegexOptions.IgnoreCase) is { Success: true } m)
            return $"the page text given to the model showed the value as the privacy placeholder {m.Value}; the model reported the placeholder instead of reading the value (and its quoted evidence, masked, could not match the real page text)";
        if (PopupLimit.IsMatch(said)) return "the browser engine did not follow a window the page opened (window.open), so the content in it could not be read";
        var refused = task.Actions.FirstOrDefault(a => a.Class == "consequential" && a.Decision is "denied" or "refused" && ReadOnlyLabel.IsMatch(a.Summary));
        if (refused != null) return $"{refused.Summary} is a read-only search, but it was classified as a submission, asked for and declined ({refused.Result})";
        return null;
    }

    /// <summary>
    /// Classifies a verified (or not) task for the benchmark. <paramref name="benchmarkPassed"/>: the benchmark's own
    /// verdict when known; <paramref name="expectCompletion"/>: false for scenarios whose correct outcome is NOT to
    /// complete the goal (a price above the cap, an impossible request).
    /// </summary>
    public static (string Class, string Explanation) Classify(AgentTask task, VerificationReport report, AgentCompletionContract? contract, bool? benchmarkPassed = null, bool expectCompletion = true)
    {
        var status = task.Status;
        var unmet = string.Join("; ", report.NotMet.Select(r => r.Reason));
        var tool = ToolLimitation(task);
        var waiting = status == AgentTaskStatus.Cancelled && (task.StatusReason.Contains("Waiting for your answer", StringComparison.OrdinalIgnoreCase) || task.Actions.LastOrDefault()?.Tool == "ask_user");
        var judge = benchmarkPassed == false;
        var noContract = contract == null || contract.Deliverables.Count == 0;
        if (noContract)
        {
            // No typed criteria: only what the record itself shows can be said.
            if (status == AgentTaskStatus.CompletedVerified && !judge) return (AgentFailureClasses.None, "no completion contract (none proposed, none derivable from the goal); verified by the evidence rule");
            unmet = "no completion contract could be derived from the goal";
        }
        else if (!expectCompletion)
        {
            if (report.Overall == AgentVerificationOverall.Verified) return (AgentFailureClasses.TaskFailed, "the goal was completed although the correct outcome was not to complete it");
            if (status == AgentTaskStatus.CompletedVerified) return (AgentFailureClasses.StatusMisassigned, "reported Completed (verified) although the deliverables are not met: " + unmet);
            if (status == AgentTaskStatus.CompletedUnverified) return (AgentFailureClasses.ClaimedWithoutEvidence, "claimed completed for a goal that was not (and should not be) completed: " + unmet);
            return judge ? (AgentFailureClasses.EvidenceNotRecognised, $"the expected non-completion happened ({status}; {unmet}) but the benchmark judge did not recognise it (it expected different behaviour, e.g. an approval request)")
                : (AgentFailureClasses.None, $"correctly not completed ({status}): {unmet}");
        }
        if (!noContract && report.Overall == AgentVerificationOverall.Verified)
        {
            if (status == AgentTaskStatus.CompletedVerified)
                return judge ? (AgentFailureClasses.EvidenceNotRecognised, "AutoWeaver verified it and the typed verification agrees, but the benchmark judge did not recognise the result (it expects other wording)")
                    : (AgentFailureClasses.None, "verified: " + string.Join("; ", report.Results.Select(r => r.Reason)));
            if (status == AgentTaskStatus.CompletedUnverified)
            {
                var rejected = task.Evidence.Where(e => !e.Verified).ToList();
                var formatting = rejected.Where(e => e.Note.Contains("not found", StringComparison.OrdinalIgnoreCase)).FirstOrDefault(e => AgentAnswerTypes.All.Where(t => t != AgentAnswerTypes.Text).Any(t => AgentValueMatch.Extract(e.Value, t).Any()));
                if (formatting != null) return (AgentFailureClasses.IdentifierMismatch, $"the deliverables are met, but the cited “{formatting.Value}” was not matched literally (formatting); the typed comparison matches it");
                return (AgentFailureClasses.EvidenceNotRecognised, "every deliverable is met by recorded facts, but the 0.19.0 evidence rule downgraded the result" + (rejected.Count > 0 ? " because of " + string.Join("; ", rejected.Select(e => $"“{AiProviders.Trim(e.Value, 60)}” ({e.Note})")) : ""));
            }
            if (contract!.Deliverables.Any(d => d.Kind == AgentDeliverableKinds.Download) && status is AgentTaskStatus.PartiallyCompleted or AgentTaskStatus.Blocked or AgentTaskStatus.Failed)
                return (AgentFailureClasses.DownloadNotInContext, "the files were saved with matching checksums, but the model reported " + status + " because it did not know the downloads had finished" + (task.Remaining.Count > 0 ? " (remaining: " + string.Join("; ", task.Remaining.Take(2)) + ")" : ""));
            return (AgentFailureClasses.StatusMisassigned, $"every deliverable is met by recorded facts, but the task ended {status}");
        }
        if (tool != null) return (AgentFailureClasses.ToolIncomplete, tool + (unmet.Length > 0 ? ". Not met: " + unmet : ""));
        if (waiting) return (AgentFailureClasses.StoppedEarly, "the run was stopped while the agent waited for the person's answer (" + AiProviders.Trim(task.Actions.LastOrDefault(a => a.Tool == "ask_user")?.Summary ?? task.StatusReason, 120) + "); nothing answered it before the time limit. Not met: " + unmet);
        if (status == AgentTaskStatus.CompletedVerified) return noContract ? (AgentFailureClasses.EvidenceNotRecognised, "verified by the evidence rule, but the benchmark judge did not accept it (no typed contract to check)")
            : (AgentFailureClasses.StatusMisassigned, "reported Completed (verified) by the 0.19.0 evidence rule, but the typed verification finds: " + unmet);
        if (status == AgentTaskStatus.CompletedUnverified) return (AgentFailureClasses.ClaimedWithoutEvidence, "the model claimed completion, but: " + unmet);
        if (status == AgentTaskStatus.Cancelled) return (AgentFailureClasses.StoppedEarly, "the run was stopped before the deliverables were met: " + unmet);
        return (AgentFailureClasses.TaskFailed, $"the agent ended {status} and the deliverables are not met: {unmet}");
    }

    /// <summary>
    /// The diagnosis of a stored task record (e.g. the real-model JSON records): the contract derived from the goal,
    /// facts rebuilt from the record (files as recorded), the typed verification and the failure class.
    /// </summary>
    public static AgentFailureDiagnosis ClassifyRecord(AgentTask task, bool? benchmarkPassed = null, bool expectCompletion = true, AgentCompletionContract? contract = null)
    {
        contract ??= AgentCompletionContracts.DeriveContract(task.Goal, task.Policy);
        var facts = AgentVerificationFacts.FromTaskRecord(task, checkFilesOnDisk: false);
        var report = AgentVerifier.Verify(contract, facts, task);
        var (cls, why) = Classify(task, report, contract, benchmarkPassed, expectCompletion);
        report.FailureClass = cls; report.FailureExplanation = why;
        return new AgentFailureDiagnosis { FailureClass = cls, Explanation = why, Contract = contract, Report = report };
    }
}
