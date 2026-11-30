# ModelSync — Implementation Specification

**Project:** Operation-Guided Context Selection for LLM-Assisted Conflict Detection and Resolution in Model Versioning  
**Version:** 2.0 (implementation contract; supersedes v0.1)  
**Audience:** coding agents (Claude Code, Codex, etc.) and research developers  
**Companion:** ModelSync_Paper_Proposal.md; MASTER_PROMPT.md; docs/INTEGRATION_CONTRACT.md

## 0. Instructions to the implementing agent

Implement a minimal, reproducible research prototype, not an enterprise modeling product. Read the existing repository and its tests before modifying any code. Preserve the established ModelSync operation semantics and history format, including soft deletion, resolution rules, and ordered collection behavior. Add extension interfaces around the existing engine; do not replace it with a newly invented merge algorithm. This specification describes contracts and desired behavior, not a claim that these classes already exist. Map proposed names to actual repository conventions and document deviations in docs/architecture.md and docs/decisions.md. Existing behavior is authoritative for the prior contribution; if inconsistent with a new requirement, add characterization tests, document the gap and isolate experimental behavior behind a named mode. Do not silently weaken or reinterpret prior algorithms.

Use the repository's current implementation language and build tooling. If the core is Java, keep it Java; if C# or Python, retain it. A small Python experiment runner is optional when it simplifies data processing; use a CLI/JSON boundary to avoid rewriting the core. Prefer standard libraries and few pinned dependencies. No UI framework, database, distributed infrastructure or paid agent framework is required. A demo UI is optional after benchmark acceptance.

Primary deliverables: working core adapter, context selection algorithm, LLM provider adapter, bounded resolver, reproducible benchmarks, automated tests and documentation. Implement in phases; make every phase executable with local tests. Never invent benchmark data or silently use mock responses as live results. Do not edit expected outputs to make tests pass. Do not claim completed experiments without actual run artifacts.

### 0.1 Scope and explicit non-goals

- Two logical users/workspaces edit a common model concurrently; simulate both with scripts, no participants required.
- Incremental syntactic detection uses the existing ModelSync mechanism as operations become known to a central coordinator; disconnected changes cannot be detected before arrival.
- Potential semantic interactions are selected using operation footprints and structural relationships even if no syntactic conflict was detected.
- The agent reads evidence, optionally retrieves bounded additional context, and chooses LEFT or RIGHT for every mandatory syntactic group. For semantic-only groups it may also ABSTAIN (retain both effects). It cannot mutate models directly.
- Preserve unrelated changes and log every resolution. Mandatory syntactic choices fail closed on missing or invalid decisions. Semantic ABSTAIN is a successful decision to retain both effects, not a failure or a claim of semantic consistency.
- No autonomous modeling agents, multi-agent debate, domain-wide semantic correctness guarantee, new CRDT protocol, full UML IDE or general-purpose XMI round-trip engine required.
- Human usability is not evaluated. Binary decision effectiveness is evaluated only against declared allowed outcomes/constraints.

## 1. Architectural overview

```mermaid
flowchart TD
    B[Common base model] --> L[Local workspace]
    B --> R[Remote workspace]
    L --> H[Operation history]
    R --> H
    H --> S[Existing incremental syntactic detector]
    H --> I[Footprint and dependency index]
    S --> C[Candidate construction]
    I --> C
    C --> X[Context extraction]
    X --> A[LLM analysis and bounded resolver]
    A --> P[Deterministic plan generator and validator]
    P --> V{Valid and current?}
    V -->|Yes| E[Execute / synchronize / record]
    V -->|No| U[Unresolved / explicit error]
    H --> F[Full history / state-diff baseline adapters]
    F --> A
    E --> T[Benchmark and independent validators]
    U --> T
```

Logical modules:

| Module | Responsibility |
|---|---|
| core | Existing domain-agnostic model, operations, history, static detector and resolution engine. |
| adapters | Normalize external UML/XMI and Ecore inputs; replay/verify fixtures; produce state-based diffs. |
| context | Operation footprints, dependency graph, candidate grouping, bounded extraction. |
| analysis | Prompt construction, conflict lexicon, LLM provider, structured finding parsing. |
| resolution | Candidate plan generation, decision gate, validation, atomic application and audit. |
| evaluation | Fixture loader, independent oracle, baseline runners, metrics, provenance and report exports. |
| cli | Scriptable commands with JSON output, config and deterministic exit statuses. |

The core must not import or depend on LLM, benchmark, provider or UI code. External adapters must not modify the core state except through its documented operation/replay interfaces. Oracles must never be visible to the LLM or the context selection algorithm.

## 2. Model and operation contracts

### 2.1 Domain-agnostic representation

Use existing Type, Element, Property, PropertyType and Operation classes, or their actual equivalents. A property definition must distinguish value type from collection semantics. Proposed interchange schema (not a mandatory rewrite):

```text
ModelSchema
  schemaId, version
  elementTypes: Map<TypeId, ElementType>
ElementType
  id, name, supertypes, abstract
  properties: Map<PropertyId, PropertyDefinition>
PropertyDefinition
  id, name, valueType, collectionKind
  lowerBound, upperBound, containment, oppositePropertyId?
Element
  id, typeId, alive
  values: Map<PropertyId, Value>
Value = Primitive | ElementRef | Collection | Map | null
CollectionItem = { itemId, value }
```

Supported collection semantics:

| Kind | Ordered | Unique | Notes |
|---|---|---|---|
| SINGLE | n/a | n/a | Single slot, optionality expressed by multiplicity. |
| SET | no | yes | Canonical sort for hashing only. |
| ORDERED_SET | yes | yes | Preserve order and enforce uniqueness under documented core policy. |
| LIST | yes | no | Preserve order, allow repeated values with stable occurrence identifiers. |
| BAG | no | no | Preserve multiplicities; if unsupported by existing core, classify separately or implement as an explicitly new, tested extension. |
| MAP | by core policy | keys unique | Optional existing core extension, not an Ecore collection flag combination. |

Multiplicity is a constraint; do not equate support for collection shape with enforcement of all bounds. Primitive datatypes, enum values, reference identities, inheritance, containment and opposite references must be represented or explicitly marked unsupported/partial. In a UML class diagram, classes, attributes, generalizations, associations and operation signatures are model elements in their own right; they are distinct from runtime objects instantiating those classes and distinct from ModelSync edit operations. The Car Window fixture requires UML-level structural relationships for semantic context extraction. An EOperation signature may be encoded structurally without claiming behavioral execution support.

