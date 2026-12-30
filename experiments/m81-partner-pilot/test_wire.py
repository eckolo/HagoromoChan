"""Offline wire, security boundary, fake webhook, optional DDB Local integration.
No AWS API endpoint or real webhook is called by this suite.
"""
import base64
import copy
import json
import os
import unittest
from unittest.mock import patch
from dataclasses import replace
from urllib.parse import urlsplit
from uuid import uuid4

from ledger import Ledger, LedgerError, request_digest, result_digest
from receiver import Config, dispatch, handler, MODERN_VERSION, META_VERSION, META_CAPABILITIES
from webhook import WebhookDispatcher

NOW=1800000000
RID="fe8346cf-70d5-4f41-91d0-5f9d0ade6498"
REQ_END=NOW+300
AUTH_END=NOW+600
HOST="https://example.invalid"
DOT=Config("dot","assistant-bridge-p1-fixture","https://issuer.example.invalid","dot-aud","dot-sub","partner/dot",NOW+1000,HOST+"/mcp/dot",NOW-10,True)
BOT=Config("bot","assistant-bridge-p1-fixture","https://issuer.example.invalid","bot-aud","bot-sub","partner/bot",NOW+1000,HOST+"/mcp/bot",NOW-10,False)
CREATE={"request_id":RID,"expires_at":REQ_END}
GET={"request_id":RID}
PONG={"request_id":RID,"request_digest":request_digest(RID,REQ_END),"result_digest":result_digest(RID,request_digest(RID,REQ_END))}
SECRET=json.dumps({"url":"https://api2.cursor.sh/api/webhook/fake-test-path","authorization":"Bearer dummy-fixture-not-a-key"})
def event(cfg,method="tools/list",params=None,modern=False,http="POST"):
    claims={"iss":cfg.issuer,"aud":cfg.audience,"sub":cfg.subject,"scope":cfg.scope,"exp":str(AUTH_END)}
    p={} if params is None else params.copy()
    headers={"content-type":"application/json","accept":"application/json, text/event-stream"}
    if modern:
        p["_meta"]={META_VERSION:MODERN_VERSION,META_CAPABILITIES:{}}
        headers.update({"mcp-protocol-version":MODERN_VERSION,"mcp-method":method})
        if method=="tools/call":
            headers["mcp-name"]=p["name"]
    req={"jsonrpc":"2.0","id":7,"method":method,"params":p}
    path="/mcp/"+cfg.role
    return {"version":"2.0","rawPath":path,"routeKey":http+" "+path,"headers":headers,
            "requestContext":{"http":{"method":http},"authorizer":{"jwt":{"claims":claims,"scopes":[cfg.scope]}}},
            "body":json.dumps(req),"isBase64Encoded":False}
def tool(cfg,name,args,modern=False):
    return event(cfg,"tools/call",{"name":name,"arguments":args},modern)
def response_body(out):
    return json.loads(out["body"])
def result(out):
    return response_body(out)["result"]
def data(out):
    return result(out)["structuredContent"]

class Forbidden:
    def __getattr__(self,name):
        raise AssertionError("unexpected client access:"+name)

class MemoryLedger:
    """Only wire fixture, not evidence of DynamoDB transactions."""
    def __init__(self):
        self.req=None
        self.res=None
        self.writes=0
    def create(self,rid,digest,end):
        if self.req:
            if rid!=self.req["request_id"] or digest!=self.req["request_digest"]:
                raise LedgerError("conflict")
            return dict(self.req)
        self.writes+=1
        self.req={"kind":"ping","request_id":rid,"request_digest":digest,"expires_at":end,
                  "dispatch_state":"unknown","dispatch_claimed":False}
        return {**self.req,"dispatch_claimed":True}
    def status(self,rid):
        if not self.req or self.req["request_id"]!=rid:
            raise LedgerError("not_found")
        return dict(self.req)
    get=status
    def record_dispatch(self,rid,state):
        self.status(rid)
        self.req["dispatch_state"]=state
    def submit(self,rid,digest,res_digest):
        self.status(rid)
        if digest!=self.req["request_digest"]:
            raise LedgerError("conflict")
        if self.res is None:
            self.writes+=1
            self.res={"kind":"pong","request_id":rid,"request_digest":digest,"result_digest":res_digest,
                      "expires_at":self.req["expires_at"],"receipt_id":"fixture"}
        return dict(self.res)
    def result_get(self,rid):
        self.status(rid); return self.res

