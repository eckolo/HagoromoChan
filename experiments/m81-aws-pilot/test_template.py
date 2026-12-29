"""Offline independent expected pilot inventory and mutation tests; no AWS APIs."""
import base64, hashlib, json, re, tempfile, unittest, zipfile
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
def validate(t):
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
            for n in ["ledger","receiver"]:(src/(n+".py")).write_text("pass\n")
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
                self.assertIn("ledger.py",a.namelist());self.assertIn("boto3.py",a.namelist());self.assertNotIn(".env",a.namelist());self.assertIsNone(a.testzip())
            self.assertEqual((p,d),build(src,r/"out",deps))
            (deps/"untracked.txt").write_text("extra")
            with self.assertRaises(ValueError):build(src,r/"out",deps)
            (deps/"untracked.txt").unlink();(deps/"boto3.py").write_text("tampered")
            with self.assertRaises(ValueError):build(src,r/"out",deps)

if __name__=="__main__":unittest.main(verbosity=2)
