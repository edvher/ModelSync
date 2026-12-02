# Resolution-only study — decision strategies without a model

Every strategy decides the same groups and the same host-enumerated plans. The groups are **oracle-derived** — they are not detections, and nothing here is an end-to-end result. *Fallback* counts decisions taken by a fixed policy (for the requirement-aware rule: the documented tie-break), *req. held* the executable requirements that hold on the published model.

### Cases with executable requirements (7) — report-only, no repair

| Strategy | Cases | Published | Converged | Decided / expected | Side allowed | Abstained | Mandatory abstentions | Fallback | Req. held | Introduced violations | Preservation |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `always-left` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 6 / 8 | 0 | 2 / 2 |
| `always-right` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 5 / 8 | 0 | 2 / 2 |
| `random-feasible` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 5 / 8 | 0 | 2 / 2 |
| `requirement-aware` | 7 | 7 | 7 | 6 / 6 | 6 | 0 | 0 | 3 | 7 / 8 | 0 | 2 / 2 |

### Cases with executable requirements (7) — strict gate, dependency-aware repair

| Strategy | Cases | Published | Converged | Decided / expected | Side allowed | Abstained | Mandatory abstentions | Fallback | Req. held | Introduced violations | Preservation |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `always-left` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 6 / 8 | 0 | 2 / 2 |
| `always-right` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 5 / 8 | 0 | 2 / 2 |
| `random-feasible` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 5 / 8 | 0 | 2 / 2 |
| `requirement-aware` | 7 | 7 | 7 | 6 / 6 | 6 | 0 | 0 | 3 | 7 / 8 | 0 | 2 / 2 |

### The same cases with the branches exchanged — report-only, no repair

| Strategy | Cases | Published | Converged | Decided / expected | Side allowed | Abstained | Mandatory abstentions | Fallback | Req. held | Introduced violations | Preservation |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `always-left` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 5 / 8 | 0 | 2 / 2 |
| `always-right` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 6 / 8 | 0 | 2 / 2 |
| `random-feasible` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 6 / 8 | 0 | 2 / 2 |
| `requirement-aware` | 7 | 7 | 7 | 6 / 6 | 6 | 0 | 0 | 3 | 7 / 8 | 0 | 2 / 2 |

### The same cases with the branches exchanged — strict gate, dependency-aware repair

| Strategy | Cases | Published | Converged | Decided / expected | Side allowed | Abstained | Mandatory abstentions | Fallback | Req. held | Introduced violations | Preservation |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `always-left` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 5 / 8 | 0 | 2 / 2 |
| `always-right` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 6 / 8 | 0 | 2 / 2 |
| `random-feasible` | 7 | 7 | 7 | 6 / 6 | 5 | 0 | 0 | 6 | 6 / 8 | 0 | 2 / 2 |
| `requirement-aware` | 7 | 7 | 7 | 6 / 6 | 6 | 0 | 0 | 3 | 7 / 8 | 0 | 2 / 2 |

### Hand-written development cases (20; no executable requirements) — report-only, no repair

| Strategy | Cases | Published | Converged | Decided / expected | Side allowed | Abstained | Mandatory abstentions | Fallback | Req. held | Introduced violations | Preservation |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `always-left` | 20 | 20 | 20 | 23 / 23 | 23 | 0 | 0 | 23 | 0 / 0 | 13 | 15 / 15 |
| `always-right` | 20 | 20 | 20 | 23 / 23 | 23 | 0 | 0 | 23 | 0 / 0 | 13 | 15 / 15 |
| `random-feasible` | 20 | 20 | 20 | 23 / 23 | 23 | 0 | 0 | 23 | 0 / 0 | 15 | 15 / 15 |
| `requirement-aware` | 20 | 20 | 20 | 8 / 23 | 8 | 15 | 0 | 3 | 0 / 0 | 0 | 15 / 15 |

### Hand-written development cases (20; no executable requirements) — strict gate, dependency-aware repair

| Strategy | Cases | Published | Converged | Decided / expected | Side allowed | Abstained | Mandatory abstentions | Fallback | Req. held | Introduced violations | Preservation |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `always-left` | 20 | 20 | 20 | 23 / 23 | 23 | 0 | 0 | 23 | 0 / 0 | 0 | 15 / 15 |
| `always-right` | 20 | 20 | 20 | 23 / 23 | 23 | 0 | 0 | 23 | 0 / 0 | 0 | 15 / 15 |
| `random-feasible` | 20 | 20 | 20 | 23 / 23 | 23 | 0 | 0 | 23 | 0 / 0 | 0 | 15 / 15 |
| `requirement-aware` | 20 | 20 | 20 | 8 / 23 | 8 | 15 | 0 | 8 | 0 / 0 | 0 | 15 / 15 |
