# Selection-only study — offline

No provider was called. **Coverage** is the number of expected conflicts whose whole evidence is
inside one task that fits the budget; it is not detection. **Tokens** are estimates (characters / 4):
*payload* is the task payloads only, *request* adds instructions, schema and lexicon per request
(the output reserve is not included). "vs. counterpart" compares the payload with the legacy arm
the optimization arm is derived from. Scoped arms are limited to 8,192 tokens per request
(original cases: 200,000), single-task arms to 200,000.

### Development cases (20 hand-written + 30 generated, synthetic)

`benchmark select --cases all`, 50 cases, 53 expected conflicts.

| Arm | Cases | Tasks | Over budget | Requests | Covered / expected | Evidence in tasks (unique) | Payload tokens | vs. counterpart | Request tokens | Largest request |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `state-full` | 50 | 48 | 0 | 48 | 53 / 53 | 955 (955) | 256,675 |  | 314,131 | 14,692 |
| `operations-full` | 50 | 49 | 0 | 49 | 53 / 53 | 1,151 (1,151) | 260,767 |  | 319,420 | 15,083 |
| `state-scoped` | 50 | 44 | 0 | 44 | 51 / 53 | 517 (517) | 81,145 |  | 133,813 | 5,072 |
| `static-only` | 50 | 18 | 0 | 18 | 12 / 53 | 36 (36) | 19,529 |  | 41,075 | 3,197 |
| `changed-only` | 50 | 49 | 0 | 49 | 53 / 53 | 1,151 (1,151) | 102,442 |  | 161,095 | 6,273 |
| `operation-guided` | 50 | 47 | 0 | 47 | 51 / 53 | 553 (553) | 77,207 |  | 133,466 | 4,139 |
| `operations-compact-full` | 50 | 49 | 0 | 49 | 53 / 53 | 1,149 (1,149) | 149,644 | -43% (operations-full) | 224,614 | 9,573 |
| `changed-compact` | 50 | 49 | 0 | 49 | 53 / 53 | 1,149 (1,149) | 59,180 | -42% (changed-only) | 134,150 | 4,399 |
| `operation-guided-compact` | 50 | 47 | 0 | 47 | 51 / 53 | 551 (551) | 40,041 | -48% (operation-guided) | 111,951 | 3,328 |
| `state-compact` | 50 | 44 | 0 | 44 | 51 / 53 | 517 (517) | 48,957 | -40% (state-scoped) | 116,277 | 4,059 |
| `operation-guided-typed` | 50 | 67 | 0 | 45 | 51 / 53 | 737 (551) | 37,047 | -52% (operation-guided) | 105,897 | 3,806 |
| `operation-guided-hybrid` | 50 | 69 | 0 | 45 | 51 / 53 | 749 (563) | 37,581 | -51% (operation-guided) | 106,431 | 4,059 |
| `operation-guided-global` ¹ | 50 | 69 | 0 | 45 | 51 / 53 | 749 (563) | 37,581 | -51% (operation-guided) | 106,431 | 4,059 |
| `operation-guided-adaptive` | 50 | 69 | 0 | 45 | 51 / 53 | 749 (563) | 38,720 | -50% (operation-guided) | 107,570 | 4,085 |
| `state-scoped-v2` | 50 | 133 | 0 | 48 | 51 / 53 | 982 (553) | 62,983 | -22% (state-scoped) | 136,423 | 4,295 |

¹ The discovery stage needs a provider and is not part of a selection-only run.

### First history set (3 cases)

`benchmark select --cases history`.

