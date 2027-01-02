"""Runtime structural closure and immutable sentinel: synthetic provider only."""
import base64
import copy
import json
import unittest
import native_runtime_closure as c
import test_native_release_changeset as cf
import test_native_release_template as f
import release_authority as r
import bootstrap_policy as p
import ledger

class Absent(Exception):
    response={"Error":{"Code":"ResourceNotFoundException"},"ResponseMetadata":{"HTTPStatusCode":404}}

class Runtime:
    def __init__(self,scope,rel):
        self.scope=scope;self.rel=rel;self.names=p.names(r.binding(scope,rel))
        self.api={"ApiId":scope["api_id"],"Name":scope["stack"]+"-api","ProtocolType":"HTTP",
                  "DisableExecuteApiEndpoint":True,"Tags":{"Purpose":"AssistantBridge","Feed":scope["stack"]}}
        self.api_children={"get_routes":[],"get_integrations":[],"get_stages":[],"get_authorizers":[]}
        self.lists={"list_aliases":("Aliases",[]),"list_event_source_mappings":("EventSourceMappings",[]),
                   "list_function_url_configs":("FunctionUrlConfigs",[]),
                   "list_function_event_invoke_configs":("FunctionEventInvokeConfigs",[])}
        self.versions=None; self.policy=None; self.concurrency=1; self.code={}; self.calls=[]
        for role,arn in zip(("dot","bot"),self.names["functions"]):
            self.code[arn]={"FunctionArn":arn,"FunctionName":scope["stack"]+"-"+role,"Role":self.names["roles"][role],
                "Version":"$LATEST","State":"Active","LastUpdateStatus":"Successful","Runtime":"python3.12",
                "Architectures":["arm64"],"Handler":"receiver.handler","Timeout":15,"RevisionId":"revision-"+role,
                "CodeSha256":base64.b64encode(bytes.fromhex(rel["zip_sha256"])).decode(),
                "Environment":{"Variables":{"ROLE":role,"TABLE_NAME":scope["stack"]+"-ledger","FEED_ID":scope["stack"],
                    "PILOT_START_EPOCH":str(scope["start"]),"PILOT_EXPIRES_AT":str(scope["end"]),
                    "PILOT_DISPATCH_ENABLED":"NO","RESOURCE_URL":"","JWT_SUBJECT":"private-fixture-not-output"}}}
        self.table={"TableArn":self.names["table"],"TableName":scope["stack"]+"-ledger","TableStatus":"ACTIVE",
                    "DeletionProtectionEnabled":True,"TableId":"table-fixture",
                    "KeySchema":[{"AttributeName":"pk","KeyType":"HASH"},{"AttributeName":"sk","KeyType":"RANGE"}]}
        self.ttl="DISABLED";self.rows=[{}, {}, {}];self.change=False;self.n=0
    def get_api(self,**kw):
        assert kw=={"ApiId":self.scope["api_id"]};self.calls.append(("get_api",kw))
        return copy.deepcopy(self.api)
    def __getattr__(self,name):
        if name in self.api_children:
            def call(**kw):
                assert kw=={"ApiId":self.scope["api_id"]};self.calls.append((name,kw))
                return {"Items":copy.deepcopy(self.api_children[name])}
            return call
        if name in self.lists:
            def call(**kw):
                assert kw["FunctionName"] in self.code;self.calls.append((name,kw))
                key,items=self.lists[name]; return {key:copy.deepcopy(items)}
            return call
        raise AttributeError(name)
    def get_function_configuration(self,**kw):
        return copy.deepcopy(self.code[kw["FunctionName"]])
    def list_versions_by_function(self,**kw):
        return {"Versions":copy.deepcopy(self.versions if self.versions is not None else
                 [{"Version":"$LATEST","FunctionArn":kw["FunctionName"]}])}
    def get_policy(self,**kw):
        assert kw["FunctionName"] in self.code
        if self.policy is None:raise Absent()
        if isinstance(self.policy,Exception):raise self.policy
        return copy.deepcopy(self.policy)
    def get_function_concurrency(self,**kw):
        assert kw["FunctionName"] in self.code;return {"ReservedConcurrentExecutions":self.concurrency}
    def describe_table(self,**kw):
        assert kw=={"TableName":self.table["TableName"]};return {"Table":copy.deepcopy(self.table)}
    def describe_time_to_live(self,**kw):
        assert kw=={"TableName":self.table["TableName"]};return {"TimeToLiveDescription":{"TimeToLiveStatus":self.ttl}}
    def transact_get_items(self,**kw):
        assert kw=={"TransactItems":[{"Get":{"TableName":self.table["TableName"],"Key":{"pk":{"S":"partner#"+self.scope["stack"]},"sk":{"S":sk}}}} for sk in c.SKS]}
        self.calls.append(("transact_get_items",kw));self.n+=1
        if self.change and self.n>1:self.table["TableId"]="replaced"
        return {"Responses":copy.deepcopy(self.rows)}
    def ledger_rows(self,dispatch="accepted",complete=True):
        pk="partner#"+self.scope["stack"];rid="12345678-1111-2222-3333-123456789abe";expiry=cf.NOW-1
        req={"pk":pk,"sk":"request","kind":"ping","request_id":rid,"expires_at":expiry,
             "request_digest":ledger.request_digest(rid,expiry),"dispatch_state":dispatch}
        receipt=ledger.Ledger(None,self.table["TableName"],self.scope["stack"])._receipt(
                req,ledger.result_digest(rid,req["request_digest"]))
        def encode(row):return {"Item":{k:{"N":str(v)} if type(v) is int else {"S":v} for k,v in row.items()}}
        self.rows=[encode(req),encode({"pk":pk,"sk":"result"}|receipt) if complete else {},
                   encode({"pk":pk,"sk":"outbox"}|receipt) if complete else {}]

