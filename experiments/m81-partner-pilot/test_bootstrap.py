"""Offline policy/template/owner harness. Fake AWS runner only."""
import copy
import json
import tempfile
from pathlib import Path
import unittest
from unittest.mock import patch
from types import SimpleNamespace
import bootstrap_policy as p
import bootstrap_owner as o
import prepare_operator as a

ROOT=Path(__file__).resolve().parent
BOUND=json.loads((ROOT/"iam-boundaries.json").read_text())
TEMPLATE=json.loads((ROOT/"template.json").read_text())
B={"account":"123456789012","stack":"assistant-bridge-p1-abcdefghij",
   "api_id":"abc123abcd","bucket":"assistant-bridge-abcdefghij-artifacts",
   "zip_sha256":"1"*64,"zip_version":"fixture-1","template_sha256":"2"*64,"template_version":"fixture-2",
   "start":1800000000,"end":1800003600,"admin_arn":"arn:aws:iam::123456789012:user/admin",
   "pool_id":"ap-northeast-1_fixture"}

def statements(policies,prefix):
    return [s for k,v in policies.items() if k.startswith(prefix) for s in v["Statement"]]
def actions(st):
    a=st.get("Action",[]);return a if type(a) is list else [a]
def resources(st):
    r=st.get("Resource",[]);return r if type(r) is list else [r]