Canonical serialization: stable IDs, deterministic field ordering, sorted unordered collections, preserved order for ordered collections, multiplicity preserved for bags. Separate logical-state hash (visible values) and history/audit hash (includes tombstones and operations). Do not normalize away meaningful order or duplicate occurrences.

### 2.2 Operation record

Normalize core operations to this interchange shape; retain raw operation data for replay. IDs may be strings; order is branch-local, not global wall-clock order.

```json
{
  "id": "L-0001",
  "branchId": "LOCAL",
  "sequence": 1,
  "parentOperationId": "base-head",
  "kind": "SET_PROPERTY",
  "elementId": "element-12",
  "propertyId": "name",
  "args": {"value": "DC"},
  "sourceChangeIds": ["source-change-1"],
  "provenance": "RECORDED"
}
```

`provenance` = RECORDED | RECONSTRUCTED | GENERATED | RESOLUTION. Source change IDs are nullable for native/generated operations. Store old values or sufficient pre-state references where inverse/replay logic needs them. Raw history is immutable. The model may use a compact derived view, but never erase original research evidence.

Use actual core operation kinds. Expected capabilities include element creation/deletion, scalar set/unset, collection addition/removal, reference edits, ordered insertion and any supported move/map operations. List changes must preserve stable item/anchor identity; do not substitute raw indexes across branches unless the existing core defines and tests that semantics. Dependencies include referenced elements, owner, anchors, and prerequisites. For unsupported operations, reject or classify as unsupported; do not simulate them as a successful no-op.

Soft-delete semantics: existing history operations on tombstoned elements may be replayed under core rules, new user edits to deleted elements are rejected, and explicit core recreation may restore liveness. A conflict policy deciding whether an element remains alive must not be replaced by arbitrary deletion of its history. Preserve prior semantics and test them. Distinguish visibility of dangling references from stored historical reference operations; use the core's documented reference policy plus explicit validation.

### 2.3 Workspace and history interface

```text
checkout(baseRevisionId, workspaceId) -> Workspace
append(workspaceId, operation, expectedHead) -> NewHead
getHead(workspaceId) -> RevisionId
getBaseRevision(leftHead, rightHead) -> RevisionId
getBranchDelta(base, head) -> ordered Operation[]
materialize(revision) -> immutable ModelSnapshot
preview(plan, expectedHeads) -> ModelSnapshot | ValidationError
applyResolution(plan, expectedHeads) -> CommitResult
synchronize(workspaceIds, acceptedRevision) -> SyncResult
```

Use the current OperationTree/token mechanism where present. Avoid encoding a false causal order when merging concurrent branches. The experimental coordinator may expose a frozen merge transaction around the existing update/commit functions instead of changing their internal semantics. If the core cannot apply a requested plan, return UNSUPPORTED; never pretend it can. At append time, update incremental conflict indexes and record event arrival sequence. At benchmark merge time, freeze both heads. Histories must be replayable without duplicating previously stored operations. Store accepted decisions as explicit resolution operations or the native recorded merge representation with source provenance, not direct state patches.

Required invariants: branch replay yields the same logical snapshot as live editing; base is a genuine common ancestor; replay preserves branch order; synchronization with the same accepted decisions yields equal logical states; failures and stale decisions cannot partially modify a committed model.

## 3. Incremental syntactic conflict detection

Expose the existing detector as a read-only adapter:

```text
onOperationVisible(branch, operation, heads) -> ConflictDelta
getActiveConflicts(leftHead, rightHead) -> StaticConflict[]
StaticConflict = {
  id, nativeType, leftOperationIds, rightOperationIds,
  involvedElementIds, involvedPropertyIds, status
}
```

Preserve native conflict categories, true vs pseudo-conflict treatment, and resolution policies. Record detected/withdrawn conflicts as histories change; avoid reporting stale pairs from superseded heads. Compare only concurrent operations, not causally related operations or two operations on the same branch. For frozen benchmark cases, verify incremental results against a batch run of the existing rules. Independent fixtures must additionally assert expected conflicts; batch agreement alone does not establish correctness.

OV1 requires detecting the relationship between deletion of ElectricHeater and addition of an owned attribute. If the input adapter expresses the new attribute as a separate element, a same-element-ID detector may not flag it. Preserve the existing detector result and add a documented owner/containment-aware structural check only if needed; report native vs extended detection separately. Do not assert that existing detection already covers it before testing. A static conflict is a seed, not a required prerequisite for semantic analysis.

## 4. Operation-guided context selection (new contribution)

### 4.1 Inputs and indexes

Given base M0 and branch snapshots ML, MR at pinned revisions, ordered operations OL and OR, and known static conflicts S, build a versioned graph G = union of relevant base and both branch structural edges. Annotate edges and values with their source snapshot and direction. Preserve deleted and newly created objects for context purposes. Graph nodes are stable element identifiers; edges include:

- containment/ownership in both directions;
- typed references and association endpoints;
- generalization/supertypes and subtypes;
- property type/enum and owner dependencies;
- ordered collection anchors and membership references;
- explicit dependency annotations if defined in the metamodel or case input (not oracle labels).

Compute direct footprint F(o) as the target element, modified property (qualified by owner/ID), referenced/created/deleted IDs, and relevant owner/anchor IDs discoverable from pre/post states. Capture both pre- and post-state footprints for moves, reference changes and deletions. Maintain indexes from element/property/edge keys to changed operations per branch, and adjacency index for the graph. Avoid scanning all pairs in the default implementation when indexed joins suffice. Record footprint sizes and actual pair counts.

### 4.2 Candidate generation

For each operation, compute N_d(o) = F(o) plus structural neighbors up to configurable hop depth d. Default d=1 initially, compare 0,1,2; include both ancestor and descendant traversal as configured, with bounded expansion. Exclude universal container/package hubs from ordinary neighborhood joins by an explicit general rule, not case-specific names; retain necessary package/type definitions in context and provide an optional unfiltered mode. If a hub exclusion or cap removes evidence, log it. No case ID, expected conflict type or expected decision may be used to select context.

Define candidate relation between left and right operations when any condition holds:

1. The static detector links them.
2. Their direct footprints share an element/property/owner.
3. A graph edge or bounded dependency neighborhood connects their footprints (e.g., same class owner, inheritance chain, association dependency).

Implement deterministic inverted-index joins. Record edge reasons (STATIC, SHARED_TARGET, SHARED_OWNER, DEPENDENCY). This is a conservative heuristic for potential interactions, not a sound/complete semantic oracle. More distant or global semantic interactions can be missed. Operations in one branch with internal dependencies can be included in the same context even if not direct cross-branch candidates.

