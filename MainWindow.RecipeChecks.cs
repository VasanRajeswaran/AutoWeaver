using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Text.Json;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Recipes;

namespace AutoWeaver;
public partial class MainWindow
{
    internal static async Task CheckRecipePlaybackAsync(string report)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Test isolation required.");
        File.WriteAllText(report, "INFO local fixture only; actual WebView2 and Background execution\n");
        void Write(string value) => File.AppendAllText(report, value + "\n");
        void Check(string name, bool ok) { Write((ok ? "PASS " : "FAIL ") + name); if (!ok) throw new InvalidOperationException(name); }
        await using var site = new RecipeFixtureSite();
        var root = Path.Combine(TestIsolation.Root!, "recipe-playback"); Directory.CreateDirectory(root);
        Workflow Make(string middle, string last)
        {
            var workflow = new Workflow { StartUrl = site.Url, Name = "Local adaptive fixture" };
            for (var index = 0; index < 3; index++)
            {
                var name = index == 0 ? "first" : index == 1 ? middle : last;
                var page = Guid.NewGuid().ToString("N");
                if (index == 0) workflow.Steps.Add(new() { Kind = "navigate", Url = site.Url, TimeoutMs = 3000, DelayMs = 0, Page = new() { Id = page } });
                workflow.Steps.Add(new() { Kind = "fill", Label = "Fill " + name, Selector = "#" + name, Url = site.Url, Value = name + "-value", DelayMs = 0, TimeoutMs = 1200,
                    Hints = new() { Tag = "input", Role = "textbox", Type = "text", Name = name + " detail", Label = name + " detail" }, Page = new() { Id = page } });
                workflow.Steps.Add(new() { Kind = "click", Label = "Continue " + name, Selector = "#next" + (index + 1), Url = site.Url, DelayMs = 0, TimeoutMs = 1200,
                    Hints = new() { Tag = "button", Role = "button", Name = "Continue " + name, Text = "Continue " + name }, Page = new() { Id = page } });
            }
            workflow.Steps.Add(new() { Kind = "assertText", Selector = "#done", Value = "Fixture completed", Url = site.Url, TimeoutMs = 2000, DelayMs = 0, Page = workflow.Steps.Last().Page });
            return workflow;
        }
        var store = new WorkflowStore(Path.Combine(root, "library")); var path = Path.Combine(root, "Fixture.awflow");
        var original = Make("standard", "final"); store.SaveAs(original, path);
        var catalog = WorkflowDatabase.InitializeRecipes(path);
        catalog = WorkflowDatabase.AddRecipe(path, catalog.Revision, "Seasonal", RecipeRecording.Capture(Make("seasonal", "unavailable")));
        catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, true);
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        try
        {
            var queueMode = Environment.GetEnvironmentVariable("AW_RECIPE_CHECK_FOCUS");
            var queueFocus = queueMode is "queue" or "queue-key";
            window.Show(); var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(50, deadline.Token);
            Check("Studio initializes", window._ready);
            window._engine.Proxy.UseDirect(); window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            window._engine.Log += Write;
            if (queueMode == "restart")
            {
                await CheckRestartPlaybackAsync(site,root,store,Write,deadline.Token);
                Write("ALL PASSED (restart safety)");
                return;
            }
            if (queueMode is "nested" or "nested-worker")
            {
                await CheckNestedPlaybackAsync(window, site, root, store, queueMode == "nested-worker", Write, Check, deadline.Token);
                Write("ALL PASSED (nested playback)");
                return;
            }
            IReadOnlyList<JobStepResult> studioReport = [];
            window._engine.RecipeReportForTests = rows => studioReport = rows;
            void CheckParentReport(string scenario)
            {
                Check(scenario + " reports the parent navigation only once",
                    studioReport.Count(row => row.Action == "navigate" && row.Status == "Passed") == 1 &&
                    !studioReport.GroupBy(row => (row.RecipeRevision, row.StepId))
                        .Any(group => group.Any(row => row.Status == "Passed") && group.Any(row => row.Status == "Not run")));
            }
            var studio = WorkflowStore.ReadFile(path);
            if (!queueFocus && Environment.GetEnvironmentVariable("AW_RECIPE_CHECK_FOCUS") != "recording")
            {
            await window._engine.ReplayAsync(studio, new() { UseWindowsCursor = false }, deadline.Token);
            CheckParentReport("Studio A → B → A");
            Check("Studio A → B → A completes with no duplicate submissions", site.Submissions.ToArray().SequenceEqual(new[] { "1=first-value", "2=seasonal-value", "3=final-value" }));
            }
            while (site.Submissions.TryDequeue(out _)) { }
            using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseDirect();
            var background = new PlaywrightWorkflowRunner(); background.Log += Write;
            IReadOnlyList<JobStepResult> workerReport = [];
            background.RecipeReportForTests = rows => workerReport = rows;
            if (!queueFocus && Environment.GetEnvironmentVariable("AW_RECIPE_CHECK_FOCUS") != "recording")
            {
            using var recoveryModel = new AiRecoveryChecks.ScriptedModel();
            await background.RunAsync(WorkflowStore.ReadFile(path), new() { UseWindowsCursor = false }, new()
            {
                ProfileDirectory = Path.Combine(root, "background"), ArtifactsDirectory = Path.Combine(root, "artifacts"),
                ProxyServer = gateway.ProxyUri, Headless = true,
                AiAgent = new() { Name="Local test agent", Provider="openai-compatible", Endpoint="http://127.0.0.1:1/v1", Model="mock-model", MaxCallsPerRun=30 },
                AiRecovery = AiRecoveryChecks.DemoSettings(), AiProviderForTests = recoveryModel
            }, deadline.Token);
            Check("Verified recipe takes precedence over scheduled AI recovery", recoveryModel.Calls == 0);
            Check("Background A → B → A completes with no duplicate submissions", site.Submissions.ToArray().SequenceEqual(new[] { "1=first-value", "2=seasonal-value", "3=final-value" }));
            }
            async Task Exercise(string label, bool expectSuccess, bool history = false, string[]? expectedSubmissions = null, int? apiCalls = null, string? boundaryMutation = null)
            {
                if (queueFocus) return;
                if (Environment.GetEnvironmentVariable("AW_RECIPE_CHECK_FOCUS") == "hidden" && !label.Contains("hidden side recipe") && !label.Contains("staged local disclosure")) return;
                if (Environment.GetEnvironmentVariable("AW_RECIPE_CHECK_FOCUS") == "recording" && !label.Contains("recorded SQLite") && !label.Contains("side recipe")) return;
                if (Environment.GetEnvironmentVariable("AW_RECIPE_CHECK_FOCUS") == "tail" && !label.Contains("partial page") && !label.Contains("nested") && !label.Contains("recorded SQLite") && !label.Contains("side recipe")) return;
                foreach (var engine in new[] { "Studio", "Background" })
                {
                    while (site.Submissions.TryDequeue(out _)) { }
                    site.ApiCalls = 0;
                    var injected = 0;
                    window._engine.RecipeBoundaryForTests = boundaryMutation == null ? null : async () => { injected++; await window._engine.ExecuteScriptAsync(boundaryMutation); };
                    background.RecipeBoundaryForTests = boundaryMutation == null ? null : async page => { injected++; await page.EvaluateAsync(boundaryMutation); };
                    var observedSince = DateTimeOffset.UtcNow;
                    var completed = false;
                    try
                    {
                        var replay = new ReplayOptions { UseWindowsCursor = false, IncludePreviousRecipeVersions = history };
                        if (engine == "Studio") await window._engine.ReplayAsync(WorkflowStore.ReadFile(path), replay, deadline.Token);
                        else await background.RunAsync(WorkflowStore.ReadFile(path), replay, new()
                        {
                            ProfileDirectory = Path.Combine(root, "background"), ArtifactsDirectory = Path.Combine(root, "artifacts"),
                            ProxyServer = gateway.ProxyUri, Headless = true
                        }, deadline.Token);
                        completed = true;
                    }
                    catch (Exception ex) when (!expectSuccess && ex is not OperationCanceledException) { Write("Expected stop: " + ex.GetType().Name + ": " + ex.Message); }
                    window._engine.RecipeBoundaryForTests=null; background.RecipeBoundaryForTests=null;
                    if(boundaryMutation!=null) Check(engine+" mutation injected exactly once", injected==1);
                    Check(engine + " " + label, completed == expectSuccess);
                    Check(engine + " " + label + " submission boundary", site.Submissions.ToArray().SequenceEqual(expectedSubmissions ?? (expectSuccess
                        ? new[] { "1=first-value", "2=seasonal-value", "3=final-value" } : new[] { "1=first-value" })));
                    if (engine == "Background") Check(label + " observes this run’s submissions", background.Observations.Requests().Count(r => r.Started >= observedSince && r.Method == "POST" && r.Url.Contains("/hit")) == (expectedSubmissions?.Length ?? (expectSuccess ? 3 : 1)));
                    if (apiCalls != null) Check(engine + " API fetch count", site.ApiCalls == apiCalls);
                }
            }
            site.DisclosurePage=true;
            var disclosurePath=path;
            Workflow Disclosure(bool original) {
                var f=new Workflow{StartUrl=site.Url,Name="Local disclosure"};
                f.Steps.Add(new(){Kind="navigate",Url=site.Url,DelayMs=0,TimeoutMs=3000});
                foreach(var (id,kind,caption) in new[]{("account","fill","Account detail"),("reveal","click","Show reference"),("reference","fill","Reference detail"),("finish","click","Finish local test")}) {
                    var missing=original&&id=="account";
                    f.Steps.Add(new(){Kind=kind,Url=site.Url,Selector="#"+(missing?"unavailable":id),Value=kind=="fill"?id+"-value":"",Label="Local "+id,DelayMs=0,TimeoutMs=1200,
                        Page=new(){Id="66666666666666666666666666666666"},Hints=new(){Tag=kind=="fill"?"input":"button",Role=kind=="fill"?"textbox":"button",Label=kind=="fill"?(missing?"Unavailable detail":caption):"",Name=missing?"Unavailable detail":caption}});
                }
                f.Steps.Add(new(){Kind="assertText",Selector="#result",Value="Local fields verified",Url=site.Url,DelayMs=0,TimeoutMs=2000,Page=new(){Id="66666666666666666666666666666666"}});
                return f;
            }
            path=Path.Combine(root,"Local disclosure.awflow");store.SaveAs(Disclosure(true),path);
            var disclosureCatalog=WorkflowDatabase.InitializeRecipes(path);
            disclosureCatalog=WorkflowDatabase.AddRecipe(path,disclosureCatalog.Revision,"Local staged form",RecipeRecording.Capture(Disclosure(false)));
            WorkflowDatabase.SetRecipeMatching(path,disclosureCatalog.Revision,true);
            site.UnrelatedRequiredForm=true;
            await Exercise("staged local disclosure fills both fields and ignores unrelated forms without submissions",true,expectedSubmissions:[],apiCalls:0);
            site.UnrelatedRequiredForm=false;
            site.NeverReveal=true;
            await Exercise("staged local disclosure stops when the field never appears",false,expectedSubmissions:[],apiCalls:0);
            site.NeverReveal=false;site.ExtraRequiredOnReveal=true;
            await Exercise("staged local disclosure blocks finish when an unrecorded required field appears",false,expectedSubmissions:[],apiCalls:0);
            site.ExtraRequiredOnReveal=false;site.DisclosurePage=false;path=disclosurePath;
            // Exact side-entry signature with future fields AND an available-option nest hidden.
            // No aria-controls: page identity permits deferral, not an inferred disclosure link.
            site.ConditionalSidePage=true;
            site.ChoiceOverlay=queueFocus;
            site.AmbiguousEntry=queueMode=="queue-key";
            var previousPath=path;path=Path.Combine(root,"Conditional side.awflow");
            var parentFlow=new Workflow{StartUrl=site.Url,Name="Conditional parent"};
            parentFlow.Steps.Add(new(){Kind="navigate",Url=site.Url,DelayMs=0});
            parentFlow.Steps.Add(new(){Kind="click",Url=site.Url,Selector="#resume",DelayMs=0,TimeoutMs=1200,Hints=new(){Tag="button",Role="button",Name="Return to parent",Text="Return to parent"}});
            parentFlow.Steps.Add(new(){Kind="assertText",Url=site.Url,Selector="#result",Value="Parent resumed",DelayMs=0,TimeoutMs=2000});
            if (site.AmbiguousEntry)
            {
                parentFlow.Steps[1].Selector = "#resume, .duplicate-entry";
                parentFlow.Steps[1].Hints = null;
            }
            // The choice following a side trip belongs to this repetition. Rebuilding
            // the parent must not consume the following run's rotation as well.
            var rotation = new StepNest { Name = "Parent rotation", Mode = StepNests.RotateMode };
            parentFlow.Nests.Add(rotation);
            parentFlow.Steps.Last().NestId = rotation.Id;
            parentFlow.Steps.Add(new(){Kind="assertText",Url=site.Url,Selector="#result",Value="Parent resumed",DelayMs=0,TimeoutMs=2000,NestId=rotation.Id});
            store.SaveAs(parentFlow,path);
            long RotationCount()
            {
                var file = Path.Combine(AppPaths.DataRoot, "nest-rotation.json");
                return JsonSerializer.Deserialize<Dictionary<string,long>>(File.ReadAllText(file))![parentFlow.Id + ":" + rotation.Id];
            }
            await window._engine.NavigateAsync(site.Url);await Task.Delay(500,deadline.Token);
            var entryPage=await RecipeBrowserProbe.ReadPageWebViewAsync(window.Browser.CoreWebView2,true,deadline.Token);
            var repairFlow=new Workflow{StartUrl=site.Url,Name="Conditional side"};
            repairFlow.Steps.Add(new(){Kind="click",Url=site.Url,Selector=queueFocus?"#old-choice-face":"#choice-face",DelayMs=0,TimeoutMs=4000,
                Page=new(){Id="77777777777777777777777777777777"},Hints=new(){Tag="div",Text="Choose locally",Classes=["choice-face","local-choice"]}});
            repairFlow.Steps.Add(new(){Kind="click",Url=site.Url,Selector="#custom-face",DelayMs=0,TimeoutMs=4000,
                Page=new(){Id="77777777777777777777777777777777"},Hints=new(){Tag="span",Text="Custom choice",Classes=["custom-face","local-choice"]}});
            foreach(var (id,kind,name) in new[]{("account","fill","Account detail"),("reveal","click","Show reference"),("reference","fill","Reference detail"),("alpha","click","Alpha"),("beta","click","Beta"),("finish","click","Finish local repair")}) {
                var choice=id is "alpha" or "beta";
                repairFlow.Steps.Add(new(){Kind=kind,Url=site.Url,Selector="#"+id,Value=kind=="fill"?id+"-value":"",DelayMs=0,TimeoutMs=4000,NestId=choice?"88888888888888888888888888888888":"",
                    Page=new(){Id="77777777777777777777777777777777"},Hints=new(){Tag=kind=="fill"||choice?"input":"button",Role=choice?"radio":kind=="fill"?"textbox":"button",Name=name,Label=kind=="fill"?name:"",Text=choice?name:"",Question=choice?"Local choice":""}});
            }
            repairFlow.Nests.Add(new(){Id="88888888888888888888888888888888",Name="Local choice",ChooseAvailable=true});
            // Delete a final no-op after the runner chooses it, before it starts.
            // The next action must still come from the suspended parent.
            if (!queueFocus)
                repairFlow.Steps.Add(new() { Kind="wait", Label="Side boundary test", DelayMs=50, Url=site.Url });
            var sideData=RecipeRecording.Capture(repairFlow);sideData.SideRecipe=true;sideData.EntrySignature=RecipeRecoveryCoordinator.Signature(entryPage);
            var sideCatalog=WorkflowDatabase.InitializeRecipes(path);
            sideCatalog=WorkflowDatabase.AddRecipe(path,sideCatalog.Revision,"Conditional side",sideData);
            WorkflowDatabase.SetRecipeMatching(path,sideCatalog.Revision,true);
            if (queueFocus)
            {
                await CheckQueuedSideRecipeAsync(path, root, Write, Check, RotationCount, queueMode == "queue-key", deadline.Token);
                Check("No fixture submissions or API calls",site.Submissions.IsEmpty && site.ApiCalls==0);
                Write("ALL PASSED (scheduled and force queue)");
                return;
            }
            var removedTail = false;
            window._engine.BeforeRecipeStepForTests = step =>
            {
                if (step.Label != "Side boundary test") return;
                window._engine.Pause();
                removedTail = window._engine.DeleteStepsDuringRun([step],null).Deleted.Count == 1;
                window._engine.Resume();
            };
            await Exercise("hidden side recipe starts with native and custom decorative radio clicks then reveals fields and returns to parent",true,expectedSubmissions:[],apiCalls:0);
            window._engine.BeforeRecipeStepForTests = null;
            if (queueMode != "recording")
            {
                CheckParentReport("Studio side trip");
                Check("Deleting the last paused side step resumes the parent", removedTail &&
                    studioReport.Count(r => r.Status=="Passed" && r.Action=="assertText")==1 &&
                    studioReport.Count(r => r.Status=="Not run" && r.Label=="Side boundary test")==1);
                Check("Worker reports only the unused parent alternative after returning",
                    workerReport.Count(r => r.Status=="Not chosen" && r.Action=="assertText")==1 &&
                    workerReport.Count(r => r.Status=="Passed" && r.Action=="assertText")==1 &&
                    !workerReport.GroupBy(r => (r.RecipeRevision,r.StepId)).Any(g => g.Any(r=>r.Status=="Not chosen") && g.Count()>1));
                Check("Restored rotation reports the unselected member", studioReport.Count(r=>r.Status=="Not chosen" && r.Action=="assertText")==1);
                Check("Studio and Background each consume one parent rotation across the side trip", RotationCount() == 2);
            }
            site.NeverReveal=true;
            await Exercise("hidden side recipe stays hidden and stops before finish",false,expectedSubmissions:[],apiCalls:0);
            site.NeverReveal=false;site.KeepSideNestHidden=true;
            await Exercise("hidden side recipe nest is rechecked and stops if no option becomes available",false,expectedSubmissions:[],apiCalls:0);
            site.KeepSideNestHidden=false;site.ConditionalSidePage=false;path=previousPath;
            if(Environment.GetEnvironmentVariable("AW_RECIPE_CHECK_FOCUS")=="hidden"){Write("ALL PASSED (hidden-section focus)");return;}
            catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, false);
            await Exercise("master off uses default only", false);
            catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, true);
            var seasonal = catalog.Recipes.Single(r => r.Name == "Seasonal");
            catalog = WorkflowDatabase.ConfigureRecipe(path, catalog.Revision, seasonal.Id, seasonal.Name, false);
            await Exercise("disabled alternative is excluded", false);
            catalog = WorkflowDatabase.ConfigureRecipe(path, catalog.Revision, seasonal.Id, seasonal.Name, true);
            catalog = WorkflowDatabase.SaveRecipe(path, catalog.Revision, seasonal.Id, seasonal.CurrentRevision, RecipeRecording.Capture(Make("missing", "unavailable")));
            await Exercise("history off excludes old compatible version", false);
            await Exercise("history on recovers old compatible version", true, true);
            seasonal = catalog.Recipes.Single(r => r.Id == seasonal.Id);
            catalog = WorkflowDatabase.SaveRecipe(path, catalog.Revision, seasonal.Id, seasonal.CurrentRevision, RecipeRecording.Capture(Make("seasonal", "unavailable")));
            var conflict = Make("seasonal", "unavailable"); conflict.Steps[3].Value = "different-value";
            catalog = WorkflowDatabase.AddRecipe(path, catalog.Revision, "Conflicting continuation", RecipeRecording.Capture(conflict));
            await Exercise("ambiguous continuations stop without submitting", false);
            catalog = WorkflowDatabase.ConfigureRecipe(path, catalog.Revision, catalog.Recipes.Single(r => r.Name == "Conflicting continuation").Id, "Conflicting continuation", false);
            seasonal = catalog.Recipes.Single(r => r.Id == seasonal.Id);
            catalog = WorkflowDatabase.SaveRecipe(path, catalog.Revision, seasonal.Id, seasonal.CurrentRevision, RecipeRecording.Capture(Make("seasonal", "final")));
            catalog = WorkflowDatabase.ConfigureRecipe(path, catalog.Revision, seasonal.Id, seasonal.Name, true, true);
            catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, false);
            await Exercise("selected default runs even with matching off", true);
            var partial = Make("seasonal", "final"); partial.Steps[3].ApiEndpoint = site.Url + "api"; partial.Steps[3].Value = "";
            var partialAlternative = RecipeRecording.Capture(partial);
            partial.Steps[4].Selector = "#missing-button";
            partial.Steps[4].Hints!.Name = "Missing continuation"; partial.Steps[4].Hints!.Text = "Missing continuation";
            path = Path.Combine(root, "Partial API.awflow"); store.SaveAs(partial, path);
            catalog = WorkflowDatabase.InitializeRecipes(path);
            catalog = WorkflowDatabase.AddRecipe(path, catalog.Revision, "Compatible partial page", partialAlternative);
            catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, true);
            await Exercise("partial page retains verified API field", true, expectedSubmissions: ["1=first-value", "2=fixture-value", "3=final-value"], apiCalls: 1);
            await Exercise("partial page rejects changed API value at action boundary", false, apiCalls:1,
                boundaryMutation:"document.querySelector('#seasonal').value='changed-after-recovery'");
            await Exercise("partial page rejects replaced input at action boundary", false, apiCalls:1,
                boundaryMutation:"{const e=document.querySelector('#seasonal');e.replaceWith(e.cloneNode(true));}");
            await Exercise("partial page rejects session-expired DOM at action boundary", false, apiCalls:1,
                boundaryMutation:"document.body.innerHTML='<form><label>Sign in again<input id=seasonal></label><button id=next2>Sign in</button></form>'");
            site.ExpandedMiddle=true;
            var expanded=Make("seasonal","final");
            expanded.Steps[2].Fingerprint=new(){Submit=true};
            var middle=expanded.Steps[3];var nextMiddle=expanded.Steps[4];
            middle.Page=new(){Id=Guid.NewGuid().ToString("N"),Doc="differentrecordingsession"};middle.Url=site.Url+"?session=other";
            nextMiddle.Page=null;nextMiddle.Fingerprint=new(){Submit=true};
            WorkflowStep Detail(string id,string caption)=>new(){Kind="fill",Label="Fill "+caption,Selector="#"+id,Url=site.Url,Value=id+"-value",DelayMs=0,TimeoutMs=1200,Hints=new(){Tag="input",Role="textbox",Label=caption,Name=caption}};
            expanded.Steps.Insert(3,Detail("top","Top detail"));
            expanded.Steps.Insert(5,Detail("bottom","Bottom detail"));
            path=Path.Combine(root,"Complete legacy page.awflow");store.SaveAs(Make("standard","final"),path);
            catalog=WorkflowDatabase.InitializeRecipes(path);
            catalog=WorkflowDatabase.AddRecipe(path,catalog.Revision,"Mixed legacy complete page",RecipeRecording.Capture(expanded));
            catalog=WorkflowDatabase.SetRecipeMatching(path,catalog.Revision,true);
            await Exercise("mixed legacy page starts at top and fills every required field before Next",true,expectedSubmissions:["1=first-value","2=seasonal-value|top-value|bottom-value","3=final-value"]);
            site.UnrelatedRequiredForm=true;
            await Exercise("whole-page inventory distinguishes the recorded form from a required footer form",true,expectedSubmissions:["1=first-value","2=seasonal-value|top-value|bottom-value","3=final-value"]);
            site.UnrelatedRequiredForm=false;
            site.AriaRequiredMiddle=true;
            var ariaAction=new WorkflowStep{Kind="click",Label="Choose Express",Selector="#express",Url=site.Url,DelayMs=0,TimeoutMs=1200,Hints=new(){Tag="div",Role="radio",Name="Express",Text="Express"}};
            expanded.Steps.Insert(5,ariaAction);
            path=Path.Combine(root,"Complete custom controls.awflow");store.SaveAs(Make("standard","final"),path);
            catalog=WorkflowDatabase.InitializeRecipes(path);
            catalog=WorkflowDatabase.AddRecipe(path,catalog.Revision,"Whole page with custom required question",RecipeRecording.Capture(expanded));
            catalog=WorkflowDatabase.SetRecipeMatching(path,catalog.Revision,true);
            await Exercise("whole-page inventory executes recorded custom radio before Next",true,expectedSubmissions:["1=first-value","2=seasonal-value|top-value|bottom-value","3=final-value"]);
            expanded.Steps.Remove(ariaAction);
            path=Path.Combine(root,"Missing custom control.awflow");store.SaveAs(Make("standard","final"),path);
            catalog=WorkflowDatabase.InitializeRecipes(path);
            catalog=WorkflowDatabase.AddRecipe(path,catalog.Revision,"Page missing required custom question",RecipeRecording.Capture(expanded));
            catalog=WorkflowDatabase.SetRecipeMatching(path,catalog.Revision,true);
            await Exercise("whole-page inventory refuses a missing required custom-radio action",false,expectedSubmissions:["1=first-value"]);
            site.AriaRequiredMiddle=false;
            expanded.Steps.RemoveAt(3);
            path=Path.Combine(root,"Incomplete legacy page.awflow");store.SaveAs(Make("standard","final"),path);
            catalog=WorkflowDatabase.InitializeRecipes(path);
            catalog=WorkflowDatabase.AddRecipe(path,catalog.Revision,"Incomplete page tail",RecipeRecording.Capture(expanded));
            catalog=WorkflowDatabase.SetRecipeMatching(path,catalog.Revision,true);
            await Exercise("partial page with unrepresented required field refuses Next",false,expectedSubmissions:["1=first-value"]);
            site.ExpandedMiddle=false;
            var conflicting = Make("seasonal", "final");
            var conflictingAlternative = RecipeRecording.Capture(conflicting);
            conflictingAlternative.Steps[3].Value = "different-required-value";
            conflicting.Steps[4].Selector = "#missing-button";
            conflicting.Steps[4].Hints!.Name = "Missing continuation"; conflicting.Steps[4].Hints!.Text = "Missing continuation";
            path = Path.Combine(root, "Conflicting fixed value.awflow"); store.SaveAs(conflicting, path);
            catalog = WorkflowDatabase.InitializeRecipes(path);
            catalog = WorkflowDatabase.AddRecipe(path, catalog.Revision, "Different required value", conflictingAlternative);
            catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, true);
            await Exercise("partial page rejects conflicting fixed value", false);
            var nested = Make("seasonal", "final");
            nested.Steps[4].Selector = "#absent"; nested.Steps[4].Hints!.Name = "Missing continuation"; nested.Steps[4].Hints!.Text = "Missing continuation";
            path = Path.Combine(root, "Nested.awflow"); store.SaveAs(nested, path);
            catalog = WorkflowDatabase.InitializeRecipes(path);
            var nestedAlternative = Make("seasonal", "final"); var nest = new StepNest { ChooseAvailable = true, Name = "Available continuation" };
            nestedAlternative.Nests.Add(nest); nestedAlternative.Steps[4].NestId = nest.Id; nestedAlternative.Steps[4].TimeoutMs = 4000;
            nestedAlternative.Steps[4].Hints!.Question = "seasonal page";
            var absent = Make("absent", "final").Steps[4]; absent.NestId = nest.Id; absent.Page = nestedAlternative.Steps[4].Page;
            absent.TimeoutMs = 4000; absent.Hints!.Question = "seasonal page";
            nestedAlternative.Steps.Insert(4, absent);
            catalog = WorkflowDatabase.AddRecipe(path, catalog.Revision, "Available nested page", RecipeRecording.Capture(nestedAlternative));
            catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, true);
            await Exercise("recipe entry selects available nested target", true);
            // Record through the actual Studio recorder, save to SQLite, reopen and replay.
            window.SetWorkflow(new Workflow { StartUrl = site.Url });
            await window._engine.NavigateAsync(site.Url, deadline.Token);
            await window._engine.StartRecordingAsync();
            var core = window.Browser.CoreWebView2;
            async Task Cdp(string method, object args) => await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args));
            for (var stage = 1; stage <= 3; stage++)
            {
                var name = stage == 1 ? "first" : stage == 2 ? "seasonal" : "final";
                await window._engine.ExecuteScriptAsync("document.querySelector('#" + name + "').focus()");
                await Cdp("Input.insertText", new { text = name + "-value" });
                await Task.Delay(400, deadline.Token);
                using var point = JsonDocument.Parse(await window._engine.ExecuteScriptAsync("(()=>{const r=document.querySelector('#next" + stage + "').getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()"));
                var x = point.RootElement.GetProperty("x").GetDouble(); var y = point.RootElement.GetProperty("y").GetDouble();
                await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 });
                await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 });
                await Task.Delay(650, deadline.Token);
            }
            await window._engine.StopRecordingAsync();
            window.UpdateControls();
            var recorded = WorkflowStore.Snapshot(window._workflow);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(report)!, "recorded-recipe-fixture.json"), JsonSerializer.Serialize(recorded, new JsonSerializerOptions { WriteIndented = true }));
            Check("actual recorder captures three fills and three clicks", recorded.Steps.Count(s => s.Kind == "fill") == 3 && recorded.Steps.Count(s => s.Kind == "click") == 3);
            foreach (var step in recorded.Steps) { step.DelayMs = 0; step.TimeoutMs = 3000; }
            path = Path.Combine(root, "Recorded.awflow"); store.SaveAs(recorded, path); WorkflowDatabase.InitializeRecipes(path);
            Check("recording survives SQLite reopen in exact order", WorkflowStore.ReadFile(path).Steps.Select(s => s.Id).SequenceEqual(recorded.Steps.Select(s => s.Id)));
            await Exercise("recorded SQLite workflow replays", true);
            Check("recorder distinguishes the three same-URL pages", StepPageGrouping.Detect(recorded.Steps).PageOf.Distinct().Count() >= 3);
            catalog = WorkflowDatabase.RecipeCatalogFor(path)!;
            var changedRecording = RecipeRecording.Capture(recorded);
            var changedField = changedRecording.Steps.First(s => s.Kind == "fill" && s.Selector == "#seasonal");
            changedField.Selector = "#missing-recorded-field"; changedField.Candidates.Clear();
            changedField.Hints = new() { Tag = "input", Role = "textbox", Type = "text", Name = "Missing recorded field", Label = "Missing recorded field" };
            var originalInfo = catalog.Recipes.Single(r => r.Id == catalog.OriginalRecipe);
            catalog = WorkflowDatabase.SaveRecipe(path, catalog.Revision, originalInfo.Id, originalInfo.CurrentRevision, changedRecording);
            catalog = WorkflowDatabase.AddRecipe(path, catalog.Revision, "Recorded compatible variant", RecipeRecording.Capture(recorded));
            catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, true);
            await Exercise("recorded SQLite adaptive continuation", true);
            path = Path.Combine(root, "Recorded side.awflow");
            var needsSide = Make("standard", "final"); store.SaveAs(needsSide, path);
            catalog = WorkflowDatabase.InitializeRecipes(path); catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, true);
            var originalIds = needsSide.Steps.Select(s => s.Id).ToArray();
            window.SetWorkflow(WorkflowDatabase.OpenRecipeEditor(path, catalog.DefaultRecipe));
            Task? sideRecording = null;
            async Task RecordMissingPiece()
            {
                try
                {
                    await window._engine.AcknowledgeSideRecipeAsync();
                    while (window._engine.RepairPhase != RepairPhase.Recording) await Task.Delay(30, deadline.Token);
                    await window._engine.ExecuteScriptAsync("document.querySelector('#seasonal').focus()");
                    await Cdp("Input.insertText", new { text = "seasonal-value" });
                    await Task.Delay(400, deadline.Token);
                    using var point = JsonDocument.Parse(await window._engine.ExecuteScriptAsync("(()=>{const r=document.querySelector('#next2').getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()"));
                    var x = point.RootElement.GetProperty("x").GetDouble(); var y = point.RootElement.GetProperty("y").GetDouble();
                    await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 });
                    await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 });
                    await Task.Delay(800, deadline.Token); window._engine.ResumeRepairNow();
                }
                catch { deadline.Cancel(); throw; }
            }
            void RecordSideWhenRequested(RepairStatus status)
            { if (status.Phase == RepairPhase.AwaitingAcknowledgement && sideRecording == null) sideRecording = RecordMissingPiece(); }
            while (site.Submissions.TryDequeue(out _)) { }
            window._engine.RepairChanged += RecordSideWhenRequested;
            try { await window._engine.ReplayAsync(window._workflow, new() { UseWindowsCursor = false, PauseForRepair = true }, deadline.Token); if (sideRecording != null) await sideRecording; }
            finally { window._engine.RepairChanged -= RecordSideWhenRequested; }
            Check("recording a side recipe resumes original without duplicate submissions", site.Submissions.ToArray().SequenceEqual(new[] { "1=first-value", "2=seasonal-value", "3=final-value" }));
            Check("side recording preserves original steps and enabled state", WorkflowStore.ReadFile(path).Steps.Select(s => s.Id).SequenceEqual(originalIds) && WorkflowStore.ReadFile(path).Steps.All(s => s.Enabled));
            var recordedSide = WorkflowDatabase.RecipeCatalogFor(path)!.Recipes.Single(r => r.SideRecipe);
            Check("side recipe stays inside the same SQLite workflow", WorkflowDatabase.ReadRecipe(path, recordedSide.Id, recordedSide.CurrentRevision).Steps.Count >= 2);
            await Exercise("recorded side recipe automatically returns to original", true);
            Write("ALL PASSED");
        }
        finally { window.Close(); }
    }

    private static async Task CheckNestedPlaybackAsync(MainWindow window, RecipeFixtureSite site, string root,
        WorkflowStore store, bool worker, Action<string> write, Action<string,bool> check, CancellationToken ct)
    {
        site.NestedPage = true;
        var path = Path.Combine(root,"Nested return.awflow");
        var pages = Enumerable.Range(0,4).Select(_=>Guid.NewGuid().ToString("N")).ToArray();
        WorkflowStep Press(int index, string id, string caption) => new()
        {
            Kind="click", Label=caption, Selector="#"+id, Url=site.Url, DelayMs=0, TimeoutMs=1800,
            Page=new(){Id=pages[index]}, Hints=new(){Tag="button",Role="button",Name=caption,Text=caption}
        };
        var parent = new Workflow { Name="Nested return", StartUrl=site.Url, Steps = new()
        {
            new(){Kind="navigate",Url=site.Url,DelayMs=0},
            Press(3,"home","Return home"),
            new(){Kind="assertText",Selector="#result",Value="Complete once",Url=site.Url,DelayMs=0,TimeoutMs=1800}
        }};
        store.SaveAs(parent,path);
        await window._engine.NavigateAsync(site.Url);
        await window._engine.ExecuteScriptAsync("show(0)");
        async Task<string> Entry() => RecipeRecoveryCoordinator.Signature(
            await RecipeBrowserProbe.ReadPageWebViewAsync(window.Browser.CoreWebView2,true,ct));
        var outer = new RecipeRecording { SideRecipe=true, EntrySignature=await Entry(), StartUrl=site.Url, Steps = new()
        {
            Press(0,"outer","Open folder"),
            Press(1,"unavailable","Use saved permission"),
            Press(2,"mark","Mark document"), Press(2,"close","Close folder")
        }};
        await window._engine.ExecuteScriptAsync("show(1)");
        var inner = new RecipeRecording { SideRecipe=true, EntrySignature=await Entry(), StartUrl=site.Url,
            Steps=new(){Press(1,"inner","Unlock drawer")} };
        var catalog = WorkflowDatabase.InitializeRecipes(path);
        catalog = WorkflowDatabase.AddRecipe(path,catalog.Revision,"Outer",outer);
        catalog = WorkflowDatabase.AddRecipe(path,catalog.Revision,"Inner",inner);
        WorkflowDatabase.SetRecipeMatching(path,catalog.Revision,true);
        if (worker)
        {
            await CheckQueuedSideRecipeAsync(path,root,write,check,()=>0,true,ct,nested:true);
            return;
        }
        using var proxy = new BrowserProxyGateway(); proxy.Start(); proxy.UseDirect();
        var runner = new PlaywrightWorkflowRunner(); runner.Log += write;
        var errors = new List<string>();
        foreach (var studio in new[] {true,false})
        {
            var engine = studio ? "Studio" : "Background";
            var options = new ReplayOptions { UseWindowsCursor=false, RepeatCount=2 };
            try
            {
                var workflow = WorkflowStore.ReadFile(path);
                if (studio) await window._engine.ReplayAsync(workflow,options,ct);
                else await runner.RunAsync(workflow,options,new()
                {
                    ProfileDirectory=Path.Combine(root,"nested-profile"), ArtifactsDirectory=Path.Combine(root,"nested-artifacts"),
                    ProxyServer=proxy.ProxyUri, Headless=true
                },ct);
                write("PASS " + engine + " completes the five actions exactly once in each of two repetitions");
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                errors.Add(engine); write("FAIL " + engine + " " + error.Message);
            }
        }
        check("Both engines return through the outer side recipe to the parent",errors.Count==0);
        check("Every recipe has one success per repetition",WorkflowDatabase.RecipeCatalogFor(path)!.Recipes.All(r=>r.Successes==4));
    }

    // Use the encrypted queue and a separate worker process. No scheduler API, real
    // credentials or outside pages participate in this test.
    private static async Task CheckQueuedSideRecipeAsync(string path, string root, Action<string> write,
        Action<string, bool> check, Func<long> rotations, bool encrypted, CancellationToken cancellation, bool nested = false)
    {
        if (!TestIsolation.Active || !JobReporting.Suppressed || !WhatsAppAlerts.Suppressed)
            throw new InvalidOperationException("An isolated worker is required.");
        var queue = new BackgroundJobStore(Path.Combine(root, "worker"));
        var client = new BackgroundWorkerClient(queue.RootDirectory);
        var workflow = WorkflowStore.ReadFile(path);
        workflow.Headless = true;
        workflow.ExecutionMode = "background";
        var schedule = new WorkflowSchedule { WorkflowId = workflow.Id, WorkflowName = workflow.Name,
            Enabled = true, RunsPerDay = 1, StartTime = "00:00", EndTime = "23:59", Retries = 0 };
        if (encrypted)
        {
            var password = Guid.NewGuid().ToString("N");
            WorkflowDatabase.Encrypt(path, password, false);
            workflow = WorkflowDatabase.Unlock(path, password, true, schedule.Id);
            workflow.Headless = true;
            workflow.ExecutionMode = "background";
            WorkflowKeys.ClearSessionForTests();
            check("Only the schedule holds a saved key", !WorkflowKeys.HasLocal(path)
                && WorkflowKeys.HasSchedule(path,schedule.Id) && !WorkflowKeys.HasSchedule(path,Guid.NewGuid().ToString("N")));
        }
        var now = DateTimeOffset.Now;
        new RandomDailyScheduler().EnsurePlan(schedule, now);
        schedule.Slots.Single().DueAt = now.AddSeconds(2);
        client.SaveSchedule(workflow, schedule, "", null, autoRotateIdentity: false, allowDirectConnection: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            client.StartWorker();
            foreach (var forced in new[] { false, true })
            {
                var mode = forced ? "Force" : "Scheduled";
                if (forced) queue.EnqueueForce(schedule.Id, "fr_1234567890abcdef", DateTimeOffset.UtcNow);
                BackgroundJob? job;
                while ((job = queue.GetJobs().SingleOrDefault(j => j.IsForceRun == forced)) == null
                    || job.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Pending)
                    await Task.Delay(250, timeout.Token);
                write(mode + " worker result: " + job.Message);
                var log = File.ReadAllText(Path.Combine(job.ArtifactsDirectory, "attempt-01", "run.log"));
                write(log);
                if (nested)
                {
                    var innerVersion=forced?2:1;
                    check(mode + " switches into both side recipes at the latest revision", log.Contains("→ Outer v1") && log.Contains($"→ Inner v{innerVersion}"));
                    check(mode + " resumes the outer recipe on its later page", log.Contains($"Inner v{innerVersion} → Outer v1; matched page steps 3-4"));
                    check(mode + " performs exactly the expected sequence", job.Status == BackgroundJobStatus.Succeeded && job.AttemptCount == 1);
                    using var scheduledKey = WorkflowKeys.Unattended(schedule.Id);
                    var liveCatalog = WorkflowDatabase.RecipeCatalogFor(path)!;
                    var catalog = liveCatalog.Recipes;
                    check(mode + " records all three recipes once per job", catalog.Count == 3 && catalog.All(r=>r.Successes == (forced ? 2 : 1)));
                    if(!forced)
                    {
                        // The same saved schedule must read the updated workflow on
                        // its next job without restarting the worker or resaving it.
                        var inner=catalog.Single(r=>r.Name=="Inner");
                        var edit=WorkflowDatabase.ReadRecipe(path,inner.Id,inner.CurrentRevision);
                        edit.Steps[0].Label="Updated inner action";
                        var saved=WorkflowDatabase.SaveRecipe(path,liveCatalog.Revision,inner.Id,inner.CurrentRevision,edit);
                        check("Saved a second inner revision between scheduled and force runs",saved.Recipes.Single(r=>r.Id==inner.Id).Version==2);
                    }
                    continue;
                }
                check(mode + " enters the saved side recipe", log.Contains("→ Conditional side v1"));
                check(mode + " recovers a changed selector and resolves only one overlay",
                    log.Contains("recorded hints identify one clearly") && log.Split("verified the transparent native choice").Length == 2);
                check(mode + " returns to the parent and verifies exactly one native click", job.Status == BackgroundJobStatus.Succeeded && job.AttemptCount == 1);
                check(mode + " advances the parent rotation only once", rotations() == (forced ? 2 : 1));
                using var keyScope = WorkflowKeys.Unattended(schedule.Id);
                var used = WorkflowDatabase.RecipeCatalogFor(path)!.Recipes;
                check(mode + " commits statistics for both recipes", used.Count == 2 && used.All(r => r.Successes == (forced ? 2 : 1)));

            }
        }
        finally { await client.StopWorkerAndWaitAsync(); }
    }
}
