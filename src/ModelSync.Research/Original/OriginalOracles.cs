using ModelSync.Research.Evaluation;

namespace ModelSync.Research.Original;

/// <summary>
/// The hand-authored oracles of the original cases.
///
/// Each published scenario family is described once, as selectors over the
/// interpreted change reports: stable source GUIDs for elements of the base
/// model, and (kind, name, owner) for elements a branch adds — the combined
/// cases re-create the same scenarios with fresh GUIDs. The selectors state
/// what the family is about; they do not consult the conflict detector, the
/// candidate selector or any model output, and the published model responses
/// in the source repository are not read here at all.
///
/// What is and is not claimed:
/// <list type="bullet">
/// <item>Category and type follow the publication: OV1 is syntactic, the other five are semantic.</item>
/// <item>The evidence is the smallest set of operations that states the scenario; where more than
///   one such set exists the others are declared as alternatives.</item>
/// <item>The source gives no requirement text and no preferred resolution. No requirement is
///   invented, both sides are allowed, and every semantic outcome is UNVERIFIED.</item>
/// <item>A conflict that is visible in the published change reports but was not labelled by the
///   authors is listed with origin <c>ARTIFACT_OBSERVED</c> and kept apart in the reports.</item>
/// </list>
/// </summary>
public static class OriginalOracles
{
    // Elements of the published base model (source GUIDs, normalized).
    public const string ElectricHeater = "2A33763C-DE84-4B49-A5F2-7C3449CF8C27";
    public const string ElectricalDevice = "AF2B79EB-E7D1-4907-ADD6-6E7D0DA05238";
    public const string MotorTypeAttribute = "E27D3922-101D-4A84-968E-0899138E8BEB";
    public const string Window = "5D55FA94-67FE-4397-B58D-A518B40620AB";
    public const string ControllerVendorAssociation = "A57924A1-8144-429C-8E9E-38627265E29E";

    public const string Published = "PUBLISHED_FAMILY";
    public const string ArtifactObserved = "ARTIFACT_OBSERVED";

    /// <summary>One branch as the selectors see it.</summary>
    private sealed class View
    {
        private readonly InterpretedDiff _diff;
        private readonly IReadOnlyList<IReadOnlyList<string>> _aliases;

        public View(string side, InterpretedDiff diff, IReadOnlyList<IReadOnlyList<string>> aliases)
        {
            Side = side;
            _diff = diff;
            _aliases = aliases;
        }

        public string Side { get; }

        /// <summary>The delete operation of a removed base element.</summary>
        public string? Removal(string id) => Index(e => e.Kind == EditKind.Remove && e.NodeId == id) is { } i ? _aliases[i][^1] : null;

        /// <summary>The operation that sets a property of a base element.</summary>
        public string? Change(string id, string property) =>
            Index(e => e.Kind == EditKind.Set && e.NodeId == id && e.Property == property) is { } i ? _aliases[i][0] : null;

        /// <summary>Added nodes matching a predicate.</summary>
        public IReadOnlyList<Added> Additions(Func<UmlNode, bool> predicate) => _diff.Edits
            .Select((e, i) => (e, i)).Where(x => x.e.Kind == EditKind.Add && predicate(x.e.Node!))
            .Select(x => new Added(x.e.Node!, _aliases[x.i])).ToList();

        public Added? Addition(Func<UmlNode, bool> predicate) => Additions(predicate) is { Count: 1 } one ? one[0] : null;

        private int? Index(Func<GraphEdit, bool> predicate)
        {
            for (var i = 0; i < _diff.Edits.Count; i++)
            {
                if (predicate(_diff.Edits[i]))
                {
                    return i;
                }
            }

            return null;
        }
    }

    /// <summary>An added node with the operations that wrote it: create, name, properties (sorted), attach.</summary>
    private sealed record Added(UmlNode Node, IReadOnlyList<string> Aliases)
    {
        /// <summary>The operation that attaches the node to its owner.</summary>
        public string Attach => Aliases[^1];

