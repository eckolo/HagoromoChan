"""Synthetic official-connector boundary tests. No Dropbox/SSP/network."""
import copy
import datetime as dt
import json
import unittest
import connector_snapshot as c

DAY=dt.date(2026,12,31)
NAME="news-2026-12-31-r01.json"
PATH=c.EDITIONS+"/"+NAME
FID="id:fixture_1"
TEXT=json.dumps({"schema_version":1,"publisher":"文鳩","fixture":"合成のみ"},ensure_ascii=False,separators=(",",":"))
RNAME="news-2026-12-31-r01-decision.json"
RPATH=c.RECEIPTS+"/"+RNAME
RTEXT=json.dumps({"receipt_fixture":True,"schema_version":1},separators=(",",":"),sort_keys=True)
TIME="2026-12-30T22:35:00Z"
def meta(path=PATH,fid=FID,body=TEXT):
    return {"metadata_type":"file","file":{"tag":"file","name":path.split("/")[-1],"id":fid,"path_display":path,"rev":"revfixture1",
            "server_modified":TIME,"size":len(body.encode()),"is_downloadable":True,"permissions":{"can_read":True}}}
def fetch(path=PATH,fid=FID,body=TEXT):
    return {"id":fid,"title":"fixture","text":body,"url":"https://example.invalid/never-follow","metadata":{"path_display":path,"server_modified":TIME}}
def entry(path=PATH,fid=FID):
    return {"name":path.split("/")[-1],"path":"ns:123//"+path.split("/")[-1],"modified_time":TIME,
            "file_id":fid,"object_type":"file","path_display":path,"file":{"size":len(TEXT.encode())}}
def page(entries,more=False,cursor=""):
    return {"entries":entries,"has_more":more,"cursor":cursor}
class Boundary(unittest.TestCase):
    def assertcode(self,code,fn,*args,**kwargs):
        with self.assertRaises(c.BoundaryError) as ex:fn(*args,**kwargs)
        self.assertEqual(code,ex.exception.code)
    def test_exact_snapshot(self):
        s=c.capture_snapshot(meta(),fetch(),meta())
        self.assertEqual(TEXT.encode(),s["raw"])
        self.assertEqual(s["metadata"],s["metadata_after"])
        self.assertEqual(FID,s["metadata"]["file_id"])
        self.assertEqual("revfixture1",s["metadata"]["rev"])
    def test_moving_or_revised_file_denied(self):
        for key,value in (("rev","other"),("id","id:other"),("server_modified","2026-12-30T22:36:00Z"),
                          ("size",len(TEXT.encode())+1)):
            bad=meta();bad["file"][key]=value
            self.assertcode("metadata_changed",c.capture_snapshot,meta(),fetch(),bad)
        self.assertcode("path_outside_scope",c.capture_snapshot,meta(),fetch(),meta(c.ROOT+"/pilot-20261230/"+NAME))
    def test_fetch_identity_or_path_invalid(self):
        for key,value,code in (("id","id:other","fetch_identity_mismatch"),("text",None,"fetch_text_missing")):
            x=fetch();x[key]=value;self.assertcode(code,c.capture_snapshot,meta(),x,meta())
        x=fetch();x["metadata"]["path_display"]=c.ROOT+"/"+NAME
        self.assertcode("fetch_path_mismatch",c.capture_snapshot,meta(),x,meta())
    def test_extraction_incomplete_or_wrapped_is_not_full(self):
        for body in (TEXT[:-3],"prefix "+TEXT,TEXT+"\n"):
            self.assertcode("extracted_size_mismatch",c.capture_snapshot,meta(),fetch(body=body),meta())
    def test_folder_wrong_name_size_denied_before_read(self):
        bad=meta();bad["metadata_type"]="folder"
        self.assertcode("not_file",c.capture_snapshot,bad,fetch(),bad)
        bad=meta();bad["file"]["size"]=65537
        self.assertcode("size_invalid",c.capture_snapshot,bad,fetch(),bad)
        bad=meta();bad["file"]["permissions"]["can_read"]=False
        self.assertcode("permission_denied",c.capture_snapshot,bad,fetch(),bad)
    def test_listing_complete_paginated_exact(self):
        p1=page([],True,"cursor-one");p2=page([entry()])
        calls=[]
        def lf(**k):
            calls.append(k);return p1 if len(calls)==1 else p2
        found=c.collect_pages(lf,c.EDITIONS,DAY)
        self.assertEqual([{"path":c.EDITIONS,"recursive":False,"max_results":600},{"cursor":"cursor-one"}],calls)
        self.assertEqual(FID,found[NAME]["file_id"])
    def test_listing_error_missing_is_not_no_news(self):
        self.assertcode("listing_incomplete",c.scan_pages,[page([],True,"next")],c.EDITIONS,DAY)
        self.assertcode("listing_incomplete",c.scan_pages,[page([]),page([])],c.EDITIONS,DAY)
        self.assertcode("connector_unavailable",c.collect_pages,lambda **kwargs:(_ for _ in ()).throw(TimeoutError("sensitive")),c.EDITIONS,DAY)
        self.assertEqual({},c.scan_pages([page([])],c.EDITIONS,DAY))
    def test_listing_duplicate_candidate_denied(self):
        self.assertcode("listing_conflict",c.scan_pages,[page([entry(),entry()])],c.EDITIONS,DAY)
        self.assertcode("candidate_not_file",c.scan_pages,[page([{**entry(),"object_type":"folder"}])],c.EDITIONS,DAY)
        self.assertcode("path_outside_scope",c.scan_pages,[page([entry(c.TEST+"/"+NAME)])],c.EDITIONS,DAY)
        self.assertcode("noncanonical_name",c.scan_pages,[page([entry(c.EDITIONS+"/NEWS-2026-12-31-r01.json")])],c.EDITIONS,DAY)
    def test_ignore_old_files_and_nonmatching_names(self):
        rows=[entry(c.EDITIONS+"/news-2026-12-01-r01.json","id:old"),entry(c.EDITIONS+"/unrelated.json","id:unrelated"),entry()]
        self.assertEqual([NAME],list(c.scan_pages([page(rows)],c.EDITIONS,DAY)))
    def test_real_entry_call_order(self):
        records=[]
        def m(**k):records.append(("metadata",k));return meta()
        def f(**k):records.append(("fetch",k));return fetch()
        candidate=c.scan_pages([page([entry()])],c.EDITIONS,DAY)[NAME]
        s=c.read_candidate(m,f,candidate)
        self.assertEqual([("metadata",{"path_or_file_id":FID}),("fetch",{"id":FID}),("metadata",{"path_or_file_id":FID})],records)
        self.assertEqual(TEXT.encode(),s["raw"])
    def test_moved_before_fetch_no_read(self):
        records=[]
        def m(**k):records.append("meta");return meta(c.EDITIONS+"/news-2026-12-31-r02.json")
        def f(**k):records.append("fetch");return fetch()
        candidate=c.scan_pages([page([entry()])],c.EDITIONS,DAY)[NAME]
        self.assertcode("listing_changed",c.read_candidate,m,f,candidate)
        self.assertEqual(["meta"],records)
    def test_schedule_all_states(self):
        def at(h,m):return dt.datetime.combine(DAY,dt.time(h,m),c.JST)
        self.assertEqual("2026-12-31T08:10:00+09:00",c.schedule_state(at(8,0),False)["next_observation"])
        self.assertEqual("2026-12-31T08:25:00+09:00",c.schedule_state(at(8,10),False)["next_observation"])
        self.assertEqual("missing_at_cutoff",c.schedule_state(at(8,25),False)["status"])
        self.assertEqual("outside_intake_window",c.schedule_state(at(8,30),False)["status"])
        self.assertEqual("available",c.schedule_state(at(8,0),True)["status"])
        self.assertEqual("available_outside_window",c.schedule_state(at(8,30),True)["status"])

