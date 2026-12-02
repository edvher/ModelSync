"""Offline selector/decision-contract smoke report. NOT a live experiment."""
import argparse, json
from pathlib import Path
from .contracts import select, coverage


def main():
    p=argparse.ArgumentParser(); p.add_argument('--output',default='smoke-results.json'); args=p.parse_args()
    root=Path(__file__).resolve().parents[1]/'fixtures'
    results=[]
    for case_dir in sorted(root.iterdir()):
        if not case_dir.is_dir(): continue
        data=json.loads((case_dir/'input.json').read_text())
        expected=json.loads((case_dir/'oracle.json').read_text())['conflicts']
        for method in ('static-only','changed-only','operation-guided','operations-full'):
            for radius in ([0,1,2] if method=='operation-guided' else [1]):
                groups=select(data['left'],data['right'],data['edges'],data['static_pairs'],radius,data.get('hubs',[]),method)
                results.append({'case':case_dir.name,'method':method,'radius':radius,'candidate_count':len(groups),'coverage':coverage(expected,groups)})
    report={'mode':'offline-synthetic-selector-smoke','live_llm_calls':0,'native_merge_executed':False,'results':results}
    Path(args.output).write_text(json.dumps(report,indent=2)+'\n'); print(f'{len(results)} selector runs written to {args.output}')
if __name__=='__main__': main()
