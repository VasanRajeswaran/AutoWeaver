using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>
/// The page scripts AI Mode and Agent mode run in BOTH browser engines (the Studio's WebView2 and the Background
/// Patchright browser), so both see exactly the same page: one observation script, one element finder, one highlight,
/// one user-input watch and one screenshot mask. Every script is a JavaScript function expression; the Studio calls it
/// with <see cref="Call"/>, the Background engine with <see cref="Spread"/> and an argument array.
/// <para>
/// Element keys: an element of the page or of a same-origin frame is <c>[data-aw-ai="v3-E007"]</c> (with the frame
/// chain in <see cref="AiModeElement.FrameChain"/>); an element inside an open shadow root is reached through its
/// host(s): <c>[data-aw-ai-host="v3-h0"] &gt;&gt;&gt; [data-aw-ai="v3-E012"]</c>, the " &gt;&gt;&gt; " shadow syntax both
/// step executors already understand.
/// </para>
/// </summary>
/// <summary>When a failed AI Mode click may be reported as <see cref="ControlNotPressedException"/>.</summary>
internal static class NotPressed
{
    /// <summary>Failures that may carry the signal: not a cancellation, not the browser or page going away (the runtime recovers those).</summary>
    internal static bool Applies(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is not (OperationCanceledException or BrowserLostException) && ex.GetType().Name != "TargetClosedException"
        && !(ex is Microsoft.Playwright.PlaywrightException p && (p.Message.Contains("closed", StringComparison.OrdinalIgnoreCase) || p.Message.Contains("crash", StringComparison.OrdinalIgnoreCase)));
}

internal static class AiModeScripts
{
    /// <summary>Fields always blurred in AI screenshots (passwords, card fields, one-time codes).</summary>
    public const string MaskCss = "input[type=password],input[autocomplete^=cc-],input[autocomplete=one-time-code],input[autocomplete*=password]";

    /// <summary>The mask selectors for one screenshot: the fixed ones plus the person's excluded regions (CSS only).</summary>
    public static string MaskSelectors(IReadOnlyList<string> exclude) =>
        string.Join(",", new[] { MaskCss }.Concat(exclude.Where(e => e.Length > 0 && !e.Contains('{') && !e.Contains('}'))));

    /// <summary>The style rule that hides masked fields.</summary>
    public static string MaskRule(IReadOnlyList<string> exclude) => MaskSelectors(exclude) + "{filter:blur(8px)!important;color:transparent!important}";

    /// <summary>The observed elements a click may be re-resolved for: key → (role, name), page elements only (no frame, no shadow root).</summary>
    public static Dictionary<string, (string Role, string Label)> Reresolvable(AiModeObservation o) =>
        o.Elements.Where(e => e.FrameChain.Count == 0 && !e.Key.Contains(" >>> ") && e.Label.Length > 0).GroupBy(e => e.Key).ToDictionary(g => g.Key, g => (g.First().Role, g.First().Label));

    /// <summary>The key inside an element selector ([data-aw-ai="v3-E012"] → v3-E012).</summary>
    public static string? KeyOf(string selector) => System.Text.RegularExpressions.Regex.Match(selector, "^\\[data-aw-ai=\"([^\"]+)\"\\]$") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>The notice an agent gets when its click was re-resolved.</summary>
    public static string ReresolvedNotice(string label) => $"AutoWeaver: the page re-rendered “{label}” before the click; the one element on the page with the same role and name was clicked instead.";

    /// <summary>Studio form: a call of <paramref name="function"/> with JSON-serialised arguments.</summary>
    public static string Call(string function, params object?[] args) => $"({function})({string.Join(", ", args.Select(a => JsonSerializer.Serialize(a)))})";

    /// <summary>Background form: a one-argument function that spreads an argument array into <paramref name="function"/>.</summary>
    public static string Spread(string function) => "(a) => (" + function + ")(...a)";