        /// <summary>The operation that sets one of the node's properties.</summary>
        public string Property(string name)
        {
            var index = Node.Properties.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList().IndexOf(name);
            return Aliases[1 + (Node.Name.Length > 0 ? 1 : 0) + index];
        }
    }

    /// <summary>
    /// Adds the expected conflicts of the given families to the case under
    /// construction. Returns <c>AUTHORED</c>, or <c>INCOMPLETE: …</c> naming
    /// the families whose scenario could not be located in the imported
    /// change reports (their conflicts are then missing from the oracle and
    /// the case must not be scored as if they were absent).
    /// </summary>
    public static string Author(CaseBuilder builder, IReadOnlyList<string> families, UmlGraph baseGraph,
        InterpretedDiff left, IReadOnlyList<IReadOnlyList<string>> leftAliases,
        InterpretedDiff right, IReadOnlyList<IReadOnlyList<string>> rightAliases)
    {
        var l = new View("LEFT", left, leftAliases);
        var r = new View("RIGHT", right, rightAliases);
        var missing = new List<string>();
        foreach (var family in families)
        {
            // A scenario is described for (first, second); the published cases use both orientations.
            Func<View, View, Action<CaseBuilder>?> scenario = family switch
            {
                "OV1" => Ov1,
                "OV2" => Ov2,
                "OV3" => Ov3,
                "OV4" => Ov4,
                "V1" => V1,
                "V2" => V2,
                _ => (_, _) => null
            };
            var forward = scenario(l, r);
            var backward = scenario(r, l);
            if (forward is not null && backward is null)
            {
                forward(builder);
            }
            else if (backward is not null && forward is null)
            {
                backward(builder);
            }
            else
            {
                missing.Add(family);
            }
        }

        if (families.Count > 1)
        {
            Noise(builder, l);
            Noise(builder, r);
        }

        return missing.Count == 0 ? "AUTHORED" : "INCOMPLETE: " + string.Join(", ", missing);
    }

    private static (string[] Left, string[] Right) Orient(View first, IEnumerable<string> firstOps, IEnumerable<string> secondOps) =>
        first.Side == "LEFT" ? (firstOps.ToArray(), secondOps.ToArray()) : (secondOps.ToArray(), firstOps.ToArray());

    private static void Expect(CaseBuilder builder, View first, string id, string kind, string type,
        IEnumerable<string> firstOps, IEnumerable<string> secondOps, IEnumerable<string> elements, string note, string origin = Published)
    {
        var (leftOps, rightOps) = Orient(first, firstOps, secondOps);
        builder.Expect(id, kind, type, leftOps, rightOps, elements, note: note).Origin(origin);
    }

    private static void Or(CaseBuilder builder, View first, IEnumerable<string> firstOps, IEnumerable<string> secondOps, IEnumerable<string> elements)
    {
        var (leftOps, rightOps) = Orient(first, firstOps, secondOps);
        builder.OrEvidence(leftOps, rightOps, elements);
    }

    /// <summary>OV1 — one branch removes class ElectricHeater, the other adds an attribute to it.</summary>
    private static Action<CaseBuilder>? Ov1(View remover, View extender)
    {
        var removal = remover.Removal(ElectricHeater);
        var attribute = extender.Addition(n => n.Kind == UmlKinds.Attribute && n.OwnerId == ElectricHeater);
        if (removal is null || attribute is null)
        {
            return null;
        }

        return builder =>
        {
            Expect(builder, remover, "truth-ov1", "SYNTACTIC", "CONTRADICTING_CHANGE", new[] { removal }, new[] { attribute.Attach },
                new[] { ElectricHeater }, "The source states no preferred side.");
            builder.ExpectedMandatoryGroups++;
        };
    }

