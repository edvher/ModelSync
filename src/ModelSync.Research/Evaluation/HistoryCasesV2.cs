using ModelSync.Core;
using ModelSync.Research.Freezing;

namespace ModelSync.Research.Evaluation;

/// <summary>A violation of a trace predicate: something that happened inside a branch history.</summary>
/// <param name="Branch">The branch whose history violates the predicate.</param>
/// <param name="ProtectedElement">The protected element that was removed.</param>
/// <param name="RemovalOperationIds">The operations that removed (and possibly restored) it.</param>
/// <param name="DependentElement">The element depending on it that the other branch changed.</param>
/// <param name="DependentOperationIds">The other branch's operations on that element.</param>
public sealed record TraceViolation(
    Branch Branch, string ProtectedElement, IReadOnlyList<string> RemovalOperationIds,
    string DependentElement, IReadOnlyList<string> DependentOperationIds);

/// <summary>
/// Executable predicates over branch histories (spec v3 §G1). They are part of the shared input
/// of a history-policy case — a rule both branches were given — and are evaluated by the host,
/// not by a model. Concurrency is defined by ancestry: the two branches of a frozen merge start
/// from the same base and neither contains the other; wall-clock order plays no role.
/// </summary>
public static class TracePredicates
{
    /// <summary>
    /// "A protected element must not be removed in a branch — not even temporarily — while the
    /// other branch changes an element that depends on it."
    /// Protected: the base marks the element with <paramref name="protectedProperty"/> = true.
    /// Depends on: the base holds a reference from the dependent to the protected element through
    /// one of <paramref name="dependencyRelations"/>.
    /// </summary>
    public static IReadOnlyList<TraceViolation> ProtectedRemovedWhileDependentChanged(
        FrozenMerge frozen, string protectedProperty = "protected", IReadOnlySet<string>? dependencyRelations = null)
    {
        dependencyRelations ??= new HashSet<string>(StringComparer.Ordinal) { "realizes", "superClass", "dependsOn", "type" };
        var guarded = frozen.Base.AllElements.Values
            .Where(e => e.IsAlive && e.GetProperty(protectedProperty)?.SingleValue?.Content == "true")
            .Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var element in frozen.Base.AllElements.Values.Where(e => e.IsAlive))
        {
            foreach (var property in element.Properties.Values.Where(p => dependencyRelations.Contains(p.Name)))
            {
                foreach (var target in Selection.StructuralReader.VisibleReferences(property).Where(guarded.Contains))
                {
                    if (!dependents.TryGetValue(target, out var list))
                    {
                        dependents[target] = list = new List<string>();
                    }

                    list.Add(element.Id);
                }
            }
        }

        var violations = new List<TraceViolation>();
        foreach (var branch in new[] { Branch.Left, Branch.Right })
        {
            var other = frozen.Ops(branch == Branch.Left ? Branch.Right : Branch.Left);
            foreach (var id in guarded.OrderBy(x => x, StringComparer.Ordinal))
            {
                var lifecycle = frozen.Ops(branch).Where(op => op.Native.ElementId == id && op.Native.IsElementOperation).ToList();
                if (!lifecycle.Any(op => op.Native.Type == OperationType.DeleteElement))
                {
                    continue;
                }

                foreach (var dependent in dependents.GetValueOrDefault(id) ?? new List<string>())
                {
                    var changes = other.Where(op => op.Native.ElementId == dependent).Select(op => op.Id).ToList();
                    if (changes.Count > 0)
                    {
                        violations.Add(new TraceViolation(branch, id, lifecycle.Select(op => op.Id).ToList(), dependent, changes));
                    }
                }
            }
        }

        return violations;
    }
}

/// <summary>
/// Corrected and new history fixtures (spec v3 §G1). The three cases of
/// <see cref="SyntheticCaseLibrary.History"/> are untouched — their hashes and the scores of the
/// archived runs stay valid — and are not relabelled.
///
/// <para>Two different questions are kept apart:</para>
/// <list type="bullet">
/// <item><b>(a) Final-state conflict, history as context.</b> <c>hist2-direct</c> and
/// <c>hist2-detour</c> reach the same branch-end states by different routes; the expected
/// conflict is a property of the merged state and is the same in both. Unlike the first pair it
/// rests on a stated requirement and on both electrical attributes: a voltage alone is not a
/// power rating, and the first pair's expectation should not have assumed that it is.</item>
/// <item><b>(b) History-sensitive policy conflict</b> — a separate scope. <c>hist2-policy-violation</c>
/// and <c>hist2-policy-clean</c> have identical branch-end states and identical requirement text,
/// and differ only in what happened on the way: the outcome of an executable trace predicate
/// (<see cref="TracePredicates"/>). A state-only method receives identical input for both and
/// cannot tell them apart; that is an information limit of the input, not a weakness of
/// state-based versioning as such. <c>hist2-netzero-no-policy</c> has the same remove-and-restore
/// trace on an element no rule protects: a negative control.</item>
/// </list>
/// A history-sensitive violation cannot be undone by appending operations — the event happened.
/// These cases measure detection only; nothing here claims that a resolution repairs it, or that
/// every intermediate operation reflects what a developer intended.
/// </summary>
public static class HistoryCasesV2
{
    /// <summary>The requirement of question (a), given identically to every arm.</summary>
    public const string RatingRequirement =
        "The electrical rating of a device is modelled once: either as voltage and current, or as a power rating.";

    /// <summary>The policy of question (b), given identically to every arm and to both matched traces.</summary>
    public const string ProtectionPolicy =
        "An element marked protected must not be removed in a branch, not even temporarily, while another branch changes an element that depends on it.";

