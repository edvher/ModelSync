# Optimization study — offline results (v3)

Everything here was produced without a provider: no model call, no cost.
Design and reading of the numbers: `docs/optimization-v3.md`; what was run and
what was not: `docs/optimization-acceptance.md`.

| Directory | Produced by | Contents |
|---|---|---|
| `selection-all/`, `selection-history/`, `selection-history-v2/` | `benchmark select --cases <set> --methods <fifteen arms> --out …` | `selection.jsonl` (one record per case and arm, with the ranking and pruning trace of the hybrid selector) and `selection.csv` |
| `selection-original/` | the same with `--cases original --scoped-token-cap 200000 --summary-only` and a hash-verified local checkout | `selection.csv` only: case ids and counts, no content of the source |
| `selection-stress/` | `run_stress.sh` | `design.txt` (the predeclared points and the rejected combinations), `selection.csv`, `failures.csv`, `environment.txt` |
| `mock-all/` | `benchmark run --cases all --methods <fifteen arms> --experiment optimization-v3-mock` | a complete session; `runs.jsonl` and `calls.jsonl` are gzip-compressed (decompress before `benchmark report`) |
| `resolution/` | `benchmark resolve --cases <set> [--profile-gate strict --repair dependency-aware]` | `resolution.jsonl` per case set and treatment |
| `tables/`, `figures/` | `python3 -I make_tables.py` | the tables and two figures, rebuilt from the files above |

Rules for reading it:

- **Selection-only** figures are token estimates (characters / 4) and candidate
  coverage. Coverage is not detection.
- **Mock** figures exercise the pipeline. The mock analyst flags every task it is
  shown; its findings and false positives say nothing about a model.
- The **resolution** study decides oracle-derived groups; nothing in it counts as
  detected and none of it is an end-to-end result.
- A row in `failures.csv` is a result. The five rows are the V1 selector running
  out of memory (4 GB heap) at 10,000 elements and 1,000 changes per branch, on
  every seed.
- The generated stress cases are synthetic. Every case is reproducible from its
  line in `design.txt`:
  `benchmark select --cases stress --stress "<line>" --direct --methods <arms>`.

This set is not overwritten. A rerun under changed rules goes to a new
directory (`…-v4`).
