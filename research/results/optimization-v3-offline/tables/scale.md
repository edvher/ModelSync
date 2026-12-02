# Scale and stress — selection-only, offline

Generated cases (`StressGenerator`), one factor at a time around the centre point
(class domain, 1,000 elements, 10 changes per branch, 1 planted conflict, 4 features per node, 20 %
distractors next to the conflict), five seeds per point, plus a small interaction grid. Every point and
selector family ran in a process of its own under a heap limit and a time limit
(`run_stress.sh`; cpus=4 · MemTotal:       16473200 kB · heap_limit=0x100000000 · timeout_s=180 · seeds=5 · max_elements=10000 · dotnet=10.0.115). No provider was called.

A process that ran out of memory is a result and is shown as such. It was not retried with a larger limit.
`operation-guided`, `state-scoped` and their compact variants share the V1 selector and fail together.

Rejected as infeasible (kept in `design.txt` with the reason): 5 —
8 conflicts need 8 relation chains; 100 elements give 3.

### Coverage: expected conflicts with all evidence in one task within budget

Sum over the five seeds. "over budget" counts tasks whose context did not fit and was not sent (CONTEXT_LIMIT). Coverage is not detection.

| Design point (5 seeds) | `changed-only` | `operation-guided` | `changed-compact` | `operation-guided-compact` | `operation-guided-typed` | `operation-guided-hybrid` | `state-scoped` | `state-scoped-v2` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 el. · 10 ch. · 1 confl. | 5/5 | 0/5 (5 over budget) | 5/5 | 5/5 | 5/5 | 5/5 | 0/5 (5 over budget) | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 10,000 el. · 10 ch. · 1 confl. | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 10,000 el. · 100 ch. · 1 confl. | 5/5 | 0/5 (5 over budget) | 5/5 | 0/5 (5 over budget) | 5/5 | 5/5 | 0/5 (5 over budget) | 5/5 |
| 10,000 el. · 1,000 ch. · 1 confl. | 0/5 (5 over budget) | **OUT_OF_MEMORY** ×5 | 0/5 (5 over budget) | **OUT_OF_MEMORY** ×5 | 5/5 | 5/5 | **OUT_OF_MEMORY** ×5 | 0/5 (1990 over budget) |
| 1,000 el. · 20 ch. · 0 confl. | 0/0 | 0/0 | 0/0 | 0/0 | 0/0 | 0/0 | 0/0 | 0/0 |
| 1,000 el. · 20 ch. · 1 confl. | 5/5 | 1/5 (4 over budget) | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 1,000 el. · 20 ch. · 2 confl. | 10/10 | 10/10 | 10/10 | 10/10 | 10/10 | 10/10 | 10/10 | 10/10 |
| 1,000 el. · 20 ch. · 4 confl. | 20/20 | 18/20 (1 over budget) | 20/20 | 20/20 | 20/20 | 20/20 | 20/20 | 20/20 |
| 1,000 el. · 20 ch. · 8 confl. | 40/40 | 38/40 (1 over budget) | 40/40 | 40/40 | 40/40 | 40/40 | 40/40 | 40/40 |
| 1,000 el. · 10 ch. · 1 confl. · distance 1 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. · distance 2 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. · distance 3 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. · shared types | 5/5 | 2/5 (3 over budget) | 5/5 | 5/5 | 5/5 | 5/5 | 2/5 (3 over budget) | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. · 16 features/node | 5/5 | 0/5 (14 over budget) | 5/5 | 5/5 | 5/5 | 5/5 | 0/5 (14 over budget) | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. · 80% distractors | 5/5 | 0/5 (5 over budget) | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. · no lexical ambiguity | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. · history ×4 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. · component | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 1,000 el. · 10 ch. · 1 confl. · component, distance 1 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 | 5/5 |
| 100 el. · 100 ch. · 1 confl. | 5/5 | 0/5 (5 over budget) | 5/5 | 0/5 (5 over budget) | 5/5 | 5/5 | 0/5 (5 over budget) | 5/5 |
| 10,000 el. · 100 ch. · 8 confl. | 40/40 | 40/40 | 40/40 | 40/40 | 40/40 | 40/40 | 40/40 | 40/40 |

### Estimated payload tokens per case (mean of five seeds)

