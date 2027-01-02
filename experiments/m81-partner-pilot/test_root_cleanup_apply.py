"""Offline fake AWS only: exact owner cleanup with no blind retries."""
from pathlib import Path
from unittest.mock import patch
from contextlib import redirect_stdout
import io,unittest
import bootstrap_owner as o
import bootstrap_policy as p
import bootstrap_staged as s
import root_cleanup_inventory as c
import root_cleanup_apply as a
from test_root_cleanup import InventoryTests,InventoryFake,S

class CleanupFake(InventoryFake):
    def arm(self):
        b=s.read_json(self.out/"binding.json"); self.b=b; self.n=p.names(b)
        self.user_grants=set(self.n["grants"].values())
        self.role_grants=set(self.n["deployment_policies"].values())
        self.policies={x for k in ("bounds","grants","deployment_policies") for x in self.n[k].values()}
        self.versions={(self.n["zipkey"],b["zip_version"]),(self.n["tplkey"],b["template_version"])}
        self.role=True;self.pool=True;self.api=True;self.bucket=True;self.inline={"AssistantBridgePreflight"}
        self.changed=False;self.write_steps=[];self.fail_write=None
    def call(self,step,*argv,write=False,not_found=None):
        if not self.inventory or not hasattr(self,"changed"):
            return super().call(step,*argv,write=write,not_found=not_found)
        if write:
            self.changed=True;self.write_steps.append(step)
            if self.fail_write==step:raise o.Stop("outcome unknown")
            arg=lambda key:argv[argv.index(key)+1]
            if step=="detach_old_admin_grant":self.user_grants.remove(arg("--policy-arn"))
            elif step=="detach_old_deployment_policy":self.role_grants.remove(arg("--policy-arn"))
            elif step=="delete_exact_deployment_role":assert not self.role_grants;self.role=False
            elif step=="delete_exact_policy":self.policies.remove(arg("--policy-arn"))
            elif step=="delete_exact_object_version":self.versions.remove((arg("--key"),arg("--version-id")))
            elif step=="delete_exact_bucket":assert not self.versions;self.bucket=False
            elif step=="delete_exact_pool":self.pool=False
            elif step=="delete_exact_api":self.api=False
            elif step=="delete_exact_preflight_inline":self.inline.remove(arg("--policy-name"))
            else:raise AssertionError(step)
            return {}
        if not self.changed:return super().call(step,*argv,write=write,not_found=not_found)
        arn=argv[argv.index("--policy-arn")+1] if "--policy-arn" in argv else None
        by={
            "admin_grants_removed":{"AttachedPolicies":[{"PolicyArn":v} for v in self.user_grants]},
            "deployment_policies_removed":{"AttachedPolicies":[{"PolicyArn":v} for v in self.role_grants]},
            "deployment_inline_recheck":{"PolicyNames":[]},"deployment_profiles_recheck":{"InstanceProfiles":[]},
            "deployment_role_absence":None if not self.role else {"Role":{}},
            "policy_consumers_recheck":{"PolicyUsers":[],"PolicyRoles":[],"PolicyGroups":[]},
            "policy_recheck":{"Policy":{"Arn":arn,"DefaultVersionId":"v1"}},
            "policy_version_recheck":{"Versions":[{"VersionId":"v1","IsDefaultVersion":True}]},
            "policy_absence":None if arn not in self.policies else {"Policy":{}},
            "bucket_versions_recheck":{"Versions":[{"Key":k,"VersionId":v} for k,v in self.versions]},
            "multipart_recheck":{"Uploads":[]},"bucket_absence":None if not self.bucket else {},
            "pool_recheck":{"UserPool":{"DeletionProtection":"INACTIVE","UserPoolTags":{"Purpose":"AssistantBridge","Feed":S}}},
            "pool_absence":None if not self.pool else {"UserPool":{}},
            "api_deployments_recheck":{"Items":[]},"api_absence":None if not self.api else {"ApiId":self.b["api_id"]},
            "inline_names_recheck":{"PolicyNames":list(self.inline)},"admin_inline_removed":{"PolicyNames":list(self.inline)},
            "final_policies":{"Policies":[{"Arn":v,"PolicyName":v.split("/")[-1]} for v in self.policies]},
            "final_roles":{"Roles":[{"RoleName":S+"-deployment"}] if self.role else []},
            "final_apis":{"Items":[{"ApiId":self.b["api_id"]}] if self.api else []},
            "final_pools":{"UserPools":[{"Id":self.b["pool_id"]}] if self.pool else []},
            "final_buckets":{"Buckets":[{"Name":self.b["bucket"]}] if self.bucket else []},
            "final_admin":{"User":{"Arn":self.b["admin_arn"]}},"final_mfa":{"MFADevices":[{}]},
            "final_admin_grants":{"AttachedPolicies":[{"PolicyArn":v} for v in self.user_grants]},
            "final_admin_inline":{"PolicyNames":list(self.inline)},
            "final_quota":{"AccountLimit":{"UnreservedConcurrentExecutions":1000}},
        }
        if step=="policy_document_recheck":return {"PolicyVersion":{"Document":s.read_json(self.out/(arn.split("/")[-1][len(S)+1:]+".json"))}}
        if step=="inline_doc_recheck":return {"PolicyDocument":{"Statement":[{"Effect":"Allow","Action":sorted(o.PREFLIGHT_ACTIONS),"Resource":"*","Condition":{"StringEquals":{"aws:RequestedRegion":p.REGION}}}]}}
        if step=="pool_empty_recheck":
            k={"list-user-pool-clients":"UserPoolClients","list-users":"Users","list-resource-servers":"ResourceServers",
               "list-identity-providers":"Providers","list-groups":"Groups","list-cimd-policies":"CIMDPolicies"}[argv[1]]
            return {k:[]}
        if step in by:return by[step]
        return super().call(step,*argv,write=write,not_found=not_found)

