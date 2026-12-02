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

## D15 — Original cases are reconstructed, and say so

The published cases consist of a base model and two change reports that
state net effects. There is no edit history and no branch-end model. The
adapter therefore *reconstructs* a native history per branch and labels the
case `SOURCE_RECONSTRUCTED` — not "recorded", and not synthetic. The order of
operations within a branch is the adapter's (a fixed phase order), which is
stated wherever the cases are described. Rejected: importing the reports as
state snapshots only (the study is about operation histories on a native
engine), and presenting the reconstructed order as the authors' history.

## D16 — Nothing from a source without a licence is committed

The source repository has no licence file. Hashes, counts and the adapter's
findings are committed; model files, change reports, the lexicon, the
notebook's instructions and the published responses are not. The
`reference-original` arm reads its instructions from the pinned notebook at
run time for the same reason. A consequence: the golden tests on the ten
cases need a local checkout and are reported as *skipped* without one; the
adapter itself is tested on self-authored inputs in the same two formats.

## D17 — Unresolved beats approximated

A change-report record that cannot be attributed by GUID is reported as
unresolved and makes the conversion `PARTIAL`; model information outside the
projection is reported as loss (`CONVERTED_WITH_LOSS`); a contradiction
between a report's old value and the base model is reported. None of these
occurs silently, and none is repaired. The association-class encoding of the
OV2 case is the one place where this costs something measurable (a conflict
the scoped arms cannot reach); it is reported rather than patched with a
name-based join.

## D18 — An oracle entry the publication does not have

OV2's change reports contain a delete/modify on an association that the
paper's taxonomy does not list. Leaving it out would make the native
detector's correct report a false positive; adding it silently would inflate
the expected set. It is in the oracle with origin `ARTIFACT_OBSERVED`, counted
separately everywhere.

## D19 — Scoring is extended, not replaced

The containment rule credits broad findings. Rather than change it (and lose
comparability with earlier results and with the kit's reference scorer), the
exact-evidence variant, localization figures, alternative evidence sets,
semantic-only recall and three coverage figures are reported next to it.

## D20 — A second, structured case hash next to the first

`ContentHash` (64 bits over one concatenated list) is kept unchanged so the
archived results stay comparable — a test pins it against the archived
manifest. `ContentHashV2` (SHA-256 over three distinct arrays, requirements,
provenance, factors) is the identity. The oracle has its own hash and is
never part of a case hash.

## D21 — Results are append-only

A run directory is a session with an identity. It is never overwritten;
`--resume` continues it only if definition, case set, provider mode and
model are the same. This changes the CLI's earlier behaviour (re-running into
an existing directory used to replace its files) on purpose.

## D22 — The structural validator reports; it does not gate

Type, multiplicity and containment checks live outside the core and are
computed for every merged run. They do not block a merge: the checked subset
is not complete enough to be a correctness criterion, and gating would change
what the arms are compared on. The finding it produced on its first run —
orphans left by the native fixed policy and by state-scoped compensation —
is reported as a result.

## D23 — Synthetic and source-derived cases never share an experiment

Enforced in the runner, not left to convention.

## D24 — An Ecore reader in C#, not EMF

EMF is Java and not part of the toolchain. The corpus reader is driven by a
table of the Ecore metamodel, and its load errors follow EMF's `XMLHandler`
as documented. Consequence: "loaded" is not "validated by EMF". Revisit if a
JVM becomes available.

## D25 — Corpus code is a project of its own

`ModelSync.Research.Corpus` references Core only, so that neither the server
nor the LLM pipeline depends on it or on SQLite.

## D26 — Collection semantics are classified from what a metamodel declares

(ordered, unique, bounds) — not from EMF's runtime behaviour. Ordered sets
are held in native lists and reported as APPROXIMATED; bags are UNSUPPORTED.
Raising coverage by extending the core was explicitly out of scope: a native
ordered-set or bag kind is an owner decision about the core's algebra.

## D27 — An invalid or unresolved construct is an error inside the profile

It removes the file from every verdict instead of being ignored as
out-of-profile.

