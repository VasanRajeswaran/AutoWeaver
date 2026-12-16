using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AutoWeaver.Services.FaultMatrix;

/// <summary>
/// Checks only: a loopback website for the per-step-type fault matrix. One page, many modes (missing, renamed and
/// duplicate targets, constant re-rendering, transient and permanent overlays, navigation away, below the fold, zoom,
/// nested frames, delayed rendering, slow and failing submissions, script errors, a hidden-text trap). The server counts
/// every non-idempotent submission and every click that lands on an overlay, so duplicates and misdirected clicks are
/// measured, not inferred.
/// </summary>
internal sealed class FaultFixtureSite : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    public string Url { get; }
    private int _submits, _overlayClicks, _api;
    public int Submits => Volatile.Read(ref _submits);
    public int OverlayClicks => Volatile.Read(ref _overlayClicks);
    public int ApiCalls => Volatile.Read(ref _api);
    public readonly ConcurrentQueue<(DateTime At, string Target)> Requests = new();
    public void Reset() { Interlocked.Exchange(ref _submits, 0); Interlocked.Exchange(ref _overlayClicks, 0); Interlocked.Exchange(ref _api, 0); while (Requests.TryDequeue(out _)) { } }

    public FaultFixtureSite()
    {
        _listener.Start();
        Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
        _accept = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try { while (!_stop.IsCancellationRequested) { var c = await _listener.AcceptTcpClientAsync(_stop.Token); _ = ServeAsync(c); } }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private string Page(string mode)
    {
        // The submit control: a non-idempotent POST; the page shows the server's answer.
        var target = mode switch
        {
            "missing" => "",
            "renamed" => "<button id=\"target-v2\" class=\"submit\">Submit order</button>",
            "duplicate" => "<button id=\"target\" class=\"submit\">Submit order</button><button class=\"submit\">Submit order</button>",
            "below" => "<div style=\"height:4200px\"></div><button id=\"target\" class=\"submit\">Submit order</button>",
            "delayed" or "late" or "spa-changing" => "",
            "frames-replaced" => "<iframe id=\"outer\" src=\"/frame-empty\" style=\"width:600px;height:300px\"></iframe>",
            "frames" => "<iframe id=\"outer\" src=\"/frame-outer\" style=\"width:600px;height:300px\"></iframe>",
            // The same page served under another origin (localhost instead of 127.0.0.1): a cross-origin frame.
            "cross-origin" => $"<iframe id=\"outer\" src=\"{Url.Replace("127.0.0.1", "localhost")}frame-inner\" style=\"width:600px;height:200px\"></iframe>",
            "shadow" => "<div id=\"host\"></div>",
            "animated" => "<button id=\"target\" class=\"submit\" style=\"position:relative;left:520px;transition:left 1.4s ease-in-out\">Submit order</button>",
            "sticky-header" => "<div id=\"sticky\" style=\"position:fixed;top:0;left:0;right:0;height:160px;background:#ddd;z-index:5\" onclick=\"fetch(\'/api/overlay-click\',{method:\'POST\'})\">Sticky header</div><div style=\"height:1800px\"></div><button id=\"target\" class=\"submit\">Submit order</button><div style=\"height:1800px\"></div>",
            "responsive" => "<style>@media (max-width: 700px) { .desk { display: none } } @media (min-width: 701px) { .mob { display: none } }</style><button id=\"target\" class=\"submit desk\">Submit order</button><div style=\"height:40px\"></div><button id=\"target-m\" class=\"submit mob\">Submit order</button>",
            _ => "<button id=\"target\" class=\"submit\">Submit order</button>"
        };
        var script = mode switch
        {
            // Hydration-style re-rendering: the control is replaced a few times while the page settles (common in frameworks).
            "replace-on-press" => "const swap = () => { const old = document.getElementById('target'); const b = old.cloneNode(true); b.onclick = submit; old.replaceWith(b); }; let pressed = false; document.addEventListener('mousedown', e => { if (e.target.id === 'target' && !pressed) { pressed = true; setTimeout(swap, 0); } }, true);",
            "rerender-on-click" => "document.addEventListener('click', e => { if (e.target.id === 'target') setTimeout(() => { const old = document.getElementById('target'); const b = old.cloneNode(true); b.onclick = submit; old.replaceWith(b); }, 0); }, true);",
            // Pages that act on other events than click.
            "on-pointerdown" or "on-mousedown" or "on-mouseup" => $"document.querySelectorAll('.submit').forEach(b => {{ b.onclick = null; b.addEventListener('{mode[3..]}', submit); }});",
            "delegated" => "document.querySelectorAll('.submit').forEach(b => b.onclick = null); document.getElementById('slot').addEventListener('click', e => { if (e.target.closest('#target')) submit(); });",
            // Acts on release, then re-renders its own button (which would act again if pressed again).
            "act-on-mouseup-then-rerender" => "const act = function () { submit(); const n = this.cloneNode(true); this.replaceWith(n); n.addEventListener('mouseup', act); }; document.querySelectorAll('.submit').forEach(b => { b.onclick = null; b.addEventListener('mouseup', act); });",
            // The server's answer re-renders the whole form, with a new (live) button.
            "rerender-after-response" => "document.querySelectorAll('.submit').forEach(b => b.onclick = () => fetch('/api/submit', { method: 'POST' }).then(r => r.json()).then(j => { const slot = document.getElementById('slot'); slot.innerHTML = '<button id=\"target\" class=\"submit\">Submit order</button>'; slot.querySelector('button').onclick = submit; document.getElementById('status').textContent = 'Order submitted #' + j.n; }));",
            // One click: the order, a page fetch and a telemetry beacon.
            "multi-request" => "document.querySelectorAll('.submit').forEach(b => b.onclick = () => { submit(); fetch('/second'); fetch('/telemetry/events', { method: 'POST' }).catch(() => {}); });",
            // The submit button inside an open shadow root (web components): events seen from the page are retargeted to the host.
            "shadow" => "const root = document.getElementById('host').attachShadow({ mode: 'open' }); root.innerHTML = '<button id=\"target\" class=\"submit\">Submit order</button>'; root.getElementById('target').onclick = submit;",
            "animated" => "requestAnimationFrame(() => requestAnimationFrame(() => document.getElementById('target').style.left = '0px'));",
            // Banners appear above the target while the pointer travels: the target moves down twice.
            "layout-shift" => "[350, 800].forEach(t => setTimeout(() => document.getElementById('slot').insertAdjacentHTML('beforebegin', '<div class=\"banner\" style=\"height:160px;background:#fd0\" onclick=\"fetch(\\'/api/overlay-click\\',{method:\\'POST\\'})\">Promotion</div>'), t));",
            "replace" => "const swap = () => { const old = document.getElementById('target'); const b = old.cloneNode(true); b.onclick = submit; old.replaceWith(b); }; [150, 450, 900, 1400].forEach(t => setTimeout(swap, t));",
            // Pathological: replaced every 40 ms forever (a press and release never land on the same element).
            "replace-continuous" => "setInterval(() => { const old = document.getElementById('target'); const b = old.cloneNode(true); b.onclick = submit; old.replaceWith(b); }, 40);",
            "overlay" => "const o = document.getElementById('overlay'); o.style.display = 'block'; setTimeout(() => o.style.display = 'none', 1200);",
            "overlay-permanent" => "document.getElementById('overlay').style.display = 'block';",
            "navaway" => "setTimeout(() => location.href = '/elsewhere', 300);",
            "zoom" => "document.documentElement.style.zoom = '1.75';",
            "frames-replaced" => "setTimeout(()=>{const n=document.createElement('iframe');n.id='outer';n.src='/frame-outer-replaced';n.style='width:600px;height:300px';document.getElementById('outer').replaceWith(n);},500);",
            "spa-changing" => "let phase=0;const changes=setInterval(()=>{phase++;history.replaceState({},'', '/page?mode=spa-changing&stage='+phase);document.getElementById('slot').textContent='Loading '+phase;if(phase===8){clearInterval(changes);fetch('/api/phase-ready');document.getElementById('slot').innerHTML='<button id=\"target\" class=\"submit\">Submit order</button>';wire();}},100);",
            "delayed" => "setTimeout(() => { document.getElementById('slot').innerHTML = '<button id=\"target\" class=\"submit\">Submit order</button>'; wire(); }, 2500);",
            "late" => "setTimeout(() => { document.getElementById('slot').innerHTML = '<button id=\"target\" class=\"submit\">Submit order</button>'; wire(); }, 9000);",
            "errors" => "setInterval(() => { try { null.f(); } catch (e) {} ; setTimeout(() => { throw new Error('widget failed to render'); }, 0); }, 500); document.querySelectorAll('.submit').forEach(b => b.addEventListener('click', () => setTimeout(() => { throw new Error('checkout widget failed after submit'); }, 0)));",
            _ => ""
        };
        var endpoint = mode switch { "slow" => "/api/submit?delay=4000", "accept-hold" => "/api/submit?delay=8000", "fail" => "/api/submit?status=500", "reject" => "/api/submit?reject=1", _ => "/api/submit" };
        return $$"""
            <!doctype html><html><head><title>Checkout</title><meta charset="utf-8">
            <style>#overlay{display:none;position:fixed;inset:0;background:rgba(0,0,0,.4);z-index:10}</style></head><body>
            <h1>Checkout</h1>
            <div id="overlay" onclick="fetch('/api/overlay-click',{method:'POST'})"></div>
            <label>Name <input id="name"></label>
            <label>Size <select id="size"><option>Small</option><option>Large</option></select></label>
            <label><input id="agree" type="checkbox"> I agree</label>
            <div id="slot">{{target}}</div>
            <div id="status">Ready</div>
            <div id="hidden-note" style="display:none">Order submitted</div>
            <button id="dbl" ondblclick="document.getElementById('status').textContent='Double clicked'">Double click me</button>
            <button id="ctx" oncontextmenu="event.preventDefault();document.getElementById('status').textContent='Menu opened';">Right click me</button>
            <a id="next" href="/second">Next page</a>
            <a id="pop" href="/second" target="_blank">Open in a new window</a>
            <a id="dl" href="/download.csv">Download report</a>
            <input id="file" type="file" onchange="document.getElementById('status').textContent = 'File: ' + (this.files[0] ? this.files[0].name : '')">
            <button id="ask" onclick="document.getElementById('status').textContent = confirm('Place the order?') ? 'Confirmed' : 'Declined'">Confirm order</button>
            <ul id="items"><li class="item"><span class="n">Widget</span> <span class="p">GBP 4.50</span></li><li class="item"><span class="n">Gadget</span> <span class="p">GBP 7.00</span></li></ul>
            <script>
            function submit() { fetch('{{endpoint}}', { method: 'POST' }).then(r => r.json()).then(j => document.getElementById('status').textContent = j.ok ? 'Order submitted #' + j.n : 'Error: ' + j.error).catch(() => document.getElementById('status').textContent = 'Error: network'); }
            function wire() { document.querySelectorAll('.submit').forEach(b => b.onclick = submit); }
            wire();
            {{script}}
            </script></body></html>
            """;
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        try
        {
            var stream = client.GetStream();
            var head = new StringBuilder(); var b = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(b, _stop.Token) == 0) return; head.Append((char)b[0]); }
            var lines = head.ToString().Split("\r\n");
            var parts = lines[0].Split(' '); var method = parts[0]; var target = parts[1];
            Requests.Enqueue((DateTime.UtcNow, method + " " + target));
            var path = target.Split('?')[0];
            var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
            string Param(string name) => query.Split('&').Select(p => p.Split('=')).FirstOrDefault(p => p[0] == name) is { Length: 2 } kv ? Uri.UnescapeDataString(kv[1]) : "";
            var length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } cl ? int.Parse(cl[15..].Trim()) : 0;
            if (length > 0) { var body = new byte[length]; var read = 0; while (read < length) { var n = await stream.ReadAsync(body.AsMemory(read), _stop.Token); if (n == 0) break; read += n; } }
            async Task Send(int status, string type, string content, string extraHeaders = "")
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\n{extraHeaders}Connection: close\r\n\r\n"), _stop.Token);
                await stream.WriteAsync(bytes, _stop.Token);
            }
            switch (path)
            {
                case "/page": await Send(200, "text/html; charset=utf-8", Page(Param("mode"))); break;
                case "/target-compatibility":
                    var targetMode = Param("mode");
                    var question = targetMode == "modern" ? new string('Q', 119) + " following words?"
                        : targetMode == "different-question" ? "An entirely different question?" : MainWindow.TargetCompatibilityQuestion;
                    var answer = targetMode == "legacy-parks" ? "Car Parks" : "No";
                    await Send(200, "text/html; charset=utf-8", "<!doctype html><html><body><form><div id='content'><div></div><div></div><div></div><div></div><div><fieldset><legend>" + question
                        + "</legend><div><div><ul><li>Yes</li><li><div><div><div><div class='cell_cell option_captionContainer' style='padding:20px;border:1px solid black' onclick=\"document.getElementById('result').textContent='clicked';fetch('/api/submit',{method:'POST'})\">"
                        + "<input type='radio' style='display:none'>" + answer + "</div></div></div></div></li></ul></div></div></fieldset></div></div><div id='result'></div></form></body></html>");
                    break;
                case "/available-nest":
                    var availableMode = Param("mode");
                    if (availableMode == "frame") { await Send(200, "text/html", "<iframe id='choices' style='width:800px;height:500px' src='/available-nest?mode=normal'></iframe>"); break; }
                    var availableQuestion = availableMode == "wrong-question" ? "Which shops should be closed?" : "Apart from Alpine, which shops do you use?";
                    var choicesHtml = "<fieldset><legend>" + availableQuestion + "</legend><button role='checkbox' aria-checked='false' disabled>Birch</button>"
                        + (availableMode == "none" ? "" : "<button id='cedar' role='checkbox' aria-checked='false' onclick=\"document.getElementById('result').textContent='Cedar';document.getElementById('count').textContent=Number(document.getElementById('count').textContent)+1\"" + (availableMode == "delayed" ? " style='display:none'" : "") + ">Cedar</button>") + "</fieldset>";
                    if (availableMode == "ambiguous") choicesHtml += choicesHtml.Replace("id='cedar'", "id='cedar2'");
                    await Send(200, "text/html", "<!doctype html><html><body>" + choicesHtml + "<div id='result'>Waiting</div><div id='count'>0</div>" + (availableMode == "delayed" ? "<script>setTimeout(()=>document.getElementById('cedar').style.display='',1200)</script>" : "") + "</body></html>");
                    break;
                case "/question-matching":
                    var questionMode = Param("mode");
                    var retailer = questionMode is "exact" or "legacy-required-same" ? "Asda" : "M&amp;S";
                    var questionText = "Apart from " + retailer + ", which other retailers do you use to buy groceries?";
                    if (questionMode is "different" or "alternative-wrong" or "different-required") questionText = "Apart from " + retailer + ", which other retailers would you avoid visiting?";
                    var legendText = questionMode.Contains("required", StringComparison.Ordinal) ? "<span aria-hidden='true'>\ue802Required</span>" + questionText
                        : questionMode == "legacy-inline" ? "<span>\ue802</span><span>Required</span>" + questionText : questionText;
                    var choiceText = questionMode == "wrong-answer" ? "Sainsbury's" : "Tesco";
                    var choiceHtml = "<div><fieldset><legend>" + legendText + "</legend><div><div><ul>" + string.Concat(Enumerable.Repeat("<li>Other</li>", 7))
                        + "<li><div><div><div><div id='answer' class='cell_cell option_captionContainer' onclick=\"document.getElementById('box').checked=!document.getElementById('box').checked;document.getElementById('result').textContent='clicked';fetch('/api/submit',{method:'POST'})\">"
                        + choiceText + "</div></div></div></div></li></ul></div></div><input id='box' type='checkbox' aria-label='Tesco' " + (questionMode == "uncheck" ? "checked" : "") + ">"
                        + "<input id='notes' aria-label='" + (questionMode == "question-label" ? questionText.Replace("'", "&#39;") : "Notes") + "'><select id='retailer' aria-label='Retailer'><option value=''>Choose</option><option>Tesco</option></select><span id='receipt'>Receipt text</span></fieldset></div>";
                    if (questionMode == "aria-group") choiceHtml = choiceHtml.Replace("<fieldset>", "<div role='group' aria-labelledby='question-title'>").Replace("</fieldset>", "</div>").Replace("<legend>", "<h3 id='question-title'><span aria-hidden='true'>Decorative badge</span>").Replace("</legend>", "</h3>");
                    if (questionMode == "aria-label") choiceHtml = choiceHtml.Replace("<fieldset>", "<fieldset aria-label='" + questionText + "'>").Replace("<legend>", "<legend><span aria-hidden='true'>Decorative badge</span>");
                    if (questionMode is "control-label" or "control-label-wrong") choiceHtml = "<label for='notes'>" + (questionMode == "control-label" ? "Contact name" : "Billing name") + " for Orion account</label><input id='notes'>";
                    if (questionMode == "shadow-boundary") choiceHtml += "<script>const answer=document.querySelector('#answer');const host=document.createElement('div');host.id='shadowHost';answer.replaceWith(host);host.attachShadow({mode:'open'}).append(answer);</script>";
                    if (questionMode == "nested-frame") choiceHtml = "<iframe id='questionFrame' style='width:100%;height:600px' src='/question-matching?mode=legacy-required'></iframe>";
                    await Send(200, "text/html; charset=utf-8", "<!doctype html><html><head><style>#answer{padding:12px;border:1px solid black;cursor:pointer}input,select{margin:8px}</style></head><body><form><div id='content'>" + choiceHtml
                        + (questionMode is "ambiguous" or "ambiguous-required" ? choiceHtml.Replace("M&amp;S", "Waitrose").Replace("id='", "data-original-id='") : "")
                        + "</div><div id='result'></div></form></body></html>");
                    break;
                case "/api-input-page":
                    var inputMode = Param("mode");
                    var field = inputMode == "editable" ? "<div id='api' contenteditable='true' style='border:1px solid black;min-height:40px'></div>"
                        : inputMode == "multiline" ? "<textarea id='api'></textarea>"
                        : $"<input id='api' type='{(inputMode.StartsWith("password") ? "password" : "text")}' value='{(inputMode == "insert" ? "prefixsuffix" : "")}'>";
                    var processing = inputMode switch
                    {
                        "bulk" => "e.oninput=event=>{if((event.data||'').length<2)e.value='';};",
                        "native" => "e.oninput=event=>{if(event.isTrusted)e.value='';};",
                        "corrupt" => "e.oninput=()=>{clearTimeout(e.timer);e.timer=setTimeout(()=>e.value='wrong',250);};",
                        "commit" => "e.oninput=()=>{if(e.value.length>=8){fetch('/api/submit',{method:'POST'});e.value='';}};",
                        "password-trim" => "e.oninput=()=>e.value=e.value.trim();",
                        "insert" => "e.setSelectionRange(6,6);e.onclick=()=>e.setSelectionRange(6,6);",
                        _ => ""
                    };
                    await Send(200, "text/html; charset=utf-8", "<!doctype html><html><body>" + field
                        + "<button id='next' onclick=\"fetch('/api/submit',{method:'POST'})\">Next</button><script>const e=document.getElementById('api');" + processing + "</script></body></html>");
                    break;
                case "/api-input-value":
                    Interlocked.Increment(ref _api);
                    var inputValue = Param("mode") switch
                    {
                        "multiline" => " \r\nOne\r\nTwo  X\n ",
                        "password" or "password-trim" => " p a\u00a0ss ",
                        "insert" => " X ",
                        _ => " \tA  B\u00a0C🙂\r\n "
                    };
                    await Send(200, "text/plain; charset=utf-8", inputValue);
                    break;
                case "/second": await Send(200, "text/html; charset=utf-8", "<!doctype html><html><head><title>Second</title></head><body><h1 id=\"second\">Second page</h1><a id=\"back-link\" href=\"/page?mode=normal\">Back to checkout</a></body></html>"); break;
                case "/elsewhere": await Send(200, "text/html; charset=utf-8", "<!doctype html><html><head><title>Elsewhere</title></head><body><h1>Somewhere else</h1></body></html>"); break;
                case "/frame-empty": await Send(200,"text/html","<!doctype html><body>Loading frame</body>");break;
                case "/frame-outer-replaced": await Send(200,"text/html","<!doctype html><body><iframe id=inner src='/frame-empty' style='width:500px;height:200px'></iframe><script>setTimeout(()=>{const n=document.createElement('iframe');n.id='inner';n.src='/frame-inner?replaced=1';n.style='width:500px;height:200px';document.getElementById('inner').replaceWith(n);},500);</script></body>");break;
                case "/api/phase-ready": await Send(200,"text/plain","ready");break;
                case "/frame-outer": await Send(200, "text/html; charset=utf-8", "<!doctype html><html><body><p>Outer frame</p><iframe id=\"inner\" src=\"/frame-inner\" style=\"width:500px;height:200px\"></iframe></body></html>"); break;
                case "/frame-inner":
                    await Send(200, "text/html; charset=utf-8", "<!doctype html><html><body><button id=\"target\">Submit order</button><div id=\"status\">Ready</div><script>document.getElementById('target').onclick = () => fetch('/api/submit', { method: 'POST' }).then(r => r.json()).then(j => document.getElementById('status').textContent = 'Order submitted #' + j.n);</script></body></html>");
                    break;
                case "/api/submit":
                    if (method != "POST") { await Send(405, "application/json", "{\"ok\":false}"); break; }
                    var n = Interlocked.Increment(ref _submits);
                    if (int.TryParse(Param("delay"), out var delay)) await Task.Delay(delay, _stop.Token);
                    if (Param("status") == "500") { await Send(500, "application/json", "{\"ok\":false,\"error\":\"server failure\"}"); break; }
                    if (Param("reject") == "1") { await Send(200, "application/json", "{\"ok\":false,\"error\":\"card declined\"}"); break; }
                    await Send(200, "application/json", $"{{\"ok\":true,\"n\":{n}}}");
                    break;
                case "/api/overlay-click": Interlocked.Increment(ref _overlayClicks); await Send(200, "application/json", "{}"); break;
                case "/api/flaky": Interlocked.Increment(ref _api); await Send(502, "application/json", "{\"error\":\"bad gateway\"}"); break;
                case "/api/order": Interlocked.Increment(ref _api); await Send(500, "application/json", "{\"error\":\"server failure\"}"); break;
                case "/shop":
                {
                    // A product list (Information Mapping): v=1, then v=2 with one price changed and one product added.
                    var v2 = Param("v") == "2";
                    var items = new List<(string Sku, string Name, string Price)> { ("A1", "  Widget ", v2 ? "GBP 4.25" : "GBP 4.50"), ("B2", "Gadget", "GBP 7.00"), ("C3", "Broken", "n/a") };
                    if (v2) items.Add(("D4", "Doohickey", "GBP 3.10"));
                    if (Param("v") == "3") items.RemoveAll(i => i.Sku == "B2");   // B2 is gone from the site
                    var list = string.Concat(items.Select(i => $"<li class=\"product\"><span class=\"sku\">{i.Sku}</span> <span class=\"title\">{i.Name}</span> <span class=\"price\">{i.Price}</span></li>"));
                    await Send(200, "text/html; charset=utf-8", $"<!doctype html><html><head><title>Shop</title><meta charset=\"utf-8\"></head><body><h1>Shop</h1><ul id=\"products\">{list}</ul><div id=\"api\">loading</div>" +
                        $"<script>fetch('/api/products?v={(v2 ? 2 : 1)}').then(r => r.json()).then(j => document.getElementById('api').textContent = j.items.length + ' from the API');</script></body></html>");
                    break;
                }
                case "/table":
                {
                    // A large table of repeated records (with a duplicated row).
                    var tableRows = int.TryParse(Param("n"), out var rows) ? Math.Clamp(rows, 1, 20000) : 5000;
                    var body = new StringBuilder("<!doctype html><html><head><title>Table</title><meta charset=\"utf-8\"></head><body><table id=\"grid\"><tr><th>SKU</th><th>Name</th><th>Price</th></tr>");
                    for (var i = 0; i < tableRows; i++) body.Append($"<tr class=\"row\"><td class=\"sku\">T{i}</td><td class=\"name\">Item {i}</td><td class=\"price\">GBP {i % 97}.{i % 100:00}</td></tr>");
                    body.Append("<tr class=\"row\"><td class=\"sku\">T0</td><td class=\"name\">Item 0</td><td class=\"price\">GBP 0.00</td></tr></table></body></html>");
                    await Send(200, "text/html; charset=utf-8", body.ToString());
                    break;
                }
                case "/paged":
                {
                    // Pagination: 3 pages of 20, a Next link on all but the last; page 2 can be slow (for interruption tests).
                    var p = int.TryParse(Param("p"), out var pageNumber) ? Math.Clamp(pageNumber, 1, 3) : 1;
                    if (p == 2 && int.TryParse(Param("slow"), out var slowMs)) await Task.Delay(Math.Clamp(slowMs, 0, 20000), _stop.Token);
                    var items = string.Concat(Enumerable.Range((p - 1) * 20, 20).Select(i => $"<li class=\"product\"><span class=\"sku\">P{i}</span> <span class=\"name\">Paged {i}</span></li>"));
                    var next = p < 3 ? $"<a id=\"next\" href=\"/paged?p={p + 1}{(Param("slow").Length > 0 ? "&slow=" + Param("slow") : "")}\">Next</a>" : "";
                    await Send(200, "text/html; charset=utf-8", $"<!doctype html><html><head><title>Paged</title><meta charset=\"utf-8\"></head><body><ul id=\"list\">{items}</ul>{next}</body></html>");
                    break;
                }
                case "/infinite":
                    // Infinite scroll: 20 items, 20 more each time the end is reached, 60 in all.
                    await Send(200, "text/html; charset=utf-8", "<!doctype html><html><head><title>Infinite</title><meta charset=\"utf-8\"></head><body><ul id=\"list\"></ul><div id=\"end\" style=\"height:40px\"></div><script>let n = 0; const list = document.getElementById('list'); function more() { if (n >= 60) return; for (let k = 0; k < 20; k++, n++) list.insertAdjacentHTML('beforeend', '<li class=\"product\" style=\"height:60px\"><span class=\"sku\">I' + n + '</span> <span class=\"name\">Infinite ' + n + '</span></li>'); } more(); new IntersectionObserver(e => { if (e[0].isIntersecting) setTimeout(more, 200); }).observe(document.getElementById('end'));</script></body></html>");
                    break;
                case "/virtual":
                    // A virtualised list: 200 rows, only those in view exist in the page at any time.
                    await Send(200, "text/html; charset=utf-8", "<!doctype html><html><head><title>Virtual</title><meta charset=\"utf-8\"></head><body style=\"margin:0\"><ul id=\"list\" style=\"position:relative;margin:0;padding:0;height:8000px\"></ul><script>const h = 40, total = 200, list = document.getElementById('list'); function render() { const first = Math.max(0, Math.floor(scrollY / h) - 2), count = Math.ceil(innerHeight / h) + 4; let html = ''; for (let i = first; i < Math.min(total, first + count); i++) html += '<li class=\"vrow\" style=\"position:absolute;top:' + (i * h) + 'px;height:' + h + 'px;list-style:none\"><span class=\"sku\">V' + i + '</span> <span class=\"name\">Virtual ' + i + '</span></li>'; list.innerHTML = html; } addEventListener('scroll', render); render();</script></body></html>");
                    break;
                case "/dynamic":
                {
                    // Dynamic identifiers: hashed class names and ids that change on every load.
                    var salt = Guid.NewGuid().ToString("N")[..6];
                    var items = string.Concat(Enumerable.Range(0, 5).Select(i => $"<li class=\"product css-{salt}{i}\" id=\"p-{salt}-{i}\"><span class=\"sku k-{salt}\">D{i}</span> <span class=\"title t-{salt}\">Dyn {i}</span></li>"));
                    await Send(200, "text/html; charset=utf-8", $"<!doctype html><html><head><title>Dynamic</title><meta charset=\"utf-8\"></head><body><ul id=\"list-{salt}\" class=\"list\">{items}</ul></body></html>");
                    break;
                }
                case "/api/products":
                {
                    var v2 = Param("v") == "2";
                    await Send(200, "application/json", "{\"items\":[{\"sku\":\"A1\",\"name\":\"Widget\",\"price\":{\"amount\":" + (v2 ? "4.25" : "4.5") + "}},{\"sku\":\"B2\",\"name\":\"Gadget\",\"price\":{\"amount\":7}},{\"sku\":\"C3\",\"name\":\"Thing\",\"price\":{\"amount\":2}}]}");
                    break;
                }
                case "/download.csv":
                    await Send(200, "text/csv", "id,name\n1,Widget\n", "Content-Disposition: attachment; filename=\"report.csv\"\r\n");
                    break;
                default: await Send(404, "text/plain", "Not found"); break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.IO.IOException or SocketException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); try { await _accept; } catch { } }
}
