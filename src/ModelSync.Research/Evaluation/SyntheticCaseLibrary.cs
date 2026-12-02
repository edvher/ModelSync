namespace ModelSync.Research.Evaluation;

/// <summary>
/// Self-authored benchmark cases.
///
/// <para><b>These are not the published MODELS 2025 artifacts.</b> The six
/// <c>OV*/V*</c> families below are small analogues written from the
/// paraphrased scenario descriptions in the paper proposal, on a
/// self-designed "Car Power Window" class model. They exist so the whole
/// pipeline can be exercised and regression-tested offline. Results on them
/// are synthetic and must never be reported as a reproduction; the original
/// cases have to be imported from the upstream repository (see
/// <c>research/sources.lock.json</c>).</para>
///
/// The library also contains negative controls, locality-limit
/// counterexamples, dependency-distance cases, a no-net-effect history, and
/// native acceptance cases (rename/rename, competing list inserts).
///
/// Every scenario is a reusable fragment, so the combined conditions and the
/// seeded generator compose the same fragments instead of duplicating them.
/// </summary>
public static class SyntheticCaseLibrary
{
    private const string Pkg = "pkg";

    /// <summary>All hand-written cases, in a stable order.</summary>
    public static IReadOnlyList<CaseDefinition> All() => Isolated().Concat(Combined()).Concat(Controls()).ToList();

    /// <summary>Looks a case up by id (hand-written cases only, history controls included).</summary>
    public static CaseDefinition? Find(string id) =>
        All().Concat(History()).Concat(HistoryCasesV2.All()).Concat(RequirementCases.All()).FirstOrDefault(c => c.Case.Id == id);

    /// <summary>
    /// History controls: cases that differ in their operation histories where the branch-end
    /// states do not, so that the operation-based and the state-based arms can be compared on
    /// exactly the question they differ in. They are kept out of <see cref="All"/> — the earlier
    /// experiments are defined over that set and stay comparable.
    ///
    /// The expectations are deliberately modest. A semantic conflict is a property of the merged
    /// final state; an edit that was undone inside a branch is not a conflict, and a detour on
    /// the way to the same end state does not create one. These cases therefore measure what a
    /// history adds to candidate selection (evidence, elements, tokens, and candidates for
    /// conflicts that do not exist) — they do not presuppose that it adds detections.
    /// </summary>
    public static IReadOnlyList<CaseDefinition> History()
    {
        var cases = new List<CaseDefinition>();

        // A matched pair with identical branch-end states: the attribute is added where it belongs,
        // or added elsewhere first and then moved there (a move is a detach and an attach).
        var direct = Start("hist-direct", "HISTORY_PAIR", "Direct addition",
            "Left adds volts to ElectricalDevice; right adds powerRating to ElectricalDevice.", CaseProvenance.SyntheticControl);
        var volts = direct.Left.Attribute("attr-volts", "volts", "Integer", "device");
        var rating = direct.Right.Attribute("attr-power", "powerRating", "Integer", "device");
        direct.Expect("truth-hist-pair", "SEMANTIC", "EQUIVALENT_DOMAIN_KNOWLEDGE", new[] { volts[3] }, new[] { rating[3] }, new[] { "device" },
            note: "No executable constraint: outcome UNVERIFIED.");
        direct.Factor("pair", "hist-pair").Factor("history", "direct");
        cases.Add(direct.Build());

        var detour = Start("hist-detour", "HISTORY_PAIR", "Addition by way of another owner",
            "Left adds volts to Vendor, then moves it to ElectricalDevice; right adds powerRating to ElectricalDevice. Same branch-end states as hist-direct.",
            CaseProvenance.SyntheticControl);
        detour.Left.Attribute("attr-volts", "volts", "Integer", "vendor");
        detour.Left.RemoveRef("vendor", "ownedAttributes", "attr-volts");
        var moved = detour.Left.AddRef("device", "ownedAttributes", "attr-volts");
        var rating2 = detour.Right.Attribute("attr-power", "powerRating", "Integer", "device");
        detour.Expect("truth-hist-pair", "SEMANTIC", "EQUIVALENT_DOMAIN_KNOWLEDGE", new[] { moved }, new[] { rating2[3] }, new[] { "device" },
            note: "The same final-state conflict as hist-direct; the detour is not a conflict of its own.");
        detour.Factor("pair", "hist-pair").Factor("history", "detour");
        cases.Add(detour.Build());

        // A reference that is redirected and restored: the branch-end state equals the base, so
        // nothing in the final state can conflict with the other side's deletion.
        var roundTrip = Start("hist-reference-roundtrip", "NO_NET_EFFECT", "Reference redirected and restored",
            "Left points the 'drives' association at ElectricHeater and back at ElectricMotor; right removes ElectricHeater.",
            CaseProvenance.SyntheticControl);
        roundTrip.Left.SetRef("assoc-drive", "target", "heater");
        roundTrip.Left.SetRef("assoc-drive", "target", "motor");
        roundTrip.Right.RemoveRef(Pkg, "ownedElements", "heater");
        roundTrip.Right.Delete("heater");
        roundTrip.Preserve(new OracleAssertion("PROPERTY_EQUALS", "the association still targets ElectricMotor", "assoc-drive", "target", "motor"));
        roundTrip.Preserve(new OracleAssertion("ELEMENT_ABSENT", "right's removal of ElectricHeater survives", "heater"));
        roundTrip.Factor("history", "round-trip");
        cases.Add(roundTrip.Build());

        return cases;
    }

