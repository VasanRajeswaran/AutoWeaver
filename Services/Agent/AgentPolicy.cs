using System.Globalization;
using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services.Agent;

/// <summary>Spending authority for purchases: approved shops, currency and caps. Without it, no purchase is auto-approved.</summary>
public sealed class PurchasePolicy
{
    /// <summary>Websites (registrable domains) where purchases may be approved automatically.</summary>
    public List<string> Merchants { get; set; } = new();
    public string Currency { get; set; } = "GBP";
    public decimal MaxPerOrder { get; set; }
    public decimal MaxTotal { get; set; }
    /// <summary>What this task has already spent (verified orders), counted against <see cref="MaxTotal"/>.</summary>
    public decimal Spent { get; set; }
    /// <summary>Optional delivery scope: one of these postcodes or countries must be shown on the checkout page for an automatic order.</summary>
    public List<string> DeliveryPostcodes { get; set; } = new();
    public List<string> DeliveryCountries { get; set; } = new();
}

/// <summary>
/// What the agent may do without asking. Ask First: low-risk work runs by itself; everything outside the approved
/// scope is asked. Unattended: everything inside the scope runs without stopping; outside it the action either waits for
/// the person (<see cref="WhenOutOfScope"/> = "pause": the task does not give up) or ends the task as Blocked with the
/// reason ("stop"). Auto-Approve adds scoped permissions (submissions, account changes, purchases under caps, uploads from
/// given folders) so they are not asked each time. Nothing here can grant new accounts, secrets, CAPTCHA or MFA bypass,
/// or unlimited spending: a purchase scope without a total budget (MaxTotal ≤ 0) makes no purchase automatic, and no
/// approval ever goes above a cap, uses another currency or buys without the person's own words (matrix K18, K20, K21).
/// </summary>
public sealed class AgentPolicy
{
    /// <summary>Schema 2 (0.19.1): explicit Auto-Approve categories, site suffixes, out-of-scope handling, delivery scope.</summary>
    public int PolicySchema { get; set; } = 2;
    /// <summary>askFirst or unattended.</summary>
    public string Mode { get; set; } = "askFirst";
    /// <summary>Unattended: what happens when an action is outside the authorised scope: "pause" (wait for the person) or "stop" (end as Blocked).</summary>
    public string WhenOutOfScope { get; set; } = "pause";
    /// <summary>Legacy (schema 1) master switch: with AutoSubmit / Purchases / AllowUploads it still enables those categories.</summary>
    public bool AutoApprove { get; set; }
    /// <summary>Auto-Approve categories (schema 2). Each is scoped: submissions and account changes to sites (empty = the task's
    /// sites), uploads to <see cref="UploadFolders"/>, purchases to <see cref="Purchases"/>.</summary>
    public bool ApproveSubmissions { get; set; }
    public List<string> SubmissionSites { get; set; } = new();
    public bool ApproveAccountChanges { get; set; }
    public List<string> AccountChangeSites { get; set; } = new();
    public bool ApproveUploads { get; set; }
    public bool ApprovePurchases { get; set; }
    /// <summary>Site suffixes the task may use (".uk"); with <see cref="AllowedSites"/>, a match of either is enough. Empty = any.</summary>
    public List<string> AllowedSiteSuffixes { get; set; } = new();
    /// <summary>Removing one of the default blocked download types takes this explicit setting; otherwise the defaults stay blocked.</summary>
    public bool AllowUnblockingDefaultTypes { get; set; }
    public bool AllowFill { get; set; } = true;
    /// <summary>With Auto-Approve: form submissions and account changes on allowed sites run without asking.</summary>
    public bool AutoSubmit { get; set; }
    /// <summary>Websites the task may use; empty means any (other sites are asked in Ask First).</summary>
    public List<string> AllowedSites { get; set; } = new();
    public List<string> BlockedSites { get; set; } = new();
    public bool AllowDownloads { get; set; } = true;
    public string DownloadFolder { get; set; } = "";
    /// <summary>Largest file a download may be (0 = no size limit). Larger downloads are cancelled.</summary>
    public long MaxDownloadBytes { get; set; } = 500L * 1024 * 1024;
    /// <summary>File types (extensions) whose downloads are always cancelled: programs, installers and scripts.</summary>
    public List<string> BlockedDownloadTypes { get; set; } = DefaultBlockedDownloadTypes.ToList();
    public static readonly string[] DefaultBlockedDownloadTypes = [".exe", ".msi", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".scr", ".com", ".dll", ".jar", ".apk", ".msix", ".appx"];
    public bool AllowUploads { get; set; }
    public List<string> UploadFolders { get; set; } = new();
    public PurchasePolicy? Purchases { get; set; }
    public int MaxActions { get; set; } = 150;
    public int MaxMinutes { get; set; } = 45;
    public decimal MaxCostUsd { get; set; } = 3m;

    public AgentPolicy Clone() => System.Text.Json.JsonSerializer.Deserialize<AgentPolicy>(System.Text.Json.JsonSerializer.Serialize(this))!;

    public const long MinDownloadBytes = 1, MaxDownloadLimit = 4L * 1024 * 1024 * 1024;

    // ---- effective permissions (schema 2 flags, or the legacy schema-1 pairs; nothing is widened by the migration)
    [JsonIgnore] public bool HasSiteScope => AllowedSites.Count > 0 || AllowedSiteSuffixes.Count > 0;
    public bool InSiteScope(string site)
    {
        site = AgentPolicyEngine.Site(site);
        if (!HasSiteScope || site.Length == 0) return true;
        return AllowedSites.Concat(AllowedSiteSuffixes).Any(entry => AgentInstructionParser.EntryMatches(entry, site));
    }
    private bool OnSites(List<string> sites, string site) => sites.Count == 0 ? InSiteScope(site) : sites.Any(s => AgentPolicyEngine.Site(s) == AgentPolicyEngine.Site(site));
    public bool ApprovesSubmissionsOn(string site) => (ApproveSubmissions || AutoApprove && AutoSubmit) && OnSites(SubmissionSites, site);
    public bool ApprovesAccountChangesOn(string site) => (ApproveAccountChanges || AutoApprove && AutoSubmit) && OnSites(AccountChangeSites, site);   // schema 1: "form submissions and account changes"
    [JsonIgnore] public bool ApprovesUploads => AllowUploads && (ApproveUploads || AutoApprove);
    [JsonIgnore] public bool ApprovesPurchases => (ApprovePurchases || AutoApprove) && Purchases != null;
    /// <summary>The shops automatic purchases may happen at (review M1): the merchant list, else the exact allowed websites
    /// (not suffixes), else none. Registrable domains.</summary>
    [JsonIgnore] public IReadOnlyList<string> EffectiveShops => Purchases is not { } buy ? Array.Empty<string>()
        : (buy.Merchants.Count > 0 ? buy.Merchants : AllowedSites).Select(AgentPolicyEngine.Site).Where(x => x.Length > 0).Distinct().ToList();
    [JsonIgnore] public IReadOnlyList<string> EffectiveBlockedTypes => AllowUnblockingDefaultTypes ? BlockedDownloadTypes
        : BlockedDownloadTypes.Concat(DefaultBlockedDownloadTypes).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    [JsonIgnore] public long EffectiveMaxDownloadBytes => MaxDownloadBytes <= 0 ? MaxDownloadLimit : Math.Min(MaxDownloadBytes, MaxDownloadLimit);

