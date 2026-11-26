using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Produces standalone, reviewable Playwright ESM without interpolating data into executable source.</summary>
public static class ScriptExporter
{
    private static string Js(string value) => JsonSerializer.Serialize(value);
    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    private static string LocatorPart(string part)
    {
        // Item identity (0.20.4): the same native CSS the Background engine uses (TargetMatch.ItemCss).
        if (TargetMatch.ItemCss(part) is { } item) return $".locator({Js(item.Container)})" + (item.Target.Length > 0 ? $".locator({Js(item.Target)})" : "");
        if (!part.StartsWith("role=", StringComparison.Ordinal)) return $".locator(resolve({Js(part)}))";
        var match = Regex.Match(part, "^role=([a-z][a-z0-9-]*)\\[name=(.+)\\]$");
        if (!match.Success) throw new InvalidDataException("Invalid role selector.");
        var name = JsonSerializer.Deserialize<string>(match.Groups[2].Value) ?? throw new InvalidDataException("Role selector name is missing.");
        return $".getByRole({Js(match.Groups[1].Value)}, {{ name: resolve({Js(name)}), exact: true }})";
    }

    // Shadow boundaries are syntax only outside quoted CSS/text-selector strings.
    private static IEnumerable<string> SelectorSegments(string selector)
    {
        var start = 0;
        var quote = '\0';
        var escaped = false;
        for (var index = 0; index < selector.Length; index++)
        {
            var character = selector[index];
            if (escaped) { escaped = false; continue; }
            if (character == '\\') { escaped = true; continue; }
            if (quote != '\0') { if (character == quote) quote = '\0'; continue; }
            if (character is '\'' or '"') { quote = character; continue; }
            if (!selector.AsSpan(index).StartsWith(" >>> ", StringComparison.Ordinal)) continue;
            yield return selector[start..index];
            index += 4;
            start = index + 1;
        }
        yield return selector[start..];
    }

