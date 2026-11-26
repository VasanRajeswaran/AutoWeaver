using System.Text.Json.Serialization;

namespace AutoWeaver.Models;

// Configuration of the step kinds added in workflow schema version 3 (AutoWeaver 0.10): condition, setVariable,
// changeDetect, dataFetch, downloadFile and apiRequest. Every object here is optional on WorkflowStep and is omitted
// from the JSON when it is not used, so workflows without these steps keep their version-2 file shape exactly.

/// <summary>IF / ELSE IF / ELSE. The first branch whose expression is true runs its action; otherwise Else runs.</summary>
public sealed class StepCondition
{
    public List<ConditionBranch> Branches { get; set; } = new();
    /// <summary>The ELSE (FALSE) destination. "next" by default: a false condition is not an error.</summary>
    public BranchAction Else { get; set; } = new();
    /// <summary>How often this condition may jump backwards (a loop) in one run before the run stops with an error.</summary>
    public int MaxIterations { get; set; } = 10;
}

public sealed class ConditionBranch
{
    public ConditionNode When { get; set; } = new();
    public BranchAction Then { get; set; } = new();
}

/// <summary>An expression tree: a group (AND / OR of children) or a single comparison rule. Either may be negated.</summary>
public sealed class ConditionNode
{
    /// <summary>"group" or "rule".</summary>
    public string Type { get; set; } = "group";
    /// <summary>Groups only: "and" or "or".</summary>
    public string Op { get; set; } = "and";
    public bool Not { get; set; }
    public List<ConditionNode> Children { get; set; } = new();
    /// <summary>Rules: the left operand, normally a variable reference such as {{change.currentValue}}.</summary>
    public string Left { get; set; } = "";
    public string Operator { get; set; } = "equals";
    public string Right { get; set; } = "";
    /// <summary>Upper bound for "between", or the comparison value for "increasedBy" / "decreasedBy" / "percentChange".</summary>
    public string Right2 { get; set; } = "";
    /// <summary>auto, text, number, price, date or boolean.</summary>
    public string ValueType { get; set; } = "auto";
    public bool IgnoreCase { get; set; } = true;
    /// <summary>Element rules: the element to test on the current page.</summary>
    public string Selector { get; set; } = "";
    /// <summary>What a missing or unconvertible operand means: "error" (stop the run), "false" or "true".</summary>
    public string WhenMissing { get; set; } = "error";
}

/// <summary>Where a branch goes. Targets are stable step / group IDs, never positions or names.</summary>
public sealed class BranchAction
{
    /// <summary>next, skipNext, goToStep, skipSteps, runGroup, skipGroup, goToGroup, stop or fail.</summary>
    public string Type { get; set; } = "next";
    /// <summary>Step ID (goToStep) or group ID (runGroup, skipGroup, goToGroup).</summary>
    public string Target { get; set; } = "";
    /// <summary>skipSteps: the step IDs to skip.</summary>
    public List<string> Targets { get; set; } = new();
    /// <summary>skipNext: how many of the following steps to skip.</summary>
    public int Count { get; set; } = 1;
    /// <summary>fail: the reason recorded for the failure. stop: optional note.</summary>
    public string Message { get; set; } = "";
    /// <summary>Variables set before the action is taken.</summary>
    public List<VariableAssignment> Set { get; set; } = new();
}

public sealed class VariableAssignment
{
    public string Name { get; set; } = "";
    /// <summary>A template: literal text and {{variable}} references.</summary>
    public string Value { get; set; } = "";
    /// <summary>auto, text, number, boolean, date, json or null.</summary>
    public string Type { get; set; } = "auto";
}

