using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Recipes;
using Microsoft.Playwright;

namespace AutoWeaver;
public partial class MainWindow
{
    internal static async Task CheckRecipeProbeAsync(string report)
    {
        if(!TestIsolation.Active)throw new InvalidOperationException("Isolation required");
        File.WriteAllText(report,"Constant probe function / separate data arguments / fresh evidence: actual browser checks\n");
        void Check(string name,bool ok){File.AppendAllText(report,(ok?"PASS ":"FAIL ")+name+"\n");if(!ok)throw new InvalidOperationException(name);}
        await using var site=new RecipeFixtureSite();await using var otherOrigin=new RecipeFixtureSite();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));var ct=timeout.Token;
        async Task Exercise(string engine,Func<string,Task<string>> evaluate,Func<string,Task> navigate,Func<IReadOnlyList<WorkflowStep>,CancellationToken,Task<RecipeTargetState[]>> read,Func<bool,CancellationToken,Task<RecipePageState>> capture)
        {
            // A local, non-submitting form: no click handlers, network calls or live-site data.
            await navigate(site.Url);
            // Evaluate ownership and hit testing without dispatching any input.
            var overlayCases = await evaluate("""
                (() => {
                    const resolve = (
                """ + PlaywrightWorkflowRunner.ChoiceOverlayScript + """
                    );
                    const host=document.createElement('div');
                    host.style.cssText='position:fixed;z-index:2147483647;top:20px;left:20px;width:200px;height:56px';
                    document.body.append(host);
                    try {
                        host.innerHTML='<input type=radio style="position:absolute;inset:0;z-index:3;width:100%;height:100%;margin:0;opacity:0"><div aria-hidden="true"><div style="height:56px">Option</div></div>';
                        const face=host.lastChild.firstChild, input=host.firstChild;
                        const cases=[resolve(face)===input, Array.isArray(resolve(face,input))];
                        input.disabled=true;cases.push(!resolve(face));input.disabled=false;
                        const extra=input.cloneNode();host.prepend(extra);cases.push(!resolve(face));extra.remove();
                        const blocker=document.createElement('div');blocker.style.cssText='position:absolute;inset:0;z-index:8';
                        host.append(blocker);cases.push(!resolve(face));blocker.remove();
                        face.parentElement.removeAttribute('aria-hidden');cases.push(!resolve(face));
                        face.parentElement.setAttribute('aria-hidden','true');
                        input.type='checkbox';cases.push(resolve(face)===input);
                        input.replaceWith(extra);cases.push(!resolve(face,input));
                        extra.style.opacity='1';cases.push(!resolve(face));
                        return JSON.stringify(cases);
                    } finally { host.remove(); }
                })()
                """);
            var outcomes = JsonSerializer.Deserialize<bool[]>(overlayCases)!;
            string[] cases = ["resolves transparent radio", "validates pinned radio", "rejects disabled input", "rejects multiple choices",
                "rejects unrelated cover", "requires decorative markup", "resolves transparent checkbox", "rejects replaced input", "rejects opaque input"];
            for (var i=0;i<cases.Length;i++) Check(engine+" choice overlay "+cases[i], outcomes[i]);
            await evaluate("(() => {document.body.innerHTML='<form onsubmit=\"return false\"><label>Top detail<input id=top required></label><label>Middle detail<input id=middle required></label><label>Bottom detail<input id=bottom required></label></form>';return 'ready';})()");
            await evaluate("(() => {document.body.insertAdjacentHTML('beforeend','<section id=hidden-fixture hidden><label>Deferred detail<input id=deferred></label></section>');return 'ready';})()");
            var hiddenStep=new WorkflowStep{Kind="fill",Url=site.Url,Selector="item=legacy-unresolvable",Hints=new(){Tag="input",Role="textbox",Label="Deferred detail",Name="Deferred detail"}};
            var hiddenState=(await read([hiddenStep],ct))[0];
            Check(engine+" semantic hidden target identified without actionable permission",hiddenState.Outcome=="hidden"&&!hiddenState.Unique&&hiddenState.TargetIdentity!=null);
            await evaluate("(() => {document.querySelector('#hidden-fixture').insertAdjacentHTML('beforeend','<label>Deferred detail<input></label>');return 'ready';})()");
            Check(engine+" duplicate hidden targets remain ambiguous",(await read([hiddenStep],ct))[0].Outcome=="ambiguous");
            await evaluate("(() => {document.querySelector('#hidden-fixture').remove();return 'ready';})()");
            Check(engine+" absent hidden target is not deferred",(await read([hiddenStep],ct))[0].Outcome=="none");
            await evaluate("(() => {document.body.insertAdjacentHTML('beforeend','<div id=choice-test><input id=choice-input type=radio><div id=choice-face class=\"choice-face local-choice\" aria-hidden=true>Choose locally</div><button id=choice-finish>Finish fixture</button></div>');return 'ready';})()");
            var wrapperStep=new WorkflowStep{Kind="click",Url=site.Url,Selector="#choice-face",Hints=new(){Tag="div",Text="Choose locally",Classes=["choice-face","local-choice"]}};
            Check(engine+" mixed wrapper containing a button is not a choice proxy",(await read([wrapperStep],ct))[0].ChoiceControlIdentity.Length==0);
            await evaluate("(() => {document.querySelector('#choice-finish').remove();return 'ready';})()");
            var wrapperState=(await read([wrapperStep],ct))[0];
            Check(engine+" decorative sibling binds to exactly one native choice",wrapperState.Unique&&wrapperState.ChoiceControlIdentity.Length>0);
            await evaluate("(() => {document.querySelector('#choice-test').insertAdjacentHTML('beforeend','<input type=radio>');return 'ready';})()");
            Check(engine+" wrapper with multiple native choices is not a choice proxy",(await read([wrapperStep],ct))[0].ChoiceControlIdentity.Length==0);
            await evaluate("(() => {document.querySelector('#choice-test').remove();return 'ready';})()");
            await evaluate("(() => {document.body.insertAdjacentHTML('beforeend','<fieldset id=disabled-choice disabled><div><input type=radio><div class=\"choice-face local-choice\" id=disabled-face>Disabled locally</div></div></fieldset><div role=radio aria-checked=false id=custom-choice><span class=\"custom-face local-choice\" id=custom-face>Custom choice</span></div>');return 'ready';})()");
            var disabledWrapper=new WorkflowStep{Kind="click",Url=site.Url,Selector="#disabled-face",Hints=new(){Tag="div",Text="Disabled locally",Classes=["choice-face","local-choice"]}};
            var disabledState=(await read([disabledWrapper],ct))[0];
            Check(engine+" disabled fieldset disables decorative choice target",disabledState.Unique&&!disabledState.Enabled&&disabledState.ChoiceControlIdentity.Length==0);
            var customWrapper=new WorkflowStep{Kind="click",Url=site.Url,Selector="#custom-face",Hints=new(){Tag="span",Text="Custom choice",Classes=["custom-face","local-choice"]}};
            var customState=(await read([customWrapper],ct))[0];
            Check(engine+" custom ARIA radio child retains choice association",customState.Unique&&customState.Enabled&&customState.ChoiceControlIdentity.Length>0);
            await evaluate("(() => {document.querySelector('#custom-choice').setAttribute('aria-disabled','true');return 'ready';})()");
            var disabledCustom=(await read([customWrapper],ct))[0];
            Check(engine+" disabled custom ARIA choice cannot bypass staged guard",!disabledCustom.Enabled&&disabledCustom.ChoiceControlIdentity.Length==0);
            await evaluate("(() => {document.querySelector('#disabled-choice').remove();document.querySelector('#custom-choice').remove();return 'ready';})()");
            var localSteps=new[]{"top","middle","bottom"}.Select((id,i)=>new WorkflowStep {
                Kind="fill",Url=site.Url,Selector="#"+id,Value="local-fixture-value",
                Hints=new(){Tag="input",Role="textbox",Label=char.ToUpperInvariant(id[0])+id[1..]+" detail"},
                Page=new(){Id="44444444444444444444444444444444"},Fingerprint=i==0?new(){Submit=true}:null
            }).ToArray();
            Check(engine+" local fixture retains its valid shared page ID",localSteps.All(s=>s.Page?.Id=="44444444444444444444444444444444"));
            var localVersion=new RecipeRunVersion{RecipeId="local",RevisionId="local-v1",Name="Local form",Number=1,Latest=true,Recording=new(){Steps=new(localSteps)}};
            var localManifest=new RecipeRunManifest{WorkflowId="local",DefaultRecipeId="local",MatchingEnabled=true,Versions=[localVersion]};
            var localCoordinator=new RecipeRecoveryCoordinator(localManifest);
            var localLog=new List<string>();
            var localFound=await localCoordinator.FindAsync(t=>capture(true,t),async(s,t)=>(await read([s],t))[0],x=>x,localLog.Add,ct,probeBatch:read);
            File.AppendAllText(report,string.Join("\n",localLog)+"\n");
            Check(engine+" shared page identity overrides a legacy submission hint and recovers from the top",localFound?.Index==0);
            await localCoordinator.VerifyContinuationAsync(t=>capture(true,t),async(s,t)=>(await read([s],t))[0],ct);
            Check(engine+" local boundary matching leaves all input values untouched",await evaluate("JSON.stringify(Array.from(document.querySelectorAll('input')).every(e=>e.value===''))")=="true");
            var returnSideStep=new WorkflowStep{Kind="fill",Url=site.Url,Selector="#top",Value="local-fixture-value",Hints=new(){Tag="input",Role="textbox",Label="Top detail",Name="Top detail"},Page=localSteps[0].Page};
            var returnSide=new RecipeRunVersion{RecipeId="return-side",RevisionId="return-side-v1",Name="Return side",Number=1,Latest=true,
                Recording=new(){SideRecipe=true,EntrySignature=RecipeRecoveryCoordinator.Signature(await capture(true,ct)),Steps=new([returnSideStep])}};
            var returnCoordinator=new RecipeRecoveryCoordinator(new(){WorkflowId="return-test",DefaultRecipeId=localVersion.RecipeId,MatchingEnabled=true,Versions=[localVersion,returnSide]});
            var sideEntry=await returnCoordinator.FindAsync(t=>capture(true,t),async(s,t)=>s.Id==returnSideStep.Id?(await read([s],t))[0]:new RecipeTargetState(false,false,null,null),x=>x,_=>{},ct);
            Check(engine+" settling-return fixture enters its side recipe",sideEntry?.Version.RecipeId==returnSide.RecipeId);
            var returnCaptures=0;var returnLog=new List<string>();
            var parentReturn=await returnCoordinator.ReturnAsync(async t=>{
                if(++returnCaptures==3)await evaluate("(()=>{const n=document.createElement('button');n.id='late-layout';n.textContent='Late layout control';document.body.append(n);return 'done';})()");
                return await capture(true,t);
            },async(s,t)=>(await read([s],t))[0],x=>x,returnLog.Add,ct);
            Check(engine+" changing layout during side return retries original page from its beginning",parentReturn?.Version.RecipeId==localVersion.RecipeId&&parentReturn.Index==0&&parentReturn.PageToken.Length>0&&returnCaptures>3&&returnLog.Any(x=>x.Contains("page is settling")));
            Check(engine+" settling return sends no input actions",await evaluate("JSON.stringify(Array.from(document.querySelectorAll('input')).every(e=>e.value===''))")=="true");
            await evaluate("(()=>{document.querySelector('#late-layout').remove();return 'done';})()");
            // Body height alone adds/removes the scrolling entry; no control changes.
            await evaluate("(()=>{document.body.style.minHeight='5000px';return 'done';})()");
            var scrollGuard=new RecipeRecoveryCoordinator(localManifest);
            var scrollFound=await scrollGuard.FindAsync(t=>capture(true,t),async(s,t)=>(await read([s],t))[0],x=>x,_=>{},ct);
            Check(engine+" scroll-layout fixture matches before layout settles",scrollFound!=null);
            await evaluate("(()=>{document.body.style.minHeight='';return 'done';})()");
            await scrollGuard.VerifyContinuationAsync(t=>capture(true,t),async(s,t)=>(await read([s],t))[0],ct);
            Check(engine+" disappearing scroll container does not invalidate unchanged controls",true);
            localVersion.Recording.Steps.Insert(1,new(){Kind="navigate",Enabled=false,Url=otherOrigin.Url,Page=new(){Id="55555555555555555555555555555555"}});
            var disabledFound=await new RecipeRecoveryCoordinator(localManifest).FindAsync(t=>capture(true,t),async(s,t)=>(await read([s],t))[0],x=>x,localLog.Add,ct,probeBatch:read);
            Check(engine+" disabled navigation cannot move local recovery into the middle",disabledFound?.Index==0);
            localVersion.Recording.Steps=new(localSteps.Skip(1));localLog.Clear();
            var missingRequired=await new RecipeRecoveryCoordinator(localManifest).FindAsync(t=>capture(true,t),async(s,t)=>(await read([s],t))[0],x=>x,localLog.Add,ct,probeBatch:read);
            Check(engine+" local partial page is rejected with required-coverage diagnostics",missingRequired==null&&localLog.Any(x=>x.Contains("[required-uncovered]")));
            localVersion.Recording.Steps=new(localSteps);localSteps[0].Hints!.Label="Missing fixture control";localLog.Clear();
            var missingTarget=await new RecipeRecoveryCoordinator(localManifest).FindAsync(t=>capture(true,t),async(s,t)=>(await read([s],t))[0],x=>x,localLog.Add,ct,probeBatch:read);
            Check(engine+" local missing target diagnostic identifies the first recorded step",missingTarget==null&&localLog.Any(x=>x.Contains("step 1 [target-missing]")));
            var step=new WorkflowStep{Kind="fill",Url=site.Url,Selector="#field",Hints=new(){Tag="input",Role="textbox",Label="Account name"}};
            const string markup="document.body.innerHTML='<main><label>Account name<input id=field value=original></label></main>';";
            await navigate(site.Url);await evaluate("(()=>{"+markup+"return 'ready';})()");
            async Task<RecipeTargetState> Cached()=> (await read([step],ct))[0];
            async Task<RecipeTargetState> Inline()=>JsonSerializer.Deserialize<RecipeTargetState>(await evaluate(RecipeRecoveryCoordinator.ProbeScript(step)))!;
            var equivalence=await evaluate("(() => {const subject=("+TargetMatch.Engine+")();"+ """
                const clean=v=>String(v==null?'':v).replace(/[\u200b\u00ad]/g,'').replace(/\s+/g,' ').trim();
                const fold=v=>clean(v).toLowerCase().replace(/\d+(?:[.,:]\d+)*/g,'#');
                const reference=(x,y)=>{const a=clean(x).toLowerCase(),b=clean(y).toLowerCase();return !a?'empty':a===b?'same':/\d/.test(a+b)&&fold(a)===fold(b)?'numbers':'other';};
                const samples=[null,undefined,'',0,false,' A  B ','A\u200b B','A\u00ad B','Item 12','Item 13','Total 1.25','Total 2.75','X'.repeat(257),'  '+('Large\n'.repeat(200))];
                for(let i=0;i<1500;i++)samples.push('Entry '+i+'\t value '+(i%17));
                for(let pass=0;pass<2;pass++)for(let i=0;i<samples.length;i++)for(const offset of [0,1,31]) {const j=(i+offset)%samples.length;if(subject.compareText(samples[i],samples[j])!==reference(samples[i],samples[j]))return 'mismatch '+i+','+j;}
                return 'equivalent';})()
                """);
            Check(engine+" bounded text normalization preserves Unicode, long and churned comparisons",equivalence=="equivalent");
            var first=await Cached();Check(engine+" parameterized probe matches inline reference",first.Unique&&first.Value=="original"&&first==await Inline());
            for(var i=0;i<10;i++)Check(engine+" repeated probe "+i,await Cached()==first);
            await evaluate("(()=>{document.querySelector('#field').value='new value';return 'done';})()");
            var changed=await Cached();Check(engine+" value is fresh after install",changed.Value=="new value"&&changed==await Inline());
            await evaluate("(()=>{const e=document.querySelector('#field');e.replaceWith(e.cloneNode(true));return 'done';})()");
            var replaced=await Cached();Check(engine+" replacement receives a fresh DOM identity",replaced.Unique&&replaced.TargetIdentity!=changed.TargetIdentity&&replaced==await Inline());
            await evaluate("(()=>{document.querySelector('label').firstChild.textContent='Different label';return 'done';})()");
            Check(engine+" changed label is not cached",!(await Cached()).Unique);
            await evaluate("(()=>{document.querySelector('label').firstChild.textContent='Account name';const e=document.querySelector('#field');e.required=true;e.value='';return 'done';})()");
            var required=await capture(true,ct);
            Check(engine+" whole-page required scan shares probe identities",required.RequiredTargets is {Length:1}&&required.RequiredTargets[0].Contains((await Cached()).TargetIdentity));
            await evaluate("(()=>{document.querySelector('#field').value='filled';return 'done';})()");
            required=await capture(true,ct);
            Check(engine+" required scan reads freshly filled state",required.RequiredTargets is {Length:0});
            await evaluate("(()=>{document.body.insertAdjacentHTML('beforeend','<div id=collapsed style=\"max-height:0;overflow:hidden\"><input aria-required=true><input required></div>');return 'done';})()");
            Check(engine+" collapsed conditional native and ARIA required inputs do not block Next",(await capture(true,ct)).RequiredTargets is {Length:0});
            await evaluate("(()=>{document.querySelector('#collapsed').style.maxHeight='200px';return 'done';})()");
            Check(engine+" expanding the same conditional inputs makes both required",(await capture(true,ct)).RequiredTargets is {Length:2});
            await evaluate("(()=>{document.querySelector('#collapsed').style.maxHeight='0';return 'done';})()");
            Check(engine+" collapsing conditional inputs again clears their required evidence",(await capture(true,ct)).RequiredTargets is {Length:0});
            await evaluate("(()=>{document.querySelector('#collapsed').remove();return 'done';})()");
            await evaluate("(()=>{const section=document.createElement('section');section.id='required-fixture';section.style.marginTop='3000px';section.innerHTML='<label>Choice A<input type=radio name=choice required></label><label>Choice B<input type=radio name=choice></label><input required style=display:none><div id=shadow-fixture></div>';document.body.append(section);section.querySelector('#shadow-fixture').attachShadow({mode:'open'}).innerHTML='<label>Shadow detail<input required></label>';return 'done';})()");
            required=await capture(true,ct);
            Check(engine+" whole-page scan includes offscreen radio groups and open shadow fields, excluding hidden controls",required.RequiredTargets is {Length:2}&&required.RequiredTargets.Any(g=>g.Length==2)&&required.RequiredTargets.Any(g=>g.Length==1));
            await evaluate("(()=>{document.querySelector('#required-fixture').remove();return 'done';})()");
            await evaluate("(()=>{document.querySelector('#field').disabled=true;return 'done';})()");
            Check(engine+" disabled state is fresh",!(await Cached()).Enabled);
            await evaluate("(()=>{document.querySelector('#field').remove();return 'done';})()");
            Check(engine+" detached target does not use cached evidence",!(await Cached()).Unique);
            await evaluate("(()=>{"+markup+"document.querySelector('main').insertAdjacentHTML('beforeend','<label>Account name<input></label>');return 'done';})()");
            var broad=new WorkflowStep{Kind="fill",Url=site.Url,Hints=step.Hints};
            Check(engine+" ambiguity remains refused",!(await read([broad],ct))[0].Unique);
            await navigate(site.Url+"?new-document=1");await evaluate("(()=>{"+markup+"return 'ready';})()");
            Check(engine+" navigation reads the new document",(await Cached()).Value=="original");
            await navigate(otherOrigin.Url);
            var originRefused=false;try{await Cached();}catch{originRefused=true;}
            Check(engine+" cross-origin navigation never returns target evidence",originRefused);
            await navigate(site.Url);await evaluate("(()=>{"+markup+"return 'ready';})()");
            await evaluate("(()=>{document.body.innerHTML=`<form><fieldset><legend>Delivery</legend><label>Name<input id=customer value=PRIVATE_VALUE_693></label><label>Password<input type=password value=SECRET_VALUE_694></label><div contenteditable=true aria-label=Notes>PRIVATE_NOTES_695</div><div role=radiogroup aria-label=Method aria-required=true><div role=radio aria-label=Standard aria-checked=false tabindex=0>Standard</div><div role=radio aria-label=Express aria-checked=false tabindex=0>Express</div></div><button type=button>Save</button><a href=#help>Help</a><section style='overflow:auto;height:20px'><div style='height:100px'>Scroll area</div></section></fieldset></form>`;return 'done';})()");
            var inventoryRaw=JsonSerializer.Serialize(await capture(true,ct));
            var census=JsonSerializer.Deserialize<RecipePageState>(inventoryRaw)!;
            Check(engine+" complete inventory captures forms, question groups, custom radios and scroll containers",census.Inventory is {Complete:true}&&census.Inventory.Items.Any(x=>x.Name=="Name"&&x.GroupName=="Delivery"&&x.FormIdentity.Length>0&&x.Editable)&&census.Inventory.Items.Count(x=>x.Role=="radio")==2&&census.Inventory.Items.Any(x=>x.Scrollable));
            var observation=await capture(false,ct);
            Check(engine+" ordinary playback uses lightweight evidence with the same page token",observation.Inventory==null&&observation.Token==census.Token&&observation.Structure==census.Structure);
            Check(engine+" inventory does not capture entered values or contenteditable contents",!inventoryRaw.Contains("PRIVATE_VALUE_693")&&!inventoryRaw.Contains("SECRET_VALUE_694")&&!inventoryRaw.Contains("PRIVATE_NOTES_695"));
            Check(engine+" ARIA-required radio group is included in page coverage",census.RequiredTargets is {Length:1}&&census.RequiredTargets[0].Length==2);
            var customRadio=new WorkflowStep{Kind="click",Url=site.Url,Selector="[role=radio][aria-label=Standard]",Hints=new(){Tag="div",Role="radio",Name="Standard"}};
            Check(engine+" custom radio probe observes unchecked state",(await read([customRadio],ct))[0] is {Unique:true,Checked:false});
            await evaluate("(()=>{document.querySelector('[role=radio]').setAttribute('aria-checked','true');return 'done';})()");
            census=await capture(true,ct);
            Check(engine+" ARIA-required coverage observes the selected answer",census.RequiredTargets is {Length:0});
            Check(engine+" custom radio probe observes changed checked state",(await read([customRadio],ct))[0] is {Unique:true,Checked:true});
            await evaluate("(()=>{document.querySelector('form').insertAdjacentHTML('beforeend','<div role=radiogroup aria-required=true aria-label=Contact><label>Email<input type=radio name=contact></label><label>Phone<input type=radio name=contact></label></div><label>Agree<input type=checkbox id=agree aria-required=true></label>');return 'done';})()");
            census=await capture(true,ct);
            Check(engine+" ARIA requirements cover native radio and checkbox controls",census.RequiredTargets is {Length:2}&&census.RequiredTargets.Any(g=>g.Length==2));
            await evaluate("(()=>{document.querySelector('input[name=contact]').checked=true;document.querySelector('#agree').checked=true;return 'done';})()");
            census=await capture(true,ct);
            Check(engine+" native checked state satisfies ARIA-required coverage",census.RequiredTargets is {Length:0});
            await evaluate("(()=>{document.body.style.minHeight='4000px';document.body.insertAdjacentHTML('afterbegin','<span id=unrelated-clock>10</span>');return 'done';})()");
            var clockBefore=await capture(true,ct);
            await evaluate("(()=>{document.querySelector('#unrelated-clock').textContent='9';return 'done';})()");
            var clockAfter=await capture(true,ct);
            Check(engine+" scroll-container inventory ignores unrelated page timer text",RecipePageInventory.Same(clockBefore.Inventory,clockAfter.Inventory));
            await evaluate("(()=>{document.body.insertAdjacentHTML('beforeend','<div id=loading-question role=radiogroup aria-required=true aria-label=Loading></div>');return 'done';})()");
            var emptyQuestion=await capture(true,ct);
            Check(engine+" an empty required custom group is explicitly unresolved",emptyQuestion.RequiredTargets?.Any(x=>x.Length==0)==true);
            await evaluate("(()=>{document.querySelector('#loading-question').remove();return 'done';})()");
            await evaluate("(()=>{document.body.innerHTML='<main>'+Array.from({length:1100},(_,i)=>'<button type=button>Action '+i+'</button>').join('')+'</main>';return 'done';})()");
            census=await capture(true,ct);
            Check(engine+" inventory scans controls beyond the old 1024-node structure sample",census.Inventory is {Complete:true}&&census.Inventory.Items.Any(x=>x.Name=="Action 1099"));
            await evaluate("(()=>{document.body.innerHTML='<main>'+('<div></div>'.repeat(20100))+'</main>';return 'done';})()");
            census=await capture(true,ct);
            Check(engine+" oversized inventory is explicitly incomplete and cannot authorize recovery",!census.Ready&&census.Inventory is {Complete:false});
            await navigate(site.Url);await evaluate("(()=>{"+markup+"return 'ready';})()");
            // Compare the batched scorer with independent, full-hint reads before
            // and after replacing a control, revealing a section and creating a tie.
            await evaluate("""
                (()=>{document.body.innerHTML='<label>First detail<input id=first></label><label hidden id=panel>Second detail<input id=second></label><button disabled>Confirm</button><input type=password id=secret>';return 'ready';})()
                """);
            var controls = new WorkflowStep[] {
                new(){Kind="fill", Url=site.Url, Selector="#first", Hints=new(){Tag="input",Role="textbox",Label="First detail", ScrollY=0}},
                new(){Kind="fill", Url=site.Url, Selector="#second", Hints=new(){Tag="input",Role="textbox",Label="Second detail"}},
                new(){Kind="click", Url=site.Url, Selector="button", Hints=new(){Tag="button",Role="button",Text="Confirm"}},
                new(){Kind="fill", Url=site.Url, Selector="#secret", Hints=new(){Tag="input",Type="password",Name="Secret"}},
                new(){Kind="fill", Url=site.Url, Selector="#absent", Hints=new(){Tag="input",Role="textbox",Label="Never present"}},
                new(){Kind="fill", Url=site.Url, Selector="#first", Hints=new(){Tag="input",Role="textbox",Label="First detail", Name="First detail", Classes=["primary"], Regions=[new(){Role="form", Name="Test"}]}}
            };
            var largeBatch=Enumerable.Range(0,128).Select(i=>controls[i%controls.Length]).ToArray();
            async Task<RecipeTargetState[]> CompareBatch(string phase)
            {
                var actual=await read(largeBatch,ct);
                var singles=new List<RecipeTargetState>();
                foreach(var control in controls) singles.Add((await read([control],ct))[0]);
                Check(engine+" 128 batch results equal independent reads "+phase,actual.Length==128 &&
                    actual.Select((value,i)=>value==singles[i%controls.Length]).All(ok=>ok));
                return actual;
            }
            var original=await CompareBatch("before mutation");
            var misses=Enumerable.Range(0,512).Select(i=>new WorkflowStep{Kind="fill",Url=site.Url,
                Selector="#first",Hints=new(){Tag="input",Role="textbox",Label="Missing "+i}}).ToArray();
            var missing=(await read([misses[0]],ct))[0];
            using(var compact=JsonDocument.Parse(RecipeRecoveryCoordinator.ProbeData(misses,false)))
            {
                var cols=compact.RootElement.GetProperty("columns");
                Check(engine+" repeated hint fields sent once and distinct labels preserved",
                    cols.GetProperty("role").GetArrayLength()==1 && cols.GetProperty("label").GetArrayLength()==512 &&
                    cols.GetProperty("label")[511].GetString()=="Missing 511");
            }
            var missBatch=await read(misses,ct);
            Check(engine+" compact misses preserve the exact independent result",missing.Outcome=="none" &&
                missBatch.Length==512 && missBatch.All(x=>x==missing));
            misses[^1]=controls[1];
            var mixedBatch=await read(misses,ct);
            Check(engine+" final hidden control prevents an all-missing shortcut",mixedBatch.Length==512 &&
                mixedBatch[^1].Outcome=="hidden" && mixedBatch[^1]==original[1] && mixedBatch.Take(511).All(x=>x==missing));
            misses[^1]=new WorkflowStep{Kind="fill",Url=site.Url,Selector="#first",
                Hints=new(){Tag="input",Role="textbox",Label=" FIRST   DETAIL "}};
            Check(engine+" last case-insensitive match is preserved",(await read(misses,ct))[^1]==original[0]);
            var rich=Enumerable.Range(0,128).Select(i=>new WorkflowStep { Kind="fill",Url=site.Url, Selector=i%2==0?"#first":"#second",
                Hints=new(){Tag="input",Role="textbox",Name=i%2==0?"First detail":"Second detail", Classes=["primary"],
                    Regions=[new(){Role="form",Name=i%2==0?"North":"South"}],ScrollX=0,ScrollY=i%2==0?0:10}}).ToArray();
            var richStates=await read(rich,ct);
            var even=(await read([rich[0]],ct))[0];var odd=(await read([rich[1]],ct))[0];
            Check(engine+" columns preserve nested regions, zero offsets and switching selectors",
                even.Unique && odd.Outcome=="hidden" && richStates.Select((state,i)=>state==(i%2==0?even:odd)).All(x=>x));
            await evaluate("""
                (()=>{const first=document.querySelector('#first');first.replaceWith(first.cloneNode());document.querySelector('#panel').hidden=false;const button=document.querySelector('button');button.disabled=false;button.after(button.cloneNode(true));return 'changed';})()
                """);
            var updated=await CompareBatch("after mutation");
            Check(engine+" new batch detects replacement, reveal and ambiguity",original[0].Unique && updated[0].Unique &&
                original[0].TargetIdentity!=updated[0].TargetIdentity && original[1].Outcome=="hidden" && updated[1].Unique &&
                original[2].Unique && !original[2].Enabled && updated[2].Outcome=="ambiguous");
            var mixedOrigin=controls.Append(new WorkflowStep {Kind="click",Url=otherOrigin.Url,Hints=new(){Tag="button",Text="Confirm"}}).ToArray();
            var refusedOrigin=false;
            try { await read(mixedOrigin,ct); } catch(Exception) when(!ct.IsCancellationRequested) { refusedOrigin=true; }
            Check(engine+" compact batch rejects a single mismatched origin",refusedOrigin);
            var script=RecipeBrowserProbe.ParameterFunction;var payload=RecipeRecoveryCoordinator.ProbeData([step],false);
            Check(engine+" hints are data, not part of compiled function",!script.Contains("Account name")&&payload.Contains("Account name"));
        }
        var window=new MainWindow{RunSelfTestOnLoad=true,UiPreviewMode=true,ShowActivated=false,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.Manual,Left=-20000,Top=-20000};
        try{
            window.Show();var ready=Stopwatch.StartNew();while(!window._ready&&ready.Elapsed.TotalSeconds<45)await Task.Delay(50,ct);if(!window._ready)throw new TimeoutException("Studio start");window._engine.Proxy.UseDirect();
            await Exercise("Studio",async script=>{var raw=await window._engine.ExecuteScriptAsync(script);using var json=JsonDocument.Parse(raw);return json.RootElement.ValueKind==JsonValueKind.String?json.RootElement.GetString()!:raw;},url=>window._engine.NavigateAsync(url,ct),(steps,t)=>RecipeBrowserProbe.ReadWebViewAsync(window.Browser.CoreWebView2,steps,t),(full,t)=>RecipeBrowserProbe.ReadPageWebViewAsync(window.Browser.CoreWebView2,full,t));
            var raced=false;var released=0;
            try {await RecipeBrowserProbe.InvokeWebViewAsync(async(method,args)=>{
                var result=await window.Browser.CoreWebView2.GuardedDevToolsAsync(method,args);
                if(method=="Runtime.evaluate")await window._engine.NavigateAsync(site.Url+"?between-context-and-call=1",ct);
                if(method=="Runtime.releaseObjectGroup")released++;
                return result;
            },"data => data","fixture",ct);}catch{raced=true;}
            Check("Studio navigation between context capture and invocation refuses stale context and releases handle group",raced&&released==1);
            await window.ClosePageAsync();
            using var playwright=await Playwright.CreateAsync();
            using var profile=new TemporaryBrowserProfile();TemporaryBrowserProfile.SeedLocalState(profile.DirectoryPath);
            using(var seeded=JsonDocument.Parse(File.ReadAllText(Path.Combine(profile.DirectoryPath,"Local State")))) {
                var manager=seeded.RootElement.GetProperty("password_manager");
                Check("fresh profile suppresses blank-password sign-in probe",!manager.GetProperty("os_password_blank").GetBoolean()&&long.TryParse(manager.GetProperty("os_password_last_changed").GetString(),out var checkedAt)&&checkedAt>DateTime.UtcNow.ToFileTimeUtc()/10);
            }
            var signInBefore=WindowsSignInMonitor.Read();
            await using(var context=await playwright.Chromium.LaunchPersistentContextAsync(profile.DirectoryPath,new(){ExecutablePath=Environment.GetEnvironmentVariable("AW_ENGINE_BROWSER"),Headless=true,Args=PlaywrightWorkflowRunner.BackgroundBrowserArgs})) {
                var page=context.Pages.FirstOrDefault()??await context.NewPageAsync();
                await Exercise("Background",s=>page.EvaluateAsync<string>(s),async url=>{await page.GotoAsync(url);},(steps,t)=>RecipeBrowserProbe.ReadParameterizedAsync(steps,(function,data)=>page.EvaluateAsync<string>(function,data),t),(full,t)=>RecipeBrowserProbe.ReadPageParameterizedAsync((function,data)=>page.EvaluateAsync<string>(function,data),full,t));
            }
            var signInAfter=WindowsSignInMonitor.Read();
            if(signInBefore.Available&&signInAfter.Available)Check("browser probes do not increase failed Windows sign-ins",signInAfter.FailedSignIns<=signInBefore.FailedSignIns&&(signInBefore.LockedOut||!signInAfter.LockedOut));
            else File.AppendAllText(report,"SKIP Windows sign-in counter unavailable\n");
            File.AppendAllText(report,JsonSerializer.Serialize(signInAfter)+"\n");
        }finally{window.Close();}
        using(var cancelled=new CancellationTokenSource()){
            var calls=0;var stopped=false;try{await RecipeBrowserProbe.ReadParameterizedAsync([],(s,data)=>{calls++;cancelled.Cancel();return Task.FromResult("[]");},cancelled.Token);}catch(OperationCanceledException){stopped=true;}
            Check("cancellation after an invocation cannot return evidence",stopped&&calls==1);
        }
        var incomplete=false;try{await RecipeBrowserProbe.ReadParameterizedAsync([new()],(_,_)=>Task.FromResult("[]"),ct);}catch(InvalidOperationException){incomplete=true;}
        Check("incomplete probe arrays are refused",incomplete);
        foreach(var failure in new[]{"cancel","bad-context","exception","bad-value"}) {
            using var stop=new CancellationTokenSource();var releases=0;var refused=false;
            try{await RecipeBrowserProbe.InvokeWebViewAsync((method,args)=>{
                if(method=="Runtime.releaseObjectGroup"){releases++;return Task.FromResult("{}");}
                if(method=="Runtime.evaluate"){
                    if(failure=="cancel")stop.Cancel();
                    return Task.FromResult(failure=="bad-context"?"{}":"{\"result\":{\"objectId\":\"test\"}}");
                }
                return Task.FromResult(failure=="exception"?"{\"exceptionDetails\":{}}":"{\"result\":{\"value\":3}}");
            },"data => data","fixture",stop.Token);}catch{refused=true;}
            Check("CDP "+failure+" releases acquired object group and refuses evidence",refused&&releases==1);
        }
        using(var cancelled=new CancellationTokenSource()) {
            cancelled.Cancel();var calls=0;var stopped=false;
            try{await RecipeBrowserProbe.ReadParameterizedAsync([],(_,_)=>{calls++;return Task.FromResult("[]");},cancelled.Token);}catch(OperationCanceledException){stopped=true;}
            Check("pre-cancelled probe never invokes browser",stopped&&calls==0);
        }
        var attempts=new List<(string Function,string Data)>();
        var installed=await RecipeBrowserProbe.ReadParameterizedAsync([new()],(function,data)=>{
            attempts.Add((function,data));return Task.FromResult(attempts.Count==1?"AW_RECIPE_CODE_MISSING":attempts.Count==2?"installed":"[{\"Unique\":false,\"Enabled\":false}]");
        },ct);
        Check("missing helper installs once and retries identical data",attempts.Count==3&&attempts[0]==attempts[2]&&attempts[1].Data==""&&installed.Length==1);
        var missingCalls=0;var missingRefused=false;
        try{await RecipeBrowserProbe.ReadParameterizedAsync([new()],(_,_)=>{missingCalls++;return Task.FromResult("AW_RECIPE_CODE_MISSING");},ct);}catch(InvalidOperationException){missingRefused=true;}
        Check("repeated missing helper is bounded",missingRefused&&missingCalls==3);
        foreach(var malformed in new[]{"null","[null]","not-json"}) {
            var refused=false;try{await RecipeBrowserProbe.ReadParameterizedAsync([new()],(_,_)=>Task.FromResult(malformed),ct);}catch(Exception ex)when(ex is InvalidOperationException or JsonException){refused=true;}
            Check("malformed result refused: "+malformed,refused);
        }
        var releaseAttempts=0;var originalPreserved=false;
        try{await RecipeBrowserProbe.InvokeWebViewAsync((method,args)=>{
            if(method=="Runtime.releaseObjectGroup"){releaseAttempts++;throw new IOException("cleanup failed");}
            throw new InvalidOperationException("original fixture failure");
        },"data => data","fixture",ct);}catch(InvalidOperationException ex){originalPreserved=ex.Message=="original fixture failure";}
        Check("cleanup failure preserves original error",originalPreserved&&releaseAttempts==1);
        var pageCalls=new List<(string Code,string Data)>();
        var readPage=await RecipeBrowserProbe.ReadPageParameterizedAsync((code,data)=>{
            pageCalls.Add((code,data));return Task.FromResult(pageCalls.Count==1?"AW_RECIPE_PAGE_CODE_MISSING":pageCalls.Count==2?"installed":JsonSerializer.Serialize(new RecipePageState("fixture","https://fixture.test","/",true)));
        },true,ct);
        Check("page reader installs once and repeats the same constant invocation",pageCalls.Count==3&&pageCalls[0]==pageCalls[2]&&pageCalls[0].Data=="full"&&readPage.Ready);
        var pageMissingCalls=0;var pageMissingRefused=false;
        try{await RecipeBrowserProbe.ReadPageParameterizedAsync((_,_)=>{pageMissingCalls++;return Task.FromResult("AW_RECIPE_PAGE_CODE_MISSING");},true,ct);}catch(InvalidOperationException){pageMissingRefused=true;}
        Check("page reader refuses repeated context loss without an unbounded retry",pageMissingRefused&&pageMissingCalls==3);
        using(var stoppedPage=new CancellationTokenSource()) {
            var pageCancelled=false;var reads=0;
            try{await RecipeBrowserProbe.ReadPageParameterizedAsync((_,_)=>{reads++;stoppedPage.Cancel();return Task.FromResult("{}");},false,stoppedPage.Token);}catch(OperationCanceledException){pageCancelled=true;}
            Check("page reader checks cancellation after invocation before returning evidence",pageCancelled&&reads==1);
        }
        var nullPage=false;try{await RecipeBrowserProbe.ReadPageParameterizedAsync((_,_)=>Task.FromResult("null"),true,ct);}catch(InvalidOperationException){nullPage=true;}
        Check("page reader rejects null evidence",nullPage);
        File.AppendAllText(report,"ALL PASSED\n");
    }
}