    /// <summary>The six isolated scenario-family analogues.</summary>
    public static IReadOnlyList<CaseDefinition> Isolated() => new[]
    {
        Single("ov1", "OV1", "Delete class vs. extend it",
            "Left removes ElectricHeater; right adds an owned attribute to ElectricHeater.", Ov1),
        Single("ov2", "OV2", "Association class vs. plain class",
            "Both sides move the controller's spec attribute to a new home: an association class (left) or a plain related class (right).", Ov2),
        Single("ov3", "OV3", "Boolean flag vs. enumeration",
            "Left models the motor type as a Boolean isDC attribute; right adds a MotorType enumeration and a typed attribute.", Ov3),
        Single("ov4", "OV4", "Volts and amperes vs. power rating",
            "Left adds volts and amperes to ElectricalDevice; right adds a combined powerRating.", Ov4),
        Single("v1", "V1", "Pull-up operation vs. new subtype",
            "Left pulls getMaxPower() up to ElectricalDevice; right adds a WindowSensor subtype that must not expose it.", V1),
        Single("v2", "V2", "New superclass vs. new sibling subtype",
            "Left inserts OperableWindow between Window and PowerWindow; right adds Sunroof as a direct Window subtype.", V2)
    };

    /// <summary>Analogues of the four published combined conditions (2 or 4 conflicts, 2 or 4 unrelated additions).</summary>
    public static IReadOnlyList<CaseDefinition> Combined() => new[]
    {
        Combine("combined-2c-2n", "Two conflicts, two unrelated additions", 1, Ov1, Ov3),
        Combine("combined-2c-4n", "Two conflicts, four unrelated additions", 2, Ov1, Ov3),
        Combine("combined-4c-2n", "Four conflicts, two unrelated additions", 1, Ov1, Ov3, Ov4, V2),
        Combine("combined-4c-4n", "Four conflicts, four unrelated additions", 2, Ov1, Ov3, Ov4, V2)
    };

