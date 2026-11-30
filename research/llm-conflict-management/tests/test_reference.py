import json, unittest
from pathlib import Path
from reference.contracts import select, validate_decision, merge_gate, score, coverage
ROOT=Path(__file__).resolve().parents[1]/'fixtures'

def fixture(name):
    path=ROOT/name
    return json.loads((path/'input.json').read_text()),json.loads((path/'oracle.json').read_text())['conflicts']

def run(name,method='operation-guided',radius=1):
    d,e=fixture(name)
    return select(d['left'],d['right'],d['edges'],d['static_pairs'],radius,d.get('hubs',[]),method),e

class SelectorTests(unittest.TestCase):
    def test_static_always_seeded(self):
        c,e=run('syntactic','static-only',0); self.assertEqual(coverage(e,c)['recall'],1); self.assertTrue(c[0]['mandatory_pairs'])
    def test_semantic_without_static(self):
        c,e=run('shared-owner','static-only'); self.assertEqual(coverage(e,c)['recall'],0)
        c,e=run('shared-owner',radius=0); self.assertEqual(coverage(e,c)['recall'],1); self.assertFalse(c[0]['mandatory_pairs'])
    def test_distant_relation(self):
        c,e=run('dependency',radius=0); self.assertEqual(coverage(e,c)['recall'],0)
        c,e=run('dependency',radius=1); self.assertEqual(coverage(e,c)['recall'],1)
    def test_disconnected_limit_and_global(self):
        c,e=run('disconnected',radius=3); self.assertEqual(coverage(e,c)['recall'],0)
        c,e=run('disconnected','changed-only'); self.assertEqual(coverage(e,c)['recall'],1)
    def test_benign_candidate_not_conflict(self):
        c,e=run('benign'); self.assertEqual(len(c),1); self.assertEqual(e,[]); self.assertIsNone(coverage(e,c)['recall'])
    def test_hub_exclusion(self):
        c,e=run('hub'); self.assertEqual(c,[])
    def test_determinism(self):
        d,_=fixture('dependency'); args=[d['left'],d['right'],d['edges'],d['static_pairs']]
        x=select(*args); args[2]=list(reversed(args[2])); self.assertEqual(x,select(*args))
    def test_duplicate_ids_rejected(self):
        with self.assertRaises(ValueError): select([{'id':'x','footprint':[]}],[{'id':'x','footprint':[]}],[])

class DecisionTests(unittest.TestCase):
    def setUp(self):
        self.heads={'left':'l1','right':'r1'}
        self.group={'id':'g','kind':'SYNTACTIC','heads':self.heads,'plans':[{'id':'p','side':'LEFT','feasible':True},{'id':'q','side':'RIGHT','feasible':False}]}
        self.d={'groupId':'g','expectedHeads':self.heads,'decision':'LEFT','planId':'p','rationale':'test'}
    def test_binary(self): self.assertEqual(validate_decision(self.group,self.d,self.heads),'ACCEPTED')
    def test_mandatory_abstain(self):
        self.d.update(decision='ABSTAIN',planId=None)
        for kind in ('SYNTACTIC','MIXED'):
            self.group['kind']=kind; self.assertEqual(validate_decision(self.group,self.d,self.heads),'MANDATORY_ABSTAIN_REJECTED'); self.assertEqual(merge_gate([self.group],{'g':self.d},self.heads)[0],'BLOCKED')
    def test_semantic_abstain(self):
        self.group['kind']='SEMANTIC'; self.d.update(decision='ABSTAIN',planId=None)
        self.assertEqual(merge_gate([self.group],{'g':self.d},self.heads),('READY_FOR_NATIVE_PREVIEW',{'g':'SEMANTIC_ABSTAIN'}))
    def test_infeasible(self):
        self.d.update(decision='RIGHT',planId='q'); self.assertEqual(validate_decision(self.group,self.d,self.heads),'INFEASIBLE')
    def test_stale(self): self.assertEqual(validate_decision(self.group,self.d,{'left':'new','right':'r1'}),'STALE')
    def test_missing(self): self.assertEqual(merge_gate([self.group],{},self.heads)[0],'BLOCKED')
    def test_wrong_plan(self):
        self.d['planId']='q'; self.assertEqual(validate_decision(self.group,self.d,self.heads),'INVALID_PLAN')
    def test_raw_operations_rejected(self):
        self.d['operations']=[]; self.assertEqual(validate_decision(self.group,self.d,self.heads),'INVALID_SCHEMA')

class ScorerTests(unittest.TestCase):
    def test_duplicates(self):
        _,e=fixture('shared-owner'); s=score(e,e+e); self.assertEqual((s['tp'],s['fp'],s['fn']),(1,1,0))
    def test_miss(self):
        _,e=fixture('shared-owner'); self.assertEqual(score(e,[])['fn'],1)
    def test_negative(self): self.assertIsNone(score([],[])['f1'])
    def test_matching_not_greedy(self):
        def e(l):return {'kind':'SEMANTIC','type':'T','left':l,'right':['r'],'elements':[]}
        expected=[e(['a']),e(['b'])]; observed=[e(['a','b']),e(['a'])]
        self.assertEqual(score(expected,observed)['tp'],2)
    def test_class_aware(self):
        _,e=fixture('shared-owner'); o=[dict(e[0],type='wrong')]; self.assertEqual(score(e,o)['tp'],1); self.assertEqual(score(e,o,True)['tp'],0)
if __name__=='__main__': unittest.main()