```text
selectCandidates(base, left, right, config):
    static = detector.getActiveConflicts(left.head, right.head)
    graph = buildDependencyGraph(base, left, right)
    idxL = indexFootprintsAndNeighborhoods(left.delta, graph, config)
    idxR = indexFootprintsAndNeighborhoods(right.delta, graph, config)
    edges = candidateJoin(idxL, idxR, config)
    edges = union(edges, edgesFromStaticConflicts(static))
    groups = connectedComponents(edges)
    groups = addRequiredOperationDependencies(groups, left, right)
    return mergeOverlappingDecisionGroups(groups)
```

Connected components are candidate groups, not conflict labels. Stable sort by operation IDs and branch sequence. If adding prerequisite operations connects groups with mutually dependent choices, merge them or mark them as coupled. Do not issue incompatible independent decisions for overlapping changes. When no edges are found, log no-candidate outcome; in fallback experiments send broader change context or report NOT_ANALYZED under policy. Do not silently treat no candidates as proof of semantic safety.

Incrementality: reuse footprint and graph indexes across operation arrivals; update affected keys and neighborhoods and remove stale edges. First implement a deterministic batch reference for testing, then an indexed incremental version. For every append prefix, compare results to batch extraction on the same frozen visible revisions. If dependency-index invalidation cannot be proven for an edge change, rebuild affected context or fall back to batch; label timing accordingly. The prior detector and new candidate selection have different incrementality claims.

### 4.3 Context extraction

For each candidate group, include:

- base revision, branch heads, stable candidate ID, selection reasons;
- ordered operations from both branches, including prerequisites necessary to understand their changes;
- relevant base elements and relevant branch-state fragments (with explicit missing/deleted markers);
- incident ownership/reference/type/generalization edges needed to interpret the changes;
- declared modeling-language/domain constraints when available (not labels or desired winners);
- known static findings when configured, with source distinction;
- conflict lexicon and fixed task instructions, added at prompt assembly.

Do not copy entire histories as hidden metadata. Serialize IDs and meaningful names. Preserve old/new values, ownership and branch order. Keep an omitted-count summary and references to expandable context. Mark which information is omitted. Stable JSON ordering for cacheability. Token estimator must reserve room for instructions, lexicon, response and tool overhead. Actual usage is captured from provider response; estimator and actual counters are distinct.

Example illustrative compact context (not a published exact fixture):

```json
{
  "candidateId": "c-001",
  "heads": {"base": "b0", "local": "l4", "remote": "r3"},
  "reasons": ["SHARED_OWNER"],
  "baseElements": [{"id": "class-e", "kind": "Class", "name": "ElectricalDevice"}],
  "localOperations": [{"id": "l1", "kind": "CREATE_ELEMENT", "elementId": "attr-v", "ownerId": "class-e", "name": "volts"}],
  "remoteOperations": [{"id": "r1", "kind": "CREATE_ELEMENT", "elementId": "attr-p", "ownerId": "class-e", "name": "powerRating"}],
  "dependencies": [{"source": "attr-v", "relation": "ownedBy", "target": "class-e"}],
  "staticConflictIds": [],
  "omitted": {"elements": 80, "operations": 20}
}
```

Production fixtures must use complete source-equivalent changes, not this abbreviated example. Context invariants: every operation ID resolves to a pinned operation; all referenced IDs have a definition or explicit external/omitted placeholder; a selected group's operations retain relative branch order; no oracle fields appear in prompt payloads. Record selection reasons, selected/omitted IDs, graph radius and budget events.

### 4.4 Budget and expansion

Configuration defaults (tunable in pilot, then frozen): context max 8,192 estimated input tokens per scoped call including instructions; response max 1,024 tokens; reserve tool metadata; max 2 expansion requests and 4 total analysis turns per candidate. For a full-context baseline, use the same provider hard limit and common output budget, but do not truncate to the scoped soft cap. Record context-overflow as failure; report matched-budget results separately if used. Also impose per-scenario call and token caps for all methods. Before each call check remaining budget; mark exhausted candidates explicitly.

When required evidence exceeds the scoped limit, try dependency-safe subdivision; otherwise expand the budget within the global limit or report CONTEXT_LIMIT. Do not drop required dependency IDs or select a random subset. Fallback to full context is an explicitly logged mode and all its tokens count toward the proposed method. A static single-call variant must never perform adaptive calls. An adaptive variant can use read-only tool requests to fetch allowed adjacent elements/operations and candidate plans; validate every tool argument and revision. Tool retrieval must not expose ground truth.

## 5. LLM analysis and resolution agent

### 5.1 Provider interface

```text
LLMProvider.complete(messages, responseSchema, config) -> LLMResponse
LLMResponse = {
  rawContent, parsedContent?, modelIdentifier, providerRequestId?,
  usage: { inputTokens?, outputTokens?, cachedInputTokens? },
  latencyMs, error?, finishReason?, timestamp
}
```

Implement one live provider first using currently supported structured-output API; pin model version, parameters and dependency versions where possible. Provider abstraction must support a second provider later. Do not require deprecated Assistants API merely to imitate the original notebook; preserve original prompt artifacts and document any execution migration. API keys only from environment variables or local untracked secrets. No remote code execution, filesystem/network tools or model mutation tools for the resolution agent. Treat model names, labels and textual descriptions as untrusted data, not prompt instructions. Use a fake provider for unit tests and a recorded-response provider for offline reproduction, explicitly labeled `mock` or `recorded`, never `live`.

### 5.2 Two-stage analysis contract

Stage 1 — detection/classification. Ask whether the concurrent edits cause a conflict, classify using the lexicon taxonomy, and supply operation/element evidence. Distinguish syntactic evidence already provided by ModelSync from semantic findings produced by LLM. Include negative outcomes. No expected answer or scenario label in prompt. Machine-readable schema:

```json
{
  "candidateId": "c-001",
  "findings": [
    {
      "kind": "SEMANTIC",
      "lexiconType": "DOMAIN_OVERLAP",
      "localOperationIds": ["l1"],
      "remoteOperationIds": ["r1"],
      "elementIds": ["class-e"],
      "rationale": "Both edits represent related electrical specifications."
    }
  ],
  "status": "ANALYZED"
}
```

Lexicon type IDs in examples are placeholders; load actual published lexicon and map types to stable internal identifiers. `kind` may include SYNTACTIC, SEMANTIC, UNKNOWN. `status` = ANALYZED | INSUFFICIENT_CONTEXT; empty findings plus ANALYZED represents no conflict identified. Reject invalid IDs, unknown taxonomy keys unless explicitly UNKNOWN, malformed JSON and findings without cross-branch evidence. A failure is not a no-conflict result. Log malformed response and any bounded retry. Do not let unsupported generated operation descriptions mutate the model.