class FakeWebhook:
    def __init__(self,outcome="accepted",before=None):
        self.outcome=outcome;self.calls=[];self.before=before
    def invoke(self,rid,expires,auth):
        if self.before:
            self.before()
        self.calls.append((rid,expires,auth));return self.outcome

class WireTest(unittest.TestCase):
    def setUp(self):
        self.ledger=MemoryLedger(); self.webhook=FakeWebhook()
    def go(self,cfg,name,args,modern=False):
        return dispatch(tool(cfg,name,args,modern),self.ledger,cfg,NOW,self.webhook)
    def test_metadata_exact_route_no_secrets(self):
        p="/.well-known/oauth-protected-resource/mcp/dot"
        e={"version":"2.0","rawPath":p,"routeKey":"GET "+p,"requestContext":{"http":{"method":"GET"}}}
        out=dispatch(e,Forbidden(),DOT,NOW,Forbidden())
        self.assertEqual(200,out["statusCode"])
        d=response_body(out)
        self.assertEqual({"resource","authorization_servers","scopes_supported","bearer_methods_supported"},set(d))
        self.assertEqual(DOT.resource_url,d["resource"])
        self.assertNotIn(DOT.subject,out["body"])
        self.assertNotIn(DOT.audience,out["body"])
        for bad in ("POST "+p,"GET "+p+"/bot","GET /mcp/dot"):
            e["routeKey"]=bad; self.assertNotEqual(200,dispatch(e,Forbidden(),DOT,NOW,Forbidden())["statusCode"])
    def test_role_exact_discovery_legacy_and_modern(self):
        for cfg,names in ((DOT,["partner_request_create","partner_request_status","partner_result_get"]),
                          (BOT,["partner_request_get","partner_result_submit"])):
            for modern in (False,True):
                d=result(dispatch(event(cfg,modern=modern),Forbidden(),cfg,NOW,Forbidden()))
                self.assertEqual(names,[x["name"] for x in d["tools"]])
                self.assertEqual([name in ("partner_request_status","partner_result_get","partner_request_get") for name in names],
                                 [x["annotations"]["readOnlyHint"] for x in d["tools"]])
            d=result(dispatch(event(cfg,"server/discover",modern=True),Forbidden(),cfg,NOW,Forbidden()))
            self.assertEqual({"tools":{"listChanged":False}},d["capabilities"])
            self.assertEqual("complete",d["resultType"])
            self.assertNotIn("events",d["capabilities"])
    def test_legacy_initialize_notification(self):
        e=event(DOT,"initialize",{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"fixture","version":"1"}})
        self.assertEqual("2025-11-25",result(dispatch(e,Forbidden(),DOT,NOW))["protocolVersion"])
        e=event(DOT,"notifications/initialized"); o=json.loads(e["body"]);del o["id"];e["body"]=json.dumps(o)
        self.assertEqual(202,dispatch(e,Forbidden(),DOT,NOW)["statusCode"])
    def test_jwt_negative_controls_before_db(self):
        for key,val in (("iss","https://evil.invalid"),("aud","bot-aud"),("sub","bot-sub"),("scope","other"),("exp",str(NOW)),("iat",str(NOW+1)),("nbf",str(NOW+1))):
            with self.subTest(key=key):
                e=tool(DOT,"partner_request_create",CREATE)
                e["requestContext"]["authorizer"]["jwt"]["claims"][key]=val
                self.assertEqual(401,dispatch(e,Forbidden(),DOT,NOW,Forbidden())["statusCode"])
        e=tool(DOT,"partner_request_create",CREATE); del e["requestContext"]["authorizer"]["jwt"]["claims"]["aud"]
        self.assertEqual(401,dispatch(e,Forbidden(),DOT,NOW,Forbidden())["statusCode"])
        e=tool(DOT,"partner_request_create",CREATE); e["requestContext"]["authorizer"]["jwt"]["scopes"]=["other"]
        self.assertEqual(401,dispatch(e,Forbidden(),DOT,NOW,Forbidden())["statusCode"])
        self.assertEqual(403,dispatch(tool(BOT,"partner_request_get",GET),Forbidden(),DOT,NOW,Forbidden())["statusCode"])
    def test_require_role_scope_on_both_claim_and_gateway(self):
        e=tool(BOT,"partner_request_get",GET); del e["requestContext"]["authorizer"]
        out=dispatch(e,Forbidden(),BOT,NOW)
        self.assertEqual(401,out["statusCode"])
        self.assertIn("resource_metadata",out["headers"]["www-authenticate"])
    def test_config_supports_max_size_cfn_feed(self):
        self.assertTrue(replace(DOT,feed='assistant-bridge-p1-'+'x'*32).valid())
        self.assertFalse(replace(DOT,feed='bad/partition').valid())
    def test_dispatch_disabled_and_closed(self):
        d=data(dispatch(tool(DOT,"partner_request_create",CREATE),Forbidden(),replace(DOT,dispatch_enabled=False),NOW,Forbidden()))
        self.assertEqual({"error":"dispatch_disabled"},d)
        self.assertEqual(403,dispatch(event(DOT),Forbidden(),replace(DOT,expires_at=NOW),NOW)["statusCode"])
        self.assertEqual(503,dispatch(event(DOT),Forbidden(),replace(DOT,starts_at=NOW-8*86400),NOW)["statusCode"])
    def test_modern_mirror_headers_required(self):
        for key in ("mcp-protocol-version","mcp-method","mcp-name"):
            e=tool(DOT,"partner_request_create",CREATE,True); del e["headers"][key]
            self.assertEqual(400,dispatch(e,Forbidden(),DOT,NOW,Forbidden())["statusCode"])
        e=tool(DOT,"partner_request_create",CREATE,True); e["headers"]["mcp-name"]="partner_result_get"
        self.assertEqual(400,dispatch(e,Forbidden(),DOT,NOW,Forbidden())["statusCode"])
    def test_forbidden_tools_and_no_events(self):
        for role,name in ((BOT,"partner_request_create"),(DOT,"partner_result_submit"),(DOT,"publish_news_issue")):
            self.assertEqual({"error":"forbidden_tool"},data(dispatch(tool(role,name,CREATE),Forbidden(),role,NOW,Forbidden())))
        self.assertEqual(-32601,response_body(dispatch(event(DOT,"events/subscribe",modern=True),Forbidden(),DOT,NOW))["error"]["code"])
    def test_input_bounds(self):
        for bad in ({**CREATE,"text":"no"}, {**CREATE,"expires_at":NOW}, {**CREATE,"expires_at":NOW+1801},
                    {**CREATE,"request_id":"bad"}, {**CREATE,"expires_at":True}, {**CREATE,"expires_at":NOW+1200}):
            self.assertEqual({"error":"invalid_input"},data(dispatch(tool(DOT,"partner_request_create",bad),Forbidden(),DOT,NOW,Forbidden())))
        e=event(DOT);e["body"]='{"jsonrpc":"2.0","id":1,"id":2,"method":"tools/list"}'
        self.assertEqual(400,dispatch(e,Forbidden(),DOT,NOW)["statusCode"])
        e=event(DOT);e["body"]="x"*17000
        self.assertEqual(400,dispatch(e,Forbidden(),DOT,NOW)["statusCode"])
    def test_http_fences(self):
        e=event(DOT); e["headers"]["origin"]="https://evil.invalid"
        self.assertEqual(403,dispatch(e,Forbidden(),DOT,NOW)["statusCode"])
        e=event(DOT); e["headers"]["accept"]="text/event-stream"
        self.assertEqual(406,dispatch(e,Forbidden(),DOT,NOW)["statusCode"])
        e=event(DOT); e["headers"]["content-type"]="text/plain"
        self.assertEqual(415,dispatch(e,Forbidden(),DOT,NOW)["statusCode"])
        e=event(DOT,http="GET")
        self.assertEqual(405,dispatch(e,Forbidden(),DOT,NOW)["statusCode"])
        e=event(DOT);e["rawPath"]="/unexpected"
        self.assertEqual(403,dispatch(e,Forbidden(),DOT,NOW)["statusCode"])
    def test_one_roundtrip(self):
        self.webhook.before=lambda:self.assertEqual("unknown",self.ledger.status(RID)["dispatch_state"])
        d=data(self.go(DOT,"partner_request_create",CREATE,True))
        self.assertEqual("accepted",d["dispatch_state"])
        self.assertEqual([(RID,REQ_END,AUTH_END)],self.webhook.calls)
        self.assertEqual("pending",data(self.go(DOT,"partner_result_get",GET))["status"])
        b=data(self.go(BOT,"partner_request_get",GET,True))
        self.assertEqual(PONG["result_digest"],b["expected_result_digest"])
        res=data(self.go(BOT,"partner_result_submit",PONG,True))
        self.assertEqual(res,data(self.go(DOT,"partner_result_get",GET,True)))
        self.assertEqual(res,data(self.go(BOT,"partner_result_submit",PONG)))
        self.assertEqual(1,len(self.webhook.calls));self.assertEqual(2,self.ledger.writes)
    def test_unknown_never_dispatches_again(self):
        self.webhook.outcome="unknown"
        for _ in range(3):
            self.assertEqual("unknown",data(self.go(DOT,"partner_request_create",CREATE))["dispatch_state"])
        self.assertEqual("unknown",data(self.go(DOT,"partner_request_status",GET))["dispatch_state"])
        self.assertEqual(1,len(self.webhook.calls))
        self.assertEqual({"error":"conflict"},data(self.go(DOT,"partner_request_create",{**CREATE,"request_id":str(uuid4())})))
        self.assertEqual(1,len(self.webhook.calls))
    def test_invalid_pong_and_role_no_actions(self):
        self.go(DOT,"partner_request_create",CREATE)
        p={**PONG,"result_digest":"0"*64}
        self.assertEqual({"error":"invalid_input"},data(self.go(BOT,"partner_result_submit",p)))
        self.assertEqual(1,self.ledger.writes)

