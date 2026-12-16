using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services;

/// <summary>
/// Element identity (0.20.4, strengthened in 0.20.5): one page-side engine, shared by both replay engines, that decides
/// which element a recorded step means when its saved selectors no longer do. The Studio puts it inside recorder.js
/// (placeholder <see cref="Placeholder"/>); the Background engine evaluates it through Patchright in the step's frame.
/// <list type="bullet">
/// <item><b>Item identity.</b> A control repeated in every card, row or list item ("Add to basket") is recorded as the
/// <c>item=</c> selector part: the repeated container, the text that tells the items apart (a heading, a title, or the
/// item's own text) and the control inside it. <c>item={"item":"#list > article","key":"h3","text":"Blue Mug","target":"button"}</c>
/// means "the button inside the #list article whose h3 reads Blue Mug". Its order, position or generated ids no longer
/// matter. The Background engine translates it to a native Patchright selector (<see cref="ItemCss"/>) that compares the
/// same text the same way (the element's whole text, shadow content included, whitespace normalised, case-sensitive).</item>
/// <item><b>Multi-signal matching.</b> When the saved selector and its alternatives find nothing, or several elements, or a
/// positional selector now names an element that contradicts what was recorded, every visible candidate is scored on the
/// recorded hints: item identity, text, accessible name, label, role, tag, type, descriptive classes, surrounding named
/// regions, and position as the weakest signal. Only a clear, unique winner with identity evidence is used. A tie or a
/// weak best match is "ambiguous": the step fails as a website change and the repair flow takes over. A candidate that
/// cannot be the one meant (inert, clipped out of view, collapsed, off the page) never wins and never makes a match
/// ambiguous. The reasons for the choice are returned for the run log.</item>
/// <item><b>The same questions as the recorder.</b> Role and accessible name come from the recorder's own library
/// (dom-accessibility-api) in both engines: the Studio page has it; the Background call carries it
/// (<see cref="MatchCallWith"/>). Without it, a lighter built-in calculation is used.</item>
/// </list>
/// No randomness and no page changes: the same page gives the same answer on both engines.
/// </summary>
public static class TargetMatch
{
    public const string Placeholder = "/*autoweaver:target-match*/null";
    /// <summary>A winner needs at least this score, with identity evidence (text, name, label or item).</summary>
    public const double Accept = 4.5;
    /// <summary>…and must lead the runner-up by at least this much; otherwise the match is ambiguous.</summary>
    public const double Margin = 1.5;
    /// <summary>The fewest milliseconds between two full scorings of the page while a target is being looked for (the
    /// saved selectors are still tried on every poll). Scoring reads every candidate of the page.</summary>
    public const int ScoreIntervalMs = 400;

    /// <summary>Background, without the accessibility library: (hints JSON) → { status: unique|ambiguous|none, selector, score, second, candidates, reasons }.</summary>
    public static readonly string MatchCall = "s => (" + Engine + ")().match(JSON.parse(s))";
    private static readonly Lazy<string> InstalledAvailableCall = new(() => InstalledMatch.Replace(".match(JSON.parse(s))", ".available(JSON.parse(s))", StringComparison.Ordinal));
    public static string InstalledAvailable => InstalledAvailableCall.Value;
    private static readonly Lazy<string> InstalledBatchCall = new(() =>
    {
        string accessibility;
        try { accessibility = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "Vendor", "accessibility.js")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { accessibility = ""; }
        var installed = accessibility.Contains("__autoweaverAccessibility", StringComparison.Ordinal);
        return "() => {\n" + (installed ? accessibility : "") + "\n;const matcher=(" + Engine + ")(" +
            (installed ? "__autoweaverAccessibility" : "") + ");return items => items.map(h => matcher.available(h));}";
    });
    internal static string InstalledAvailableBatchFactory => InstalledBatchCall.Value;
    // Read-only recipe inspection. Hidden matches never become actionable targets.
    internal static string InstalledRecipeBatchFactory => InstalledBatchCall.Value.Replace(
        "items => items.map(h => matcher.available(h))", "matcher.recipeBatch", StringComparison.Ordinal);
    /// <summary>Background: (element, hints JSON) → null when the element fits the recorded hints, else the contradiction.</summary>
    public static readonly string ContradictsCall = "(e, s) => (" + Engine + ")().contradicts(e, JSON.parse(s))";
    /// <summary>Background: (hints JSON) → the scroll area that holds the recorded item's list (a virtualised list), or null.</summary>
    public static readonly string ListAreaCall = "s => (" + Engine + ")().listArea(JSON.parse(s))";

    /// <summary>
    /// The Background match call with the recorder's accessibility library (Assets/Vendor/accessibility.js) in front of it,
    /// so role and accessible name are computed exactly as when the step was recorded. Without the library: <see cref="MatchCall"/>.
    /// </summary>
    public static string MatchCallWith(string? accessibility)
    {
        if (string.IsNullOrWhiteSpace(accessibility) || !accessibility.Contains("__autoweaverAccessibility", StringComparison.Ordinal)) return MatchCall;
        return "s => {\n" + accessibility + "\n;return (" + Engine + ")(__autoweaverAccessibility).match(JSON.parse(s));\n}";
    }