    /// <summary>Adds the mask style to the page, its same-origin frames and the open shadow roots observed (argument: the CSS rule).</summary>
    public const string MaskOn = """
    (css) => {
      const add = root => { try {
        if (!root.querySelector('#__aw_ai_mask')) { const s = (root.ownerDocument || root).createElement('style'); s.id = '__aw_ai_mask'; s.textContent = css; (root.documentElement || root).appendChild(s); }
        for (const h of root.querySelectorAll('[data-aw-ai-host]')) if (h.shadowRoot) add(h.shadowRoot);
        for (const fr of root.querySelectorAll('iframe,frame')) { try { if (fr.contentDocument) add(fr.contentDocument); } catch (_) {} }
      } catch (_) {} };
      add(document);
    }
    """;

    /// <summary>Removes the mask style everywhere <see cref="MaskOn"/> put it.</summary>
    public const string MaskOff = """
    () => {
      const off = root => { try {
        for (const s of root.querySelectorAll('#__aw_ai_mask')) s.remove();
        for (const h of root.querySelectorAll('[data-aw-ai-host]')) if (h.shadowRoot) off(h.shadowRoot);
        for (const fr of root.querySelectorAll('iframe,frame')) { try { if (fr.contentDocument) off(fr.contentDocument); } catch (_) {} }
      } catch (_) {} };
      off(document);
    }
    """;

    /// <summary>
    /// Finds an element by its AI key (any form, see the class summary) in the page, its same-origin frames and the open
    /// shadow roots the observation marked. Returns [element, frameOffsetX, frameOffsetY] or null.
    /// </summary>
    public const string Find = """
    (selector) => {
      const m = /data-aw-ai="([^"]+)"\]\s*$/.exec(String(selector)); const k = m ? m[1] : String(selector);
      const found = [];
      const walk = (root, dx, dy) => {
        for (const e of root.querySelectorAll('[data-aw-ai="' + k + '"]')) found.push([e, dx, dy]);
        for (const h of root.querySelectorAll('*')) if (h.shadowRoot) walk(h.shadowRoot, dx, dy);
        for (const fr of root.querySelectorAll('iframe,frame')) { try { if (fr.contentDocument) { const b = fr.getBoundingClientRect(); walk(fr.contentDocument, dx + b.left, dy + b.top); } } catch (_) {} }
      };
      walk(document, 0, 0);
      // Exactly one element carries the key, and it is the very element observed (a copy the page made is not).
      if (found.length !== 1) return null;
      const refs = window.__awAiRefs, ref = refs && refs.get(k);
      if (!refs || !ref || ref.deref() !== found[0][0]) return null;   // no identity map (the page removed it): no match
      return found[0];
    }
    """;

    /// <summary>
    /// The accessible name AI Mode shows for an element (aria-label, aria-labelledby, label, placeholder, title, alt,
    /// text, name, value), computed live. The observation uses the same function.
    /// </summary>
    public const string LabelFunction = """
    (e) => {
      const clean = t => (t || '').replace(/\s+/g, ' ').trim();
      const root = e.getRootNode();
      const editable = e.matches('input,textarea,select,[contenteditable="true"]');
      const referenced = (e.getAttribute('aria-labelledby') || '').split(/\s+/).map(id => (id && root.getElementById?.(id)?.textContent) || '').join(' ');
      return clean(e.getAttribute('aria-label') || referenced || Array.from(e.labels || []).map(l => l.textContent).join(' ') || e.getAttribute('placeholder') || e.getAttribute('title') || e.getAttribute('alt') || (!editable ? e.innerText : '') || e.getAttribute('name') || e.getAttribute('value') || '').slice(0, 160);
    }
    """;

    /// <summary>[the label stored when observed, the label computed now] of the one observed element, or null when it is gone or not unique.</summary>
    public const string LabelOf = "(selector) => { const f = (" + Find + ")(selector); return f ? [f[0].getAttribute('data-aw-ai-label') || '', (" + LabelFunction + ")(f[0])] : null; }";

    /// <summary>Brings the element into view.</summary>
    public const string ScrollTo = "(selector) => { const f = (" + Find + ")(selector); if (f) f[0].scrollIntoView({ block: 'center', inline: 'nearest' }); }";