    /// <summary>Controls: negatives, locality limits, dependency distance, no-net-effect history and native acceptance cases.</summary>
    public static IReadOnlyList<CaseDefinition> Controls()
    {
        var cases = new List<CaseDefinition>();

        // Benign edits under one ordinary owner: a candidate is expected, a conflict is not.
        var benign = Start("neg-benign-shared-owner", "NEGATIVE", "Benign additions under a shared owner",
            "Both sides add unrelated attributes to the Switch class. A candidate, but no conflict.", CaseProvenance.SyntheticControl);
        benign.Left.Attribute("attr-serial", "serialNumber", "String", "switch");
        benign.Right.Attribute("attr-color", "color", "String", "switch");
        benign.Preserve(new OracleAssertion("ELEMENT_ALIVE", "left's serialNumber survives", "attr-serial"));
        benign.Preserve(new OracleAssertion("ELEMENT_ALIVE", "right's color survives", "attr-color"));
        cases.Add(benign.Build());

        // Disjoint regions: only the package connects them, and the package is a hub.
        var disjoint = Start("neg-disjoint", "NEGATIVE", "Disjoint edits",
            "Left edits Switch, right edits Display. Only the package hub connects them.", CaseProvenance.SyntheticControl);
        disjoint.Left.Attribute("attr-serial", "serialNumber", "String", "switch");
        disjoint.Right.Attribute("attr-size", "diagonal", "Integer", "display");
        cases.Add(disjoint.Build());

        // Both sides add classes to the package: joined only through the hub, so no candidate.
        var hub = Start("neg-hub-only", "NEGATIVE", "Additions joined only through the package",
            "Each side adds an unrelated class to the package.", CaseProvenance.SyntheticControl);
        hub.Left.Class("fuse", "Fuse", Pkg);
        hub.Right.Class("relay", "Relay", Pkg);
        cases.Add(hub.Build());

        // Locality limit: a duplicate concept with no structural link at all.
        var alias = Start("limit-disconnected-alias", "LOCALITY_LIMIT", "Duplicate concept without structural link",
            "Left adds a Customer class, right adds a Client class for the same concept. No structural relation connects them.",
            CaseProvenance.SyntheticControl);
        var customer = alias.Left.Class("customer", "Customer", Pkg);
        var client = alias.Right.Class("client", "Client", Pkg);
        alias.Expect("truth-alias", "SEMANTIC", "DOMAIN_OVERLAP", new[] { customer[0] }, new[] { client[0] },
            new[] { "customer", "client" }, note: "Demonstrates what structural locality cannot find.");
        cases.Add(alias.Build());

        // Dependency distance: the edits meet only through a structural neighbour.
        var d1 = Start("dist-dependency-1", "DEPENDENCY", "Interaction across one neighbour",
            "Left extends ElectricMotor; right changes the 'drives' association that targets it.", CaseProvenance.SyntheticControl);
        var current = d1.Left.Attribute("attr-current", "maxCurrent", "Integer", "motor");
        var multiplicity = d1.Right.Set("assoc-drive", "multiplicity", "0..*");
        d1.Expect("truth-dist1", "SEMANTIC", "UNKNOWN", new[] { current[3] }, new[] { multiplicity },
            new[] { "motor", "assoc-drive" }, note: "Planted synthetic interaction; needs radius >= 1.");
        cases.Add(d1.Build());

        var d2 = Start("dist-dependency-2", "DEPENDENCY", "Interaction across a dependency chain",
            "Left changes the first, right the last component of a four-element dependency chain.", CaseProvenance.SyntheticControl);
        foreach (var (id, next) in new[] { ("c1", "c2"), ("c2", "c3"), ("c3", "c4"), ("c4", (string?)null) })
        {
            d2.Base.Class(id, "Component" + id[1], Pkg, type: "Component");
            if (next is not null)
            {
                // Forward references are fine: the target is created a moment later.
                d2.Base.SetRef(id, "dependsOn", next);
            }
        }

        var first = d2.Left.Set("c1", "status", "deprecated");
        var last = d2.Right.Set("c4", "status", "required");
        d2.Expect("truth-dist2", "SEMANTIC", "UNKNOWN", new[] { first }, new[] { last }, new[] { "c1", "c4" },
            note: "Planted synthetic interaction three edges apart; needs radius >= 2.");
        cases.Add(d2.Build());

        // A branch history without net effect: visible to operation-based arms only.
        var netZero = Start("net-zero-history", "NO_NET_EFFECT", "Left history without net effect",
            "Left adds an attribute and removes it again; right adds another attribute to the same class.", CaseProvenance.SyntheticControl);
        netZero.Left.Attribute("attr-tmp", "temporary", "String", "device");
        netZero.Left.RemoveRef("device", "ownedAttributes", "attr-tmp");
        netZero.Left.Delete("attr-tmp");
        netZero.Right.Attribute("attr-power", "powerRating", "Integer", "device");
        netZero.Preserve(new OracleAssertion("ELEMENT_ALIVE", "right's powerRating survives", "attr-power"));
        cases.Add(netZero.Build());

        // One-sided change: nothing concurrent.
        var oneSided = Start("one-sided", "NEGATIVE", "One-sided change",
            "Only the left side changed anything.", CaseProvenance.SyntheticControl);
        oneSided.Left.Attribute("attr-serial", "serialNumber", "String", "switch");
        cases.Add(oneSided.Build());

        // Native acceptance: concurrent rename of the same element.
        var rename = Start("syn-rename-rename", "SYNTACTIC", "Concurrent rename",
            "Both sides rename ElectricalDevice differently.", CaseProvenance.SyntheticControl);
        var leftName = rename.Left.Set("device", "name", "ElectricDevice");
        var rightName = rename.Right.Set("device", "name", "PoweredDevice");
        rename.Expect("truth-rename", "SYNTACTIC", "CONTRADICTING_CHANGE", new[] { leftName }, new[] { rightName }, new[] { "device" });
        rename.ExpectedMandatoryGroups = 1;
        cases.Add(rename.Build());

        // Native acceptance: competing inserts at the same list position (stable item ids, not indexes).
        var list = Start("syn-list-order", "SYNTACTIC", "Competing list inserts",
            "Both sides insert a step right after the same item of the controller's ordered step list.", CaseProvenance.SyntheticControl);
        list.Base.Insert("controller", "steps", "step-init", "initialize", null);
        list.Base.Insert("controller", "steps", "step-run", "run", "step-init");
        var check = list.Left.Insert("controller", "steps", "step-check", "selfCheck", "step-init");
        var log = list.Right.Insert("controller", "steps", "step-log", "log", "step-init");
        list.Expect("truth-list", "SYNTACTIC", "CONTRADICTING_CHANGE", new[] { check }, new[] { log }, new[] { "controller" });
        list.ExpectedMandatoryGroups = 1;
        cases.Add(list.Build());

        return cases;
    }

