import unittest,subprocess,sys,json
import post_core as p
import test_post_core as t
import connector_v2 as c
import test_connector_v2 as b
def post(h,body=t.BODY,*,fid="id:fixture",modified="2026-12-30T22:31:00Z"):
    path=p.inbox_path(h["recipient"],h["kind"],h["post_id"],h["revision"])
    return b.snap(h["recipient"],"inbox",path.split("/")[-1],t.encode(h,body).decode(),fid)
def receipt(obj,path,fid):
    role=path.split("/posts/")[1].split("/")[0]
    return b.snap(role,"receipts",path.split("/")[-1],json.dumps(obj,ensure_ascii=False),fid)
class Entry(unittest.TestCase):
    def cli(self,op,**kwargs):
        q={"op":op,"role":"hagoromo","now":"2026-12-30T23:30:00Z","post":post(t.fixture()),**kwargs}
        r=subprocess.run([sys.executable,"run_post.py"],input=json.dumps(q),text=True,capture_output=True)
        return r.returncode,json.loads(r.stdout)
    def test_report_lifecycle(self):
        rc,d=self.cli("plan_decision",action="report",reason="new_relevant",verification="confirmed",selected_item_ids=[t.ITEM],at="2026-12-30T23:00:00Z")
        self.assertEqual(0,rc,d);d=d["result"];ds=receipt(d["receipt"],d["path"],"id:decision")
        rc,a=self.cli("plan_claim",decision=ds,attempt_id=t.ATT,at="2026-12-30T23:01:00Z")
        self.assertEqual(0,rc,a);a=a["result"];cs=receipt(a["receipt"],a["path"],"id:claim")
        rc,r=self.cli("assess",decision=ds,claim=cs,fresh_claim_verified=True,local_attempt_id=t.ATT)
        self.assertEqual((0,{"ok":True,"result":{"state":"observe_only"}}),(rc,r))
        rc,a=self.cli("plan_ack",decision=ds,claim=cs,at="2026-12-30T23:02:00Z")
        self.assertEqual(0,rc,a);a=a["result"];ack=receipt(a["receipt"],a["path"],"id:ack")
        rc,r=self.cli("assess",decision=ds,claim=cs,ack=ack)
        self.assertEqual("already_acknowledged",r["result"]["state"])
    def test_letter_pair(self):
        h=t.fixture("letter")
        h["sender"]="hagoromo";h["recipient"]="fumibato"
        s=post(h,"新聞ポスト受領確認。返信試験です。")
        rc,d=self.cli("plan_decision",role="fumibato",post=s,action="letter_received",reason="received",verification="not_done",at="2026-12-30T23:00:00Z")
        self.assertEqual(0,rc,d);d=d["result"];ds=receipt(d["receipt"],d["path"],"id:letter_decision")
        rc,a=self.cli("plan_ack",role="fumibato",post=s,decision=ds,at="2026-12-30T23:01:00Z")
        self.assertEqual(0,rc,a);self.assertEqual("received_no_send",a["result"]["receipt"]["result"])
        reply=t.fixture("letter");reply["post_id"]=t.ID2;reply["reply_to"]={"post_id":t.ID,"revision":1}
        rs=post(reply,"新聞ポスト受領確認。返信試験への返書です。",fid="id:reply")
        rc,r=self.cli("assess",post=rs,reply_target=s)
        self.assertEqual(0,rc,r);self.assertEqual("prepare_decision",r["result"]["state"])
        rc,r=self.cli("assess",post=rs)
        self.assertEqual(2,rc);self.assertEqual("reply_missing",r["error"])
    def test_stale_and_wrong_role(self):
        rc,r=self.cli("assess",now="2027-01-01T23:00:00Z",historical=True)
        self.assertEqual((0,{"ok":True,"result":{"state":"observe_only"}}),(rc,r))
        rc,r=self.cli("validate",role="fumibato")
        self.assertEqual(2,rc)
if __name__=="__main__": unittest.main()
