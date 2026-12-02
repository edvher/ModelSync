using ModelSync.Core;
using ModelSync.Research.Analysis;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Evaluation;

/// <summary>One decision of the resolution-only study.</summary>
public sealed record StudyDecision(string GroupId, string Kind, string Status, string? Decision, string? ReasonCode, bool Fallback);

/// <summary>One case under one decision strategy in the resolution-only study.</summary>
/// <param name="GroupSource">Always <c>ORACLE_DERIVED</c>: the groups come from the oracle, not from a detector.</param>
/// <param name="RequirementsHeld">Executable requirements that hold on the published model; null when nothing was published.</param>
/// <param name="IntroducedViolations">Profile violations the merge introduced; null when nothing was published.</param>
/// <param name="AllowedDecisions">Decided conflicts whose side the oracle allows.</param>
/// <param name="DecidedConflicts">Expected conflicts that got a LEFT or RIGHT decision.</param>
public sealed record ResolutionRecord(
    string CaseId,
    string CaseHash,
    string Strategy,
    string GroupSource,
    string ProfileGate,
    string RepairPolicy,
    int Groups,
    int MandatoryGroups,
    IReadOnlyList<StudyDecision> Decisions,
    string TransactionStatus,
    bool Published,
    bool? Converged,
    int Requirements,
    int? RequirementsHeld,
    int? IntroducedViolations,
    int? PreservationHeld,
    int? PreservationFailed,
    int ExpectedConflicts,
    int DecidedConflicts,
    int AllowedDecisions,
    int Abstained,
    int MandatoryAbstentions,
    IReadOnlyList<string> Issues);

/// <summary>
/// The resolution-only study (spec v3 §G3): every decision strategy gets the same groups and the
/// same host-enumerated plans, so that strategies differ in nothing but the decision.
///
/// <para>The groups are built from the native conflicts and from the <b>oracle's</b> conflicts —
/// labelled <c>ORACLE_DERIVED</c>. That makes the study a controlled comparison of decisions and
/// nothing else: none of these groups counts as detected, and none of its figures is an
/// end-to-end result. An end-to-end run never receives oracle-derived candidates.</para>
/// </summary>
public static class ResolutionStudy
{
    public const string GroupSource = "ORACLE_DERIVED";

    public static async Task<ResolutionRecord> RunAsync(
        CaseDefinition definition, string strategy, int seed, ProfileOptions profile, SelectionPolicy? policy = null,
        CancellationToken cancellationToken = default)
    {
        policy ??= new SelectionPolicy();
        var runtime = CaseRuntime.Materialize(definition.Case);
        var frozen = runtime.Freeze();

        // Oracle-derived semantic findings; native conflicts become mandatory groups by themselves.
        var findings = definition.Oracle.Conflicts.Where(c => c.Kind != "SYNTACTIC").Select(c => new Finding(
            "oracle-" + c.Id, GroupSource, c.Kind, c.Type ?? Lexicon.Unknown, c.Left, c.Right, c.Elements,
            "Oracle-derived group of the resolution-only study; not a detection.", c.Left, c.Right)).ToList();
        var groups = GroupBuilder.Build(frozen, findings);
        var plans = PlanGenerator.EnumerateAll(frozen, groups, profile, policy);

        var reconciler = new Reconciler(new CallLedger(new StrategyProvider(strategy, seed)), new ReconcilerOptions
        {
            Requirements = definition.Case.Requirements, Checks = definition.Case.Checks, Profile = profile, Policy = policy,
            DecisionProtocol = DecisionProtocols.V2
        });
        var decisions = await reconciler.DecideAsync(frozen, groups, plans, cancellationToken).ConfigureAwait(false);
        var transaction = reconciler.Compose(frozen, groups, decisions);
        var apply = Reconciler.Apply(runtime.Service, frozen, transaction);
        var published = apply.Published || apply.Status == "UP_TO_DATE";

        bool? converged = null;
        int? held = null, failed = null, requirementsHeld = null, introduced = null;
        if (published)
        {
            var final = runtime.Service.GetModel(CaseRuntime.LeftWorkspace);
            introduced = Validation.UmlProfileValidator.Compare(frozen.Base, final, policy).Introduced.Count;
            requirementsHeld = definition.Case.Checks.Count(c => c.Holds(final, policy));
            held = definition.Oracle.Preserve.Count(p => AssertionEvaluator.Holds(p, final, policy));
            failed = definition.Oracle.Preserve.Count - held;
            converged = runtime.Synchronize().Logical.Values.Distinct().Count() == 1;
        }

        var byGroup = decisions.ToDictionary(d => d.GroupId, StringComparer.Ordinal);
        int decided = 0, allowed = 0;
        foreach (var conflict in definition.Oracle.Conflicts)
        {
            var group = groups.FirstOrDefault(g => conflict.ToEvidence().EvidenceSets().Any(set =>
                set.Left.All(g.LeftOperationIds.Contains) && set.Right.All(g.RightOperationIds.Contains)));
            var decision = group is null ? null : byGroup.GetValueOrDefault(group.Id);
            if (decision is { Status: DecisionStatuses.Accepted, Decision: not null })
            {
                decided++;
                if (definition.Oracle.AllowedOutcomes.First(o => o.ConflictId == conflict.Id).AllowedSides.Contains(decision.Decision))
                {
                    allowed++;
                }
            }
        }

        return new ResolutionRecord(
            definition.Case.Id, definition.Case.ContentHashV2, strategy, GroupSource, profile.Gate.ToString(), profile.Repair.ToString(),
            groups.Count, groups.Count(g => g.IsMandatory),
            decisions.Select(d => new StudyDecision(d.GroupId, d.Kind, d.Status, d.Decision, d.ReasonCode,
                d.ReasonCode == ReasonCodes.NoPreference && d.Decision is "LEFT" or "RIGHT")).ToList(),
            transaction.Status, published, converged, definition.Case.Checks.Count, requirementsHeld, introduced, held, failed,
            definition.Oracle.Conflicts.Count, decided, allowed,
            decisions.Count(d => d.Status == DecisionStatuses.SemanticAbstain),
            decisions.Count(d => d.Decision == "ABSTAIN" && groups.First(g => g.Id == d.GroupId).IsMandatory && d.AllowsMerge),
            transaction.Issues);
    }
}