class ApplyTests(unittest.TestCase):
    def setUp(self):
        # Build real synthetic sealed history using the original fixture, then
        # transfer its fake state into a strictly local teardown simulation.
        self.fixture=InventoryTests(methodName="test_success")
        self.fixture.setUp();self.addCleanup(self.fixture.doCleanups)
        self.out=self.fixture.out;old=self.fixture.fake
        self.fake=CleanupFake(self.out);self.fake.assets=old.assets;self.fake.inventory=True;self.fake.arm()
        with patch.object(c,"STACK",S):
            plan,b,files,expected=c.load_history(self.out)
        v=c.inspect(self.fake,plan,b,files,expected,self.out)
        self.digest=s.sha(v);s.sealed_write(self.out/"cleanup-inventory-fixture.json",v)
    def execute(self,ask):
        with patch.object(c,"STACK",S),redirect_stdout(io.StringIO()):
            a.cleanup(self.out,self.fake,self.digest,ask=ask,sleep=lambda _:None)
    def approved(self,_):return "CLEANUP "+S+" "+self.digest
    def test_exact_cleanup(self):
        self.execute(self.approved)
        self.assertFalse(self.fake.role or self.fake.pool or self.fake.api or self.fake.bucket)
        self.assertFalse(self.fake.user_grants or self.fake.role_grants or self.fake.policies or self.fake.versions or self.fake.inline)
        self.assertEqual(23,len(self.fake.write_steps))
        self.assertEqual("cleanup_verified",s.read_json(self.out/"cleanup.verified.json")["stage"])
        self.assertEqual(1000,s.read_json(self.out/"cleanup.verified.json")["quota"])
    def test_confirmation_declined(self):
        with self.assertRaises(o.Stop):self.execute(lambda _:"yes")
        self.assertFalse(self.fake.write_steps)
        self.assertFalse((self.out/"cleanup.attempted.json").exists())
    def test_recheck_after_confirmation(self):
        def changed(_):
            self.fake.mutation=("bucket_pending_multipart",{"Uploads":[{}]});return self.approved(_)
        with self.assertRaises(o.Stop):self.execute(changed)
        self.assertFalse(self.fake.write_steps)
    def test_unknown_write_refuses_replay(self):
        self.fake.fail_write="delete_exact_policy"
        with self.assertRaises(o.Stop):self.execute(self.approved)
        self.assertTrue((self.out/"cleanup.attempted.json").exists())
        count=len(self.fake.write_steps)
        with self.assertRaises(o.Stop):self.execute(self.approved)
        self.assertEqual(count,len(self.fake.write_steps))
        self.assertFalse((self.out/"cleanup.verified.json").exists())
    def test_wrong_review_digest(self):
        self.digest="0"*64
        with self.assertRaises(o.Stop):self.execute(self.approved)
        self.assertFalse(self.fake.write_steps)

if __name__=="__main__":unittest.main()