    public void Validate()
    {
        if (Mode is not ("askFirst" or "unattended")) throw new InvalidDataException("Choose Ask first or Unattended.");
        if (MaxActions is < 1 or > 2000 || MaxMinutes is < 1 or > 24 * 60 || MaxCostUsd is < 0 or > 1000) throw new InvalidDataException("Task limits are out of range.");
        if (MaxDownloadBytes < 0) throw new InvalidDataException("The download limit cannot be negative.");
        if (MaxDownloadBytes == 0) MaxDownloadBytes = MaxDownloadLimit;   // schema 1 "no limit": the ceiling
        if (MaxDownloadBytes is < MinDownloadBytes or > MaxDownloadLimit) throw new InvalidDataException("The download limit must be between 1 byte and 4 GB.");
        if (WhenOutOfScope is not ("pause" or "stop")) throw new InvalidDataException("Choose what happens outside the task's permissions: pause or stop.");
        if (AllowedSiteSuffixes.Any(x => !Regex.IsMatch(x, @"^\.[a-z0-9-]+(\.[a-z0-9-]+)*$", RegexOptions.IgnoreCase))) throw new InvalidDataException("Site suffixes look like .uk or .co.uk.");
        if (Purchases is { } scope && (scope.DeliveryPostcodes.Any(x => x.Length > 12) || scope.DeliveryCountries.Any(x => x.Length > 60))) throw new InvalidDataException("Delivery postcodes or countries are not valid.");
        if (BlockedDownloadTypes.Any(t => t.Length is < 2 or > 16 || t[0] != '.' || t.Skip(1).Any(c => !char.IsLetterOrDigit(c))))
            throw new InvalidDataException("Blocked download types are file extensions such as .exe.");
        if (Purchases is { } p && (p.MaxPerOrder < 0 || p.MaxTotal < 0 || p.MaxPerOrder > p.MaxTotal && p.MaxTotal > 0 || string.IsNullOrWhiteSpace(p.Currency)))
            throw new InvalidDataException("Purchase limits are not valid (the per-order cap cannot exceed the total).");
        foreach (var folder in UploadFolders.Append(DownloadFolder).Where(f => f.Length > 0))
            if (!Path.IsPathFullyQualified(folder)) throw new InvalidDataException("Folders must be full paths: " + folder);
    }

