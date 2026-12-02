# Lexicons

| File | What it is | Selected by |
|---|---|---|
| `placeholder-lexicon-v0.json` | The lexicon of the first study: six category ids with a description each. Self-authored from the category names of the paper proposal. **Not** the published lexicon. | default |
| `category-only-lexicon-v1.json` | The same six ids with abstract definitions and no example. Self-authored. | `--lexicon category-only` (CLI), "Lexicon" on the live-run page |

The published lexicon of the MODELS 2025 benchmark is not in this repository
(the source has no licence); it is read from a local checkout by the
`reference-original` arm only.

## Contamination audit of the placeholder lexicon

A lexicon is given to the analyst with every request. If a category description
contains an example that is the scenario of a benchmark family, the lexicon
tells the analyst what to look for in exactly the cases it is evaluated on.
Each description was compared with the six scenario families of the cases
(the synthetic analogues in `SyntheticCaseLibrary`, which mirror the published
families).

| Category | Example in the placeholder description | Family it mirrors | Verdict |
|---|---|---|---|
| `CONTRADICTING_CHANGE` | "one side deletes an element the other side modifies or extends, or both sides write different values to the same slot" | OV1 (delete class against extend it) | describes OV1 |
| `EQUIVALENT_LANGUAGE_CONSTRUCTS` | none | — | abstract |
| `DOMAIN_OVERLAP` | "a boolean flag and an enumeration for the same property" | OV3 (Boolean flag against enumeration) | describes OV3 |
| `EQUIVALENT_DOMAIN_KNOWLEDGE` | "separate voltage and current values versus a combined power rating" | OV4 (volts and amperes against power rating) | describes OV4 |
| `LANGUAGE_CONTRACT_VIOLATION` | "an inherited operation becomes visible on a type that must not expose it" | V1 (pulled-up operation against new subtype) | describes V1 |
| `DOMAIN_KNOWLEDGE_VIOLATION` | "a new subtype is attached to the wrong level of a concurrently refined hierarchy" | V2 (new superclass against new sibling subtype) | describes V2 |

Five of six descriptions contain the scenario of one family. Every result
obtained with the placeholder lexicon on those families — the owner's pilot
included — was obtained with that hint in the request. That does not make the
results wrong; it means they cannot separate "recognized the conflict" from
"recognized the example".

The category-only variant removes the examples and keeps the ids, so the two
can be compared on the same cases and scored by the same oracles. It was
written once, from the category names, without looking at any model output, and
it is not tailored to a case. **No comparison with a model has been run.** Which
lexicon the main treatment uses is the owner's decision; the choice is recorded
in every run's configuration hash.