class PolicyTests(unittest.TestCase):
    def setUp(self):
        self.ps=p.make_policies(B,BOUND);self.n=p.names(B)
    def test_template_locks_resource_parameters(self):
        t=p.render_template(TEMPLATE,B)
        self.assertEqual(TEMPLATE["Resources"],t["Resources"])
        self.assertEqual(TEMPLATE["Conditions"],t["Conditions"])
        self.assertEqual(TEMPLATE["Rules"],t["Rules"])
        self.assertNotIn("Api",t["Resources"])
        self.assertEqual([B["api_id"]],t["Parameters"]["ApiId"]["AllowedValues"])
        self.assertEqual([B["stack"]],t["Parameters"]["FeedId"]["AllowedValues"])
        self.assertEqual([B["zip_version"]],t["Parameters"]["ArtifactVersion"]["AllowedValues"])
        for name in p.GATES:
            self.assertEqual(TEMPLATE["Parameters"][name],t["Parameters"][name])
            self.assertEqual("NO",t["Parameters"][name]["Default"])
        self.assertEqual([self.n["url"]+"/mcp/dot"],t["Parameters"]["DotAudience"]["AllowedValues"])
        self.assertEqual([self.n["url"]+"/mcp/bot/operate"],t["Parameters"]["BotScope"]["AllowedValues"])
    def test_names_no_milestone_deployed(self):
        self.assertNotIn("m81",json.dumps(TEMPLATE).lower())
        self.assertNotIn("m81",json.dumps(self.ps).lower())
        self.assertNotIn("m81",json.dumps(self.n).lower())
    def test_exact_api_no_collection_wide(self):
        for st in statements(self.ps,"deployment")+statements(self.ps,"operator"):
            for r in resources(st):
                if ":apigateway:" in r:
                    self.assertIn(self.n["api"],r)
                    self.assertNotIn("/apis/*",r)
        for st in statements(self.ps,"deployment"):
            if "apigateway:POST" in actions(st):
                self.assertNotIn(self.n["api"],resources(st))
    def test_root_boundaries_enforced_create_and_put(self):
        for role in ("dot","bot"):
            st=next(s for s in statements(self.ps,"deployment") if s.get("Sid")=="CreateAndSet"+role.title()+"Role")
            self.assertEqual([self.n["roles"][role]],resources(st))
            self.assertEqual(self.n["bounds"][role],st["Condition"]["StringEquals"]["iam:PermissionsBoundary"])
            self.assertIn("iam:PutRolePolicy",actions(st))
            bound=self.ps[role+"-boundary"]
            for allow in [s for s in bound["Statement"] if s["Effect"]=="Allow"]:
                self.assertEqual(p.iso(B["end"]),allow["Condition"]["DateLessThan"]["aws:CurrentTime"])
        denied={"iam:DeleteRolePermissionsBoundary","iam:PutRolePermissionsBoundary","iam:UpdateAssumeRolePolicy",
                "iam:CreatePolicyVersion","iam:SetDefaultPolicyVersion","iam:AttachRolePolicy"}
        self.assertFalse(set(a for s in statements(self.ps,"deployment") for a in actions(s))&denied)
    def test_operator_grants_no_mutation_no_escalation(self):
        op=statements(self.ps,"operator")
        denied={"iam:CreateRole","iam:CreatePolicy","iam:CreatePolicyVersion","iam:SetDefaultPolicyVersion",
                "iam:PutRolePolicy","iam:PutUserPolicy","iam:AttachUserPolicy","iam:AttachRolePolicy",
                "iam:UpdateAssumeRolePolicy","iam:PutRolePermissionsBoundary","iam:DeleteRolePermissionsBoundary",
                "iam:DeleteUserPolicy","iam:DeleteUser","s3:PutObject","cognito-idp:CreateUserPool"}
        self.assertFalse(set(a for s in op for a in actions(s))&denied)
        self.assertTrue(all(s["Condition"]["Bool"]["aws:MultiFactorAuthPresent"]=="true" for s in op))
        self.assertTrue(all(s["Condition"]["DateLessThan"]["aws:CurrentTime"] in (p.iso(B["end"]),p.iso(B["end"]+86400)) for s in op))
        detach=next(s for s in op if "iam:DetachUserPolicy" in actions(s))
        self.assertEqual([B["admin_arn"]],resources(detach))
        self.assertEqual(set(self.n["grants"].values()),set(detach["Condition"]["ArnEquals"]["iam:PolicyARN"]))
        self.assertEqual({"Service":"cloudformation.amazonaws.com"},self.ps["deployment-trust"]["Statement"][0]["Principal"])
    def test_changeset_pins_template_and_role(self):
        op=statements(self.ps,"operator")
        cs=next(s for s in op if "cloudformation:CreateChangeSet" in actions(s))
        self.assertEqual([self.n["stack"]],resources(cs))
        c=cs["Condition"]["StringEquals"]
        self.assertEqual(self.n["tplurl"],c["cloudformation:TemplateUrl"])
        self.assertEqual(self.n["cfrole"],c["cloudformation:RoleArn"])
        self.assertNotIn("cloudformation:CreateStack",[a for s in op for a in actions(s)])
        self.assertNotIn("cloudformation:UpdateStack",[a for s in op for a in actions(s)])
    def test_cleanup_is_bounded_not_disabled_by_pilot_end(self):
        op=statements(self.ps,"operator")
        close=next(s for s in op if s["Sid"]=="DisableExactEndpoint")
        self.assertEqual("true",close["Condition"]["Bool"]["apigateway:Request/DisableExecuteApiEndpoint"])
        self.assertEqual(p.iso(B["end"]+86400),close["Condition"]["DateLessThan"]["aws:CurrentTime"])
        open_=next(s for s in op if s["Sid"]=="EnableExactEndpoint")
        self.assertEqual("false",open_["Condition"]["Bool"]["apigateway:Request/DisableExecuteApiEndpoint"])
        self.assertEqual(p.iso(B["end"]),open_["Condition"]["DateLessThan"]["aws:CurrentTime"])
    def test_s3_exact_versions_and_no_overwrite(self):
        for st in statements(self.ps,"deployment")+statements(self.ps,"operator"):
            if set(actions(st))&{"s3:GetObjectVersion","s3:DeleteObjectVersion"}:
                r=resources(st)
                self.assertEqual(1,len(r));self.assertIn(r[0],[self.n["ziparn"],self.n["tplarn"]])
                self.assertEqual(B["zip_version"] if r[0]==self.n["ziparn"] else B["template_version"],
                                 st["Condition"]["StringEquals"]["s3:VersionId"])
    def test_external_identity_excludes_cognito_grant(self):
        b={**B,"pool_id":None};ps=p.make_policies(b,BOUND)
        self.assertNotIn("operator-identity",ps)
        self.assertNotIn("cognito-idp:",json.dumps(ps))
    def test_bad_identifiers_rejected(self):
        for k,v in (("account","123*"),("stack","m81-partner-test"),("api_id","../bad"),("zip_version","null"),
                    ("admin_arn","arn:aws:iam::999999999999:user/admin"),("end",B["start"]+8*86400)):
            with self.subTest(k=k):
                with self.assertRaises(ValueError):p.make_policies({**B,k:v},BOUND)
    def test_policy_limits_max_supported_input(self):
        b={**B,"stack":"assistant-bridge-p1-"+"x"*12,"api_id":"a"*32,"zip_version":"x"*256,
           "template_version":"y"*256,"bucket":"assistant-bridge-"+"x"*45}
        for data in p.make_policies(b,BOUND).values():
            self.assertLessEqual(len(json.dumps(data,separators=(",",":"))),6144)