class HandlerEntryTest(unittest.TestCase):
    def env(self,cfg):
        return {"ROLE":cfg.role,"FEED_ID":cfg.feed,"JWT_ISSUER":cfg.issuer,
                "JWT_AUDIENCE":cfg.audience,"JWT_SUBJECT":cfg.subject,"JWT_SCOPE":cfg.scope,
                "PILOT_START_EPOCH":str(cfg.starts_at),"PILOT_EXPIRES_AT":str(cfg.expires_at),
                "PILOT_DISPATCH_ENABLED":"YES" if cfg.dispatch_enabled else "NO",
                "RESOURCE_URL":cfg.resource_url,"TABLE_NAME":"fixture-only",
                "WEBHOOK_HOST":"api2.cursor.sh","WEBHOOK_SECRET_PARAMETER":"/fixture-only"}
    def test_handler_discovery_metadata_config(self):
        with patch.dict(os.environ,self.env(DOT),clear=True),patch("receiver.time.time",return_value=NOW):
            e=event(DOT,modern=True)
            self.assertEqual(3,len(result(handler(e,None))["tools"]))
            p="/.well-known/oauth-protected-resource/mcp/dot"
            e={"version":"2.0","rawPath":p,"routeKey":"GET "+p,"requestContext":{"http":{"method":"GET"}}}
            self.assertEqual(DOT.resource_url,response_body(handler(e,None))["resource"])
        with patch.dict(os.environ,{"ROLE":"dot"},clear=True):
            self.assertEqual(503,handler({},None)["statusCode"])
    def test_handler_uses_dedicated_ssm_only_after_claim_no_real_boto(self):
        from types import SimpleNamespace
        import sys
        l=MemoryLedger();clients=[];secret_calls=[];fake=FakeWebhook()
        class SSM:
            def get_parameter(self,**kwargs):
                secret_calls.append(kwargs);return {"Parameter":{"Value":SECRET}}
        def client(service):
            clients.append(service)
            if service=="dynamodb":
                return object()
            if service=="ssm":
                self.assertEqual("unknown",l.status(RID)["dispatch_state"])
                return SSM()
            raise AssertionError("unexpected SDK client")
        def dispatcher(load_secret,host):
            self.assertEqual("api2.cursor.sh",host)
            self.assertEqual(SECRET,load_secret())
            return fake
        with patch.dict(os.environ,self.env(DOT),clear=True),patch("receiver.time.time",return_value=NOW), \
             patch.dict(sys.modules,{"boto3":SimpleNamespace(client=client)}), \
             patch("ledger.Ledger",return_value=l),patch("receiver.WebhookDispatcher",side_effect=dispatcher):
            for _ in range(2):
                self.assertEqual("accepted",data(handler(tool(DOT,"partner_request_create",CREATE),None))["dispatch_state"])
        self.assertEqual(["dynamodb","ssm","dynamodb"],clients)
        self.assertEqual([{"Name":"/fixture-only","WithDecryption":True}],secret_calls)
        self.assertEqual(1,len(fake.calls))

