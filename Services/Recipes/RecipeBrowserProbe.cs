using System.Text.Json;
using AutoWeaver.Models;
using Microsoft.Web.WebView2.Core;

namespace AutoWeaver.Services.Recipes;

// Keep executable code constant and send hints as data arguments. Never cache
// target states or DOM results. Every invocation checks the expected origin.
internal static class RecipeBrowserProbe
{
    // Keep payloads out of script source entirely. Even a small changing invocation
    // can accumulate compiled source/object literals in a long-lived document.
    private const string Missing="AW_RECIPE_CODE_MISSING";
    internal const string ParameterFunction="data => {const probe=window[Symbol.for('autoweaver.recipe.probe.v10')];return typeof probe==='function'?probe(JSON.parse(data),true):'AW_RECIPE_CODE_MISSING';}";
    private static readonly Lazy<string> Installer=new(()=>"unused => {window[Symbol.for('autoweaver.recipe.probe.v10')]=("+RecipeRecoveryCoordinator.ProbeFunction+");return 'installed';}");
    private const string PageMissing="AW_RECIPE_PAGE_CODE_MISSING";
    private const string PageFunction="mode => {const reader=window[Symbol.for('autoweaver.recipe.page.v2')];return reader?reader[mode]():'AW_RECIPE_PAGE_CODE_MISSING';}";
    private static readonly Lazy<string> PageInstaller=new(()=>"unused => {window[Symbol.for('autoweaver.recipe.page.v2')]={full:("+RecipeRecoveryCoordinator.PageScript+"),observe:("+RecipeRecoveryCoordinator.ObservationScript+")};return 'installed';}");
    internal static async Task<RecipePageState> ReadPageParameterizedAsync(Func<string,string,Task<string>> invoke,bool inventory,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();var mode=inventory?"full":"observe";
        var raw=await invoke(PageFunction,mode).WaitAsync(ct);
        if(raw==PageMissing) {
            ct.ThrowIfCancellationRequested();await invoke(PageInstaller.Value,"").WaitAsync(ct);
            ct.ThrowIfCancellationRequested();raw=await invoke(PageFunction,mode).WaitAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
        if(raw==PageMissing)throw new InvalidOperationException("Recipe document changed during page inventory initialization.");
        return JsonSerializer.Deserialize<RecipePageState>(raw)??throw new InvalidOperationException("Recipe page inventory returned no evidence.");
    }
    internal static Task<RecipePageState> ReadPageWebViewAsync(CoreWebView2 core,bool inventory,CancellationToken ct) =>
        ReadPageParameterizedAsync((function,data)=>InvokeWebViewAsync((method,args)=>core.GuardedDevToolsAsync(method,args),function,data,ct),inventory,ct);
    internal static async Task<RecipeTargetState[]> ReadParameterizedAsync(IReadOnlyList<WorkflowStep> steps,
        Func<string,string,Task<string>> invoke,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data=RecipeRecoveryCoordinator.ProbeData(steps,false);
        var raw=await invoke(ParameterFunction,data).WaitAsync(ct);
        if(raw==Missing) {
            ct.ThrowIfCancellationRequested();await invoke(Installer.Value,"").WaitAsync(ct);
            ct.ThrowIfCancellationRequested();raw=await invoke(ParameterFunction,data).WaitAsync(ct);
        }
        if(raw==Missing)throw new InvalidOperationException("Recipe document changed during probe initialization.");
        ct.ThrowIfCancellationRequested();return Decode(raw,steps.Count);
    }
    internal static Task<RecipeTargetState[]> ReadWebViewAsync(CoreWebView2 core,IReadOnlyList<WorkflowStep> steps,CancellationToken ct) =>
        ReadParameterizedAsync(steps,(function,data)=>InvokeWebViewAsync((method,args)=>core.GuardedDevToolsAsync(method,args),function,data,ct),ct);

    internal static async Task<string> InvokeWebViewAsync(Func<string,string,Task<string>> send,string function,string data,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();var group="aw-recipe-"+Guid.NewGuid().ToString("N");
        try {
            var global=await send("Runtime.evaluate",JsonSerializer.Serialize(new{expression="globalThis",objectGroup=group,returnByValue=false})).WaitAsync(ct);
            using var document=JsonDocument.Parse(global);
            if(document.RootElement.TryGetProperty("exceptionDetails",out _)||!document.RootElement.TryGetProperty("result",out var result)||!result.TryGetProperty("objectId",out var id))
                throw new InvalidOperationException("Recipe document context is unavailable.");
            ct.ThrowIfCancellationRequested();
            var response=await send("Runtime.callFunctionOn",JsonSerializer.Serialize(new{objectId=id.GetString(),functionDeclaration="function(data){return ("+function+")(data);}",arguments=new[]{new{value=data}},returnByValue=true,objectGroup=group})).WaitAsync(ct);
            using var value=JsonDocument.Parse(response);
            if(value.RootElement.TryGetProperty("exceptionDetails",out _)||!value.RootElement.TryGetProperty("result",out var returned)||!returned.TryGetProperty("value",out var text)||text.ValueKind!=JsonValueKind.String)
                throw new InvalidOperationException("Recipe probe could not verify the current document.");
            return text.GetString()!;
        } finally {
            // Release even after cancellation, an exception or a navigation. Cleanup
            // has its own short bound and cannot mask the original outcome.
            try{await send("Runtime.releaseObjectGroup",JsonSerializer.Serialize(new{objectGroup=group})).WaitAsync(TimeSpan.FromSeconds(2));}catch{}
        }
    }
    private static RecipeTargetState[] Decode(string raw,int count)
    {
        if(count>=4 && raw=="AW_NONE:"+count.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            var misses=new RecipeTargetState[count];
            Array.Fill(misses,new RecipeTargetState(false,false,null,null,Outcome:"none"));
            return misses;
        }
        var states=JsonSerializer.Deserialize<RecipeTargetState[]>(raw);
        if(states==null||states.Length!=count||states.Any(s=>s==null))throw new InvalidOperationException("Recipe probe returned incomplete evidence.");
        return states;
    }
}
