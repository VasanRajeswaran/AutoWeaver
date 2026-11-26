using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed record DebugTarget(string Name, string Selector, string Tag, double X, double Y, double Width, double Height)
{
    public override string ToString() => Name + " · " + Tag;
}
public sealed class DebugFrame
{
    public string StepId { get; init; } = "";
    public string Caption { get; init; } = "";
    public string Stage { get; init; } = "";
    public string Url { get; init; } = "";
    public string ImagePath { get; init; } = "";
    public string PagePath { get; init; } = "";
    public double Width { get; init; }
    public double Height { get; init; }
    public double ScrollX { get; init; }
    public double ScrollY { get; init; }
    public List<DebugTarget> Targets { get; init; } = new();
    public override string ToString() => Caption;
}

/// <summary>Temporary visual pages: inert pixels and target metadata, never executable site code.</summary>
public sealed class DebugTraceSession : IDisposable
{
    public ObservableCollection<DebugFrame> Frames { get; } = new();
    public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "AutoWeaver-Debug", Guid.NewGuid().ToString("N"));
    private long _bytes;
    private bool _disposed;
    public bool LimitReached => Frames.Count >= 500 || _bytes > 250L * 1024 * 1024;
    internal bool LimitWarningIssued { get; set; }
    public async Task CaptureAsync(WebView2 browser, WorkflowStep step, string stage)
    {
        if (_disposed || LimitReached) return;
        var raw = await browser.CoreWebView2.ExecuteScriptAsync("""
            (() => {
              const targets=[];
              const visit=root=>{for(const e of root.querySelectorAll('*')) {
                if(e.shadowRoot) visit(e.shadowRoot);
                if(!e.matches('button,a[href],input,textarea,select,label,[role],[contenteditable=true]')) continue;
                const r=e.getBoundingClientRect();
                if(!r.width||!r.height||r.bottom<0||r.top>innerHeight||r.right<0||r.left>innerWidth||getComputedStyle(e).visibility==='hidden') continue;
                const selector=window.__autoweaver?.selectorFor(e); if(!selector) continue;
                const name=(e.getAttribute('aria-label')||e.getAttribute('placeholder')||e.getAttribute('name')||e.innerText||e.tagName).trim().slice(0,120);
                if(targets.length<1000) targets.push({name,selector,tag:e.tagName.toLowerCase(),x:r.x,y:r.y,width:r.width,height:r.height});
              }};
              visit(document);
              return {url:location.href,width:innerWidth,height:innerHeight,scrollX,scrollY,targets};
            })()
            """);
        using var json = JsonDocument.Parse(raw);
        var root = json.RootElement;
        using var memory = new MemoryStream();
        await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, memory);
        if (_disposed) return;
        Directory.CreateDirectory(DirectoryPath);
        var png = memory.ToArray();
        var stem = Path.Combine(DirectoryPath, Frames.Count.ToString("D4"));
        await File.WriteAllBytesAsync(stem + ".png", png);
        var caption = $"{Frames.Count + 1}. {stage} · {step.Label}";
        // A single-file visual page with no site scripts, forms, links, frames or network-capable assets.
        var html = "<!doctype html><meta charset=utf-8><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'; form-action 'none'; base-uri 'none'\"><title>" + WebUtility.HtmlEncode(caption)
            + "</title><style>body{margin:0;background:#181820}img{max-width:100%;display:block}</style><img alt=\"Offline debug capture\" src=\"data:image/png;base64," + Convert.ToBase64String(png) + "\">";
        await File.WriteAllTextAsync(stem + ".html", html);
        var frame = new DebugFrame { StepId = step.Id, Caption = caption, Stage = stage, Url = root.GetProperty("url").GetString() ?? "",
            ImagePath = stem + ".png", PagePath = stem + ".html", Width = root.GetProperty("width").GetDouble(), Height = root.GetProperty("height").GetDouble(),
            ScrollX = root.GetProperty("scrollX").GetDouble(), ScrollY = root.GetProperty("scrollY").GetDouble(),
            Targets = JsonSerializer.Deserialize<List<DebugTarget>>(root.GetProperty("targets").GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new() };
        await File.WriteAllTextAsync(stem + ".json", JsonSerializer.Serialize(frame));
        _bytes += png.Length + html.Length;
        Frames.Add(frame);
    }
    public void Dispose()
    {
        _disposed = true;
        // Only this session's explicitly created directory is removed.
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "AutoWeaver-Debug")) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(DirectoryPath);
        try { if (target.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target)) Directory.Delete(target, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