/// <summary>An HTTP destination configured by the user. Secrets are never stored here: only a credential reference.</summary>
public sealed class ApiTarget
{
    public string Url { get; set; } = "";
    public string Method { get; set; } = "POST";
    /// <summary>none, bearer, apiKey (header named by ApiKeyHeader) or basic.</summary>
    public string Auth { get; set; } = "none";
    public string ApiKeyHeader { get; set; } = "X-API-Key";
    /// <summary>ID of a secret in the protected API credential store (Windows DPAPI). Empty when Auth is none.</summary>
    public string CredentialId { get; set; } = "";
    /// <summary>Additional request headers. Values may use {{variables}}; they must not carry secrets.</summary>
    public List<HeaderValue> Headers { get; set; } = new();
    /// <summary>JSON body template; {{variable}} values are JSON-escaped when inserted.</summary>
    public string Body { get; set; } = "";
    public int TimeoutMs { get; set; } = 15000;
    /// <summary>Attempts in total (1 = no retry).</summary>
    public int MaxAttempts { get; set; } = 3;
    /// <summary>
    /// API Request steps with POST or PATCH: also repeat after an uncertain failure (a timeout, a dropped connection or a
    /// 5xx answer, after which the server may already have acted). Off by default: set it only for an endpoint that
    /// ignores duplicates (for example one that honours the Idempotency-Key header AutoWeaver sends).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RetryUncertain { get; set; }
    /// <summary>File uploads: multipart (file + metadata parts) or raw (the file as the request body).</summary>
    public string UploadMode { get; set; } = "multipart";
    public string FileField { get; set; } = "file";
}

public sealed class HeaderValue
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>aiAgent: one call to an AI Completion Agent; its result becomes variables and can fill a field or be uploaded.</summary>
public sealed class AiStepOptions
{
    /// <summary>Empty: the default AI Completion Agent.</summary>
    public string AgentId { get; set; } = "";
    /// <summary>text, rewrite, summarise, json, classify, decide, analysePage, document, completeForm, image.</summary>
    public string Task { get; set; } = "text";
    /// <summary>The instructions; {{variables}} are inserted (protected variables are refused).</summary>
    public string Prompt { get; set; } = "";
    /// <summary>Variables whose values are sent as data (nothing else is sent unless chosen below).</summary>
    public List<string> InputVariables { get; set; } = new();
    public bool IncludePageText { get; set; }
    public bool IncludeScreenshot { get; set; }
    /// <summary>Page regions never sent (CSS selectors).</summary>
    public List<string> ExcludeSelectors { get; set; } = new();
    /// <summary>classify: the allowed categories.</summary>
    public List<string> Categories { get; set; } = new();
    /// <summary>json: the JSON schema of the result (an object schema).</summary>
    public string JsonSchema { get; set; } = "{\"type\":\"object\",\"properties\":{\"summary\":{\"type\":\"string\"}},\"required\":[\"summary\"],\"additionalProperties\":false}";
    /// <summary>plain, markdown or html (text tasks).</summary>
    public string Format { get; set; } = "plain";
    public string ImageSize { get; set; } = "1024x1024";
    /// <summary>A variable holding a document's file path (for example {{download.path}}): its content is sent as data.</summary>
    public string DocumentVariable { get; set; } = "";
    /// <summary>Handoff: a second agent reviews or improves the first agent's text with these instructions (empty: none).</summary>
    public string ReviewAgentId { get; set; } = "";
    public string ReviewPrompt { get; set; } = "";
    /// <summary>variable (only variables), fill (type the text into the step's target), append, upload (image into a file input).</summary>
    public string Then { get; set; } = "variable";
    /// <summary>Variable prefix: "ai" gives ai.text, ai.json.FIELD, ai.classification, ai.decision, ai.imagePath …</summary>
    public string ResultVariable { get; set; } = "ai";
}

/// <summary>apiRequest: one HTTP call whose status and body become variables (api.statusCode, api.body, api.succeeded).</summary>
public sealed class ApiRequestOptions
{
    public ApiTarget Target { get; set; } = new() { Method = "GET" };
    /// <summary>Variable prefix for the result; "api" gives api.statusCode, api.body, api.succeeded.</summary>
    public string ResultVariable { get; set; } = "api";
}

