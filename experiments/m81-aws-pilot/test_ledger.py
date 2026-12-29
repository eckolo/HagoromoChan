"""Real DynamoDB Local transactions and Lambda handler with fixture JWT context."""
import datetime as dt
import hashlib
import json
import os
import socket
import subprocess
import tempfile
import time
import unittest
import uuid
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from unittest.mock import patch
# Never consult a real account profile; client uses explicitly dummy credentials.
os.environ.update(AWS_CONFIG_FILE=os.devnull,AWS_SHARED_CREDENTIALS_FILE=os.devnull,
    BOTO_CONFIG=os.devnull,AWS_EC2_METADATA_DISABLED="true")
os.environ.pop("AWS_PROFILE",None);os.environ.pop("AWS_DEFAULT_PROFILE",None)
import boto3
from botocore.config import Config
from botocore.exceptions import EndpointConnectionError
from ledger import Ledger,LedgerError

START=1798560000;END=START+7*86400;FEED="m81-synthetic-test"
def stamp(t):return dt.datetime.fromtimestamp(t,dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
def digest(x):return hashlib.sha256(json.dumps(x,ensure_ascii=False,sort_keys=True,separators=(",",":")).encode()).hexdigest()
def issue(n=10,correction=None):
    return {"schema_version":1,"edition_id":str(uuid.uuid4()),"edition_kind":"correction" if correction else "regular",
        "issued_at":stamp(START+n),"coverage_start":stamp(START),"coverage_end":stamp(START+n),
        "articles":[{"article_id":str(uuid.uuid4()),"headline":"架空見出し","summary":"合成資料","source_kind":"synthetic",
                     "source_url":"https://example.invalid/fixture","source_at":stamp(START)}],
        "sources":[{"source_kind":"synthetic","status":"fetched"}],"correction_of":correction}

class DropOnce:
    def __init__(self,client,after):self.client,self.after,self.armed=client,after,True
    def __getattr__(self,name):return getattr(self.client,name)
    def transact_write_items(self,**kwargs):
        if self.armed:
            self.armed=False
            if self.after:self.client.transact_write_items(**kwargs)
            raise EndpointConnectionError(endpoint_url="http://127.0.0.1/fault-injection")
        return self.client.transact_write_items(**kwargs)

class Engine:
    def __init__(self):
        jar=os.environ.get("DDB_LOCAL_JAR")
        if not jar or not Path(jar).is_file():raise RuntimeError("DDB_LOCAL_JAR must explicitly name verified local jar")
        self.jar=Path(jar).resolve();self.data=tempfile.TemporaryDirectory(prefix="m81-local-db-");self.proc=None
    def start(self):
        with socket.socket() as s:s.bind(("127.0.0.1",0));port=s.getsockname()[1]
        self.client=boto3.client("dynamodb",region_name="ap-northeast-1",endpoint_url=f"http://127.0.0.1:{port}",
            aws_access_key_id="M81LocalDummyKey",aws_secret_access_key="M81LocalDummySecret",
            config=Config(connect_timeout=1,read_timeout=2,retries={"total_max_attempts":1},proxies={}))
        self.proc=subprocess.Popen(["java",f"-Djava.library.path={self.jar.parent/'DynamoDBLocal_lib'}","-jar",
            str(self.jar),"-disableTelemetry","-sharedDb","-dbPath",self.data.name,"-port",str(port)],
            cwd=self.jar.parent,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        for _ in range(120):
            if self.proc.poll() is not None:raise RuntimeError("DynamoDB Local exited")
            try:self.client.list_tables();return
            except EndpointConnectionError:time.sleep(.1)
        raise RuntimeError("DynamoDB Local did not start")
    def stop(self):
        if self.proc:
            self.proc.terminate()
            try:self.proc.wait(timeout=10)
            except subprocess.TimeoutExpired:self.proc.kill();self.proc.wait()
            self.proc=None
    def close(self):self.stop();self.data.cleanup()

class LedgerIntegration(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.engine=Engine();cls.addClassCleanup(cls.engine.close);cls.engine.start()
    def setUp(self):
        self.table="m81fixture-"+uuid.uuid4().hex
        self.engine.client.create_table(TableName=self.table,BillingMode="PAY_PER_REQUEST",
            AttributeDefinitions=[{"AttributeName":"pk","AttributeType":"S"},{"AttributeName":"sk","AttributeType":"S"}],
            KeySchema=[{"AttributeName":"pk","KeyType":"HASH"},{"AttributeName":"sk","KeyType":"RANGE"}])
        self.ledger=Ledger(self.engine.client,self.table,FEED,START,END)
        self.addCleanup(lambda:self.engine.client.delete_table(TableName=self.table))
    def code(self,expected,call,*args):
        with self.assertRaises(LedgerError) as err:call(*args)
        self.assertEqual(err.exception.code,expected)
    def publish(self,item=None,n=10):
        item=item or issue(n);r=self.ledger.publish(item,digest(item),START+n)
        self.assertEqual(r["status"],"accepted");return item,r
    def test_atomic_receipt_duplicate_conflict(self):
        item,r=self.publish();eid=item["edition_id"];event=self.ledger._get("EVENT#"+r["event_id"])
        self.assertEqual(self.ledger._get("ISSUE#"+eid)["digest"],digest(item))
        self.assertEqual(self.ledger._get("WORK#"+eid)["phase"],"pending")
        self.assertEqual(event["phase"],"pending_not_dispatched")
        self.assertEqual(hashlib.sha256(event["body"].encode()).hexdigest(),event["body_digest"])
        self.assertEqual(json.loads(event["body"])["edition_id"],eid)
        self.assertEqual(self.ledger.publish(item,digest(item),START+11)["status"],"duplicate")
        self.assertEqual(self.ledger._get("QUOTA")["accepted"],1)
        other={**item,"articles":[{**item["articles"][0],"headline":"違う"}]}
        self.code("conflict",self.ledger.publish,other,digest(other),START+12)
    def test_before_after_transaction_response_loss(self):
        item=issue()
        before=Ledger(DropOnce(self.engine.client,False),self.table,FEED,START,END)
        self.code("retryable",before.publish,item,digest(item),START+10)
        for key in ("ISSUE#"+item["edition_id"],"WORK#"+item["edition_id"],"QUOTA"):self.assertIsNone(self.ledger._get(key))
        after=Ledger(DropOnce(self.engine.client,True),self.table,FEED,START,END)
        r=after.publish(item,digest(item),START+10)
        self.assertEqual(r["status"],"duplicate");self.assertEqual(self.ledger._get("QUOTA")["accepted"],1)
        self.assertEqual(self.ledger.pending(START+11)["pending"][0]["edition_id"],r["edition_id"])
    def test_correction_scope_order_and_quota(self):
        item,_=self.publish();correction=issue(20,item["edition_id"]);self.publish(correction,20)
        foreign=Ledger(self.engine.client,self.table,"m81-synthetic-other",START,END)
        bad=issue(30,item["edition_id"]);self.code("invalid",foreign.publish,bad,digest(bad),START+30)
        older=issue(1,item["edition_id"]);self.code("invalid",self.ledger.publish,older,digest(older),START+30)
        limited=Ledger(self.engine.client,self.table,FEED,START,END,2);new=issue(30)
        self.code("quota",limited.publish,new,digest(new),START+30)
        self.assertEqual(limited.publish(correction,digest(correction),START+31)["status"],"duplicate")
        self.assertEqual(self.ledger._get("QUOTA")["accepted"],2)
    def test_lease_expiry_stale_commit_retry_and_event_independence(self):
        item,r=self.publish();eid=item["edition_id"];old,new=str(uuid.uuid4()),str(uuid.uuid4())
        c=self.ledger.claim(eid,old,START+20);self.assertEqual(c["edition"],item)
        self.assertEqual(self.ledger.claim(eid,old,START+21)["lease_until"],c["lease_until"])
        self.code("busy",self.ledger.claim,eid,new,START+22)
        t=c["lease_until"];self.assertEqual(self.ledger.pending(t)["pending"][0]["edition_id"],eid)
        self.code("stale",self.ledger.claim,eid,old,t)
        result={"outcome":"report","summary":"synthetic:important"}
        self.code("stale",self.ledger.commit,eid,old,result,digest(result),t)
        second=self.ledger.claim(eid,new,t);self.assertEqual(second["version"],c["version"]+1)
        self.code("stale",self.ledger.commit,eid,old,result,digest(result),t+1)
        after=Ledger(DropOnce(self.engine.client,True),self.table,FEED,START,END)
        self.assertEqual(after.commit(eid,new,result,digest(result),t+1)["status"],"duplicate")
        self.assertEqual(self.ledger.commit(eid,new,result,digest(result),t+2)["status"],"duplicate")
        other={**result,"summary":"違う"};self.code("conflict",self.ledger.commit,eid,new,other,digest(other),t+3)
        self.assertEqual(self.ledger.pending(t+3)["pending"],[])
        self.assertEqual(self.ledger._get("EVENT#"+r["event_id"])["phase"],"pending_not_dispatched")
    def test_concurrent_claim_and_quota_ceiling(self):
        item,_=self.publish();eid=item["edition_id"]
        def assign(cid):
            try:return self.ledger.claim(eid,cid,START+20)["status"]
            except LedgerError as e:return e.code
        with ThreadPoolExecutor(max_workers=2) as ex:outcomes=list(ex.map(assign,[str(uuid.uuid4()),str(uuid.uuid4())]))
        self.assertEqual(outcomes.count("claimed"),1);self.assertIn(next(x for x in outcomes if x!="claimed"),("busy","retryable"))
        self.assertEqual(self.ledger._get("WORK#"+eid)["attempts"],1)
        limited=Ledger(self.engine.client,self.table,FEED,START,END,2)
        def publish(n):
            item=issue(n)
            try:return limited.publish(item,digest(item),START+n)["status"]
            except LedgerError as e:return e.code
        with ThreadPoolExecutor(max_workers=2) as ex:results=list(ex.map(publish,[30,31]))
        self.assertEqual(results.count("accepted"),1);self.assertIn(next(x for x in results if x!="accepted"),("quota","retryable"))
        self.assertEqual(self.ledger._get("QUOTA")["accepted"],2)
    def test_claim_tombstone_exhaustion(self):
        item,_=self.publish();eid=item["edition_id"];old=str(uuid.uuid4());t=START+20
        for i in range(self.ledger.MAX_CLAIMS):
            c=self.ledger.claim(eid,old if i==0 else str(uuid.uuid4()),t);t=c["lease_until"]
        self.assertEqual(self.ledger.pending(t),{"pending":[],"manual_review":[eid]})
        self.code("stale",self.ledger.claim,eid,old,t)
        self.code("quota",self.ledger.claim,eid,str(uuid.uuid4()),t)
    def test_real_restart_cutoff(self):
        item,r=self.publish();eid=item["edition_id"]
        self.engine.stop();self.engine.start()
        recovered=Ledger(self.engine.client,self.table,FEED,START,END)
        self.assertEqual(recovered.publish(item,digest(item),START+12)["status"],"duplicate")
        self.assertEqual(recovered._get("EVENT#"+r["event_id"])["event_id"],r["event_id"])
        cid=str(uuid.uuid4());c=recovered.claim(eid,cid,END-1);self.assertEqual(c["lease_until"],END)
        result={"outcome":"skip","summary":"synthetic:duplicate"}
        self.code("closed",recovered.commit,eid,cid,result,digest(result),END)
        self.code("closed",recovered.pending,END);self.code("closed",recovered.publish,item,digest(item),END)
        self.assertIsNotNone(recovered._get("ISSUE#"+eid))
    def test_lambda_entrypoint_with_actual_local_db(self):
        import receiver
        from test_receiver import PUB,AN,NOW,START as TSTART,END as TEND,ISSUE,CLAIM,edition,event,call
        pilot=Ledger(self.engine.client,self.table,PUB.feed,TSTART,TEND)
        fixed=edition();hash_value=receiver.digest(fixed)
        def invoke(cfg,request,now=NOW,alter=None):
            env={"PILOT_ROLE":cfg.role,"PILOT_FEED":cfg.feed,"PILOT_START_EPOCH":str(cfg.start),
                 "PILOT_END_EPOCH":str(cfg.end),"JWT_ISSUER":cfg.issuer,"JWT_AUDIENCE":cfg.audience,
                 "JWT_SUBJECT":cfg.subject,"JWT_SCOPE":cfg.scope,"PILOT_ALLOWED_DIGESTS":hash_value}
            actual=event(cfg,request)
            if alter:alter(actual)
            with patch.dict(os.environ,env),patch("ledger.Ledger.from_environment",return_value=pilot) as init,patch("receiver.time.time",return_value=now):
                response=receiver.handler(actual,None)
                return response["statusCode"],json.loads(response["body"]) if response["body"] else {},init.call_count
        bad,_,calls=invoke(PUB,call("publish_news_issue",fixed),alter=lambda e:e["requestContext"]["authorizer"]["jwt"]["claims"].update({"sub":"other"}))
        self.assertEqual((bad,calls),(403,0))
        wrong={**fixed,"articles":[{**fixed["articles"][0],"headline":"NOT ALLOWLISTED"}]}
        _,data,calls=invoke(PUB,call("publish_news_issue",wrong))
        self.assertEqual(calls,0);self.assertTrue("error" in data or data["result"]["isError"])
        status,data,calls=invoke(PUB,call("publish_news_issue",fixed))
        self.assertEqual((status,calls),(200,1));receipt=data["result"]["structuredContent"]
        self.assertEqual(receipt["status"],"accepted");self.assertEqual(receipt["digest"],hash_value)
        _,d,_=invoke(PUB,call("publish_news_issue",dict(reversed(list(fixed.items())))),NOW+1)
        self.assertEqual(d["result"]["structuredContent"]["status"],"duplicate")
        _,d,calls=invoke(PUB,call("list_pending_news"));self.assertIn("error",d);self.assertEqual(calls,0)
        _,d,_=invoke(AN,call("list_pending_news"));self.assertEqual(d["result"]["structuredContent"]["pending"][0]["edition_id"],ISSUE)
        _,d,_=invoke(AN,call("claim_news_issue",{"edition_id":ISSUE,"claim_id":CLAIM}))
        self.assertEqual(d["result"]["structuredContent"]["edition"],fixed)
        payload={"edition_id":ISSUE,"claim_id":CLAIM,"result":{"outcome":"report","summary":"synthetic:important"}}
        _,d,_=invoke(AN,call("commit_news_issue",payload),NOW+1);self.assertEqual(d["result"]["structuredContent"]["status"],"accepted")
        _,d,_=invoke(AN,call("commit_news_issue",payload),NOW+2);self.assertEqual(d["result"]["structuredContent"]["status"],"duplicate")
        payload["result"]["summary"]="synthetic:correction"
        status,d,_=invoke(AN,call("commit_news_issue",payload),NOW+3)
        self.assertEqual(status,200);self.assertTrue(d["result"]["isError"]);self.assertEqual(d["result"]["structuredContent"]["code"],"conflict")
        self.assertEqual(pilot._get("EVENT#"+receipt["event_id"])["phase"],"pending_not_dispatched")
        self.assertEqual(pilot.pending(NOW+3)["pending"],[])
if __name__=="__main__":unittest.main(verbosity=2)