Only tasks within budget are counted — a low figure next to "over budget" above means the arm could not send its tasks, not that it was cheap.

| Design point (5 seeds) | `changed-only` | `operation-guided` | `changed-compact` | `operation-guided-compact` | `operation-guided-typed` | `operation-guided-hybrid` | `state-scoped` | `state-scoped-v2` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 el. · 10 ch. · 1 confl. | 4,954 | 0 | 2,836 | 4,641 | 3,705 | 3,823 | 0 | 6,596 |
| 1,000 el. · 10 ch. · 1 confl. | 6,889 | 14,220 | 3,426 | 7,252 | 1,778 | 1,781 | 13,886 | 2,634 |
| 10,000 el. · 10 ch. · 1 confl. | 7,841 | 5,395 | 3,564 | 2,838 | 1,113 | 1,260 | 5,132 | 1,224 |
| 10,000 el. · 100 ch. · 1 confl. | 65,743 | 118,400 | 32,387 | 60,294 | 44,724 | 52,481 | 117,580 | 46,171 |
| 10,000 el. · 1,000 ch. · 1 confl. | 0 | **OUT_OF_MEMORY** ×5 | 0 | **OUT_OF_MEMORY** ×5 | 923,725 | 1,082,883 | **OUT_OF_MEMORY** ×5 | 933,291 |
| 1,000 el. · 20 ch. · 0 confl. | 12,691 | 37,730 | 6,548 | 19,354 | 5,198 | 6,485 | 37,362 | 11,195 |
| 1,000 el. · 20 ch. · 1 confl. | 12,486 | 29,173 | 6,573 | 17,734 | 6,141 | 7,102 | 33,562 | 8,816 |
| 1,000 el. · 20 ch. · 2 confl. | 12,411 | 34,558 | 6,563 | 17,841 | 4,966 | 8,221 | 33,777 | 8,857 |
| 1,000 el. · 20 ch. · 4 confl. | 12,649 | 34,265 | 6,708 | 18,353 | 5,245 | 10,406 | 34,862 | 10,107 |
| 1,000 el. · 20 ch. · 8 confl. | 12,851 | 33,618 | 6,862 | 18,100 | 6,106 | 16,306 | 34,318 | 11,481 |
| 1,000 el. · 10 ch. · 1 confl. · distance 1 | 6,909 | 15,144 | 3,428 | 7,739 | 2,057 | 2,060 | 14,959 | 3,145 |
| 1,000 el. · 10 ch. · 1 confl. · distance 2 | 6,881 | 15,144 | 3,430 | 7,739 | 2,058 | 2,062 | 14,959 | 3,146 |
| 1,000 el. · 10 ch. · 1 confl. · distance 3 | 6,881 | 15,144 | 3,430 | 7,739 | 2,215 | 2,224 | 14,959 | 3,321 |
| 1,000 el. · 10 ch. · 1 confl. · shared types | 6,922 | 10,402 | 3,436 | 7,937 | 1,782 | 2,188 | 10,236 | 2,643 |
| 1,000 el. · 10 ch. · 1 confl. · 16 features/node | 7,826 | 0 | 2,975 | 12,945 | 3,174 | 3,128 | 0 | 5,268 |
| 1,000 el. · 10 ch. · 1 confl. · 80% distractors | 5,322 | 719 | 3,002 | 4,088 | 5,382 | 5,546 | 6,529 | 2,654 |
| 1,000 el. · 10 ch. · 1 confl. · no lexical ambiguity | 6,883 | 14,214 | 3,420 | 7,246 | 1,772 | 1,789 | 13,880 | 2,628 |
| 1,000 el. · 10 ch. · 1 confl. · history ×4 | 8,295 | 15,051 | 4,073 | 7,634 | 2,043 | 2,556 | 13,886 | 2,634 |
| 1,000 el. · 10 ch. · 1 confl. · component | 6,911 | 14,252 | 3,441 | 7,294 | 1,697 | 1,700 | 13,918 | 2,609 |
| 1,000 el. · 10 ch. · 1 confl. · component, distance 1 | 6,948 | 15,221 | 3,458 | 7,822 | 1,993 | 1,996 | 15,035 | 3,143 |
| 100 el. · 100 ch. · 1 confl. | 36,142 | 0 | 22,596 | 0 | 77,588 | 79,015 | 0 | 52,602 |
| 10,000 el. · 100 ch. · 8 confl. | 66,543 | 138,627 | 32,898 | 71,732 | 24,408 | 60,753 | 135,460 | 31,912 |

