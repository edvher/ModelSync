# ModelSet v0.9.4 — applicability of the native model representation to Ecore

How much of a real corpus of Ecore metamodels can ModelSync's native
representation hold, and with which semantics? This document describes the
method, the Ecore profile that was declared before the run, the measured
results on all 5,475 Ecore files of ModelSet v0.9.4, and what the results do
and do not show.

**Status of every number below: measured, offline, deterministic. No LLM, no
network, no code from the archives was executed.** The numbers come from the
commands in [Commands that were run](#commands-that-were-run); the complete
generated report is
[`research/results/modelset-v0.9.4/modelset-report.md`](../research/results/modelset-v0.9.4/modelset-report.md).

This is supplementary applicability evidence for the model representation. It
is **not** a merge, conflict-detection or conflict-resolution result: ModelSet
contains metamodels and labels, no editing histories and no conflict ground
truth. Nothing here touches the LLM pipeline, the Car Power Window cases or
the Arachne case studies (Behavior Tree, Class Hierarchy, JSON), which remain
a separate, pending experiment.

## What existed, what was added

| Requirement (delta specification) | Before this change | Added |
|---|---|---|
| Ecore reader / importer | none ([implementation-status.md](implementation-status.md): "No Ecore importer, no ModelSet sweep") | `ModelSync.Research.Corpus/Ecore` — a C# Ecore XMI reader |
| Dataset ingestion, manifest | none | `Ingestion/` — zip and directory sources, read-only SQLite access, manifest and identity check |
| Mapping to the native representation | none; the core's limits were documented in [core-semantics.md](core-semantics.md) | `Mapping/` — declared profile, metamodel-as-model import, fidelity check, instance exercise |
| Coverage CLI and reports | `modelsync-research` had no coverage command | `coverage` command, `Runner/`, `Reporting/` |
| Native collection kinds | `Single`, `UnorderedSet`, `List`, `Map` | **unchanged** — no ordered set, no bag, no enforcement was added |
| `ModelSync.Core`, `ModelSync.Research` | – | **not modified** |

Baseline before the change: `dotnet test` — 384 passed. After: 464 passed,
2 skipped (the two tests that need the real archive); with
`MODELSYNC_MODELSET_DIR` set, 466 passed. (Counts of that change, on its own
branch; the merged suite is larger — see
[implementation-status.md](implementation-status.md).)

## Inputs and provenance

| Input | Role | SHA-256 of the supplied file |
|---|---|---|
| `modelset.zip` | built release: raw models, databases | `e2f435e5f07c1a66cad5098a19729d1a1bc9e055150e070812ec6e93221bf1af` |
| `modelset-dataset-0.9.4.zip` | source snapshot: README, CITATION, LICENSE, the same `ecore.db` | `1269d41b4bf6ad18b9d583589c177a988ec4c88fe3dc769e974b0c6278f7fb3a` |

These are hashes of the supplied files, not verified upstream release
checksums. `ecore.db` (sha256 `077ee714…d816`) is byte-identical in both
archives (measured). The source snapshot states the LGPL-3.0 for the dataset
(`LICENSE.md`, `README.md` § License); the individual models come from public
repositories with their own licences. Nothing from the corpus is committed to
this repository — only hashes, paths, the dataset's annotation labels (in the
manifest) and this repository's own findings. Cite the dataset as
Hernández López, Cánovas Izquierdo, Sánchez Cuadrado, *ModelSet: a dataset for
machine learning in model-driven engineering*, DOI 10.1007/s10270-021-00929-3.

Only `raw-data/repo-ecore-all/data/**/*.ecore` and `ecore.db` are read. The
derived `graph/` and `txt/` representations and the UML corpus are ignored.

## Method

### Ingestion and manifest

- The input is a zip or an extracted directory; the wrapper directory
  (`modelset/`, or none) is detected. Zip members are streamed, nothing is
  extracted. An archive is rejected when a member name is absolute, contains
  `..`, or two members normalize to the same path; symbolic links are never
  read; an entry that expands beyond its declared size is rejected.