    /// <summary>The page's visible text with what its open shadow roots render (the runtime's purchase check reads it).</summary>
    public const string PageText = """
    () => {
      const clean = t => (t || '').replace(/\s+/g, ' ').trim();
      let text = clean(document.body?.innerText || '');
      const walk = root => { for (const h of root.querySelectorAll('*')) if (h.shadowRoot) {
        const t = clean(Array.from(h.shadowRoot.children).filter(c => !['STYLE', 'SCRIPT', 'TEMPLATE', 'LINK'].includes(c.tagName)).map(c => c.innerText || '').join(' '));
        if (t && !text.includes(t)) text += ' ' + t;
        walk(h.shadowRoot); } };
      walk(document);
      return text.slice(0, 50000);
    }
    """;

    /// <summary>Scrolls the page by about a screen (direction ±1).</summary>
    public const string ScrollBy = "(direction) => window.scrollBy(0, direction * Math.round(window.innerHeight * 0.8))";

    /// <summary>Marks the file input at (or inside / labelled by) the element with a token; false when there is none.</summary>
    public const string MarkFileInput = """
    (selector, token) => {
      const f = (FIND)(selector); if (!f) return false; const e = f[0];
      const input = e.matches('input[type=file]') ? e : e.querySelector('input[type=file]') || (e.htmlFor && e.getRootNode().getElementById?.(e.htmlFor)) || e.closest('label')?.querySelector('input[type=file]') || null;
      if (!input || !input.matches('input[type=file]')) return false;
      input.setAttribute('data-aw-ai-file', token); return true;
    }
    """;

    public static string MarkFileInputScript => MarkFileInput.Replace("FIND", Find, StringComparison.Ordinal);

    /// <summary>Records trusted input by the person (pointer, keys, wheel) while AI is not acting.</summary>
    public const string Watch = """
    () => { if (window.__awAiWatch) return; window.__awAiWatch = 1;
      for (const t of ['pointerdown', 'keydown', 'wheel']) addEventListener(t, e => { if (!window.__awAiActing && e.isTrusted) window.__awUserActed = Date.now(); }, true); }
    """;

    /// <summary>The purple highlight overlay around elements (keys, label, milliseconds).</summary>
    public const string Highlight = """
    (keys, label, ms) => {
      const find = FIND;
      for (const key of keys) {
        const found = find(key); if (!found) continue;
        const [e, dx, dy] = found; e.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        const b = e.getBoundingClientRect(), o = document.createElement('div');
        o.setAttribute('data-aw-ai-overlay', '1');
        o.style.cssText = `position:fixed;left:${b.left + dx - 4}px;top:${b.top + dy - 4}px;width:${b.width + 8}px;height:${b.height + 8}px;border:3px solid #3B8FEA;border-radius:8px;box-shadow:0 0 0 4px rgba(139,92,246,.25),0 0 18px rgba(139,92,246,.55);z-index:2147483647;pointer-events:none;transition:opacity .3s`;
        const tag = document.createElement('div'); tag.textContent = '✦ ' + label;
        tag.style.cssText = 'position:absolute;top:-22px;left:-3px;background:#3B8FEA;color:#fff;font:600 11px Segoe UI,sans-serif;padding:2px 7px;border-radius:6px;white-space:nowrap';
        o.appendChild(tag); document.documentElement.appendChild(o);
        setTimeout(() => { o.style.opacity = '0'; setTimeout(() => o.remove(), 350); }, ms);
      }
    }
    """;

    public static string HighlightScript => Highlight.Replace("FIND", Find, StringComparison.Ordinal);

    /// <summary>
    /// The page as AI Mode sees it: actionable elements (role, accessible name, value where permitted, position,
    /// frame), visible text, headings, messages and errors, dialogs, selection. Same-origin frames and open shadow roots
    /// are included; frames of other websites are listed as not readable. Passwords, hidden and card fields are left
    /// out; typed values are reported only as "(filled)" for sensitive-looking fields.
    /// </summary>
    public static readonly string Observation = ObservationTemplate.Replace("LABEL_FUNCTION", LabelFunction, StringComparison.Ordinal).Replace("ROLE_FUNCTION", RoleFunction, StringComparison.Ordinal).Replace("CONTEXT_FUNCTION", ContextFunction, StringComparison.Ordinal);