## D28 — One oracle for tests, command line and frontend

The convergence checks of the state-space tests were xUnit assertions inside
a test class, so nothing else could run them. They are now a library
(`StateSpaceOracle`) that returns named verdicts; the frontend page, the
exploration CLI and a new test class call the same code. The original test
class keeps its own convergence check as an independent second
implementation (it uses the same explorer). The server
references `ModelSync.Exploration` for this (Core only; no research code).

The frontend draws the space on a canvas, laid out by distance from the start
state, because a force-directed or layered SVG does not survive tens of
thousands of transitions; the selected state is rendered as ordinary DOM.
States are addressed by a shortest action path, so every state the page shows
can be reproduced from the command line or a test.

## D29 — The explorer is breadth-first

The explorer was a bounded depth-first search that expanded a state only on
its first visit. Under a depth bound that is incomplete: a state first
reached exactly at the bound is never expanded, even when a shorter path
reaches it later, and the states behind it are missing although they lie
within the bound. It showed when the lifecycle scenario had *fewer* in-sync
states at depth 6 than at depth 4. Measured against the previous code: 773
instead of 2,129 states for `lifecycle` at depth 6, 36 missing transitions
for `mixed` at depth 4, 4 for `lifecycle` at depth 4; the state counts at the
default depths were unaffected, and no checked state ever failed.

The search is now level by level. Every state is first reached by a
shortest path and expanded exactly when that path is shorter than the bound,
so the result is every state reachable within the bound — or the search says
it was cut by the expansion cap (`Truncated`). Re-expanding a state on a
shorter revisit would have repaired the depth-first search too, but
breadth-first also gives shortest paths for free, which the frontend and the
failure reports need. A test compares the explorer with a brute-force
enumeration of all action sequences; state numbers in generated graphs
changed (first-reached order), which is why the committed figure was
regenerated.

## D30 — The frontend edits through native operations; workspaces can be removed

The editor page had to let someone change models and metamodels and produce
conflicts without an SDK client. It does so by sending one native operation
per edit to `ModelService.Apply`; update and commit are the existing calls.
No edit is translated into anything else, there is no "save", and the public
workspace is read-only on the page because it changes only through commits.

Deleting and resetting a workspace needed something the core did not have.
`ModelService.RemoveWorkspace` is additive: it removes the head pointer and
the materialized model and drops the nodes that are then on no path from the
root to a head — the unpublished private delta. It appends no operation and
touches no other replica, so the rule that a workspace changes only through
operations is not affected. A workspace is not renamed: its id is part of
every operation it authored.

The conflict recipes are server-side so that they can be tested: each
declares the category and severity it leads to, and a test holds every
declaration against the unmodified detector. They publish their base element
through a temporary workspace (removed afterwards) so that no pending work
of the user's workspaces is published as a side effect, and they refuse to
run when pulling that element would merge a pending conflict with a default
strategy. They never merge.

Not done: authentication or ownership of workspaces, live refresh of the
page, and notifying a connected client that its workspace was removed.

## D31 — Live runs can be started from the frontend (owner decision)

Until now the server could not make a live call at all: it did not reference
the live provider, and the rules said so. The owner asked for live runs from
the frontend, with the key and the model settings entered there. That
reverses three written rules — the server may reference the provider, the
server may make a live call, and a key may come from somewhere other than
the environment — and `AGENTS.md` now states the new ones.

What was kept, and what was added because a browser is an easier place to
spend money by accident than a command line:

- The key is held in memory only, is write-only for every endpoint, is not
  stored in the browser, and is removed from provider error texts.
- A start needs the per-run budget, the experiment budget (optional on the
  CLI, required here), a plan for exactly the current form, and a
  confirmation; a resume needs the confirmation again.
- `/api/live/*` answers the local machine only and refuses requests sent by
  another site: the server has no login.
- The page contains no experiment logic. Cases, configuration, planner,
  runner, run store and reports are the ones the CLI uses; a session written
  here is read by `benchmark report` and `benchmark table`.
- A rehearsal with the mock provider goes through the same endpoints, which
  is also how the page is tested: no test contacts a model.

