# Live runs from the frontend

The page *Live runs* (`#/live`, under *Research*) does from the browser what
`modelsync-research benchmark plan` and `benchmark run --provider live --live`
do on the command line: set the connection, plan, start with a budget, follow
the run, and open, repeat or resume its session.

```bash
dotnet run --project src/ModelSync.Server                      # http://localhost:5000  →  Live runs
MODELSYNC_ORIGINAL_CASES=/path/to/checkout dotnet run --project src/ModelSync.Server   # also offers the original cases
```

![The live-run page after a rehearsal with the mock provider](figures/live-runs.png)

**No live call has been made from this repository's development.** The page
was built and tested with the mock provider only, and the OpenAI provider
against a stub transport (what it sends, how it reads an answer); the
connection test and a live start have never been executed against a real
service. The first live run is the first test of
whether the provider accepts the response schemas unchanged.

## The four steps

**1 · Connection.** The service — **Anthropic (Claude)**, **OpenAI (GPT)** or
**Azure OpenAI** — then API key, model identifier, effort, timeout and,
optionally, another endpoint. *Save* sends them to the server; *Forget key*
removes the key. *Test connection* sends one minimal request (a few tokens,
billed) and shows which model answered.

- Per service:

  | Service | Key | Model field | Endpoint field |
  |---|---|---|---|
  | Anthropic | from console.anthropic.com; or `ANTHROPIC_API_KEY` | a Claude model identifier | empty |
  | OpenAI | an **API** key from platform.openai.com with API billing — a ChatGPT subscription alone does not include API usage; or `OPENAI_API_KEY` | e.g. `gpt-4o` | empty |
  | Azure OpenAI | the key of the Azure resource; or `AZURE_OPENAI_API_KEY` | the **deployment name** | the resource, `https://<name>.openai.azure.com` (required), plus the API version |

  A key belongs to one service: switching the service drops the entered key
  and the model, so a key is never sent to another provider. For OpenAI the
  reasoning effort can be *none* — models without reasoning reject the
  parameter.
- The key is kept in the server process's memory only. It is not written to a
  file, a log or a result, no answer of the server contains it, the browser
  does not store it, and it is gone when the server stops. A key in the
  server's environment (the variable named above) is used when none is entered.
- Error texts of the provider are passed through a filter that removes the
  key before they are shown or recorded.

**2 · Experiment.** The CLI's options as a form: name (the session
directory), cases, arms, repetitions, radius, seed, the per-run budget, the
experiment budget, the scoped context cap, and whether natively mergeable
edits pass when analysis fails. The form — no secret in it — is remembered in
the browser.

- *Model calls*: the output cap of a detection call (analysis) and of a
  decision call (resolution), and the number of retries. Empty means the
  library's defaults (1,024 / 1,024 / 1). A reasoning model spends the output
  cap on its reasoning as well, so a cap that is too low ends a call as
  `TRUNCATED`; raise it (the page offers 8,192 / 4,096). The caps are part of
  the experiment's identity and raise the plan's token upper bound. The CLI
  has the same settings: `--analysis-max-output-tokens`,
  `--resolution-max-output-tokens`, `--max-retries`.
- *Plan* computes what the experiment would send at most: runs, minimum and
  maximum calls, the token upper bound, per arm. It calls nothing. Without an
  experiment budget the plan's upper bound is filled in; lower it to spend
  less.
- *Start* is available only after a plan for exactly the current form, and
  for a live run only after ticking a confirmation that names the model and
  the ceiling.
- *Rehearsal (mock, free)* runs the same flow with the mock provider: the
  same session files, the same progress view, no model and no cost.

**3 · Run.** Progress of the running experiment: runs done, calls and tokens
against the experiment budget, failed calls, and every finished run with its
status. *Cancel* stops it: the run in flight is recorded as interrupted and
everything recorded is kept.

**4 · Sessions.** Every run is a session directory, the same as the CLI
writes: append-only `runs.jsonl`, `calls.jsonl`, `journal.jsonl`, the session
identity, `summary.json`, `metrics.csv`, `coverage.csv`, `manifest.json` —
plus `request.json` (the form) and, for a live run, `recording.jsonl` (the
responses, for an offline replay with `--provider recorded`).

- *Open* shows the per-arm summary and the runs.
- *Run again* loads the session's settings into the form under a new name.
- *Resume* continues an incomplete session with the settings it was started
  with. Recorded runs are not repeated; calls and tokens already used count
  towards its experiment budget; it asks for confirmation again.