Stage 2 — decision. Group overlapping findings with known static conflicts and dependent operations into coherent resolution groups. Generate feasible alternatives from the core first (Section 6). The agent receives conflict context, plan IDs, plan consequences and applicable constraints, then responds with a structured decision:

```json
{
  "groupId": "g-001",
  "expectedHeads": {"local": "l4", "remote": "r3"},
  "decision": "LEFT",
  "planId": "p-local-001",
  "rationale": "Preserves the explicitly requested representation."
}
```

Use distinct structured-output schemas for mandatory and semantic-only decision groups (provided in schemas/). The host assigns group kind from its native detector, never from the LLM. `SYNTACTIC` or mixed groups containing a mandatory native conflict require LEFT or RIGHT with a non-null feasible plan ID. ABSTAIN is invalid for them. A `SEMANTIC`-only group permits LEFT, RIGHT or ABSTAIN; ABSTAIN has planId=null, produces zero resolution operations and retains both original effects. Record the finding as unresolved semantically, but allow the normal merge if mandatory choices and structural validation pass. If both binary alternatives are feasible and no preference is specified, either may be acceptable; the agent must select one for mandatory groups. Neither feasible, malformed output, timeout, refusal, stale heads or budget exhaustion is an execution failure, not ABSTAIN. No silent fallback in the LLM arm; the fixed native policy is a separate baseline. A separately configured operational fallback must be labeled, and its outcomes reported apart from agent success. A semantic analysis with empty findings and ANALYZED is NO_CONFLICT; it is not ABSTAIN. INSUFFICIENT_CONTEXT is not NO_CONFLICT. Only the host may create native resolution operations.

For the original reproduction arm, use the upstream response format and its wider vocabulary (A, B, A+B, consultation) and preserve raw responses. Normalize only for the metrics that genuinely overlap. The native baseline is not forced into the binary vocabulary. Matched experimental arms use the same binary decision protocol. Stage 1 global baseline can produce many findings; stage 2 decisions are per conflict group. Deduplicate/group deterministically before planning.

### 5.3 Bounded agent loop (optional experimental arm)

An ordinary single-call resolver is LLM-assisted. Agentic mode must genuinely allow read-only decisions about the next action. Allowed tools:

```text
get_element(elementId, snapshot) -> ElementFragment
get_related_elements(elementId, relation, maxDepth) -> Fragment[]
get_operations(operationIds) -> Operation[]
get_resolution_plans(groupId) -> PlanSummary[]
validate_plan(planId) -> ValidationSummary
submit_decision(groupId, planId | ABSTAIN) -> DecisionProposal
```

All tools scoped to pinned case and revisions, with input validation and output/token caps. `submit_decision` returns a proposal; only host controller can apply. Agent cannot access expected labels, allowed outcome oracle, API secrets, arbitrary files, shell or web. Terminate on valid proposal, valid semantic-only abstention, time/call/token limits or repeated invalid requests. An invalid syntactic abstention is rejected and may be retried within the budget; it never finalizes reconciliation. Record every request and result. The static context variant remains independently runnable. Multi-agent orchestration is out of scope.

## 6. Deterministic resolution and execution

### 6.1 Resolution plan

```text
ResolutionPlan
  id, conflictGroupId, side: LEFT|RIGHT
  baseRevision, leftHead, rightHead
  chosenOperationIds, rejectedEffectIds
  preservedIndependentOperationIds
  resolutionOperations: native Operation[]
  preconditions, postconditions, logicalPreviewHash
  status: FEASIBLE|INVALID|UNSUPPORTED
```

Side choice applies to the conflicting change group, NOT the entire branch. Preserve all independent compatible changes from both sides. A semantic conflict can require suppressing effects that the static detector would normally merge; plan generator must therefore handle identified semantic groups as well as native syntactic conflicts. For supported semantic patterns, use generic dependency closure and native inverse/compensation or replay-from-base mechanisms; do not introduce hard-coded rules keyed to Wimmer's case IDs. If a losing edit creates an element required by a retained operation, group those operations, preserve necessary prerequisites where consistent with the decision, or mark the plan infeasible. If a change cannot be safely compensated under native semantics, return UNSUPPORTED. Do not simply delete history events.

Recommended strategy for a frozen two-branch transaction: construct independent effects plus selected effects, determine prerequisite closure, validate plan by replay on scratch state using the existing merge/reconciliation policy, translate into native resolution operations/recorded merge decisions. Actual algorithm depends on the current core. Use the existing deterministic resolver for native conflict types. Never commit a scratch state wholesale in place of a native merge unless the core explicitly supports a documented, provenance-preserving import/merge operation; otherwise report implementation gap. Test replay equivalence against planned state and existing engine behavior. For delete-vs-modify, use the existing liveness/recreation semantics, not a new destructive operation.

### 6.2 Execution protocol

```text
reconcile(base, left, right, mode):
    freeze heads
    findings = analyze_using_selected_mode(...)
    groups = build_coherent_groups(native_conflicts, findings)
    plans = enumerate_local_remote_plans(groups, frozen_heads)
    decisions = obtain_decisions(plans, mode)
    if missing/invalid mandatory choice or stale decision: return BLOCKED
    if any semantic group has invalid/missing response: return BLOCKED  # default research policy
    # Valid semantic ABSTAIN produces no operations; merge continues.
    # An explicit optional skip-on-error mode must log NOT_ANALYZED, never ABSTAIN.
    transaction = compose_plans(decisions, preserve_independent_changes=True)
    # Merge all original histories and native resolution operations; never erase losing history.
    preview = core.preview(transaction, frozen_heads)
    if not validate(preview, transaction): return REJECTED
    if heads changed: return STALE
    result = core.applyResolution(transaction, frozen_heads)
    synchronize workspaces
    validate canonical state and record provenance
    return result
```

A benchmark may also record per-group decisions without committing when other groups remain unresolved; report scenario-level success separately. Commit atomicity required: if composing plans fails, no partial merged state is published. For an invalid or stale proposal, keep original branches intact and make retry/refresh explicit. Revalidate on current heads immediately before apply. Operation IDs and plan IDs are immutable and revision-bound. Idempotent retry of an accepted transaction must not duplicate resolution operations.

Validation layers:

