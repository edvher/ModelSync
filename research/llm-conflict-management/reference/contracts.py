"""Pure standard-library reference: candidate selection, decision gate, scorer.
No model mutation, native merge, live provider, or ground-truth access by selector.
"""
from collections import defaultdict, deque
from itertools import product
import hashlib
import json


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(',', ':'), ensure_ascii=False)


def select(left, right, edges, static_pairs=(), radius=1, hubs=(), method='operation-guided'):
    """Operations: {id, footprint: [element IDs]}, ordered within branch.
    Edges: [source, target], union pre/base/post edges supplied by adapter.
    static_pairs: [(left operation id, right operation id)].
    Returns deterministic components; not confirmed conflicts or decision groups.
    """
    if type(radius) is not int or radius < 0: raise ValueError('invalid radius')
    if method not in {'operation-guided','static-only','changed-only','operations-full'}: raise ValueError('unknown method')
    ops = [*left, *right]
    ids = [o['id'] for o in ops]
    if len(ids) != len(set(ids)): raise ValueError('duplicate operation ID')
    L, R = {o['id'] for o in left}, {o['id'] for o in right}
    static_pairs = list(static_pairs)
    for a,b in static_pairs:
        if a not in L or b not in R: raise ValueError('invalid static pair')
    hubs=set(hubs); graph=defaultdict(set)
    for a,b in edges:
        if a not in hubs and b not in hubs:
            graph[a].add(b); graph[b].add(a)
    direct={o['id']:set(o['footprint']) for o in ops}
    def expand(seed):
        visited=set(seed)-hubs; frontier=set(visited)
        for _ in range(radius):
            frontier={n for s in frontier for n in graph[s]}-visited
            visited |= frontier
        return visited
    expanded={i:expand(direct[i]) for i in ids}
    reasons=defaultdict(set)
    if method=='operation-guided':
        li,ri=defaultdict(set),defaultdict(set)
        for i in L:
            for n in expanded[i]: li[n].add(i)
        for i in R:
            for n in expanded[i]: ri[n].add(i)
        for n in li.keys() & ri.keys():
            for a,b in product(li[n],ri[n]):
                reasons[a,b].add('DIRECT_OVERLAP' if n in direct[a] and n in direct[b] else 'NEIGHBORHOOD_OVERLAP')
    for a,b in static_pairs: reasons[a,b].add('STATIC')
    adj=defaultdict(set)
    for a,b in reasons: adj[a].add(b); adj[b].add(a)
    groups=[]
    if method in {'changed-only','operations-full'}:
        if L and R: groups=[set(ids)]
    else:
        seen=set()
        for i in sorted(adj):
            if i in seen: continue
            group={i}; q=deque([i]); seen.add(i)
            while q:
                for j in sorted(adj[q.popleft()]):
                    if j not in seen: group.add(j); seen.add(j); q.append(j)
            groups.append(group)
    result=[]
    for g in groups:
        l=[o['id'] for o in left if o['id'] in g]; r=[o['id'] for o in right if o['id'] in g]
        # Retain direct hub evidence, but never join through it.
        elems=set().union(*(direct[i] if method=='changed-only' else direct[i]|expanded[i] for i in g))
        if method=='operations-full': elems|={n for edge in edges for n in edge}
        result.append({'id':hashlib.sha256(canonical([l,r]).encode()).hexdigest()[:24],
                       'left':l,'right':r,'elements':sorted(elems),
                       'reasons':sorted({reason for (a,b),rs in reasons.items() if a in g and b in g for reason in rs}),
                       'mandatory_pairs':sorted([list(pair) for pair in static_pairs if set(pair)<=g])})
    return sorted(result,key=lambda g:g['id'])


def validate_decision(group, decision, current_heads):
    """Pure host-side decision gate. Returns status, never executes operations.
    group: id, kind (SYNTACTIC, MIXED or SEMANTIC), heads, plans (id, side, feasible).
    """
    required={'groupId','expectedHeads','decision','planId','rationale'}
    if not isinstance(decision,dict) or set(decision)!=required: return 'INVALID_SCHEMA'
    if not isinstance(decision['rationale'],str): return 'INVALID_SCHEMA'
    if decision['groupId']!=group['id']: return 'UNKNOWN_GROUP'
    if decision['expectedHeads']!=group['heads'] or group['heads']!=current_heads: return 'STALE'
    side=decision['decision']
    if group['kind'] not in {'SYNTACTIC','MIXED','SEMANTIC'}: return 'INVALID_GROUP'
    if side=='ABSTAIN':
        if group['kind']!='SEMANTIC': return 'MANDATORY_ABSTAIN_REJECTED'
        return 'SEMANTIC_ABSTAIN' if decision['planId'] is None else 'INVALID_PLAN'
    if side not in ('LEFT','RIGHT'): return 'INVALID_DECISION'
    if not isinstance(decision['planId'],str) or not decision['planId']: return 'INVALID_PLAN'
    matching=[p for p in group['plans'] if p['id']==decision['planId']]
    if len(matching)!=1 or matching[0]['side']!=side: return 'INVALID_PLAN'
    if matching[0]['feasible'] is not True: return 'INFEASIBLE'
    return 'ACCEPTED'


def merge_gate(groups, decisions, current_heads):
    """Default research policy, pure check; semantic abstention allows normal merge."""
    expected={g['id'] for g in groups}
    if len(expected)!=len(groups) or set(decisions)-expected: return 'BLOCKED',{}
    outcomes={g['id']:validate_decision(g,decisions[g['id']],current_heads) if g['id'] in decisions else 'MISSING' for g in groups}
    return ('READY_FOR_NATIVE_PREVIEW' if all(s in {'ACCEPTED','SEMANTIC_ABSTAIN'} for s in outcomes.values()) else 'BLOCKED', outcomes)


def evidence_matches(expected, observed, class_aware=False):
    if expected['kind']!=observed['kind']: return False
    if class_aware and expected['type']!=observed.get('type'): return False
    return all(set(expected[k])<=set(observed.get(k,[])) for k in ('left','right','elements'))


def score(expected, observed, class_aware=False):
    """Maximum-cardinality bipartite matching. Complete synthetic oracles only.
    In real cases, separate adjudication of unannotated findings before scoring.
    """
    adj=[[j for j,o in enumerate(observed) if evidence_matches(e,o,class_aware)] for e in expected]
    matches={}
    def augment(i,seen):
        for j in adj[i]:
            if j in seen: continue
            seen.add(j)
            if j not in matches or augment(matches[j],seen): matches[j]=i; return True
        return False
    for i in range(len(expected)): augment(i,set())
    tp=len(matches); fp=len(observed)-tp; fn=len(expected)-tp
    div=lambda a,b:a/b if b else None
    return {'tp':tp,'fp':fp,'fn':fn,'precision':div(tp,tp+fp),'recall':div(tp,tp+fn),'f1':div(2*tp,2*tp+fp+fn)}


def coverage(expected, candidates):
    count=sum(any(all(set(e[k])<=set(c[k]) for k in ('left','right','elements')) for c in candidates) for e in expected)
    return {'covered':count,'expected':len(expected),'recall':count/len(expected) if expected else None}
