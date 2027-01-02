"""Offline only: exercise original sealed stages, then root read-only inventory."""
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch
from contextlib import redirect_stdout
import io,json,tempfile,os,unittest
import bootstrap_owner as o
import bootstrap_policy as p
import bootstrap_staged as s
import root_cleanup_inventory as c
from test_bootstrap_staged import Fake,B,S,ACCOUNT,ROOT

class InventoryFake(Fake):
    def __init__(self,out):
        super().__init__(out); self.inventory=False; self.mutation=None
    def call(self,step,*argv,write=False,not_found=None):
        if not self.inventory:
            return super().call(step,*argv,write=write,not_found=not_found)
        assert not write, "inventory must never write"
        self.calls.append((step,write,argv))
        if self.mutation and step==self.mutation[0]:
            return self.mutation[1]
        b=s.read_json(self.out/"binding.json"); n=p.names(b)
        arns={x for group in ("bounds","deployment_policies","grants") for x in n[group].values()}
        arn=argv[argv.index("--policy-arn")+1] if "--policy-arn" in argv else None
        by_step={
            "root_identity":{"Account":ACCOUNT,"Arn":f"arn:aws:iam::{ACCOUNT}:root"},
            "root_account_summary":{"SummaryMap":{"AccountMFAEnabled":1,"AccountAccessKeysPresent":0}},
            "admin_identity":{"User":{"Arn":B["admin_arn"]}},
            "admin_mfa":{"MFADevices":[{}]},
            "admin_keys":{"AccessKeyMetadata":[]},"admin_groups":{"Groups":[]},
            "admin_attachments":{"AttachedPolicies":[{"PolicyArn":x} for x in n["grants"].values()]},
            "admin_inline_names":{"PolicyNames":["AssistantBridgePreflight"]},
            "admin_preflight_document":{"PolicyDocument":{"Statement":[{"Effect":"Allow","Action":sorted(o.PREFLIGHT_ACTIONS),
                   "Resource":"*","Condition":{"StringEquals":{"aws:RequestedRegion":p.REGION}}}]}},
            "api_name_inventory":{"Items":[{"Name":S+"-api","ApiId":b["api_id"]}]},
            "api_empty_deployments":{"Items":[]},
            "pool_name_inventory":{"UserPools":[{"Name":S+"-identity","Id":b["pool_id"]}]},
            "pool_exact":{"UserPool":{"DeletionProtection":"INACTIVE","UserPoolTags":{"Purpose":"AssistantBridge","Feed":S}}},
            "pool_empty_Providers":{"Providers":[]},"pool_empty_Groups":{"Groups":[]},"pool_empty_CIMDPolicies":{"CIMDPolicies":[]},
            "bucket_versions":{"Versions":[{"Key":n["zipkey"],"VersionId":b["zip_version"]},
                                         {"Key":n["tplkey"],"VersionId":b["template_version"]}]},
            "bucket_pending_multipart":{"Uploads":[]},
            "deployment_role":{"Role":{"Arn":n["cfrole"],"AssumeRolePolicyDocument":s.read_json(self.out/"deployment-trust.json")}},
            "deployment_attachments":{"AttachedPolicies":[{"PolicyArn":x} for x in n["deployment_policies"].values()]},
            "deployment_inline":{"PolicyNames":[]},"deployment_profiles":{"InstanceProfiles":[]},
            "policy_inventory":{"Policies":[{"Arn":x,"PolicyName":x.split("/")[-1]} for x in arns]},
            "policy_exact":{"Policy":{"Arn":arn,"DefaultVersionId":"v1"}},
            "policy_versions":{"Versions":[{"VersionId":"v1","IsDefaultVersion":True}]},
            "policy_consumers":{"PolicyUsers":[{"UserName":"admin"}] if arn in n["grants"].values() else [],
                                "PolicyRoles":[{"RoleName":S+"-deployment"}] if arn in n["deployment_policies"].values() else [],
                                "PolicyGroups":[]},
            "policy_boundaries":{"PolicyUsers":[],"PolicyRoles":[],"PolicyGroups":[]},
            "runtime_role_absent":None,"runtime_lambda_absent":None,"stack_absent":None,"table_absent":None,
            "webhook_parameter_metadata":{"Parameters":[]},"runtime_log_inventory":{"logGroups":[]},
            "quota":{"AccountLimit":{"UnreservedConcurrentExecutions":1000}},
        }
        if step=="policy_document":return {"PolicyVersion":{"Document":s.read_json(self.out/(arn.split("/")[-1][len(S)+1:]+".json"))}}
        if step in by_step:return by_step[step]
        return super().call(step,*argv,write=write,not_found=not_found)