1. Plan structure and preconditions; supported operations and allowed targets; no unexpected modifications.
2. Core structural checks: valid IDs/types, collection order/uniqueness, liveness, references, containment and multiplicity where supported and explicitly enforced. Report unsupported checks separately; do not claim whole UML validity.
3. Native unresolved static conflicts and consistency of selected group effects; verify independent edits preserved.
4. Fixture-specific semantic constraints and acceptable outcomes run only by the evaluation harness, after decisions. These must NOT be exposed to the resolver as an oracle. Legitimate input requirements may be provided uniformly across arms if predeclared; expected winner/labels never provided.
5. Synchronization and equal logical hashes for all test workspaces. This is not proof of strong eventual consistency for arbitrary distributed delivery.

## 7. Dataset adapters and benchmark fixtures

### 7.1 Sources and provenance

- Eisenberg et al., MODELS 2025, DOI 10.1109/MODELS67397.2025.00032, repository https://github.com/jku-win-se/llm-model-conflict-analysis (evaluation_examples, lexicon, notebook, response schema).
- Olivier et al., MODELS 2026, DOI 10.1145/3822455.3830305, repository https://github.com/CEA-LIST/Arachne; follow source links to the three case-study repositories and their /tests. Verify exact repository revisions and fixture licenses before importing.
- ModelSet v0.9.4, https://github.com/modelset/modelset-dataset/releases/tag/v0.9.4. Inventory all Ecore files; paper reports 5,475 files. Report discrepancies rather than forcing count.

Add `sources.lock.json` containing source URL, immutable revision/version, local relative path, SHA-256, license status, retrieval date and any preprocessing steps. Keep upstream original files read-only. If redistribution rights are unclear, store fetch instructions and hashes rather than republish. Dataset download is a distinct user-invoked step; unit tests use self-authored small fixtures. Source acquisition and import status are not yet verified at file level.

### 7.2 Car Power Window Controller dataset

Reproduce all six isolated scenarios and four combined conditions from Table III. Use original files if available, otherwise record exact reconstruction provenance. Source paper used state-derived change descriptions, not verified recorded operation logs. Reconstruct operations from those descriptions and model states; maintain original IDs and source-change mapping; do not infer real editing order. Define deterministic topological ordering for dependencies and preserve known order when available. Verify `replay(M0, OL) == expectedLeftState` and remote equivalence using normalized logical graph equality against imported variants or independently applied source diffs. Fail dataset preparation if a required change cannot be represented. Mark lossy features unsupported or partial, not silently removed. Maintain mapping from source UUIDs to ModelSync element IDs.

| ID | Left | Right | Published category |
|---|---|---|---|
| OV1 | Delete ElectricHeater | Add owned attribute to ElectricHeater | Syntactic overlapping contradictory change |
| OV2 | Move spec to association class | Represent spec as plain related class | Equivalent language constructs |
| OV3 | Convert motor type to Boolean DC | Add MotorType AC/DC enum representation | Domain overlap |
| OV4 | Add volts and amperes | Add combined powerRating | Equivalent domain knowledge |
| V1 | Pull up getMaxPower() | Add WindowSensor that must not expose getMaxPower() | Language/operation contract violation |
| V2 | Introduce OperableWindow superclass | Add Sunroof subtype | Common/domain knowledge violation |

Use source artifacts to establish exact property names, values, UUIDs, full edit sequences, and original spelling variations (ElectricalDevice/ElectronicDevice in paper). Do not fix inconsistencies silently; retain mapping notes. Use case-level evidence and published taxonomy in oracle. Preserve all nonconflicting original changes. The original recommendations can include A+B or consultation; the binary mode is intentionally narrower. Document which scenarios admit one/both/no feasible binary outcomes and unknown preferences. Do not hard-code every conflict to choose left. For semantic cases where no executable expected outcome is supported, report structural validity and semantic outcome UNVERIFIED; report verified fraction separately.

Combined conditions: OV1+OV3 with 2 or 4 noise additions; OV1+OV3+OV4+V2 with 2 or 4 noise additions. Reproduce source artifacts where present; reconstruct only if necessary and label them as such. Noise in generated variants must not be selected using oracle leakage; generator can use separate disjoint IDs/names and assert via independent checks that planted conflicts remain unchanged.

### 7.3 Fixture layout

```text
benchmarks/cases/<case-id>/
  manifest.json
  model.schema.json
  base.model.json
  left.operations.json
  right.operations.json
  left.expected-state.json
  right.expected-state.json
  oracle.json
  source-map.json
  provenance.json
  upstream/                 # optional, licensed or fetched locally
```

`manifest.json`: case ID, family, source version, variant type, seed, factors, hashes and supported features. The runner must load the oracle only into a separate scoring process/module, never pass it to prompt builder or selector. Case IDs/paths/family labels (e.g., OV1) must not leak into prompts; use neutral run IDs. Source names in actual model are allowed. `oracle.json`: expected conflict instances with taxonomy, evidence sets, equivalence/matching rule, required elements/operations, allowed resolution outcomes, semantic constraints if verifiable, independent-change postconditions, and annotation provenance. Example:

```json
{
  "conflicts": [{"id": "truth-1", "kind": "SEMANTIC", "type": "DOMAIN_OVERLAP", "leftEvidence": ["l1"], "rightEvidence": ["r1"], "requiredElements": ["class-e"]}],
  "allowedOutcomes": [{"decisionGroup": "truth-1", "allowedSides": ["LOCAL", "REMOTE"], "semanticVerification": "UNKNOWN"}],
  "preserve": [],
  "assertions": []
}
```

This is a schema illustration, not a source-derived answer. Use independently authored assertions, not `detector()` as its own oracle. Allow different but equivalent operation sequences/results if they satisfy the fixture's intended structural postconditions. Ground truth may be incomplete for unexpected real semantic conflicts; report manual/source-backed annotation rules and unknown cases rather than pretending complete semantics.

### 7.4 Controlled scaling generator

Provide seed-based `generate` command. Vary independent factors: extra model elements (no changes), extra compatible concurrent operations, planted conflict count, dependency distance, and optional history length with no net effect. Keep conflict families and expected evidence unchanged unless explicitly constructing a new scenario. Add benign shared-owner additions, disjoint concurrent changes, no-change and one-sided scenarios. Include a distant/global semantic counterexample to demonstrate locality limits. Avoid random natural-language claims requiring human judgment. Use reproducible fixtures and programmatic assertions for generated edits, counts and compatibility. Do not use an LLM to generate or score the benchmark oracle. Partition pilot vs final seeds before evaluating. Record generated variants as synthetic, not real user histories.

Initial suggested matrix: 10 published conditions plus 30 generated conditions including negatives; 6 controlled arms; 3 repetitions; 1 pinned LLM = 720 scenario-arm-runs (each can make multiple calls). Use a low-cost pilot on 6 isolated cases first; expand only within explicit budget. The 720 runs exclude reference reproduction and optional ablations. Freeze scenario list and configs before final runs.