    /// <summary>
    /// OV2 — the attribute <c>specification</c> is replaced by an association class in one branch and
    /// by a separate class with two associations in the other. Both branches add a class named
    /// Specification; the association-class branch keeps (and re-multiplies) the controller–vendor
    /// association, the other one removes it.
    /// </summary>
    private static Action<CaseBuilder>? Ov2(View associationClass, View separateClass)
    {
        var first = associationClass.Addition(n => n.Kind == UmlKinds.Class && n.Name == "Specification");
        var second = separateClass.Addition(n => n.Kind == UmlKinds.Class && n.Name == "Specification");
        var lower = associationClass.Change(ControllerVendorAssociation, "targetLower");
        var upper = associationClass.Change(ControllerVendorAssociation, "targetUpper");
        var removal = separateClass.Removal(ControllerVendorAssociation);
        if (first is null || second is null || removal is null || (lower is null && upper is null))
        {
            return null;
        }

        return builder =>
        {
            Expect(builder, associationClass, "truth-ov2", "SEMANTIC", "EQUIVALENT_LANGUAGE_CONSTRUCTS", new[] { first.Attach }, new[] { second.Attach },
                new[] { first.Node.Id, second.Node.Id }, "Either representation is acceptable; the source states no preferred side.");

            // Visible in the published change reports, not labelled by the authors: one branch changes
            // the multiplicity of the controller–vendor association, the other removes that association.
            var changes = new[] { lower, upper }.Where(c => c is not null).Select(c => c!).ToList();
            Expect(builder, associationClass, "truth-ov2-association", "SYNTACTIC", "CONTRADICTING_CHANGE", new[] { changes[0] }, new[] { removal },
                new[] { ControllerVendorAssociation },
                "Delete/modify on the controller–vendor association; present in the published change reports, not labelled in the publication.",
                ArtifactObserved);
            foreach (var other in changes.Skip(1))
            {
                Or(builder, associationClass, new[] { other }, new[] { removal }, new[] { ControllerVendorAssociation });
            }

            builder.ExpectedMandatoryGroups++;
        };
    }

    /// <summary>
    /// OV3 — the boolean attribute <c>type</c> of ElectricMotor is renamed to DC in one branch and
    /// re-typed to a new enumeration with a literal DC in the other: the same fact modelled twice.
    /// </summary>
    private static Action<CaseBuilder>? Ov3(View renamer, View retyper)
    {
        var rename = renamer.Change(MotorTypeAttribute, "name");
        var retype = retyper.Change(MotorTypeAttribute, "type");
        if (rename is null || retype is null)
        {
            return null;
        }

        var literal = retyper.Addition(n => n.Kind == UmlKinds.EnumerationLiteral && n.Name == "DC");
        return builder =>
        {
            Expect(builder, renamer, "truth-ov3", "SEMANTIC", "DOMAIN_OVERLAP", new[] { rename }, new[] { retype },
                new[] { MotorTypeAttribute }, "No executable constraint distinguishes the representations: outcome UNVERIFIED.");
            if (literal is not null)
            {
                Or(builder, renamer, new[] { rename }, new[] { literal.Attach }, new[] { MotorTypeAttribute });
            }
        };
    }

    /// <summary>
    /// OV4 — one branch adds <c>powerRating</c> to ElectricalDevice, the other adds the quantities it
    /// can be derived from. The power is stated directly by <c>watts</c>, or by voltage and current together.
    /// </summary>
    private static Action<CaseBuilder>? Ov4(View rating, View quantities)
    {
        Added? Attribute(View view, params string[] names) =>
            view.Addition(n => n.Kind == UmlKinds.Attribute && n.OwnerId == ElectricalDevice && names.Contains(n.Name));

        var power = Attribute(rating, "powerRating");
        var watts = Attribute(quantities, "watts");
        var volts = Attribute(quantities, "volts", "voltage");
        var ampere = Attribute(quantities, "ampere");
        if (power is null || (watts is null && (volts is null || ampere is null)))
        {
            return null;
        }

        return builder =>
        {
            var sets = new List<string[]>();
            if (watts is not null)
            {
                sets.Add(new[] { watts.Attach });
            }

            if (volts is not null && ampere is not null)
            {
                sets.Add(new[] { ampere.Attach, volts.Attach });
            }

            Expect(builder, rating, "truth-ov4", "SEMANTIC", "EQUIVALENT_DOMAIN_KNOWLEDGE", new[] { power.Attach }, sets[0],
                new[] { ElectricalDevice }, "No executable constraint: outcome UNVERIFIED.");
            foreach (var other in sets.Skip(1))
            {
                Or(builder, rating, new[] { power.Attach }, other, new[] { ElectricalDevice });
            }
        };
    }

