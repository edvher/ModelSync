# AGENTS.md

Guidance for anyone — human or coding agent — changing this repository.

## Build and test

```bash
dotnet build                 # .NET 10 SDK
dotnet test                  # 384 tests, offline, a few seconds
dotnet run --project src/ModelSync.Research.Cli -- smoke          # selector parity with the research kit
dotnet run --project src/ModelSync.Research.Cli -- benchmark run  # offline mock benchmark
dotnet run --project src/ModelSync.Server -- --seed-demo          # server + frontend on http://localhost:5000
```

Run `dotnet test` before and after every change. Do not edit an expected value
to make a test pass; find out which side is wrong.

## Architecture boundaries

| Project | May reference | Must not contain |
|---|---|---|
| `ModelSync.Core` | nothing | LLM, benchmark, HTTP or UI code |
| `ModelSync.Research` | Core | network code, a model SDK, file paths of cases in prompts |
| `ModelSync.Research.Live` | Research, the model SDK | anything the tests or the server depend on |
| `ModelSync.Research.Cli` | Research, Live | business logic (it parses arguments and prints) |
| `ModelSync.Server` | Core, Research | the live provider |
| `ModelSync.Sdk`, `ModelSync.Exploration` | Core | – |

The only component that changes a model is `ModelService`. Research code
reads snapshots and hands the service a list of resolution operations through
`ApplyMergeTransaction`.

## Native semantics you must not break

- A workspace changes only through operations; a model is the replay of its branch.
- `ModelState.Apply` is total: history never fails. Validation is for new user operations only.
- Elements are soft-deleted; a create with the same id resurrects. For list items, delete wins.
- Lists use stable item ids and anchors, never indexes across branches.
- A merged branch replays as: public history, re-executed private delta, resolution operations.
- Update re-attaches a branch; commit is fast-forward only. Do not add a second merge path.
- Do not rewrite `ConflictDetector`, `ConflictResolver`, `OperationTree`, `Update` or `Commit` to serve the research layer. Extend around them and add a characterization test first.

See `docs/core-semantics.md`, `docs/list-synchronization.md`, `docs/conflict-catalog.md`.

## Research rules

- **No oracle leakage.** `CaseOracle` is read only in `BenchmarkRunner` scoring and in tests. Nothing derived from it, and no case id, family, title or file path, may reach selection, context building, a prompt or a provider. `OracleAndCaseLabels_NeverAppearInAnyPrompt` guards this; extend it when you add a prompt field.
- **The analyst never supplies operations.** Its influence is a plan id or a valid abstention. Resolution operations come from `TransactionComposer` only.
- **Mandatory groups cannot abstain.** Group kind is assigned by the host from native conflicts.
- **A failure is not an answer.** Malformed output, timeout, refusal, stale heads, budget exhaustion and context limit are distinct statuses; none of them is "no conflict" or "abstain".
- **Nothing is dropped silently.** Over-budget context is `CONTEXT_LIMIT`; unsupported compensation is `UNSUPPORTED`; excluded hubs are logged.
- **Denominators are complete.** Failed and blocked runs stay in the records; undefined ratios are `null`, unknown usage is `null`.
- **Mock, recorded and live results are never mixed**, and synthetic cases are never called reproductions.
- **Do not invent results.** Numbers in docs must come from a command you ran; say which.

## Fixtures and sources

- `research/llm-conflict-management/` is the research kit as delivered. Its schemas and prompts are embedded verbatim into `ModelSync.Research`; treat the directory as read-only. If a contract must change, version it rather than editing in place.
- Built-in cases live in `SyntheticCaseLibrary` with deterministic operation ids. Changing a case changes its hash; that is intended and visible in manifests.
- `research/sources.lock.json` lists upstream sources. None is pinned. Do not mark a source as verified without a revision, a hash and a licence check.

## Secrets and live calls

- No API key in code, config, tests, logs or result files. The live provider reads credentials from the environment.
- No live call in tests, in CI or in the server. A live run needs `--provider live --live` and an explicit `--max-calls` / `--max-tokens`, and the repository owner's approval of the budget.

## Conventions

- C#, nullable enabled, file-scoped namespaces. Public types and non-obvious algorithms carry XML documentation that explains *why*.
- Deterministic output: sort before serializing; ids are hashes of content, not random.
- Keep `docs/implementation-status.md` and `docs/decisions.md` current when you change behaviour or scope.