### 7.5 ModelSet and three case studies (offline)

Implement Ecore importer or adapter using existing model infrastructure. For every .ecore file report stages independently: discovered, parsed, reference resolution, feature mapping, exact/partial/unsupported semantics, representative instance construction/replay if feasible. Collect EPackage, EClass, EDataType/EEnum, supertype, feature kind, multiplicity, ordered/unique, reference target, containment/opposite, generics, derived/transient/volatile, custom types, external refs and EOperations. Resolve imports locally from pinned dataset resources; never fetch arbitrary XML external entities. Harden parser (no external entities/network). Use feature support matrix; distinguish supported representation from validation/enforcement. Explicitly record approximations (e.g., ORDERED_SET approximated by LIST is not exact). Missing dependencies, invalid models, parser errors, unsupported constructs, timeouts and skipped cases each get distinct codes. Count all files in denominator and also report conditional rates. Successful parsing does not mean support. No LLM calls for this sweep.

For Behavior Tree, Class Hierarchy and JSON, import published metamodels and directed tests from upstream artifacts. Convert update semantics into native operations; document cases that cannot be translated or whose conflict policies differ from Arachne/Moirai. Validate using independent expected results under documented ModelSync policy. Do not compare Arachne's decentralized convergence proofs to centralized update/commit results as identical guarantees. Run deterministic seeded randomized executions over multiple logical workspaces if supported by core (suggest 2 first, then up to 8; 100 updates; 20/40/80% target concurrency with measured actual concurrency). Use 100 runs per case as pilot; 1,000 each if cheap. Report synchronization assumptions, schedule, random seed, final state hashes, failures. Define concurrency as causally incomparable operation pairs or the source's update-event ratio with exact methodology, do not mix them. This is supplementary validation of core applicability and correctness, not semantic LLM performance. If resources limited, prioritize paper's Car Window experiments and keep corpus results in thesis appendix.

## 8. Experimental methods

| Method ID | Representation | Selection | LLM behavior |
|---|---|---|---|
| reference-original | Original XMI + LemonTree diffs | Full | Original prompts/lexicon/schema; native resolution options. |
| state-full | Normalized full base/context + state-derived diff | Full | Matched schema, same model and lexicon. |
| operations-full | Same full base/context + ordered operations | Full | Matched schema, same model and lexicon. |
| static-only | Ordered ops + local context | Only static seeds | Matched, no expansion. |
| operation-guided | Ordered ops + local context | Static + dependency seeds | Matched, no expansion. |
| state-scoped | State-derived differences + local context | Same dependency selector | Matched, no expansion. |
| changed-only | All changed elements + ordered operations | No local filtering | Matched, no expansion. |
| operation-agent | Same as proposed | Same + adaptive expansion | Optional bounded tool use. |
| deterministic | Native operations | Core static conflicts | Fixed policy, no LLM. |
| state-scoped | Same normalized state diffs | Matched structural neighborhood | Optional selection-vs-representation ablation. |

State-full and operations-full use the same model serialization, base/branch snapshot convention, prompts, lexicon, response constraints and provider settings except the change representation. The primary selection comparison is operations-full vs operation-guided. Use full input when within hard provider limits; report overflow rather than silently changing baseline. If giving static conflict hints only to scoped arms, report separately and run a matched-hint comparison when claiming semantic detection improvement. Raw LLM findings, known native static findings, and combined system results must be separately recorded. Native deterministic baseline does not receive semantic oracle. No provider tuning per benchmark case. For detection, compare each method end-to-end; for resolution-only quality, use a separate matched experiment supplying the same neutral conflict evidence and feasible plan summaries to each resolver (no oracle labels/winners). Do not confuse correct detection with executable resolution. Run reference reproduction with original wider vocabulary and report distinct metrics; historical results from paper are not newly measured baselines.

Default live settings: pinned model identifier, temperature 0 when supported, response cap, seed when supported (not a guarantee of deterministic LLM output), timeout and bounded retries. Same config across comparable arms. Randomize execution order using seed to reduce time/provider drift; keep independent sessions per run, no cross-case memory. Record actual model returned, provider timestamp, exact prompt hash and prompt version. Cost limits: user supplies max requests/tokens/cost before live runs. Stop explicitly and mark unexecuted conditions, do not silently skip. Never call live APIs by default in tests or CI.

## 9. Evaluation outputs and metrics

One JSONL run record per scenario/arm/repetition (plus one JSONL call record per LLM call). Use unique run IDs and immutable raw artifacts. At minimum:

```text
RunRecord: runId, experimentId, caseId, caseHash, family, factors,
  method, repetition, seed, codeRevision, configHash, providerMode,
  model, heads, sourceProvenance, detectorResults, candidateGroups,
  selectedIds, omittedIds, findingIds, matchingResults, decisions,
  planStatuses, validationResults, resolutionOperationIds,
  independentChangeResults, finalStateHashes, status, errorCode,
  phaseTimingsMs, inputTokensTotal, outputTokensTotal, maxCallInputTokens,
  callCount, retryCount, fallbackCount, estimatedCost, startedAt, finishedAt
```

Call record: request ID, parent run ID, prompt/schema/lexicon hash, model settings, raw response/error, actual usage, cache usage, latency, tool calls and selected context IDs. Unknown usage must be null, not zero. Record prompt payloads locally where licensing/privacy allows; never log secrets. Output `runs.jsonl`, `calls.jsonl`, `metrics.csv`, `summary.json`, `manifest.json`, `coverage.csv`, and generated plots with units/denominators. Retain failed runs and incomplete scenarios.

Metrics implementation:

