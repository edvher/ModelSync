using System.Text.Json.Nodes;
using ModelSync.Core;
using ModelSync.Research;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using ModelSync.Research.Selection;
using Xunit;

namespace ModelSync.Tests.Optimization;

/// <summary>
/// B1 — the compact, reversible change view: bundles partition the recorded operations, keep
/// their order and identity, never hide history, and are presentation only.
/// </summary>
public class ChangeBundleTests
{
    private static CaseBuilder Model()
    {
        var b = new CaseBuilder("bundle-test", "TEST", "bundle test", "self-authored", CaseProvenance.SyntheticControl);
        b.Base.Package("pkg", "Root");
        b.Base.Class("motor", "Motor", "pkg");
        b.Base.Class("heater", "Heater", "pkg");
        b.Base.Attribute("attr-rpm", "rpm", "Integer", "motor");
        return b;
    }

    private static FrozenMerge Freeze(CaseBuilder b) =>
        MergeFreezer.FromHistories(b.Base.Operations, b.Left.Operations, b.Right.Operations);

    private static IEnumerable<CaseDefinition> EveryCase() =>
        SyntheticCaseLibrary.All().Concat(SyntheticCaseLibrary.History()).Concat(CaseGenerator.Matrix(42));

    // ------------------------------------------------------------------ identity and alias preservation

    [Fact]
    public void EveryOperation_OfEveryCase_BelongsToExactlyOneEffectOfOneBundle()
    {
        foreach (var definition in EveryCase())
        {
            var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
            var view = BundleView.Build(frozen);
            foreach (var branch in new[] { Branch.Left, Branch.Right })
            {
                var ops = frozen.Ops(branch).Select(o => o.Id).ToList();
                var inBundles = view.Of(branch).SelectMany(b => b.SourceOperationIds).ToList();
                var inEffects = view.Of(branch).SelectMany(b => b.Effects).SelectMany(e => e.SourceOperationIds).ToList();
                Assert.Equal(ops.OrderBy(x => x, StringComparer.Ordinal), inBundles.OrderBy(x => x, StringComparer.Ordinal));
                Assert.Equal(ops.OrderBy(x => x, StringComparer.Ordinal), inEffects.OrderBy(x => x, StringComparer.Ordinal));
                Assert.Equal(inEffects.Count, inEffects.Distinct().Count());

                foreach (var op in frozen.Ops(branch))
                {
                    var effect = view.Of(op.Id);
                    Assert.Contains(op.Id, effect.SourceOperationIds);
                    Assert.Equal(branch, effect.Branch);
                    Assert.Same(effect, view.Atom(effect.Id));
                    Assert.Contains(effect, view.Bundle(effect.BundleId)!.Effects);
                }

                // Order is the recorded order: inside an effect, and of the bundles themselves.
                foreach (var effect in view.Of(branch).SelectMany(b => b.Effects))
                {
                    Assert.Equal(effect.Events.Select(e => e.Sequence).OrderBy(s => s), effect.Events.Select(e => e.Sequence));
                    Assert.Equal(effect.SourceOperationIds, effect.Events.Select(e => e.OperationId));
                }

                Assert.Equal(view.Of(branch).Select(b => b.FirstSequence).OrderBy(s => s), view.Of(branch).Select(b => b.FirstSequence));
            }
        }
    }

    [Fact]
    public void TheView_IsDeterministic_AndItsSerializationIsByteStable()
    {
        foreach (var definition in SyntheticCaseLibrary.All())
        {
            string Render()
            {
                var view = BundleView.Build(CaseRuntime.Materialize(definition.Case).Freeze());
                return string.Join("\n", view.Bundles.Select(b => Canonical.SerializeNode(BundleSerializer.Net(b)) + Canonical.SerializeNode(BundleSerializer.Events(b))));
            }

            Assert.Equal(Render(), Render());
        }
    }

    [Fact]
    public void NativeConflicts_MapToEffectsOfBothBranches_AndReplayStillUsesTheOriginals()
    {
        foreach (var definition in EveryCase())
        {
            var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
            var before = frozen.NativeConflicts.Select(c => (c.Id, c.LeftOperationId, c.RightOperationId)).ToList();
            var view = BundleView.Build(frozen);
            foreach (var conflict in frozen.NativeConflicts)
            {
                Assert.Equal(Branch.Left, view.Of(conflict.LeftOperationId).Branch);
                Assert.Equal(Branch.Right, view.Of(conflict.RightOperationId).Branch);
            }

            // Building the view changes nothing it was built from.
            Assert.Equal(before, frozen.NativeConflicts.Select(c => (c.Id, c.LeftOperationId, c.RightOperationId)).ToList());
        }
    }

