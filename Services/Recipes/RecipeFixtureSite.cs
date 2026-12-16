using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AutoWeaver.Services.Recipes;
internal sealed class RecipeFixtureSite : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    internal string Url { get; }
    internal int ApiCalls;
    internal int PrefixVisits, ResumeVisits;
    internal bool NestedPage { get; set; }
    internal bool AmbiguousEntry { get; set; }
    internal bool ChoiceOverlay { get; set; }
    internal bool ConditionalSidePage { get; set; }
    internal bool KeepSideNestHidden { get; set; }
    internal bool DisclosurePage { get; set; }
    internal bool ExtraRequiredOnReveal { get; set; }
    internal bool NeverReveal { get; set; }
    internal bool Seasonal { get; set; } = true;
    internal bool ExpandedMiddle { get; set; }
    internal bool AriaRequiredMiddle { get; set; }
    internal bool UnrelatedRequiredForm { get; set; }
    internal ConcurrentQueue<string> Submissions { get; } = new();
    internal RecipeFixtureSite()
    {
        _listener.Start(); Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
        _accept = AcceptAsync();
    }
    private async Task AcceptAsync()
    {
        try { while (!_stop.IsCancellationRequested) { var client = await _listener.AcceptTcpClientAsync(_stop.Token); _ = ServeAsync(client); } }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }
    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        try
        {
            var stream = client.GetStream(); var buffer = new byte[1]; var header = new StringBuilder();
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            { if (header.Length > 32768 || await stream.ReadAsync(buffer, _stop.Token) == 0) return; header.Append((char)buffer[0]); }
            var route = header.ToString().Split(' ')[1];
            if (route == "/prefix") Interlocked.Increment(ref PrefixVisits);
            if (route == "/resume") Interlocked.Increment(ref ResumeVisits);
            string body, type;
            if (route.StartsWith("/hit?", StringComparison.Ordinal)) { Submissions.Enqueue(Uri.UnescapeDataString(route[5..])); body = "ok"; type = "text/plain"; }
            else if (route.StartsWith("/api", StringComparison.Ordinal)) { Interlocked.Increment(ref ApiCalls); body = "fixture-value"; type = "text/plain"; }
            else if (NestedPage) { body = NestedHtml; type = "text/html"; }
            else if(ConditionalSidePage){body=ConditionalSideHtml.Replace("AMBIGUOUS_ENTRY",AmbiguousEntry?"true":"false").Replace("CHOICE_OVERLAY",ChoiceOverlay?"true":"false").Replace("NEVER_REVEAL",NeverReveal?"true":"false").Replace("KEEP_NEST_HIDDEN",KeepSideNestHidden?"true":"false");type="text/html";}
            else if(DisclosurePage){body=DisclosureHtml.Replace("NEVER_REVEAL",NeverReveal?"true":"false").Replace("EXTRA_REQUIRED",ExtraRequiredOnReveal?"true":"false").Replace("UNRELATED_FORM",UnrelatedRequiredForm?"true":"false");type="text/html";}
            else { body = Html.Replace("SEASONAL", Seasonal ? "true" : "false").Replace("EXPANDED",ExpandedMiddle?"true":"false").Replace("ARIA_REQUIRED",AriaRequiredMiddle?"true":"false").Replace("UNRELATED_FORM",UnrelatedRequiredForm?"true":"false"); type = "text/html"; }
            var bytes = Encoding.UTF8.GetBytes(body);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"), _stop.Token);
            await stream.WriteAsync(bytes, _stop.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or System.IO.IOException or SocketException) { }
    }
    // Pure DOM fixture: no fetch, form submission, external resources or API calls.
    private const string NestedHtml = """
        <!doctype html><html><head><title>Local nested return</title></head><body>
        <main></main><output id="result">Idle</output>
        <script>
        const actions = [];
        const pages = [
          [['outer','Open folder',1]],
          [['inner','Unlock drawer',2]],
          [['mark','Mark document',2],['close','Close folder',3]],
          [['home','Return home',4]], []
        ];
        function show(index) {
          const main = document.querySelector('main');
          main.replaceChildren();
          for(const [id,caption,next] of pages[index]) {
            const button=document.createElement('button');
            button.type='button'; button.id=id; button.textContent=caption;
            button.onclick=()=>{
              actions.push(id);
              if(next!==index)show(next);
              document.querySelector('#result').textContent =
                actions.join(',') === 'outer,inner,mark,close,home' ? 'Complete once' : 'Pending';
            };
            main.append(button);
          }
        }
        show(0);
        </script></body></html>
        """;

    private const string ConditionalSideHtml = """
        <!doctype html><html><head><title>Local conditional side repair</title></head><body>
        <form onsubmit="return false"><fieldset><legend>Local entry choice</legend><div>
        <input id=entry type=radio name=entry required><div id=choice-face class="choice-face local-choice" aria-hidden=true>Choose locally</div>
        </div></fieldset><div role=radiogroup aria-required=true aria-label="Custom local choice"><div id=custom-entry role=radio aria-checked=false><span id=custom-face class="custom-face local-choice">Custom choice</span></div></div><label>Account detail<input id=account required></label>
        <button type=button id=reveal>Show reference</button>
        <section id=extra hidden><label>Reference detail<input id=reference required></label>
        <fieldset><legend>Local choice</legend><label><input id=alpha name=choice type=radio required>Alpha</label>
        <label><input id=beta name=choice type=radio required>Beta</label></fieldset></section>
        <div style="max-height:0;overflow:hidden" aria-hidden=true><label>Inactive Other<input aria-required=true></label></div>
        <button type=button id=finish>Finish local repair</button></form>
        <button type=button id=resume hidden>Return to parent</button><p id=result></p>
        <script>
        document.querySelector('#custom-entry').onclick=()=>document.querySelector('#custom-entry').setAttribute('aria-checked','true');
        let entryPresses=0,decoyPresses=0;
        if(AMBIGUOUS_ENTRY) {
          for(let i=0;i<2;i++){
            const decoy=document.createElement('button');decoy.type='button';decoy.className='duplicate-entry';
            decoy.textContent='Unrelated control';decoy.onclick=()=>decoyPresses++;document.body.append(decoy);
          }
        }
        if(CHOICE_OVERLAY) {
          const input=document.querySelector('#entry'), face=document.querySelector('#choice-face');
          input.parentElement.style.cssText='position:relative;width:180px;margin-top:1600px';
          input.style.cssText='position:absolute;inset:0;width:100%;height:100%;margin:0;opacity:0;z-index:4';
          face.style.cssText='height:56px;position:relative';
          const decoration=document.createElement('div');decoration.setAttribute('aria-hidden','true');
          face.replaceWith(decoration);decoration.append(face);
          input.onclick=()=>entryPresses++;
        } else document.querySelector('#choice-face').onclick=()=>document.querySelector('#entry').checked=true;
        document.querySelector('#reveal').onclick=()=>{if(!NEVER_REVEAL)setTimeout(()=>{document.querySelector('#extra').hidden=false;document.querySelector('#extra fieldset').hidden=KEEP_NEST_HIDDEN;},500);};
        document.querySelector('#finish').onclick=()=>{
          document.querySelectorAll('.duplicate-entry').forEach(e=>e.remove());
          if(!decoyPresses&&(!CHOICE_OVERLAY||entryPresses===1)&&document.querySelector('#custom-entry').getAttribute('aria-checked')==='true'&&document.querySelector('#entry').checked&&document.querySelector('#account').value==='account-value'&&document.querySelector('#reference').value==='reference-value'&&document.querySelector('input[name=choice]:checked'))document.querySelector('#resume').hidden=false;};
        document.querySelector('#resume').onclick=()=>document.querySelector('#result').textContent='Parent resumed';
        </script></body></html>
        """;
    private const string DisclosureHtml = """
        <!doctype html><html><head><meta charset="utf-8"><title>Local disclosure test</title>
        <style>body{font:18px system-ui;margin:50px}input,button{display:block;margin:20px;padding:12px}</style></head>
        <body><form onsubmit="return false"><label>Account detail<input id=account required></label>
        <button type=button id=reveal aria-expanded=false aria-controls=extra>Show reference</button>
        <section id=extra hidden><label>Reference detail<input id=reference required></label></section>
        <button type=button id=finish>Finish local test</button></form><p id=result></p>
        <script>
        if(UNRELATED_FORM)document.body.insertAdjacentHTML('beforeend','<form><label>Newsletter email<input required type=email></label></form>');
        document.querySelector('#reveal').onclick=()=>{if(NEVER_REVEAL)return;if(EXTRA_REQUIRED)document.querySelector('#extra').insertAdjacentHTML('beforeend','<label>Unrecorded required detail<input required></label>');document.querySelector('#extra').hidden=false;document.querySelector('#reveal').setAttribute('aria-expanded','true');};
        document.querySelector('#finish').onclick=()=>{document.querySelector('#result').textContent=document.querySelector('#account').value==='account-value'&&document.querySelector('#reference').value==='reference-value'&&!document.querySelector('#extra').hidden?'Local fields verified':'Incomplete fields';};
        </script></body></html>
        """;
    private const string Html = """
        <!doctype html><html><head><meta charset="utf-8"><title>Recipe fixture</title>
        <style>body{font:18px system-ui;margin:50px}input,button{display:block;margin:20px;padding:12px}</style></head>
        <body><main id="page"></main><script>
        let stage=1; const seasonal=SEASONAL;
        function render(){
          const variant=stage===2?(seasonal?'seasonal':'standard'):stage===1?'first':'final';
          if(stage===4){document.querySelector('main').innerHTML='<h1 id="done">Fixture completed</h1>';return;}
          const label=variant+' detail';
          document.querySelector('main').innerHTML='<h1>'+variant+' page</h1><form><fieldset><legend>'+variant+' page</legend><label for="'+variant+'">'+label+'</label><input id="'+variant+'" autocomplete="off"><button type="button" id="next'+stage+'">Continue '+variant+'</button></fieldset></form>';
          if(stage===2 && EXPANDED){
            document.querySelector('form').insertAdjacentHTML('afterbegin','<label>Top detail<input id=top required></label>');
            document.querySelector('button').insertAdjacentHTML('beforebegin','<label>Bottom detail<input id=bottom required></label>');
          }
          if(stage===2 && ARIA_REQUIRED){
            document.querySelector('button').insertAdjacentHTML('beforebegin','<div role=radiogroup aria-label=Delivery aria-required=true><div role=radio tabindex=0 aria-label=Standard aria-checked=false>Standard</div><div id=express role=radio tabindex=0 aria-label=Express aria-checked=false>Express</div></div>');
            document.querySelectorAll('[role=radio]').forEach(e=>e.onclick=()=>{document.querySelectorAll('[role=radio]').forEach(x=>x.setAttribute('aria-checked',String(x===e)));});
          }
          if(stage===2 && UNRELATED_FORM)document.querySelector('main').insertAdjacentHTML('beforeend','<form><label>Newsletter email<input id=newsletter required type=email></label></form>');
          document.querySelector('button').onclick=async()=>{let value=document.querySelector('#'+variant).value;
            if(stage===2 && EXPANDED){
              if(!document.querySelector('form').checkValidity()){await fetch('/hit?invalid-required',{method:'POST'});return;}
              value+='|'+document.querySelector('#top').value+'|'+document.querySelector('#bottom').value;
            }
            if(stage===2 && ARIA_REQUIRED && !document.querySelector('[role=radio][aria-checked=true]')){await fetch('/hit?invalid-aria',{method:'POST'});return;}
            await fetch('/hit?'+stage+'='+encodeURIComponent(value),{method:'POST'});stage++;render();};
        } render();
        </script></body></html>
        """;
    public async ValueTask DisposeAsync()
    { _stop.Cancel(); _listener.Stop(); try { await _accept; } catch (OperationCanceledException) { } _stop.Dispose(); }
}
