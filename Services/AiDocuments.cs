using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AutoWeaver.Services;

/// <summary>
/// Reads a document for an AI Agent step: text, CSV, JSON, Markdown, XML and HTML (tags removed), Word (.docx) and
/// Excel (.xlsx) without any extra component, PDF with basic text extraction (text drawn by the PDF's own text
/// operators; scanned PDFs have none), and images (sent to a vision model). Nothing is executed or opened externally.
/// </summary>
public static class AiDocuments
{
    public sealed record Document(string Kind, string Text, AiImage? Image);
    private const long MaximumBytes = 25 * 1024 * 1024;

    public static async Task<Document> ReadAsync(string path, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new InvalidOperationException("The document was not found: " + Path.GetFileName(path));
        if (file.Length > MaximumBytes) throw new InvalidOperationException("The document is larger than 25 MB.");
        var bytes = await File.ReadAllBytesAsync(path, ct);
        switch (file.Extension.ToLowerInvariant())
        {
            case ".txt" or ".csv" or ".tsv" or ".json" or ".md" or ".xml" or ".log": return new("text", Encoding.UTF8.GetString(bytes), null);
            case ".html" or ".htm":
                var html = Regex.Replace(Encoding.UTF8.GetString(bytes), @"<(script|style)[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
                return new("html", System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ")).Trim(), null);
            case ".docx": return new("word", Word(bytes), null);
            case ".xlsx": return new("excel", Excel(bytes), null);
            case ".pdf":
                var text = Pdf(bytes);
                return new("pdf", text.Length > 0 ? text : "(No text could be extracted: the PDF may contain only scanned images.)", null);
            case ".png": return new("image", "(An image: see the attached picture.)", new AiImage(bytes, "image/png"));
            case ".jpg" or ".jpeg": return new("image", "(An image: see the attached picture.)", new AiImage(bytes, "image/jpeg"));
            default: throw new InvalidOperationException($"'{file.Extension}' documents are not supported (text, CSV, JSON, HTML, Word, Excel, PDF and images are).");
        }
    }

    private static string Word(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidOperationException("This Word file has no document body.");
        using var stream = entry.Open();
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var doc = XDocument.Load(stream);
        return string.Join("\n", doc.Descendants(w + "p").Select(p => string.Concat(p.Descendants(w + "t").Select(t => t.Value))).Where(t => t.Length > 0));
    }

    private static string Excel(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        XNamespace x = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var shared = zip.GetEntry("xl/sharedStrings.xml") is { } s ? XDocument.Load(s.Open()).Descendants(x + "si").Select(si => string.Concat(si.Descendants(x + "t").Select(t => t.Value))).ToList() : [];
        var output = new StringBuilder();
        foreach (var sheet in zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal)).OrderBy(e => e.FullName).Take(10))
        {
            output.AppendLine($"[{Path.GetFileNameWithoutExtension(sheet.FullName)}]");
            foreach (var row in XDocument.Load(sheet.Open()).Descendants(x + "row").Take(2000))
                output.AppendLine(string.Join("\t", row.Elements(x + "c").Select(c =>
                {
                    var v = c.Element(x + "v")?.Value ?? c.Descendants(x + "t").FirstOrDefault()?.Value ?? "";
                    return (string?)c.Attribute("t") == "s" && int.TryParse(v, out var i) && i < shared.Count ? shared[i] : v;
                })));
        }
        return output.ToString();
    }

    /// <summary>Basic PDF text: the strings of the Tj/TJ operators in each (Flate-compressed or plain) content stream.</summary>
    internal static string Pdf(byte[] bytes)
    {
        var raw = Encoding.Latin1.GetString(bytes);
        var text = new StringBuilder();
        foreach (Match stream in Regex.Matches(raw, @"<<(?<dict>[^>]*(?:>(?!>)[^>]*)*)>>\s*stream\r?\n", RegexOptions.Singleline))
        {
            var start = stream.Index + stream.Length;
            var end = raw.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end < 0) continue;
            var data = bytes.AsSpan(start, end - start).ToArray();
            string content;
            if (stream.Groups["dict"].Value.Contains("/FlateDecode"))
            {
                try { using var z = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress); using var o = new MemoryStream(); z.CopyTo(o); content = Encoding.Latin1.GetString(o.ToArray()); }
                catch (InvalidDataException) { continue; }
            }
            else if (stream.Groups["dict"].Value.Contains("/Filter")) continue;
            else content = Encoding.Latin1.GetString(data);
            foreach (Match block in Regex.Matches(content, @"BT(.*?)ET", RegexOptions.Singleline))
            {
                foreach (Match op in Regex.Matches(block.Groups[1].Value, @"\((?<s>(?:\\.|[^\\)])*)\)\s*Tj|\[(?<a>[^\]]*)\]\s*TJ|(?<nl>T\*|Td|TD)"))
                {
                    if (op.Groups["nl"].Success) { text.Append(' '); continue; }
                    if (op.Groups["s"].Success) text.Append(Unescape(op.Groups["s"].Value));
                    else foreach (Match part in Regex.Matches(op.Groups["a"].Value, @"\((?<s>(?:\\.|[^\\)])*)\)")) text.Append(Unescape(part.Groups["s"].Value));
                }
                text.Append('\n');
            }
        }
        return Regex.Replace(text.ToString(), @"[ \t]+", " ").Trim();
        static string Unescape(string s) => Regex.Replace(s, @"\\([nrtbf()\\]|[0-7]{1,3})", m => m.Groups[1].Value switch
        {
            "n" => "\n", "r" => "", "t" => "\t", "b" or "f" => "", "(" => "(", ")" => ")", "\\" => "\\",
            var o => ((char)Convert.ToInt32(o, 8)).ToString(),
        });
    }
}