- The **primary corpus is the raw `.ecore` inventory**. `ecore.db` is copied
  to a private temporary file, opened read-only and queried with the schema
  as shipped (`models JOIN metadata`). It annotates and cross-checks the
  inventory; the 17,694 rows of `models` are never a denominator.
- A model's id is its path after `raw-data/`. `dataset-manifest.jsonl` has one
  sorted line per file: `model_id`, `archive_relative_path`, `repo`,
  `filename`, `sha256`, `size_bytes`, `annotated`, `metadata`, `annotations`.
  Zip and directory input give the byte-identical manifest (tested, and
  measured on the real corpus).
- Strict verification fails (exit 1) when the raw files and the annotated ids
  differ, or when the pinned archive does not have 5,475 files. A different
  input is processed with its own count.

### The Ecore reader — and the deviation from EMF

The specification asks for a standards-aware reader such as EMF. **EMF is a
Java library; it was not available and was not used.** The reader is a C#
implementation (`EcoreXmiReader`) driven by a table of the Ecore metamodel
itself (`EcoreMetamodel`: 20 metaclasses with their features, feature order,
defaults and derived features). An XML element is only ever interpreted as a
feature of the metaclass of its parent:

- roots: an Ecore object, or `xmi:XMI` with several roots; nested
  `eSubpackages`;
- the type of a child from `xsi:type` / `xmi:type` or the feature type; an
  abstract feature type needs an explicit type;
- Ecore defaults when an attribute is absent (`ordered=true`, `unique=true`,
  `lowerBound=0`, `upperBound=1`, `changeable=true`, …); "absent" and
  "explicitly the default" stay distinguishable;
- `eType` from `eGenericType` by erasure, `eSuperTypes` from
  `eGenericSuperTypes`, inherited features in EMF order;
- references as whitespace-separated tokens with an optional type prefix
  (`ecore:EDataType http://…#//EString`) or as `href` elements;
- fragments as EMF defines them: `#//A/b`, `#/1/A`, bare `//A`, `xmi:id`,
  `name.N` for the N-th sibling of that name, `%source%` for annotations,
  `@feature.index`.

Unknown features, unknown or mismatching types, illegal literals and values
for derived features are **load errors**: the file fails `ecore_loaded`. These
rules follow the documented behaviour of EMF's `XMLHandler`; they were not
cross-checked against EMF. `ecore_loaded` PASS therefore means "this reader
raised none of the errors it implements", not "EMF loads it" and not
"`EcoreValidator` accepts it".

XML is parsed with DTD processing prohibited and no resolver.

### Reference resolution

A URI is resolved to exactly three places: the same document; a built-in
package through a declared mapping (Ecore, XMLType and the XML namespace
package, by namespace URI or by their `platform:/plugin|resource/org.eclipse.emf.ecore/model/*.ecore`
location); another file **of the corpus** addressed by a relative path. A
registered-package nsURI, any other `platform:/` URI, an absolute path, a
missing file, a missing fragment, a target of the wrong kind or a duplicate id
is recorded as unresolved with its reason. Nothing is fetched, and no
placeholder is counted as resolved.

### Two layers, kept apart

**(a) The metamodel as a model.** Every Ecore object becomes a native element
typed by an element that stands for its Ecore metaclass; attributes present in
the document become single-valued properties; children and resolved
references become native `Reference` values (single, or items of a native
`List` in document order). Unresolved references are stored as string literals
under `<feature>!unresolved`, never as references. The import goes through
`ModelService.Apply`; the history is replayed into a fresh `ModelState` and
both states must be equal. This layer shows that an Ecore metamodel can be
stored and edited *as data*.

**(b) Instance-level semantics of the described language.** Each structural
feature is classified by its declared `(lowerBound, upperBound, ordered,
unique)`:

