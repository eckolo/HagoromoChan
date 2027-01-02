"""Offline synthetic V2.2 candidate: no publisher or schedule changes."""
import copy
import json
import subprocess
import sys
import unittest
import uuid

import post_core as p
import daily_bridge as d
import test_post_core as t
import test_run_post as r

V21="2026-12-30T22:29:00Z"
V22="2026-12-30T22:30:00Z"
FUTURE="2026-12-30T22:30:01Z"
FLAGS=("--v21-effective-at",V21,"--v22-effective-at",V22)
def ident(i): return str(uuid.UUID(int=i+1))
def many(n, kind="morning"):
    h=t.fixture(kind)
    if kind!="morning":
        h["window"]={"start":"2026-12-30T15:00:00Z","end":"2026-12-30T22:00:00Z"}
        h["news"]["items"][0]["original_sources"][0]["published_at"]="2026-12-30T18:00:00Z"
    if kind=="evening":
        h["created_at"]="2026-12-31T08:15:00Z"
        h["window"]={"start":"2026-12-30T15:00:00Z","end":"2026-12-31T08:00:00Z"}
        for ac in h["news"]["coverage"].values():
            for provider in ("official_web","x"):
                ac[provider]["checked_at"]="2026-12-31T08:10:00Z"
    item=h["news"]["items"][0]
    items=[]
    for i in range(n):
        v=copy.deepcopy(item)
        v["item_id"]=ident(i)
        v["title"]="合成の異なる話題 "+str(i)
        v["original_sources"][0]["url"]="https://example.com/topic/"+str(i)
        items.append(v)
    h["news"]["items"]=items
    h["news"]["coverage"]["general"]["official_web"]["n_checked"]=n
    if not n:h["news"]["coverage"]["general"]["outcome"]="no_news"
    return h
def query(h,text):h["news"]["coverage"]["general"]["x"]["query"]=text;return h
def scope():return p.source_policy(V21,capacity_effective_at=V22)
def execute(op,h, flags=FLAGS,**kw):
    q={"op":op,"role":"hagoromo","now":"2026-12-30T23:30:00Z","post":r.post(h),**kw}
    x=subprocess.run([sys.executable,"run_post.py",*flags],input=json.dumps(q),text=True,capture_output=True)
    return x.returncode,json.loads(x.stdout)