    // ------------------------------------------------------------------ causal grouping

    [Fact]
    public void ACreatedFeature_IsOneBundle_OfCreateNameTypeAndAttach()
    {
        var b = Model();
        var ops = b.Left.Attribute("attr-watt", "wattage", "Integer", "heater");
        var view = BundleView.Build(Freeze(b));

        var bundle = Assert.Single(view.Of(Branch.Left));
        Assert.Equal(BundleKinds.CreateElement, bundle.Kind);
        Assert.Equal("attr-watt", bundle.ElementId);
        Assert.Equal("Attribute", bundle.ElementTypeId);
        Assert.Equal(ops, bundle.SourceOperationIds);
        Assert.Empty(bundle.OwnersBefore);
        Assert.Equal(new[] { "heater" }, bundle.OwnersAfter);
        Assert.Equal(4, bundle.Effects.Count);

        var attach = bundle.Effects.Single(e => e.Kind == EffectKinds.SetMember);
        Assert.Equal("heater", attach.ElementId);
        Assert.Equal("ref:attr-watt", attach.Key);
        Assert.Equal(("absent", "present"), (attach.Old, attach.New));
        Assert.Equal(new[] { ops[3] }, attach.SourceOperationIds);
    }

    [Fact]
    public void EditsOfOneClass_AreNotGrouped_MerelyBecauseTheyShareTheClass()
    {
        var b = Model();
        var rename = b.Left.Set("motor", "name", "ElectricMotor");
        var doc = b.Left.Set("motor", "documentation", "drives the window");
        var created = b.Left.Attribute("attr-volts", "volts", "Integer", "motor");
        var view = BundleView.Build(Freeze(b));

        Assert.Equal(3, view.Of(Branch.Left).Count());
        Assert.Equal(BundleKinds.PropertyUpdate, view.Bundle(view.Of(rename).BundleId)!.Kind);
        Assert.Equal(BundleKinds.PropertyUpdate, view.Bundle(view.Of(doc).BundleId)!.Kind);
        Assert.NotEqual(view.Of(rename).BundleId, view.Of(doc).BundleId);
        // The attach writes a slot of the class, but it is about the attribute.
        Assert.Equal(view.Of(created[0]).BundleId, view.Of(created[3]).BundleId);
    }

    [Fact]
    public void AMove_IsOneBundle_WithTheOldAndTheNewOwner_AndARenameStaysSeparate()
    {
        var b = Model();
        var detach = b.Left.RemoveRef("motor", "ownedAttributes", "attr-rpm");
        var rename = b.Left.Set("attr-rpm", "name", "revolutions");
        var attach = b.Left.AddRef("heater", "ownedAttributes", "attr-rpm");
        var view = BundleView.Build(Freeze(b));

        var move = view.Bundle(view.Of(detach).BundleId)!;
        Assert.Equal(BundleKinds.Move, move.Kind);
        Assert.Equal("attr-rpm", move.ElementId);
        Assert.Equal(new[] { detach, attach }, move.SourceOperationIds);
        Assert.Equal(new[] { "motor" }, move.OwnersBefore);
        Assert.Equal(new[] { "heater" }, move.OwnersAfter);
        Assert.Equal(BundleKinds.PropertyUpdate, view.Bundle(view.Of(rename).BundleId)!.Kind);

        // Bundles interleave, their order is that of their first operation.
        Assert.Equal(new[] { move.Id, view.Of(rename).BundleId }, view.Of(Branch.Left).Select(x => x.Id));
        var owners = BundleSerializer.Net(move)["owners"]!;
        Assert.Equal("motor", owners["before"]![0]!.GetValue<string>());
        Assert.Equal("heater", owners["after"]![0]!.GetValue<string>());
    }

    [Fact]
    public void DistinctElementsWithTheSameName_StayDistinctBundles()
    {
        var b = Model();
        var first = b.Left.Class("sensor-a", "Sensor", "pkg");
        var second = b.Left.Class("sensor-b", "Sensor", "pkg");
        var view = BundleView.Build(Freeze(b));

        Assert.Equal(2, view.Of(Branch.Left).Count());
        Assert.NotEqual(view.Of(first[0]).BundleId, view.Of(second[0]).BundleId);
        Assert.All(view.Of(Branch.Left), bundle => Assert.Equal(BundleKinds.CreateElement, bundle.Kind));
    }

