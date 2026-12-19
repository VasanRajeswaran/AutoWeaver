using System.IO;
using AutoWeaver.Models;
using AutoWeaver.Services.Recipes;

namespace AutoWeaver.Services;

// Exercises the production coordinator with deterministic read-only browser evidence.
// Browser integration remains covered by --recipe-playback-check.
internal static class RecipeRecoveryChecks
{
    internal static async Task RunAsync(string report)
    {
        var lines = new List<string>(); var failed = 0;
        void Check(string name, bool pass) { lines.Add((pass ? "PASS " : "FAIL ") + name); if (!pass) failed++; File.WriteAllLines(report, lines); }
        WorkflowStep Step(string name, string kind = "click", string value = "") => new() {
            Kind = kind, Url = "https://fixture.test/form", Selector = "#" + name, Value = value,
            Hints = new() { Name = name, Label = kind == "fill" ? name : "", Text = kind == "click" ? name : "", Role = kind == "fill" ? "textbox" : "button" }, Page = new() { Id = "page" }
        };
        RecipeRunVersion Version(string name, params WorkflowStep[] steps) => new() { RecipeId = name, RevisionId = name + "-v1", Name = name, Number = 1, Latest = true, Recording = new() { Steps = new(steps) } };
        RecipeRunManifest Manifest(params RecipeRunVersion[] versions) => new() { WorkflowId = "fixture", DefaultRecipeId = versions[0].RecipeId, MatchingEnabled = true, Versions = versions.ToList() };
        var page = new RecipePageState("document:page", "https://fixture.test", "/form", true, "first|next");
        Task<RecipePageState> Capture(CancellationToken ct) => Task.FromResult(page);
        Task<RecipeTargetState> Probe(WorkflowStep step, CancellationToken ct) => Task.FromResult(new RecipeTargetState(true, true, "Alice", null));
        async Task<RecipeContinuation?> Find(RecipeRecoveryCoordinator c, Func<CancellationToken,Task<RecipePageState>>? capture = null, Func<WorkflowStep,CancellationToken,Task<RecipeTargetState>>? probe = null) => await c.FindAsync(capture ?? Capture, probe ?? Probe, s => s, _ => {}, CancellationToken.None);

        var control=new RecipeControl("field","input","textbox","Account","group","Details","form","text",true,true,false,true);
        var baseline=new RecipeInventory([control],true,10,0);
        Check("scroll-only flags preserve action context",RecipePageInventory.SameActionContext(baseline,baseline with {Items=[control with {Scrollable=true}]}));
        foreach(var changed in new[]{control with {TargetIdentity="replacement"},control with {Enabled=false},control with {Name="Other account"},control with {FormIdentity="other-form"},control with {GroupIdentity="other-group"}})
            Check("action context rejects semantic change "+changed, !RecipePageInventory.SameActionContext(baseline,baseline with {Items=[changed]}));
        Check("action context refuses incomplete scans",!RecipePageInventory.SameActionContext(baseline,baseline with {Complete=false}));
        Check("action context refuses new uninspected frames",!RecipePageInventory.SameActionContext(baseline,baseline with {UninspectedFrames=1}));
        var basic = Version("basic", Step("first", "fill", "Alice"), Step("next"));
        Check("unique compatible page is accepted", (await Find(new(Manifest(basic))))?.Index == 0);
        Check("different hints resolving to one DOM element count as one anchor", await Find(new(Manifest(basic)), probe: (s,_) => Task.FromResult(new RecipeTargetState(true,true,"Alice",null,"same-dom-element"))) == null);
        Check("two independently resolved DOM elements establish page evidence", await Find(new(Manifest(basic)), probe: (s,_) => Task.FromResult(new RecipeTargetState(true,true,"Alice",null,s.Selector))) != null);
        foreach (var change in new[] { "value", "disabled", "detached", "replacement" }) {
            var scans = 0;
            var coordinator = new RecipeRecoveryCoordinator(Manifest(basic));
            coordinator.Before(page); coordinator.Completed(basic.Recording.Steps[0], new(true,true,"Alice",null));
            var selected = await Find(coordinator,
                _ => { scans++; return Task.FromResult(page); },
                (step,_) => Task.FromResult(new RecipeTargetState(
                    !(scans >= 3 && change == "detached"), !(scans >= 3 && change == "disabled"),
                    scans >= 3 && change == "value" ? "Changed by script" : "Alice", null,
                    (scans >= 3 && change == "replacement" ? "new:" : "old:") + step.Selector)));
            Check("final evidence rejects " + change + " without a structural page-token change", selected == null);
        }
        var ruleA = Version("ruleA", Step("first","fill","Alice"), Step("next"));
        var ruleB = Version("ruleB", Step("first","fill","Alice"), Step("next"));
        ruleA.Recording.Steps[0].Question = new() { Pattern = "denied" };
        ruleB.Recording.Steps[0].Question = new() { Pattern = "allowed" };
        var byRule = await Find(new(Manifest(ruleA,ruleB)), probe: (s,_) => Task.FromResult(new RecipeTargetState(s.Question?.Pattern != "denied",true,"Alice",null,s.Selector)));
        Check("probe cache separates different question matching rules", byRule?.Version.RecipeId == "ruleB");

        var many = Enumerable.Range(0, 5000).Select(i => Version("batch-" + i,
            Step(i == 4999 ? "first" : "absent-" + i, "fill", "Alice"), Step("next"))).ToArray();
        var batchCalls = 0; var singleCalls = 0; var maximumBatch = 0;
        RecipeTargetState State(WorkflowStep s) => new(!s.Selector.StartsWith("#absent-"), true, "Alice", null, s.Selector);
        var batched = await new RecipeRecoveryCoordinator(Manifest(many)).FindAsync(Capture,
            (s,_) => { singleCalls++; return Task.FromResult(State(s)); }, s=>s, _=>{}, CancellationToken.None,
            probeBatch: (steps,_) => { batchCalls++; maximumBatch=Math.Max(maximumBatch,steps.Count); return Task.FromResult(steps.Select(State).ToArray()); });
        Check("5000-recipe batch lookup preserves result and bounded IPC", batched?.Version.RecipeId == "batch-4999" && batchCalls <= 40 && maximumBatch <= 128 && singleCalls == 2);
        var partialBatch = await new RecipeRecoveryCoordinator(Manifest(basic)).FindAsync(Capture,Probe,s=>s,_=>{},CancellationToken.None,
            probeBatch: (steps,_) => Task.FromResult(Array.Empty<RecipeTargetState>()));
        Check("incomplete batch evidence is refused", partialBatch == null);
        var changedBatch = await new RecipeRecoveryCoordinator(Manifest(basic)).FindAsync(Capture,
            (s,_) => Task.FromResult(State(s) with { Value = "Changed after batch" }),s=>s,_=>{},CancellationToken.None,
            probeBatch: (steps,_) => Task.FromResult(steps.Select(State).ToArray()));
        Check("batch cache never replaces fresh winner evidence", changedBatch == null);
        var batchRule = await new RecipeRecoveryCoordinator(Manifest(ruleA,ruleB)).FindAsync(Capture,
            (s,_)=>Task.FromResult(new RecipeTargetState(s.Question?.Pattern!="denied",true,"Alice",null,s.Selector)),s=>s,_=>{},CancellationToken.None,
            probeBatch: (steps,_)=>Task.FromResult(steps.Select(s=>new RecipeTargetState(s.Question?.Pattern!="denied",true,"Alice",null,s.Selector)).ToArray()));
        Check("batch cache preserves question-rule isolation", batchRule?.Version.RecipeId == "ruleB");
        using (var batchStop = new CancellationTokenSource()) {
            var wasCancelled = false;
            try { await new RecipeRecoveryCoordinator(Manifest(basic)).FindAsync(Capture,Probe,s=>s,_=>{},batchStop.Token,
                probeBatch: (steps,_)=> { batchStop.Cancel(); return Task.FromResult(steps.Select(State).ToArray()); }); }
            catch(OperationCanceledException) { wasCancelled = true; }
            Check("cancelled batch cannot commit a transition", wasCancelled);
        }
        var sensitive=Version("sensitive",Step("first","fill","secret"),Step("next"));sensitive.Recording.Steps[0].Sensitive=true;
        var sensitiveProbes=0;
        var sensitiveResult=await Find(new(Manifest(sensitive)),probe:(s,_)=>{if(s.Sensitive)sensitiveProbes++;return Probe(s,CancellationToken.None);});
        Check("sensitive target cannot supply recovery evidence or enter the probe cache",sensitiveResult==null&&sensitiveProbes==0);
        foreach(var context in new[]{"nested-frame","popup"}) {
            var scoped=Version(context,Step("first","fill","Alice"),Step("next"));
            foreach(var step in scoped.Recording.Steps)step.Context=context=="popup"?new(){Page="popup"}:new(){Frames=["#outer","#inner"]};
            var probes=0;
            var found=await Find(new(Manifest(scoped)),probe:(s,_)=>{probes++;return Probe(s,CancellationToken.None);});
            Check("adaptive "+context+" entry fails safely without probing the main document",found==null&&probes==0);
        }
        var sensitiveTrip = Version("sensitive-trip", Step("protected"));
        sensitiveTrip.Recording.Steps[0].Sensitive = true;
        var privateCatalog = Manifest(basic,sensitiveTrip);
        var publicFlow = new Workflow();
        Check("Enabled alternatives disable tracing before browser launch",PlaywrightWorkflowRunner.RequiresPrivateRun(publicFlow,privateCatalog));
        privateCatalog.MatchingEnabled = false;
        Check("Disabled matching does not inspect inactive alternatives for private tracing",!PlaywrightWorkflowRunner.RequiresPrivateRun(publicFlow,privateCatalog));
        var off = Manifest(basic); off.MatchingEnabled = false;
        Check("master off performs no browser probes", await Find(new(off), _ => throw new Exception("Must not capture")) == null);
        var once = new RecipeRecoveryCoordinator(Manifest(basic));
        Check("first transition is available", await Find(once) != null);
        Check("same page without progress cannot loop", await Find(once) == null);
        foreach (var repeatEnabled in new[] { false, true })
        {
            var prefix = Version("prefix", Step("first"), Step("next"), Step("first"));
            prefix.Recording.Steps[2].Enabled = repeatEnabled;
            var resume = new RecipeRecoveryCoordinator(Manifest(prefix));
            resume.Before(page);
            resume.Completed(prefix.Recording.Steps[0], null);
            var continuation = await Find(resume);
            Check(repeatEnabled ? "Enabled repeated action still blocks re-entry" : "Disabled duplicate cannot block a verified continuation",
                repeatEnabled ? continuation == null : continuation?.Index == 1);
        }
        var sameLabel = Version("normalized", Step("name","fill"), Step("name","fill"));
        sameLabel.Recording.Steps[0].Hints!.Label = "  Street   NAME ";
        sameLabel.Recording.Steps[1].Hints!.Label = "street name";
        sameLabel.Recording.Steps[1].Selector = "#another-field";
        Check("Whitespace and case alone do not establish independent recorded anchors",
            await Find(new(Manifest(sameLabel)), probe: (step,_)=>Task.FromResult(new RecipeTargetState(true,true,null,null,step.Selector))) == null);
        sameLabel.Recording.Steps[1].Hints!.Question = "Other address";
        Check("Equal labels still allow distinct recorded question contexts",
            await Find(new(Manifest(sameLabel)), probe: (step,_)=>Task.FromResult(new RecipeTargetState(true,true,null,null,step.Selector))) != null);
        var mixedFrames = Version("mixed-frames", Step("header"), Step("next"), Step("embedded"));
        mixedFrames.Recording.Steps[2].Context = new() { Frames = ["#embedded"] };
        Check("An embedded last anchor invalidates the whole main-page candidate", await Find(new(Manifest(mixedFrames))) == null);
        var captures = 0;
        Check("page becomes unready at final validation", await Find(new(Manifest(basic)), _ => Task.FromResult(++captures == 3 ? page with { Ready = false } : page)) == null);
        captures = 0;
        Check("changed document at final validation is rejected", await Find(new(Manifest(basic)), _ => Task.FromResult(++captures == 3 ? page with { Token = "different" } : page)) == null);
        Check("disabled first target is rejected", await Find(new(Manifest(basic)), probe: (s,_) => Task.FromResult(new RecipeTargetState(true, s.Kind != "fill", "Alice", null))) == null);
        Check("other origin is rejected", await Find(new(Manifest(basic)), _ => Task.FromResult(page with { Origin = "https://other.test" })) == null);

        var sameSteps = Version("same-steps", Step("first", "fill", "Alice"), Step("next"));
        Check("Equivalent copies with different step IDs remain interchangeable",await Find(new(Manifest(basic,sameSteps))) != null);
        sameSteps.Recording.SideRecipe = true;
        sameSteps.Recording.EntrySignature = RecipeRecoveryCoordinator.Signature(page);
        Check("An equally supported side trip and full replacement cannot silently change return behavior",await Find(new(Manifest(basic,sameSteps))) == null);
        var branchA = Version("branch-a", Step("first"),Step("next"),Step("follow","navigate"));
        var branchB = Version("branch-b", Step("first"),Step("next"),Step("follow","navigate"));
        branchB.Recording.Steps[2].Url += "/other";
        Check("Different later navigation destinations require review",await Find(new(Manifest(branchA,branchB))) == null);
        var privateA=Version("private-a",Step("first","fill"),Step("next"));
        var privateB=Version("private-b",Step("first","fill"),Step("next"));
        privateA.Recording.Steps[0].ApiEndpoint=privateB.Recording.Steps[0].ApiEndpoint="https://fixture.test/value";
        privateB.Recording.Steps[0].TrackApiValueOnJobs=true;
        Check("Different Jobs disclosure choices cannot be resolved by catalog order",
            await Find(new(Manifest(privateA,privateB)))==null && await Find(new(Manifest(privateB,privateA)))==null);
        var requestA=Version("request-a",Step("first"),Step("next"),Step("request","api"));
        var requestB=Version("request-b",Step("first"),Step("next"),Step("request","api"));
        requestA.Recording.Steps[2].Api=new(){ResultVariable="resultA"};
        requestB.Recording.Steps[2].Api=new(){ResultVariable="resultB"};
        Check("Conflicting later data actions require review even with identical entry controls",await Find(new(Manifest(requestA,requestB)))==null);
        var delimiterA=Step("primary");var delimiterB=Step("primary");
        delimiterA.Hints!.Label="Unit|North";delimiterA.Hints.Name="Account";
        delimiterB.Hints!.Label="Unit";delimiterB.Hints.Name="North|Account";
        Check("Punctuation inside an accessible label cannot collide with the next identity field",
            RecipeRecoveryCoordinator.Key(delimiterA)!=RecipeRecoveryCoordinator.Key(delimiterB));
        var largeWorkflow=new Workflow { Steps=new(Enumerable.Range(0,2000).Select(i=>Step("control-"+i))) };
        var pinned=RecipeRecording.Capture(largeWorkflow);
        bool OriginalComparison()=>System.Text.Json.JsonSerializer.Serialize(RecipeRecording.Capture(largeWorkflow))==
            System.Text.Json.JsonSerializer.Serialize(pinned);
        _=OriginalComparison();_=pinned.Matches(largeWorkflow);
        var beforeBytes=GC.GetAllocatedBytesForCurrentThread();
        var oldMatch=OriginalComparison();
        var oldBytes=GC.GetAllocatedBytesForCurrentThread()-beforeBytes;
        beforeBytes=GC.GetAllocatedBytesForCurrentThread();
        var newMatch=pinned.Matches(largeWorkflow);
        var newBytes=GC.GetAllocatedBytesForCurrentThread()-beforeBytes;
        lines.Add($"METRIC Comparing the pinned recipe to 2000 steps: {oldBytes} bytes before, {newBytes} bytes now.");
        Check("Preparing the same default reduces temporary allocation",oldMatch && newMatch && newBytes<oldBytes);
        largeWorkflow.Steps[^1].Label="Edited separately";
        Check("An edit at the end of the source is detected without changing the pinned recipe",
            !pinned.Matches(largeWorkflow) && !OriginalComparison() && pinned.Steps[^1].Label!="Edited separately");
        pinned.ApplyTo(largeWorkflow);
        Check("Applying a pinned version restores independent steps",pinned.Matches(largeWorkflow) &&
            !ReferenceEquals(pinned.Steps[^1],largeWorkflow.Steps[^1]));
        var nestA = Version("nest-a", Step("first"), Step("next"), Step("one"), Step("two"));
        var nestB = Version("nest-b", Step("first"), Step("next"), Step("one"), Step("two"));
        foreach (var item in new[]{nestA,nestB})
        {
            var choice = new StepNest();
            item.Recording.Nests.Add(choice);
            item.Recording.Steps[2].NestId = item.Recording.Steps[3].NestId = choice.Id;
        }
        Check("Regenerated nest IDs preserve equivalent choices",await Find(new(Manifest(nestA,nestB))) != null);
        nestB.Recording.Nests.Single().Mode = StepNests.RotateMode;
        Check("Different nest selection modes are not interchangeable",await Find(new(Manifest(nestA,nestB))) == null);
        var conflict = Version("conflict", Step("first", "fill", "Bob"), Step("next"));
        var c = new RecipeRecoveryCoordinator(Manifest(conflict)); c.Before(page); c.Completed(basic.Recording.Steps[0], new(true,true,"Alice",null));
        Check("completed fill cannot satisfy a different fixed value", await Find(c) == null);
        c = new(Manifest(basic)); c.Before(page); c.Completed(basic.Recording.Steps[0], new(true,true,"Alice",null));
        Check("equal fixed value continues after completed fill", (await Find(c))?.Index == 1);
        c = new(Manifest(basic)); c.Before(page); c.Completed(basic.Recording.Steps[0], new(true,true,"Alice",null));
        Check("changed live value cannot satisfy completed fill", await Find(c, probe: (s,_) => Task.FromResult(new RecipeTargetState(true,true,"Changed",null))) == null);
        var api = Version("api", Step("first", "fill"), Step("next")); api.Recording.Steps[0].ApiEndpoint = "https://fixture.test/value";
        c = new(Manifest(api)); c.Before(page); c.Completed(api.Recording.Steps[0], new(true,true,"Alice",null));
        Check("retained API value continues without fetching", (await Find(c))?.Index == 1);

        var normalized = Version("normalized", Step("first", "fill", "A\nlice"), Step("next"));
        c = new(Manifest(normalized)); c.Before(page); c.Completed(normalized.Recording.Steps[0], new(true,true,"Alice",null));
        Check("unchanged literal fill tolerates already verified browser normalization", (await Find(c))?.Index == 1);
        foreach(var kind in new[] { "type", "select" }) {
            var oldInput = Step("first", kind, "Alice");
            var changedInput = Version("changed-" + kind, Step("first",kind,"Bob"), Step("next"));
            c = new(Manifest(changedInput)); c.Before(page); c.Completed(oldInput,new(true,true,"Alice",null));
            Check("completed " + kind + " cannot satisfy a different command", await Find(c) == null);
        }
        var shipping = Step("Name", "fill", "Alice"); shipping.Hints!.Regions = [new() { Role = "form", Name = "Shipping" }];
        var billing = Step("Name", "fill", "Alice"); billing.Hints!.Regions = [new() { Role = "form", Name = "Billing" }];
        Check("same caption in different regions has distinct action identity", RecipeRecoveryCoordinator.Key(shipping) != RecipeRecoveryCoordinator.Key(billing));
        var itemA = Step("Add"); itemA.Hints!.Item = new() { Text = "Product A" };
        var itemB = Step("Add"); itemB.Hints!.Item = new() { Text = "Product B" };
        Check("same caption on different items has distinct action identity", RecipeRecoveryCoordinator.Key(itemA) != RecipeRecoveryCoordinator.Key(itemB));

        var dup = Version("dup", Step("same"), Step("same"), Step("missing"));
        dup.Recording.Nests.Add(new() { Id = "nest", ChooseAvailable = true }); foreach (var option in dup.Recording.Steps) option.NestId = "nest";
        // The missing available member cannot provide independent page evidence.
        Check("duplicate matching anchors count as one", await Find(new(Manifest(dup)), probe: (s,_) => Task.FromResult(new RecipeTargetState(s.Selector != "#missing",true,null,null))) == null);
        var side = Version("side", Step("repair")); side.Recording.SideRecipe = true; side.Recording.EntrySignature = RecipeRecoveryCoordinator.Signature(page);
        var absent = Version("default", Step("absent"));
        c = new(Manifest(absent,side));
        Check("exact-signature side recipe accepts one anchor", (await Find(c))?.Version.RecipeId == "side" && c.HasReturn);
        var returned = await c.ReturnAsync(Capture,Probe,s=>s,_=>{},CancellationToken.None);
        Check("unmatched side return restores original verification position", returned?.Version.RecipeId == "default" && returned.Index == 0 && !c.HasReturn);
        var repairWithRequired=new RecipeRecoveryCoordinator(Manifest(absent,side));
        var repairPage=page with {RequiredTargets=[["parent-remaining-field"]]};
        var repairContinuation=await Find(repairWithRequired,capture:_=>Task.FromResult(repairPage));
        Check("exact-signature side repair can return to parent with remaining required fields",repairContinuation?.Version.RecipeId=="side"&&repairWithRequired.HasReturn);
        var nestRepair = Version("nested-side", Step("repair"), Step("hidden-choice"), Step("disabled-choice"), Step("missing-choice"));
        nestRepair.Recording.SideRecipe = true; nestRepair.Recording.EntrySignature = RecipeRecoveryCoordinator.Signature(page);
        nestRepair.Recording.Nests.Add(new() { Id = "side-nest", ChooseAvailable = true });
        foreach(var option in nestRepair.Recording.Steps.Skip(1)) option.NestId = "side-nest";
        var nestLog = new List<string>();
        var nestedCoordinator = new RecipeRecoveryCoordinator(Manifest(absent,nestRepair));
        var nestedResult = await nestedCoordinator.FindAsync(Capture,(step,_)=>Task.FromResult(step.Selector switch {
            "#hidden-choice" => new RecipeTargetState(false,true,null,null,Outcome:"hidden"),
            "#disabled-choice" => new RecipeTargetState(true,false,null,null),
            "#missing-choice" => new RecipeTargetState(false,false,null,null,Outcome:"missing"),
            _ => new RecipeTargetState(true,true,null,null,step.Selector)
        }),s=>s,nestLog.Add,CancellationToken.None);
        Check("unavailable side nest reports exact range and hidden disabled unresolved counts", nestedResult == null && nestLog.Any(l=>l.Contains("recipe steps 2-4") && l.Contains("1 hidden, 1 disabled, 1 missing or ambiguous")));
        Check("unavailable side nest does not enter a return frame", !nestedCoordinator.HasReturn);
        var hiddenSide=Version("hidden-side",Step("repair"),Step("later-a"),Step("later-b"));
        hiddenSide.Recording.SideRecipe=true;hiddenSide.Recording.EntrySignature=RecipeRecoveryCoordinator.Signature(page);
        hiddenSide.Recording.Nests.Add(new(){Id="pending-nest",ChooseAvailable=true});
        foreach(var option in hiddenSide.Recording.Steps.Skip(1))option.NestId="pending-nest";
        Task<RecipeTargetState> HiddenProbe(WorkflowStep step,CancellationToken _) => Task.FromResult(step.Selector=="#repair"
            ? new RecipeTargetState(true,true,null,null,"repair") : new RecipeTargetState(false,false,null,null,step.Selector,"hidden"));
        var hiddenCoordinator=new RecipeRecoveryCoordinator(Manifest(absent,hiddenSide));
        var hiddenEntry=await Find(hiddenCoordinator,probe:HiddenProbe);
        Check("exact side page defers uniquely identified hidden nest and starts at first action",hiddenEntry?.Index==0&&hiddenCoordinator.HasReturn);
        await hiddenCoordinator.VerifyContinuationAsync(Capture,HiddenProbe,CancellationToken.None);
        hiddenCoordinator.Before(page);hiddenCoordinator.Completed(hiddenSide.Recording.Steps[1],new(true,true,null,true,"selected-choice"));
        var nextPageReady=true;
        try { await hiddenCoordinator.VerifyStagedActionAsync(absent.Recording.Steps[0],Capture,Probe,CancellationToken.None); }
        catch(RecipePreconditionException){nextPageReady=false;}
        Check("Executing the first choice of a final nest ends staged checks for that page",nextPageReady);
        var fallbackParent=await hiddenCoordinator.ReturnAsync(Capture,(s,_)=>Task.FromResult(new RecipeTargetState(false,false,null,null)),s=>s,_=>{},CancellationToken.None);
        var parentGuardCleared=true;
        try { await hiddenCoordinator.VerifyStagedActionAsync(absent.Recording.Steps[0],Capture,Probe,CancellationToken.None); }
        catch(RecipePreconditionException){parentGuardCleared=false;}
        Check("side ending in a chosen nest clears staged guard on fallback parent return",fallbackParent?.Version.RecipeId==absent.RecipeId&&parentGuardCleared&&!hiddenCoordinator.HasReturn);
        var nestedPage = page with { Structure = "second side entry" };
        var inner = Version("inner", Step("inner-entry"));
        inner.Recording.SideRecipe = true;
        inner.Recording.EntrySignature = RecipeRecoveryCoordinator.Signature(nestedPage);
        var nested = new RecipeRecoveryCoordinator(Manifest(absent, hiddenSide, inner));
        var parentPlan = nested.CurrentPlan;
        var outerTrip = await Find(nested,probe:HiddenProbe);
        var suspendedPlan = nested.CurrentPlan;
        var innerTrip = await Find(nested,capture:_=>Task.FromResult(nestedPage));
        Check("Side trips suspend independent plans", outerTrip?.Version == hiddenSide && innerTrip?.Version == inner
            && suspendedPlan != parentPlan && nested.CurrentPlan != suspendedPlan);
        var backToOuter = await nested.ReturnAsync(Capture, (s,_)=>Task.FromResult(new RecipeTargetState(false,false,null,null)), s=>s,_=>{},CancellationToken.None);
        var guardRestored = false;
        try { await nested.VerifyStagedActionAsync(inner.Recording.Steps[0],Capture,Probe,CancellationToken.None); }
        catch(RecipePreconditionException){guardRestored=true;}
        Check("Nested fallback restores suspended hidden-section guard and plan", guardRestored && backToOuter?.Version == hiddenSide
            && nested.HasReturn && nested.CurrentPlan == suspendedPlan);
        var backToRoot = await nested.ReturnAsync(Capture,Probe,s=>s,_=>{},CancellationToken.None);
        Check("Nested side recipes unwind one frame at a time",backToRoot?.Version == absent && !nested.HasReturn && nested.CurrentPlan == parentPlan);

        // An inner trip may advance the outer side recording beyond its
        // interrupted page. This must not create a new global entry point.
        var outerPages = Version("outer-pages", Step("launch"), Step("interrupted"), Step("mark"), Step("finish"));
        outerPages.Recording.SideRecipe = true;
        outerPages.Recording.EntrySignature = RecipeRecoveryCoordinator.Signature(page);
        outerPages.Recording.Steps[0].Page!.Id = new string('1',32);
        outerPages.Recording.Steps[1].Page!.Id = new string('2',32);
        foreach (var anchor in outerPages.Recording.Steps.Skip(2)) anchor.Page!.Id = new string('3',32);
        var laterPage = page with { Token="later", Structure="later controls" };
        Task<RecipePageState> Later(CancellationToken _) => Task.FromResult(laterPage);
        Task<RecipeTargetState> LaterProbe(WorkflowStep s,CancellationToken _) =>
            Task.FromResult(new RecipeTargetState(s.Selector is "#mark" or "#finish",true,null,null,s.Selector));
        async Task<RecipeRecoveryCoordinator> SuspendOuter()
        {
            var run = new RecipeRecoveryCoordinator(Manifest(absent, outerPages, inner));
            var startedOuter = await Find(run);
            if (startedOuter?.Version != outerPages) throw new InvalidOperationException("Outer side fixture did not start.");
            run.Before(page);
            run.Completed(outerPages.Recording.Steps[0],null);
            await run.FindAsync(_=>Task.FromResult(nestedPage),Probe,s=>s,_=>{},CancellationToken.None,failedIndex:1);
            return run;
        }
        var atRoot = new RecipeRecoveryCoordinator(Manifest(absent,outerPages,inner));
        Check("Later side pages cannot initiate a new side repair", await Find(atRoot,Later,LaterProbe)==null);
        var resumeOuter = await SuspendOuter();
        var resumePage = await resumeOuter.ReturnAsync(Later,LaterProbe,s=>s,_=>{},CancellationToken.None);
        Check("A suspended side recipe resumes from a verified later page",resumePage?.Version==outerPages &&
            resumePage.Index==2 && resumePage.PageToken==laterPage.Token && resumeOuter.HasReturn);
        var missingOuter = await SuspendOuter();
        var unverified = await missingOuter.ReturnAsync(_=>Task.FromResult(laterPage with {RequiredTargets=[["extra"]]}),
            LaterProbe,s=>s,_=>{},CancellationToken.None);
        Check("An uncovered required control forbids later-page resume",unverified?.Index==1 && unverified.PageToken=="");
        var recursive = await SuspendOuter();
        var recurrenceLog = new List<string>();
        var recurse = await recursive.FindAsync(Capture,Probe,s=>s,recurrenceLog.Add,CancellationToken.None);
        Check("A suspended side cannot recursively start again",recurse==null && recursive.Current==inner &&
            recurrenceLog.Any(line=>line.Contains("side-active")));
        var branches = Version("branches", Step("route-a"),Step("next-a"), Step("route-b"),Step("next-b"));
        foreach (var anchor in branches.Recording.Steps.Take(2)) anchor.Page!.Id=new string('4',32);
        foreach (var anchor in branches.Recording.Steps.Skip(2)) anchor.Page!.Id=new string('5',32);
        var ambiguousParent = new RecipeRecoveryCoordinator(Manifest(branches,side));
        await Find(ambiguousParent,probe:(s,_)=>Task.FromResult(new RecipeTargetState(s.Selector=="#repair",true,null,null)));
        var stopped = false;
        try { await ambiguousParent.ReturnAsync(Capture,Probe,s=>s,_=>{},CancellationToken.None); }
        catch(RecipePreconditionException){stopped=true;}
        Check("Ambiguous return keeps the suspended frame and blocks fallback",stopped && ambiguousParent.HasReturn && ambiguousParent.Current==side);

        var duplicateParent = Version("same-action-parent",Step("repair"));
        var duplicates = new RecipeRecoveryCoordinator(Manifest(duplicateParent,side));
        await Find(duplicates);
        duplicates.Before(page);
        duplicates.Completed(side.Recording.Steps[0],null);
        var preventedRepeat = false;
        try { await duplicates.ReturnAsync(Capture,Probe,s=>s,_=>{},CancellationToken.None); }
        catch (RecipePreconditionException ex) { preventedRepeat = ex.Message.Contains("already performed"); }
        Check("Fallback cannot repeat a click already performed during the side trip", preventedRepeat && duplicates.HasReturn);
        foreach (var incomplete in new[]{false,true})
        {
            var observing = new RecipeRecoveryCoordinator(Manifest(absent,side));
            await Find(observing);
            var protectedFrame = false;
            try { await observing.ReturnAsync(_=>incomplete ? Task.FromResult(page with { Inventory = baseline with { Complete=false } })
                : throw new InvalidOperationException("fixture read failed"),Probe,s=>s,_=>{},CancellationToken.None); }
            catch (RecipePreconditionException) { protectedFrame=true; }
            Check((incomplete ? "Incomplete" : "Failed")+" return inspection cannot become an unverified fallback",protectedFrame && observing.HasReturn);
            var retryFrame=await observing.ReturnAsync(Capture,Probe,s=>s,_=>{},CancellationToken.None);
            Check("Successful reinspection can still return to the parent",retryFrame?.Version==absent && !observing.HasReturn);
        }

        var hiddenFirst=Version("hidden-first",Step("later-a"),Step("repair"));
        hiddenFirst.Recording.SideRecipe=true;hiddenFirst.Recording.EntrySignature=RecipeRecoveryCoordinator.Signature(page);
        hiddenFirst.Recording.Nests.Add(new(){Id="first-nest",ChooseAvailable=true});hiddenFirst.Recording.Steps[0].NestId="first-nest";
        Check("side repair cannot enter at an entirely hidden first nest",await Find(new(Manifest(absent,hiddenFirst)),probe:HiddenProbe)==null);
        hiddenSide.Recording.EntrySignature=new string('E',64);
        Check("hidden nest cannot relax side entry signature",await Find(new(Manifest(absent,hiddenSide)),probe:HiddenProbe)==null);
        side.Recording.EntrySignature = new string('F',64);
        Check("different side signature is rejected", await Find(new(Manifest(absent,side))) == null);
        side.Recording.EntrySignature = RecipeRecoveryCoordinator.Signature(page);
        var parent = Version("parent", Step("missing-parent"), Step("next-parent"));
        var draft = new Workflow { Steps = new(parent.Recording.Steps) }; draft.Steps.Add(Step("live-added"));
        c = new(Manifest(parent,side));
        var entered = await c.FindAsync(Capture, (s,_) => Task.FromResult(new RecipeTargetState(s.Selector == "#repair",true,null,null)), s=>s, _=>{}, CancellationToken.None, failedIndex: 1, executing: draft);
        Check("side entry captures the live parent draft", entered?.Version.RecipeId == "side" && c.HasReturn);
        using(var returnStop = new CancellationTokenSource()) {
            returnStop.Cancel(); var returnCancelled = false;
            try { await c.ReturnAsync(Capture,Probe,s=>s,_=>{},returnStop.Token); } catch(OperationCanceledException) { returnCancelled = true; }
            Check("cancelled side return preserves the return stack", returnCancelled && c.HasReturn);
        }
        var restored = await c.ReturnAsync(Capture,(s,_)=>Task.FromResult(new RecipeTargetState(false,false,null,null)),s=>s,_=>{},CancellationToken.None);
        Check("fallback side return preserves live edits and interrupted index", restored?.Index == 1 && restored.Version.Recording.Steps.Last().Selector == "#live-added");
        var settlingParent=Version("settling-parent",Step("parent-field","fill"),Step("parent-next"));
        var settlingSide=Version("settling-side",Step("side-repair"));
        settlingSide.Recording.SideRecipe=true;settlingSide.Recording.EntrySignature=RecipeRecoveryCoordinator.Signature(page);
        var settling=new RecipeRecoveryCoordinator(Manifest(settlingParent,settlingSide));
        await settling.FindAsync(Capture,(s,_)=>Task.FromResult(new RecipeTargetState(s.Selector=="#side-repair",true,null,null,s.Selector)),s=>s,_=>{},CancellationToken.None);
        var settlingCaptures=0;var settlingLog=new List<string>();
        var settledReturn=await settling.ReturnAsync(_=>Task.FromResult(++settlingCaptures==3?page with {Token="changed-during-validation"}:page),Probe,s=>s,settlingLog.Add,CancellationToken.None);
        Check("transient return validation retries the pinned parent instead of dropping its return frame",settledReturn?.Version.RecipeId==settlingParent.RecipeId&&settledReturn.PageToken.Length>0&&settlingCaptures>3&&!settling.HasReturn&&settlingLog.Any(x=>x.Contains("page is settling")));
        Check("plain timeout is not a recipe mismatch", !RecipeRecoveryCoordinator.IsMismatch(new TimeoutException()));
        Check("target lookup timeout is a recipe mismatch", RecipeRecoveryCoordinator.IsMismatch(new TimeoutException(), "target lookup"));
        var unresolved = Version("unresolved", Step("first", "fill", "{{missing}}"), Step("next"));
        Check("unavailable variable prevents continuation", await Find(new(Manifest(unresolved))) == null);

        foreach(var mutation in new[]{"value","replacement","document","readiness","required fields"}) {
            var guard=new RecipeRecoveryCoordinator(Manifest(basic));
            await guard.FindAsync(Capture,(s,_)=>Task.FromResult(State(s)),s=>s,_=>{},CancellationToken.None);
            var rejectedAtBoundary=false;
            try { await guard.VerifyContinuationAsync(_=>Task.FromResult(mutation=="document" ? page with {Token="new"} : mutation=="readiness" ? page with {Ready=false} : mutation=="required fields" ? page with {RequiredTargets=[["new-field"]]} : page),
                (s,_)=>Task.FromResult(mutation=="value" ? State(s) with {Value="modified"} : mutation=="replacement" ? State(s) with {TargetIdentity="new:"+s.Selector} : State(s)),CancellationToken.None); }
            catch(RecipePreconditionException) { rejectedAtBoundary=true; }
            Check("action boundary rejects "+mutation,rejectedAtBoundary);
        }
        Check("changed recovery preconditions do not trigger another automatic recipe switch", !RecipeRecoveryCoordinator.IsMismatch(new RecipePreconditionException()));
        var equivalent=true; var corpus=new Random(20261208);
        for(var scenario=0;scenario<100;scenario++) {
            var entries=Enumerable.Range(0,corpus.Next(2,14)).Select(i=>Version("case-"+i,Step("field-"+corpus.Next(5),"fill","value-"+corpus.Next(3)),Step("next-"+corpus.Next(3)))).OrderBy(_=>corpus.Next()).ToArray();
            var visible=entries.SelectMany(v=>v.Recording.Steps).Select(s=>s.Selector).Distinct().ToDictionary(k=>k,_=>corpus.Next(4)!=0);
            RecipeTargetState Answer(WorkflowStep step)=>new(visible[step.Selector],!step.Selector.EndsWith("4"),"",null,step.Selector);
            var manifest=Manifest(entries);
            var serial=await new RecipeRecoveryCoordinator(manifest).FindAsync(Capture,(s,_)=>Task.FromResult(Answer(s)),x=>x,_=>{},CancellationToken.None);
            var batchedAnswer=await new RecipeRecoveryCoordinator(manifest).FindAsync(Capture,(s,_)=>Task.FromResult(Answer(s)),x=>x,_=>{},CancellationToken.None,
                probeBatch:(steps,_)=>Task.FromResult(steps.Select(Answer).ToArray()));
            if(serial?.Version.RecipeId!=batchedAnswer?.Version.RecipeId || serial?.Index!=batchedAnswer?.Index) {equivalent=false;lines.Add("Mismatch seed20261208 scenario"+scenario);break;}
        }
        Check("100 seeded candidate corpora preserve serial versus batched decisions (seed 20261208)",equivalent);
        // Mixed legacy/new recordings: one logical page must not turn into an
        // independently selectable tail because its session URL or outlines changed.
        var incompletePage=page with {RequiredTargets=[["#unrecorded-required"]]};
        Check("A partial recipe cannot omit an unanswered required field",await Find(new(Manifest(basic)),capture:_=>Task.FromResult(incompletePage),probe:(s,_)=>Task.FromResult(State(s)))==null);
        var completePage=page with {RequiredTargets=[["#first"]]};
        Check("A recipe covering the required field remains eligible",await Find(new(Manifest(basic)),capture:_=>Task.FromResult(completePage),probe:(s,_)=>Task.FromResult(State(s)))!=null);
        var mixed=Version("mixed",Step("top","fill","A"),Step("middle","fill","B"),Step("bottom","fill","C"),Step("finish"));
        foreach(var step in mixed.Recording.Steps)step.Page=null;
        mixed.Recording.Steps[1].Page=new(){Id="11111111111111111111111111111111",Doc="newsession"};
        mixed.Recording.Steps[1].Url="https://fixture.test/form?session=other";
        var mixedSelected=await Find(new(Manifest(mixed)),probe:(s,_)=>Task.FromResult(State(s)));
        Check("Mixed legacy metadata resumes at the top of the complete matched page",mixedSelected?.Index==0);
        var tailOnly=await Find(new(Manifest(mixed)),probe:(s,_)=>Task.FromResult(State(s) with {Unique=s.Selector!="#top"}));
        Check("A matching tail cannot bypass the missing first field of a legacy page",tailOnly==null);
        var boundary=Version("boundary",Step("first"),Step("submit"),Step("top","fill"),Step("bottom","fill"));
        foreach(var step in boundary.Recording.Steps)step.Page=null;
        boundary.Recording.Steps[1].Fingerprint=new(){Submit=true};
        var selectedPage=await Find(new(Manifest(boundary)),probe:(s,_)=>Task.FromResult(State(s) with {Unique=s.Selector is "#top" or "#bottom"}));
        Check("A legacy submission starts the following complete page",selectedPage?.Index==2);
        var stalePageId=Version("stale-page-id",Step("first"),Step("submit"),Step("top","fill"),Step("bottom","fill"));
        for(var i=0;i<4;i++)stalePageId.Recording.Steps[i].Page=new(){Id="22222222222222222222222222222222",Doc=i<2?"documentone":"documenttwo"};
        var docPage=await Find(new(Manifest(stalePageId)),probe:(s,_)=>Task.FromResult(State(s) with {Unique=s.Selector is "#top" or "#bottom"}));
        Check("A changed document overrides a stale shared page identifier",docPage?.Index==2);
        var kept=Version("validation",Step("first"),Step("submit"),Step("bottom","fill"));
        foreach(var step in kept.Recording.Steps)step.Page=new(){Id="33333333333333333333333333333333",Doc="samedocument"};
        kept.Recording.Steps[1].Fingerprint=new(){Submit=true};
        Check("Same-document validation does not invent a new page after submit",RecipeRecoveryCoordinator.RecordingPageStarts(kept.Recording.Steps).Count(x=>x)==1);
        var explicitPage=Version("explicit-page",Step("top","fill"),Step("bottom","fill"),Step("finish"));
        foreach(var item in explicitPage.Recording.Steps)item.Page=new(){Id="44444444444444444444444444444444"};
        explicitPage.Recording.Steps[0].Fingerprint=new(){Submit=true};
        Check("Shared recorded page overrides legacy submission inference",RecipeRecoveryCoordinator.RecordingPageStarts(explicitPage.Recording.Steps).Count(x=>x)==1);
        var disabledBoundary=new WorkflowStep{Kind="navigate",Enabled=false,Url="https://other.test",Page=new(){Id="other",Doc="other"}};
        explicitPage.Recording.Steps.Insert(1,disabledBoundary);
        Check("Disabled navigation cannot split an executable page",RecipeRecoveryCoordinator.RecordingPageStarts(explicitPage.Recording.Steps).Count(x=>x)==1);
        var explicitSelected=await Find(new(Manifest(explicitPage)),probe:(s,_)=>Task.FromResult(State(s)));
        Check("Page with disabled boundary still starts at its first active action",explicitSelected?.Index==0);
        explicitPage.Recording.Steps[2].Page=new(){Id="55555555555555555555555555555555"};
        Check("Explicit changed page ID remains a real boundary",RecipeRecoveryCoordinator.RecordingPageStarts(explicitPage.Recording.Steps)[2]);
        var rejectLog=new List<string>();
        await new RecipeRecoveryCoordinator(Manifest(basic)).FindAsync(Capture,(s,_)=>Task.FromResult(State(s) with {Unique=false}),x=>x,rejectLog.Add,CancellationToken.None);
        Check("Rejection identifies recipe, page range and failed step without field values",rejectLog.Any(x=>x.Contains("'basic' v1, page steps 1-2, step 1 [target-not-unique]"))&&!rejectLog.Any(x=>x.Contains("Alice")));
        rejectLog.Clear();
        await new RecipeRecoveryCoordinator(Manifest(basic)).FindAsync(_=>Task.FromResult(incompletePage),(s,_)=>Task.FromResult(State(s)),x=>x,rejectLog.Add,CancellationToken.None);
        Check("Missing required coverage has a distinct rejection code",rejectLog.Any(x=>x.Contains("[required-uncovered]")));
        rejectLog.Clear();
        using(var diagnostic=new RecipeRejectionDiagnostics(rejectLog.Add)) {
            for(var i=0;i<5000;i++)diagnostic.Reject("Fixture\r\nInjected",1,1,3,"target-not-unique","Recorded target is missing or ambiguous.",1);
        }
        Check("Large-catalog diagnostics are bounded and retain total counts",rejectLog.Count==65&&rejectLog.Last().Contains("target-not-unique=5000")&&rejectLog.Last().Contains("4936 additional"));
        Check("Recipe names cannot inject diagnostic lines",rejectLog.All(x=>!x.Contains('\n')&&!x.Contains('\r')));
        var staged=Version("staged",Step("account","fill"),Step("reveal"),Step("detail","fill"),Step("finish"));
        RecipeTargetState StagedState(WorkflowStep step)=>step.Selector switch {
            "#reveal"=>State(step) with {RevealRegions="region"},
            "#detail"=>new(false,false,null,null,Outcome:"hidden",HiddenContainers:"field|region|form"),
            _=>State(step)
        };
        var stagedFound=await Find(new(Manifest(staged)),probe:(s,_)=>Task.FromResult(StagedState(s)));
        Check("Explicit disclosure dependency allows a hidden later field after two earlier anchors",stagedFound?.Index==0&&stagedFound.Description.Contains("staged verification of 1"));
        Check("Hidden target without a controlling region is refused",await Find(new(Manifest(staged)),probe:(s,_)=>Task.FromResult(StagedState(s) with {RevealRegions=""}))==null);
        Check("Ambiguous target cannot be deferred as a hidden field",await Find(new(Manifest(staged)),probe:(s,_)=>Task.FromResult(s.Selector=="#detail"?StagedState(s) with {Outcome="ambiguous"}:StagedState(s)))==null);
        Check("Missing DOM node cannot be assumed to appear later",await Find(new(Manifest(staged)),probe:(s,_)=>Task.FromResult(s.Selector=="#detail"?StagedState(s) with {Outcome="none",HiddenContainers=""}:StagedState(s)))==null);
        Check("Disabled disclosure control cannot authorize deferral",await Find(new(Manifest(staged)),probe:(s,_)=>Task.FromResult(s.Selector=="#reveal"?StagedState(s) with {Enabled=false}:StagedState(s)))==null);
        var noPrefix=Version("no-prefix",Step("reveal"),Step("detail","fill"),Step("finish"));
        Check("A generic disclosure alone does not establish page identity",await Find(new(Manifest(noPrefix)),probe:(s,_)=>Task.FromResult(StagedState(s)))==null);
        var wrongOrder=Version("wrong-order",Step("account","fill"),Step("detail","fill"),Step("reveal"),Step("finish"));
        Check("A later disclosure cannot authorize an earlier hidden action",await Find(new(Manifest(wrongOrder)),probe:(s,_)=>Task.FromResult(StagedState(s)))==null);
        var conflictingStage=Version("conflict",Step("account","fill"),Step("reveal"),Step("detail","fill","different-value"),Step("finish"));
        Check("Conflicting staged recipes remain ambiguous",await Find(new(Manifest(staged,conflictingStage)),probe:(s,_)=>Task.FromResult(StagedState(s)))==null);
        var unsafeStage=Version("unsafe-stage",Step("account","fill"),Step("unknown-action"),Step("reveal"),Step("detail","fill"),Step("finish"));
        Check("Staged recovery refuses an unrelated click before deferred verification",await Find(new(Manifest(unsafeStage)),probe:(s,_)=>Task.FromResult(StagedState(s)))==null);
        var submitStage=Version("submit-stage",Step("account","fill"),Step("reveal"),Step("detail","fill"),Step("finish"));
        foreach(var item in submitStage.Recording.Steps)item.Page=new(){Id="77777777777777777777777777777777"};
        submitStage.Recording.Steps[0].Fingerprint=new(){Submit=true};
        Check("Staged recovery refuses a recorded auto-submit before hidden fields",await Find(new(Manifest(submitStage)),probe:(s,_)=>Task.FromResult(StagedState(s)))==null);
        var stagedGuard=new RecipeRecoveryCoordinator(Manifest(staged));
        await stagedGuard.FindAsync(Capture,(s,_)=>Task.FromResult(StagedState(s)),x=>x,_=>{},CancellationToken.None);
        var changedDependency=false;
        try{await stagedGuard.VerifyContinuationAsync(Capture,(s,_)=>Task.FromResult(s.Selector=="#reveal"?StagedState(s) with {RevealRegions="different-region"}:StagedState(s)),CancellationToken.None);}
        catch(RecipePreconditionException){changedDependency=true;}
        Check("Disclosure dependency is revalidated before the first continued action",changedDependency);
        RecipeControl Control(string id,string role,bool editable)=>new(id,"input",role,"Field","group","Question","form","text",true,editable,false,true);
        var inventoryPage=page with {Inventory=new([Control("#first","textbox",true),Control("#next","button",false)],true,10,0)};
        Check("complete page inventory maps recorded inputs to editable controls",await Find(new(Manifest(basic)),capture:_=>Task.FromResult(inventoryPage),probe:(s,_)=>Task.FromResult(State(s)))!=null);
        Check("inventory rejects a fill whose live control is a button",await Find(new(Manifest(basic)),capture:_=>Task.FromResult(inventoryPage with {Inventory=new([Control("#first","button",false)],true,10,0)}),probe:(s,_)=>Task.FromResult(State(s)))==null);
        Check("incomplete page inventory never authorizes a partial match",await Find(new(Manifest(basic)),capture:_=>Task.FromResult(inventoryPage with {Inventory=new([],false,20001,0)}),probe:(s,_)=>Task.FromResult(State(s)))==null);
        var inventoryGuard=new RecipeRecoveryCoordinator(Manifest(basic));
        await inventoryGuard.FindAsync(_=>Task.FromResult(inventoryPage),(s,_)=>Task.FromResult(State(s)),x=>x,_=>{},CancellationToken.None);
        var inventoryChanged=false;
        try{await inventoryGuard.VerifyContinuationAsync(_=>Task.FromResult(inventoryPage with {Inventory=new([Control("#first","textbox",true),Control("#next","button",false),Control("new-control","textbox",true)],true,11,0)}),(s,_)=>Task.FromResult(State(s)),CancellationToken.None);}
        catch(RecipePreconditionException){inventoryChanged=true;}
        Check("new unrecorded controls invalidate the page inventory before acting",inventoryChanged);
        var customRadio=Version("custom-radio",Step("choice"),Step("next"));
        var ariaPage=page with {RequiredTargets=[["#choice"]],Inventory=new([Control("#choice","radio",false),Control("#next","button",false)],true,10,0)};
        Check("recorded custom-radio clicks cover ARIA-required groups",await Find(new(Manifest(customRadio)),capture:_=>Task.FromResult(ariaPage),probe:(s,_)=>Task.FromResult(State(s)))!=null);
        var footerPage=inventoryPage with {RequiredTargets=[["#first"],["newsletter"]],Inventory=new([Control("#first","textbox",true),Control("#next","button",false),Control("newsletter","textbox",true) with {FormIdentity="newsletter-form"}],true,15,0)};
        Check("independent required footer form does not block the recorded main form",await Find(new(Manifest(basic)),capture:_=>Task.FromResult(footerPage),probe:(s,_)=>Task.FromResult(State(s)))!=null);
        Check("missing required input in the same form still blocks continuation",await Find(new(Manifest(basic)),capture:_=>Task.FromResult(footerPage with {Inventory=new([Control("#first","textbox",true),Control("#next","button",false),Control("newsletter","textbox",true)],true,15,0)}),probe:(s,_)=>Task.FromResult(State(s)))==null);
        Check("global actions cannot use form scoping to ignore required controls",await Find(new(Manifest(basic)),capture:_=>Task.FromResult(footerPage with {Inventory=new([Control("#first","textbox",true),Control("#next","button",false) with {FormIdentity=""},Control("newsletter","textbox",true) with {FormIdentity="newsletter-form"}],true,15,0)}),probe:(s,_)=>Task.FromResult(State(s)))==null);
        var random = new Random(20261207);
        var deterministic = true;
        for(var i=0;i<12;i++) {
            var other = Version("other", Step("first", "fill", "different"), Step("next"));
            var shuffled = new[] { basic, other }.OrderBy(_ => random.Next()).ToArray();
            deterministic &= await Find(new(Manifest(shuffled))) == null;
        }
        Check("ambiguous actions stay rejected across twelve catalog orders", deterministic);
        using var stop = new CancellationTokenSource(); stop.Cancel(); var cancelled = false;
        try { await new RecipeRecoveryCoordinator(Manifest(basic)).FindAsync(Capture,Probe,s=>s,_=>{},stop.Token); } catch(OperationCanceledException) { cancelled = true; }
        Check("cancellation propagates without recovery", cancelled);
        lines.Add(failed == 0 ? "ALL PASSED" : $"{failed} FAILED"); File.WriteAllLines(report,lines);
        if(failed > 0) throw new InvalidOperationException($"{failed} recovery checks failed.");
    }
}