| Arm | Cases | Tasks | Over budget | Requests | Covered / expected | Evidence in tasks (unique) | Payload tokens | vs. counterpart | Request tokens | Largest request |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `state-full` | 3 | 2 | 0 | 2 | 2 / 2 | 16 (16) | 3,100 |  | 5,494 | 2,747 |
| `operations-full` | 3 | 3 | 0 | 3 | 2 / 2 | 22 (22) | 4,720 |  | 8,311 | 2,923 |
| `state-scoped` | 3 | 2 | 0 | 2 | 2 / 2 | 16 (16) | 1,896 |  | 4,290 | 2,145 |
| `static-only` | 3 | 0 | 0 | 0 | 0 / 2 | 0 (0) | 0 |  | 0 | 0 |
| `changed-only` | 3 | 3 | 0 | 3 | 2 / 2 | 22 (22) | 2,521 |  | 6,112 | 2,164 |
| `operation-guided` | 3 | 3 | 0 | 3 | 2 / 2 | 22 (22) | 3,221 |  | 6,812 | 2,372 |
| `operations-compact-full` | 3 | 3 | 0 | 3 | 2 / 2 | 20 (20) | 2,722 | -42% (operations-full) | 7,312 | 2,520 |
| `changed-compact` | 3 | 3 | 0 | 3 | 2 / 2 | 20 (20) | 1,702 | -32% (changed-only) | 6,292 | 2,167 |
| `operation-guided-compact` | 3 | 3 | 0 | 3 | 2 / 2 | 20 (20) | 2,011 | -38% (operation-guided) | 6,601 | 2,263 |
| `state-compact` | 3 | 2 | 0 | 2 | 2 / 2 | 16 (16) | 1,366 | -28% (state-scoped) | 4,426 | 2,213 |
| `operation-guided-typed` | 3 | 3 | 0 | 3 | 2 / 2 | 20 (20) | 1,577 | -51% (operation-guided) | 6,167 | 2,097 |
| `operation-guided-hybrid` | 3 | 3 | 0 | 3 | 2 / 2 | 20 (20) | 1,578 | -51% (operation-guided) | 6,168 | 2,097 |
| `operation-guided-global` ¹ | 3 | 3 | 0 | 3 | 2 / 2 | 20 (20) | 1,578 | -51% (operation-guided) | 6,168 | 2,097 |
| `operation-guided-adaptive` | 3 | 3 | 0 | 3 | 2 / 2 | 20 (20) | 1,654 | -49% (operation-guided) | 6,244 | 2,122 |
| `state-scoped-v2` | 3 | 2 | 0 | 2 | 2 / 2 | 16 (16) | 1,218 | -36% (state-scoped) | 4,278 | 2,139 |

¹ The discovery stage needs a provider and is not part of a selection-only run.

### Corrected history set (5 cases)

`benchmark select --cases history-v2`.

| Arm | Cases | Tasks | Over budget | Requests | Covered / expected | Evidence in tasks (unique) | Payload tokens | vs. counterpart | Request tokens | Largest request |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `state-full` | 5 | 5 | 0 | 5 | 2 / 3 | 28 (28) | 7,608 |  | 13,593 | 2,936 |
| `operations-full` | 5 | 5 | 0 | 5 | 3 / 3 | 38 (38) | 8,247 |  | 14,232 | 3,289 |
| `state-scoped` | 5 | 5 | 0 | 5 | 2 / 3 | 28 (28) | 4,253 |  | 10,238 | 2,334 |
| `static-only` | 5 | 0 | 0 | 0 | 0 / 3 | 0 (0) | 0 |  | 0 | 0 |
| `changed-only` | 5 | 5 | 0 | 5 | 3 / 3 | 38 (38) | 4,263 |  | 10,248 | 2,531 |
| `operation-guided` | 5 | 5 | 0 | 5 | 3 / 3 | 38 (38) | 4,942 |  | 10,927 | 2,739 |
| `operations-compact-full` | 5 | 5 | 0 | 5 | 3 / 3 | 34 (34) | 4,818 | -42% (operations-full) | 12,468 | 2,767 |
| `changed-compact` | 5 | 5 | 0 | 5 | 3 / 3 | 34 (34) | 2,956 | -31% (changed-only) | 10,606 | 2,413 |
| `operation-guided-compact` | 5 | 5 | 0 | 5 | 3 / 3 | 34 (34) | 3,254 | -34% (operation-guided) | 10,904 | 2,510 |
| `state-compact` | 5 | 5 | 0 | 5 | 2 / 3 | 28 (28) | 2,981 | -30% (state-scoped) | 10,631 | 2,379 |
| `operation-guided-typed` | 5 | 5 | 0 | 5 | 3 / 3 | 34 (34) | 2,845 | -42% (operation-guided) | 10,495 | 2,344 |
| `operation-guided-hybrid` | 5 | 5 | 0 | 5 | 3 / 3 | 34 (34) | 2,845 | -42% (operation-guided) | 10,495 | 2,344 |
| `operation-guided-global` ¹ | 5 | 5 | 0 | 5 | 3 / 3 | 34 (34) | 2,845 | -42% (operation-guided) | 10,495 | 2,344 |
| `operation-guided-adaptive` | 5 | 5 | 0 | 5 | 3 / 3 | 34 (34) | 2,970 | -40% (operation-guided) | 10,620 | 2,369 |
| `state-scoped-v2` | 5 | 5 | 0 | 5 | 2 / 3 | 28 (28) | 2,760 | -35% (state-scoped) | 10,410 | 2,305 |