    /// <summary>
    /// The text of the form or row that contains an element (form, table row, list item, row, article, fieldset), for
    /// telling two same-named controls apart ("Delete" of draft A vs draft B). Takes a cache map; returns (e) => text.
    /// </summary>
    public const string ContextFunction = """
    (cache) => (e) => {
      const box = e.closest('form,tr,li,[role="row"],[role="listitem"],article,fieldset');
      if (!box) return '';
      if (!cache.has(box)) cache.set(box, (box.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 300));
      return cache.get(box);
    }
    """;

    /// <summary>The role AI Mode shows for an element (the observation uses the same function).</summary>
    public const string RoleFunction = """
    (e) => {
      const type = (e.getAttribute('type') || '').toLowerCase();
      const editable = e.matches('textarea,[contenteditable="true"]') || (e.localName === 'input' && !['checkbox', 'radio', 'button', 'submit', 'reset', 'image', 'range', 'color', 'file'].includes(type));
      const checkable = type === 'checkbox' || type === 'radio' || ['checkbox', 'radio', 'switch'].includes(e.getAttribute('role'));
      return e.getAttribute('role') || (e.localName === 'a' ? 'link' : e.localName === 'select' ? 'listbox' : type === 'file' ? 'file' : checkable ? type : editable ? 'textbox' : e.localName === 'button' || type === 'submit' ? 'button' : e.localName);
    }
    """;

    /// <summary>
    /// The element observed for <c>selector</c> is gone because the page re-rendered it (keyed elements of the page itself
    /// only: no frame, no shadow root). It is replaced only by the ONE visible element of the page with the same role and
    /// the same accessible name computed now, carrying no other observed key; that element gets a new key (key + "r").
    /// Returns {status: 'same'} (still there), {status: 'reresolved', selector}, or {status: 'ambiguous', count}.
    /// </summary>
    public static readonly string Reresolve = """
    (selector, role, label, key) => {
      if ((FIND)(selector)) return { status: 'same' };
      // What the observation saw for this key (gone if the page removed AutoWeaver's map: then no replacement).
      const seen = window.__awAiInfo && window.__awAiInfo.get(key);
      if (!seen || seen.role !== role || seen.label !== label) return { status: 'unknown' };
      if (seen.count !== 1) return { status: 'ambiguous', count: seen.count };
      const visible = e => { const b = e.getBoundingClientRect(), s = getComputedStyle(e); return b.width > 0 && b.height > 0 && s.display !== 'none' && s.visibility !== 'hidden' && !e.closest('[inert],[aria-hidden="true"]'); };
      const contextOf = (CONTEXT_FUNCTION)(new Map());
      const matches = Array.from(document.querySelectorAll('CANDIDATES')).filter(e => visible(e) && (ROLE_FUNCTION)(e) === role && (LABEL_FUNCTION)(e) === label
        && e.localName === seen.tag && (e.getAttribute('type') || '').toLowerCase() === seen.type && (e.getAttribute('href') || '') === seen.href && contextOf(e) === seen.ctx);
      if (matches.length !== 1 || matches[0].hasAttribute('data-aw-ai')) return { status: 'ambiguous', count: matches.length };
      const e = matches[0], k = key + 'r';
      e.setAttribute('data-aw-ai', k); e.setAttribute('data-aw-ai-label', label);
      try { window.__awAiRefs?.set(k, new WeakRef(e)); window.__awAiInfo?.set(k, seen); } catch (_) {}
      return { status: 'reresolved', selector: '[data-aw-ai="' + k + '"]' };
    }
    """.Replace("FIND", Find, StringComparison.Ordinal).Replace("ROLE_FUNCTION", RoleFunction, StringComparison.Ordinal).Replace("LABEL_FUNCTION", LabelFunction, StringComparison.Ordinal)
        .Replace("CANDIDATES", CANDIDATES_JS, StringComparison.Ordinal).Replace("CONTEXT_FUNCTION", ContextFunction, StringComparison.Ordinal);