class OperatorTests(unittest.TestCase):
    def test_phase_params_exact_and_separate(self):
        auth={"DotSubject":"dot-fixture","BotSubject":"bot-fixture"}
        for phase,values in a.PHASE_VALUES.items():
            args={x["ParameterKey"]:x["ParameterValue"] for x in a.make_parameters(B,auth,phase)}
            self.assertEqual(list(values),[args[x] for x in ("MetadataEnabled","IngressEnabled","DispatchEnabled")])
            self.assertEqual(B["api_id"],args["ApiId"])
            self.assertEqual(p.names(B)["url"]+"/mcp/dot",args["DotAudience"])
            self.assertEqual("dot-fixture",args["DotSubject"])
    def test_auth_same_subject_or_secret_rejected(self):
        for val in ({"DotSubject":"same","BotSubject":"same"},{"DotSubject":"a","BotSubject":"b","token":"forbidden"}):
            with self.assertRaises(ValueError):a.make_parameters(B,val,"initial")
    def test_cleanup_detach_order(self):
        env=a.shell_env(B)
        self.assertIn("OPERATOR_GRANTS=(",env)
        self.assertTrue(env.rstrip().endswith("assistant-bridge-p1-abcdefghij-operator-cleanup)"))
    def test_external_issuer_verified_https(self):
        b={**B,"pool_id":None}; auth={"DotIssuer":"https://issuer.example","DotSubject":"dot","DotScope":"bridge/dot",
            "BotIssuer":"https://issuer.example","BotSubject":"bot","BotScope":"bridge/bot"}
        self.assertEqual("NO",{x["ParameterKey"]:x["ParameterValue"] for x in a.make_parameters(b,auth,"initial")}["DispatchEnabled"])
        with self.assertRaises(ValueError):a.make_parameters(b,{**auth,"DotIssuer":"http://example"},"initial")