Not done: persisting the key, cost in money, concurrency, `recorded` replay
and `reference-original` from the page. No live call was made while building
it; the connection test and a live start are unexecuted code paths.

## D32 — OpenAI and Azure OpenAI as live providers

The owner's key is an OpenAI one. `OpenAiProvider` talks to the Chat
Completions API over plain HTTP — no second SDK — and to an Azure OpenAI
deployment with the same code (deployment in the address, key in `api-key`).
It follows the Anthropic provider's rules: explicit go-ahead, one request per
call, no tools or sampling parameters, the returned model identifier and
usage passed through, errors redacted, refusal and truncation as failures.

The schemas go out as a non-strict `json_schema` response format, because
the kit's schemas are embedded verbatim and are not written for the strict
subset; host-side validation is unchanged. Reasoning effort is optional
there, since models without reasoning reject the parameter. The key and the
model are dropped when the service is switched.

It is offered on the live-run page only; the CLI's `--provider live` is
unchanged. Tested against a stub transport, never against the real API.

## D33 — A conflict is counted once; the raw score stays

Rules `canonical-findings/1`: a native conflict that needs a decision is one
finding; a SYNTACTIC report is folded into it only when its evidence contains
exactly one native pair; a SEMANTIC report is never folded into a native
conflict; exact duplicates are one finding; evidence is never widened. The
canonical score is written next to the raw one, which is unchanged. Reason: in
the pilot a model that repeated a native conflict was charged a false positive
for agreeing with the detector.

## D34 — Calls are accounted by phase and by part of the request

Every call has a phase and an estimate of where its input goes. Estimates are
characters / 4 and are never mixed with provider-reported usage. Requests can
be captured to a local directory on demand; captured requests are not result
artifacts.

## D35 — Repair what a decision leaves behind; a strict gate is opt-in

`ProfileRepair` appends native operations under three rules (a created element
whose every attach lost: delete it; a pre-existing element whose move lost:
back to its base owner; a reference written in the merge to a removed element:
back to its base value). Violations are classified as baseline,
branch-inherited or merge-introduced; the strict gate refuses only
merge-introduced ones, as `PROFILE_REJECTED`. Report-only without repair stays
the default and reproduces the first study. Bounded joint assignments over
coupled native conflicts were not implemented.

## D36 — Later options are identity-neutral at their default

A pipeline option added after the first experiments enters `ConfigHash` only
when it differs from its default, and a case field added later enters the case
hash only when a case has it. Otherwise every stored session would lose its
identity and could no longer be resumed.

## D37 — The owner's live pilot is frozen as development evidence

`research/results/live-pilot-v1/` holds the seven sessions without raw calls
and without a recording (they contain the model's text, not needed for the
figures). Analyses of it go to `live-pilot-v1-derived/`. It is development
data: nothing tuned on it is evaluated on it.

## D38 — Change bundles are a view, with citable effects

Rules `change-bundles/1`. The view partitions the recorded operations; it is
presentation and no second merge path. Effects, not only bundles, are citable,
and a cited bundle is marked — otherwise compaction would make broad evidence
look precise. Grouping is by causal relation the native identities justify; an
ambiguous containment slot stays with its holder.

## D39 — Version-2 contracts live beside the kit

`research/contracts-v2/` holds the prompts and schemas of `analysis/2`,
`discovery/1`, `refinement/1` and `decision/2`. The kit directory is not
edited and the six legacy arms keep its contracts. The v2 schemas are stored
minified: a schema is sent with every request and its size is part of the
measured overhead.

## D40 — A second selector, not a changed one

`HybridSelector` is separate from `CandidateSelector`. Native seeds are kept
unconditionally; relations are weighted by kind with a node-specificity factor;
only strong interactions form components; weak pairs are grouped around their
meeting node. Two choices came out of testing: an owner relation is weak
(treating it as strong let a package rename pull in every edit below the
package), and a shared namespace relates nothing even when the namespace itself
is edited. The weights are ranking heuristics chosen on development cases and
frozen as `hybrid-selection/1`; they are not validated on held-out data.

