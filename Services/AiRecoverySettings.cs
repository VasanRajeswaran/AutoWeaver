namespace AutoWeaver.Services;

/// <summary>AI Recovery Mode for one scheduled workflow (part of its schedule; off by default).</summary>
public sealed class AiRecoverySettings
{
    public bool Enabled { get; set; }
    /// <summary>Empty: the default AI Completion Agent.</summary>
    public string AgentId { get; set; } = "";
    /// <summary>"Additional instructions for AI Recovery": what the site and workflow are about. Never overrides the rules.</summary>
    public string Instructions { get; set; } = "";
    /// <summary>click, fill, select, check, scroll, key, wait. Fill can be removed to keep the AI from typing anything.</summary>
    public List<string> AllowedActions { get; set; } = ["click", "fill", "select", "check", "scroll", "key", "wait"];
    public int MaxIncidentsPerRun { get; set; } = 5;
    public int MaxActionsPerIncident { get; set; } = 8;
    public int MaxSecondsPerIncident { get; set; } = 180;
    public bool SendScreenshots { get; set; } = true;
    /// <summary>Workflow variables whose values the AI may see (names of others are never sent either).</summary>
    public List<string> SharedVariables { get; set; } = new();
    /// <summary>Regions never sent (CSS selectors): left out of the element list and painted over in screenshots.</summary>
    public List<string> ExcludeSelectors { get; set; } = new();
    /// <summary>Other websites the AI may move to during recovery (origins such as https://login.example.com).</summary>
    public List<string> ExtraOrigins { get; set; } = new();
    /// <summary>
    /// Controls that look irreversible or legally significant (delete, agree to terms, submit an application) need a
    /// person. Scheduled runs have nobody to ask, so recovery stops there unless this is switched on. Payments are
    /// never made by AI Recovery, even with this on.
    /// </summary>
    public bool AllowHighImpactActions { get; set; }
    /// <summary>
    /// suggest: every AI action waits for the owner's approval. safe (default): routine actions run; irreversible or
    /// legally significant ones stop the run. supervised: routine actions run; those wait for the owner's approval.
    /// advanced: those run too, within the permissions and limits. Payments are never made at any level.
    /// </summary>
    public string Autonomy { get; set; } = "safe";
    /// <summary>How long a run waits for an approval or an answer before treating silence as "not approved".</summary>
    public int ApprovalWaitMinutes { get; set; } = 15;
    public string EffectiveAutonomy => AllowHighImpactActions && Autonomy == "safe" ? "advanced" : Autonomy;
    /// <summary>fail (the run fails with the AI's reason, as without AI) or skip (skip only the failed step and go on).</summary>
    public string WhenUnrecovered { get; set; } = "fail";
}
