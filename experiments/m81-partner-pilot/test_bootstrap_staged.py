"""Owner stages exercised only by a scripted fake AWS provider."""
from __future__ import annotations
import base64
import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import bootstrap_policy as p
import bootstrap_owner as o
import bootstrap_staged as s
from test_bootstrap import B

ROOT=Path(__file__).resolve().parent
S=B["stack"]; ACCOUNT=B["account"]; BUCKET=S+"-artifacts"

class Fake:
    def __init__(self,out):
        self.out=out;self.calls=[];self.assets={};self.attach_role=[];self.attach_user=[]
        self.fail=None;self.invalid=None
    def record(self,*args,**kwargs):pass
    def note(self,*args,**kwargs):pass
    def call(self,step,*argv,write=False,not_found=None):
        self.calls.append((step,write,argv))
        if self.fail==step: raise o.Stop("uncertain "+step)
        if step in ("stack_collision","bucket_collision","role_collision"):return None
        if step in ("api_inventory","pool_inventory","policy_inventory"):return {}
        if step=="create_closed_api":return {"ApiId":B["api_id"]}
        if step=="closed_api_readback":return {"ApiId":B["api_id"],"Name":S+"-api","ProtocolType":"HTTP",
            "DisableExecuteApiEndpoint":self.invalid!="api_open","Tags":{"Purpose":"AssistantBridge","Feed":S}}
        if step.startswith("empty_"):return {"Items":[1]} if self.invalid==step else {}
        if step=="create_closed_identity":return {"UserPool":{"Id":B["pool_id"]}}
        if step=="closed_identity_readback":return {"UserPool":{"Id":B["pool_id"],"Name":S+"-identity",
            "UserPoolTier":"ESSENTIALS","AdminCreateUserConfig":{"AllowAdminCreateUserOnly":self.invalid!="pool_open"}}}
        if step in ("bucket_region","stage_bucket_region"):return {"LocationConstraint":p.REGION}
        if step in ("bucket_block_read","stage_bucket_block_read"):
            return {"PublicAccessBlockConfiguration":{"BlockPublicAcls":True,"IgnorePublicAcls":True,
             "BlockPublicPolicy":True,"RestrictPublicBuckets":self.invalid!="bucket_public"}}
        if step in ("bucket_versioning_read","stage_bucket_versioning"):
            return {"Status":"Suspended" if self.invalid=="bucket_versioning" else "Enabled"}
        if step=="stage_bucket_ownership":
            return {"OwnershipControls":{"Rules":[{"ObjectOwnership":"ObjectWriter" if self.invalid=="bucket_owner" else "BucketOwnerEnforced"}]}}
        if step.startswith("stage_pool_empty_"):
            key=step[len("stage_pool_empty_"):]
            return {key:[1] if self.invalid==step else []}
        if step=="stage_empty_bucket":return {"IsTruncated":False,"Versions":[1] if self.invalid=="bucket_nonempty" or self.assets else []}
        if step=="stage_bucket_encryption":
            return {"ServerSideEncryptionConfiguration":{"Rules":[{"ApplyServerSideEncryptionByDefault":{"SSEAlgorithm":"AES256"}}]}}
        if step in ("stage_zip","stage_template"):
            path=Path(argv[argv.index("--body")+1]);key=argv[argv.index("--key")+1]
            raw=path.read_bytes();version="fixture-"+("zip" if step=="stage_zip" else "template")
            self.assets[key]=(raw,version)
            return {"VersionId":version}
        if step in ("stage_zip_head","stage_template_head","stage_zip_readback","stage_template_readback"):
            key=argv[argv.index("--key")+1];raw,v=self.assets[key]
            digest=base64.b64encode(hashlib.sha256(raw).digest()).decode()
            return {"VersionId":"wrong" if self.invalid=="version" else v,
                "ChecksumSHA256":digest,"ContentLength":len(raw)}
        if step.startswith("validate_policy_"):return {"findings":[]}
        if step.startswith("create_policy_"):
            name=argv[argv.index("--policy-name")+1]
            return {"Policy":{"Arn":f"arn:aws:iam::{ACCOUNT}:policy/assistant-bridge/{name}"}}
        if step=="policy_default_version":return {"Policy":{"DefaultVersionId":"v1"}}
        if step=="policy_document_readback":
            name=argv[argv.index("--policy-arn")+1].split("/")[-1][len(S)+1:]
            return {"PolicyVersion":{"Document":json.loads((self.out/(name+".json")).read_text())}}
        if step=="create_deployment_role":return {"Role":{"Arn":p.names(B)["cfrole"]}}
        if step=="trust_readback":return {"Role":{"AssumeRolePolicyDocument":json.loads((self.out/"deployment-trust.json").read_text())}}
        if step=="attach_deployment_policy":self.attach_role.append({"PolicyArn":argv[-1]});return {}
        if step=="deployment_role_readback":return {"AttachedPolicies":self.attach_role}
        if step=="attach_finite_operator_grant":self.attach_user.append({"PolicyArn":argv[-1]});return {}
        if step=="operator_readback":return {"AttachedPolicies":self.attach_user}
        if write:return {}
        raise AssertionError("unexpected "+step)