/// <summary>downloadFile: find the control semantically, click it, capture the browser download, save and optionally upload.</summary>
public sealed class DownloadFileOptions
{
    /// <summary>Empty: AutoWeaver's managed Downloads folder for this workflow. Otherwise an absolute folder.</summary>
    public string Folder { get; set; } = "";
    /// <summary>Tokens: {name} {ext} {date} {time} {timestamp} {workflow} {counter}. Example: DailyReport_{date}_{time}.{ext}</summary>
    public string FileName { get; set; } = "{name}.{ext}";
    /// <summary>unique (add a number), overwrite (old file to the Recycle Bin) or fail.</summary>
    public string Overwrite { get; set; } = "unique";
    /// <summary>Allowed extensions without dots, empty = any. Example: pdf, xlsx, csv.</summary>
    public List<string> AllowedExtensions { get; set; } = new();
    public long MaxBytes { get; set; } = 200L * 1024 * 1024;
    /// <summary>How long to wait for the download to start after the click, and then to finish.</summary>
    public int StartTimeoutMs { get; set; } = 30000;
    public int CompleteTimeoutMs { get; set; } = 300000;
    /// <summary>Days to keep files in the managed folder (0 = keep).</summary>
    public int RetentionDays { get; set; }
    public ApiTarget? Upload { get; set; }
    /// <summary>Remove the local file (to the Recycle Bin) only after a verified successful upload.</summary>
    public bool DeleteAfterUpload { get; set; }
}

public sealed class FetchField
{
    public string Name { get; set; } = "";
    public string Selector { get; set; } = "";
    /// <summary>text, html, value, href, src or attr:NAME.</summary>
    public string Read { get; set; } = "text";
    /// <summary>Collect every match (a repeated list) instead of requiring exactly one.</summary>
    public bool Multiple { get; set; }
    public bool Required { get; set; } = true;
    // Information Mapping (0.18): all optional; omitted from the file when unused, so older steps are unchanged.
    /// <summary>text, number, currency, percent, date, url, boolean. Values that do not convert are invalid records.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; set; }
    /// <summary>Applied in order: trim, collapse, lower, upper, number, digits, absoluteUrl, regex:PATTERN, replace:FROM=>TO, default:VALUE.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Transforms { get; set; }
    /// <summary>A regular expression the final value must match (validation).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Pattern { get; set; }
    /// <summary>API-response capture: the field's path inside each item ("price.amount"). Empty for page capture.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; set; }
}

/// <summary>Content Discovery: how to reach more items or pages, and the limits that always apply.</summary>
public sealed class ContentDiscovery
{
    /// <summary>nextPage (click Next, read each page), loadMore (click until nothing new loads) or infiniteScroll.</summary>
    public string Mode { get; set; } = "nextPage";
    /// <summary>The Next / Load More control (CSS). Not used for infinite scroll.</summary>
    public string Selector { get; set; } = "";
    /// <summary>Pages read (nextPage), clicks (loadMore) or scrolls (infiniteScroll), including the first page.</summary>
    public int MaxPages { get; set; } = 5;
    /// <summary>Records kept at most; reading stops once reached.</summary>
    public int MaxItems { get; set; } = 1000;
    /// <summary>Pause after each move, for content to load (also a gentle rate limit).</summary>
    public int WaitMs { get; set; } = 1500;
    /// <summary>The whole discovery stops after this long.</summary>
    public int TimeoutMs { get; set; } = 120000;
}