class CapacityTests(unittest.TestCase):
    def err(self,code,f,*args,**kw):
        with self.assertRaises(p.IntakeError) as e:f(*args,**kw)
        self.assertEqual(code,e.exception.code)
    def test_500_legacy_501_rejected(self):
        for flags in (None,V21):
            with p.source_policy(flags):
                t.val(query(many(1),"あ"*500))
                for size in (501,709):
                    self.err("invalid_input",t.val,query(many(1),"あ"*size))
    def test_larger_queries_and_real_limits(self):
        with scope():
            for size in (500,501,709,4000,25000):
                v=t.val(query(many(1),"あ"*size))
                self.assertEqual(size,len(v["header"]["news"]["coverage"]["general"]["x"]["query"]))
            self.err("size",t.val,query(many(1),"あ"*40000))
    def test_query_controls_and_empty(self):
        with scope():
            for bad in ("x"*709+"\u202e","x"*709+"\n","x"*709+"\0"):
                self.err("invalid_text",t.val,query(many(1),bad))
            self.err("invalid_input",t.val,query(many(1),""))
            h=many(1);h["news"]["coverage"]["general"]["x"].update(status="unavailable",method="none",query="",n_checked=0)
            t.val(h)
    def test_article_boundary_old_vs_new(self):
        for cutoff in (None,V21):
            with p.source_policy(cutoff):
                t.val(many(20));self.err("item_limit",t.val,many(21))
        with scope():
            for n in (0,20,21,80,150):
                h=many(n);self.assertEqual(n,len(t.val(h)["header"]["news"]["items"]))
    def test_aggregate_complexity_remains(self):
        with scope():
            # Independent structural node bound, not item count.
            h=many(150)
            for i in h["news"]["items"]:
                base=i["original_sources"][0]
                i["original_sources"]=[dict(base,url=base["url"]+"/"+str(k)) for k in range(5)]
            # The JSON header may exceed bytes first; tiny metadata isolates depth/node check.
            self.err("complexity",p.parse,b"["+b"0,"*4000+b"0]")
            with self.assertRaises(p.IntakeError) as e:t.val(h)
            self.assertIn(e.exception.code,("size","complexity"))
            self.err("size",t.val,many(1),body="x"*65537)
    def test_duplicate_and_source_integrity_unchanged(self):
        with scope():
            h=many(21);h["news"]["items"][-1]["item_id"]=h["news"]["items"][0]["item_id"]
            self.err("duplicate_item",t.val,h)
            h=many(21);a=h["news"]["items"][-1]["original_sources"];a.append(copy.deepcopy(a[0]))
            self.err("duplicate_source",t.val,h)
            h=many(21);h["news"]["items"][-1]["original_sources"][0]["source_role"]="unknown"
            self.err("evidence_conflict",t.val,h)
    def test_source_policy_count_diagnostics_remain(self):
        h=many(21);h["news"]["coverage"]["general"]["official_web"]["n_checked"]=0
        h["news"]["items"][-1]["original_sources"]=copy.deepcopy(h["news"]["items"][0]["original_sources"])
        with scope():
            v=t.val(h);x=p.source_count_diagnostics(v)
            self.assertEqual("v2.2",x["validation_policy"])
            self.assertEqual(20,x["axes"]["general"]["official_web"]["unique_citations"])
            self.assertEqual(21,x["axes"]["general"]["official_web"]["citation_references"])
            self.assertFalse(x["source_retrieval_proven_by_counts"])
    def test_creation_time_historical_never_relaxed(self):
        h=query(many(21),"x"*709)
        with p.source_policy(V21,capacity_effective_at=FUTURE):
            self.err("invalid_input",t.val,h,historical=True)
        with p.source_policy(V21,capacity_effective_at=V22):
            self.assertEqual("v2.2",p.source_policy_for(p.utc(V22)))
            self.assertEqual("v2.1",p.source_policy_for(p.utc(V21)))
            self.assertEqual("v2",p.source_policy_for(p.utc("2026-12-30T22:28:59Z")))
        self.assertEqual("v2",p.source_policy_for(p.utc(V22)))
    def test_cutoff_must_follow_v21(self):
        for old,new in ((None,V22),(V22,V22),(V22,V21)):
            with self.assertRaises(p.IntakeError):
                with p.source_policy(old,capacity_effective_at=new):pass
    def test_decision_claim_ack_all_items(self):
        with scope():
            v=t.val(many(80));ids=[i["item_id"] for i in v["header"]["news"]["items"]]
            dec=p.make_decision(v,"report","new_relevant","confirmed","2026-12-30T22:40:00Z",selected_item_ids=ids)
            claim=p.make_claim(v,dec,t.ATT,"2026-12-30T22:41:00Z")
            ack=p.make_ack(v,dec,claim,"2026-12-30T22:42:00Z")
            self.assertEqual("already_acknowledged",p.intake_decision(v,now=t.NOW,decision=dec,claim=claim,ack=ack))
            for invalid in (ids+[ids[0]],ids[:-1]+[t.ITEM2]):
                self.err("invalid_decision",p.make_decision,v,"report","new_relevant","confirmed","2026-12-30T22:40:00Z",selected_item_ids=invalid)
    def test_daily_ready_all_items(self):
        with scope():
            v=t.val(many(80));ids=[i["item_id"] for i in v["header"]["news"]["items"]]
            kw=dict(day="2026-12-31",completed_at="2026-12-30T22:55:00Z",validator_ref="a"*40,
                    receipt_health="confirmed",cutoff_jst="08:30")
            ready=d.ready_record(v,selected_item_ids=ids,**kw)
            self.assertEqual(ids,[i["item_id"] for i in ready["selected_items"]])
            for bad in (ids+[ids[0]],ids[:-1]+[t.ITEM2]):
                self.err("selected_items",d.ready_record,v,selected_item_ids=bad,**kw)
    def test_prior_ledger_201_plus_exact(self):
        entries=[{"item_id":ident(1000+i),"source_urls":["https://example.com/prev/"+str(i)]} for i in range(250)]
        self.err("published_items",d.published_keys,entries)
        ids,sources=d.published_keys(entries,expanded=True)
        self.assertEqual(250,len(ids));self.assertEqual(250,len(sources))
        self.assertIn(ident(1249),ids)
        # Byte ceiling rejects, never silently discards late entries.
        entries=[{"item_id":ident(i),"source_urls":["https://example.com/"+"x"*2000]} for i in range(600)]
        self.err("published_items_size",d.published_keys,entries,expanded=True)
    def evening(self):
        h=many(40,"evening")
        m=t.metadata(h,"2026-12-31T08:16:00Z")
        v=t.val(h,m=m,now=p.utc("2026-12-31T09:00:00Z"))
        kw=dict(day="2026-12-31",completed_at="2026-12-31T08:40:00Z",validator_ref="a"*40,receipt_health="confirmed",
                selected_item_ids=[i["item_id"] for i in h["news"]["items"]])
        return v,kw
    def test_evening_shared_source_requires_exact_review(self):
        with scope():
            v,kw=self.evening()
            entries=[{"item_id":ident(1000+i),"source_urls":["https://example.com/prev/"+str(i)]} for i in range(249)]
            # The matching source is intentionally last, after the old cap.
            entries.append({"item_id":ident(9999),"source_urls":["https://example.com/topic/39"]})
            self.err("evening_duplicate",d.evening_ready_record,v,earlier_published_items=entries,**kw)
            ready=d.evening_ready_record(v,earlier_published_items=entries,shared_source_reviewed_item_ids=[ident(39)],**kw)
            self.assertEqual(40,len(ready["selected_items"]))
            self.assertEqual([ident(39)],ready["shared_source_reviewed_item_ids"])
            self.err("shared_source_review",d.evening_ready_record,v,earlier_published_items=entries,
                     shared_source_reviewed_item_ids=[ident(39),ident(38)],**kw)
            entries[-1]["item_id"]=ident(39)
            self.err("evening_duplicate",d.evening_ready_record,v,earlier_published_items=entries,
                     shared_source_reviewed_item_ids=[ident(39)],**kw)
    def test_cli_policy_not_json_selected(self):
        h=query(many(21),"x"*709)
        rc,x=execute("validate",h,flags=("--v21-effective-at",V21),v22_effective_at=V22)
        self.assertEqual((2,"invalid_input"),(rc,x["error"]))
        rc,x=execute("source_diagnostics",h)
        self.assertEqual(0,rc,x);self.assertEqual("v2.2",x["result"]["validation_policy"])
    def test_cli_ready_and_receipt_large(self):
        h=many(40);ids=[i["item_id"] for i in h["news"]["items"]]
        rc,x=execute("daily_ready",h,edition_date="2026-12-31",completed_at="2026-12-30T22:55:00Z",
                     validator_ref="a"*40,selected_item_ids=ids,receipt_health="confirmed",cutoff_jst="08:30")
        self.assertEqual(0,rc,x);self.assertEqual(40,len(x["result"]["selected_items"]))
        rc,x=execute("plan_decision",h,action="report",reason="new_relevant",verification="confirmed",
                     selected_item_ids=ids,at="2026-12-30T23:00:00Z")
        self.assertEqual(0,rc,x);self.assertEqual(ids,x["result"]["receipt"]["selected_item_ids"])
    def test_production_0700_cutoff_not_changed(self):
        h=many(40)
        h["created_at"]="2026-12-30T21:30:00Z"
        for ac in h["news"]["coverage"].values():
            for provider in ("official_web","x"):ac[provider]["checked_at"]="2026-12-30T21:20:00Z"
        with p.source_policy("2026-12-30T21:29:00Z",capacity_effective_at="2026-12-30T21:30:00Z"):
            v=t.val(h,m=t.metadata(h,"2026-12-30T21:31:00Z"))
            kw=dict(day="2026-12-31",validator_ref="a"*40,receipt_health="confirmed",cutoff_jst="07:00",
                    selected_item_ids=[i["item_id"] for i in h["news"]["items"]])
            ready=d.ready_record(v,completed_at="2026-12-30T22:00:00Z",**kw)
            self.assertEqual(40,len(ready["selected_items"]))
            self.err("daily_cutoff",d.ready_record,v,completed_at="2026-12-30T22:00:01Z",**kw)
    def test_identity_and_letter_preserved(self):
        old=t.val();letter=t.val(t.fixture("letter"))
        with scope():
            self.assertEqual(old,t.val());self.assertEqual(letter,t.val(t.fixture("letter")))
            self.assertEqual(p.identity(old),p.identity(t.val()))

if __name__=="__main__":unittest.main()
