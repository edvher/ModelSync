using System.Text.Json.Nodes;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;
using ModelSync.Tests.Research;
using Xunit;

namespace ModelSync.Tests.Optimization;

/// <summary>
/// E3 — requirement-guided decisions: plans carry what the host can compute about them, a
/// decision carries a reason code, and a requirement-aware rule without a model is the baseline
/// a model is compared with. Mandatory groups are LEFT or RIGHT under every strategy.
/// </summary>
public class DecisionProtocolTests
{
    private static CaseDefinition Case(string id) => RequirementCases.All().Single(c => c.Case.Id == id);

    private static Task<ResolutionRecord> Study(CaseDefinition definition, string strategy, ProfileOptions? profile = null) =>
        ResolutionStudy.RunAsync(definition, strategy, 42, profile ?? new ProfileOptions());

    private static async Task<(PipelineTrace Trace, ScriptedProvider Provider)> Run(CaseDefinition definition, string? protocol,
        Func<JsonObject, JsonObject>? decide = null)
    {
        var mock = new MockProvider(MockAnalyst.FlagEveryCandidate, MockDecider.PreferLeft);
        var provider = new ScriptedProvider(request => decide is not null && request.Purpose is LlmPurposes.MandatoryDecision or LlmPurposes.SemanticDecision
            ? LlmResponse.Ok(Canonical.SerializeNode(decide!(JsonNode.Parse(request.DataMessages[^1])!.AsObject())))
            : mock.CompleteAsync(request).Result);
        var runtime = CaseRuntime.Materialize(definition.Case);
        var options = new PipelineOptions
        {
            Context = new ModelSync.Research.Context.ContextPolicy { Requirements = definition.Case.Requirements, Checks = definition.Case.Checks },
            Reconciler = new ReconcilerOptions { DecisionProtocol = protocol }
        };
        return (await new ResearchPipeline(provider).RunAsync(runtime.Service, CaseRuntime.LeftWorkspace, options,
            ModelSync.Research.Freezing.Provenance.Generated), provider);
    }

    // ------------------------------------------------------------------ the request

    [Fact]
    public async Task ProtocolTwo_GivesEveryPlanAnEffectSummary_AndNeverAnExpectedSide()
    {
        var (trace, provider) = await Run(Case("req-semantic-left"), DecisionProtocols.V2);
        var request = provider.Requests.Single(r => r.Purpose == LlmPurposes.SemanticDecision);
        var payload = JsonNode.Parse(request.DataMessages[^1])!.AsObject();

        Assert.Equal("decision/2", payload["protocol"]!.GetValue<string>());
        Assert.Equal(ResearchContracts.SemanticDecisionSchemaV2, request.SchemaName);
        Assert.Equal(new[] { "R-unique", "R-numeric" }, payload["executableRequirements"]!.AsArray().Select(r => r!["id"]!.GetValue<string>()));
        foreach (var plan in payload["plans"]!.AsArray())
        {
            var summary = plan!["summary"]!;
            Assert.True(summary["givesUpCount"]!.GetValue<int>() > 0);
            Assert.NotEmpty(summary["givesUp"]!.AsArray());
            Assert.NotEmpty(summary["affectedElements"]!.AsArray());
            Assert.Equal(2, summary["requirements"]!.AsArray().Count);
            Assert.NotNull(summary["introducedViolations"]);
        }

        // Keeping both branches is an alternative with its own outcome: here it breaks uniqueness.
        var keepBoth = payload["keepBoth"]!["requirements"]!.AsArray().ToDictionary(r => r!["id"]!.GetValue<string>(), r => r!["holds"]!.GetValue<bool>());
        Assert.False(keepBoth["R-unique"]);
        Assert.True(keepBoth["R-numeric"]);

        var text = request.SystemPrompt + string.Join("\n", request.DataMessages);
        foreach (var forbidden in new[] { "truth-", "req-semantic-left", "allowedSides", "REQUIREMENT\"" + ":" })
        {
            Assert.DoesNotContain(forbidden, text);
        }

        Assert.Equal(ReasonCodes.NoPreference, trace.Decisions.Single().ReasonCode); // the mock has no reason and says so
    }

