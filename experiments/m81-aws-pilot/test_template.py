"""Offline independent expected pilot inventory and mutation tests; no AWS APIs."""
import base64, copy, hashlib, json, re, tempfile, unittest, zipfile
from pathlib import Path
from package_candidate import build, PINS
TEMPLATE=Path(__file__).with_name("template.json")
R=lambda x:{"Ref":x}
A=lambda x:{"Fn::GetAtt":[x,"Arn"]}
S=lambda x:{"Fn::Sub":x}
ROLES={"Publisher":{"dynamodb:GetItem","dynamodb:PutItem","dynamodb:UpdateItem","dynamodb:ConditionCheckItem"},"Analyst":{"dynamodb:GetItem","dynamodb:Query","dynamodb:UpdateItem","dynamodb:PutItem"}}
CORE={"Ledger",*[n+s for n in ROLES for s in ("Logs","Role","Function")]}
INGRESS={"Api","ApiStage",*[n+s for n in ROLES for s in ("Authorizer","Integration","Route","GetRoute","Invoke","GetInvoke")]}
PARAMS={"PilotFeed","PilotStartEpoch","PilotEndEpoch","ArtifactBucket","ArtifactKey","ArtifactVersion","AllowedEditionDigests",*[n+k for n in ROLES for k in ("Issuer","Audience","Subject","Scope")]}
def load():return json.loads(TEMPLATE.read_text())
def validate_core(t):
    ps=t["Parameters"];rs=t["Resources"]
    assert set(ps)==PARAMS|{"PilotApproved","IngressEnabled"}
    for key in PARAMS:assert "Default" not in ps[key]
    for gate in ["PilotApproved","IngressEnabled"]:
        assert ps[gate]["Default"]=="NO" and set(ps[gate]["AllowedValues"])=={"NO","YES"}
    a=ps["AllowedEditionDigests"]
    assert a["AllowedPattern"]==r"^[0-9a-f]{64}(?:,[0-9a-f]{64}){0,15}$" and a["MinLength"]==64 and a["MaxLength"]==1040
    assert re.fullmatch(a["AllowedPattern"],",".join(["a"*64]*16))
    assert not any(re.fullmatch(a["AllowedPattern"], x) for x in ["","A"*64,"a"*63,", ".join(["b"*64]*2),",".join(["a"*64]*17)])
    assert t["Rules"]["ApprovalRequired"]["Assertions"][0]["Assert"]=={"Fn::Equals":[R("PilotApproved"),"YES"]}
    assert [a["Assert"] for a in t["Rules"]["DistinctCallerContracts"]["Assertions"]]==[
        {"Fn::Not":[{"Fn::Equals":[R("Publisher"+k),R("Analyst"+k)]}]} for k in ["Audience","Subject","Scope"]]
    assert t["Conditions"]=={"PilotResourcesEnabled":{"Fn::And":[{"Fn::Equals":[R("PilotApproved"),"YES"]},{"Fn::Equals":[R("AWS::Region"),"ap-northeast-1"]}]},"PilotIngressEnabled":{"Fn::And":[{"Condition":"PilotResourcesEnabled"},{"Fn::Equals":[R("IngressEnabled"),"YES"]}]}}
    assert "Transform" not in t and set(rs)==CORE|INGRESS
    for x in CORE:assert rs[x]["Condition"]=="PilotResourcesEnabled"
    for x in INGRESS:assert rs[x]["Condition"]=="PilotIngressEnabled"
    assert all(v["DeletionPolicy"]==v["UpdateReplacePolicy"]=="Delete" for v in rs.values())
    def props(n,typ):
        assert rs[n]["Type"]==typ
        return rs[n]["Properties"]
    db=props("Ledger","AWS::DynamoDB::Table")
    assert db["BillingMode"]=="PAY_PER_REQUEST" and db["TableClass"]=="STANDARD" and db["DeletionProtectionEnabled"] is False
    assert db["AttributeDefinitions"]==[{"AttributeName":v,"AttributeType":"S"} for v in ("pk","sk")]
    assert db["KeySchema"]==[{"AttributeName":"pk","KeyType":"HASH"},{"AttributeName":"sk","KeyType":"RANGE"}]
    assert set(db)=={"BillingMode","TableClass","DeletionProtectionEnabled","AttributeDefinitions","KeySchema","Tags"}
    api=props("Api","AWS::ApiGatewayV2::Api")
    assert api["ProtocolType"]=="HTTP" and set(api)=={"Name","ProtocolType","Tags","Description"}
    stage=props("ApiStage","AWS::ApiGatewayV2::Stage")
    assert stage["ApiId"]==R("Api") and stage["StageName"]=="pilot" and stage["AutoDeploy"]
    assert stage["DefaultRouteSettings"]=={"DetailedMetricsEnabled":False,"ThrottlingRateLimit":1,"ThrottlingBurstLimit":2}
    assert set(stage)=={"ApiId","StageName","AutoDeploy","DefaultRouteSettings","Tags"}
    assert set(rs["ApiStage"]["DependsOn"])=={n+s for n in ROLES for s in ("Route","GetRoute","Invoke","GetInvoke")}
    for n,actions in ROLES.items():
        role=n.lower();iam=props(n+"Role","AWS::IAM::Role")
        assert set(iam)=={"AssumeRolePolicyDocument","Policies","Tags"}
        assert iam["AssumeRolePolicyDocument"]=={"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"Service":"lambda.amazonaws.com"},"Action":"sts:AssumeRole"}]}
        assert len(iam["Policies"])==1
        d,l=iam["Policies"][0]["PolicyDocument"]["Statement"]
        assert d["Effect"]=="Allow" and set(d["Action"])==actions and d["Resource"]==A("Ledger")
        assert d["Condition"]=={"ForAllValues:StringEquals":{"dynamodb:LeadingKeys":[S("FEED#${PilotFeed}")]},"Null":{"dynamodb:LeadingKeys":"false"}}
        assert l["Effect"]=="Allow" and set(l["Action"])=={"logs:CreateLogStream","logs:PutLogEvents"}
        assert l["Resource"]==S("arn:${AWS::Partition}:logs:${AWS::Region}:${AWS::AccountId}:log-group:${"+n+"Logs}:log-stream:*")
        log=props(n+"Logs","AWS::Logs::LogGroup");assert log["RetentionInDays"]==7 and set(log)=={"RetentionInDays","Tags"}
        f=props(n+"Function","AWS::Lambda::Function")
        assert set(f)=={"Runtime","Architectures","MemorySize","Timeout","ReservedConcurrentExecutions","Handler","Role","Code","Environment","LoggingConfig","Tags"}
        assert (f["Runtime"],f["Architectures"],f["MemorySize"],f["Timeout"],f["ReservedConcurrentExecutions"])==("python3.12",["arm64"],128,10,1)
        assert f["Handler"]=="receiver.handler" and f["Role"]==A(n+"Role")
        assert f["Code"]=={"S3Bucket":R("ArtifactBucket"),"S3Key":R("ArtifactKey"),"S3ObjectVersion":R("ArtifactVersion")}
        assert f["Environment"]["Variables"]=={"TABLE_NAME":R("Ledger"),"PILOT_ROLE":role,"PILOT_FEED":R("PilotFeed"),"PILOT_START_EPOCH":R("PilotStartEpoch"),"PILOT_END_EPOCH":R("PilotEndEpoch"),"JWT_ISSUER":R(n+"Issuer"),"JWT_AUDIENCE":R(n+"Audience"),"JWT_SUBJECT":R(n+"Subject"),"JWT_SCOPE":R(n+"Scope"),"PILOT_MAX_EDITIONS":"100","PILOT_ALLOWED_DIGESTS":R("AllowedEditionDigests")}
        assert f["LoggingConfig"]=={"LogFormat":"JSON","ApplicationLogLevel":"ERROR","SystemLogLevel":"INFO","LogGroup":R(n+"Logs")}
        assert props(n+"Authorizer","AWS::ApiGatewayV2::Authorizer")=={"ApiId":R("Api"),"Name":n+"Jwt","AuthorizerType":"JWT","IdentitySource":["$request.header.Authorization"],"JwtConfiguration":{"Audience":[R(n+"Audience")],"Issuer":R(n+"Issuer")}}
        assert props(n+"Integration","AWS::ApiGatewayV2::Integration")=={"ApiId":R("Api"),"IntegrationType":"AWS_PROXY","IntegrationMethod":"POST","PayloadFormatVersion":"2.0","IntegrationUri":A(n+"Function"),"TimeoutInMillis":12000}
        for method,prefix in [("POST",""),("GET","Get")]:
            assert props(n+prefix+"Route","AWS::ApiGatewayV2::Route")=={"ApiId":R("Api"),"RouteKey":method+" /mcp/"+role,"AuthorizationType":"JWT","AuthorizerId":R(n+"Authorizer"),"AuthorizationScopes":[R(n+"Scope")],"Target":S("integrations/${"+n+"Integration}")}
            assert props(n+prefix+"Invoke","AWS::Lambda::Permission")=={"Action":"lambda:InvokeFunction","FunctionName":A(n+"Function"),"Principal":"apigateway.amazonaws.com","SourceAccount":R("AWS::AccountId"),"SourceArn":S("arn:${AWS::Partition}:execute-api:${AWS::Region}:${AWS::AccountId}:${Api}/pilot/"+method+"/mcp/"+role)}


EVENT_PARAMS={"EventsEnabled","EventCallbackHost","EventScheduleEnabled","EventScheduleStartUtc","EventScheduleEndUtc"}
EVENT_BASE={"EventTable","EventKey"}
EVENT_WORKER={"EventWorker","EventWorkerRole","EventWorkerLogs","EventWorkerAsyncConfig"}
EVENT_SCHED={"EventSchedule","EventScheduleGroup","EventSchedulerRole"}
EVENT_OUTS={"EventTableName","EventKeyArn","EventWorkerName","EventWorkerLogGroup","EventScheduleName","EventScheduleGroupName"}
EVENT_ENV={"PILOT_EVENTS_ENABLED","EVENT_TABLE_NAME","EVENT_KEY_ARN","EVENT_CALLBACK_HOST"}
EVENT_RULES={"EventsRequireExactHost","EventScheduleRequiresActivation"}
EVENT_CONDS={"PilotEventsEnabled","PilotEventIngressEnabled","PilotEventScheduleEnabled"}
IF=lambda cond,x,y:{"Fn::If":[cond,x,y]}
C=lambda x:{"Condition":x}
E=lambda x,y:{"Fn::Equals":[x,y]}
N=lambda x:{"Fn::Not":[x]}
AND=lambda *x:{"Fn::And":list(x)}

def validate_events(t):
    ps=t["Parameters"];r=t["Resources"]
    assert set(ps)==PARAMS|{"PilotApproved","IngressEnabled"}|EVENT_PARAMS
    for n in ["EventsEnabled","EventScheduleEnabled"]:
        assert ps[n]["Default"]=="NO" and set(ps[n]["AllowedValues"])=={"NO","YES"}
    h=ps["EventCallbackHost"]
    assert h["Default"]=="" and h["MaxLength"]==253
    assert re.fullmatch(h["AllowedPattern"],"callback.example.invalid")
    for bad in ["https://callback.example.invalid","caller.example.invalid:443","evil.test.","eViL.test","127.0.0.1","localhost","user@host.test","host.test/a","a..b.test","*.test"]:
        assert not re.fullmatch(h["AllowedPattern"],bad),bad
    for n in ["EventScheduleStartUtc","EventScheduleEndUtc"]:
        assert ps[n]["Default"]=="1970-01-01T00:00:00Z" and ps[n]["MaxLength"]==20
        assert re.fullmatch(ps[n]["AllowedPattern"],"2026-12-29T00:00:00Z")
        assert not re.fullmatch(ps[n]["AllowedPattern"],"1970-01-01")
    assert t["Rules"]["EventsRequireExactHost"]["RuleCondition"]==E(R("EventsEnabled"),"YES")
    assert t["Rules"]["EventsRequireExactHost"]["Assertions"][0]["Assert"]==N(E(R("EventCallbackHost"),""))
    assert t["Rules"]["EventScheduleRequiresActivation"]["RuleCondition"]==E(R("EventScheduleEnabled"),"YES")
    assert t["Rules"]["EventScheduleRequiresActivation"]["Assertions"][0]["Assert"]==AND(E(R("EventsEnabled"),"YES"),E(R("IngressEnabled"),"YES"),N(E(R("EventScheduleStartUtc"),"1970-01-01T00:00:00Z")),N(E(R("EventScheduleEndUtc"),"1970-01-01T00:00:00Z")),N(E(R("EventScheduleStartUtc"),R("EventScheduleEndUtc"))))
    assert t["Conditions"]["PilotEventsEnabled"]==AND(C("PilotResourcesEnabled"),E(R("EventsEnabled"),"YES"))
    assert t["Conditions"]["PilotEventIngressEnabled"]==AND(C("PilotEventsEnabled"),C("PilotIngressEnabled"))
    assert t["Conditions"]["PilotEventScheduleEnabled"]==AND(C("PilotEventIngressEnabled"),E(R("EventScheduleEnabled"),"YES"))
    assert set(r)==CORE|INGRESS|EVENT_BASE|EVENT_WORKER|EVENT_SCHED
    for group,gate in [(EVENT_BASE,"PilotEventsEnabled"),(EVENT_WORKER,"PilotEventIngressEnabled"),(EVENT_SCHED,"PilotEventScheduleEnabled")]:
        assert all(r[n]["Condition"]==gate and r[n]["DeletionPolicy"]==r[n]["UpdateReplacePolicy"]=="Delete" for n in group)
    def props(n,typ):
        assert r[n]["Type"]==typ
        return r[n]["Properties"]
    assert props("EventTable","AWS::DynamoDB::Table")==r["Ledger"]["Properties"]
    key=props("EventKey","AWS::KMS::Key")
    assert key["KeySpec"]=="SYMMETRIC_DEFAULT" and key["KeyUsage"]=="ENCRYPT_DECRYPT" and key["Enabled"] is True
    assert key["EnableKeyRotation"] is False and key["PendingWindowInDays"]==7 and key["MultiRegion"] is False
    # Key-local resource policy enables account IAM, not a runtime wildcard identity.
    assert key["KeyPolicy"]=={"Version":"2012-10-17","Statement":[{"Sid":"EnableAccountIAMKeyAdministration","Effect":"Allow","Principal":{"AWS":S("arn:${AWS::Partition}:iam::${AWS::AccountId}:root")},"Action":"kms:*","Resource":"*"}]}
    def ddb(n,acts,sid):
        return {"Sid":sid,"Effect":"Allow","Action":acts,"Resource":A(n),"Condition":{"ForAllValues:StringEquals":{"dynamodb:LeadingKeys":[S("FEED#${PilotFeed}")]},"Null":{"dynamodb:LeadingKeys":"false"}}}
    def kms(action):
        return {"Sid":"DedicatedEnvelope"+action,"Effect":"Allow","Action":["kms:"+action],"Resource":A("EventKey"),"Condition":{"StringEquals":{"kms:EncryptionContext:m81_feed":R("PilotFeed")},"ForAllValues:StringEquals":{"kms:EncryptionContextKeys":["m81_feed","m81_subscription","m81_generation","m81_actor"]},"Null":{"kms:EncryptionContext:m81_subscription":"false","kms:EncryptionContext:m81_generation":"false","kms:EncryptionContext:m81_actor":"false"}}}
    assert len(r["AnalystRole"]["Properties"]["Policies"])==2
    assert r["AnalystRole"]["Properties"]["Policies"][1]==IF("PilotEventsEnabled",{"PolicyName":"EventSubscriptionOnly","PolicyDocument":{"Version":"2012-10-17","Statement":[ddb("EventTable",["dynamodb:GetItem","dynamodb:PutItem"],"DedicatedEventFeed"),ddb("Ledger",["dynamodb:ConditionCheckItem"],"NewsSequenceFence"),kms("Encrypt")]}},R("AWS::NoValue"))
    aenv=r["AnalystFunction"]["Properties"]["Environment"]["Variables"]
    assert {k:aenv[k] for k in EVENT_ENV}=={"PILOT_EVENTS_ENABLED":IF("PilotEventsEnabled","YES","NO"),"EVENT_TABLE_NAME":IF("PilotEventsEnabled",R("EventTable"),R("AWS::NoValue")),"EVENT_KEY_ARN":IF("PilotEventsEnabled",A("EventKey"),R("AWS::NoValue")),"EVENT_CALLBACK_HOST":IF("PilotEventsEnabled",R("EventCallbackHost"),R("AWS::NoValue"))}
    # The publisher role and environment remain fully validated by validate_core.
    assert props("EventWorkerLogs","AWS::Logs::LogGroup")["RetentionInDays"]==7
    wrole=props("EventWorkerRole","AWS::IAM::Role")
    assert wrole["AssumeRolePolicyDocument"]=={"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"Service":"lambda.amazonaws.com"},"Action":"sts:AssumeRole"}]}
    assert wrole["Policies"]==[{"PolicyName":"EventDispatchOnly","PolicyDocument":{"Version":"2012-10-17","Statement":[ddb("EventTable",["dynamodb:GetItem","dynamodb:PutItem","dynamodb:ConditionCheckItem"],"DedicatedEventFeed"),ddb("Ledger",["dynamodb:GetItem","dynamodb:Query"],"ReadNewsOnly"),kms("Decrypt"),{"Sid":"DedicatedWorkerLogStreams","Effect":"Allow","Action":["logs:CreateLogStream","logs:PutLogEvents"],"Resource":S("arn:${AWS::Partition}:logs:${AWS::Region}:${AWS::AccountId}:log-group:${EventWorkerLogs}:log-stream:*")}]}}]
    w=props("EventWorker","AWS::Lambda::Function")
    assert set(w)=={"Runtime","Architectures","MemorySize","Timeout","ReservedConcurrentExecutions","Handler","Role","Code","Environment","LoggingConfig","Tags"}
    assert (w["Runtime"],w["Architectures"],w["MemorySize"],w["Timeout"],w["ReservedConcurrentExecutions"],w["Handler"],w["Role"])==("python3.12",["arm64"],128,10,1,"events.dispatch_handler",A("EventWorkerRole"))
    expected_env={k:aenv[k] for k in ["TABLE_NAME","PILOT_FEED","PILOT_START_EPOCH","PILOT_END_EPOCH","JWT_ISSUER","JWT_AUDIENCE","JWT_SUBJECT","JWT_SCOPE","PILOT_ALLOWED_DIGESTS","PILOT_MAX_EDITIONS"]}
    expected_env.update({"PILOT_EVENTS_ENABLED":"YES","EVENT_TABLE_NAME":R("EventTable"),"EVENT_KEY_ARN":A("EventKey"),"EVENT_CALLBACK_HOST":R("EventCallbackHost")})
    assert w["Environment"]["Variables"]==expected_env
    assert w["Code"]==r["AnalystFunction"]["Properties"]["Code"]
    assert w["LoggingConfig"]=={"LogFormat":"JSON","ApplicationLogLevel":"ERROR","SystemLogLevel":"INFO","LogGroup":R("EventWorkerLogs")}
    assert props("EventWorkerAsyncConfig","AWS::Lambda::EventInvokeConfig")=={"FunctionName":R("EventWorker"),"Qualifier":"$LATEST","MaximumRetryAttempts":0,"MaximumEventAgeInSeconds":60}
    assert set(props("EventScheduleGroup","AWS::Scheduler::ScheduleGroup"))=={"Tags"}
    sr=props("EventSchedulerRole","AWS::IAM::Role")
    assert sr["AssumeRolePolicyDocument"]=={"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"Service":"scheduler.amazonaws.com"},"Action":"sts:AssumeRole","Condition":{"StringEquals":{"aws:SourceAccount":R("AWS::AccountId")},"ArnEquals":{"aws:SourceArn":A("EventScheduleGroup")}}}]}
    assert sr["Policies"]==[{"PolicyName":"InvokeDedicatedWorkerOnly","PolicyDocument":{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":["lambda:InvokeFunction"],"Resource":A("EventWorker")}]}}]
    assert props("EventSchedule","AWS::Scheduler::Schedule")=={"GroupName":R("EventScheduleGroup"),"FlexibleTimeWindow":{"Mode":"OFF"},"ScheduleExpression":"rate(1 minute)","ScheduleExpressionTimezone":"UTC","StartDate":R("EventScheduleStartUtc"),"EndDate":R("EventScheduleEndUtc"),"State":"ENABLED","Target":{"Arn":A("EventWorker"),"RoleArn":A("EventSchedulerRole"),"Input":"{}","RetryPolicy":{"MaximumRetryAttempts":0,"MaximumEventAgeInSeconds":60}}}
    assert r["EventSchedule"]["DependsOn"]=="EventWorkerAsyncConfig"

def validate(t):
    validate_events(t)
    # Strip only reviewed optional fields, then run original independent checks.
    old=copy.deepcopy(t)
    for group,names in [("Resources",EVENT_BASE|EVENT_WORKER|EVENT_SCHED),("Parameters",EVENT_PARAMS),("Rules",EVENT_RULES),("Conditions",EVENT_CONDS),("Outputs",EVENT_OUTS)]:
        for n in names:old[group].pop(n)
    old["Resources"]["AnalystRole"]["Properties"]["Policies"].pop()
    for n in EVENT_ENV:old["Resources"]["AnalystFunction"]["Properties"]["Environment"]["Variables"].pop(n)
    validate_core(old)

class ContractTest(unittest.TestCase):
    def test_exact_inventory_and_contract(self):validate(load())
    def mutation(self,mut):
        t=load();mut(t)
        with self.assertRaises(AssertionError):validate(t)
    def test_no_anon_route_or_public_get(self):
        for n in ["PublisherRoute","AnalystGetRoute"]:
            self.mutation(lambda t:t["Resources"][n]["Properties"].update(AuthorizationType="NONE"))
    def test_wrong_scope_or_invocation(self):
        for k,v in [("AuthorizerId",R("PublisherAuthorizer")),("AuthorizationScopes",[R("PublisherScope")]),("Target",S("integrations/${PublisherIntegration}"))]:
            self.mutation(lambda t:t["Resources"]["AnalystRoute"]["Properties"].update({k:v}))
    def test_no_wildcard_invoke(self):
        self.mutation(lambda t:t["Resources"]["PublisherInvoke"]["Properties"].update(SourceArn="*"))
    def test_no_scan_or_unbound_feed(self):
        self.mutation(lambda t:t["Resources"]["AnalystRole"]["Properties"]["Policies"][0]["PolicyDocument"]["Statement"][0]["Action"].append("dynamodb:Scan"))
        self.mutation(lambda t:t["Resources"]["PublisherRole"]["Properties"]["Policies"][0]["PolicyDocument"]["Statement"][0].update(Resource="*"))
        self.mutation(lambda t:t["Resources"]["PublisherRole"]["Properties"]["Policies"][0]["PolicyDocument"]["Statement"][0]["Condition"].pop("Null"))
    def test_no_extra_dispatch_or_public_lambda(self):
        for typ in ["AWS::Events::Rule","AWS::Lambda::Url"]:
            self.mutation(lambda t:t["Resources"].update(Extra={"Type":typ}))
    def test_no_open_gates(self):
        for n in ["PilotApproved","IngressEnabled"]:
            self.mutation(lambda t:t["Parameters"][n].update(Default="YES"))
        self.mutation(lambda t:t["Resources"]["Api"].update(Condition="PilotResourcesEnabled"))
    def test_no_paid_storage_or_wide_logging(self):
        self.mutation(lambda t:t["Resources"]["Ledger"]["Properties"].update(PointInTimeRecoverySpecification={}))
        self.mutation(lambda t:t["Resources"]["ApiStage"]["Properties"].update(AccessLogSettings={}))
    def test_version_fixed(self):
        self.mutation(lambda t:t["Resources"]["PublisherFunction"]["Properties"]["Code"].pop("S3ObjectVersion"))
    def test_no_unbounded_processing(self):
        self.mutation(lambda t:t["Resources"]["PublisherFunction"]["Properties"].update(ReservedConcurrentExecutions=100))
        self.mutation(lambda t:t["Resources"]["PublisherFunction"]["Properties"]["Environment"]["Variables"].update(PILOT_MAX_EDITIONS="10000"))
    def test_allowlist_mandatory_and_bounded(self):
        self.mutation(lambda t:t["Parameters"]["AllowedEditionDigests"].update(Default=""))
        self.mutation(lambda t:t["Parameters"]["AllowedEditionDigests"].update(MaxLength=100000))
        self.mutation(lambda t:t["Resources"]["PublisherFunction"]["Properties"]["Environment"]["Variables"].pop("PILOT_ALLOWED_DIGESTS"))
    def test_package_pins_integrity_and_determinism(self):
        with tempfile.TemporaryDirectory() as tmp:
            r=Path(tmp);src=r/"src";src.mkdir();deps=r/"deps";deps.mkdir()
            (src/"requirements.txt").write_text("\n".join(k+"=="+v for k,v in PINS.items()))
            for n in ["event_store","events","ledger","receiver","safe_webhook","signing"]:(src/(n+".py")).write_text("pass\n")
            (src/".env").write_text("not shipped")
            for n,v in PINS.items():
                norm=n.replace("-","_");meta=deps/(norm+"-"+v+".dist-info");meta.mkdir()
                files={meta/"METADATA":f"Name: {n}\nVersion: {v}\n",meta/"WHEEL":"Tag: py3-none-any\n",deps/(norm+".py"):"x=1\n"}
                for f,text in files.items():f.write_text(text)
                def record(file):
                    data=file.read_bytes(); h=base64.urlsafe_b64encode(hashlib.sha256(data).digest()).decode().rstrip("=")
                    return f"{file.relative_to(deps).as_posix()},sha256={h},{len(data)}"
                rec=meta/"RECORD";rec.write_text("\n".join(record(f) for f in files)+"\n"+rec.relative_to(deps).as_posix()+",,\n")
            p,d=build(src,r/"out",deps)
            self.assertEqual(hashlib.sha256(p.read_bytes()).hexdigest(),d)
            with zipfile.ZipFile(p) as a:
                self.assertTrue(all(n in a.namelist() for n in ["event_store.py","events.py","ledger.py","receiver.py","safe_webhook.py","signing.py","boto3.py"]));self.assertNotIn(".env",a.namelist());self.assertIsNone(a.testzip())
            self.assertEqual((p,d),build(src,r/"out",deps))
            (deps/"untracked.txt").write_text("extra")
            with self.assertRaises(ValueError):build(src,r/"out",deps)
            (deps/"untracked.txt").unlink();(deps/"boto3.py").write_text("tampered")
            with self.assertRaises(ValueError):build(src,r/"out",deps)


    def test_default_events_off_and_separate_schedule_gate(self):
        for k in ["EventsEnabled","EventScheduleEnabled"]:
            self.mutation(lambda t:t["Parameters"][k].update(Default="YES"))
        self.mutation(lambda t:t["Resources"]["EventWorker"].update(Condition="PilotResourcesEnabled"))
        self.mutation(lambda t:t["Resources"]["EventSchedule"].update(Condition="PilotEventIngressEnabled"))
        self.mutation(lambda t:t["Rules"]["EventsRequireExactHost"]["Assertions"][0].update(Assert=True))
        self.mutation(lambda t:t["Rules"]["EventScheduleRequiresActivation"]["Assertions"][0].update(Assert=True))
    def test_no_analyst_decrypt_or_publisher_event_authority(self):
        self.mutation(lambda t:t["Resources"]["AnalystRole"]["Properties"]["Policies"][1]["Fn::If"][1]["PolicyDocument"]["Statement"][2]["Action"].append("kms:Decrypt"))
        self.mutation(lambda t:t["Resources"]["PublisherRole"]["Properties"]["Policies"].append({"PolicyName":"EventAccess"}))
    def test_worker_read_only_news_and_exact_kms_context(self):
        self.mutation(lambda t:t["Resources"]["EventWorkerRole"]["Properties"]["Policies"][0]["PolicyDocument"]["Statement"][1]["Action"].append("dynamodb:UpdateItem"))
        self.mutation(lambda t:t["Resources"]["EventWorkerRole"]["Properties"]["Policies"][0]["PolicyDocument"]["Statement"][2]["Condition"]["Null"].pop("kms:EncryptionContext:m81_actor"))
        self.mutation(lambda t:t["Resources"]["EventWorkerRole"]["Properties"]["Policies"][0]["PolicyDocument"]["Statement"][2].update(Resource="*"))
    def test_scheduler_invocation_and_retry_bound(self):
        self.mutation(lambda t:t["Resources"]["EventSchedulerRole"]["Properties"]["AssumeRolePolicyDocument"]["Statement"][0]["Condition"]["ArnEquals"].update({"aws:SourceArn":"*"}))
        self.mutation(lambda t:t["Resources"]["EventSchedule"]["Properties"]["Target"]["RetryPolicy"].update(MaximumRetryAttempts=2))
        self.mutation(lambda t:t["Resources"]["EventSchedule"]["Properties"].pop("EndDate"))
        self.mutation(lambda t:t["Resources"]["EventWorkerAsyncConfig"]["Properties"].update(MaximumRetryAttempts=2))
    def test_event_key_deletion_and_callback_no_widening(self):
        self.mutation(lambda t:t["Resources"]["EventKey"]["Properties"].update(PendingWindowInDays=30))
        self.mutation(lambda t:t["Parameters"]["EventCallbackHost"].update(AllowedPattern=".*"))
        self.mutation(lambda t:t["Resources"]["EventTable"]["Properties"].update(StreamSpecification={}))

if __name__=="__main__":unittest.main(verbosity=2)