class OwnerTests(unittest.TestCase):
    def test_fake_aws_write_unknown_no_replay(self):
        calls=[]
        def runner(cmd,**kwargs):
            calls.append(cmd);self.assertEqual("1",kwargs["env"]["AWS_MAX_ATTEMPTS"])
            return SimpleNamespace(returncode=1,stdout="",stderr="timed out sensitive error")
        with tempfile.TemporaryDirectory() as tmp:
            d=Path(tmp)/"journal"
            owner=o.Owner(d,runner)
            with self.assertRaises(o.Stop):
                owner.call("create_closed_api","apigatewayv2","create-api",write=True)
            self.assertEqual(1,len(calls))
            ev=[json.loads(s) for s in d.read_text().splitlines()]
            self.assertEqual(["attempted","failed_or_unknown"],[v["status"] for v in ev])
            self.assertNotIn("sensitive",d.read_text())
    def test_api_mismatch_never_adopt(self):
        class Fake:
            def call(self,*a,**k):
                return {"ApiId":B["api_id"],"Name":"wrong","ProtocolType":"HTTP","DisableExecuteApiEndpoint":True}
        with self.assertRaises(o.Stop):o.verify_api(Fake(),B["stack"],B["api_id"])
    def test_preflight_reject_non_root_before_any_mutation(self):
        class Fake:
            def __init__(self):self.calls=[]
            def call(self,*args,**kwargs):
                self.calls.append(args);return {"Account":B["account"],"Arn":B["admin_arn"]}
        f=Fake()
        with self.assertRaises(o.Stop):o.preflight(f)
        self.assertEqual(1,len(f.calls))
    def test_full_owner_workflow_uses_fake_only_and_stays_closed(self):
        import contextlib,io,base64,hashlib
        with tempfile.TemporaryDirectory() as tmp:
            d=Path(tmp); bundle=d/"bundle";bundle.mkdir();out=d/"private";out.mkdir()
            for name in ("template.json","iam-boundaries.json"):(bundle/name).write_bytes((ROOT/name).read_bytes())
            (bundle/"partner-pilot.zip").write_bytes(b"synthetic zip fixture only")
            args=SimpleNamespace(bundle=bundle,output=out,stack=B["stack"],days=1,identity_mode="cognito",
                  template_sha256=p.digest(bundle/"template.json"),boundary_sha256=p.digest(bundle/"iam-boundaries.json"),
                  zip_sha256=p.digest(bundle/"partner-pilot.zip"))
            class Fake:
                def __init__(self):self.calls=[];self.zip=None;self.tpl=None;self.attach_role=[];self.attach_user=[]
                def note(self,*a,**k):pass
                def record(self,*a,**k):pass
                def call(self,step,*argv,write=False,not_found=None):
                    self.calls.append((step,write,argv))
                    if step in ("stack_collision","bucket_collision","role_collision"):return None
                    if step in ("api_inventory","pool_inventory","policy_inventory"):return {}
                    if step=="create_closed_api":return {"ApiId":B["api_id"]}
                    if step=="closed_api_readback":return {"ApiId":B["api_id"],"Name":B["stack"]+"-api","ProtocolType":"HTTP","DisableExecuteApiEndpoint":True,
                         "Tags":{"Purpose":"AssistantBridge","Feed":B["stack"]}}
                    if step.startswith("empty_"):return {}
                    if step=="create_closed_identity":return {"UserPool":{"Id":B["pool_id"]}}
                    if step=="closed_identity_readback":return {"UserPool":{"Id":B["pool_id"],"Name":B["stack"]+"-identity","UserPoolTier":"ESSENTIALS",
                         "AdminCreateUserConfig":{"AllowAdminCreateUserOnly":True}}}
                    if step=="bucket_region":return {"LocationConstraint":p.REGION}
                    if step=="bucket_block_read":return {"PublicAccessBlockConfiguration":{"BlockPublicAcls":True,"IgnorePublicAcls":True,"BlockPublicPolicy":True,"RestrictPublicBuckets":True}}
                    if step=="bucket_versioning_read":return {"Status":"Enabled"}
                    if step in ("stage_zip","stage_template"):
                        f=Path(argv[argv.index("--body")+1]);v="fixture-"+("zip" if step.endswith("zip") else "tpl")
                        setattr(self,"zip" if step.endswith("zip") else "tpl",(f,v));return {"VersionId":v}
                    if step in ("stage_zip_head","stage_template_head"):
                        f,v=self.zip if step=="stage_zip_head" else self.tpl;raw=f.read_bytes()
                        return {"VersionId":v,"ChecksumSHA256":base64.b64encode(hashlib.sha256(raw).digest()).decode(),"ContentLength":len(raw)}
                    if step.startswith("validate_policy_"):return {"findings":[]}
                    if step.startswith("create_policy_"):
                        name=argv[argv.index("--policy-name")+1]
                        return {"Policy":{"Arn":f"arn:aws:iam::{B['account']}:policy/assistant-bridge/{name}"}}
                    if step=="policy_default_version":return {"Policy":{"DefaultVersionId":"v1"}}
                    if step=="policy_document_readback":
                        arn=argv[argv.index("--policy-arn")+1];name=arn.split("/")[-1][len(B["stack"])+1:]
                        return {"PolicyVersion":{"Document":json.loads((out/(name+".json")).read_text())}}
                    if step=="create_deployment_role":return {"Role":{"Arn":p.names(B)["cfrole"]}}
                    if step=="trust_readback":return {"Role":{"AssumeRolePolicyDocument":json.loads((out/"deployment-trust.json").read_text())}}
                    if step=="attach_deployment_policy":self.attach_role.append({"PolicyArn":argv[-1]});return {}
                    if step=="deployment_role_readback":return {"AttachedPolicies":self.attach_role}
                    if step=="attach_finite_operator_grant":self.attach_user.append({"PolicyArn":argv[-1]});return {}
                    if step=="operator_readback":return {"AttachedPolicies":self.attach_user}
                    if write:return {}
                    raise AssertionError("unexpected step "+step)
            declined=Fake()
            with patch("bootstrap_owner.preflight",return_value=(B["account"],B["admin_arn"])),patch("builtins.input",return_value="NO"),contextlib.redirect_stdout(io.StringIO()):
                with self.assertRaises(o.Stop):o.run(args,declined)
            self.assertFalse(any(write for _,write,_ in declined.calls))
            f=Fake()
            with patch("bootstrap_owner.preflight",return_value=(B["account"],B["admin_arn"])),patch("builtins.input",return_value="CREATE "+B["stack"]),contextlib.redirect_stdout(io.StringIO()):
                o.run(args,f)
            writes=[(step,argv) for step,flag,argv in f.calls if flag]
            self.assertEqual("create_closed_api",writes[0][0])
            self.assertIn("--disable-execute-api-endpoint",writes[0][1])
            self.assertEqual("attach_finite_operator_grant",writes[-1][0])
            self.assertFalse(any(step in ("enable_api","create_stack","put_secret","create_route") for step,_ in writes))
            self.assertEqual(4,len(f.attach_user))
            self.assertEqual(3,len(f.attach_role))
            self.assertEqual(B["api_id"],json.loads((out/"binding.json").read_text())["api_id"])
    def test_existing_artifact_hash_mismatch_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            d=Path(tmp)
            for n in ("template.json","iam-boundaries.json","partner-pilot.zip"):(d/n).write_text("fixture")
            with self.assertRaises(o.Stop):o.local_artifacts(d,{n:"0"*64 for n in ("template.json","iam-boundaries.json","partner-pilot.zip")})

if __name__=="__main__":unittest.main(verbosity=2)