/// <summary>dataFetch: capture data whether or not it changed, into a versioned archive.</summary>
public sealed class DataFetchOptions
{
    /// <summary>element (the step's target), page, fields, or table (the step's selector names a table).</summary>
    public string Target { get; set; } = "page";
    /// <summary>Any of: text, html, json, csv, screenshot, mhtml, pdf.</summary>
    public List<string> Formats { get; set; } = new() { "text" };
    public List<FetchField> Fields { get; set; } = new();
    /// <summary>Information Mapping: every element matching this selector becomes one record, with the field selectors
    /// read inside it (":scope" reads the row itself). Empty: fields are read from the whole page (one record).</summary>
    public string RowSelector { get; set; } = "";
    /// <summary>Content Discovery: follow pagination, Load More or infinite scroll within limits. Null: this page only.</summary>
    public ContentDiscovery? Discovery { get; set; }
    /// <summary>Empty: AutoWeaver's managed Data folder for this workflow. Otherwise an absolute folder.</summary>
    public string Folder { get; set; } = "";
    /// <summary>Append the structured result to the workflow's records database (records.jsonl).</summary>
    public bool SaveRecord { get; set; } = true;
    // Information Mapping (0.18): all optional; omitted from the file when unused.
    /// <summary>"page" (default: read the page) or "response": items from a JSON response the page received.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; set; }
    /// <summary>Response capture: text (or a * pattern) the response's address contains.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ResponseUrlContains { get; set; }
    /// <summary>Response capture: path to the list of items ("data.products"); empty for a top-level list.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ItemsPath { get; set; }
    /// <summary>Fields that identify a record (duplicates and incremental updates). Empty: the whole record.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? KeyFields { get; set; }
    /// <summary>Save only records that are new or changed since the previous capture (each marked with _change).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Incremental { get; set; }
    /// <summary>Records that fail their field types or patterns: "skip" (default; counted), "keep" (saved with _invalid) or "fail" (the step fails).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OnInvalid { get; set; }
    /// <summary>The reusable mapping (Data › Mappings) this step was created from, for reference only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MappingName { get; set; }
    public long MaxBytes { get; set; } = 100L * 1024 * 1024;
    public int RetentionDays { get; set; }
    public ApiTarget? Upload { get; set; }
    public bool DeleteAfterUpload { get; set; }
}

/// <summary>changeDetect: compare a page, element or value with a persistent baseline or the previous observation.</summary>
public sealed class ChangeDetectionOptions
{
    /// <summary>element or page.</summary>
    public string Target { get; set; } = "element";
    /// <summary>text, number, price, html, attribute, appeared, disappeared, page or visual (screenshot comparison).</summary>
    public string Detect { get; set; } = "text";
    /// <summary>Visual: the share of the image (percent) that must change to report a change.</summary>
    public double VisualSensitivity { get; set; } = 0.5;
    /// <summary>Visual: colour differences up to this (0–254 per channel) are ignored (anti-aliasing, compression).</summary>
    public int VisualTolerance { get; set; } = 32;
    public string Attribute { get; set; } = "";
    /// <summary>baseline (the original), previous (last successful observation) or version (a chosen history entry).</summary>
    public string CompareWith { get; set; } = "previous";
    public string VersionId { get; set; } = "";
    public bool IgnoreWhitespace { get; set; } = true;
    public bool IgnoreCase { get; set; }
    /// <summary>Remove timestamps, session IDs, GUIDs and long tokens before comparing.</summary>
    public bool IgnoreDynamic { get; set; } = true;
    /// <summary>Regular expressions whose matches are removed before comparing.</summary>
    public List<string> IgnorePatterns { get; set; } = new();
    /// <summary>Page targets: elements removed before reading (ads, banners, clocks).</summary>
    public List<string> ExcludeSelectors { get; set; } = new();
    /// <summary>any, increased, decreased, below, above, percentGreater or absoluteGreater.</summary>
    public string Rule { get; set; } = "any";
    public string Threshold { get; set; } = "";
    /// <summary>What a missing target means: fail (stop), change (record as disappeared) or ignore (no comparison).</summary>
    public string WhenMissing { get; set; } = "fail";
    public ApiTarget? Alert { get; set; }
    /// <summary>Save an MHTML snapshot of the page into the data archive when a change is detected.</summary>
    public bool SnapshotOnChange { get; set; }
    public BranchAction WhenChanged { get; set; } = new();
    public BranchAction WhenUnchanged { get; set; } = new();
}

/// <summary>Group behaviour. Groups without it (all saved before 0.10) are display-only and run in order, as before.</summary>
public static class GroupRunModes
{
    public const string Always = "";
    /// <summary>Skipped in the normal order; runs only when a condition runs it or jumps into it.</summary>
    public const string OnCall = "onCall";
}

/// <summary>JSON shape helpers.</summary>
internal static class LogicJson
{
    public const JsonIgnoreCondition OmitNull = JsonIgnoreCondition.WhenWritingNull;
}
