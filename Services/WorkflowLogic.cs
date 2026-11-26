using System.IO;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Schema version 3 rules: which step kinds exist, how their configuration is validated, which references a condition
/// holds (stable step and group IDs) and how a workflow describes itself in the editor.
/// </summary>
public static class WorkflowLogic
{
    public const int SchemaVersion = 3;
    public const int MaximumConditionDepth = 8;
    public const int MaximumConditionNodes = 200;
    public const int MaximumBranches = 20;
    public static readonly IReadOnlySet<string> LogicKinds = new HashSet<string>(StringComparer.Ordinal) { "condition", "setVariable" };
    private static void ValidRegex(string pattern, string what)
    {
        if (pattern.Length > 1000) throw new InvalidDataException(what + " is too long.");
        try { _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException) { throw new InvalidDataException(what + " is not a valid regular expression."); }
    }

    public static readonly IReadOnlySet<string> AdvancedKinds = new HashSet<string>(StringComparer.Ordinal) { "changeDetect", "dataFetch", "downloadFile", "apiRequest", "aiAgent" };
    public static readonly IReadOnlySet<string> ActionTypes = new HashSet<string>(StringComparer.Ordinal)
    { "next", "skipNext", "goToStep", "skipSteps", "runGroup", "skipGroup", "goToGroup", "stop", "fail" };
    public static bool IsNewKind(string kind) => LogicKinds.Contains(kind) || AdvancedKinds.Contains(kind);

    /// <summary>Whether the run needs the branching flow controller. Other workflows run in their original, linear way.</summary>
    public static bool UsesFlow(Workflow workflow) =>
        workflow.Groups.Any(g => g.RunsOnlyWhenCalled)
        || workflow.Steps.Any(s => s.Enabled && (s.Kind == "condition"
            || s.Kind == "changeDetect" && s.Change is { } c && (c.WhenChanged.Type is not ("next" or "") || c.WhenUnchanged.Type is not ("next" or ""))));

    /// <summary>Schema 3 is written only when a workflow uses a version-3 feature, so older files keep version 2.</summary>
    public static bool RequiresVersion3(Workflow workflow) =>
        workflow.Groups.Any(g => g.Run != null) || workflow.Steps.Any(s => IsNewKind(s.Kind) || s.ContinueOnError);

    public static IEnumerable<BranchAction> Actions(WorkflowStep step)
    {
        if (step.Condition is { } condition)
        {
            foreach (var branch in condition.Branches) if (branch?.Then != null) yield return branch.Then;
            if (condition.Else != null) yield return condition.Else;
        }
        if (step.Change is { } change)
        {
            if (change.WhenChanged != null) yield return change.WhenChanged;
            if (change.WhenUnchanged != null) yield return change.WhenUnchanged;
        }
    }

    // ---------------------------------------------------------------- structure (load / save)