class Fence(unittest.TestCase):
    def rb(self,body=RTEXT):
        return {"before":meta(RPATH,FID,body),"fetch":fetch(RPATH,FID,body),"after":meta(RPATH,FID,body)}
    def upload(self):
        return {"status":"completed","file":{"object_type":"file","file_id":FID,"path_display":RPATH,"modified_time":TIME}}
    def test_fresh_create_only_owned_readback(self):
        self.assertEqual({"state":"fresh_receipt_confirmed","file_id":FID,"rev":"revfixture1"},
            c.fresh_receipt_fence(RPATH,RTEXT.encode(),self.upload(),self.rb(),current_attempt=True))
    def test_existing_unknown_or_restart_is_observe_only(self):
        for upload,owned in (({"error":"ALREADY_EXISTS"},True),({"status":"in_progress","operation_id":"fixture"},True),(self.upload(),False)):
            self.assertEqual({"state":"observe_only"},c.fresh_receipt_fence(RPATH,RTEXT.encode(),upload,self.rb(),current_attempt=owned))
    def test_wrong_body_id_and_revision_are_observe_only(self):
        wrong=self.upload();wrong["file"]["file_id"]="id:other"
        self.assertEqual({"state":"observe_only"},c.fresh_receipt_fence(RPATH,RTEXT.encode(),wrong,self.rb(),current_attempt=True))
        changed=self.rb();changed["after"]["file"]["rev"]="different"
        self.assertEqual({"state":"observe_only"},c.fresh_receipt_fence(RPATH,RTEXT.encode(),self.upload(),changed,current_attempt=True))
        self.assertEqual({"state":"observe_only"},c.fresh_receipt_fence(RPATH,b'{"wrong":true}',self.upload(),self.rb(),current_attempt=True))
    def test_receipt_named_path_strict_and_duplicate_json_rejected(self):
        self.assertcode_receipt()
        with self.assertRaises(c.BoundaryError):c.canonical_json(b'{"a":1,"a":2}')
    def assertcode_receipt(self):
        with self.assertRaises(c.BoundaryError):c.receipt_path("../"+RNAME)
        self.assertEqual(RPATH,c.receipt_path(RNAME))
if __name__=="__main__":unittest.main(verbosity=2)