    /// <summary>
    /// The label AI Mode gives a step the person approved or that is consequential (consent was asked, the model said so,
    /// or the runtime classified it so). Such a click is never redirected to another element: if its control was
    /// replaced, nothing is pressed (ControlNotPressedException) and the agent observes and asks again.
    /// </summary>
    public const string ApprovedStepLabel = AiModeStepLabels.Approved;

    /// <summary>A click may be redirected to a re-rendered copy of its control only when it was not approved or consequential.</summary>
    public static bool MayReresolve(AutoWeaver.Models.WorkflowStep step) => step.Label == "AI Mode";

    /// <summary>The failure for an approved click whose control was replaced before the press (nothing was pressed).</summary>
    public static ControlNotPressedException ApprovedControlReplaced() =>
        new(new InvalidOperationException("the approved control was replaced by the page before the click, so it was not pressed; observe the page again (the approval will be asked again)"));

    private const string CANDIDATES_JS = "a[href],button,input,textarea,select,summary,[role=\"button\"],[role=\"link\"],[role=\"checkbox\"],[role=\"radio\"],[role=\"combobox\"],[role=\"option\"],[role=\"tab\"],[role=\"menuitem\"],[role=\"switch\"],[role=\"searchbox\"],[contenteditable=\"true\"],[onclick]";