    /// <summary>All fixtures of this version, in a fixed order.</summary>
    public static IReadOnlyList<CaseDefinition> All()
    {
        var cases = new List<CaseDefinition>();

        // ---- (a) final-state conflict, two routes to the same end state
        var direct = SyntheticCaseLibrary.Start("hist2-direct", "HISTORY_FINAL_STATE", "Direct addition (corrected pair)",
            "Left adds volts and amperes to ElectricalDevice; right adds powerRating to ElectricalDevice.", CaseProvenance.SyntheticControl);
        direct.Requirement(RatingRequirement);
        var volts = direct.Left.Attribute("attr-volts", "volts", "Integer", "device");
        var amperes = direct.Left.Attribute("attr-amperes", "amperes", "Integer", "device");
        var rating = direct.Right.Attribute("attr-power", "powerRating", "Integer", "device");
        direct.Expect("truth-hist2-pair", "SEMANTIC", "EQUIVALENT_DOMAIN_KNOWLEDGE", new[] { volts[3], amperes[3] }, new[] { rating[3] },
            new[] { "device" }, note: "Stated requirement; no executable constraint: outcome UNVERIFIED.");
        direct.OrEvidence(new[] { volts[0], amperes[0] }, new[] { rating[0] }, new[] { "device" });
        direct.Factor("pair", "hist2-final-state").Factor("history", "direct");
        cases.Add(direct.Build());

        var detour = SyntheticCaseLibrary.Start("hist2-detour", "HISTORY_FINAL_STATE", "Addition by way of another owner (corrected pair)",
            "Left adds volts and amperes to Vendor, then moves both to ElectricalDevice; right adds powerRating. Same branch-end states as hist2-direct.",
            CaseProvenance.SyntheticControl);
        detour.Requirement(RatingRequirement);
        var v = detour.Left.Attribute("attr-volts", "volts", "Integer", "vendor");
        var a = detour.Left.Attribute("attr-amperes", "amperes", "Integer", "vendor");
        detour.Left.RemoveRef("vendor", "ownedAttributes", "attr-volts");
        var movedVolts = detour.Left.AddRef("device", "ownedAttributes", "attr-volts");
        detour.Left.RemoveRef("vendor", "ownedAttributes", "attr-amperes");
        var movedAmperes = detour.Left.AddRef("device", "ownedAttributes", "attr-amperes");
        var rating2 = detour.Right.Attribute("attr-power", "powerRating", "Integer", "device");
        detour.Expect("truth-hist2-pair", "SEMANTIC", "EQUIVALENT_DOMAIN_KNOWLEDGE", new[] { movedVolts, movedAmperes }, new[] { rating2[3] },
            new[] { "device" }, note: "The same final-state conflict as hist2-direct; the detour is not a conflict of its own.");
        detour.OrEvidence(new[] { v[0], a[0] }, new[] { rating2[0] }, new[] { "device" });
        detour.Factor("pair", "hist2-final-state").Factor("history", "detour");
        cases.Add(detour.Build());

        // ---- (b) history-sensitive policy: identical end states, different traces
        cases.Add(Policy("hist2-policy-violation", "Protected interface removed and restored",
            "Left removes the protected interface and restores it, then documents it; right changes the contract of the class that realizes it.",
            guarded: true, removeAndRestore: true));
        cases.Add(Policy("hist2-policy-clean", "Protected interface only documented",
            "Left documents the protected interface; right changes the contract of the class that realizes it. Same branch-end states as hist2-policy-violation.",
            guarded: true, removeAndRestore: false));
        cases.Add(Policy("hist2-netzero-no-policy", "Unprotected interface removed and restored",
            "The same remove-and-restore trace on an interface no rule protects: nothing to report.",
            guarded: false, removeAndRestore: true));
        return cases;
    }

    private static CaseDefinition Policy(string id, string title, string description, bool guarded, bool removeAndRestore)
    {
        var b = SyntheticCaseLibrary.Start(id, guarded ? "HISTORY_POLICY" : "NO_NET_EFFECT", title, description, CaseProvenance.SyntheticControl);
        b.Base.Class("iface", "Lockable", "pkg", type: "Interface");
        if (guarded)
        {
            b.Base.Set("iface", "protected", "true");
            b.Requirement(ProtectionPolicy);
        }

        b.Base.SetRef("pwindow", "realizes", "iface");

        var removal = new List<string>();
        if (removeAndRestore)
        {
            removal.Add(b.Left.Delete("iface"));
            removal.Add(b.Left.Create("iface", "Interface"));
        }

        b.Left.Set("iface", "documentation", "reviewed");
        var contract = b.Right.Set("pwindow", "contract", "closes on lock");

        if (guarded && removeAndRestore)
        {
            b.Expect("truth-hist2-policy", "SEMANTIC", Analysis.Lexicon.Unknown, removal, new[] { contract }, new[] { "iface", "pwindow" },
                note: "Trace predicate violated. Not resolvable by appended operations: detection only.");
            b.OrEvidence(new[] { removal[0] }, new[] { contract }, new[] { "iface", "pwindow" });
        }

        b.Preserve(new OracleAssertion("ELEMENT_ALIVE", "the interface exists after the merge", "iface"));
        b.Preserve(new OracleAssertion("PROPERTY_EQUALS", "left's documentation survives", "iface", "documentation", "reviewed"));
        b.Preserve(new OracleAssertion("PROPERTY_EQUALS", "right's contract change survives", "pwindow", "contract", "closes on lock"));
        b.Factor("pair", guarded ? "hist2-policy" : "hist2-control").Factor("history", removeAndRestore ? "remove-restore" : "plain");
        return b.Build();
    }
}