class StagedTests(unittest.TestCase):
    def setUp(self):
        self.tmp=tempfile.TemporaryDirectory();self.addCleanup(self.tmp.cleanup)
        self.old_umask=os.umask(0o077);self.addCleanup(os.umask,self.old_umask)
        directory=Path(self.tmp.name)
        self.bundle=directory/"bundle";self.bundle.mkdir()
        self.out=directory/"private";self.out.mkdir(mode=0o700)
        for name in ("template.json","iam-boundaries.json"):(self.bundle/name).write_bytes((ROOT/name).read_bytes())
        (self.bundle/"partner-pilot.zip").write_bytes(b"synthetic fixture only")
        self.args=SimpleNamespace(bundle=self.bundle,output=self.out,stack=S,days=1,identity_mode="cognito",
            git_commit="a"*40,template_sha256=p.digest(self.bundle/"template.json"),
            boundary_sha256=p.digest(self.bundle/"iam-boundaries.json"),zip_sha256=p.digest(self.bundle/"partner-pilot.zip"))
        self.fake=Fake(self.out)
        self.now=1800000000
        self.clock_patch=patch.object(s.time,"time",side_effect=lambda:self.now)
        self.clock_patch.start();self.addCleanup(self.clock_patch.stop)
        self.patch=patch.object(o,"preflight",return_value=(ACCOUNT,B["admin_arn"]))
        self.patch.start();self.addCleanup(self.patch.stop)
        self.redirect=contextlib.redirect_stdout(io.StringIO());self.redirect.__enter__();self.addCleanup(self.redirect.__exit__,None,None,None)
    def writes(self):return [step for step,write,_ in self.fake.calls if write]
    def ready(self):s.prepare(self.args,self.fake)
    def physical(self):s.closed(self.out,self.fake,ask=lambda _: "CREATE-CLOSED "+S)
    def upload(self):s.artifacts(self.out,self.fake,ask=lambda _: "STAGE-ARTIFACTS "+S)
    def close(self):
        self.physical();self.now+=s.VERSIONING_WAIT_SECONDS;self.upload()
    def delegate(self):s.delegate(self.out,self.fake,ask=lambda _: "DELEGATE "+S)
    def test_independent_success_and_conditional_put(self):
        self.ready()
        self.assertEqual([],self.writes())
        self.assertFalse((self.out/"closed.attempted.json").exists())
        with self.assertRaises(o.Stop):s.closed(self.out,self.fake,ask=lambda _:"no")
        self.assertEqual([],self.writes())
        self.close()
        closed=self.writes()
        self.assertIn("create_closed_api",closed)
        self.assertNotIn("create_deployment_role",closed)
        self.assertFalse(any(x.startswith("attach_") for x in closed))
        for step,write,args in self.fake.calls:
            if step in ("stage_zip","stage_template"):
                self.assertEqual("*",args[args.index("--if-none-match")+1])
                self.assertEqual(ACCOUNT,args[args.index("--expected-bucket-owner")+1])
        self.assertTrue((self.out/"closed.verified.json").exists())
        self.assertFalse((self.out/"delegation.attempted.json").exists())
        with self.assertRaises(o.Stop):s.delegate(self.out,self.fake,ask=lambda _:"CREATE-CLOSED "+S)
        self.assertEqual(closed,self.writes())
        self.delegate()
        new=self.writes()[len(closed):]
        self.assertNotIn("create_closed_api",new)
        self.assertEqual(4,len(self.fake.attach_user))
        self.assertEqual(3,len(self.fake.attach_role))
        self.assertTrue((self.out/"delegation.verified.json").exists())
        self.assertNotIn("enable_api",self.writes());self.assertNotIn("create_stack",self.writes())
        before=self.writes()
        with self.assertRaises(o.Stop):self.delegate()
        with self.assertRaises(o.Stop):self.close()
        self.assertEqual(before,self.writes())
    def test_versioning_wait_is_independent_no_artifact_attempt_before(self):
        self.ready();self.physical()
        count=len(self.writes())
        self.assertNotIn("stage_zip",self.writes())
        self.assertFalse((self.out/"artifacts.attempted.json").exists())
        self.now+=s.VERSIONING_WAIT_SECONDS-1
        with self.assertRaisesRegex(o.Stop,"versioning wait"):self.upload()
        self.assertEqual(count,len(self.writes()))
        self.assertFalse((self.out/"artifacts.attempted.json").exists())
        self.now+=1
        self.fake.invalid="bucket_nonempty"
        with self.assertRaises(o.Stop):self.upload()
        self.assertEqual(count,len(self.writes()))
        self.fake.invalid=None;self.upload()
        self.assertTrue((self.out/"artifacts.verified.json").exists())
        self.assertIn("stage_zip",self.writes())
    def test_artifact_unknown_never_replayed(self):
        self.ready();self.physical();self.now+=s.VERSIONING_WAIT_SECONDS
        self.fake.fail="stage_zip"
        with self.assertRaises(o.Stop):self.upload()
        self.assertTrue((self.out/"artifacts.attempted.json").exists())
        self.assertFalse((self.out/"artifacts.verified.json").exists())
        count=len(self.writes());self.fake.fail=None
        with self.assertRaises(o.Stop):self.upload()
        with self.assertRaises(o.Stop):self.delegate()
        self.assertEqual(count,len(self.writes()))
    def test_closed_write_unknown_never_replayed(self):
        self.ready();self.fake.fail="create_closed_api"
        with self.assertRaises(o.Stop):self.close()
        self.assertTrue((self.out/"closed.attempted.json").exists())
        self.assertFalse((self.out/"closed.verified.json").exists())
        count=len(self.writes())
        self.fake.fail=None
        with self.assertRaises(o.Stop):self.close()
        with self.assertRaises(o.Stop):self.delegate()
        self.assertEqual(count,len(self.writes()))
    def test_delegation_unknown_no_retry(self):
        self.ready();self.close();self.fake.fail="create_policy_dot-boundary"
        with self.assertRaises(o.Stop):self.delegate()
        self.assertTrue((self.out/"delegation.attempted.json").exists())
        self.assertFalse((self.out/"delegation.verified.json").exists())
        count=len(self.writes())
        self.fake.fail=None
        with self.assertRaises(o.Stop):self.delegate()
        self.assertEqual(count,len(self.writes()))
    def test_each_readback_drift_stops_before_grant(self):
        self.ready();self.close();count=len(self.writes())
        for problem in ("version","api_open","empty_routes","pool_open","bucket_public","bucket_versioning","bucket_owner","stage_pool_empty_UserPoolClients","stage_pool_empty_Users"):
            with self.subTest(problem=problem):
                self.fake.invalid=problem
                with self.assertRaises(o.Stop):self.delegate()
                self.assertEqual(count,len(self.writes()))
                self.assertFalse((self.out/"delegation.attempted.json").exists())
        self.fake.invalid=None;self.delegate()
    def test_binding_or_bundle_modified(self):
        self.ready();self.close();count=len(self.writes())
        bpath=self.out/"binding.json";saved=bpath.read_bytes()
        v=json.loads(saved);v["api_id"]="differentapi";bpath.write_text(json.dumps(v))
        with self.assertRaises(o.Stop):self.delegate()
        bpath.write_bytes(saved)
        f=self.bundle/"partner-pilot.zip";f.write_bytes(b"different")
        with self.assertRaises(o.Stop):self.delegate()
        self.assertEqual(count,len(self.writes()))
    def test_preflight_changed_account_no_create(self):
        self.ready()
        with patch.object(o,"preflight",return_value=("999999999999","arn:aws:iam::999999999999:user/admin")):
            with self.assertRaises(o.Stop):self.close()
        self.assertFalse(self.writes());self.assertFalse((self.out/"closed.attempted.json").exists())
    def test_existing_output_never_overwritten(self):
        self.ready()
        f=self.out/"binding.json";f.write_text("untouched")
        with self.assertRaises(o.Stop):self.close()
        self.assertEqual("untouched",f.read_text());self.assertFalse(self.writes())
    def test_active_window_only_and_no_delegation_before_closed(self):
        self.ready()
        with self.assertRaises(o.Stop):self.delegate()
        self.assertFalse(self.writes())
        self.close()
        b=json.loads((self.out/"binding.json").read_text())
        before=len(self.writes())
        with patch.object(s.time,"time",return_value=b["end"]):
            with self.assertRaises(o.Stop):self.delegate()
        self.assertEqual(before,len(self.writes()))
    def test_private_state_and_concurrent_lock(self):
        self.ready()
        self.assertEqual(0o600,os.stat(self.out/"plan.json").st_mode&0o777)
        with s.locked(self.out):
            with self.assertRaises(o.Stop):
                with s.locked(self.out):pass
        plan=self.out/"plan.json";plan.chmod(0o644)
        with self.assertRaises(o.Stop):self.close()
        self.assertFalse(self.writes())
    def test_closed_receipt_or_plan_digest_mismatch(self):
        self.ready();self.close();n=len(self.writes())
        f=self.out/"artifacts.verified.json";saved=f.read_bytes()
        x=json.loads(saved);x["binding_hash"]="0"*64;f.write_text(json.dumps(x))
        with self.assertRaises(o.Stop):self.delegate()
        f.write_bytes(saved)
        plan=self.out/"plan.json";v=json.loads(plan.read_bytes());v["git_commit"]="c"*40
        plan.write_text(json.dumps(v))
        with self.assertRaises(o.Stop):self.delegate()
        self.assertEqual(n,len(self.writes()))
    def test_wrong_git_commit_before_provider_mutation(self):
        self.args.git_commit="main"
        with self.assertRaises(o.Stop):self.ready()
        self.assertFalse(self.writes())

if __name__=="__main__":unittest.main()
