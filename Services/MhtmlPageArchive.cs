using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
namespace AutoWeaver.Services;

internal static class MhtmlPageArchive
{
    internal static async Task SaveAsync(CoreWebView2 browser, string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Browser snapshot only: no page scripts, clicks, navigation or form submission.
        var response = await browser.GuardedDevToolsAsync("Page.captureSnapshot", "{\"format\":\"mhtml\"}").WaitAsync(ct);
        using var json = JsonDocument.Parse(response);
        var archive = json.RootElement.GetProperty("data").GetString();
        if (string.IsNullOrWhiteSpace(archive) || !archive.Contains("multipart/related", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The browser did not return a valid MHTML archive.");
        var fullPath = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, ".autoweaver-page-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, archive, new UTF8Encoding(false), ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
