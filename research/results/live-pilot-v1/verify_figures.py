"""Recomputes the headline figures of the pilot from its run records. Usage: python3 -I verify_figures.py <directory with the sessions>"""
import json, sys, os, collections
root = sys.argv[1]
tot = collections.Counter(); viol = collections.Counter()
for name in sorted(os.listdir(root)):
    d = os.path.join(root, name)
    if not os.path.isfile(os.path.join(d, "experiment.json")):
        continue  # not a session directory
    ident = json.load(open(os.path.join(d, "experiment.json")))
    req = json.load(open(os.path.join(d, "request.json")))
    runs = {}
    for line in open(os.path.join(d, "runs.jsonl")):
        if line.strip():
            r = json.loads(line); runs[r["runId"]] = r   # last record per run
    runs = list(runs.values())
    # calls.jsonl (raw requests and responses) is not part of the archive; the call count is then taken from the run records.
    calls_path = os.path.join(d, "calls.jsonl")
    calls = [json.loads(l) for l in open(calls_path) if l.strip()] if os.path.exists(calls_path) else None
    llm = [r for r in runs if r["method"] != "deterministic"]
    models = sorted({m for r in runs for m in (r.get("returnedModels") or [])})
    print(f"{name:20} cases={req.get('cases'):9} reps={req.get('repetitions')} radius={req.get('radius')} runs={len(runs)} llm={len(llm)} calls={len(calls) if calls is not None else sum(r.get('callCount', 0) for r in runs)} "
          f"merged={sum(r['status']=='MERGED' for r in runs)} conv={sum(bool(r.get('converged')) for r in runs)} commit={str(ident.get('codeCommit'))[:8]} model={ident.get('model')} returned={models} "
          f"caps={req.get('analysisMaxOutputTokens')}/{req.get('resolutionMaxOutputTokens')}")
    tot["sessions"] += 1; tot["runs"] += len(runs); tot["llm"] += len(llm); tot["calls"] += len(calls) if calls is not None else sum(r.get("callCount", 0) for r in runs)
    tot["merged"] += sum(r['status']=='MERGED' for r in runs); tot["conv"] += sum(bool(r.get('converged')) for r in runs)
    tot["mandExp"] += sum(r.get("mandatoryExpected",0) for r in llm); tot["mandAcc"] += sum(r.get("mandatoryAccepted",0) for r in llm)
    tot["presChecked"] += sum(r.get("preservationChecked") or 0 for r in runs); tot["presHeld"] += sum(r.get("preservationHeld") or 0 for r in runs)
    tot["semGroups"] += sum(r.get("semanticGroups",0) for r in llm); tot["semAbst"] += sum(r.get("semanticAbstained",0) for r in llm); tot["semExec"] += sum(r.get("semanticExecuted",0) for r in llm)
    if calls is not None:
        tot["trunc"] += sum(1 for c in calls if c["call"].get("error") == "TRUNCATED")
    for r in runs:
        iv = r.get("structuralIntroducedViolations") or []
        if iv: tot["runsWithIntroduced"] += 1
        for v in iv: viol[v] += 1
    if name == "pilot-03-combined":
        print("  combined per arm: semanticRecalledLlm / semanticExpected, input tokens")
        for m in sorted({r["method"] for r in runs}):
            rs = [r for r in runs if r["method"] == m]
            print(f"   {m:17} sem {sum(r.get('semanticRecalledLlm') or 0 for r in rs)}/{sum(r.get('semanticExpected',0) for r in rs)} comb {sum(r.get('semanticRecalledCombined') or 0 for r in rs)} in={sum(r.get('inputTokensTotal') or 0 for r in rs)} out={sum(r.get('outputTokensTotal') or 0 for r in rs)}"
                  f" locP={[ (r.get('localizationCombined') or {}).get('precision') for r in rs][:1]}")
    if name.startswith("radius"):
        rs = [r for r in runs if r["method"] != "deterministic"]
        cov = [(r.get("coverage") or {}) for r in rs]
        print(f"  radius: coverage {sum(c.get('covered',0) for c in cov)}/{sum(c.get('expected',0) for c in cov)} sem {sum(r.get('semanticRecalledLlm') or 0 for r in rs)}/{sum(r.get('semanticExpected',0) for r in rs)} in={sum(r.get('inputTokensTotal') or 0 for r in rs)} methods={sorted({r['method'] for r in rs})}")
print(dict(tot))
print(viol.most_common(8))