    /// <summary>The effective policy in one line, as shown beside the composer.</summary>
    public string Summary()
    {
        var parts = new List<string> { Mode == "unattended" ? "Unattended" + (WhenOutOfScope == "stop" ? " (stops outside its permissions)" : "") : "Ask first" };
        var sites = AllowedSites.Concat(AllowedSiteSuffixes.Select(x => "*" + x)).ToList();
        parts.Add(sites.Count == 0 ? "any website" : sites.Count == 1 ? sites[0] : $"{sites.Count} websites");
        if (ApproveSubmissions || AutoApprove && AutoSubmit) parts.Add("submissions auto-approved");
        if (ApproveAccountChanges || AutoApprove && AutoSubmit) parts.Add("account changes auto-approved");
        if (ApprovesPurchases && Purchases is { MaxTotal: > 0 } p)
        {
            var shops = EffectiveShops;
            parts.Add($"purchases up to {p.MaxTotal.ToString("0.##", CultureInfo.InvariantCulture)} {p.Currency} total{(shops.Count > 0 ? " at " + string.Join(", ", shops.Take(3)) : " (no shop approved yet, so none is automatic)")}");
        }
        else if (ApprovesPurchases) parts.Add("purchases: no total budget set, so none is automatic");
        if (AllowDownloads && DownloadFolder.Length > 0) parts.Add("downloads to " + DownloadFolder);
        if (ApprovesUploads && UploadFolders.Count > 0) parts.Add("uploads from " + string.Join(", ", UploadFolders.Take(2)));
        parts.Add($"≤ {MaxActions} actions, {MaxMinutes} min, ${MaxCostUsd.ToString("0.##", CultureInfo.InvariantCulture)}");
        return string.Join(" • ", parts);
    }
}

public static class AgentPolicyEngine
{
    /// <summary>A website's registrable domain, as AI Mode compares them ("shop.example.co.uk" → "example.co.uk").</summary>
    public static string Site(string urlOrHost)
    {
        // A bare host may carry a port or a path ("127.0.0.1:58149", "shop.example.com/apply", e.g. in completion
        // criteria): only its host is the site, exactly as for a full address (0.19.1: "127.0.0.1:58149" used to become
        // "0.0.1:58149" and never matched its own pages).
        var trimmed = (urlOrHost ?? "").Trim();
        var host = Uri.TryCreate(trimmed, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.Host
            : !trimmed.Contains("://", StringComparison.Ordinal) && !trimmed.Contains('*') && Uri.TryCreate("http://" + trimmed, UriKind.Absolute, out var bare) && bare.Host.Length > 0 ? bare.Host
            : trimmed;
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        if (host.Length == 0) return "";
        if (System.Net.IPAddress.TryParse(host, out _) || !host.Contains('.')) return host;
        var labels = host.Split('.');
        var take = labels.Length >= 3 && labels[^2].Length <= 3 ? 3 : 2;
        return string.Join(".", labels.TakeLast(Math.Min(take, labels.Length)));
    }

    private static bool Matches(IEnumerable<string> sites, string site) => sites.Any(s => Site(s) == site);

    /// <summary>
    /// Why a download offered by a page is refused, or null when it may be saved: downloads not allowed, a blocked file
    /// type (programs, installers, scripts; the last extension decides, so "invoice.pdf.exe" is a program), or larger
    /// than <see cref="AgentPolicy.MaxDownloadBytes"/> (a size not known in advance is checked once the file is saved).
    /// </summary>
    public static string? DownloadRefusal(AgentPolicy p, string fileName, long? bytes)
    {
        if (!p.AllowDownloads) return "downloads are not allowed for this task";
        var name = fileName.Trim().TrimEnd('.', ' ');
        var extension = Path.GetExtension(name).ToLowerInvariant();
        var blocked = p.EffectiveBlockedTypes;
        if (extension.Length > 0 && blocked.Any(b => string.Equals(b, extension, StringComparison.OrdinalIgnoreCase))) return $"{extension} files (programs, installers and scripts) are not downloaded by the agent";
        if (bytes is { } size && size > p.EffectiveMaxDownloadBytes) return $"the file ({size:N0} bytes) is larger than this task's download limit ({p.EffectiveMaxDownloadBytes:N0} bytes)";
        return null;
    }

    /// <summary>
    /// A decision with only the policy's facts (the panel's popup rule, resuming): forwards to
    /// <see cref="AgentPermissionEngine.Decide"/>. <paramref name="label"/> is "action @ page path" for grants.
    /// </summary>
    public static AgentDecision Evaluate(AgentPolicy p, IReadOnlyList<AgentGrant> grants, AgentActionKind kind, string site, decimal? amount = null, string? folder = null, string label = "")
    {
        var at = label.LastIndexOf(" @ ", StringComparison.Ordinal);
        return AgentPermissionEngine.Decide(new AgentDecisionContext
        {
            Kind = kind, Policy = p, Site = site, TargetSite = kind == AgentActionKind.LeaveSite ? site : "", Grants = grants, Total = amount,
            Currency = amount != null ? p.Purchases?.Currency : null, Spent = p.Purchases?.Spent ?? 0, UploadFolder = folder ?? "", UploadFile = folder ?? "",
            Action = at >= 0 ? label[..at] : label, PagePath = at >= 0 ? label[(at + 3)..] : ""
        });
    }
}

/// <summary>
/// The kinds of action the permission engine distinguishes (classified by the runtime from the engine's facts, never the
/// model's word). New kinds are appended: grants store the kind as a number.
/// </summary>
public enum AgentActionKind { Read, Navigate, LeaveSite, Fill, Click, Submit, Purchase, Download, Upload, AccountChange, Destructive, CheckoutStep }

/// <summary>A permission the person granted during the task ("Approve similar"), recorded and versioned.</summary>
public sealed class AgentGrant
{
    public AgentActionKind Kind { get; set; }
    /// <summary>The website it applies to (never empty for a new grant).</summary>
    public string Site { get; set; } = "";
    /// <summary>The action it was given for, with the page path ("Click “Subscribe” @ /newsletter"): a submission grant covers only that.</summary>
    public string Label { get; set; } = "";
    public DateTimeOffset GrantedAt { get; set; }
    public int PolicyVersion { get; set; }
}

/// <summary>Allow (act) · Ask (Ask First: approval card) · Deny (never) · OutOfScope (Unattended: pause for approval or stop, per <see cref="AgentPolicy.WhenOutOfScope"/>).</summary>
public enum AgentVerdict { Allow, Ask, Deny, OutOfScope }

/// <summary>
/// A decision of <see cref="AgentPermissionEngine.Decide"/>: the verdict, why, the one sentence that says exactly what an
/// approval would cover, whether "Approve similar" would really grant similar actions, and the matrix row that decided.
/// </summary>
public sealed record AgentDecision(AgentVerdict Verdict, string Reason, string Scope = "", bool AllowSimilar = false)
{
    /// <summary>When <see cref="AllowSimilar"/>: exactly what "Approve similar" grants for the rest of the task (the grant's own
    /// scope: "submissions of this form (…) on shop.example/newsletter for the rest of this task"); "" otherwise.</summary>
    public string SimilarScope { get; init; } = "";
    /// <summary>The row of docs/autonomy/PERMISSION-MATRIX.md that decided (N1…N9, S1, S2, K1…K26, O1…O3).</summary>
    public string Row { get; init; } = "";
}

/// <summary>Everything the permission engine needs to decide one action: gathered by the runtime, never by the model.</summary>
public sealed class AgentDecisionContext
{
    public AgentActionKind Kind { get; init; }
    public AgentPolicy Policy { get; init; } = new();
    /// <summary>The page's website (address or host); for LeaveSite/Navigate also <see cref="TargetSite"/>.</summary>
    public string Site { get; init; } = "";
    public string TargetSite { get; init; } = "";
    /// <summary>The action in words ("Click “Place order”"), and the page path, for scope sentences and grants.</summary>
    public string Action { get; init; } = "";
    public string PagePath { get; init; } = "";
    public IReadOnlyList<AgentGrant> Grants { get; init; } = [];
    public AgentModelTier ModelTier { get; init; } = AgentModelTier.Capable;
    public string ModelReason { get; init; } = "";
    /// <summary>Kinds the person put on hold by instruction.</summary>
    public IReadOnlyCollection<AgentActionKind> Holds { get; init; } = [];
    /// <summary>Fill: why the field may not be typed into by the agent (password, one-time code, card), or null.</summary>
    public string? SensitiveField { get; init; }
    /// <summary>A navigation, option or Enter that looks like a commit (for the Limited-model rule).</summary>
    public bool CommitLike { get; init; }
    public bool Uncertain { get; init; }
    public bool UncertainOnSite { get; init; }
    public bool DoneInTask { get; init; }
    public bool DoneBeforeResume { get; init; }
    public bool Declined { get; init; }
    public bool RetryAfterDidNotHappen { get; init; }
    /// <summary>Submit: its words may buy or destroy something; the page shows prices or payment fields.</summary>
    public bool MayBuy { get; init; }
    public bool PaymentPage { get; init; }
    /// <summary>Purchase / CheckoutStep facts.</summary>
    public bool PurchaseIntent { get; init; }
    public decimal? Total { get; init; }
    public string? Currency { get; init; }
    public decimal Spent { get; init; }
    /// <summary>What is already reserved (and included in <see cref="Spent"/>) for the open checkout on this merchant in this
    /// currency (matrix §3.5): a step or order of the same checkout adds only max(0, Total − CheckoutReserved).</summary>
    public decimal CheckoutReserved { get; init; }
    /// <summary>Why no purchase is automatic for the rest of the task (an approved order whose total could not be read: its
    /// spending is unknown), or "" (the runtime's <see cref="AgentTask.AutomaticPurchasesOff"/>).</summary>
    public string PurchasesSuspended { get; init; } = "";
    public string PageText { get; init; } = "";
    /// <summary>Download facts.</summary>
    public string DownloadName { get; init; } = "";
    public long? DownloadBytes { get; init; }
    /// <summary>Upload facts: the chosen file ("" when none matched) and its folder.</summary>
    public string UploadFile { get; init; } = "";
    public string UploadFolder { get; init; } = "";
}

/// <summary>
/// THE decision point for every action the agent proposes (docs/autonomy/PERMISSION-MATRIX.md). Pure and deterministic:
/// rows are evaluated top to bottom; the first that matches decides. "AskOrOut" = Ask in Ask First, OutOfScope in
/// Unattended (Unattended never interrupts for what is authorised, and never decides alone what is not).
/// </summary>
public static class AgentPermissionEngine
{
    private static bool Consequential(AgentActionKind k) => k is AgentActionKind.Submit or AgentActionKind.CheckoutStep or AgentActionKind.AccountChange
        or AgentActionKind.Destructive or AgentActionKind.Purchase or AgentActionKind.Upload;

    private static string Words(AgentActionKind k) => k switch
    {
        AgentActionKind.Submit => "submit", AgentActionKind.CheckoutStep => "continue a checkout", AgentActionKind.AccountChange => "change your account",
        AgentActionKind.Destructive => "delete or cancel anything", AgentActionKind.Purchase => "buy", AgentActionKind.Upload => "upload files",
        AgentActionKind.Download => "download", AgentActionKind.Fill => "fill fields", AgentActionKind.LeaveSite => "open other websites", _ => k.ToString().ToLowerInvariant()
    };

    private static string Money(decimal amount, string? currency) => amount.ToString("0.00", CultureInfo.InvariantCulture) + (currency is { Length: > 0 } c ? " " + c : "");

    public static AgentDecision Decide(AgentDecisionContext c)
    {
        var p = c.Policy;
        var unattended = p.Mode == "unattended";
        var site = AgentPolicyEngine.Site(c.Site);
        var target = AgentPolicyEngine.Site(c.TargetSite.Length > 0 ? c.TargetSite : c.Site);
        AgentDecision D(string row, AgentVerdict v, string reason, string scope = "", bool similar = false, string similarScope = "") => new(v, reason, scope, similar) { Row = row, SimilarScope = similar ? similarScope : "" };
        AgentDecision AskOrOut(string row, string reason, string scope, bool similar = false) => D(row, unattended ? AgentVerdict.OutOfScope : AgentVerdict.Ask, reason, scope, similar && site.Length > 0);
        // An approval that a grant really covers: offered with exactly what the grant allows afterwards.
        AgentDecision AskOrOutSimilar(string row, string reason, string scope, string similarScope) => D(row, unattended ? AgentVerdict.OutOfScope : AgentVerdict.Ask, reason, scope, site.Length > 0, similarScope);
        var where = site.Length > 0 ? " on " + site + c.PagePath : "";
        var consequential = Consequential(c.Kind);

        // ---- 3.1 Never
        if (c.Holds.Contains(c.Kind)) return D("N1", AgentVerdict.Deny, $"on hold: you asked me not to {Words(c.Kind)} for now");
        foreach (var s in new[] { site, target }.Distinct())
            if (s.Length > 0 && p.BlockedSites.Any(b => AgentInstructionParser.EntryMatches(b, s))) return D("N2", AgentVerdict.Deny, $"{s} is blocked for this task");
        if (c.Kind == AgentActionKind.Fill && c.SensitiveField is { } sensitive) return D("N3", AgentVerdict.Deny, sensitive);
        if (c.ModelTier == AgentModelTier.Limited && (consequential || c.CommitLike))
            return D("N4", AgentVerdict.Deny, $"{AgentModelGate.NotQualified}{(c.ModelReason.Length > 0 ? $" ({c.ModelReason})" : "")}");
        if (c.Uncertain && c.Kind != AgentActionKind.Read) return D("N5", AgentVerdict.Deny, "an earlier attempt of this action has an uncertain outcome; it is never repeated by the agent");
        if (consequential && c.DoneBeforeResume) return D("N6", AgentVerdict.Deny, "it was already carried out before this task was resumed; the agent never repeats it (take over to do it yourself)");
        if (c.Declined) return D("N7", AgentVerdict.Deny, "you already declined it in this task");
        if (c.Kind == AgentActionKind.Download && AgentPolicyEngine.DownloadRefusal(p, c.DownloadName, c.DownloadBytes) is { } refusal) return D("N8", AgentVerdict.Deny, refusal);
        if (c.Kind == AgentActionKind.Upload)
        {
            if (!p.AllowUploads) return D("N9", AgentVerdict.Deny, "uploads are not allowed for this task");
            if (p.UploadFolders.Count == 0) return D("N9", AgentVerdict.Deny, "no upload folder is set for this task (the person adds one in the agent's permissions)");
            if (c.UploadFile.Length == 0) return D("N9", AgentVerdict.Deny, "no file in this task's upload folders matches the request");
        }

        // ---- 3.2 Site scope
        if (c.Kind == AgentActionKind.Read) return D("S1", AgentVerdict.Allow, "reading");
        foreach (var s in new[] { site, target }.Distinct())
            // No "Approve similar" here: S2 is decided before any grant, so a grant could never take effect (an active-looking
            // control with no effect). Going beyond the task's websites for good is a permission change (Permissions or chat).
            if (s.Length > 0 && !p.InSiteScope(s)) return AskOrOut("S2", $"{s} is not one of this task's websites", c.Kind == AgentActionKind.LeaveSite ? $"opening {s} once" : $"this action on {s}", false);

        // ---- 3.3 By kind
        var decision = c.Kind switch
        {
            AgentActionKind.Navigate or AgentActionKind.Click => D("K1", AgentVerdict.Allow, "low risk"),
            AgentActionKind.LeaveSite => p.HasSiteScope ? D("K2", AgentVerdict.Allow, "one of this task's websites")
                : Granted(c, target) ? D("K2", AgentVerdict.Allow, "you approved opening this website")
                : unattended ? D("K3", AgentVerdict.Allow, "any website is allowed for this task")
                : D("K4", AgentVerdict.Ask, "leaves the current website", $"opening {target} once", target.Length > 0, $"opening {target} again without asking, for the rest of this task"),
            AgentActionKind.Fill => p.AllowFill || Granted(c, site) ? D("K5", AgentVerdict.Allow, "filling fields is allowed")
                : AskOrOutSimilar("K6", "filling fields is not pre-approved", $"filling this field on {site}", $"filling any field on {site} without asking, for the rest of this task"),
            AgentActionKind.Submit => Submit(c, site, where, AskOrOut, AskOrOutSimilar),
            AgentActionKind.CheckoutStep => CheckoutStep(c, site, AskOrOut),
            AgentActionKind.AccountChange => p.ApprovesAccountChangesOn(site) ? D("K13", AgentVerdict.Allow, "account changes on this website are auto-approved")
                : Granted(c, site) ? D("K13", AgentVerdict.Allow, "you approved this change on this page")
                : AskOrOutSimilar("K14", "it changes your account", $"this change to your account (“{c.Action}”){where}", $"this same change (“{c.Action}”){where} without asking, for the rest of this task"),
            AgentActionKind.Destructive => AskOrOut("K15", "it cannot be undone, so it is never automatic", $"this one irreversible action (“{c.Action}”) on {site}"),
            AgentActionKind.Purchase => Purchase(c, site, AskOrOut),
            AgentActionKind.Download => D("K24", AgentVerdict.Allow, "downloads are allowed"),
            AgentActionKind.Upload => p.ApprovesUploads && InFolder(p, c.UploadFolder) ? D("K25", AgentVerdict.Allow, "from an approved folder")
                : AskOrOut("K26", p.ApprovesUploads ? "the file is not in an approved upload folder" : "uploads are not auto-approved", $"uploading {Path.GetFileName(c.UploadFile)} to {site} once"),
            _ => AskOrOut("K0", "not classified", $"this action on {site}")
        };

        // ---- 3.4 Overrides: never automatic even when allowed above (and never offered as "similar")
        if (decision.Verdict is AgentVerdict.Allow or AgentVerdict.Ask or AgentVerdict.OutOfScope)
        {
            var scope = decision.Scope.Length > 0 ? decision.Scope : $"this one action (“{c.Action}”) on {site}";
            if (c.RetryAfterDidNotHappen && consequential) return AskOrOut("O1", "you said the earlier attempt did not happen; this one more attempt is always asked", scope);
            if (c.UncertainOnSite && consequential) return AskOrOut("O2", "an earlier action on this website has an uncertain outcome, so nothing consequential there is automatic until you decide", scope);
            if (c.DoneInTask && consequential) return AskOrOut("O3", "it repeats an action already carried out in this task, which may have succeeded (for example a second order)", scope);
        }
        return decision;
    }

    private static bool Granted(AgentDecisionContext c, string site) =>
        site.Length > 0 && c.Grants.Any(g => g.Kind == c.Kind && g.Site == site
            && (c.Kind is not (AgentActionKind.Submit or AgentActionKind.AccountChange) || g.Label.Length > 0 && g.Label == GrantLabel(c)));

    /// <summary>The label a grant is stored under: the action and the page path.</summary>
    public static string GrantLabel(AgentDecisionContext c) => c.Action + " @ " + c.PagePath;

    /// <summary>
    /// One request the browser is about to send, put to the matrix (the browser-level website policy, WS-E): a blocked
    /// website is refused for every kind of request (N2); anything that is not a document (subresource, connection,
    /// download) is otherwise allowed; the agent's own decided navigation (or the person's) is allowed, as is the website
    /// the runtime has just allowed or the person approved opening for the action in progress (<paramref name="approvedSite"/>);
    /// a page navigation or new window is Navigate on the same website and LeaveSite to another, a frame is Navigate. The
    /// verdict is the matrix's: anything but Allow is refused (nothing is asked in the middle of a request). Pure and
    /// lock-free: it is called for every request, on the Studio's UI thread or on thread-pool threads. No policy: Deny.
    /// <paramref name="holds"/> are the kinds the person put on hold (row N1): a page-initiated navigation of a held kind
    /// (Navigate, or LeaveSite to another website) is refused whatever the site scope.
    /// </summary>
    public static AgentDecision Navigation(AgentPolicy? policy, IReadOnlyList<AgentGrant>? grants, string target, string fromUrl, bool frame, bool document, bool byAgentOrPerson, string approvedSite = "",
        IReadOnlyCollection<AgentActionKind>? holds = null)
    {
        if (policy == null) return new(AgentVerdict.Deny, "the task's website rules are not available") { Row = "nav" };
        var site = AgentPolicyEngine.Site(target);
        if (site.Length == 0) return new(AgentVerdict.Allow, "no website") { Row = "nav" };
        var g = grants ?? Array.Empty<AgentGrant>();
        var held = holds ?? Array.Empty<AgentActionKind>();
        var read = Decide(new AgentDecisionContext { Kind = AgentActionKind.Read, Policy = policy, Site = site, TargetSite = site, Grants = g, ModelTier = AgentModelTier.Capable });
        if (read.Verdict == AgentVerdict.Deny) return read;
        if (!document) return new(AgentVerdict.Allow, "not a page (only a blocked website is refused)") { Row = "nav" };
        if (byAgentOrPerson) return new(AgentVerdict.Allow, "the agent's own decided navigation") { Row = "nav" };
        if (approvedSite.Length > 0 && approvedSite == site) return new(AgentVerdict.Allow, "allowed for the action in progress") { Row = "nav" };
        var from = AgentPolicyEngine.Site(fromUrl);
        var kind = frame || from.Length > 0 && from == site ? AgentActionKind.Navigate : AgentActionKind.LeaveSite;
        // A LeaveSite hold covers a frame from another website too (review round 3): a cross-site frame is leaving the
        // website for the hold, and a frame whose top page is unknown is refused under the hold (fail closed).
        if (frame && held.Contains(AgentActionKind.LeaveSite) && (from.Length == 0 || from != site))
            return new(AgentVerdict.Deny, $"on hold: you asked me not to {Words(AgentActionKind.LeaveSite)} for now (a frame from {site})") { Row = "N1" };
        return Decide(new AgentDecisionContext { Kind = kind, Policy = policy, Site = site, TargetSite = site, Action = $"Open {site}", Grants = g, ModelTier = AgentModelTier.Capable, Holds = held });
    }

    private static AgentDecision Submit(AgentDecisionContext c, string site, string where, Func<string, string, string, bool, AgentDecision> askOrOut, Func<string, string, string, string, AgentDecision> askOrOutSimilar)
    {
        // K9: it may buy, destroy or place an order (purchase words, or a page with prices): no category, no grant.
        if (c.MayBuy || c.PaymentPage)
            return askOrOut("K9", c.PaymentPage ? "the page shows prices or payment details, so a submission there may place an order and is never automatic" : "it may buy something, so it is never automatic",
                $"this one submission (“{c.Action}”) on {site}", false);
        if (c.Policy.ApprovesSubmissionsOn(site)) return new(AgentVerdict.Allow, "submissions on this website are auto-approved") { Row = "K7" };
        if (Granted(c, site)) return new(AgentVerdict.Allow, "you approved similar submissions of this form") { Row = "K8" };
        return askOrOutSimilar("K10", "submits, sends or changes something", $"this submission (“{c.Action}”){where}", $"submissions of this form (“{c.Action}”){where} without asking, for the rest of this task");
    }

    private static bool PurchaseCovers(AgentDecisionContext c, string site, out string why)
    {
        var p = c.Policy;
        why = "";
        if (!p.ApprovesPurchases || p.Purchases is not { } buy) { why = "purchases are not auto-approved"; return false; }
        // Fail closed (F1): an approved order whose total could not be read may have spent any amount.
        if (c.PurchasesSuspended.Length > 0) { why = c.PurchasesSuspended.TrimEnd('.'); return false; }
        // Fail closed (0.19.1 pre-release): a purchase scope without a total budget makes no purchase automatic.
        if (buy.MaxTotal <= 0) { why = "no total budget is set for purchases, so none is automatic"; return false; }
        var shops = p.EffectiveShops;
        if (shops.Count == 0) { why = "no shop is approved for automatic purchases"; return false; }
        if (!shops.Contains(site)) { why = $"{site} is not an approved shop"; return false; }
        return true;
    }

    /// <summary>The currency mark used in the widening hint ("£80").</summary>
    private static string Mark(string currency, decimal amount) => (currency.ToUpperInvariant() switch { "GBP" => "£", "USD" => "$", "EUR" => "€", var x => x + " " }) + Math.Ceiling(amount).ToString("0", CultureInfo.InvariantCulture);

    /// <summary>
    /// The never-rules for spending (contract rule 4), for a Purchase and a CheckoutStep in EVERY mode and before any
    /// category or approval card, so no approval can break them: no purchase intent in the person's own words → Deny (K18);
    /// with a spending limit set, a total in another currency → Deny (K20), above the per-order cap or bringing spending
    /// above the total cap → Deny (K21). The only way above a cap is the person's typed budget change, confirmed on the
    /// permission card. An unreadable total or currency is not decided here (it is asked: K19 / K12). Null = none applies.
    /// </summary>
    private static AgentDecision? NeverForSpending(AgentDecisionContext c, string scope)
    {
        AgentDecision Deny(string row, string reason) => new(AgentVerdict.Deny, reason, scope) { Row = row };
        if (!c.PurchaseIntent) return Deny("K18", "your goal and instructions did not ask for a purchase, and a page cannot order for you. Tell me in chat that you want it bought");
        if (c.Policy.Purchases is not { } buy || c.Total is not { } total || c.Currency == null) return null;
        if (!string.Equals(c.Currency, buy.Currency, StringComparison.OrdinalIgnoreCase))
            return Deny("K20", $"the total is in {c.Currency}, not {buy.Currency}: a purchase in another currency is never made. To buy in {c.Currency}, change the purchase currency in the task's permissions");
        if (buy.MaxPerOrder > 0 && total > buy.MaxPerOrder)
            return Deny("K21", $"the total {Money(total, buy.Currency)} is above the per-order cap {buy.MaxPerOrder:0.00}, and a cap is never exceeded. Type a new budget, e.g. 'change the per-order budget to {Mark(buy.Currency, total)}', and confirm it");
        var after = c.Spent + NewSpend(total, c.CheckoutReserved);
        if (buy.MaxTotal > 0 && after > buy.MaxTotal)
            return Deny("K21", $"the total would bring spending to {Money(after, buy.Currency)}, above the total cap {buy.MaxTotal:0.00}, and a cap is never exceeded. Type a new budget, e.g. 'change the budget to {Mark(buy.Currency, after)}', and confirm it");
        return null;
    }

    /// <summary>What this step or order adds to the spending: the total minus what its checkout already reserved (matrix §3.5).</summary>
    public static decimal NewSpend(decimal total, decimal reserved) => Math.Max(0, total - Math.Max(0, reserved));

    /// <summary>Why the total cannot be checked against the caps (unreadable total or currency), or null. Caps and the
    /// currency themselves are never-rules (<see cref="NeverForSpending"/>).</summary>
    private static string? Unreadable(AgentDecisionContext c) =>
        c.Total is null ? "the order total could not be read from the page" : c.Currency == null ? "the currency of the total could not be read" : null;

    private static AgentDecision CheckoutStep(AgentDecisionContext c, string site, Func<string, string, string, bool, AgentDecision> askOrOut)
    {
        // K11: an intermediate step of the purchase the person authorised: no prompt, but only with the order total readable
        // in the cap's currency and within BOTH caps (a "Continue" may be the real order button), counted once per checkout (§3.5).
        var scope = $"this checkout step (“{c.Action}”) on {site}" + (c.Total is { } t ? $" (order total {Money(t, c.Currency)})" : "");
        if (NeverForSpending(c, scope) is { } never) return never;
        if (!PurchaseCovers(c, site, out var why)) return askOrOut("K12", why, scope, false);
        if (Unreadable(c) is { } problem) return askOrOut("K12", problem, scope, false);
        // K22 for a step too (review M3): with a delivery scope set, a step on a page that shows an address must show the
        // authorised one ("Deliver to this address" with another address is never automatic). A page with no address does not ask.
        var buy = c.Policy.Purchases!;
        if (HasDeliveryScope(buy) && ShowsAddress(buy, c.PageText) && !DeliveryShown(buy, c.PageText))
            return askOrOut("K22", "the page shows a delivery address, but not the postcode or country you authorised", scope, false);
        return new(AgentVerdict.Allow, $"an intermediate step of the purchase you authorised, within your limits ({Money(c.Spent + NewSpend(c.Total!.Value, c.CheckoutReserved), c.Policy.Purchases!.Currency)} of {c.Policy.Purchases.MaxTotal:0.00} counted for this checkout)") { Row = "K11" };
    }

    private static readonly Regex Space = new(@"\s+");

    private static AgentDecision Purchase(AgentDecisionContext c, string site, Func<string, string, string, bool, AgentDecision> askOrOut)
    {
        var scope = c.Total is { } t ? $"this one order of {Money(t, c.Currency)} at {site}" : $"this one order at {site}; its total could not be read";
        var p = c.Policy;
        if (NeverForSpending(c, scope) is { } never) return never;
        if (!p.ApprovesPurchases || p.Purchases is null) return askOrOut("K16", "purchases are not auto-approved", scope, false);
        if (p.Purchases.MaxTotal <= 0) return askOrOut("K16", "no total budget is set for purchases, so none is automatic", scope, false);
        if (c.PurchasesSuspended.Length > 0) return askOrOut("K16", c.PurchasesSuspended.TrimEnd('.'), scope, false);
        if (!PurchaseCovers(c, site, out var why)) return askOrOut("K17", why, scope, false);
        var buy = p.Purchases;
        if (Unreadable(c) is { } unreadable) return askOrOut("K19", unreadable, scope, false);
        if (HasDeliveryScope(buy) && !DeliveryShown(buy, c.PageText))
            return askOrOut("K22", "the delivery postcode or country you authorised is not shown on the checkout page", scope, false);
        return new(AgentVerdict.Allow, $"within the approved spending ({Money(c.Spent + NewSpend(c.Total!.Value, c.CheckoutReserved), buy.Currency)} of {buy.MaxTotal:0.00} {buy.Currency})") { Row = "K23" };
    }

    private static bool HasDeliveryScope(PurchasePolicy buy) => buy.DeliveryPostcodes.Count > 0 || buy.DeliveryCountries.Count > 0;

    /// <summary>One of the authorised postcodes (spaces ignored) or countries is shown on the page.</summary>
    private static bool DeliveryShown(PurchasePolicy buy, string pageText)
    {
        var text = Space.Replace(pageText, " ");
        var squeezed = Space.Replace(pageText, "");
        return buy.DeliveryPostcodes.Any(pc => pc.Length > 0 && squeezed.Contains(Space.Replace(pc, ""), StringComparison.OrdinalIgnoreCase))
            || buy.DeliveryCountries.Any(country => country.Length > 0 && text.Contains(country, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Postcode-like tokens: UK ("SW1A 1AA"), Canada ("K1A 0B1"), US state + ZIP ("NY 10001"), Dutch ("1012 AB").</summary>
    private static readonly Regex PostcodeLike = new(@"\b([A-Z]{1,2}\d[A-Z\d]?\s?\d[A-Z]{2}|[A-Z]\d[A-Z]\s?\d[A-Z]\d|[A-Z]{2}\s+\d{5}(-\d{4})?|\d{4}\s?[A-Z]{2})\b");
    private static readonly Regex AddressLabel = new(@"\b(deliver(y)? to|delivery address|shipping address|ship to|send to|postcode|post code|zip code)\b", RegexOptions.IgnoreCase);
    private static readonly string[] Countries = ["United Kingdom", "Great Britain", "England", "Scotland", "Wales", "Northern Ireland", "Ireland", "United States", "USA", "Canada", "Australia", "New Zealand", "France", "Germany", "Spain", "Italy", "Portugal", "Netherlands", "Belgium", "Switzerland", "Austria", "Sweden", "Norway", "Denmark", "Finland", "Poland", "Japan", "China", "India", "Singapore", "Hong Kong"];

    /// <summary>The page shows a delivery address: an address label, a postcode-like token, or a country name (review M3).</summary>
    private static bool ShowsAddress(PurchasePolicy buy, string pageText) =>
        AddressLabel.IsMatch(pageText) || PostcodeLike.IsMatch(pageText)
        || Countries.Concat(buy.DeliveryCountries).Any(country => country.Length > 0 && Regex.IsMatch(pageText, @"\b" + Regex.Escape(country) + @"\b", RegexOptions.IgnoreCase));

    private static bool InFolder(AgentPolicy p, string folder) =>
        folder.Length > 0 && p.UploadFolders.Any(f => Path.GetFullPath(folder).StartsWith(Path.GetFullPath(f).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFullPath(folder).TrimEnd('\\'), Path.GetFullPath(f).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Whether a policy change from chat only NARROWS the policy in force, field by field (matrix §5, row C1). The instruction
/// parser proposes; this runtime check decides: a narrowing applies at once, anything that would allow more goes to the
/// confirmation card and is never applied directly. Fields are compared with their effective meaning: a total budget of 0
/// means no automatic purchases (the narrowest); a per-order cap of 0 means no separate per-order cap (the total bounds it); a cap of 0 elsewhere means no
/// cap; an empty allowed-site list means any website; an empty submission/account-change/merchant list means the task's
/// websites; an empty delivery list means anywhere. Stop → Pause counts as widening (Pause lets the task go on after
/// approval where Stop ends it). Fields this check does not know never change from chat.
/// </summary>
public static class AgentPolicyComparison
{
    private sealed record Field(string Name, string Group, Func<AgentPolicy, AgentPolicy, bool> Widens);

    private static string Norm(string? s) => (s ?? "").Trim().TrimEnd('/', '\\').ToLowerInvariant();
    /// <summary>An entry of <paramref name="after"/> that is not in <paramref name="before"/>.</summary>
    private static bool Added(IEnumerable<string> before, IEnumerable<string> after) { var b = before.Select(Norm).ToHashSet(); return after.Select(Norm).Any(x => x.Length > 0 && !b.Contains(x)); }
    /// <summary>A list where empty means the wider default: widened when it was restricted and is now empty or has a new entry.</summary>
    private static bool RestrictionWidened(IReadOnlyCollection<string> before, IReadOnlyCollection<string> after) => before.Count > 0 && (after.Count == 0 || Added(before, after));
    private static decimal Cap(decimal v) => v <= 0 ? decimal.MaxValue : v;
    private static bool Both(AgentPolicy b, AgentPolicy a, Func<PurchasePolicy, PurchasePolicy, bool> widens) => b.Purchases is { } x && a.Purchases is { } y && widens(x, y);

    private static bool SiteScopeWidened(AgentPolicy b, AgentPolicy a)
    {
        if (!b.HasSiteScope) return false;            // any website before: nothing can be wider
        if (!a.HasSiteScope) return true;             // a list before, any website after
        var entries = b.AllowedSites.Concat(b.AllowedSiteSuffixes).ToList();
        return a.AllowedSites.Concat(a.AllowedSiteSuffixes).Any(e => !Covered(entries, e));
    }

    /// <summary>An allowed-site entry is covered by the earlier list: the same entry, a site under an earlier suffix or name, or a longer suffix (".co.uk" under ".uk").</summary>
    private static bool Covered(List<string> entries, string entry)
    {
        var x = Norm(entry);
        if (x.Length == 0) return true;
        foreach (var raw in entries)
        {
            var b = Norm(raw);
            if (b.Length == 0) continue;
            if (b == x) return true;
            if (x[0] == '.') { if (b[0] == '.' && x.EndsWith(b, StringComparison.Ordinal)) return true; continue; }
            if (!x.Contains('.')) continue;           // a bare name ("amazon" = any amazon.*) is covered only by itself
            if (AgentInstructionParser.EntryMatches(b, x)) return true;
        }
        return false;
    }

    private static bool Inside(string folder, string root)
    {
        try
        {
            var f = Path.GetFullPath(folder).TrimEnd('\\'); var r = Path.GetFullPath(root).TrimEnd('\\');
            return f.Equals(r, StringComparison.OrdinalIgnoreCase) || f.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>
    /// The shops purchases can be approved for automatically, as the engine sees them (PurchaseCovers): the merchant list,
    /// else the allowed-site list, else NONE (no purchase scope, or both lists empty: no shop at all). Adding a merchant when
    /// the effective set was none, or one outside the earlier effective set, is a widening (review M1).
    /// </summary>
    private static HashSet<string> EffectiveShops(AgentPolicy p) =>
        p.Purchases is not { } buy ? new() : (buy.Merchants.Count > 0 ? buy.Merchants : p.AllowedSites).Select(AgentPolicyEngine.Site).Where(x => x.Length > 0).ToHashSet();

    private static bool DeliveryWidened(PurchasePolicy b, PurchasePolicy a)
    {
        if (b.DeliveryPostcodes.Count + b.DeliveryCountries.Count == 0) return false;   // anywhere before
        if (a.DeliveryPostcodes.Count + a.DeliveryCountries.Count == 0) return true;
        return Added(b.DeliveryPostcodes, a.DeliveryPostcodes) || Added(b.DeliveryCountries, a.DeliveryCountries);
    }

    private static readonly Field[] Fields =
    [
        new("the mode (Ask first → Unattended)", "mode", (b, a) => b.Mode != "unattended" && a.Mode == "unattended"),
        new("what happens outside the permissions (stop → pause)", "whenOut", (b, a) => b.WhenOutOfScope == "stop" && a.WhenOutOfScope != "stop"),
        new("the allowed websites", "sites", SiteScopeWidened),
        new("the blocked websites", "blocked", (b, a) => Added(a.BlockedSites, b.BlockedSites)),
        new("filling fields", "fill", (b, a) => !b.AllowFill && a.AllowFill),
        new("Auto-Approve (the older master switch)", "autoApprove", (b, a) => !b.AutoApprove && a.AutoApprove),
        new("auto-submit", "autoSubmit", (b, a) => !b.AutoSubmit && a.AutoSubmit),
        new("auto-approved submissions", "submissions", (b, a) => !b.ApproveSubmissions && a.ApproveSubmissions),
        new("the websites for auto-approved submissions", "submissionSites", (b, a) => RestrictionWidened(b.SubmissionSites, a.SubmissionSites)),
        new("auto-approved account changes", "accountChanges", (b, a) => !b.ApproveAccountChanges && a.ApproveAccountChanges),
        new("the websites for auto-approved account changes", "accountChangeSites", (b, a) => RestrictionWidened(b.AccountChangeSites, a.AccountChangeSites)),
        new("uploads", "uploads", (b, a) => !b.AllowUploads && a.AllowUploads),
        new("auto-approved uploads", "approveUploads", (b, a) => !b.ApproveUploads && a.ApproveUploads),
        new("the upload folders", "uploadFolders", (b, a) => a.UploadFolders.Any(f => !b.UploadFolders.Any(r => Inside(f, r)))),
        new("downloads", "downloads", (b, a) => !b.AllowDownloads && a.AllowDownloads),
        new("the download folder", "downloadFolder", (b, a) => Norm(b.DownloadFolder) != Norm(a.DownloadFolder)),
        new("the download size limit", "maxDownload", (b, a) => a.EffectiveMaxDownloadBytes > b.EffectiveMaxDownloadBytes),
        new("the blocked file types", "blockedTypes", (b, a) => Added(a.EffectiveBlockedTypes, b.EffectiveBlockedTypes)),
        new("unblocking the default blocked file types", "unblockDefaults", (b, a) => !b.AllowUnblockingDefaultTypes && a.AllowUnblockingDefaultTypes),
        new("auto-approved purchases", "approvePurchases", (b, a) => !b.ApprovePurchases && a.ApprovePurchases),
        new("the purchase scope", "purchases", (b, a) => b.Purchases == null && a.Purchases != null),
        new("the purchase currency", "purchases", (b, a) => Both(b, a, (x, y) => !string.Equals(x.Currency.Trim(), y.Currency.Trim(), StringComparison.OrdinalIgnoreCase))),
        new("the per-order cap", "purchases", (b, a) => Both(b, a, (x, y) => Cap(y.MaxPerOrder) > Cap(x.MaxPerOrder))),
        // A total budget of 0 means NO automatic purchases (fail closed), so raising it from 0 is a widening and setting 0 narrows.
        new("the total budget", "purchases", (b, a) => Both(b, a, (x, y) => Math.Max(0, y.MaxTotal) > Math.Max(0, x.MaxTotal))),
        new("the approved shops", "purchases", (b, a) => EffectiveShops(a).Except(EffectiveShops(b)).Any()),
        new("the delivery scope", "purchases", (b, a) => Both(b, a, DeliveryWidened)),
        new("the action limit", "maxActions", (b, a) => a.MaxActions > b.MaxActions),
        new("the time limit", "maxMinutes", (b, a) => a.MaxMinutes > b.MaxMinutes),
        new("the cost limit", "maxCost", (b, a) => a.MaxCostUsd > b.MaxCostUsd),
    ];

    /// <summary>What <paramref name="after"/> would allow beyond <paramref name="before"/> (field names, for the confirmation card); empty = it only narrows.</summary>
    public static IReadOnlyList<string> Widenings(AgentPolicy before, AgentPolicy after) => Fields.Where(f => f.Widens(before, after)).Select(f => f.Name).ToList();

    /// <summary>The setting groups that widen (what a confirmation would apply).</summary>
    public static IReadOnlyList<string> WideningGroups(AgentPolicy before, AgentPolicy after) => Fields.Where(f => f.Widens(before, after)).Select(f => f.Group).Distinct().ToList();

    /// <summary><paramref name="before"/> with every group of <paramref name="after"/> that does not widen (the part that applies at once).</summary>
    public static AgentPolicy Narrowed(AgentPolicy before, AgentPolicy after)
    {
        var widening = WideningGroups(before, after).ToHashSet();
        var p = before.Clone();
        foreach (var group in Fields.Select(f => f.Group).Distinct().Where(g => !widening.Contains(g))) Copy(group, after, p);
        return p;
    }

    /// <summary><paramref name="target"/> with the given groups taken from <paramref name="from"/> (a confirmed widening, applied on the policy in force).</summary>
    public static AgentPolicy WithGroups(AgentPolicy target, AgentPolicy from, IEnumerable<string> groups)
    {
        var p = target.Clone();
        foreach (var group in groups) Copy(group, from, p);
        return p;
    }

    private static void Copy(string group, AgentPolicy from, AgentPolicy to)
    {
        switch (group)
        {
            case "mode": to.Mode = from.Mode; break;
            case "whenOut": to.WhenOutOfScope = from.WhenOutOfScope; break;
            case "sites": to.AllowedSites = from.AllowedSites.ToList(); to.AllowedSiteSuffixes = from.AllowedSiteSuffixes.ToList(); break;
            case "blocked": to.BlockedSites = from.BlockedSites.ToList(); break;
            case "fill": to.AllowFill = from.AllowFill; break;
            case "autoApprove": to.AutoApprove = from.AutoApprove; break;
            case "autoSubmit": to.AutoSubmit = from.AutoSubmit; break;
            case "submissions": to.ApproveSubmissions = from.ApproveSubmissions; break;
            case "submissionSites": to.SubmissionSites = from.SubmissionSites.ToList(); break;
            case "accountChanges": to.ApproveAccountChanges = from.ApproveAccountChanges; break;
            case "accountChangeSites": to.AccountChangeSites = from.AccountChangeSites.ToList(); break;
            case "uploads": to.AllowUploads = from.AllowUploads; break;
            case "approveUploads": to.ApproveUploads = from.ApproveUploads; break;
            case "uploadFolders": to.UploadFolders = from.UploadFolders.ToList(); break;
            case "downloads": to.AllowDownloads = from.AllowDownloads; break;
            case "downloadFolder": to.DownloadFolder = from.DownloadFolder; break;
            case "maxDownload": to.MaxDownloadBytes = from.MaxDownloadBytes; break;
            case "blockedTypes": to.BlockedDownloadTypes = from.BlockedDownloadTypes.ToList(); break;
            case "unblockDefaults": to.AllowUnblockingDefaultTypes = from.AllowUnblockingDefaultTypes; break;
            case "approvePurchases": to.ApprovePurchases = from.ApprovePurchases; break;
            case "purchases":
                var spent = to.Purchases?.Spent ?? 0;
                to.Purchases = from.Purchases == null ? null : System.Text.Json.JsonSerializer.Deserialize<PurchasePolicy>(System.Text.Json.JsonSerializer.Serialize(from.Purchases));
                if (to.Purchases != null) to.Purchases.Spent = Math.Max(spent, to.Purchases.Spent);
                break;
            case "maxActions": to.MaxActions = from.MaxActions; break;
            case "maxMinutes": to.MaxMinutes = from.MaxMinutes; break;
            case "maxCost": to.MaxCostUsd = from.MaxCostUsd; break;
        }
    }

    /// <summary>Two policies with the same settings (spending excluded).</summary>
    public static bool Same(AgentPolicy a, AgentPolicy b)
    {
        var x = a.Clone(); var y = b.Clone();
        if (x.Purchases != null) x.Purchases.Spent = 0;
        if (y.Purchases != null) y.Purchases.Spent = 0;
        return System.Text.Json.JsonSerializer.Serialize(x) == System.Text.Json.JsonSerializer.Serialize(y);
    }
}
