# Contracts, version 2

Prompts and response schemas of the optimization study (`docs/optimization-v3.md`). They are
embedded into `ModelSync.Research` under the logical names `v2/prompts/…` and `v2/schemas/…`
and hashed into every run manifest.

The first-study contracts in `research/llm-conflict-management/` are the kit as delivered and
are not edited; the six legacy arms keep using them unchanged. A contract in this directory is
changed only by adding a new file with a new version in its name.

| File | Used by | Protocol |
|---|---|---|
| `prompts/semantic-analysis-v2.md`, `schemas/analysis-v2.schema.json` | every optimization arm, stage 1 | `analysis/2` |
| `prompts/global-discovery-v1.md`, `schemas/discovery-v1.schema.json` | `operation-guided-global` (and `-adaptive` with discovery on) | `discovery/1` |
| `prompts/evidence-refinement-v1.md`, `schemas/refinement-v1.schema.json` | optional second pass (`--refine-evidence`) | `refinement/1` |
| `prompts/mandatory-resolution-v2.md`, `prompts/semantic-resolution-v2.md`, `schemas/mandatory-decision-v2.schema.json`, `schemas/semantic-decision-v2.schema.json` | stage 2 with `--decision-protocol v2` | `decision/2` |

None of them contains a case id, a family name, an example taken from a benchmark case, an
expected answer or a preferred side.