    private static readonly Lazy<string> InstalledMatchCall = new(() =>
    {
        try { return MatchCallWith(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "Vendor", "accessibility.js"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return MatchCall; }
    });
    /// <summary>The Background match call for this installation (read once).</summary>
    public static string InstalledMatch => InstalledMatchCall.Value;

    private static readonly JsonSerializerOptions HintsOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Steps whose target the matcher may look for (actions and reads on one element).</summary>
    public static bool IdentityKind(Models.WorkflowStep step) => step.Kind is "click" or "doubleClick" or "rightClick" or "fill" or "type" or "select"
        or "check" or "uncheck" or "key" or "move" or "waitFor" or "waitText" or "assertText" or "extract" or "drag";

    /// <summary>The recorded hints as the page-side engine reads them (camelCase), with the step's sensitivity; null without hints.</summary>
    public static string? HintsJson(Models.WorkflowStep step)
    {
        QuestionMatching.Validate(step);
        if (step.Hints == null) return null;
        var node = JsonSerializer.SerializeToNode(step.Hints, HintsOptions) as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
        node["sensitive"] = step.Sensitive;
        if (step.Question != null)
        {
            node["questionPattern"] = JsonSerializer.SerializeToNode(step.Question, HintsOptions);
            node["questionPattern"]!["source"] = QuestionMatching.Source(step);
        }
        return node.ToJsonString();
    }

    private static readonly Regex Item = new("^item=(\\{.*\\})$", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>
    /// The parts of an <c>item=</c> selector part, or null when the part is not one (or is malformed). <c>Within</c> (0.20.6,
    /// optional) is the group the item belongs to (a survey question): its containers, key and text, with the item's
    /// containers looked for inside it, relative to it. A malformed <c>within</c> makes the whole part malformed.
    /// </summary>
    public static (string Item, string Key, string Text, string Target, (string Item, string Key, string Text)? Within)? ParseItem(string part)
    {
        var match = Item.Match(part);
        if (!match.Success) return null;
        try
        {
            using var doc = JsonDocument.Parse(match.Groups[1].Value);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            static string Get(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var item = Get(root, "item"); var text = Clean(Get(root, "text"));
            if (item.Length == 0 || text.Length == 0) return null;
            (string, string, string)? within = null;
            if (root.TryGetProperty("within", out var w) && w.ValueKind != JsonValueKind.Null)
            {
                if (w.ValueKind != JsonValueKind.Object) return null;
                var wItem = Get(w, "item"); var wText = Clean(Get(w, "text"));
                if (wItem.Length == 0 || wText.Length == 0) return null;
                within = (wItem, Get(w, "key"), wText);
            }
            return (item, Get(root, "key"), text, Get(root, "target"), within);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The native Patchright selector for an <c>item=</c> part: the containers (filtered by their key element's text, or by
    /// their own text) and the control inside it ("" when the container itself is meant). The text is compared as the
    /// Studio compares it: the element's whole normalised text, exactly. (0.20.4 used <c>:text-is()</c>, which compares only
    /// an element's own text nodes: a heading holding a link, or text split by inline markup, never matched there.)
    /// With <c>within</c> (0.20.6), the group's containers filtered the same way come first, and the item's containers are
    /// looked for inside them: <c>fieldset >> internal:has="legend >> …" >> div > div >> internal:has="span >> …" >> span</c>.
    /// </summary>
    public static (string Container, string Target)? ItemCss(string part)
    {
        if (ParseItem(part) is not { } item) return null;
        static string Filtered(string set, string key, string text)
        {
            var strict = "internal:has-text=" + JsonSerializer.Serialize(text) + "s";
            return key.Length == 0 ? $"{set} >> {strict}" : $"{set} >> internal:has={JsonSerializer.Serialize(key + " >> " + strict)}";
        }
        var container = Filtered(item.Item, item.Key, item.Text);
        if (item.Within is { } w) container = Filtered(w.Item, w.Key, w.Text) + " >> " + container;
        return (container, item.Target);
    }

    /// <summary>The <c>item=</c> part for an identity (what the recorder writes; for tests and tools).</summary>
    public static string ItemSelector(string item, string key, string text, string target)
        => "item=" + JsonSerializer.Serialize(new { item, key, text, target });

    /// <summary>The <c>item=</c> part of an item inside a group (0.20.6: an answer inside its question).</summary>
    public static string ItemSelector(string item, string key, string text, string target, string withinItem, string withinKey, string withinText)
        => "item=" + JsonSerializer.Serialize(new { item, key, text, target, within = new { item = withinItem, key = withinKey, text = withinText } });

    /// <summary>
    /// An <c>item=</c> selector (the last part of <paramref name="selector"/>) that still depends on a position: its
    /// containers or its target name an nth-of-type place (0.20.5 recordings of alike items in a structure without
    /// stable names). Replay checks the element it finds against the recorded hints, as for a positional selector.
    /// </summary>
    public static bool PositionalItem(string selector)
    {
        var last = selector.Split(" >>> ").LastOrDefault()?.Trim() ?? "";
        return ParseItem(last) is { } item && (item.Item.Contains(":nth-of-type(", StringComparison.Ordinal) || item.Target.Contains(":nth-of-type(", StringComparison.Ordinal));
    }

    /// <summary>Whitespace normalised as Patchright's text matching does (zero-width and soft-hyphen characters dropped).</summary>
    private static string Clean(string value) => Regex.Replace(value.Replace("\u200b", "").Replace("\u00ad", ""), "\\s+", " ").Trim();

    /// <summary>
    /// The page-side engine: a factory (optionally given the accessibility library) returning { parseItem(part),
    /// itemQuery(root, spec), keyText(container, key), fullText(node), volatileText(text), match(hints), contradicts(element,
    /// hints), score(element, hints), cssFor(element), listArea(hints), listScroller(hints), and the pure parts compareText, positionEvidence
    /// and decide }. Pure reads of the page.
    /// </summary>
    public const string Engine = """
(a11y) => {
  if (!a11y && typeof __autoweaverAccessibility !== 'undefined') a11y = __autoweaverAccessibility;
  const ACCEPT = 4.5, MARGIN = 1.5;
  // Whitespace normalised as Patchright does for text matching (zero-width spaces and soft hyphens dropped).
  // Pure string normalization only: never cache DOM reads or matching evidence.
  // Bound both entry count and input length so large page text cannot be retained.
  const normalizedText = new Map();
  function clean(v) {
    const text = String(v == null ? '' : v);
    if (text.length <= 256 && normalizedText.has(text)) return normalizedText.get(text);
    const result = text.replace(/[\u200b\u00ad]/g, '').replace(/\s+/g, ' ').trim();
    if (text.length <= 256) {
      if (normalizedText.size >= 256) normalizedText.clear();
      normalizedText.set(text, result);
    }
    return result;
  }
  const quote = value => '"' + String(value).replace(/\\/g, '\\\\').replace(/"/g, '\\"').replace(/[\n\r\f]/g, c => '\\' + c.charCodeAt(0).toString(16) + ' ') + '"';
  const isElement = node => !!node && node.nodeType === 1;
  // ---------------------------------------------------------------- text, read the way Patchright reads it
  // An element's whole text: its text nodes and its children's (scripts and styles left out), then its open shadow
  // root's; a button-like input's value. This is the text Patchright's internal:has-text compares, so an item= part means
  // the same in both engines, inside shadow content too.
  const skipText = el => el.nodeName === 'SCRIPT' || el.nodeName === 'NOSCRIPT' || el.nodeName === 'STYLE';
  function fullText(node) {
    if (!node) return '';
    let out = '', budget = 20000;
    const visit = n => {
      if (isElement(n)) {
        if (skipText(n)) return;
        if (n.localName === 'input' && /^(submit|button|reset)$/i.test(n.type || '')) { out += n.value || ''; return; }
      }
      for (let c = n.firstChild; c && budget > 0; c = c.nextSibling, budget--) {
        if (c.nodeType === 3) out += c.nodeValue || '';
        else if (c.nodeType === 1) visit(c);
      }
      if (n.shadowRoot) visit(n.shadowRoot);
    };
    visit(node);
    return clean(out);
  }
  // Text that changes between visits by itself (a price, a count, a time): a weak item key.
  function volatileText(text) {
    const t = clean(text);
    if (!/\d/.test(t)) return false;
    if (t.replace(/[^A-Za-z\u00c0-\uffff]/g, '').length < 3) return true;
    return /[£$€¥₹]\s?\d|\d\s?(?:%|[£$€¥₹])|\b\d{1,2}:\d{2}\b|\b\d+\s?(?:s|sec|secs|seconds?|m|min|mins|minutes?|h|hrs?|hours?|d|days?|weeks?|months?|years?)\b(?:\s+ago)?|\bago\b|\b\d+\s+(?:left|in stock|items?|results?|reviews?|ratings?|comments?|likes?|views?|new|unread)\b|\(\d+\)/i.test(t);
  }
  // ---------------------------------------------------------------- item identity: the meaning of the item= selector part
  // within (0.20.6, optional): the group the item belongs to (a survey question: its fieldset and legend), found the same
  // way; the item's containers are then looked for inside it, with a selector relative to it. An answer whose text
  // repeats in another question ("Decorations", "Yes") is then named by its question and its own text, by no position.
  function validWithin(w) { return !!w && typeof w === 'object' && typeof w.item === 'string' && !!w.item && typeof w.text === 'string' && !!clean(w.text); }
  function parseItem(part) {
    const spec = JSON.parse(String(part).slice(5));
    if (!spec || typeof spec !== 'object' || typeof spec.item !== 'string' || !spec.item || typeof spec.text !== 'string' || !clean(spec.text)) throw new Error('Invalid item selector.');
    const result = { item: spec.item, key: typeof spec.key === 'string' ? spec.key : '', text: clean(spec.text), target: typeof spec.target === 'string' ? spec.target : '' };
    if (spec.within != null) {
      if (!validWithin(spec.within)) throw new Error('Invalid item selector.');
      result.within = { item: spec.within.item, key: typeof spec.within.key === 'string' ? spec.within.key : '', text: clean(spec.within.text) };
    }
    // Every part must be valid CSS even where no container exists yet to try it on.
    const probe = document.createDocumentFragment();
    probe.querySelector(result.item); if (result.key) probe.querySelector(result.key); if (result.target) probe.querySelector(result.target);
    if (result.within) { probe.querySelector(result.within.item); if (result.within.key) probe.querySelector(result.within.key); }
    return result;
  }
  function keyText(container, key) {
    if (!key) return [fullText(container)];
    return Array.from(container.querySelectorAll(key), fullText);
  }
  // The groups (questions) whose key reads the recorded text.
  function scopesFor(root, w, h) {
    const text = clean(w.text);
    return Array.from(root.querySelectorAll(w.item)).filter(s => h?.questionPattern
      ? questionMatches(questionName(s, h), h.questionPattern) : keyText(s, w.key).includes(text));
  }
  // The item's containers: in the whole root, or inside the recorded group (relative to it).
  function containersIn(root, spec) {
    if (!spec.within) return Array.from(root.querySelectorAll(spec.item));
    const out = new Set();
    for (const scope of scopesFor(root, spec.within)) for (const c of scope.querySelectorAll(spec.item)) out.add(c);
    return Array.from(out);
  }
  function itemQuery(root, spec) {
    const out = new Set(), text = clean(spec.text);
    for (const container of containersIn(root, spec)) {
      if (!keyText(container, spec.key).includes(text)) continue;
      if (!spec.target) { out.add(container); continue; }
      for (const t of container.querySelectorAll(spec.target)) out.add(t);
    }
    return Array.from(out);
  }
  // ---------------------------------------------------------------- what an element is (the same questions the recorder asked)
  const implicit = { button: 'button', summary: 'button', select: 'combobox', textarea: 'textbox', option: 'option', li: 'listitem', ul: 'list', ol: 'list',
    nav: 'navigation', main: 'main', form: 'form', dialog: 'dialog', table: 'table', tr: 'row', td: 'cell', th: 'columnheader', img: 'img', article: 'article',
    h1: 'heading', h2: 'heading', h3: 'heading', h4: 'heading', h5: 'heading', h6: 'heading', header: 'banner', footer: 'contentinfo', aside: 'complementary' };
  function lightRole(el) {
    const explicit = (el.getAttribute('role') || '').trim().split(/\s+/)[0];
    if (explicit) return explicit;
    const tag = el.localName;
    if (tag === 'a') return el.hasAttribute('href') ? 'link' : '';
    if (tag === 'input') {
      const type = (el.getAttribute('type') || 'text').toLowerCase();
      if (['button', 'submit', 'reset', 'image'].includes(type)) return 'button';
      if (type === 'checkbox' || type === 'radio') return type;
      if (type === 'range') return 'slider';
      if (type === 'number') return 'spinbutton';
      if (type === 'search') return 'searchbox';
      return type === 'hidden' ? '' : 'textbox';
    }
    if (tag === 'select' && (el.multiple || el.size > 1)) return 'listbox';
    return implicit[tag] || (el.isContentEditable ? 'textbox' : '');
  }
  // The recorder's library when present (the Studio page; the Background call carries it), so a recorded role or name
  // compares like with like; the built-in calculation otherwise.
  function roleOf(el) {
    if (a11y) { try { return a11y.getRole(el) || ''; } catch (_) { } }
    return lightRole(el);
  }
  const isField = el => el.matches('input,textarea,select') || el.isContentEditable;
  const sensitive = el => /password|one-time-code|\botp\b|verification.?code|security.?code|cvv|cvc|cc-number|cc-csc|card.?number|credit.?card|pin.?code/i
    .test(['type', 'autocomplete', 'name', 'id', 'aria-label', 'placeholder'].map(a => el.getAttribute(a) || '').join(' '));
  const fromContent = /^(button|link|menuitem|menuitemcheckbox|menuitemradio|tab|option|treeitem|heading|checkbox|radio|switch|cell|columnheader|rowheader|tooltip)$/;
  function lightName(el) {
    const aria = clean(el.getAttribute('aria-label'));
    if (aria) return aria;
    const ids = (el.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean);
    if (ids.length) { const root = el.getRootNode(); const text = clean(ids.map(id => root.getElementById?.(id)?.textContent || '').join(' ')); if (text) return text; }
    if (isField(el)) { const label = clean(el.labels?.[0]?.textContent); if (label) return label; }
    if (el.localName === 'img') { const alt = clean(el.getAttribute('alt')); if (alt) return alt; }
    if (el.localName === 'fieldset') { const legend = el.children && Array.from(el.children).find(c => c.localName === 'legend'); if (legend) return clean(legend.textContent); }
    if (el.localName === 'input' && ['button', 'submit', 'reset'].includes((el.getAttribute('type') || '').toLowerCase())) return clean(el.value);
    if (fromContent.test(lightRole(el))) { const text = clean(el.innerText || el.textContent); if (text) return text; }
    return clean(el.getAttribute('title') || (isField(el) ? el.getAttribute('placeholder') : ''));
  }
  function nameOf(el) {
    if (a11y) { try { return clean(a11y.computeAccessibleName(el)); } catch (_) { } }
    return lightName(el);
  }
  const labelOf = el => isField(el) ? clean(el.labels?.[0]?.textContent || el.getAttribute('placeholder') || '') : '';
  const textOf = el => isField(el) || el.childElementCount > 40 ? '' : clean(el.textContent).slice(0, 120);
  const regionSelector = 'form,fieldset,dialog,[role="dialog"],[role="alertdialog"],[role="form"],nav,main,header,footer,aside,section[aria-label],section[aria-labelledby],[role="region"],[role="navigation"],[role="menu"],[role="menubar"],[role="listbox"],[role="tablist"],[role="grid"],[role="toolbar"],table';
  function regionsOf(el) {
    const regions = [];
    for (let node = el.parentElement || el.getRootNode()?.host, steps = 0; isElement(node) && steps < 60 && regions.length < 3; steps++) {
      if (node.matches(regionSelector)) {
        const named = node.getAttribute('aria-label') || node.querySelector?.(':scope > legend, :scope > h1, :scope > h2, :scope > h3, :scope > caption')?.textContent || '';
        // Cropping can leave a boundary space. Saved region names are cleaned when read; clean the cropped live
        // name identically so legacy recordings keep their question identity without relaxing any comparison.
        regions.push({ role: node.getAttribute('role') || node.localName, name: clean(clean(named).slice(0, 60)) });
      }
      node = node.parentElement || node.getRootNode()?.host;
    }
    return regions;
  }
  // Shown, as Patchright's visibility test sees it (a box with an area, not display:none or visibility:hidden), so a
  // hidden duplicate is set aside the same way in both engines.
  function rendered(el) {
    if (typeof el.checkVisibility === 'function' && !el.checkVisibility({ visibilityProperty: true })) return false;
    const r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0;
  }
  // Shown but still not something a person could be acting on: inside an inert area, inside a collapsed or clipping area
  // that hides it (a closed accordion, a carousel's other slides), or placed off the page where no scrolling reaches.
  // Such a candidate never wins and never makes a match ambiguous. Asked only of the few candidates near the top.
  function doubtful(el) {
    if (el.closest('[inert]')) return 'inert';
    const r = el.getBoundingClientRect();
    if (r.right + scrollX <= 0 || r.bottom + scrollY <= 0) return 'off the page';
    for (let p = el.parentElement, depth = 0; p && depth < 40 && p !== document.body && p !== document.documentElement; p = p.parentElement, depth++) {
      const s = getComputedStyle(p);
      if (s.overflowX === 'visible' && s.overflowY === 'visible') continue;
      const b = p.getBoundingClientRect();
      if (b.width < 1 || b.height < 1) return 'inside a collapsed area';
      // A scroll area can bring it into view; a clipping one cannot.
      if (!/(auto|scroll|overlay)/.test(s.overflowX + ' ' + s.overflowY) && (r.right <= b.left || r.left >= b.right || r.bottom <= b.top || r.top >= b.bottom)) return 'clipped out of view';
    }
    return '';
  }
  // The group a choice answer belongs to (0.20.6): the nearest fieldset, radiogroup or group around it that holds radio
  // buttons or checkboxes and has a name (a fieldset's legend, aria-labelledby, aria-label). In a survey that is the
  // question. Null when there is none.
  const groupSelector = 'fieldset,[role="radiogroup"],[role="group"]';
  const choiceSelector = 'input[type="radio"],input[type="checkbox"],[role="radio"],[role="checkbox"],[role="menuitemradio"],[role="menuitemcheckbox"],[role="switch"]';
  function groupOf(el) {
    for (let node = el && el.parentElement, depth = 0; isElement(node) && depth < 16; node = node.parentElement, depth++) {
      if (!node.matches(groupSelector) || !node.querySelector(choiceSelector)) continue;
      const fullName = clean(nameOf(node));
      const name = clean(fullName.slice(0, 120));
      if (name) return { el: node, role: node.getAttribute('role') || node.localName, name, fullName };
    }
    return null;
  }
  // The repeated item (card, row) an element sits in, for the recorded item identity: null when it is in none of them.
  // With a recorded group (within), the item's containers are those inside any such group, and inScope says whether the
  // element's group is the recorded one. The containers are looked up once per page root for one match, not once per candidate.
  function itemOf(el, spec, ctx, h) {
    const root = el.getRootNode();
    let entry = ctx?.items.get(root);
    if (!entry) {
      entry = { containers: new Set(), scopes: null };
      try {
        if (validWithin(spec.within)) {
          const all = Array.from(root.querySelectorAll(spec.within.item));
          entry.scopes = scopesFor(root, spec.within, h);
          for (const scope of all) for (const c of scope.querySelectorAll(spec.item)) entry.containers.add(c);
        } else for (const c of root.querySelectorAll(spec.item)) entry.containers.add(c);
      } catch (_) { entry.containers = new Set(); }
      ctx?.items.set(root, entry);
    }
    for (let node = el; isElement(node); node = node.parentElement)
      if (entry.containers.has(node)) return { container: node, inScope: !entry.scopes || entry.scopes.some(s => s.contains(node)) };
    return null;
  }
  // The recorded group, or for steps recorded before 0.20.6 the named fieldset among the recorded regions; and the
  // candidate's own, compared alike (the accessible name, or the region name a fieldset's legend gives).
  function recordedGroup(h) {
    if (h.questionPattern) return { name: clean(h.questionPattern.pattern), legacy: false, template: true };
    if (h.group && clean(h.group.name)) return { name: clean(clean(h.group.name).slice(0, 120)), legacy: false };
    const region = Array.isArray(h.regions) ? h.regions.find(r => r && r.role === 'fieldset' && clean(r.name)) : null;
    return region ? { name: clean(region.name), legacy: true } : null;
  }
  function groupNameOf(el, legacy) {
    if (!legacy) return groupOf(el)?.name || '';
    return regionsOf(el).find(r => r.role === 'fieldset' && r.name)?.name || '';
  }
  // A user-defined slot is literal on both sides, bounded and never applied to the answer itself.
  function questionMatches(actual, rule) {
    if (!rule || typeof rule.pattern !== 'string') return false;
    const pattern = clean(rule.pattern), text = clean(actual), marker = '$IGNORE$', at = pattern.indexOf(marker);
    if (pattern.length < 3 || pattern.length > 1000) return false;
    if (at < 0) return rule.prefix ? text.startsWith(pattern) : text === pattern;
    if (at < 3 || pattern.indexOf(marker, at + marker.length) >= 0 || pattern.length - at - marker.length < 3 || pattern.length - marker.length < 12) return false;
    const before = pattern.slice(0, at), after = pattern.slice(at + marker.length);
    if (!text.startsWith(before)) return false;
    for (let size = 1; size <= 120 && at + size <= text.length; size++) {
      if (!text.slice(at, at + size).trim()) continue;
      const rest = text.slice(at + size);
      if (rule.prefix ? rest.startsWith(after) : rest === after) return true;
    }
    return false;
  }
  // One recorded representation, never "whichever name happens to match". Legacy fieldset regions used raw
  // legend text; item scopes used keyText; modern full questions used the accessible-name algorithm.
  function questionSource(h) {
    return h?.questionPattern?.source || (h?.question ? h.questionSource || 'accessible' : validWithin(h?.item?.within) ? 'scope' : h?.group?.name ? 'accessible' : h?.regions?.some(r => r.role === 'fieldset' && r.name) ? 'region' : 'accessible');
  }
  function questionName(node, h) {
    const source = questionSource(h);
    if (source === 'region') return clean(node.getAttribute('aria-label') || node.querySelector?.(':scope > legend, :scope > h1, :scope > h2, :scope > h3, :scope > caption')?.textContent || '');
    if (source === 'scope') {
      if (!validWithin(h?.item?.within)) return '';
      const names = keyText(node, h.item.within.key).filter(Boolean);
      return names.length === 1 ? names[0] : '';
    }
    return source === 'accessible' || source === 'control-name' ? clean(nameOf(node)) : '';
  }
  function questionGroup(el, h) {
    const source = questionSource(h);
    if (source === 'control-name') { const name = questionName(el, h); return name ? { el, name } : null; }
    if (!['accessible', 'region', 'scope'].includes(source)) return null;
    for (let node = el?.parentElement || el?.getRootNode()?.host, depth = 0; isElement(node) && depth < 60; node = node.parentElement || node.getRootNode()?.host, depth++) {
      if (source === 'scope') {
        try { if (!validWithin(h?.item?.within) || !Array.from(node.getRootNode().querySelectorAll(h.item.within.item)).includes(node)) continue; }
        catch (_) { return null; }
      } else if (!node.matches(source === 'region' ? 'fieldset' : groupSelector)) continue;
      const name = questionName(node, h);
      if (name) return { el: node, name };
    }
    return null;
  }
  function questionMismatch(el, h) {
    const group = questionGroup(el, h), source = questionSource(h);
    if (!group) return 'recorded question source unavailable (' + source + ')';
    const pattern = clean(h.questionPattern.pattern), at = pattern.indexOf('$IGNORE$');
    if (at >= 0 && !group.name.startsWith(pattern.slice(0, at))) return 'fixed question opening differs (' + source + ' text)';
    return at >= 0 ? 'fixed question ending differs or ignored phrase exceeds its bound (' + source + ' text)' : 'question text differs (' + source + ' text)';
  }
  function isQuestionLabel(value, h) {
    const label = clean(value);
    if (!label || !h.questionPattern) return false;
    const names = [h.question, h.group?.name, ...(h.regions || []).filter(r => r.role === 'fieldset').map(r => r.name)].map(clean).filter(Boolean);
    return names.some(name => label === name || label.length === 120 && name.startsWith(label));
  }
  function scoreQuestionLabel(kind, actual, recorded, h, hit, miss, out) {
    if (isQuestionLabel(recorded, h) && questionMatches(actual, h.questionPattern)) {
      out.total += hit; out.identity = true; out.reasons.push(kind + ' matches the explicit question rule');
    } else scoreText(kind, actual.slice(0, 120), recorded, hit, miss, out);
  }
  // ---------------------------------------------------------------- the pure parts of scoring
  // Recorded text against the element's: 'same' (ignoring case and spacing), 'numbers' (the same once numbers are set
  // aside: a counter, a price or a time changed), 'other', or 'empty' (the element has none).
  const fold = v => clean(v).toLowerCase().replace(/\d+(?:[.,:]\d+)*/g, '#');
  function compareText(actual, recorded) {
    const a = clean(actual).toLowerCase(), b = clean(recorded).toLowerCase();
    if (!a) return 'empty';
    if (a === b) return 'same';
    return /\d/.test(a + b) && fold(a) === fold(b) ? 'numbers' : 'other';
  }
  // Position: supporting evidence only (at most 0.75 of the 1.5 lead a winner needs), in CSS pixels.
  // * Same layout width as recorded: the distance between the centres, horizontally as a share of the width and
  //   vertically in the document (the recorded scroll offset known) or in the window (older recordings).
  // * Another layout width (another window size, a responsive breakpoint, another browser zoom, which all change the
  //   width in CSS pixels): the page may have reflowed, so only the horizontal share counts, at half weight, and nothing
  //   at all past a 25% change, where the layout is likely another one.
  // * Size: CSS pixels do not scale with the window or the zoom, so the recorded size is compared as it is.
  function positionEvidence(r, h, view) {
    if (!(h && h.width > 0 && h.height > 0 && h.viewportWidth > 0 && h.viewportHeight > 0 && view && view.width > 0 && view.height > 0)) return 0;
    const sized = Math.abs(r.width - h.width) <= Math.max(4, 0.3 * h.width) && Math.abs(r.height - h.height) <= Math.max(4, 0.3 * h.height);
    const ratio = view.width / h.viewportWidth;
    const cx = (r.left + r.width / 2) / view.width, hx = (h.x + h.width / 2) / h.viewportWidth;
    if (Math.abs(ratio - 1) <= 0.02) {
      const known = typeof h.scrollY === 'number' && isFinite(h.scrollY);
      const cy = r.top + r.height / 2 + (known ? view.scrollY || 0 : 0), hy = h.y + h.height / 2 + (known ? h.scrollY : 0);
      const distance = Math.hypot(cx - hx, (cy - hy) / view.height);
      return 0.5 * Math.max(0, 1 - distance / 0.3) + (sized ? 0.25 : 0);
    }
    if (ratio < 0.75 || ratio > 1 / 0.75) return 0;
    return 0.25 * Math.max(0, 1 - Math.abs(cx - hx) / 0.3) + (sized ? 0.125 : 0);
  }
  // The decision over scored candidates ({ el, score, identity, reasons, against, doubt }): the best usable candidate
  // wins when it is acceptable and clearly ahead of the next usable one that is not the same target (an element and
  // its own wrapper describe one target; the inner one is kept on equal scores). Doubtful candidates are left out.
  function decide(scored) {
    const contains = (a, b) => !!(a && b && a !== b && a.contains && a.contains(b));
    const sorted = scored.slice().sort((a, b) => b.score - a.score || (contains(a.el, b.el) ? 1 : contains(b.el, a.el) ? -1 : 0));
    const pool = sorted.filter(s => !s.doubt);
    const best = pool[0];
    // A look-alike clipped out of view (another carousel slide, a clipped strip) can be scrolled into view, so it is set
    // aside only when the winner is identified by its item, which the look-alike then shares (the same item shown twice).
    // Without item identity it still makes the match ambiguous: it may be another product's or row's control (review 0.20.5).
    const itemIdentified = !!best && best.reasons.some(r => r.startsWith('item "'));
    const rival = s => !s.doubt || (s.doubt === 'clipped out of view' && !itemIdentified);
    const second = best ? sorted.find(s => s !== best && rival(s) && !contains(best.el, s.el) && !contains(s.el, best.el)) : undefined;
    const set = sorted.filter(s => s.doubt && !rival(s) && best && s.score >= best.score - MARGIN && !contains(best.el, s.el) && !contains(s.el, best.el));
    const r2 = v => Math.round(v * 100) / 100;
    const summary = s => s ? r2(s.score).toFixed(2) + ' (' + (s.reasons.join(', ') || 'no identity') + (s.against.length ? '; but ' + s.against.join(', ') : '') + ')' : 'none';
    const aside = set.length ? ['set aside ' + set.length + ' hidden look-alike' + (set.length > 1 ? 's' : '') + ' (' + Array.from(new Set(set.map(s => s.doubt))).join(', ') + ')'] : [];
    const base = { candidates: scored.length, score: best ? r2(best.score) : 0, second: second ? r2(second.score) : 0 };
    if (!best || best.score < ACCEPT || !best.identity)
      return { status: 'none', count: 0, ...base, reasons: ['best ' + summary(best), ...aside] };
    if (second && best.score - second.score < MARGIN)
      return { status: 'ambiguous', count: 2, ...base, reasons: ['best ' + summary(best), 'runner-up ' + summary(second), ...aside] };
    return { status: 'unique', count: 1, best: best.el, ...base, reasons: [summary(best), 'runner-up ' + (second ? r2(second.score).toFixed(2) : 'none'), ...aside] };
  }
  // ---------------------------------------------------------------- scoring
  function scoreText(kind, actual, recorded, hit, miss, out) {
    if (!recorded) return;
    if (out.quiet) {
      // No formatted explanation is consumed by a recipe availability read.
      switch (compareText(actual, recorded)) {
        case 'same': out.total += hit; out.identity = true; break;
        case 'numbers': out.total += 0.75; break;
        case 'other': out.total -= miss; break;
      }
      return;
    }
    const shown = clean(recorded).slice(0, 40);
    switch (compareText(actual, recorded)) {
      case 'same': out.total += hit; out.identity = true; out.reasons.push(kind + ' "' + shown + '"'); break;
      // Numbers inside it changed (a counter, a price, a time): weaker, never identity on its own, never against it.
      case 'numbers': out.total += 0.75; out.reasons.push(kind + ' "' + shown + '" with other numbers'); break;
      case 'other': out.total -= miss; out.against.push(kind + ' "' + clean(actual).slice(0, 40) + '"'); break;
    }
  }
  function context() { return { items: new Map(), view: { width: innerWidth, height: innerHeight, scrollX, scrollY } }; }
  const noDetails = Object.freeze([]);
  function baseScore(el, h, ctx, facts, quiet = false) {
    const out = { total: 0, identity: false, quiet, reasons: quiet ? noDetails : [], against: quiet ? noDetails : [] };
    if (h.tag) { if (el.localName === h.tag) { out.total += 1; } else { out.total -= 1.5; if (!quiet) out.against.push('tag ' + el.localName); } }
    const role = facts ? facts.role : roleOf(el);
    if (h.role) { if (role === h.role) { out.total += 1; if (!quiet) out.reasons.push('role ' + role); } else { out.total -= 1; if (!quiet) out.against.push('role ' + (role || 'none')); } }
    if (h.type) { const type = el.getAttribute('type') || ''; if (type === h.type) out.total += 0.5; else if (type) { out.total -= 1; if (!quiet) out.against.push('type ' + type); } }
    if (h.item && h.item.item && h.item.text) {
      // Compared exactly: the item's text is its identity (Item 57 is not Item 58), and so is its group's (0.20.6): the same
      // answer in another question is another item.
      const found = itemOf(el, h.item, ctx, h);
      if (found) {
        if (!keyText(found.container, h.item.key).includes(clean(h.item.text))) { out.total -= 5; out.against.push('another item'); }
        else if (!found.inScope) { out.total -= 5; out.against.push('the same item in another group'); }
        else { out.total += 4; out.identity = true; out.reasons.push('item "' + clean(h.item.text) + '"' + (validWithin(h.item.within) ? ' in "' + clean(h.item.within.text).slice(0, 40) + '"' : '')); }
      } else out.total -= 1;
    }
    scoreText('text', facts ? facts.text : textOf(el), h.text, 2.5, 1.5, out);
    scoreQuestionLabel('label', facts ? facts.label : labelOf(el), h.label, h, 2.5, 1, out);
    if (Array.isArray(h.classes) && h.classes.length) {
      const shared = h.classes.filter(c => el.classList.contains(c)).length;
      if (shared) { out.total += Math.min(1.5, shared * 0.5); out.reasons.push(shared + ' class' + (shared > 1 ? 'es' : '')); }
    }
    if (Array.isArray(h.regions) && h.regions.length) {
      const mine = regionsOf(el);
      const shared = h.regions.filter(r => r && mine.some(m => m.role === r.role && m.name === clean(r.name)));
      if (shared.length) { out.total += Math.min(1.5, shared.length * 0.75); out.reasons.push('in ' + shared.map(r => r.name || r.role).join(', ')); }
    }
    out.total += positionEvidence(facts ? facts.rect : el.getBoundingClientRect(), h, ctx.view);
    return out;
  }
  // The accessible name is the costliest question: asked only of candidates it can still make relevant.
  function nameScore(el, h, out) { scoreQuestionLabel('name', nameOf(el), h.name, h, 2.5, 1, out); }
  // The group (question) the target was in (0.20.6): strong supporting evidence, never identity on its own (another
  // answer of the same question shares it). The same answer text in another question loses clearly. Asked, like the
  // name, only of candidates it can still make relevant. Without a recorded group: no change at all.
  const GROUP_HIT = 2, GROUP_MISS = 3;
  function groupScore(el, h, out) {
    const recorded = recordedGroup(h);
    if (!recorded) return;
    if (recorded.template) {
      const group = questionGroup(el, h);
      if (group && questionMatches(group.name, h.questionPattern)) { out.total += GROUP_HIT; out.reasons.push('explicit question template matched using ' + questionSource(h) + ' text (ignored wording redacted)'); }
      else { out.total -= 100; out.identity = false; out.against.push(questionMismatch(el, h)); }
      return;
    }
    const mine = groupNameOf(el, recorded.legacy);
    if (!mine) return;
    if (mine === recorded.name) { out.total += GROUP_HIT; out.reasons.push('in group "' + recorded.name.slice(0, 40) + '"'); return; }
    out.total -= GROUP_MISS; out.against.push('group "' + mine.slice(0, 40) + '"');
    // An item identity that names its containers by position (0.20.5: "the fifth question's answer rows") found here, in
    // another question, is not the recorded item: that position now holds another question. Its evidence is withdrawn.
    const at = out.reasons.findIndex(r => r.startsWith('item "'));
    if (at >= 0 && h.item && /:nth-of-type\(/.test(String(h.item.item))) { out.reasons.splice(at, 1); out.total -= 4; out.against.push('the item by its position only'); }
  }
  function score(el, h) {
    const out = baseScore(el, h, context());
    nameScore(el, h, out);
    groupScore(el, h, out);
    return { score: Math.round(out.total * 100) / 100, identity: out.identity, reasons: out.reasons, against: out.against };
  }
  // Every element of the document and its open shadow roots (bounded).
  function all(root, out) {
    for (const el of root.querySelectorAll('*')) {
      if (out.length >= 6000) return out;
      out.push(el);
      if (el.shadowRoot) all(el.shadowRoot, out);
    }
    return out;
  }
  function plausible(el, h, hiddenOnly = false) {
    if (el.hasAttribute('data-autoweaver-overlay') || el.matches('script,style,noscript,template,head,meta,title,link,html,body')) return false;
    if (h.tag && el.localName !== h.tag && !(h.role && roleOf(el) === h.role)) return false;
    return (hiddenOnly ? !rendered(el) && !el.matches('input[type=hidden]') : rendered(el)) && !(sensitive(el) && !h.sensitive);
  }
  // The batch is one synchronous, read-only DOM snapshot. No element, style,
  // candidate list or decision survives this call, including on exceptions.
  function recipeBatch(items, defaults) {
    const batch = items.length > 1 ? { elements: all(document, []), facts: new Map() } : null;
    return items.map(h => {
      const live = match(h, true, false, batch, defaults);
      if (live.status !== 'none') return live;
      const hidden = match(h, false, true, batch, defaults);
      return hidden.status === 'unique' ? { ...hidden, status: 'hidden' } : hidden.status === 'ambiguous' ? hidden : live;
    });
  }
  function candidatesFor(batch, h, hiddenOnly) {
    // These are the only hint fields used by plausible(). Keep just the last
    // candidate list per visibility mode, even on pages with thousands of nodes.
    const key = hiddenOnly ? 'hidden' : 'visible';
    const last = batch[key];
    if (last && last.tag === h.tag && last.role === h.role && last.sensitive === h.sensitive) return last.elements;
    const elements = batch.elements.filter(el => plausible(el, h, hiddenOnly));
    batch[key] = { tag: h.tag, role: h.role, sensitive: h.sensitive, elements };
    return elements;
  }
  function batchFacts(batch, el) {
    let facts = batch.facts.get(el);
    if (!facts) {
      facts = { role: roleOf(el), text: textOf(el), label: labelOf(el), rect: el.getBoundingClientRect() };
      batch.facts.set(el, facts);
    }
    return facts;
  }
  // Simple hints can acquire identity only through an exact text or label
  // comparison. A change in numbers can affect score but never proves identity.
  // Index just the current plausible list, separately for live and hidden controls.
  // A hit still goes through the complete scorer with every possible rival.
  function possibleIdentity(batch, h, hiddenOnly, elements) {
    if (!elements.length || (!h.text && !h.label)) return false;
    const list = hiddenOnly ? batch.hidden : batch.visible;
    if (!list.labels) {
      const texts = new Set(), labels = new Set();
      for (const el of elements) {
        const facts = batchFacts(batch, el);
        const text = clean(facts.text).toLowerCase(), label = clean(facts.label.slice(0, 120)).toLowerCase();
        if (text) texts.add(text);
        if (label) labels.add(label);
      }
      list.texts = texts; list.labels = labels;
    }
    return (h.text && list.texts.has(clean(h.text).toLowerCase())) ||
           (h.label && list.labels.has(clean(h.label).toLowerCase()));
  }
  const noIdentity = Object.freeze({ status: 'none' });
  function match(h, availability = false, hiddenOnly = false, batch = null, defaults = null) {
    if (!h || typeof h !== 'object') return { status: 'none', count: 0, candidates: 0, reasons: ['no recorded hints'] };
    const grouped = !!recordedGroup(h);
    // Item, group and question matching use detailed reasons internally.
    const quiet = !!batch && !grouped && !h.item && !h.name && !h.questionPattern && !h.classes?.length && !h.regions?.length;
    const elements = batch ? candidatesFor(batch, h, hiddenOnly) : all(document, []);
    if (quiet && !possibleIdentity(batch, h, hiddenOnly, elements)) return noIdentity;
    // Sparse hints omit only empty/false fields and geometry defaults. No
    // geometry is used above. Restore them before the first actual score.
    if (defaults) h = { ...defaults, sensitive: false, ...h };
    const ctx = context();
    const scored = [];
    for (const el of elements) {
      if (!batch && !plausible(el, h, hiddenOnly)) continue;
      const facts = batch ? batchFacts(batch, el) : undefined;
      const out = baseScore(el, h, ctx, facts, quiet);
      scored.push({ el, score: out.total, identity: out.identity, reasons: out.reasons, against: out.against, doubt: '' });
    }
    // The name moves a score by -1 to +2.5 and the group by -3 to +2. A candidate that cannot reach a winning score, or
    // come within the margin of the best one, keeps its score without them (it cannot change the decision).
    if ((h.name || grouped) && scored.length) {
      const positionalItem = !!(h.item && /:nth-of-type\(/.test(String(h.item.item)));
      const gain = (h.name ? 2.5 : 0) + (grouped ? GROUP_HIT : 0), drop = (h.name ? 1 : 0) + (grouped ? GROUP_MISS + (positionalItem ? 4 : 0) : 0);
      const top = scored.reduce((m, s) => Math.max(m, s.score), -Infinity);
      const floor = Math.max(ACCEPT - MARGIN, top - drop - MARGIN) - gain;
      for (const s of scored) {
        if (s.score < floor && !h.questionPattern) continue;
        const out = { total: s.score, identity: s.identity, reasons: s.reasons, against: s.against };
        if (h.name) nameScore(s.el, h, out);
        if (grouped) groupScore(s.el, h, out);
        s.score = out.total; s.identity = out.identity;
      }
    }
    // The recipe probe consumes only status for rejected targets. A set
    // entirely below the rounded acceptance floor cannot win or be ambiguous.
    if (batch && !scored.some(s => Math.round(s.score * 100) / 100 >= ACCEPT)) return { status: 'none' };
    for (const s of scored) {
      s.score = Math.round(s.score * 100) / 100;   // the same decision for the same page, without float noise
      if (!hiddenOnly && s.score >= ACCEPT - MARGIN) s.doubt = doubtful(s.el);
    }
    if (h.questionPattern) {
      const groups = new Set(scored.filter(s => !s.doubt && s.identity && s.score >= ACCEPT && questionMatches(questionGroup(s.el, h)?.name, h.questionPattern)).map(s => questionGroup(s.el, h)?.el));
      if (groups.size > 1) return { status: 'ambiguous', count: groups.size, candidates: scored.length, score: 0, second: 0, reasons: ['The question template and target fit more than one question. Narrow the ignored wording.'] };
    }
    const result = decide(scored);
    if (result.status === 'unique') {
      result.selector = cssFor(result.best);
      if (availability) {
        const el = result.best;
        const label = el.closest('label');
        result.enabled = !el.matches(':disabled') && !label?.control?.disabled;
        for (let p = el; p; p = p.parentElement || p.getRootNode?.().host)
          if (p.hasAttribute('inert') || p.getAttribute('aria-disabled') === 'true') result.enabled = false;
      }
    }
    delete result.best;
    return result;
  }
  // A positional selector found an element: does it contradict what was recorded (another item, other text or label)?
  function contradicts(el, h) {
    if (!el || !h) return null;
    const decisive = [];
    // The item identity is compared exactly (Item 57 is not Item 58).
    if (h.item && h.item.item && h.item.text) {
      const found = itemOf(el, h.item, null, h);
      if (found && !keyText(found.container, h.item.key).includes(clean(h.item.text))) decisive.push('another item than "' + clean(h.item.text) + '"');
      else if (found && !found.inScope) decisive.push('"' + clean(h.item.text) + '" of another group');
    }
    // Another group (question) than the recorded one (0.20.6; a named fieldset among the regions of older steps).
    const group = recordedGroup(h);
    if (group) {
      const mine = group.template ? questionGroup(el, h)?.name : groupNameOf(el, group.legacy);
      if (group.template ? !questionMatches(mine, h.questionPattern) : mine && mine !== group.name)
        decisive.push(group.template ? questionMismatch(el, h) : 'group "' + mine.slice(0, 40) + '"');
    }
    // Counters, prices and dates in a caption change between visits: text that differs only in its numbers does not
    // contradict. The accessible name only scores (it never contradicts).
    const text = textOf(el), label = labelOf(el).slice(0, 120);
    if (h.text && compareText(text, h.text) === 'other') decisive.push('text "' + text.slice(0, 40) + '"');
    if (h.label && compareText(label, h.label) === 'other' && !(isQuestionLabel(h.label, h) && questionMatches(labelOf(el), h.questionPattern))) decisive.push('label "' + label.slice(0, 40) + '"');
    return decisive.length ? decisive.join(', ') : null;
  }
  // ---------------------------------------------------------------- the scroll area of a recorded list (virtualised lists)
  // A list that renders only the rows in view (or loads more as it scrolls) inside its own scroll area: the target row
  // appears only when that area scrolls, which scrolling the page never does. The area around the recorded item's
  // containers that are on the page now; "" when they scroll with the page.
  function listArea(h) {
    if (!h || !h.item || typeof h.item.item !== 'string' || !h.item.item) return null;
    let items;
    try { items = document.querySelectorAll(h.item.item); } catch (_) { return null; }
    const last = items[items.length - 1];
    if (!last) return null;
    for (let p = last.parentElement; p && p !== document.body && p !== document.documentElement; p = p.parentElement) {
      const s = getComputedStyle(p);
      if (/(auto|scroll|overlay)/.test(s.overflowY) && p.scrollHeight > p.clientHeight + 1) return p;
    }
    return null;
  }
  function listScroller(h) { const area = listArea(h); return area ? cssFor(area) : ''; }
  // ---------------------------------------------------------------- a selector for the chosen element, valid in both engines
  // Unique counting the open shadow roots below too: Patchright's CSS looks inside them, so a selector unique only in the
  // light DOM could name two elements in the Background engine.
  const stableAttr = ['data-testid', 'data-test', 'data-qa', 'name', 'aria-label', 'placeholder', 'title'];
  const plainId = id => /^[A-Za-z][A-Za-z0-9_-]{0,40}$/.test(id) && !/\d{3,}/.test(id) && !/^(?:react|radix|headlessui|mui|chakra|ember|rc_|_r_)/i.test(id);
  function scopesOf(root) {
    const scopes = [root];
    for (let i = 0; i < scopes.length && scopes.length < 500; i++) for (const el of scopes[i].querySelectorAll('*')) if (el.shadowRoot) scopes.push(el.shadowRoot);
    return scopes;
  }
  function uniqueIn(scopes, sel) {
    let n = 0;
    try { for (const scope of scopes) { n += scope.querySelectorAll(sel).length; if (n > 1) return false; } } catch (_) { return false; }
    return n === 1;
  }
  function anchor(el, scopes) {
    for (const attr of stableAttr) {
      const v = el.getAttribute(attr);
      if (!v || v.length > 120) continue;
      const sel = el.localName + '[' + attr + '=' + quote(v) + ']';
      if (uniqueIn(scopes, sel)) return sel;
    }
    if (el.id && plainId(el.id)) { const sel = '#' + CSS.escape(el.id); if (uniqueIn(scopes, sel)) return sel; }
    return '';
  }
  function cssLocal(el, root) {
    const scopes = scopesOf(root);
    const own = anchor(el, scopes);
    if (own) return own;
    const segments = [];
    let first = '';
    for (let node = el; isElement(node); node = node.parentElement) {
      if (node !== el) {
        const a = anchor(node, scopes);
        if (a) { const sel = [a, ...segments].join(' > '); if (uniqueIn(scopes, sel)) return sel; first ||= sel; }
      }
      let segment = node.localName;
      const siblings = node.parentElement ? Array.from(node.parentElement.children).filter(c => c.localName === node.localName) : [];
      if (siblings.length > 1) segment += ':nth-of-type(' + (siblings.indexOf(node) + 1) + ')';
      segments.unshift(segment);
    }
    // No anchored path is unique below this root: the first anchored one, else the full path (the Background engine
    // refuses it as ambiguous if it names two elements there).
    return first || segments.join(' > ');
  }
  function cssFor(el) {
    const root = el.getRootNode();
    const local = cssLocal(el, root);
    return root instanceof ShadowRoot ? cssFor(root.host) + ' >>> ' + local : local;
  }
  // An item= selector part that still names a position (its containers or its target): replay checks what it finds.
  function positionalItem(selector) {
    const parts = String(selector || '').split(' >>> '), last = parts[parts.length - 1].trim();
    if (!last.startsWith('item=')) return false;
    try { const spec = parseItem(last); return /:nth-of-type\(/.test(spec.item) || /:nth-of-type\(/.test(spec.target); } catch (_) { return false; }
  }
  return { parseItem, itemQuery, keyText, fullText, volatileText, groupOf, questionGroup, questionMatches, positionalItem, match, recipeBatch, available: h => match(h, true), hidden: h => match(h, false, true), contradicts, score, cssFor, listArea, listScroller, compareText, positionEvidence, decide };
}
""";
}