| Declaration | Semantics | Native kind | Representation |
|---|---|---|---|
| `upperBound = 1` | single | `Single` | EXACT |
| many, ordered, not unique | List | `List` | EXACT |
| many, not ordered, unique | Set | `UnorderedSet` | EXACT |
| many, ordered, unique (the Ecore default) | **OrderedSet** | none — held in a `List` | **APPROXIMATED** |
| many, not ordered, not unique | **Bag** | none | **UNSUPPORTED** |
| `upperBound = 0` / `-2` | prohibited / unspecified | none | UNSUPPORTED |
| negative lower, upper < -2, lower > upper | invalid | none | ERROR |

Storing `ordered=true, unique=true` as properties (layer a) is not the runtime
semantics of an ordered set (layer b); the two are never added up.

### The declared profile

`EcoreProfile` (id `modelsync-ecore-structural-profile/1`) is a constant of
the code: 72 constructs, each with an outcome on three independent layers —
**representation** (can native elements, properties and collection kinds hold
the declared semantics?), **runtime enforcement** (does the core reject a
violating state or operation?), **operation support** (do native operations
express the edits?) — one of EXACT, APPROXIMATED, UNSUPPORTED,
NOT_APPLICABLE, ERROR, with a reason. The full table with reasons is
`modelset-features.csv`. In short:

- **In the profile, exact representation:** packages incl. nested, classes
  (abstract / interface / single and multiple inheritance as metadata), enums,
  attributes and references with single / List / Set semantics, primitive
  types with a native value kind, bounds, containment, opposites, keys,
  defaults and flags *as metadata*.
- **In the profile, approximated:** ordered sets (native List without
  uniqueness), types stored as string literals (dates, big numbers,
  characters, custom Java-bound data types).
- **Outside the profile (listed, not judged):** EOperations and parameters
  (signatures are data; behaviour cannot be invoked), generics (only the
  erasure is used), bags, `upperBound` 0 and -2, data types without a storable
  value (EJavaObject, feature-map entries), derived and volatile features,
  features typed by Ecore's own metaclasses, constraints in annotations,
  cross-resource containment, root objects that are not packages.
- **Enforcement:** the core validates none of bounds, type conformance,
  abstractness, containment (single owner, cascade), opposites, ID uniqueness
  or uniqueness in an ordered collection. All of these are UNSUPPORTED on the
  enforcement layer whatever their representation.
- Invalid and unresolved constructs are ERROR *inside* the profile, so they
  keep a file out of every verdict instead of being ignored.

Disclosure: the pipeline was developed against seeded samples and two trial
sweeps of the corpus (they found three defects of the implementation: a
metamodel-table parsing bug, a subtype-conformance bug for classes from other
files, and erased generic types being reported as invalid). After the trial
sweeps the profile changed in two ways, both stricter: the three
`invalid.*` rules were added (0 occurrences in the corpus) and every ERROR
rule was moved into the profile. No outcome was relaxed. The recorded run was
made from the committed code with a clean working tree.

### Independent fidelity check

`FidelityChecker` reads the source bytes a second time with a plain streaming
scan that knows nothing of the reader, its metamodel table or the importer,
and compares it with what is stored in the native model **after replay**:
metaclass and containment position of every object, the attributes in the
checker's own table with its own copy of the Ecore defaults, the number and
order of children, and for every reference either the unresolved literal or
the *name* of the resolved target (derived from the token, or from the scan's
own `xmi:id` index). Tests show that it reports a deviating native model
(changed bound, flag, name, type, order, extra child).

Its limits: same XML library and same bytes; its tables were written by the
same author as the reader, so a shared misreading of Ecore would not be
caught; targets are confirmed by name, not identity; positional, annotation
and cross-document-id fragments are counted as *not independently checkable*;
the one cross-resource containment proxy of the corpus is not compared; it
checks stored data (layer a), not runtime semantics.

### Instance construction and native edit / replay

For every concrete class of every imported metamodel (no sampling — it was
cheap enough to run on all files):