    public static string ToPlaywright(Workflow workflow, string? userAgent = null)
    {
        WorkflowStore.Validate(workflow);
        if (workflow.UseAiRecovery || workflow.Steps.Any(s => s.Enabled && s.Kind == "agent"))
            throw new InvalidDataException("Hosted AI steps and recovery run inside AutoWeaver's supervised worker. Export this workflow as JSON to preserve those capabilities.");
        if (workflow.Steps.Any(s => s.Enabled && WorkflowLogic.IsNewKind(s.Kind)) || WorkflowLogic.UsesFlow(workflow))
            throw new InvalidDataException("Conditions, variables, Change Detection, Data Fetch, Download File and API steps run inside AutoWeaver. Export this workflow as JSON to keep them.");
        BrowserSettingsStore.ValidateUserAgent(userAgent ?? "");
        var output = new StringBuilder();
        output.AppendLine("// Exported by AutoWeaver. Save as workflow.mjs.");
        output.AppendLine("// Setup: npm install patchright; npx patchright install chromium");
        output.AppendLine("// Run: node workflow.mjs. Supply {{variables}} through environment variables.");
        output.AppendLine("// This runs in a separate browser profile. Sign-in state is not exported.");
        output.AppendLine("// API inputs use a fresh GET per step (Node 18+). AutoWeaver's browser VPN and daily schedules are not exported.");
        output.AppendLine("// Semantic clicks use Playwright's input backend; native AutoWeaver pointer microtiming is not reproduced.");
        if (workflow.StartUrl.Contains("practice.autoweaver.local", StringComparison.OrdinalIgnoreCase))
            output.AppendLine("// The practice.autoweaver.local host is served inside AutoWeaver only. Replace its URLs before external replay.");
        var context = "{ viewport: null" + (string.IsNullOrEmpty(userAgent) ? "" : ", userAgent: " + Js(userAgent)) + " }";
        output.AppendLine(Runtime.Replace("__AUTOWEAVER_CONTEXT_OPTIONS__", context, StringComparison.Ordinal));
        output.AppendLine($"  console.log({Js("Workflow: " + workflow.Name)});");
        var slots = StepNests.Slots(workflow, workflow.Steps);
        // A nest may not start with navigation on every run, so only a plain first navigate replaces the start page visit.
        if (slots.FirstOrDefault() is not { Nest: null } firstSlot || firstSlot.Steps[0] is not { Kind: "navigate", Value: not "checkpoint" })
            output.AppendLine($"  await page.goto(resolve({Js(workflow.StartUrl)}), {{ waitUntil: 'domcontentloaded' }});");
        var slotOf = new Dictionary<WorkflowStep, NestSlot>(ReferenceEqualityComparer.Instance);
        foreach (var slot in slots) foreach (var member in slot.Steps) slotOf[member] = slot;
        var emittedNests = new HashSet<StepNest>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < workflow.Steps.Count; index++)
        {
            var step = workflow.Steps[index];
            if (!step.Enabled)
            {
                output.AppendLine($"  // Step {index + 1} is disabled.");
                continue;
            }
            if (slotOf[step] is { Nest: { } nest } nestSlot)
            {
                if (!emittedNests.Add(nest))
                {
                    output.AppendLine($"  // Step {index + 1} belongs to {Js(nest.Name)}; it is exported with that nest above.");
                    continue;
                }
                var choice = $"nest{index}";
                output.AppendLine();
                output.AppendLine($"  // Randomized nest {Js(nest.Name)}: exactly one of {nestSlot.Steps.Count} steps runs each time.");
                if (nest.Mode == StepNests.RotateMode)
                    output.AppendLine("  // AutoWeaver takes this nest's steps in turn; a standalone script keeps no state between runs, so it picks at random.");
                output.AppendLine($"  const {choice} = Math.floor(Math.random() * {nestSlot.Steps.Count});");
                output.AppendLine($"  console.log({Js(nest.Name + ": chose step ")} + ({choice} + 1) + {Js($" of {nestSlot.Steps.Count}")});");
                for (var option = 0; option < nestSlot.Steps.Count; option++)
                {
                    var member = nestSlot.Steps[option];
                    output.AppendLine($"  if ({choice} === {option}) {{");
                    EmitStep(member, workflow.Steps.IndexOf(member));
                    output.AppendLine("  }");
                }
                continue;
            }
            EmitStep(step, index);
        }
        output.AppendLine("  assertNoPendingEvents(); console.log('Workflow completed.');");
        output.AppendLine("} finally {");
        output.AppendLine("  await browser.close();");
        output.AppendLine("}");
        return output.ToString();