¹ The discovery stage needs a provider and is not part of a selection-only run.

### Original cases (10, source-reconstructed)

`benchmark select --cases original --scoped-token-cap 200000 --summary-only` with a hash-verified local checkout. Counts only: no content of the source is in this repository.

| Arm | Cases | Tasks | Over budget | Requests | Covered / expected | Evidence in tasks (unique) | Payload tokens | vs. counterpart | Request tokens | Largest request |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `state-full` | 10 | 10 | 0 | 10 | 19 / 19 | 353 (353) | 80,647 |  | 92,617 | 12,508 |
| `operations-full` | 10 | 10 | 0 | 10 | 19 / 19 | 396 (396) | 79,035 |  | 91,005 | 12,879 |
| `state-scoped` | 10 | 10 | 0 | 10 | 18 / 19 | 326 (326) | 55,442 |  | 67,412 | 12,236 |
| `static-only` | 10 | 8 | 0 | 8 | 6 / 19 | 16 (16) | 16,033 |  | 25,609 | 4,016 |
| `changed-only` | 10 | 10 | 0 | 10 | 19 / 19 | 396 (396) | 46,545 |  | 58,515 | 10,744 |
| `operation-guided` | 10 | 11 | 0 | 11 | 18 / 19 | 366 (366) | 55,047 |  | 68,214 | 12,607 |
| `operations-compact-full` | 10 | 10 | 0 | 10 | 19 / 19 | 396 (396) | 42,416 | -46% (operations-full) | 57,716 | 8,030 |
| `changed-compact` | 10 | 10 | 0 | 10 | 19 / 19 | 396 (396) | 24,872 | -47% (changed-only) | 40,172 | 6,963 |
| `operation-guided-compact` | 10 | 11 | 0 | 11 | 18 / 19 | 366 (366) | 29,048 | -47% (operation-guided) | 45,878 | 7,826 |
| `state-compact` | 10 | 10 | 0 | 10 | 18 / 19 | 326 (326) | 35,921 | -35% (state-scoped) | 51,221 | 9,139 |
| `operation-guided-typed` | 10 | 35 | 0 | 10 | 18 / 19 | 670 (360) | 26,111 | -53% (operation-guided) | 41,411 | 7,706 |
| `operation-guided-hybrid` | 10 | 39 | 0 | 10 | 19 / 19 | 712 (375) | 26,981 | -51% (operation-guided) | 42,281 | 7,796 |
| `operation-guided-global` ¹ | 10 | 39 | 0 | 10 | 19 / 19 | 712 (375) | 26,981 | -51% (operation-guided) | 42,281 | 7,796 |
| `operation-guided-adaptive` | 10 | 39 | 0 | 10 | 19 / 19 | 712 (375) | 27,232 | -51% (operation-guided) | 42,532 | 7,821 |
| `state-scoped-v2` | 10 | 54 | 0 | 13 | 19 / 19 | 669 (323) | 41,942 | -24% (state-scoped) | 61,832 | 9,059 |

¹ The discovery stage needs a provider and is not part of a selection-only run.