1. **Construction.** A small instance is built that satisfies lower bounds,
   types, containment and opposites, recursively for required children and
   references. Whether a finite instance exists is decided first (fixed points
   over mandatory containment and mandatory container chains). The result is
   validated by a *host-side* checker that reads the native state — bounds,
   uniqueness, value kinds, target types, single ownership, opposite symmetry —
   because the core checks none of these.
2. **Edits.** Every changeable feature is edited through
   `ModelService.Apply` and the model is compared with the expected state
   after each step: set / replace / unset; set add / idempotent re-add /
   remove; list insert at tail and head, duplicate insert, move (a re-executed
   insert), remove, and a rejected second removal; references with their
   opposite end as a second operation; element create, delete, rejected edit
   of the deleted element, resurrect.
3. **Replay.** The workspace history is replayed into a fresh `ModelState`;
   the workspace is committed and a second workspace checked out; all states
   (tombstones included) must be equal.

Statuses are kept apart: `PASS`, `PARTIAL` (some classes), `NOT_FEASIBLE` (no
finite instance, or the type is unavailable — with a reason code; `BUILDER_*`
codes mean the deterministic builder gave up without proving infeasibility),
`UNSUPPORTED` (needs a bag or an unsupported data type), `NOT_APPLICABLE` (no
concrete class), `NOT_ATTEMPTED`, `TIMEOUT`, `FAILED` (the core rejected an
operation or produced another state). The exercise is deterministic for a
seed. It is evidence for representative instances, not a proof for all.

The exercise also *measures* the absence of enforcement instead of assuming
it: it inserts a duplicate into every exercised ordered-unique feature, unsets
required features, exceeds finite upper bounds and creates elements typed by
abstract classes, and counts what the core accepts.

### Runner

Modes `inventory`, `pilot` (the 200 files with the smallest SHA-256 of
"seed, model id") and `full`. Each file runs in its own try/catch under a
cooperative deadline; an exception or a timeout marks its stage and leaves
later stages `NOT_RUN`. Results are emitted sorted by model id. `--resume`
reuses per-file results only when the manifest hash, the code identity (hash
of the assemblies), the profile, the seed and the timeout are the same.

## Commands that were run

Environment: Ubuntu 24.04.5 LTS (x64), .NET 10.0.15, 4 logical processors,
4 workers, 60 s per file, seed 42. Git commit of the code
`688efe2beb99ab57cbb9483f9fe37ef7c24d41ad`, working tree clean.
`MODELSYNC_MODELSET_DIR` pointed at the directory with the two archives.

```text
dotnet test                                                                      exit 0   464 passed, 2 skipped
MODELSYNC_MODELSET_DIR=<dir> dotnet test                                         exit 0   466 passed
modelsync-research coverage --output research/results/modelset-v0.9.4/inventory --mode inventory
                                                                                 exit 0   3 s
modelsync-research coverage --output research/results/modelset-v0.9.4/pilot --mode pilot --seed 42 --work-dir <scratch>
                                                                                 exit 0   10.8 s, 200 files
modelsync-research coverage --output research/results/modelset-v0.9.4 --mode full --seed 42 --timeout-ms 60000
                            --workers 4 --feature-detail --work-dir <scratch>    exit 0   89.0 s, 5,475 files
```

(`modelsync-research` = `dotnet run --project src/ModelSync.Research.Cli --`.)

`dotnet test` note: the pre-existing test
`EndToEndServerTests.PublicSubscription_StreamsCommittedOperations` failed
intermittently on this machine: in 3 of 10 consecutive runs of the whole
suite, and in 2 of 10 consecutive runs with the new tests filtered out (it
subscribes and commits without waiting for the subscription). It is unrelated
to this change; the counts above are from runs in which it passed.

Reproducibility checks that were run: the full sweep was repeated from the
**extracted directory** instead of the zip (exit 0, 93.5 s) — manifest,
construct table, error log and per-feature detail byte-identical, coverage
table identical in every column except the `_ms` columns; and repeated with
`--resume` on the checkpoint (5,475 of 5,475 files reused, 2.3 s, identical
outputs).

