import unittest,json
import connector_v2 as c
ID="bc024378-e307-4454-a6df-fbe667de8512"
NAME="morning-"+ID+"-r01.md"
RNAME="morning-"+ID+"-r01-decision.json"
def snap(role="hagoromo",box="inbox",name=NAME,raw="合成のみ",fid="id:fixture"):
    path=c.folder(role,box)+"/"+name
    m={"metadata_type":"file","file":{"name":name,"id":fid,"rev":"abcdef123456","server_modified":"2026-12-30T22:30:00Z","size":len(raw.encode()),"path_display":path}}
    return {"before":m,"fetch":{"id":fid,"text":raw,"metadata":{"path_display":path}},"after":m}
def e(name=NAME,role="hagoromo",box="inbox",fid="id:fixture"):
    return {"name":name,"path":"ns:12//"+name,"object_type":"file","file_id":fid,"path_display":c.folder(role,box)+"/"+name}
class Connector(unittest.TestCase):
    def test_read(self):self.assertEqual(c.capture(snap(),"hagoromo")[0],"合成のみ".encode())
    def test_only_one_extracted_markdown_lf_removed(self):
        for original in ("末尾なし","元の改行あり\n"):
            s=snap(raw=original);s["fetch"]["text"]=original+"\n"
            self.assertEqual(c.capture(s,"hagoromo")[0],original.encode())
            s["fetch"]["text"]=original
            self.assertEqual(c.capture(s,"hagoromo")[0],original.encode())
    def test_other_size_mismatches_rejected(self):
        for added in ("\n\n","\r\n","\r"," ","x"):
            s=snap(raw="合成");s["fetch"]["text"]+=added
            with self.assertRaises(c.BoundaryError):c.capture(s,"hagoromo")
        s=snap(box="receipts",name=RNAME,raw='{"fixture":true}')
        s["fetch"]["text"]+="\n"
        with self.assertRaises(c.BoundaryError):c.capture(s,"hagoromo","receipts")
    def test_wrong_role(self):
        with self.assertRaises(c.BoundaryError):c.capture(snap(),"fumibato")
    def test_moved(self):
        s=snap();s["after"]={"metadata_type":"folder"}
        with self.assertRaises(c.BoundaryError):c.capture(s,"hagoromo")
    def test_truncated(self):
        s=snap();s["fetch"]["text"]="短"
        with self.assertRaises(c.BoundaryError):c.capture(s,"hagoromo")
    def test_list_complete(self):
        a={"has_more":True,"cursor":"next","entries":[e()]}
        b={"has_more":False,"cursor":"","entries":[]}
        self.assertEqual([NAME],list(c.scan_pages([a,b],"hagoromo")))
        with self.assertRaises(c.BoundaryError):c.scan_pages([a],"hagoromo")
    def test_list_conflict(self):
        with self.assertRaises(c.BoundaryError):c.scan_pages([{"has_more":False,"cursor":"","entries":[e(),e()]}],"hagoromo")
    def test_fence(self):
        body='{"fixture":true}';s=snap(box="receipts",name=RNAME,raw=body)
        path=c.folder("hagoromo","receipts")+"/"+RNAME
        u={"status":"completed","file":{"object_type":"file","file_id":"id:fixture","path_display":path}}
        self.assertEqual("fresh_receipt_confirmed",c.fresh_receipt_fence(path,body.encode(),u,s,role="hagoromo",current_attempt=True)["state"])
        for x,owned in ((u,False),({"status":"unknown"},True)):
            self.assertEqual("observe_only",c.fresh_receipt_fence(path,body.encode(),x,s,role="hagoromo",current_attempt=owned)["state"])
if __name__=="__main__":unittest.main()
