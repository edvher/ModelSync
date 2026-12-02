# Optimization pilot — prepared, not run

**No live call has been made.** `../optimization-pilot.json` is the
configuration, `plan.json` its offline plan. Running it costs money and needs
the repository owner's approval of provider, model, effort and budget
(`AGENTS.md`, "Secrets and live calls").

What it is for: a first look at how a model behaves with the compact
representation and the hybrid selector, next to the V1 selector and
`changed-only`, on nine *development* cases with one repetition. It is
development evidence. It is not an evaluation, uses no held-out case and
supports no claim about detection or decision quality.

| | |
|---|---|
| Cases | `ov1`, `ov3`, `ov4`, `v1`, `combined-2c-2n`, `combined-4c-4n`, `neg-benign-shared-owner`, `hist2-policy-violation`, `hist2-policy-clean` |
| Arms | `operation-guided`, `changed-only`, `operation-guided-compact`, `operation-guided-typed`, `operation-guided-hybrid` (+ the native baseline) |
| Held equal | first-study decision contract, report-only profile without repair, placeholder lexicon, output caps 8,192 / 4,096, one retry |
| Planned runs | 54 (45 with model calls) |
| Calls | at least 62, at most 257 |
| Tokens | 146,444 estimated detection input; upper bound 3,153,472 |
| Budget in the file | 24 calls / 400,000 tokens per run; 330 calls / 4,500,000 tokens for the experiment (hard limits) |

The upper bound assumes one semantic group per ready task, full use of retries
and the full output cap on every call; estimates are characters / 4, not
provider counts.

```bash
# the plan (calls nothing)
dotnet run --project src/ModelSync.Research.Cli -- benchmark plan --config research/experiments/optimization-pilot.json

# a free rehearsal with the mock provider
dotnet run --project src/ModelSync.Research.Cli -- benchmark run --config research/experiments/optimization-pilot.json --provider mock --out <new directory>

# after approval only
dotnet run --project src/ModelSync.Research.Cli -- benchmark run --config research/experiments/optimization-pilot.json \
    --provider live --live --model <approved model> --out <new directory>
```

On the Live runs page the same cases are the selection "nine development cases
of the optimization pilot"; tick the five arms, set the caps and budgets above,
plan, and start.
