using System.IO;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services.Mapping;

/// <summary>
/// The page side of the Information Mapping picker (Studio only). Installed on demand into the open page; it never
/// navigates or changes page data. While picking it outlines what is under the pointer and swallows clicks (the page
/// does not act on them). From one clicked item it infers the repeated items around it (the nearest ancestor whose
/// siblings share its structure), and builds CSS selectors: the items' selector, and each field's selector relative to
/// one item (":scope > …"). Picks are queued and read by the host with take().
/// </summary>
public static class MappingPicker
{
    public const string Script = """
(() => {
  if (window.__awMap) return 'ready';
  const picks = []; let mode = ''; let rowSelector = ''; let hover = null; const outlined = [];
  const esc = s => (window.CSS && CSS.escape) ? CSS.escape(s) : s.replace(/[^\w-]/g, '\\$&');
  const stable = el => [...el.classList].filter(c => c.length < 40 && !/\d{3,}/.test(c) && !/^(is-|has-)?(active|hover|focus|selected|open|visible|hidden)$/i.test(c) && !/^[a-z]+-[a-f0-9]{5,}$/i.test(c)).slice(0, 3);
  const sig = el => el.tagName + '.' + stable(el).sort().join('.');
  const part = el => el.tagName.toLowerCase() + stable(el).map(c => '.' + esc(c)).join('');
  const nth = (el, s) => {
    const p = el.parentElement; if (!p) return s;
    const same = [...p.children].filter(c => { try { return c.matches(s); } catch (_) { return false; } });
    return same.length > 1 ? s + ':nth-of-type(' + ([...p.children].filter(c => c.tagName === el.tagName).indexOf(el) + 1) + ')' : s;
  };
  const goodId = id => /^[A-Za-z][\w-]{0,40}$/.test(id) && !/\d{4,}/.test(id);
  const pathTo = el => {
    const segs = []; let n = el;
    while (n && n.nodeType === 1 && n !== document.documentElement) {
      if (n.id && goodId(n.id) && document.querySelectorAll('#' + esc(n.id)).length === 1) { segs.unshift('#' + esc(n.id)); break; }
      if (n === document.body) { segs.unshift('body'); break; }
      segs.unshift(nth(n, part(n))); n = n.parentElement;
    }
    return segs.join(' > ');
  };
  const relative = (row, el) => {
    if (row === el) return ':scope';
    const segs = []; let n = el;
    while (n && n !== row) { segs.unshift(nth(n, part(n))); n = n.parentElement; }
    return ':scope > ' + segs.join(' > ');
  };
  const repeated = el => {
    for (let a = el, depth = 0; a && a !== document.body && depth < 12; a = a.parentElement, depth++) {
      const p = a.parentElement; if (!p) break;
      const s = sig(a);
      if ([...p.children].filter(c => sig(c) === s).length < 2) continue;
      const selector = pathTo(p) + ' > ' + part(a);
      let rows; try { rows = [...document.querySelectorAll(selector)]; } catch (_) { continue; }
      if (rows.length >= 2 && rows.includes(a)) return { row: a, selector, count: rows.length };
    }
    return null;
  };
  const readOf = el => el.matches('a[href]') ? 'href' : el.matches('img[src]') ? 'src' : el.matches('input,select,textarea') ? 'value' : 'text';
  const valueOf = (el, read) => String(read === 'href' ? el.href : read === 'src' ? el.src : read === 'value' ? el.value : (el.innerText || el.textContent || '')).trim().slice(0, 200);
  const nameOf = el => {
    const raw = el.getAttribute('itemprop') || el.getAttribute('data-field') || el.getAttribute('aria-label') || stable(el)[0] || (el.matches('a') ? 'link' : el.matches('img') ? 'image' : el.tagName.toLowerCase());
    let name = String(raw).replace(/[^A-Za-z0-9_]+/g, '_').replace(/^_+|_+$/g, '').slice(0, 40);
    if (!/^[A-Za-z_]/.test(name)) name = 'field_' + name;
    return name || 'field';
  };
  const clearOutlines = () => { for (const [el, before] of outlined.splice(0)) el.style.outline = before; };
  const outline = (elements, colour) => { for (const el of elements.slice(0, 300)) { outlined.push([el, el.style.outline]); el.style.outline = '2px solid ' + colour; } };
  const showRows = () => { clearOutlines(); if (!rowSelector) return; try { outline([...document.querySelectorAll(rowSelector)], '#3b82f6'); } catch (_) {} };
  const handle = el => {
    if (mode === 'records') {
      const r = repeated(el);
      if (!r) { picks.push({ kind: 'error', message: 'No repeated items were found around that element. Click one item of a list, a card or a table row.' }); return; }
      rowSelector = r.selector; showRows();
      picks.push({ kind: 'rows', selector: r.selector, count: r.count, sample: (r.row.innerText || '').trim().slice(0, 200) });
    } else if (mode === 'field') {
      const read = readOf(el);
      if (!rowSelector) { picks.push({ kind: 'field', selector: pathTo(el), read, name: nameOf(el), sample: valueOf(el, read) }); return; }
      let rows = []; try { rows = [...document.querySelectorAll(rowSelector)]; } catch (_) {}
      const row = rows.find(r => r === el || r.contains(el));
      if (!row) { picks.push({ kind: 'error', message: 'Click inside one of the highlighted items.' }); return; }
      picks.push({ kind: 'field', selector: relative(row, el), read, name: nameOf(el), sample: valueOf(el, read) });
    } else if (mode === 'next') {
      const control = el.closest('a,button,[role=button],input[type=submit],input[type=button]') || el;
      picks.push({ kind: 'next', selector: pathTo(control), sample: (control.innerText || control.value || '').trim().slice(0, 60) });
    } else if (mode === 'table') {
      const table = el.closest('table');
      if (!table) { picks.push({ kind: 'error', message: 'Click inside a table.' }); return; }
      clearOutlines(); outline([table], '#3b82f6');
      picks.push({ kind: 'table', selector: pathTo(table), count: table.rows.length });
    }
  };
  const swallow = e => { if (!mode) return; e.preventDefault(); e.stopImmediatePropagation(); };
  for (const type of ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'dblclick', 'contextmenu', 'submit', 'auxclick'])
    window.addEventListener(type, swallow, true);
  window.addEventListener('click', e => {
    if (!mode) return; swallow(e);
    const el = e.target instanceof Element ? e.target : null;
    if (el) handle(el);
  }, true);
  window.addEventListener('mousemove', e => {
    if (!mode) return;
    const el = e.target instanceof Element ? e.target : null;
    if (hover && hover[0] !== el) { hover[0].style.boxShadow = hover[1]; hover = null; }
    if (el && !hover) { hover = [el, el.style.boxShadow]; el.style.boxShadow = 'inset 0 0 0 2px #f59e0b'; }
  }, true);
  window.__awMap = Object.freeze({
    start: (m, rows) => { mode = m; if (typeof rows === 'string') rowSelector = rows; showRows(); return 'picking ' + m; },
    stop: () => { mode = ''; if (hover) { hover[0].style.boxShadow = hover[1]; hover = null; } clearOutlines(); return 'stopped'; },
    take: () => JSON.stringify(picks.splice(0)),
  });
  return 'ready';
})()
""";

