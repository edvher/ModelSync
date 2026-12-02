# AGENTS.md

Guidance for anyone — human or coding agent — changing this repository.

## Build and test

```bash
dotnet build                 # .NET 10 SDK
dotnet test                  # 723 tests, offline, about ten seconds (6 are skipped without the external inputs)
dotnet run --project src/ModelSync.Research.Cli -- smoke          # selector parity with the research kit
dotnet run --project src/ModelSync.Research.Cli -- benchmark run  # offline mock benchmark (append-only session)
dotnet run --project src/ModelSync.Research.Cli -- benchmark select --cases all   # selection, context and packing only: no provider
dotnet run --project src/ModelSync.Server -- --seed-demo          # server + frontend on http://localhost:5000
dotnet run --project src/ModelSync.Exploration -- all --out <dir> --check   # state spaces + oracle verdicts (exit 1 on a failure)
```

With a local clone of the published MODELS 2025 benchmark (never committed here):

```bash
export MODELSYNC_ORIGINAL_CASES=/path/to/llm-model-conflict-analysis
dotnet run --project src/ModelSync.Research.Cli -- sources verify            # recomputes hashes against research/sources.lock.json
dotnet run --project src/ModelSync.Research.Cli -- original verify           # imports the ten cases, checks the round trip
dotnet run --project src/ModelSync.Research.Cli -- benchmark run --cases original --out <new directory>
```

With the ModelSet archives (never committed here):

```bash
export MODELSYNC_MODELSET_DIR=/path/to/dir   # contains modelset.zip and modelset-dataset-0.9.4.zip
dotnet run --project src/ModelSync.Research.Cli -- coverage --output <dir> --mode inventory   # manifest + identity check
dotnet run --project src/ModelSync.Research.Cli -- coverage --output <dir> --mode full        # all 5,475 Ecore files, ~90 s
```

Run `dotnet test` before and after every change. Do not edit an expected value
to make a test pass; find out which side is wrong.

## Architecture boundaries

| Project | May reference | Must not contain |
|---|---|---|
| `ModelSync.Core` | nothing | LLM, benchmark, HTTP or UI code; schema or validation code for imported models |
| `ModelSync.Research` | Core | network code, a model SDK, file paths of cases in prompts |
| `ModelSync.Research.Live` | Research, the model SDK | experiment logic; anything that makes a call without `liveApproved` |
| `ModelSync.Research.Corpus` | Core, Microsoft.Data.Sqlite | LLM or network code; anything `ModelSync.Research`, the server or a prompt depends on; changes to a model other than through `ModelService` |
| `ModelSync.Research.Cli` | Research, Live, Corpus | business logic (it parses arguments and prints) |
| `ModelSync.Server` | Core, Research, Exploration, Live | a live call outside `LiveRunService`; experiment logic of its own |
| `ModelSync.Sdk`, `ModelSync.Exploration` | Core | – |

The only component that changes a model is `ModelService`. Research code
reads snapshots and hands the service a list of resolution operations through
`ApplyMergeTransaction`. Source adapters (`Original/`), the structural
validator (`Validation/`) and the run store are readers and writers of files
and snapshots; they never touch a model. The frontend's editor endpoints
(`EditorEndpoints`, `ConflictRecipes`) turn each edit into one native
operation and call `Apply`, `Update`, `Commit`, `Checkout` and
`RemoveWorkspace` — they contain no merge logic and must not get any.

## Native semantics you must not break

- A workspace changes only through operations; a model is the replay of its branch.
- `ModelState.Apply` is total: history never fails. Validation is for new user operations only.
- Elements are soft-deleted; a create with the same id resurrects. For list items, delete wins.
- Lists use stable item ids and anchors, never indexes across branches.
- A merged branch replays as: public history, re-executed private delta, resolution operations.
- Update re-attaches a branch; commit is fast-forward only. Do not add a second merge path.
- Removing a workspace (`ModelService.RemoveWorkspace`) is administration, not a model change: it may discard only operations that no remaining branch replays, and must leave every other replica and the public history exactly as they were (`WorkspaceRemovalTests`).
- Do not rewrite `ConflictDetector`, `ConflictResolver`, `OperationTree`, `Update` or `Commit` to serve the research layer. Extend around them and add a characterization test first.
- The core has four collection kinds (single, unordered set, list, map) and no schema. Do not add ordered sets, bags, multiplicity or containment enforcement to the core to raise a coverage number; that is a design change for the owner to approve.

See `docs/core-semantics.md`, `docs/list-synchronization.md`, `docs/conflict-catalog.md`.

## Research rules

