using System.Collections.Immutable;

namespace AutoWeaver.Services.Recipes;

// Shared decision contract. Deliberately not connected to either action executor until the
// persistence, snapshot adapters and continuation journal pass the integration gates.
internal readonly record struct RecipeCheckpointId(string Recipe, string Revision, string Checkpoint);
internal enum RecipeFailureKind { TargetMissing, PageMismatch, TargetAmbiguous, Loading, Transport, Authentication, Permission, Browser, ApiInput, Cancelled, Unknown }
internal enum RecipeDecisionKind { Disabled, NotApplicable, StaleSnapshot, NoMatch, Ambiguous, Matched }

internal sealed record RecipeCandidate(
    RecipeCheckpointId Id, string Origin, string Context, long RevisionSequence,
    bool Latest, bool Enabled, string PageSignature);

/// <summary>Read-only adapter results. A page resemblance and a safe continuation are separate proofs.</summary>
internal sealed record RecipeEvidence(
    RecipeCheckpointId Id, string SnapshotId, string PageSignature,
    bool TargetUnique, bool PrerequisitesVerified, bool PriorActionsReconciled,
    bool CouldRepeatEffect, bool NextActionCompatible);

internal sealed record RecipeSnapshot(string Id, string Origin, string Context, string PageSignature, bool Stable);
internal sealed record RecipeDecision(RecipeDecisionKind Kind, RecipeCheckpointId? Selected, bool Historical,
    ImmutableArray<string> Reasons, int Considered);

/// <summary>
/// An immutable index over one run's committed revision manifest. No mutable Workflow objects,
/// page input values or network configuration are held here. Origin and frame context prefilter
/// candidate discovery; browser probes belong to the engine adapter, not this policy.
/// </summary>
internal sealed class RecipeDecisionPolicy
{
    private readonly ImmutableDictionary<(string Origin, string Context), ImmutableArray<RecipeCandidate>> _index;

    internal RecipeDecisionPolicy(IEnumerable<RecipeCandidate> candidates)
    {
        var frozen = candidates.ToImmutableArray();
        if (frozen.Any(c => string.IsNullOrWhiteSpace(c.Id.Recipe) || string.IsNullOrWhiteSpace(c.Id.Revision)
            || string.IsNullOrWhiteSpace(c.Id.Checkpoint) || string.IsNullOrWhiteSpace(c.Origin)
            || string.IsNullOrWhiteSpace(c.Context) || string.IsNullOrWhiteSpace(c.PageSignature)
            || c.RevisionSequence < 1))
            throw new ArgumentException("A recipe manifest contains incomplete checkpoint identity or evidence.");
        if (frozen.Select(c => c.Id).Distinct().Count() != frozen.Length)
            throw new ArgumentException("A recipe manifest contains duplicate checkpoints.");
        foreach (var recipe in frozen.GroupBy(c => c.Id.Recipe))
        {
            var revisions = recipe.GroupBy(c => c.Id.Revision).ToArray();
            if (revisions.Any(r => r.Select(c => (c.RevisionSequence, c.Latest, c.Enabled)).Distinct().Count() != 1)
                || revisions.Select(r => r.First().RevisionSequence).Distinct().Count() != revisions.Length
                || revisions.Count(r => r.First().Latest) != 1
                || revisions.Single(r => r.First().Latest).First().RevisionSequence != revisions.Max(r => r.First().RevisionSequence)
                || recipe.Select(c => c.Enabled).Distinct().Count() != 1)
                throw new ArgumentException("A recipe manifest must pin one latest revision and consistent recipe metadata.");
        }
        _index = frozen.GroupBy(c => (c.Origin, c.Context)).ToImmutableDictionary(g => g.Key,
            g => g.OrderBy(c => c.Id.Recipe, StringComparer.Ordinal)
                .ThenByDescending(c => c.RevisionSequence).ThenBy(c => c.Id.Checkpoint, StringComparer.Ordinal).ToImmutableArray());
    }

    internal ImmutableArray<RecipeCandidate> Candidates(RecipeSnapshot page, bool historical) =>
        _index.TryGetValue((page.Origin, page.Context), out var rows)
            ? rows.Where(c => c.Enabled && c.Latest != historical).ToImmutableArray() : [];