## Results

### Inventory

| Item | Count |
|---|---:|
| Raw `.ecore` files (the file-level denominator) | 5,475 |
| `metadata` rows / `models JOIN metadata` rows | 5,475 / 5,475 |
| `models` rows (not a denominator) | 17,694 |
| Raw files without metadata / metadata ids without a file / repo-filename mismatches | 0 / 0 / 0 |
| Identity verified (strict) | yes |
| Distinct content hashes | 5,475 (no two files have identical bytes) |
| Distinct file names | 2,627 (ids are full paths; e.g. many `library.ecore`) |

### Stages (full run, denominator 5,475)

| Stage | PASS | of 5,475 | conditional denominator | conditional | other statuses |
|---|---:|---:|---|---:|---|
| discovered | 5,475 | 100.00 % | 5,475 | 100.00 % | – |
| xml_parsed | 5,474 | 99.98 % | 5,475 discovered | 99.98 % | FAILED 1 |
| ecore_loaded | 5,472 | 99.95 % | 5,474 XML-parsed | 99.96 % | FAILED 2, NOT_RUN 1 |
| references_resolved (all of them) | 5,026 | 91.80 % | 5,472 loaded | 91.85 % | PARTIAL 446, NOT_RUN 3 |
| mapped (import + replay equal) | 5,472 | 99.95 % | 5,472 loaded | 100.00 % | NOT_RUN 3 |
| fidelity_checked | 5,472 | 99.95 % | 5,472 mapped | 100.00 % | NOT_RUN 3 |
| instance_construction (every concrete class) | 4,878 | 89.10 % | 5,425 mapped with a concrete class | 89.92 % | PARTIAL 395, NOT_FEASIBLE 151, UNSUPPORTED 1, NOT_APPLICABLE 47, NOT_RUN 3 |
| native_edit_replay | 5,273 | 96.31 % | 5,273 with an instance | 100.00 % | NOT_ATTEMPTED 152, NOT_APPLICABLE 47, NOT_RUN 3 |
| constraints_checked | 0 | – | – | – | NOT_RUN 5,475 (no evaluator; outside the profile) |

Timeouts: 0. Exceptions: 0. The slowest file took 17.2 s of its 60 s budget.

The three files that were not loaded:

- `…/srijanighosh87/MasterThesisDev/com.kaleidoscope.core.aux.simpletree/model/SimpleTree.ecore`
  — **not well-formed XML**: `'xsi' is an undeclared prefix. Line 5, position 15.`
  The document uses `xsi:type` without declaring `xmlns:xsi`. This is the file
  a third-party parser had reported as "unbound prefix"; the .NET parser
  rejects it for the same reason. It was not repaired, not retried and not
  dropped: it is counted in every denominator as `xml_parsed` FAILED with all
  later stages NOT_RUN.
- `…/Teiid-Designer/teiid-designer/tests/org.teiid.designer.core.test/testdata/relational.ecore`
  and `…/Teiid-Designer/teiid-modeshape/…/ecore/Library.ecore` — well-formed
  XML, **Ecore load error**: they write contents under the derived features
  `eReferences` / `eAttributes` (28 occurrences), which are not loadable.

### Coverage verdicts

| Verdict | Files | of 5,475 | of 5,472 loaded and fidelity-checked |
|---|---:|---:|---:|
| strict whole-file exact, including runtime enforcement | 85 | 1.55 % | 1.55 % |
| **strict whole-file exact** (representation) | 491 | 8.97 % | 8.97 % |
| **declared-profile exact** | 592 | 10.81 % | 10.82 % |
| **declared-profile supported** (exact or declared approximation) | 5,026 | 91.80 % | 91.85 % |

- *strict whole-file exact*: fidelity check passed, every reference resolved,
  no construct outside the profile, every construct EXACT on the
  representation layer.