class ClosureTests(unittest.TestCase):
    def setUp(self):
        x=cf.ChangeSetTests();x.setUp()
        self.cfn=x.provider;self.scope=x.scope;self.previous=x.previous;self.template=x.old
        for row in self.cfn.stack["Parameters"]:
            if row["ParameterKey"]=="PilotApproved":row["ParameterValue"]="YES"
        self.rt=Runtime(self.scope,self.previous)
        class MappingClient:
            def list_event_source_mappings(_,**kwargs):
                return self.rt.list_event_source_mappings(**kwargs)
        self.mapping=MappingClient()
    def inspect(self):
        return c.inspect(self.cfn,self.rt,self.rt,self.rt,self.scope,self.previous,self.cfn.sid,self.template,
                         mapping_client=self.mapping,first_handoff=True,now=cf.NOW)
    def test_closed_structure_not_inflight_or_authority(self):
        out=self.inspect()
        self.assertTrue(out["endpoint_closed"] and out["dispatch_disabled"])
        self.assertIsNone(out["no_inflight"]);self.assertIsNone(out["no_unknown_operations"])
        self.assertIsNone(out["sentinel_preserved"]);self.assertFalse(out["aws_action_authorized"])
        self.assertFalse(out["function_concurrency_zero"])
        self.assertEqual(out["ledger_witness"]["state"],"unused")
        self.assertNotIn("private-fixture-not-output",json.dumps(out))
        self.assertEqual(2,sum(1 for method,_ in self.rt.calls if method=="transact_get_items"))
    def test_zero_not_proof(self):
        self.rt.concurrency=0
        o=self.inspect();self.assertTrue(o["function_concurrency_zero"]);self.assertIsNone(o["no_inflight"])
    def test_api_must_physically_close(self):
        self.rt.api["DisableExecuteApiEndpoint"]=False
        with self.assertRaisesRegex(ValueError,"api_not_closed"):self.inspect()
    def test_api_pages_all(self):
        def routes(**kw):
            if "NextToken" not in kw:return {"Items":[],"NextToken":"page"}
            return {"Items":[{"RouteId":"unexpected"}]}
        self.rt.get_routes=routes
        with self.assertRaisesRegex(ValueError,"api_children_present"):self.inspect()
    def test_missing_page_not_empty(self):
        self.rt.get_stages=lambda **kw:{}
        with self.assertRaisesRegex(ValueError,"runtime_page_shape"):self.inspect()
    def test_repeated_page_not_empty(self):
        self.rt.get_authorizers=lambda **kw:{"Items":[],"NextToken":"repeat"}
        with self.assertRaisesRegex(ValueError,"runtime_page_token"):self.inspect()
    def test_lambda_dispatch(self):
        self.rt.code[self.rt.names["functions"][0]]["Environment"]["Variables"]["PILOT_DISPATCH_ENABLED"]="YES"
        with self.assertRaisesRegex(ValueError,"lambda_not_closed"):self.inspect()
    def test_lambda_old_binding_code(self):
        self.rt.code[self.rt.names["functions"][0]]["CodeSha256"]="other"
        with self.assertRaisesRegex(ValueError,"lambda_identity_configuration"):self.inspect()
    def test_lambda_policy(self):
        self.rt.policy={"Policy":"{}"}
        with self.assertRaisesRegex(ValueError,"lambda_resource_policy_present"):self.inspect()
        self.rt.policy=RuntimeError("access denied")
        with self.assertRaisesRegex(ValueError,"lambda_resource_policy_unknown"):self.inspect()
    def test_extra_invocation_surfaces(self):
        for method,(key,_) in list(self.rt.lists.items()):
            with self.subTest(method=method):
                self.rt.lists[method]=(key,[{"Name":"extra"}])
                with self.assertRaisesRegex(ValueError,"lambda_extra_invocation_surface"):self.inspect()
                self.rt.lists[method]=(key,[])
    def test_published_version(self):
        self.rt.versions=[{"Version":"1","FunctionArn":self.rt.names["functions"][0]+":1"}]
        with self.assertRaisesRegex(ValueError,"lambda_versions"):self.inspect()
    def test_ttl_must_remain_disabled(self):
        self.rt.ttl="ENABLED"
        with self.assertRaisesRegex(ValueError,"ledger_ttl_not_disabled"):self.inspect()
    def test_completed_expired_sentinel_still_real(self):
        self.rt.ledger_rows()
        current=self.inspect()["ledger_witness"];self.assertEqual(current["state"],"completed")
        # Separate fixture represents independently saved prior observation.
        previous=copy.deepcopy(current)
        self.assertTrue(c.compare_ledger_witness(current,previous)["sentinel_preserved"])
        self.assertFalse(c.compare_ledger_witness(current,previous)["aws_action_authorized"])
        self.rt.rows=[{}, {}, {}]
        with self.assertRaisesRegex(ValueError,"ledger_witness_changed"):
            c.compare_ledger_witness(self.inspect()["ledger_witness"],previous)
    def test_unknown_even_expired(self):
        for dispatch,complete,state in (("unknown",True,"dispatch_unknown"),("accepted",False,"accepted_incomplete")):
            self.rt.ledger_rows(dispatch,complete)
            current=self.inspect()["ledger_witness"];self.assertEqual(current["state"],state)
            with self.assertRaisesRegex(ValueError,"ledger_unresolved_operation"):
                c.compare_ledger_witness(current,copy.deepcopy(current))
    def test_partial_or_orphan(self):
        self.rt.ledger_rows();self.rt.rows[2]={}
        with self.assertRaisesRegex(ValueError,"ledger_partial_receipt"):self.inspect()
        self.rt.rows[0]={}
        with self.assertRaisesRegex(ValueError,"ledger_orphan_receipt"):self.inspect()
    def test_corrupt_receipt_rejected(self):
        self.rt.ledger_rows();self.rt.rows[2]["Item"]["result_digest"]["S"]="0"*64
        with self.assertRaisesRegex(ValueError,"ledger_receipt_mismatch"):self.inspect()
    def test_table_identity_changed(self):
        self.rt.change=True
        with self.assertRaisesRegex(ValueError,"ledger_table_changed"):self.inspect()
    def test_witness_replacement(self):
        a=self.inspect()["ledger_witness"];b=copy.deepcopy(a);b["table_id"]="different"
        with self.assertRaisesRegex(ValueError,"ledger_witness_changed"):c.compare_ledger_witness(a,b)

if __name__=="__main__":unittest.main()