    [Fact]
    public void ADependency_IsALinkBetweenBundles_NotMembership()
    {
        var b = Model();
        var type = b.Left.Class("unit", "Unit", "pkg");
        var attribute = b.Left.Attribute("attr-u", "unit", "unit", "motor", typeIsReference: true);
        var view = BundleView.Build(Freeze(b));

        var created = view.Bundle(view.Of(attribute[0]).BundleId)!;
        Assert.Equal(new[] { type[0] }, created.DependencyOperationIds);
        Assert.Equal(new[] { view.Of(type[0]).BundleId }, created.DependsOn);
        Assert.DoesNotContain(type[0], created.SourceOperationIds);
    }

    // ------------------------------------------------------------------ history is never compacted away

    [Fact]
    public void SameSlotWrites_InterleavedWithIndependentWrites_AreOneEffect_InRecordedOrder()
    {
        var b = Model();
        var w1 = b.Left.Set("motor", "name", "Engine");
        var other = b.Left.Set("heater", "name", "Radiator");
        var w2 = b.Left.Set("motor", "name", "Drive");
        var view = BundleView.Build(Freeze(b));

        var effect = view.Of(w1);
        Assert.Same(effect, view.Of(w2));
        Assert.Equal(new[] { w1, w2 }, effect.SourceOperationIds);
        Assert.Equal(("Motor", "Drive"), (effect.Old, effect.New));
        Assert.Contains(EffectFlags.IntermediateValues, effect.Flags);
        Assert.NotEqual(effect.BundleId, view.Of(other).BundleId);

        // The net view keeps the intermediate value, because the flag says there is one.
        var net = BundleSerializer.Net(view.Bundle(effect.BundleId)!)["effects"]![0]!;
        Assert.Equal(new[] { "Engine", "Drive" }, net["events"]!.AsArray().Select(e => e!["after"]!.GetValue<string>()));
    }

    [Fact]
    public void ANetZeroChange_IsExplicit_AndKeepsItsHistory()
    {
        var b = Model();
        var away = b.Left.Set("motor", "name", "Engine");
        var back = b.Left.Set("motor", "name", "Motor");
        var view = BundleView.Build(Freeze(b));

        var effect = view.Of(away);
        Assert.Equal(new[] { away, back }, effect.SourceOperationIds);
        Assert.Equal(effect.Old, effect.New);
        Assert.Contains(EffectFlags.NetZero, effect.Flags);
        Assert.Contains(EffectFlags.IntermediateValues, effect.Flags);
        Assert.True(view.Bundle(effect.BundleId)!.IsNetZero);
        Assert.NotNull(BundleSerializer.Net(view.Bundle(effect.BundleId)!)["effects"]![0]!["events"]);
    }

    [Fact]
    public void AReferenceRoundTrip_ShowsTheTransientEndpoint()
    {
        var b = Model();
        b.Base.SetRef("attr-rpm", "unit", "motor");
        var away = b.Left.SetRef("attr-rpm", "unit", "heater");
        b.Left.SetRef("attr-rpm", "unit", "motor");
        var effect = BundleView.Build(Freeze(b)).Of(away);

        Assert.Contains(EffectFlags.NetZero, effect.Flags);
        Assert.Contains(EffectFlags.TransientReference, effect.Flags);
        Assert.Equal(new[] { "motor" }, effect.ReferenceEndpoints);
        Assert.Equal(new[] { "heater" }, effect.TransientEndpoints);
    }

    [Fact]
    public void DeleteAndRestore_IsOneLifecycleEffect_AndWritesAcrossItAreNotFolded()
    {
        var b = Model();
        var before = b.Left.Set("heater", "name", "Radiator");
        var delete = b.Left.Delete("heater");
        var restore = b.Left.Create("heater", "Class");
        var after = b.Left.Set("heater", "name", "Heater");
        var view = BundleView.Build(Freeze(b));

        var life = view.Of(delete);
        Assert.Same(life, view.Of(restore));
        Assert.Equal(EffectKinds.Lifecycle, life.Kind);
        Assert.Contains(EffectFlags.DeleteRestore, life.Flags);
        Assert.Contains(EffectFlags.NetZero, life.Flags);
        Assert.Equal(BundleKinds.Lifecycle, view.Bundle(life.BundleId)!.Kind);

        // A delete starts a new lifetime: the two writes of the name are two effects.
        Assert.NotSame(view.Of(before), view.Of(after));
        Assert.Equal(new[] { before }, view.Of(before).SourceOperationIds);
        Assert.Equal(new[] { after }, view.Of(after).SourceOperationIds);
    }

    [Fact]
    public void ACreatedAndDeletedElement_IsFlagged_NotDropped()
    {
        var b = Model();
        var ops = b.Left.Attribute("attr-tmp", "temporary", "Integer", "motor");
        var delete = b.Left.Delete("attr-tmp");
        var view = BundleView.Build(Freeze(b));

        var bundle = Assert.Single(view.Of(Branch.Left));
        Assert.Contains(delete, bundle.SourceOperationIds);
        Assert.Contains(EffectFlags.CreatedAndDeleted, view.Of(ops[0]).Flags);
    }

