import unittest,copy
import post_core as p
import test_post_core as t
import letter_policy as l
import test_run_post as r
KEY="a"*64
ROLE="hagoromo"
BASE={"role":ROLE,"purpose":"newspaper_quality","production_enabled":True,"within_scope":True,"meaningful":True,"observation":"absent_verified","ledger":"known_none"}

def plan(v=None,**kwargs):
    return l.plan_reply(t.val(t.fixture("letter")) if v is None else v,now=t.NOW,**(BASE|kwargs))
class Letters(unittest.TestCase):
    def test_trial_and_scope(self):
        self.assertEqual("hold_trial",plan(production_enabled=False)["state"])
        self.assertEqual("hold_scope",plan(within_scope=False)["state"])
        self.assertEqual("no_reply",plan(meaningful=False)["state"])
    def test_one_reply_identity(self):
        v=t.val(t.fixture("letter"))
        a=plan(v);self.assertEqual("prepare_once",a["state"])
        self.assertEqual({"post_id":t.ID,"revision":1},a["reply_to"])
        self.assertEqual(p.inbox_path("fumibato","letter",a["post_id"],1),a["path"])
        self.assertEqual(a,plan(v))
        h=copy.deepcopy(v["header"]);h["revision"]=2
        h["supersedes"]={"revision":1,"file_id":v["source"]["file_id"],"rev":v["source"]["rev"],"content_sha256":v["content_sha256"]}
        later=t.val(h)
        b=plan(later,previous=v)
        self.assertEqual(a["post_id"],b["post_id"])
        self.assertEqual(2,b["reply_to"]["revision"])
    def test_no_recursive_reply(self):
        h=t.fixture("letter");h["reply_to"]={"post_id":t.ID2,"revision":1}
        self.assertEqual("no_reply_to_reply",plan(t.val(h))["state"])
    def test_unknown_or_prior_attempt(self):
        for obs in ("exists","unknown","conflict"):
            ans=plan(observation=obs)
            self.assertEqual("observe_only",ans["state"]);self.assertIn("path",ans)
        for ledger in ("prepared","attempted","confirmed","unknown","unavailable"):
            self.assertEqual("observe_only",plan(ledger=ledger)["state"])
    def test_expired(self):
        v=t.val(t.fixture("letter"),historical=True)
        self.assertEqual("hold_expired",plan(v)["state"])
    def test_initiative_dedupe(self):
        args=BASE|{"purpose_key":KEY}
        a=l.plan_initiative(**args);b=l.plan_initiative(**args)
        self.assertEqual(a,b);self.assertIsNone(a["reply_to"])
        self.assertNotEqual(a["post_id"],l.plan_initiative(**(args|{"purpose_key":"b"*64}))["post_id"])
        self.assertEqual("observe_only",l.plan_initiative(**(args|{"ledger":"unknown"}))["state"])
        self.assertEqual("hold_scope",l.plan_initiative(**(args|{"within_scope":False}))["state"])
    def test_actual_entry(self):
        e=r.Entry()
        args={k:v for k,v in BASE.items() if k!="role"}
        rc,res=e.cli("letter_reply_plan",post=r.post(t.fixture("letter")),**args)
        self.assertEqual(0,rc,res);self.assertEqual("prepare_once",res["result"]["state"])
        rc,res=e.cli("letter_initiative_plan",purpose_key=KEY,**(args|{"observation":"unknown"}))
        self.assertEqual(0,rc,res);self.assertEqual("observe_only",res["result"]["state"])