class InventoryTests(unittest.TestCase):
    def setUp(self):
        tmp=tempfile.TemporaryDirectory();self.addCleanup(tmp.cleanup)
        umask=os.umask(0o077);self.addCleanup(os.umask,umask)
        root=Path(tmp.name);self.bundle=root/"bundle";self.bundle.mkdir()
        self.out=root/"private";self.out.mkdir()
        for v in ("template.json","iam-boundaries.json"):(self.bundle/v).write_bytes((ROOT/v).read_bytes())
        (self.bundle/"partner-pilot.zip").write_bytes(b"fixture original bundle")
        self.args=SimpleNamespace(bundle=self.bundle,output=self.out,stack=S,days=1,identity_mode="cognito",
          git_commit=c.FIXED,template_sha256=p.digest(self.bundle/"template.json"),
          boundary_sha256=p.digest(self.bundle/"iam-boundaries.json"),zip_sha256=p.digest(self.bundle/"partner-pilot.zip"))
        self.fake=InventoryFake(self.out)
        self.now=1800000000
        with patch.object(s.time,"time",side_effect=lambda:self.now), patch.object(o,"preflight",return_value=(ACCOUNT,B["admin_arn"])),redirect_stdout(io.StringIO()):
            s.prepare(self.args,self.fake)
            s.closed(self.out,self.fake,ask=lambda _:"CREATE-CLOSED "+S)
            self.now+=s.VERSIONING_WAIT_SECONDS
            s.artifacts(self.out,self.fake,ask=lambda _:"STAGE-ARTIFACTS "+S)
            s.delegate(self.out,self.fake,ask=lambda _:"DELEGATE "+S)
        self.fake.calls.clear();self.fake.inventory=True
    def run_inventory(self):
        with patch.object(c,"STACK",S):
            plan,b,files,expected=c.load_history(self.out)
        return c.inspect(self.fake,plan,b,files,expected,self.out)
    def test_success(self):
        v=self.run_inventory()
        self.assertEqual("closed_exact_inventory_only",v["result"])
        self.assertEqual(9,len(v["all_policies"]))
        self.assertEqual(4,len(v["admin_grants"]))
        self.assertEqual(2,len(v["object_versions"]))
        self.assertEqual(["AssistantBridgePreflight"],v["preflight_inline"])
        self.assertFalse(any(w for _,w,_ in self.fake.calls))
    def test_rejects_changed_remote_state(self):
        negatives=[
            ("root_identity",{"Account":"999999999999","Arn":"arn:aws:iam::999999999999:root"}),
            ("admin_attachments",{"AttachedPolicies":[]}),
            ("api_empty_deployments",{"Items":[{}]}),
            ("pool_empty_CIMDPolicies",{"CIMDPolicies":[{}]}),
            ("bucket_versions",{"Versions":[]}),
            ("bucket_pending_multipart",{"Uploads":[{}]}),
            ("policy_versions",{"Versions":[{"VersionId":"v1","IsDefaultVersion":True},{"VersionId":"v2"}]}),
            ("policy_consumers",{"PolicyUsers":[{"UserName":"unexpected"}]}),
            ("policy_boundaries",{"PolicyRoles":[{"RoleName":"unrelated"}]}),
            ("runtime_lambda_absent","Unexpected"),("stack_absent",["unexpected"]),
            ("webhook_parameter_metadata",{"Parameters":[{}]}),
            ("runtime_log_inventory",{"logGroups":[{}]})]
        for item in negatives:
            with self.subTest(step=item[0]):
                self.fake.mutation=item
                with self.assertRaises(o.Stop): self.run_inventory()
                self.assertFalse(any(w for _,w,_ in self.fake.calls))
    def test_rejects_changed_historical_seal(self):
        v=s.read_json(self.out/"delegation.verified.json");v["binding_hash"]="0"*64
        p.write(self.out/"delegation.verified.json",v)
        with patch.object(c,"STACK",S),self.assertRaises(o.Stop):c.load_history(self.out)
    def test_readonly_guard(self):
        with self.assertRaises(o.Stop):c.ReadOnly(self.fake).call("bad","iam","delete-policy","--policy-arn","irrelevant")
        self.assertFalse(self.fake.calls)

if __name__=="__main__":unittest.main()