/// <summary>
/// Cases with executable requirements (spec v3 §E3): a rule decides for LEFT, for RIGHT, for
/// neither, or does not separate the sides; plus a benign pair. Self-authored, synthetic.
/// </summary>
public static class RequirementCases
{
    public static IReadOnlyList<CaseDefinition> All()
    {
        var cases = new List<CaseDefinition>();

        CaseBuilder Voltage(string id, string title, string left, string right)
        {
            var b = SyntheticCaseLibrary.Start(id, "REQUIREMENT", title,
                $"Both sides set the motor's rated voltage: left {left}, right {right}.", CaseProvenance.SyntheticControl);
            b.Base.Set("motor", "ratedVoltage", "12");
            b.Left.Set("motor", "ratedVoltage", left);
            b.Right.Set("motor", "ratedVoltage", right);
            b.ExpectedMandatoryGroups = 1;
            return b;
        }

        var leftOnly = Voltage("req-left-only", "A requirement only the left value meets", "48", "24");
        leftOnly.Check(new RequirementCheck("R-voltage", "The motor's rated voltage is 48.", "PROPERTY_EQUALS", "motor", "ratedVoltage", "48"));
        leftOnly.Expect("truth-voltage", "SYNTACTIC", "CONTRADICTING_CHANGE", new[] { "L-0001" }, new[] { "R-0001" }, new[] { "motor" },
            allowedSides: new[] { "LEFT" }, verifiable: true);
        leftOnly.Constraint(new OracleAssertion("PROPERTY_EQUALS", "the rated voltage is 48", "motor", "ratedVoltage", "48", "truth-voltage"));
        cases.Add(leftOnly.Build());

        var rightOnly = Voltage("req-right-only", "A requirement only the right value meets", "24", "48");
        rightOnly.Check(new RequirementCheck("R-voltage", "The motor's rated voltage is 48.", "PROPERTY_EQUALS", "motor", "ratedVoltage", "48"));
        rightOnly.Expect("truth-voltage", "SYNTACTIC", "CONTRADICTING_CHANGE", new[] { "L-0001" }, new[] { "R-0001" }, new[] { "motor" },
            allowedSides: new[] { "RIGHT" }, verifiable: true);
        rightOnly.Constraint(new OracleAssertion("PROPERTY_EQUALS", "the rated voltage is 48", "motor", "ratedVoltage", "48", "truth-voltage"));
        cases.Add(rightOnly.Build());

        var bothValid = Voltage("req-both-valid", "A requirement both values meet", "48", "24");
        bothValid.Check(new RequirementCheck("R-owner", "The motor stays a part of the model.", "ELEMENT_ALIVE", "motor"));
        bothValid.Expect("truth-voltage", "SYNTACTIC", "CONTRADICTING_CHANGE", new[] { "L-0001" }, new[] { "R-0001" }, new[] { "motor" },
            note: "No requirement separates the sides: any decision is a policy, not a judgement.");
        cases.Add(bothValid.Build());

        var bothInvalid = Voltage("req-both-invalid", "A requirement neither value meets", "48", "24");
        bothInvalid.Check(new RequirementCheck("R-voltage", "The motor's rated voltage is 230.", "PROPERTY_EQUALS", "motor", "ratedVoltage", "230"));
        bothInvalid.Expect("truth-voltage", "SYNTACTIC", "CONTRADICTING_CHANGE", new[] { "L-0001" }, new[] { "R-0001" }, new[] { "motor" },
            note: "Neither side meets the requirement; a mandatory choice is still LEFT or RIGHT.");
        cases.Add(bothInvalid.Build());

        // Semantic only: two attributes with one name. Dropping either side's attribute restores
        // uniqueness; a second requirement makes only one of the two defensible.
        CaseBuilder Duplicate(string id, string title)
        {
            var b = SyntheticCaseLibrary.Start(id, "REQUIREMENT", title,
                "Both sides add an attribute named limit to ElectricMotor, with different types.", CaseProvenance.SyntheticControl);
            var left = b.Left.Attribute("attr-limit-l", "limit", "Integer", "motor");
            var right = b.Right.Attribute("attr-limit-r", "limit", "String", "motor");
            b.Check(new RequirementCheck("R-unique", "Attribute names are unique within a class.", "UNIQUE_CHILD_NAMES", "motor", "ownedAttributes"));
            b.Expect("truth-duplicate", "SEMANTIC", "LANGUAGE_CONTRACT_VIOLATION", new[] { left[1] }, new[] { right[1] }, new[] { "motor" },
                verifiable: true);
            b.OrEvidence(new[] { left[3] }, new[] { right[3] }, new[] { "motor" });
            b.Constraint(new OracleAssertion("UNIQUE_CHILD_NAMES", "attribute names of the motor are unique", "motor", "ownedAttributes", ConflictId: "truth-duplicate"));
            return b;
        }

        cases.Add(Duplicate("req-semantic-no-preference", "A semantic conflict either side resolves").Build());

        var typed = Duplicate("req-semantic-left", "A semantic conflict a second requirement decides");
        // Host-enumerated plans undo the cited operations (here: one side's naming), nothing more;
        // the second requirement is therefore one that such a plan can meet.
        typed.Check(new RequirementCheck("R-numeric", "The motor's numeric limit is named limit.", "PROPERTY_EQUALS", "attr-limit-l", "name", "limit"));
        cases.Add(typed.Build());

        var benign = SyntheticCaseLibrary.Start("req-benign", "REQUIREMENT", "Compatible changes under a requirement",
            "Both sides add differently named attributes to ElectricMotor; the requirement holds either way.", CaseProvenance.SyntheticControl);
        benign.Left.Attribute("attr-torque", "torque", "Integer", "motor");
        benign.Right.Attribute("attr-speed", "speed", "Integer", "motor");
        benign.Check(new RequirementCheck("R-unique", "Attribute names are unique within a class.", "UNIQUE_CHILD_NAMES", "motor", "ownedAttributes"));
        benign.Preserve(new OracleAssertion("OWNED_BY", "left's torque stays with the motor", "attr-torque", "motor", "ownedAttributes"));
        benign.Preserve(new OracleAssertion("OWNED_BY", "right's speed stays with the motor", "attr-speed", "motor", "ownedAttributes"));
        cases.Add(benign.Build());

        return cases;
    }

