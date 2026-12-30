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
    def test_report_receipts_compact_extract_lf(self):
        def compact(obj,path,fid):
            role=path.split("/posts/")[1].split("/")[0]
            s=b.snap(role,"receipts",path.split("/")[-1],json.dumps(obj,separators=(",",":"),ensure_ascii=False),fid)
            s["fetch"]["text"]+="\n"
            return s
        rc,d=self.cli("plan_decision",action="report",reason="new_relevant",verification="confirmed",selected_item_ids=[t.ITEM],at="2026-12-30T23:00:00Z")
        self.assertEqual(0,rc,d);d=d["result"];ds=compact(d["receipt"],d["path"],"id:decision")
        rc,a=self.cli("plan_claim",decision=ds,attempt_id=t.ATT,at="2026-12-30T23:01:00Z")
        self.assertEqual(0,rc,a);a=a["result"];cs=compact(a["receipt"],a["path"],"id:claim")
        rc,r=self.cli("assess",decision=ds,claim=cs,fresh_claim_verified=True,local_attempt_id=t.ATT)
        self.assertEqual((0,{"ok":True,"result":{"state":"observe_only"}}),(rc,r))
        rc,a=self.cli("plan_ack",decision=ds,claim=cs,at="2026-12-30T23:02:00Z")
        self.assertEqual(0,rc,a);a=a["result"];ack=compact(a["receipt"],a["path"],"id:ack")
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
    def test_unavailable_exact_empty_query_only(self):
        h=t.fixture()
        for axis in ("general","interests"):
            h["news"]["coverage"][axis]["official_web"].update(status="unavailable",method="none",query="",n_checked=0)
        h["news"]["coverage"]["interests"].update(outcome="unavailable",omitted_count=None)
        h["news"]["items"][0]["original_sources"][0]["url"]="https://x.com/example/status/123"
        rc,r=self.cli("validate",post=post(h))
        self.assertEqual(0,rc,r)
        for changes in (dict(status="partial",method="indexed"),dict(status="complete",method="direct"),
                        dict(n_checked=1),dict(method="direct"),dict(query=" "),dict(query=None),
                        dict(query=False),dict(n_checked=False),dict(query="\u202e")):
            import copy
            bad=copy.deepcopy(h)
            bad["news"]["coverage"]["general"]["official_web"].update(changes)
            rc,r=self.cli("validate",post=post(bad))
            self.assertEqual(2,rc,(changes,r))

    def test_observed_receipt_roundtrip_extract_lf(self):
        # Fixed observed metadata/fields copied from the initial trial record.
        # Offline fixture only: never alters the existing post or receipt.
        def exact(h,body,fid,rev,modified):
            raw=p.MARKER+"\n```json\n"+json.dumps(h,ensure_ascii=False,separators=(",",":"))+"\n```\n\n"+body
            ss=b.snap(h["recipient"],"inbox",p.inbox_path(h["recipient"],"letter",h["post_id"],1).split("/")[-1],raw,fid)
            ss["before"]["file"].update(rev=rev,server_modified=modified)
            ss["fetch"]["text"]=raw+"\n"
            return ss
        orig=t.fixture("letter")
        orig.update(post_id="3174af8f-1889-4c6b-ad6a-40bc05826463",sender="hagoromo",recipient="fumibato",created_at="2026-12-30T16:30:28Z")
        os=exact(orig,"新聞ポスト受領確認。返信試験です。","id:VsVuJOM-0QMAAAAAAA68ng","663dc6d69b43712d78594","2026-12-30T16:30:39Z")
        rep=t.fixture("letter")
        rep.update(post_id="b96b5e55-5d22-4bc9-855c-53e8e93d257e",created_at="2026-12-30T22:35:05Z",reply_to={"post_id":orig["post_id"],"revision":1})
        rs=exact(rep,"新聞ポスト受領確認。返信試験への返書です。\n","id:VsVuJOM-0QMAAAAAAA68oQ","663e184cc738012d78594","2026-12-30T22:35:07Z")
        self.assertEqual(329,os["before"]["file"]["size"])
        self.assertEqual(401,rs["before"]["file"]["size"])
        now="2026-12-30T23:10:00Z"
        ov=self.cli("validate",role="fumibato",post=os,now=now)[1]["result"]
        rv=self.cli("validate",post=rs,now=now)[1]["result"]
        self.assertEqual("e8eec96f210fc309da538953e9ab906336405995d332b6c99df6595ef7e760f3",ov["content_sha256"])
        self.assertEqual("c0b47427e688d5bec7f3eb69f52ca08476495194c9d1381909d5b61920889dff",rv["content_sha256"])
        d=p.make_decision(ov,"letter_received","received","not_done","2026-12-30T22:34:12Z")
        a=p.make_ack(ov,d,None,"2026-12-30T22:34:12Z")
        own=p.make_decision(rv,"letter_received","received","not_done","2026-12-30T23:01:31Z")
        self.assertEqual("bd24bea1-ac07-555c-80c4-cb6065a75848",d["delivery_id"])
        self.assertEqual("8eff42a4518ad47a90403713f1b1672412fbade35aaa6abca62575c79be1d3fa",a["decision_sha256"])
        def observed(obj,suffix,sort_keys,original_lf,fid,rev,modified,size):
            raw=json.dumps(obj,ensure_ascii=False,sort_keys=sort_keys,separators=(",",":"))+original_lf
            self.assertEqual(size,len(raw.encode()))
            role=obj["recipient"];path=p.receipt_path(role,"letter",obj["post_id"],1,suffix)
            s=b.snap(role,"receipts",path.split("/")[-1],raw,fid)
            s["before"]["file"].update(rev=rev,server_modified=modified)
            s["fetch"]["text"]=raw+"\n"
            self.assertEqual(size+1,len(s["fetch"]["text"].encode()))
            return s
        ds=observed(d,"decision",True,"","id:VsVuJOM-0QMAAAAAAA68nw","663e1828d6da712d78594","2026-12-30T22:34:29Z",577)
        aks=observed(a,"ack",True,"","id:VsVuJOM-0QMAAAAAAA68oA","663e183ffd61312d78594","2026-12-30T22:34:53Z",612)
        own_s=observed(own,"decision",False,"\n","id:VsVuJOM-0QMAAAAAAA68ow","663e1e434d38012d78594","2026-12-30T23:01:47Z",578)
        rc,r=self.cli("assess",role="fumibato",post=os,decision=ds,ack=aks,now=now)
        self.assertEqual((0,{"ok":True,"result":{"state":"already_acknowledged"}}),(rc,r))
        rc,r=self.cli("assess",post=rs,reply_target=os,decision=own_s,now=now)
        self.assertEqual((0,{"ok":True,"result":{"state":"prepare_ack"}}),(rc,r))
        import copy
        for mutation in ("extra_lf","crlf","wrong_digest","duplicate","extra_field","wrong_identity","changed_meta","other_path"):
            bad=copy.deepcopy(aks)
            raw=bad["fetch"]["text"]
            if mutation=="extra_lf":bad["fetch"]["text"]=raw+"\n"
            elif mutation=="crlf":bad["fetch"]["text"]=raw[:-1]+"\r\n"
            elif mutation=="wrong_digest":bad["fetch"]["text"]=raw.replace(a["decision_sha256"],"a"*64)
            elif mutation=="wrong_identity":bad["fetch"]["text"]=raw.replace(a["source_file_id"],"id:VsVuJOM-0QMAAAAAAA68xx")
            elif mutation in ("duplicate","extra_field"):
                bad["fetch"]["text"]=raw.replace("{",'{"state":"acknowledged",' if mutation=="duplicate" else '{"extra":1,',1)
                bad["before"]["file"]["size"]=len(bad["fetch"]["text"].encode())-1
            elif mutation=="changed_meta":bad["after"]=copy.deepcopy(bad["after"]);bad["after"]["file"]["rev"]="abcdef12"
            else:bad["fetch"]["metadata"]["path_display"]+="-wrong"
            rc,r=self.cli("assess",role="fumibato",post=os,decision=ds,ack=bad,now=now)
            self.assertEqual(2,rc,(mutation,r))
        # Current-attempt upload fence must not accept mutated content or prior ownership.
        path=own_s["before"]["file"]["path_display"]
        raw=own_s["fetch"]["text"][:-1].encode()
        u={"status":"completed","file":{"object_type":"file","file_id":own_s["before"]["file"]["id"],"path_display":path}}
        self.assertEqual("fresh_receipt_confirmed",c.fresh_receipt_fence(path,raw,u,own_s,role="hagoromo",current_attempt=True)["state"])
        self.assertEqual("observe_only",c.fresh_receipt_fence(path,raw,u,own_s,role="hagoromo",current_attempt=False)["state"])
        self.assertEqual("observe_only",c.fresh_receipt_fence(path,raw.replace(b"received",b"declined"),u,own_s,role="hagoromo",current_attempt=True)["state"])
    def test_stale_and_wrong_role(self):
        rc,r=self.cli("assess",now="2027-01-01T23:00:00Z",historical=True)
        self.assertEqual((0,{"ok":True,"result":{"state":"observe_only"}}),(rc,r))
        rc,r=self.cli("validate",role="fumibato")
        self.assertEqual(2,rc)
if __name__=="__main__": unittest.main()