### Analysis requests per case (mean)

Packs for the hybrid arms, one request per task otherwise.

| Design point (5 seeds) | `changed-only` | `operation-guided` | `changed-compact` | `operation-guided-compact` | `operation-guided-typed` | `operation-guided-hybrid` | `state-scoped` | `state-scoped-v2` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 el. · 10 ch. · 1 confl. | 1.0 | 0.0 | 1.0 | 1.0 | 1.8 | 2.0 | 0.0 | 2.8 |
| 1,000 el. · 10 ch. · 1 confl. | 1.0 | 3.4 | 1.0 | 3.4 | 1.0 | 1.0 | 3.4 | 1.0 |
| 10,000 el. · 10 ch. · 1 confl. | 1.0 | 1.2 | 1.0 | 1.2 | 1.0 | 1.0 | 1.2 | 1.0 |
| 10,000 el. · 100 ch. · 1 confl. | 1.0 | 30.6 | 1.0 | 30.6 | 14.4 | 16.8 | 30.6 | 15.0 |
| 10,000 el. · 1,000 ch. · 1 confl. | 0.0 | **OUT_OF_MEMORY** ×5 | 0.0 | **OUT_OF_MEMORY** ×5 | 223.8 | 272.4 | **OUT_OF_MEMORY** ×5 | 174.8 |
| 1,000 el. · 20 ch. · 0 confl. | 1.0 | 8.4 | 1.0 | 8.4 | 2.2 | 3.0 | 8.4 | 4.0 |
| 1,000 el. · 20 ch. · 1 confl. | 1.0 | 7.0 | 1.0 | 7.8 | 2.8 | 3.2 | 7.8 | 3.0 |
| 1,000 el. · 20 ch. · 2 confl. | 1.0 | 7.8 | 1.0 | 7.8 | 1.8 | 3.8 | 7.8 | 2.8 |
| 1,000 el. · 20 ch. · 4 confl. | 1.0 | 7.8 | 1.0 | 8.0 | 2.0 | 4.6 | 8.0 | 3.4 |
| 1,000 el. · 20 ch. · 8 confl. | 1.0 | 7.4 | 1.0 | 7.6 | 2.0 | 6.6 | 7.6 | 3.2 |
| 1,000 el. · 10 ch. · 1 confl. · distance 1 | 1.0 | 3.6 | 1.0 | 3.6 | 1.0 | 1.0 | 3.6 | 1.6 |
| 1,000 el. · 10 ch. · 1 confl. · distance 2 | 1.0 | 3.6 | 1.0 | 3.6 | 1.0 | 1.0 | 3.6 | 1.6 |
| 1,000 el. · 10 ch. · 1 confl. · distance 3 | 1.0 | 3.6 | 1.0 | 3.6 | 1.0 | 1.0 | 3.6 | 1.8 |
| 1,000 el. · 10 ch. · 1 confl. · shared types | 1.0 | 2.8 | 1.0 | 3.4 | 1.0 | 1.0 | 2.8 | 1.0 |
| 1,000 el. · 10 ch. · 1 confl. · 16 features/node | 1.0 | 0.0 | 1.0 | 2.8 | 1.4 | 1.4 | 0.0 | 2.0 |
| 1,000 el. · 10 ch. · 1 confl. · 80% distractors | 1.0 | 0.2 | 1.0 | 1.2 | 3.0 | 3.0 | 1.2 | 1.0 |
| 1,000 el. · 10 ch. · 1 confl. · no lexical ambiguity | 1.0 | 3.4 | 1.0 | 3.4 | 1.0 | 1.0 | 3.4 | 1.0 |
| 1,000 el. · 10 ch. · 1 confl. · history ×4 | 1.0 | 3.4 | 1.0 | 3.4 | 1.0 | 1.2 | 3.4 | 1.0 |
| 1,000 el. · 10 ch. · 1 confl. · component | 1.0 | 3.4 | 1.0 | 3.4 | 1.0 | 1.0 | 3.4 | 1.0 |
| 1,000 el. · 10 ch. · 1 confl. · component, distance 1 | 1.0 | 3.6 | 1.0 | 3.6 | 1.0 | 1.0 | 3.6 | 1.6 |
| 100 el. · 100 ch. · 1 confl. | 1.0 | 0.0 | 1.0 | 0.0 | 18.4 | 18.6 | 0.0 | 14.2 |
| 10,000 el. · 100 ch. · 8 confl. | 1.0 | 33.0 | 1.0 | 33.0 | 7.6 | 22.2 | 33.0 | 8.4 |