- **No oracle leakage.** `CaseOracle` is read only in `BenchmarkRunner` scoring, in the offline reports of `Original/` and in tests. Nothing derived from it, and no case id, family, title, file path, source hash or published response, may reach selection, context building, a prompt or a provider. `OracleAndCaseLabels_NeverAppearInAnyPrompt` and `NoPrompt_OfAnyArm_ContainsCaseLabelsPathsHashesOrOracleContent` guard this; extend them when you add a prompt field or an arm.
- **Published responses are not labels.** Oracles of the original cases are authored by hand in `OriginalOracles.cs`. Do not adjust them to what a model, published or new, answered. Alternative evidence sets are frozen before a model is run.
- **The analyst never supplies operations.** Its influence is a plan id or a valid abstention. Resolution operations come from `TransactionComposer` only.
- **Mandatory groups cannot abstain.** Group kind is assigned by the host from native conflicts.
- **A failure is not an answer.** Malformed output, timeout, refusal, stale heads, budget exhaustion and context limit are distinct statuses; none of them is "no conflict" or "abstain".
- **Nothing is dropped silently.** Over-budget context is `CONTEXT_LIMIT`; unsupported compensation is `UNSUPPORTED`; excluded hubs are logged; a change-report record is interpreted, excluded under a named rule, reported as loss, or unresolved.
- **Never guess an identity.** Source elements are matched by GUID. A record that cannot be attributed by GUID is unresolved; do not join by display name.
- **Denominators are complete.** Failed, blocked, interrupted and not-run-for-budget runs stay in the records; undefined ratios are `null`, unknown usage is `null`.
- **Provenances are never mixed.** Mock, recorded and live results are kept apart; synthetic and source-reconstructed cases never share an experiment (the runner refuses); a case that cannot be imported is failed, not replaced by its synthetic analogue; reconstructed histories are called reconstructed.
- **Results are append-only.** A run directory is a session. Never delete or rewrite `runs.jsonl` / `calls.jsonl` of a session you did not just create; use `--resume` or a new directory. Do not overwrite an archived result set — add a new one (`…-v2`).
- **Do not invent results.** Numbers in docs must come from a command you ran; say which, with its exit code.

## Optimization arms (v3)

See `docs/optimization-v3.md` and `docs/optimization-acceptance.md`.

- **The first study is frozen.** `SelectionMethods.All` is the six legacy arms and does not grow; their selector (`CandidateSelector`), context (`ContextBuilder`), analyzer, prompts, schemas and config hashes do not change. New arms go into `SelectionMethods.V2`, are never a default, and are selectable from the CLI and the live-run page. After touching anything they share, check that the mock table of `benchmark run --cases all` is unchanged and that `smoke` still matches 36/36.
- **New options are identity-neutral at their default.** A pipeline option added later enters `ConfigHash` only when it differs from its default; a case field added later enters the case hash only when a case has it. A stored session must stay resumable.
- **Contracts are versioned, not edited.** `research/llm-conflict-management/` is the kit; version-2 prompts and schemas live in `research/contracts-v2/` and get a new file for every change. Rules with a version string (`canonical-findings/1`, `change-bundles/1`, `hybrid-selection/1`, `uml-class-profile/1`, `analysis/2`, `decision/2`) get a new version when their behaviour changes, and new results go to a new directory.
- **Bundles are presentation.** `BundleView` is derived from the frozen histories; replay, conflict detection and transactions use the original operations. Every operation belongs to exactly one effect of one bundle (checked on construction). A flagged effect keeps its events; a list item keeps its identity and anchor.
- **Evidence is what was cited as conflicting.** Supporting context and uncertain evidence are recorded and never widen a finding; a cited bundle is marked as not pinpointed; a refinement can only narrow within what was cited.
- **A candidate is a task, a proposal is a proposal.** Neither is a finding or a decision group. Native seeds are never pruned; a weak link never merges two regions; every pruning decision is counted and logged; an unreturned task has no answer.
- **No fallback to more context.** A failed discovery stage, an exhausted retrieval loop or a task over budget is reported as that (`FAILED`, `INSUFFICIENT_CONTEXT`, `CONTEXT_LIMIT`). Do not add a path that silently sends the full model instead.
- **A state arm never sees history.** No operation alias, sequence number or event may reach a payload of `state-*` arms; the host's alias mapping is for scoring only.
- **Repair follows a decision.** `ProfileRepair` appends native operations that a decided group makes necessary; it never deletes a pre-existing element, never cascades across a shared reference, never resurrects a list item, and repairs nothing no decision caused. `PROFILE_REJECTED` (the strict gate) is not `BLOCKED` (a mandatory choice that failed); keep them apart in reports and on the page.
- **An executable requirement is input, not oracle.** `RequirementCheck` is evaluated by the host on previews and is shown to every arm as text. It never names an expected side. Oracle-derived groups exist only in `ResolutionStudy` and are labelled `ORACLE_DERIVED`; they are never counted as detected and never enter an end-to-end run.
- **A process that ran out of memory or time is a result.** Record it (`failures.csv`); do not rerun it with a larger limit and report only the success.
- **Offline is offline.** Selection-only figures are estimates and coverage; mock figures are mechanics. Do not write that a new arm detects or decides better until a model has been run with the owner's approval.

## State-space exploration