    [Fact]
    public void ListItems_KeepIdentityAnchorAndTombstone_EvenWithDuplicateValues()
    {
        Operation Op(int n, OperationType type, Func<Operation, Operation> with) => with(new Operation
        {
            Id = Canonical.DeterministicGuid($"list-test|{n}"), Type = type, ElementId = "motor", PropertyName = "steps",
            Timestamp = DateTimeOffset.UnixEpoch
        });

        var b = Model();
        var left = new[]
        {
            Op(1, OperationType.InsertListItem, o => o with { ItemId = "i1", Value = PropertyValue.String("check") }),
            Op(2, OperationType.InsertListItem, o => o with { ItemId = "i2", AfterItemId = "i1", Value = PropertyValue.String("check") }),
            Op(3, OperationType.RemoveListItem, o => o with { ItemId = "i1" })
        };
        var frozen = MergeFreezer.FromHistories(b.Base.Operations, left, Array.Empty<Operation>());
        var view = BundleView.Build(frozen);

        var bundle = Assert.Single(view.Of(Branch.Left));
        Assert.Equal(BundleKinds.CollectionEdit, bundle.Kind);
        Assert.Equal(2, bundle.Effects.Count); // one per item identity, although the values are equal

        var first = view.Of("L-0001");
        Assert.Same(first, view.Of("L-0003"));
        Assert.Equal("i1", first.Key);
        Assert.Contains(EffectFlags.Tombstone, first.Flags);
        Assert.Equal("removed", first.New);

        var second = view.Of("L-0002");
        Assert.Equal(("i2", "i1"), (second.Key, second.AnchorItemId));
        Assert.Equal("check", second.New);

        var net = BundleSerializer.Net(bundle)["effects"]!.AsArray();
        Assert.Equal(new[] { "i1", "i2" }, net.Select(e => e!["item"]!.GetValue<string>()));
        Assert.Equal("i1", net[1]!["after"]!.GetValue<string>());
        Assert.NotNull(net[0]!["events"]); // the tombstone keeps its events in the net view
    }

    // ------------------------------------------------------------------ the arms that only change the representation

    [Theory]
    [InlineData(SelectionMethods.OperationGuided, SelectionMethods.OperationGuidedCompact)]
    [InlineData(SelectionMethods.OperationsFull, SelectionMethods.OperationsCompactFull)]
    [InlineData(SelectionMethods.ChangedOnly, SelectionMethods.ChangedCompact)]
    public void ACompactArm_SelectsWhatItsLegacyArmSelects_ClosedOverBundles(string legacy, string compact)
    {
        foreach (var definition in SyntheticCaseLibrary.All())
        {
            var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
            var a = NativeSelector.Select(frozen, legacy);
            var c = NativeSelector.Select(frozen, compact);

            Assert.Equal(a.Candidates.Count, c.Candidates.Count);
            Assert.NotNull(c.Bundles);
            foreach (var candidate in a.Candidates)
            {
                // Every operation the legacy candidate carries is carried by one compact candidate.
                var match = c.Candidates.Single(x => candidate.Left.All(c.SourceOperations(x, Branch.Left).Contains) &&
                                                     candidate.Right.All(c.SourceOperations(x, Branch.Right).Contains));
                Assert.Equal(candidate.Elements, match.Elements);
            }
        }
    }

    [Fact]
    public void TheStateCompactArm_NeverSeesOperationHistory()
    {
        foreach (var definition in SyntheticCaseLibrary.All().Concat(SyntheticCaseLibrary.History()))
        {
            var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
            foreach (var method in new[] { SelectionMethods.StateCompact, SelectionMethods.StateScopedV2 })
            {
                var selection = NativeSelector.Select(frozen, method);
                Assert.Null(selection.Bundles);
                Assert.All(selection.Units, unit => Assert.NotNull(unit.Change));
                foreach (var task in new ModelSync.Research.Context.CompactContextBuilder(frozen, selection).BuildAll())
                {
                    var payload = JsonNode.Parse(task.PayloadJson)!;
                    Assert.Equal("state-differences", payload["representation"]!.GetValue<string>());
                    foreach (var alias in frozen.AllOps.Select(o => o.Id))
                    {
                        Assert.DoesNotContain($"\"{alias}\"", task.PayloadJson);
                    }

                    Assert.DoesNotContain("\"events\"", task.PayloadJson);
                    Assert.DoesNotContain("\"seq\"", task.PayloadJson);
                }
            }
        }
    }
}