- *declared-profile exact*: the same, judged on in-profile constructs only;
  out-of-profile constructs are listed (1,990 of 5,472 files have one).
- *declared-profile supported*: every in-profile construct EXACT or
  APPROXIMATED as declared. The step from 592 to 5,026 is almost entirely the
  ordered-set approximation: 4,707 files have at least one ordered-unique
  multi-valued feature.
- *including enforcement*: 85 files are exact on the enforcement layer too —
  they declare nothing the core would have to enforce (no typed features, no
  inheritance, no abstract classes).

Mutually exclusive file categories: EXACT 491, PARTIAL 4,009, UNSUPPORTED 526
(a bag, an unspecified multiplicity, generics or an unsupported data type),
UNRESOLVED 446, ERROR 3, INVALID_CONSTRUCT 0, UNASSESSED 0.

### Collection semantics of 235,733 structural features

| Declared semantics | Features | Share of the 66,962 multi-valued | Native kind | Representation / enforcement / operations |
|---|---:|---:|---|---|
| single | 167,193 | – | `Single` | EXACT / EXACT / EXACT |
| **OrderedSet** (ordered, unique) | 50,744 | 75.78 % | none — `List` | APPROXIMATED / UNSUPPORTED / APPROXIMATED |
| List (ordered, not unique) | 2,907 | 4.34 % | `List` | EXACT / EXACT / EXACT |
| Set (not ordered, unique) | 12,963 | 19.36 % | `UnorderedSet` | EXACT / EXACT / EXACT |
| **Bag** (not ordered, not unique) | 348 | 0.52 % | none | UNSUPPORTED on all three |
| `upperBound = -2` | 1,578 | – | none | UNSUPPORTED |
| `upperBound = 0`, invalid bounds | 0 | – | – | – |

Three quarters of all multi-valued features are ordered sets, for which the
core has no native kind. This is the main finding on the representation.

Worst outcome per feature, over all constructs the feature uses (collection
kind, value type, bounds, containment, opposite, flags):

| Layer | EXACT | APPROXIMATED | UNSUPPORTED | ERROR |
|---|---:|---:|---:|---:|
| representation | 170,774 (72.4 %) | 55,404 (23.5 %) | 3,730 (1.6 %) | 5,825 (2.5 %, type unresolved) |
| runtime enforcement | 914 (0.4 %) | 0 | 234,819 (99.6 %) | 0 |
| operation support | 111,307 (47.2 %) | 121,995 (51.8 %) | 2,431 (1.0 %) | 0 |

The enforcement row is the honest counterpart of the representation row:
almost every feature declares something (a type, a bound, containment, an
opposite) that the core stores as metadata and does not enforce. The 914
features that are EXACT there are all attributes whose type is unresolved
and that declare no bound, default or enforced flag — no type rule could be
stated for them, which is no merit. Operation support is APPROXIMATED for every
containment reference, opposite and ordered set.

Value types: class 140,378; native primitive 73,266; enum 7,905; custom data
type 2,095; string-literal primitive 1,984; Ecore metaclass 1,987; unsupported
data type 2,083; erased generic 210; unresolved 5,825.

### References between metamodel elements

449,317 references: 342,044 resolved in the same document, 92,332 to a
built-in package, 4,646 to another corpus file (223 files), **10,295
unresolved (2.29 %) in 446 files** — 6,909 relative paths to files that are
not part of the corpus (392 files) and 3,386 absolute URIs that no declared
mapping covers (59 files: UML2, OCL, XSD, Xbase, GMF notation, `file:` and
`https:` URIs). No missing fragment, type mismatch or ambiguous id occurred.

### Fidelity check

5,472 files checked, 5,472 passed, 0 mismatches. Compared: 733,485 objects,
4,457,138 attribute values, 449,316 references — 438,664 resolved targets
confirmed by name, 358 resolved targets not independently checkable, 10,294
unresolved with the same literal on both sides. The imports are 3,362,545
native operations.

