using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AutoWeaver.Services;

/// <summary>
/// Screenshot-based Change Detection. A capture (the whole page or one element: the "region") is stored once per
/// distinct image under the step's folder; an observation names it by its hash. Two captures are compared pixel by
/// pixel: a pixel counts as changed when any colour channel differs by more than the tolerance, and a change is reported
/// when the changed share of the image reaches the sensitivity. Regions to ignore (adverts, clocks, carousels) are
/// painted over in one solid colour before every capture, and animations are frozen, so they never count.
/// </summary>
public static class VisualChange
{
    public const string MaskColor = "#FF00FF";

    public static string FolderFor(string workflowId, string stepId) =>
        Path.Combine(AppPaths.DataRoot, "ChangeDetection", Guid.Parse(workflowId).ToString("N"), Guid.Parse(stepId).ToString("N") + "-visual");

    /// <summary>Stores a PNG capture (once per distinct image) and returns its hash and size.</summary>
    public static (string Hash, int Width, int Height) Store(string workflowId, string stepId, byte[] png)
    {
        var (width, height, _) = Decode(png);
        var hash = Convert.ToHexString(SHA256.HashData(png))[..32];
        var folder = FolderFor(workflowId, stepId);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, hash + ".png");
        if (!File.Exists(file)) { var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp"; File.WriteAllBytes(temp, png); File.Move(temp, file, true); }
        return (hash, width, height);
    }

    public static string Describe(string hash, int width, int height) => $"Screenshot {width}×{height} · {hash}";
    /// <summary>"1280×720" from a stored observation's description (null when it is not a screenshot).</summary>
    public static string? SizeOf(string value) => System.Text.RegularExpressions.Regex.Match(value ?? "", @"Screenshot (\d+×\d+)") is { Success: true } m ? m.Groups[1].Value : null;
    public static string? HashOf(string value) => System.Text.RegularExpressions.Regex.Match(value ?? "", "[0-9A-F]{32}$") is { Success: true } m ? m.Value : null;
    public static string PathFor(string workflowId, string stepId, string hash) => Path.Combine(FolderFor(workflowId, stepId), hash + ".png");

    /// <summary>Compares two stored captures. Returns the changed share in percent, and a difference image (changes in red).</summary>
    public static (double Percent, byte[] DiffPng) Compare(byte[] before, byte[] after, int tolerance)
    {
        var (w1, h1, p1) = Decode(before);
        var (w2, h2, p2) = Decode(after);
        int width = Math.Max(w1, w2), height = Math.Max(h1, h2);
        var diff = new byte[width * height * 4];
        long changed = 0;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                var inBoth = x < w1 && y < h1 && x < w2 && y < h2;
                var different = !inBoth;   // area that exists in only one capture (the size changed) counts as changed
                if (inBoth)
                {
                    int a = (y * w1 + x) * 4, b = (y * w2 + x) * 4;
                    different = Math.Abs(p1[a] - p2[b]) > tolerance || Math.Abs(p1[a + 1] - p2[b + 1]) > tolerance || Math.Abs(p1[a + 2] - p2[b + 2]) > tolerance;
                }
                if (different) { changed++; diff[o] = 0; diff[o + 1] = 0; diff[o + 2] = 230; diff[o + 3] = 255; }
                else
                {
                    // The unchanged picture, faded to grey, so the red changes stand out.
                    var b = x < w2 && y < h2 ? (y * w2 + x) * 4 : 0;
                    var grey = (byte)(x < w2 && y < h2 ? 150 + (p2[b] * 0.11 + p2[b + 1] * 0.59 + p2[b + 2] * 0.3) * 0.4 : 255);
                    diff[o] = diff[o + 1] = diff[o + 2] = grey; diff[o + 3] = 255;
                }
            }
        var percent = width * height == 0 ? 0 : changed * 100.0 / (width * (double)height);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, diff, width * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream(); encoder.Save(stream);
        return (percent, stream.ToArray());
    }

    private static (int Width, int Height, byte[] Pixels) Decode(byte[] png)
    {
        using var stream = new MemoryStream(png);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        if (frame.PixelWidth > 8000 || frame.PixelHeight > 20000) throw new InvalidDataException("The screenshot is too large to compare (over 8,000 × 20,000 pixels). Watch a smaller region.");
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return (converted.PixelWidth, converted.PixelHeight, pixels);
    }

    /// <summary>Removes stored captures no longer named by the step's record (baseline, last, history, versions).</summary>
    public static void Prune(string workflowId, string stepId, IEnumerable<string> referencedValues)
    {
        var folder = FolderFor(workflowId, stepId);
        if (!Directory.Exists(folder)) return;
        var keep = referencedValues.Select(HashOf).Where(h => h != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.GetFiles(folder, "*.png"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var hash = name.StartsWith("diff-", StringComparison.Ordinal) ? name.Split('-').LastOrDefault() : name;
            if (hash != null && !keep.Contains(hash)) try { File.Delete(file); } catch (IOException) { }
        }
    }

    /// <summary>The page script that paints excluded regions and freezes animations (returns how many regions were masked).</summary>
    public const string PrepareScript = """
        (exclude => { const style = document.createElement('style'); style.id = '__aw_visual_style';
          style.textContent = '*,*::before,*::after{animation:none!important;transition:none!important;caret-color:transparent!important}';
          document.documentElement.append(style); let n = 0;
          for (const sel of exclude) { let list = []; try { list = document.querySelectorAll(sel); } catch (_) { continue; }
            for (const e of list) { const r = e.getBoundingClientRect(); if (!r.width || !r.height) continue;
              const m = document.createElement('div'); m.className = '__aw_visual_mask';
              Object.assign(m.style, { position: 'absolute', left: (r.left + scrollX) + 'px', top: (r.top + scrollY) + 'px', width: r.width + 'px', height: r.height + 'px', background: '#FF00FF', zIndex: 2147483647, pointerEvents: 'none' });
              document.body.append(m); n++; } }
          return n; })
        """;
    public const string CleanupScript = "(() => { document.getElementById('__aw_visual_style')?.remove(); document.querySelectorAll('.__aw_visual_mask').forEach(e => e.remove()); return true; })()";
}