        void EmitStep(WorkflowStep step, int index)
        {
            output.AppendLine();
            output.AppendLine($"  // Step {index + 1}: {step.Kind}");
            output.AppendLine($"  console.log({Js($"{index + 1}. {step.Label}")});");
            output.AppendLine($"  page = requirePage({Js(step.Context.Page)}); checkDialogs();");
            var optionalHover = step.Kind == "move" && step.Optional;
            output.AppendLine($"  page.setDefaultTimeout({(optionalHover ? Math.Min(step.TimeoutMs, 1500) : step.TimeoutMs)});");
            if (step.Kind != "wait" && step.DelayMs > 0)
                output.AppendLine($"  await delay({step.DelayMs});");
            if (step.Url.Length > 0 && step.Kind is not ("navigate" or "newTab" or "waitUrl" or "wait" or "manual" or "back" or "reload" or "screenshot"))
                output.AppendLine($"  assertOrigin(page.url(), resolve({Js(step.Url)}));");
            // A response check starts listening before the action (the response may arrive while it runs).
            if (step.Outcome is { Kind: "response", Network: { } expected })
                output.AppendLine($"  const response{index} = waitForMatchingResponse(page, {Js(expected.UrlContains)}, {Js(expected.Method)}, {step.Outcome.TimeoutMs});");
            if (optionalHover) output.AppendLine("  try {");
            var scope = "page" + string.Concat(step.Context.Frames.Select(f => $".frameLocator(resolve({Js(f)}))"));
            var target = scope + string.Concat(SelectorSegments(step.Selector)
                .Select(LocatorPart));
            if (step.Candidates.Count > 0 && step.Kind != "waitHidden")
            {
                var alternatives = new[] { step.Selector }.Concat(step.Candidates).Where(s => s.Length > 0)
                    .Select(s => "() => " + scope + string.Concat(SelectorSegments(s).Select(LocatorPart)));
                output.AppendLine($"  const target{index} = await chooseTarget([{string.Join(", ", alternatives)}], {step.TimeoutMs});");
                target = $"target{index}";
            }
            var value = $"resolve({Js(step.Value)})";
            if (step.IsApiValue)
            {
                // Resolve once per step execution, and never treat the fetched response as a template.
                output.AppendLine("  try {");
                value = $"apiValue{index}";
                output.AppendLine($"  const {value} = await fetchApiValue({Js(step.ApiEndpoint)}, {step.TimeoutMs});");
            }
            if (step.Path.Count > 0 && step.Kind is "click" or "doubleClick" or "rightClick" or "fill" or "type" or "select" or "check" or "uncheck")
                output.AppendLine($"  await replayPath({JsonSerializer.Serialize(step.Path.Select(p => new { x = p.X, y = p.Y, t = p.T }))}, {(step.Selector.Length > 0 ? target : "null")}, {{ x: {Number(step.X)}, y: {Number(step.Y)} }});");
            switch (step.Kind)
            {
                case "navigate":
                    output.AppendLine(step.Value == "checkpoint"
                        ? $"  await page.waitForURL(url => url.href === new URL(resolve({Js(step.Url)})).href, {{ timeout: {step.TimeoutMs} }});"
                        : $"  await page.goto(resolve({Js(step.Url)}), {{ waitUntil: 'domcontentloaded', timeout: {step.TimeoutMs} }});");
                    break;
                case "click":
                case "doubleClick":
                case "rightClick":
                    if (step.Selector.Length > 0)
                    {
                        var action = step.Kind == "doubleClick" ? "dblclick()" : step.Kind == "rightClick" ? "click({ button: 'right' })" : "click()";
                        output.AppendLine($"  await {target}.{action};");
                    }
                    else
                    {
                        var options = step.Kind == "doubleClick" ? ", { clickCount: 2 }" : step.Kind == "rightClick" ? ", { button: 'right' }" : "";
                        output.AppendLine("  // Coordinate clicks require the original viewport and page layout.");
                        output.AppendLine($"  await page.mouse.move({Number(step.X)}, {Number(step.Y)}, {{ steps: 12 }});");
                        output.AppendLine($"  await page.mouse.click({Number(step.X)}, {Number(step.Y)}{options});");
                    }
                    break;
                case "fill":
                    output.AppendLine($"  await {target}.fill({value});");
                    output.AppendLine($"  await verifyOutcome(page, {target}, 'value', {value}, {step.TimeoutMs});"); break;
                case "type":
                    if (step.Selector.Length > 0) output.AppendLine($"  await {target}.focus();");
                    output.AppendLine($"  await page.keyboard.insertText({value});");
                    break;
                case "select": output.AppendLine($"  await selectOption({target}, {value});"); break;
                case "check": output.AppendLine($"  await {target}.check();"); break;
                case "uncheck": output.AppendLine($"  await {target}.uncheck();"); break;
                case "key":
                    output.AppendLine(step.Selector.Length > 0 ? $"  await {target}.press({value});" : $"  await page.keyboard.press({value});");
                    break;
                case "scroll":
                    output.AppendLine(step.Selector.Length > 0
                        ? $"  await {target}.evaluate((element, point) => element.scrollTo(point.x, point.y), {{ x: {Number(step.X)}, y: {Number(step.Y)} }});"
                        : $"  await page.evaluate(point => window.scrollTo(point.x, point.y), {{ x: {Number(step.X)}, y: {Number(step.Y)} }});");
                    break;
                case "move":
                    if (step.Path.Count > 0)
                    {
                        output.AppendLine("  // Recorded pointer path: viewport coordinates, not semantic element positions.");
                        output.AppendLine($"  await replayPath({JsonSerializer.Serialize(step.Path.Select(p => new { x = p.X, y = p.Y, t = p.T }))}, {(step.Selector.Length > 0 ? target : "null")}, {{ x: {Number(step.X)}, y: {Number(step.Y)} }});");
                    }
                    else if (step.Selector.Length > 0) output.AppendLine($"  await {target}.hover();");
                    else output.AppendLine($"  await page.mouse.move({Number(step.X)}, {Number(step.Y)}, {{ steps: 12 }});");
                    break;
                case "drag":
                    {
                        // Drop point: the recorded fraction of the drop target's box (0.20.4 drag contract).
                        var drop = scope + string.Concat(SelectorSegments(step.Value).Select(LocatorPart));
                        output.AppendLine($"  {{ const dropBox = await {drop}.boundingBox();");
                        output.AppendLine($"    await {target}.dragTo({drop}, {{ targetPosition: dropBox ? {{ x: dropBox.width * {Number(step.X)}, y: dropBox.height * {Number(step.Y)} }} : undefined }}); }}");
                    }
                    break;
                case "wait": output.AppendLine($"  await delay({step.DelayMs});"); break;
                case "manual": output.AppendLine($"  await manual({Js(step.Value.Length > 0 ? step.Value : step.Label)});"); break;
                case "waitFor": output.AppendLine($"  await {target}.click({{ trial: true }}); // Check readiness without clicking."); break;
                case "waitHidden": output.AppendLine($"  await {target}.waitFor({{ state: 'hidden' }});"); break;
                case "waitText":
                    output.AppendLine($"  await waitForText({target}, {value}, {step.TimeoutMs});");
                    break;
                case "assertText":
                    output.AppendLine($"  if (!(await {target}.innerText()).includes({value})) throw new Error('Text assertion failed at step {index + 1}.');");
                    break;
                case "waitUrl":
                    output.AppendLine(!string.IsNullOrWhiteSpace(step.Value)
                        ? $"  await page.waitForURL(url => url.href.includes({value}), {{ timeout: {step.TimeoutMs} }});"
                        : $"  await page.waitForURL(url => url.href === new URL(resolve({Js(step.Url)})).href, {{ timeout: {step.TimeoutMs} }});");
                    break;
                case "extract":
                    var variableName = step.Value.StartsWith("{{", StringComparison.Ordinal) && step.Value.EndsWith("}}", StringComparison.Ordinal)
                        ? step.Value[2..^2] : step.Value;
                    output.AppendLine($"  variables[{Js(variableName)}] = (await {target}.innerText()).trim();");
                    break;
                case "screenshot":
                    output.AppendLine($"  await page.screenshot({{ path: {Js($"step-{index + 1:000}.png")} }});");
                    break;
                case "back": output.AppendLine($"  await page.goBack({{ waitUntil: 'domcontentloaded', timeout: {step.TimeoutMs} }});"); break;
                case "reload": output.AppendLine($"  await page.reload({{ waitUntil: 'domcontentloaded', timeout: {step.TimeoutMs} }});"); break;
                case "newTab": output.AppendLine($"  await openTab({value}, resolve({Js(step.Url)}), {step.TimeoutMs});"); break;
                case "switchTab": output.AppendLine($"  await requirePage({value}).bringToFront();"); break;
                case "closeTab": output.AppendLine($"  await closeTab({value});"); break;
                case "expectPopup": output.AppendLine($"  armPopup(page, {value});"); break;
                case "waitPopup": output.AppendLine($"  await finishPopup({value}, {step.TimeoutMs});"); break;
                case "upload": output.AppendLine($"  await {target}.setInputFiles(absolutePath({value}));"); break;
                case "download": output.AppendLine($"  armDownload(page, {value});"); break;
                case "waitDownload": output.AppendLine($"  await finishDownload({value}, {step.TimeoutMs});"); break;
                case "dialog": output.AppendLine($"  armDialog(page, {value}, resolve({Js(step.Selector)}));"); break;
                default: throw new InvalidDataException($"Cannot export unsupported action: {step.Kind}");
            }
            output.AppendLine("  checkDialogs();");
            if (step.Outcome is { Kind: "response", Network: { } network })
                output.AppendLine($"  await verifyResponse(await response{index}, {Js(network.Status)}, {Js(network.JsonPath)}, {Js(network.JsonExpected)}, {(network.RejectApplicationErrors ? "true" : "false")});");
            else if (step.Outcome is { } outcome)
            {
                var outcomeTarget = outcome.Kind == "url" ? "null" : outcome.Selector.Length > 0
                    ? scope + string.Concat(SelectorSegments(outcome.Selector).Select(LocatorPart)) : target;
                var outcomeValue = outcome.Expected.Contains("{{input}}", StringComparison.Ordinal)
                    ? $"resolveOutcome({Js(outcome.Expected)}, {value})" : $"resolve({Js(outcome.Expected)})";
                output.AppendLine($"  await verifyOutcome(page, {outcomeTarget}, {Js(outcome.Kind)}, {outcomeValue}, {outcome.TimeoutMs});");
            }
            if (optionalHover)
            {
                output.AppendLine("  } catch (error) {");
                output.AppendLine("    if (error.name !== 'TimeoutError') throw error;");
                output.AppendLine($"    console.warn('Skipped optional hover at step {index + 1}: target was unavailable.');");
                output.AppendLine("  }");
            }
            if (step.IsApiValue)
            {
                output.AppendLine("  } catch (error) {");
                output.AppendLine($"    throw new Error(error instanceof ApiInputError ? error.message : 'API-backed step {index + 1} failed. The fetched value was omitted from this error.');");
                output.AppendLine("  }");
            }
        }
    }

    private const string Runtime = """
import { chromium } from 'patchright';
import { createInterface } from 'node:readline/promises';
import { stdin, stdout } from 'node:process';
import { isAbsolute, dirname } from 'node:path';
import { mkdir, copyFile, rm } from 'node:fs/promises';
import { constants } from 'node:fs';
import { randomUUID } from 'node:crypto';

const variables = Object.assign(Object.create(null), process.env);
function resolve(text) {
  return text.replace(/\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}/g, (_, name) => {
    if (!Object.hasOwn(variables, name)) throw new Error(`Missing runtime variable: ${name}`);
    return String(variables[name]);
  });
}
const delay = ms => new Promise(done => setTimeout(done, ms));
class ApiInputError extends Error {}
async function fetchApiValue(endpoint, timeoutMs) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const response = await fetch(endpoint, {
      method: 'GET', redirect: 'manual', credentials: 'omit', cache: 'no-store', signal: controller.signal,
      headers: { 'Cache-Control': 'no-cache, no-store', Pragma: 'no-cache', Accept: 'text/plain, application/json;q=0.9, */*;q=0.1' }
    });
    if (!response.ok) throw new ApiInputError(response.status >= 300 && response.status < 400
      ? 'API endpoint redirected. Enter its final URL so each step makes exactly one request.'
      : `API endpoint returned HTTP ${response.status}. The step was stopped.`);
    if (Number(response.headers.get('content-length')) > 400000) throw new ApiInputError('API response is too large (maximum 400 KB / 100,000 characters).');
    const contentType = response.headers.get('content-type') || '';
    const charset = /charset\s*=\s*"?([^;" ]+)/i.exec(contentType)?.[1]?.toLowerCase();
    if (charset && !['utf-8', 'utf8', 'us-ascii'].includes(charset)) throw new ApiInputError('API input requires a UTF-8 text response.');
    const chunks = []; let size = 0;
    if (response.body) {
      const reader = response.body.getReader();
      try {
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          size += value.byteLength;
          if (size > 400000) throw new ApiInputError('API response is too large (maximum 400 KB / 100,000 characters).');
          chunks.push(value);
        }
      } finally { reader.releaseLock(); }
    }
    const bytes = new Uint8Array(size); let offset = 0;
    for (const chunk of chunks) { bytes.set(chunk, offset); offset += chunk.byteLength; }
    let text;
    try { text = new TextDecoder('utf-8', { fatal: true }).decode(bytes); }
    catch { throw new ApiInputError('API response was not valid UTF-8 text.'); }
    const mediaType = contentType.split(';', 1)[0].trim().toLowerCase();
    if (mediaType === 'application/json' || mediaType.endsWith('+json')) {
      let value;
      try { value = JSON.parse(text); }
      catch { throw new ApiInputError('API response declared JSON but was not valid JSON.'); }
      text = typeof value === 'string' ? value : value === null || typeof value !== 'object' ? text.trim() : text;
    }
    if (text.length > 100000) throw new ApiInputError('API response is too large (maximum 100,000 characters).');
    return text;
  } catch (error) {
    if (error instanceof ApiInputError) throw error;
    throw new ApiInputError(controller.signal.aborted
      ? 'API input timed out. The step was stopped without using a previous value.'
      : 'API input could not be fetched. No previous value was used.');
  } finally { clearTimeout(timer); controller.abort(); }
}
function assertOrigin(actual, expected) {
  if (new URL(actual).origin !== new URL(expected).origin)
    throw new Error('Step stopped: the browser is on a different origin than the recording.');
}
async function manual(message) {
  const prompt = createInterface({ input: stdin, output: stdout });
  try { await prompt.question(`${message}\nPress Enter when ready to continue: `); }
  finally { prompt.close(); }
}
async function waitForText(locator, expected, timeout) {
  const deadline = Date.now() + timeout;
  do {
    if (await locator.count() === 1 && (await locator.innerText({ timeout: Math.max(100, deadline - Date.now()) })).includes(expected)) return;
    await delay(100);
  } while (Date.now() < deadline);
  throw new Error('Timed out waiting for expected text.');
}
async function selectOption(locator, value) {
  const options = await locator.locator('option').evaluateAll(elements => elements.map(option => ({ value: option.value, label: option.label })));
  if (options.some(option => option.value === value)) return locator.selectOption({ value });
  if (options.filter(option => option.label === value).length === 1) return locator.selectOption({ label: value });
  throw new Error('Select option was not found or its label is ambiguous.');
}
const browser = await chromium.launch({ headless: false });
const context = await browser.newContext(__AUTOWEAVER_CONTEXT_OPTIONS__);
let page = await context.newPage();
const pages = new Map([['main', page]]), popups = new Map(), downloads = new Map(), dialogs = new Map();
const armedPopupPages = new Set(), armedDownloadPages = new Set();
let unexpectedDialog = false;
function watchPage(p) {
  p.on('dialog', async dialog => {
    const action = dialogs.get(p); dialogs.delete(p);
    try { if (!action) { unexpectedDialog = true; await dialog.dismiss(); }
      else if (action.value === 'accept') await dialog.accept(action.prompt); else await dialog.dismiss();
    } catch { unexpectedDialog = true; }
  });
}
watchPage(page);
function checkDialogs() { if (unexpectedDialog) throw new Error('Unexpected or unhandled browser dialog.'); }
function requirePage(name) { const p = pages.get(name); if (!p || p.isClosed()) throw new Error('Page alias is unavailable.'); return p; }
async function openTab(name, url, timeout) {
  if (pages.has(name) || popups.has(name)) throw new Error('Page alias already exists.');
  const p = await context.newPage(); pages.set(name, p); watchPage(p);
  await p.goto(url, { waitUntil: 'domcontentloaded', timeout });
}
async function closeTab(name) { if (name === 'main') throw new Error('Keep main page open.'); await requirePage(name).close(); pages.delete(name); }
function armPopup(p, name) {
  if (pages.has(name) || popups.has(name) || armedPopupPages.has(p)) throw new Error('A popup is already armed or alias exists.');
  armedPopupPages.add(p);
  popups.set(name, new Promise(done => p.once('popup', popup => { armedPopupPages.delete(p); watchPage(popup); done(popup); })));
}
async function timed(promise, timeout) {
  let timer;
  try { return await Promise.race([promise, new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('Expected browser event did not arrive.')), timeout); })]); }
  finally { clearTimeout(timer); }
}
async function finishPopup(name, timeout) {
  if (!popups.has(name)) throw new Error('Arm popup before its trigger.');
  const p = await timed(popups.get(name), timeout); popups.delete(name); pages.set(name, p);
  await p.waitForLoadState('domcontentloaded', { timeout });
}
function absolutePath(path) { if (!isAbsolute(path)) throw new Error('File path must be absolute.'); return path; }
function armDownload(p, name) {
  absolutePath(name);
  if (downloads.has(name) || armedDownloadPages.has(p)) throw new Error('A download is already armed.');
  armedDownloadPages.add(p);
  downloads.set(name, new Promise(done => p.once('download', item => { armedDownloadPages.delete(p); done(item); })));
}
async function finishDownload(name, timeout) {
  if (!downloads.has(name)) throw new Error('Arm download before its trigger.');
  const item = await timed(downloads.get(name), timeout), temp = name + '.' + randomUUID() + '.partial';
  try { await mkdir(dirname(name), { recursive: true }); await item.saveAs(temp); await copyFile(temp, name, constants.COPYFILE_EXCL); }
  finally { await rm(temp, { force: true }); }
  downloads.delete(name);
}
function armDialog(p, value, prompt) { if (dialogs.has(p)) throw new Error('Dialog already armed.'); dialogs.set(p, { value, prompt }); }
function assertNoPendingEvents() { checkDialogs(); if (popups.size || downloads.size || dialogs.size) throw new Error('An expected browser event was not completed.'); }
async function chooseTarget(factories, timeout) {
  const deadline = Date.now() + timeout;
  do {
    const primary = factories[0](), primaryCount = await primary.count();
    if (primaryCount > 1) throw new Error('Ambiguous primary target.');
    if (primaryCount === 1) return primary;
    let selected = null, handle = null;
    try {
      for (const factory of factories.slice(1)) {
        const target = factory(), n = await target.count();
        if (n > 1) throw new Error('Ambiguous fallback target.');
        if (n === 1) {
          if (!selected) { selected = target; handle = await target.elementHandle(); }
          else if (!await target.evaluate((element, prior) => element === prior, handle)) throw new Error('Fallback targets disagree.');
        }
      }
      if (selected) return selected;
    } finally { await handle?.dispose(); }
    await delay(100);
  } while (Date.now() < deadline);
  const error = new Error('Target not found.'); error.name = 'TimeoutError'; throw error;
}
function resolveOutcome(text, input) {
  return text.replace(/\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}/g, (match, name) => name === 'input' ? input : resolve(match));
}
// Network & Console Intelligence: the response that must follow an action (same rules as AutoWeaver).
function waitForMatchingResponse(p, urlPart, method, timeout) {
  const pattern = urlPart.includes('*') ? new RegExp('^' + urlPart.split('*').map(s => s.replace(/[.+?^${}()|[\]\]/g, '\$&')).join('.*') + '$', 'i') : null;
  return p.waitForResponse(r => (!method || r.request().method().toUpperCase() === method.toUpperCase())
    && (pattern ? pattern.test(r.url()) : urlPart ? r.url().toLowerCase().includes(urlPart.toLowerCase()) : ['xhr', 'fetch', 'document'].includes(r.request().resourceType())), { timeout });
}
function statusAccepted(spec, status) {
  spec = (spec || '2xx').trim().toLowerCase();
  if (spec === 'any') return true;
  return spec.split(',').map(s => s.trim()).some(part => /^[1-5]xx$/.test(part) ? Math.floor(status / 100) === +part[0]
    : part.includes('-') ? status >= +part.split('-')[0] && status <= +part.split('-')[1] : +part === status);
}
async function verifyResponse(response, statusSpec, jsonPath, expected, rejectApplicationErrors) {
  const where = response.request().method() + ' ' + response.url().split('?')[0];
  if (!statusAccepted(statusSpec, response.status())) throw new Error(`${where} returned HTTP ${response.status()}; expected ${statusSpec || '2xx'}.`);
  if (!jsonPath && !rejectApplicationErrors) return;
  let body = null; try { body = await response.json(); } catch (_) { if (jsonPath) throw new Error(`${where}: the response is not JSON.`); return; }
  if (rejectApplicationErrors && body && typeof body === 'object' && !Array.isArray(body)) {
    if (Array.isArray(body.errors) && body.errors.length) throw new Error(`${where} reported errors in a successful response.`);
    if (body.success === false || body.ok === false) throw new Error(`${where} reported failure in a successful response.`);
  }
  if (!jsonPath) return;
  let value = body;
  for (const part of jsonPath.replace(/^\$\.?/, '').match(/[^.[\]]+|\[\d+\]/g) || []) value = value == null ? undefined : value[part.startsWith('[') ? +part.slice(1, -1) : part];
  if (value === undefined) throw new Error(`${where}: ${jsonPath} is not in the response.`);
  const actual = typeof value === 'string' ? value : JSON.stringify(value);
  if (expected && actual !== expected) throw new Error(`${where}: ${jsonPath} is ${actual}, expected ${expected}.`);
}
async function verifyOutcome(p, target, kind, expected, timeout) {
  const deadline = Date.now() + timeout;
  do {
    let passed = false;
    if (kind === 'url') passed = p.url().includes(expected);
    else {
      const count = await target.count();
      if (count > 1) throw new Error('Ambiguous outcome target.');
      if (!count) passed = kind === 'hidden';
      else if (kind === 'visible') passed = await target.isVisible();
      else if (kind === 'hidden') passed = !await target.isVisible();
      else if (kind === 'value') passed = await target.evaluate(e => 'value' in e ? e.value : e.textContent) === expected;
      else if (kind === 'text') passed = (await target.innerText()).includes(expected);
      else if (kind === 'checked') passed = await target.isChecked();
      else if (kind === 'unchecked') passed = !await target.isChecked();
    }
    if (passed) return;
    await delay(100);
  } while (Date.now() < deadline);
  throw new Error('Required outcome was not observed. The action was not repeated.');
}
async function replayPath(points, locator = null, recorded = { x: 0, y: 0 }) {
  let dx = 0, dy = 0;
  if (locator) {
    await locator.scrollIntoViewIfNeeded();
    const box = await locator.boundingBox();
    if (!box) throw new Error('Pointer target is not visible.');
    dx = box.x + box.width / 2 - recorded.x;
    dy = box.y + box.height / 2 - recorded.y;
  }
  let last = 0;
  for (const point of points.slice(-80)) {
    await delay(Math.min(65, Math.max(10, point.t - last)));
    await page.mouse.move(point.x + dx, point.y + dy);
    last = point.t;
  }
}

try {
""";
}