### Instance construction and native edit / replay (all 5,472 imported files)

| Item | Count |
|---|---:|
| EClasses / concrete | 140,921 / 120,584 |
| Concrete classes with a constructed, host-validated instance | 113,128 (93.82 %) |
| Concrete classes NOT_FEASIBLE | 7,308 (6.06 %), of which 238 the builder gave up on |
| Concrete classes UNSUPPORTED | 148 (0.12 %) |
| Concrete classes FAILED (core rejected an operation) | 0 |
| Instances created | 179,763 |
| Feature edit scripts run / passed / failed | 494,864 / 494,864 / 0 |
| Features not feasible / unsupported / not applicable | 8,460 / 4,393 / 85,896 |
| Native operations through `ModelService.Apply` | 6,186,118 |
| Files whose replay, committed public model and fresh checkout equal the live model | 5,273 of 5,273 |

Why 7,456 concrete classes have no instance: unresolved supertype 4,152;
unavailable external type 1,354; mandatory recursive containment 675;
builder budget 238; required reference to an Ecore metaclass 223; no
constructible reference target 212; no concrete target class 210; unbounded
mandatory container chain 194; required erased generic type 77; two mandatory
containers 50; required unsupported data type 48; required bag 23.

Features not exercised: derived or volatile 50,420; container end (written
through its opposite) 33,712; unsupported data type 3,791; unavailable
external type 3,164; no constructible target 2,877; Ecore metaclass target
2,292; unchangeable 1,764; bag 357; erased generic 221; other 151.

Measured absence of enforcement:

| Probe | Accepted by the core |
|---|---:|
| duplicate insert into an ordered-unique feature | 17,307 of 17,307 |
| edit above a finite upper bound | 312 |
| unset of a required single-valued feature | 82,893 |
| element typed by an abstract class | 11,357 |

and 217,929 invalid operations (edit of a deleted element, second removal of
a list item) were correctly rejected by `ModelService`.

Reading: within what the core claims — operations, replay, soft delete, list
identity — nothing failed on 6.2 million operations. What the metamodels
declare beyond that is not enforced, exactly as the profile says.

### Pilot

The seeded pilot (200 files, seed 42, 10.8 s) preceded the full run:
ecore_loaded 200, all references resolved 186, fidelity 200, instance
construction PASS 174, edit / replay 192; strict exact 18, profile exact 23,
profile supported 186. Its files are under `research/results/modelset-v0.9.4/pilot/`.

## Comparison with the published Arachne figures

Olivier, Del Fabro, Gérard, Combemale, *Automatic Generation of Local-First,
Collaborative Modeling Languages*, MODELS 2026, Table 2
(DOI 10.1145/3822455.3830305) report, for the same corpus: 5,475 Ecore files,
2,699 parsed, 2,376 generated and compiled. Those are Arachne's results.

| Stage | Arachne (published) | ModelSync (measured here) | Same stage? |
|---|---:|---:|---|
| Ecore files in the corpus | 5,475 | 5,475 | yes |
| well-formed XML | N/A | 5,474 | no — XML only |
| parsed (Arachne) / loaded as Ecore without load error (ModelSync) | 2,699 | 5,472 | **no** |
| all references resolved offline | N/A | 5,026 | no |
| imported as a native model, replay equal, fidelity check passed | N/A | 5,472 | no |
| generated and compiled | 2,376 | N/A | no — ModelSync generates no code |
| instances constructed for every concrete class | N/A | 4,878 | no |
| native edit and replay passed | N/A | 5,273 | no |
| declared-profile supported (ordered sets approximated) | N/A | 5,026 | no |
| strict whole-file exact | N/A | 491 | no |

Only the first row is comparable. Arachne parses with its own front end and
then generates and compiles a typed, local-first implementation per language;
ModelSync loads the metamodel into one generic, untyped runtime. Loading a
file into a runtime that enforces nothing is a much weaker statement than
generating and compiling code for it, and the pipelines reject files for
different reasons. **No superiority claim follows from this table.** If a
single ModelSync number is to be placed next to a code-generation result, the
strict one (491) is the honest candidate, not 5,472.

