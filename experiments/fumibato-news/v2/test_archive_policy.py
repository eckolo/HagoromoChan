"""Offline full CLI regressions for archive, letter, and edition boundaries."""
import copy
import datetime as dt
import hashlib
import json
import unittest
import post_core as p
import connector_v2 as c
import archive_policy as a
import letter_policy as l
import daily_bridge as d
import test_post_core as t
import test_connector_v2 as b
import test_run_post as r

ROLE="hagoromo"
NOW="2026-12-30T23:30:00Z"
AT="2026-12-30T22:50:00Z"
LATER="2026-12-31T01:00:00Z"
LABELS="種別：質問\n返信：要返信\n回答期限：なし\n\n公開情報の出典を確認できますか。"

def path(s):return s["before"]["file"]["path_display"]
def observed(path,state="absent_verified",snapshot=None):
    ans={"path":path,"state":state}
    if state=="snapshot":ans["snapshot"]=snapshot
    return ans
def move_fixture(s,box,rev="fedcba123456",modified="2026-12-31T00:00:00Z"):
    ans=copy.deepcopy(s);m=ans["before"]["file"];role=ROLE
    m.update(path_display=c.folder(role,box)+"/"+m["name"],rev=rev,server_modified=modified)
    ans["fetch"]["metadata"]["path_display"]=m["path_display"]
    return ans
def rec_snapshot(plan,*,modified="2026-12-30T22:51:00Z",lf=True):
    rec=plan["receipt"];role=rec["recipient"]
    snap=b.snap(role,"receipts",plan["path"].rsplit("/",1)[-1],
                json.dumps(rec,ensure_ascii=False,separators=(",",":")),"id:receipt")
    snap["before"]["file"]["server_modified"]=modified
    if lf:snap["fetch"]["text"]+="\n"
    return snap
def looked(role,rid,*,box=None,snapshot=None,missing_state="absent_verified"):
    recipient="fumibato" if role==ROLE else ROLE
    return {k:observed(a.path_for(recipient,"letter",rid,1,k),"snapshot" if k==box else missing_state,snapshot if k==box else None) for k in ("inbox","received","rejected")}