    public sealed record Pick(string Kind, string Selector, string Read, string Name, string Sample, int Count, string Message);

    public static List<Pick> Parse(string scriptResult)
    {
        // ExecuteScript returns the JSON-encoded string the script returned.
        var json = scriptResult.Length > 0 && scriptResult[0] == '"' ? JsonSerializer.Deserialize<string>(scriptResult) ?? "[]" : scriptResult;
        using var doc = JsonDocument.Parse(json);
        var picks = new List<Pick>();
        foreach (var p in doc.RootElement.EnumerateArray())
            picks.Add(new(S(p, "kind"), S(p, "selector"), S(p, "read"), S(p, "name"), S(p, "sample"), p.TryGetProperty("count", out var c) && c.TryGetInt32(out var n) ? n : 0, S(p, "message")));
        return picks;
        static string S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    }
}

/// <summary>A saved, reusable mapping: Data Fetch settings with a name (Data › Mappings).</summary>
public sealed class SavedMapping
{
    public string Name { get; set; } = "";
    public DateTimeOffset SavedAt { get; set; }
    public string SourceUrl { get; set; } = "";
    public DataFetchOptions Options { get; set; } = new();
}

/// <summary>Reusable mappings, one JSON file each in the data folder's "mappings" folder.</summary>
public static class MappingStore
{
    public static string Folder => Path.Combine(AppPaths.DataRoot, "mappings");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static IReadOnlyList<SavedMapping> List()
    {
        if (!Directory.Exists(Folder)) return [];
        var result = new List<SavedMapping>();
        foreach (var file in Directory.GetFiles(Folder, "*.json"))
            try { if (JsonSerializer.Deserialize<SavedMapping>(File.ReadAllText(file)) is { } m) result.Add(m); }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        return result.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static void Save(SavedMapping mapping)
    {
        var name = mapping.Name.Trim();
        if (name.Length is 0 or > 80 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidDataException("Give the mapping a name (up to 80 characters, no \\ / : * ? \" < > |).");
        // The same validation as a saved Data Fetch step.
        WorkflowLogic.ValidateStep(new WorkflowStep { Kind = "dataFetch", Label = name, Fetch = mapping.Options }, "");
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, name + ".json");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(mapping, Json));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>A copy of a saved mapping's settings for a step (editing the step never changes the saved mapping).</summary>
    public static DataFetchOptions CopyOf(SavedMapping mapping)
    {
        var copy = JsonSerializer.Deserialize<DataFetchOptions>(JsonSerializer.Serialize(mapping.Options))!;
        copy.MappingName = mapping.Name;
        return copy;
    }
}