## Limitations

- **No EMF.** The reader is our implementation; its load errors are our
  reading of EMF and were not verified against EMF. Near-100 % loading
  reflects that the corpus is mostly EMF-serialized and that loading is not
  validation; only a handful of `EcoreValidator` rules are checked
  (reciprocal opposites, unique and present names, bounds, typed features,
  inheritance cycles), all with 0 occurrences.
- **Offline resolution only.** 446 files have references that an Eclipse
  installation or a package registry would resolve. They are reported as
  unresolved and excluded from every verdict, which makes the verdicts
  conservative for them.
- **Built-in packages** are generated from the reader's table (Ecore) or list
  classifiers by name (XMLType, XML namespace); deeper fragments would be
  reported as missing (none occurred).
- **Declared flags, not EMF's behaviour.** EMF's runtime keeps every
  multi-valued feature ordered whatever `ordered` says, and treats containment
  lists as unique. The classification follows the declaration. Judged by
  EMF's behaviour instead, the 12,963 declared Sets would behave as ordered
  sets and the 348 Bags as lists — more ordered sets, not fewer.
- **Representation is not enforcement.** "Declared-profile supported" means
  the data can be held and edited, with ordered sets as lists. It does not
  mean a ModelSync workspace keeps a model valid against its metamodel.
- **Fidelity checker**: see its limits above.
- **Instance exercise**: one small instance per class, one edit script per
  feature, a single workspace. No concurrent edits were generated: merge
  behaviour on imported metamodels — in particular two replicas inserting the
  same value into an ordered-unique feature — was not exercised here.
- **Out of profile and not executed**: EOperation behaviour, generics beyond
  erasure, feature maps, derived features, OCL and other constraints.
- **Timeouts are cooperative**; a stage that never polls the token could not
  be interrupted (none occurred). Wall-clock columns differ between runs.
- **Dataset**: the hashes are of the supplied files; the per-model source
  licences were not checked because no model content is redistributed.

## Files

| File (under `research/results/modelset-v0.9.4/`) | Content | Size |
|---|---|---:|
| `modelset-summary.json` | every number of the report, as data | 41 KB |
| `modelset-report.md` | generated report | 25 KB |
| `modelset-features.csv` | the 72 profile constructs: outcomes, occurrences, files, reason | 12 KB |
| `modelset-errors.jsonl` | 455 per-file diagnostics (stage, category, count, text) | 172 KB |
| `modelset-coverage.csv` | one row per file, failures included, with per-stage time | 2.9 MB |
| `dataset-manifest.jsonl` | one line per raw Ecore file | 3.9 MB |
| `inventory/`, `pilot/` | summary and report (and the small tables) of the two earlier runs | small |
| `modelset-feature-detail.csv` | one row per structural feature (235,733) with location and outcomes | 81 MB — **not committed**, regenerated by `--feature-detail` |

The two per-file tables (2.9 MB and 3.9 MB) are committed with this change;
they are regenerated byte-for-byte (timing columns aside) by the command
below, should the repository prefer not to carry them. The repository's
`.gitignore` ignores `results/` and result CSVs, so these files were added
explicitly.

The resume checkpoint (121 MB) and the progress log are written to
`--work-dir` (default `<output>/.work`, git-ignored) and are not committed.

To reproduce:

```bash
export MODELSYNC_MODELSET_DIR=/path/to/dir-with-both-zips      # or pass --dataset / --metadata-source
dotnet run --project src/ModelSync.Research.Cli -- coverage --output <dir> --mode inventory
dotnet run --project src/ModelSync.Research.Cli -- coverage --output <dir> --mode pilot
dotnet run --project src/ModelSync.Research.Cli -- coverage --output <dir> --mode full --feature-detail
```
