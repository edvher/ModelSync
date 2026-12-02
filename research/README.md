# research/

Material of the paper *Operation-Guided Context Selection for LLM-Assisted
Conflict Detection and Resolution in Model Versioning*.

| Path | Content |
|---|---|
| `llm-conflict-management/` | The research kit v2 as delivered: paper proposal, implementation specification, integration contract, master prompt, prompt templates, response schemas, synthetic selector fixtures and the Python reference. **Read-only.** Its schemas and prompts are embedded verbatim into `src/ModelSync.Research`. |
| `lexicon/placeholder-lexicon-v0.json` | A placeholder conflict lexicon derived from the category names in the proposal. Not the published lexicon. |
| `lexicon/category-only-lexicon-v1.json`, `lexicon/README.md` | The same six categories without examples, and the audit that explains why: five of the six placeholder descriptions contain the scenario of a benchmark family. |
| `contracts-v2/` | Prompts and schemas of the optimization study (`analysis/2`, `discovery/1`, `refinement/1`, `decision/2`). The kit's contracts are untouched. |
| `sources.lock.json` | Upstream sources and the SHA-256 of every upstream file this repository reads. `modelsync-research sources verify` recomputes the hashes from local copies; nothing in the file is taken on trust. No upstream file is stored here. |
| `original/manifest.json`, `original/conversion-report.md` | The ten published MODELS 2025 cases as the adapter sees them: file hashes, conversion status, exclusions, losses, case and oracle hashes. Hashes and findings only. Regenerate with `modelsync-research original manifest`. |
| `experiments/pilot/` | The prepared live pilot: configuration, offline plans and the commands. **Not run.** |
| `experiments/optimization-pilot.json`, `experiments/optimization-pilot/` | A small development pilot of the optimization arms: configuration read by `benchmark plan --config` / `benchmark run --config`, its offline plan, the commands. **Prepared, not run.** |
| `results/offline-mock-v1/` | Summary and manifest of the first offline run (mock provider, synthetic cases), as produced by the code of commit `f68cadf`. |
| `results/offline-mock-v2/` | The same 350 runs with the current code and the added metrics; figures identical to v1. |
| `results/original-mock-v1/`, `results/original-mock-v1-cap32k/` | The ten original cases, mock provider, at the default scoped cap and at 32,768 tokens. |
| `results/history-mock-v1/` | The three history controls, mock provider. |
| `results/modelset-v0.9.4/` | Measured Ecore applicability sweep over ModelSet v0.9.4 (profile `modelsync-ecore-structural-profile/1`, seed 42): summary, generated report, construct table, error log, per-file coverage table and manifest; `inventory/` and `pilot/` hold the two earlier runs. Regenerate with `modelsync-research coverage` and `MODELSYNC_MODELSET_DIR`. No file of the dataset is stored here. See [`docs/modelset-applicability.md`](../docs/modelset-applicability.md). |
| `results/state-space-v1/` | Verdicts of the state-space oracle on the native engine: four scenarios at their default and maximum depth, every state checked against eleven invariants. No provider involved. See [`docs/state-space-evaluation.md`](../docs/state-space-evaluation.md). |
| `results/reference-original-v1/` | `reference-original`: prompt sizes and hashes, and the published responses parsed and compared at element level. The arm itself is NOT_RUN. |
| `results/live-pilot-v1/` | **The only model results in this repository**: the owner's live pilot (7 sessions, 619 runs, 703 calls, one model, the six legacy arms), frozen as development evidence without raw calls. |
| `results/live-pilot-v1-derived/` | Offline analyses of that pilot: canonical rescoring and resolution replays under the profile treatments. No provider involved. |
| `results/optimization-v3-offline/` | Offline results of the optimization study: selection-only figures on the development, history and original cases, the stress design with five seeds, a mock run of all fifteen arms, the resolution-only study, tables and figures. No provider involved. See [`docs/optimization-v3.md`](../docs/optimization-v3.md). |

Except for `live-pilot-v1`, every result here was produced with the **mock
provider** or without any provider (the ModelSet sweep, the state-space
verdicts, the selection-only and resolution-only studies involve no model at
all). The pilot is development evidence on development cases; it is not an
evaluation.

To work with the original cases, clone the published repository somewhere
outside this one and point `MODELSYNC_ORIGINAL_CASES` at it; see
[`docs/original-cases.md`](../docs/original-cases.md). The .NET
implementation of the kit is documented in
[`docs/research-extension.md`](../docs/research-extension.md), the work of
the repository-audit phase in
[`docs/repository-delta-report.md`](../docs/repository-delta-report.md).