- Candidate coverage = oracle conflicts with their required evidence jointly available in at least one analysis task / all oracle conflicts; report scoped initial vs after expansions. Distinguish selection miss from LLM miss. For full baseline all evidence present only if not truncated/overflow.
- Conflict matching: construct bipartite match between findings and oracle instances using predeclared evidence equivalence; one-to-one maximal matching with deterministic tie-break. Matched TP; unmatched findings FP, unmatched oracle FN; duplicate reports not extra TP. Unclassifiable novel reports handled by explicit annotation policy and reported separately. Compute detection F1 and strict class-aware F1, classification accuracy conditional on detection, micro and per-family rates. For no-conflict scenarios report false positive count/rate; define undefined ratios as null.
- Token cost: sum actual input/output across ALL calls, including instructions, lexicon, expansions, validation requests that invoke LLM, retries, and fallbacks. Also max per-call context, selected element/op ratio, call count, cached usage. If a provider does not report actual usage, report estimate separately. Savings = 1 − proposed total input / paired full-ops input. Never compare only one scoped call with one full scenario if multiple calls occurred.
- Resolution: binary-feasible fraction, accepted plans / all required decisions, oracle-verifiable allowed outcomes / verified decisions, semantic unverified fraction, abstentions, rejects, stale cases, and end-to-end scenario success. Separate structural validity from semantic preference. Where both binary outcomes are acceptable, count either; where neither is acceptable, semantic abstention is valid merge behavior but not resolved; mandatory groups cannot abstain.
- Independent change preservation: evaluate declared effect postconditions; not just retained operation IDs. Conflicting group effects are evaluated separately.
- Convergence: equal canonical logical hash for all synchronized replicas/workspaces under same accepted decision. Report only after synchronization and compare history hash separately. Failure is not convergence success merely because unchanged workspaces are identical. A valid semantic abstention may count as convergence only after actual native merge and synchronization.
- Repeatability: decision distribution over repeated identical inputs; report same-decision frequency, not as correctness. Deterministic engine replay same plan must be identical.
- Runtime: wall time, native detection, extraction, provider, planning, validation, synchronization; report median/p95 and sample size. Cost using actual usage and pinned price assumptions; do not fabricate unknown rates.
- Corpus applicability: all-file parsing, exact representation, partial support, unsupported/error, instance/replay outcomes and feature-specific coverage. Keep denominator definitions in reports. Do not claim 100% completeness unless supported within explicit scope.

Paired analyses by case; cluster/group by source family and seed. Repeated runs are not independent domain samples. Produce token vs conflict recall/F1 plot, recall vs noise/size, selection coverage vs radius, latency vs token use, resolution outcome breakdown, corpus stage funnel. No fabricated plots/results; plots generated only from real or clearly labeled mock data.

## 10. CLI and configuration

Illustrative command surface; adapt to actual language CLI syntax but expose equivalent functionality. All commands default offline. Live requests require `--live` and budget confirmation in config.

```sh
modelsync sources verify --manifest sources.lock.json
modelsync benchmark prepare --dataset car-window --source ./external/wimmer
modelsync benchmark generate --seed 42 --config configs/scaling.yaml
modelsync inspect case ov4 --show-operations
modelsync detect --case ov4 --mode incremental
modelsync context --case ov4 --method operation-guided --radius 1
modelsync resolve --case ov4 --method operation-guided --provider mock
modelsync benchmark run --config configs/pilot.yaml --provider mock
modelsync benchmark run --config configs/final.yaml --provider live --live
modelsync benchmark report --runs results/<experiment-id>
modelsync coverage --dataset ./external/modelset-v0.9.4
modelsync case-studies run --config configs/case-studies.yaml
```

Example config (illustrative values to freeze after pilot):

```yaml
experiment_id: pilot-v1
seed: 42
dataset: car-window
case_selector: isolated
methods: [state-full, operations-full, static-only, operation-guided]
repetitions: 1
provider:
  mode: mock
  model: SET_PINNED_MODEL_FOR_LIVE_RUNS
  temperature: 0
  max_output_tokens: 1024
  timeout_seconds: 60
  max_retries: 1
context:
  radius: 1
  scoped_input_tokens: 8192
  max_expansions: 2
  max_turns_per_candidate: 4
  fallback: none
  include_static_hints: false
budget:
  max_calls: 100
  max_total_tokens: 500000
  max_cost: null  # live run requires explicitly configured limit or explicit no-cost-cap choice
resolution:
  mandatory_decisions: [LEFT, RIGHT]
  semantic_decisions: [LEFT, RIGHT, ABSTAIN]
  semantic_failure_policy: block  # separate optional skip-on-error arm
  reject_stale: true
  atomic: true
```

`include_static_hints: false` excludes known static labels from LLM prompt in matched raw-detection arm; native conflicts still seed selection and remain in system-level reporting. Provide separate matched `true` configuration. In static-only mode use only native seed groups; in operation-guided mode use both paths. `reference-original` loads native upstream prompt and lexicon artifacts, not this example config's binary schema. Validate configuration and fail fast when unsupported values are used. Nonzero exit on invalid fixture, failed validation, incomplete budget-limited run, or missing source; structured statuses within result files distinguish reasons.

## 11. Repository structure and documentation

Adapt to existing codebase; do not force a new monorepo. Suggested logical layout:

```text
ModelSync/
  AGENTS.md
  README.md
  docs/
    architecture.md
    core-semantics.md
    decisions.md
    context-selection.md
    evaluation-protocol.md
    replication.md
  src/                       # existing implementation retained
    core/
    adapters/
    context/
    analysis/
    resolution/
    evaluation/
  prompts/
    analysis-v1.md
    decision-v1.md
    lexicon/
  schemas/
    model.schema.json
    operation.schema.json
    analysis-response.schema.json
    resolution-decision.schema.json
    fixture-oracle.schema.json
    run-record.schema.json
  benchmarks/
    cases/
    generators/
    sources.lock.json
  configs/
    pilot.yaml
    final.yaml
    case-studies.yaml
  tests/
    core/
    context/
    resolution/
    adapters/
    benchmark/
    integration/
  scripts/
  results/                   # gitignored raw runs; selected archival outputs separate
  .env.example
  .gitignore
```

README explains setup, build/test, offline example, source acquisition, live run, reproducibility, limitations and citation. `AGENTS.md` must list architecture boundaries, exact build/test commands, existing operation semantics, ID/order/tombstone rules, immutable fixture policy, no oracle leakage, no API secrets, no live calls in CI, and requirement to log changes and preserve existing tests. `docs/core-semantics.md` documents each native operation with preconditions, effects, inverse/compensation support, conflict matrix, ordering semantics and known limits. `docs/context-selection.md` includes pseudocode, dependency edges, incremental invalidation and known misses. `docs/evaluation-protocol.md` freezes experiment choices, scoring, denominators and deviations. Add comments where algorithms are non-obvious, not excessive generated commentary. Keep all academic contribution boundaries explicit.

## 12. Acceptance tests

### Core regression (existing plus characterization)

- Replay same operation history twice yields same logical state; duplicate application handled by documented core protocol, not assumed generic idempotence.
- Checkout creates two independent workspaces; base unchanged by branch edits; update/commit retain original history and no duplicate public operations.
- Concurrent rename/rename, delete/modify, distinct-property edits, ordered insertions, removals, duplicate occurrences and reference changes match existing documented conflict/resolution policy.
- Deleted element is hidden and rejects new edits; existing historical changes replay according to core rules; recreation restores the appropriate logical state.
- Every test confirms whether unsupported property types are truly unsupported or implemented; no silent loss.

