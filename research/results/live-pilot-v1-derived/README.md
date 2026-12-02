# live-pilot-v1-derived

Offline analyses of `../live-pilot-v1/`. Nothing here called a model; the pilot's records were
only read. `CLI` = `dotnet run --project src/ModelSync.Research.Cli --`, run from the repository
root; both commands exited with 0.

## canonical-rescore/

```bash
CLI benchmark rescore research/results/live-pilot-v1/*/ --out <dir>
```

Adds the canonical view (rules `canonical-findings/1`: each conflict once, whoever reported it) to
all 619 runs. Every run could be rescored: the cases and oracles are the ones the runs were made
on (hashes match). Per session: `canonical.csv` (one row per run, raw next to canonical),
`summary-rescored.json`, `rescore.json`.

Combined session, raw → canonical false positives of native + model findings:
`operations-full` 12 → 0, `changed-only` 12 → 0, `operation-guided` 12 → 0, `static-only` 12 → 0,
`state-full` 17 → 6, `state-scoped` 20 → 9. True positives and false negatives are unchanged in
every arm: the difference is exactly the native conflicts the model reported a second time.

## resolution-replay/

```bash
CLI benchmark replay-resolution research/results/live-pilot-v1/*/ --profile-gate <g> --repair <r> --out <dir>
```

Recomposes the stored findings and the stored side choices of the 396 model-arm runs under four
profile treatments (the 223 baseline runs are the native update and have no plans to recompose).
Detection is unchanged by construction.

| Gate | Repair | Published | Runs with introduced violations | Repairs | Refused by the gate | Blocked | Preservation checks held |
|---|---|---:|---:|---:|---:|---:|---|
| report-only | none | 396 | 90 | 0 | 0 | 0 | 409 / 409 |
| report-only | dependency-aware | 396 | 13 | 77 | 0 | 0 | 409 / 409 |
| strict | dependency-aware | 383 | 0 | 77 | 13 | 0 | 409 / 409 |
| strict | none | 306 | 0 | 0 | 21 | 69 | 233 / 233 |

The first row reproduces the stored runs (90 of the pilot's 158 runs with introduced violations
are in model arms; the other 68 are the native baseline). The 77 repairs are 69 × deleting the
attribute stranded under a deleted class and 8 × returning a moved operation to its base owner.
The 13 that remain are one attribute with two owners where the semantic group abstained; the
strict gate refuses those instead of publishing them. All published runs converged.

`replay.json` per treatment holds these counts; `strict-dependency-aware/replay.jsonl` one line
per run with the repair steps.