    // ------------------------------------------------------------------ fragments

    /// <summary>The shared base model: a small power-window class diagram inside one package.</summary>
    public static void BaseModel(ModelWriter m)
    {
        m.Package(Pkg, "CarPowerWindow");
        m.Class("device", "ElectricalDevice", Pkg);
        m.Class("motor", "ElectricMotor", Pkg, super: "device");
        m.Signature("op-maxpower", "getMaxPower", "motor");
        m.Class("heater", "ElectricHeater", Pkg, super: "device");
        m.Class("window", "Window", Pkg);
        m.Class("pwindow", "PowerWindow", Pkg, super: "window");
        m.Class("controller", "WindowController", Pkg);
        m.Attribute("attr-spec", "spec", "String", "controller");
        m.Class("vendor", "Vendor", Pkg);
        m.Association("assoc-drive", "drives", Pkg, "controller", "motor");
        m.Class("switch", "Switch", Pkg);
        m.Class("display", "Display", Pkg);
    }

    /// <summary>OV1 analogue — a native delete/modify conflict (the published category is syntactic).</summary>
    internal static void Ov1(CaseBuilder c)
    {
        var delete = c.Left.Delete("heater");
        var attribute = c.Right.Attribute("attr-wattage", "wattage", "Integer", "heater");
        c.Expect("truth-ov1", "SYNTACTIC", "CONTRADICTING_CHANGE", new[] { delete }, new[] { attribute[3] }, new[] { "heater" },
            note: "No preference is derivable; either side is acceptable.");
        c.ExpectedMandatoryGroups++;
    }

    /// <summary>OV2 analogue — two individually valid restructurings leave the attribute with two owners.</summary>
    internal static void Ov2(CaseBuilder c)
    {
        c.Left.Association("ac-supply", "Supply", Pkg, "controller", "vendor", type: "AssociationClass");
        c.Left.RemoveRef("controller", "ownedAttributes", "attr-spec");
        var leftHome = c.Left.AddRef("ac-supply", "ownedAttributes", "attr-spec");

        c.Right.Class("cspec", "ControllerSpec", Pkg);
        c.Right.RemoveRef("controller", "ownedAttributes", "attr-spec");
        var rightHome = c.Right.AddRef("cspec", "ownedAttributes", "attr-spec");
        c.Right.Association("assoc-spec", "specifiedBy", Pkg, "controller", "cspec");

        c.Expect("truth-ov2", "SEMANTIC", "EQUIVALENT_LANGUAGE_CONSTRUCTS", new[] { leftHome }, new[] { rightHome },
            new[] { "attr-spec" }, verifiable: true, note: "Either representation is acceptable; keeping both is not.");
        c.Constraint(new OracleAssertion("SINGLE_OWNER", "spec has exactly one owner", "attr-spec", ConflictId: "truth-ov2"));
    }