class FakeConnection:
    def __init__(self,status=200,fail_at=None):
        self.status=status; self.calls=[]; self.closed=False; self.fail_at=fail_at
    def request(self,*args,**kwargs):
        self.calls.append((args,kwargs))
        if self.fail_at=="request":
            raise TimeoutError("DO_NOT_LEAK")
    def getresponse(self):
        if self.fail_at=="response":
            raise TimeoutError("DO_NOT_LEAK")
        return type("Response",(),{"status":self.status})()
    def close(self):
        self.closed=True

class WebhookTest(unittest.TestCase):
    def test_one_fixed_post(self):
        c=FakeConnection(); args=[]
        def connect(host,timeout):
            args.append((host,timeout));return c
        w=WebhookDispatcher(lambda:SECRET,"api2.cursor.sh",clock=lambda:NOW,connect=connect)
        self.assertEqual("accepted",w.invoke(RID,REQ_END,AUTH_END))
        self.assertEqual([("api2.cursor.sh",5)],args);self.assertEqual(1,len(c.calls));self.assertTrue(c.closed)
        call,kw=c.calls[0]
        self.assertEqual(("POST","/api/webhook/fake-test-path"),call)
        self.assertEqual({"schema_version":1,"kind":"partner_ping","request_id":RID,"expires_at":REQ_END},json.loads(kw["body"]))
    def test_redirect_failure_and_timeout_no_replay(self):
        for status,fail in ((301,None),(302,None),(429,None),(500,None),(200,"request"),(200,"response")):
            c=FakeConnection(status,fail);w=WebhookDispatcher(lambda:SECRET,"api2.cursor.sh",clock=lambda:NOW,connect=lambda *a:c)
            self.assertEqual("unknown",w.invoke(RID,REQ_END,AUTH_END))
            self.assertEqual(1,len(c.calls)); self.assertTrue(c.closed)
    def test_url_auth_and_expiry(self):
        def unexpected(*a):
            self.fail("network must not be reached")
        raw=json.loads(SECRET)
        for url in ("http://api2.cursor.sh/a","https://example.invalid/a","https://api2.cursor.sh.evil.invalid/a",
                    "https://api2.cursor.sh:444/a","https://user@api2.cursor.sh/a","https://api2.cursor.sh/a#x",
                    "https://api2.cursor.sh//a","https://api2.cursor.sh/\na","https://api2.cursor.sh/"):
            w=WebhookDispatcher(lambda:json.dumps({**raw,"url":url}),"api2.cursor.sh",clock=lambda:NOW,connect=unexpected)
            self.assertEqual("unknown",w.invoke(RID,REQ_END,AUTH_END))
        for auth in ("Basic hidden","Bearer abc def","Bearer abc\n"):
            w=WebhookDispatcher(lambda:json.dumps({**raw,"authorization":auth}),"api2.cursor.sh",clock=lambda:NOW,connect=unexpected)
            self.assertEqual("unknown",w.invoke(RID,REQ_END,AUTH_END))
        w=WebhookDispatcher(lambda:SECRET,"api2.cursor.sh",clock=lambda:NOW,connect=unexpected)
        self.assertEqual("unknown",w.invoke(RID,REQ_END,NOW))
    def test_secret_expiry_before_request(self):
        c=FakeConnection(); ticks=iter([NOW,NOW,NOW+600])
        w=WebhookDispatcher(lambda:SECRET,"api2.cursor.sh",clock=lambda:next(ticks),connect=lambda *a:c)
        self.assertEqual("unknown",w.invoke(RID,REQ_END,AUTH_END));self.assertFalse(c.calls);self.assertTrue(c.closed)