Sessions are written to `results/live/` under the directory the server was
started in (`results/` is ignored by git), or to `MODELSYNC_LIVE_RESULTS`.
`benchmark report` and `benchmark table` read these directories.

## Budget control

| Limit | Effect |
|---|---|
| calls / tokens per run | a call that would exceed it is not sent; the run ends as budget-exhausted |
| calls / tokens for the whole experiment | checked before every call, across arms, repetitions and resumes; runs it no longer allows are recorded as `NOT_RUN_BUDGET` and stay in the results |
| plan | the upper bound before anything is sent; the page says whether it fits the experiment budget |
| cancel | stops after the call in flight |

Both budgets are required here (the CLI requires the per-run budget only).
Token figures in the plan are estimates (characters / 4); the progress view
shows what the provider reports.

## What protects the key and the budget

- The endpoints under `/api/live/` answer only requests from the machine the
  server runs on, and refuse a request another web site sent. The server has
  no login; open the page through `localhost`.
- A live run needs a key, both budgets and the confirmation with every start
  and every resume.
- One experiment runs at a time.
- A session is never overwritten; mock and live never share one.

## What it does not do

- It does not store the key between server restarts, and offers no place to
  save one in a file.
- No cost in money: only calls and tokens are counted.
- No concurrency: runs are sequential, as in the CLI.
- `recorded` replay and the `reference-original` arm stay on the command line.
  The CLI's own `--provider live` still means Anthropic; OpenAI is offered on
  this page only.
- For OpenAI the kit's schemas are sent as a non-strict `json_schema` response
  format (they are not written for the API's strict subset); the host
  validates every answer against the schema, as for every provider.
- The controlled arms still use the placeholder lexicon (see
  [evaluation-protocol.md](evaluation-protocol.md)); a live run from this page
  measures them as they are.
- A run does not survive a server restart; it is recorded as interrupted and
  can be resumed.

## Optimization arms and settings

![The experiment card with the optimization arms](figures/live-runs-optimization.png)

The experiment card has a second, unticked row of **optimization arms** and two
blocks of settings. Left at their defaults they change nothing: a run is then
exactly the first study's, with the same identity.

| Setting | Values | Meaning |
|---|---|---|
| Profile gate | `report-only` · `strict` | `strict` publishes nothing whose merge introduces a violation of the declared structural profile. The run is then `PROFILE_REJECTED` — a verdict about the profile, shown apart from a failed mandatory choice. |
| Repair | `none` · `dependency-aware` | Appends the native operations a decision makes necessary (an attribute created under a class that was deleted, …). |
| Decision protocol | `v1` · `v2` | `v2` gives the decider an effect summary per plan and asks for a reason code. |
| Lexicon | `placeholder` · `category-only` | The lexicon without examples (`research/lexicon/README.md`). |
| Packing, tasks per request | `first-fit-decreasing` · `none` | Several tasks in one request for the arms that use the hybrid selector; each task is validated on its own. |
| Retrieval rounds, turns, cumulative input | numbers | Bounds of the context loop of `operation-guided-adaptive`. |
| Discovery in the adaptive arm, refine broad evidence | switches | Optional extra stages; each is calls against the budget. |

The card shows the versions and hashes a run is identified by (bundle rules,
analysis protocol, selector policy, profile, prompt and schema). A plan covers
the new stages: packs, the retry of single tasks, retrieval turns, discovery and
refinement calls. An opened session lists calls and estimated input **per phase**
for every arm — DISCOVERY and RETRIEVAL appear only where an arm has that stage.

"Nine development cases of the optimization pilot" in the case list is the case
set of `research/experiments/optimization-pilot.json`.

## API

| Request | Does |
|---|---|
| `GET` / `PUT /api/live/connection`, `DELETE /api/live/connection/key` | settings; the key is write-only |
| `POST /api/live/connection/test` `{ "confirm": true }` | one minimal billed request |
| `POST /api/live/plan` | the offline plan |
| `POST /api/live/runs` `{ …, "confirm": true }` | starts a session (202) |
| `GET /api/live/runs/current`, `POST /api/live/runs/current/cancel` | progress, cancel |
| `GET /api/live/sessions`, `GET /api/live/sessions/{name}` | stored sessions |
| `POST /api/live/sessions/{name}/resume` `{ "confirm": true }` | continues one |
