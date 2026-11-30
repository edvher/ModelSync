# Design decisions and deviations

Decisions taken while implementing the research kit, with the reason for
each. Where the specification left a choice open or the native engine forced
one, it is recorded here rather than hidden in code.

## D1 — LEFT is the private workspace, RIGHT is the public branch

The contract speaks of two workspaces; ModelSync merges a private workspace
with the public branch. A frozen merge is therefore *workspace × public*, and
LEFT ≙ `ChildWins`, RIGHT ≙ `ParentWins`. Two concurrent modellers meet by one
committing first. No second merge topology was invented.

## D2 — One additive extension point in the core instead of a new merge engine

`Update` applies one global strategy and has no preview or stale-head check.
Rather than changing it, the core gained `Freeze` (read-only) and
`ApplyMergeTransaction` (atomic, pinned, idempotent), and the rebase step that
both share was extracted unchanged. `Update` keeps its behaviour; all 223
prior tests pass untouched, and a characterization test shows that all-LEFT /
all-RIGHT through the new path equals native `Update` for every case.

The core does not judge the operations it is handed; that is the host's gate.
This keeps the core free of research policy, and convergence does not depend
on it (every replica replays the same sequence).

## D3 — Which native conflicts are "mandatory"

The detector's output is richer than "conflict / no conflict". Three classes
are derived from it (`NativeDecisionNeed`): pseudo conflicts need nothing;
list re-anchoring repairs are strategy-independent and are generated
automatically; everything else that requires a resolution needs a LEFT/RIGHT
choice. Asking an analyst to "choose a side" for a repair whose two sides are
identical would manufacture a decision that does not exist.

## D4 — Group kind comes from the host, never from the analyst's label

A finding carries the analyst's `kind`, but it is only logged. A group is
SYNTACTIC, MIXED or SEMANTIC purely by whether it contains mandatory native
conflicts and/or findings. An analyst cannot relabel a mandatory conflict as
semantic to gain the right to abstain.

## D5 — Compensation by counterfactual replay

The specification asks for generic reversible-effect handling and forbids
case-specific undo functions. The generator replays the merge without the
rejected operations and expresses the per-slot difference as native
operations. It knows slots, not scenarios. What native semantics cannot
express (re-adding a removed list item) is `UNSUPPORTED`.

Consequence to be aware of: a LEFT/RIGHT decision on a semantic group undoes
*everything the finding cites* on the losing side, plus dependents. A finding
that cites too much therefore removes too much. The benchmark makes this
measurable through the preservation metric instead of hiding it.

## D6 — Deterministic ids for transactions and resolution operations

Plan ids, the transaction id and the ids of resolution operations are hashes
of the pinned heads and the side choices. Composing the same decisions twice
yields the same operations, which is what makes a retried publish idempotent
and a preview reproducible.

## D7 — Aliases instead of GUIDs in everything an analyst or oracle sees

Operations are addressed as `L-0001`, `R-0001` (branch order). Payloads,
findings, oracles and reports are stable across runs and machines, and no
random identifier inflates a prompt. The native GUIDs stay in the records for
replay.

## D8 — Containment is a policy vocabulary

The core has no containment flag. The selector is told which properties mean
ownership (`ContainerProperties`, `OwnerProperties`). Defaults match the
synthetic cases; other models need their own vocabulary. Hub detection is a
structural rule (a root that owns containers), not a list of names.

## D9 — State-based baselines are given a fair diff

The state arms compare collections member-wise and seed "static" pairs only
for single-valued slots and existence. A first version treated a changed
collection as "all members changed", which bloated the state-scoped contexts
and blocked runs with `CONTEXT_LIMIT`; that handicapped the baseline unfairly
and was corrected. The archived run uses the corrected version.

## D10 — Failures block; they are never read as "no conflict"

A candidate that could not be analysed (context limit, timeout, refusal,
invalid answer, exhausted budget) blocks the merge under the default policy.
`INSUFFICIENT_CONTEXT` is an explicit analyst answer and is recorded without
blocking. The `SkipSemanticOnError` policy is a separately labelled
operational arm whose merges are flagged `operationalFallbackUsed`.

## D11 — The live provider is isolated and never on by default

It lives in its own project, needs `--live` plus an explicit budget, sets a
pinned model and an explicit effort, sends no sampling parameters (current
models reject them — so the kit's `temperature: 0` cannot be honoured), offers
no tools, and configures **no fallback model**: in a controlled comparison a
silently substituted model would corrupt the arm, and the contract forbids
reporting a fallback as an agent decision. A refusal is a technical outcome.

## D12 — Cases live in code; files are an export

Built-in cases are constructed by `SyntheticCaseLibrary` with deterministic
ids, so they are compile-checked and cannot drift from their oracles.
`benchmark export-cases` writes them in the fixture layout (oracle in its own
file) for inspection or external tools.

## D13 — A mock that is obviously a mock

The mock analyst flags every candidate (or nothing); the mock decider prefers
one side (or abstains). They read only the request a real model would get.
A cleverer heuristic mock would produce numbers that look like findings; these
policies cannot be mistaken for judgement, and every report carries a notice.

## D14 — A frontend, although the kit calls it optional

The repository owner asked for one. It is a static page over JSON endpoints,
adds no dependency, and the server uses the mock provider only. The merge
workbench lets a person take the analyst's place; their choices pass through
the same gate and transaction (`Reconciler.GateExternalDecision`).

## Deviations from the specification

| Specification | Here | Why |
|---|---|---|
| reasons `SHARED_TARGET`, `SHARED_OWNER`, `DEPENDENCY` | `DIRECT_OVERLAP`, `NEIGHBORHOOD_OVERLAP`, `STATIC` plus the joining elements (`via`) | parity with the kit's executable reference; the `via` elements carry the finer information |
| YAML configs | CLI options and `ExperimentConfig` | no YAML dependency; `manifest.json` records the effective configuration |
| fixture directories under `benchmarks/cases/` | cases in code, exported on demand | D12 |
| `temperature: 0`, seed | not sent | rejected by current models (D11) |
| context subdivision / expansion / agent tools | not implemented; over-budget is `CONTEXT_LIMIT` | scope; reported, not silently truncated |
| original cases, lexicon, prompts for arm R0 | not available | upstream sources not acquired |
| Ecore/ModelSet coverage, Arachne case studies | not implemented | supplementary; main pipeline prioritized as the kit advises |
| `--seed-demo` seeded the small component scenario | now seeds the research scenario; `--seed-components` keeps the old one | the frontend's research pages need a merge with semantic candidates |