    /// <summary>
    /// V1 — one branch adds an operation to ElectricalDevice, the other adds a new class that
    /// specializes ElectricalDevice and thereby inherits it.
    /// </summary>
    private static Action<CaseBuilder>? V1(View operationAdder, View specializer)
    {
        var operation = operationAdder.Addition(n => n.Kind == UmlKinds.Operation && n.OwnerId == ElectricalDevice);
        var added = specializer.Additions(n => UmlKinds.IsClassifier(n.Kind)).Select(a => a.Node.Id).ToHashSet(StringComparer.Ordinal);
        var generalization = specializer.Addition(n => n.Kind == UmlKinds.Generalization &&
            n.Properties.GetValueOrDefault("general") == UmlNode.RefPrefix + ElectricalDevice && n.OwnerId is not null && added.Contains(n.OwnerId));
        if (operation is null || generalization is null)
        {
            return null;
        }

        return builder =>
        {
            Expect(builder, operationAdder, "truth-v1", "SEMANTIC", "LANGUAGE_CONTRACT_VIOLATION", new[] { operation.Attach },
                new[] { generalization.Property("general") }, new[] { ElectricalDevice },
                "The source gives no requirement text; nothing is executable: outcome UNVERIFIED.");
            Or(builder, operationAdder, new[] { operation.Attach }, new[] { generalization.Attach }, new[] { ElectricalDevice });
        };
    }

    /// <summary>
    /// V2 — one branch inserts a class OperableWindow between Window and its subclasses, the other
    /// adds a class Sunroof directly below Window.
    /// </summary>
    private static Action<CaseBuilder>? V2(View refactorer, View extender)
    {
        Added? Below(View view, string className)
        {
            var cls = view.Addition(n => n.Kind == UmlKinds.Class && n.Name == className);
            return cls is null ? null : view.Addition(n => n.Kind == UmlKinds.Generalization && n.OwnerId == cls.Node.Id &&
                n.Properties.GetValueOrDefault("general") == UmlNode.RefPrefix + Window);
        }

        var operable = Below(refactorer, "OperableWindow");
        var sunroof = Below(extender, "Sunroof");
        if (operable is null || sunroof is null)
        {
            return null;
        }

        return builder =>
        {
            Expect(builder, refactorer, "truth-v2", "SEMANTIC", "DOMAIN_KNOWLEDGE_VIOLATION", new[] { operable.Property("general") },
                new[] { sunroof.Property("general") }, new[] { Window },
                "The useful resolution (re-parent Sunroof) combines both sides and lies outside the binary scope: UNVERIFIED.");
            Or(builder, refactorer, new[] { operable.Property("general") }, new[] { sunroof.Attach }, new[] { Window });
            Or(builder, refactorer, new[] { operable.Attach }, new[] { sunroof.Property("general") }, new[] { Window });
            Or(builder, refactorer, new[] { operable.Attach }, new[] { sunroof.Attach }, new[] { Window });
        };
    }

    /// <summary>
    /// The unrelated changes of the combined cases: attributes added to classes no scenario is
    /// about, and added associations. Every merge must keep them.
    /// </summary>
    private static void Noise(CaseBuilder builder, View view)
    {
        foreach (var added in view.Additions(n =>
                     (n.Kind == UmlKinds.Attribute && n.OwnerId is not (ElectricHeater or ElectricalDevice)) || n.Kind == UmlKinds.Association))
        {
            builder.Preserve(new OracleAssertion("ELEMENT_ALIVE",
                $"unrelated {added.Node.Kind.ToLowerInvariant()} '{added.Node.Name}' added by {view.Side} survives", added.Node.Id));
        }
    }
}