## D41 — Packing is first-fit decreasing; an answer is per task

A pack is sent once with the output cap once per task. A task without a valid
answer is asked again alone, a bounded number of times; a task that is not
returned has no answer. The four arms that keep the V1 selector are sent
unpacked so that they differ from their legacy arm in the representation only.

## D42 — A stage that fails has failed

Global discovery and context retrieval are bounded and host-mediated. A failed
discovery stage, a repeated or fruitless context request, or a spent bound is
reported as such. There is no fallback to the full model: a fallback would have
to be an arm of its own with its whole cost counted.

## D43 — Executable requirements are input; the no-model rule is the baseline

Decision protocol 2 gives each plan a host-computed effect summary and asks for
a reason code. Executable requirements are part of a case's shared input and
are kept apart from the oracle. The requirement-aware strategy is a documented
rule without a model; its fallback (fewest given-up operations, LEFT on a tie)
is positional by rule and flagged in every record. The resolution-only study
uses oracle-derived groups, labelled, and is never an end-to-end result.

## D44 — History cases: corrected, not relabelled

The three cases of the first history set keep their content, hashes and
scores. Their expectation that a voltage alone conflicts with a power rating
assumed an equivalence nothing states; `HistoryCasesV2` adds a corrected pair
with a stated requirement and both attributes, and a matched pair of traces
that differ only in an executable trace predicate. Detection of a
history-sensitive violation is a separate scope and is not resolvable by
appended operations.

## D45 — The V1 selector is measured as it is

In the stress design the V1 selector runs out of memory at 10,000 elements and
1,000 changes per branch. V1 was not optimized: it is the method of the first
study, and changing it would change that study. The failure is recorded as a
result; scale improvements belong to the V2 selector.

## D46 — Not built in this round

An incremental dependency index for the hybrid selector (Phase F); joint
assignments; embedding retrieval; an exact tokenizer; a size-aware arm that
chooses between `changed-compact` and the typed selector, although the stress
data show where it would apply; a behaviour-tree domain; a 100,000-element
run; a held-out case set. No live run of any new arm.

## Deviations from the specification

| Specification | Here | Why |
|---|---|---|
| reasons `SHARED_TARGET`, `SHARED_OWNER`, `DEPENDENCY` | `DIRECT_OVERLAP`, `NEIGHBORHOOD_OVERLAP`, `STATIC` plus the joining elements (`via`) | parity with the kit's executable reference; the `via` elements carry the finer information |
| YAML configs | CLI options and `ExperimentConfig` | no YAML dependency; `manifest.json` records the effective configuration |
| fixture directories under `benchmarks/cases/` | cases in code, exported on demand | D12 |
| `temperature: 0`, seed | not sent | rejected by current models (D11) |
| context subdivision / expansion / agent tools | not implemented; over-budget is `CONTEXT_LIMIT` | scope; reported, not silently truncated |
| published lexicon in the controlled arms | placeholder lexicon; the published one only in `reference-original` | no licence on the source (D16) — owner decision |
| `operation-guided-global`, `operation-guided-adaptive`, overflow subdivision (delta §5) | not implemented | P1/optional; P0 and original-case fidelity came first. The OV2 miss and the context-limit runs are the evidence that motivates them |
| genuine incremental footprints (delta §8) | not implemented | P2; the claim is restricted to the incremental join |
| Arachne case studies (delta §7) | not acquired, not run | supplementary; no revision pinned |
| EMF as the reference Ecore loader (ModelSet delta) | C# reader, not cross-checked against EMF | D24 |
| constraint evaluation, repaired-file sensitivity run, per-model licence check (ModelSet delta) | not done | outside the declared profile / no model content is redistributed |
| cost estimation from pricing, concurrency, cache-token accounting (delta §3.4) | not implemented | runs are sequential; usage fields the provider returns are recorded as they are |
| `--seed-demo` seeded the small component scenario | now seeds the research scenario; `--seed-components` keeps the old one | the frontend's research pages need a merge with semantic candidates |