class ArchiveCLI(unittest.TestCase):
    def setUp(self):
        self.e=r.Entry();self.s=r.post(t.fixture())
        self.plan=self.good("archive_receive_record",post=self.s,at=AT)
        self.rs=rec_snapshot(self.plan)
        self.dest=a.path_for(ROLE,"morning",t.ID,1,"received")
    def good(self,op,**kwargs):
        rc,q=self.e.cli(op,**kwargs);self.assertEqual(0,rc,q);return q["result"]
    def bad(self,op,code=None,**kwargs):
        rc,q=self.e.cli(op,**kwargs);self.assertEqual(2,rc,q)
        if code is not None:self.assertEqual(code,q["error"])
    def plan_move(self,**kw):
        return self.good("archive_plan",**({"post":self.s,"archive_record":self.rs,
             "destination":observed(self.dest),"attempt":"known_none"}|kw))
    def test_receipt_distinct_and_fence(self):
        x=self.plan["receipt"]
        self.assertEqual(("received","canonical_post","validated"),(x["state"],x["digest_kind"],x["reason"]))
        self.assertNotIn("action",x)
        u={"status":"completed","file":{"object_type":"file","file_id":"id:receipt","path_display":self.plan["path"]}}
        raw=json.dumps(x,ensure_ascii=False,separators=(",",":")).encode()
        self.assertEqual("fresh_receipt_confirmed",c.fresh_receipt_fence(self.plan["path"],raw,u,self.rs,role=ROLE,current_attempt=True)["state"])
        self.assertEqual("prepare_once",self.plan_move()["state"])
    def test_attempt_or_uncertain_destination_never_repeat(self):
        for attempt in ("prepared","attempted","unknown","confirmed","unavailable"):
            self.assertEqual("observe_only",self.plan_move(attempt=attempt)["state"])
        for state in ("unknown","conflict"):
            self.assertEqual("observe_only",self.plan_move(destination=observed(self.dest,state))["state"])
        dst=move_fixture(self.s,"received",modified="2026-12-30T23:01:00Z")
        self.assertEqual("observe_only",self.plan_move(destination=observed(self.dest,"snapshot",dst))["state"])
    def test_wrong_role_wrong_path_and_changed_source(self):
        self.bad("archive_plan","scope",role="fumibato",post=self.s,archive_record=self.rs,destination=observed(self.dest),attempt="known_none")
        self.bad("archive_plan","archive_observation",post=self.s,archive_record=self.rs,destination=observed(self.dest+"/else"),attempt="known_none")
        wrong=copy.deepcopy(self.s);wrong["before"]["file"]["rev"]="123456abcdef"
        self.bad("archive_plan","archive_source_changed",post=wrong,archive_record=self.rs,destination=observed(self.dest),attempt="known_none")
        body=copy.deepcopy(self.s);body["fetch"]["text"]=body["fetch"]["text"].replace("合成","架空")
        self.bad("archive_plan","archive_digest",post=body,archive_record=self.rs,destination=observed(self.dest),attempt="known_none")
    def test_receipt_time_and_record_path(self):
        stale=rec_snapshot(self.plan,modified="2026-12-30T22:30:00Z")
        self.bad("archive_plan","archive_time",post=self.s,archive_record=stale,destination=observed(self.dest),attempt="known_none")
        bad=copy.deepcopy(self.plan);bad["receipt"]["source"]["path"]+=".old"
        self.bad("archive_plan","scope",post=self.s,archive_record=rec_snapshot(bad),destination=observed(self.dest),attempt="known_none")
    def test_reconcile_and_archive_read_keeps_identity(self):
        dst=move_fixture(self.s,"received")
        out=self.good("archive_reconcile",archive_record=self.rs,source=observed(path(self.s)),destination=observed(self.dest,"snapshot",dst),now=LATER)
        self.assertEqual("move_confirmed",out["state"])
        self.assertNotEqual(out["source"]["rev"],out["current_source"]["rev"])
        v=self.good("validate",box="received",post=dst,receive_record=self.rs,now=LATER,historical=True)
        orig=self.good("validate",post=self.s)
        self.assertEqual(p.identity(orig),p.identity(v))
        self.assertEqual(self.dest,v["current_source"]["path"])
        self.bad("validate","scope",post=dst,now=LATER)
        self.bad("archive_receive_record","archive_role",post=dst,receive_record=self.rs,at="2026-12-31T00:30:00Z",now=LATER)
    def test_reconcile_never_guess(self):
        out=self.good("archive_reconcile",archive_record=self.rs,source=observed(path(self.s),"snapshot",self.s),destination=observed(self.dest))
        self.assertEqual("still_inbox_observe_only",out["state"])
        self.assertEqual("observe_only",self.good("archive_reconcile",archive_record=self.rs,source=observed(path(self.s),"unknown"),destination=observed(self.dest))["state"])
        dst=move_fixture(self.s,"received")
        self.assertEqual("conflict",self.good("archive_reconcile",archive_record=self.rs,source=observed(path(self.s),"snapshot",self.s),destination=observed(self.dest,"snapshot",dst),now=LATER)["state"])
        lost=copy.deepcopy(dst);lost["before"]["file"]["id"]="id:other";lost["fetch"]["id"]="id:other"
        self.bad("archive_reconcile","archive_identity",archive_record=self.rs,source=observed(path(self.s)),destination=observed(self.dest,"snapshot",lost),now=LATER)
        altered=copy.deepcopy(dst);altered["fetch"]["text"]=altered["fetch"]["text"].replace("合成","架空")
        self.bad("archive_reconcile","archive_digest",archive_record=self.rs,source=observed(path(self.s)),destination=observed(self.dest,"snapshot",altered),now=LATER)
    def test_correction_uses_old_identity_after_move(self):
        dst=move_fixture(self.s,"received")
        v=self.good("validate",post=dst,receive_record=self.rs,now=LATER,historical=True)
        h=t.fixture();h["revision"]=2;h["supersedes"]={"revision":1,"file_id":v["source"]["file_id"],"rev":v["source"]["rev"],"content_sha256":v["content_sha256"]}
        newer=r.post(h,fid="id:revision2")
        out=self.good("archive_receive_record",post=newer,at=AT,previous=dst,previous_receive_record=self.rs,now=LATER)
        self.assertEqual(2,out["receipt"]["revision"])
        h["supersedes"]["rev"]=v["current_source"]["rev"]
        self.bad("archive_receive_record","correction",post=r.post(h,fid="id:revision2"),at=AT,previous=dst,previous_receive_record=self.rs,now=LATER)
    def test_rejected_only_objective_invalid(self):
        s=b.snap(ROLE,"inbox",path(self.s).rsplit("/",1)[-1],"not a V2 file","id:invalid")
        rec=self.good("archive_reject_record",post=s,at=AT)
        self.assertEqual("invalid_markdown",rec["receipt"]["reason"])
        self.assertEqual("normalized_extraction_sha256",rec["receipt"]["digest_kind"])
        self.assertEqual(hashlib.sha256(b"not a V2 file").hexdigest(),rec["receipt"]["digest"])
        self.assertNotIn("body",rec["receipt"])
        rs=rec_snapshot(rec);dest=a.path_for(ROLE,"morning",t.ID,1,"rejected")
        self.assertEqual("prepare_once",self.good("archive_plan",post=s,archive_record=rs,destination=observed(dest),attempt="known_none")["state"])
        dst=move_fixture(s,"rejected")
        self.assertEqual("move_confirmed",self.good("archive_reconcile",archive_record=rs,source=observed(path(s)),destination=observed(dest,"snapshot",dst),now=LATER)["state"])
        self.bad("validate","archive_state",post=dst,receive_record=rs,now=LATER)
        self.bad("archive_reject_record","not_objectively_invalid",post=self.s,at=AT)
        broken=copy.deepcopy(s);broken["fetch"]["text"]="short"
        self.bad("archive_reject_record","extraction_size",post=broken,at=AT)
        future=r.post(t.fixture())
        self.bad("archive_reject_record","not_objectively_invalid",post=future,at="2026-12-30T22:20:00Z",now="2026-12-30T22:20:00Z")
    def test_missing_extra_relation_not_rejected(self):
        h=t.fixture("extra");h["window"]={"start":"2026-12-30T15:00:00Z","end":"2026-12-30T22:00:00Z"}
        h["news"]["items"][0]["original_sources"][0]["published_at"]="2026-12-30T21:00:00Z"
        self.bad("archive_reject_record","not_objectively_invalid",post=r.post(h),at=AT)
    def test_expired_valid_letter_archivable_not_action(self):
        h=t.fixture("letter");s=r.post(h,LABELS)
        # eight days after creation; historical capture and receipt permitted.
        later="2027-01-08T22:31:00Z"
        out=self.good("archive_receive_record",post=s,now=later,at="2027-01-08T22:30:59Z")
        self.assertEqual("received",out["receipt"]["state"])
        self.bad("validate","stale",post=s,now=later)
        v=self.good("validate",post=s,now=later,historical=True)
        self.assertTrue(v["historical"])
    def test_sender_observes_all_exact_boxes(self):
        rid=l.initiative_id(ROLE,"newspaper_quality","a"*64)
        obs=looked(ROLE,rid)
        self.assertEqual("absent_verified",self.good("outbound_lookup",kind="letter",post_id=rid,revision=1,observations=obs)["observation"])
        obs["received"]["state"]="unknown"
        self.assertEqual("unknown",self.good("outbound_lookup",kind="letter",post_id=rid,revision=1,observations=obs)["observation"])
        name=a.path_for("fumibato","letter",rid,1,"received").rsplit("/",1)[-1]
        snap=b.snap("fumibato","received",name,"occupied","id:existing")
        obs=looked(ROLE,rid,box="received",snapshot=snap)
        self.assertEqual("exists",self.good("outbound_lookup",kind="letter",post_id=rid,revision=1,observations=obs)["observation"])
        self.assertEqual("observe_only",self.good("letter_initiative_plan",purpose="newspaper_quality",purpose_key="a"*64,production_enabled=True,within_scope=True,meaningful=True,observation="absent_verified",ledger="known_none",outbound_observations=obs)["state"])
        obs["rejected"]["path"]=obs["received"]["path"]
        self.bad("outbound_lookup","archive_observation",kind="letter",post_id=rid,revision=1,observations=obs)
    def test_formal_letter_planner_requires_three_lookup_paths(self):
        h=t.fixture("letter");s=r.post(h,LABELS)
        base={"purpose":"newspaper_quality","production_enabled":True,"within_scope":True,"meaningful":True,"observation":"absent_verified","ledger":"known_none","require_labels":True,"require_lookup":True}
        held=self.good("letter_reply_plan",post=s,**base)
        self.assertEqual("observe_only",held["state"])
        self.assertEqual({"inbox","received","rejected"},set(held["lookup_paths"]))
        obs={k:observed(v) for k,v in held["lookup_paths"].items()}
        actual=self.good("letter_reply_plan",post=s,**(base|{"outbound_observations":obs}))
        self.assertEqual("prepare_once",actual["state"])
        self.assertEqual(held["post_id"],actual["post_id"])
        ib={k:v for k,v in base.items() if k!="require_labels"}|{"purpose_key":"a"*64}
        self.assertEqual("observe_only",self.good("letter_initiative_plan",**ib)["state"])
    def test_letter_labels_deadline_and_seven_days(self):
        h=t.fixture("letter");s=r.post(h,LABELS)
        base={"purpose":"newspaper_quality","production_enabled":True,"within_scope":True,"meaningful":True,"observation":"absent_verified","ledger":"known_none","require_labels":True}
        out=self.good("letter_reply_plan",post=s,now="2027-01-06T22:30:00Z",**base)
        self.assertEqual("prepare_once",out["state"])
        self.bad("letter_reply_plan","stale",post=s,now="2027-01-06T22:30:01Z",**base)
        for body,state in (("ordinary legacy","hold_labels"),(LABELS.replace("要返信","返信不要"),"no_reply"),
                           (LABELS.replace("質問","回答"),"no_reply"),(LABELS.replace("なし","2026-12-30T23:00:00Z"),"hold_expired"),(LABELS.replace("なし","nonsense"),"hold_labels")):
            self.assertEqual(state,self.good("letter_reply_plan",post=r.post(h,body),**base)["state"])