    /// <summary>
    /// The same case with its branches exchanged: what was left is right and vice versa. Used to
    /// check that a decision follows the content, not the position of a side.
    /// </summary>
    public static CaseDefinition Swap(CaseDefinition definition)
    {
        static string Flip(string alias) => alias.Length > 1 && alias[1] == '-'
            ? (alias[0] == 'L' ? "R" : alias[0] == 'R' ? "L" : alias[..1]) + alias[1..]
            : alias;
        static IReadOnlyList<string> FlipSides(IReadOnlyList<string> sides) =>
            sides.Select(s => s == "LEFT" ? "RIGHT" : s == "RIGHT" ? "LEFT" : s).ToList();

        var c = definition.Case;
        var swapped = new BenchmarkCase(c.Id + "-swapped", c.Family, c.Title + " (branches exchanged)", c.Description, c.Provenance,
            c.BaseOperations, c.RightOperations, c.LeftOperations, c.Requirements,
            new Dictionary<string, string>(c.Factors, StringComparer.Ordinal) { ["swappedFrom"] = c.Id }) { Checks = c.Checks };
        var o = definition.Oracle;
        return new CaseDefinition(swapped, new CaseOracle(
            o.Conflicts.Select(x => x with
            {
                Left = x.Right.Select(Flip).ToList(),
                Right = x.Left.Select(Flip).ToList(),
                Alternatives = x.Alternatives.Select(a => new EvidenceAlternative(a.Right.Select(Flip).ToList(), a.Left.Select(Flip).ToList(), a.Elements)).ToList()
            }).ToList(),
            o.AllowedOutcomes.Select(x => x with { AllowedSides = FlipSides(x.AllowedSides) }).ToList(),
            o.Preserve, o.SemanticConstraints, o.ExpectedMandatoryGroups));
    }
}
