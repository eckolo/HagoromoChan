import json,subprocess,sys,unittest
import intake as n
import test_intake as t
import test_connector_snapshot as c

def snapshot(obj,path,fid):
    body=json.dumps(obj,ensure_ascii=False,separators=(",",":"))
    m=c.meta(path,fid,body);m["file"]["rev"]="abcdef123456"
    f=c.fetch(path,fid,body)
    return {"before":m,"fetch":f,"after":m}

class Entry(unittest.TestCase):
    def cli(self,op,**kwargs):
        e=t.fixture()
        q={"op":op,"now":"2026-12-30T23:00:00Z",
           "edition":snapshot(e,n.edition_path(t.DAY,1),"id:synthetic"),**kwargs}
        p=subprocess.run([sys.executable,"run_intake.py"],input=json.dumps(q),text=True,capture_output=True)
        return p.returncode,json.loads(p.stdout)
    def test_entry_lifecycle(self):
        rc,ans=self.cli("validate");self.assertEqual(0,rc)
        self.assertEqual(64,len(ans["result"]["content_sha256"]))
        items=[{"item_id":t.RID,"action":"report","reason":"new_relevant","independent_verification":"confirmed"}]
        rc,d=self.cli("plan_decision",items=items,at="2026-12-30T23:00:00Z")
        self.assertEqual(0,rc,d);d=d["result"]
        ds=snapshot(d["receipt"],d["path"],"id:decision")
        rc,claim=self.cli("plan_claim",decision=ds,item_id=t.RID,attempt_id=t.ATTEMPT,at="2026-12-30T23:01:00Z")
        self.assertEqual(0,rc,claim);claim=claim["result"]
        cs=snapshot(claim["receipt"],claim["path"],"id:claim")
        rc,a=self.cli("assess",decision=ds,item_id=t.RID,claim=cs,fresh_claim_verified=True,local_attempt_id=t.ATTEMPT)
        self.assertEqual(0,rc);self.assertEqual("observe_only",a["result"]["state"])
        rc,s=self.cli("plan_sent",decision=ds,item_id=t.RID,claim=cs,at="2026-12-30T23:02:00Z")
        self.assertEqual(0,rc,s);s=s["result"]
        ss=snapshot(s["receipt"],s["path"],"id:sent")
        rc,a=self.cli("assess",decision=ds,item_id=t.RID,claim=cs,sent=ss)
        self.assertEqual(0,rc);self.assertEqual("already_sent",a["result"]["state"])
    def test_entry_reject_moving(self):
        e=t.fixture();s=snapshot(e,n.edition_path(t.DAY,1),"id:synthetic")
        s["after"]={"metadata_type":"folder"}
        rc,r=self.cli("validate",edition=s)
        self.assertEqual(2,rc);self.assertFalse(r["ok"])
    def test_receipt_path_mismatch(self):
        e=t.fixture()
        v=t.validate(e);d=t.decision(v)
        ds=snapshot(d,n.decision_path(t.DAY,2),"id:decision")
        rc,a=self.cli("assess",decision=ds)
        self.assertEqual(2,rc);self.assertEqual("receipt_conflict",a["error"])

if __name__=="__main__":unittest.main()