    private const string ObservationTemplate = """
    (version, exclude) => {
      const clean = t => (t || '').replace(/\s+/g, ' ').trim();
      const result = { Elements: [], Text: '', Headings: [], Messages: [], Dialogs: [], Frames: [], Selection: clean(String(getSelection() || '')).slice(0, 1000) };
      // [root (a document or an open shadow root), frame chain, frame name, x offset, y offset, shadow-host prefix]
      const docs = [[document, [], '', 0, 0, '']];
      let n = 0, frameIndex = 0, hostIndex = 0;
      // The observed elements themselves (weakly held): an action's key must still name the element observed.
      const refs = new Map(); try { window.__awAiRefs = refs; } catch (_) {}
      const info = new Map(); try { window.__awAiInfo = info; } catch (_) {}
      const contexts = new Map();
      const contextOf = (CONTEXT_FUNCTION)(contexts);
      const shadowText = [];
      const listed = [];   // [element entry, element]: the form facts are added once every control is listed
      while (docs.length && result.Elements.length < 220) {
        const [doc, chain, frameName, ox, oy, prefix] = docs.shift();
        const isDocument = doc.nodeType === 9;
        const owner = isDocument ? doc : doc.ownerDocument;
        const win = owner.defaultView;
        for (const old of doc.querySelectorAll('[data-aw-ai],[data-aw-ai-host]')) { old.removeAttribute('data-aw-ai'); old.removeAttribute('data-aw-ai-host'); }
        const excluded = []; for (const s of exclude || []) { try { excluded.push(...doc.querySelectorAll(s)); } catch (_) {} }
        const isExcluded = e => excluded.some(x => x === e || x.contains(e));
        const visible = e => { const b = e.getBoundingClientRect(), s = win.getComputedStyle(e); return b.width > 0 && b.height > 0 && s.display !== 'none' && s.visibility !== 'hidden' && !e.closest('[inert],[aria-hidden="true"]'); };
        const labelOf = LABEL_FUNCTION;
        for (const fr of doc.querySelectorAll('iframe,frame')) {
          const b = fr.getBoundingClientRect(); if (b.width < 2 || b.height < 2) continue;
          let inner = null; try { inner = fr.contentDocument; } catch (_) {}
          const name = clean(fr.getAttribute('title') || fr.getAttribute('name') || fr.getAttribute('src') || 'frame').slice(0, 100);
          if (!inner) { result.Frames.push(name + ' (another website: not readable)'); continue; }
          const tag = version + '-f' + (frameIndex++); fr.setAttribute('data-aw-ai-frame', tag);
          result.Frames.push(name); docs.push([inner, chain.concat(['[data-aw-ai-frame="' + tag + '"]']), name, ox + b.left, oy + b.top, '']);
        }
        for (const h of doc.querySelectorAll('*')) {
          if (!h.shadowRoot || isExcluded(h)) continue;
          const tag = version + '-h' + (hostIndex++); h.setAttribute('data-aw-ai-host', tag);
          docs.push([h.shadowRoot, chain, frameName, ox, oy, prefix + '[data-aw-ai-host="' + tag + '"] >>> ']);
        }
        for (const e of doc.querySelectorAll('a[href],button,input,textarea,select,summary,[role="button"],[role="link"],[role="checkbox"],[role="radio"],[role="combobox"],[role="option"],[role="tab"],[role="menuitem"],[role="switch"],[role="searchbox"],[contenteditable="true"],[onclick]')) {
          if (!visible(e) || isExcluded(e)) continue;
          const type = (e.getAttribute('type') || '').toLowerCase();
          if (['password', 'hidden'].includes(type)) continue;
          const auto = (e.getAttribute('autocomplete') || '').toLowerCase();
          if (auto.startsWith('cc-') || auto === 'one-time-code' || auto.includes('password')) continue;
          const editable = e.matches('textarea,[contenteditable="true"]') || (e.localName === 'input' && !['checkbox', 'radio', 'button', 'submit', 'reset', 'image', 'range', 'color', 'file'].includes(type));
          const checkable = type === 'checkbox' || type === 'radio' || ['checkbox', 'radio', 'switch'].includes(e.getAttribute('role'));
          const id = 'E' + String(++n).padStart(3, '0'), key = version + '-' + id, label = labelOf(e);
          e.setAttribute('data-aw-ai', key); e.setAttribute('data-aw-ai-label', label); refs.set(key, new WeakRef(e));
          info.set(key, { role: (ROLE_FUNCTION)(e), label, tag: e.localName, type, href: e.getAttribute('href') || '', ctx: contextOf(e) });
          const b = e.getBoundingClientRect();
          const sensitive = /card|cvv|cvc|iban|account|ssn|passport|secret|token|pin\b/i.test(label + ' ' + (e.getAttribute('name') || ''));
          let href = ''; if (e.localName === 'a') { try { const u = new URL(e.href, owner.baseURI); href = u.origin + u.pathname; } catch (_) {} }
          result.Elements.push({
            Id: id, Key: prefix + '[data-aw-ai="' + key + '"]', Tag: e.localName, Type: type, Label: label, Href: href, Frame: frameName, FrameChain: chain,
            Role: (ROLE_FUNCTION)(e),
            Value: e.localName === 'select' ? clean(e.selectedOptions?.[0]?.label || '') : editable ? (sensitive && (e.value || '').length ? '(filled)' : String(e.value ?? e.innerText ?? '').slice(0, 120)) : '',
            Required: e.required === true || e.getAttribute('aria-required') === 'true',
            Checked: checkable ? (e.checked === true || e.getAttribute('aria-checked') === 'true') : null,
            Disabled: !!e.disabled || e.getAttribute('aria-disabled') === 'true', Editable: editable,
            InView: b.bottom > 0 && b.top < win.innerHeight,
            Options: e.localName === 'select' ? Array.from(e.options).slice(0, 60).map(o => clean(o.label).slice(0, 80)) : [],
            Box: [Math.round(b.left + ox), Math.round(b.top + oy), Math.round(b.width), Math.round(b.height)],
            Form: '', FormMethod: '', FormAction: '', FormHidden: [], FormUnlistedFields: 0,
          });
          listed.push([result.Elements[result.Elements.length - 1], e]);
          if (result.Elements.length >= 220) break;
        }
        if (!chain.length && isDocument) {
          const hidden = excluded.map(e => [e, e.style.display]); hidden.forEach(([e]) => e.style.display = 'none');
          result.Text = clean(doc.body?.innerText || '').slice(0, 20000);
          hidden.forEach(([e, d]) => { e.style.display = d; });
        }
        // The page's text leaves out what open shadow roots render: it is added from each one (the page's, not frames').
        if (!chain.length && !isDocument) {
          const t = clean(Array.from(doc.children).filter(c => !['STYLE', 'SCRIPT', 'TEMPLATE', 'LINK'].includes(c.tagName) && !isExcluded(c)).map(c => c.innerText || '').join(' '));
          if (t && !result.Text.includes(t)) shadowText.push(t);
        }
        result.Headings.push(...Array.from(doc.querySelectorAll('h1,h2,h3')).filter(visible).map(h => clean(h.innerText).slice(0, 120)).slice(0, 20));
        result.Messages.push(...Array.from(doc.querySelectorAll('[role="alert"],[aria-live="assertive"],[aria-live="polite"],.error,.alert,.warning')).filter(visible).map(m => clean(m.innerText).slice(0, 240)).filter(Boolean).slice(0, 10));
        result.Messages.push(...Array.from(doc.querySelectorAll('input:invalid,textarea:invalid,select:invalid')).filter(visible).map(i => clean(labelOf(i) + ': ' + i.validationMessage).slice(0, 200)).slice(0, 10));
        result.Dialogs.push(...Array.from(doc.querySelectorAll('[role="dialog"],[role="alertdialog"],dialog[open]')).filter(visible).map(d => clean(d.getAttribute('aria-label') || d.querySelector('h1,h2,h3')?.innerText || d.innerText).slice(0, 160)).slice(0, 5));
      }
      // How many observed elements share each role and name: a replacement is accepted only for a unique one.
      const named = new Map(); for (const v of info.values()) { const k = v.role + '\u0001' + v.label; named.set(k, (named.get(k) || 0) + 1); }
      for (const v of info.values()) v.count = named.get(v.role + '\u0001' + v.label);
      if (shadowText.length) result.Text = (result.Text + ' ' + shadowText.join(' ')).trim().slice(0, 20000);
      // The form each listed control submits (its form= attribute included): computed once per form, then shared.
      // Hidden inputs: names only (never values); unlisted: visible fields of the form the observation does not list.
      const listedSet = new Set(listed.map(([, e]) => e));
      const forms = new Map(); let formIndex = 0;
      const shown = x => { try { const b = x.getBoundingClientRect(), st = x.ownerDocument.defaultView.getComputedStyle(x); return b.width > 0 && b.height > 0 && st.display !== 'none' && st.visibility !== 'hidden'; } catch (_) { return false; } };
      for (const [entry, e] of listed) {
        const form = e.form && e.form.elements ? e.form : null;
        if (!form) continue;
        let facts = forms.get(form);
        if (!facts) {
          const fields = Array.from(form.elements || []);
          facts = {
            id: version + '-F' + (formIndex++),
            method: (form.method || '').toLowerCase(),
            action: form.action || '',
            hidden: fields.filter(x => (x.type || '').toLowerCase() === 'hidden' && x.name).map(x => String(x.name).slice(0, 80)).slice(0, 20),
            unlisted: fields.filter(x => x.matches('input,select,textarea') && !['hidden', 'submit', 'button', 'reset', 'image'].includes((x.type || '').toLowerCase()) && !listedSet.has(x) && shown(x)).length,
          };
          forms.set(form, facts);
        }
        // A submit button's own formmethod / formaction win over the form's.
        const submit = e.matches('button,input[type="submit" i],input[type="image" i]');
        entry.Form = facts.id;
        entry.FormMethod = submit && e.hasAttribute('formmethod') ? (e.formMethod || '').toLowerCase() : facts.method;
        entry.FormAction = submit && e.hasAttribute('formaction') ? (e.formAction || '') : facts.action;
        entry.FormHidden = facts.hidden;
        entry.FormUnlistedFields = facts.unlisted;
      }
      result.Messages = [...new Set(result.Messages)];
      return result;
    }
    """;
}
