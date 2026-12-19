(() => {
  'use strict';
  // The top-level document has the recorder; so has every SAME-ORIGIN frame inside it. A frame's recorder relays
  // to the top document and tags what it sends with the chain of frame selectors (outermost first), so a step is never
  // flattened into a selector for the wrong document. Frames from another website are not entered (the browser
  // forbids it); the Background engine handles those.
  const isTop = window === window.top;
  if (!isTop) { try { void window.top.document; } catch (_) { return; } }
  if (window.__autoweaver) return;

  // The host replaces this with a random per-session channel; a page script cannot read it (it lives in this closure)
  // or intercept it: postMessage is captured here, at document creation, before any page script can wrap it.
  const channel = 'autoweaver-recorder';
  const hostPost = (() => { try { const w = window.chrome.webview, f = w.postMessage; return m => f.call(w, m); } catch (_) { return null; } })();
  // Network & Console Intelligence: the page's uncaught script errors and unhandled promise rejections, reported on
  // this private channel. Listening (capture phase) changes nothing on the page and does not touch its console.
  if (hostPost) {
    let errorReports = 0;
    const reportError = (kind, text, where) => {
      if (errorReports++ >= 50) return;
      try { hostPost({ channel, type: 'pageError', kind, text: String(text).slice(0, 2000), where: String(where || '').slice(0, 500) }); } catch (_) {}
    };
    window.addEventListener('error', e => { if (e instanceof ErrorEvent) reportError('exception', e.message, (e.filename || '') + (e.lineno ? ':' + e.lineno + ':' + e.colno : '')); }, true);
    window.addEventListener('unhandledrejection', e => {
      let text;
      try { const r = e.reason; text = r instanceof Error ? r.name + ': ' + r.message : typeof r === 'string' ? r : Object.prototype.toString.call(r); } catch (_) { text = 'unknown reason'; }
      reportError('rejection', text, '');
    }, true);
  }
  let recording = false, inspecting = false, pendingFill = null, pendingScroll = null;
  let fillTimer = 0, scrollTimer = 0, hoverTimer = 0, lastTime = performance.now();
  let lastKeyTime = 0, pointerPath = [], pointerStarted = performance.now(), lastSample = 0;
  let lastHoverSelector = '', overlay = null, inspectorTarget = null;
  let scrollGesture = null, dragGesture = null;
  let apiContextElement = null, apiContextId = 0, apiContextTime = 0, apiContextTakenId = 0;
  let questionContext = null, questionContextId = 0;
  // One spell of typing is one step. pendingFillMeta describes the buffered fill,
  // lastFill is the field of the most recent step when that step was a fill, and
  // recordedFills remembers what each field's recorded step already says.
  let pendingFillMeta = null, lastFill = null, recordedFills = new WeakMap();
  let pendingMultilineEnter = null;
  const secretToken = '\u0000secret';
  const fillToken = element => String((element.isContentEditable ? element.innerText : element.value) ?? '');
  // The chain of frame selectors from the top document down to this frame (null when it cannot be described).
  const frameChain = () => {
    if (isTop) return [];
    const chain = [];
    for (let w = window; w !== window.top; w = w.parent) {
      let parentAw, element;
      try { parentAw = w.parent.__autoweaver; element = w.frameElement; } catch (_) { return null; }
      if (!parentAw || !element) return null;
      chain.unshift(parentAw.selectorFor(element));
    }
    return chain.length > 5 ? null : chain;
  };
  const pageUrl = () => { try { return isTop ? location.href : window.top.location.href; } catch (_) { return location.href; } };
  // Recording integrity (0.20.0): every message leaves through the top document, which numbers it (this document's
  // random id + a sequence number), so the host can see a lost or repeated message, and measures each step's delay on
  // one clock for the top document and all of its frames.
  const docId = isTop ? Array.from(crypto.getRandomValues(new Uint32Array(2)), n => n.toString(36)).join('') : '';
  let messageSeq = 0, stepClock = performance.now();
  const stamp = message => {
    message.doc = docId; message.seq = ++messageSeq; message.at = Math.round(performance.timeOrigin + performance.now());
    if (message.type === 'step' && message.step) {
      const now = performance.now();
      message.step.delayMs = Math.max(0, Math.min(3600000, Math.round(now - stepClock)));
      stepClock = now;
    }
    return message;
  };
  const send = payload => {
    if (!isTop) {
      const frames = frameChain();
      if (!frames) {
        // Never silent: the host is told that an action inside a frame could not be recorded.
        try { window.top.__autoweaverRelay?.({ channel, type: 'diagnostic', level: 'dropped', event: payload.type === 'step' ? payload.step?.kind || 'step' : payload.type, message: 'An action inside a frame was not recorded: the frame could not be located from the top page.' }); } catch (_) { }
        return;
      }
      if (payload.target) payload.target.frames = frames;
      try { window.top.__autoweaverRelay?.({ channel, ...payload, frames }); } catch (_) { /* top document gone */ }
      return;
    }
    try { hostPost?.(stamp({ channel, ...payload })); } catch (_) { /* no native host */ }
  };
  // Only this session's own messages are relayed (a page script that calls the relay cannot post through it).
  if (isTop) Object.defineProperty(window, '__autoweaverRelay', { value: message => { try { if (message?.channel === channel) hostPost?.(stamp(message)); } catch (_) { } }, writable: false, configurable: false });
  // A recording listener that fails must say so instead of losing the action; listeners are also timed (recorderStats).
  const recorderStats = {};
  const diagnose = (level, event, message) => { try { send({ type: 'diagnostic', level, event, message: String(message || '').slice(0, 300) }); } catch (_) { } };
  const guard = (name, handler) => function (event) {
    const started = performance.now();
    try { return handler.call(this, event); }
    catch (error) { if (recording) diagnose('error', name, 'The ' + name + ' could not be recorded: ' + (error?.message || error)); }
    finally {
      if (recording) {
        const ms = performance.now() - started, entry = recorderStats[name] ||= { count: 0, totalMs: 0, maxMs: 0 };
        entry.count++; entry.totalMs += ms; if (ms > entry.maxMs) entry.maxMs = ms;
      }
    }
  };
  // Recording and inspecting reach every same-origin frame, including frames that load later.
  const eachFrame = action => {
    const visit = w => { for (let i = 0; i < w.frames.length; i++) { try { const child = w.frames[i]; if (child.__autoweaver) action(child.__autoweaver); visit(child); } catch (_) { /* another website's frame */ } } };
    visit(window);
  };
  document.addEventListener('keydown', event => {
    if (event.isTrusted && event.ctrlKey && !event.altKey && !event.shiftKey && event.code === 'Space') {
      event.preventDefault(); event.stopImmediatePropagation();
      if (!event.repeat) send({type:'pauseShortcut'});
    }
  }, true);
  // When the user last touched this page. A run paused for repair must not resume in the middle of a gesture.
  let lastUserInput = performance.now();
  const noteUserInput = event => { if (event.isTrusted) lastUserInput = performance.now(); };
  for (const type of ['pointerdown', 'pointerup', 'keydown', 'input', 'wheel', 'touchstart'])
    document.addEventListener(type, noteUserInput, { capture: true, passive: true });
  // A drag in progress is activity too; plain pointer travel is not.
  document.addEventListener('pointermove', event => { if (event.isTrusted && event.buttons) lastUserInput = performance.now(); }, { capture: true, passive: true });
  const clean = value => String(value || '').replace(/\s+/g, ' ').trim();
  const quote = value => '"' + String(value).replace(/\\/g, '\\\\').replace(/"/g, '\\"').replace(/>/g, '\\3e ').replace(/[\n\r\f]/g, c => '\\' + c.charCodeAt(0).toString(16) + ' ') + '"';
  const isOwn = element => element?.getRootNode?.() === overlay?.root || element === overlay?.host;
  const eventTarget = event => event.composedPath().find(node => node instanceof Element && !isOwn(node));
  const interactive = element => element?.closest?.('button,a,input,textarea,select,label,summary,[role="button"],[role="link"],[role="checkbox"],[role="radio"],[role="switch"],[role="tab"],[role="menuitem"],[role="menuitemcheckbox"],[role="menuitemradio"],[role="option"],[role="treeitem"],[role="combobox"],[role="slider"],[role="spinbutton"],[aria-haspopup],[data-autoweaver-hover],[contenteditable="true"],[tabindex]') || element;
  const actionableSelector = 'a,button,label,summary,[role="button"],[role="link"],[role="menuitem"],[role="tab"],[role="option"],[role="checkbox"],[role="radio"],[role="switch"],[role="treeitem"],[tabindex]:not([tabindex="-1"]),input[type="button"],input[type="submit"],input[type="reset"]';

  function splitSelector(selector) {
    const parts = [];
    let start = 0, quoted = '', escaped = false;
    for (let i = 0; i < selector.length; i++) {
      const character = selector[i];
      if (escaped) { escaped = false; continue; }
      if (character === '\\') { escaped = true; continue; }
      if (quoted) { if (character === quoted) quoted = ''; continue; }
      if (character === '"' || character === "'") { quoted = character; continue; }
      if (selector.slice(i, i + 5) === ' >>> ') { parts.push(selector.slice(start, i)); start = i + 5; i += 4; }
    }
    parts.push(selector.slice(start));
    return parts;
  }

  function exactControlText(element) {
    return clean(element instanceof HTMLInputElement ? element.value : element.innerText || element.textContent);
  }

  function roleOf(element) {
    return __autoweaverAccessibility.getRole(element) || '';
  }

  function controlName(element) {
    return clean(__autoweaverAccessibility.computeAccessibleName(element));
  }

  function disabledForInput(element) {
    for (let node = element; node; node = node.assignedSlot || node.parentElement || node.getRootNode()?.host) {
      if (node.hasAttribute('inert') || node.getAttribute('aria-disabled') === 'true') return true;
      // :disabled already handles fieldset inheritance and its first-legend exception.
      // Descendant text inside a disabled button also needs to inherit that state.
      if (node.matches(':disabled') && (node === element || node.localName !== 'fieldset')) return true;
    }
    return false;
  }

  // Element identity (Services/TargetMatch.cs): the item= selector part and multi-signal matching. The host puts the
  // engine in place of the placeholder; the same engine runs in the Background engine.
  const targetEngine = /*autoweaver:target-match*/null;
  const targets = targetEngine ? targetEngine() : null;

  function queryPart(root, part) {
    if (part.startsWith('item=')) {
      if (!targets) throw new Error('Item selectors need the target engine.');
      return targets.itemQuery(root, targets.parseItem(part)).filter(element => !isOwn(element));
    }
    if (part.startsWith('role=')) {
      const match = /^role=([a-z][a-z0-9-]*)\[name=(.+)\]$/.exec(part);
      if (!match) throw new Error('Invalid role selector.');
      const name = JSON.parse(match[2]);
      if (typeof name !== 'string') throw new Error('Invalid role name.');
      return Array.from(root.querySelectorAll('*')).filter(element => !isOwn(element) && roleOf(element) === match[1]
        && !__autoweaverAccessibility.isInaccessible(element) && controlName(element) === clean(name));
    }
    if (!part.startsWith('text=')) return Array.from(root.querySelectorAll(part));
    const requested = JSON.parse(part.slice(5));
    if (typeof requested !== 'string' || !clean(requested)) throw new Error('Invalid exact text selector.');
    const matches = Array.from(root.querySelectorAll('*')).filter(element => !element.matches('script,style,noscript,template,head,meta,title,link') && !isOwn(element) && !sensitive(element)
      && (!(element instanceof HTMLInputElement) || ['button', 'submit', 'reset'].includes(element.type)) && exactControlText(element) === clean(requested));
    // Match innermost exact text, as Playwright does. Separate equal-text
    // elements remain ambiguous instead of silently selecting the first one.
    return matches.filter(element => !matches.some(other => other !== element && element.contains(other)));
  }

  // Several matches where exactly one is rendered (a collapsed mobile menu next to the desktop one, say):
  // the rendered one is meant, as nobody can use a hidden element. Otherwise all matches are returned
  // and callers treat them as ambiguous. lastHiddenDuplicates tells the app this choice was made.
  let lastHiddenDuplicates = false;
  // The same test as Patchright's visibility (the Background engine's hidden-duplicate rule): a box with an area, and
  // not display:none or visibility:hidden. A zero-size element is not "the shown one".
  function rendered(element) {
    if (typeof element.checkVisibility === 'function' && !element.checkVisibility({ visibilityProperty: true })) return false;
    const r = element.getBoundingClientRect();
    return r.width > 0 && r.height > 0;
  }
  function preferRendered(nodes) {
    if (nodes.length < 2) return nodes;
    const shown = nodes.filter(rendered);
    if (shown.length !== 1) return nodes;
    lastHiddenDuplicates = true;
    return shown;
  }

  function queryAll(selector) {
    lastHiddenDuplicates = false;
    if (!selector || typeof selector !== 'string') return [];
    try {
      let roots = [document];
      const pieces = splitSelector(selector);
      const syntaxRoot = document.createDocumentFragment();
      for (const piece of pieces) queryPart(syntaxRoot, piece);
      for (let i = 0; i < pieces.length; i++) {
        const nodes = roots.flatMap(root => queryPart(root, pieces[i]));
        if (i === pieces.length - 1) return preferRendered(nodes);
        roots = nodes.map(node => node.shadowRoot).filter(Boolean);
      }
    } catch (_) { throw new Error('Invalid selector.'); }
    return [];
  }

  function safeQuery(selector) {
    try { return { elements: queryAll(selector), error: '' }; }
    catch (_) { return { elements: [], error: 'Invalid selector.' }; }
  }

  function stableId(id) {
    return !!id && !/^(?:_r_|:r|mount_|u_\d+_|jsc_c_|react-|radix-|headlessui-|rc_select_|mui-|chakra-|auto[-_]?\d|ember\d|ext-gen\d)/i.test(id)
      && !/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i.test(id)
      && !/^[0-9a-f]{8,}$/i.test(id) && !/(?:^|[-_])\d{6,}$/.test(id)
      && !/^(?=.*[a-z])(?=.*[A-Z])(?=.*\d)[A-Za-z0-9_-]{12,}$/.test(id);
  }

  function stableCandidates(element) {
    const tag = element.localName;
    const candidates = [];
    for (const attr of ['data-testid', 'data-test', 'data-qa', 'name']) {
      const value = element.getAttribute(attr);
      if (value) candidates.push(`${tag}[${attr}=${quote(value)}]`);
    }
    const href = element.matches('a[href]') ? element.getAttribute('href') : '';
    // A link whose address carries record numbers, query values or tokens changes between visits (and may identify a
    // different record next time): it is found by its role and name instead, and the browser follows whatever address
    // the page offers then. Only plain, static addresses identify a link.
    const dynamicHref = /[?#]/.test(href) || /\d{3,}/.test(href) || /[A-Za-z0-9_-]{24,}/.test(href);
    if (href && href !== '#' && !/^javascript:/i.test(href) && !dynamicHref) candidates.push(`a[href=${quote(href)}]`);
    if (stableId(element.id)) candidates.push('#' + CSS.escape(element.id));
    // 0.20.6: a radio button or checkbox by its question (name) and answer (value); a label by the control it is for; a
    // group by the stable id of what names it. Each is the element's own, so the same answer text elsewhere never collides.
    const name = element.getAttribute('name'), value = element.getAttribute('value');
    if (element.matches('input[type="radio"],input[type="checkbox"]') && name && value && value.length <= 120 && value !== 'on')
      candidates.push(`input[name=${quote(name)}][value=${quote(value)}]`);
    const forId = tag === 'label' ? element.getAttribute('for') : '';
    if (forId && stableId(forId)) candidates.push(`label[for=${quote(forId)}]`);
    const labelledBy = (element.getAttribute('aria-labelledby') || '').trim();
    if (labelledBy && labelledBy.length <= 120 && labelledBy.split(/\s+/).every(stableId)) candidates.push(`${tag}[aria-labelledby=${quote(labelledBy)}]`);
    for (const attr of ['aria-label', 'placeholder', 'title', 'autocomplete']) {
      const value = element.getAttribute(attr);
      if (value) candidates.push(`${tag}[${attr}=${quote(value)}]`);
    }
    const role = element.getAttribute('role');
    if (role && ['dialog', 'navigation', 'main', 'form', 'banner', 'contentinfo', 'region', 'search', 'listbox'].includes(role)) candidates.push(`[role=${quote(role)}]`);
    return candidates;
  }

  function uniqueStableSelector(element, root) {
    for (const selector of stableCandidates(element)) {
      try { if (root.querySelectorAll(selector).length === 1) return selector; } catch (_) { /* try the next candidate */ }
    }
    return '';
  }

  // Recording (0.20.0): class names that describe what an element is ("close-button"), never generated ones (CSS
  // modules, styled-components, emotion, hashes) or state ("active", "is-open"). A unique tag.class selector is a
  // better identity than the element's position, which silently names another element once the page changes.
  const generatedClass = /^(?:css|sc|jsx|emotion|styled|svelte|jss|makeStyles)-|^_|__[A-Za-z0-9_-]{4,}$|_(?=[A-Za-z]*\d)[A-Za-z0-9]{5}$|\d{3,}|^[a-z]{1,3}[A-Z][A-Za-z]{2,}$|^(?=.*[A-Z])(?=.*\d)/;
  const stateClass = /^(?:active|inactive|selected|current|checked|disabled|enabled|hover|hovered|focus|focused|focus-visible|open|opened|closed|expanded|collapsed|visible|hidden|show|shown|fade|in|out|loading|loaded|ready|dirty|pristine|touched|valid|invalid|error|ng-.*|is-.*|has-.*)$/i;
  function stableClasses(element) {
    return Array.from(element.classList || []).filter(name => name.length >= 3 && name.length <= 40 && /^[A-Za-z][A-Za-z0-9_-]*$/.test(name)
      && !generatedClass.test(name) && !stateClass.test(name)).slice(0, 6);
  }
  function stableClassSelector(element, root) {
    const classes = stableClasses(element);
    if (!classes.length) return '';
    const tag = element.localName;
    const tries = [classes.slice(0, 1), classes.slice(0, 2), classes.slice(0, 3)].filter((set, i) => set.length === i + 1);
    for (const set of tries) {
      const candidate = tag + set.map(name => '.' + CSS.escape(name)).join('');
      try { const found = root.querySelectorAll(candidate); if (found.length === 1 && found[0] === element) return candidate; } catch (_) { return ''; }
    }
    return '';
  }

  // Describing one element asks the same role and text questions twice (its selector, then its alternatives), and each
  // such question looks at every element of the page: the answers are kept while that one description is made.
  let queryMemo = null;
  function memoQuery(root, part) {
    if (!queryMemo) return queryPart(root, part);
    let byRoot = queryMemo.get(root);
    if (!byRoot) queryMemo.set(root, byRoot = new Map());
    if (!byRoot.has(part)) byRoot.set(part, queryPart(root, part));
    return byRoot.get(part);
  }
  function withMemo(run) {
    const outer = queryMemo;
    queryMemo = outer || new Map();
    try { return run(); } finally { queryMemo = outer; }
  }

  function localSelector(element, root) {
    const stable = uniqueStableSelector(element, root);
    if (stable) return stable;
    // 0.20.6: an answer inside a named question (a fieldset with its legend, a radiogroup with its label). Answer texts
    // repeat between questions ("Yes", "Decorations"), and a question shown later (or in another order) makes a role or
    // text that is unique now ambiguous: the answer is named inside its question first, by no position.
    if (targets && !sensitive(element) && targets.groupOf(element)) {
      const scoped = itemIdentity(element, root);
      if (scoped?.spec.within) return scoped.selector;
    }
    const role = roleOf(element), name = sensitive(element) ? '' : controlName(element);
    if (role && name && name.length <= 180) {
      const candidate = 'role=' + role + '[name=' + JSON.stringify(name) + ']';
      if (memoQuery(root, candidate).length === 1) return candidate;
    }
    if (element.matches(actionableSelector) && !element.isContentEditable && !element.matches('textarea,select,input:not([type="button"]):not([type="submit"]):not([type="reset"])') && !sensitive(element)) {
      const text = exactControlText(element);
      if (text && text.length <= 180) {
        const candidate = 'text=' + JSON.stringify(text);
        const matches = memoQuery(root, candidate);
        if (matches.length === 1 && (matches[0] === element || element.contains(matches[0]))) return candidate;
      }
    }
    const byClass = stableClassSelector(element, root);
    if (byClass) return byClass;
    // One of many alike items (a card, a row, a list entry): the item it belongs to and the text that tells the items
    // apart identify it, wherever the item is now. Position is the last resort.
    const item = itemIdentity(element, root);
    if (item) return item.selector;
    return structuralSelector(element, root);
  }

  // A CSS-only selector (never role=, text= or item=), for the parts of an item identity.
  function cssSelector(element, root) {
    return uniqueStableSelector(element, root) || stableClassSelector(element, root) || structuralSelector(element, root);
  }

  // Item identity (0.20.4). The nearest repeated container around the element (siblings of the same tag: cards, rows,
  // list entries), the text inside it that is unique among those containers (a heading, a title, a link, a short caption,
  // or the container's own text), and the element's place inside it. Written as the item= selector part
  // (Services/TargetMatch.cs), which both engines resolve the same way. Null when no such identity exists.
  // 0.20.6: a legend (a question's text) is as steady a name as a heading; so is an element whose class says it holds a
  // question's text (question-text, questionText, cf-question__text).
  const keyGroups = ['h1,h2,h3,h4,h5,h6,[role="heading"],legend', '[class*="title" i],[class*="name" i],[class*="heading" i],[class*="label" i],[class*="question" i][class*="text" i]',
    'a[href],label,strong,b,th,dt,figcaption,caption', 'span,p,td,dd,div,em,small'];
  function relativeSelector(element, container) {
    if (element === container) return '';
    const unique = selector => { try { const found = container.querySelectorAll(selector); return found.length === 1 && found[0] === element; } catch (_) { return false; } };
    const tag = element.localName;
    for (const attr of ['data-testid', 'data-test', 'data-qa', 'name', 'aria-label', 'title', 'placeholder']) {
      const value = element.getAttribute(attr);
      if (value && value.length <= 120 && unique(`${tag}[${attr}=${quote(value)}]`)) return `${tag}[${attr}=${quote(value)}]`;
    }
    for (const name of stableClasses(element)) if (unique(tag + '.' + CSS.escape(name))) return tag + '.' + CSS.escape(name);
    if (unique(tag)) return tag;
    const segments = [];
    for (let node = element; node && node !== container; node = node.parentElement) {
      const siblings = node.parentElement ? Array.from(node.parentElement.children).filter(child => child.localName === node.localName) : [];
      segments.unshift(node.localName + (siblings.length > 1 ? ':nth-of-type(' + (siblings.indexOf(node) + 1) + ')' : ''));
    }
    const path = segments.join(' > ');
    return unique(path) ? path : null;
  }
  // 0.20.6: a description of an element that names no position: its own stable selector, or its tag path up to the nearest
  // ancestor that has one (or, with stop, up to that ancestor, which is left out: a selector relative to it). It matches
  // every element of the same shape: the answer rows of every question, not those of the fifth question on the page.
  function looseSelector(element, root, stop = null) {
    // Asked of the same ancestors at every level of an item search: kept while one description is made.
    const memo = !stop && queryMemo ? (queryMemo.loose ||= new Map()) : null;
    if (memo?.has(element)) return memo.get(element);
    const result = looseSelectorOf(element, root, stop);
    memo?.set(element, result);
    return result;
  }
  function looseSelectorOf(element, root, stop) {
    const segments = [];
    for (let node = element; node instanceof Element && node !== stop; node = node.parentElement) {
      if (!stop) {
        const anchor = uniqueStableSelector(node, root) || stableClassSelector(node, root);
        if (anchor) { segments.unshift(anchor); return segments.join(' > '); }
      }
      segments.unshift(node.localName);
    }
    return segments.join(' > ');
  }

  // The question a choice answer belongs to, as the group part (within) of an item identity: the named group around it
  // (targets.groupOf: a fieldset, radiogroup or group holding radio buttons or checkboxes), the element inside the
  // question that holds its text (the fieldset's legend, or what aria-labelledby names, with the question's container
  // around both), and a selector for such questions that names no position. Its text must be unique among them. An inner
  // group whose text is not (a grid's row inside its question) gives way to the group around it. Null when none.
  function questionScope(element, root) {
    for (let group = targets.groupOf(element), hops = 0; group && hops < 3; group = targets.groupOf(group.el), hops++) {
      const g = group.el;
      let keyElement = null;
      if (g.localName === 'fieldset') keyElement = Array.from(g.children).find(child => child.localName === 'legend') || null;
      if (!keyElement) {
        const ids = (g.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean);
        keyElement = ids.length && root.getElementById ? root.getElementById(ids[0]) : null;
      }
      if (!keyElement || sensitive(keyElement)) continue;
      let container = g;
      for (let i = 0; i < 4 && container && !container.contains(keyElement); i++) container = container.parentElement;
      if (!container || !container.contains(keyElement) || container.localName === 'body' || container.localName === 'html') continue;
      const text = targets.fullText(keyElement);
      if (!text || text.length > 300) continue;
      const keyClass = stableClasses(keyElement)[0];
      const key = keyElement.localName === 'legend' ? 'legend' : keyElement.localName + (/^(?:div|span|p)$/.test(keyElement.localName) && keyClass ? '.' + CSS.escape(keyClass) : '');
      const sets = [];
      if (container === g) sets.push(g.localName === 'fieldset' ? 'fieldset' : '[role=' + quote(g.getAttribute('role')) + ']');
      const containerClass = stableClasses(container)[0];
      if (containerClass) sets.push(container.localName + '.' + CSS.escape(containerClass));
      sets.push(looseSelector(container, root));
      for (const set of sets) {
        let all;
        try { all = Array.from(root.querySelectorAll(set)); } catch (_) { continue; }
        if (!all.includes(container) || all.length > 2000) continue;
        const owners = all.filter(candidate => targets.keyText(candidate, key).includes(text));
        if (owners.length === 1 && owners[0] === container) return { element: container, item: set, key, text };
      }
    }
    return null;
  }

  // Item identity (0.20.4; 0.20.6 adds the question and drops the position). The nearest repeated container around the
  // element (siblings of the same tag: cards, rows, list entries, answers), the text inside it that is unique among those
  // containers, and the element's place inside it. Written as the item= selector part (Services/TargetMatch.cs), which
  // both engines resolve the same way. Null when no such identity exists. Three tries, the first that works:
  // * inside its question (a choice answer in a named group): the answer rows of that question, by the answer's text;
  // * position-free: the alike containers anywhere on the page with the same shape, so a text that repeats in another
  //   question or list is seen as repeated, and the search climbs to a level that does tell them apart;
  // * as in 0.20.5: the alike containers named by their position (the last resort before a plain position).
  function itemIdentity(element, root) {
    if (!targets || !(element instanceof Element) || sensitive(element)) return null;
    const memo = queryMemo ? (queryMemo.items ||= new Map()) : null;
    if (memo?.has(element)) return memo.get(element);
    let found = null;
    try {
      const scope = targets.groupOf(element) ? questionScope(element, root) : null;
      found = (scope && findItem(element, root, 'scoped', scope)) || findItem(element, root, 'loose', null) || findItem(element, root, 'exact', null);
    } catch (_) { found = null; }
    memo?.set(element, found);
    return found;
  }
  function findItem(element, root, mode, scope) {
    let scopes = null;
    if (scope) {
      try { scopes = targets.itemQuery(root, targets.parseItem('item=' + JSON.stringify({ item: scope.item, key: scope.key, text: scope.text, target: '' }))); } catch (_) { return null; }
      if (scopes.length !== 1) return null;
    }
    let node = element;
    for (let depth = 0; depth < 8 && node instanceof Element; depth++, node = node.parentElement) {
      const parent = node.parentElement;
      if (!parent || node.localName === 'body' || node.localName === 'html') return null;
      if (scope && (node === scope.element || !scope.element.contains(node))) return null;
      const tag = node.localName;
      let alike = 0;
      for (const child of parent.children) if (child.localName === tag && ++alike > 1) break;
      if (alike < 2) continue;
      const set = mode === 'scoped' ? (parent === scope.element ? tag : looseSelector(parent, root, scope.element) + ' > ' + tag)
        : (mode === 'loose' ? looseSelector(parent, root) : cssSelector(parent, root)) + ' > ' + tag;
      let containers;
      try { containers = scopes ? Array.from(new Set(scopes.flatMap(s => Array.from(s.querySelectorAll(set))))) : Array.from(root.querySelectorAll(set)); } catch (_) { continue; }
      if (containers.length < 2 || containers.length > 2000 || !containers.includes(node)) continue;
      const target = relativeSelector(element, node);
      if (target === null) continue;
      // Texts are read as replay reads them in both engines (TargetMatch keyText: the whole text, shadow content included).
      const fits = (key, text) => {
        if (!text || text.length > 80) return null;
        let owners = 0;
        for (const container of containers) {
          if (targets.keyText(container, key).includes(text) && ++owners > 1) return null;
        }
        if (owners !== 1) return null;
        const spec = { item: set, key, text, target };
        if (scope) spec.within = { item: scope.item, key: scope.key, text: scope.text };
        const selector = 'item=' + JSON.stringify(spec);
        try { const found = targets.itemQuery(root, targets.parseItem(selector)); return found.length === 1 && found[0] === element ? { selector, spec } : null; } catch (_) { return null; }
      };
      if (element === node) { const own = fits('', targets.fullText(node)); if (own) return own; continue; }
      const ownText = targets.fullText(element);
      // Text that changes by itself between visits (a price, a count, "5 min ago") is a weak identity: every steadier
      // key is tried first, and such text only when nothing else tells the items apart.
      for (const changing of [false, true]) {
        for (const group of keyGroups) {
          for (const key of node.querySelectorAll(group)) {
            if (key === element || key.contains(element) || element.contains(key) || key.matches('input,textarea,select,button') || sensitive(key)) continue;
            if (group.startsWith('span') && key.childElementCount > 0) continue;
            const text = targets.fullText(key);
            if (!text || text === ownText || targets.volatileText(text) !== changing) continue;
            const keyClass = stableClasses(key)[0];
            const found = fits(key.localName + (group.startsWith('span') && keyClass ? '.' + CSS.escape(keyClass) : ''), text);
            if (found) return found;
          }
        }
        // 0.20.6: the element's own steady text tells the items apart (a label that is the whole answer): the item
        // whose such element reads it. Only with a target that names no position.
        if (!changing && target && ownText && !targets.volatileText(ownText) && !/:nth-of-type\(/.test(target)) {
          const own = fits(target, ownText);
          if (own) return own;
        }
      }
    }
    return null;
  }

  function structuralSelector(element, root) {
    // Keep a structural fallback within the closest stable scope, especially
    // dialogs. A changing application mount must not become the selector root.
    const segments = [];
    let node = element;
    while (node && node instanceof Element) {
      let segment = node.localName;
      if (node !== element) {
        const anchor = uniqueStableSelector(node, root);
        if (anchor) { segments.unshift(anchor); return segments.join(' > '); }
      }
      const siblings = node.parentElement ? Array.from(node.parentElement.children).filter(child => child.localName === node.localName) : [];
      if (siblings.length > 1) segment += ':nth-of-type(' + (siblings.indexOf(node) + 1) + ')';
      segments.unshift(segment);
      node = node.parentElement;
    }
    return segments.join(' > ');
  }

  function selectorFor(element) {
    if (!(element instanceof Element) || isOwn(element)) return '';
    const root = element.getRootNode();
    const local = localSelector(element, root);
    return root instanceof ShadowRoot ? selectorFor(root.host) + ' >>> ' + local : local;
  }

  function candidatesFor(element) {
    if (!(element instanceof Element) || isOwn(element)) return [];
    const root = element.getRootNode();
    const prefix = root instanceof ShadowRoot ? selectorFor(root.host) + ' >>> ' : '';
    const primary = selectorFor(element);
    // Only identity-bearing alternatives, never positional CSS or a bare tag.
    // Every candidate must identify the same unique node at recording time.
    const candidates = stableCandidates(element).filter(candidate => !candidate.includes('[autocomplete=') && !candidate.startsWith('[role='));
    const role = roleOf(element), name = sensitive(element) ? '' : controlName(element);
    if (role && name && name.length <= 180) candidates.push('role=' + role + '[name=' + JSON.stringify(name) + ']');
    if (!sensitive(element) && element.matches(actionableSelector) && !element.isContentEditable &&
      !element.matches('textarea,select,input:not([type="button"]):not([type="submit"]):not([type="reset"])')) {
      const text = exactControlText(element);
      if (text && text.length <= 180) candidates.push('text=' + JSON.stringify(text));
    }
    const byClass = stableClassSelector(element, root);
    if (byClass) candidates.push(byClass);
    const item = itemIdentity(element, root);
    if (item) candidates.push(item.selector);
    return Array.from(new Set(candidates)).filter(candidate => {
      try { const matches = memoQuery(root, candidate); return matches.length === 1 && matches[0] === element && prefix + candidate !== primary; }
      catch (_) { return false; }
    }).slice(0, 8).map(candidate => prefix + candidate);
  }

  function chooseSelector(primary, alternatives = []) {
    const initial = safeQuery(primary);
    if (initial.error) return { selector: '', count: 0, error: initial.error };
    if (initial.elements.length > 1) return { selector: '', count: initial.elements.length, error: 'The primary selector matches multiple elements.' };
    if (initial.elements.length === 1) {
      // The recorded element exists but is hidden (a responsive layout shows its twin at this window size): a recorded
      // alternative that names exactly one visible element is used instead. Otherwise the recorded one (it may appear).
      if (rendered(initial.elements[0]) || !alternatives.length) return { selector: primary, count: 1, error: '' };
      let twin = null, twinSelector = '';
      for (const candidate of alternatives) {
        const result = safeQuery(candidate);
        if (result.error || result.elements.length !== 1 || !rendered(result.elements[0])) continue;
        if (twin && twin !== result.elements[0]) { twin = null; break; }
        twin = result.elements[0]; twinSelector ||= candidate;
      }
      return { selector: twin ? twinSelector : primary, count: 1, error: '' };
    }
    let selected = '', element = null;
    for (const candidate of alternatives) {
      const result = safeQuery(candidate);
      if (result.error) return { selector: '', count: 0, error: result.error };
      if (result.elements.length > 1) return { selector: '', count: result.elements.length, error: 'A fallback selector matches multiple elements.' };
      if (result.elements.length === 1) {
        if (element && element !== result.elements[0]) return { selector: '', count: 2, error: 'Fallback selectors disagree about the target. Inspect and retarget this step.' };
        element = result.elements[0]; selected ||= candidate;
      }
    }
    return { selector: selected, count: element ? 1 : 0, error: '' };
  }

  // Replay target lookup (0.20.4): the saved selector and its alternatives first. A positional selector whose element now
  // contradicts what was recorded (another item, other text) does not count. When they find nothing (and score is true)
  // or several elements, the recorded hints are scored (Services/TargetMatch.cs, the same engine as the Background one):
  // only a clear unique winner is used; a tie or a weak best match is reported as ambiguous.
  function findTarget(primary, alternatives = [], hints = null, score = false) {
    const choice = chooseSelector(primary, alternatives);
    if (!choice.error && choice.count === 1 && choice.selector) {
      // An item= selector that still names a position (0.20.5 alike rows in a structure without stable names, such as the
      // fifth question's answers) is checked like a positional one (0.20.6).
      const question = hints?.questionPattern || hints?.group?.name || hints?.regions?.some(r => r.role === 'fieldset' && r.name);
      if (!targets || !(question || choice.selector !== primary || hints?.positional || targets.positionalItem(choice.selector))) return { ...choice, via: 'selector' };
      const element = safeQuery(choice.selector).elements[0];
      const contradiction = element ? targets.contradicts(element, hints) : null;
      if (!contradiction && !hints?.questionPattern) return { ...choice, via: 'selector' };
      if (hints?.questionPattern) score = true; // Even a unique positional selector cannot disambiguate a broad template.
      if (!hints || !score) return { selector: '', count: 0, error: '', via: 'contradicted', reasons: ['the element at the recorded position has ' + contradiction] };
    }
    const ambiguous = choice.count > 1;
    if (choice.error && !ambiguous) return { ...choice, via: 'selector' };
    if (!hints || !targets || !(score || ambiguous)) return { ...choice, error: ambiguous ? choice.error : '', via: 'selector' };
    const match = targets.match(hints);
    if (match.status === 'unique') return { selector: match.selector, count: 1, error: '', via: 'scored', reasons: match.reasons, score: match.score };
    return { selector: '', count: match.status === 'ambiguous' || ambiguous ? 2 : 0, via: 'scored', status: match.status, reasons: match.reasons,
      error: match.status === 'ambiguous' ? 'Several elements fit the recorded target equally well: ' + match.reasons.join('; ') : ambiguous ? choice.error : '' };
  }

  // The element's box in this document (the host adds frame offsets to x and y): for drag and drop points.
  function boxOf(selector) {
    const { elements, error } = safeQuery(selector);
    if (error) return { count: 0, error };
    if (elements.length !== 1) return { count: elements.length };
    const r = elements[0].getBoundingClientRect();
    return { count: 1, x: r.left, y: r.top, width: r.width, height: r.height, draggable: !!elements[0].closest('[draggable="true"]') };
  }

  function labelFor(element) {
    if (!element) return 'Element';
    if (sensitive(element)) return 'Sensitive field';
    const label = element.getAttribute('aria-label') || element.labels?.[0]?.textContent || element.getAttribute('placeholder') || element.getAttribute('title') || (element.matches('input,textarea') ? element.getAttribute('name') || element.id : element.textContent) || element.localName;
    return clean(label).slice(0, 90);
  }

  function sensitive(element) {
    const attributes = ['type', 'autocomplete', 'name', 'id', 'aria-label', 'placeholder'].map(attr => element.getAttribute(attr) || '').join(' ');
    return /password|one-time-code|\botp\b|verification.?code|security.?code|cvv|cvc|cc-number|cc-csc|card.?number|credit.?card|pin.?code/i.test(attributes);
  }

  function variableFor(element) {
    const name = element.getAttribute('name') || element.id || element.getAttribute('autocomplete') || 'password';
    return '{{secret_' + name.replace(/[^a-zA-Z0-9_]/g, '_').slice(0, 60) + '}}';
  }

  // "Auto Group Steps by Page" and "Clean Up Steps": a privacy-safe outline of the page a step acts on. Each mark is a
  // kind letter and a 32-bit hash of a heading, a form field's name/id/label (never its value), a button's caption or a
  // landmark, outside the site's header, navigation and footer; digits are folded so counters and IDs do not matter.
  // The element the step acts on is listed separately (it is left out when pages are compared).
  const fpHash = text => { let h = 0x811c9dc5; for (let i = 0; i < text.length; i++) { h ^= text.charCodeAt(i); h = Math.imul(h, 0x01000193); } return (h >>> 0).toString(16).padStart(8, '0'); };
  const fpText = value => clean(value).toLowerCase().replace(/\d+/g, '#').slice(0, 60);
  const fpChrome = 'header,nav,footer,aside,[role="banner"],[role="navigation"],[role="contentinfo"],[role="complementary"]';
  const fpTextTypes = ['', 'text', 'search', 'email', 'password', 'tel', 'url', 'number'];
  function targetKind(element) {
    if (!(element instanceof Element)) return '';
    const tag = element.localName, type = (element.getAttribute('type') || '').toLowerCase(), role = (element.getAttribute('role') || '').toLowerCase();
    const popup = element.getAttribute('aria-haspopup'), auto = element.getAttribute('aria-autocomplete');
    const pickerHint = /combo|autocomplete|picker|datepick|calendar|typeahead|select2|chosen/i.test((element.getAttribute('class') || '') + ' ' + (element.id || ''));
    if (role === 'combobox' || element.closest('[role="combobox"]') || popup && popup !== 'false' || auto && auto !== 'none' || element.hasAttribute('list') || pickerHint
        || tag === 'input' && (element.readOnly || ['date', 'datetime-local', 'month', 'time', 'week', 'color', 'range', 'file'].includes(type))) return 'picker';
    if (tag === 'input' && ['submit', 'image'].includes(type) || tag === 'button' && (type === 'submit' || !type && element.form)) return 'submit';
    if (tag === 'textarea' || tag === 'input' && fpTextTypes.includes(type) || element.isContentEditable) return 'text';
    if (tag === 'button' || role === 'button' || tag === 'input' && ['button', 'reset'].includes(type)) return 'button';
    if (tag === 'a' && element.hasAttribute('href') || role === 'link') return 'link';
    return 'other';
  }
  function pageFingerprint(target, step) {
    const kind = targetKind(target);
    const result = { marks: [], self: [], targetKind: kind };
    if (kind === 'submit' || step.kind === 'key' && step.value === 'Enter' && target?.form && kind === 'text') result.submit = true;
    let doc;
    try { doc = isTop ? document : window.top.document; } catch (_) { return result; }
    const marks = new Set(), self = new Set();
    // Defence in depth (the app re-keys every mark with a per-installation secret before storing it): text with an "@"
    // (an email address or handle) is never used, and neither is the page title, which often names the account.
    const add = (element, token) => {
      if (token.includes('@')) return;
      const mark = token[0] + ':' + fpHash(token);
      if (target && element && (element === target || element.contains?.(target) && element.matches('button,a,label,[role="button"],[role="link"]'))) self.add(mark); else marks.add(mark);
    };
    const elements = doc.querySelectorAll('h1,h2,h3,[role="heading"],input:not([type="hidden"]),select,textarea,button,[role="button"],form,[role="form"],dialog,[role="dialog"],main,[role="main"],[role="tabpanel"],section[aria-label],[role="region"][aria-label]');
    for (let i = 0; i < elements.length && i < 600 && marks.size < 200; i++) {
      const element = elements[i];
      if (isOwn(element) || element.closest(fpChrome) || !element.getClientRects().length) continue;
      const tag = element.localName, role = element.getAttribute('role') || '';
      if (/^h[1-3]$/.test(tag) || role === 'heading') { const text = fpText(element.textContent); if (text) add(element, 'h' + tag + text); }
      else if (tag === 'input' || tag === 'select' || tag === 'textarea') {
        const name = fpText(element.getAttribute('name') || element.id || element.getAttribute('aria-label') || element.getAttribute('placeholder') || (element.labels?.[0]?.textContent ?? ''));
        add(element, 'f' + tag + (element.getAttribute('type') || '') + name);
      }
      else if (tag === 'button' || role === 'button') { const text = fpText(element.getAttribute('aria-label') || element.textContent); if (text) add(element, 'b' + text); }
      else add(element, 'r' + (role || tag) + fpText(element.getAttribute('aria-label') || ''));
    }
    result.marks = [...marks].slice(0, 200);
    result.self = [...self].slice(0, 4);
    return result;
  }

  // Recovery hints (0.20.0): what the target is, besides its selector, so a repair (or a person) can find it again when
  // the selector no longer matches: role and accessible name, field label, caption, descriptive classes, the named
  // regions around it, its box and the viewport. Never a field's value; nothing at all for a sensitive field but its kind.
  const hintRegions = 'form,fieldset,dialog,[role="dialog"],[role="alertdialog"],[role="form"],nav,main,header,footer,aside,section[aria-label],section[aria-labelledby],[role="region"],[role="navigation"],[role="menu"],[role="menubar"],[role="listbox"],[role="tablist"],[role="grid"],[role="toolbar"],table';
  function hintsFor(element, selector) {
    if (!(element instanceof Element)) return undefined;
    const secret = sensitive(element), field = element.matches('input,textarea,select') || element.isContentEditable;
    const rect = element.getBoundingClientRect();
    const last = splitSelector(selector || '').pop() || '';
    const hints = { tag: element.localName, role: roleOf(element), type: element.getAttribute('type') || '',
      name: secret ? '' : controlName(element).slice(0, 120),
      label: secret || !field ? '' : clean(element.labels?.[0]?.textContent || element.getAttribute('placeholder') || '').slice(0, 120),
      text: secret || field || element.childElementCount > 40 ? '' : clean(element.textContent).slice(0, 120),
      classes: secret ? [] : stableClasses(element).slice(0, 4), regions: [],
      x: Math.round(rect.left), y: Math.round(rect.top), width: Math.round(rect.width), height: Math.round(rect.height),
      viewportWidth: innerWidth, viewportHeight: innerHeight, scrollX: Math.round(scrollX), scrollY: Math.round(scrollY), shadowDepth: 0,
      positional: !/^(?:role|text|item)=/.test(last) && (/:nth-of-type\(/.test(last) || / > /.test(last)) };
    // The repeated item it belongs to (card, row, list entry) and the text that tells that item apart: replay prefers
    // this identity over position, and the matcher uses it to tell alike controls apart (Services/TargetMatch.cs).
    if (!secret) {
      const item = /^item=/.test(last) ? (() => { try { return targets.parseItem(last); } catch (_) { return null; } })() : itemIdentity(element, element.getRootNode())?.spec;
      if (item) hints.item = { item: item.item, key: item.key, text: item.text, target: item.target, ...(item.within ? { within: { item: item.within.item, key: item.within.key, text: item.within.text } } : {}) };
      // 0.20.6: the named group (a survey question) around a radio button or checkbox answer: replay tells the same answer
      // text in two questions apart by it.
      const group = targets?.groupOf(element);
      if (group) { hints.group = { role: group.role, name: group.name }; hints.question = group.fullName.slice(0, 1000); hints.questionSource = 'accessible'; }
      else {
        const question = targets?.questionGroup(element);
        if (question) { hints.question = question.name.slice(0, 1000); hints.questionSource = 'accessible'; }
        else if (field && !element.matches('input[type="checkbox"],input[type="radio"],[role="checkbox"],[role="radio"]')) {
          const name = controlName(element);
          if (name) { hints.question = clean(name).slice(0, 1000); hints.questionSource = 'control-name'; }
        }
      }
    }
    let depth = 0;
    for (let node = element.parentElement || element.getRootNode()?.host, steps = 0; node instanceof Element && steps < 60 && hints.regions.length < 3; steps++) {
      if (node.matches(hintRegions)) {
        const named = node.getAttribute('aria-label') || node.querySelector?.(':scope > legend, :scope > h1, :scope > h2, :scope > h3, :scope > caption')?.textContent || '';
        hints.regions.push({ role: node.getAttribute('role') || node.localName, name: clean(named).slice(0, 60) });
      }
      node = node.parentElement || node.getRootNode()?.host;
    }
    for (let root = element.getRootNode(); root instanceof ShadowRoot && depth < 32; root = root.host.getRootNode()) depth++;
    hints.shadowDepth = depth;
    return hints;
  }

  // The outline when an action begins (0.20.6), marked as such: a change seen at that step happened before it.
  function startFingerprint(target, kind) {
    try { const result = pageFingerprint(target instanceof Element ? target : null, { kind }); result.atStart = true; return result; } catch (_) { return undefined; }
  }

  let recordingNest = '';
  function setRecordingNest(id) {
    flush(); // finish buffered typing under its original nest before changing the session
    clearTimeout(hoverTimer);
    recordingNest = id || '';
    eachFrame(aw => aw.setRecordingNest?.(recordingNest));
  }
  let lastEmitted = { kind: '', selector: '', at: 0 };
  function emit(step) {
    if (!recording || inspecting) return false;
    if (recordingNest && !['click','doubleClick','fill','type','check','uncheck','select'].includes(step.kind)) return false;
    step.nestId = recordingNest;
    const now = performance.now();
    const delayMs = Math.max(0, Math.min(3600000, Math.round(now - lastTime)));
    lastTime = now;
    lastFill = null;
    // The target is looked up once: candidates, recovery hints and the page outline all describe that one element.
    let target = null;
    if (step.selector) { const result = safeQuery(step.selector); if (!result.error && result.elements.length === 1) target = result.elements[0]; }
    if (!step.candidates && target) step.candidates = withMemo(() => candidatesFor(target));
    if (step.hints === undefined && target) step.hints = safeHints(target, step.selector);
    // Page grouping (0.20.6): an outline taken when the action began (a press, a scroll gesture's start) is kept, so a
    // page that reacts on pointerdown cannot put the outline of its next stage on the click that left this one.
    let fingerprint = step.fingerprint;
    if (fingerprint === undefined) try { fingerprint = pageFingerprint(target, step); } catch (_) { fingerprint = undefined; }
    send({ type: 'step', step: { label: step.kind, selector: '', value: '', url: pageUrl(), delayMs, timeoutMs: 10000, x: 0, y: 0, path: [], candidates: [], sensitive: false, ...step, fingerprint } });
    lastEmitted = { kind: step.kind, selector: step.selector || '', at: now };
    // A later click must not replay pointer travel from before typing or scrolling.
    pointerPath = []; pointerStarted = now;
    return true;
  }

  function flushFill() {
    clearTimeout(fillTimer);
    if (!pendingFill) return;
    const next = pendingFill, meta = pendingFillMeta;
    pendingFill = pendingFillMeta = null;
    // Typing that resumes after a pause continues the same step: the host
    // revises the step it already has instead of adding an overwrite.
    const continues = lastFill?.element === meta.element && lastFill.kind === next.kind;
    if (continues && (next.kind !== 'fill' || recordedFills.get(meta.element) === meta.token)) return;
    if (continues) next.amend = true;
    if (!emit(next)) return;
    recordedFills.set(meta.element, meta.token);
    lastFill = { element: meta.element, kind: next.kind };
  }

  function flushScroll() {
    clearTimeout(scrollTimer);
    if (!pendingScroll) return;
    const next = pendingScroll;
    pendingScroll = null;
    emit(next);
  }

  function flushMultilineEnter() {
    const pending = pendingMultilineEnter;
    pendingMultilineEnter = null;
    // The browser reports a native newline through input. A custom editor may
    // instead handle Enter as submit; that still needs its keyboard action.
    if (!pending || pending.insertedNewline) return;
    flushFill(); flushScroll(); emit(pending.step);
  }

  function flush() { flushMultilineEnter(); flushFill(); flushScroll(); flushDetachedPress(); }

  // Buffered actions across documents (0.20.0). Typing in a frame and then clicking in the page (or the reverse) must
  // record the typing first: before any action, and before the host records a step of its own, every same-origin
  // document's buffer is flushed, oldest first. Times are absolute, so they compare across documents.
  const absoluteNow = () => performance.timeOrigin + performance.now();
  let pendingFillAt = 0, pendingScrollAt = 0, pendingScrollTarget = null;
  function pendingSince() {
    return Math.min(pendingMultilineEnter ? pendingMultilineEnter.at : Infinity, pendingFill ? pendingFillAt : Infinity,
      pendingScroll ? pendingScrollAt : Infinity, hasDetachedPress() ? press.upAt : Infinity);
  }
  function flushAll() {
    if (!isTop) {
      let top = null;
      try { top = window.top.__autoweaver; } catch (_) { }
      if (top) return top.flush();
      flush();
      return null;
    }
    const buffered = [{ at: pendingSince(), run: flush }];
    eachFrame(aw => { try { const at = aw.pendingSince(); if (at !== Infinity) buffered.push({ at, run: aw.flushLocal }); } catch (_) { } });
    for (const item of buffered.filter(item => item.at !== Infinity).sort((a, b) => a.at - b.at)) {
      try { item.run(); } catch (error) { diagnose('error', 'flush', 'Buffered input could not be recorded: ' + (error?.message || error)); }
    }
    // The host waits for this message number before it records anything itself.
    return { doc: docId, seq: messageSeq };
  }

  function bufferFill(element) {
    // Commit the preceding user gesture before starting this edit. Debounce
    // timers have different durations and must never determine action order.
    flushScroll();
    clearTimeout(hoverTimer);
    if (element?.isContentEditable) {
      while (element.parentElement?.isContentEditable) element = element.parentElement;
    }
    if (!element || element.matches('input[type="checkbox"],input[type="radio"],input[type="file"],select')) return;
    if (!element.matches('input,textarea') && !element.isContentEditable) return;
    // Each keystroke of one spell of typing reuses the field's description (selector, alternatives) made at its first
    // keystroke: describing an element can look at the whole page, which must not happen once per key.
    const same = pendingFill && pendingFillMeta?.element === element ? pendingFill : null;
    const selector = same ? same.selector : selectorFor(element);
    if (pendingFill && pendingFill.selector !== selector) flushFill();
    if (!pendingFill) pendingFillAt = absoluteNow();
    if (element instanceof HTMLInputElement && ['date', 'datetime-local', 'month', 'time', 'week', 'range', 'color'].includes(element.type)) {
      pendingFill = { kind: 'manual', label: 'Set ' + labelFor(element) + ' manually', selector };
      pendingFillMeta = { element, token: fillToken(element) };
      clearTimeout(fillTimer); fillTimer = setTimeout(flushFill, 600);
      return;
    }
    // Password-like fields record their real value so replay can fill them without asking.
    // They stay flagged as sensitive, so the studio masks them on screen and in logs.
    const secret = sensitive(element);
    const value = element.isContentEditable ? element.innerText : element.value;
    pendingFill = { kind: 'fill', label: same?.kind === 'fill' ? same.label : 'Fill ' + labelFor(element), selector,
      candidates: same?.kind === 'fill' ? same.candidates : withMemo(() => candidatesFor(element)), value: value || '', sensitive: secret };
    pendingFillMeta = { element, token: fillToken(element) };
    clearTimeout(fillTimer);
    fillTimer = setTimeout(flushFill, 600);
  }

  function ensureOverlay() {
    if (overlay?.host?.isConnected) return overlay;
    if (!document.documentElement) return null;
    const host = document.createElement('div');
    host.setAttribute('data-autoweaver-overlay', '');
    host.style.cssText = 'position:fixed!important;inset:0!important;width:100vw!important;height:100vh!important;pointer-events:none!important;z-index:2147483647!important;display:block!important;';
    const root = host.attachShadow({ mode: 'closed' });
    root.innerHTML = `<style>
      :host{all:initial}*{box-sizing:border-box}.box{display:none;position:fixed;border:2px solid #3b8fea;border-radius:5px;background:#3b8fea18;box-shadow:0 0 0 1px #fff7;pointer-events:none}.tip{position:fixed;display:none;max-width:420px;padding:8px 11px;border-radius:7px;background:#14243a;color:#fff;font:12px/1.45 "Segoe UI",sans-serif;box-shadow:0 3px 16px #0004;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.pointer{display:none;position:fixed;width:28px;height:32px;filter:drop-shadow(0 2px 3px #0006);transform:translate(-2px,-2px);pointer-events:none}.badge{position:fixed;display:none;left:50%;top:14px;transform:translateX(-50%);padding:10px 16px;border-radius:24px;background:#14243a;color:white;font:600 12px "Segoe UI",sans-serif;box-shadow:0 2px 14px #0003}
      </style><div class="box"></div><div class="tip"></div><div class="badge">Pick an element · click to capture · Esc to cancel</div><svg class="pointer" viewBox="0 0 28 32"><path d="M3 2 L3 25 L9 19 L14 29 L19 27 L14 17 L23 17 Z" fill="#3b8fea" stroke="white" stroke-width="2" stroke-linejoin="round"/></svg>`;
    document.documentElement.appendChild(host);
    overlay = { host, root, box: root.querySelector('.box'), tip: root.querySelector('.tip'), badge: root.querySelector('.badge'), pointer: root.querySelector('.pointer') };
    return overlay;
  }

  function hideInspector() {
    if (!overlay) return;
    overlay.box.style.display = 'none';
    overlay.tip.style.display = 'none';
    overlay.badge.style.display = 'none';
    inspectorTarget = null;
  }

  function highlight(element) {
    const ui = ensureOverlay();
    if (!ui || !element) return;
    const rect = element.getBoundingClientRect();
    Object.assign(ui.box.style, { display: 'block', left: rect.left + 'px', top: rect.top + 'px', width: rect.width + 'px', height: rect.height + 'px' });
    ui.tip.textContent = element.localName + ' · ' + selectorFor(element);
    Object.assign(ui.tip.style, { display: 'block', left: Math.max(8, Math.min(innerWidth - 430, rect.left)) + 'px', top: Math.min(innerHeight - 45, Math.max(8, rect.top - 40)) + 'px' });
    ui.badge.style.display = 'block';
  }

  function setInspecting(value) {
    apiContextElement = null;
    flush();
    inspecting = !!value;
    if (isTop) eachFrame(aw => aw.setInspecting(inspecting));
    clearTimeout(hoverTimer);
    if (inspecting) { const ui = ensureOverlay(); if (ui) ui.badge.style.display = 'block'; }
    else hideInspector();
  }

  // DOM readiness can precede the renderer's first hit-testable frame. Arm the
  // recorder immediately but only announce readiness after a rendering turn.
  let recordingFrameReady = false;
  function setRecording(value) {
    if (isTop) eachFrame(aw => aw.setRecording(!!value));
    if (recording === !!value) return;
    if (!value) flush();
    recording = !!value;
    if (recording && isTop && !recordingFrameReady)
      requestAnimationFrame(() => requestAnimationFrame(() => { recordingFrameReady = true; }));
    recordingNest = "";
    questionContext = null;
    apiContextElement = null;
    pendingFill = pendingScroll = pendingFillMeta = lastFill = null;
    pendingMultilineEnter = null;
    recordedFills = new WeakMap();
    clearTimeout(fillTimer); clearTimeout(scrollTimer); clearTimeout(hoverTimer);
    pointerPath = []; pointerStarted = performance.now(); lastTime = performance.now(); lastHoverSelector = '';
    scrollGesture = dragGesture = null;
    press = lastClick = dragSource = null; lastEmitted = { kind: '', selector: '', at: 0 };
    if (isTop) stepClock = performance.now();
  }

  function scrollAncestors(element) {
    const targets = [];
    for (let node = element; node instanceof Element; node = node.parentElement || node.getRootNode()?.host) {
      if (node === document.documentElement || node === document.body) continue;
      const style = getComputedStyle(node);
      if ((/(auto|scroll|overlay)/.test(style.overflowY) && node.scrollHeight > node.clientHeight + 2)
          || (/(auto|scroll|overlay)/.test(style.overflowX) && node.scrollWidth > node.clientWidth + 2)) targets.push(node);
    }
    targets.push(null); // The top-level scrolling element is represented by an empty selector.
    return targets;
  }

  function beginScrollGesture(element, duration = 1400) {
    if (!recording || inspecting) return;
    flushFill();
    clearTimeout(hoverTimer);
    scrollGesture = { targets: new Set(scrollAncestors(element)), until: performance.now() + duration };
  }

  // Fast scrolling: set a scroller's offsets directly (clamped by the browser). Returns false when the
  // selector does not name exactly one element.
  function setScroll(selector, x, y) {
    const result = selector ? safeQuery(selector) : { elements: [document.scrollingElement || document.documentElement], error: '' };
    if (result.error || result.elements.length !== 1) return false;
    result.elements[0].scrollTo({ left: Math.max(0, Number(x) || 0), top: Math.max(0, Number(y) || 0), behavior: 'instant' });
    return true;
  }

  // Replay glides (Services/SmoothScroll.cs: eased, distance-based, re-measured every frame, nested areas together).
  // The host puts the engine in place of the placeholder; without it the callers fall back to the direct jump above.
  const smoothEngine = /*autoweaver:smooth-scroll*/null, smoothStore = {};
  function smoothIntoView(selector, options) {
    const { elements, error } = safeQuery(selector);
    if (error) return { count: 0, error };
    if (elements.length !== 1) return { count: elements.length, needed: false };
    if (!smoothEngine) return { count: 1, needed: false, unavailable: true };
    let element = elements[0];
    // A zero-size native input is reached through its label, as in targetScroll.
    const bounds = element.getBoundingClientRect();
    if (!element.getClientRects().length || !bounds.width || !bounds.height)
      element = Array.from(element.labels || []).find(l => l.control === element && l.getBoundingClientRect().width && l.getBoundingClientRect().height) || element;
    const run = smoothEngine(smoothStore).intoView(element, options);
    return { count: 1, needed: !!run.needed, status: run.status || '', distance: run.distance || 0, duration: run.duration || 0 };
  }
  function smoothScrollTo(selector, x, y, options) {
    const result = selector ? safeQuery(selector) : { elements: [null], error: '' };
    if (result.error) return { count: 0, error: result.error };
    if (result.elements.length !== 1) return { count: result.elements.length, needed: false };
    if (!smoothEngine) return { count: 1, needed: false, unavailable: true };
    const run = smoothEngine(smoothStore).toPosition(result.elements[0], x, y, options);
    return { count: 1, needed: !!run.needed, status: run.status || '', distance: run.distance || 0, duration: run.duration || 0 };
  }
  const smoothState = () => smoothEngine ? smoothEngine(smoothStore).state() : { active: false, result: null, idleMs: 1e9 };
  const smoothCancel = reason => { if (smoothEngine) smoothEngine(smoothStore).cancel(reason); return true; };

  function scrollInfo(selector) {
    const result = selector ? safeQuery(selector) : { elements: [document.scrollingElement || document.documentElement], error: '' };
    if (result.error || result.elements.length !== 1) return { count: result.elements.length, error: result.error, visible: false, enabled: false, obscured: true };
    const element = result.elements[0];
    const page = !selector;
    const rect = page ? { left: 0, top: 0, right: innerWidth, bottom: innerHeight } : element.getBoundingClientRect();
    const left = Math.max(1, rect.left), right = Math.min(innerWidth - 1, rect.right);
    const top = Math.max(1, rect.top), bottom = Math.min(innerHeight - 1, rect.bottom);
    const style = getComputedStyle(element);
    const visible = right > left && bottom > top && style.visibility !== 'hidden' && style.display !== 'none' && Number(style.opacity) !== 0;
    let exposed = null;
    if (visible) {
      // Check whether wheel input here will reach THIS scroller, not a nested pane.
      for (const fx of [.5, .05, .95, .25, .75]) {
        for (const fy of [.5, .1, .9, .3, .7]) {
          const x = left + (right - left) * fx, y = top + (bottom - top) * fy;
          let hit = document.elementFromPoint(x, y);
          while (hit?.shadowRoot) { const next = hit.shadowRoot.elementFromPoint(x, y); if (!next || next === hit) break; hit = next; }
          if (!hit || isOwn(hit)) continue;
          const nearest = scrollAncestors(hit)[0];
          if ((page ? nearest === null : nearest === element) && (page || containsDeep(element, hit))) { exposed = { x, y }; break; }
        }
        if (exposed) break;
      }
    }
    return { count: 1, visible, enabled: !element.closest('[inert]'), obscured: !exposed,
      x: exposed?.x ?? (left + right) / 2, y: exposed?.y ?? (top + bottom) / 2,
      scrollX: page ? window.scrollX : element.scrollLeft, scrollY: page ? window.scrollY : element.scrollTop,
      scrollWidth: element.scrollWidth, scrollHeight: element.scrollHeight,
      clientWidth: page ? innerWidth : element.clientWidth, clientHeight: page ? innerHeight : element.clientHeight,
      tag: page ? 'window' : element.localName };
  }

  function containsDeep(parent, node) {
    while (node) {
      if (node === parent || parent.contains(node)) return true;
      node = node.getRootNode?.()?.host;
    }
    return false;
  }

  function read(selector) {
    const { elements, error } = safeQuery(selector);
    if (error) return { count: 0, error, text: '', value: '' };
    if (elements.length !== 1) return { count: elements.length, text: '', value: '' };
    const element = elements[0];
    return {
      count: 1,
      text: sensitive(element) ? '' : clean(element.innerText || element.textContent),
      value: sensitive(element) ? '' : String(element.value ?? ''),
      selectedIndex: element.selectedIndex ?? -1,
      checked: element instanceof HTMLInputElement && ['checkbox', 'radio'].includes(element.type) ? element.checked :
        ['checkbox', 'radio', 'switch'].includes(element.getAttribute('role')) && ['true', 'false'].includes(element.getAttribute('aria-checked')) ? element.getAttribute('aria-checked') === 'true' : null,
      options: element instanceof HTMLSelectElement ? Array.from(element.options).map(option => ({ value: option.value, text: option.text, disabled: option.disabled || option.parentElement?.disabled === true })) : [],
      scrollX: element.scrollLeft, scrollY: element.scrollTop,
      scrollWidth: element.scrollWidth, scrollHeight: element.scrollHeight,
      clientWidth: element.clientWidth, clientHeight: element.clientHeight
    };
  }

  function apiField(selector, handler, command) {
    let focused = document.activeElement;
    while (focused?.shadowRoot?.activeElement) focused = focused.shadowRoot.activeElement;
    const { elements, error } = selector ? safeQuery(selector) : { elements: focused ? [focused] : [], error: '' };
    if (error || elements.length > 1) throw new Error('API input target is invalid or ambiguous');
    if (elements.length === 0) return { Available: false };
    return handler(elements[0], command);
  }

  function verify(selector, kind, expected) {
    const { elements, error } = safeQuery(selector);
    if (error) return { count: 0, matches: false, error };
    if (elements.length !== 1) return { count: elements.length, matches: kind === 'hidden' && elements.length === 0, error: '' };
    const element = elements[0];
    let visible = Array.from(element.getClientRects()).some(rect => rect.width > 0 && rect.height > 0);
    for (let node = element; node && visible; node = node.parentElement || node.getRootNode()?.host) {
      const style = getComputedStyle(node);
      const transparentControl = kind === 'destination' && node === element && element instanceof HTMLInputElement && ['radio', 'checkbox'].includes(element.type);
      if (style.display === 'none' || style.visibility === 'hidden' || style.visibility === 'collapse' || (Number(style.opacity) === 0 && !transparentControl)) visible = false;
    }
    let matches = false;
    switch (kind) {
      case 'visible': matches = visible; break;
      // Navigation evidence is rendered presence, not readiness to click. Native
      // rating controls may intentionally be transparent. The subsequent action
      // still performs full hit testing and never clicks through an overlay.
      case 'destination':
        matches = visible;
        if (!matches && element instanceof HTMLInputElement && ['radio', 'checkbox'].includes(element.type))
          matches = Array.from(element.labels || []).some(label => label.control === element && verify(selectorFor(label), 'visible', '').matches);
        break;
      case 'hidden': matches = !visible; break;
      case 'text': matches = visible && clean(element.innerText || element.textContent).includes(String(expected)); break;
      case 'value':
        // Compare within the page: protected/returned values never leave this function.
        matches = (element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement || element instanceof HTMLSelectElement || element.isContentEditable) &&
          String(element.isContentEditable ? element.innerText : element.value) === String(expected);
        break;
      case 'checked': case 'unchecked': {
        const checked = element instanceof HTMLInputElement && ['checkbox', 'radio'].includes(element.type) ? element.checked :
          element.getAttribute('aria-checked') === 'true' ? true : element.getAttribute('aria-checked') === 'false' ? false : null;
        matches = checked === (kind === 'checked'); break;
      }
      default: return { count: 1, matches: false, error: 'Unsupported outcome kind.' };
    }
    if (kind === 'value') {
      const actual = String(element.isContentEditable ? element.innerText : element.value ?? '');
      const wanted = String(expected);
      const reason = matches ? 'matched' : actual.length === 0 ? 'empty' :
        actual === wanted.replace(/[\r\n]/g, '') ? 'line-breaks' :
        actual.trim() === wanted.trim() ? 'whitespace' : 'different';
      return { count: 1, matches, error: '', reason, actualLength: actual.length,
        expectedLength: wanted.length, focused: element.getRootNode().activeElement === element };
    }
    return { count: 1, matches, error: '' };
  }

  function resolve(selector, allowLabel = true, autoScroll = true, aim = null) {
    if (!selector) return { count: 1, visible: true, enabled: true, obscured: false, x: innerWidth / 2, y: innerHeight / 2, tag: 'window', type: '', scrollX, scrollY, scrollWidth: document.documentElement.scrollWidth, scrollHeight: document.documentElement.scrollHeight, clientWidth: innerWidth, clientHeight: innerHeight };
    const { elements, error } = safeQuery(selector);
    if (error) return { count: 0, error, visible: false, enabled: false, obscured: false, x: 0, y: 0 };
    if (elements.length !== 1) return { count: elements.length, visible: false, enabled: false, obscured: false, x: 0, y: 0 };
    const element = elements[0];
    const style = getComputedStyle(element);
    let rendered = style.display !== 'none' && style.visibility !== 'hidden' && style.visibility !== 'collapse' && Number(style.opacity) !== 0;
    let ancestor = element.parentElement || element.getRootNode()?.host;
    while (ancestor && rendered) {
      const ancestorStyle = getComputedStyle(ancestor);
      if (ancestorStyle.display === 'none' || Number(ancestorStyle.opacity) === 0) rendered = false;
      ancestor = ancestor.parentElement || ancestor.getRootNode()?.host;
    }

    function hitAt(x, y) {
      let hit = document.elementFromPoint(x, y);
      while (hit?.shadowRoot) {
        const next = hit.shadowRoot.elementFromPoint(x, y);
        if (!next || next === hit) break;
        hit = next;
      }
      return hit;
    }

    function findExposedPoint() {
      // Inline links may span several disjoint lines. Their union's centre can
      // be blank space, so sample actual painted boxes rather than that union.
      const rects = Array.from(element.getClientRects());
      for (const child of Array.from(element.querySelectorAll('*')).slice(0, 24)) {
        rects.push(...Array.from(child.getClientRects()).slice(0, 6));
      }
      let fallback = null;
      for (const rect of rects.slice(0, 160)) {
        const left = Math.max(1, rect.left), right = Math.min(innerWidth - 1, rect.right);
        const top = Math.max(1, rect.top), bottom = Math.min(innerHeight - 1, rect.bottom);
        if (right <= left || bottom <= top) continue;
        const centre = { x: (left + right) / 2, y: (top + bottom) / 2 };
        fallback ||= centre;
        const insetX = Math.min(3, (right - left) / 4), insetY = Math.min(3, (bottom - top) / 4);
        // Keep the same fractional aim through movement and layout rechecks.
        // Only accept it if the existing deep hit test proves it belongs to this target.
        const aimed = aim && Number.isFinite(aim.x) && Number.isFinite(aim.y)
          ? { x: left + (right - left) * Math.max(.25, Math.min(.75, aim.x)),
              y: top + (bottom - top) * Math.max(.25, Math.min(.75, aim.y)) } : centre;
        const points = [aimed, centre,
          { x: left + insetX, y: centre.y }, { x: right - insetX, y: centre.y },
          { x: centre.x, y: top + insetY }, { x: centre.x, y: bottom - insetY },
          { x: left + insetX, y: top + insetY }, { x: right - insetX, y: top + insetY },
          { x: left + insetX, y: bottom - insetY }, { x: right - insetX, y: bottom - insetY }];
        for (const point of points) {
          if (containsDeep(element, hitAt(point.x, point.y))) return { ...point, visible: true, exposed: true };
        }
      }
      return { x: fallback?.x || 0, y: fallback?.y || 0, visible: !!fallback, exposed: false };
    }

    let point = rendered ? findExposedPoint() : { x: 0, y: 0, visible: false, exposed: false };
    if (autoScroll && rendered && !point.exposed) {
      // This can clear a sticky header or an ancestor's clipped scroll area.
      // The second hit test still rejects genuinely covered targets.
      element.scrollIntoView({ block: "center", inline: "center", behavior: "instant" });
      point = findExposedPoint();
    }
    const enabled = !disabledForInput(element);
    const inputType = element.type || element.getAttribute('type') || '';
    const editable = !element.readOnly && (element instanceof HTMLTextAreaElement || element.isContentEditable || element instanceof HTMLInputElement && ['text', 'search', 'email', 'password', 'tel', 'url', 'number'].includes(inputType));
    const hiddenDuplicates = lastHiddenDuplicates;
    const result = { ...read(selector), hiddenDuplicates, x: point.x, y: point.y, visible: rendered && point.visible, enabled, obscured: !point.exposed, tag: element.localName, type: inputType, inputType, editable, multiple: !!element.multiple };
    // Some scales put a transparent native input over the painted choice.
    // Opacity does not remove it from pointer hit testing. Require the exact
    // input to receive the event; never use coordinates alone or bypass a cover.
    if (allowLabel && element instanceof HTMLInputElement && ['radio', 'checkbox'].includes(inputType)
        && !result.visible && Number(style.opacity) === 0 && style.display !== 'none'
        && style.visibility === 'visible') {
      let exposed = findExposedPoint();
      if (autoScroll && !exposed.exposed) {
        element.scrollIntoView({ block: "center", inline: "center", behavior: "instant" });
        exposed = findExposedPoint();
      }
      if (exposed.exposed && hitAt(exposed.x, exposed.y) === element)
        return { ...result, x: exposed.x, y: exposed.y, visible: true, obscured: false, clickSurface: 'transparent-input' };
    }
    // Styled scales often hide the native radio/checkbox. HTML labels are the
    // browser's explicit activation relationship, not a guessed nearby element.
    if (allowLabel && element instanceof HTMLInputElement && ['radio', 'checkbox'].includes(inputType)
        && (!result.visible || result.obscured)) {
      for (const label of Array.from(element.labels || [])) {
        if (label.control !== element) continue;
        const surface = resolve(selectorFor(label), false, autoScroll, aim);
        if (!surface.visible || !surface.enabled || surface.obscured) continue;
        const hit = hitAt(surface.x, surface.y);
        const interactiveChild = hit?.closest('a[href],button,input,select,textarea,[contenteditable="true"]');
        if (interactiveChild && interactiveChild !== element && label.contains(interactiveChild)) continue;
        return { ...result, x: surface.x, y: surface.y, visible: true,
          enabled: enabled && surface.enabled, obscured: false, clickSurface: 'associated-label' };
      }
    }
    return result;
  }

  function targetStructure(selector) {
    const { elements } = safeQuery(selector);
    if (elements.length !== 1) return { count: elements.length };
    const element = elements[0];
    function describe(node) {
      const s = getComputedStyle(node), r = node.getBoundingClientRect();
      return { tag: node.localName, type: node.getAttribute('type'), role: node.getAttribute('role'),
        display: s.display, visibility: s.visibility, opacity: s.opacity, pointerEvents: s.pointerEvents,
        width: r.width, height: r.height, top: r.top, left: r.left };
    }
    return { element: describe(element), labels: Array.from(element.labels || []).map(describe),
      ancestors: Array.from((function* () { let p = element.parentElement; for (let i=0; p && i<6; i++, p=p.parentElement) yield p; })()).map(describe) };
  }
  function targetScroll(selector) {
    const { elements } = safeQuery(selector);
    if (elements.length !== 1) return null;
    let element = elements[0];
    const nativeBounds = element.getBoundingClientRect();
    if (!element.getClientRects().length || !nativeBounds.width || !nativeBounds.height)
      element = Array.from(element.labels || []).find(l => l.control === element && l.getBoundingClientRect().width && l.getBoundingClientRect().height) || element;
    const r = element.getBoundingClientRect();
    if (!r.width || !r.height) return null;
    const ancestors = scrollAncestors(element.parentElement).reverse();
    for (const container of ancestors) {
      const bounds = container ? container.getBoundingClientRect() : {left:0,top:0,right:innerWidth,bottom:innerHeight};
      if (bounds.bottom <= 0 || bounds.top >= innerHeight || bounds.right <= 0 || bounds.left >= innerWidth) continue;
      // A fractional sliver at an edge is not a usable mouse target. The hit
      // tester also reserves a one-pixel viewport border. Require enough of
      // each axis to expose a click point, including clipped nested scrollers.
      const left = Math.max(1, bounds.left), right = Math.min(innerWidth-1, bounds.right);
      const top = Math.max(1, bounds.top), bottom = Math.min(innerHeight-1, bounds.bottom);
      const visibleWidth = Math.min(r.right, right) - Math.max(r.left, left);
      const visibleHeight = Math.min(r.bottom, bottom) - Math.max(r.top, top);
      const dx = visibleWidth < Math.min(8, r.width) ? (r.left+r.right-left-right)/2 : 0;
      const dy = visibleHeight < Math.min(8, r.height) ? (r.top+r.bottom-top-bottom)/2 : 0;
      if (!dx && !dy) continue;
      const info = scrollInfo(container ? selectorFor(container) : '');
      const x = Math.max(0, Math.min(info.scrollWidth-info.clientWidth, info.scrollX+dx));
      const y = Math.max(0, Math.min(info.scrollHeight-info.clientHeight, info.scrollY+dy));
      if (Math.abs(x-info.scrollX)>3 || Math.abs(y-info.scrollY)>3)
        return { selector: container ? selectorFor(container) : '', x, y };
    }
    return null;
  }
  // Repair watch: whether upcoming steps could run on this page, in one call and without side effects.
  // 'actionable' means usable now (in view and exposed, or scrollable into view); otherwise rendered presence.
  function probe(items) {
    const results = (Array.isArray(items) ? items : []).slice(0, 16).map(item => {
      try {
        if (!item || typeof item.primary !== 'string') return { ready: false };
        if (Array.isArray(item.frames) && item.frames.length) {
          let child = window;
          for (const selector of item.frames) {
            const frames = child.document.querySelectorAll(selector);
            if (frames.length !== 1 || !frames[0].contentWindow) return { ready: false };
            child = frames[0].contentWindow;
            if (child.document.readyState === 'loading') return { ready: false };
          }
          return child.__autoweaver?.probe([{ ...item, frames: [] }])?.results?.[0] || { ready: false };
        }
        const choice = findTarget(item.primary, Array.isArray(item.alternatives) ? item.alternatives : [], item.hints || null, true);
        if (choice.error || choice.count !== 1 || !choice.selector) return { ready: false };
        if (!verify(choice.selector, 'destination', '').matches) return { ready: false };
        if (item.mode !== 'actionable') return { ready: true };
        const target = resolve(choice.selector, true, false);
        if (!target.enabled) return { ready: false };
        if (target.visible && !target.obscured) return { ready: true };
        return { ready: !!targetScroll(choice.selector) };
      } catch (_) { return { ready: false }; }
    });
    return { results, idleMs: Math.max(0, Math.round(performance.now() - lastUserInput)) };
  }
  function selectInfo(selector, value) {
    const { elements, error } = safeQuery(selector);
    if (error) return { count: 0, error, index: -1, selectedIndex: -1, disabled: true, multiple: false };
    if (elements.length !== 1 || !(elements[0] instanceof HTMLSelectElement)) return { count: elements.length, index: -1, selectedIndex: -1, disabled: true, multiple: false };
    const element = elements[0];
    const matches = Array.from(element.options).map((option, index) => ({ option, index })).filter(item => item.option.value === value);
    const index = matches.length === 1 ? matches[0].index : -1;
    return { count: 1, index, selectedIndex: element.selectedIndex, disabled: element.disabled || (index >= 0 && (element.options[index].disabled || element.options[index].parentElement?.disabled === true)), multiple: element.multiple };
  }

  function pointer(x, y, visible = true) {
    // Replay now moves the Windows cursor. Keep this compatibility method inert.
    if (overlay) overlay.pointer.style.display = 'none';
  }

  // Recording listeners (0.20.0) are on the window, in the capture phase, registered when the document is created:
  // they run before any listener of the page (a page handler on the window or the document that stops the event can
  // no longer hide an action from the recorder), and while the element the user acted on is still in place.
  //
  // Shadow roots: change and scroll events do not leave a shadow root, so the window never sees a checkbox, a select or
  // a scroll area inside one. The first composed event that comes out of a root (a press, a key, focus, a wheel, typing)
  // adds those two listeners to that root, once.
  const watchedRoots = new WeakSet();
  function watchShadowRoots(event) {
    for (const node of event.composedPath()) {
      if (!(node instanceof ShadowRoot) || watchedRoots.has(node)) continue;
      watchedRoots.add(node);
      node.addEventListener('change', onChange, true);
      node.addEventListener('scroll', onScroll, true);
    }
  }

  // The pressed element, described before the page's own handlers run (a menu item that closes its menu on mousedown,
  // a button the page replaces while it is pressed): the click is recorded as what was pressed, and is not lost when
  // the page removed it so that no click follows. A press that moves a draggable thing is a drag, not a click.
  let press = null, lastClick = null, dragSource = null;
  // Stopping, navigating or pressing another control can beat the zero-delay
  // fallback. Include the completed release in the host's flush sequence.
  function hasDetachedPress() {
    return recording && !inspecting && press?.upAt && !press.clicked && !press.dragged && press.selector && !press.element.isConnected;
  }
  function flushDetachedPress() {
    if (!hasDetachedPress()) return;
    const p = press;
    press = null;
    emitClick(p, { clientX: p.x, clientY: p.y, detail: 1 });
  }
  const dragMarked = '[role="slider"],[draggable="true"],canvas,[aria-grabbed],[aria-roledescription*="drag" i],[data-rbd-drag-handle-draggable-id],.ui-draggable,.ui-sortable-handle,.ui-slider-handle';
  const grabCursor = /^(?:grab|grabbing|move|all-scroll|[a-z]{1,4}-resize)$/;
  function describe(element) {
    return withMemo(() => {
      const selector = selectorFor(element);
      return { element, selector, label: labelFor(element), candidates: candidatesFor(element), hints: safeHints(element, selector) };
    });
  }
  // Hints are an extra: one that cannot be computed never costs the action.
  function safeHints(element, selector) { try { return hintsFor(element, selector); } catch (_) { return undefined; } }
  function looksDraggable(p) {
    if (p.raw.closest?.('input,textarea,select') || p.raw.isContentEditable) return false;
    let cursor = '';
    try { cursor = getComputedStyle(p.raw).cursor; } catch (_) { }
    return !!(p.raw.closest?.(dragMarked) || p.element.closest?.(dragMarked)) || grabCursor.test(cursor);
  }
  function emitClick(info, event) {
    const now = performance.now();
    // The second click of a double-click turns the click just recorded into one double-click step.
    const double = event.detail === 2 && lastClick?.selector === info.selector && now - lastClick.at < 800
      && lastEmitted.kind === 'click' && lastEmitted.selector === info.selector;
    emit({ kind: double ? 'doubleClick' : 'click', amend: double || undefined, label: (double ? 'Double-click ' : 'Click ') + info.label, selector: info.selector,
      candidates: info.candidates, hints: info.hints, fingerprint: info.fingerprint, x: event.clientX, y: event.clientY, path: pointerPath.slice() });
    lastClick = double ? null : { selector: info.selector, at: now };
    pointerPath = []; pointerStarted = performance.now();
  }

  // Drag steps (0.20.4). Contract: selector (+ candidates, hints) = the dragged element; value = the drop target's
  // selector; x, y = the drop point as a fraction (0-1) of the drop target's box; path = the pointer path.
  function dropTargetAt(x, y, source) {
    // The dragged element often travels under the pointer: the drop target is the first element under it that is not
    // the dragged one (nor inside it).
    const under = (document.elementsFromPoint?.(x, y) || []).find(node => node instanceof Element && !isOwn(node) && node !== source && !source?.contains(node) && !node.contains(source));
    if (under) return interactive(under);
    // A handle moved inside its own container (a slider thumb on its track, review 0.20.4): the drop point is measured on
    // the nearest container the release point is inside, so replay moves the handle to the same place on it. With no such
    // container nothing replayable is known (the caller keeps a manual step).
    for (let node = source?.parentElement; node instanceof Element && node !== document.body && node !== document.documentElement; node = node.parentElement) {
      const r = node.getBoundingClientRect();
      if (r.width > 0 && r.height > 0 && x >= r.left && x <= r.right && y >= r.top && y <= r.bottom && selectorFor(node)) return node;
    }
    return null;
  }
  function emitDrag(source, drop, clientX, clientY) {
    const dropSelector = selectorFor(drop);
    if (!dropSelector) return;
    const r = drop.getBoundingClientRect();
    const fraction = (value, start, size) => size > 0 ? Math.round(Math.max(0, Math.min(1, (value - start) / size)) * 1000) / 1000 : 0.5;
    emit({ kind: 'drag', label: ('Drag ' + source.label + ' to ' + labelFor(drop)).slice(0, 300), selector: source.selector, candidates: source.candidates, hints: source.hints,
      value: dropSelector, x: fraction(clientX, r.left, r.width), y: fraction(clientY, r.top, r.height), path: pointerPath.slice() });
  }

  const onPointerDown = guard('pointerdown', event => {
    if (inspecting) { event.preventDefault(); event.stopImmediatePropagation(); return; }
    if (!recording || !event.isTrusted) return;
    watchShadowRoots(event);
    clearTimeout(hoverTimer);
    flushAll(); scrollGesture = null;
    const raw = eventTarget(event);
    dragGesture = { target: raw, x: event.clientX, y: event.clientY, type: event.pointerType };
    if (event.pointerType === 'touch') beginScrollGesture(dragGesture.target, 5000);
    press = null;
    if (event.button !== 0 || !raw) return;
    const element = interactive(raw);
    // State controls (recorded by change) and labels (which forward their click to a control) keep no description.
    const plain = !element.matches('select,option,input[type="checkbox"],input[type="radio"],input[type="file"]') && !(element instanceof HTMLLabelElement && element.control);
    press = { ...(plain ? describe(element) : { element, selector: '' }), fingerprint: plain ? startFingerprint(element, 'click') : undefined, raw, x: event.clientX, y: event.clientY, type: event.pointerType,
      rect: element.getBoundingClientRect(), clicked: false, scrolled: false, dragged: false, upAt: 0 };
  });

  window.addEventListener('pointerdown', onPointerDown, true);
  window.addEventListener('pointerup', guard('pointerup', event => {
    dragGesture = null;
    const p = press;
    if (!recording || inspecting || !event.isTrusted || event.button !== 0) return;
    if (!p) {
      // A release can also arrive from another frame. Never turn it into a
      // synthetic click. Tell the user why an expected interaction may be absent.
      if (event.pointerType === 'mouse' && eventTarget(event)?.matches?.('input,textarea,button,select,a[href],[contenteditable=true]'))
        diagnose('dropped', 'pointerup', 'The page received a mouse release without a press. Check that the intended action was recorded.');
      return;
    }
    p.upAt = absoluteNow();
    if (p.type !== 'touch' && !p.scrolled && !p.dragged && p.selector && Math.hypot(event.clientX - p.x, event.clientY - p.y) > 12 && looksDraggable(p)
        && !(getSelection?.()?.isCollapsed === false && String(getSelection()).trim())) {
      // A drag (a sortable list, a slider, a canvas): a replayable drag step onto what is under the pointer at release,
      // or (a slider) onto the container the handle moves in. Dropping onto itself would replay as no movement at all, so
      // with no drop target a person does it (a manual step, as before 0.20.4).
      p.dragged = true;
      flushAll();
      const drop = dropTargetAt(event.clientX, event.clientY, p.element);
      if (drop && drop !== p.element) emitDrag(p, drop, event.clientX, event.clientY);
      else emit({ kind: 'manual', label: ('Drag ' + p.label + ' manually').slice(0, 300), selector: p.selector, candidates: p.candidates,
        hints: { ...(p.hints || {}), dropX: Math.round(event.clientX), dropY: Math.round(event.clientY) }, x: p.x, y: p.y, path: pointerPath.slice() });
      return;
    }
    // No click follows when the page removed what was pressed: the press is recorded as the click it was.
    setTimeout(guard('pointerup', () => {
      if (press !== p) return;
      flushDetachedPress();
      p.upAt = 0; // Later DOM changes do not turn a missed release into a click.
    }), 0);
  }), true);
  window.addEventListener('pointercancel', () => { dragGesture = null; }, true);
  window.addEventListener('wheel', guard('wheel', event => { if (event.isTrusted) { if (recording) watchShadowRoots(event); beginScrollGesture(eventTarget(event)); } }), { capture: true, passive: true });
  window.addEventListener('focusin', guard('focusin', event => { if (recording && event.isTrusted) watchShadowRoots(event); }), true);
  window.addEventListener('mousedown', event => { if (inspecting) { event.preventDefault(); event.stopImmediatePropagation(); } }, true);
  window.addEventListener('mouseup', event => { if (inspecting) { event.preventDefault(); event.stopImmediatePropagation(); } }, true);
  window.addEventListener('click', guard('click', event => {
    const rawTarget = eventTarget(event);
    if (!rawTarget || isOwn(rawTarget)) return;
    if (inspecting) {
      event.preventDefault(); event.stopImmediatePropagation();
      const element = inspectorTarget || rawTarget;
      const rect = element.getBoundingClientRect();
      const scrollParent = scrollAncestors(element)[0];
      const pickedSelector = selectorFor(element);
      send({ type: 'inspect', target: { selector: pickedSelector, candidates: candidatesFor(element), hints: safeHints(element, pickedSelector), scrollSelector: scrollParent ? selectorFor(scrollParent) : '', label: labelFor(element), tag: element.localName, inputType: element.getAttribute('type') || '', sensitive: sensitive(element), text: sensitive(element) ? '' : clean(element.textContent).slice(0, 500), url: pageUrl(), x: rect.left + rect.width / 2, y: rect.top + rect.height / 2 } });
      setInspecting(false);
      return;
    }
    if (!recording || !event.isTrusted || event.button !== 0) return;
    const p = press;
    if (p) p.clicked = true;
    // The release of a drag that was recorded as such.
    if (p?.dragged) { press = null; return; }
    flushAll();
    scrollGesture = dragGesture = null;
    const element = interactive(rawTarget);
    // Enter and Space dispatch their own activation click. Avoid replaying twice.
    if (event.detail === 0 && performance.now() - lastKeyTime < 500) return;
    // What was pressed, as it was before the page reacted: this element, or one the page removed during the press.
    if (p?.selector && event.detail > 0 && (p.element === element || !p.element.isConnected)) { press = null; emitClick(p, event); return; }
    // Labels forward their activation to a control; that second event is recorded.
    if (element instanceof HTMLLabelElement && element.control) return;
    if (element.matches('select,option,input[type="file"]')) {
      if (element.matches('input[type="file"]')) emit({ kind: 'manual', label: 'Choose a file manually', selector: selectorFor(element) });
      return;
    }
    // State controls are recorded by change, after the browser has applied the
    // new state. This also handles keyboard activation and cancelled clicks.
    if (element instanceof HTMLInputElement && ['checkbox', 'radio'].includes(element.type)) return;
    emitClick(describe(element), event);
  }), true);

  window.addEventListener('input', guard('input', event => {
    if (!recording || inspecting || !event.isTrusted) return;
    watchShadowRoots(event);
    if (pendingMultilineEnter && ['insertLineBreak', 'insertParagraph'].includes(event.inputType)) pendingMultilineEnter.insertedNewline = true;
    bufferFill(eventTarget(event));
  }), true);
  window.addEventListener('contextmenu', guard('contextmenu', event => {
    if (event.isTrusted) questionContext = recording && !inspecting ? captureQuestionWording(event) : null;
    if (event.isTrusted) {
      apiContextElement = !recording && !inspecting ? apiInput(eventTarget(event)) : null;
      apiContextId++; apiContextTime = performance.now();
    }
    if (inspecting) { event.preventDefault(); event.stopImmediatePropagation(); return; }
    if (!recording || !event.isTrusted) return;
    if (questionContext) return; // A metadata edit must not record a right-click action.
    const element = interactive(eventTarget(event));
    if (!element) return;
    flushAll();
    emit({ kind: 'rightClick', label: 'Right-click ' + labelFor(element), selector: selectorFor(element), x: event.clientX, y: event.clientY, path: pointerPath.slice() });
    pointerPath = []; pointerStarted = performance.now();
  }), true);
  const onChange = guard('change', event => {
    if (!recording || inspecting || !event.isTrusted) return;
    const element = eventTarget(event);
    if (element instanceof HTMLInputElement && ['checkbox', 'radio'].includes(element.type)) {
      flushAll();
      const kind = element.checked ? 'check' : 'uncheck';
      const rect = element.getBoundingClientRect();
      emit({ kind, label: (element.checked ? 'Check ' : 'Uncheck ') + labelFor(element), selector: selectorFor(element), x: rect.left + rect.width / 2, y: rect.top + rect.height / 2, path: pointerPath.slice() });
      pointerPath = []; pointerStarted = performance.now();
    } else if (element instanceof HTMLSelectElement) {
      flushAll();
      if (element.multiple) { emit({ kind: 'manual', label: 'Choose multiple options manually', selector: selectorFor(element) }); return; }
      emit({ kind: 'select', label: 'Select ' + labelFor(element), selector: selectorFor(element), value: element.value });
    } else if (element instanceof HTMLInputElement && element.type === 'file') {
      // A file chosen through a styled button (the page opened the chooser itself): the choice is a manual step too.
      const selector = selectorFor(element);
      if (lastEmitted.kind !== 'manual' || lastEmitted.selector !== selector) { flushAll(); emit({ kind: 'manual', label: 'Choose a file manually', selector }); }
    } else {
      // Leaving a field announces its value again. Typing has normally recorded
      // it already; only a value no step holds yet (autofill, say) is new.
      if (pendingFillMeta?.element !== element && element instanceof Element && recordedFills.get(element) === fillToken(element)) { flushFill(); return; }
      bufferFill(element); flushFill();
    }
  });
  window.addEventListener('change', onChange, true);

  // HTML drag and drop. A drop event only reaches a target that accepts drops, so it is a real drop; text dropped into a
  // field is recorded by that field's input (a fill), and files dropped from the computer are a manual step.
  window.addEventListener('dragstart', guard('dragstart', event => {
    if (!recording || inspecting || !event.isTrusted) return;
    const raw = eventTarget(event);
    if (!raw) return;
    const element = raw.closest?.('[draggable="true"],a[href],img') || interactive(raw);
    flushAll();
    dragSource = press?.selector && press.element === element ? press : describe(element);
    if (press) press.dragged = true;
  }), true);
  window.addEventListener('drop', guard('drop', event => {
    if (!recording || inspecting || !event.isTrusted) return;
    const raw = eventTarget(event), source = dragSource;
    dragSource = null;
    if (!raw || raw.closest?.('input,textarea') || raw.isContentEditable) return;
    const target = interactive(raw), files = event.dataTransfer?.files?.length || 0;
    flushAll();
    // An element of this page dragged onto another: a replayable drag step (the engines replay it with the browser's own
    // drag and drop). Files from the computer, or something dragged in from elsewhere, stay a manual step.
    if (!files && source?.selector && source.element?.isConnected !== false) { emitDrag(source, target, event.clientX, event.clientY); return; }
    const targetSelector = selectorFor(target);
    emit({ kind: 'manual', label: ((files ? 'Drop ' + files + (files === 1 ? ' file' : ' files') : 'Drag ' + (source ? source.label : 'an item')) + ' onto ' + labelFor(target) + ' manually').slice(0, 300),
      selector: source ? source.selector : targetSelector, candidates: source ? source.candidates : undefined,
      hints: { ...((source ? source.hints : safeHints(target, targetSelector)) || {}), dropSelector: targetSelector, dropX: Math.round(event.clientX), dropY: Math.round(event.clientY) },
      x: event.clientX, y: event.clientY, path: pointerPath.slice() });
  }), true);
  window.addEventListener('dragend', () => { dragSource = null; }, true);

  // Keyboard shortcuts (Control, Alt or Meta with a letter, a digit or a named key) are actions of their own; editing
  // keys inside a field (select all, copy, paste, cut, undo, word moves) are represented by the field's final fill.
  const namedKeys = ['Enter', 'Tab', 'Escape', 'Backspace', 'Delete', 'Home', 'End', 'ArrowLeft', 'ArrowUp', 'ArrowRight', 'ArrowDown', 'PageUp', 'PageDown'];
  function shortcutKey(event) {
    if (/^Key[A-Z]$/.test(event.code)) return event.code.slice(3).toLowerCase();
    if (/^Digit[0-9]$/.test(event.code)) return event.code.slice(5);
    if (event.key === ' ') return 'Space';
    return namedKeys.includes(event.key) ? event.key : '';
  }
  window.addEventListener('keydown', guard('keydown', event => {
    if (inspecting) {
      if (event.key === 'Escape') { event.preventDefault(); event.stopImmediatePropagation(); setInspecting(false); send({ type: 'inspectCancelled' }); }
      return;
    }
    if (!recording || !event.isTrusted || event.repeat) return;
    watchShadowRoots(event);
    clearTimeout(hoverTimer);
    if (event.isComposing) return;
    flushMultilineEnter();
    const element = eventTarget(event);
    if (element?.matches('select,option')) return;
    if (element instanceof HTMLInputElement && ['date', 'datetime-local', 'month', 'time', 'week', 'range', 'color'].includes(element.type)) return;
    if (element instanceof HTMLInputElement && ['checkbox', 'radio'].includes(element.type) && (event.key === ' ' || element.type === 'radio' && ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(event.key))) return;
    const isEditable = element?.matches('input,textarea') || element?.isContentEditable;
    const keys = ['Enter', 'Tab', 'Escape', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Home', 'End', 'PageUp', 'PageDown'];
    if ((event.ctrlKey || event.metaKey || event.altKey) && !keys.includes(event.key) && event.key !== ' '
        && !['Control', 'Alt', 'Shift', 'Meta', 'AltGraph', 'OS'].includes(event.key) && !(event.ctrlKey && event.code === 'Space')) {
      const editing = isEditable && (event.getModifierState?.('AltGraph') || event.ctrlKey && event.altKey
        || !event.altKey && /^Key[ACVXYZ]$/.test(event.code) || ['Backspace', 'Delete'].includes(event.key));
      if (editing) return;
      const key = shortcutKey(event);
      if (!key) { diagnose('unsupported', 'keydown', 'A keyboard shortcut was not recorded: replay can press letters, digits and named keys (such as Enter or Escape) with Control, Alt, Shift or Meta.'); return; }
      flushAll();
      const combination = [event.ctrlKey ? 'Control' : '', event.altKey ? 'Alt' : '', event.shiftKey ? 'Shift' : '', event.metaKey ? 'Meta' : '', key].filter(Boolean).join('+');
      emit({ kind: 'key', label: 'Press ' + combination, selector: selectorFor(element), value: combination });
      return;
    }
    // A newline is part of the final multiline value; recording Enter as well
    // would insert it a second time (or submit before the final fill).
    if (event.key === 'Enter' && !event.ctrlKey && !event.altKey && !event.metaKey
        && (element instanceof HTMLTextAreaElement || element?.isContentEditable)) {
      const key = event.shiftKey ? 'Shift+Enter' : 'Enter';
      const pending = { insertedNewline: false, at: absoluteNow(), step: { kind: 'key', label: 'Press ' + key, selector: selectorFor(element), value: key } };
      pendingMultilineEnter = pending; lastKeyTime = performance.now();
      setTimeout(() => { if (pendingMultilineEnter === pending) flushMultilineEnter(); }, 0);
      return;
    }
    if (!isEditable && ['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End', ' '].includes(event.key)) beginScrollGesture(element);
    // Deleting outside a text field (a selected item, say) is an action; inside a field the final fill holds it.
    if (!keys.includes(event.key) && !(event.key === ' ' && !isEditable) && !(!isEditable && ['Backspace', 'Delete'].includes(event.key))) return;
    // Cursor-position keys inside text controls are already represented by the final fill.
    if (isEditable && ['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
    flushAll();
    if (event.key === 'Enter' || event.key === ' ') lastKeyTime = performance.now();
    const modifiers = [event.ctrlKey ? 'Control' : '', event.altKey ? 'Alt' : '', event.shiftKey ? 'Shift' : '', event.metaKey ? 'Meta' : ''].filter(Boolean);
    const key = event.key === ' ' ? 'Space' : event.key;
    emit({ kind: 'key', label: 'Press ' + [...modifiers, key].join('+'), selector: selectorFor(element), value: [...modifiers, key].join('+') });
  }), true);

  window.addEventListener('pointermove', guard('pointermove', event => {
    const target = eventTarget(event);
    if (inspecting) { inspectorTarget = target; highlight(target); return; }
    if (!recording || !event.isTrusted) return;
    if (dragGesture && (event.buttons || dragGesture.type === 'touch') && Math.hypot(event.clientX - dragGesture.x, event.clientY - dragGesture.y) > 3) beginScrollGesture(dragGesture.target);
    const now = performance.now();
    // About 60 samples per second, so replay can follow the actual hand movement instead of a coarse outline.
    if (now - lastSample >= 16) {
      pointerPath.push({ x: event.clientX, y: event.clientY, t: Math.round(now - pointerStarted) });
      if (pointerPath.length > 600) pointerPath.shift();
      lastSample = now;
    }
    clearTimeout(hoverTimer);
    const element = interactive(target);
    if (!element?.matches('[aria-haspopup]:not([aria-haspopup="false"]),[role="menuitem"],[data-autoweaver-hover]')) { lastHoverSelector = ''; return; }
    // The element is described once, when the pointer has rested on it, not on every move over it.
    hoverTimer = setTimeout(guard('hover', () => {
      if (!recording || inspecting || !element.isConnected) return;
      const selector = selectorFor(element);
      if (lastHoverSelector === selector) return;
      flushAll();
      emit({ kind: 'move', label: 'Hover ' + labelFor(element), selector, x: event.clientX, y: event.clientY, path: pointerPath.slice(), optional: true });
      lastHoverSelector = selector; pointerPath = []; pointerStarted = performance.now();
    }), 850);
  }), true);

  const onScroll = guard('scroll', event => {
    if (!recording || inspecting) return;
    const element = event.target === document ? null : event.target;
    if (element && (!(element instanceof Element) || isOwn(element))) return;
    if (!scrollGesture || performance.now() > scrollGesture.until || !scrollGesture.targets.has(element)) return;
    // One scroll gesture fires many events: the scrolled element is described at its first one, not at every event.
    const same = pendingScroll && pendingScrollTarget === element ? pendingScroll : null;
    const selector = same ? same.selector : element ? selectorFor(element) : '';
    if (pendingScroll && pendingScroll.selector !== selector) flushScroll();
    if (!pendingScroll) pendingScrollAt = absoluteNow();
    if (press) press.scrolled = true;
    pendingScrollTarget = element;
    pendingScroll = { kind: 'scroll', label: same ? same.label : element ? 'Scroll ' + labelFor(element) : 'Scroll page', selector, x: element ? element.scrollLeft : scrollX, y: element ? element.scrollTop : scrollY,
      fingerprint: same ? same.fingerprint : startFingerprint(element, 'scroll') };
    clearTimeout(scrollTimer); scrollTimer = setTimeout(flushScroll, 250);
  });
  window.addEventListener('scroll', onScroll, true);

  for (const method of ['pushState', 'replaceState']) {
    const original = history[method];
    history[method] = function (...args) {
      const previousUrl = location.href;
      if (recording) flushAll();
      scrollGesture = dragGesture = null;
      const result = Reflect.apply(original, this, args);
      if (isTop && recording && previousUrl !== location.href) { flushAll(); emit({ kind: 'navigate', label: 'Page changed', url: location.href, value: 'checkpoint' }); }
      return result;
    };
  }
  window.addEventListener('popstate', () => { scrollGesture = dragGesture = null; if (isTop && recording) { flushAll(); emit({ kind: 'navigate', label: 'History navigation', url: location.href, value: 'checkpoint' }); } });
  window.addEventListener('hashchange', () => { if (isTop && recording) { flushAll(); emit({ kind: 'navigate', label: 'Page anchor changed', url: location.href, value: 'checkpoint' }); } });
  // Leaving the page: buffered typing is sent while the document is still active (beforeunload), and again at pagehide.
  window.addEventListener('beforeunload', guard('unload', () => { if (recording) flushAll(); }), true);
  window.addEventListener('pagehide', guard('unload', () => { if (recording) flushAll(); else flush(); }), true);
  window.addEventListener('blur', () => {
    if (!recording) return;
    setTimeout(() => {
      const frame = document.activeElement;
      if (!(frame instanceof HTMLIFrameElement)) return;
      let sameOrigin = false; try { sameOrigin = !!frame.contentWindow.document; } catch (_) { }
      if (!sameOrigin) send({ type: 'warning', message: 'This frame comes from another website: the Studio cannot record inside it. Record that part in a Background run, or add a manual handoff step.' });
      else { let joined = false; try { joined = !!frame.contentWindow.__autoweaver; } catch (_) { } if (!joined) diagnose('dropped', 'frame', 'The recorder is not running inside this frame (the page wrote it without loading a document): actions inside it are not recorded.'); }
    }, 0);
  });

  function focus(selector) {
    const { elements, error } = safeQuery(selector);
    if (error) return false;
    if (elements.length !== 1 || typeof elements[0].focus !== 'function') return false;
    elements[0].focus({ preventScroll: true });
    return elements[0].getRootNode().activeElement === elements[0];
  }

  function isFocused(selector) {
    const { elements, error } = safeQuery(selector);
    if (error || elements.length !== 1) return false;
    const element = elements[0], active = element.getRootNode().activeElement;
    return active === element || element.isContentEditable && element.contains(active);
  }

  function apiInput(element) {
    if (!(element instanceof Element) || isOwn(element)) return null;
    // Include descendants of rich-text fields, including plaintext-only editing hosts.
    if (element.isContentEditable) {
      while (element.parentElement?.isContentEditable) element = element.parentElement;
    }
    const editable = element instanceof HTMLTextAreaElement || element.isContentEditable
      || element instanceof HTMLInputElement && ['text', 'search', 'email', 'password', 'tel', 'url', 'number'].includes(element.type)
      || element instanceof HTMLSelectElement && !element.multiple;
    return editable && !element.readOnly && !disabledForInput(element) ? element : null;
  }

  function apiContextTarget(expectedId) {
    if (recording || inspecting || !apiContextElement?.isConnected || performance.now() - apiContextTime > 120000
      || expectedId !== undefined && expectedId !== apiContextId || apiInput(apiContextElement) !== apiContextElement) return null;
    const element = apiContextElement;
    const selector = selectorFor(element);
    const { elements, error } = safeQuery(selector);
    if (error || elements.length !== 1 || elements[0] !== element) return null;
    // Never derive the menu label from a field's current text, value or selected option.
    const label = sensitive(element) ? 'Sensitive field' : clean(element.getAttribute('aria-label') || element.labels?.[0]?.textContent
      || element.getAttribute('placeholder') || element.getAttribute('title') || element.getAttribute('name') || element.id || 'Text input').slice(0, 90);
    return { contextId: apiContextId, selector, label, tag: element.localName, inputType: element.getAttribute('type') || '',
      sensitive: sensitive(element), url: location.href };
  }

  function takeApiContextTarget() {
    if (apiContextTakenId === apiContextId || performance.now() - apiContextTime > 5000) return null;
    apiContextTakenId = apiContextId;
    return apiContextTarget();
  }

  // Click receipts. Replay arms a probe on the intended element just before it presses
  // the mouse, then asks whether the trusted press, release and click actually reached
  // that element. A hand on the mouse can turn a replayed click into a stray click or a
  // drag; only a receipt proves the target received it. Listeners are registered at
  // document start, in the capture phase, so page handlers cannot hide the events.
  let clickProbe = null;
  function armClick(selector, button, id) {
    const { elements, error } = safeQuery(selector);
    if (error || elements.length !== 1 || typeof window.chrome?.webview?.postMessage !== 'function') { clickProbe = null; return false; }
    const element = elements[0];
    // A label activates its control: clicking the label surface is clicking the control.
    const surfaces = [element, ...Array.from(element.labels || [])];
    clickProbe = { id: String(id), selector, button: button === 'right' ? 2 : 0, surfaces, sent: new Set(),
      down: false, up: false, clicks: 0, dbl: false, context: false, stray: false, strayClick: false, strayUp: false, downNode: null, swapped: false };
    return true;
  }
  function disarmClick(id) { if (clickProbe?.id === String(id)) clickProbe = null; }
  function clickState(id) {
    const probe = clickProbe;
    if (!probe || probe.id !== String(id)) return null;
    return { down: probe.down, up: probe.up, clicks: probe.clicks, dbl: probe.dbl, context: probe.context, stray: probe.stray, strayClick: probe.strayClick, strayUp: probe.strayUp, swapped: probe.swapped };
  }
  function probeHit(probe, event) {
    const path = event.composedPath();
    if (probe.surfaces.some(surface => path.includes(surface))) return true;
    // Frameworks may replace the element between press and release; the selector still identifies it.
    try { const { elements } = safeQuery(probe.selector); return elements.length === 1 && path.includes(elements[0]); }
    catch (_) { return false; }
  }
  function observeClick(event) {
    const probe = clickProbe;
    if (!probe || !event.isTrusted) return;
    let phase;
    switch (event.type) {
      case 'pointerdown': case 'mousedown': if (event.button !== probe.button) return; phase = 'down'; break;
      case 'pointerup': case 'mouseup': if (event.button !== probe.button) return; phase = 'up'; break;
      case 'click': phase = 'click'; break;
      case 'dblclick': phase = 'dblclick'; break;
      case 'contextmenu': phase = 'contextmenu'; break;
      default: return;
    }
    const hit = probeHit(probe, event);
    if (!hit) { probe.stray = true; if (phase === 'click') probe.strayClick = true; if (phase === 'up') probe.strayUp = true; }
    else if (phase === 'down') { probe.down = true; if (!probe.downNode) probe.downNode = event.target; }
    // Released on a different element than the one pressed: the page replaced it during the press.
    else if (phase === 'up') { probe.up = true; if (probe.downNode && !event.composedPath().includes(probe.downNode)) probe.swapped = true; }
    else if (phase === 'click') probe.clicks++;
    else if (phase === 'dblclick') probe.dbl = true;
    else probe.context = true;
    // Pointer and mouse events describe the same press: report each fact once. The host also
    // polls clickState; messages carry the receipt across a navigation the click starts.
    const key = phase === 'click' ? `click:${hit}:${probe.clicks}` : `${phase}:${hit}`;
    if (probe.sent.has(key)) return;
    probe.sent.add(key);
    send({ type: 'clickProbe', id: probe.id, phase, hit });
  }
  for (const type of ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click', 'dblclick', 'contextmenu'])
    window.addEventListener(type, observeClick, { capture: true, passive: true });

  // Read-only, for monitoring and data steps: the single element the selector names, as text, HTML, value or one attribute.
  // Ambiguous or missing targets return a count instead of a guess; password fields are never read.
  function readTarget(selector, mode) {
    const { elements, error } = safeQuery(selector);
    if (error) return { count: 0, error };
    if (elements.length !== 1) return { count: elements.length };
    const element = elements[0];
    if (sensitive(element)) return { count: 1, error: 'Password fields are never read.' };
    const value = mode === 'html' ? element.outerHTML : mode === 'value' ? String(element.value ?? element.textContent ?? '')
      : mode.startsWith('attr:') ? element.getAttribute(mode.slice(5)) : (element.innerText ?? element.textContent ?? '').replace(/ /g, ' ').trim();
    return { count: 1, value };
  }
  // Visual Change Detection: the single matching element, brought into view, and its box in this document's viewport.
  function rectOf(selector) {
    const { elements, error } = safeQuery(selector);
    if (error) return { count: 0, error };
    if (elements.length !== 1) return { count: elements.length };
    elements[0].scrollIntoView({ block: 'center', inline: 'center' });
    const r = elements[0].getBoundingClientRect();
    return { count: 1, x: r.left, y: r.top, width: r.width, height: r.height };
  }
  // 0.20.6 (live editing): the run's instruction overlay, in the bottom-right corner while a Studio run is running or
  // paused. It lives in the recorder's own overlay (closed shadow root, pointer-events none), so target matching, page
  // outlines and recording ignore it (isOwn); the host hides it for screenshots and sets it again on every new document.
  // Run shortcuts are app-owned chrome, outside this document and all browser screenshots.
  // Only wording in the question's actual naming element is eligible, never an answer or an arbitrary page sentence.
  function captureQuestionWording(event) {
    let range, selected = window.getSelection();
    if (selected && !selected.isCollapsed && selected.rangeCount === 1) range = selected.getRangeAt(0).cloneRange();
    else {
      range = document.caretRangeFromPoint?.(event.clientX, event.clientY);
      if (!range || range.startContainer.nodeType !== 3) return null;
      const node = range.startContainer, text = node.nodeValue || ''; let start = range.startOffset, end = start;
      const part = c => !!c && !/[\s,;:?!()]/.test(c);
      while (start > 0 && part(text[start - 1])) start--;
      while (end < text.length && part(text[end])) end++;
      range.setStart(node, start); range.setEnd(node, end);
    }
    const node = range.startContainer.nodeType === 1 ? range.startContainer : range.startContainer.parentElement;
    const group = targets?.questionGroup(node);
    if (!group || !group.el.contains(range.endContainer)) return null;
    const named = [...group.el.children].filter(e => e.matches('legend,h1,h2,h3,h4,h5,h6,[role="heading"]'));
    for (const id of (group.el.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean)) {
      const label = group.el.getRootNode().getElementById?.(id); if (label) named.push(label);
    }
    if (!named.some(e => e.contains(range.startContainer) && e.contains(range.endContainer))) return null;
    const wording = clean(range.toString()), original = group.name;
    if (!wording || wording.length > 120 || original.length > 1000) return null;
    const at = original.indexOf(wording);
    if (at < 0 || original.indexOf(wording, at + wording.length) >= 0) return null;
    const pattern = original.slice(0, at) + '$IGNORE$' + original.slice(at + wording.length);
    if (!targets.questionMatches(original, { pattern, prefix: false })) return null;
    return { id: ++questionContextId, group: group.el, original, pattern, time: performance.now() };
  }
  function questionContextInfo(id) {
    const q = questionContext;
    if (!recording || !q || id != null && id !== q.id || performance.now() - q.time > 30000 || !q.group.isConnected) return null;
    const now = targets?.questionGroup(q.group.querySelector('legend,h1,h2,h3,h4,h5,h6,[role="heading"],input,button,select,textarea,div'));
    if (!now || now.el !== q.group || now.name !== q.original) return null;
    return { id: q.id, original: q.original, pattern: q.pattern, url: pageUrl() };
  }
  window.__autoweaver = Object.freeze({ setRecordingNest, questionContextInfo, rectOf, findTarget, listScroller: hints => targets ? targets.listScroller(hints) : '', boxOf, readTarget, probe, targetScroll, targetStructure, setRecording, flush: flushAll, flushLocal: flush, pendingSince, recorderStats: () => JSON.parse(JSON.stringify(recorderStats)), setInspecting, resolve, read, verify, apiField, chooseSelector, candidatesFor, scrollInfo, setScroll, smoothIntoView, smoothScrollTo, smoothState, smoothCancel, selectInfo, focus, isFocused, apiContextTarget, takeApiContextTarget, pointer, hidePointer: () => { if (overlay) overlay.pointer.style.display = 'none'; }, selectorFor, armClick, disarmClick, clickState, state: () => ({ recording, inspecting, recordingFrameReady }) });
  // A frame that loads while recording or inspecting is on joins in.
  if (!isTop) { try { const s = window.top.__autoweaver?.state?.(); if (s?.recording) setRecording(true); if (s?.inspecting) setInspecting(true); } catch (_) { } }
})();