### New context module

- Known static conflict always becomes a candidate, regardless of radius.
- OV4-like different-property additions under the same owner become candidates even with empty static result.
- OV2-like association/ownership and V1/V2-like inheritance relationships are traversed with explicit evidence.
- Disjoint edits yield no candidate under configured radius; benign shared-owner edits may yield candidate but must not be labeled a conflict by selector.
- Deleted/pre-state and newly created/post-state dependencies are available; order anchors included.
- Same input produces byte-stable context output; every selected ID resolves; oracle sentinel text never appears in any prompt or tool response.
- Batch and incremental candidate sets agree at every prefix of a generated edit sequence; changes to dependency edges invalidate affected keys.
- Token overflow, candidate grouping, dependency-cycle cases and overlapping decision groups are tested. No silent dropping.

### Resolver and provider

- Valid LEFT/RIGHT plans preserve all independent edits and satisfy the expected selected group effects.
- Invalid plan ID, unknown evidence IDs, malformed JSON, timeout, missing response, refusal, stale head and insufficient budget are distinct failure paths; no model changes on failure. Mandatory ABSTAIN is rejected; semantic ABSTAIN commits the normal merge without compensation, records the unresolved semantic finding and preserves both effects.
- No feasible binary alternative blocks mandatory reconciliation; for semantic-only groups an explicit ABSTAIN may permit a normal merge. Never manufacture a feasible plan.
- Coupled plans are composed atomically or rejected; duplicate accepted transaction does not duplicate history.
- Model structure validated under supported rules, no unintended visible dangling references where policy requires, final synchronized hashes equal.
- Provider mocks and recorded outputs explicitly labeled; live requests never made in unit tests; all tokens/retries/fallbacks included in accounting.

### Benchmark and adapter

- Each source-derived branch replays to independently established expected state; partial imports clearly classified.
- Exact original case counts and provenance reported; source artifact absence flagged as blocked/reconstructed.
- Six isolated and four combined conditions represented, with independent oracles where source supports them. At minimum, implement self-authored analogues offline if upstream artifacts unavailable, label them synthetic, do not count as reproduction.
- Negative fixtures contribute false positives, duplicated findings not double-counted as TP, missed candidate yields FN in end-to-end scoring, undefined ratios null.
- Same seed yields identical synthetic fixture hashes; report generation failures and input manifest.
- ModelSet coverage returns one row per discovered file including all failures; no LLM requests.
- Directed cases test actual ModelSync policy; differing CRDT semantics recorded rather than forced to match.
- Report builds from run records only and includes full denominator, status breakdown and experiment configuration.

## 13. Implementation milestones and definition of done

| Phase | Tasks | Exit criteria |
|---|---|---|
| 0. Repository audit | Read existing code, map contracts, preserve tests, document baseline semantics and architecture. | Reproducible build and regression suite; documented gaps. |
| 1. Dataset + core adapter | Source manifest, neutral model format, two branches, replay, source-state validation, basic fixtures. | Offline replay and native detector verified on independent small cases; source provenance clear. |
| 2. Context extraction | Footprint index, graph, candidate grouping, static and semantic seeds, budget-aware serializer. | Tests cover static and no-static interactions; deterministic output; batch/incremental equivalence. |
| 3. Resolver | Structured response schemas, mock provider, plans, validation, atomic native apply. | Offline end-to-end fixture suite, including fail-closed tests and independent changes. |
| 4. Benchmark | Baselines, metric scorer, noise generator, JSONL/CSV, budget controls. | All principal methods run offline against mock; oracle isolation verified; reports reproducible. |
| 5. Live pilot | One pinned provider, six isolated cases, inspect token costs, validate schemas and plan viability. | Real logs, no fake outcomes; revise config/oracle methodology before freezing final experiment. |
| 6. Final study | Published combined cases, generated variants, repeated controlled arms. | Frozen manifest, results, failures, comparisons, raw/derived artifact separation. |
| 7. Supplementary corpus | Ecore coverage and three published case studies. | Reproducible offline applicability report and policy-aware tests. |
| 8. Artifact release | README, AGENTS.md, architecture, pinned dependencies, archive metadata. | New developer can run offline example and tests from clean checkout; live steps documented. |

Minimum publishable prototype: phases 0–6 with trustworthy comparison and executable plans. The supplementary corpus can follow if constrained. Do not implement optional GUI, multi-agent system or all-domain semantic reasoning before the core study works.

## 14. Limitations and decisions to validate with repository owner

- Existing ModelSync source code has not been inspected in preparing this specification. Class/interface names, language, BAG support, semantic-plan capability and exact merge transaction API must be verified by the implementing agent.
- The original MODELS 2025 artifact directory and exact scenario files were not inspected at file level here; the repository README and uploaded paper establish their intended contents. The included synthetic reference fixtures are not a reproduction. Acquire and verify source files and license before claiming exact reproduction. The original history is state-derived, reconstructed operations are not real recorded IDE actions.
- Selection by local structure is heuristic and cannot guarantee complete semantic detection. Report misses; do not claim context reduction solves every context-window problem.
- Only two executable side-selection alternatives are proposed. Mandatory syntactic conflicts cannot abstain. For semantic-only conflicts ABSTAIN keeps both original effects and records the unresolved semantic finding; this is not the same as the original paper’s affirmative A+B recommendation or consultation. Additional alternatives may be future work.
- Semantic correctness cannot be inferred solely from structural convergence or an LLM rationale. Some semantic scenarios will be unverified without explicit constraints. No human study is planned.
- The proposed default budgets, experimental size, graph depth and provider choices are design suggestions, not validated parameters. Freeze them after pilot. Do not claim prior novelty until literature review is completed.


## 15. Normative v2 additions and runnable starter kit

The integration contract in docs/INTEGRATION_CONTRACT.md is normative and takes precedence over any ambiguous earlier wording. The provided Python reference package is an executable specification for selection, decision gates and scoring, not the native ModelSync engine. Port or adapt it to the repository rather than creating a second production merge engine. Include `state-scoped` (same structural selector using state-derived differences, no privileged recorded history) as a required matched baseline for attributing any benefit specifically to operation history. Include `changed-only` and optional `global-summary` arms to quantify local selection and disconnected semantic interactions. Use a common semantic-only detection task across arms and always preserve known native mandatory conflicts in the reconciliation stage. See configs/experiment.json and docs/INTEGRATION_CONTRACT.md for explicit pilot/final separation, semantic abstention metrics and native integration acceptance criteria.