    /// <summary>Shape and size checks for the version-3 configuration of one step. References are checked separately.</summary>
    public static void ValidateStep(WorkflowStep step, string prefix)
    {
        if (!IsNewKind(step.Kind))
        {
            if (step.Condition != null || step.Assign != null || step.Change != null || step.Fetch != null || step.Download != null || step.Api != null)
                throw new InvalidDataException(prefix + "has configuration that belongs to a different kind of step.");
            if (step.ContinueOnError) throw new InvalidDataException(prefix + "'continue on error' is only available for monitoring, data, download and API steps.");
            return;
        }
        if (step.ContinueOnError && LogicKinds.Contains(step.Kind)) throw new InvalidDataException(prefix + "a logic step cannot continue on error.");
        switch (step.Kind)
        {
            case "condition":
                var condition = step.Condition ?? throw new InvalidDataException(prefix + "a condition needs at least one IF rule.");
                if (condition.Branches is null || condition.Branches.Count is < 1 or > MaximumBranches)
                    throw new InvalidDataException(prefix + $"a condition needs 1–{MaximumBranches} IF / ELSE IF branches.");
                if (condition.MaxIterations is < 1 or > 1000) throw new InvalidDataException(prefix + "the loop limit must be 1–1,000.");
                var nodes = 0;
                foreach (var branch in condition.Branches)
                {
                    if (branch?.When == null || branch.Then == null) throw new InvalidDataException(prefix + "a branch is incomplete.");
                    ValidateNode(branch.When, prefix, 0, ref nodes);
                    ValidateAction(branch.Then, prefix);
                }
                ValidateAction(condition.Else ?? throw new InvalidDataException(prefix + "the ELSE branch is missing."), prefix);
                break;
            case "setVariable":
                if (step.Assign is not { Count: >= 1 and <= 50 }) throw new InvalidDataException(prefix + "set 1–50 variables.");
                foreach (var assignment in step.Assign) ValidateAssignment(assignment, prefix);
                break;
            case "changeDetect":
                var change = step.Change ?? throw new InvalidDataException(prefix + "change detection needs its settings.");
                if (change.Target is not ("element" or "page")) throw new InvalidDataException(prefix + "change detection target must be element or page.");
                if (change.Detect is not ("text" or "number" or "price" or "html" or "attribute" or "appeared" or "disappeared" or "page" or "visual"))
                    throw new InvalidDataException(prefix + "unsupported detection type.");
                if (change.Detect == "visual" && (change.VisualSensitivity is < 0.01 or > 100 || double.IsNaN(change.VisualSensitivity)))
                    throw new InvalidDataException(prefix + "visual sensitivity must be between 0.01 and 100 percent.");
                if (change.Detect == "visual" && change.VisualTolerance is < 0 or > 254) throw new InvalidDataException(prefix + "visual colour tolerance must be between 0 and 254.");
                if (change.Target == "element" && step.Selector.Length == 0 && step.Candidates.Count == 0)
                    throw new InvalidDataException(prefix + "choose the element to monitor (Select from page).");
                if (change.Detect == "attribute" && !Regex.IsMatch(change.Attribute ?? "", "^[A-Za-z_:][-A-Za-z0-9_:.]{0,99}$"))
                    throw new InvalidDataException(prefix + "name the attribute to monitor.");
                if (change.CompareWith is not ("baseline" or "previous" or "version")) throw new InvalidDataException(prefix + "compare with baseline, previous or a chosen version.");
                if (change.CompareWith == "version" && !Regex.IsMatch(change.VersionId ?? "", "^[a-f0-9]{32}$")) throw new InvalidDataException(prefix + "choose the history version to compare with.");
                if (change.Rule is not ("any" or "increased" or "decreased" or "below" or "above" or "percentGreater" or "absoluteGreater"))
                    throw new InvalidDataException(prefix + "unsupported change rule.");
                if (change.Rule is not ("any" or "increased" or "decreased") && !ValueConversion.TryNumber(change.Threshold, out _))
                    throw new InvalidDataException(prefix + "this change rule needs a numeric threshold.");
                if (change.Rule is not "any" && change.Detect is not ("number" or "price")) throw new InvalidDataException(prefix + "numeric change rules need the number or price detection type.");
                if (change.WhenMissing is not ("fail" or "change" or "ignore")) throw new InvalidDataException(prefix + "choose what a missing target means.");
                ValidatePatterns(change.IgnorePatterns, prefix);
                ValidateSelectors(change.ExcludeSelectors, prefix);
                if (change.Alert != null) ValidateTarget(change.Alert, prefix + "alert: ");
                ValidateAction(change.WhenChanged ?? throw new InvalidDataException(prefix + "the 'when changed' action is missing."), prefix);
                ValidateAction(change.WhenUnchanged ?? throw new InvalidDataException(prefix + "the 'when unchanged' action is missing."), prefix);
                break;
            case "dataFetch":
                var fetch = step.Fetch ?? throw new InvalidDataException(prefix + "data fetch needs its settings.");
                if (fetch.Target is not ("element" or "page" or "fields" or "table")) throw new InvalidDataException(prefix + "data fetch target must be element, page, fields or table.");
                if (fetch.Formats is null || fetch.Formats.Count is < 1 or > 7 || fetch.Formats.Distinct().Count() != fetch.Formats.Count || fetch.Formats.Any(f => f is not ("text" or "html" or "json" or "csv" or "screenshot" or "mhtml" or "pdf")))
                    throw new InvalidDataException(prefix + "choose the formats to save: text, html, json, csv, screenshot, mhtml or pdf.");
                if (fetch.Target is "element" or "table" && step.Selector.Length == 0 && step.Candidates.Count == 0) throw new InvalidDataException(prefix + "choose the element or table to fetch.");
                if (fetch.RowSelector is null || fetch.RowSelector.Length > 20000) throw new InvalidDataException(prefix + "the record selector is too long.");
                if (fetch.RowSelector.Length > 0 && fetch.Target != "fields") throw new InvalidDataException(prefix + "a record selector needs the 'fields' target.");
                if (fetch.Discovery is { } discovery)
                {
                    if (discovery.Mode is not ("nextPage" or "loadMore" or "infiniteScroll")) throw new InvalidDataException(prefix + "Content Discovery is next page, load more or infinite scroll.");
                    if (discovery.Mode != "infiniteScroll" && string.IsNullOrWhiteSpace(discovery.Selector)) throw new InvalidDataException(prefix + "choose the Next or Load More control.");
                    if (discovery.MaxPages is < 1 or > 500 || discovery.MaxItems is < 1 or > 100000 || discovery.WaitMs is < 0 or > 60000 || discovery.TimeoutMs is < 1000 or > 3600000)
                        throw new InvalidDataException(prefix + "Content Discovery limits are out of range (pages 1–500, items 1–100,000, wait ≤ 60 s, time limit 1 s–1 h).");
                    if (fetch.Target == "element") throw new InvalidDataException(prefix + "Content Discovery reads pages, fields or tables, not a single element.");
                }
                if (fetch.Target == "fields")
                {
                    if (fetch.Fields is not { Count: >= 1 and <= 100 }) throw new InvalidDataException(prefix + "add 1–100 fields.");
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var field in fetch.Fields)
                    {
                        if (field == null || !Regex.IsMatch(field.Name ?? "", "^[A-Za-z_][A-Za-z0-9_]{0,63}$") || !names.Add(field.Name!))
                            throw new InvalidDataException(prefix + "each field needs a unique name (letters, numbers, underscores).");
                        if (fetch.Source != "response" && (string.IsNullOrWhiteSpace(field.Selector) || field.Selector.Length > 20000)) throw new InvalidDataException(prefix + $"field '{field.Name}' needs a selector.");
                        if (field.Selector is null || field.Selector.Length > 20000 || field.Path is { Length: > 500 }) throw new InvalidDataException(prefix + $"field '{field.Name}' has an oversized selector or path.");
                        if (field.Type is not (null or "text" or "number" or "currency" or "percent" or "date" or "url" or "boolean"))
                            throw new InvalidDataException(prefix + $"field '{field.Name}' type must be text, number, currency, percent, date, url or boolean.");
                        if (field.Transforms is { } transforms)
                        {
                            if (transforms.Count > 20) throw new InvalidDataException(prefix + $"field '{field.Name}' has more than 20 transformations.");
                            foreach (var t in transforms)
                            {
                                var (tName, tArg) = AutoWeaver.Services.Mapping.RecordMapper.Split(t ?? "");
                                if (t is null || t.Length > 1000 || !AutoWeaver.Services.Mapping.RecordMapper.TransformNames.Contains(tName))
                                    throw new InvalidDataException(prefix + $"field '{field.Name}': unknown transformation '{t}'.");
                                if (tName == "regex") ValidRegex(tArg, prefix + $"field '{field.Name}' regex");
                            }
                        }
                        if (field.Pattern != null) ValidRegex(field.Pattern, prefix + $"field '{field.Name}' pattern");
                        if (field.Read is null || !(field.Read is "text" or "html" or "value" or "href" or "src" || Regex.IsMatch(field.Read, "^attr:[A-Za-z_:][-A-Za-z0-9_:.]{0,99}$")))
                            throw new InvalidDataException(prefix + $"field '{field.Name}' reads text, html, value, href, src or attr:NAME.");
                    }
                }
                // Information Mapping (0.18).
                if (fetch.Source is not (null or "page" or "response")) throw new InvalidDataException(prefix + "the data source is the page or an API response.");
                if (fetch.Source == "response" && (string.IsNullOrWhiteSpace(fetch.ResponseUrlContains) || fetch.ResponseUrlContains.Length > 2000 || fetch.Target != "fields"))
                    throw new InvalidDataException(prefix + "API-response capture needs the response's address part and fields.");
                if (fetch.ItemsPath is { Length: > 500 }) throw new InvalidDataException(prefix + "the list path is too long.");
                if (fetch.OnInvalid is not (null or "skip" or "keep" or "fail")) throw new InvalidDataException(prefix + "invalid records are skipped, kept or stop the step.");
                if (fetch.KeyFields is { } keys && (keys.Count > 10 || keys.Any(k => !fetch.Fields.Any(f => string.Equals(f.Name, k, StringComparison.Ordinal)))))
                    throw new InvalidDataException(prefix + "key fields must be fields of this step (up to 10).");
                if (fetch.Incremental && fetch.Target != "fields") throw new InvalidDataException(prefix + "incremental updates need mapped fields.");
                ValidateFolder(fetch.Folder, prefix);
                if (fetch.MaxBytes is < 1024 or > 2L * 1024 * 1024 * 1024) throw new InvalidDataException(prefix + "maximum size must be between 1 KB and 2 GB.");
                if (fetch.RetentionDays is < 0 or > 36500) throw new InvalidDataException(prefix + "retention must be 0–36,500 days.");
                if (fetch.Upload != null) ValidateTarget(fetch.Upload, prefix + "upload: ");
                if (fetch.DeleteAfterUpload && fetch.Upload == null) throw new InvalidDataException(prefix + "'delete after upload' needs an upload destination.");
                break;
            case "downloadFile":
                var download = step.Download ?? throw new InvalidDataException(prefix + "download needs its settings.");
                if (step.Selector.Length == 0 && step.Candidates.Count == 0) throw new InvalidDataException(prefix + "choose the download button or link (Select from page).");
                ValidateFolder(download.Folder, prefix);
                if (string.IsNullOrWhiteSpace(download.FileName) || download.FileName.Length > 200 || download.FileName.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || download.FileName.Any(char.IsControl))
                    throw new InvalidDataException(prefix + "the file name pattern must be a plain name (no folders), for example Report_{date}.{ext}.");
                if (download.Overwrite is not ("unique" or "overwrite" or "fail")) throw new InvalidDataException(prefix + "choose unique, overwrite or fail for existing files.");
                if (download.AllowedExtensions is null || download.AllowedExtensions.Count > 50 || download.AllowedExtensions.Any(e => !Regex.IsMatch(e ?? "", "^[A-Za-z0-9]{1,10}$")))
                    throw new InvalidDataException(prefix + "allowed extensions are short names without dots, such as pdf or xlsx.");
                if (download.MaxBytes is < 1 or > 10L * 1024 * 1024 * 1024) throw new InvalidDataException(prefix + "maximum size must be between 1 byte and 10 GB.");
                if (download.StartTimeoutMs is < 500 or > 600000 || download.CompleteTimeoutMs is < 1000 or > 3600000) throw new InvalidDataException(prefix + "download timeouts are out of range.");
                if (download.RetentionDays is < 0 or > 36500) throw new InvalidDataException(prefix + "retention must be 0–36,500 days.");
                if (download.Upload != null) ValidateTarget(download.Upload, prefix + "upload: ");
                if (download.DeleteAfterUpload && download.Upload == null) throw new InvalidDataException(prefix + "'delete after upload' needs an upload destination.");
                break;
            case "aiAgent":
                var ai = step.Ai ?? throw new InvalidDataException(prefix + "the AI Agent step needs its settings.");
                if (ai.Task is not ("text" or "rewrite" or "summarise" or "json" or "classify" or "decide" or "analysePage" or "document" or "completeForm" or "image")) throw new InvalidDataException(prefix + "choose what the AI should do.");
                if (ai.Task == "document" && ai.DocumentVariable.Length == 0) throw new InvalidDataException(prefix + "choose the variable that holds the document's file path.");
                if (ai.DocumentVariable.Length > 0 && !WorkflowVariables.IsValidName(ai.DocumentVariable)) throw new InvalidDataException(prefix + "the document variable name is invalid.");
                if (ai.Task == "completeForm" && ai.Then != "variable") throw new InvalidDataException(prefix + "completing a form fills the page's fields itself; keep the result in variables.");
                if (ai.ReviewPrompt.Length > 4000) throw new InvalidDataException(prefix + "the review instructions are limited to 4,000 characters.");
                if (string.IsNullOrWhiteSpace(ai.Prompt) || ai.Prompt.Length > 20000) throw new InvalidDataException(prefix + "write the instructions for the AI (up to 20,000 characters).");
                if (!WorkflowVariables.IsValidName(ai.ResultVariable)) throw new InvalidDataException(prefix + "the result variable name is invalid.");
                if (ai.InputVariables.Any(v => !WorkflowVariables.IsValidName(v))) throw new InvalidDataException(prefix + "an input variable name is invalid.");
                if (ai.Task == "classify" && (ai.Categories.Count < 2 || ai.Categories.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 80))) throw new InvalidDataException(prefix + "give at least two categories.");
                if (ai.Task == "json") { try { if (System.Text.Json.Nodes.JsonNode.Parse(ai.JsonSchema) is not System.Text.Json.Nodes.JsonObject) throw new InvalidDataException(""); } catch (Exception) { throw new InvalidDataException(prefix + "the JSON structure must be a valid JSON schema object."); } }
                if (ai.Then is not ("variable" or "fill" or "append" or "upload")) throw new InvalidDataException(prefix + "choose what to do with the result.");
                if (ai.Then == "upload" && ai.Task != "image") throw new InvalidDataException(prefix + "only an image can be uploaded.");
                if (ai.Then is "fill" or "append" or "upload" && step.Selector.Length == 0 && step.Candidates.Count == 0) throw new InvalidDataException(prefix + "choose the field to fill or the file input (Select from page).");
                if (ai.Then is "fill" or "append" && ai.Task is "image") throw new InvalidDataException(prefix + "an image cannot be typed into a field; choose Upload.");
                if (ai.ImageSize is not ("1024x1024" or "1024x1536" or "1536x1024" or "512x512" or "256x256" or "auto")) throw new InvalidDataException(prefix + "choose an image size.");
                ValidateSelectors(ai.ExcludeSelectors, prefix);
                break;
            case "apiRequest":
                var api = step.Api ?? throw new InvalidDataException(prefix + "API request needs its settings.");
                ValidateTarget(api.Target ?? throw new InvalidDataException(prefix + "API request needs an endpoint."), prefix);
                if (!WorkflowVariables.IsValidName(api.ResultVariable)) throw new InvalidDataException(prefix + "the result variable name is invalid.");
                break;
        }
    }

    private static void ValidateNode(ConditionNode node, string prefix, int depth, ref int count)
    {
        if (node == null) throw new InvalidDataException(prefix + "a condition rule is empty.");
        if (++count > MaximumConditionNodes) throw new InvalidDataException(prefix + $"a condition can contain at most {MaximumConditionNodes} rules and groups.");
        if (depth > MaximumConditionDepth) throw new InvalidDataException(prefix + $"conditions can be nested at most {MaximumConditionDepth} levels deep.");
        if (node.Type == "group")
        {
            if (node.Op is not ("and" or "or")) throw new InvalidDataException(prefix + "a condition group combines its rules with AND or OR.");
            if (node.Children is not { Count: > 0 }) throw new InvalidDataException(prefix + "a condition group is empty. Add a rule or remove the group.");
            foreach (var child in node.Children) ValidateNode(child, prefix, depth + 1, ref count);
            return;
        }
        if (node.Type != "rule") throw new InvalidDataException(prefix + "unknown condition part.");
        if (node.Operator is null || !ConditionEvaluator.IsKnownOperator(node.Operator)) throw new InvalidDataException(prefix + $"unknown comparison '{node.Operator}'.");
        if (node.ValueType is null || !ConditionEvaluator.ValueTypes.Contains(node.ValueType)) throw new InvalidDataException(prefix + "unknown value type.");
        if (node.WhenMissing is not ("error" or "false" or "true")) throw new InvalidDataException(prefix + "'when missing' must be error, false or true.");
        if (node.Left is null || node.Right is null || node.Right2 is null || node.Selector is null || node.Left.Length > 20000 || node.Right.Length > 20000 || node.Right2.Length > 20000 || node.Selector.Length > 20000)
            throw new InvalidDataException(prefix + "a condition value is missing or too long.");
        if (ConditionEvaluator.ElementOperators.Contains(node.Operator))
        { if (string.IsNullOrWhiteSpace(node.Selector)) throw new InvalidDataException(prefix + "an element rule needs the element's selector."); }
        else if (string.IsNullOrWhiteSpace(node.Left)) throw new InvalidDataException(prefix + "a rule needs a left value, such as {{change.currentValue}}.");
        if (node.Operator == "matches" && !WorkflowVariables.Reference.IsMatch(node.Right))
        {
            try { _ = new Regex(node.Right, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)); }
            catch (ArgumentException) { throw new InvalidDataException(prefix + "the regular expression is invalid."); }
        }
        foreach (var name in WorkflowVariables.ReferencedNames(node.Left + node.Right + node.Right2 + node.Selector))
            WorkflowVariables.ValidateName(name);
    }

    private static void ValidateAction(BranchAction action, string prefix)
    {
        if (action.Type is null || !ActionTypes.Contains(action.Type)) throw new InvalidDataException(prefix + $"unknown branch action '{action.Type}'.");
        if (action.Targets is null || action.Targets.Count > 1000 || action.Set is null || action.Set.Count > 50 || action.Message is null || action.Message.Length > 2000 || action.Target is null)
            throw new InvalidDataException(prefix + "a branch action is malformed.");
        if (action.Type == "skipNext" && action.Count is < 1 or > 1000) throw new InvalidDataException(prefix + "skip 1–1,000 following steps.");
        if (action.Type is "goToStep" or "runGroup" or "skipGroup" or "goToGroup" && !Guid.TryParse(action.Target, out _))
            throw new InvalidDataException(prefix + "a branch action has no destination. Choose the step or group it goes to.");
        if (action.Type == "skipSteps" && (action.Targets.Count == 0 || action.Targets.Any(t => !Guid.TryParse(t, out _))))
            throw new InvalidDataException(prefix + "choose the steps to skip.");
        foreach (var assignment in action.Set) ValidateAssignment(assignment, prefix);
    }

    private static void ValidateAssignment(VariableAssignment assignment, string prefix)
    {
        if (assignment == null) throw new InvalidDataException(prefix + "a variable assignment is empty.");
        if (!WorkflowVariables.IsValidName(assignment.Name)) throw new InvalidDataException(prefix + $"'{assignment.Name}' is not a valid variable name.");
        if (IsReserved(assignment.Name)) throw new InvalidDataException(prefix + $"'{assignment.Name}' is set by AutoWeaver and cannot be assigned.");
        if (assignment.Value is null || assignment.Value.Length > 100000) throw new InvalidDataException(prefix + "a variable value is missing or too long.");
        if (assignment.Type is not ("auto" or "text" or "number" or "boolean" or "date" or "json" or "null")) throw new InvalidDataException(prefix + "unknown variable type.");
    }

    /// <summary>Names AutoWeaver sets itself; workflows read them but cannot overwrite them.</summary>
    public static bool IsReserved(string name) => name.StartsWith("workflow.", StringComparison.Ordinal) || name.StartsWith("run.", StringComparison.Ordinal)
        || name.StartsWith("page.", StringComparison.Ordinal) || name.StartsWith("last.", StringComparison.Ordinal) || name == "now";

    private static void ValidatePatterns(List<string>? patterns, string prefix)
    {
        if (patterns is null || patterns.Count > 50) throw new InvalidDataException(prefix + "at most 50 ignore patterns.");
        foreach (var pattern in patterns)
        {
            if (string.IsNullOrEmpty(pattern) || pattern.Length > 2000) throw new InvalidDataException(prefix + "an ignore pattern is empty or too long.");
            try { _ = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)); }
            catch (ArgumentException) { throw new InvalidDataException(prefix + $"the ignore pattern '{WorkflowVariables.Trim(pattern)}' is not a valid regular expression."); }
        }
    }
    private static void ValidateSelectors(List<string>? selectors, string prefix)
    {
        if (selectors is null || selectors.Count > 50 || selectors.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 2000))
            throw new InvalidDataException(prefix + "at most 50 excluded selectors, none empty.");
    }
    private static void ValidateFolder(string? folder, string prefix)
    {
        if (folder is null || folder.Length > 2000 || folder.Any(char.IsControl)) throw new InvalidDataException(prefix + "the folder is invalid.");
        if (folder.Length > 0 && !Path.IsPathFullyQualified(folder)) throw new InvalidDataException(prefix + "the folder must be a full path such as C:\\Reports, or empty for AutoWeaver's own folder.");
        if (folder.StartsWith(@"\\", StringComparison.Ordinal)) throw new InvalidDataException(prefix + "network folders are not allowed; choose a local folder.");
    }

    public static void ValidateTarget(ApiTarget target, string prefix)
    {
        var uri = ApiValueProvider.ValidateEndpoint(target.Url);   // absolute http(s), no credentials, no fragment
        if (target.Method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE")) throw new InvalidDataException(prefix + "method must be GET, POST, PUT, PATCH or DELETE.");
        if (target.Auth is not ("none" or "bearer" or "apiKey" or "basic")) throw new InvalidDataException(prefix + "authentication must be none, bearer, apiKey or basic.");
        if (target.Auth != "none")
        {
            if (!Regex.IsMatch(target.CredentialId ?? "", "^[a-f0-9]{32}$")) throw new InvalidDataException(prefix + "set the API secret (it is stored protected by Windows, not in the workflow).");
            // Secrets never travel in clear text across a network: plain HTTP is allowed only to this computer.
            if (uri.Scheme != "https" && !uri.IsLoopback) throw new InvalidDataException(prefix + "authenticated API calls need HTTPS (plain HTTP is allowed only to this computer).");
        }
        if (target.Auth == "apiKey" && !Regex.IsMatch(target.ApiKeyHeader ?? "", "^[A-Za-z0-9-]{1,64}$")) throw new InvalidDataException(prefix + "name the API key header.");
        if (target.Headers is null || target.Headers.Count > 30) throw new InvalidDataException(prefix + "at most 30 headers.");
        foreach (var header in target.Headers)
        {
            if (header == null || !Regex.IsMatch(header.Name ?? "", "^[A-Za-z0-9-]{1,64}$") || header.Value is null || header.Value.Length > 4000 || header.Value.Any(c => c is '\r' or '\n'))
                throw new InvalidDataException(prefix + "a header name or value is invalid.");
            if (header.Name!.ToLowerInvariant() is "authorization" or "proxy-authorization" or "cookie" or "host" or "content-length" or "transfer-encoding" or "connection")
                throw new InvalidDataException(prefix + $"the {header.Name} header is not allowed here; use the authentication setting for secrets.");
        }
        if (target.Body is null || target.Body.Length > 200000) throw new InvalidDataException(prefix + "the body template is too long.");
        if (target.TimeoutMs is < 500 or > 600000) throw new InvalidDataException(prefix + "timeout must be 500–600,000 ms.");
        if (target.MaxAttempts is < 1 or > 10) throw new InvalidDataException(prefix + "attempts must be 1–10.");
        if (target.UploadMode is not ("multipart" or "raw")) throw new InvalidDataException(prefix + "upload mode must be multipart or raw.");
        if (!Regex.IsMatch(target.FileField ?? "", "^[A-Za-z0-9_.-]{1,64}$")) throw new InvalidDataException(prefix + "the file field name is invalid.");
    }

    // ---------------------------------------------------------------- references (before a run)

    /// <summary>Every condition destination that no longer exists, as readable problems ("Step 4: …").</summary>
    public static List<string> ReferenceProblems(Workflow workflow)
    {
        var problems = new List<string>();
        var steps = workflow.Steps.ToDictionary(s => Key(s.Id), StringComparer.OrdinalIgnoreCase);
        var groups = workflow.Groups.ToDictionary(g => Key(g.Id), StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < workflow.Steps.Count; index++)
        {
            var step = workflow.Steps[index];
            if (!step.Enabled) continue;
            foreach (var action in Actions(step))
            {
                var where = $"Step {index + 1} ({step.Label}): ";
                switch (action.Type)
                {
                    case "goToStep":
                        if (!steps.TryGetValue(Key(action.Target), out var target)) problems.Add(where + "jumps to a step that was deleted.");
                        else if (!target.Enabled) problems.Add(where + $"jumps to step '{target.Label}', which is disabled.");
                        break;
                    case "skipSteps":
                        foreach (var id in action.Targets) if (!steps.ContainsKey(Key(id))) problems.Add(where + "skips a step that was deleted.");
                        break;
                    case "runGroup" or "skipGroup" or "goToGroup":
                        if (!groups.TryGetValue(Key(action.Target), out var group)) problems.Add(where + "names a step group that was deleted.");
                        else if (!workflow.Steps.Any(s => Key(s.GroupId) == Key(group.Id))) problems.Add(where + $"names group '{group.Name}', which has no steps.");
                        break;
                }
            }
        }
        return problems;
    }

    /// <summary>A "Wait for page navigation" step placed before the actions that cause the page change.</summary>
    public sealed record MisplacedNavigationWait(int StepIndex, int MoveAfterIndex, string Message);

    /// <summary>
    /// Finds navigation waits (recorded checkpoints) that cannot pass where they are: the steps right after the wait were
    /// recorded on the page BEFORE the change (each step keeps the address it was recorded on), so the click or entry that
    /// opens the new page comes after the wait. Suggests moving the wait below the last of those steps (same group only).
    /// </summary>
    public static List<MisplacedNavigationWait> MisplacedNavigationWaits(IList<WorkflowStep> steps)
    {
        static string Page(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.GetLeftPart(UriPartial.Authority) + u.AbsolutePath.TrimEnd('/')).ToLowerInvariant() : "";
        var found = new List<MisplacedNavigationWait>();
        for (var i = 0; i < steps.Count; i++)
        {
            var wait = steps[i];
            if (!wait.Enabled || wait is not { Kind: "navigate", Value: "checkpoint" }) continue;
            var destination = Page(wait.Url);
            if (destination.Length == 0) continue;
            var before = steps.Take(i).Reverse().FirstOrDefault(s => s.Enabled && Page(s.Url).Length > 0);
            var origin = before == null ? "" : Page(before.Url);
            if (origin.Length == 0 || origin == destination) continue;
            var last = -1;
            for (var j = i + 1; j < steps.Count; j++)
            {
                var s = steps[j];
                if (!s.Enabled) continue;
                if (s.Kind == "navigate" || s.GroupId != wait.GroupId || s.NestId != wait.NestId) break;
                if (Page(s.Url) != origin) break;
                if (s.Kind is "click" or "fill" or "key" or "check" or "select" or "submit" or "type" or "press") last = j;
            }
            if (last < 0) continue;
            found.Add(new(i, last, $"Step {i + 1} '{wait.Label}' waits for {Short(wait.Url)}, but step{(last > i + 1 ? $"s {i + 2}–{last + 1} were" : $" {last + 1} was")} recorded on the page before it ({Short(before!.Url)}). " +
                $"The action that opens the new page comes after the wait, so the run would stop there. Move the wait below step {last + 1} '{steps[last].Label}'."));
        }
        return found;
        static string Short(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host + (u.AbsolutePath.Length > 1 ? u.AbsolutePath : "") : url;
    }

    /// <summary>Stops a run before its first action when a condition points at something that no longer exists.</summary>
    public static void RequireValidReferences(Workflow workflow)
    {
        var problems = ReferenceProblems(workflow);
        if (problems.Count > 0) throw new InvalidDataException("This workflow's conditions need attention before it can run: " + string.Join(" ", problems.Take(5)) + (problems.Count > 5 ? $" (and {problems.Count - 5} more)" : ""));
    }

    private static string Key(string? id) => Guid.TryParse(id, out var g) ? g.ToString("N") : id ?? "";

    /// <summary>Variable names this step defines for later steps (so the studio does not ask for them before a run).</summary>
    public static IEnumerable<string> DefinedVariables(WorkflowStep step)
    {
        foreach (var assignment in step.Assign ?? []) yield return assignment.Name;
        foreach (var action in Actions(step)) foreach (var assignment in action.Set) yield return assignment.Name;
        if (step.Kind == "dataFetch" && step.Fetch != null) foreach (var field in step.Fetch.Fields) yield return "fetch.fields." + field.Name;
    }

    /// <summary>The variables each kind of step produces, for the editor's variable picker.</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> BuiltInVariables =
    [
        ("workflow.id", "This workflow's ID"), ("workflow.name", "This workflow's name"), ("workflow.executionId", "A unique ID for this run"),
        ("run.iteration", "Repetition number"), ("run.startedAt", "When this run started (UTC)"), ("now", "The current time (UTC)"), ("page.url", "The current page address"),
        ("last.succeeded", "Whether the previous step succeeded"), ("last.error", "The previous step's error, if it continued after failing"),
        ("change.detected", "Change Detection: whether its rule matched"), ("change.previousValue", "Change Detection: the value compared with"),
        ("change.currentValue", "Change Detection: the value now"), ("change.baselineValue", "Change Detection: the original baseline"),
        ("change.difference", "Change Detection: current minus previous (numbers and prices)"), ("change.percentChange", "Change Detection: percentage change"),
        ("change.currency", "Change Detection: the price's currency"), ("change.changeType", "Change Detection: changed, increased, decreased, appeared, disappeared, unchanged, baseline"),
        ("change.changedSinceLastRun", "Change Detection: differs from the previous run"), ("change.firstRun", "Change Detection: no baseline existed before this run"),
        ("change.engineFirstRun", "Visual Change Detection: the first screenshot in this engine (a change since another engine's baseline cannot be detected)"),
        ("download.completed", "Download File: whether the file was saved"), ("download.filePath", "Download File: the saved file"),
        ("download.fileName", "Download File: its name"), ("download.size", "Download File: size in bytes"), ("download.contentType", "Download File: MIME type"),
        ("download.sha256", "Download File: checksum"), ("download.uploaded", "Download File: whether the upload was confirmed"), ("download.uploadStatus", "Download File: upload HTTP status"),
        ("fetch.directory", "Data Fetch: the version folder"), ("fetch.versionId", "Data Fetch: version ID"), ("fetch.text", "Data Fetch: captured text"),
        ("fetch.mhtmlPath", "Data Fetch: the MHTML archive"), ("fetch.screenshotPath", "Data Fetch: the screenshot"), ("fetch.uploaded", "Data Fetch: whether the upload was confirmed"),
        ("api.statusCode", "API Request: HTTP status"), ("api.body", "API Request: response body (JSON paths work: api.body.field)"), ("api.succeeded", "API Request: whether the status was 2xx"),
    ];

    // ---------------------------------------------------------------- descriptions for the editor

    public static string Describe(WorkflowStep step, Workflow workflow)
    {
        string StepName(string id) { var i = workflow.Steps.ToList().FindIndex(s => Key(s.Id) == Key(id)); return i < 0 ? "⚠ deleted step" : $"step {i + 1}"; }
        string GroupName(string id) => workflow.Groups.FirstOrDefault(g => Key(g.Id) == Key(id))?.Name is { } name ? "'" + name + "'" : "⚠ deleted group";
        string Action(BranchAction a) => a.Type switch
        {
            "next" or "" => "next", "stop" => "stop", "fail" => "fail", "skipNext" => a.Count == 1 ? "skip next" : $"skip next {a.Count}",
            "goToStep" => "go to " + StepName(a.Target), "skipSteps" => $"skip {a.Targets.Count} step(s)",
            "runGroup" => "run " + GroupName(a.Target), "skipGroup" => "skip " + GroupName(a.Target), "goToGroup" => "continue at " + GroupName(a.Target), _ => a.Type
        } + (a.Set.Count > 0 ? $" (+set {a.Set.Count})" : "");
        try
        {
            switch (step.Kind)
            {
                case "condition" when step.Condition is { Branches.Count: > 0 } c:
                    var text = "IF " + ConditionEvaluator.Describe(c.Branches[0].When).Trim('(', ')') + " → " + Action(c.Branches[0].Then);
                    if (c.Branches.Count > 1) text += $" · {c.Branches.Count - 1} ELSE IF";
                    return text + " · ELSE " + Action(c.Else);
                case "setVariable" when step.Assign is { Count: > 0 } a:
                    return string.Join(", ", a.Take(3).Select(x => x.Name + " = " + WorkflowVariables.Trim(x.Value))) + (a.Count > 3 ? " …" : "");
                case "changeDetect" when step.Change is { } ch:
                    return $"{ch.Detect} of {(ch.Target == "page" ? "page" : "element")} vs {ch.CompareWith}" + (ch.Rule != "any" ? $" · {ch.Rule} {ch.Threshold}" : "") + (ch.Alert != null ? " · alert" : "")
                        + (ch.WhenChanged.Type != "next" ? " · changed → " + Action(ch.WhenChanged) : "");
                case "dataFetch" when step.Fetch is { } f:
                    return $"{f.Target}{(f.Target == "fields" ? $" ({f.Fields.Count})" : "")} → {string.Join(", ", f.Formats)}" + (f.Upload != null ? " · upload" : "");
                case "downloadFile" when step.Download is { } d:
                    return (step.Selector.Length > 0 ? step.Selector : "target") + " → " + d.FileName + (d.Upload != null ? " · upload" : "");
                case "apiRequest" when step.Api is { } api:
                    return api.Target.Method + " " + api.Target.Url;
            }
        }
        catch (Exception) { }
        return "Not configured yet · choose Configure";
    }
}