- `StateSpaceOracle` is the one definition of the invariants. Tests, the exploration CLI and the frontend's state-space page all call it; do not re-implement a check in one of them.
- A state is identified by its action path and is always checked by replaying that path into fresh services — never by reusing a service another check has touched.
- Comparisons include tombstones (deleted elements, their values, removed list items). Two replicas that only look the same are not equal.
- A bounded exploration is complete within its bound, not complete. Report frontier states and a truncated exploration as what they are; never raise a cap silently.
- The explorer is breadth-first for a reason: under a depth bound, a search that expands a state only on its first visit loses states. `TheExplorer_FindsExactlyTheStatesReachableWithinTheBound` compares it with a brute-force enumeration; keep that test passing when you touch the search, and add the scenario to it when you add one.
- Do not weaken an invariant to make a state pass. If the engine violates one, that is a finding about the engine.

## Corpus evaluation (ModelSet / Ecore)

- `EcoreProfile` is declared before a run. Changing a rule needs a new profile id and a new result directory; never edit a rule to move a number.
- Representation, runtime enforcement and operation support are three layers. Metadata stored as properties is representation, not enforcement. An ordered set held in a native List is APPROXIMATED; a bag is UNSUPPORTED.
- A reference resolves only to the same document, a built-in package, or another corpus file by relative path. Everything else is recorded as unresolved; nothing is fetched and no placeholder counts as resolved.
- Every file is in every denominator. A failed, timed-out or unresolved file is reported with its stage; a stage that did not run is NOT_RUN, never a pass.
- The archives are untrusted and are only read: no extraction into the repository, no DTD or entity resolution, no execution of anything they contain.
- The Arachne figures (5,475 / 2,699 / 2,376) are theirs. Only the corpus size is a comparable row. If one ModelSync number is placed next to a code-generation result, it is the strict whole-file figure (491), not the number of files that load.

## Fixtures and sources

- `research/llm-conflict-management/` is the research kit as delivered. Its schemas and prompts are embedded verbatim into `ModelSync.Research`; treat the directory as read-only. If a contract must change, version it rather than editing in place.
- Built-in cases live in `SyntheticCaseLibrary` with deterministic operation ids. Changing a case changes its hashes; that is intended and visible in manifests. `All()` is the set the archived experiments are defined over — add new groups (as `History()` was) instead of extending it.
- `research/sources.lock.json` pins upstream sources by revision and per-file SHA-256. `sources verify` recomputes the hashes; a status is never read from the file. Re-pin with `sources pin` only from a copy you inspected, and review the diff. A licence that is not known is `UNKNOWN` or `NONE_FOUND` — never a guessed name.
- **The MODELS 2025 benchmark repository has no licence.** Do not commit its model files, change reports, lexicon, notebook text or published responses, or anything that contains their content (preprocessed prompts included). Hashes, counts and this repository's own findings may be committed. Tests on the adapter use self-authored inputs; tests on the ten published cases are `[OriginalSourceFact]` and skip without a checkout.
- `research/original/manifest.json` is the golden description of the import. If a change to the adapter alters it, bump `OriginalCaseLibrary.AdapterVersion`, regenerate it with `original manifest`, and explain the difference.
- Downloaded archives and cloned repositories are untrusted input: read them with the safe XML loader (no DTD, no resolver), never execute their code or notebooks, and keep them outside this repository.

## Secrets and live calls

- No API key in code, config, tests, logs or result files. The live providers (Anthropic; OpenAI and Azure OpenAI) read credentials from the environment, or from a key a person entered on the frontend's live-run page — that key lives in the server process's memory only, is never returned by an endpoint, never written anywhere, is dropped when the service is switched (a key is never sent to another provider), and error texts are redacted before they are shown or recorded.
- No live call in tests or in CI. `LiveRunPageTests` exercise the live-run page with the mock provider and must never be able to start a live run (they do not when the environment carries a key); `OpenAiProviderTests` use a stub transport and open no connection.
- The server makes a live call only through `LiveRunService`, on a person's action in the frontend (owner decision, D31): a key, the per-run budget, the experiment budget and an explicit confirmation with every start and every resume. `/api/live/*` answers the local machine only. Do not add a path that starts a live call without all of these, and do not persist the key.
- From the CLI a live run needs `--provider live --live`, an explicit per-run budget (`--max-calls` / `--max-tokens`), and the repository owner's approval of model and budget. For anything larger than one case also set the experiment budget (`--experiment-max-calls` / `--experiment-max-tokens`) and run `benchmark plan` first.
- The prepared pilots are in `research/experiments/pilot/` and `research/experiments/optimization-pilot.json`. Neither has been run by an agent. Do not run them, or the `reference-original` arm, without that approval. An agent working on this repository does not start a live run or the connection test itself; the page is for the owner.

## Conventions

- C#, nullable enabled, file-scoped namespaces. Public types and non-obvious algorithms carry XML documentation that explains *why*.
- Deterministic output: sort before serializing; ids are hashes of content, not random.
- Keep `docs/implementation-status.md` and `docs/decisions.md` current when you change behaviour or scope; record what was not done as plainly as what was.