class EditionCLI(unittest.TestCase):
    def test_morning_cutoff_configurable_legacy(self):
        e=r.Entry();h=t.fixture()
        # Build real timestamps before 07:00 JST, legacy fixture after 07:00.
        h["created_at"]="2026-12-30T21:15:00Z"
        for axis in h["news"]["coverage"].values():
            for provider in ("official_web","x"):axis[provider]["checked_at"]="2026-12-30T21:10:00Z"
        s=r.post(h);s["before"]["file"]["server_modified"]="2026-12-30T21:16:00Z"
        base={"edition_date":"2026-12-31","completed_at":"2026-12-30T21:30:00Z","validator_ref":"a"*40,"selected_item_ids":[t.ITEM],"receipt_health":"unknown","cutoff_jst":"07:00","post":s}
        rc,res=e.cli("daily_ready",**base);self.assertEqual(0,rc,res)
        rec=res["result"]
        rc,res=e.cli("daily_status",edition_date="2026-12-31",ready_record=rec,source_observation="ready",cutoff_jst="07:00");self.assertEqual(0,rc,res);self.assertTrue(res["result"]["include_news"])
        rc,res=e.cli("daily_ready",**(base|{"completed_at":"2026-12-30T22:00:01Z"}));self.assertEqual((2,"daily_cutoff"),(rc,res["error"]))
        rc,res=e.cli("daily_ready",**(base|{"completed_at":"2026-12-30T22:00:01Z","cutoff_jst":"08:30"}));self.assertEqual(0,rc,res)
    def evening(self):
        h=t.fixture("evening");h["created_at"]="2026-12-31T08:15:00Z"
        h["window"]={"start":"2026-12-30T15:00:00Z","end":"2026-12-31T08:00:00Z"}
        for axis in h["news"]["coverage"].values():
            for provider in ("official_web","x"):axis[provider]["checked_at"]="2026-12-31T08:10:00Z"
        h["news"]["items"][0]["original_sources"][0]["published_at"]="2026-12-31T07:00:00Z"
        s=r.post(h);s["before"]["file"]["server_modified"]="2026-12-31T08:16:00Z"
        return s
    def test_evening_window_dedup_and_cutoff(self):
        e=r.Entry();s=self.evening()
        base={"post":s,"now":"2026-12-31T09:00:00Z","edition_date":"2026-12-31","completed_at":"2026-12-31T08:40:00Z","validator_ref":"a"*40,"selected_item_ids":[t.ITEM],"receipt_health":"not_attempted","earlier_published_items":[]}
        rc,res=e.cli("evening_ready",**base);self.assertEqual(0,rc,res);rec=res["result"]
        self.assertEqual("verified_evening_ready",rec["state"])
        rc,res=e.cli("evening_status",edition_date="2026-12-31",ready_record=rec,source_observation="ready",now=base["now"]);self.assertEqual(0,rc,res);self.assertTrue(res["result"]["include_news"]);self.assertFalse(res["result"]["evening_should_wait"])
        for prior in ([{"item_id":t.ITEM,"source_urls":["https://example.com/other"]}],
                      [{"item_id":t.ITEM2,"source_urls":["https://example.com/synthetic"]}]):
            rc,res=e.cli("evening_ready",**(base|{"earlier_published_items":prior}));self.assertEqual((2,"evening_duplicate"),(rc,res["error"]))
        rc,res=e.cli("evening_ready",**(base|{"completed_at":"2026-12-31T09:00:01Z","now":"2026-12-31T09:01:00Z"}));self.assertEqual((2,"daily_cutoff"),(rc,res["error"]))
        rc,res=e.cli("evening_ready",**(base|{"now":"2026-12-31T08:39:59Z"}));self.assertEqual((2,"future_completion"),(rc,res["error"]))
        wrong=copy.deepcopy(s);raw=wrong["fetch"]["text"].replace("2026-12-31T08:00:00Z","2026-12-31T07:59:00Z");wrong["fetch"]["text"]=raw
        rc,res=e.cli("evening_ready",**(base|{"post":wrong}));self.assertEqual((2,"daily_issue_mismatch"),(rc,res["error"]))
    def test_archive_reference_is_current_in_ready(self):
        e=r.Entry();s=self.evening();now="2026-12-31T09:00:00Z"
        rc,res=e.cli("archive_receive_record",post=s,at="2026-12-31T08:20:00Z",now=now)
        self.assertEqual(0,rc,res);rs=rec_snapshot(res["result"],modified="2026-12-31T08:21:00Z")
        dst=move_fixture(s,"received",modified="2026-12-31T08:25:00Z")
        rc,res=e.cli("evening_ready",post=dst,receive_record=rs,now=now,edition_date="2026-12-31",completed_at="2026-12-31T08:40:00Z",validator_ref="a"*40,selected_item_ids=[t.ITEM],receipt_health="confirmed",earlier_published_items=[])
        self.assertEqual(0,rc,res);rec=res["result"]
        self.assertEqual(path(s),rec["source"]["path"]);self.assertEqual(path(dst),rec["original_reference"]["path"])

if __name__=="__main__":unittest.main()