    [Fact]
    public async Task WithoutTheProtocol_TheDecisionRequestIsTheFirstStudyContract()
    {
        var (trace, provider) = await Run(Case("req-left-only"), protocol: null);
        var request = provider.Requests.Single(r => r.Purpose == LlmPurposes.MandatoryDecision);
        Assert.Equal(ResearchContracts.MandatoryDecisionSchema, request.SchemaName);
        Assert.Equal(ResearchContracts.Read(ResearchContracts.MandatoryPrompt), request.SystemPrompt);
        Assert.DoesNotContain("\"summary\"", request.DataMessages[^1]);
        Assert.DoesNotContain("\"protocol\"", request.DataMessages[^1]);
        Assert.Null(trace.Decisions.Single().ReasonCode);

        var legacy = new PipelineOptions();
        Assert.Equal(legacy.ConfigHash, (legacy with { Context = new ModelSync.Research.Context.ContextPolicy { Checks = Case("req-left-only").Case.Checks } }).ConfigHash);
        Assert.NotEqual(legacy.ConfigHash, (legacy with { Reconciler = new ReconcilerOptions { DecisionProtocol = DecisionProtocols.V2 } }).ConfigHash);
    }

    [Fact]
    public async Task AReasonCode_IsValidated_AndAMandatoryGroupStillCannotAbstain()
    {
        JsonObject Answer(JsonObject payload, string decision, string? reason)
        {
            var answer = HybridProvider.Decision(payload, decision, decision == "ABSTAIN" ? null : HybridProvider.PlanId(payload, decision));
            if (reason is not null)
            {
                answer["reasonCode"] = reason;
            }

            return answer;
        }

        var (accepted, _) = await Run(Case("req-left-only"), DecisionProtocols.V2, p => Answer(p, "LEFT", ReasonCodes.Requirement));
        Assert.Equal((DecisionStatuses.Accepted, "LEFT", ReasonCodes.Requirement),
            (accepted.Decisions.Single().Status, accepted.Decisions.Single().Decision, accepted.Decisions.Single().ReasonCode));

        var (missing, _) = await Run(Case("req-left-only"), DecisionProtocols.V2, p => Answer(p, "LEFT", null));
        Assert.Equal(DecisionStatuses.InvalidSchema, missing.Decisions.Single().Status);

        var (invented, _) = await Run(Case("req-left-only"), DecisionProtocols.V2, p => Answer(p, "LEFT", "BECAUSE_I_SAY_SO"));
        Assert.Equal(DecisionStatuses.InvalidSchema, invented.Decisions.Single().Status);

        var (abstain, _) = await Run(Case("req-left-only"), DecisionProtocols.V2, p => Answer(p, "ABSTAIN", ReasonCodes.BothPlausible));
        Assert.False(abstain.Decisions.Single().AllowsMerge);
        Assert.NotEqual(TransactionStatuses.Ready, abstain.Transaction.Status);
        Assert.False(abstain.Apply!.Published);
    }

    // ------------------------------------------------------------------ the requirement-aware rule

    [Theory]
    [InlineData("req-left-only", "LEFT", ReasonCodes.Requirement, false)]
    [InlineData("req-right-only", "RIGHT", ReasonCodes.Requirement, false)]
    [InlineData("req-both-valid", "LEFT", ReasonCodes.NoPreference, true)]
    [InlineData("req-both-invalid", "LEFT", ReasonCodes.NoPreference, true)]
    [InlineData("req-semantic-no-preference", "LEFT", ReasonCodes.NoPreference, true)]
    [InlineData("req-semantic-left", "LEFT", ReasonCodes.Requirement, false)]
    public async Task TheRequirementAwareRule_DecidesByRequirements_AndMarksItsFallback(string caseId, string decision, string reason, bool fallback)
    {
        var record = await Study(Case(caseId), DecisionStrategies.RequirementAware);
        var made = Assert.Single(record.Decisions);
        Assert.Equal((decision, reason, fallback), (made.Decision, made.ReasonCode, made.Fallback));
        Assert.True(record.Published);
        Assert.True(record.Converged);
        Assert.Equal(0, record.MandatoryAbstentions);
        Assert.Equal(ResolutionStudy.GroupSource, record.GroupSource);

        // The postcondition is checked on the published model, independently of the decision.
        var expected = caseId == "req-both-invalid" ? 0 : record.Requirements;
        Assert.Equal(expected, record.RequirementsHeld);
    }

    [Fact]
    public async Task CompatibleChanges_NeedNoDecision_AndAreBothKept()
    {
        foreach (var strategy in DecisionStrategies.All)
        {
            var record = await Study(Case("req-benign"), strategy);
            Assert.Empty(record.Decisions);
            Assert.True(record.Published);
            Assert.Equal((2, 0), (record.PreservationHeld, record.PreservationFailed));
            Assert.Equal(record.Requirements, record.RequirementsHeld);
        }
    }