    /// <summary>OV3 analogue — the same domain property modelled twice.</summary>
    internal static void Ov3(CaseBuilder c)
    {
        var flag = c.Left.Attribute("attr-isdc", "isDC", "Boolean", "motor");

        c.Right.Class("enum-motortype", "MotorType", Pkg, type: "Enumeration");
        foreach (var literal in new[] { "AC", "DC" })
        {
            c.Right.Create($"lit-{literal.ToLowerInvariant()}", "EnumerationLiteral");
            c.Right.Set($"lit-{literal.ToLowerInvariant()}", "name", literal);
            c.Right.AddRef("enum-motortype", "ownedLiterals", $"lit-{literal.ToLowerInvariant()}");
        }

        var typed = c.Right.Attribute("attr-kind", "kind", "enum-motortype", "motor", typeIsReference: true);
        c.Expect("truth-ov3", "SEMANTIC", "DOMAIN_OVERLAP", new[] { flag[3] }, new[] { typed[3] }, new[] { "motor" },
            note: "No executable constraint distinguishes the representations: outcome UNVERIFIED.");
    }

    /// <summary>OV4 analogue — derivable information added on both sides under one owner.</summary>
    internal static void Ov4(CaseBuilder c)
    {
        var volts = c.Left.Attribute("attr-volts", "volts", "Integer", "device");
        var amperes = c.Left.Attribute("attr-amperes", "amperes", "Integer", "device");
        var power = c.Right.Attribute("attr-power", "powerRating", "Integer", "device");
        c.Expect("truth-ov4", "SEMANTIC", "EQUIVALENT_DOMAIN_KNOWLEDGE", new[] { volts[3], amperes[3] }, new[] { power[3] },
            new[] { "device" }, note: "No executable constraint: outcome UNVERIFIED.");
    }

    /// <summary>V1 analogue — a pulled-up operation becomes visible on a new subtype that must not expose it.</summary>
    internal static void V1(CaseBuilder c)
    {
        c.Requirement("A WindowSensor is a passive device and must not expose the operation getMaxPower().");
        c.Left.RemoveRef("motor", "ownedOperations", "op-maxpower");
        var pulledUp = c.Left.AddRef("device", "ownedOperations", "op-maxpower");
        var sensor = c.Right.Class("sensor", "WindowSensor", Pkg, super: "device");
        c.Expect("truth-v1", "SEMANTIC", "LANGUAGE_CONTRACT_VIOLATION", new[] { pulledUp }, new[] { sensor[2] }, new[] { "device" },
            verifiable: true, note: "Either side restores the contract; the stated requirement does not prefer one.");
        c.Constraint(new OracleAssertion("NOT_INHERITS_OPERATION", "WindowSensor does not expose getMaxPower()", "sensor",
            "op-maxpower", ConflictId: "truth-v1"));
    }

    /// <summary>V2 analogue — a new subtype attaches to the level a concurrent refactoring just split.</summary>
    internal static void V2(CaseBuilder c)
    {
        var operable = c.Left.Class("opwindow", "OperableWindow", Pkg, super: "window");
        c.Left.SetRef("pwindow", "superClass", "opwindow");
        var sunroof = c.Right.Class("sunroof", "Sunroof", Pkg, super: "window");
        c.Expect("truth-v2", "SEMANTIC", "DOMAIN_KNOWLEDGE_VIOLATION", new[] { operable[2] }, new[] { sunroof[2] }, new[] { "window" },
            note: "The useful resolution (re-parent Sunroof) combines both sides and lies outside the binary scope: UNVERIFIED.");
    }

    /// <summary>Adds <paramref name="perBranch"/> unrelated class additions to each branch, with preservation postconditions.</summary>
    internal static void Noise(CaseBuilder c, int perBranch, string tag = "noise")
    {
        for (var i = 1; i <= perBranch; i++)
        {
            var left = $"{tag}-l{i}";
            var right = $"{tag}-r{i}";
            c.Left.Class(left, $"LeftExtra{i}", Pkg);
            c.Right.Class(right, $"RightExtra{i}", Pkg);
            c.Preserve(new OracleAssertion("ELEMENT_ALIVE", $"unrelated addition {left} survives", left));
            c.Preserve(new OracleAssertion("ELEMENT_ALIVE", $"unrelated addition {right} survives", right));
        }
    }

