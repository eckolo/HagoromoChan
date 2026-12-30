import unittest,subprocess,sys,json,hashlib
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
    def test_observed_markdown_fetch_329_to_330(self):
        # Actual initial synthetic test letter shape and metadata; no live I/O.
        h={"schema_version":2,"post_id":"3174af8f-1889-4c6b-ad6a-40bc05826463","revision":1,
           "supersedes":None,"kind":"letter","sender":"hagoromo","recipient":"fumibato",
           "created_at":"2026-12-30T16:30:28Z","window":None,"reply_to":None,"news":None}
        body="新聞ポスト受領確認。返信試験です。"
        raw=p.MARKER+"\n```json\n"+json.dumps(h,ensure_ascii=False,separators=(",",":"))+"\n```\n\n"+body
        self.assertEqual(329,len(raw.encode()))
        self.assertEqual("c53fe015103a0475dd2b45dc28898e98e1a31dbabd1ee913e1796e5950678d41",hashlib.sha256(raw.encode()).hexdigest())
        s=b.snap("fumibato","inbox",p.inbox_path("fumibato","letter",h["post_id"],1).split("/")[-1],raw,"id:VsVuJOM-0QMAAAAAAA68ng")
        s["before"]["file"].update(rev="663dc6d69b43712d78594",server_modified="2026-12-30T16:30:39Z")
        s["fetch"]["text"]=raw+"\n"
        self.assertEqual(330,len(s["fetch"]["text"].encode()))
        rc,r=self.cli("validate",role="fumibato",now="2026-12-30T16:31:00Z",post=s)
        self.assertEqual(0,rc,r)
        self.assertEqual(body,r["result"]["body"])
        self.assertEqual("e8eec96f210fc309da538953e9ab906336405995d332b6c99df6595ef7e760f3",r["result"]["content_sha256"])
        s["fetch"]["text"]=raw
        rc,r2=self.cli("validate",role="fumibato",now="2026-12-30T16:31:00Z",post=s)
        self.assertEqual(0,rc,r2);self.assertEqual(r,r2)
        # A same-byte-size body mutation is not proof of authenticity: it
        # yields a different digest; the known original digest must match.
        s["fetch"]["text"]=raw.replace("確認","確証")+"\n"
        rc,r3=self.cli("validate",role="fumibato",now="2026-12-30T16:31:00Z",post=s)
        self.assertEqual(0,rc,r3);self.assertNotEqual(r["result"]["content_sha256"],r3["result"]["content_sha256"])
    def test_stale_and_wrong_role(self):
        rc,r=self.cli("assess",now="2027-01-01T23:00:00Z",historical=True)
        self.assertEqual((0,{"ok":True,"result":{"state":"observe_only"}}),(rc,r))
        rc,r=self.cli("validate",role="fumibato")
        self.assertEqual(2,rc)
if __name__=="__main__": unittest.main()
