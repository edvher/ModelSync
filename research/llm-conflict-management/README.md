# ModelSync research extension kit v2

Copy this directory into the existing repository (e.g. `research/llm-conflict-management/`). Give the implementing agent `MASTER_PROMPT.md` and instruct it to execute in the actual repository. The technical specification and integration contract define the production work. This kit does not include or replace the existing ModelSync engine.

## Run now (Python 3.10+, no dependencies or API keys)

```sh
python -m unittest discover -s tests -v
python -m reference.run_smoke --output smoke-results.json
```

The tests cover the pure batch selector, mandatory/optional decision gate and independent evidence scorer. The synthetic fixtures contain only simplified operation footprints and graph edges; they are not full UML models or replayable native operations. The smoke report measures candidate coverage on these fixtures, not LLM detection, native merge correctness, token efficiency or the paper hypothesis. The selector's operations-full mode includes all supplied graph endpoints and operation footprints, not a full-model serializer. It is a smoke baseline only. Production state-scoped, full serialization, adaptive retrieval, incremental indexing, native plan generation/application, source import and live execution must be implemented against the repository. No LLM calls are made by the kit.

Schemas and prompt templates are starting contracts; provider-specific schema compatibility must be tested. The semantic schema's conditional plan ID validity, evidence ID membership and pinned revisions require host validation. In the reference gate a ready state is only READY_FOR_NATIVE_PREVIEW, not a committed merge.

`configs/experiment.json` is a proposed configuration, not a frozen preregistration. `sources.lock.template.json` lists source acquisition tasks rather than claiming immutable source verification. Original articles are not redistributed. Source citations are in the proposal/specification. Original benchmark files must be acquired separately and license verified.