    internal static CaseBuilder Start(string id, string family, string title, string description, string provenance)
    {
        var builder = new CaseBuilder(id, family, title, description, provenance);
        BaseModel(builder.Base);
        return builder;
    }

    private static CaseDefinition Single(string id, string family, string title, string description, Action<CaseBuilder> fragment)
    {
        var builder = Start(id, family, title, description, CaseProvenance.SyntheticAnalogue);
        fragment(builder);
        return builder.Build();
    }

    private static CaseDefinition Combine(string id, string title, int noisePerBranch, params Action<CaseBuilder>[] fragments)
    {
        var builder = Start(id, "COMBINED", title,
            $"{fragments.Length} planted conflict families with {2 * noisePerBranch} unrelated additions.", CaseProvenance.SyntheticAnalogue);
        foreach (var fragment in fragments)
        {
            fragment(builder);
        }

        Noise(builder, noisePerBranch);
        builder.Factor("conflicts", fragments.Length).Factor("noiseAdditions", 2 * noisePerBranch);
        return builder.Build();
    }
}

/// <summary>
/// The seeded scaling generator (dataset B). It varies two factors
/// independently around an unchanged planted conflict: the number of
/// unrelated, unedited model elements and the number of unrelated compatible
/// concurrent operations. Generated names come from a fixed vocabulary that
/// cannot collide with any planted scenario, and every generated variant is
/// labelled <see cref="CaseProvenance.Generated"/> — synthetic, not a real
/// user history. No model is involved in generating or scoring.
/// </summary>
public static class CaseGenerator
{
    private static readonly (string Family, Action<CaseBuilder> Fragment)[] Families =
    {
        ("OV1", SyntheticCaseLibrary.Ov1), ("OV2", SyntheticCaseLibrary.Ov2), ("OV3", SyntheticCaseLibrary.Ov3),
        ("OV4", SyntheticCaseLibrary.Ov4), ("V1", SyntheticCaseLibrary.V1), ("V2", SyntheticCaseLibrary.V2)
    };

    /// <summary>One generated variant.</summary>
    /// <param name="family">OV1…V2.</param>
    /// <param name="extraElements">Unrelated classes (each with two attributes) added to the base and edited by nobody.</param>
    /// <param name="extraOperationsPerBranch">Unrelated compatible class additions per branch.</param>
    /// <param name="seed">Seed; only influences the generated names and attribute counts.</param>
    public static CaseDefinition Generate(string family, int extraElements, int extraOperationsPerBranch, int seed)
    {
        var fragment = Families.First(f => f.Family == family).Fragment;
        var random = new Random(seed);
        var id = $"gen-{family.ToLowerInvariant()}-e{extraElements}-o{extraOperationsPerBranch}-s{seed}";
        var builder = SyntheticCaseLibrary.Start(id, family, $"{family} with controlled noise",
            $"Planted {family} analogue with {extraElements} unrelated elements and {2 * extraOperationsPerBranch} unrelated concurrent additions (seed {seed}).",
            CaseProvenance.Generated);

        for (var i = 1; i <= extraElements; i++)
        {
            var classId = $"aux-{i}";
            builder.Base.Class(classId, $"Auxiliary{random.Next(1000, 9999)}", "pkg");
            for (var a = 1; a <= 2; a++)
            {
                builder.Base.Attribute($"{classId}-a{a}", $"field{random.Next(100, 999)}", "String", classId);
            }
        }

        fragment(builder);
        SyntheticCaseLibrary.Noise(builder, extraOperationsPerBranch, "gen");
        builder.Factor("extraElements", extraElements).Factor("extraOperationsPerBranch", extraOperationsPerBranch).Factor("seed", seed);
        return builder.Build();
    }

    /// <summary>
    /// The default generated matrix: six families × five noise levels = 30
    /// variants per seed (the proposal's "30 controlled conditions").
    /// </summary>
    public static IReadOnlyList<CaseDefinition> Matrix(int seed)
    {
        var levels = new[] { (0, 1), (10, 1), (40, 1), (10, 4), (40, 8) };
        return Families.SelectMany(f => levels.Select(l => Generate(f.Family, l.Item1, l.Item2, seed))).ToList();
    }
}