### Wall time per case in ms (mean; freeze, selection, context, packing)

One process per point; single runs, no warm-up — an order of magnitude, not a benchmark.

| Design point (5 seeds) | `changed-only` | `operation-guided` | `changed-compact` | `operation-guided-compact` | `operation-guided-typed` | `operation-guided-hybrid` | `state-scoped` | `state-scoped-v2` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 el. · 10 ch. · 1 confl. | 91 | 106 | 35 | 47 | 202 | 24 | 13 | 54 |
| 1,000 el. · 10 ch. · 1 confl. | 131 | 172 | 73 | 68 | 260 | 41 | 51 | 57 |
| 10,000 el. · 10 ch. · 1 confl. | 502 | 526 | 519 | 532 | 682 | 276 | 477 | 421 |
| 10,000 el. · 100 ch. · 1 confl. | 536 | 1,594 | 341 | 806 | 853 | 752 | 1,091 | 807 |
| 10,000 el. · 1,000 ch. · 1 confl. | 1,068 | **OUT_OF_MEMORY** ×5 | 1,044 | **OUT_OF_MEMORY** ×5 | 3,860 | 3,571 | **OUT_OF_MEMORY** ×5 | 3,700 |
| 1,000 el. · 20 ch. · 0 confl. | 138 | 186 | 73 | 75 | 248 | 56 | 85 | 93 |
| 1,000 el. · 20 ch. · 1 confl. | 134 | 176 | 74 | 76 | 242 | 61 | 88 | 98 |
| 1,000 el. · 20 ch. · 2 confl. | 131 | 174 | 73 | 80 | 251 | 61 | 80 | 99 |
| 1,000 el. · 20 ch. · 4 confl. | 131 | 180 | 79 | 84 | 253 | 66 | 83 | 99 |
| 1,000 el. · 20 ch. · 8 confl. | 136 | 180 | 75 | 89 | 255 | 65 | 77 | 107 |
| 1,000 el. · 10 ch. · 1 confl. · distance 1 | 136 | 158 | 69 | 71 | 249 | 43 | 53 | 60 |
| 1,000 el. · 10 ch. · 1 confl. · distance 2 | 131 | 157 | 72 | 71 | 252 | 44 | 55 | 60 |
| 1,000 el. · 10 ch. · 1 confl. · distance 3 | 130 | 155 | 74 | 70 | 237 | 43 | 57 | 61 |
| 1,000 el. · 10 ch. · 1 confl. · shared types | 134 | 163 | 77 | 68 | 248 | 54 | 65 | 69 |
| 1,000 el. · 10 ch. · 1 confl. · 16 features/node | 133 | 169 | 61 | 98 | 254 | 47 | 49 | 99 |
| 1,000 el. · 10 ch. · 1 confl. · 80% distractors | 130 | 158 | 71 | 76 | 251 | 49 | 49 | 100 |
| 1,000 el. · 10 ch. · 1 confl. · no lexical ambiguity | 121 | 144 | 68 | 68 | 242 | 38 | 46 | 53 |
| 1,000 el. · 10 ch. · 1 confl. · history ×4 | 124 | 155 | 65 | 69 | 233 | 41 | 48 | 53 |
| 1,000 el. · 10 ch. · 1 confl. · component | 123 | 157 | 63 | 67 | 235 | 40 | 49 | 54 |
| 1,000 el. · 10 ch. · 1 confl. · component, distance 1 | 128 | 158 | 69 | 70 | 251 | 42 | 53 | 57 |
| 100 el. · 100 ch. · 1 confl. | 107 | 514 | 56 | 628 | 501 | 369 | 230 | 398 |
| 10,000 el. · 100 ch. · 8 confl. | 518 | 1,325 | 330 | 489 | 748 | 817 | 923 | 753 |
