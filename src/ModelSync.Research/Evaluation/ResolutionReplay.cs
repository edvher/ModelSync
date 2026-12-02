using ModelSync.Research.Analysis;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;
using ModelSync.Research.Validation;

namespace ModelSync.Research.Evaluation;

/// <summary>One stored run, recomposed under another profile treatment — or the reason why it could not be.</summary>
/// <param name="Status">REPLAYED or UNAVAILABLE.</param>
/// <param name="StoredIntroduced">Introduced structural violations the stored run reported.</param>
/// <param name="TransactionStatus">READY, BLOCKED, REJECTED or PROFILE_REJECTED under the replayed treatment.</param>
/// <param name="DecisionsNoLongerAdmissible">Stored side choices whose plan is not feasible under the replayed treatment.</param>
public sealed record ReplayedResolution(
    string RunId, string CaseId, string Method, int Repetition, string Status, string? Reason,
    string StoredStatus, int StoredIntroduced,
    string? TransactionStatus, bool Published, IReadOnlyList<string> IntroducedViolations,
    IReadOnlyList<RepairStep> Repairs, IReadOnlyList<UnrepairedViolation> Unrepaired, int DecisionsNoLongerAdmissible,
    int? PreservationChecked, int? PreservationHeld, IReadOnlyList<string> PreservationFailures, bool? Converged);

/// <summary>
/// Resolution-only replay: takes the findings and the side choices a stored run actually made
/// and composes them again under a chosen profile treatment. No provider is called and nothing
/// about detection changes — the same findings, the same groups, the same decisions — so the
/// difference between two treatments is the treatment.
///
/// A run is replayed only when its case and oracle are the ones it was run on and the decision
/// groups rebuilt from the stored findings are the groups the stored decisions name. Every
/// stored decision passes the host gate again: a side whose plan is not feasible under the
/// replayed treatment is not silently replaced, it blocks, and is counted.
/// </summary>
public static class ResolutionReplay
{
    public const string Replayed = "REPLAYED";
    public const string Unavailable = "UNAVAILABLE";

    public static IReadOnlyList<ReplayedResolution> Replay(IReadOnlyList<RunRecord> runs, Func<string, CaseDefinition?> findCase, ProfileOptions profile)
    {
        var policy = new SelectionPolicy();
        var result = new List<ReplayedResolution>();
        foreach (var run in runs)
        {
            ReplayedResolution Skip(string reason) => new(run.RunId, run.CaseId, run.Method, run.Repetition, Unavailable, reason,
                run.Status, run.StructuralIntroducedViolations?.Count ?? 0, null, false, Array.Empty<string>(),
                Array.Empty<RepairStep>(), Array.Empty<UnrepairedViolation>(), 0, null, null, Array.Empty<string>(), null);

            if (run.Method == BenchmarkRunner.DeterministicMethod)
            {
                result.Add(Skip("the deterministic baseline is the native update; it has no plans to recompose"));
                continue;
            }

            if (run.Execution != ExecutionStatuses.Complete)
            {
                result.Add(Skip($"the stored run did not merge ({run.Execution})"));
                continue;
            }

            var definition = findCase(run.CaseId);
            if (definition is null || run.CaseHashV2 != definition.Case.ContentHashV2 || run.OracleHash != definition.Oracle.Hash)
            {
                result.Add(Skip(definition is null ? "the case is not available here" : "case or oracle changed since the run"));
                continue;
            }

            var runtime = CaseRuntime.Materialize(definition.Case);
            var frozen = runtime.Freeze();
            var groups = GroupBuilder.Build(frozen, run.Findings);
            if (!groups.Select(g => g.Id).OrderBy(i => i, StringComparer.Ordinal)
                    .SequenceEqual(run.Decisions.Select(d => d.GroupId).OrderBy(i => i, StringComparer.Ordinal), StringComparer.Ordinal))
            {
                result.Add(Skip("the decision groups rebuilt from the stored findings are not the groups the stored decisions name"));
                continue;
            }

            var plans = PlanGenerator.EnumerateAll(frozen, groups, profile, policy);
            var stored = run.Decisions.ToDictionary(d => d.GroupId, StringComparer.Ordinal);
            var decisions = new List<DecisionRecord>();
            var inadmissible = 0;
            foreach (var group in groups)
            {
                var earlier = stored[group.Id];
                if (!DecisionStatuses.AllowsMerge(earlier.Status) || earlier.Decision is null)
                {
                    decisions.Add(earlier);
                    continue;
                }

                var gated = Reconciler.GateExternalDecision(frozen, group, plans[group.Id], earlier.Decision, "Replayed from the stored run.");
                if (!DecisionStatuses.AllowsMerge(gated.Status))
                {
                    inadmissible++;
                }

                decisions.Add(gated);
            }

            var reconciler = new Reconciler(new CallLedger(new MockProvider()), new ReconcilerOptions { Profile = profile, Policy = policy });
            var transaction = reconciler.Compose(frozen, groups, decisions);
            var apply = Reconciler.Apply(runtime.Service, frozen, transaction);
            var published = apply.Published || apply.Status == "UP_TO_DATE";

            IReadOnlyList<string> introduced = Array.Empty<string>();
            int? held = null, checkedCount = null;
            IReadOnlyList<string> failures = Array.Empty<string>();
            bool? converged = null;
            if (published)
            {
                var final = runtime.Service.GetModel(CaseRuntime.LeftWorkspace);
                introduced = UmlProfileValidator.Compare(frozen.Base, final, policy).Introduced;
                converged = runtime.Synchronize().Logical.Values.Distinct().Count() == 1;
                failures = definition.Oracle.Preserve.Where(a => !AssertionEvaluator.Holds(a, final, policy)).Select(a => a.Description).ToList();
                checkedCount = definition.Oracle.Preserve.Count;
                held = checkedCount - failures.Count;
            }

            result.Add(new ReplayedResolution(run.RunId, run.CaseId, run.Method, run.Repetition, Replayed, null,
                run.Status, run.StructuralIntroducedViolations?.Count ?? 0, transaction.Status, published, introduced,
                transaction.Repairs, transaction.Unrepaired, inadmissible, checkedCount, held, failures, converged));
        }

        return result;
    }
}
