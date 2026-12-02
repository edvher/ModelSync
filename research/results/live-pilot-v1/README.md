# live-pilot-v1

The exploratory live pilot run by the repository owner from the frontend's *Live runs* page and
supplied as `results.zip` on 2026-12-02. **Development evidence**, not a final evaluation: every
case is a self-authored synthetic one, one model, the placeholder lexicon, small numbers.

| Session | Cases | Arms | Repetitions | Radius | Runs | Provider calls | Code commit |
|---|---|---|---:|---:|---:|---:|---|
| `pilot-01-isolated` | six isolated families | 4 + baseline | 1 | 1 | 30 | 45 | `d8ae82bb` |
| `pilot-02-controls` | ten controls | 6 + baseline | 1 | 1 | 70 | 49 | `d8ae82bb` |
| `pilot-03-combined` | four combined | 6 + baseline | 3 | 1 | 84 | 236 | `d4a0ba92` |
| `pilot-04-history` | three history controls | 4 + baseline | 5 | 1 | 75 | 50 | `d4a0ba92` |
| `radius-00` / `-01` / `-02` | 20 hand-written | operation-guided + baseline | 3 | 0 / 1 / 2 | 120 each | 117 / 101 / 105 | `d4a0ba92` |

7 sessions, 619 runs (396 in model arms), 703 provider calls; 619 merged and converged. The model
identifier requested and returned in every session is `gpt-6-luna`. The first two sessions ran on
an earlier commit and with the default output caps (1,024); the others with 8,192 / 4,096.

`python3 -I verify_figures.py .` recomputes these figures and the per-arm numbers of the combined
session from `runs.jsonl` (exit 0).

**What is here:** per session `experiment.json` (identity), `request.json` (the settings),
`runs.jsonl`, `journal.jsonl`, `summary.json`, `manifest.json`, `metrics.csv`, `coverage.csv` —
unchanged. **What is not:** `calls.jsonl` and `recording.jsonl` (the raw requests and responses);
they stay with the owner. One call in the pilot was truncated and recovered by its retry; that
count needs `calls.jsonl` and is the owner's figure.

This is a result set: it is never rewritten. Analyses of it are in `../live-pilot-v1-derived/`.