@unittest.skipUnless(os.environ.get("M81_DDB_LOCAL"),"set strictly loopback M81_DDB_LOCAL for real local DDB integration")
class LocalIntegration(unittest.TestCase):
    def test_actual_ddb_wire_roundtrip(self):
        import boto3
        from botocore.config import Config as BotoConfig
        endpoint=os.environ["M81_DDB_LOCAL"];u=urlsplit(endpoint)
        if u.scheme!="http" or u.hostname not in ("127.0.0.1","localhost") or u.username or u.password or u.path or u.query or u.fragment or u.port is None:
            self.fail("DDB test strictly loopback")
        ddb=boto3.client("dynamodb",endpoint_url=endpoint,region_name="us-east-1",
             aws_access_key_id="OFFLINEONLY",aws_secret_access_key="OFFLINEONLY",
             config=BotoConfig(retries={"max_attempts":0},connect_timeout=3,read_timeout=3,proxies={}))
        table="m81-wire-"+uuid4().hex
        ddb.create_table(TableName=table,KeySchema=[{"AttributeName":"pk","KeyType":"HASH"},{"AttributeName":"sk","KeyType":"RANGE"}],
                         AttributeDefinitions=[{"AttributeName":"pk","AttributeType":"S"},{"AttributeName":"sk","AttributeType":"S"}],
                         BillingMode="PAY_PER_REQUEST")
        try:
            ledger=Ledger(ddb,table,DOT.feed,clock=lambda:NOW)
            def go(role,name,args,webhook):
                return data(dispatch(tool(role,name,args,True),ledger,role,NOW,webhook))
            w=FakeWebhook("unknown",lambda:self.assertEqual("unknown",ledger.status(RID)["dispatch_state"]))
            self.assertEqual("unknown",go(DOT,"partner_request_create",CREATE,w)["dispatch_state"])
            self.assertEqual("unknown",go(DOT,"partner_request_create",CREATE,w)["dispatch_state"])
            b=go(BOT,"partner_request_get",GET,w);self.assertEqual(PONG["result_digest"],b["expected_result_digest"])
            r=go(BOT,"partner_result_submit",PONG,w)
            self.assertEqual(r,go(DOT,"partner_result_get",GET,w));self.assertEqual(r,go(BOT,"partner_result_submit",PONG,w))
            self.assertEqual(1,len(w.calls))
            rows=ddb.scan(TableName=table,ConsistentRead=True)["Items"]
            self.assertEqual({"request","result","outbox"},{row["sk"]["S"] for row in rows})
        finally:
            ddb.delete_table(TableName=table)

if __name__=="__main__":
    unittest.main(verbosity=2)