    [Fact]
    public async Task ExchangingTheBranches_ExchangesARequirementDecision_SoItFollowsContentNotPosition()
    {
        foreach (var definition in RequirementCases.All())
        {
            var original = await Study(definition, DecisionStrategies.RequirementAware);
            var swapped = await Study(RequirementCases.Swap(definition), DecisionStrategies.RequirementAware);
            Assert.Equal(original.Decisions.Count, swapped.Decisions.Count);
            for (var i = 0; i < original.Decisions.Count; i++)
            {
                var (a, b) = (original.Decisions[i], swapped.Decisions[i]);
                Assert.Equal(a.ReasonCode, b.ReasonCode);
                if (a.Fallback)
                {
                    // The documented fallback is positional (LEFT on a tie) and is flagged as a policy, not a judgement.
                    Assert.True(b.Fallback);
                    Assert.Equal(a.Decision, b.Decision);
                }
                else
                {
                    Assert.Equal(a.Decision == "LEFT" ? "RIGHT" : "LEFT", b.Decision);
                    Assert.Equal(original.RequirementsHeld, swapped.RequirementsHeld);
                }
            }
        }
    }

    [Fact]
    public async Task EveryStrategy_DecidesTheSameGroupsAndPlans_AndNoneAbstainsOnAMandatoryGroup()
    {
        foreach (var definition in RequirementCases.All().Concat(SyntheticCaseLibrary.Isolated()))
        {
            var records = new List<ResolutionRecord>();
            foreach (var strategy in DecisionStrategies.All)
            {
                records.Add(await Study(definition, strategy));
            }

            Assert.Single(records.Select(r => r.Groups).Distinct());
            Assert.Single(records.Select(r => string.Join(",", r.Decisions.Select(d => d.GroupId))).Distinct());
            Assert.All(records, r => Assert.Equal(0, r.MandatoryAbstentions));
            Assert.All(records, r => Assert.All(r.Decisions.Where(d => d.Kind != "SEMANTIC"), d => Assert.Contains(d.Decision, new[] { "LEFT", "RIGHT" })));
            Assert.Equal("LEFT", records[0].Decisions.FirstOrDefault(d => d.Kind != "SEMANTIC")?.Decision ?? "LEFT");
        }
    }

    [Fact]
    public async Task TheRuleAlone_AlreadyMeetsTheDecidableRequirements_SoThatIsNotCreditedToAModel()
    {
        var met = new Dictionary<string, int>();
        foreach (var strategy in DecisionStrategies.All)
        {
            var total = 0;
            foreach (var definition in RequirementCases.All())
            {
                total += (await Study(definition, strategy)).RequirementsHeld ?? 0;
            }

            met[strategy] = total;
        }

        // Seven of the eight requirements can be met by some plan; the rule meets them, a fixed side does not.
        Assert.Equal(7, met[DecisionStrategies.RequirementAware]);
        Assert.True(met[DecisionStrategies.AlwaysLeft] < 7);
        Assert.True(met[DecisionStrategies.AlwaysRight] < 7);
    }

    [Fact]
    public async Task UnderTheStrictGate_AStrategyChoosesOnlyWhatTheProfileAccepts()
    {
        // OV1: the delete wins or the extension wins. With repair both sides are publishable; the rule
        // has no requirement to go by and takes its documented fallback — never an abstention.
        var record = await Study(Lab.Case("ov1"), DecisionStrategies.RequirementAware, ProfileOptions.StrictWithRepair);
        Assert.True(record.Published);
        Assert.Equal(0, record.IntroducedViolations);
        Assert.Equal(0, record.MandatoryAbstentions);
        Assert.All(record.Decisions.Where(d => d.Kind != "SEMANTIC"), d => Assert.Contains(d.Decision, new[] { "LEFT", "RIGHT" }));
    }

    [Fact]
    public void ACaseWithoutExecutableRequirements_KeepsItsHash()
    {
        // Recorded in the archived manifests of the first study.
        Assert.Equal("67f8a4540135531224980e53f3deb2620f076d51f6eba586324980184c4739d0", SyntheticCaseLibrary.History()[0].Case.ContentHashV2);
        var withCheck = Case("req-left-only");
        var without = withCheck.Case with { Checks = Array.Empty<RequirementCheck>() };
        Assert.NotEqual(withCheck.Case.ContentHashV2, without.ContentHashV2);
    }
}
