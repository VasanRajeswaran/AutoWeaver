using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services.Recipes;

internal sealed record RecipePageState(string Token, string Origin, string Route, bool Ready, string Structure = "", string[][]? RequiredTargets = null, RecipeInventory? Inventory = null);
internal sealed record RecipeTargetState(bool Unique, bool Enabled, string? Value, bool? Checked, string? TargetIdentity = null, string? Outcome = null, string RevealRegions = "", string HiddenContainers = "", string ChoiceControlIdentity = "");
internal sealed class RecipeRecoveryMetrics
{
    public int Candidates { get; set; }
    public int Eligible { get; set; }
    public int CacheHits { get; set; }
    public int CacheMisses { get; set; }
    public int UniqueProbes { get; set; }
    public int FreshProbes { get; set; }
    public int BrowserCalls { get; set; }
    public double BrowserMs { get; set; }
    public double IdentityMs { get; set; }
    public double EligibilityMs { get; set; }
    public double WinnerValidationMs { get; set; }
}
internal sealed record RecipeContinuation(RecipeRunVersion Version, int Index, string PageToken, string Description);

/// <summary>One run's shared, read-only recovery coordinator. Browser adapters never choose a
/// recipe themselves. Page identity and already-performed actions are validated separately.</summary>
internal sealed class RecipeRecoveryCoordinator
{
    // Preserve byte-for-byte JSON identity without allocating a second UTF-16
    // representation for every large hints object. Hash collisions still require
    // exact equality; hashes alone can never merge two target descriptions.
    private sealed class ProbeKey(byte[] json) : IEquatable<ProbeKey>
    {
        private readonly byte[] _json=json;
        private readonly int _hash=Hash(json);
        private static int Hash(byte[] data){var hash=new HashCode();hash.AddBytes(data);return hash.ToHashCode();}
        public bool Equals(ProbeKey? other)=>other!=null&&_json.AsSpan().SequenceEqual(other._json);
        public override bool Equals(object? other)=>other is ProbeKey key&&Equals(key);
        public override int GetHashCode()=>_hash;
    }
    private sealed record Page(RecipeRunVersion Version, int Start, int End, WorkflowStep[] Anchors, string Origin)
    {
        // The journal needs the complete key only for pages that got as far as
        // an action. Most pages in a large pinned catalog are never visited.
        private string? _identity;
        public string JournalIdentity => _identity ??= Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(Anchors.Select(Identity).Distinct().Order(StringComparer.Ordinal))));
    }
    private sealed record Done(string Key, string Kind, string? Value, bool? Checked, string Requested, long Progress);
    private readonly RecipeRunManifest _manifest;
    private readonly Dictionary<string, List<Page>> _pages = new(StringComparer.OrdinalIgnoreCase);
    // Only visited revisions need the reverse lookup used by the action journal.
    // Keep this separate from the origin index, which covers the complete catalog.
    private readonly Dictionary<string, Dictionary<string, Page>> _actionPages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Done>> _journal = new(StringComparer.Ordinal);
    private readonly HashSet<(string Revision, int Index, string Token, long Progress)> _attempted = [];
    private readonly HashSet<(string Page,string Action)> _visitedPageActions = [];
    private readonly Stack<(RecipeRunVersion Version, int Index, Page? StagedPage, string? Document, long Progress)> _returns = new();
    internal bool HasReturn => _returns.Count > 0;
    internal static string Signature(RecipePageState page) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(page.Origin + "|" + page.Route + "|" + page.Structure)));
    private (RecipePageState Page, WorkflowStep[] Anchors, RecipeTargetState[] States)? _pendingEvidence;
    internal async Task VerifyContinuationAsync(Func<CancellationToken,Task<RecipePageState>> capture,
        Func<WorkflowStep,CancellationToken,Task<RecipeTargetState>> probe, CancellationToken ct)
    {
        if (_pendingEvidence is not { } expected) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var caller = ct; ct = deadline.Token;
        try
        {
        // Recovery can be followed by pacing, screenshots or user edits. Its evidence must
        // still hold at the action boundary, including values absent from structural tokens.
        static void ValidatePage(RecipePageState actual,RecipePageState expected,string phase) {
            if(!actual.Ready)throw new RecipePreconditionException(phase+": page is not ready");
            if(actual.Origin!=expected.Origin||actual.Route!=expected.Route||actual.Token!=expected.Token)throw new RecipePreconditionException(phase+": document or page structure changed");
            if(RequiredIdentity(actual)!=RequiredIdentity(expected))throw new RecipePreconditionException(phase+": required-field state changed");
            if(!RecipePageInventory.SameActionContext(actual.Inventory,expected.Inventory))throw new RecipePreconditionException(phase+": interactive-control inventory changed");
        }
        var before=await capture(ct);
        ValidatePage(before,expected.Page,"Before target verification");
        for(var i=0;i<expected.Anchors.Length;i++) {
            ct.ThrowIfCancellationRequested();
            var actual=await probe(expected.Anchors[i],ct);var previous=expected.States[i];
            if(actual!=previous) {
                var reason=actual.TargetIdentity!=previous.TargetIdentity?"target identity changed":
                    actual.Value!=previous.Value||actual.Checked!=previous.Checked?"input value or checked state changed":
                    actual.Unique!=previous.Unique||actual.Enabled!=previous.Enabled||actual.Outcome!=previous.Outcome?"target availability changed":"target association changed";
                throw new RecipePreconditionException($"Recorded target {i+1}: {reason}");
            }
        }
        var after=await capture(ct);ct.ThrowIfCancellationRequested();
        ValidatePage(after,expected.Page,"After target verification");
        _pendingEvidence=null;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new TimeoutException("Recipe preconditions could not be revalidated before the action deadline. No action was dispatched."); }
    }
    private static string RequiredIdentity(RecipePageState page)=>string.Join("|",(page.RequiredTargets??[]).Select(g=>string.Join(",",g.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal));
    private Page? _stagedPage;
    private string? _stagedDocument;
    private static string DocumentToken(RecipePageState page)=>page.Token.Split(':',2)[0];
    internal async Task VerifyStagedActionAsync(WorkflowStep step,Func<CancellationToken,Task<RecipePageState>> capture,
        Func<WorkflowStep,CancellationToken,Task<RecipeTargetState>> probe,CancellationToken ct)
    {
        if(_stagedPage is not { } staged)return;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token=deadline.Token;
        var before=await capture(token);
        if(!before.Ready||before.Origin!=staged.Origin||DocumentToken(before)!=_stagedDocument)throw new RecipePreconditionException();
        if(!staged.Version.Recording.Steps.Skip(staged.Start).Take(staged.End-staged.Start).Any(s=>s.Id==step.Id))throw new RecipePreconditionException();
        if(step.Kind is "fill" or "type" or "select" or "check" or "uncheck" or "wait" or "scroll" or "move" or "assertText")return;
        if(step.Kind!="click")throw new RecipePreconditionException();
        var target=await probe(step,token);
        if(target.Unique&&target.Enabled&&target.RevealRegions.Length>0)return;
        var inventory=before.Inventory?.Items.ToDictionary(x=>x.TargetIdentity,StringComparer.Ordinal);
        if(target.Unique && target.Enabled && target.TargetIdentity!=null &&
            (target.Checked!=null || target.ChoiceControlIdentity.Length>0 || inventory?.GetValueOrDefault(target.TargetIdentity)?.Role is "radio" or "checkbox" or "switch" or "option"))return;
        var scoped=inventory!=null;var forms=new HashSet<string>(StringComparer.Ordinal);
        foreach(var anchor in staged.Anchors) {
            var actual=anchor.Id==step.Id?target:await probe(anchor,token);
            if(!actual.Unique||actual.TargetIdentity==null||inventory==null||!inventory.TryGetValue(actual.TargetIdentity,out var control)||control.FormIdentity.Length==0)scoped=false;
            else forms.Add(control.FormIdentity);
        }
        var after=await capture(token);token.ThrowIfCancellationRequested();
        if(!after.Ready||before.Token!=after.Token||!RecipePageInventory.Same(before.Inventory,after.Inventory)||RequiredIdentity(before)!=RequiredIdentity(after))throw new RecipePreconditionException();
        bool InScope(string[] group)=>!scoped||group.Any(id=>inventory==null||!inventory.TryGetValue(id,out var item)||item.FormIdentity.Length==0||forms.Contains(item.FormIdentity));
        if(after.RequiredTargets?.Any(group=>group.Length==0||InScope(group))==true)throw new RecipeStageIncompleteException();
    }
    private long _progress;
    private string? _beforeToken;
    // One coordinator per repetition. A side trip may suspend a recipe more
    // than once. Duplicated recipes can share nest IDs but never a revision.
    private readonly Dictionary<string, NestPlan> _plans = new(StringComparer.Ordinal);
    internal sealed class NestPlan
    {
        internal Dictionary<string,string> Choices { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal AvailableNestSelection Available { get; } = new();
    }
    internal NestPlan CurrentPlan
    {
        get
        {
            if (!_plans.TryGetValue(Current.RevisionId, out var plan))
                _plans.Add(Current.RevisionId, plan = new());
            return plan;
        }
    }
    internal RecipeRunVersion Current { get; private set; }
    internal bool Enabled => _manifest.MatchingEnabled;
    internal HashSet<string> UsedRecipes { get; } = [];
    internal List<string> Transitions { get; } = [];
    internal RecipeRecoveryCoordinator(RecipeRunManifest manifest)
    {
        _manifest = manifest;
        Current = manifest.Versions.Single(v => v.Latest && v.RecipeId == manifest.DefaultRecipeId);
        UsedRecipes.Add(Current.RecipeId);
        var origins = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var version in manifest.Versions) IndexVersion(version, origins);
    }
    internal void AddSideVersion(RecipeRunVersion version)
    {
        if (!version.Recording.SideRecipe || _manifest.Versions.Any(v => v.RevisionId == version.RevisionId)) return;
        version.Recording.Validate(); _manifest.Versions.Add(version); IndexVersion(version);
    }
    private static string Website(string url, Dictionary<string,string> origins)
    {
        if (!origins.TryGetValue(url, out var origin)) origins[url] = origin = Origin(url);
        return origin;
    }
    private void IndexVersion(RecipeRunVersion version, Dictionary<string,string>? origins = null)
    {
        origins ??= new(StringComparer.Ordinal);
        var steps = version.Recording.Steps;
        var starts = RecordingPageStarts(steps, origins);
        for (int start = 0; start < steps.Count;)
        {
            var end = start + 1;
            while (end < steps.Count && !starts[end]) end++;
            string? origin = null;
            var count = 0;
            for (var i = start; i < end; i++)
            {
                var step = steps[i];
                if (!step.Enabled || !IsAnchor(step)) continue;
                var website = Website(step.Url, origins);
                origin ??= website;
                if (website.Length == 0 || origin != website ||
                    step.Context.Page is not ("main" or "") || step.Context.Frames.Count != 0)
                {
                    count = 0;
                    break;
                }
                count++;
            }
            if (count > 0 && origin != null)
            {
                var anchors = new WorkflowStep[count];
                for (int i = start, n = 0; i < end; i++)
                    if (count == end - start || steps[i].Enabled && IsAnchor(steps[i])) anchors[n++] = steps[i];
                if (!_pages.TryGetValue(origin, out var pages)) _pages[origin] = pages = [];
                pages.Add(new Page(version, start, end, anchors, origin));
            }
            start = end;
        }
    }
    private Page? JournalPage(string revision, string stepId)
    {
        if (!_actionPages.TryGetValue(revision, out var index))
        {
            index = new(StringComparer.Ordinal);
            foreach (var pages in _pages.Values)
                foreach (var page in pages)
                    if (page.Version.RevisionId == revision)
                        foreach (var anchor in page.Anchors) index[anchor.Id] = page;
            _actionPages.Add(revision, index);
        }
        return index.GetValueOrDefault(stepId);
    }
    // Display grouping can split a legacy recording at an inserted modern step
    // (for example, a different session query string). A fragment is not a whole
    // page and must never become an adaptive entry point on that evidence alone.
    internal static bool[] RecordingPageStarts(IReadOnlyList<WorkflowStep> steps)
        => RecordingPageStarts(steps, new(StringComparer.Ordinal));

    private static bool[] RecordingPageStarts(IReadOnlyList<WorkflowStep> steps, Dictionary<string,string> origins)
    {
        var starts=new bool[steps.Count];
        if(steps.Count==0)return starts;
        starts[0]=true;
        WorkflowStep? previous=null;
        for(var i=0;i<steps.Count;i++) {
            var step=steps[i];
            if(!step.Enabled)continue; // Disabled actions cannot introduce execution boundaries.
            if(i>0 && previous!=null) {
                var before=previous.Page;var here=step.Page;
                var bothDocuments=!string.IsNullOrEmpty(before?.Doc)&&!string.IsNullOrEmpty(here?.Doc);
                var documentsDiffer=bothDocuments&&before!.Doc!=here!.Doc;
                var pagesDiffer=!string.IsNullOrEmpty(before?.Id)&&!string.IsNullOrEmpty(here?.Id)&&before!.Id!=here!.Id;
                var previousOrigin=Website(previous.Url,origins);var currentOrigin=Website(step.Url,origins);
                var originsDiffer=previousOrigin.Length>0&&currentOrigin.Length>0&&previousOrigin!=currentOrigin;
                var explicitNavigation=step.Kind is "navigate" or "newTab" or "switchTab";
                // A known unchanged document takes precedence over a submit marker:
                // the recording may contain a validation failure or in-page reveal.
                var sharedPage=!string.IsNullOrEmpty(before?.Id)&&before.Id==here?.Id;
                var afterLegacySubmission=previous.Fingerprint?.Submit==true&&!bothDocuments&&!sharedPage;
                starts[i]=documentsDiffer||pagesDiffer||originsDiffer||explicitNavigation||afterLegacySubmission;
            }
            if(step.Kind is not ("wait" or "scroll" or "move"))previous=step;
        }
        return starts;
    }

    internal static bool IsMismatch(Exception error, string? stage = null) =>
        error is TargetUnavailableException or TargetAmbiguousException or AvailableNestUnavailableException
        || error is DestinationUnverifiedException { ActionPerformed: false }
        || stage == "target lookup" && error is TimeoutException;

    internal static bool IsAnchor(WorkflowStep s) => s.Kind is "click" or "fill" or "type" or "select" or "check" or "uncheck"
        && s.Hints != null && !s.Sensitive && HasIdentity(s);
    private static string Normalize(string? text) => string.IsNullOrEmpty(text) ? "" : Regex.Replace(text, @"\s+", " ").Trim().ToLowerInvariant();
    private static bool HasIndependentAnchors(WorkflowStep[] anchors)
    {
        if (anchors.Length < 2) return false;
        // A different normalized label already proves the serialized identities
        // differ. Retain full comparison for equal labels, scoped controls and
        // non-ASCII data (including malformed UTF-16 that JSON may replace).
        var first = Normalize(anchors[0].Hints?.Label);
        var second = Normalize(anchors[1].Hints?.Label);
        if (first != second && Ascii.IsValid(first) && Ascii.IsValid(second)) return true;
        var identity = Identity(anchors[0]);
        for (var i = 1; i < anchors.Length; i++)
            if (Identity(anchors[i]) != identity) return true;
        return false;
    }
    // Equal captions can belong to different forms, questions, or repeated product rows.
    // Keep semantic scope in the journal without relying on generated CSS IDs or coordinates.
    private static string Identity(WorkflowStep s) => JsonSerializer.Serialize(new {
        // Keep boundaries even when a caption contains punctuation such as '|'.
        Question = Normalize(s.Hints?.Question), Label = Normalize(s.Hints?.Label),
        Name = Normalize(s.Hints?.Name), Text = Normalize(s.Hints?.Text), Role = Normalize(s.Hints?.Role),
        Group = new { Role = Normalize(s.Hints?.Group?.Role), Name = Normalize(s.Hints?.Group?.Name) },
        Regions = s.Hints?.Regions.Select(r => new { Role = Normalize(r.Role), Name = Normalize(r.Name) }),
        Item = Normalize(s.Hints?.Item?.Text), Within = Normalize(s.Hints?.Item?.Within?.Text),
        Page = s.Context.Page, Frames = s.Context.Frames
    });
    private static bool HasIdentity(WorkflowStep s)
    {
        static bool Meaningful(string? value)
        {
            if (value != null) foreach (var ch in value) if (ch != '|' && !char.IsWhiteSpace(ch)) return true;
            return false;
        }
        var hints = s.Hints;
        return Meaningful(hints?.Question) || Meaningful(hints?.Label) || Meaningful(hints?.Name)
            || Meaningful(hints?.Text) || !string.IsNullOrWhiteSpace(hints?.Item?.Text);
    }
    internal static string Key(WorkflowStep step) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        step.Kind + "|" + Origin(step.Url) + "|" + Identity(step) + "|" + step.Hints?.Type + "|" + step.ApiEndpoint)));
    private static string Origin(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.GetLeftPart(UriPartial.Authority).ToLowerInvariant() : "";

    internal async Task ObserveBeforeAsync(Func<CancellationToken, Task<RecipePageState>> capture, CancellationToken ct)
    {
        _beforeToken = null;
        try { Before(await capture(ct)); }
        catch (Exception) when (!ct.IsCancellationRequested) { /* Missing evidence prevents switching; it does not break normal playback. */ }
    }
    internal void Before(RecipePageState page) => _beforeToken = page.Ready ? page.Token : null;
    internal void Completed(WorkflowStep step, RecipeTargetState? state)
    {
        _progress++;
        if (_stagedPage?.Anchors.LastOrDefault() is { } last &&
            (last.Id == step.Id || last.NestId.Length > 0 && last.NestId == step.NestId))
        {
            // Only one member of the last nest executes. It need not be the
            // last recorded member, and the next page needs its own checks.
            _stagedPage = null;
            _stagedDocument = null;
        }
        if (_beforeToken == null || !IsAnchor(step)) return;
        if (!_journal.TryGetValue(_beforeToken, out var actions)) _journal[_beforeToken] = actions = [];
        var actionKey=Key(step);
        actions.Add(new(actionKey, step.Kind, state?.Value, state?.Checked, step.Value, _progress));
        var knownPage = JournalPage(Current.RevisionId, step.Id);
        if (knownPage != null) _visitedPageActions.Add((knownPage.JournalIdentity,actionKey));
    }

    private bool _matchChangedDuringValidation;
    internal async Task<RecipeContinuation?> FindAsync(Func<CancellationToken, Task<RecipePageState>> capture,
        Func<WorkflowStep, CancellationToken, Task<RecipeTargetState>> probe, Func<string, string> resolve,
        Action<string> log, CancellationToken ct, int failedIndex = 0, RecipeRunVersion? returnTo = null, int minimumIndex = 0, Workflow? executing = null,
        Func<IReadOnlyList<WorkflowStep>, CancellationToken, Task<RecipeTargetState[]>>? probeBatch = null, RecipeRecoveryMetrics? metrics = null)
    {
        _matchChangedDuringValidation=false;
        if (!Enabled) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        async Task<T> Browser<T>(Func<Task<T>> operation)
        {
            if (metrics == null) return await operation();
            metrics.BrowserCalls++; var started=Stopwatch.GetTimestamp();
            try { return await operation(); }
            finally { metrics.BrowserMs+=Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
        }
        T Identify<T>(Func<T> identity)
        {
            if(metrics==null) return identity();
            var started=Stopwatch.GetTimestamp();
            try { return identity(); } finally { metrics.IdentityMs+=Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
        }

        try
        {
            var page = await Browser(() => capture(token));
            await Task.Delay(200, token);
            var stable = await Browser(() => capture(token));
            if(page.Inventory?.Complete==false||stable.Inventory?.Complete==false)
            {
                if (returnTo != null) throw new RecipePreconditionException("the parent page inventory could not be completed");
                log("Recipe matching: whole-page inventory exceeded its read-only scan limit; no partial inventory was used.");
                return null;
            }
            if (!page.Ready || !stable.Ready || stable.Token != page.Token || RequiredIdentity(stable)!=RequiredIdentity(page) || !RecipePageInventory.Same(stable.Inventory,page.Inventory)) { _matchChangedDuringValidation=true; log("Recipe matching: page is still changing; no switch made."); return null; }
            if (!_pages.TryGetValue(page.Origin, out var candidates)) { log("Recipe matching: no recorded page on this origin."); return null; }
            var inventory=page.Inventory?.Items.ToDictionary(x=>x.TargetIdentity,StringComparer.Ordinal);
            if(page.Inventory is { } census)log($"Recipe page inventory: {census.Items.Count(x=>x.Interactive)} interactive controls, {census.Items.Count(x=>x.Scrollable)} scroll containers; comparing recorded page actions"+(census.UninspectedFrames>0?$"; {census.UninspectedFrames} frame(s) require their own recorded context.":"."));
            // Branch stack prerequisites cannot be inferred just from the visible DOM. Preserve
            // ordinary condition execution; reject adaptive entry into an unresolved branch.
            var accepted = new List<(Page Page, int Entry, int Evidence, int Deferred)>();
            var incompleteRequiredPages=0;
            using var diagnostics=new RecipeRejectionDiagnostics(log);
            void Reject(Page candidate,string code,string detail,int? step=null) => diagnostics.Reject(
                candidate.Version.Name,candidate.Version.Number,candidate.Start+1,candidate.End,code,detail,step);
            log($"Recipe matching: {candidates.Count} indexed page candidate(s) on the current origin from the pinned recipe catalog.");
            var cache = new Dictionary<ProbeKey, RecipeTargetState>();
            // A prefetched anchor belongs to this immutable scan. Keep its verified key
            // until first use instead of serializing the same nested hints twice.
            var prefetched = new Dictionary<WorkflowStep,ProbeKey>(ReferenceEqualityComparer.Instance);
            ProbeKey CacheKey(WorkflowStep step) => Identify(() => new ProbeKey(JsonSerializer.SerializeToUtf8Bytes(new { step.Selector, step.Candidates, step.Hints, step.Context, step.Question, step.Sensitive })));
            // Bounded read-only batches amortize browser IPC and script parsing. All target
            // evidence still passes through the exact matcher; no heuristic prefilter.
            // Read the leading anchors first. A rejected page usually needs no
            // further probes. Enumerate remaining anchors lazily, deduplicating
            // against the current batch and the evidence for this scan only.
            var pagesToRead = candidates.Where(p => returnTo == null || p.Version.RevisionId == returnTo.RevisionId);
            // Include the first page's remaining anchors up front. Shared controls
            // (for example Next) then fit in the first call without a final round trip.
            using var leading = pagesToRead.Take(1).SelectMany(p => p.Anchors)
                .Concat(pagesToRead.Skip(1).Select(p => p.Anchors[0])).GetEnumerator();
            using var trailing = pagesToRead.Skip(1).SelectMany(p => p.Anchors.Skip(1)).GetEnumerator();
            var leadingDone = false;
            async Task<RecipeTargetState> Read(WorkflowStep step)
            {
                var identity = prefetched.Remove(step, out var readyKey) ? readyKey : CacheKey(step);
                if (cache.TryGetValue(identity, out var known)) { if(metrics!=null)metrics.CacheHits++; return known; }
                if(metrics!=null)metrics.CacheMisses++;
                if (probeBatch == null) { if(metrics!=null)metrics.UniqueProbes++; return cache[identity] = await Browser(() => probe(step, token)); }
                // On a small, fully inspected document, combine simple hints to
                // avoid repeatedly materializing the same DOM and protocol buffers.
                // Keep the smaller limit for complex scoring and larger documents.
                static bool Simple(WorkflowStep s) => !s.Sensitive && s.Question==null && s.Selector.Length<=256 &&
                    s.Hints is { Name.Length:0, Classes.Count:0, Regions.Count:0, Item:null, Group:null, Question:null, DropSelector.Length:0 };
                int limit=page.Inventory is {Complete:true,NodesScanned:>0 and <=128} && Simple(step) ? MaxSimpleBatch : 128;
                var batch = new List<WorkflowStep> { step };
                var keys = new HashSet<ProbeKey> { identity };
                var batchKeys = new List<ProbeKey>(128) { identity };
                var pending = leadingDone ? trailing : leading;
                while (batch.Count < limit)
                {
                    if (!pending.MoveNext()) { leadingDone = true; break; }
                    token.ThrowIfCancellationRequested();
                    var next = pending.Current;
                    if(limit>128 && !Simple(next)) {
                        limit=128;
                        // This is lookahead only. The unprobed anchor is still
                        // read on demand if its candidate reaches it.
                        if(batch.Count>=limit)break;
                    }
                    var key = CacheKey(next);
                    if (!cache.ContainsKey(key) && keys.Add(key)) { batch.Add(next); batchKeys.Add(key); prefetched[next]=key; }
                }
                token.ThrowIfCancellationRequested();
                if(metrics!=null)metrics.UniqueProbes+=batch.Count;
                var states = await Browser(() => probeBatch(batch, token));
                token.ThrowIfCancellationRequested();
                if (states.Length != batch.Count || states.Any(s => s == null))
                    throw new InvalidOperationException("Recipe target batch returned incomplete evidence.");
                for (var i = 0; i < batch.Count; i++) cache[batchKeys[i]] = states[i];
                return cache[identity];
            }
            var eligibilityStart=Stopwatch.GetTimestamp(); var browserAtEligibility=metrics?.BrowserMs ?? 0; var identityAtEligibility=metrics?.IdentityMs ?? 0;
            foreach (var historical in new[] { false, true })
            {
                foreach (var candidate in candidates.Where(p => p.Version.Latest != historical && (returnTo == null || p.Version.RevisionId == returnTo.RevisionId)))
                {
                    if(metrics!=null)metrics.Candidates++;
                    token.ThrowIfCancellationRequested();
                    if (_attempted.Contains((candidate.Version.RevisionId, candidate.Start, page.Token, _progress))) {Reject(candidate,"already-attempted","Already attempted on this page without further progress.");continue;}
                    var recording = candidate.Version.Recording;
                    if (recording.Steps.Any(s => s.Kind == "condition") || recording.Groups.Any(g => g.RunsOnlyWhenCalled)) {Reject(candidate,"branch-context","Conditional or called-group context cannot be inferred from this page.");continue;}
                    // Independent semantic anchors, not an arbitrary similarity percentage.
                    // A single generic Next/Submit button cannot establish page identity.
                    var sideEntry = recording.SideRecipe && candidate.Start == 0 && recording.EntrySignature == Signature(page);
                    // A new side trip must always enter at its recorded start. An
                    // inner repair may finish on a later page of its suspended
                    // parent. Only the exact top return frame can resume there,
                    // under full-page rules (two anchors and required coverage).
                    var resumeSide = recording.SideRecipe && candidate.Start > 0 &&
                        returnTo != null && _returns.TryPeek(out var suspended) &&
                        suspended.Version.RevisionId == candidate.Version.RevisionId;
                    if (recording.SideRecipe && !sideEntry && !resumeSide)
                    { Reject(candidate,"side-signature","Side recipe entry signature does not match."); continue; }
                    if (sideEntry && returnTo == null && (Current.RecipeId == candidate.Version.RecipeId ||
                        _returns.Any(frame => frame.Version.RecipeId == candidate.Version.RecipeId)))
                    { Reject(candidate,"side-active","This side recipe is active or suspended. It cannot start recursively."); continue; }
                    if (!sideEntry && !Identify(() => HasIndependentAnchors(candidate.Anchors))) {Reject(candidate,"insufficient-anchors","Fewer than two independent recorded semantic anchors.");continue;}
                    if(metrics!=null)metrics.Eligible++;
                    var matchedIdentities = new HashSet<string>(StringComparer.Ordinal); var rejected = false;
                    var revealRegions=new HashSet<string>(StringComparer.Ordinal);var deferredCount=0;
                    foreach (var anchor in candidate.Anchors)
                    {
                        var state = await Read(anchor);
                        var availableNest = recording.Nests.Any(n => n.Id == anchor.NestId && n.ChooseAvailable);
                        if (!state.Unique) {
                            if (availableNest) continue;
                            // An exact recorded side-entry page may defer uniquely identified
                            // future hidden controls after a ready entry anchor. Ordinary page
                            // replacement still needs explicit disclosure evidence below.
                            // Deferral never makes a hidden target actionable or optional.
                            if(sideEntry && state.Outcome=="hidden" && state.TargetIdentity!=null && matchedIdentities.Count>0) {
                                deferredCount++;continue;
                            }
                            if(state.Outcome=="hidden" && !recording.SideRecipe && candidate.Anchors.All(a=>a.NestId.Length==0) && matchedIdentities.Count>=2
                                && state.HiddenContainers.Split('|',StringSplitOptions.RemoveEmptyEntries).Any(revealRegions.Contains)) {
                                var safePrefix=true;
                                foreach(var preceding in recording.Steps.Skip(candidate.Start).Take(recording.Steps.IndexOf(anchor)-candidate.Start).Where(s=>s.Enabled)) {
                                    if(preceding.Fingerprint?.Submit==true || preceding.Fingerprint?.TargetKind=="submit") {safePrefix=false;break;}
                                    if(preceding.Kind is "navigate" or "wait" or "move" or "scroll" or "fill" or "type" or "select" or "check" or "uncheck")continue;
                                    if(preceding.Kind=="click" && (await Read(preceding)).RevealRegions.Length>0)continue;
                                    safePrefix=false;break;
                                }
                                if(!safePrefix){Reject(candidate,"stage-prefix-unsafe","An action before the hidden field is not a verified input or explicit disclosure control.");rejected=true;break;}
                                deferredCount++;continue;
                            }
                            var code=state.Outcome switch {"ambiguous"=>"target-ambiguous","hidden"=>"target-hidden-unproven","none"=>"target-missing",_=>"target-not-unique"};
                            Reject(candidate,code,state.Outcome=="hidden"?"Hidden target has no proven earlier disclosure control and sufficient page evidence.":"Recorded target could not be uniquely matched.",recording.Steps.IndexOf(anchor)+1);rejected = true; break;
                        }
                        // The existing semantic matcher binds each recorded action to a
                        // unique live control (including question/form context). Use those
                        // same DOM identities for inventory coverage; never invent a second,
                        // weaker selector based only on a caption such as "Yes" or "Next".
                        if(state.TargetIdentity!=null && inventory?.TryGetValue(state.TargetIdentity,out var control)==true
                            && anchor.Kind is "fill" or "type" && !control.Editable) { Reject(candidate,"not-editable","Recorded text input resolved to a non-editable control.",recording.Steps.IndexOf(anchor)+1);rejected=true;break; }
                        matchedIdentities.Add(state.TargetIdentity ?? Identify(()=>Identity(anchor)));
                        if(state.Enabled && anchor.NestId.Length==0 && anchor.Kind is "click" or "check" or "uncheck" or "select")
                            foreach(var region in state.RevealRegions.Split('|',StringSplitOptions.RemoveEmptyEntries))revealRegions.Add(region);
                    }
                    var evidence = matchedIdentities.Count;
                    if(rejected)continue;
                    if(evidence < (sideEntry ? 1 : 2)){Reject(candidate,"insufficient-live-anchors","Recorded anchors did not resolve to enough independent live controls.");continue;}
                    foreach (var nest in candidate.Anchors.Where(a => a.NestId.Length > 0).GroupBy(a => a.NestId))
                    {
                        if (!recording.Nests.Any(n => n.Id == nest.Key && n.ChooseAvailable)) continue;
                        var found = false; var hidden = 0; var disabled = 0; var unresolved = 0; var identifiedHidden = 0;
                        foreach (var member in nest) {
                            var state = await Read(member);
                            if (state.Unique && state.Enabled) { found = true; break; }
                            if (state.Outcome == "hidden") { hidden++; if(state.TargetIdentity!=null)identifiedHidden++; }
                            else if (state.Unique && !state.Enabled) disabled++;
                            else unresolved++;
                        }
                        if (!found) {
                            var members = nest.Select(s => recording.Steps.IndexOf(s) + 1).Order().ToArray();
                            if(sideEntry && identifiedHidden==members.Length && members[0]>candidate.Start+1) {
                                deferredCount+=identifiedHidden;continue;
                            }
                            Reject(candidate,"nest-unavailable",$"Required available-option nest at recipe steps {members[0]}-{members[^1]}: {members.Length} recorded option(s); {hidden} hidden, {disabled} disabled, {unresolved} missing or ambiguous. No option was selected; page and parent continuation remain unchanged.",members[0]);
                            rejected = true; break;
                        }
                    }
                    if (rejected) continue;
                    // A matching page tail is insufficient when the live form has an
                    // unanswered required control outside this recording's actions.
                    // An explicitly recorded side repair has an exact page signature
                    // and returns to its parent; it is not a replacement whole page.
                    if (!sideEntry && page.RequiredTargets is {Length:>0}) {
                        var addressed=new HashSet<string>(StringComparer.Ordinal);
                        foreach(var anchor in candidate.Anchors) {
                            var state=await Read(anchor);
                            if(state.Unique && state.TargetIdentity!=null && (anchor.Kind is "fill" or "type" or "select" or "check" || anchor.Kind=="click" && (state.Checked!=null || inventory?.GetValueOrDefault(state.TargetIdentity)?.Role is "radio" or "checkbox" or "switch" or "option")))
                                addressed.Add(state.TargetIdentity);
                        }
                        // Independent forms (for example a footer newsletter) are not
                        // part of this recorded action sequence. Scope only when every
                        // bound interactive action belongs to an explicit form. Global
                        // actions, unowned controls and missing inventory remain strict.
                        var boundControls=inventory==null?[]:matchedIdentities.Where(inventory.ContainsKey).Select(id=>inventory[id]).Where(x=>x.Interactive).ToArray();
                        var scoped=boundControls.Length>0 && boundControls.All(x=>x.FormIdentity.Length>0);
                        var forms=boundControls.Select(x=>x.FormIdentity).ToHashSet(StringComparer.Ordinal);
                        bool InScope(string[] group)=>!scoped || group.Any(id=>inventory==null || !inventory.TryGetValue(id,out var item) || item.FormIdentity.Length==0 || forms.Contains(item.FormIdentity));
                        var uncovered=page.RequiredTargets.Count(group=>group.Length==0 || InScope(group)&&!group.Any(addressed.Contains));
                        if(uncovered>0) { Reject(candidate,"required-uncovered",$"{uncovered} unanswered required control group(s) are not covered by recorded actions.");incompleteRequiredPages++;continue; }
                    }
                    var prior = _journal.GetValueOrDefault(page.Token) ?? [];
                    if (prior.Count > 0 && (returnTo != null || sideEntry))
                    {
                        var parentKeys = recording.Steps.Select(Key).ToHashSet(StringComparer.Ordinal);
                        prior = prior.Where(p => parentKeys.Contains(p.Key)).ToList();
                    }
                    // Every action already performed on this document must be accounted for,
                    // including clicks whose effects cannot be inferred from input values.
                    var remainingPrior = prior.ToList();
                    var entry = candidate.Start;
                    for (; entry < candidate.End; entry++)
                    {
                        var step = recording.Steps[entry];
                        if (!step.Enabled || step.Kind is "scroll" or "move" or "wait" or "navigate") continue;
                        if (remainingPrior.Count == 0) break;
                        var stepKey = Key(step);
                        var previous = remainingPrior.FirstOrDefault(p => p.Key == stepKey);
                        if (previous == null) break;
                        var actual = await Read(step);
                        if (!actual.Unique || previous.Kind is "fill" or "type" or "select" && (previous.Value == null || actual.Value != previous.Value)
                            || previous.Kind is "check" or "uncheck" && (previous.Checked == null || actual.Checked != previous.Checked)) { rejected = true; break; }
                        // The old value being retained is not enough if this recipe requires a
                        // different fixed value. API-backed values are reconciled from the retained
                        // response; fetching another value here would rotate the endpoint.
                        if (step.Kind is "fill" or "type" or "select" && string.IsNullOrWhiteSpace(step.ApiEndpoint))
                        {
                            var sameLiteralCommand = !WorkflowVariables.Reference.IsMatch(step.Value)
                                && !WorkflowVariables.Reference.IsMatch(previous.Requested) && step.Value == previous.Requested;
                            // Retain browser-normalized values when the exact same literal command
                            // already succeeded. A type/select argument is not its final input value.
                            if (!sameLiteralCommand && !(step.Kind == "fill" && resolve(step.Value) == previous.Value))
                            { rejected = true; break; }
                        }
                        remainingPrior.Remove(previous);
                    }
                    if(rejected){Reject(candidate,"prefix-changed","A completed prefix action no longer matches its verified state or requested value.",entry+1);continue;}
                    if(remainingPrior.Count>0){Reject(candidate,"prefix-unaccounted","Previously completed actions are not accounted for by this page sequence.");continue;}
                    if(entry>=candidate.End){Reject(candidate,"page-complete","No unfinished action remains on this recorded page.");continue;}
                    if(returnTo!=null&&entry<minimumIndex){Reject(candidate,"return-before-parent","Continuation would return before the parent resume point.",entry+1);continue;}
                    var next = recording.Steps[entry];
                    var nextIsAvailableNest = recording.Nests.Any(n => n.Id == next.NestId && n.ChooseAvailable);
                    if(nextIsAvailableNest) {
                        var readyOption=false;
                        foreach(var option in candidate.Anchors.Where(a=>a.NestId==next.NestId)) {
                            var state=await Read(option);if(state.Unique&&state.Enabled){readyOption=true;break;}
                        }
                        if(!readyOption){Reject(candidate,"entry-nest-hidden","The first action has no ready nest option; hidden sections can only be deferred after a ready entry action.",entry+1);continue;}
                    }
                    if (!IsAnchor(next) || !nextIsAvailableNest && (!(await Read(next)).Enabled || next.NestId.Length > 0)) {Reject(candidate,"entry-unavailable","First unfinished action is unsupported, disabled on the page, or requires an unresolved nest choice.",entry+1);continue;}
                    if (_visitedPageActions.Count != 0 && recording.Steps.Skip(entry).Take(candidate.End - entry)
                        .Any(s => s.Enabled && _visitedPageActions.Contains((candidate.JournalIdentity,Key(s)))))
                    {Reject(candidate,"would-repeat","Continuation would revisit an already performed page action.");continue;}
                    // Resolve references without fetching API endpoints or executing data steps.
                    try
                    {
                        var definedLater = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var step in recording.Steps.Skip(entry).Where(s => s.Enabled))
                        {
                            foreach (var value in new[] { step.Value, step.Url, step.Selector, step.ApiEndpoint })
                                foreach (Match reference in WorkflowVariables.Reference.Matches(value))
                                    if (!definedLater.Contains(reference.Groups[1].Value) && resolve(reference.Value).Contains("{{", StringComparison.Ordinal)) rejected = true;
                            foreach (var name in WorkflowLogic.DefinedVariables(step)) definedLater.Add(name);
                            if (step.Kind == "extract") definedLater.Add(WorkflowVariables.ExtractName(step.Value));
                        }
                    }
                    catch (InvalidOperationException) { rejected = true; }
                    if (rejected) {Reject(candidate,"unresolved-variables","A required variable cannot be resolved from current or preceding recorded data steps.");continue;}
                    accepted.Add((candidate, entry, evidence,deferredCount));
                }
                if (accepted.Count > 0) break; // Historical versions never resolve current ambiguity.
            }
            if(metrics!=null)metrics.EligibilityMs=Stopwatch.GetElapsedTime(eligibilityStart).TotalMilliseconds-(metrics.BrowserMs-browserAtEligibility)-(metrics.IdentityMs-identityAtEligibility);
            if (accepted.Count == 0) {
                // A side repair may itself have performed the suspended action.
                // If no later entry was verified, falling back to that same action
                // on this document would repeat it (or fetch another API value).
                if (returnTo != null && _returns.TryPeek(out var frame) &&
                    (uint)frame.Index < (uint)frame.Version.Recording.Steps.Count &&
                    _journal.TryGetValue(page.Token, out var completed))
                {
                    var interrupted = frame.Version.Recording.Steps[frame.Index];
                    if (IsAnchor(interrupted))
                    {
                        var key = Key(interrupted);
                        if (completed.Any(action => action.Progress > frame.Progress && action.Key == key))
                            throw new RecipePreconditionException("the side recipe already performed the interrupted action on this page");
                    }
                }
                log(incompleteRequiredPages>0
                    ? $"Recipe matching: {incompleteRequiredPages} matching page candidate(s) omitted an unanswered required control. No partial-page continuation was started."
                    : "Recipe matching: no page has both compatible semantic targets and a verified continuation.");
                return null;
            }
            var ranked = accepted.OrderByDescending(c => c.Evidence).ThenByDescending(c => c.Page.Version.Number).ThenBy(c => c.Page.Version.RecipeId, StringComparer.Ordinal).ToArray();
            var winner = ranked[0];
            string? winnerIdentity = null;
            if (ranked.Skip(1).Any(c => c.Evidence == winner.Evidence &&
                ContinuationIdentity(c.Page, c.Entry) != (winnerIdentity ??= ContinuationIdentity(winner.Page, winner.Entry))))
            {
                log("Recipe matching: multiple pages fit but their remaining actions differ. Manual intervention is required.");
                // A failed search normally falls back to the suspended action.
                // That would silently choose a path in an ambiguous return.
                if (returnTo != null) throw new RecipePreconditionException("multiple parent pages match with conflicting remaining actions");
                return null;
            }
            var winnerStart=Stopwatch.GetTimestamp();
            var finalPage = await Browser(() => capture(token));
            if (!finalPage.Ready || finalPage.Token != page.Token || RequiredIdentity(finalPage)!=RequiredIdentity(page) || !RecipePageInventory.Same(finalPage.Inventory,page.Inventory)) { _matchChangedDuringValidation=true; log("Recipe matching: page changed during validation; no switch made."); return null; }
            // Structural page tokens intentionally omit input values and DOM object identity.
            // Re-read the winning evidence without the candidate cache before committing.
            foreach (var anchor in winner.Page.Anchors)
            {
                token.ThrowIfCancellationRequested();
                var expected = await Read(anchor);
                if (metrics != null) metrics.FreshProbes++;
                var fresh = await Browser(() => probe(anchor, token));
                if (fresh != expected) { _matchChangedDuringValidation=true; log("Recipe matching: target evidence changed during validation; no switch made."); return null; }
            }
            var committedPage = await Browser(() => capture(token));
            token.ThrowIfCancellationRequested();
            if (!committedPage.Ready || committedPage.Token != page.Token || RequiredIdentity(committedPage)!=RequiredIdentity(page) || !RecipePageInventory.Same(committedPage.Inventory,page.Inventory)) { _matchChangedDuringValidation=true; log("Recipe matching: page changed before committing the continuation; no switch made."); return null; }
            if(metrics!=null)metrics.WinnerValidationMs=Stopwatch.GetElapsedTime(winnerStart).TotalMilliseconds;
            var result = new RecipeContinuation(winner.Page.Version, winner.Entry, page.Token,
                $"Recipe {Current.Name} v{Current.Number} → {winner.Page.Version.Name} v{winner.Page.Version.Number}; matched page steps {winner.Page.Start + 1}-{winner.Page.End}; continuation step {winner.Entry + 1}; {winner.Evidence} semantic targets verified" + (inventory!=null?$"; whole-page inventory {inventory.Count} controls":"") + (winner.Deferred>0?$"; staged verification of {winner.Deferred} hidden action(s), rechecked when reached":"") + (winner.Page.Version.Latest ? "." : "; historical revision."));
            _attempted.Add((winner.Page.Version.RevisionId, winner.Page.Start, page.Token, _progress));
            if (returnTo == null && winner.Page.Version.Recording.SideRecipe)
            {
                if (_returns.Count >= 32) { log("Side recipe return stack reached its limit; no switch made."); return null; }
                var parent = Current;
                if (executing != null)
                {
                    var draft = RecipeRecording.Capture(executing);
                    draft.SideRecipe = Current.Recording.SideRecipe; draft.EntrySignature = Current.Recording.EntrySignature;
                    parent = new RecipeRunVersion { RecipeId = Current.RecipeId, RevisionId = Current.RevisionId, Name = Current.Name, Number = Current.Number, Latest = Current.Latest, Recording = draft };
                    foreach (var indexed in _pages.Values) indexed.RemoveAll(p => p.Version.RevisionId == parent.RevisionId);
                    _actionPages.Remove(parent.RevisionId);
                    IndexVersion(parent);
                }
                _returns.Push((parent, failedIndex, _stagedPage, _stagedDocument, _progress));
            }
            if (returnTo == null && !winner.Page.Version.Recording.SideRecipe && HasReturn) _returns.Clear();
            _pendingEvidence=(committedPage,winner.Page.Anchors,winner.Page.Anchors.Select(a=>cache[CacheKey(a)]).ToArray());
            _stagedPage=winner.Deferred>0?winner.Page:null;_stagedDocument=winner.Deferred>0?DocumentToken(committedPage):null;
            Current = winner.Page.Version; UsedRecipes.Add(Current.RecipeId); Transitions.Add(result.Description); log(result.Description);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (returnTo != null) throw new RecipePreconditionException("parent page verification timed out");
            log("Recipe matching reached its recovery deadline; no switch made.");
            return null;
        }
        catch (RecipePreconditionException) { throw; }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log("Recipe matching could not verify the page (" + ex.GetType().Name + "); no switch made.");
            if (returnTo != null) throw new RecipePreconditionException("parent page inspection failed");
            return null;
        }
    }
    internal async Task<RecipeContinuation?> ReturnAsync(Func<CancellationToken, Task<RecipePageState>> capture,
        Func<WorkflowStep, CancellationToken, Task<RecipeTargetState>> probe, Func<string,string> resolve,
        Action<string> log, CancellationToken ct,
        Func<IReadOnlyList<WorkflowStep>, CancellationToken, Task<RecipeTargetState[]>>? probeBatch = null)
    {
        if (!_returns.TryPeek(out var parent)) return null;
        RecipeContinuation? verified;
        using var settle=CancellationTokenSource.CreateLinkedTokenSource(ct);
        settle.CancelAfter(TimeSpan.FromSeconds(12));
        try {
            do {
                verified=await FindAsync(capture,probe,resolve,log,settle.Token,returnTo:parent.Version,minimumIndex:parent.Index,probeBatch:probeBatch);
                if(verified!=null||!_matchChangedDuringValidation)break;
                log("Side recipe return: the page is settling; rechecking the original recipe without repeating any input actions.");
                await Task.Delay(250,settle.Token);
            } while(true);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) {
            // Keep the return frame. A settling page must not erase parent preference
            // and send playback back to an obsolete interrupted action.
            throw new RecipePreconditionException();
        }
        if (verified == null) ct.ThrowIfCancellationRequested();
        _returns.Pop();
        if (verified != null) return verified;
        // Returning to the suspended step is not an action. Its normal target verification
        // runs again, can try another recipe, and offers repair if none fits.
        _pendingEvidence = null;
        // A nested side trip must not discard the suspended parent's guard
        // for required fields that were hidden when that parent was matched.
        _stagedPage = parent.StagedPage;
        _stagedDocument = parent.Document;
        Current = parent.Version;
        log("Side recipe finished. Returning to the interrupted recipe for target verification.");
        return new(parent.Version, parent.Index, "", "Returned from side recipe; original target must pass normal verification.");
    }
    // Equally supported pages are interchangeable only when the remaining actions
    // agree. A side recipe returns, a full replacement does not. Normalize nest IDs
    // by first occurrence so copies with regenerated IDs still compare equally.
    private static string ContinuationIdentity(Page page, int entry)
    {
        var recording = page.Version.Recording;
        var nests = recording.Nests.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var ordinals = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        int Slot(string id)
        {
            if (id.Length == 0) return 0;
            if (!ordinals.TryGetValue(id, out var slot)) ordinals[id] = slot = ordinals.Count + 1;
            return slot;
        }
        // Matching controls alone cannot authorize a different disclosure policy
        // or a different operation after those controls. Exclude editor-only
        // metadata and generated IDs. Do not retain serialized input values.
        var content=JsonSerializer.SerializeToUtf8Bytes(new {
            recording.SideRecipe,
            Steps = recording.Steps.Skip(entry).Select(s => new {
                Key = Key(s), s.Kind, s.Value, s.ApiEndpoint, s.Enabled, s.Outcome,
                s.TrackApiValueOnJobs, s.Sensitive, s.Optional, s.ContinueOnError,
                s.Api, s.Assign, s.Fetch, s.Change, s.Download, s.Ai, s.Repeat, s.Intent, s.Question,
                Destination = s.Kind is "navigate" or "newTab" or "waitUrl" ? s.Url : null,
                Target = HasIdentity(s) ? null : s.Selector,
                Nest = Slot(s.NestId), Mode = nests.GetValueOrDefault(s.NestId)?.Mode,
                Available = nests.GetValueOrDefault(s.NestId)?.ChooseAvailable, s.VariableNesting
            })
        });
        try { return Convert.ToHexString(SHA256.HashData(content)); }
        finally { CryptographicOperations.ZeroMemory(content); }
    }

    internal static readonly string PageScript = BuildPageScript(true);
    internal static readonly string ObservationScript = BuildPageScript(false);
    private static string BuildPageScript(bool includeInventory) => $$$"""
        () => {
          const inventory={{{(includeInventory ? "("+RecipePageInventory.Script+")()" : "null")}}};
          if(inventory&&!inventory.Complete)return JSON.stringify({Token:'inventory-incomplete',Origin:location.origin.toLowerCase(),Route:location.pathname,Ready:false,Inventory:inventory});
          const visible=e=>!!(e.getClientRects().length)&&getComputedStyle(e).visibility!=='hidden';
          // Required-field visibility is document-relative, not viewport-relative.
          // Collapsed clipping ancestors hide inactive conditional inputs even when
          // the input itself still has a layout box. Scrollable offscreen fields count.
          const requiredVisible=e=>{
            if(!visible(e))return false;
            let box=e.getBoundingClientRect();
            let left=box.left,right=box.right,top=box.top,bottom=box.bottom;
            // Empty required ARIA groups are unresolved, even before their children load.
            // Preserve that evidence unless an ancestor actually clips the group out.
            if(e.matches('[role=radiogroup]')){right=Math.max(right,left+1);bottom=Math.max(bottom,top+1);}
            if(right<=left||bottom<=top)return false;
            for(let p=e.parentElement||e.getRootNode()?.host;p;p=p.parentElement||p.getRootNode()?.host){
              if(p.matches('[inert]'))return false;
              const style=getComputedStyle(p),rect=p.getBoundingClientRect();
              if(style.visibility==='hidden'||style.visibility==='collapse'||style.display==='none')return false;
              if(['hidden','clip'].includes(style.overflowX)){left=Math.max(left,rect.left+p.clientLeft);right=Math.min(right,rect.left+p.clientLeft+p.clientWidth);}
              if(['hidden','clip'].includes(style.overflowY)){top=Math.max(top,rect.top+p.clientTop);bottom=Math.min(bottom,rect.top+p.clientTop+p.clientHeight);}
              if(right<=left||bottom<=top)return false;
            }
            return true;
          };

          const roots=[document]; const nodes=[];
          for(let i=0;i<roots.length;i++) for(const e of roots[i].querySelectorAll('*')) {if(e.shadowRoot)roots.push(e.shadowRoot);if(nodes.length<1024&&e.matches('h1,h2,h3,legend,label,input,textarea,select,button,[role=heading],[role=button]')&&visible(e))nodes.push(e);}
          const text=s=>(s||'').replace(/\s+/g,' ').trim().slice(0,200);
          const structural=nodes.map(e=>e.tagName+'|'+(e.getAttribute('type')||'')+'|'+text(e.getAttribute('aria-label')||e.getAttribute('placeholder')||(/^(INPUT|TEXTAREA|SELECT)$/.test(e.tagName)?'':e.textContent))).sort().join('\n');
          let hash=2166136261; for(let i=0;i<structural.length;i++){hash^=structural.charCodeAt(i);hash=Math.imul(hash,16777619);}
          const key=Symbol.for('autoweaver.recipe.document'); if(!window[key])window[key]=globalThis.crypto?.randomUUID?.()??(Date.now()+'-'+Math.random());
          const identityKey=Symbol.for('autoweaver.recipe.targets'),ids=window[identityKey]??(window[identityKey]={map:new WeakMap(),next:1});
          const id=e=>{let value=ids.map.get(e);if(!value){value=String(ids.next++);ids.map.set(e,value);}return value;};
          const required=[];const seen=new Set();
          if(inventory) {
          const radioScopes=new Map();
          const radioMembers=(e,root)=>{
            const scope=e.form||root;let groups=radioScopes.get(scope);
            if(!groups){groups=new Map();radioScopes.set(scope,groups);for(const field of (e.form?.elements||root.querySelectorAll('input')))if(field.type==='radio'&&field.name){let group=groups.get(field.name);if(!group)groups.set(field.name,group=[]);group.push(field);}}
            return groups.get(e.name)||[e];
          };
          for(const root of roots)for(const e of root.querySelectorAll('input,textarea,select')) {
            if(!e.willValidate || e.validity.valid || e.disabled)continue;
            if(!requiredVisible(e) && !Array.from(e.labels||[]).some(requiredVisible))continue;
            const group=e.type==='radio'&&e.name?radioMembers(e,root):[e];
            const members=group.map(id).sort();const signature=members.join(',');
            if(!seen.has(signature)){seen.add(signature);required.push(members);}
            if(required.length>2048)throw Error('Required control scan exceeded its bound');
          }
          // Native validity and ARIA-required widgets share the same element
          // identities used by the target probes. No validation events are fired.
          const addRequired=members=>{const values=members.map(id).sort(),sig=values.join(',');if(!seen.has(sig)){seen.add(sig);required.push(values);}};
          for(const root of roots)for(const e of root.querySelectorAll('[aria-required=true],[aria-invalid=true]')) {
            if(!requiredVisible(e)||e.matches(':disabled')||e.closest('[inert],[aria-disabled=true]'))continue;
            const role=e.getAttribute('role')||(e.matches('input[type=radio]')?'radio':e.matches('input[type=checkbox]')?'checkbox':''),invalid=e.getAttribute('aria-invalid')==='true';
            if(role==='radiogroup') {
              const members=Array.from(e.querySelectorAll('[role=radio],input[type=radio]')).filter(x=>x.closest('[role=radiogroup]')===e&&!x.matches(':disabled,[aria-disabled=true]'));
              if(invalid||!members.some(x=>x.checked===true||x.getAttribute('aria-checked')==='true'))addRequired(members);
            } else if(role==='radio'&&e.matches('input[type=radio]')) {
              const members=e.name?radioMembers(e,root):[e];
              if(invalid||!members.some(x=>x.checked))addRequired(members);
            } else if(['checkbox','switch'].includes(role)) {
              if(invalid||!(e.checked===true||e.getAttribute('aria-checked')==='true'))addRequired([e]);
            } else if(e.matches('input,textarea,select,[contenteditable]:not([contenteditable=false]),[role=textbox],[role=searchbox]')) {
              const empty=!String('value' in e?e.value:e.textContent||'').trim();
              if(invalid||empty)addRequired([e]);
            } else if(invalid&&role==='combobox')addRequired([e]);
            if(required.length>2048)throw Error('Required control scan exceeded its bound');
          }
          }
          return JSON.stringify({Token:window[key]+':'+location.pathname+':'+(hash>>>0).toString(16),Origin:location.origin.toLowerCase(),Route:location.pathname,Ready:document.readyState!=='loading'&&(!inventory||inventory.Complete),Structure:structural,RequiredTargets:required,Inventory:inventory});
        }
        """;

    internal static string ProbeScript(WorkflowStep step) => ProbeBatchScript([step], single: true);
    internal static string ProbeBatchScript(IReadOnlyList<WorkflowStep> steps, bool single = false)
        => "(" + ProbeFunction + ")(" + ProbeData(steps,single) + ")";

    private const int MaxSimpleBatch = 512;
    internal static string ProbeData(IReadOnlyList<WorkflowStep> steps, bool single)
    {
        if (steps.Count > MaxSimpleBatch) throw new ArgumentOutOfRangeException(nameof(steps));
        // Send the default fields once per batch. Do not abbreviate question
        // templates or sensitive hints, which require the full matcher policy.
        var origins = steps.Select(s => Origin(s.Url)).Distinct().ToArray();
        var selectors = steps.Select(s => s.Selector).ToArray();
        if (steps.Count >= 4 && steps.All(s => s.Hints != null && s.Question == null && !s.Sensitive))
        {
            foreach (var step in steps) QuestionMatching.Validate(step);
            // Large sets of alternatives frequently have the same hint shape.
            // Send repeated property names and invariant values only once. Keep
            // the ordinary sparse representation for heterogeneous shapes.
            if(steps.Count>=64)
            {
                var rows=JsonSerializer.SerializeToElement(steps.Select(s=>s.Hints),SparseHints);
                if(TryColumns(rows,out var columns))
                {
                    var shared=selectors.All(s=>s==selectors[0]);
                    return JsonSerializer.Serialize(new { origins,single,defaults=ProbeDefaults,
                        selectors=shared?null:selectors,selector=shared?selectors[0]:null,count=steps.Count,columns });
                }
                return JsonSerializer.Serialize(new { origins,selectors,single,defaults=ProbeDefaults,hints=rows });
            }
            return JsonSerializer.Serialize(new { origins, selectors, single,
                defaults = ProbeDefaults, hints = steps.Select(s => s.Hints) }, SparseHints);
        }
        var hints = "[" + string.Join(",", steps.Select(s => TargetMatch.HintsJson(s) ?? "null")) + "]";
        return "{\"origins\":"+JsonSerializer.Serialize(origins)+",\"selectors\":"+JsonSerializer.Serialize(selectors)+",\"hints\":"+hints+",\"single\":"+(single?"true":"false")+"}";
    }
    private static bool TryColumns(JsonElement rows,out Dictionary<string,JsonElement[]> columns)
    {
        var first=rows[0].EnumerateObject().ToArray();
        var names=first.Select(p=>p.Name).ToArray();
        columns=new(StringComparer.Ordinal);
        var values=new JsonElement[first.Length][];
        for(int k=0;k<first.Length;k++) values[k]=[first[k].Value];
        var count=rows.GetArrayLength();
        int row=0;
        foreach(var item in rows.EnumerateArray())
        {
            int k=0;
            foreach(var field in item.EnumerateObject())
            {
                if(k>=first.Length || !field.NameEquals(names[k]))return false;
                var column=values[k];
                if(column.Length==1 && !JsonElement.DeepEquals(column[0],field.Value))
                {
                    values[k]=column=new JsonElement[count];
                    Array.Fill(column,first[k].Value,0,row);
                }
                if(column.Length>1)column[row]=field.Value;
                k++;
            }
            if(k!=first.Length)return false;
            row++;
        }
        for(int k=0;k<first.Length;k++)columns.Add(names[k],values[k]);
        return true;
    }
    private static readonly JsonElement ProbeDefaults = JsonSerializer.SerializeToElement(new TargetHints(),
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    private static readonly JsonSerializerOptions SparseHints = CreateSparseHints();
    private static JsonSerializerOptions CreateSparseHints()
    {
        var resolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type != typeof(TargetHints)) return;
            foreach (var field in info.Properties)
            {
                if (!ProbeDefaults.TryGetProperty(field.Name, out _)) continue;
                // Only omit values identical to a new hint. In particular, a
                // recorded scroll offset of zero is different from an absent one.
                field.ShouldSerialize = (_, value) => value is not ("" or false or 0 or 0d or System.Collections.ICollection { Count: 0 });
            }
        });
        return new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, TypeInfoResolver = resolver };
    }

    // Both the recipe probe and the background click path use the same ownership rule.
    internal const string ChoiceResolver = """
        // A recorded click may be on a decorative child beside a native choice input.
        // Associate only a small, unambiguous wrapper; never climb into a form/group or
        // reinterpret a link/button/other interactive action as a choice.
        const choiceFor=e=>{
            if(e.matches('input[type=radio],input[type=checkbox],[role=radio],[role=checkbox],[role=switch]'))return e;
            if(e.closest('button,a,[role=button],[role=link],select,textarea'))return null;
            const widget=e.closest('[role=radio],[role=checkbox],[role=switch]');
            if(widget)return widget;
            const label=e.closest('label');if(label?.control?.matches('input[type=radio],input[type=checkbox]'))return label.control;
            for(let p=e,depth=0;p&&depth<4;p=p.parentElement||p.getRootNode()?.host,depth++){
                if(p.matches('form,fieldset,body,html,[role=group],[role=radiogroup]'))break;
                const choices=p.querySelectorAll('input[type=radio],input[type=checkbox]');
                if(choices.length>1)return null;
                if(choices.length===1){
                    if(p.querySelector('button,a,select,textarea,input:not([type=radio]):not([type=checkbox]),[role=button],[role=link]'))return null;
                    return choices[0];
                }
            }
            return null;
        };
        """;

    internal static string ProbeFunction => ProbeFunctionValue.Value;
    private static readonly Lazy<string> ProbeFunctionValue = new(() =>
        "(() => {const matchBatch=("+TargetMatch.InstalledRecipeBatchFactory+")();return (data,compact=false) => {" +
        """
        const {origins,selectors,single}=data;
        if(origins.some(o=>o!==location.origin.toLowerCase()))throw Error('Recipe origin changed');
        const k=Symbol.for('autoweaver.recipe.targets'),ids=window[k]??(window[k]={map:new WeakMap(),next:1});
        const id=e=>{let value=ids.map.get(e);if(!value){value=String(ids.next++);ids.map.set(e,value);}return value;};
        const parent=e=>e.parentElement||e.getRootNode()?.host||null;
        const shown=e=>{const r=e.getBoundingClientRect(),s=getComputedStyle(e);return r.width>0&&r.height>0&&s.visibility!=='hidden'&&s.visibility!=='collapse';};
        const exact=selector=>{try{const parts=selector.split(' >>> ');let root=document,e;for(const part of parts){const all=root.querySelectorAll(part);if(all.length!==1)return null;e=all[0];root=e.shadowRoot;}return e;}catch{return null;}};
        """ + ChoiceResolver + """
        let hints=data.hints;
        if(data.columns){
            hints=Array.from({length:data.count},()=>({}));
            for(const key of Object.keys(data.columns)){
                const column=data.columns[key];
                if(column.length!==1&&column.length!==data.count)throw Error('Invalid recipe hint column');
                for(let i=0;i<data.count;i++)hints[i][key]=column.length===1?column[0]:column[i];
            }
        }
        const matches=matchBatch(hints,data.defaults);
        const absent={Unique:false,Enabled:false,Outcome:'none'};
        // Many rejected alternatives can share a selector. Query and check its
        // visibility once in this synchronous snapshot, never across browser calls.
        const hiddenBySelector=new Map();
        const hiddenElement=selector=>{
            if(hiddenBySelector.has(selector))return hiddenBySelector.get(selector);
            const e=exact(selector);
            const result=e?.isConnected&&!shown(e)&&!e.matches('input[type=hidden]')?e:null;
            hiddenBySelector.set(selector,result);
            return result;
        };
        const states=matches.map((r,i)=>{
            if(r.status!=='unique') {
                const e=r.status==='hidden'?hiddenElement(r.selector):r.status==='none'?hiddenElement(selectors?.[i]??data.selector??''):null;
                if(e) {
                    const containers=[];for(let p=e;p;p=parent(p))containers.push(id(p));
                    return {Unique:false,Enabled:false,Outcome:'hidden',TargetIdentity:id(e),HiddenContainers:containers.join('|')};
                }
                return r.status==='none'?absent:{Unique:false,Enabled:false,Outcome:r.status};
            }
            let e=exact(r.selector);if(e?.matches('label')&&e.control)e=e.control;
            if(!e?.isConnected)return {Unique:false,Enabled:false,Outcome:'detached'};
            // An explicit controlled region plus a non-submit disclosure/widget is
            // evidence of a staged dependency, never permission to skip its fields.
            const disclosure=e.matches('button[type=button][aria-expanded=false],input[type=checkbox],input[type=radio],select');
            const regions=disclosure?(e.getAttribute('aria-controls')||'').split(/\s+/).filter(Boolean).slice(0,32).map(key=>e.getRootNode().getElementById?.(key)).filter(Boolean).map(id).sort():[];
            const choice=choiceFor(e);
            const choiceEnabled=!choice||(!choice.matches(':disabled')&&!choice.closest('[inert],[aria-disabled=true]'));
            return {Unique:true,Enabled:r.enabled===true&&choiceEnabled,TargetIdentity:id(e),Outcome:'unique',RevealRegions:regions.join('|'),ChoiceControlIdentity:choice&&!choice.matches(':disabled')&&!choice.closest('[inert],[aria-disabled=true]')?id(choice):'',
                Value:('value' in e)?String(e.value):null,Checked:('checked' in e)?!!e.checked:['true','false'].includes(e.getAttribute('aria-checked'))?e.getAttribute('aria-checked')==='true':null};
        });
        if(compact&&!single&&states.length>=4&&states.every(s=>s.Outcome==='none'))return 'AW_NONE:'+states.length;
        return JSON.stringify(single?states[0]:states); };})()
        """);

}

// Not a missing-target mismatch: automatically choosing another continuation after
// verified data changes would conceal the inconsistency. Repair or an explicit rerun is required.
internal sealed class RecipePreconditionException(string? reason = null) : InvalidOperationException(
    "Recipe continuation stopped before acting: " + (reason ?? "the page, target or verified input changed after recovery") + ". Review the page before continuing."), IWebsiteChange
{ public bool ActionPerformed => false; }

internal sealed class RecipeStageIncompleteException() : InvalidOperationException(
    "Staged recipe has unanswered required controls after disclosure. The next click was not dispatched. Review the newly revealed fields."), IWebsiteChange
{ public bool ActionPerformed => false; }
