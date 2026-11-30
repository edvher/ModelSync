# Live pilot — prepared, not run

**No live call has been made.** This directory holds the configuration and
the offline plans of a small pilot. Running it costs money and needs the
repository owner's approval of the model and the budget (`AGENTS.md`,
"Secrets and live calls").

What the pilot is for: to see whether the provider accepts the response
schemas as they are, whether findings cite the evidence they were given, and
what real token usage looks like — on the six isolated original cases and on
the ten synthetic controls (negatives, locality limits, native acceptance
cases). It is not an evaluation; with one repetition and sixteen cases it
supports no claim about detection or decision quality.

## What it would send

From the offline plans (`*/plan.json`, produced by `benchmark plan`; no
provider was called to compute them):

| Experiment | Cases | Runs (with calls) | Calls min – max | Detection input (estimate) | Experiment budget (hard limit) |
|---|---|---|---|---|---|
| `pilot-original-isolated` | 6 original, isolated | 42 (36) | 46 – 160 | 219,559 tokens | 160 calls / 1,000,000 tokens |
| `pilot-synthetic-controls` | 10 synthetic controls | 70 (60) | 49 – 172 | 116,004 tokens | 172 calls / 600,000 tokens |
| **Ceiling** | | | **≤ 332 calls** | | **≤ 1,600,000 tokens** |

"Min" is one detection call per ready task plus one decision per mandatory
group; "max" adds a decision for every task and a retry for every call.
Token figures are character-based estimates, not provider counts. The
budgets are enforced at run time, per run (12 calls / 200,000 tokens) and for
each experiment as a whole; a call a budget refuses is recorded and never
sent, and a run that would start after the experiment budget is spent is
recorded as `NOT_RUN_BUDGET`.

## Commands (after approval)

```bash
# 0. Preconditions
export MODELSYNC_ORIGINAL_CASES=/path/to/llm-model-conflict-analysis
dotnet run --project src/ModelSync.Research.Cli -- sources verify          # must report HASH_VERIFIED for eisenberg2025
export ANTHROPIC_API_KEY=...                                               # environment only

# 1. Re-check the plan against the code that will run
dotnet run --project src/ModelSync.Research.Cli -- benchmark plan --cases original-isolated \
    --experiment pilot-original-isolated --scoped-token-cap 32768 \
    --max-calls 12 --max-tokens 200000 --experiment-max-calls 160 --experiment-max-tokens 1000000

# 2. Original isolated cases
dotnet run --project src/ModelSync.Research.Cli -- benchmark run --cases original-isolated \
    --experiment pilot-original-isolated --scoped-token-cap 32768 \
    --provider live --live --model <OWNER-CONFIRMED-MODEL-ID> --effort medium \
    --max-calls 12 --max-tokens 200000 --experiment-max-calls 160 --experiment-max-tokens 1000000 \
    --record research/results/pilot-original-isolated/recording.jsonl \
    --out research/results/pilot-original-isolated

# 3. Synthetic controls
dotnet run --project src/ModelSync.Research.Cli -- benchmark run --cases controls \
    --experiment pilot-synthetic-controls \
    --provider live --live --model <OWNER-CONFIRMED-MODEL-ID> --effort medium \
    --max-calls 12 --max-tokens 200000 --experiment-max-calls 172 --experiment-max-tokens 600000 \
    --record research/results/pilot-synthetic-controls/recording.jsonl \
    --out research/results/pilot-synthetic-controls
```

An interrupted session is continued with the same command plus `--resume`;
calls and tokens already used count towards the experiment budget.

## What to look at afterwards

1. `manifest.json`: `executionCounts` (every planned run must be there),
   returned model identifiers, contract hashes.
2. `calls.jsonl`: invalid responses, refusals, retries, provider-reported
   input and output tokens against the estimates.
3. `runs.jsonl` / `metrics.csv`: findings that cite evidence they were not
   given (`InvalidEvidence`), exact-evidence matches, localization.
4. Only then freeze the analysis plan for a study (`docs/evaluation-protocol.md`).

## What the pilot does not include

- `reference-original` (the published method's prompt). Running it sends the
  published instructions and lexicon, read from the local checkout, to a
  provider — a separate owner decision, and on any model other than the
  published snapshot a reproduction of input and protocol only.
- The published lexicon in the controlled arms. They use the placeholder.
- Repetitions, the combined original cases, the generated variants.
