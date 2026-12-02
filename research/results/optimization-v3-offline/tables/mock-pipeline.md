# End-to-end mechanics on the mock provider

> **MOCK.** MOCK provider: mechanical stand-in policies. Synthetic self-authored cases. These numbers exercise the pipeline and measure candidate selection; they say nothing about LLM detection or decision quality and do not test the paper's hypotheses.

`benchmark run --cases all --methods <all fifteen arms>` — 50 development cases, 800 runs. The mock analyst flags every task it is shown, so *findings* here are an upper bound that equals coverage and *false positives* grow with the number of tasks; the table shows that every arm runs, merges and converges, how many calls it makes and what it would send.

| Arm | Runs | Merged | Converged | Mandatory accepted | Calls | Est. input tokens | of which analysis | discovery | resolution | Tasks served |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `state-full` | 50 | 50 | 50 | 12/12 | 96 | 384,466 | 314,131 | 0 | 70,335 | 48 |
| `operations-full` | 50 | 50 | 50 | 12/12 | 98 | 390,690 | 319,420 | 0 | 71,270 | 49 |
| `state-scoped` | 50 | 50 | 50 | 12/12 | 88 | 181,671 | 133,813 | 0 | 47,858 | 44 |
| `static-only` | 50 | 50 | 50 | 12/12 | 36 | 54,034 | 41,075 | 0 | 12,959 | 18 |
| `changed-only` | 50 | 50 | 50 | 12/12 | 98 | 226,248 | 161,095 | 0 | 65,153 | 49 |
| `operation-guided` | 50 | 50 | 50 | 12/12 | 94 | 179,752 | 133,466 | 0 | 46,286 | 47 |
| `operations-compact-full` | 50 | 50 | 50 | 12/12 | 98 | 295,821 | 224,614 | 0 | 71,207 | 49 |
| `changed-compact` | 50 | 50 | 50 | 12/12 | 98 | 199,239 | 134,150 | 0 | 65,089 | 49 |
| `operation-guided-compact` | 50 | 50 | 50 | 12/12 | 94 | 158,186 | 111,951 | 0 | 46,235 | 47 |
| `state-compact` | 50 | 50 | 50 | 12/12 | 88 | 164,084 | 116,277 | 0 | 47,807 | 44 |
| `operation-guided-typed` | 50 | 50 | 50 | 12/12 | 92 | 153,558 | 105,897 | 0 | 47,661 | 67 |
| `operation-guided-hybrid` | 50 | 50 | 50 | 12/12 | 94 | 155,675 | 106,431 | 0 | 49,244 | 69 |
| `operation-guided-global` | 50 | 50 | 50 | 12/12 | 143 | 195,826 | 106,431 | 40,151 | 49,244 | 69 |
| `operation-guided-adaptive` | 50 | 50 | 50 | 12/12 | 94 | 156,814 | 107,570 | 0 | 49,244 | 69 |
| `state-scoped-v2` | 50 | 50 | 50 | 12/12 | 94 | 195,391 | 136,423 | 0 | 58,968 | 133 |
| `deterministic` | 50 | 50 | 50 | 0/12 | 0 | 0 | 0 | 0 | 0 | 0 |