    internal RecipeDecision Decide(bool enabled, bool includeHistory, RecipeFailureKind failure,
        bool actionMayHaveOccurred, RecipeSnapshot page, IEnumerable<RecipeEvidence> evidence)
    {
        RecipeDecision Result(RecipeDecisionKind kind, string reason) => new(kind, null, false, [reason], 0);
        if (!enabled) return Result(RecipeDecisionKind.Disabled, "Recipe matching is disabled.");
        if (actionMayHaveOccurred || failure is not (RecipeFailureKind.TargetMissing or RecipeFailureKind.PageMismatch or RecipeFailureKind.TargetAmbiguous))
            return Result(RecipeDecisionKind.NotApplicable, "The failure does not establish an unperformed page or target mismatch.");
        if (!page.Stable || string.IsNullOrWhiteSpace(page.Id) || string.IsNullOrWhiteSpace(page.PageSignature))
            return Result(RecipeDecisionKind.StaleSnapshot, "No stable, identifiable page snapshot is available.");

        var observations = evidence.ToArray();
        // Duplicate or old results cannot overwrite a stronger/newer probe via dictionary ordering.
        if (observations.Any(e => e.SnapshotId != page.Id) || observations.Select(e => e.Id).Distinct().Count() != observations.Length)
            return Result(RecipeDecisionKind.StaleSnapshot, "Candidate probes are duplicated or belong to another snapshot.");
        var byId = observations.ToDictionary(e => e.Id);
        var reasons = ImmutableArray.CreateBuilder<string>();
        var considered = 0;

        RecipeDecision Evaluate(bool historical)
        {
            var accepted = new List<RecipeCandidate>();
            foreach (var candidate in Candidates(page, historical))
            {
                considered++;
                string? rejection = candidate.PageSignature != page.PageSignature ? "page signature differs"
                    : !byId.TryGetValue(candidate.Id, out var proof) ? "no continuation evidence"
                    : proof.PageSignature != page.PageSignature ? "probe page signature differs"
                    : !proof.TargetUnique ? "target is missing or ambiguous"
                    : !proof.PrerequisitesVerified ? "required state or variables are unverified"
                    : !proof.PriorActionsReconciled ? "earlier page actions are unreconciled"
                    : proof.CouldRepeatEffect ? "continuation could repeat a side effect"
                    : !proof.NextActionCompatible ? "next action is incompatible" : null;
                reasons.Add($"{candidate.Id.Recipe}/{candidate.Id.Revision}/{candidate.Id.Checkpoint}: {rejection ?? "eligible"}.");
                if (rejection == null) accepted.Add(candidate);
            }
            // Even an exact page match can name two different entry actions. Creation order and
            // revision recency cannot prove which is safe. Adapters must disambiguate read-only.
            return accepted.Count switch
            {
                0 => new(RecipeDecisionKind.NoMatch, null, false, reasons.ToImmutable(), considered),
                1 => new(RecipeDecisionKind.Matched, accepted[0].Id, historical, reasons.ToImmutable(), considered),
                _ => new(RecipeDecisionKind.Ambiguous, null, false, reasons.ToImmutable(), considered)
            };
        }
        var latest = Evaluate(false);
        return latest.Kind == RecipeDecisionKind.NoMatch && includeHistory ? Evaluate(true) : latest;
    }
}

/// <summary>Matching does not advance progress. Only the executor's journal can do so.</summary>
internal sealed class RecipeAttemptBudget(int maximumAttempts, TimeSpan maximumDuration)
{
    private readonly HashSet<(RecipeCheckpointId, string, long)> _attempted = [];
    private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
    private long _progress;

    internal bool TryAttempt(RecipeCheckpointId checkpoint, string stablePageSignature, long journalProgress)
    {
        if (maximumAttempts < 1 || maximumDuration <= TimeSpan.Zero || string.IsNullOrWhiteSpace(stablePageSignature)
            || journalProgress < _progress || _attempted.Count >= maximumAttempts
            || System.Diagnostics.Stopwatch.GetElapsedTime(_started) >= maximumDuration) return false;
        _progress = journalProgress;
        return _attempted.Add((checkpoint, stablePageSignature, journalProgress));
    }
}
