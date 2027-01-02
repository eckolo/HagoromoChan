"""Local exact scope tests; not AWS IAM service evaluation."""
import copy
import json
import unittest

import native_registrar_permissions as n
import native_template_permissions as p
import native_release_template as t
import release_authority as rel
import test_native_registrar_permissions as ev
import test_native_release_template as f

class TemplatePermissionTests(unittest.TestCase):
    def setUp(self):
        self.x=f.TemplateTests();self.x.setUp()
        _,self.plan=self.x.prepare()
        self.reader=self.render()
        self.writer=self.render(self.plan)
        self.b=n.arn(self.x.scope["bucket"])
        self.ctx={"aws:RequestedRegion":"ap-northeast-1","aws:CurrentTime":n.timestamp(f.NOW),
                  "s3:ResourceAccount":self.x.scope["account"],"aws:SecureTransport":"true"}
    def render(self,plan=None,**kw):
        args=dict(start=f.NOW-1,end=f.NOW+899,now=f.NOW,plan=plan,
            approved_plan_hash=rel.canonical_hash(plan) if plan is not None else None)
        args.update(kw)
        return p.render(self.x.scope,self.x.previous,self.x.review,self.x.registration,self.x.source,**args)
    def allowed(self,role,action,res,c=None,*,extra=True):
        return all(ev.effective(role[k],action,res,c if c is not None else self.ctx,extra_grant=extra)
                   for k in ("policy","boundary"))
    def assert_allowed(self,role,action,res,c=None):
        self.assertTrue(self.allowed(role,action,res,c,extra=False),(action,res,c))
    def assert_denied(self,role,action,res,c=None):
        self.assertFalse(self.allowed(role,action,res,c),(action,res,c))
    def version(self,v):
        return dict(self.ctx,**{"s3:versionid":v})
    def prefix(self,key):
        return dict(self.ctx,**{"s3:prefix":key})
    def condition(self,**extra):
        return dict(self.ctx,**extra)
    def test_exact_three_pinned_reads_both_roles(self):
        self.assertEqual(3,len(self.reader["exact_keys"]))
        for role in (self.reader,self.writer):
            self.assert_allowed(role,"s3:GetBucketVersioning",self.b)
            for key,version in self.reader["exact_keys"].items():
                self.assert_allowed(role,"s3:GetObjectVersion",self.b+"/"+key,self.version(version))
                self.assert_allowed(role,"s3:ListBucketVersions",self.b,self.prefix(key))
                for c in (self.ctx,self.version("wrong"),self.version("null")):
                    self.assert_denied(role,"s3:GetObjectVersion",self.b+"/"+key,c)
    def test_reader_cannot_write_or_read_new_template(self):
        key=self.writer["write_key"];full=self.b+"/"+key
        self.assert_denied(self.reader,"s3:GetObjectVersion",full,self.version("rv"))
        self.assert_denied(self.reader,"s3:ListBucketVersions",self.b,self.prefix(key))
        self.assert_denied(self.reader,"s3:PutObject",full,self.condition(**{"s3:if-none-match":"*"}))
    def test_writer_exact_single_new_json(self):
        key=self.writer["write_key"];full=self.b+"/"+key
        self.assertEqual(4,len(self.writer["exact_keys"]))
        self.assert_allowed(self.writer,"s3:ListBucketVersions",self.b,self.prefix(key))
        self.assert_allowed(self.writer,"s3:GetObjectVersion",full,self.version("rv"))
        self.assert_denied(self.writer,"s3:GetObjectVersion",full,self.version("null"))
        self.assert_denied(self.writer,"s3:GetObjectVersion",full,self.ctx)
        self.assert_allowed(self.writer,"s3:PutObject",full,self.condition(**{"s3:if-none-match":"*"}))
        for c in (self.ctx,self.condition(**{"s3:if-none-match":"n"}),
                  self.condition(**{"s3:if-none-match":"*","s3:x-amz-copy-source":"other/key"})):
            self.assert_denied(self.writer,"s3:PutObject",full,c)
        for other in [*self.reader["exact_keys"],"assistant-bridge/"+"a"*64+".json",
                      "assistant-bridge/"+"a"*64+".zip"]:
            self.assert_denied(self.writer,"s3:PutObject",self.b+"/"+other,self.condition(**{"s3:if-none-match":"*"}))
    def test_outer_writer_cannot_write_zip_even_with_extra_grant(self):
        c=self.condition(**{"s3:if-none-match":"*"})
        for key in ["assistant-bridge/"+"a"*64+".zip","assistant-bridge/x.json","other.json"]:
            self.assertFalse(ev.effective(self.writer["boundary"],"s3:PutObject",self.b+"/"+key,c,extra_grant=True))
    def test_roles_cannot_manage_deploy_or_start(self):
        for role in (self.reader,self.writer):
            for a in ("s3:GetObject","s3:DeleteObject","s3:DeleteObjectVersion","s3:PutBucketVersioning",
                      "s3:PutObjectAcl","iam:PassRole","iam:CreatePolicyVersion","sts:AssumeRole",
                      "cloudformation:CreateChangeSet","cloudformation:ExecuteChangeSet","lambda:UpdateFunctionCode",
                      "codepipeline:StartPipelineExecution","codebuild:StartBuild"):
                self.assert_denied(role,a,self.b+"/"+self.writer["write_key"])
    def test_wrong_owner_region_transport_or_time_denied(self):
        key=next(iter(self.reader["exact_keys"]));version=self.reader["exact_keys"][key]
        for role in (self.reader,self.writer):
            for name,bad in (("aws:RequestedRegion","us-east-1"),("s3:ResourceAccount","9"*12),
                             ("aws:SecureTransport","false"),("aws:CurrentTime",n.timestamp(f.NOW+899))):
                c=self.version(version);c[name]=bad
                self.assert_denied(role,"s3:GetObjectVersion",self.b+"/"+key,c)
                del c[name];self.assert_denied(role,"s3:GetObjectVersion",self.b+"/"+key,c)
            self.assert_denied(role,"s3:GetObjectVersion",self.b+"-other/"+key,self.version(version))
            for prefix in ("assistant-bridge/","",key+"suffix"):
                self.assert_denied(role,"s3:ListBucketVersions",self.b,self.prefix(prefix))
    def test_window_fails_closed(self):
        for kwargs in (dict(start=f.NOW-2,end=f.NOW+899),dict(now=f.NOW+899),dict(start=self.x.scope["start"]-1),
                       dict(end=self.x.scope["end"]+1)):
            with self.assertRaises(ValueError):self.render(**kwargs)
    def test_plan_hash_and_fields_bind_exact(self):
        with self.assertRaisesRegex(ValueError,"template_plan_not_approved"):
            self.render(self.plan,approved_plan_hash="1"*64)
        for field,new in (("template_key","assistant-bridge/"+"a"*64+".json"),
                          ("scope_hash","0"*64),("template_bytes",1),("aws_action_authorized",True)):
            plan={**self.plan,field:new}
            with self.assertRaisesRegex(ValueError,"template_plan_not_approved"):self.render(plan)
        for field,new in (("zip_version","other"),("template_sha256","a"*64)):
            plan=copy.deepcopy(self.plan);plan["candidate"][field]=new
            with self.assertRaisesRegex(ValueError,"template_plan_not_approved"):self.render(plan)
        with self.assertRaisesRegex(ValueError,"template_plan_not_approved"):
            self.render({**self.plan,"aws_action_authorized":0},approved_plan_hash=rel.canonical_hash(self.plan))
        with self.assertRaisesRegex(ValueError,"approval_without_plan"):
            self.render(approved_plan_hash=rel.canonical_hash(self.plan))
    def test_source_and_prior_digest_independent(self):
        self.x.source+=b" "
        with self.assertRaisesRegex(ValueError,"independent_git_template_digest"):self.render()
        self.x.source=self.x.source[:-1];self.x.previous["template_sha256"]="a"*64
        with self.assertRaisesRegex(ValueError,"previous_template_not_same_structural_source"):self.render()
    def test_stable_fixed_and_distinct_trust(self):
        self.assertNotEqual(self.reader["trusted_runner_arn"],self.writer["trusted_runner_arn"])
        for role in (self.reader,self.writer):
            trust=role["trust"]["Statement"][0]
            self.assertEqual(trust["Principal"]["AWS"],role["trusted_runner_arn"])
            self.assertEqual(trust["Condition"]["ArnEquals"]["aws:PrincipalArn"],role["trusted_runner_arn"])
            self.assertNotIn("codebuild.amazonaws.com",json.dumps(trust))
            self.assertFalse(role["aws_action_authorized"])
            for doc in (role["policy"],role["boundary"]):
                self.assertLessEqual(len(json.dumps(doc,separators=(",",":"))),6144)
        changed=self.render(self.plan,start=f.NOW,end=f.NOW+900)
        self.assertEqual(self.writer["boundary"],changed["boundary"])
        self.assertEqual(self.writer["trust"],changed["trust"])
        self.assertNotEqual(self.writer["policy"],changed["policy"])
    def test_adapter_calls_fit_exact_policy(self):
        # Route the real adapter's complete fake-S3 call sequence through
        # the same independently rendered local policy evaluator.
        s3=self.x.s3;fixture=self.x
        def bind(role):
            for method,action in (("get_bucket_versioning","s3:GetBucketVersioning"),
                                  ("list_object_versions","s3:ListBucketVersions"),
                                  ("get_object","s3:GetObjectVersion"),("put_object","s3:PutObject")):
                orig=originals[method]
                def gated(_action=action,_orig=orig,**kw):
                    res=n.arn(kw["Bucket"],kw.get("Key"))
                    c=dict(self.ctx)
                    for name,k in (("Prefix","s3:prefix"),("VersionId","s3:versionid"),("IfNoneMatch","s3:if-none-match")):
                        if name in kw:c[k]=kw[name]
                    self.assert_allowed(role,_action,res,c)
                    return _orig(**kw)
                setattr(s3,method,gated)
        originals={m:getattr(s3,m) for m in ("get_bucket_versioning","list_object_versions","get_object","put_object")}
        bind(self.reader)
        raw,plan=fixture.prepare()
        self.assertEqual(self.plan,plan)
        bind(self.writer)
        out=t.register_once(s3,fixture.scope,fixture.previous,fixture.review,fixture.registration,fixture.source,
                            now=f.NOW,approved_plan_hash=rel.canonical_hash(plan))
        self.assertEqual("template_and_zip_registered_only",out["state"])
        self.assertEqual(1,len(s3.puts))
        self.assertEqual(raw,s3.puts[0]["Body"])

if __name__=="__main__":unittest.main()
